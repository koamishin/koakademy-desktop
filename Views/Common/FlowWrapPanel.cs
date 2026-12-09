using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace KoAkademyDesktop.Views.Common;

/// <summary>
/// Lightweight horizontal wrapping layout panel (CSS flex-wrap equivalent)
/// for filter chips, badges, inline GWA summaries, and responsive tab lists.
/// </summary>
public sealed class FlowWrapPanel : Panel
{
    public static readonly DependencyProperty HorizontalSpacingProperty = DependencyProperty.Register(
        nameof(HorizontalSpacing),
        typeof(double),
        typeof(FlowWrapPanel),
        new PropertyMetadata(6.0, OnSpacingChanged));

    public static readonly DependencyProperty VerticalSpacingProperty = DependencyProperty.Register(
        nameof(VerticalSpacing),
        typeof(double),
        typeof(FlowWrapPanel),
        new PropertyMetadata(6.0, OnSpacingChanged));

    public double HorizontalSpacing
    {
        get => (double)GetValue(HorizontalSpacingProperty);
        set => SetValue(HorizontalSpacingProperty, value);
    }

    public double VerticalSpacing
    {
        get => (double)GetValue(VerticalSpacingProperty);
        set => SetValue(VerticalSpacingProperty, value);
    }

    private static void OnSpacingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FlowWrapPanel panel)
        {
            panel.InvalidateMeasure();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var maxWidth = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? double.PositiveInfinity
            : availableSize.Width;

        var hSpace = Math.Max(0, HorizontalSpacing);
        var vSpace = Math.Max(0, VerticalSpacing);

        double lineWidth = 0;
        double lineHeight = 0;
        double totalWidth = 0;
        double totalHeight = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Measure(new Size(0, 0));
                continue;
            }

            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            var desired = child.DesiredSize;
            var nextWidth = lineWidth > 0 ? lineWidth + hSpace + desired.Width : desired.Width;

            if (lineWidth > 0 && nextWidth > maxWidth)
            {
                totalWidth = Math.Max(totalWidth, lineWidth);
                totalHeight += lineHeight + vSpace;
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                lineWidth = nextWidth;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        totalWidth = Math.Max(totalWidth, lineWidth);
        totalHeight += lineHeight;

        return new Size(
            double.IsInfinity(availableSize.Width) ? totalWidth : Math.Min(totalWidth, availableSize.Width),
            totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var maxWidth = finalSize.Width > 0 ? finalSize.Width : double.PositiveInfinity;
        var hSpace = Math.Max(0, HorizontalSpacing);
        var vSpace = Math.Max(0, VerticalSpacing);

        var rows = new List<(List<UIElement> Items, double Height)>();
        var currentRow = new List<UIElement>();
        double lineWidth = 0;
        double lineHeight = 0;

        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed)
            {
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }

            var desired = child.DesiredSize;
            var nextWidth = lineWidth > 0 ? lineWidth + hSpace + desired.Width : desired.Width;

            if (currentRow.Count > 0 && nextWidth > maxWidth)
            {
                rows.Add((currentRow, lineHeight));
                currentRow = [child];
                lineWidth = desired.Width;
                lineHeight = desired.Height;
            }
            else
            {
                currentRow.Add(child);
                lineWidth = nextWidth;
                lineHeight = Math.Max(lineHeight, desired.Height);
            }
        }

        if (currentRow.Count > 0)
        {
            rows.Add((currentRow, lineHeight));
        }

        double y = 0;
        foreach (var (items, rowHeight) in rows)
        {
            double x = 0;
            foreach (var child in items)
            {
                var desired = child.DesiredSize;
                var yOffset = Math.Max(0, (rowHeight - desired.Height) / 2.0);
                var width = Math.Min(desired.Width, Math.Max(0, maxWidth - x));
                child.Arrange(new Rect(x, y + yOffset, width, desired.Height));
                x += width + hSpace;
            }
            y += rowHeight + vSpace;
        }

        return new Size(finalSize.Width, Math.Max(0, y > 0 ? y - vSpace : 0));
    }
}
