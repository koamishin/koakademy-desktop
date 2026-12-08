using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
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

    public event EventHandler? AppearanceChanged;

    public void AttachWindow(Window window)
    {
        _attachedWindow = window;
        ApplyTheme(CurrentTheme, persist: false);
        ApplyDensity(CurrentDensity, persist: false);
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
        _profileService.UpdatePreferences(p => p with { AccentPreset = preset });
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
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(18, 0, 0, 0);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(32, 0, 0, 0);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(140, 24, 24, 27);
        }
    }
}
