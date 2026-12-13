using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services;
using Skybridge.WinClient.Services.Audio;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.RemoteControl;

public sealed partial class RemoteControlViewerWindow
{
    private async Task<DesktopAudioChoice?> ChooseAudioAsync(RemoteControlViewerAccount account, CancellationToken token)
    {
        var permission = _workspace.RemoteAudioPermission;
        if (permission.IsCancellationRequested) throw new InvalidOperationException(_text("RemoteAudioDisabled"));
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(token, permission);
        var outputs = await AudioOutputCatalog.ReadNativeAsync(owner.Token);
        owner.Token.ThrowIfCancellationRequested();
        if (outputs.Count == 0) throw new InvalidOperationException(_text("AudioReceiveNoOutputs"));

        AudioOutputEndpoint? selected = null;
        bool highFidelity = false;
        var result = await _dialogs.ShowAsync(() =>
        {
            owner.Token.ThrowIfCancellationRequested();
            if (_closing || _currentAccount() != account) throw new InvalidOperationException(_text("WebRtcPeerChanged"));
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock { Text = _text("RemoteSoundPrompt"), TextWrapping = TextWrapping.Wrap });
            var picker = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                PlaceholderText = _text("AudioOutputPicker.PlaceholderText")
            };
            AutomationProperties.SetAutomationId(picker, "Skybridge.RemoteControl.Viewer.Output");
            foreach (var endpoint in outputs)
            {
                var item = new ComboBoxItem { Content = endpoint.DisplayName, Tag = endpoint };
                ToolTipService.SetToolTip(item, endpoint.EndpointId);
                picker.Items.Add(item);
            }
            content.Children.Add(picker);
            var mode = new RadioButtons { MaxColumns = 2 };
            mode.Items.Add(new RadioButton { Content = _text("RemoteSoundLowLatency") });
            mode.Items.Add(new RadioButton { Content = _text("RemoteSoundHighFidelity") });
            mode.SelectedIndex = 0;
            content.Children.Add(mode);
            var dialog = new ContentDialog
            {
                XamlRoot = ViewerRoot.XamlRoot, Title = _text("AudioReceiveOutputLabel"), Content = content,
                PrimaryButtonText = _text("RemoteSoundRequest"), CloseButtonText = _text("AccountDeviceRemoveCancel"),
                IsPrimaryButtonEnabled = false, DefaultButton = ContentDialogButton.Close
            };
            picker.SelectionChanged += (_, _) =>
            {
                selected = (picker.SelectedItem as ComboBoxItem)?.Tag as AudioOutputEndpoint;
                dialog.IsPrimaryButtonEnabled = selected is not null;
            };
            mode.SelectionChanged += (_, _) => highFidelity = mode.SelectedIndex == 1;
            return new MainWindow.NativeWindowDialog(dialog);
        }, owner.Token);
        owner.Token.ThrowIfCancellationRequested();
        if (result != WindowDialogResult.Primary) return null;
        var output = selected ?? throw new InvalidOperationException(_text("AudioOutputPicker.PlaceholderText"));
        return new(highFidelity ? "high-fidelity" : "low-latency", permission,
            () => new WindowsDesktopAudioOutput(output));
    }
}
