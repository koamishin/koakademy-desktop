using System.Diagnostics;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Security;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Services.Updates;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Pages;

public sealed partial class SettingsPage : Page
{
    private readonly ThemeService _themeService;
    private readonly AppBrandingService _brandingService;
    private readonly ServerProfileService _profileService;
    private readonly DirectPrintService _directPrintService;
    private readonly DesktopNotificationService _notificationService;
    private readonly LocalResilienceStore _resilienceStore;
    private readonly SecureConnectionService _securityService;
    private readonly AppSessionContext _session;
    private readonly AuthSessionService _authService;
    private readonly AppUpdateService _updateService;
    private List<ServerProfile> _serverList = [];
    private List<InstalledPrinterInfo> _installedPrinters = [];
    private UpdateReleaseInfo? _availableRelease;
    private bool _isInitializing = true;

    public SettingsPage()
    {
        InitializeComponent();

        _themeService = App.Services.GetRequiredService<ThemeService>();
        _brandingService = App.Services.GetRequiredService<AppBrandingService>();
        _profileService = App.Services.GetRequiredService<ServerProfileService>();
        _directPrintService = App.Services.GetRequiredService<DirectPrintService>();
        _notificationService = App.Services.GetRequiredService<DesktopNotificationService>();
        _resilienceStore = App.Services.GetRequiredService<LocalResilienceStore>();
        _securityService = App.Services.GetRequiredService<SecureConnectionService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _updateService = App.Services.GetRequiredService<AppUpdateService>();

        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _brandingService.BrandingChanged -= BrandingService_BrandingChanged;
        _profileService.ProfilesChanged -= ProfileService_ProfilesChanged;
    }

    private void BrandingService_BrandingChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshServerBrandingCard);
    }

    private void ProfileService_ProfilesChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshServerBrandingCard);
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
        MatchInstitutionAccentCheckBox.IsChecked = prefs.MatchInstitutionAccentColor;
        SelectComboByTag(BackdropComboBox, prefs.BackdropMaterial);
        SelectComboByTag(TextScaleComboBox, prefs.TextScalePercent.ToString());
        ReduceAnimationsToggle.IsOn = prefs.ReduceAnimations;
        SelectComboByTag(StartupLandingComboBox, prefs.StartupLandingRoute);
        RememberOpenTabsToggle.IsOn = prefs.RememberOpenTabs;
        SelectComboByTag(SidebarModeComboBox, prefs.SidebarMode);
        SelectComboByTag(DefaultEnrollmentsViewComboBox, prefs.DefaultEnrollmentsView);
        SelectComboByTag(DefaultFinanceTabComboBox, prefs.DefaultFinanceTab);
        Use24HourClockToggle.IsOn = prefs.Use24HourClock;
        CounterSoundCuesToggle.IsOn = prefs.EnableCounterSoundCues;
        HighlightSelectedAccentSwatch(prefs.AccentPreset);

        WindowsHelloToggle.IsOn = prefs.RequireWindowsHelloOnLaunch;
        AutoLockIdleComboBox.SelectedIndex = prefs.AutoLockIdleMinutes switch
        {
            5 => 1,
            10 => 2,
            15 => 3,
            30 => 4,
            _ => 0,
        };
        MinimizeToTrayToggle.IsOn = prefs.MinimizeToTray;
        DesktopNotificationsToggle.IsOn = prefs.EnableDesktopNotifications;
        RequireHttpsToggle.IsOn = prefs.RequireHttpsForRemoteServers;
        EnablePinningToggle.IsOn = prefs.EnableCertificatePinning;
        DpapiEncryptionToggle.IsOn = prefs.EncryptLocalCacheWithDpapi;
        AutoCheckUpdatesToggle.IsOn = prefs.AutoCheckUpdates;

        _brandingService.BrandingChanged -= BrandingService_BrandingChanged;
        _brandingService.BrandingChanged += BrandingService_BrandingChanged;
        _profileService.ProfilesChanged -= ProfileService_ProfilesChanged;
        _profileService.ProfilesChanged += ProfileService_ProfilesChanged;

        var modeLabel = _updateService.IsPackagedMsix ? "Signed MSIX" : "Unpackaged";
        AppVersionSummaryText.Text = $"KoAkademy Desktop v{_updateService.CurrentVersionDisplay} · {_updateService.ArchitectureDisplay} · {modeLabel}";
        ApplyUpdateStatus(_updateService.LastResult);

        RefreshServerBrandingCard();
        RefreshPrintersUi();
        RefreshCacheSummaryUi();
        RefreshConnectionSecurityUi();

        SessionUserText.Text = _session.User is not null
            ? $"{_session.User.Name} · {_session.User.RoleLabel}"
            : "Not signed in";

        SessionMetaText.Text = _session.ActiveServer is not null
            ? $"{_session.User?.Email} · {_session.ActiveServer.BaseUrl}"
            : "—";

        _isInitializing = false;

        await LoadMfaSummaryAsync();
    }

    private void RefreshServerBrandingCard()
    {
        var previousInitializing = _isInitializing;
        _isInitializing = true;

        var active = _profileService.GetActiveProfile();
        var isLocked = _profileService.IsDefaultServerLocked;
        var previousSelectedId = GetSelectedServerProfile()?.Id;

        SettingsBrandedAppNameText.Text = _brandingService.CurrentAppName;
        SettingsServerUrlText.Text = active.BaseUrl;

        if (_brandingService.HasCustomIcon && !string.IsNullOrWhiteSpace(_brandingService.CurrentIconPngPath))
        {
            try
            {
                SettingsBrandLogoImage.Source = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = new Uri(_brandingService.CurrentIconPngPath),
                };
                SettingsBrandLogoContainer.Visibility = Visibility.Visible;
                SettingsBrandFallbackBadge.Visibility = Visibility.Collapsed;
            }
            catch
            {
                ApplySettingsFallbackBadge();
            }
        }
        else
        {
            ApplySettingsFallbackBadge();
        }

        if (isLocked)
        {
            ServerLockBadgeText.Text = "Default · Locked";
            ServerLockBadgeBorder.Background = (Brush)Application.Current.Resources["KoSuccessSoftBrush"];
            ServerLockBadgeText.Foreground = (Brush)Application.Current.Resources["KoSuccessBrush"];
        }
        else
        {
            ServerLockBadgeText.Text = "Unlocked";
            ServerLockBadgeBorder.Background = (Brush)Application.Current.Resources["KoSurfaceSubtleBrush"];
            ServerLockBadgeText.Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        }

        DefaultServerLockToggle.IsOn = isLocked;

        _serverList = [.. _profileService.Profiles];
        DefaultServerComboBox.Items.Clear();

        var selectedIndex = 0;
        var targetId = previousSelectedId is not null && _serverList.Any(p => p.Id == previousSelectedId)
            ? previousSelectedId
            : active.Id;

        for (var i = 0; i < _serverList.Count; i++)
        {
            var p = _serverList[i];
            var displayName = p.EffectiveAppName != AppBrandingService.DefaultAppName ? p.EffectiveAppName : p.Name;
            DefaultServerComboBox.Items.Add($"{displayName} ({p.BaseUrl})");
            if (string.Equals(p.Id, targetId, StringComparison.Ordinal))
            {
                selectedIndex = i;
            }
        }

        if (_serverList.Count > 0)
        {
            DefaultServerComboBox.SelectedIndex = selectedIndex;
        }

        var syncedAt = active.BrandingFetchedAtUtc is DateTimeOffset ts
            ? $"Last synced {ts.ToLocalTime():MMM d, h:mm tt}."
            : "Branding will sync automatically when connected.";
        var iconState = _brandingService.HasCustomIcon ? "Custom server icon active." : "Using default application icon.";
        SettingsBrandingStatusText.Text = $"{iconState} {syncedAt}";

        UpdateServerActionButtons();
        _isInitializing = previousInitializing;
    }

    private void ApplySettingsFallbackBadge()
    {
        SettingsBrandLogoImage.Source = null;
        SettingsBrandLogoContainer.Visibility = Visibility.Collapsed;
        SettingsBrandFallbackBadge.Visibility = Visibility.Visible;
        SettingsBrandFallbackGlyph.Text = _brandingService.CurrentBrandInitial;
    }

    private ServerProfile? GetSelectedServerProfile()
    {
        var idx = DefaultServerComboBox.SelectedIndex;
        return idx >= 0 && idx < _serverList.Count ? _serverList[idx] : null;
    }

    private void UpdateServerActionButtons()
    {
        var active = _profileService.GetActiveProfile();
        var selected = GetSelectedServerProfile();
        var isDifferent = selected is not null && !string.Equals(selected.Id, active.Id, StringComparison.Ordinal);

        ApplyServerButton.IsEnabled = selected is not null && (isDifferent || !_profileService.IsDefaultServerLocked);
        ApplyServerButton.Content = isDifferent ? "Switch & Set Default" : "Set as Default";

        RemoveServerButton.IsEnabled = selected is not null
            && _serverList.Count > 1
            && !string.Equals(selected.Id, active.Id, StringComparison.Ordinal);
    }

    private void DefaultServerComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        UpdateServerActionButtons();
    }

    private void DefaultServerLockToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var active = _profileService.GetActiveProfile();
        if (DefaultServerLockToggle.IsOn)
        {
            _profileService.SetDefaultServer(active.Id, lockSelection: true);
            SettingsBrandingStatusText.Text = $"Locked default server to {active.EffectiveAppName}. Server changes are now restricted to Settings.";
        }
        else
        {
            _profileService.UnlockDefaultServer();
            SettingsBrandingStatusText.Text = "Default server unlocked. Users can now choose a server on the sign-in screen.";
        }
    }

    private async void ApplyServerButton_Click(object sender, RoutedEventArgs e)
    {
        var target = GetSelectedServerProfile();
        if (target is null)
        {
            return;
        }

        await SwitchAndBrandServerAsync(target, lockAsDefault: true, syncDisplayName: false);
    }

    private async void AddServerButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var urlBox = new TextBox
        {
            Header = "Server URL",
            PlaceholderText = "https://campus.koakademy.edu",
        };
        var nameBox = new TextBox
        {
            Header = "Display Name (Optional)",
            PlaceholderText = "Auto-detected from server",
        };
        var setDefaultCheckBox = new CheckBox
        {
            Content = "Set as default server and lock sign-in switcher",
            IsChecked = true,
        };

        var content = new StackPanel { Spacing = 12, Width = 360 };
        content.Children.Add(urlBox);
        content.Children.Add(nameBox);
        content.Children.Add(setDefaultCheckBox);

        var dialog = new ContentDialog
        {
            Title = "Add Institution Server",
            Content = content,
            PrimaryButtonText = "Save & Fetch Branding",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(urlBox.Text))
        {
            return;
        }

        var normalizedUrl = ServerProfileService.NormalizeBaseUrl(urlBox.Text);
        var customName = nameBox.Text.Trim();
        var fallbackName = !string.IsNullOrWhiteSpace(customName)
            ? customName
            : (Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri) ? uri.Host : "KoAkademy");

        var saved = _profileService.UpsertProfile(new ServerProfile
        {
            Name = fallbackName,
            BaseUrl = normalizedUrl,
        });

        await SwitchAndBrandServerAsync(
            saved,
            lockAsDefault: setDefaultCheckBox.IsChecked == true,
            syncDisplayName: string.IsNullOrWhiteSpace(customName));
    }

    private async void RefreshBrandingButton_Click(object sender, RoutedEventArgs e)
    {
        var active = _profileService.GetActiveProfile();
        RefreshBrandingButton.IsEnabled = false;
        RefreshBrandingButton.Content = "Refreshing...";
        SettingsBrandingStatusText.Text = $"Fetching institution icon and name from {active.BaseUrl}...";

        var sync = await _brandingService.SyncServerBrandingAsync(
            active,
            forceRefreshIcon: true,
            syncDisplayName: true);

        RefreshBrandingButton.Content = "Refresh Icon & Name";
        RefreshBrandingButton.IsEnabled = true;
        RefreshServerBrandingCard();
        SettingsBrandingStatusText.Text = sync.Message ?? (sync.IsSuccess ? "Server branding updated." : "Unable to refresh server branding.");
    }

    private void RemoveServerButton_Click(object sender, RoutedEventArgs e)
    {
        var target = GetSelectedServerProfile();
        if (target is null)
        {
            return;
        }

        if (_profileService.DeleteProfile(target.Id))
        {
            RefreshServerBrandingCard();
            SettingsBrandingStatusText.Text = $"Removed server profile {target.BaseUrl}.";
        }
    }

    private async Task SwitchAndBrandServerAsync(ServerProfile target, bool lockAsDefault, bool syncDisplayName)
    {
        ApplyServerButton.IsEnabled = false;
        AddServerButton.IsEnabled = false;
        RefreshBrandingButton.IsEnabled = false;
        SettingsBrandingStatusText.Text = $"Connecting to {target.BaseUrl} to fetch server icon and name...";

        if (lockAsDefault)
        {
            _profileService.SetDefaultServer(target.Id, lockSelection: true);
        }
        else
        {
            _profileService.UnlockDefaultServer();
            _profileService.SetActiveProfile(target.Id, bypassDefaultLock: true);
        }

        var sync = await _brandingService.SyncServerBrandingAsync(
            target,
            forceRefreshIcon: true,
            syncDisplayName: syncDisplayName);

        ApplyServerButton.IsEnabled = true;
        AddServerButton.IsEnabled = true;
        RefreshBrandingButton.IsEnabled = true;

        RefreshServerBrandingCard();
        SettingsBrandingStatusText.Text = sync.Message ?? $"Default server updated to {sync.AppName}.";

        if (_session.IsAuthenticated
            && !_session.IsDemoPreview
            && _session.ActiveServer is not null
            && !string.Equals(_session.ActiveServer.Id, target.Id, StringComparison.Ordinal)
            && XamlRoot is not null)
        {
            var prompt = new ContentDialog
            {
                Title = $"Switch session to {sync.AppName}?",
                Content = $"Default server and application branding have been updated to {sync.AppName} ({target.BaseUrl}). Sign out now to connect to this server?",
                PrimaryButtonText = "Sign Out & Connect",
                CloseButtonText = "Stay Signed In",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };

            if (await prompt.ShowAsync() == ContentDialogResult.Primary)
            {
                await _authService.SignOutAsync();
            }
        }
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

    private void RefreshPrintersUi()
    {
        var previousInit = _isInitializing;
        _isInitializing = true;

        var prefs = _profileService.Preferences;
        _installedPrinters = [.. _directPrintService.GetInstalledPrinters()];
        PrintersCountBadgeText.Text = _installedPrinters.Count == 1
            ? "1 printer"
            : $"{_installedPrinters.Count} printers";

        ReceiptPrinterComboBox.Items.Clear();
        ReceiptPrinterComboBox.Items.Add("(Preview Only / None)");
        DocumentPrinterComboBox.Items.Clear();
        DocumentPrinterComboBox.Items.Add("(Use Windows Print Dialog)");

        var receiptIdx = 0;
        var docIdx = 0;

        for (var i = 0; i < _installedPrinters.Count; i++)
        {
            var printer = _installedPrinters[i];
            ReceiptPrinterComboBox.Items.Add(printer.DisplayLabel);
            DocumentPrinterComboBox.Items.Add(printer.DisplayLabel);

            if (!string.IsNullOrWhiteSpace(prefs.DefaultReceiptPrinter)
                && string.Equals(printer.Name, prefs.DefaultReceiptPrinter, StringComparison.OrdinalIgnoreCase))
            {
                receiptIdx = i + 1;
            }

            if (!string.IsNullOrWhiteSpace(prefs.DefaultDocumentPrinter)
                && string.Equals(printer.Name, prefs.DefaultDocumentPrinter, StringComparison.OrdinalIgnoreCase))
            {
                docIdx = i + 1;
            }
        }

        ReceiptPrinterComboBox.SelectedIndex = receiptIdx;
        DocumentPrinterComboBox.SelectedIndex = docIdx;
        ReceiptPaperWidthComboBox.SelectedIndex = prefs.ReceiptPaperWidthMm <= 60 ? 1 : 0;
        AutoPrintReceiptCheckBox.IsChecked = prefs.AutoPrintReceiptOnPayment;
        CashDrawerKickCheckBox.IsChecked = prefs.OpenCashDrawerOnCashPayment;
        SilentPrintDocumentsToggle.IsOn = prefs.SilentPrintDocuments;
        GlobalBarcodeScannerToggle.IsOn = prefs.EnableGlobalBarcodeScanner;

        var receiptSummary = string.IsNullOrWhiteSpace(prefs.DefaultReceiptPrinter)
            ? "Receipt: Preview only"
            : $"Receipt: {prefs.DefaultReceiptPrinter} ({prefs.ReceiptPaperWidthMm}mm)";
        var docSummary = string.IsNullOrWhiteSpace(prefs.DefaultDocumentPrinter)
            ? "Documents: Windows Print Dialog"
            : $"Documents: {prefs.DefaultDocumentPrinter} ({(prefs.SilentPrintDocuments ? "Silent 1-click" : "Dialog")})";
        HardwareStatusText.Text = $"{receiptSummary} · {docSummary}";

        _isInitializing = previousInit;
    }

    private void ReceiptPrinterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var idx = ReceiptPrinterComboBox.SelectedIndex;
        var selectedName = idx > 0 && idx <= _installedPrinters.Count ? _installedPrinters[idx - 1].Name : null;
        _profileService.UpdatePreferences(p => p with { DefaultReceiptPrinter = selectedName });
        RefreshPrintersUi();
    }

    private void ReceiptPaperWidthComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var widthMm = ReceiptPaperWidthComboBox.SelectedIndex == 1 ? 58 : 80;
        _profileService.UpdatePreferences(p => p with { ReceiptPaperWidthMm = widthMm });
        RefreshPrintersUi();
    }

    private void ReceiptOptionsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with
        {
            AutoPrintReceiptOnPayment = AutoPrintReceiptCheckBox.IsChecked == true,
            OpenCashDrawerOnCashPayment = CashDrawerKickCheckBox.IsChecked == true,
        });
    }

    private void DocumentPrinterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var idx = DocumentPrinterComboBox.SelectedIndex;
        var selectedName = idx > 0 && idx <= _installedPrinters.Count ? _installedPrinters[idx - 1].Name : null;
        _profileService.UpdatePreferences(p => p with { DefaultDocumentPrinter = selectedName });
        RefreshPrintersUi();
    }

    private void SilentPrintDocumentsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with { SilentPrintDocuments = SilentPrintDocumentsToggle.IsOn });
        RefreshPrintersUi();
    }

    private void GlobalBarcodeScannerToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with { EnableGlobalBarcodeScanner = GlobalBarcodeScannerToggle.IsOn });
        HardwareStatusText.Text = GlobalBarcodeScannerToggle.IsOn
            ? "Global USB barcode & QR scanner listener enabled."
            : "Global USB barcode & QR scanner listener paused.";
    }

    private async void TestScannerPopupButton_Click(object sender, RoutedEventArgs e)
    {
        if (App.MainWindowInstance is not null)
        {
            await App.MainWindowInstance.OpenWalkUpScanDialogAsync("2024-0192");
        }
    }

    private void MinimizeToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with { MinimizeToTray = MinimizeToTrayToggle.IsOn });
        PresenceStatusText.Text = MinimizeToTrayToggle.IsOn
            ? "Closing the window will minimize to the Windows system tray."
            : "Closing the window will exit the application immediately.";
    }

    private void AutoLockIdleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var minutes = AutoLockIdleComboBox.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out var m)
            ? m
            : 0;
        _profileService.UpdatePreferences(p => p with { AutoLockIdleMinutes = minutes });
    }

    private void LockNowButton_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.LockWorkstation();
    }

    private void OpenMyProfileButton_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateToTag("profile");
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void HighlightSelectedAccentSwatch(string preset)
    {
        var buttons = new[] { AccentAmberBtn, AccentIndigoBtn, AccentEmeraldBtn, AccentRoseBtn, AccentCyanBtn, AccentSlateBtn };
        foreach (var btn in buttons)
        {
            var selected = string.Equals(btn.Tag?.ToString(), preset, StringComparison.OrdinalIgnoreCase);
            btn.BorderThickness = selected ? new Thickness(2.5) : new Thickness(0);
            btn.BorderBrush = selected ? ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush") : null;
        }
    }

    private void AccentSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string preset) return;
        _isInitializing = true;
        MatchInstitutionAccentCheckBox.IsChecked = false;
        _isInitializing = false;
        _themeService.SetAccentPreset(preset);
        HighlightSelectedAccentSwatch(preset);
    }

    private void MatchInstitutionAccentCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        var match = MatchInstitutionAccentCheckBox.IsChecked == true;
        _themeService.ApplyAccentColor(
            _profileService.Preferences.AccentPreset,
            _profileService.GetActiveProfile().BrandingThemeColor ?? _session.Branding?.ThemeColor,
            matchInstitution: match,
            persist: true);
    }

    private void BackdropComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var tag = (BackdropComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Mica";
        _themeService.ApplyBackdrop(tag, persist: true);
    }

    private void TextScaleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var tag = (TextScaleComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (int.TryParse(tag, out var pct))
        {
            _themeService.ApplyTextScale(pct, persist: true);
        }
    }

    private void ReduceAnimationsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _themeService.ApplyReduceAnimations(ReduceAnimationsToggle.IsOn, persist: true);
    }

    private void StartupLandingComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var route = (StartupLandingComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "overview";
        _profileService.UpdatePreferences(p => p with { StartupLandingRoute = route });
    }

    private void RememberOpenTabsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { RememberOpenTabs = RememberOpenTabsToggle.IsOn });
    }

    private void SidebarModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var mode = (SidebarModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Auto";
        _profileService.UpdatePreferences(p => p with { SidebarMode = mode });
        App.MainWindowInstance?.ApplyWorkspacePreferences();
    }

    private void DefaultEnrollmentsViewComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var view = (DefaultEnrollmentsViewComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "table";
        _profileService.UpdatePreferences(p => p with { DefaultEnrollmentsView = view });
    }

    private void DefaultFinanceTabComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var tab = (DefaultFinanceTabComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "pos";
        _profileService.UpdatePreferences(p => p with { DefaultFinanceTab = tab });
    }

    private void Use24HourClockToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { Use24HourClock = Use24HourClockToggle.IsOn });
    }

    private void CounterSoundCuesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { EnableCounterSoundCues = CounterSoundCuesToggle.IsOn });
        if (CounterSoundCuesToggle.IsOn)
        {
            App.Services.GetRequiredService<CounterSoundService>().PlaySubtleClick();
        }
    }

    private async void ExportPreferencesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"KoAkademy_WorkstationProfile_{DateTime.Now:yyyy-MM-dd}",
            };
            picker.FileTypeChoices.Add("JSON Profile", [".json"]);
            if (App.MainWindowInstance is not null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
            }

            var file = await picker.PickSaveFileAsync();
            if (file is null) return;

            var json = _profileService.ExportPreferencesJson();
            await File.WriteAllTextAsync(file.Path, json);
            PortableProfileStatusText.Text = $"Exported workstation profile to {file.Name}.";
        }
        catch (Exception ex)
        {
            PortableProfileStatusText.Text = $"Export failed: {ex.Message}";
        }
    }

    private async void ImportPreferencesButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            };
            picker.FileTypeFilter.Add(".json");
            if (App.MainWindowInstance is not null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
            }

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var json = await File.ReadAllTextAsync(file.Path);
            var (ok, message) = _profileService.ImportPreferencesJson(json);
            PortableProfileStatusText.Text = message;

            if (ok)
            {
                _themeService.ApplyAllFromPreferences(_session.Branding?.ThemeColor);
                App.MainWindowInstance?.ApplyWorkspacePreferences();
                SettingsPage_Loaded(this, new RoutedEventArgs());
            }
        }
        catch (Exception ex)
        {
            PortableProfileStatusText.Text = $"Import failed: {ex.Message}";
        }
    }

    private void RefreshConnectionSecurityUi()
    {
        var active = _profileService.GetActiveProfile();
        var snap = _securityService.GetSnapshotForServer(active);
        var isPinned = !string.IsNullOrWhiteSpace(active.PinnedSpkiSha256);

        ResetPinButton.Visibility = isPinned ? Visibility.Visible : Visibility.Collapsed;

        if (snap is null)
        {
            TlsStatusBadgeText.Text = active.BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? (isPinned ? "HTTPS · Pinned" : "HTTPS · Ready")
                : "HTTP";
            TlsProtocolCipherText.Text = $"{active.BaseUrl} · Click 'Inspect TLS Now' for live handshake details";
            TlsCertificateDetailsText.Text = "TLS 1.2 / 1.3 minimum enforced with redirect downgrade protection.";
            TlsSpkiPinText.Text = isPinned
                ? $"Pinned SPKI (SHA-256): {active.PinnedSpkiSha256}"
                : "SPKI Pin: Not pinned yet (inspect TLS to pin this server's public key).";
            return;
        }

        if (!snap.IsHttps)
        {
            TlsStatusBadgeText.Text = "Local HTTP";
            TlsStatusBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "KoWarningSoftBrush");
            TlsStatusBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "KoWarningBrush");
        }
        else if (!string.IsNullOrWhiteSpace(snap.WarningMessage) || snap.PinMatches == false)
        {
            TlsStatusBadgeText.Text = "Attention";
            TlsStatusBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "KoDangerSoftBrush");
            TlsStatusBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "KoDangerBrush");
        }
        else
        {
            TlsStatusBadgeText.Text = snap.IsPinned ? $"{snap.TlsProtocol} · Pinned" : $"{snap.TlsProtocol} · Verified";
            TlsStatusBadgeBorder.Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
            TlsStatusBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
        }

        TlsProtocolCipherText.Text = $"{snap.Host} · {snap.TlsProtocol} · {snap.CipherSuite}";
        TlsCertificateDetailsText.Text = snap.CertSubject is not null
            ? $"Issued to {snap.CertSubject} by {snap.CertIssuer ?? "Trusted CA"} · Expires {snap.CertNotAfterUtc?.LocalDateTime:MMM dd, yyyy}" +
              (snap.RevocationChecked ? " · Revocation Verified" : " · Chain Verified (Offline CRL)")
            : (snap.WarningMessage ?? "No TLS certificate presented.");

        TlsSpkiPinText.Text = !string.IsNullOrWhiteSpace(snap.WarningMessage)
            ? $"Security Notice: {snap.WarningMessage}"
            : (snap.IsPinned
                ? $"Pinned SPKI (SHA-256): {active.PinnedSpkiSha256} (Matches live server)"
                : (!string.IsNullOrWhiteSpace(snap.SpkiSha256)
                    ? $"Observed SPKI (SHA-256): {snap.SpkiSha256} (Not pinned yet)"
                    : "SPKI Pin: Available for HTTPS servers only."));
    }

    private async void InspectTlsButton_Click(object sender, RoutedEventArgs e)
    {
        InspectTlsButton.IsEnabled = false;
        TlsProtocolCipherText.Text = "Performing live TLS 1.2/1.3 handshake inspection...";
        var active = _profileService.GetActiveProfile();
        _ = await _securityService.InspectLiveTlsAsync(active.BaseUrl);
        InspectTlsButton.IsEnabled = true;
        RefreshConnectionSecurityUi();
    }

    private async void PinCertificateButton_Click(object sender, RoutedEventArgs e)
    {
        PinCertificateButton.IsEnabled = false;
        var active = _profileService.GetActiveProfile();
        var existing = _securityService.GetSnapshotForServer(active);
        if (existing is null || string.IsNullOrWhiteSpace(existing.SpkiSha256))
        {
            _ = await _securityService.InspectLiveTlsAsync(active.BaseUrl);
        }

        var pinned = _securityService.PinActiveServerCertificate();
        PinCertificateButton.IsEnabled = true;
        RefreshConnectionSecurityUi();
        if (!pinned)
        {
            TlsSpkiPinText.Text = "Could not pin certificate. Ensure the active server uses a valid reachable HTTPS endpoint.";
        }
    }

    private void ResetPinButton_Click(object sender, RoutedEventArgs e)
    {
        _securityService.ClearActiveServerCertificatePin();
        RefreshConnectionSecurityUi();
    }

    private void RequireHttpsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { RequireHttpsForRemoteServers = RequireHttpsToggle.IsOn });
    }

    private void EnablePinningToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { EnableCertificatePinning = EnablePinningToggle.IsOn });
        RefreshConnectionSecurityUi();
    }

    private void DpapiEncryptionToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { EncryptLocalCacheWithDpapi = DpapiEncryptionToggle.IsOn });
    }

    private void DesktopNotificationsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with { EnableDesktopNotifications = DesktopNotificationsToggle.IsOn });
        PresenceStatusText.Text = DesktopNotificationsToggle.IsOn
            ? "Windows 11 toast notifications & taskbar unread badge enabled."
            : "Windows 11 toast popups paused (in-app bell remains active).";
    }

    private void SendTestNotificationButton_Click(object sender, RoutedEventArgs e)
    {
        var sent = _notificationService.SendTestNotification();
        PresenceStatusText.Text = sent
            ? "Test Windows 11 notification dispatched. Click the toast to jump to Command Center."
            : "Toast notifications require a packaged Windows App SDK session (MSIX) with notifications allowed in Windows Settings.";
    }

    private void RefreshCacheSummaryUi()
    {
        var summary = _resilienceStore.GetCacheSummary(_session.ActiveServer?.Id);
        var kb = Math.Max(0, (summary.TotalBytes + 1023) / 1024);
        var updated = summary.LastUpdatedUtc.HasValue
            ? $" · Last synced {summary.LastUpdatedUtc.Value.LocalDateTime:MMM d, h:mm tt}"
            : string.Empty;
        LocalCacheSummaryText.Text = $"{summary.EntryCount} cached {(summary.EntryCount == 1 ? "snapshot" : "snapshots")} · {kb:N0} KB{updated}";
    }

    private void ClearOfflineCacheButton_Click(object sender, RoutedEventArgs e)
    {
        _resilienceStore.ClearCache();
        RefreshCacheSummaryUi();
        LocalCacheSummaryText.Text = "Offline cache cleared. Fresh snapshots will save automatically on your next live sync.";
    }

    private void RefreshPrintersButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshPrintersUi();
        HardwareStatusText.Text = $"Refreshed Windows printer list ({_installedPrinters.Count} detected).";
    }

    private async void TestReceiptPrintButton_Click(object sender, RoutedEventArgs e)
    {
        var sample = new ReceiptPrintPayload(
            InstitutionName: _brandingService.CurrentAppName,
            CampusName: _session.ActiveSchoolDisplay,
            TermLabel: _session.ActiveTermDisplay,
            ReceiptNumber: $"TEST-{DateTime.Now:HHmmss}",
            PaidAt: DateTimeOffset.Now,
            CashierName: _session.User?.Name ?? "Counter Operator",
            StudentName: "Sample Student",
            StudentId: "2025-0001",
            Program: "BSCS · 1st Year",
            PaymentMethod: "Cash",
            ReferenceNumber: null,
            AmountPaid: 5000.00,
            CashTendered: 5000.00,
            ChangeDue: 0.00,
            BalanceAfter: 12500.00,
            Remarks: "Printer alignment test");

        if (!_directPrintService.HasDefaultReceiptPrinter)
        {
            if (XamlRoot is null)
            {
                return;
            }

            var preview = _directPrintService.BuildReceiptTextPreview(sample);
            var dlg = new ContentDialog
            {
                Title = $"Thermal Receipt Preview ({_profileService.Preferences.ReceiptPaperWidthMm} mm)",
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock
                    {
                        Text = preview,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = 12,
                        IsTextSelectionEnabled = true,
                    },
                },
                CloseButtonText = "Close",
                XamlRoot = XamlRoot,
            };
            await dlg.ShowAsync();
            return;
        }

        var res = _directPrintService.PrintThermalReceipt(sample, kickCashDrawer: false);
        HardwareStatusText.Text = res.Message;
    }

    private void TestCashDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        var res = _directPrintService.KickCashDrawer();
        HardwareStatusText.Text = res.Message;
    }

    private async void TestDocumentPrintButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_directPrintService.HasDefaultDocumentPrinter)
        {
            HardwareStatusText.Text = "Select a Document Laser Printer first to test silent PDF printing.";
            return;
        }

        TestDocumentPrintButton.IsEnabled = false;
        HardwareStatusText.Text = $"Sending test PDF page to {_profileService.Preferences.DefaultDocumentPrinter}...";

        var docTitle = $"{_brandingService.CurrentAppName} · Printer Test Page";
        var pdfBytes = DesktopDocumentService.CreateLocalPdf(
            docTitle,
            $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}",
            $"PRN-{DateTime.Now:yyyyMMdd-HHmmss}",
            [
                "## DIRECT SILENT PRINT VERIFICATION",
                $"Workstation: {Environment.MachineName}",
                $"Target Printer: {_profileService.Preferences.DefaultDocumentPrinter}",
                $"Operator: {_session.User?.Name ?? "Administrator"}",
                $"Timestamp: {DateTime.Now:MMMM dd, yyyy h:mm:ss tt}",
                "## STATUS",
                "If this page printed without a Windows print dialog, 1-click silent printing is active.",
            ]);

        var res = await _directPrintService.PrintPdfSilentlyAsync(pdfBytes, docTitle);
        HardwareStatusText.Text = res.Message;

        TestDocumentPrintButton.IsEnabled = true;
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
