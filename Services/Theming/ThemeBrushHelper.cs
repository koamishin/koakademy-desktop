using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Services.Theming;

public static class ThemeBrushHelper
{
    public static Brush GetBrush(FrameworkElement scope, string resourceKey)
    {
        var themeKey = scope.ActualTheme == ElementTheme.Light ? "Light" : "Dark";

        if (TryLookupInDictionary(Application.Current.Resources, themeKey, resourceKey, out var brush))
        {
            return brush;
        }

        if (Application.Current.Resources.TryGetValue(resourceKey, out var fallback) && fallback is Brush fallbackBrush)
        {
            return fallbackBrush;
        }

        return new SolidColorBrush(scope.ActualTheme == ElementTheme.Light
            ? Windows.UI.Color.FromArgb(255, 24, 24, 27)
            : Windows.UI.Color.FromArgb(255, 244, 244, 245));
    }

    private static bool TryLookupInDictionary(ResourceDictionary dict, string themeKey, string resourceKey, out Brush brush)
    {
        if (dict.ThemeDictionaries.TryGetValue(themeKey, out var themeObj)
            && themeObj is ResourceDictionary themeDict
            && themeDict.TryGetValue(resourceKey, out var val)
            && val is Brush found)
        {
            brush = found;
            return true;
        }

        foreach (var merged in dict.MergedDictionaries)
        {
            if (TryLookupInDictionary(merged, themeKey, resourceKey, out brush))
            {
                return true;
            }
        }

        brush = null!;
        return false;
    }
}
