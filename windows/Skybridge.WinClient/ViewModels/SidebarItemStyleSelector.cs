using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Skybridge.WinClient.Services;

namespace Skybridge.WinClient.ViewModels;

/// <summary>
/// The signed Mac window keeps one blue selected row across pages. Feature colour
/// identifies the resting and hovered glyphs. The native presenter handles input and focus.
/// </summary>
public sealed class SidebarItemStyleSelector : StyleSelector
{
    protected override Style SelectStyleCore(object item, DependencyObject container)
    {
        if (container is not NavigationViewItem row)
        {
            throw new InvalidOperationException(
                $"{nameof(SidebarItemStyleSelector)} expects NavigationViewItem containers; got {container?.GetType().Name ?? "null"}.");
        }

        if (item is not FeatureEntry feature)
        {
            throw new InvalidOperationException(
                $"Sidebar items must be {nameof(FeatureEntry)}; got {item?.GetType().Name ?? "null"}.");
        }

        SolidColorBrush accent = FeatureAccentBrushes.Resolve(feature.Id);
        var pill = (SolidColorBrush)Application.Current.Resources["SkyBridgeSidebarSelectionBrush"];

        // Mac pill radius. NavigationViewItem.CornerRadius is template-bound into the stock
        // presenter; the built-in style sets it from ControlCornerRadius (4), and a local value
        // on the container overrides that setter without touching the template.
        row.CornerRadius = PillCornerRadius();

        // Rest state: the glyph inherits this through the presenter; the label paints itself.
        row.Foreground = accent;

        ResourceDictionary overrides = row.Resources;
        overrides["NavigationViewItemBackgroundSelected"] = pill;
        // The Mac's selected pill has no hover or pressed variant.
        overrides["NavigationViewItemBackgroundSelectedPointerOver"] = pill;
        overrides["NavigationViewItemBackgroundSelectedPressed"] = pill;
        // Hovering an unselected row keeps the glyph's colour (the Mac only adds a frosted patch).
        overrides["NavigationViewItemForegroundPointerOver"] = accent;
        overrides["NavigationViewItemForegroundPressed"] = accent;

        return base.SelectStyleCore(item, container);
    }

    private static CornerRadius PillCornerRadius()
    {
        const string key = "SkyBridgeSidebarPillCornerRadius";
        if (Application.Current.Resources.TryGetValue(key, out object? value) && value is CornerRadius radius)
        {
            return radius;
        }

        throw new InvalidOperationException($"App.xaml must define {key} as a CornerRadius.");
    }
}
