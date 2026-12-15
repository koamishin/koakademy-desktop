using System.Diagnostics;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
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
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Pages;

public sealed partial class SettingsPage : Page
{
    private sealed record SettingSearchItem(string Label, string CategoryTag, string CategoryName, string Keywords);

    private static readonly SettingSearchItem[] SearchCatalog =
    [
        new("App Theme (Light / Dark / Follow Windows)", "personalization", "Personalization", "theme dark light system mode color"),
        new("Accent Color (Windows, School, Amber, Indigo, Emerald, Rose, Cyan, Slate)", "personalization", "Personalization", "accent color swatch indigo amber emerald rose cyan slate brand"),
        new("Window Surface Material (Mica, Mica Alt, Acrylic, Solid)", "personalization", "Personalization", "backdrop mica acrylic solid glass transparency"),
        new("Interface Density (Comfortable / Compact)", "personalization", "Personalization", "density spacing compact comfortable"),
        new("Text Scale (95% – 120%)", "personalization", "Personalization", "font size text scale zoom readability"),
        new("Reduce Motion & Animations", "personalization", "Personalization", "motion animation reduce performance"),
        new("Startup Landing Page", "workspace", "Workspace & Startup", "startup landing home overview enrollments finance"),
        new("Remember Open Tabs", "workspace", "Workspace & Startup", "tabs restore session startup"),
        new("Sidebar Navigation Mode", "workspace", "Workspace & Startup", "sidebar rail compact expanded menu"),
        new("Default Enrollments & Finance Views", "workspace", "Workspace & Startup", "kanban board table pos cashier default view"),
        new("24-Hour Clock & Counter Audio Cues", "workspace", "Workspace & Startup", "clock time 24 hour sound audio chime beep"),
        new("Export / Import Workstation Profile JSON", "workspace", "Workspace & Startup", "export import backup json portable settings"),
        new("Thermal Receipt Printer & Cash Drawer", "hardware", "Printers & Hardware", "printer thermal receipt escpos 80mm 58mm cash drawer kick"),
        new("Document Laser Printer & Silent PDF Print", "hardware", "Printers & Hardware", "laser pdf silent print cor soa grades"),
        new("Enrollment Assessment PDF", "hardware", "Printers & Hardware", "assessment document layout timetable paper logo signature"),
        new("USB Barcode & QR Student ID Scanner", "hardware", "Printers & Hardware", "barcode qr scanner usb walkup"),
        new("Final Grade Release & Student Visibility (Manual Publish / Clearance / Holds)", "grading", "Grading & Release", "grade release publish clearance hidden draft student visibility holds direct"),
        new("GWA Formula, Retakes & Calculation Rules", "grading", "Grading & Release", "gwa formula weighted unweighted retake incomplete failed credited decimals"),
        new("Excluded Keywords (NSTP) & Subject Exemptions", "grading", "Grading & Release", "nstp exclude keyword exemption subject gwa pe rotc"),
        new("TLS 1.2 / 1.3 & SPKI Certificate Pinning", "security", "Security & Connection", "tls https ssl certificate pin spki cipher security"),
        new("Encrypt Offline Cache (Windows DPAPI)", "security", "Security & Connection", "dpapi encrypt cache privacy"),
        new("Windows Hello & Auto-Lock Idle Workstation", "security", "Security & Connection", "windows hello pin biometric idle lock timeout"),
        new("Account Two-Factor Authentication (MFA)", "security", "Security & Connection", "mfa 2fa authenticator otp security"),
        new("Minimize to System Tray", "notifications", "Notifications & Cache", "tray taskbar minimize close background"),
        new("Windows 11 Toast Notifications", "notifications", "Notifications & Cache", "toast alert popup notification"),
        new("Local Offline Cache Snapshots", "notifications", "Notifications & Cache", "offline cache clear storage snapshot"),
        new("Pending Student Edits", "notifications", "Notifications & Cache", "offline sync queue conflict review student edits"),
        new("Institution Server & App Branding", "server", "Server & Updates", "server url icon logo name branding lock switch"),
        new("Active Session & Sign Out", "server", "Server & Updates", "session account sync sign out logout"),
        new("Software Updates & GitHub Releases", "server", "Server & Updates", "update version release exe msi installer github check"),
    ];

    private readonly ThemeService _themeService;
    private readonly AppBrandingService _brandingService;
    private readonly ServerProfileService _profileService;
    private readonly DirectPrintService _directPrintService;
    private readonly DesktopNotificationService _notificationService;
    private readonly LocalResilienceStore _resilienceStore;
    private readonly OfflineStudentSyncService _offlineSync;
    private readonly SecureConnectionService _securityService;
    private readonly AppSessionContext _session;
    private readonly AuthSessionService _authService;
    private readonly AppUpdateService _updateService;
    private readonly AppFeedbackService _feedback;

    private List<ServerProfile> _serverList = [];
    private List<InstalledPrinterInfo> _installedPrinters = [];
    private UpdateReleaseInfo? _availableRelease;
    private string _activeCategory = "personalization";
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
        _offlineSync = App.Services.GetRequiredService<OfflineStudentSyncService>();
        _securityService = App.Services.GetRequiredService<SecureConnectionService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _updateService = App.Services.GetRequiredService<AppUpdateService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        _assessmentDocuments = App.Services.GetRequiredService<DesktopDocumentService>();
        _gradingSettingsService = App.Services.GetRequiredService<GradingSettingsService>();

        Loaded += SettingsPage_Loaded;
        Unloaded += SettingsPage_Unloaded;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void StatusToast(TextBlock target, string message, InfoBarSeverity severity, string title)
    {
        target.Text = message;
        target.Foreground = severity switch
        {
            InfoBarSeverity.Error => BrushOf("KoDangerBrush"),
            InfoBarSeverity.Warning => BrushOf("KoWarningBrush"),
            InfoBarSeverity.Success => BrushOf("KoSuccessBrush"),
            _ => BrushOf("TextFillColorSecondaryBrush"),
        };
        _feedback.Show(severity, message, title);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string category && !string.IsNullOrWhiteSpace(category))
        {
            _activeCategory = category.Trim().ToLowerInvariant();
        }
    }

    private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _brandingService.BrandingChanged -= BrandingService_BrandingChanged;
        _profileService.ProfilesChanged -= ProfileService_ProfilesChanged;
        _themeService.AppearanceChanged -= ThemeService_AppearanceChanged;
        _offlineSync.Changed -= OfflineSync_Changed;
        _session.ContextChanged -= Session_OfflineContextChanged;
    }

    private void BrandingService_BrandingChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshServerBrandingCard();
            RefreshPersonalizationVisualState();
        });
    }

    private void ProfileService_ProfilesChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshServerBrandingCard);
    }

    private void ThemeService_AppearanceChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RefreshPersonalizationVisualState);
    }

    private async void SettingsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isInitializing = true;

        var prefs = _profileService.Preferences;
        DensityComboBox.SelectedIndex = prefs.Density == AppDensityPreference.Compact ? 1 : 0;
        SelectComboByTag(TextScaleComboBox, prefs.TextScalePercent.ToString());
        ReduceAnimationsToggle.IsOn = prefs.ReduceAnimations;
        SelectComboByTag(StartupLandingComboBox, prefs.StartupLandingRoute);
        RememberOpenTabsToggle.IsOn = prefs.RememberOpenTabs;
        SelectComboByTag(SidebarModeComboBox, prefs.SidebarMode);
        SelectComboByTag(DefaultEnrollmentsViewComboBox, prefs.DefaultEnrollmentsView);
        SelectComboByTag(DefaultFinanceTabComboBox, prefs.DefaultFinanceTab);
        Use24HourClockToggle.IsOn = prefs.Use24HourClock;
        CounterSoundCuesToggle.IsOn = prefs.EnableCounterSoundCues;

        KeepSignedInToggle.IsOn = prefs.KeepSessionSignedIn;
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
        _themeService.AppearanceChanged -= ThemeService_AppearanceChanged;
        _themeService.AppearanceChanged += ThemeService_AppearanceChanged;

        AppVersionSummaryText.Text = $"KoAkademy Desktop v{_updateService.CurrentVersionDisplay} · {_updateService.ArchitectureDisplay} · {_updateService.InstallModeDisplay}";
        ApplyUpdateStatus(_updateService.LastResult);

        RefreshServerBrandingCard();
        _ = RefreshPrintersUiAsync(reloadPrinters: true);
        RefreshAssessmentLayoutSettings();
        _ = RefreshCacheSummaryUiAsync();
        _offlineSync.Changed -= OfflineSync_Changed;
        _offlineSync.Changed += OfflineSync_Changed;
        _session.ContextChanged -= Session_OfflineContextChanged;
        _session.ContextChanged += Session_OfflineContextChanged;
        RefreshOfflineEdits();
        RefreshConnectionSecurityUi();
        RefreshPersonalizationVisualState();
        PresenceStatusText.Text = _profileService.Preferences.EnableDesktopNotifications
            ? $"Native Windows notifications enabled · {_notificationService.DeliveryModeSummary}."
            : "Native Windows notification banners are muted (in-app bell remains active).";
        SelectCategory(_activeCategory);

        if (_session.User is not null)
        {
            SessionUserText.Text = $"{_session.User.Name} · {_session.User.RoleLabel}";
            RailUserNameText.Text = _session.User.Name;
            RailUserAvatar.DisplayName = _session.User.Name;
        }
        else
        {
            SessionUserText.Text = "Not signed in";
            RailUserNameText.Text = "My Profile";
            RailUserAvatar.DisplayName = "Account";
        }

        SessionMetaText.Text = _session.ActiveServer is not null
            ? $"{_session.User?.Email} · {_session.ActiveServer.BaseUrl}"
            : "—";

        _isInitializing = false;

        await LoadMfaSummaryAsync();
    }

    // ─────────────────────────────────────────────────────────────────────
    // Category Navigation & Instant Setting Search
    // ─────────────────────────────────────────────────────────────────────

    private void CategoryNavButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            SelectCategory(tag);
        }
    }

    private void SelectCategory(string categoryTag)
    {
        _activeCategory = categoryTag;

        PersonalizationPanel.Visibility = categoryTag == "personalization" ? Visibility.Visible : Visibility.Collapsed;
        WorkspacePanel.Visibility = categoryTag == "workspace" ? Visibility.Visible : Visibility.Collapsed;
        HardwarePanel.Visibility = categoryTag == "hardware" ? Visibility.Visible : Visibility.Collapsed;
        GradingPanel.Visibility = categoryTag == "grading" ? Visibility.Visible : Visibility.Collapsed;
        SecurityPanel.Visibility = categoryTag == "security" ? Visibility.Visible : Visibility.Collapsed;
        NotificationsPanel.Visibility = categoryTag == "notifications" ? Visibility.Visible : Visibility.Collapsed;
        ServerPanel.Visibility = categoryTag == "server" ? Visibility.Visible : Visibility.Collapsed;

        var navItems = new (string Tag, Button Btn, Border Indicator, string Icon, string Title, string Subtitle)[]
        {
            ("personalization", CatPersonalizationBtn, CatPersonalizationIndicator, "\uE790", "Personalization", "Customize app theme, live Fluent accent color, window surface material, and layout comfort."),
            ("workspace", CatWorkspaceBtn, CatWorkspaceIndicator, "\uE737", "Workspace & Startup", "Control landing tabs, default module views, time format, counter audio cues, and portable backups."),
            ("hardware", CatHardwareBtn, CatHardwareIndicator, "\uE749", "Printers & Hardware", "Configure thermal receipt printers, RJ11 cash drawer kick, silent PDF laser printing, and USB QR scanners."),
            ("grading", CatGradingBtn, CatGradingIndicator, "\uE82D", "Grading & Release", "Configure student grade visibility, manual publish & clearance gates, GWA calculation formula, and keyword exemptions like NSTP."),
            ("security", CatSecurityBtn, CatSecurityIndicator, "\uEA18", "Security & Connection", "Inspect live TLS 1.2/1.3 handshakes, pin server keys, encrypt offline cache, and manage workstation locks."),
            ("notifications", CatNotificationsBtn, CatNotificationsIndicator, "\uEA8F", "Notifications & Cache", "Manage system tray presence, Windows 11 toast alerts, and local offline resilience snapshots."),
            ("server", CatServerBtn, CatServerIndicator, "\uE774", "Server & Updates", "Switch institution servers, sync app icon & name branding, manage your session, and check for releases."),
        };

        var activeBg = BrushOf("SubtleFillColorSecondaryBrush");
        foreach (var item in navItems)
        {
            var isSelected = string.Equals(item.Tag, categoryTag, StringComparison.OrdinalIgnoreCase);
            item.Indicator.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
            item.Btn.Background = isSelected ? activeBg : new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            if (isSelected)
            {
                CategoryHeaderIcon.Glyph = item.Icon;
                CategoryTitleText.Text = item.Title;
                CategorySubtitleText.Text = item.Subtitle;
            }
        }

        if (string.Equals(categoryTag, "grading", StringComparison.OrdinalIgnoreCase) && !_gradingSettingsLoaded)
        {
            _ = LoadGradingSettingsAsync();
        }

        ContentScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void SettingsSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        var query = sender.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            sender.ItemsSource = null;
            return;
        }

        var matches = SearchCatalog
            .Where(s =>
                s.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(s => $"{s.Label}  ·  {s.CategoryName}")
            .Take(7)
            .ToList();

        sender.ItemsSource = matches;
    }

    private void SettingsSearchBox_SuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        if (args.SelectedItem is string label)
        {
            NavigateFromSearchText(label);
        }
    }

    private void SettingsSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var query = args.ChosenSuggestion as string ?? args.QueryText;
        NavigateFromSearchText(query);
    }

    private void NavigateFromSearchText(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        var match = SearchCatalog.FirstOrDefault(s =>
            query.Contains(s.Label, StringComparison.OrdinalIgnoreCase)
            || s.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
            || s.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase)
            || s.CategoryName.Contains(query, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
        {
            SelectCategory(match.CategoryTag);
            SettingsSearchBox.Text = string.Empty;
            SettingsSearchBox.ItemsSource = null;
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Personalization Visual Cards (Theme, Accent, Backdrop)
    // ─────────────────────────────────────────────────────────────────────

    private void RefreshPersonalizationVisualState()
    {
        var prefs = _profileService.Preferences;
        var activeProfile = _profileService.GetActiveProfile();
        var schoolHex = activeProfile.BrandingThemeColor ?? _session.Branding?.ThemeColor;

        // Live preview dots for Windows System & School Brand
        SwatchSystemDot.Background = new SolidColorBrush(_themeService.GetPreviewAccentColor("System"));
        SwatchSchoolDot.Background = new SolidColorBrush(_themeService.GetPreviewAccentColor("Institution", schoolHex));
        SchoolColorCaptionText.Text = !string.IsNullOrWhiteSpace(schoolHex) ? schoolHex : "Server color";

        var accentBorder = BrushOf("AccentFillColorDefaultBrush");
        var defaultBorder = BrushOf("CardStrokeColorDefaultBrush");

        // 1. Highlight Theme Card
        var themeCards = new (AppThemePreference Mode, Button Btn, FontIcon Check)[]
        {
            (AppThemePreference.System, ThemeSystemCardBtn, ThemeSystemCheck),
            (AppThemePreference.Light, ThemeLightCardBtn, ThemeLightCheck),
            (AppThemePreference.Dark, ThemeDarkCardBtn, ThemeDarkCheck),
        };
        foreach (var (mode, btn, check) in themeCards)
        {
            var isSelected = prefs.Theme == mode;
            btn.BorderBrush = isSelected ? accentBorder : defaultBorder;
            btn.BorderThickness = isSelected ? new Thickness(2) : new Thickness(1);
            check.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
        }

        // 2. Highlight Accent Color Card
        var liveMatchSchool = _themeService.MatchInstitutionAccentColor;
        var liveAccentPreset = _themeService.CurrentAccentPreset;
        var selectedAccentKey = liveMatchSchool ? "Institution" : liveAccentPreset;
        var accentCards = new (string Key, Button Btn, FontIcon Check)[]
        {
            ("System", AccentSystemCardBtn, CheckAccentSystem),
            ("Institution", AccentSchoolCardBtn, CheckAccentSchool),
            ("Amber", AccentAmberCardBtn, CheckAccentAmber),
            ("Indigo", AccentIndigoCardBtn, CheckAccentIndigo),
            ("Emerald", AccentEmeraldCardBtn, CheckAccentEmerald),
            ("Rose", AccentRoseCardBtn, CheckAccentRose),
            ("Cyan", AccentCyanCardBtn, CheckAccentCyan),
            ("Slate", AccentSlateCardBtn, CheckAccentSlate),
        };
        foreach (var (key, btn, check) in accentCards)
        {
            var isSelected = string.Equals(selectedAccentKey, key, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = isSelected ? accentBorder : defaultBorder;
            btn.BorderThickness = isSelected ? new Thickness(2) : new Thickness(1);
            check.Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed;
        }

        // 3. Highlight Backdrop Material Card
        var backdropCards = new (string Key, Button Btn)[]
        {
            ("Mica", BackdropMicaBtn),
            ("MicaAlt", BackdropMicaAltBtn),
            ("Acrylic", BackdropAcrylicBtn),
            ("Solid", BackdropSolidBtn),
        };
        foreach (var (key, btn) in backdropCards)
        {
            var isSelected = string.Equals(prefs.BackdropMaterial, key, StringComparison.OrdinalIgnoreCase);
            btn.BorderBrush = isSelected ? accentBorder : defaultBorder;
            btn.BorderThickness = isSelected ? new Thickness(2) : new Thickness(1);
        }

        // 4. Update Live Preview Banner Badge & Summary
        var activeThemeLabel = ActualTheme == ElementTheme.Dark ? "Dark" : "Light";
        var accentDisplay = liveMatchSchool
            ? "School Brand"
            : (string.Equals(liveAccentPreset, "System", StringComparison.OrdinalIgnoreCase) ? "Windows Accent" : liveAccentPreset);

        LiveAccentBadgeText.Text = $"{accentDisplay} · {activeThemeLabel}";
        LivePreviewSummaryText.Text = $"Material: {prefs.BackdropMaterial} · Density: {prefs.Density} · Text Scale: {prefs.TextScalePercent}%";
    }

    private void ThemeCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        var pref = tag switch
        {
            "Light" => AppThemePreference.Light,
            "Dark" => AppThemePreference.Dark,
            _ => AppThemePreference.System,
        };
        _themeService.ApplyTheme(pref);
    }

    private void AccentCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        var schoolHex = _profileService.GetActiveProfile().BrandingThemeColor ?? _session.Branding?.ThemeColor;
        if (string.Equals(tag, "Institution", StringComparison.OrdinalIgnoreCase))
        {
            _themeService.ApplyAccentColor(
                _profileService.Preferences.AccentPreset,
                schoolHex,
                matchInstitution: true,
                persist: true);
        }
        else
        {
            _themeService.ApplyAccentColor(
                tag,
                schoolHex,
                matchInstitution: false,
                persist: true);
        }
    }

    private void BackdropCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag)
        {
            return;
        }

        _themeService.ApplyBackdrop(tag, persist: true);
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

    private void TextScaleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        var tag = (TextScaleComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (int.TryParse(tag, out var pct))
        {
            _themeService.ApplyTextScale(pct, persist: true);
        }
    }

    private void ReduceAnimationsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _themeService.ApplyReduceAnimations(ReduceAnimationsToggle.IsOn, persist: true);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Server Branding & Switching
    // ─────────────────────────────────────────────────────────────────────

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
            ServerLockBadgeBorder.Background = BrushOf("KoSuccessSoftBrush");
            ServerLockBadgeText.Foreground = BrushOf("KoSuccessBrush");
        }
        else
        {
            ServerLockBadgeText.Text = "Unlocked";
            ServerLockBadgeBorder.Background = BrushOf("KoSurfaceSubtleBrush");
            ServerLockBadgeText.Foreground = BrushOf("TextFillColorSecondaryBrush");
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
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(urlBox.Text))
        {
            StatusToast(SettingsBrandingStatusText, "Enter a server URL (e.g. https://campus.koakademy.edu) to add an institution server.", InfoBarSeverity.Warning, "Server URL Required");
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
        StatusToast(
            SettingsBrandingStatusText,
            sync.Message ?? (sync.IsSuccess ? "Server branding updated." : "Unable to refresh server branding."),
            sync.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            sync.IsSuccess ? "Branding Updated" : "Branding Refresh Failed");
    }

    private async void RemoveServerButton_Click(object sender, RoutedEventArgs e)
    {
        var target = GetSelectedServerProfile();
        if (target is null)
        {
            return;
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Remove Server Profile?",
            $"Remove {target.Name} ({target.BaseUrl}) from this workstation?",
            "Remove Server",
            isDanger: true))
        {
            return;
        }

        if (_profileService.DeleteProfile(target.Id))
        {
            RefreshServerBrandingCard();
            StatusToast(SettingsBrandingStatusText, $"Removed server profile {target.BaseUrl}.", InfoBarSeverity.Success, "Server Removed");
        }
        else
        {
            StatusToast(SettingsBrandingStatusText, "This server profile could not be removed (it may be the only remaining profile).", InfoBarSeverity.Warning, "Remove Failed");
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

    // ─────────────────────────────────────────────────────────────────────
    // Security, MFA & Workstation Access
    // ─────────────────────────────────────────────────────────────────────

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
        MfaBadgeBorder.Background = BrushOf(active ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
        MfaBadgeText.Foreground = BrushOf(active ? "KoSuccessBrush" : "KoWarningBrush");
    }

    private void KeepSignedInToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _authService.SetKeepSessionSignedIn(KeepSignedInToggle.IsOn);
    }

    private void WindowsHelloToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing)
        {
            return;
        }

        _profileService.UpdatePreferences(p => p with { RequireWindowsHelloOnLaunch = WindowsHelloToggle.IsOn });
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
            TlsStatusBadgeBorder.Background = BrushOf("KoWarningSoftBrush");
            TlsStatusBadgeText.Foreground = BrushOf("KoWarningBrush");
        }
        else if (!string.IsNullOrWhiteSpace(snap.WarningMessage) || snap.PinMatches == false)
        {
            TlsStatusBadgeText.Text = "Attention";
            TlsStatusBadgeBorder.Background = BrushOf("KoDangerSoftBrush");
            TlsStatusBadgeText.Foreground = BrushOf("KoDangerBrush");
        }
        else
        {
            TlsStatusBadgeText.Text = snap.IsPinned ? $"{snap.TlsProtocol} · Pinned" : $"{snap.TlsProtocol} · Verified";
            TlsStatusBadgeBorder.Background = BrushOf("KoSuccessSoftBrush");
            TlsStatusBadgeText.Foreground = BrushOf("KoSuccessBrush");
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

    // ─────────────────────────────────────────────────────────────────────
    // Workspace, Startup & Portable JSON Profile
    // ─────────────────────────────────────────────────────────────────────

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

        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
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
            StatusToast(PortableProfileStatusText, $"Exported workstation profile to {file.Name}.", InfoBarSeverity.Success, "Profile Exported");
        }
        catch (Exception ex)
        {
            StatusToast(PortableProfileStatusText, $"Export failed: {ex.Message}", InfoBarSeverity.Error, "Export Failed");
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

            if (ok)
            {
                _themeService.ApplyAllFromPreferences(_session.Branding?.ThemeColor);
                App.MainWindowInstance?.ApplyWorkspacePreferences();
                SettingsPage_Loaded(this, new RoutedEventArgs());
            }

            StatusToast(PortableProfileStatusText, message, ok ? InfoBarSeverity.Success : InfoBarSeverity.Error, ok ? "Profile Imported" : "Import Failed");
        }
        catch (Exception ex)
        {
            StatusToast(PortableProfileStatusText, $"Import failed: {ex.Message}", InfoBarSeverity.Error, "Import Failed");
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Printers & Hardware
    // ─────────────────────────────────────────────────────────────────────

    private async Task RefreshPrintersUiAsync(bool reloadPrinters)
    {
        if (reloadPrinters)
        {
            var detected = await Task.Run(() => _directPrintService.GetInstalledPrinters().ToList());
            _installedPrinters = detected;
        }

        ApplyPrintersUi();
    }

    private void ApplyPrintersUi()
    {
        var previousInit = _isInitializing;
        _isInitializing = true;

        var prefs = _profileService.Preferences;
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

        var deskScope = _profileService.GetActiveProfile().Id;
        var deskSettings = _profileService.GetCashierDeskSettings(deskScope);
        CashierWorkflowModeComboBox.SelectedIndex = deskSettings.Mode switch
        {
            CashierWorkflowMode.PaperBooklet => 1,
            CashierWorkflowMode.Paperless => 2,
            CashierWorkflowMode.ThermalPos => 3,
            _ => 0,
        };
        var modeDesc = Services.Finance.CashierWorkflowHelper.Describe(
            deskSettings.Mode,
            _directPrintService.HasDefaultDocumentPrinter,
            prefs.SilentPrintDocuments);
        CashierWorkflowDescText.Text = modeDesc.Description;

        var receiptSummary = string.IsNullOrWhiteSpace(prefs.DefaultReceiptPrinter)
            ? $"Cashier: {modeDesc.ShortLabel}"
            : $"Cashier: {modeDesc.ShortLabel} · Thermal: {prefs.DefaultReceiptPrinter} ({prefs.ReceiptPaperWidthMm}mm)";
        var docSummary = string.IsNullOrWhiteSpace(prefs.DefaultDocumentPrinter)
            ? "Documents: Windows Print Dialog"
            : $"Documents: {prefs.DefaultDocumentPrinter} ({(prefs.SilentPrintDocuments ? "Silent 1-click" : "Dialog")})";
        HardwareStatusText.Text = $"{receiptSummary} · {docSummary}";

        _isInitializing = previousInit;
    }

    private void CashierWorkflowModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var tag = (CashierWorkflowModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var nextMode = tag switch
        {
            "PaperBooklet" => CashierWorkflowMode.PaperBooklet,
            "Paperless" => CashierWorkflowMode.Paperless,
            "ThermalPos" => CashierWorkflowMode.ThermalPos,
            _ => CashierWorkflowMode.StandardPdf,
        };

        var scope = _profileService.GetActiveProfile().Id;
        var current = _profileService.GetCashierDeskSettings(scope);
        _profileService.SetCashierDeskSettings(scope, current with { Mode = nextMode });
        ApplyPrintersUi();
    }

    private void ReceiptPrinterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var idx = ReceiptPrinterComboBox.SelectedIndex;
        var selectedName = idx > 0 && idx <= _installedPrinters.Count ? _installedPrinters[idx - 1].Name : null;
        _profileService.UpdatePreferences(p => p with { DefaultReceiptPrinter = selectedName });
        ApplyPrintersUi();
    }

    private void ReceiptPaperWidthComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var widthMm = ReceiptPaperWidthComboBox.SelectedIndex == 1 ? 58 : 80;
        _profileService.UpdatePreferences(p => p with { ReceiptPaperWidthMm = widthMm });
        ApplyPrintersUi();
    }

    private void ReceiptOptionsCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with
        {
            AutoPrintReceiptOnPayment = AutoPrintReceiptCheckBox.IsChecked == true,
            OpenCashDrawerOnCashPayment = CashDrawerKickCheckBox.IsChecked == true,
        });
    }

    private void DocumentPrinterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        var idx = DocumentPrinterComboBox.SelectedIndex;
        var selectedName = idx > 0 && idx <= _installedPrinters.Count ? _installedPrinters[idx - 1].Name : null;
        _profileService.UpdatePreferences(p => p with { DefaultDocumentPrinter = selectedName });
        ApplyPrintersUi();
    }

    private void SilentPrintDocumentsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { SilentPrintDocuments = SilentPrintDocumentsToggle.IsOn });
        ApplyPrintersUi();
    }

    private void GlobalBarcodeScannerToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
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

    private async void RefreshPrintersButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshPrintersUiAsync(reloadPrinters: true);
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
            if (XamlRoot is null) return;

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

        var res = await Task.Run(() => _directPrintService.PrintThermalReceipt(sample, kickCashDrawer: false));
        StatusToast(HardwareStatusText, res.Message, res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? "Test Receipt Sent" : "Test Receipt Failed");
    }

    private async void TestCashDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        var res = await Task.Run(() => _directPrintService.KickCashDrawer());
        StatusToast(HardwareStatusText, res.Message, res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? "Cash Drawer Opened" : "Cash Drawer Failed");
    }

    private async void TestDocumentPrintButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_directPrintService.HasDefaultDocumentPrinter)
        {
            StatusToast(HardwareStatusText, "Select a Document Laser Printer first to test silent PDF printing.", InfoBarSeverity.Warning, "No Document Printer");
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(TestDocumentPrintButton, "Printing...", async () =>
        {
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
            StatusToast(HardwareStatusText, res.Message, res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? "Test Page Sent" : "Test Print Failed");
        });
    }

    // ─────────────────────────────────────────────────────────────────────
    // Notifications, Tray & Offline Cache
    // ─────────────────────────────────────────────────────────────────────

    private void MinimizeToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { MinimizeToTray = MinimizeToTrayToggle.IsOn });
        PresenceStatusText.Text = MinimizeToTrayToggle.IsOn
            ? "Closing the window will minimize to the Windows system tray."
            : "Closing the window will exit the application immediately.";
    }

    private void DesktopNotificationsToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
        _profileService.UpdatePreferences(p => p with { EnableDesktopNotifications = DesktopNotificationsToggle.IsOn });
        PresenceStatusText.Text = DesktopNotificationsToggle.IsOn
            ? "Windows 11 toast notifications & taskbar unread badge enabled."
            : "Windows 11 toast popups paused (in-app bell remains active).";
    }

    private void SendTestNotificationButton_Click(object sender, RoutedEventArgs e)
    {
        var sent = _notificationService.SendTestNotification();
        if (sent)
        {
            StatusToast(PresenceStatusText, $"Test native Windows notification dispatched ({_notificationService.DeliveryModeSummary}). Click it to open Command Center.", InfoBarSeverity.Success, "Test Notification Sent");
        }
        else
        {
            StatusToast(PresenceStatusText, "Could not display notification. Verify Windows Settings → System → Notifications is enabled for KoAkademy Desktop.", InfoBarSeverity.Warning, "Notification Blocked");
        }
    }

    private void RefreshCacheSummaryUi() => _ = RefreshCacheSummaryUiAsync();

    private async Task RefreshCacheSummaryUiAsync()
    {
        var serverId = _session.ActiveServer?.Id;
        var summary = await Task.Run(() => _resilienceStore.GetCacheSummary(serverId));
        var kb = Math.Max(0, (summary.TotalBytes + 1023) / 1024);
        var updated = summary.LastUpdatedUtc.HasValue
            ? $" · Last synced {summary.LastUpdatedUtc.Value.LocalDateTime:MMM d, h:mm tt}"
            : string.Empty;
        LocalCacheSummaryText.Text = $"{summary.EntryCount} cached {(summary.EntryCount == 1 ? "snapshot" : "snapshots")} · {kb:N0} KB{updated}";
    }

    private async void ClearOfflineCacheButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Clear Offline Cache?",
            "Delete all locally cached snapshots on this workstation?",
            "Clear Cache",
            consequenceNote: "Snapshots rebuild automatically on the next live sync. Queued student edits are not affected.",
            isDanger: true))
        {
            return;
        }

        _resilienceStore.ClearCache();
        RefreshCacheSummaryUi();
        StatusToast(LocalCacheSummaryText, "Offline cache cleared. Fresh snapshots will save automatically on your next live sync.", InfoBarSeverity.Success, "Cache Cleared");
    }

    private void OfflineSync_Changed(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(RefreshOfflineEdits);

    private void Session_OfflineContextChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(() =>
        {
            RefreshOfflineEdits();
            if (_assessmentSettingsScope != _assessmentDocuments.AssessmentSettingsScope)
                RefreshAssessmentLayoutSettings();
        });

    private void RefreshOfflineEdits()
    {
        OfflineEditsList.Children.Clear();
        if (OfflineAccountScope.Capture(_session) is not { } scope)
        {
            OfflineEditsSummary.Text = "Sign in to your KoAkademy account to view its pending edits.";
            SyncStudentEditsButton.IsEnabled = false;
            return;
        }

        try
        {
            var edits = _offlineSync.GetEdits();
            OfflineEditsSummary.Text = edits.Count == 0
                ? "No queued student edits for this campus."
                : "Pending edits sync when KoAkademy reconnects. Review edits that need a decision.";
            SyncStudentEditsButton.IsEnabled = edits.Any(edit => edit.ReviewMessage is null);
            foreach (var edit in edits)
            {
                var review = edit.ReviewMessage is not null;
                var button = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Content = $"{edit.StudentName} · {(review ? "Needs review" : "Pending")}",
                };
                button.Click += async (_, _) => await ReviewOfflineEditAsync(scope, edit);
                OfflineEditsList.Children.Add(button);
            }
        }
        catch (Exception ex) when (OfflineStudentSyncService.IsStorageError(ex))
        {
            OfflineEditsSummary.Text = "Windows could not read the local sync queue.";
            SyncStudentEditsButton.IsEnabled = false;
        }
    }

    private async void SyncStudentEditsButton_Click(object sender, RoutedEventArgs e)
    {
        await ActionModalHelper.RunButtonBusyAsync(SyncStudentEditsButton, "Syncing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Syncing Student Edits", "Uploading queued offline edits...");
            try
            {
                await _offlineSync.SyncPendingAsync();
                RefreshOfflineEdits();
                progress.CompleteSuccess("Sync Finished", "Queued student edits were processed. Review any items that still need a decision.");
            }
            catch (Exception ex) when (OfflineStudentSyncService.IsStorageError(ex))
            {
                progress.CompleteError("Sync Failed", "The local queue is busy or unavailable. Try again shortly.");
                OfflineEditsSummary.Text = "The local queue is busy or unavailable. Try again shortly.";
            }
        }, restoreEnabled: false);
        SyncStudentEditsButton.IsEnabled = _offlineSync.GetEdits().Any(edit => edit.ReviewMessage is null);
    }

    private async Task ReviewOfflineEditAsync(OfflineAccountScope scope, PendingStudentProfileEdit edit)
    {
        if (scope != OfflineAccountScope.Capture(_session)) return;

        var content = new StackPanel { Spacing = 10 };
        content.Children.Add(new TextBlock
        {
            Text = edit.ReviewMessage ?? $"Saved on this PC at {edit.SavedAt.LocalDateTime:MMM d, h:mm tt}.",
            TextWrapping = TextWrapping.Wrap,
        });

        foreach (var (field, change) in edit.Request.Changes)
        {
            var label = string.Join(" ", field.Split('_').Select(word => char.ToUpperInvariant(word[0]) + word[1..]));
            var values = $"Original  {change.Before ?? "(blank)"}\nMy edit  {change.After ?? "(blank)"}";
            if (edit.Current?.TryGetValue(field, out var serverValue) == true)
                values += $"\nServer  {serverValue ?? "(blank)"}";
            content.Children.Add(new TextBlock { Text = $"{label}\n{values}", TextWrapping = TextWrapping.Wrap });
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = edit.StudentName,
            Content = new ScrollViewer { Content = content, MaxHeight = 280 },
            PrimaryButtonText = edit.Current is { Count: > 0 } ? "Keep My Changes" : string.Empty,
            SecondaryButtonText = edit.ReviewMessage is not null ? "Discard Queued Edit" : string.Empty,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
        };
        var selection = await dialog.ShowAsync();
        if (selection == ContentDialogResult.None) return;

        try
        {
            if (_offlineSync.Resolve(scope, edit, keepMyChanges: selection == ContentDialogResult.Primary)
                && selection == ContentDialogResult.Primary)
                await _offlineSync.SyncPendingAsync();
            RefreshOfflineEdits();
        }
        catch (Exception ex) when (OfflineStudentSyncService.IsStorageError(ex))
        {
            OfflineEditsSummary.Text = "The local queue is busy or unavailable. Try again shortly.";
        }
    }

    // ─────────────────────────────────────────────────────────────────────
    // Session & Software Updates
    // ─────────────────────────────────────────────────────────────────────

    private async void SyncSessionButton_Click(object sender, RoutedEventArgs e)
    {
        await ActionModalHelper.RunButtonBusyAsync(SyncSessionButton, "Syncing...", async () =>
        {
            var ok = await _authService.RefreshBootstrapAsync();
            if (ok)
            {
                _feedback.ShowSuccess("Session Synced", "Campus, term, and account context refreshed from the server.");
            }
            else
            {
                _feedback.ShowWarning("Sync Failed", "Could not refresh your session. Check your connection and try again.");
            }
        });
    }

    private async void SignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Sign Out of KoAkademy?",
            "You will be returned to the sign-in screen on this workstation.",
            "Sign Out",
            isDanger: true))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(SignOutButton, "Signing Out...", async () =>
        {
            await _authService.SignOutAsync();
        });
    }

    private void AutoCheckUpdatesToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isInitializing) return;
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
        if (_availableRelease is null || XamlRoot is null) return;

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
        catch (Exception ex)
        {
            _feedback.ShowError("Could Not Open Browser", $"Open {AppUpdateService.ReleasesPageUrl} manually. ({ex.Message})");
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
            UpdateBadgeBorder.Background = BrushOf("KoInfoSoftBrush");
            UpdateBadgeText.Foreground = BrushOf("KoInfoBrush");
            UpdateStatusText.Text = $"{result.Message}{lastChecked}";
            return;
        }

        _availableRelease = null;
        InstallUpdateButton.Visibility = Visibility.Collapsed;

        if (result.IsSuccess)
        {
            UpdateBadgeText.Text = "Up to date";
            UpdateBadgeBorder.Background = BrushOf("KoSuccessSoftBrush");
            UpdateBadgeText.Foreground = BrushOf("KoSuccessBrush");
            UpdateStatusText.Text = $"{result.Message}{lastChecked}";
        }
        else
        {
            UpdateBadgeText.Text = "Check failed";
            UpdateBadgeBorder.Background = BrushOf("KoWarningSoftBrush");
            UpdateBadgeText.Foreground = BrushOf("KoWarningBrush");
            UpdateStatusText.Text = $"{result.Message}{lastChecked}";
        }
    }
}
