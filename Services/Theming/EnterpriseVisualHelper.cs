using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;
using Windows.UI.Text;

namespace KoAkademyDesktop.Services.Theming;

public static class EnterpriseVisualHelper
{
    public static bool ReduceAnimations { get; set; }

    public static NavigationTransitionInfo CreateNavigationTransition()
    {
        return ReduceAnimations
            ? new SuppressNavigationTransitionInfo()
            : new EntranceNavigationTransitionInfo();
    }

    public static void AttachSmoothOpacityTransition(UIElement element, int durationMs = 170)
    {
        element.OpacityTransition = ReduceAnimations
            ? null
            : new ScalarTransition
            {
                Duration = TimeSpan.FromMilliseconds(durationMs),
            };
    }

    /// <summary>
    /// Creates a crisp TextBlock that highlights case-insensitive matches of <paramref name="query"/>
    /// in warm brand accent bold text so search results are instantaneously scannable.
    /// </summary>
    public static TextBlock BuildHighlightedText(
        FrameworkElement scope,
        string text,
        string? query,
        double fontSize = 13,
        FontWeight? baseWeight = null,
        string? defaultFgKey = null,
        FontFamily? fontFamily = null)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = baseWeight ?? FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        if (fontFamily is not null)
        {
            tb.FontFamily = fontFamily;
        }

        if (!string.IsNullOrWhiteSpace(defaultFgKey))
        {
            tb.Foreground = ThemeBrushHelper.GetBrush(scope, defaultFgKey);
        }

        var safeText = text ?? string.Empty;
        var needle = query?.Trim();
        if (string.IsNullOrEmpty(needle) || safeText.Length == 0)
        {
            tb.Text = safeText;
            return tb;
        }

        var matchIdx = safeText.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (matchIdx < 0)
        {
            tb.Text = safeText;
            return tb;
        }

        var accentBrush = ThemeBrushHelper.GetBrush(scope, "KoBrandAccentTextBrush");
        var pos = 0;
        while (matchIdx >= 0)
        {
            if (matchIdx > pos)
            {
                tb.Inlines.Add(new Run { Text = safeText[pos..matchIdx] });
            }

            tb.Inlines.Add(new Run
            {
                Text = safeText.Substring(matchIdx, needle.Length),
                Foreground = accentBrush,
                FontWeight = FontWeights.Bold,
            });

            pos = matchIdx + needle.Length;
            matchIdx = pos < safeText.Length
                ? safeText.IndexOf(needle, pos, StringComparison.OrdinalIgnoreCase)
                : -1;
        }

        if (pos < safeText.Length)
        {
            tb.Inlines.Add(new Run { Text = safeText[pos..] });
        }

        return tb;
    }

    /// <summary>
    /// Calm, desaturated Fluent 2 tonal palette for program visualizations so charts stay
    /// visually distinguishable without introducing distracting neon colors.
    /// </summary>
    public static (SolidColorBrush Background, SolidColorBrush Foreground) GetProgramPalette(FrameworkElement scope, string? programCode)
    {
        var isDark = scope.ActualTheme == ElementTheme.Dark;
        var key = (programCode ?? string.Empty).Trim().ToUpperInvariant();

        var bucket = key switch
        {
            "BSCS" or "CS" => 0,
            "BSIT" or "IT" => 1,
            "BSA" or "BSAC" => 2,
            "BSBA" or "BA" => 3,
            "BSEE" or "BSCPE" or "BSCE" => 4,
            _ => Math.Abs(StableHash(key)) % 5,
        };

        return bucket switch
        {
            // Muted Slate Blue
            0 => isDark
                ? (new SolidColorBrush(Color.FromArgb(0x20, 0x60, 0xA5, 0xFA)), new SolidColorBrush(Color.FromArgb(0xFF, 0x8F, 0xB8, 0xE8)))
                : (new SolidColorBrush(Color.FromArgb(0x14, 0x2B, 0x5B, 0x84)), new SolidColorBrush(Color.FromArgb(0xFF, 0x2B, 0x5B, 0x84))),
            // Muted Sage Teal
            1 => isDark
                ? (new SolidColorBrush(Color.FromArgb(0x20, 0x5E, 0xB8, 0xB0)), new SolidColorBrush(Color.FromArgb(0xFF, 0x7E, 0xC4, 0xBC)))
                : (new SolidColorBrush(Color.FromArgb(0x14, 0x2C, 0x6E, 0x6B)), new SolidColorBrush(Color.FromArgb(0xFF, 0x2C, 0x6E, 0x6B))),
            // Muted Warm Sand
            2 => isDark
                ? (new SolidColorBrush(Color.FromArgb(0x20, 0xD9, 0xA8, 0x6C)), new SolidColorBrush(Color.FromArgb(0xFF, 0xDC, 0xB3, 0x7A)))
                : (new SolidColorBrush(Color.FromArgb(0x16, 0x8A, 0x5D, 0x26)), new SolidColorBrush(Color.FromArgb(0xFF, 0x8A, 0x5D, 0x26))),
            // Muted Slate Violet
            3 => isDark
                ? (new SolidColorBrush(Color.FromArgb(0x20, 0xA5, 0x94, 0xD1)), new SolidColorBrush(Color.FromArgb(0xFF, 0xB7, 0xA8, 0xDE)))
                : (new SolidColorBrush(Color.FromArgb(0x14, 0x5E, 0x4E, 0x8C)), new SolidColorBrush(Color.FromArgb(0xFF, 0x5E, 0x4E, 0x8C))),
            // Muted Forest Sage
            _ => isDark
                ? (new SolidColorBrush(Color.FromArgb(0x20, 0x73, 0xB8, 0x8D)), new SolidColorBrush(Color.FromArgb(0xFF, 0x8A, 0xC7, 0x9F)))
                : (new SolidColorBrush(Color.FromArgb(0x14, 0x2F, 0x6F, 0x4E)), new SolidColorBrush(Color.FromArgb(0xFF, 0x2F, 0x6F, 0x4E))),
        };
    }

    public static Border CreateProgramBadge(FrameworkElement scope, string? programCode, string? highlightQuery = null)
    {
        var code = string.IsNullOrWhiteSpace(programCode) ? "—" : programCode.Trim();
        var text = BuildHighlightedText(
            scope,
            code,
            highlightQuery,
            fontSize: 11,
            baseWeight: FontWeights.SemiBold,
            defaultFgKey: "TextFillColorPrimaryBrush");

        return new Border
        {
            Padding = new Thickness(7, 2, 7, 2),
            CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = ThemeBrushHelper.GetBrush(scope, "KoSurfaceSubtleBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(scope, "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = text,
        };
    }

    public static Border CreateMiniBar(FrameworkElement scope, double percent, string fillBrushKey, double width = 76)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        var fillWidth = Math.Round(width * clamped / 100.0);

        var track = new Border
        {
            Width = width,
            Height = 3.5,
            CornerRadius = new CornerRadius(2),
            Background = ThemeBrushHelper.GetBrush(scope, "KoSurfaceSubtleBrush"),
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        if (fillWidth > 0)
        {
            track.Child = new Border
            {
                Width = Math.Max(4, fillWidth),
                Height = 3.5,
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = ThemeBrushHelper.GetBrush(scope, fillBrushKey),
            };
        }

        return track;
    }

    public static StackPanel CreateStageDots(FrameworkElement scope, int completedCount, int totalSteps, string activeBrushKey, bool isCancelled = false)
    {
        var total = Math.Clamp(totalSteps, 2, 5);
        var activeBrush = ThemeBrushHelper.GetBrush(scope, isCancelled ? "KoDangerBrush" : activeBrushKey);
        var inactiveBrush = ThemeBrushHelper.GetBrush(scope, "CardStrokeColorDefaultBrush");

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
        };

        for (var i = 0; i < total; i++)
        {
            var isFilled = isCancelled ? i == 0 : i < completedCount;
            panel.Children.Add(new Ellipse
            {
                Width = 5,
                Height = 5,
                Fill = isFilled ? activeBrush : inactiveBrush,
            });
        }

        return panel;
    }

    public static Border CreateCategoryTile(FrameworkElement scope, string glyph, string softBrushKey, string fgBrushKey, double size = 30)
    {
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(6),
            Background = ThemeBrushHelper.GetBrush(scope, softBrushKey),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 13,
                Foreground = ThemeBrushHelper.GetBrush(scope, fgBrushKey),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private static int StableHash(string text)
    {
        unchecked
        {
            var hash = 23;
            foreach (var ch in text)
            {
                hash = (hash * 31) + ch;
            }
            return hash;
        }
    }
}
