using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Skybridge.WinClient;

/// <summary>Keep a single coordinate system for content, pointer input and glass below the signed desktop's minimum width.</summary>
public sealed class DesktopViewportPanel : Panel
{
    // The 1280-point reference window has 8 DIPs of non-client frame on each side.
    private const double ReferenceClientWidth = 1264;
    private readonly ScaleTransform _transform = new();
    public static readonly DependencyProperty DiscoveryStrokeProperty = DependencyProperty.Register(
        nameof(DiscoveryStroke), typeof(double), typeof(DesktopViewportPanel), new PropertyMetadata(1.65d));
    public static readonly DependencyProperty DiscoveryOutlineStrokeProperty = DependencyProperty.Register(
        nameof(DiscoveryOutlineStroke), typeof(double), typeof(DesktopViewportPanel), new PropertyMetadata(1.65d));

    public double ContentScale => _transform.ScaleX;
    public double DiscoveryStroke => (double)GetValue(DiscoveryStrokeProperty);
    public double DiscoveryOutlineStroke => (double)GetValue(DiscoveryOutlineStrokeProperty);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return new Size(0, 0);
        var child = Children[0];
        double scale = Math.Clamp(availableSize.Width / ReferenceClientWidth, 0.75, 1);
        // Keep small vector strokes legible between physical pixels. Layout and hit targets
        // still follow the same uniform scale, including when the window moves between displays.
        double pixelsPerUnit = (XamlRoot?.RasterizationScale ?? 1) * scale;
        double stroke = Math.Max(1.65, 2d / pixelsPerUnit);
        if (DiscoveryStroke != stroke) SetValue(DiscoveryStrokeProperty, stroke);
        // The isolated scan corners and the short account-card strokes are filtered once more when the compact viewport
        // is composited. Keep their strokes optically stable without filling the QR cells.
        double viewfinder = Math.Max(1.65, 2d / (pixelsPerUnit * scale));
        if (DiscoveryOutlineStroke != viewfinder) SetValue(DiscoveryOutlineStrokeProperty, viewfinder);
        _transform.ScaleX = scale;
        _transform.ScaleY = scale;
        if (!ReferenceEquals(child.RenderTransform, _transform)) child.RenderTransform = _transform;
        child.Measure(new Size(availableSize.Width / scale, availableSize.Height / scale));
        return new Size(double.IsFinite(availableSize.Width) ? availableSize.Width : child.DesiredSize.Width * scale,
            double.IsFinite(availableSize.Height) ? availableSize.Height : child.DesiredSize.Height * scale);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count != 0)
            Children[0].Arrange(new Rect(0, 0, finalSize.Width / ContentScale, finalSize.Height / ContentScale));
        return finalSize;
    }
}

/// <summary>Stretch non-virtualized metric cards across the available columns, including incomplete final rows.</summary>
public sealed class MetricColumnsPanel : Panel
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(
        nameof(Columns), typeof(int), typeof(MetricColumnsPanel),
        new PropertyMetadata(4, (o, _) => ((MetricColumnsPanel)o).InvalidateMeasure()));
    public int Columns { get => (int)GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }
    public static readonly DependencyProperty MinimumColumnWidthProperty = DependencyProperty.Register(
        nameof(MinimumColumnWidth), typeof(double), typeof(MetricColumnsPanel),
        new PropertyMetadata(0d, (o, _) => ((MetricColumnsPanel)o).InvalidateMeasure()));
    public double MinimumColumnWidth { get => (double)GetValue(MinimumColumnWidthProperty); set => SetValue(MinimumColumnWidthProperty, value); }
    private const double Gap = 12;

    protected override Size MeasureOverride(Size availableSize) => Layout(availableSize.Width, true);
    protected override Size ArrangeOverride(Size finalSize)
    {
        Layout(finalSize.Width, false);
        return finalSize;
    }

    private Size Layout(double width, bool measure)
    {
        int columns = Math.Max(1, Columns);
        if (Children.Count == 0) return new Size(0, 0);
        if (!double.IsFinite(width))
        {
            double naturalWidth = 0;
            foreach (var child in Children)
            {
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                naturalWidth = Math.Max(naturalWidth, child.DesiredSize.Width);
            }
            width = naturalWidth * columns + Gap * (columns - 1);
        }
        if (MinimumColumnWidth > 0)
            columns = Math.Clamp((int)((width + Gap) / (MinimumColumnWidth + Gap)), 1, Children.Count);
        double cellWidth = Math.Max(0, (width - Gap * (columns - 1)) / columns);
        double y = 0;
        for (int first = 0; first < Children.Count; first += columns)
        {
            int count = Math.Min(columns, Children.Count - first);
            double height = 0;
            for (int i = 0; i < count; ++i)
            {
                var child = Children[first + i];
                if (measure) child.Measure(new Size(cellWidth, double.PositiveInfinity));
                height = Math.Max(height, child.DesiredSize.Height);
            }
            if (!measure)
                for (int i = 0; i < count; ++i)
                    Children[first + i].Arrange(new Rect(i * (cellWidth + Gap), y, cellWidth, height));
            y += height + (first + count < Children.Count ? Gap : 0);
        }
        return new Size(width, y);
    }
}
