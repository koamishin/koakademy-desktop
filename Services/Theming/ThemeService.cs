using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace KoAkademyDesktop.Services.Theming;

public sealed class ThemeService
{
    private readonly ServerProfileService _profileService;
    private Window? _attachedWindow;

    public ThemeService(ServerProfileService profileService)
    {
        _profileService = profileService;
    }

    public AppThemePreference CurrentTheme => _profileService.Preferences.Theme;

    public AppDensityPreference CurrentDensity => _profileService.Preferences.Density;

    public string CurrentAccentPreset => _profileService.Preferences.AccentPreset;

    public bool MatchInstitutionAccentColor => _profileService.Preferences.MatchInstitutionAccentColor;

    public string CurrentBackdropMaterial => _profileService.Preferences.BackdropMaterial;

    public int CurrentTextScalePercent => _profileService.Preferences.TextScalePercent;

    public bool CurrentReduceAnimations => _profileService.Preferences.ReduceAnimations;

    public event EventHandler? AppearanceChanged;

    public void AttachWindow(Window window)
    {
        _attachedWindow = window;
        var prefs = _profileService.Preferences;
        EnterpriseVisualHelper.ReduceAnimations = prefs.ReduceAnimations;
        ApplyTheme(prefs.Theme, persist: false);
        ApplyDensity(prefs.Density, persist: false);
        ApplyBackdrop(prefs.BackdropMaterial, persist: false);
        ApplyTextScale(prefs.TextScalePercent, persist: false);
        ApplyAccentColor(
            prefs.AccentPreset,
            _profileService.GetActiveProfile().BrandingThemeColor,
            prefs.MatchInstitutionAccentColor,
            persist: false);
    }

    public void ApplyAllFromPreferences(string? institutionThemeColor = null)
    {
        var prefs = _profileService.Preferences;
        EnterpriseVisualHelper.ReduceAnimations = prefs.ReduceAnimations;
        ApplyTheme(prefs.Theme, persist: false);
        ApplyDensity(prefs.Density, persist: false);
        ApplyBackdrop(prefs.BackdropMaterial, persist: false);
        ApplyTextScale(prefs.TextScalePercent, persist: false);
        ApplyAccentColor(
            prefs.AccentPreset,
            institutionThemeColor ?? _profileService.GetActiveProfile().BrandingThemeColor,
            prefs.MatchInstitutionAccentColor,
            persist: false);
    }

    public void ApplyTheme(AppThemePreference preference, bool persist = true)
    {
        if (persist)
        {
            _profileService.UpdatePreferences(p => p with { Theme = preference });
        }

        if (_attachedWindow?.Content is FrameworkElement root)
        {
            root.RequestedTheme = preference switch
            {
                AppThemePreference.Light => ElementTheme.Light,
                AppThemePreference.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default,
            };

            UpdateTitleBarCaptionColors(root.ActualTheme);
        }

        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ToggleLightDark()
    {
        var isCurrentlyDark = _attachedWindow?.Content is FrameworkElement root
            ? root.ActualTheme == ElementTheme.Dark
            : CurrentTheme == AppThemePreference.Dark;

        ApplyTheme(isCurrentlyDark ? AppThemePreference.Light : AppThemePreference.Dark);
    }

    public void ApplyDensity(AppDensityPreference density, bool persist = true)
    {
        if (persist)
        {
            _profileService.UpdatePreferences(p => p with { Density = density });
        }

        var resources = Application.Current.Resources;
        if (density == AppDensityPreference.Compact)
        {
            resources["KoPagePadding"] = new Thickness(18, 12, 18, 16);
            resources["KoCardPadding"] = new Thickness(12, 10, 12, 10);
            resources["KoSectionSpacing"] = 12.0;
            resources["KoRowHeight"] = 36.0;
        }
        else
        {
            resources["KoPagePadding"] = new Thickness(28, 20, 28, 24);
            resources["KoCardPadding"] = new Thickness(18, 16, 18, 16);
            resources["KoSectionSpacing"] = 20.0;
            resources["KoRowHeight"] = 46.0;
        }

        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetAccentPreset(string preset)
    {
        ApplyAccentColor(preset, _profileService.GetActiveProfile().BrandingThemeColor, matchInstitution: false, persist: true);
    }

    public void ApplyAccentColor(
        string preset,
        string? institutionHex = null,
        bool matchInstitution = false,
        bool persist = true)
    {
        if (persist)
        {
            _profileService.UpdatePreferences(p => p with
            {
                AccentPreset = preset,
                MatchInstitutionAccentColor = matchInstitution,
            });
        }

        var (lightAccent, lightHover, darkAccent, darkHover, darkText, darkButtonFg) =
            matchInstitution && TryParseHexColor(institutionHex, out var brandBase)
                ? BuildPaletteFromColor(brandBase)
                : ResolvePresetPalette(preset);

        var lightSoft = Color.FromArgb(0x18, lightAccent.R, lightAccent.G, lightAccent.B);
        var darkSoft = Color.FromArgb(0x22, darkAccent.R, darkAccent.G, darkAccent.B);

        UpdateThemeDictionaryBrushes("Light", lightAccent, lightHover, lightSoft, lightHover, darkButtonFg: null);
        UpdateThemeDictionaryBrushes("Dark", darkAccent, darkHover, darkSoft, darkText, darkButtonFg);

        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyBackdrop(string material, bool persist = true)
    {
        var normalized = material switch
        {
            "MicaAlt" => "MicaAlt",
            "Acrylic" => "Acrylic",
            "Solid" => "Solid",
            _ => "Mica",
        };

        if (persist)
        {
            _profileService.UpdatePreferences(p => p with { BackdropMaterial = normalized });
        }

        if (_attachedWindow is not null)
        {
            try
            {
                _attachedWindow.SystemBackdrop = normalized switch
                {
                    "MicaAlt" => new MicaBackdrop { Kind = MicaKind.BaseAlt },
                    "Acrylic" => new DesktopAcrylicBackdrop(),
                    "Solid" => null,
                    _ => new MicaBackdrop { Kind = MicaKind.Base },
                };
            }
            catch
            {
                // Older Windows 10 builds may not support MicaAlt; fall back gracefully.
            }
        }

        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyTextScale(int percent, bool persist = true)
    {
        var clamped = percent switch
        {
            <= 95 => 95,
            >= 120 => 120,
            >= 110 => 110,
            _ => 100,
        };

        if (persist)
        {
            _profileService.UpdatePreferences(p => p with { TextScalePercent = clamped });
        }

        var factor = clamped / 100.0;
        var resources = Application.Current.Resources;
        resources["ControlContentThemeFontSize"] = Math.Round(14.0 * factor, 1);
        resources["BodyTextBlockFontSize"] = Math.Round(14.0 * factor, 1);

        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyReduceAnimations(bool reduce, bool persist = true)
    {
        if (persist)
        {
            _profileService.UpdatePreferences(p => p with { ReduceAnimations = reduce });
        }

        EnterpriseVisualHelper.ReduceAnimations = reduce;
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateTitleBarCaptionColors(ElementTheme actualTheme)
    {
        if (_attachedWindow is null || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var titleBar = _attachedWindow.AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

        if (actualTheme == ElementTheme.Dark)
        {
            titleBar.ButtonForegroundColor = Colors.White;
            titleBar.ButtonHoverForegroundColor = Colors.White;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(40, 255, 255, 255);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(140, 255, 255, 255);
        }
        else
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 24, 24, 27);
            titleBar.ButtonHoverForegroundColor = Colors.Black;
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(16, 0, 0, 0);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(28, 0, 0, 0);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(120, 24, 24, 27);
        }
    }

    private static void UpdateThemeDictionaryBrushes(
        string themeKey,
        Color accent,
        Color hover,
        Color soft,
        Color text,
        Color? darkButtonFg)
    {
        foreach (var dict in Application.Current.Resources.MergedDictionaries)
        {
            if (dict.ThemeDictionaries.TryGetValue(themeKey, out var obj) && obj is ResourceDictionary themeDict)
            {
                SetBrushColor(themeDict, "KoBrandAccentBrush", accent);
                SetBrushColor(themeDict, "KoBrandAccentHoverBrush", hover);
                SetBrushColor(themeDict, "KoBrandAccentSoftBrush", soft);
                SetBrushColor(themeDict, "KoBrandAccentTextBrush", text);
                if (darkButtonFg.HasValue)
                {
                    SetBrushColor(themeDict, "KoPrimaryButtonBgBrush", accent);
                    SetBrushColor(themeDict, "KoPrimaryButtonFgBrush", darkButtonFg.Value);
                }
            }
        }
    }

    private static void SetBrushColor(ResourceDictionary dict, string key, Color color)
    {
        if (dict.TryGetValue(key, out var existing) && existing is SolidColorBrush brush)
        {
            brush.Color = color;
        }
    }

    private static (Color LightAccent, Color LightHover, Color DarkAccent, Color DarkHover, Color DarkText, Color DarkButtonFg) ResolvePresetPalette(string preset) =>
        preset switch
        {
            "Indigo" => (Color.FromArgb(255, 79, 70, 229), Color.FromArgb(255, 67, 56, 202), Color.FromArgb(255, 129, 140, 248), Color.FromArgb(255, 99, 102, 241), Color.FromArgb(255, 165, 180, 252), Color.FromArgb(255, 15, 23, 42)),
            "Emerald" => (Color.FromArgb(255, 5, 150, 105), Color.FromArgb(255, 4, 120, 87), Color.FromArgb(255, 52, 211, 153), Color.FromArgb(255, 16, 185, 129), Color.FromArgb(255, 110, 231, 183), Color.FromArgb(255, 6, 78, 59)),
            "Rose" => (Color.FromArgb(255, 225, 29, 72), Color.FromArgb(255, 190, 18, 60), Color.FromArgb(255, 251, 113, 133), Color.FromArgb(255, 244, 63, 94), Color.FromArgb(255, 253, 164, 175), Color.FromArgb(255, 24, 24, 27)),
            "Cyan" => (Color.FromArgb(255, 8, 145, 178), Color.FromArgb(255, 14, 116, 144), Color.FromArgb(255, 34, 211, 238), Color.FromArgb(255, 6, 182, 212), Color.FromArgb(255, 103, 232, 249), Color.FromArgb(255, 15, 23, 42)),
            "Slate" => (Color.FromArgb(255, 71, 85, 105), Color.FromArgb(255, 51, 65, 85), Color.FromArgb(255, 148, 163, 184), Color.FromArgb(255, 100, 116, 139), Color.FromArgb(255, 203, 213, 225), Color.FromArgb(255, 15, 23, 42)),
            _ => (Color.FromArgb(255, 217, 119, 6), Color.FromArgb(255, 180, 83, 9), Color.FromArgb(255, 245, 158, 11), Color.FromArgb(255, 217, 119, 6), Color.FromArgb(255, 251, 191, 36), Color.FromArgb(255, 24, 24, 27)),
        };

    private static (Color LightAccent, Color LightHover, Color DarkAccent, Color DarkHover, Color DarkText, Color DarkButtonFg) BuildPaletteFromColor(Color baseColor)
    {
        var lightAccent = ScaleColor(baseColor, 0.88);
        var lightHover = ScaleColor(baseColor, 0.72);
        var darkAccent = MixTowardWhite(baseColor, 0.14);
        var darkHover = baseColor;
        var darkText = MixTowardWhite(baseColor, 0.34);

        // Compute relative luminance for crisp dark-mode primary button foreground contrast.
        var luminance = (0.2126 * darkAccent.R + 0.7152 * darkAccent.G + 0.0722 * darkAccent.B) / 255.0;
        var btnFg = luminance > 0.52 ? Color.FromArgb(255, 24, 24, 27) : Colors.White;
        return (lightAccent, lightHover, darkAccent, darkHover, darkText, btnFg);
    }

    private static Color ScaleColor(Color c, double factor) =>
        Color.FromArgb(255, (byte)Math.Clamp(c.R * factor, 0, 255), (byte)Math.Clamp(c.G * factor, 0, 255), (byte)Math.Clamp(c.B * factor, 0, 255));

    private static Color MixTowardWhite(Color c, double amount) =>
        Color.FromArgb(
            255,
            (byte)Math.Clamp(c.R + (255 - c.R) * amount, 0, 255),
            (byte)Math.Clamp(c.G + (255 - c.G) * amount, 0, 255),
            (byte)Math.Clamp(c.B + (255 - c.B) * amount, 0, 255));

    private static bool TryParseHexColor(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var trimmed = hex.Trim().TrimStart('#');
        if (trimmed.Length == 6
            && byte.TryParse(trimmed[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            && byte.TryParse(trimmed[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            && byte.TryParse(trimmed[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            color = Color.FromArgb(255, r, g, b);
            return true;
        }
        return false;
    }
}
