using System.Diagnostics;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Services.Updates;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Pages;

public sealed partial class SettingsPage : Page
{
    private readonly ThemeService _themeService;
    private readonly ServerProfileService _profileService;
    private readonly AppSessionContext _session;
    private readonly AuthSessionService _authService;
    private readonly AppUpdateService _updateService;
    private UpdateReleaseInfo? _availableRelease;
    private bool _isInitializing = true;

    public SettingsPage()
    {
        InitializeComponent();

        _themeService = App.Services.GetRequiredService<ThemeService>();
        _profileService = App.Services.GetRequiredService<ServerProfileService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _updateService = App.Services.GetRequiredService<AppUpdateService>();

        Loaded += SettingsPage_Loaded;
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isInitializing = true;

        var prefs = _profileService.Preferences;
        ThemeComboBox.SelectedIndex = prefs.Theme switch
        {
            AppThemePreference.Light => 1,
            AppThemePreference.Dark => 2,
            _ => 0,
        };
        DensityComboBox.SelectedIndex = prefs.Density == AppDensityPreference.Compact ? 1 : 0;
        WindowsHelloToggle.IsOn = prefs.RequireWindowsHelloOnLaunch;
        AutoCheckUpdatesToggle.IsOn = prefs.AutoCheckUpdates;

        var modeLabel = _updateService.IsPackagedMsix ? "Signed MSIX" : "Unpackaged";
        AppVersionSummaryText.Text = $"KoAkademy Desktop v{_updateService.CurrentVersionDisplay} · {_updateService.ArchitectureDisplay} · {modeLabel}";
        ApplyUpdateStatus(_updateService.LastResult);

        SessionUserText.Text = _session.User is not null
            ? $"{_session.User.Name} · {_session.User.RoleLabel}"
            : "Not signed in";

        SessionMetaText.Text = _session.ActiveServer is not null
            ? $"{_session.User?.Email} · {_session.ActiveServer.BaseUrl}"
            : "—";

        _isInitializing = false;

        await LoadMfaSummaryAsync();
    }

    private async Task LoadMfaSummaryAsync()
    {
        var result = await _authService.GetMfaStatusAsync();
        if (!result.IsSuccess || result.Data is null)
        {
            MfaSummaryText.Text = "Managed in your KoAkademy account profile.";
            MfaBadgeText.Text = "Unavailable";
            return;
        }

        var data = result.Data;
        var methods = new List<string>();
        if (data.AuthenticatorApp?.Enabled == true)
        {
            methods.Add("Authenticator App");
        }

        if (data.EmailAuthentication?.Enabled == true)
        {
            methods.Add("Email Code");
        }

        if ((data.Passkeys?.Count ?? 0) > 0)
        {
            methods.Add($"{data.Passkeys!.Count} Passkey{(data.Passkeys.Count == 1 ? "" : "s")}");
        }

        var active = data.SecurityTwoFactorEnabled && methods.Count > 0;
        MfaSummaryText.Text = methods.Count > 0
            ? string.Join(" · ", methods)
            : "No MFA methods configured yet";

        MfaBadgeText.Text = active ? "Protected" : (methods.Count > 0 ? "Paused" : "Off");
        MfaBadgeBorder.Background = (Brush)Application.Current.Resources[active ? "KoSuccessSoftBrush" : "KoWarningSoftBrush"];
        MfaBadgeText.Foreground = (Brush)Application.Current.Resources[active ? "KoSuccessBrush" : "KoWarningBrush"];
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var pref = ThemeComboBox.SelectedIndex switch
        {
            1 => AppThemePreference.Light,
            2 => AppThemePreference.Dark,
            _ => AppThemePreference.System,
        };
        _themeService.ApplyTheme(pref);
    }

    private void DensityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var density = DensityComboBox.SelectedIndex == 1
            ? AppDensityPreference.Compact
            : AppDensityPreference.Comfortable;
        _themeService.ApplyDensity(density);
    }

    private void WindowsHelloToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with { RequireWindowsHelloOnLaunch = WindowsHelloToggle.IsOn });
    }

    private async void SyncSessionButton_Click(object sender, RoutedEventArgs e)
    {
        SyncSessionButton.IsEnabled = false;
        await _authService.RefreshBootstrapAsync();
        SyncSessionButton.IsEnabled = true;
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        SignOutButton.IsEnabled = false;
        await _authService.SignOutAsync();
        SignOutButton.IsEnabled = true;
    }

    private void AutoCheckUpdatesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with { AutoCheckUpdates = AutoCheckUpdatesToggle.IsOn });
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdatesButton.IsEnabled = false;
        CheckUpdatesButton.Content = "Checking...";
        UpdateBadgeText.Text = "Checking";
        UpdateStatusText.Text = "Querying GitHub Releases (koamishin/koakademy-desktop)...";

        var result = await _updateService.CheckForUpdatesAsync(includeSkipped: true);
        ApplyUpdateStatus(result);

        CheckUpdatesButton.Content = "Check for Updates";
        CheckUpdatesButton.IsEnabled = true;
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_availableRelease is null || XamlRoot is null)
        {
            return;
        }

        var dialog = new UpdateAvailableDialog(_updateService, _availableRelease)
        {
            XamlRoot = XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private void OpenReleasesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppUpdateService.ReleasesPageUrl) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open error.
        }
    }

    private void ApplyUpdateStatus(UpdateCheckResult? result)
    {
        var lastChecked = _profileService.Preferences.LastUpdateCheckUtc is DateTimeOffset ts
            ? $" · Last checked {ts.ToLocalTime():MMM d, h:mm tt}"
            : string.Empty;

        if (result is null)
        {
            _availableRelease = null;
            InstallUpdateButton.Visibility = Visibility.Collapsed;
            UpdateBadgeText.Text = $"v{_updateService.CurrentVersionDisplay}";
            UpdateStatusText.Text = $"Automatic updates check koamishin/koakademy-desktop.{lastChecked}";
            return;
        }

        if (result.IsSuccess && result.LatestRelease is not null && result.LatestRelease.ParsedVersion > AppUpdateService.GetCurrentVersion())
        {
            _availableRelease = result.LatestRelease;
            InstallUpdateButton.Content = $"Install v{result.LatestRelease.VersionString}";
            InstallUpdateButton.Visibility = Visibility.Visible;
            UpdateBadgeText.Text = $"v{result.LatestRelease.VersionString} available";
            UpdateBadgeBorder.Background = (Brush)Application.Current.Resources["KoInfoSoftBrush"];
            UpdateBadgeText.Foreground = (Brush)Application.Current.Resources["KoInfoBrush"];
            UpdateStatusText.Text = $"{result.Message}{lastChecked}";
            return;
        }

        _availableRelease = null;
        InstallUpdateButton.Visibility = Visibility.Collapsed;

        if (result.IsSuccess)
        {
            UpdateBadgeText.Text = "Up to date";
            UpdateBadgeBorder.Background = (Brush)Application.Current.Resources["KoSuccessSoftBrush"];
            UpdateBadgeText.Foreground = (Brush)Application.Current.Resources["KoSuccessBrush"];
            UpdateStatusText.Text = $"{result.Message}{lastChecked}";
        }
        else
        {
            UpdateBadgeText.Text = "Check failed";
            UpdateBadgeBorder.Background = (Brush)Application.Current.Resources["KoWarningSoftBrush"];
            UpdateBadgeText.Foreground = (Brush)Application.Current.Resources["KoWarningBrush"];
            UpdateStatusText.Text = $"{result.Message}{lastChecked}";
        }
    }
}
