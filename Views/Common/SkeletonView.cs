using System.Numerics;
using KoAkademyDesktop.Services.Theming;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace KoAkademyDesktop.Views.Common;

public enum SkeletonPreset
{
    TableRows,
    TableCard,
    KpiAndTable,
    ListRows,
    CardGrid,
    ClusterCards,
    Dashboard,
    DetailDossier,
    FormTwoColumn,
    FormSidebar,
    ReportsRegulatory,
    ReportsAnalytics,
    SettingsRows,
    CompactCards,
    ScheduleGrid,
    Checklist,
    StudioColumns,
}

/// <summary>
/// Reusable Fluent 2 skeleton loader with GPU-composited staggered pulse animations,
/// lazy visual-tree creation (zero allocation until first shown), automatic stop when
/// hidden or unloaded, Light/Dark theme tracking, and Reduced Motion support.
/// </summary>
public sealed class SkeletonView : Grid
{
    public static readonly DependencyProperty PresetProperty =
        DependencyProperty.Register(
            nameof(Preset),
            typeof(SkeletonPreset),
            typeof(SkeletonView),
            new PropertyMetadata(SkeletonPreset.TableRows, OnLayoutPropertyChanged));

    public static readonly DependencyProperty RowCountProperty =
        DependencyProperty.Register(
            nameof(RowCount),
            typeof(int),
            typeof(SkeletonView),
            new PropertyMetadata(6, OnLayoutPropertyChanged));

    public static readonly DependencyProperty UseBackdropProperty =
        DependencyProperty.Register(
            nameof(UseBackdrop),
            typeof(bool),
            typeof(SkeletonView),
            new PropertyMetadata(false, OnBackdropChanged));

    private static readonly UISettings SystemUiSettings = new();

    private readonly List<UIElement> _animatedGroups = [];
    private readonly List<Border> _baseBlocks = [];
    private readonly List<Border> _strongBlocks = [];
    private readonly List<Border> _cardBorders = [];
    private readonly List<Border> _subtleHeaders = [];

    private long _visibilityCallbackToken;
    private bool _isBuilt;
    private bool _isAnimating;

    public SkeletonPreset Preset
    {
        get => (SkeletonPreset)GetValue(PresetProperty);
        set => SetValue(PresetProperty, value);
    }

    public int RowCount
    {
        get => (int)GetValue(RowCountProperty);
        set => SetValue(RowCountProperty, value);
    }

    /// <summary>
    /// When true, fills the container with an opaque canvas brush so empty placeholder
    /// controls layered underneath do not bleed through during loading.
    /// </summary>
    public bool UseBackdrop
    {
        get => (bool)GetValue(UseBackdropProperty);
        set => SetValue(UseBackdropProperty, value);
    }

    public SkeletonView()
    {
        IsHitTestVisible = false;
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;

        AutomationProperties.SetName(this, "Loading content");
        AutomationProperties.SetLiveSetting(this, AutomationLiveSetting.Polite);

        Loaded += SkeletonView_Loaded;
        Unloaded += SkeletonView_Unloaded;
        ActualThemeChanged += SkeletonView_ActualThemeChanged;
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkeletonView view && view._isBuilt)
        {
            view.Rebuild();
        }
    }

    private static void OnBackdropChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkeletonView view)
        {
            view.ApplyBackdrop();
        }
    }

    private void SkeletonView_Loaded(object sender, RoutedEventArgs e)
    {
        if (_visibilityCallbackToken == 0)
        {
            _visibilityCallbackToken = RegisterPropertyChangedCallback(VisibilityProperty, OnVisibilityChanged);
        }

        ApplyBackdrop();
        SyncState();
    }

    private void SkeletonView_Unloaded(object sender, RoutedEventArgs e)
    {
        StopAnimations();
        if (_visibilityCallbackToken != 0)
        {
            UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallbackToken);
            _visibilityCallbackToken = 0;
        }
    }

    private void SkeletonView_ActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyBackdrop();
        RefreshBrushes();
    }

    private void OnVisibilityChanged(DependencyObject sender, DependencyProperty dp)
    {
        SyncState();
    }

    private void SyncState()
    {
        if (IsLoaded && Visibility == Visibility.Visible)
        {
            if (!_isBuilt)
            {
                Rebuild();
            }
            StartAnimations();
        }
        else
        {
            StopAnimations();
        }
    }

    private void ApplyBackdrop()
    {
        if (!UseBackdrop)
        {
            Background = null;
            return;
        }

        Background = ThemeBrushHelper.GetBrush(this, "KoWindowBgBrush");
    }

    private void RefreshBrushes()
    {
        if (!_isBuilt) return;

        var baseBrush = BaseBrush();
        var strongBrush = StrongBrush();
        var cardBg = ThemeBrushHelper.GetBrush(this, "KoSurfaceCardBrush");
        var hairline = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush");
        var subtle = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");

        foreach (var b in _baseBlocks) b.Background = baseBrush;
        foreach (var b in _strongBlocks) b.Background = strongBrush;
        foreach (var c in _cardBorders)
        {
            c.Background = cardBg;
            c.BorderBrush = hairline;
        }
        foreach (var h in _subtleHeaders)
        {
            h.Background = subtle;
            h.BorderBrush = hairline;
        }
    }

    private void Rebuild()
    {
        StopAnimations();
        Children.Clear();
        _animatedGroups.Clear();
        _baseBlocks.Clear();
        _strongBlocks.Clear();
        _cardBorders.Clear();
        _subtleHeaders.Clear();

        var count = Math.Clamp(RowCount, 1, 16);
        UIElement content = Preset switch
        {
            SkeletonPreset.TableRows => BuildTableRows(count, withCard: false),
            SkeletonPreset.TableCard => BuildTableRows(count, withCard: true),
            SkeletonPreset.KpiAndTable => BuildKpiAndTable(count),
            SkeletonPreset.ListRows => BuildListRows(count),
            SkeletonPreset.CardGrid => BuildCardGrid(count),
            SkeletonPreset.ClusterCards => BuildClusterCards(Math.Min(count, 4)),
            SkeletonPreset.Dashboard => BuildDashboard(),
            SkeletonPreset.DetailDossier => BuildDetailDossier(),
            SkeletonPreset.FormTwoColumn => BuildFormTwoColumn(),
            SkeletonPreset.FormSidebar => BuildFormSidebar(),
            SkeletonPreset.ReportsRegulatory => BuildReportsRegulatory(),
            SkeletonPreset.ReportsAnalytics => BuildReportsAnalytics(),
            SkeletonPreset.SettingsRows => BuildSettingsRows(count),
            SkeletonPreset.CompactCards => BuildCompactCards(count),
            SkeletonPreset.ScheduleGrid => BuildScheduleGrid(),
            SkeletonPreset.Checklist => BuildChecklist(count),
            SkeletonPreset.StudioColumns => BuildStudioColumns(Math.Clamp(count, 2, 4)),
            _ => BuildTableRows(count, withCard: false),
        };

        Children.Add(content);
        _isBuilt = true;

        if (IsLoaded && Visibility == Visibility.Visible)
        {
            StartAnimations();
        }
    }

    private bool ShouldAnimate()
    {
        try
        {
            if (!SystemUiSettings.AnimationsEnabled) return false;
            var profile = App.Services?.GetService(typeof(Services.Auth.ServerProfileService)) as Services.Auth.ServerProfileService;
            if (profile?.Preferences.ReduceAnimations == true) return false;
        }
        catch
        {
            // Keep safe default if host services are unavailable.
        }

        return true;
    }

    private void StartAnimations()
    {
        if (_isAnimating || _animatedGroups.Count == 0) return;
        _isAnimating = true;

        var animate = ShouldAnimate();
        for (var i = 0; i < _animatedGroups.Count; i++)
        {
            var visual = ElementCompositionPreview.GetElementVisual(_animatedGroups[i]);
            if (!animate)
            {
                visual.StopAnimation("Opacity");
                visual.Opacity = 0.78f;
                continue;
            }

            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.42f, 0f), new Vector2(0.58f, 1f));
            var anim = compositor.CreateScalarKeyFrameAnimation();
            anim.InsertKeyFrame(0.0f, 0.95f, ease);
            anim.InsertKeyFrame(0.5f, 0.40f, ease);
            anim.InsertKeyFrame(1.0f, 0.95f, ease);
            anim.Duration = TimeSpan.FromMilliseconds(1550);
            anim.DelayTime = TimeSpan.FromMilliseconds(Math.Min(i * 65, 420));
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            anim.IterationBehavior = AnimationIterationBehavior.Forever;
            visual.StartAnimation("Opacity", anim);
        }
    }

    private void StopAnimations()
    {
        if (!_isAnimating) return;
        _isAnimating = false;

        foreach (var el in _animatedGroups)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(el);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
            }
            catch
            {
                // Ignore if element is already torn down.
            }
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Primitive Builders
    // ─────────────────────────────────────────────────────────────────────────

    private Brush BaseBrush() => ThemeBrushHelper.GetBrush(this, "KoSkeletonBaseBrush");
    private Brush StrongBrush() => ThemeBrushHelper.GetBrush(this, "KoSkeletonStrongBrush");

    private Border Bar(double height, double? width = null, double radius = 4, bool strong = false, HorizontalAlignment hAlign = HorizontalAlignment.Left, VerticalAlignment vAlign = VerticalAlignment.Center)
    {
        var b = new Border
        {
            Height = height,
            CornerRadius = new CornerRadius(radius),
            Background = strong ? StrongBrush() : BaseBrush(),
            HorizontalAlignment = width.HasValue ? hAlign : HorizontalAlignment.Stretch,
            VerticalAlignment = vAlign,
        };
        if (width.HasValue) b.Width = width.Value;
        if (strong) _strongBlocks.Add(b); else _baseBlocks.Add(b);
        return b;
    }

    private Border Circle(double size, bool strong = false)
    {
        return Bar(size, size, size / 2.0, strong: strong, hAlign: HorizontalAlignment.Center);
    }

    private Border Card(UIElement child, Thickness? padding = null, double radius = 8)
    {
        var b = new Border
        {
            Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceCardBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius),
            Padding = padding ?? new Thickness(16, 14, 16, 14),
            Child = child,
        };
        _cardBorders.Add(b);
        return b;
    }

    private Border SubtleHeader(UIElement child, Thickness? padding = null)
    {
        var b = new Border
        {
            Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = padding ?? new Thickness(16, 10, 16, 10),
            Child = child,
        };
        _subtleHeaders.Add(b);
        return b;
    }

    private T Track<T>(T element) where T : UIElement
    {
        _animatedGroups.Add(element);
        return element;
    }

    private static Grid EqualColumns(int count, double spacing = 12)
    {
        var g = new Grid { ColumnSpacing = spacing };
        for (var i = 0; i < count; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        return g;
    }

    private UIElement BuildKpiCard(double valueWidth = 76)
    {
        var stack = new StackPanel { Spacing = 9 };
        var top = new Grid();
        top.Children.Add(Bar(10, 92, 3));
        top.Children.Add(Bar(18, 44, 4, hAlign: HorizontalAlignment.Right));
        stack.Children.Add(top);
        stack.Children.Add(Bar(24, valueWidth, 5, strong: true));
        stack.Children.Add(Bar(10, 118, 3));
        return Track(Card(stack, new Thickness(16, 14, 16, 14)));
    }

    private UIElement BuildKpiStrip(int count = 4)
    {
        var grid = EqualColumns(count, 12);
        double[] widths = [82, 68, 94, 72];
        for (var i = 0; i < count; i++)
        {
            var card = BuildKpiCard(widths[i % widths.Length]);
            Grid.SetColumn((FrameworkElement)card, i);
            grid.Children.Add(card);
        }
        return grid;
    }

    private UIElement BuildTableRow(int index, bool isLast)
    {
        double[] nameWidths = [156, 184, 138, 172, 148, 192, 160, 144];
        double[] subWidths = [96, 112, 88, 104, 92, 118, 100, 86];
        double[] midWidths = [92, 114, 78, 106, 84, 120, 96, 88];

        var g = new Grid { ColumnSpacing = 14 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.0, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var identity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        identity.Children.Add(Circle(30, strong: true));
        var text = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Bar(12, nameWidths[index % nameWidths.Length], 3, strong: true));
        text.Children.Add(Bar(9.5, subWidths[index % subWidths.Length], 3));
        identity.Children.Add(text);
        Grid.SetColumn(identity, 0);
        g.Children.Add(identity);

        var col1 = Bar(11, midWidths[index % midWidths.Length], 3);
        Grid.SetColumn(col1, 1);
        g.Children.Add(col1);

        var col2 = Bar(22, 68 + (index % 3) * 12, 4);
        Grid.SetColumn(col2, 2);
        g.Children.Add(col2);

        var col3 = Bar(11, 72 + (index % 2) * 18, 3, hAlign: HorizontalAlignment.Right);
        Grid.SetColumn(col3, 3);
        g.Children.Add(col3);

        var action = Bar(26, 58, 5, hAlign: HorizontalAlignment.Right);
        Grid.SetColumn(action, 4);
        g.Children.Add(action);

        var row = new Border
        {
            Padding = new Thickness(16, 11, 16, 11),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush"),
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Child = g,
        };
        return Track(row);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Layout-Matched Presets
    // ─────────────────────────────────────────────────────────────────────────

    private UIElement BuildTableRows(int count, bool withCard)
    {
        var stack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Top };
        if (withCard)
        {
            var hdr = new Grid { ColumnSpacing = 14 };
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.0, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            hdr.Children.Add(Bar(10, 74, 3));
            var h1 = Bar(10, 62, 3); Grid.SetColumn(h1, 1); hdr.Children.Add(h1);
            var h2 = Bar(10, 54, 3); Grid.SetColumn(h2, 2); hdr.Children.Add(h2);
            var h3 = Bar(10, 68, 3, hAlign: HorizontalAlignment.Right); Grid.SetColumn(h3, 3); hdr.Children.Add(h3);
            var h4 = Bar(10, 44, 3, hAlign: HorizontalAlignment.Right); Grid.SetColumn(h4, 4); hdr.Children.Add(h4);
            stack.Children.Add(SubtleHeader(hdr));
        }

        for (var i = 0; i < count; i++)
        {
            stack.Children.Add(BuildTableRow(i, i == count - 1));
        }

        return withCard ? Card(stack, new Thickness(0)) : stack;
    }

    private UIElement BuildKpiAndTable(int count)
    {
        var root = new StackPanel { Spacing = 14, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Add(BuildKpiStrip(4));
        root.Children.Add(BuildTableRows(count, withCard: true));
        return root;
    }

    private UIElement BuildListRows(int count)
    {
        double[] widths = [132, 158, 118, 146, 124, 164, 138, 128];
        var stack = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        for (var i = 0; i < count; i++)
        {
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            g.Children.Add(Circle(32, strong: true));
            var text = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(Bar(11.5, widths[i % widths.Length], 3, strong: true));
            text.Children.Add(Bar(9, widths[(i + 3) % widths.Length] * 0.68, 3));
            Grid.SetColumn(text, 1);
            g.Children.Add(text);

            var pill = Bar(20, 48, 4, hAlign: HorizontalAlignment.Right);
            Grid.SetColumn(pill, 2);
            g.Children.Add(pill);

            var row = Card(g, new Thickness(11, 9, 11, 9), radius: 6);
            stack.Children.Add(Track(row));
        }
        return stack;
    }

    private UIElement BuildCardGrid(int count)
    {
        var cols = 3;
        var rows = (int)Math.Ceiling(count / (double)cols);
        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 12, VerticalAlignment = VerticalAlignment.Top };
        for (var c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < count; i++)
        {
            var body = new StackPanel { Spacing = 10 };
            var head = new Grid { ColumnSpacing = 10 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.Children.Add(Bar(30, 30, 6, strong: true));
            var titleStack = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(Bar(12, 112 + (i % 3) * 18, 3, strong: true));
            titleStack.Children.Add(Bar(9.5, 76, 3));
            Grid.SetColumn(titleStack, 1);
            head.Children.Add(titleStack);
            var badge = Bar(20, 56, 4, hAlign: HorizontalAlignment.Right);
            Grid.SetColumn(badge, 2);
            head.Children.Add(badge);

            body.Children.Add(head);
            body.Children.Add(Bar(10, null, 3));
            body.Children.Add(Bar(10, 148, 3));

            var foot = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            foot.Children.Add(Bar(26, 72, 5));
            foot.Children.Add(Bar(26, 62, 5));
            body.Children.Add(foot);

            var card = Track(Card(body));
            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            grid.Children.Add(card);
        }
        return grid;
    }

    private UIElement BuildClusterCards(int count)
    {
        var root = new StackPanel { Spacing = 14, VerticalAlignment = VerticalAlignment.Top };
        for (var i = 0; i < count; i++)
        {
            var inner = new StackPanel { Spacing = 0 };
            var hdr = new Grid { ColumnSpacing = 10 };
            hdr.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children = { Bar(20, 74, 4, strong: true), Bar(13, 180, 3, strong: true) },
            });
            hdr.Children.Add(Bar(28, 108, 5, hAlign: HorizontalAlignment.Right));
            inner.Children.Add(SubtleHeader(hdr));

            var compare = EqualColumns(2, 14);
            compare.Margin = new Thickness(16, 14, 16, 14);
            for (var c = 0; c < 2; c++)
            {
                var side = new StackPanel { Spacing = 7 };
                side.Children.Add(Bar(12, 148, 3, strong: true));
                side.Children.Add(Bar(10, 112, 3));
                side.Children.Add(Bar(10, 164, 3));
                Grid.SetColumn(side, c);
                compare.Children.Add(side);
            }
            inner.Children.Add(compare);
            root.Children.Add(Track(Card(inner, new Thickness(0))));
        }
        return root;
    }

    private UIElement BuildDashboard()
    {
        var root = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Add(BuildKpiStrip(4));

        var main = new Grid { ColumnSpacing = 16 };
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.65, GridUnitType.Star) });
        main.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left chart card
        var chartStack = new StackPanel { Spacing = 14 };
        var chartHead = new Grid();
        chartHead.Children.Add(new StackPanel { Spacing = 5, Children = { Bar(13, 170, 3, strong: true), Bar(10, 230, 3) } });
        chartHead.Children.Add(Bar(24, 82, 4, hAlign: HorizontalAlignment.Right));
        chartStack.Children.Add(chartHead);
        var bars = EqualColumns(8, 10);
        bars.Height = 168;
        bars.Margin = new Thickness(0, 8, 0, 0);
        double[] heights = [62, 114, 88, 146, 128, 160, 102, 138];
        for (var i = 0; i < 8; i++)
        {
            var colBar = Bar(heights[i], null, 4, vAlign: VerticalAlignment.Bottom);
            Grid.SetColumn(colBar, i);
            bars.Children.Add(colBar);
        }
        chartStack.Children.Add(bars);
        var leftCard = Track(Card(chartStack));
        Grid.SetColumn(leftCard, 0);
        main.Children.Add(leftCard);

        // Right priority card
        var sideStack = new StackPanel { Spacing = 12 };
        sideStack.Children.Add(Bar(13, 138, 3, strong: true));
        for (var i = 0; i < 4; i++)
        {
            var item = new Grid { ColumnSpacing = 10 };
            item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            item.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            item.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            item.Children.Add(Circle(26));
            var txt = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            txt.Children.Add(Bar(11, 110 + (i % 2) * 26, 3, strong: true));
            txt.Children.Add(Bar(9, 76, 3));
            Grid.SetColumn(txt, 1);
            item.Children.Add(txt);
            var tag = Bar(20, 42, 4, hAlign: HorizontalAlignment.Right);
            Grid.SetColumn(tag, 2);
            item.Children.Add(tag);
            sideStack.Children.Add(item);
        }
        var rightCard = Track(Card(sideStack));
        Grid.SetColumn(rightCard, 1);
        main.Children.Add(rightCard);
        root.Children.Add(main);

        // Bottom shortcuts + operations
        var shortcuts = new StackPanel { Spacing = 10 };
        shortcuts.Children.Add(Bar(12, 92, 3, strong: true));
        var pillRow = EqualColumns(4, 10);
        for (var i = 0; i < 4; i++)
        {
            var tile = Bar(40, null, 6);
            Grid.SetColumn(tile, i);
            pillRow.Children.Add(tile);
        }
        shortcuts.Children.Add(pillRow);
        root.Children.Add(Track(Card(shortcuts, new Thickness(16, 12, 16, 12))));

        return root;
    }

    private UIElement BuildDetailDossier()
    {
        var root = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Add(BuildKpiStrip(4));

        var split = new Grid { ColumnSpacing = 16 };
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.65, GridUnitType.Star) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(296) });

        var left = new StackPanel { Spacing = 12 };
        var tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        tabBar.Children.Add(Bar(28, 92, 5, strong: true));
        tabBar.Children.Add(Bar(28, 84, 5));
        tabBar.Children.Add(Bar(28, 96, 5));
        tabBar.Children.Add(Bar(28, 72, 5));
        left.Children.Add(Track(tabBar));
        left.Children.Add(BuildTableRows(5, withCard: true));
        Grid.SetColumn(left, 0);
        split.Children.Add(left);

        var right = new StackPanel { Spacing = 12 };
        for (var c = 0; c < 2; c++)
        {
            var cardBody = new StackPanel { Spacing = 10 };
            cardBody.Children.Add(Bar(11, 118, 3, strong: true));
            cardBody.Children.Add(Bar(12, null, 3));
            cardBody.Children.Add(Bar(10, 162, 3));
            cardBody.Children.Add(Bar(10, 134, 3));
            right.Children.Add(Track(Card(cardBody)));
        }
        Grid.SetColumn(right, 1);
        split.Children.Add(right);

        root.Children.Add(split);
        return root;
    }

    private UIElement BuildFormCard(int fieldPairs)
    {
        var body = new StackPanel { Spacing = 14 };
        body.Children.Add(new StackPanel { Spacing = 5, Children = { Bar(14, 188, 3, strong: true), Bar(10, 290, 3) } });
        for (var i = 0; i < fieldPairs; i++)
        {
            var pair = EqualColumns(2, 12);
            for (var c = 0; c < 2; c++)
            {
                var field = new StackPanel { Spacing = 6 };
                field.Children.Add(Bar(10, 108, 3));
                field.Children.Add(Bar(34, null, 5));
                Grid.SetColumn(field, c);
                pair.Children.Add(field);
            }
            body.Children.Add(pair);
        }
        return Track(Card(body));
    }

    private UIElement BuildFormTwoColumn()
    {
        var split = new Grid { ColumnSpacing = 18, VerticalAlignment = VerticalAlignment.Top };
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });

        var left = new StackPanel { Spacing = 14 };
        left.Children.Add(BuildFormCard(2));
        left.Children.Add(BuildFormCard(2));
        Grid.SetColumn(left, 0);
        split.Children.Add(left);

        var railBody = new StackPanel { Spacing = 12 };
        railBody.Children.Add(Bar(13, 134, 3, strong: true));
        for (var i = 0; i < 4; i++)
        {
            var row = new Grid();
            row.Children.Add(Bar(10.5, 96, 3));
            row.Children.Add(Bar(11, 64, 3, strong: true, hAlign: HorizontalAlignment.Right));
            railBody.Children.Add(row);
        }
        railBody.Children.Add(Bar(34, null, 6, strong: true));
        var rail = Track(Card(railBody));
        Grid.SetColumn(rail, 1);
        split.Children.Add(rail);

        return split;
    }

    private UIElement BuildFormSidebar()
    {
        var split = new Grid { ColumnSpacing = 18, VerticalAlignment = VerticalAlignment.Top };
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var nav = new StackPanel { Spacing = 8 };
        nav.Children.Add(Bar(10, 108, 3));
        for (var i = 0; i < 6; i++)
        {
            nav.Children.Add(Track(Bar(34, null, 6, strong: i == 0)));
        }
        Grid.SetColumn(nav, 0);
        split.Children.Add(nav);

        var main = new StackPanel { Spacing = 14 };
        main.Children.Add(BuildFormCard(3));
        main.Children.Add(BuildFormCard(2));
        Grid.SetColumn(main, 1);
        split.Children.Add(main);

        return split;
    }

    private UIElement BuildReportsRegulatory()
    {
        var root = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Top };
        var top = new Grid { ColumnSpacing = 16 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftInner = new StackPanel { Spacing = 12 };
        leftInner.Children.Add(new StackPanel { Spacing = 5, Children = { Bar(12, 220, 3, strong: true), Bar(10, 290, 3) } });
        for (var i = 0; i < 4; i++)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var info = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(Bar(12.5, 164 + (i % 2) * 38, 3, strong: true));
            info.Children.Add(Bar(10, 240, 3));
            row.Children.Add(info);
            var btn = Bar(32, 138, 5, hAlign: HorizontalAlignment.Right);
            Grid.SetColumn(btn, 1);
            row.Children.Add(btn);
            leftInner.Children.Add(Track(Card(row, new Thickness(14, 12, 14, 12), radius: 6)));
        }
        var leftCard = Card(leftInner);
        Grid.SetColumn(leftCard, 0);
        top.Children.Add(leftCard);

        var rightInner = new StackPanel { Spacing = 14 };
        rightInner.Children.Add(new StackPanel { Spacing = 5, Children = { Bar(12, 180, 3, strong: true), Bar(10, 210, 3) } });
        var donut = Circle(112, strong: true);
        donut.Margin = new Thickness(0, 12, 0, 8);
        rightInner.Children.Add(Track(donut));
        for (var i = 0; i < 4; i++)
        {
            var metric = new Grid();
            metric.Children.Add(Bar(10.5, 126, 3));
            metric.Children.Add(Bar(10.5, 32, 3, strong: true, hAlign: HorizontalAlignment.Right));
            rightInner.Children.Add(metric);
        }
        rightInner.Children.Add(Bar(34, null, 6));
        var rightCard = Track(Card(rightInner));
        Grid.SetColumn(rightCard, 1);
        top.Children.Add(rightCard);

        root.Children.Add(top);
        root.Children.Add(BuildTableRows(3, withCard: true));
        return root;
    }

    private UIElement BuildReportsAnalytics()
    {
        var root = new StackPanel { Spacing = 16, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Add(BuildKpiStrip(4));
        var charts = EqualColumns(2, 16);
        for (var i = 0; i < 2; i++)
        {
            var body = new StackPanel { Spacing = 12 };
            body.Children.Add(Bar(13, 168, 3, strong: true));
            body.Children.Add(Bar(136, null, 6));
            var c = Track(Card(body));
            Grid.SetColumn(c, i);
            charts.Children.Add(c);
        }
        root.Children.Add(charts);
        root.Children.Add(BuildTableRows(4, withCard: true));
        return root;
    }

    private UIElement BuildSettingsRows(int count)
    {
        var root = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Top };
        for (var i = 0; i < count; i++)
        {
            var g = new Grid { ColumnSpacing = 14 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(Bar(34, 34, 6, strong: true));
            var txt = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            txt.Children.Add(Bar(12.5, 168 + (i % 3) * 28, 3, strong: true));
            txt.Children.Add(Bar(10, 260, 3));
            Grid.SetColumn(txt, 1);
            g.Children.Add(txt);
            var toggle = Bar(24, 52, 12, hAlign: HorizontalAlignment.Right);
            Grid.SetColumn(toggle, 2);
            g.Children.Add(toggle);
            root.Children.Add(Track(Card(g, new Thickness(16, 13, 16, 13), radius: 6)));
        }
        return root;
    }

    private UIElement BuildCompactCards(int count)
    {
        var root = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
        for (var i = 0; i < count; i++)
        {
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var txt = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            txt.Children.Add(Bar(11, 134 + (i % 3) * 24, 3, strong: true));
            txt.Children.Add(Bar(9, 92, 3));
            g.Children.Add(txt);
            var right = Bar(22, 68, 4, hAlign: HorizontalAlignment.Right);
            Grid.SetColumn(right, 1);
            g.Children.Add(right);
            root.Children.Add(Track(Card(g, new Thickness(12, 9, 12, 9), radius: 6)));
        }
        return root;
    }

    private UIElement BuildScheduleGrid()
    {
        var root = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Top };
        var header = EqualColumns(6, 8);
        for (var i = 0; i < 6; i++)
        {
            var day = Bar(24, null, 4, strong: true);
            Grid.SetColumn(day, i);
            header.Children.Add(day);
        }
        root.Children.Add(Track(header));
        for (var r = 0; r < 4; r++)
        {
            var row = EqualColumns(6, 8);
            for (var c = 0; c < 6; c++)
            {
                if ((r + c) % 2 == 0)
                {
                    var slot = Bar(52, null, 6);
                    Grid.SetColumn(slot, c);
                    row.Children.Add(slot);
                }
            }
            root.Children.Add(Track(row));
        }
        return root;
    }

    private UIElement BuildChecklist(int count)
    {
        var root = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Top };
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        for (var i = 0; i < 4; i++) tabs.Children.Add(Bar(28, 86, 5, strong: i == 0));
        root.Children.Add(Track(tabs));

        var ribbon = EqualColumns(3, 10);
        for (var i = 0; i < 3; i++)
        {
            var tile = BuildKpiCard(56);
            Grid.SetColumn((FrameworkElement)tile, i);
            ribbon.Children.Add(tile);
        }
        root.Children.Add(ribbon);
        root.Children.Add(BuildTableRows(count, withCard: true));
        return root;
    }

    private UIElement BuildStudioColumns(int count)
    {
        var grid = EqualColumns(count, 12);
        grid.VerticalAlignment = VerticalAlignment.Top;
        for (var c = 0; c < count; c++)
        {
            var col = new StackPanel { Spacing = 8 };
            var head = new Grid();
            head.Children.Add(Bar(13, 96, 3, strong: true));
            head.Children.Add(Bar(18, 44, 4, hAlign: HorizontalAlignment.Right));
            col.Children.Add(head);
            col.Children.Add(BuildCompactCards(4));
            var card = Track(Card(col, new Thickness(12)));
            Grid.SetColumn(card, c);
            grid.Children.Add(card);
        }
        return grid;
    }
}
