using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private void InstallLanShareActions()
    {
        var command = new AsyncRelayCommand(OpenLanShareAsync, () => !_hostShutdownInProgress);
        WorkspaceActionItemView Item(string surface) => new("LanShare" + surface,
            RemoteControlText("DesktopActionLanShare" + surface), "\uE8C8", true,
            RemoteControlText("LanShareHelp"), "Skybridge.LanShare." + surface, command);
        LanShareNearbyAction.Content = Item("Nearby");
        LanShareQrAction.Content = Item("Qr");
    }

    private async Task OpenLanShareAsync()
    {
        if (_hostShutdownInProgress) return;
        try { await ShowLanShareAsync(); }
        catch (Exception error)
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Error, "LanShare", error.GetType().Name);
            if (!_hostShutdownInProgress)
                _notifications.Add(RemoteControlText("LanShareTitle"), RemoteControlText("LanShareChanged"), "\uEA39");
        }
    }

    private async Task ShowLanShareAsync()
    {
        string T(string key) => RemoteControlText(key);
        var owner = ReadFileAccountOwner();
        using var closing = new CancellationTokenSource();
        var token = closing.Token;
        var qr = new Image { Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = false };
        var disclosure = new Expander { Header = T("LanShareDetail"), Content = details, Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var refresh = new Button { Content = T("LanShareRefresh") };
        var copy = new Button { Content = T("LanShareCopy"), IsEnabled = false };
        AutomationProperties.SetAutomationId(qr, "Skybridge.LanShare.Image");
        AutomationProperties.SetName(qr, T("LanShareCode"));
        AutomationProperties.SetAutomationId(copy, "Skybridge.LanShare.Copy");
        AutomationProperties.SetAutomationId(refresh, "Skybridge.LanShare.Refresh");
        AutomationProperties.SetAutomationId(status, "Skybridge.LanShare.Status");
        actions.Children.Add(refresh);
        actions.Children.Add(copy);
        var panel = new StackPanel { Spacing = 12, MinWidth = 312 };
        panel.Children.Add(new TextBlock { Text = T("LanShareHelp"), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(qr);
        panel.Children.Add(disclosure);
        panel.Children.Add(status);
        panel.Children.Add(actions);
        var root = RootShell.XamlRoot ?? throw new InvalidOperationException("No current client window.");
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = T("LanShareTitle"),
            Content = new ScrollViewer { Content = panel, MaxHeight = 510, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            CloseButtonText = T("ManualClose"), DefaultButton = ContentDialogButton.Close
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        LanConnectionInfoPublication? active = null;
        double renderedScale = 0;
        Task operation = Task.CompletedTask;
        bool CurrentOwner() => !_hostShutdownInProgress && !token.IsCancellationRequested &&
            owner is { IsCurrent: true } && ReferenceEquals(owner, ReadFileAccountOwner()) && ReferenceEquals(root, RootShell.XamlRoot);

        void Clear(string reason)
        {
            active = null;
            copy.IsEnabled = false;
            details.Text = "";
            disclosure.Visibility = Visibility.Collapsed;
            qr.Visibility = Visibility.Collapsed;
            qr.Source = null;
            status.Text = reason;
        }

        // Network enumeration and bitmap decoding can finish after sign-out,
        // a listener restart, an adapter switch or a DPI change. Publish only
        // after a second check of the same route and the same account owner.
        async Task UpdateAsync(bool render)
        {
            bool makingImage = false;
            try
            {
                if (!CurrentOwner() || !_remoteControlWorkspace.HasIncomingMain)
                {
                    Clear(T("LanShareNeedsListener"));
                    return;
                }
                if (render)
                {
                    Clear(T("LanShareRead"));
                    refresh.IsEnabled = false;
                }
                var route = render ? _remoteControlWorkspace.PrepareIncomingMainConnectionInfo() : active;
                if (route is null) return;
                var text = await route.ReadCurrentAsync(token);
                if (!CurrentOwner()) throw new InvalidOperationException("Account changed.");
                if (!render)
                {
                    if (text != details.Text || renderedScale != root.RasterizationScale)
                        Clear(T("LanShareChanged"));
                    return;
                }
                makingImage = true;
                var scale = root.RasterizationScale;
                var bitmap = await Task.Run(() => LanDirectQrImage.Render(text, scale), token);
                using var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
                {
                    writer.WriteBytes(bitmap.Png);
                    if (await writer.StoreAsync() != bitmap.Png.Length)
                        throw new IOException("Incomplete QR image.");
                    writer.DetachStream();
                }
                stream.Seek(0);
                var image = new BitmapImage();
                await image.SetSourceAsync(stream);
                if (image.PixelWidth != bitmap.Pixels || image.PixelHeight != bitmap.Pixels)
                    throw new InvalidDataException("Unexpected QR dimensions.");
                makingImage = false;
                if (await route.ReadCurrentAsync(token) != text || !CurrentOwner() || scale != root.RasterizationScale)
                    throw new InvalidOperationException("The current route or window changed.");
                renderedScale = scale;
                qr.Height = qr.Width = bitmap.Pixels / scale;
                qr.Source = image;
                qr.Visibility = Visibility.Visible;
                details.Text = text;
                disclosure.Visibility = Visibility.Visible;
                status.Text = "";
                active = route;
                copy.IsEnabled = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "LanShareRead", error.GetType().Name);
                if (!token.IsCancellationRequested) Clear(T(makingImage ? "LanShareImageFailed" : "LanShareChanged"));
            }
            finally { if (render && !token.IsCancellationRequested) refresh.IsEnabled = true; }
        }

        async Task CopyAsync(LanConnectionInfoPublication route)
        {
            copy.IsEnabled = refresh.IsEnabled = false;
            try
            {
                await route.CopyAsync(text =>
                {
                    if (!CurrentOwner() || active != route || text != details.Text)
                        throw new InvalidOperationException("The selected LAN route expired.");
                    var data = new DataPackage();
                    data.SetText(text);
                    if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                        throw new IOException("The clipboard rejected the LAN route.");
                    return Task.CompletedTask;
                }, token);
                status.Text = T("AudioConnectionCopied");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "LanShareCopy", error.GetType().Name);
                if (!token.IsCancellationRequested) Clear(T("AudioConnectionCopyFailed"));
            }
            finally
            {
                if (!token.IsCancellationRequested)
                {
                    refresh.IsEnabled = true;
                    copy.IsEnabled = active is not null;
                }
            }
        }

        async Task AfterCurrentAsync(Task before, Func<Task> action)
        {
            await before;
            if (!token.IsCancellationRequested) await action();
        }
        void Start(Func<Task> run)
        {
            if (token.IsCancellationRequested) return;
            copy.IsEnabled = refresh.IsEnabled = false;
            operation = AfterCurrentAsync(operation, run);
        }
        void Tick(object? _, object e)
        {
            if (active is null) return;
            if (!CurrentOwner()) Clear(T("LanShareChanged"));
            else if (operation.IsCompletedSuccessfully) operation = UpdateAsync(false);
        }
        void Refresh(object sender, RoutedEventArgs args) => Start(() => UpdateAsync(true));
        void Copy(object sender, RoutedEventArgs args)
        {
            if (active is { } route) Start(() => CopyAsync(route));
        }
        refresh.Click += Refresh;
        copy.Click += Copy;
        timer.Tick += Tick;
        dialog.Opened += (_, _) => { Start(() => UpdateAsync(true)); timer.Start(); };
        dialog.Closing += (_, _) => closing.Cancel();
        try { await dialog.ShowAsync(); }
        finally
        {
            timer.Stop();
            timer.Tick -= Tick;
            refresh.Click -= Refresh;
            copy.Click -= Copy;
            closing.Cancel();
            Clear("");
            await operation;
        }
    }
}
