using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Skybridge.WinClient.Services.RemoteControl;

namespace Skybridge.WinClient.RemoteControl;

/// Created only in the local approval window. These identifiers never come
/// from the peer and are never copied to another viewer's approval.
internal sealed class SharingDisplayPicker
{
    internal ComboBox Control { get; }
    internal WindowsDesktopDisplay? Selection { get; private set; }

    internal SharingDisplayPicker(WindowsDesktopDisplay[] displays, Func<string, string> text)
    {
        var label = text("RemoteCaptureDisplay");
        Control = new ComboBox
        {
            Header = label,
            HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch,
            ItemsSource = displays.Select(d => $"{d.Name}   {d.Width} × {d.Height}   ({d.Left}, {d.Top})" +
                (d.IsPrimary ? $"   · {text("RemotePrimaryDisplay")}" : "")).ToArray()
        };
        AutomationProperties.SetName(Control, label);
        AutomationProperties.SetAutomationId(Control, "Skybridge.RemoteControl.ShareDisplay");
        Control.SelectionChanged += (_, _) =>
        {
            int index = Control.SelectedIndex;
            Selection = index >= 0 && index < displays.Length ? displays[index] : null;
        };
        Control.SelectedIndex = 0;
    }

    internal WindowsDesktopDisplay RequireSelection() => Selection ??
        throw new InvalidOperationException("Choose the display to share.");
}
