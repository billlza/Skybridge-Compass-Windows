using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.ViewModels;
using Windows.Media.Capture.Frames;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _qrScan;

    private void CancelQrScan() => _qrScan?.Cancel();

    private void InstallQrActions()
    {
        WorkspaceActionItemView Action(string id, string label, string glyph, Func<Task> run) =>
            new(id, RemoteControlText(label), glyph, true, RemoteControlText(label), "Skybridge.Discovery." + id,
                new AsyncRelayCommand(run, () => !_hostShutdownInProgress));
        ReadQrCamera.Content = Action("QrCamera", "DesktopActionQrCamera", "\uE722", () => ReadQrAsync(true));
        ReadQrFile.Content = Action("QrImage", "DesktopActionQrImage", "\uEB9F", () => ReadQrAsync(false));
        EndQrSession.Content = Action("EndQrSession", "DesktopActionEndQrSession", "\uE711", EndInvitationAsync);
    }

    private async Task ReadQrAsync(bool fromCamera)
    {
        if (_qrScan is not null || _hostShutdownInProgress || !ViewModel.IsDiscoveryQrModeSelected) return;
        string T(string key) => RemoteControlText(key);
        var owner = ReadFileAccountOwner();
        if (owner is not { IsCurrent: true })
        {
            ViewModel.ApplyLiveConnectionCodeStatus(T("ManualSignIn"), false);
            return;
        }
        using var request = new CancellationTokenSource();
        _qrScan = request;
        var token = request.Token;
        bool Current() => !token.IsCancellationRequested && !_hostShutdownInProgress && AppWindow.IsVisible &&
            ViewModel.IsDiscoveryQrModeSelected && ReferenceEquals(owner, ReadFileAccountOwner()) && owner.IsCurrent;
        try
        {
            if (!ViewModel.GenerateQRCodeCommand.CanExecute(null))
            {
                ViewModel.ApplyLiveConnectionCodeStatus(T("QrActionBusy"), false);
                return;
            }
            MediaFrameSourceGroup? camera = null;
            string? file = null;
            if (fromCamera)
            {
                camera = await ChooseQrCameraAsync(token);
                if (camera is null || !Current()) return;
            }
            else
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(AppWindow.Id);
                foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".bmp" })
                    picker.FileTypeFilter.Add(extension);
                var selected = await picker.PickSingleFileAsync().AsTask(token);
                if (selected is null || !Current()) return;
                file = selected.Path;
            }

            string? link = await ReadInvitationAsync(camera, file, token);
            if (!Current() || link is null) return;
            if (!ViewModel.GenerateQRCodeCommand.CanExecute(null))
            {
                ViewModel.ApplyLiveConnectionCodeStatus(T("QrActionBusy"), false);
                return;
            }
            // The camera and dialog are both closed before admission or SAS.
            await ViewModel.ConnectScannedInvitationAsync(link);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Info, "QR", "Scan closed with its window or account.");
        }
        catch (Exception error)
        {
            WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "QR", error.GetType().Name);
            if (Current()) ViewModel.ApplyLiveConnectionCodeStatus(T(QrFailure(error)), false);
        }
        finally { if (ReferenceEquals(request, _qrScan)) _qrScan = null; }
    }

    private static string QrFailure(Exception error) => error switch
    {
        UnauthorizedAccessException => "QrAccessDenied",
        OperationCanceledException => "QrTimeout",
        InvalidDataException => "QrInvalid",
        _ => "QrUnavailable"
    };

    private async Task<MediaFrameSourceGroup?> ChooseQrCameraAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var choices = await QrCapture.CamerasAsync(deadline.Token);
        if (choices.Length == 0)
        {
            ViewModel.ApplyLiveConnectionCodeStatus(RemoteControlText("QrNoCamera"), false);
            return null;
        }
        if (choices.Length == 1) return choices[0];
        var list = new ComboBox
        {
            MinWidth = 240, MaxWidth = 380, ItemsSource = choices.Select(c => c.DisplayName).ToArray(),
            SelectedIndex = 0, Header = RemoteControlText("QrSelectCamera")
        };
        var result = await _dialogs.ShowAsync(() => new NativeWindowDialog(new ContentDialog
        {
            XamlRoot = RootShell.XamlRoot, Title = RemoteControlText("QrCameraTitle"), Content = list,
            CloseButtonText = RemoteControlText("FileTransferLiveCancel"),
            PrimaryButtonText = RemoteControlText("DesktopActionQrCamera"), DefaultButton = ContentDialogButton.Close
        }), token);
        return result == WindowDialogResult.Primary && list.SelectedIndex >= 0 ? choices[list.SelectedIndex] : null;
    }

    private async Task<string?> ReadInvitationAsync(MediaFrameSourceGroup? camera, string? file, CancellationToken token)
    {
        string T(string key) => RemoteControlText(key);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var stop = lifetime.Token;
        var image = new Image { Height = 230, Stretch = Stretch.Uniform, Visibility = Visibility.Collapsed };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = T(camera is null ? "QrReading" : "QrAim") };
        var panel = new StackPanel { Spacing = 12, MaxWidth = 390, Children = { image, status } };
        var dialog = new ContentDialog
        {
            XamlRoot = RootShell.XamlRoot, Title = T(camera is null ? "QrImageTitle" : "QrCameraTitle"),
            Content = panel, IsPrimaryButtonEnabled = false,
            PrimaryButtonText = T("QrConnect"), CloseButtonText = T("FileTransferLiveCancel"),
            DefaultButton = ContentDialogButton.Close
        };
        string? accepted = null;
        Task scan = Task.CompletedTask;
        async Task ReadAsync()
        {
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(TimeSpan.FromSeconds(camera is null ? 15 : 45));
                string link;
                if (camera is not null)
                {
                    using var source = new SoftwareBitmapSource();
                    image.Source = source;
                    image.Visibility = Visibility.Visible;
                    link = await QrCapture.ReadCameraAsync(camera,
                        bitmap => source.SetBitmapAsync(bitmap).AsTask(deadline.Token), deadline.Token);
                }
                else if (file is not null) link = await QrCapture.OpenImageAsync(file, deadline.Token);
                else throw new InvalidOperationException("No QR input selected.");
                deadline.Token.ThrowIfCancellationRequested();
                var invite = CurrentPathQrInvitation.Parse(link, CurrentPathSignalServerClient.DefaultBaseUrl,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                string display = string.Concat(invite.Name.Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format));
                status.Text = $"{T("QrClaim")}\n{display}\n{invite.Fingerprint[..12]}…\n\n{T("QrReview")}";
                accepted = link;
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (Exception error)
            {
                if (!stop.IsCancellationRequested)
                {
                    WindowsRuntimeLog.Write(WindowsLogLevel.Warning, "QR", error.GetType().Name);
                    status.Text = T(QrFailure(error));
                }
            }
            finally
            {
                image.Source = null;
                image.Visibility = Visibility.Collapsed;
            }
        }
        dialog.Opened += (_, _) => scan = ReadAsync();
        dialog.Closing += (_, _) => lifetime.Cancel();
        WindowDialogResult result;
        try { result = await _dialogs.ShowAsync(() => new NativeWindowDialog(dialog), token); }
        finally
        {
            lifetime.Cancel();
            await scan;
        }
        token.ThrowIfCancellationRequested();
        return result == WindowDialogResult.Primary ? accepted : null;
    }
}
