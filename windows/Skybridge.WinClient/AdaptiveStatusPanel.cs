using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace Skybridge.WinClient;

public sealed class AdaptiveStatusPanel : Panel
{
    private const double Gap = 8;
    private const double MetricWidth = 200;

    public static readonly DependencyProperty IsMetricProperty = DependencyProperty.RegisterAttached(
        "IsMetric", typeof(bool), typeof(AdaptiveStatusPanel), new PropertyMetadata(false));

    public static bool GetIsMetric(DependencyObject element) => (bool)element.GetValue(IsMetricProperty);
    public static void SetIsMetric(DependencyObject element, bool value) => element.SetValue(IsMetricProperty, value);

    protected override Size MeasureOverride(Size availableSize)
    {
        int visible = 0, metrics = 0;
        double fixedWidth = 0, height = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            visible++;
            if (GetIsMetric(child)) { metrics++; continue; }
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            fixedWidth += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }

        fixedWidth += Math.Max(visible - 1, 0) * Gap;
        double width = metrics == 0 ? 0 : Math.Clamp((availableSize.Width - fixedWidth) / metrics, 0, MetricWidth);
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed || !GetIsMetric(child)) continue;
            child.Measure(new Size(width, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(fixedWidth + metrics * width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        int visible = 0, metrics = 0;
        double fixedWidth = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            visible++;
            if (GetIsMetric(child)) metrics++;
            else fixedWidth += child.DesiredSize.Width;
        }
        fixedWidth += Math.Max(visible - 1, 0) * Gap;
        double metric = metrics == 0 ? 0 : Math.Clamp((finalSize.Width - fixedWidth) / metrics, 0, MetricWidth);
        double x = Math.Max(0, finalSize.Width - fixedWidth - metrics * metric);
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            double width = GetIsMetric(child) ? metric : child.DesiredSize.Width;
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width + Gap;
        }
        return finalSize;
    }
}
