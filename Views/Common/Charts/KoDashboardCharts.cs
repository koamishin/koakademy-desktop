using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Theming;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

namespace KoAkademyDesktop.Views.Common.Charts;

public sealed record KoProportionSegment(
    string Label,
    double Value,
    double Percent,
    string? FormattedValue = null,
    string? SecondaryText = null);

internal static class KoChartPalette
{
    // Restrained Fluent 2 tiered accent palette (non-neon, calm contrast in both Light and Dark modes).
    private static readonly Color[] LightSeriesColors =
    [
        Color.FromArgb(0xFF, 0xD9, 0x77, 0x06), // Warm KoAkademy Amber
        Color.FromArgb(0xFF, 0x2B, 0x5B, 0x84), // Muted Slate Blue
        Color.FromArgb(0xFF, 0x2C, 0x6E, 0x6B), // Muted Sage Teal
        Color.FromArgb(0xFF, 0x5E, 0x4E, 0x8C), // Muted Slate Violet
        Color.FromArgb(0xFF, 0x2F, 0x6F, 0x4E), // Muted Forest Sage
        Color.FromArgb(0xFF, 0x6B, 0x72, 0x80), // Cool Neutral Slate
    ];

    private static readonly Color[] DarkSeriesColors =
    [
        Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B), // Warm Amber
        Color.FromArgb(0xFF, 0x7F, 0xAE, 0xE0), // Soft Slate Blue
        Color.FromArgb(0xFF, 0x6A, 0xB8, 0xB0), // Soft Sage Teal
        Color.FromArgb(0xFF, 0xA9, 0x9A, 0xD6), // Soft Slate Violet
        Color.FromArgb(0xFF, 0x78, 0xBA, 0x90), // Soft Forest Sage
        Color.FromArgb(0xFF, 0x9C, 0xA3, 0xAF), // Soft Neutral Slate
    ];

    public static Color GetSeriesColor(FrameworkElement scope, int index)
    {
        var palette = scope.ActualTheme == ElementTheme.Dark ? DarkSeriesColors : LightSeriesColors;
        var safeIndex = index < 0 ? 0 : index % palette.Length;
        return palette[safeIndex];
    }

    public static Brush GetToneBrush(FrameworkElement scope, string? tone)
    {
        var key = (tone ?? "accent").Trim().ToLowerInvariant() switch
        {
            "success" => "KoSuccessBrush",
            "warning" => "KoWarningBrush",
            "danger" or "error" => "KoDangerBrush",
            "info" => "KoInfoBrush",
            "neutral" or "muted" => "TextFillColorSecondaryBrush",
            _ => "KoBrandAccentBrush",
        };

        return ThemeBrushHelper.GetBrush(scope, key);
    }

    public static Color ExtractColor(Brush brush, Color fallback) =>
        brush is SolidColorBrush solid ? solid.Color : fallback;

    public static TextBlock CreateTabularText(
        string text,
        double fontSize,
        Brush foreground,
        FontWeight? weight = null,
        string? fontFamily = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = foreground,
            FontWeight = weight ?? FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        if (!string.IsNullOrWhiteSpace(fontFamily))
        {
            tb.FontFamily = new FontFamily(fontFamily);
        }

        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }
}

/// <summary>
/// Native Fluent 2 trend visualization supporting smooth area+line and clean rounded vertical bars,
/// subtle horizontal gridlines, interactive hover tooltips, tabular numerals, and live theme reactivity.
/// </summary>
public sealed partial class KoTrendChartControl : UserControl
{
    private readonly Grid _root;
    private readonly Canvas _plotCanvas;
    private readonly Canvas _axisCanvas;
    private readonly TextBlock _emptyLabel;

    private DashboardTrendPointDto[] _points = [];
    private string _chartMode = "auto";
    private string _valueFormat = "number";
    private string _tone = "accent";
    private string _emptyMessage = "No trend data available for this period.";
    private double _chartHeight = 168;

    public KoTrendChartControl()
    {
        _root = new Grid { RowSpacing = 6 };
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_chartHeight) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(18) });

        _plotCanvas = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _plotCanvas.SizeChanged += (_, _) => Redraw();

        _emptyLabel = new TextBlock
        {
            Text = _emptyMessage,
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };

        _axisCanvas = new Canvas
        {
            Height = 18,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        Grid.SetRow(_plotCanvas, 0);
        Grid.SetRow(_emptyLabel, 0);
        Grid.SetRow(_axisCanvas, 1);

        _root.Children.Add(_plotCanvas);
        _root.Children.Add(_emptyLabel);
        _root.Children.Add(_axisCanvas);

        Content = _root;
        ActualThemeChanged += (_, _) => Redraw();
        Loaded += (_, _) => Redraw();
    }

    public string ChartMode
    {
        get => _chartMode;
        set
        {
            _chartMode = string.IsNullOrWhiteSpace(value) ? "auto" : value.Trim().ToLowerInvariant();
            Redraw();
        }
    }

    public string ValueFormat
    {
        get => _valueFormat;
        set
        {
            _valueFormat = string.IsNullOrWhiteSpace(value) ? "number" : value.Trim().ToLowerInvariant();
            Redraw();
        }
    }

    public string Tone
    {
        get => _tone;
        set
        {
            _tone = string.IsNullOrWhiteSpace(value) ? "accent" : value.Trim().ToLowerInvariant();
            Redraw();
        }
    }

    public string EmptyMessage
    {
        get => _emptyMessage;
        set
        {
            _emptyMessage = string.IsNullOrWhiteSpace(value) ? "No trend data available for this period." : value;
            _emptyLabel.Text = _emptyMessage;
        }
    }

    public double ChartHeight
    {
        get => _chartHeight;
        set
        {
            _chartHeight = Math.Clamp(value, 80, 420);
            _root.RowDefinitions[0].Height = new GridLength(_chartHeight);
            Redraw();
        }
    }

    public void SetPoints(
        IEnumerable<DashboardTrendPointDto>? points,
        string? valueFormat = null,
        string? chartMode = null,
        string? tone = null)
    {
        _points = points?.ToArray() ?? [];
        if (!string.IsNullOrWhiteSpace(valueFormat))
        {
            _valueFormat = valueFormat.Trim().ToLowerInvariant();
        }
        if (!string.IsNullOrWhiteSpace(chartMode))
        {
            _chartMode = chartMode.Trim().ToLowerInvariant();
        }
        if (!string.IsNullOrWhiteSpace(tone))
        {
            _tone = tone.Trim().ToLowerInvariant();
        }

        Redraw();
    }

    private void Redraw()
    {
        _plotCanvas.Children.Clear();
        _axisCanvas.Children.Clear();

        var secondaryInk = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
        _emptyLabel.Foreground = secondaryInk;

        if (_points.Length == 0)
        {
            _emptyLabel.Text = _emptyMessage;
            _emptyLabel.Visibility = Visibility.Visible;
            return;
        }

        _emptyLabel.Visibility = Visibility.Collapsed;

        var width = _plotCanvas.ActualWidth;
        var height = _plotCanvas.ActualHeight;
        if (width < 24 || height < 24)
        {
            return;
        }

        var hairlineBrush = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush");
        var accentBrush = KoChartPalette.GetToneBrush(this, _tone);
        var accentColor = KoChartPalette.ExtractColor(accentBrush, KoChartPalette.GetSeriesColor(this, 0));
        var isDark = ActualTheme == ElementTheme.Dark;

        var useBars = _chartMode == "bar" || (_chartMode == "auto" && _points.Length <= 8);

        var values = new double[_points.Length];
        var minRaw = double.PositiveInfinity;
        var maxRaw = double.NegativeInfinity;
        for (var i = 0; i < _points.Length; i++)
        {
            var v = double.IsFinite(_points[i].Value) ? _points[i].Value : 0.0;
            values[i] = v;
            if (v < minRaw) minRaw = v;
            if (v > maxRaw) maxRaw = v;
        }

        var yMin = useBars ? Math.Min(0.0, minRaw) : (minRaw >= 0 ? 0.0 : minRaw);
        var yMax = maxRaw <= yMin ? yMin + 1.0 : maxRaw * 1.12;
        if (_valueFormat is "percent" or "percentage" or "%" && yMax > 100.0 && maxRaw <= 100.0)
        {
            yMax = 100.0;
        }

        const double topPad = 14.0;
        const double bottomPad = 6.0;
        const double leftPad = 6.0;
        const double rightPad = 6.0;

        var plotWidth = Math.Max(1.0, width - leftPad - rightPad);
        var plotHeight = Math.Max(1.0, height - topPad - bottomPad);
        var plotBottom = topPad + plotHeight;

        // 3 subtle horizontal gridlines (top, middle, baseline) + quiet tabular tick labels
        double[] gridFractions = [0.0, 0.5, 1.0];
        for (var g = 0; g < gridFractions.Length; g++)
        {
            var frac = gridFractions[g];
            var y = topPad + plotHeight * frac;
            var tickValue = yMax - (yMax - yMin) * frac;

            _plotCanvas.Children.Add(new Line
            {
                X1 = leftPad,
                X2 = width - rightPad,
                Y1 = y,
                Y2 = y,
                Stroke = hairlineBrush,
                StrokeThickness = 1,
            });

            var tickLabel = KoChartPalette.CreateTabularText(
                DashboardDeskHelper.FormatCompactMetric(tickValue, _valueFormat),
                fontSize: 10.5,
                foreground: secondaryInk);
            tickLabel.Opacity = 0.78;
            Canvas.SetLeft(tickLabel, leftPad + 2);
            Canvas.SetTop(tickLabel, Math.Max(0, y - 14));
            _plotCanvas.Children.Add(tickLabel);
        }

        var xPositions = new double[_points.Length];

        if (useBars)
        {
            var slotWidth = plotWidth / _points.Length;
            var barWidth = Math.Clamp(slotWidth * 0.54, 8.0, 36.0);
            var barFill = new SolidColorBrush(Color.FromArgb(isDark ? (byte)0xD8 : (byte)0xE6, accentColor.R, accentColor.G, accentColor.B));
            var barHoverFill = new SolidColorBrush(accentColor);

            for (var i = 0; i < _points.Length; i++)
            {
                var cx = leftPad + slotWidth * (i + 0.5);
                xPositions[i] = cx;

                var ratio = Math.Clamp((values[i] - yMin) / (yMax - yMin), 0.0, 1.0);
                var barHeight = Math.Max(values[i] > 0 ? 4.0 : 2.0, plotHeight * ratio);
                var barTop = plotBottom - barHeight;

                var bar = new Border
                {
                    Width = barWidth,
                    Height = barHeight,
                    CornerRadius = new CornerRadius(4, 4, 1, 1),
                    Background = barFill,
                };

                bar.PointerEntered += (_, _) => bar.Background = barHoverFill;
                bar.PointerExited += (_, _) => bar.Background = barFill;
                ToolTipService.SetToolTip(bar, BuildTooltipText(_points[i], _valueFormat));

                Canvas.SetLeft(bar, cx - barWidth / 2.0);
                Canvas.SetTop(bar, barTop);
                _plotCanvas.Children.Add(bar);
            }
        }
        else
        {
            var linePoints = new PointCollection();
            var areaFigure = new PathFigure { IsClosed = true, IsFilled = true };
            var cardBg = ThemeBrushHelper.GetBrush(this, "CardBackgroundFillColorDefaultBrush");

            for (var i = 0; i < _points.Length; i++)
            {
                var x = _points.Length == 1
                    ? leftPad + plotWidth / 2.0
                    : leftPad + plotWidth * i / (_points.Length - 1);
                xPositions[i] = x;

                var ratio = Math.Clamp((values[i] - yMin) / (yMax - yMin), 0.0, 1.0);
                var y = plotBottom - plotHeight * ratio;
                var pt = new Point(x, y);
                linePoints.Add(pt);

                if (i == 0)
                {
                    areaFigure.StartPoint = new Point(x, plotBottom);
                }

                areaFigure.Segments.Add(new LineSegment { Point = pt });
            }

            if (_points.Length > 0 && _chartMode != "line")
            {
                areaFigure.Segments.Add(new LineSegment { Point = new Point(xPositions[^1], plotBottom) });
                var areaGeo = new PathGeometry();
                areaGeo.Figures.Add(areaFigure);

                var gradient = new LinearGradientBrush
                {
                    StartPoint = new Point(0, 0),
                    EndPoint = new Point(0, 1),
                };
                gradient.GradientStops.Add(new GradientStop
                {
                    Color = Color.FromArgb(isDark ? (byte)0x38 : (byte)0x26, accentColor.R, accentColor.G, accentColor.B),
                    Offset = 0.0,
                });
                gradient.GradientStops.Add(new GradientStop
                {
                    Color = Color.FromArgb(0x02, accentColor.R, accentColor.G, accentColor.B),
                    Offset = 1.0,
                });

                _plotCanvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
                {
                    Data = areaGeo,
                    Fill = gradient,
                    IsHitTestVisible = false,
                });
            }

            _plotCanvas.Children.Add(new Polyline
            {
                Points = linePoints,
                Stroke = accentBrush,
                StrokeThickness = 2.0,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                IsHitTestVisible = false,
            });

            var showStaticDots = _points.Length <= 16;
            for (var i = 0; i < _points.Length; i++)
            {
                var pt = linePoints[i];
                var dot = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = accentBrush,
                    Stroke = cardBg,
                    StrokeThickness = 1.5,
                    Opacity = showStaticDots ? 0.92 : 0.01,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var hitTarget = new Grid
                {
                    Width = 18,
                    Height = 18,
                    Background = new SolidColorBrush(Color.FromArgb(0x01, 0, 0, 0)),
                };
                hitTarget.Children.Add(dot);

                var defaultOpacity = showStaticDots ? 0.92 : 0.01;
                hitTarget.PointerEntered += (_, _) =>
                {
                    dot.Width = 9;
                    dot.Height = 9;
                    dot.Opacity = 1.0;
                };
                hitTarget.PointerExited += (_, _) =>
                {
                    dot.Width = 6;
                    dot.Height = 6;
                    dot.Opacity = defaultOpacity;
                };

                ToolTipService.SetToolTip(hitTarget, BuildTooltipText(_points[i], _valueFormat));
                Canvas.SetLeft(hitTarget, pt.X - 9);
                Canvas.SetTop(hitTarget, pt.Y - 9);
                _plotCanvas.Children.Add(hitTarget);
            }
        }

        // Bottom X-axis labels (thinned to avoid collisions)
        var maxLabels = Math.Max(2, (int)Math.Floor(plotWidth / 58.0));
        var step = _points.Length <= maxLabels ? 1 : (int)Math.Ceiling((double)(_points.Length - 1) / (maxLabels - 1));
        for (var i = 0; i < _points.Length; i++)
        {
            var isLast = i == _points.Length - 1;
            if (i % step != 0 && !isLast)
            {
                continue;
            }

            if (isLast && i > 0 && (i % step != 0) && (xPositions[i] - xPositions[i - (i % step)] < 44))
            {
                continue;
            }

            var labelText = _points[i].DisplayLabel;
            if (string.IsNullOrWhiteSpace(labelText))
            {
                continue;
            }

            var lbl = KoChartPalette.CreateTabularText(labelText, 10.5, secondaryInk);
            lbl.Width = 56;
            lbl.TextAlignment = i == 0
                ? TextAlignment.Left
                : (isLast ? TextAlignment.Right : TextAlignment.Center);

            var left = i == 0
                ? Math.Max(0, xPositions[i] - 4)
                : (isLast ? Math.Max(0, xPositions[i] - 52) : Math.Clamp(xPositions[i] - 28, 0, Math.Max(0, width - 56)));

            Canvas.SetLeft(lbl, left);
            Canvas.SetTop(lbl, 0);
            _axisCanvas.Children.Add(lbl);
        }
    }

    private static string BuildTooltipText(DashboardTrendPointDto point, string format)
    {
        var label = !string.IsNullOrWhiteSpace(point.Label) ? point.Label : (point.Date ?? "Period");
        var formatted = DashboardDeskHelper.FormatCompactMetric(point.Value, format);
        if (point.SecondaryValue is { } secondary)
        {
            return $"{label}\n{formatted} ({secondary.ToString("N0", CultureInfo.InvariantCulture)} items)";
        }
        return $"{label}\n{formatted}";
    }
}

/// <summary>
/// Native Fluent 2 segmented 8px proportion bar with compact breakdown legend rows showing
/// restrained palette dot, label, count/amount, and right-aligned tabular percentage.
/// </summary>
public sealed partial class KoProportionBarControl : UserControl
{
    private readonly StackPanel _root;
    private readonly Border _barTrack;
    private readonly Grid _barGrid;
    private readonly StackPanel _legendPanel;
    private readonly TextBlock _emptyLabel;

    private KoProportionSegment[] _segments = [];
    private string _valueFormat = "number";
    private string _emptyMessage = "No breakdown data available.";
    private int _maxLegendRows = 6;

    public KoProportionBarControl()
    {
        _barGrid = new Grid { ColumnSpacing = 2 };
        _barTrack = new Border
        {
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Child = _barGrid,
        };

        _legendPanel = new StackPanel { Spacing = 7 };

        _emptyLabel = new TextBlock
        {
            Text = _emptyMessage,
            FontSize = 12,
            Visibility = Visibility.Collapsed,
        };

        _root = new StackPanel { Spacing = 10 };
        _root.Children.Add(_barTrack);
        _root.Children.Add(_legendPanel);
        _root.Children.Add(_emptyLabel);

        Content = _root;
        ActualThemeChanged += (_, _) => Redraw();
        Loaded += (_, _) => Redraw();
    }

    public string ValueFormat
    {
        get => _valueFormat;
        set
        {
            _valueFormat = string.IsNullOrWhiteSpace(value) ? "number" : value.Trim().ToLowerInvariant();
            Redraw();
        }
    }

    public string EmptyMessage
    {
        get => _emptyMessage;
        set
        {
            _emptyMessage = string.IsNullOrWhiteSpace(value) ? "No breakdown data available." : value;
            _emptyLabel.Text = _emptyMessage;
        }
    }

    public int MaxLegendRows
    {
        get => _maxLegendRows;
        set
        {
            _maxLegendRows = Math.Clamp(value, 1, 12);
            Redraw();
        }
    }

    public void SetSegments(IEnumerable<KoProportionSegment>? segments, string? valueFormat = null)
    {
        _segments = segments?.ToArray() ?? [];
        if (!string.IsNullOrWhiteSpace(valueFormat))
        {
            _valueFormat = valueFormat.Trim().ToLowerInvariant();
        }
        Redraw();
    }

    public void SetBreakdownItems(IEnumerable<DashboardBreakdownItemDto>? items, string? valueFormat = null)
    {
        if (items is null)
        {
            SetSegments([]);
            return;
        }

        var fmt = string.IsNullOrWhiteSpace(valueFormat) ? "number" : valueFormat.Trim().ToLowerInvariant();
        var mapped = items.Select(item =>
        {
            var value = item.Volume ?? item.Count;
            var formatted = item.Volume.HasValue
                ? DashboardDeskHelper.FormatCompactMetric(item.Volume.Value, "currency")
                : item.Count.ToString("N0", CultureInfo.InvariantCulture);
            return new KoProportionSegment(item.Label, value, item.Percent, formatted);
        });
        SetSegments(mapped, fmt);
    }

    public void SetTransactionItems(IEnumerable<TransactionBreakdownItemDto>? items, string? valueFormat = "currency")
    {
        if (items is null)
        {
            SetSegments([]);
            return;
        }

        var mapped = items.Select(item => new KoProportionSegment(
            item.Label,
            item.Amount > 0 ? item.Amount : item.Count,
            item.Percent,
            DashboardDeskHelper.FormatCompactMetric(item.Amount, "currency"),
            $"{item.Count:N0}"));
        SetSegments(mapped, valueFormat);
    }

    public void SetTransactionMethods(IEnumerable<TransactionMethodBreakdownDto>? items)
    {
        if (items is null)
        {
            SetSegments([]);
            return;
        }

        var mapped = items.Select(item => new KoProportionSegment(
            item.DisplayLabel,
            item.Amount > 0 ? item.Amount : item.Count,
            item.Percent,
            DashboardDeskHelper.FormatCompactMetric(item.Amount, "currency"),
            $"{item.Count:N0}"));
        SetSegments(mapped, "currency");
    }

    public void SetTransactionPrograms(IEnumerable<TransactionProgramBreakdownDto>? items)
    {
        if (items is null)
        {
            SetSegments([]);
            return;
        }

        var mapped = items.Select(item => new KoProportionSegment(
            item.DisplayLabel,
            item.Amount > 0 ? item.Amount : item.Count,
            item.Percent,
            DashboardDeskHelper.FormatCompactMetric(item.Amount, "currency"),
            $"{item.Count:N0}"));
        SetSegments(mapped, "currency");
    }

    public void SetPlatformUsage(IEnumerable<DashboardPlatformUsageDto>? items)
    {
        if (items is null)
        {
            SetSegments([]);
            return;
        }

        var mapped = items.Select(item => new KoProportionSegment(
            item.Platform,
            item.Count,
            item.Percent,
            item.Count.ToString("N0", CultureInfo.InvariantCulture)));
        SetSegments(mapped, "number");
    }

    private void Redraw()
    {
        _barGrid.Children.Clear();
        _barGrid.ColumnDefinitions.Clear();
        _legendPanel.Children.Clear();

        var primaryInk = ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush");
        var secondaryInk = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
        _barTrack.Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");
        _emptyLabel.Foreground = secondaryInk;

        if (_segments.Length == 0)
        {
            _barTrack.Visibility = Visibility.Collapsed;
            _legendPanel.Visibility = Visibility.Collapsed;
            _emptyLabel.Text = _emptyMessage;
            _emptyLabel.Visibility = Visibility.Visible;
            return;
        }

        _barTrack.Visibility = Visibility.Visible;
        _legendPanel.Visibility = Visibility.Visible;
        _emptyLabel.Visibility = Visibility.Collapsed;

        var totalWeight = 0.0;
        for (var i = 0; i < _segments.Length; i++)
        {
            var weight = _segments[i].Percent > 0 ? _segments[i].Percent : Math.Max(0.0, _segments[i].Value);
            totalWeight += weight;
        }

        var colIndex = 0;
        for (var i = 0; i < _segments.Length; i++)
        {
            var seg = _segments[i];
            var rawWeight = seg.Percent > 0 ? seg.Percent : Math.Max(0.0, seg.Value);
            if (rawWeight <= 0)
            {
                continue;
            }

            var pct = seg.Percent > 0
                ? seg.Percent
                : (totalWeight > 0 ? rawWeight / totalWeight * 100.0 : 0.0);

            var color = KoChartPalette.GetSeriesColor(this, i);
            var segBrush = new SolidColorBrush(color);

            _barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.5, rawWeight), GridUnitType.Star) });
            var segBorder = new Border
            {
                Height = 8,
                CornerRadius = new CornerRadius(3),
                Background = segBrush,
            };

            var displayVal = !string.IsNullOrWhiteSpace(seg.FormattedValue)
                ? seg.FormattedValue
                : DashboardDeskHelper.FormatCompactMetric(seg.Value, _valueFormat);
            ToolTipService.SetToolTip(segBorder, $"{seg.Label}: {displayVal} ({pct:F1}%)");

            Grid.SetColumn(segBorder, colIndex++);
            _barGrid.Children.Add(segBorder);
        }

        var visibleCount = Math.Min(_segments.Length, _maxLegendRows);
        for (var i = 0; i < visibleCount; i++)
        {
            var seg = _segments[i];
            var rawWeight = seg.Percent > 0 ? seg.Percent : Math.Max(0.0, seg.Value);
            var pct = seg.Percent > 0
                ? seg.Percent
                : (totalWeight > 0 ? rawWeight / totalWeight * 100.0 : 0.0);

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(KoChartPalette.GetSeriesColor(this, i)),
            };

            var labelTb = new TextBlock
            {
                Text = seg.Label,
                FontSize = 12,
                Foreground = primaryInk,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            var valueText = !string.IsNullOrWhiteSpace(seg.FormattedValue)
                ? seg.FormattedValue!
                : DashboardDeskHelper.FormatCompactMetric(seg.Value, _valueFormat);
            var valueTb = KoChartPalette.CreateTabularText(valueText, 11.5, secondaryInk);
            valueTb.VerticalAlignment = VerticalAlignment.Center;

            var pctTb = KoChartPalette.CreateTabularText(
                $"{Math.Clamp(pct, 0, 100).ToString("F1", CultureInfo.InvariantCulture)}%",
                11.5,
                primaryInk,
                FontWeights.SemiBold);
            pctTb.HorizontalAlignment = HorizontalAlignment.Right;
            pctTb.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetColumn(dot, 0);
            Grid.SetColumn(labelTb, 1);
            Grid.SetColumn(valueTb, 2);
            Grid.SetColumn(pctTb, 3);

            row.Children.Add(dot);
            row.Children.Add(labelTb);
            row.Children.Add(valueTb);
            row.Children.Add(pctTb);

            _legendPanel.Children.Add(row);
        }
    }
}

/// <summary>
/// Native Fluent 2 circular progress ring gauge rendered via XAML Path ArcSegment with
/// centered tabular percentage readout and semantic tones (accent, success, warning, danger, info).
/// </summary>
public sealed partial class KoRingGaugeControl : UserControl
{
    private readonly StackPanel _root;
    private readonly Grid _ringContainer;
    private readonly Ellipse _trackEllipse;
    private readonly Microsoft.UI.Xaml.Shapes.Path _arcPath;
    private readonly TextBlock _percentText;
    private readonly TextBlock _titleText;
    private readonly TextBlock _subtitleText;

    private double _percent;
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private string _tone = "accent";
    private double _ringSize = 96;
    private double _strokeThickness = 8;

    public KoRingGaugeControl()
    {
        _trackEllipse = new Ellipse
        {
            StrokeThickness = _strokeThickness,
        };

        _arcPath = new Microsoft.UI.Xaml.Shapes.Path
        {
            StrokeThickness = _strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        };

        _percentText = new TextBlock
        {
            Text = "0.0%",
            FontFamily = new FontFamily("Segoe UI Variable Display"),
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Typography.SetNumeralAlignment(_percentText, FontNumeralAlignment.Tabular);

        _ringContainer = new Grid
        {
            Width = _ringSize,
            Height = _ringSize,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _ringContainer.Children.Add(_trackEllipse);
        _ringContainer.Children.Add(_arcPath);
        _ringContainer.Children.Add(_percentText);

        _titleText = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };

        _subtitleText = new TextBlock
        {
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };

        _root = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _root.Children.Add(_ringContainer);
        _root.Children.Add(_titleText);
        _root.Children.Add(_subtitleText);

        Content = _root;
        ActualThemeChanged += (_, _) => Redraw();
        Loaded += (_, _) => Redraw();
    }

    public double Percent
    {
        get => _percent;
        set
        {
            _percent = double.IsFinite(value) ? Math.Clamp(value, 0.0, 100.0) : 0.0;
            Redraw();
        }
    }

    public string Title
    {
        get => _title;
        set
        {
            _title = value ?? string.Empty;
            Redraw();
        }
    }

    public string Subtitle
    {
        get => _subtitle;
        set
        {
            _subtitle = value ?? string.Empty;
            Redraw();
        }
    }

    public string Tone
    {
        get => _tone;
        set
        {
            _tone = string.IsNullOrWhiteSpace(value) ? "accent" : value.Trim().ToLowerInvariant();
            Redraw();
        }
    }

    public double RingSize
    {
        get => _ringSize;
        set
        {
            _ringSize = Math.Clamp(value, 56, 200);
            Redraw();
        }
    }

    public double StrokeThickness
    {
        get => _strokeThickness;
        set
        {
            _strokeThickness = Math.Clamp(value, 4, 18);
            Redraw();
        }
    }

    public void SetValue(double percent, string? title = null, string? subtitle = null, string? tone = null)
    {
        _percent = double.IsFinite(percent) ? Math.Clamp(percent, 0.0, 100.0) : 0.0;
        if (title is not null)
        {
            _title = title;
        }
        if (subtitle is not null)
        {
            _subtitle = subtitle;
        }
        if (!string.IsNullOrWhiteSpace(tone))
        {
            _tone = tone.Trim().ToLowerInvariant();
        }
        Redraw();
    }

    private void Redraw()
    {
        var primaryInk = ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush");
        var secondaryInk = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
        var trackBrush = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");
        var accentBrush = KoChartPalette.GetToneBrush(this, _tone);

        _ringContainer.Width = _ringSize;
        _ringContainer.Height = _ringSize;

        _trackEllipse.Width = _ringSize;
        _trackEllipse.Height = _ringSize;
        _trackEllipse.Stroke = trackBrush;
        _trackEllipse.StrokeThickness = _strokeThickness;

        _arcPath.Stroke = accentBrush;
        _arcPath.StrokeThickness = _strokeThickness;

        _percentText.Text = $"{_percent.ToString("F1", CultureInfo.InvariantCulture)}%";
        _percentText.FontSize = Math.Clamp(_ringSize * 0.21, 13, 28);
        _percentText.Foreground = primaryInk;

        _titleText.Text = _title;
        _titleText.Foreground = primaryInk;
        _titleText.Visibility = string.IsNullOrWhiteSpace(_title) ? Visibility.Collapsed : Visibility.Visible;

        _subtitleText.Text = _subtitle;
        _subtitleText.Foreground = secondaryInk;
        _subtitleText.Visibility = string.IsNullOrWhiteSpace(_subtitle) ? Visibility.Collapsed : Visibility.Visible;

        if (_percent <= 0.01)
        {
            _arcPath.Data = null;
            return;
        }

        var center = _ringSize / 2.0;
        var radius = Math.Max(4.0, (_ringSize - _strokeThickness) / 2.0);
        var sweepDegrees = Math.Min(_percent, 99.95) / 100.0 * 360.0;
        var endRadians = (sweepDegrees - 90.0) * Math.PI / 180.0;

        var startPoint = new Point(center, center - radius);
        var endPoint = new Point(
            center + radius * Math.Cos(endRadians),
            center + radius * Math.Sin(endRadians));

        var figure = new PathFigure
        {
            StartPoint = startPoint,
            IsClosed = false,
            IsFilled = false,
        };
        figure.Segments.Add(new ArcSegment
        {
            Point = endPoint,
            Size = new Size(radius, radius),
            IsLargeArc = sweepDegrees > 180.0,
            SweepDirection = SweepDirection.Clockwise,
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        _arcPath.Data = geometry;
    }
}

/// <summary>
/// Compact 28px-tall inline vector sparkline for KPI cards with subtle area tint and terminal point indicator.
/// </summary>
public sealed partial class KoSparklineControl : UserControl
{
    private readonly Canvas _canvas;
    private double[] _values = [];
    private string _tone = "accent";
    private double _sparklineHeight = 28;

    public KoSparklineControl()
    {
        _canvas = new Canvas
        {
            Height = _sparklineHeight,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false,
        };
        _canvas.SizeChanged += (_, _) => Redraw();

        MinWidth = 48;
        Height = _sparklineHeight;
        Content = _canvas;

        ActualThemeChanged += (_, _) => Redraw();
        Loaded += (_, _) => Redraw();
    }

    public string Tone
    {
        get => _tone;
        set
        {
            _tone = string.IsNullOrWhiteSpace(value) ? "accent" : value.Trim().ToLowerInvariant();
            Redraw();
        }
    }

    public double SparklineHeight
    {
        get => _sparklineHeight;
        set
        {
            _sparklineHeight = Math.Clamp(value, 16, 64);
            Height = _sparklineHeight;
            _canvas.Height = _sparklineHeight;
            Redraw();
        }
    }

    public void SetValues(IEnumerable<double>? values, string? tone = null)
    {
        _values = values?.ToArray() ?? [];
        if (!string.IsNullOrWhiteSpace(tone))
        {
            _tone = tone.Trim().ToLowerInvariant();
        }
        Redraw();
    }

    private void Redraw()
    {
        _canvas.Children.Clear();

        if (_values.Length == 0)
        {
            return;
        }

        var width = _canvas.ActualWidth;
        var height = _canvas.ActualHeight;
        if (width < 12 || height < 8)
        {
            return;
        }

        var normalized = DashboardDeskHelper.NormalizeChartPoints(_values);
        var accentBrush = KoChartPalette.GetToneBrush(this, _tone);
        var accentColor = KoChartPalette.ExtractColor(accentBrush, KoChartPalette.GetSeriesColor(this, 0));
        var isDark = ActualTheme == ElementTheme.Dark;

        const double padX = 3.0;
        const double padY = 4.0;
        var plotW = Math.Max(1.0, width - padX * 2);
        var plotH = Math.Max(1.0, height - padY * 2);
        var bottomY = padY + plotH;

        var points = new PointCollection();
        var areaFigure = new PathFigure { IsClosed = true, IsFilled = true };

        if (normalized.Length == 1)
        {
            var y = bottomY - plotH * normalized[0];
            var pStart = new Point(padX, y);
            var pEnd = new Point(padX + plotW, y);
            points.Add(pStart);
            points.Add(pEnd);
            areaFigure.StartPoint = new Point(padX, bottomY);
            areaFigure.Segments.Add(new LineSegment { Point = pStart });
            areaFigure.Segments.Add(new LineSegment { Point = pEnd });
            areaFigure.Segments.Add(new LineSegment { Point = new Point(padX + plotW, bottomY) });
        }
        else
        {
            for (var i = 0; i < normalized.Length; i++)
            {
                var x = padX + plotW * i / (normalized.Length - 1);
                var y = bottomY - plotH * normalized[i];
                var pt = new Point(x, y);
                points.Add(pt);

                if (i == 0)
                {
                    areaFigure.StartPoint = new Point(x, bottomY);
                }

                areaFigure.Segments.Add(new LineSegment { Point = pt });
            }

            areaFigure.Segments.Add(new LineSegment { Point = new Point(padX + plotW, bottomY) });
        }

        var areaGeo = new PathGeometry();
        areaGeo.Figures.Add(areaFigure);

        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        gradient.GradientStops.Add(new GradientStop
        {
            Color = Color.FromArgb(isDark ? (byte)0x30 : (byte)0x20, accentColor.R, accentColor.G, accentColor.B),
            Offset = 0.0,
        });
        gradient.GradientStops.Add(new GradientStop
        {
            Color = Color.FromArgb(0x00, accentColor.R, accentColor.G, accentColor.B),
            Offset = 1.0,
        });

        _canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = areaGeo,
            Fill = gradient,
        });

        _canvas.Children.Add(new Polyline
        {
            Points = points,
            Stroke = accentBrush,
            StrokeThickness = 1.75,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });

        if (points.Count > 0)
        {
            var last = points[^1];
            var dot = new Ellipse
            {
                Width = 4.5,
                Height = 4.5,
                Fill = accentBrush,
            };
            Canvas.SetLeft(dot, last.X - 2.25);
            Canvas.SetTop(dot, last.Y - 2.25);
            _canvas.Children.Add(dot);
        }
    }
}
