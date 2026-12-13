using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace KoAkademyDesktop.Services.Theming;

public enum SemanticIconTone
{
    Blue,
    Emerald,
    Amber,
    Purple,
    Rose,
    Teal,
    Indigo,
    Cyan,
    Orange,
}

/// <summary>
/// Fluent 2 monochrome icon factory and action-content helper.
/// Keeps navigation, tab, toolbar, and menu glyphs restrained so WinUI 3's native
/// <see cref="VisualStateManager"/> states (rest, hover, pressed, selected, disabled)
/// and single-accent indicators drive visual hierarchy without multi-color icon noise.
/// </summary>
public static class SemanticIconHelper
{
    public static string GetBrushKey(SemanticIconTone tone) => "KoIconNeutralBrush";

    public static string GetStyleKey(SemanticIconTone tone) => "KoIconNeutralStyle";

    public static SemanticIconTone GetNavTone(string? routeTag) => SemanticIconTone.Blue;

    public static SemanticIconTone GetQuickSearchKindTone(string? kind) => SemanticIconTone.Blue;

    public static Brush GetBrush(FrameworkElement scope, SemanticIconTone tone)
        => ThemeBrushHelper.GetBrush(scope, "KoIconNeutralBrush");

    public static Style? TryGetIconStyle(SemanticIconTone tone)
    {
        if (Application.Current?.Resources is null)
        {
            return null;
        }

        return TryFindStyle(Application.Current.Resources, "KoIconNeutralStyle");
    }

    public static FontIcon CreateIcon(string glyph, SemanticIconTone tone, double fontSize = 14)
    {
        return new FontIcon
        {
            Glyph = glyph,
            FontSize = fontSize,
        };
    }

    public static FontIconSource CreateIconSource(string glyph, SemanticIconTone tone, FrameworkElement scope, double fontSize = 14)
    {
        return new FontIconSource
        {
            Glyph = glyph,
            FontSize = fontSize,
        };
    }

    public static void ApplyTone(FontIcon icon, SemanticIconTone tone)
    {
        icon.ClearValue(FrameworkElement.StyleProperty);
        icon.ClearValue(IconElement.ForegroundProperty);
    }

    public static void ApplyTone(IconElement icon, SemanticIconTone tone)
    {
        if (icon is FontIcon fontIcon)
        {
            ApplyTone(fontIcon, tone);
            return;
        }

        icon.ClearValue(IconElement.ForegroundProperty);
    }

    public static StackPanel CreateActionContent(
        string label,
        string glyph,
        SemanticIconTone tone,
        double iconSize = 12,
        double textSize = 12,
        FontWeight? fontWeight = null,
        double spacing = 6)
    {
        var text = new TextBlock
        {
            Text = label,
            FontSize = textSize,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (fontWeight.HasValue)
        {
            text.FontWeight = fontWeight.Value;
        }

        var icon = CreateIcon(glyph, tone, iconSize);
        icon.VerticalAlignment = VerticalAlignment.Center;

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = spacing,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, text },
        };
    }

    public static MenuFlyoutItem CreateMenuItem(
        string text,
        string glyph,
        SemanticIconTone tone,
        RoutedEventHandler? onClick = null)
    {
        var item = new MenuFlyoutItem
        {
            Text = text,
            Icon = CreateIcon(glyph, tone, 13),
        };
        if (onClick is not null)
        {
            item.Click += onClick;
        }

        return item;
    }

    /// <summary>
    /// No-op under Fluent 2 monochrome iconography: avoids walking the visual tree on
    /// navigation or injecting distracting multi-color icon overrides onto native WinUI 3 controls.
    /// </summary>
    public static void EnhanceVisualTree(DependencyObject? root)
    {
    }

    public static void EnhanceFlyout(FlyoutBase? flyout)
    {
    }

    public static void HookFlyoutEnhancement(FlyoutBase? flyout)
    {
    }

    public static void EnhanceMenuFlyoutItem(MenuFlyoutItem menuItem)
    {
    }

    public static SemanticIconTone InferTone(string? glyph, string? label) => SemanticIconTone.Blue;

    private static Style? TryFindStyle(ResourceDictionary dict, string key)
    {
        if (dict.TryGetValue(key, out var val) && val is Style found)
        {
            return found;
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            var nested = TryFindStyle(merged, key);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
