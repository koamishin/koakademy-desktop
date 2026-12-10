using System.Globalization;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace KoAkademyDesktop.Services.Theming;

public sealed class ThemeService
{
    private readonly ServerProfileService _profileService;
    private readonly List<Window> _secondaryWindows = [];
    private Window? _attachedWindow;
    private string? _liveAccentPreset;
    private bool? _liveMatchInstitution;

    public ThemeService(ServerProfileService profileService)
    {
        _profileService = profileService;
    }

    public AppThemePreference CurrentTheme => _profileService.Preferences.Theme;

    public AppDensityPreference CurrentDensity => _profileService.Preferences.Density;

    public string CurrentAccentPreset => _liveAccentPreset ?? _profileService.Preferences.AccentPreset;

    public bool MatchInstitutionAccentColor => _liveMatchInstitution ?? _profileService.Preferences.MatchInstitutionAccentColor;

    public string CurrentBackdropMaterial => _profileService.Preferences.BackdropMaterial;

    public int CurrentTextScalePercent => _profileService.Preferences.TextScalePercent;

    public bool CurrentReduceAnimations => _profileService.Preferences.ReduceAnimations;

    /// <summary>
    /// True while <see cref="ForceLiveThemeRefresh"/> is cycling RequestedTheme to repaint
    /// mounted WinUI 3 controls. Theme-change listeners should ignore transient flips while true.
    /// </summary>
    public bool IsRefreshingTheme { get; private set; }

    public event EventHandler? AppearanceChanged;

    public void AttachWindow(Window window)
    {
        _attachedWindow = window;
        ApplyAllFromPreferences(_profileService.GetActiveProfile().BrandingThemeColor
            ?? (BrandConfig.IsWhiteLabelBuild ? BrandConfig.DefaultPrimaryHex : null));
    }

    public void RegisterSecondaryWindow(Window window)
    {
        if (!_secondaryWindows.Contains(window))
        {
            _secondaryWindows.Add(window);
        }

        ApplyThemeToWindow(window, CurrentTheme);
        ApplyBackdropToWindow(window, NormalizeBackdrop(CurrentBackdropMaterial));
    }

    public void UnregisterSecondaryWindow(Window window)
    {
        _secondaryWindows.Remove(window);
    }

    public void ApplyAllFromPreferences(string? institutionThemeColor = null)
    {
        var prefs = _profileService.Preferences;
        EnterpriseVisualHelper.ReduceAnimations = prefs.ReduceAnimations;
        ApplyThemeCore(prefs.Theme);
        ApplyDensityResources(prefs.Density);
        ApplyTextScaleResources(prefs.TextScalePercent);
        _liveAccentPreset = prefs.AccentPreset;
        _liveMatchInstitution = prefs.MatchInstitutionAccentColor;
        ApplyAccentResources(
            prefs.AccentPreset,
            institutionThemeColor
            ?? _profileService.GetActiveProfile().BrandingThemeColor
            ?? (BrandConfig.IsWhiteLabelBuild ? BrandConfig.DefaultPrimaryHex : null),
            prefs.MatchInstitutionAccentColor);
        ApplyBackdropCore(NormalizeBackdrop(prefs.BackdropMaterial));
        ForceLiveThemeRefresh();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyTheme(AppThemePreference preference, bool persist = true)
    {
        if (persist)
        {
            _profileService.UpdatePreferences(p => p with { Theme = preference });
        }

        ApplyThemeCore(preference);
        ApplyBackdropCore(NormalizeBackdrop(CurrentBackdropMaterial));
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

        ApplyDensityResources(density);
        ForceLiveThemeRefresh();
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

        _liveAccentPreset = preset;
        _liveMatchInstitution = matchInstitution;
        ApplyAccentResources(preset, institutionHex, matchInstitution);
        ForceLiveThemeRefresh();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ApplyBackdrop(string material, bool persist = true)
    {
        var normalized = NormalizeBackdrop(material);
        if (persist)
        {
            _profileService.UpdatePreferences(p => p with { BackdropMaterial = normalized });
        }

        ApplyBackdropCore(normalized);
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

        ApplyTextScaleResources(clamped);
        ForceLiveThemeRefresh();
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

    /// <summary>
    /// Standard WinUI 3 live visual tree refresh pattern (used by WinUI 3 Gallery, Files, Dev Home):
    /// briefly toggling RequestedTheme to the opposite theme and immediately back forces every
    /// already-mounted control to re-evaluate {ThemeResource} brushes, fonts, and spacing in 1 frame.
    /// </summary>
    public void ForceLiveThemeRefresh()
    {
        if (IsRefreshingTheme)
        {
            return;
        }

        IsRefreshingTheme = true;
        try
        {
            RefreshWindowTheme(_attachedWindow);
            foreach (var win in _secondaryWindows.ToList())
            {
                RefreshWindowTheme(win);
            }
        }
        finally
        {
            IsRefreshingTheme = false;
        }
    }

    public Color GetPreviewAccentColor(string preset, string? institutionHex = null)
    {
        if (string.Equals(preset, "Institution", StringComparison.OrdinalIgnoreCase)
            && TryParseHexColor(institutionHex, out var brand))
        {
            return brand;
        }

        return ResolveAccentRamp(preset, institutionHex, matchInstitution: false).Base;
    }

    public void UpdateTitleBarCaptionColors(ElementTheme actualTheme)
    {
        UpdateWindowTitleBarCaptionColors(_attachedWindow, actualTheme);
        if (NormalizeBackdrop(CurrentBackdropMaterial) == "Solid"
            && _attachedWindow?.Content is Panel rootPanel)
        {
            rootPanel.Background = ThemeBrushHelper.GetBrush(rootPanel, "KoWindowBgBrush");
        }
    }

    private void ApplyThemeCore(AppThemePreference preference)
    {
        ApplyThemeToWindow(_attachedWindow, preference);
        foreach (var win in _secondaryWindows.ToList())
        {
            ApplyThemeToWindow(win, preference);
        }
    }

    private void ApplyThemeToWindow(Window? window, AppThemePreference preference)
    {
        if (window?.Content is not FrameworkElement root)
        {
            return;
        }

        root.RequestedTheme = preference switch
        {
            AppThemePreference.Light => ElementTheme.Light,
            AppThemePreference.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };

        UpdateWindowTitleBarCaptionColors(window, root.ActualTheme);
    }

    private void RefreshWindowTheme(Window? window)
    {
        if (window?.Content is not FrameworkElement root)
        {
            return;
        }

        var originalRequested = root.RequestedTheme;
        var opposite = root.ActualTheme == ElementTheme.Dark
            ? ElementTheme.Light
            : ElementTheme.Dark;

        root.RequestedTheme = opposite;
        root.RequestedTheme = originalRequested;

        UpdateWindowTitleBarCaptionColors(window, root.ActualTheme);
        if (NormalizeBackdrop(CurrentBackdropMaterial) == "Solid" && root is Panel rootPanel)
        {
            rootPanel.Background = ThemeBrushHelper.GetBrush(rootPanel, "KoWindowBgBrush");
        }
    }

    private void ApplyBackdropCore(string normalized)
    {
        ApplyBackdropToWindow(_attachedWindow, normalized);
        foreach (var win in _secondaryWindows.ToList())
        {
            ApplyBackdropToWindow(win, normalized);
        }
    }

    private static void ApplyBackdropToWindow(Window? window, string normalized)
    {
        if (window is null)
        {
            return;
        }

        try
        {
            window.SystemBackdrop = normalized switch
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

        if (window.Content is Panel rootPanel)
        {
            rootPanel.Background = normalized == "Solid"
                ? ThemeBrushHelper.GetBrush(rootPanel, "KoWindowBgBrush")
                : null;
        }
    }

    private static string NormalizeBackdrop(string? material) =>
        material switch
        {
            "MicaAlt" => "MicaAlt",
            "Acrylic" => "Acrylic",
            "Solid" => "Solid",
            _ => "Mica",
        };

    private static void ApplyDensityResources(AppDensityPreference density)
    {
        var pagePadding = density == AppDensityPreference.Compact
            ? new Thickness(18, 12, 18, 16)
            : new Thickness(28, 20, 28, 24);
        var cardPadding = density == AppDensityPreference.Compact
            ? new Thickness(12, 10, 12, 10)
            : new Thickness(18, 16, 18, 16);
        var sectionSpacing = density == AppDensityPreference.Compact ? 12.0 : 18.0;
        var rowHeight = density == AppDensityPreference.Compact ? 38.0 : 52.0;

        SetResourceAcrossAllScopes("KoPagePadding", pagePadding);
        SetResourceAcrossAllScopes("KoCardPadding", cardPadding);
        SetResourceAcrossAllScopes("KoSectionSpacing", sectionSpacing);
        SetResourceAcrossAllScopes("KoRowHeight", rowHeight);
    }

    private static void ApplyTextScaleResources(int clampedPercent)
    {
        var factor = clampedPercent / 100.0;
        var scaledBody = Math.Round(14.0 * factor, 1);
        SetResourceAcrossAllScopes("ControlContentThemeFontSize", scaledBody);
        SetResourceAcrossAllScopes("BodyTextBlockFontSize", scaledBody);
    }

    private static void ApplyAccentResources(string preset, string? institutionHex, bool matchInstitution)
    {
        var ramp = ResolveAccentRamp(preset, institutionHex, matchInstitution);
        var resources = Application.Current.Resources;

        // 1. Update WinUI 3 Fluent system accent Color tokens at application scope
        resources["SystemAccentColor"] = ramp.Base;
        resources["SystemAccentColorLight1"] = ramp.Light1;
        resources["SystemAccentColorLight2"] = ramp.Light2;
        resources["SystemAccentColorLight3"] = ramp.Light3;
        resources["SystemAccentColorDark1"] = ramp.Dark1;
        resources["SystemAccentColorDark2"] = ramp.Dark2;
        resources["SystemAccentColorDark3"] = ramp.Dark3;

        // 2. Light theme Fluent 2 + KoAkademy accent brushes
        var lightDefault = ramp.Dark1;
        var lightHover = WithAlpha(ramp.Dark1, 0xE6);
        var lightPressed = WithAlpha(ramp.Dark1, 0xCC);
        var lightSoft = WithAlpha(ramp.Base, 0x1A);
        var lightTextPrimary = ramp.Dark2;
        var lightTextSecondary = ramp.Dark3;
        var lightTextTertiary = ramp.Dark1;
        var lightOnAccent = GetContrastForeground(lightDefault);
        var lightOnAccentSecondary = WithAlpha(lightOnAccent, 0xB3);

        ApplyThemeAccentBrushes(
            "Light",
            accentDefault: lightDefault,
            accentHover: lightHover,
            accentPressed: lightPressed,
            accentSoft: lightSoft,
            accentTextPrimary: lightTextPrimary,
            accentTextSecondary: lightTextSecondary,
            accentTextTertiary: lightTextTertiary,
            onAccentPrimary: lightOnAccent,
            onAccentSecondary: lightOnAccentSecondary,
            primaryButtonBg: lightDefault,
            primaryButtonFg: lightOnAccent);

        // 3. Dark theme (+ Default fallback) Fluent 2 + KoAkademy accent brushes
        var darkDefault = ramp.Light2;
        var darkHover = WithAlpha(ramp.Light2, 0xE6);
        var darkPressed = WithAlpha(ramp.Light2, 0xCC);
        var darkSoft = WithAlpha(ramp.Light2, 0x24);
        var darkTextPrimary = ramp.Light3;
        var darkTextSecondary = ramp.Light3;
        var darkTextTertiary = ramp.Light2;
        var darkOnAccent = GetContrastForeground(darkDefault);
        var darkOnAccentSecondary = WithAlpha(darkOnAccent, 0x99);

        ApplyThemeAccentBrushes(
            "Dark",
            accentDefault: darkDefault,
            accentHover: darkHover,
            accentPressed: darkPressed,
            accentSoft: darkSoft,
            accentTextPrimary: darkTextPrimary,
            accentTextSecondary: darkTextSecondary,
            accentTextTertiary: darkTextTertiary,
            onAccentPrimary: darkOnAccent,
            onAccentSecondary: darkOnAccentSecondary,
            primaryButtonBg: darkDefault,
            primaryButtonFg: darkOnAccent);

        ApplyThemeAccentBrushes(
            "Default",
            accentDefault: darkDefault,
            accentHover: darkHover,
            accentPressed: darkPressed,
            accentSoft: darkSoft,
            accentTextPrimary: darkTextPrimary,
            accentTextSecondary: darkTextSecondary,
            accentTextTertiary: darkTextTertiary,
            onAccentPrimary: darkOnAccent,
            onAccentSecondary: darkOnAccentSecondary,
            primaryButtonBg: darkDefault,
            primaryButtonFg: darkOnAccent);
    }

    private static void ApplyThemeAccentBrushes(
        string themeKey,
        Color accentDefault,
        Color accentHover,
        Color accentPressed,
        Color accentSoft,
        Color accentTextPrimary,
        Color accentTextSecondary,
        Color accentTextTertiary,
        Color onAccentPrimary,
        Color onAccentSecondary,
        Color primaryButtonBg,
        Color primaryButtonFg)
    {
        var targets = new List<ResourceDictionary>
        {
            GetOrCreateThemeDictionary(Application.Current.Resources, themeKey),
        };

        foreach (var merged in Application.Current.Resources.MergedDictionaries)
        {
            if (merged is XamlControlsResources)
            {
                continue;
            }

            if (merged.ThemeDictionaries.TryGetValue(themeKey, out var obj) && obj is ResourceDictionary mergedTheme)
            {
                targets.Add(mergedTheme);
            }
        }

        foreach (var dict in targets)
        {
            // Core Fluent 2 Accent Fill & Text Tokens
            SetBrush(dict, "AccentFillColorDefaultBrush", accentDefault);
            SetBrush(dict, "AccentFillColorSecondaryBrush", accentHover);
            SetBrush(dict, "AccentFillColorTertiaryBrush", accentPressed);
            SetBrush(dict, "AccentFillColorSelectedTextBackgroundBrush", accentDefault);
            SetBrush(dict, "AccentTextFillColorPrimaryBrush", accentTextPrimary);
            SetBrush(dict, "AccentTextFillColorSecondaryBrush", accentTextSecondary);
            SetBrush(dict, "AccentTextFillColorTertiaryBrush", accentTextTertiary);
            SetBrush(dict, "TextOnAccentFillColorPrimaryBrush", onAccentPrimary);
            SetBrush(dict, "TextOnAccentFillColorSecondaryBrush", onAccentSecondary);

            // Legacy / SystemControl Accent aliases used by some WinUI 3 templates
            SetBrush(dict, "SystemControlHighlightAccentBrush", accentDefault);
            SetBrush(dict, "SystemControlForegroundAccentBrush", accentTextPrimary);
            SetBrush(dict, "SystemControlBackgroundAccentBrush", accentDefault);

            // AccentButtonStyle
            SetBrush(dict, "AccentButtonBackground", accentDefault);
            SetBrush(dict, "AccentButtonBackgroundPointerOver", accentHover);
            SetBrush(dict, "AccentButtonBackgroundPressed", accentPressed);
            SetBrush(dict, "AccentButtonForeground", onAccentPrimary);
            SetBrush(dict, "AccentButtonForegroundPointerOver", onAccentPrimary);
            SetBrush(dict, "AccentButtonForegroundPressed", onAccentSecondary);

            // NavigationView active pill & SelectorBar indicator
            SetBrush(dict, "NavigationViewSelectionIndicatorForeground", accentDefault);
            SetBrush(dict, "SelectorBarItemSelectedIndicatorColor", accentDefault);

            // ToggleSwitch
            SetBrush(dict, "ToggleSwitchFillOn", accentDefault);
            SetBrush(dict, "ToggleSwitchFillOnPointerOver", accentHover);
            SetBrush(dict, "ToggleSwitchFillOnPressed", accentPressed);
            SetBrush(dict, "ToggleSwitchStrokeOn", accentDefault);
            SetBrush(dict, "ToggleSwitchStrokeOnPointerOver", accentHover);
            SetBrush(dict, "ToggleSwitchStrokeOnPressed", accentPressed);
            SetBrush(dict, "ToggleSwitchKnobFillOn", onAccentPrimary);
            SetBrush(dict, "ToggleSwitchKnobFillOnPointerOver", onAccentPrimary);
            SetBrush(dict, "ToggleSwitchKnobFillOnPressed", onAccentPrimary);

            // CheckBox
            SetBrush(dict, "CheckBoxCheckBackgroundFillChecked", accentDefault);
            SetBrush(dict, "CheckBoxCheckBackgroundFillCheckedPointerOver", accentHover);
            SetBrush(dict, "CheckBoxCheckBackgroundFillCheckedPressed", accentPressed);
            SetBrush(dict, "CheckBoxCheckBackgroundStrokeChecked", accentDefault);
            SetBrush(dict, "CheckBoxCheckBackgroundStrokeCheckedPointerOver", accentHover);
            SetBrush(dict, "CheckBoxCheckBackgroundStrokeCheckedPressed", accentPressed);
            SetBrush(dict, "CheckBoxCheckGlyphForegroundChecked", onAccentPrimary);
            SetBrush(dict, "CheckBoxCheckGlyphForegroundCheckedPointerOver", onAccentPrimary);
            SetBrush(dict, "CheckBoxCheckGlyphForegroundCheckedPressed", onAccentPrimary);

            // RadioButton, TextBox focus underline, ProgressBar, ProgressRing, HyperlinkButton
            SetBrush(dict, "RadioButtonOuterEllipseCheckedStroke", accentDefault);
            SetBrush(dict, "RadioButtonOuterEllipseCheckedFill", accentDefault);
            SetBrush(dict, "TextControlBorderBrushFocused", accentDefault);
            SetBrush(dict, "TextControlSelectionHighlightColor", accentDefault);
            SetBrush(dict, "ProgressBarForeground", accentDefault);
            SetBrush(dict, "ProgressRingForeground", accentDefault);
            SetBrush(dict, "HyperlinkButtonForeground", accentTextPrimary);
            SetBrush(dict, "HyperlinkButtonForegroundPointerOver", accentTextSecondary);
            SetBrush(dict, "HyperlinkButtonForegroundPressed", accentTextTertiary);

            // KoAkademy custom brand accent tokens
            SetBrush(dict, "KoBrandAccentBrush", accentDefault);
            SetBrush(dict, "KoBrandAccentHoverBrush", accentHover);
            SetBrush(dict, "KoBrandAccentSoftBrush", accentSoft);
            SetBrush(dict, "KoBrandAccentTextBrush", accentTextPrimary);
            SetBrush(dict, "KoPrimaryButtonBgBrush", primaryButtonBg);
            SetBrush(dict, "KoPrimaryButtonFgBrush", primaryButtonFg);
        }
    }

    private static void SetBrush(ResourceDictionary dict, string key, Color color)
    {
        if (dict.TryGetValue(key, out var existing) && existing is SolidColorBrush existingBrush)
        {
            existingBrush.Color = color;
        }

        // Replacing with a fresh SolidColorBrush guarantees {ThemeResource} re-evaluation
        // detects a reference change during ForceLiveThemeRefresh() and repaints immediately.
        dict[key] = new SolidColorBrush(color);
    }

    private static void SetResourceAcrossAllScopes(string key, object value)
    {
        var appRes = Application.Current.Resources;
        appRes[key] = value;

        foreach (var themeKey in new[] { "Light", "Dark", "Default" })
        {
            GetOrCreateThemeDictionary(appRes, themeKey)[key] = value;
            foreach (var merged in appRes.MergedDictionaries)
            {
                if (merged is XamlControlsResources)
                {
                    continue;
                }

                if (merged.ThemeDictionaries.TryGetValue(themeKey, out var obj) && obj is ResourceDictionary mergedTheme)
                {
                    mergedTheme[key] = value;
                }
            }
        }
    }

    private static ResourceDictionary GetOrCreateThemeDictionary(ResourceDictionary owner, string themeKey)
    {
        if (owner.ThemeDictionaries.TryGetValue(themeKey, out var existing) && existing is ResourceDictionary dict)
        {
            return dict;
        }

        var created = new ResourceDictionary();
        owner.ThemeDictionaries[themeKey] = created;
        return created;
    }

    private static void UpdateWindowTitleBarCaptionColors(Window? window, ElementTheme actualTheme)
    {
        if (window is null || !AppWindowTitleBar.IsCustomizationSupported())
        {
            return;
        }

        var titleBar = window.AppWindow.TitleBar;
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

    private readonly record struct AccentRamp(
        Color Base,
        Color Light1,
        Color Light2,
        Color Light3,
        Color Dark1,
        Color Dark2,
        Color Dark3);

    private static AccentRamp ResolveAccentRamp(string preset, string? institutionHex, bool matchInstitution)
    {
        if (matchInstitution && TryParseHexColor(institutionHex, out var brandBase))
        {
            return BuildRampFromBase(brandBase);
        }

        if (string.IsNullOrWhiteSpace(preset) || string.Equals(preset, "System", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveWindowsSystemAccentRamp();
        }

        return preset switch
        {
            "Indigo" => new AccentRamp(
                Base: Color.FromArgb(255, 99, 102, 241),
                Light1: Color.FromArgb(255, 118, 123, 245),
                Light2: Color.FromArgb(255, 129, 140, 248),
                Light3: Color.FromArgb(255, 165, 180, 252),
                Dark1: Color.FromArgb(255, 79, 70, 229),
                Dark2: Color.FromArgb(255, 67, 56, 202),
                Dark3: Color.FromArgb(255, 55, 48, 163)),
            "Emerald" => new AccentRamp(
                Base: Color.FromArgb(255, 16, 185, 129),
                Light1: Color.FromArgb(255, 34, 197, 143),
                Light2: Color.FromArgb(255, 52, 211, 153),
                Light3: Color.FromArgb(255, 110, 231, 183),
                Dark1: Color.FromArgb(255, 5, 150, 105),
                Dark2: Color.FromArgb(255, 4, 120, 87),
                Dark3: Color.FromArgb(255, 6, 95, 70)),
            "Rose" => new AccentRamp(
                Base: Color.FromArgb(255, 244, 63, 94),
                Light1: Color.FromArgb(255, 248, 88, 114),
                Light2: Color.FromArgb(255, 251, 113, 133),
                Light3: Color.FromArgb(255, 253, 164, 175),
                Dark1: Color.FromArgb(255, 225, 29, 72),
                Dark2: Color.FromArgb(255, 190, 18, 60),
                Dark3: Color.FromArgb(255, 159, 18, 57)),
            "Cyan" => new AccentRamp(
                Base: Color.FromArgb(255, 6, 182, 212),
                Light1: Color.FromArgb(255, 20, 198, 226),
                Light2: Color.FromArgb(255, 34, 211, 238),
                Light3: Color.FromArgb(255, 103, 232, 249),
                Dark1: Color.FromArgb(255, 8, 145, 178),
                Dark2: Color.FromArgb(255, 14, 116, 144),
                Dark3: Color.FromArgb(255, 21, 94, 117)),
            "Slate" => new AccentRamp(
                Base: Color.FromArgb(255, 100, 116, 139),
                Light1: Color.FromArgb(255, 124, 140, 162),
                Light2: Color.FromArgb(255, 148, 163, 184),
                Light3: Color.FromArgb(255, 203, 213, 225),
                Dark1: Color.FromArgb(255, 71, 85, 105),
                Dark2: Color.FromArgb(255, 51, 65, 85),
                Dark3: Color.FromArgb(255, 30, 41, 59)),
            "Amber" => new AccentRamp(
                Base: Color.FromArgb(255, 245, 158, 11),
                Light1: Color.FromArgb(255, 248, 174, 34),
                Light2: Color.FromArgb(255, 245, 158, 11),
                Light3: Color.FromArgb(255, 251, 191, 36),
                Dark1: Color.FromArgb(255, 217, 119, 6),
                Dark2: Color.FromArgb(255, 180, 83, 9),
                Dark3: Color.FromArgb(255, 146, 64, 14)),
            _ => ResolveWindowsSystemAccentRamp(),
        };
    }

    private static AccentRamp ResolveWindowsSystemAccentRamp()
    {
        try
        {
            var ui = new UISettings();
            return new AccentRamp(
                Base: ui.GetColorValue(UIColorType.Accent),
                Light1: ui.GetColorValue(UIColorType.AccentLight1),
                Light2: ui.GetColorValue(UIColorType.AccentLight2),
                Light3: ui.GetColorValue(UIColorType.AccentLight3),
                Dark1: ui.GetColorValue(UIColorType.AccentDark1),
                Dark2: ui.GetColorValue(UIColorType.AccentDark2),
                Dark3: ui.GetColorValue(UIColorType.AccentDark3));
        }
        catch
        {
            return BuildRampFromBase(Color.FromArgb(255, 0, 120, 212));
        }
    }

    private static AccentRamp BuildRampFromBase(Color baseColor) =>
        new(
            Base: baseColor,
            Light1: MixTowardWhite(baseColor, 0.14),
            Light2: MixTowardWhite(baseColor, 0.26),
            Light3: MixTowardWhite(baseColor, 0.44),
            Dark1: ScaleColor(baseColor, 0.84),
            Dark2: ScaleColor(baseColor, 0.68),
            Dark3: ScaleColor(baseColor, 0.54));

    private static Color GetContrastForeground(Color bg)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        var luminance = 0.2126 * Linearize(bg.R) + 0.7152 * Linearize(bg.G) + 0.0722 * Linearize(bg.B);
        var contrastWhite = 1.05 / (luminance + 0.05);
        var contrastBlack = (luminance + 0.05) / 0.05;
        return contrastBlack > contrastWhite
            ? Color.FromArgb(255, 24, 24, 27)
            : Colors.White;
    }

    private static Color WithAlpha(Color c, byte alpha) =>
        Color.FromArgb(alpha, c.R, c.G, c.B);

    private static Color ScaleColor(Color c, double factor) =>
        Color.FromArgb(
            255,
            (byte)Math.Clamp(c.R * factor, 0, 255),
            (byte)Math.Clamp(c.G * factor, 0, 255),
            (byte)Math.Clamp(c.B * factor, 0, 255));

    private static Color MixTowardWhite(Color c, double amount) =>
        Color.FromArgb(
            255,
            (byte)Math.Clamp(c.R + (255 - c.R) * amount, 0, 255),
            (byte)Math.Clamp(c.G + (255 - c.G) * amount, 0, 255),
            (byte)Math.Clamp(c.B + (255 - c.B) * amount, 0, 255));

    private static bool TryParseHexColor(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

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
