using Microsoft.UI.Dispatching;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PersonalTools;

internal sealed class ClipboardController : IAsyncDisposable
{
    public const string OwnFormat = "PersonalTools.Clipboard.Origin";
    private const int ClipboardCantOpen = unchecked((int)0x800401D0);
    private readonly DispatcherQueue dispatcher;
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<Task> captures = [];
    private ClipboardNative? native;
    private readonly ClipboardImageTagger tagger;
    private uint generation;
    private uint? ownSequence;
    private bool copying;
    public ClipboardStore Store { get; }
    public ClipboardSearch Search { get; }
    public event Action<string>? Status;
    public event Action? TogglePopup;
    public ClipboardController(AntigravityBridge bridge, DispatcherQueue dispatcher)
    {
        this.dispatcher = dispatcher;
        ClipboardSettings settings;
        try { settings = ClipboardSettings.Load(); }
        catch { settings = new() { Paused = true }; }
        Store = new(settings);
        Search = new(bridge, Store, BridgeSettings.Load);
        tagger = new(Store, (path, token) => ClipboardImageTagger.AnalyzeAsync(BridgeSettings.Load(), path, token), message => Status?.Invoke(message));
        Store.Warning += message => dispatcher.TryEnqueue(() => Status?.Invoke(message));
    }
    // Records that were never tagged (or were interrupted) are queued again; failed ones wait for a manual retry.
    private void QueueUntaggedImages()
    {
        if (!Store.Settings.AutoTagImages || Store.Settings.Paused) return;
        foreach (var entry in Store.Entries.Where(x => x.Kind == "Image" && x.ImageTags is null && x.ImageTagState != "failed")) tagger.Enqueue(entry);
    }
    public void RetagImage(ClipEntry entry)
    {
        if (!Store.Settings.AutoTagImages) throw new InvalidOperationException("클립보드 설정에서 이미지 자동 태깅을 먼저 켜 주세요.");
        if (entry.Kind != "Image") throw new ArgumentException("이미지 기록만 태그를 만들 수 있습니다.");
        tagger.Enqueue(entry);
        Status?.Invoke("이미지 태그를 만드는 중입니다.");
    }
    public async Task StartAsync(nint window)
    {
        try
        {
            await Task.Run(() => Store.LoadAsync(lifetime.Token));
            if (lifetime.IsCancellationRequested) return;
            QueueUntaggedImages();
            native = new(window, OnChanged, () => TogglePopup?.Invoke());
            native.SetHotkey(Store.Settings.HotkeyModifiers, Store.Settings.HotkeyKey);
            Status?.Invoke(Store.Settings.Paused ? "기록 일시정지" : "복사하는 내용을 자동으로 보관합니다.");
        }
        catch (Exception e) { Status?.Invoke(e.Message); }
    }
    private void OnChanged()
    {
        if (lifetime.IsCancellationRequested || Store.Settings.Paused || copying) return;
        // Our own copy for a paste: skip it without opening the clipboard, which would
        // race the target app's paste.
        if (ownSequence is uint own && ClipboardNative.GetClipboardSequenceNumber() == own) return;
        var source = ClipboardNative.SourceApp();
        if (Store.Settings.ExcludedApps.Any(x => Path.GetFileNameWithoutExtension(x).Equals(Path.GetFileNameWithoutExtension(source), StringComparison.OrdinalIgnoreCase))) return;
        uint current = ++generation;
        var task = CaptureAsync(current, source, ClipboardNative.GetClipboardSequenceNumber(), ClipboardNative.SourcePath());
        captures.Add(task);
        _ = task.ContinueWith(_ => dispatcher.TryEnqueue(() => captures.Remove(task)), TaskScheduler.Default);
    }
    private static async Task<byte[]> EncodePngAsync(IRandomAccessStream input, long itemLimitBytes)
    {
        input.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(input);
        if ((long)decoder.OrientedPixelWidth * decoder.OrientedPixelHeight * 4 > itemLimitBytes) throw new IOException("이미지 저장 한도를 초과했습니다.");
        using var bitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        // Normalize DPI so the same image captured before and after Clipboard.Flush()
        // (e.g. Snipping Tool's 144 DPI PNG vs flushed 96 DPI CF_DIB) hashes identically.
        bitmap.DpiX = 96;
        bitmap.DpiY = 96;
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(bitmap); await encoder.FlushAsync();
        if (output.Size > (ulong)itemLimitBytes) throw new IOException("이미지 저장 한도를 초과했습니다.");
        output.Seek(0);
        using var reader = new DataReader(output);
        await reader.LoadAsync(checked((uint)output.Size));
        var bytes = new byte[checked((int)output.Size)]; reader.ReadBytes(bytes);
        return bytes;
    }
    internal static async Task<byte[]?> ReadImageAsync(DataPackageView data, long itemLimitBytes)
    {
        // Prefer raw PNG when present: after Clipboard.Flush(), DataPackageView.GetBitmapAsync()
        // switches from the original PNG stream to CF_DIB (96 DPI, no alpha).
        if (data.Contains("PNG"))
        {
            try
            {
                var raw = await data.GetDataAsync("PNG");
                using var stream = raw switch
                {
                    IRandomAccessStream s => s,
                    IRandomAccessStreamReference reference => await reference.OpenReadAsync(),
                    _ => null
                };
                if (stream is not null) return await EncodePngAsync(stream, itemLimitBytes);
            }
            catch (IOException) { throw; }
            catch (System.Runtime.InteropServices.COMException error) when (error.HResult == ClipboardCantOpen) { throw; }
            catch (Exception) when (data.Contains(StandardDataFormats.Bitmap)) { /* Fall back to Bitmap if raw PNG cannot be read. */ }
        }
        if (data.Contains(StandardDataFormats.Bitmap))
        {
            using var input = await (await data.GetBitmapAsync()).OpenReadAsync();
            return await EncodePngAsync(input, itemLimitBytes);
        }
        return null;
    }
    private async Task CaptureAsync(uint current, string source, uint sequence, string? sourcePath)
    {
        try
        {
            await Task.Delay(100, lifetime.Token);
            for (int attempt = 0; attempt < 4; attempt++)
            {
                if (current != generation || sequence != ClipboardNative.GetClipboardSequenceNumber() || Store.Settings.Paused) return;
                try
                {
                    var data = Clipboard.GetContent();
                    if (data.Contains(OwnFormat) || data.Contains("ExcludeClipboardContentFromMonitorProcessing")) return;
                    ClipCapture? capture = null;
                    if (data.Contains(StandardDataFormats.StorageItems))
                    {
                        var items = await data.GetStorageItemsAsync();
                        if (items.Any(x => x is not StorageFile)) throw new IOException("폴더 복사는 보관하지 않습니다. 파일을 선택해 주세요.");
                        capture = new("Files", source, Files: items.Select(x => x.Path).ToArray());
                    }
                    else if (data.Contains("PNG") || data.Contains(StandardDataFormats.Bitmap))
                    {
                        var bytes = await ReadImageAsync(data, Store.Settings.ItemLimitBytes);
                        if (bytes is not null) capture = new("Image", source, Image: bytes);
                    }
                    else if (data.Contains(StandardDataFormats.Text)) capture = new("Text", source, Text: await data.GetTextAsync());
                    else if (data.Contains(StandardDataFormats.WebLink)) capture = new("Text", source, Text: (await data.GetWebLinkAsync()).AbsoluteUri);
                    if (capture is null || current != generation || sequence != ClipboardNative.GetClipboardSequenceNumber()) return;
                    capture = capture with { SourcePath = sourcePath };
                    var saved = await Task.Run(() => Store.SaveAsync(capture, lifetime.Token));
                    if (saved is not null && Store.Settings.AutoTagImages) tagger.Enqueue(saved);
                    return;
                }
                catch (System.Runtime.InteropServices.COMException) when (attempt < 3) { await Task.Delay(75, lifetime.Token); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { Status?.Invoke("클립보드 저장 실패: " + e.Message); }
    }
    public async Task CopyAsync(ClipEntry item)
    {
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        data.SetData(OwnFormat, "1");
        if (item.Kind == "Text") data.SetText(await File.ReadAllTextAsync(Store.PayloadPath(item, item.Attachments[0])));
        else if (item.Kind == "Image")
        {
            var file = await StorageFile.GetFileFromPathAsync(Store.PayloadPath(item, item.Attachments[0]));
            data.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
        }
        else
        {
            var files = new List<IStorageItem>();
            foreach (var attachment in item.Attachments) files.Add(await StorageFile.GetFileFromPathAsync(Store.PayloadPath(item, attachment)));
            data.SetStorageItems(files, true);
        }
        copying = true;
        try
        {
            Clipboard.SetContent(data);
            ownSequence = ClipboardNative.GetClipboardSequenceNumber();
            Clipboard.Flush();
            ownSequence = ClipboardNative.GetClipboardSequenceNumber();
        }
        finally { copying = false; }
        // Reordering is secondary; a failed metadata write must not block the paste.
        try { await Store.TouchAsync(item); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Status?.Invoke("기록 순서를 갱신하지 못했습니다: " + e.Message); return; }
        Status?.Invoke("클립보드에 복사했습니다.");
    }
    public async Task UpdateSettingsAsync(ClipboardSettings settings)
    {
        var old = Store.Settings;
        // Register first so a conflict cannot silently persist an unusable shortcut.
        try
        {
            native?.SetHotkey(settings.HotkeyModifiers, settings.HotkeyKey);
            await Task.Run(() => Store.UpdateSettingsAsync(settings, token: lifetime.Token));
        }
        catch
        {
            try { native?.SetHotkey(old.HotkeyModifiers, old.HotkeyKey); } catch { }
            throw;
        }
        if (settings.AutoTagImages && (!old.AutoTagImages || old.Paused)) QueueUntaggedImages();
    }
    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel(); native?.Dispose(); native = null;
        await Task.WhenAll(captures.ToArray());
        await tagger.DisposeAsync();
        lifetime.Dispose();
    }
}
