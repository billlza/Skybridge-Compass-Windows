using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.FileTransfer;
using Windows.Graphics;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Skybridge.WinClient;

internal sealed class DraftPreviewWindow : Window
{
    internal DraftFile Item { get; }
    private readonly string _error;
    private readonly string _outputError;
    // Diagnostic identifiers only. Never persist a selected path or a codec's free-form message.
    internal string? FailureCode { get; private set; }
    private readonly Grid _body = new();
    private CancellationTokenSource? _loading;
    private IRandomAccessStreamWithContentType? _input;
    private MediaPlayerElement? _controls;
    private MediaPlayer? _player;
    private MediaSource? _source;
    private bool _closed;

    internal DraftPreviewWindow(DraftFile item, string error, string outputError)
    {
        Item = item;
        _error = error;
        _outputError = outputError;
        Title = item.Name;
        Content = _body;
        _body.Children.Add(new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center });
        Closed += (_, _) =>
        {
            _closed = true;
            _loading?.Cancel();
            ReleaseMedia();
        };
    }

    internal void ShowAt(Microsoft.UI.WindowId parent, double scale)
    {
        var work = DisplayArea.GetFromWindowId(parent, DisplayAreaFallback.Nearest)?.WorkArea;
        if (work is { } area)
        {
            int width = Math.Clamp((int)(960 * scale), 1, Math.Max(1, area.Width - 32));
            int height = Math.Clamp((int)((Item.MediaKind == DraftMediaKind.Audio ? 360 : 700) * scale),
                1, Math.Max(1, area.Height - 32));
            AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
                area.Y + (area.Height - height) / 2, width, height));
        }
        Activate();
    }

    internal async Task LoadAsync()
    {
        if (_closed) return;
        using var loading = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        _loading = loading;
        var token = loading.Token;
        var stage = "OpenFile";
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Item.Path).AsTask(token);
            var stream = await file.OpenReadAsync().AsTask(token);
            if (token.IsCancellationRequested) { stream.Dispose(); token.ThrowIfCancellationRequested(); }
            _input = stream;
            if (Item.MediaKind == DraftMediaKind.Image)
            {
                stage = "DecodeImage";
                var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(token);
                var bitmap = new BitmapImage();
                if (decoder.OrientedPixelWidth >= decoder.OrientedPixelHeight)
                    bitmap.DecodePixelWidth = (int)Math.Min(decoder.OrientedPixelWidth, 2048u);
                else bitmap.DecodePixelHeight = (int)Math.Min(decoder.OrientedPixelHeight, 2048u);
                stream.Seek(0);
                await bitmap.SetSourceAsync(stream).AsTask(token);
                token.ThrowIfCancellationRequested();
                _body.Children.Clear();
                _body.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform });
                _input.Dispose();
                _input = null;
                return;
            }

            stage = "CreateMedia";
            _source = MediaSource.CreateFromStream(stream, stream.ContentType);
            _player = new MediaPlayer { AutoPlay = false };
            stage = "CommandManager";
            _player.CommandManager.IsEnabled = false;
            var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var queue = DispatcherQueue;
            _player.MediaOpened += (_, _) => opened.TrySetResult();
            _player.MediaFailed += (player, args) =>
            {
                var failure = new PlaybackFailure(args.Error, args.ExtendedErrorCode);
                if (!opened.TrySetException(failure) &&
                    !queue.TryEnqueue(() => { if (!_closed && ReferenceEquals(player, _player)) ShowFailure(failure.Code, failure.CannotCreateSink); }))
                    WindowsRuntimeLog.Write(WindowsLogLevel.Error, "FilePreview", failure.Code);
            };
            stage = "OpenMedia";
            _player.Source = _source;
            await opened.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (_player is null) return; // A decoder error already replaced the controls.
            stage = "AttachControls";
            _controls = new MediaPlayerElement { AreTransportControlsEnabled = true, AutoPlay = false };
            _controls.SetMediaPlayer(_player);
            _body.Children.Clear();
            _body.Children.Add(_controls);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            if (!_closed)
            {
                if (failure is PlaybackFailure media)
                    ShowFailure(media.Code, media.CannotCreateSink);
                else
                    ShowFailure($"{stage} {failure.GetType().Name} 0x{failure.HResult:x8}");
            }
        }
        finally { _loading = null; }
    }

    private sealed class PlaybackFailure(MediaPlayerError error, Exception? inner) : Exception(error.ToString(), inner)
    {
        private const int MfCannotCreateSink = unchecked((int)0xC00D36FA);
        internal string Code { get; } = $"MediaFailed {error} 0x{inner?.HResult ?? 0:x8}";
        internal bool CannotCreateSink => InnerException?.HResult == MfCannotCreateSink;
    }

    private void ShowFailure(string code, bool cannotCreateSink = false)
    {
        FailureCode = code;
        WindowsRuntimeLog.Write(WindowsLogLevel.Error, "FilePreview", code);
        ReleaseMedia();
        var text = cannotCreateSink && Item.MediaKind == DraftMediaKind.Audio ? _outputError : _error;
        _body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24) });
    }

    private void ReleaseMedia()
    {
        _body.Children.Clear();
        _controls?.SetMediaPlayer(null);
        _controls = null;
        _player?.Dispose();
        _player = null;
        _source?.Dispose();
        _source = null;
        _input?.Dispose();
        _input = null;
    }
}
