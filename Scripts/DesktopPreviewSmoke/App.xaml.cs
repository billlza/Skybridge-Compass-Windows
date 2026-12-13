using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Skybridge.WinClient.Services.FileTransfer;
using System.Diagnostics;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Devices.Enumeration;
using Windows.Media.Core;
using Windows.Media.Editing;
using Windows.Media.MediaProperties;
using Windows.Media.Playback;
using Windows.Media.Transcoding;
using Windows.Storage;

namespace Skybridge.WinClient.PreviewTests;

// A separate, unpackaged WinUI process links the product preview window. It
// never starts account services, sends a transfer or reads a user's library.
public sealed partial class App : Application
{
    private const string Unavailable = "Preview unavailable";
    private const string NoOutput = "Audio output unavailable";
    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Environment.ExitCode = 1;
        var report = Environment.GetEnvironmentVariable("SKYBRIDGE_PREVIEW_RESULTS")
            ?? throw new InvalidOperationException("A new preview result path is required.");
        using var log = new StreamWriter(new FileStream(report, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
        var host = new Window { Title = "Selected media checks", Content = new Grid() };
        host.Activate();
        var root = Directory.CreateTempSubdirectory("skybridge-preview-");
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(root.FullName);
            var image = await folder.CreateFileAsync("本地.PNG");
            using (var stream = await image.OpenAsync(FileAccessMode.ReadWrite))
            {
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Rgba8, BitmapAlphaMode.Straight, 2, 1, 96, 96,
                    [255, 50, 0, 255, 10, 105, 255, 255]);
                await encoder.FlushAsync();
            }
            await CheckWindow(host, image.Path, DraftMediaKind.Image);
            log.WriteLine("PASS native WinUI preview loaded a Unicode image and released the selected file");
            var failures = 0;
            async Task CheckMedia(string name, string success, Func<Task> run)
            {
                try
                {
                    await run();
                    log.WriteLine("PASS native WinUI preview " + success);
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    failures++;
                    log.WriteLine($"FAIL native preview {name} {error.GetType().Name} {error.HResult:x8} {error.Message}");
                }
            }

            await CheckMedia("audio", "opened silent PCM with playback paused and released it", async () =>
            {
                var wave = Path.Combine(root.FullName, "silence.wav");
                WriteSilence(wave);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var devices = await DeviceInformation.FindAllAsync(DeviceClass.AudioRender).AsTask(deadline.Token);
                var file = await StorageFile.GetFileFromPathAsync(wave).AsTask(deadline.Token);
                using (var source = MediaSource.CreateFromStorageFile(file))
                {
                    await source.OpenAsync().AsTask(deadline.Token);
                    if (source.State != MediaSourceState.Opened ||
                        source.Duration != TimeSpan.FromSeconds(1))
                        throw new InvalidDataException("The native PCM source did not expose one second of audio.");
                }
                try { await CheckWindow(host, wave, DraftMediaKind.Audio); }
                catch (InvalidDataException error)
                {
                    throw new InvalidDataException($"Native WAV ready, enabled audio outputs={devices.Count(d => d.IsEnabled)}. {error.Message}", error);
                }
            });
            await CheckMedia("video", "advanced the silent video clock and released it during playback", async () =>
            {
                var video = await folder.CreateFileAsync("silent.mp4");
                var composition = new MediaComposition();
                composition.Clips.Add(MediaClip.CreateFromColor(Windows.UI.Color.FromArgb(255, 41, 63, 109), TimeSpan.FromSeconds(2)));
                var profile = MediaEncodingProfile.CreateMp4(VideoEncodingQuality.Qvga);
                profile.Audio = null;
                var result = await composition.RenderToFileAsync(video, MediaTrimmingPreference.Precise, profile);
                if (result != TranscodeFailureReason.None) throw new InvalidOperationException($"Video fixture failed: {result}");
                await CheckWindow(host, video.Path, DraftMediaKind.Video);
            });
            var damaged = Path.Combine(root.FullName, "damaged.jpg");
            await File.WriteAllTextAsync(damaged, "Invalid test image");
            await CheckWindow(host, damaged, DraftMediaKind.Unsupported);
            await CheckWindow(host, Path.Combine(root.FullName, "absent.jpg"), DraftMediaKind.Unsupported);
            log.WriteLine("PASS native WinUI preview surfaced damaged and missing file errors");
            await CheckWindow(host, image.Path, DraftMediaKind.Image, closeEarly: true);
            log.WriteLine("PASS native WinUI preview cancelled loading on immediate close");
            Environment.ExitCode = failures == 0 ? 0 : 1;
        }
        catch (Exception error)
        {
            Environment.ExitCode = 1;
            log.WriteLine($"FAIL native preview {error.GetType().Name} {error.HResult:x8} {error.Message}");
        }
        finally
        {
            root.Delete(recursive: true);
            host.Close();
        }
    }

    private static void WriteSilence(string path)
    {
        using var writer = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write), Encoding.ASCII);
        const int frames = 48000;
        writer.Write("RIFF"u8); writer.Write(36 + frames * 2);
        writer.Write("WAVEfmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
        writer.Write(frames); writer.Write(frames * 2); writer.Write((short)2); writer.Write((short)16);
        writer.Write("data"u8); writer.Write(frames * 2); writer.Write(new byte[frames * 2]);
    }

    private static async Task CheckWindow(Window host, string path, DraftMediaKind expected, bool closeEarly = false)
    {
        var item = new DraftFile(path, false);
        if (!item.CanPreview) throw new InvalidDataException("No preview command for the selected media.");
        var preview = new DraftPreviewWindow(item, Unavailable, NoOutput);
        var content = (Grid)preview.Content;
        var closed = false;
        preview.Closed += (_, _) => closed = true;
        preview.ShowAt(host.AppWindow.Id, 1);
        try
        {
            var loading = preview.LoadAsync();
            if (closeEarly) preview.Close();
            await loading.WaitAsync(TimeSpan.FromSeconds(25));
            if (!closeEarly)
            {
                var child = content.Children.Single();
                if (expected == DraftMediaKind.Unsupported)
                {
                    if (child is not TextBlock { Text: Unavailable }) throw new InvalidDataException("File error was hidden.");
                }
                else if (expected == DraftMediaKind.Image)
                {
                    if (child is not Image { Source: BitmapImage { PixelWidth: 2, PixelHeight: 1 } })
                        throw new InvalidDataException("Wrong native image dimensions.");
                }
                else
                {
                    if (child is not MediaPlayerElement element)
                        throw new InvalidDataException($"Expected a player, found {child.GetType().Name}. {preview.FailureCode}");
                    if (element.MediaPlayer is not { } player)
                        throw new InvalidDataException("The preview controls have no player.");
                    var state = player.PlaybackSession.PlaybackState;
                    if (!element.AreTransportControlsEnabled || player.AutoPlay || state == MediaPlaybackState.Playing)
                        throw new InvalidDataException($"Controls={element.AreTransportControlsEnabled} auto={player.AutoPlay} state={state}.");
                    if (expected == DraftMediaKind.Video)
                    {
                        player.Play();
                        var clock = Stopwatch.StartNew();
                        while (player.PlaybackSession.Position < TimeSpan.FromMilliseconds(100))
                        {
                            if (clock.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Video playback did not start.");
                            await Task.Delay(25);
                        }
                    }
                }
            }
        }
        finally { if (!closed) preview.Close(); }
        if (!closed || content.Children.Count != 0) throw new InvalidDataException("A native preview remained active after close.");
        if (File.Exists(path))
        {
            var release = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    break;
                }
                catch (IOException error) when (error.HResult == unchecked((int)0x80070020) && release.Elapsed < TimeSpan.FromSeconds(3))
                {
                    await Task.Delay(25);
                }
            }
        }
    }
}
