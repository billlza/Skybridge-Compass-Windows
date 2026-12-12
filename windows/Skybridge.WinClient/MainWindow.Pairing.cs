using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient;

public sealed partial class MainWindow
{
    private async Task<WebRtcComparison> CompareWebRtcPairingAsync(string device, string digits, CancellationToken token)
    {
        var result = await _dialogs.ShowAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            RestoreMainWindow();
            var body = new StackPanel { Spacing = 12 };
            var code = new TextBlock { Text = digits, FontSize = 32, IsTextSelectionEnabled = true };
            AutomationProperties.SetAutomationId(code, "Skybridge.WebRtcPairing.SasCode");
            body.Children.Add(new TextBlock { Text = device, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(code);
            body.Children.Add(new TextBlock { Text = RemoteControlText("WebRtcPairingCompare"), TextWrapping = TextWrapping.Wrap });
            var dialog = new ContentDialog
            {
                XamlRoot = RootShell.XamlRoot, Title = RemoteControlText("LanPairingTitle"), Content = body,
                PrimaryButtonText = RemoteControlText("WebRtcPairingRemember"), SecondaryButtonText = RemoteControlText("WebRtcPairingOnce"),
                CloseButtonText = RemoteControlText("WebRtcPairingMismatch"), DefaultButton = ContentDialogButton.Close
            };
            return new NativeWindowDialog(dialog);
        }, token).ConfigureAwait(false);
        return result switch { WindowDialogResult.Primary => WebRtcComparison.Remember,
            WindowDialogResult.Secondary => WebRtcComparison.AllowOnce, _ => WebRtcComparison.Reject };
    }

    private sealed class NativePairingApproval(MainWindow window, bool filesOnly = false) : ILanPibApprovalPresenter
    {
        // Keep the comparison visible across the two short connections without
        // owning a modal slot. Dismissing it cannot approve or remember a peer.
        public Task ShowCodeAsync(LanPibApprovalRequest request, CancellationToken token)
        {
            var removed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!window.DispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await ShowOnWindowAsync(request, token);
                    removed.TrySetResult();
                }
                catch (Exception error) { removed.TrySetException(error); }
            })) throw new InvalidOperationException("The window cannot display the pairing code.");
            return removed.Task;
        }

        private async Task ShowOnWindowAsync(LanPibApprovalRequest request, CancellationToken token)
        {
            request.RequireCurrent();
            var host = window.PairingCodeHost.Children;
            if (host.Count != 0) return;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var body = new StackPanel { Spacing = 4 };
            var code = new TextBlock { Text = request.SasCode, FontSize = 32 };
            AutomationProperties.SetAutomationId(code, "Skybridge.Pairing.PreviewCode");
            body.Children.Add(code);
            body.Children.Add(new TextBlock { Text = request.Request.RequesterDeviceId, TextWrapping = TextWrapping.Wrap });
            var preview = new InfoBar
            {
                Title = window.RemoteControlText("LanPairingPreviewTitle"),
                Message = window.RemoteControlText("LanPairingPreviewDetail"),
                Content = body, Margin = new Thickness(24, 8, 24, 0), IsClosable = true
            };
            AutomationProperties.SetAutomationId(preview, "Skybridge.Pairing.Preview");
            preview.Closed += (_, _) => closed.TrySetResult();
            request.RequireCurrent();
            host.Add(preview);
            try
            {
                preview.IsOpen = true;
                await closed.Task.WaitAsync(token);
            }
            finally
            {
                // Remove only this transaction, including on listener shutdown.
                host.Remove(preview);
            }
        }

        public async Task<bool> ShowAsync(LanPibApprovalRequest request, CancellationToken token)
        {
            return await window._dialogs.ShowAsync(() =>
            {
                request.RequireCurrent(); window.RestoreMainWindow();
                var content = new StackPanel { Spacing = 12 };
                var code = new TextBlock { Text = request.SasCode, FontSize = 32, IsTextSelectionEnabled = true };
                AutomationProperties.SetAutomationId(code, "Skybridge.Pairing.SasCode");
                content.Children.Add(code);
                content.Children.Add(new TextBlock
                {
                    Text = window.RemoteControlText(filesOnly ? "WebRtcPairingCompare" : "LanPairingCompare"),
                    TextWrapping = TextWrapping.Wrap
                });
                var identity = new TextBlock
                {
                    Text = request.Request.RequesterDeviceId + "\n" + request.Request.RequesterProtocolIdentityFingerprint,
                    TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
                };
                if (filesOnly) content.Children.Add(new Expander { Header = window.RemoteControlText("FileReceiveIdentityDetails"), Content = identity });
                else content.Children.Add(identity);
                content.Children.Add(new TextBlock
                {
                    Text = window.RemoteControlText(filesOnly ? "FileReceivePairDetail" : "LanPairingSaveDetail"),
                    TextWrapping = TextWrapping.Wrap
                });
                var dialog = new ContentDialog
                {
                    XamlRoot = window.RootShell.XamlRoot, Title = window.RemoteControlText("LanPairingTitle"), Content = content,
                    PrimaryButtonText = window.RemoteControlText("LanPairingSave"),
                    CloseButtonText = window.RemoteControlText(filesOnly ? "WebRtcPairingMismatch" : "LanPairingReject"), DefaultButton = ContentDialogButton.Close
                };
                AutomationProperties.SetAutomationId(dialog, "Skybridge.Pairing.Approval");
                return new NativeWindowDialog(dialog);
            }, token).ConfigureAwait(false) == WindowDialogResult.Primary;
        }
    }
}
