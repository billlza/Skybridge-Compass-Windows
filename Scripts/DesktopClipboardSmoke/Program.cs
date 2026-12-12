using System.Text.Json;
using Skybridge.WinClient.RemoteControl;
using Skybridge.WinClient.Services.RemoteControl;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;

// This destructive clipboard test is restricted to a disposable hosted CI desktop.
// Always populate the clipboard with our own data before attempting to read it.
if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted" || args.Length != 1 ||
    Environment.GetEnvironmentVariable("GITHUB_SHA") is not { Length: 40 } revision)
    throw new InvalidOperationException("Clipboard smoke tests require a disposable GitHub-hosted Windows runner.");

using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(40));
var controller = DispatcherQueueController.CreateOnDedicatedThread();
var queue = controller.DispatcherQueue;
var context = new QueueContext(queue);
bool Enqueue(Action action) => queue.TryEnqueue(() =>
{
    SynchronizationContext.SetSynchronizationContext(context);
    action();
});
var native = new WindowsRemoteClipboard(Enqueue);
var results = new List<string>();
const string plain = "SkyBridge 文字 테스트 42";
const string shared = "SkyBridge 共有 🌊";
uint owned = 0;

void Check(bool success, string test)
{
    if (!success) throw new InvalidDataException("Failed Windows clipboard check " + test);
    results.Add(test);
    Console.WriteLine("PASS Windows clipboard " + test);
}

Task Dispatch(Func<Task> body)
{
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    if (!Enqueue(async () =>
    {
        try { await body(); done.TrySetResult(); }
        catch (Exception error) { done.TrySetException(error); }
    })) throw new InvalidOperationException("Clipboard test queue stopped.");
    return done.Task.WaitAsync(budget.Token);
}

bool Commit(Action write)
{
    write();
    owned = native.Sequence;
    return true;
}

async Task ReadText(string expected, string label)
{
    await Dispatch(async () =>
    {
        if (native.Sequence != owned) throw new InvalidOperationException("The clipboard owner changed.");
        var data = Clipboard.GetContent();
        Check(await data.GetTextAsync().AsTask(budget.Token) == expected, label);
    });
}

try
{
    await Dispatch(() =>
    {
        var content = new DataPackage();
        content.SetText(plain);
        Clipboard.SetContent(content);
        owned = native.Sequence;
        return Task.CompletedTask;
    });
    Check(owned != 0, "sequence");
    Check(await native.ReadAsync(owned, () => false, budget.Token) is null, "inactive-read");
    Check(await native.ReadAsync(unchecked(owned - 1), () => true, budget.Token) is null, "changed-read");
    using (var received = await native.ReadAsync(owned, () => true, budget.Token))
    {
        Check(received?.MimeType == "text/plain" && received.Data.AsSpan().SequenceEqual(RemoteClipboardPayload.Utf8.GetBytes(plain)), "read-text");
    }
    using var text = RemoteClipboardPayload.Create("text/plain", RemoteClipboardPayload.Utf8.GetBytes(shared));
    await native.WriteAsync(text, _ => false, budget.Token);
    await ReadText(plain, "retired-write");
    await native.WriteAsync(text, Commit, budget.Token);
    await ReadText(shared, "write-text");
    Check(await native.ReadAsync(owned, () => true, budget.Token) is null, "no-rebroadcast");
    byte[] pixels = [0, 0, 255, 255, 0, 255, 0, 255, 255, 0, 0, 255, 0, 127, 127, 255];
    using var original = new InMemoryRandomAccessStream();
    await Dispatch(async () =>
    {
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, original);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, 2, 2, 96, 96, pixels);
        await encoder.FlushAsync();
        original.Seek(0);
        var content = new DataPackage();
        content.SetBitmap(RandomAccessStreamReference.CreateFromStream(original));
        Clipboard.SetContent(content);
        owned = native.Sequence;
    });
    using var png = await native.ReadAsync(owned, () => true, budget.Token)
        ?? throw new InvalidDataException("Windows did not return the synthetic bitmap.");
    png.Validate();
    Check(png.MimeType == "image/png", "read-bitmap");
    await native.WriteAsync(text, Commit, budget.Token);
    await native.WriteAsync(png, Commit, budget.Token);
    // A stream valid only until SetContentWithOptions returns is unusable.
    // Open it twice after a separate queue turn and a collection boundary.
    for (var paste = 0; paste < 2; paste++)
    {
        if (paste == 1)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            await Task.Delay(250, budget.Token);
        }
        await Dispatch(async () =>
        {
            if (native.Sequence != owned) throw new InvalidOperationException("The bitmap owner changed.");
            using var image = await (await Clipboard.GetContent().GetBitmapAsync()).OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(image);
            var readback = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            Check(decoder.PixelWidth == 2 && decoder.PixelHeight == 2 &&
                readback.DetachPixelData().AsSpan().SequenceEqual(pixels), paste == 0 ? "write-bitmap-pixels" : "delayed-bitmap-pixels");
        });
    }
    Check(await native.ReadAsync(owned, () => true, budget.Token) is null, "no-bitmap-rebroadcast");
    await native.WriteAsync(png, _ => false, budget.Token);
    Check(native.Sequence == owned, "retired-bitmap-write");
    foreach (var (format, id) in new[] { ("image/jpeg", BitmapEncoder.JpegEncoderId), ("image/tiff", BitmapEncoder.TiffEncoderId) })
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(id, stream);
        var gray = Enumerable.Range(0, 16 * 12).SelectMany(_ => new byte[] { 64, 64, 64, 255 }).ToArray();
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, 16, 12, 96, 96, gray);
        await encoder.FlushAsync();
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        var size = checked((uint)stream.Size);
        if (await reader.LoadAsync(size) != size) throw new EndOfStreamException("Synthetic image was cut short.");
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        using var sample = RemoteClipboardPayload.Create(format, bytes);
        await native.WriteAsync(sample, Commit, budget.Token);
        await Dispatch(async () =>
        {
            if (native.Sequence != owned) throw new InvalidOperationException("The image owner changed.");
            using var image = await (await Clipboard.GetContent().GetBitmapAsync()).OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(image);
            var readback = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var pixelsRead = readback.DetachPixelData();
            Check(decoder.PixelWidth == 16 && decoder.PixelHeight == 12 && pixelsRead.Length == gray.Length &&
                pixelsRead.Where((_, i) => i % 4 != 3).All(channel => Math.Abs(channel - 64) <= (format == "image/jpeg" ? 2 : 0)),
                "decode-" + format);
        });
    }
    var report = new { revision, results };
    await File.WriteAllBytesAsync(args[0], JsonSerializer.SerializeToUtf8Bytes(report), budget.Token);
}
finally
{
    try
    {
        await Dispatch(() =>
        {
            if (owned != 0 && native.Sequence == owned) Clipboard.Clear();
            return Task.CompletedTask;
        });
    }
    finally { await controller.ShutdownQueueAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
}

internal sealed class QueueContext(DispatcherQueue queue) : SynchronizationContext
{
    public override void Post(SendOrPostCallback callback, object? state)
    {
        if (!queue.TryEnqueue(() => callback(state))) throw new InvalidOperationException("Clipboard queue closed.");
    }
}
