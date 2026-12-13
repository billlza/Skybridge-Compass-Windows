using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.RemoteControl;
using Windows.System;
using CoreVirtualKeyStates = Windows.UI.Core.CoreVirtualKeyStates;

namespace Skybridge.WinClient.RemoteControl;

public sealed partial class AdvancedViewerWindow : Window
{
    private readonly AdvancedProtocol _protocol;
    private readonly Func<string, string> _text;
    private Action? _stop;
    private AdvancedRemoteSession? _connection;
    private bool _closed, _applicationCursor;
    private WriteableBitmap? _bitmap;
    private RemotePictureStats? _stats;
    private long _lastPicture;
    private readonly DispatcherTimer _refreshStats = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly HashSet<uint> _down = [];
    private readonly Func<DesktopPointerPreferences> _readPointerPreferences;
    private readonly RemotePointerGain _gain = new();
    private readonly RemoteWheel _wheel = new();
    private DesktopPointerPreferences _pointer;
    private byte _buttons;
    private ushort _x, _y, _cols = 96, _rows = 28;
    private string? _inputError;
    private char? _highSurrogate;

    internal AdvancedViewerWindow(string name, AdvancedProtocol protocol, Func<string, string> text, Action stop,
        Func<DesktopPointerPreferences> readPointerPreferences)
    {
        _readPointerPreferences = readPointerPreferences;
        _protocol = protocol;
        _text = text;
        _stop = stop;
        InitializeComponent();
        Title = NameText.Text = name;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "SkyBridgeCompass.ico"));
        StatusText.Text = text("ManualStarting");
        End.Content = text("UsbDisconnect");
        Expand.Content = text("ManualFullScreen");
        ShowStats.Content = text("ManualStats");
        _refreshStats.Tick += (_, _) => RefreshStatistics();
        Surface.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(KeyDown), true);
        Surface.AddHandler(UIElement.KeyUpEvent, new KeyEventHandler(KeyUp), true);
        Surface.CharacterReceived += Characters;
        Surface.SizeChanged += (_, _) => ResizeTerminal();
        Surface.LostFocus += (_, _) => Release();
        Surface.PointerPressed += PointerDown;
        Surface.PointerReleased += PointerUp;
        Surface.PointerMoved += (_, args) => Pointer(args, false);
        Surface.PointerWheelChanged += Wheel;
        Surface.PointerCaptureLost += (_, _) => Release();
        Activated += (_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) Release(); };
        Closed += (_, _) =>
        {
            _closed = true;
            ClearStatistics();
            _connection = null;
            _stop?.Invoke();
            _stop = null;
        };
    }

    internal void Connected(AdvancedRemoteSession connection)
    {
        if (_closed) { connection.Stop(); return; }
        _connection = connection;
        Waiting.IsActive = false;
        if (_protocol is AdvancedProtocol.Camera or AdvancedProtocol.Vnc) ShowStats.Visibility = Visibility.Visible;
        StatusText.Text = _text(_protocol == AdvancedProtocol.Camera ? "ManualViewOnly" : "ManualInteractive");
        Surface.IsEnabled = _protocol != AdvancedProtocol.Camera;
        if (Surface.IsEnabled) Surface.Focus(FocusState.Programmatic);
        if (_protocol == AdvancedProtocol.Ssh)
        {
            Terminal.Visibility = Visibility.Visible;
            ResizeTerminal();
        }
    }

    internal void Present(RemoteDisplayEvent update)
    {
        if (_closed || _connection is null) return;
        if (update.Lines is { } lines)
        {
            _applicationCursor = update.ApplicationCursor;
            if (!update.HideCursor)
            {
                var line = lines[update.Row].PadRight(update.Column);
                var column = update.Column;
                if (column < line.Length && char.IsLowSurrogate(line[column]) && column > 0) column--;
                lines[update.Row] = line.Insert(column, "▏");
            }
            Terminal.Text = string.Join("\n", lines);
            return;
        }
        if (_bitmap is null || _bitmap.PixelWidth != update.Width || _bitmap.PixelHeight != update.Height)
        {
            _gain.Reset();
            _wheel.Reset();
            _bitmap = new WriteableBitmap(update.Width, update.Height);
            Picture.Source = _bitmap;
        }
        using (var output = _bitmap.PixelBuffer.AsStream()) output.Write(update.Pixels.Span);
        _bitmap.Invalidate();
        var changed = !Nullable.Equals(_stats, update.Stats);
        _stats = update.Stats;
        _lastPicture = Stopwatch.GetTimestamp();
        if (changed && ShowStats.IsChecked == true) RefreshStatistics();
    }

    internal string? StatisticsText()
    {
        if (_closed || _connection is null || _stats is not { } sample || _bitmap is null ||
            Stopwatch.GetElapsedTime(_lastPicture) > TimeSpan.FromSeconds(3)) return null;
        var info = $"{_bitmap.PixelWidth} × {_bitmap.PixelHeight} · {sample.Bitrate}\n" +
            $"{_text("ManualInterval")} {sample.FrameMilliseconds:F1} ms";
        if (_protocol == AdvancedProtocol.Camera) info += $" · {_text("ManualDecode")} {sample.DecodeMilliseconds:F2} ms";
        return info;
    }

    private void ToggleStatistics(object sender, RoutedEventArgs args)
    {
        _refreshStats.Stop();
        if (ShowStats.IsChecked == true && _connection != null && !_closed)
        {
            RefreshStatistics();
            StatsPanel.Visibility = Visibility.Visible;
            _refreshStats.Start();
        }
        else StatsPanel.Visibility = Visibility.Collapsed;
        if (!_closed && Surface.IsEnabled) Surface.Focus(FocusState.Programmatic);
    }

    private void RefreshStatistics()
    {
        if (_closed || _connection is null || ShowStats.IsChecked != true) return;
        var text = StatisticsText() ?? _text("ManualWaitingFrames");
        if (StatsText.Text != text) StatsText.Text = text;
    }

    private void ClearStatistics()
    {
        _refreshStats.Stop();
        _stats = null;
        if (_closed) return;
        ShowStats.Visibility = StatsPanel.Visibility = Visibility.Collapsed;
        StatsText.Text = "";
    }

    internal async Task<bool> ConfirmHostAsync(string host, ushort port, string pin, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dialog = new ContentDialog
        {
            XamlRoot = ViewerRoot.XamlRoot, Title = _text("ManualCheckKey"),
            Content = new TextBlock { Text = $"{host} · {port}\n\n{pin}\n\n{_text("ManualCheckKeyBody")}",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = _text("ManualTrust"), CloseButtonText = _text("FileTransferLiveCancel"),
            DefaultButton = ContentDialogButton.Close
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(55));
        var result = await dialog.ShowAsync().AsTask(timeout.Token);
        return result == ContentDialogResult.Primary && !_closed;
    }

    internal void Finish(string status)
    {
        _stop = null;
        _connection = null;
        if (_closed) return;
        ClearStatistics();
        Waiting.IsActive = false;
        Surface.IsEnabled = false;
        StatusText.Text = _inputError ?? status;
        End.Content = _text("ManualClose");
        Terminal.Text = "";
        Picture.Source = null;
        _bitmap = null;
    }

    internal void CloseIfOpen() { if (!_closed) Close(); }
    private void EndClicked(object sender, RoutedEventArgs args) => CloseIfOpen();
    private void ToggleFullScreen(object sender, RoutedEventArgs args)
    {
        bool enter = AppWindow.Presenter.Kind != AppWindowPresenterKind.FullScreen;
        AppWindow.SetPresenter(enter ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        Expand.Content = _text(enter ? "ManualWindow" : "ManualFullScreen");
        if (Surface.IsEnabled) Surface.Focus(FocusState.Programmatic);
    }

    private void Interact(Action<AdvancedRemoteSession> command)
    {
        if (_closed || _connection is not { } connection || _protocol == AdvancedProtocol.Camera) return;
        try { command(connection); }
        catch (Exception error)
        {
            _inputError = StatusText.Text = error.Message;
            _connection = null;
            _stop?.Invoke();
        }
    }

    private void ResizeTerminal()
    {
        if (_protocol != AdvancedProtocol.Ssh || _connection is null || Surface.ActualWidth < 40 || Surface.ActualHeight < 40) return;
        var cols = (ushort)Math.Clamp(Math.Floor((Surface.ActualWidth - 28) / 8.35), 40, 240);
        var rows = (ushort)Math.Clamp(Math.Floor((Surface.ActualHeight - 28) / 19), 10, 100);
        if (cols == _cols && rows == _rows) return;
        _cols = cols;
        _rows = rows;
        Interact(client => client.Resize(cols, rows));
    }

    private void Release()
    {
        if (_protocol != AdvancedProtocol.Vnc) return;
        foreach (var key in _down) Interact(client => client.Key(false, key));
        _down.Clear();
        if (_buttons != 0) Interact(client => client.Pointer(_x, _y, 0));
        _buttons = 0;
        _gain.Reset();
        _wheel.Reset();
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void Characters(UIElement sender, CharacterReceivedRoutedEventArgs args)
    {
        if (_connection is null || Down(VirtualKey.Control) || _protocol == AdvancedProtocol.Camera) return;
        var character = args.Character;
        if (char.IsControl(character)) return;
        args.Handled = true;
        if (char.IsHighSurrogate(character)) { _highSurrogate = character; return; }
        string data = char.IsLowSurrogate(character) && _highSurrogate is { } hi
            ? new string(new[] { hi, character }) : character.ToString();
        _highSurrogate = null;
        if (data.Length == 1 && char.IsSurrogate(character)) return;
        if (_protocol == AdvancedProtocol.Ssh) Interact(client => client.Type(data));
        else
        {
            uint scalar = (uint)char.ConvertToUtf32(data, 0);
            uint sym = scalar <= 255 ? scalar : 0x01000000 | scalar;
            Interact(client => { client.Key(true, sym); client.Key(false, sym); });
        }
    }

    private void KeyDown(object sender, KeyRoutedEventArgs args) => Key(args, true);
    private void KeyUp(object sender, KeyRoutedEventArgs args) => Key(args, false);
    private void Key(KeyRoutedEventArgs args, bool down)
    {
        if (_connection is null || _protocol == AdvancedProtocol.Camera) return;
        uint key = (uint)args.Key;
        bool control = Down(VirtualKey.Control);
        if (_protocol == AdvancedProtocol.Ssh)
        {
            string prefix = _applicationCursor ? "\x1bO" : "\x1b[";
            string? value = key switch
            {
                8 => "\x7f", 9 => "\t", 13 => "\r", 27 => "\x1b", 33 => "\x1b[5~", 34 => "\x1b[6~",
                35 => prefix + "F", 36 => prefix + "H", 37 => prefix + "D", 38 => prefix + "A",
                39 => prefix + "C", 40 => prefix + "B", 45 => "\x1b[2~", 46 => "\x1b[3~",
                >= 65 and <= 90 when control => ((char)(key - 64)).ToString(),
                >= 112 and <= 115 => "\x1bO" + (char)('P' + key - 112),
                >= 116 and <= 123 => $"\x1b[{new[] {15, 17, 18, 19, 20, 21, 23, 24}[key-116]}~",
                _ => null
            };
            if (value is not null) { args.Handled = true; if (down) Interact(client => client.Type(value)); }
            return;
        }
        uint sym = key switch
        {
            8 => 0xff08, 9 => 0xff09, 13 => 0xff0d, 16 or 160 => 0xffe1, 161 => 0xffe2,
            17 or 162 => 0xffe3, 163 => 0xffe4, 18 or 164 => 0xffe9, 165 => 0xffea,
            27 => 0xff1b, 33 => 0xff55, 34 => 0xff56, 35 => 0xff57, 36 => 0xff50,
            37 => 0xff51, 38 => 0xff52, 39 => 0xff53, 40 => 0xff54, 45 => 0xff63, 46 => 0xffff,
            >= 112 and <= 123 => 0xffbe + key - 112,
            >= 65 and <= 90 when control || _down.Contains(key + 32) => key + 32, _ => 0
        };
        if (sym == 0) return;
        args.Handled = true;
        if (down ? _down.Add(sym) : _down.Remove(sym)) Interact(client => client.Key(down, sym));
    }

    private void PointerDown(object sender, PointerRoutedEventArgs args)
    {
        Surface.Focus(FocusState.Pointer);
        if (Pointer(args, true)) Surface.CapturePointer(args.Pointer);
    }
    private void PointerUp(object sender, PointerRoutedEventArgs args)
    {
        if (Pointer(args, true) && _buttons == 0) Surface.ReleasePointerCapture(args.Pointer);
    }
    private void Wheel(object sender, PointerRoutedEventArgs args)
    {
        if (!Pointer(args, true)) return;
        var props = args.GetCurrentPoint(Surface).Properties;
        int steps = _wheel.Steps(args.Pointer.PointerId, props.IsHorizontalMouseWheel, props.MouseWheelDelta, _pointer);
        if (steps == 0) return;
        byte bit = (byte)(props.IsHorizontalMouseWheel ? (steps > 0 ? 64 : 32) : (steps > 0 ? 8 : 16));
        Interact(client =>
        {
            for (int i = 0; i < Math.Abs(steps); i++)
            {
                client.Pointer(_x, _y, (byte)(_buttons | bit));
                client.Pointer(_x, _y, _buttons);
            }
        });
    }
    private bool Pointer(PointerRoutedEventArgs args, bool force)
    {
        if (_protocol != AdvancedProtocol.Vnc || _bitmap is null || _connection is null) return false;
        var point = args.GetCurrentPoint(Surface);
        double scale = Math.Min(Surface.ActualWidth / _bitmap.PixelWidth, Surface.ActualHeight / _bitmap.PixelHeight);
        if (scale <= 0) return false;
        double px = (point.Position.X - (Surface.ActualWidth - _bitmap.PixelWidth * scale) / 2) / scale;
        double py = (point.Position.Y - (Surface.ActualHeight - _bitmap.PixelHeight * scale) / 2) / scale;
        if (!double.IsFinite(px) || !double.IsFinite(py)) return false;
        if (_buttons == 0 && (px < 0 || py < 0 || px >= _bitmap.PixelWidth || py >= _bitmap.PixelHeight))
        {
            _gain.Reset();
            return false;
        }
        DesktopPointerPreferences preferences;
        try { preferences = _readPointerPreferences(); }
        catch (Exception error) when (error is InvalidDataException or ObjectDisposedException)
        {
            _inputError = StatusText.Text = error.Message;
            _connection = null;
            _stop?.Invoke();
            return false;
        }
        if (preferences != _pointer)
        {
            _gain.Reset();
            _wheel.Reset();
            _pointer = preferences;
        }
        int w = _bitmap.PixelWidth, h = _bitmap.PixelHeight;
        px = Math.Clamp(px, 0, w - 1);
        py = Math.Clamp(py, 0, h - 1);
        if (w >= 2 && h >= 2)
            (px, py) = _gain.Move(args.Pointer.PointerId, (px, py), w, h, preferences.Sensitivity, preferences.Acceleration);
        var x = (ushort)px;
        var y = (ushort)py;
        var p = point.Properties;
        var mask = (byte)((p.IsLeftButtonPressed ? 1 : 0) | (p.IsMiddleButtonPressed ? 2 : 0) | (p.IsRightButtonPressed && preferences.ContextMenu ? 4 : 0));
        if (force || mask != _buttons || x != _x || y != _y) Interact(client => client.Pointer(x, y, mask));
        (_buttons, _x, _y) = (mask, x, y);
        args.Handled = true;
        return true;
    }
}
