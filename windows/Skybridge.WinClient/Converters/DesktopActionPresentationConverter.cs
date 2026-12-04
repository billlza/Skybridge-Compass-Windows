using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.Windows.ApplicationModel.Resources;
using Skybridge.WinClient.ViewModels;

namespace Skybridge.WinClient.Converters;

public sealed class DesktopActionPresentationConverter : IValueConverter
{
    private readonly ResourceLoader _resources = new();

    public object Convert(object value, Type targetType, object parameter, string language)
    {
        if (parameter is "Style")
        {
            var primary = value is "SelectFiles" or "RecommendedConnect" or "StartScan" or "StopScan";
            return Application.Current.Resources[primary ? "DesktopWorkspacePrimaryAction" : "DesktopWorkspaceQuietAction"];
        }

        if (value is not WorkspaceActionItemView action) return string.Empty;
        var title = _resources.GetString("DesktopAction" + action.Key);
        if (string.IsNullOrEmpty(title)) return action.Title;
        return action.ExtendedSearchSeconds is { } seconds
            ? string.Format(System.Globalization.CultureInfo.CurrentCulture, title, seconds)
            : title;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
