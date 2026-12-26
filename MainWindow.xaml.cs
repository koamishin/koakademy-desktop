using System.ComponentModel;
using System.Diagnostics;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Pages;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Search;
using KoAkademyDesktop.Services.Security;
using KoAkademyDesktop.Services.Shell;
using KoAkademyDesktop.Services.Sync;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Services.Updates;
using KoAkademyDesktop.Views.Academics;
using KoAkademyDesktop.Views.Administration;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Dashboards;
using KoAkademyDesktop.Views.Enrollments;
using KoAkademyDesktop.Views.Finance;
using KoAkademyDesktop.Views.Profile;
using KoAkademyDesktop.Views.Reports;
using KoAkademyDesktop.Views.Students;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
#if DEBUG
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
#endif

namespace KoAkademyDesktop;

public sealed partial class MainWindow : Window
{
    private readonly AppSessionContext _session;
    private readonly AuthSessionService _authService;
    private readonly KoAkademyApiClient _apiClient;
    private readonly AdminWorkspaceService _workspaceService;
    private readonly EnrollmentManagementService _enrollmentService;
    private readonly StudentManagementService _studentService;
    private readonly GlobalQuickSearchService _quickSearchService;
    private readonly ThemeService _themeService;
    private readonly AppBrandingService _brandingService;
    private readonly ServerProfileService _profileService;
    private readonly SecureConnectionService _securityService;
    private readonly BarcodeScannerService _scannerService;
    private readonly DirectPrintService _directPrintService;
    private readonly WorkstationActivityService _activityService;
    private readonly OfflineStudentSyncService _offlineSync;
    private readonly DeltaSyncService _deltaSync;
    private readonly DesktopEtagCache _etagCache;
    private readonly DesktopNotificationService _notificationService;
    private readonly SystemTrayService _trayService;
    private readonly IdleLockMonitorService _idleLockService;
    private readonly IAppUpdateService _updateService;
    private readonly UpdateCheckCoordinator _updateCoordinator;
    private readonly AppFeedbackService _feedback;

    private readonly CancellationTokenSource _windowLifetimeCts = new();
    private CancellationTokenSource? _heartbeatCts;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _deferredUpdatePromptTimer;
    private bool _handlingUnauthorized;
    private bool _isUpdateDialogOpen;
    private bool _isWindowClosed;
    private string _activeActivityFilter = "all";
    private string _activeNotificationFilter = "all";

    private sealed class WorkspaceTabState
    {
        public required TabViewItem TabItem { get; init; }
        public required Frame Frame { get; init; }
        public required string RouteTag { get; set; }
        public required string Title { get; set; }
        public required string Glyph { get; set; }
        public Type? PageType { get; set; }
        public object? Parameter { get; set; }
        public bool IsPinned { get; set; }
        public string? PendingCustomTitle { get; set; }
        public string? PendingCustomGlyph { get; set; }
    }

    private readonly List<WorkspaceTabState> _tabs = [];
    private readonly List<SecondaryWorkspaceWindow> _secondaryWindows = [];

    private UpdateReleaseInfo? _pendingUpdateRelease;
    private WalkUpScanDialog? _activeScanDialog;
    private bool _isExplicitExit;
    private bool _isDebugCaptureMode;
    private bool _isWorkstationLocked;
    internal bool IsWorkstationLocked => _isWorkstationLocked;
    private bool _suppressNavSelection;
    private bool _isQuickSearchOpen;
    private readonly bool _idMakerStandalone;
    private Grid? _idMakerHost;
    private const string IdMakerAction = "administration.id-maker";
    private Window? _idMakerWindow;
    private Frame? _idMakerFrame;
    private TextBlock? _idMakerContext;
    private InfoBar? _idMakerAccess;
    private List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> _quickSearchItems = [];
    private CancellationTokenSource? _quickSearchCts;
    private string _quickSearchSourceBadge = string.Empty;

    private WorkspaceTabState? ActiveTab =>
        WorkspaceTabView.SelectedItem is TabViewItem tvi ? tvi.Tag as WorkspaceTabState : _tabs.FirstOrDefault();

    private Frame? ActiveFrame => ActiveTab?.Frame;

    public MainWindow(bool idMakerStandalone = false)
    {
        _idMakerStandalone = idMakerStandalone;
        InitializeComponent();

        _session = App.Services.GetRequiredService<AppSessionContext>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _apiClient = App.Services.GetRequiredService<KoAkademyApiClient>();
        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _enrollmentService = App.Services.GetRequiredService<EnrollmentManagementService>();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _quickSearchService = App.Services.GetRequiredService<GlobalQuickSearchService>();
        _themeService = App.Services.GetRequiredService<ThemeService>();
        _brandingService = App.Services.GetRequiredService<AppBrandingService>();
        _profileService = App.Services.GetRequiredService<ServerProfileService>();
        _securityService = App.Services.GetRequiredService<SecureConnectionService>();
        _scannerService = App.Services.GetRequiredService<BarcodeScannerService>();
        _directPrintService = App.Services.GetRequiredService<DirectPrintService>();
        _activityService = App.Services.GetRequiredService<WorkstationActivityService>();
        _offlineSync = App.Services.GetRequiredService<OfflineStudentSyncService>();
        _deltaSync = App.Services.GetRequiredService<DeltaSyncService>();
        _etagCache = App.Services.GetRequiredService<DesktopEtagCache>();
        _notificationService = App.Services.GetRequiredService<DesktopNotificationService>();
        _trayService = App.Services.GetRequiredService<SystemTrayService>();
        _idleLockService = App.Services.GetRequiredService<IdleLockMonitorService>();
        _updateService = App.Services.GetRequiredService<IAppUpdateService>();
        _updateCoordinator = App.Services.GetRequiredService<UpdateCheckCoordinator>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

        AppWindow.Resize(new Windows.Graphics.SizeInt32(1240, 780));
        StatusVersionText.Text = $"v{_updateService.CurrentVersionDisplay}";

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(QuickSearchListView, 150);

        RootLayout.Loaded += RootLayout_Loaded;
        NavView.ItemInvoked += NavView_ItemInvoked;
        RootLayout.ActualThemeChanged += RootLayout_ActualThemeChanged;
        RootLayout.PreviewKeyDown += RootLayout_PreviewKeyDown;
        AppWindow.Closing += AppWindow_Closing;
        Activated += MainWindow_Activated;
        Closed += MainWindow_Closed;

        _session.SessionChanged += Session_SessionChanged;
        _session.ContextChanged += Session_ContextChanged;
        _themeService.AppearanceChanged += ThemeService_AppearanceChanged;
        _brandingService.BrandingChanged += BrandingService_BrandingChanged;
        _profileService.ProfilesChanged += ProfileService_ProfilesChanged;
        _updateService.UpdateStateChanged += UpdateService_UpdateStateChanged;
        if (_idMakerStandalone)
        {
            SetupIdMakerStandalone();
        }
        else
        {
            _session.PropertyChanged += Session_ConnectionPropertyChanged;
            _offlineSync.Changed += OfflineSync_Changed;
            _scannerService.AttachToRoot(RootLayout);
            _scannerService.ScanDetected += ScannerService_ScanDetected;

            _trayService.RestoreRequested += TrayService_RestoreRequested;
            _trayService.ActionRequested += TrayService_ActionRequested;
            _trayService.Initialize(_brandingService.CurrentAppName, _brandingService.CurrentIconIcoPath);

            _notificationService.Initialize();
            _notificationService.NotificationsChanged += NotificationService_NotificationsChanged;
            _notificationService.NavigationRequested += NotificationService_NavigationRequested;
        }

        _idleLockService.IdleLockTriggered += IdleLockService_IdleLockTriggered;
        _securityService.UnauthorizedSessionDetected += SecurityService_UnauthorizedSessionDetected;

        ApplyBrandingChrome();
    }

    private async void RootLayout_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateThemeToggleIcon();
        SemanticIconHelper.EnhanceVisualTree(RootLayout);

#if DEBUG
        var captureDir = Environment.GetEnvironmentVariable("KOAKADEMY_CAPTURE_DIR");
        var triggerPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder,
            "capture_dir.txt");
        if (string.IsNullOrWhiteSpace(captureDir) && File.Exists(triggerPath))
        {
            captureDir = File.ReadAllText(triggerPath).Trim();
            try { File.Delete(triggerPath); } catch { }
        }
        if (!string.IsNullOrWhiteSpace(captureDir))
        {
            await RunDebugPreviewCaptureAsync(captureDir);
            return;
        }
#endif

        SignInControl.Visibility = Visibility.Collapsed;
        RestoringOverlay.Visibility = Visibility.Visible;

        var restored = await _authService.TryRestoreSavedSessionAsync();
        RestoringOverlay.Visibility = Visibility.Collapsed;

        if (!restored)
        {
            SignInControl.Visibility = Visibility.Visible;
            SignInControl.RefreshServerState();
        }

        if (!_idMakerStandalone
            && !_isWindowClosed
            && !_windowLifetimeCts.IsCancellationRequested
            && (_profileService.Preferences.AutoCheckUpdates || _updateService.IsSimulationActive))
        {
            _ = CheckForUpdatesSilentlyAsync(_windowLifetimeCts.Token);
        }
    }

    private async Task CheckForUpdatesSilentlyAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_updateService.StartupCheckDelayMs, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            await _updateService.CheckForUpdatesAutomaticallyAsync(ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Startup update check is strictly best-effort and non-blocking.
        }
    }

    private PromptEligibilityContext BuildPromptEligibilityContext()
    {
        var isWindowVisible = false;
        var isWindowMinimized = false;
        if (!_isWindowClosed)
        {
            try
            {
                isWindowVisible = AppWindow.IsVisible;
                isWindowMinimized = AppWindow.Presenter is OverlappedPresenter overlapped
                    && overlapped.State == OverlappedPresenterState.Minimized;
            }
            catch
            {
                isWindowVisible = false;
            }
        }

        return new PromptEligibilityContext(
            IsStandaloneIdMaker: _idMakerStandalone,
            IsDebugCaptureMode: _isDebugCaptureMode,
            IsWorkstationLocked: _isWorkstationLocked,
            IsWindowVisible: isWindowVisible,
            IsWindowMinimized: isWindowMinimized,
            HasOpenModalDialog: _isUpdateDialogOpen || _activeScanDialog is not null || HasOpenContentDialog(),
            IsXamlRootReady: !_isWindowClosed && RootLayout.XamlRoot is not null);
    }

    private bool HasOpenContentDialog()
    {
        var xamlRoot = RootLayout.XamlRoot;
        if (xamlRoot is null)
        {
            return false;
        }

        return VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot)
            .Any(p => p.Child is ContentDialog);
    }

    private void UpdateService_UpdateStateChanged(object? sender, UpdateCheckResult result)
    {
        if (_isWindowClosed)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isWindowClosed)
            {
                return;
            }

            var action = _updateCoordinator.OnCheckResult(result, BuildPromptEligibilityContext());

            if (result.IsSuccess && result.IsUpdateAvailable && result.LatestRelease is not null)
            {
                _pendingUpdateRelease = result.LatestRelease;

                if (action == UpdatePromptAction.ShowPromptNow)
                {
                    StopDeferredUpdatePromptTimer();
                    UpdateInfoBar.IsOpen = false;
                    _ = ShowUpdateAvailableDialogAsync(result.LatestRelease);
                }
                else if (action == UpdatePromptAction.DeferPrompt)
                {
                    EnsureDeferredUpdatePromptTimer();
                }
            }
            else if (result.IsSuccess && !result.IsUpdateAvailable)
            {
                _pendingUpdateRelease = null;
                StopDeferredUpdatePromptTimer();
                UpdateInfoBar.IsOpen = false;
            }
        });
    }

    private void EnsureDeferredUpdatePromptTimer()
    {
        if (_isWindowClosed || !_updateCoordinator.HasDeferredPrompt)
        {
            return;
        }

        if (_deferredUpdatePromptTimer is null)
        {
            _deferredUpdatePromptTimer = DispatcherQueue.CreateTimer();
            _deferredUpdatePromptTimer.Interval = TimeSpan.FromMilliseconds(750);
            _deferredUpdatePromptTimer.IsRepeating = true;
            _deferredUpdatePromptTimer.Tick += DeferredUpdatePromptTimer_Tick;
        }

        if (!_deferredUpdatePromptTimer.IsRunning)
        {
            _deferredUpdatePromptTimer.Start();
        }
    }

    private void StopDeferredUpdatePromptTimer()
    {
        _deferredUpdatePromptTimer?.Stop();
    }

    private void DeferredUpdatePromptTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        TryPresentDeferredUpdatePrompt();
        _ = SendImmediatePresenceHeartbeatAsync();
    }

    private void TryPresentDeferredUpdatePrompt()
    {
        if (_isWindowClosed || !_updateCoordinator.HasDeferredPrompt)
        {
            StopDeferredUpdatePromptTimer();
            return;
        }

        var release = _updateCoordinator.TryConsumeDeferredPrompt(BuildPromptEligibilityContext());
        if (release is null)
        {
            if (!_updateCoordinator.HasDeferredPrompt)
            {
                StopDeferredUpdatePromptTimer();
            }

            return;
        }

        StopDeferredUpdatePromptTimer();
        _ = ShowUpdateAvailableDialogAsync(release);
    }

    private async Task ShowUpdateAvailableDialogAsync(UpdateReleaseInfo release)
    {
        if (_isWindowClosed
            || _isWorkstationLocked
            || _isUpdateDialogOpen
            || RootLayout.XamlRoot is null
            || HasOpenContentDialog())
        {
            return;
        }

        _isUpdateDialogOpen = true;
        _pendingUpdateRelease = release;
        _updateCoordinator.MarkVersionHandled(release.VersionString);
        UpdateInfoBar.IsOpen = false;

        try
        {
            var dialog = new UpdateAvailableDialog(_updateService, release)
            {
                XamlRoot = RootLayout.XamlRoot,
                RequestedTheme = RootLayout.ActualTheme,
            };
            await dialog.ShowAsync();
        }
        catch
        {
            // Ignore modal show failures if window is tearing down.
        }
        finally
        {
            _isUpdateDialogOpen = false;
        }
    }

    private async void UpdateInfoBarActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdateRelease is null)
        {
            return;
        }

        await ShowUpdateAvailableDialogAsync(_pendingUpdateRelease);
    }

#if DEBUG
    private async Task RunDebugPreviewCaptureAsync(string outputDir)
    {
        _isDebugCaptureMode = true;
        _notificationService.SuppressToasts = true;
        _idleLockService.SuppressIdleLock = true;
        try
        {
            Directory.CreateDirectory(outputDir);

            if (string.Equals(Environment.GetEnvironmentVariable("KOAKADEMY_CAPTURE_TARGET"), "id-maker", StringComparison.OrdinalIgnoreCase))
            {
                if (_idMakerStandalone)
                {
                    if (_session.IsAuthenticated || SignInControl.Visibility != Visibility.Visible ||
                        _idMakerHost?.Visibility != Visibility.Collapsed || _idMakerFrame?.Content is not null ||
                        NavView.Visibility != Visibility.Collapsed)
                        throw new InvalidOperationException("The standalone entry must show sign-in without exposing the editor.");
                    await Task.Delay(150);
                    // Keep remembered staff identifiers out of automated screenshots.
                    var emailBox = SignInControl.FindName("EmailTextBox") as TextBox;
                    var email = emailBox?.Text;
                    if (emailBox is not null) emailBox.Text = "";
                    try { await SaveVisualSnapshotAsync(Path.Combine(outputDir, "id-maker-sign-in.png")); }
                    finally { if (emailBox is not null) emailBox.Text = email ?? ""; }
                }
                // Same module route and card renderer as the real workspace; fixture data only.
                _authService.EnterOfflinePreview();
                await Task.Delay(500);
                var priorTab = ActiveTab;
                if (!_idMakerStandalone)
                {
                    if (!NavView.MenuItems.OfType<NavigationViewItem>().Any(item => Equals(item.Tag, IdMakerAction) && !item.SelectsOnInvoked))
                        throw new InvalidOperationException("ID Maker is missing as an Administration window action.");
                    NavigateToTag(IdMakerAction);
                }
                await Task.Delay(500);
                if ((_idMakerStandalone ? _idMakerFrame?.Content : _idMakerWindow?.Content) is not IdMakerPage maker)
                    throw new InvalidOperationException("The ID Maker did not open from the workspace.");
                if (_idMakerStandalone && (TitleBarSearchBox.Visibility != Visibility.Collapsed ||
                    TitleBarRightControls.Visibility != Visibility.Collapsed || AppTitleBar.IsPaneToggleButtonVisible ||
                    NavView.Visibility != Visibility.Collapsed))
                    throw new InvalidOperationException("Standalone must keep general workspace actions hidden after authentication.");
                await File.WriteAllBytesAsync(Path.Combine(outputDir, "student-id-sample.pdf"), await maker.ExportSampleForPreviewAsync());
                await maker.VerifyPrintRasterForPreviewAsync();
                await maker.VerifyTemplateLibraryForPreviewAsync(outputDir);
                if (_idMakerStandalone)
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "id-maker.png"));
                else
                {
                    if (!ReferenceEquals(priorTab, ActiveTab))
                        throw new InvalidOperationException("Opening ID Maker changed the main workspace tab.");
                    var opened = _idMakerWindow;
                    NavigateToTag(IdMakerAction);
                    if (!ReferenceEquals(opened, _idMakerWindow))
                        throw new InvalidOperationException("Opening ID Maker twice created a duplicate window.");
                    await SaveElementSnapshotAsync(maker, Path.Combine(outputDir, "id-maker.png"));
                }
                foreach (var kind in new[] { "photo", "signature" })
                {
                    var restore = maker.SelectLayerForSnapshot(kind);
                    try
                    {
                        await Task.Delay(120);
                        var inspectorShot = Path.Combine(outputDir, $"id-maker-{kind}.png");
                        if (_idMakerStandalone) await SaveVisualSnapshotAsync(inspectorShot);
                        else await SaveElementSnapshotAsync(maker, inspectorShot);
                    }
                    finally { restore(); }
                }
                await File.WriteAllBytesAsync(Path.Combine(outputDir, "student-id-landscape.pdf"), await maker.ExportSampleForPreviewAsync(portrait: false));
                await maker.VerifyPrintRasterForPreviewAsync();
                return;
            }

            if (string.Equals(Environment.GetEnvironmentVariable("KOAKADEMY_CAPTURE_TARGET"), "classes-redesign", StringComparison.OrdinalIgnoreCase))
            {
                _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
                _authService.EnterOfflinePreview();
                await Task.Delay(500);

                // 1. Clean Redesigned Classes List (Dark)
                NavigateToTag("academics");
                await Task.Delay(650);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "01_classes_list_dark.png"));

                // 2. Docked Fluent 2 Quick Edit Inspector Open beside Classes List (Dark)
                if (ActiveFrame?.Content is AcademicsPage academicsPage)
                {
                    academicsPage.OpenClassQuickEditByIdForPreview(201, "details");
                    await Task.Delay(450);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "02_classes_quick_edit_dark.png"));

                    // 2b. SHS Class Quick Edit (Track -> Strand -> Subject) (Dark)
                    academicsPage.OpenClassQuickEditByIdForPreview(206, "details");
                    await Task.Delay(400);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "02b_classes_quick_edit_shs_dark.png"));

                    // 3. Light theme check on Redesigned Classes + College Quick Edit Inspector
                    academicsPage.OpenClassQuickEditByIdForPreview(201, "details");
                    _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
                    await Task.Delay(450);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "03_classes_quick_edit_light.png"));
                    _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
                    await Task.Delay(300);
                }

                // 4. Polished Class Detail Dossier Header (Dark — no Enroll Student, primary Edit Class)
                ActiveFrame?.Navigate(typeof(ClassDetailPage), new ClassDetailNavArgs("201", "CS 301", "BSCS-3A", "roster"));
                await Task.Delay(650);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "04_class_dossier_clean_dark.png"));

                // 5. Class Detail Dossier with Slide-In Edit Class Details Drawer Open (Dark)
                if (ActiveFrame?.Content is ClassDetailPage classDetailPage)
                {
                    classDetailPage.OpenEditDrawerForPreview();
                    await Task.Delay(400);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05_class_dossier_edit_drawer_dark.png"));

                    // 6. Schedule tab with expanded Schedule & Class Audit History (Dark & Light)
                    classDetailPage.ShowExpandedScheduleAuditForPreview();
                    await Task.Delay(400);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06_class_dossier_schedule_audit_dark.png"));

                    _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
                    await Task.Delay(400);
                    classDetailPage.ShowExpandedScheduleAuditForPreview();
                    await Task.Delay(250);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "07_class_dossier_schedule_audit_light.png"));
                    _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
                    await Task.Delay(200);
                }

                return;
            }

            if (string.Equals(Environment.GetEnvironmentVariable("KOAKADEMY_CAPTURE_TARGET"), "class-room-timetable", StringComparison.OrdinalIgnoreCase))
            {
                _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
                _authService.EnterOfflinePreview();
                await Task.Delay(500);

                // 1. Single-room class (CS 301 BSCS-3B in Lab 102 — no extra room tabs, muted sibling room schedules)
                ActiveFrame?.Navigate(typeof(ClassDetailPage), new ClassDetailNavArgs("202", "CS 301", "BSCS-3B", "schedule"));
                await Task.Delay(650);
                if (ActiveFrame?.Content is ClassDetailPage singlePage)
                {
                    singlePage.ScrollToTimetableForPreview();
                    await Task.Delay(300);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "01_single_room_dark.png"));
                }

                // 2. Multi-room class (CS 301 BSCS-3A across Lab 204 + Room 305 + All Class Slots)
                ActiveFrame?.Navigate(typeof(ClassDetailPage), new ClassDetailNavArgs("201", "CS 301", "BSCS-3A", "schedule"));
                await Task.Delay(650);
                if (ActiveFrame?.Content is ClassDetailPage multiPage)
                {
                    multiPage.ScrollToTimetableForPreview();
                    await Task.Delay(300);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "02_multi_room_tab1_lab204_dark.png"));

                    // Switch to Room 305 tab (index 1)
                    multiPage.SelectRoomTabByIndexForPreview(1);
                    await Task.Delay(300);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "03_multi_room_tab2_room305_dark.png"));

                    // Open quick-actions flyout on a grayed-out sibling room schedule in Room 305
                    if (multiPage.OpenFirstMutedBlockQuickActionsForPreview())
                    {
                        await Task.Delay(450);
                        var openPresenter = VisualTreeHelper.GetOpenPopupsForXamlRoot(RootLayout.XamlRoot)
                            .Select(p => p.Child)
                            .OfType<FlyoutPresenter>()
                            .FirstOrDefault();
                        var targetEl = openPresenter?.Content as UIElement ?? openPresenter;
                        if (targetEl is not null)
                        {
                            await SaveElementSnapshotAsync(targetEl, Path.Combine(outputDir, "04_muted_block_quickactions_flyout_dark.png"));
                        }
                        foreach (var p in VisualTreeHelper.GetOpenPopupsForXamlRoot(RootLayout.XamlRoot))
                        {
                            p.IsOpen = false;
                        }
                        await Task.Delay(200);
                    }

                    // Light theme check on Room 305 multi-room tab
                    _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
                    await Task.Delay(350);
                    multiPage.SelectRoomTabByIndexForPreview(1);
                    await Task.Delay(300);
                    await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05_multi_room_tab2_room305_light.png"));
                }

                return;
            }

            // 1. Capture Sign-In (Dark & Light)
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            SignInControl.Visibility = Visibility.Visible;
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "01_signin_dark.png"));

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "02_signin_light.png"));

            // 2. Enter Preview Workspace — Executive Overview (Light & Dark)
            _authService.EnterOfflinePreview();
            await Task.Delay(650);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "03_overview_light.png"));

            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(450);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "04_overview_dark.png"));

            // 3. Enrollments Suite (Dark Table, Light Table, TitleBar Quick Search, Kanban Board, Detail Dark/Light, Create, Batch, Waitlists, Period)
            NavigateToTag("enrollments");
            await Task.Delay(550);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05_enrollments_dark.png"));

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05i_enrollments_light.png"));
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(300);

            // Capture Non-Blocking TitleBar Quick Search Dropdown
            await OpenQuickSearchForPreviewAsync("Alicia");
            await Task.Delay(450);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05_quicksearch_dark.png"));
            CloseQuickSearch(clearText: true);
            await Task.Delay(200);

            if (ActiveFrame?.Content is EnrollmentsPage enrollmentsPage)
            {
                await enrollmentsPage.SwitchToBoardForPreviewAsync();
                await Task.Delay(350);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05c_enrollments_board_dark.png"));
            }

            ActiveFrame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs("1", ["1", "2", "3", "4", "5", "6"]));
            await Task.Delay(650);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05b_enrollment_detail_dark.png"));

            // Capture native DocumentPreviewDialog rendering real PDF via Windows.Data.Pdf + verify SaveToDownloads
            try
            {
                var docSvc = App.Services.GetRequiredService<Services.Documents.DesktopDocumentService>();
                var enrollment = await _enrollmentService.GetDetailAsync("1");
                if (enrollment.Data is { } detail)
                {
                    var sampleDoc = await docSvc.RenderAssessmentAsync(detail);
                    var savedPath = await Services.Documents.DesktopDocumentService.SaveToDownloadsAsync(sampleDoc.Bytes, sampleDoc.FileName);
                    var fi = new FileInfo(savedPath);
                    await File.WriteAllTextAsync(Path.Combine(outputDir, "download_verify.txt"), $"VERIFIED_DOWNLOAD|{savedPath}|{fi.Length}");
                    try { File.Delete(savedPath); } catch { }

                    var previewDlg = new Views.Common.DocumentPreviewDialog(sampleDoc) { XamlRoot = RootLayout.XamlRoot };
                    var showTask = previewDlg.ShowAsync().AsTask();
                    await Task.Delay(1100);
                    await SaveElementSnapshotAsync(previewDlg, Path.Combine(outputDir, "05m_document_preview_dark.png"));
                    previewDlg.Hide();
                    try { await showTask; } catch { }
                }
            }
            catch
            {
            }

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05h_enrollment_detail_light.png"));
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(300);

            if (ActiveFrame?.Content is EnrollmentDetailPage enrDetailPage)
            {
                enrDetailPage.SwitchToBillingTabForPreview();
                await Task.Delay(350);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05b2_enrollment_detail_billing_dark.png"));
            }

            NavigateToTag("enrollments.create");
            await Task.Delay(750);

            if (ActiveFrame?.Content is EnrollmentCreatePage createPage)
            {
                await createPage.NavigateToStepForPreviewAsync(1);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05d_enrollment_create_dark.png"));

                _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
                await Task.Delay(350);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05j0_enrollment_create_step1_light.png"));
                _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
                await Task.Delay(300);

                await createPage.NavigateToStepForPreviewAsync(2);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05d2_enrollment_create_step2_dark.png"));

                _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
                await Task.Delay(350);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05j2_enrollment_create_step2_light.png"));
                _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
                await Task.Delay(300);

                await createPage.NavigateToStepForPreviewAsync(3);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05d3_enrollment_create_step3_dark.png"));

                await createPage.NavigateToStepForPreviewAsync(4);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05d4_enrollment_create_step4_dark.png"));
            }

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05j_enrollment_create_light.png"));
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(300);

            ActiveFrame?.Navigate(typeof(EnrollmentEditPage), new EnrollmentEditNavArgs("1", ["1", "2", "3", "4", "5", "6"]));
            await Task.Delay(750);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05k_enrollment_edit_dark.png"));

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05k2_enrollment_edit_light.png"));
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(300);

            try
            {
                var sampleDraft = new Views.Enrollments.EnrollmentSubjectDraft
                {
                    SubjectId = 1,
                    Code = "PATHFIT 2",
                    Title = "Physical Activities Toward Health and Fitness: Exercise Based Fitness Activities",
                    DefaultLectureUnits = 2,
                    DefaultLaboratoryUnits = 0,
                    EnrolledLectureUnits = 2,
                    EnrolledLaboratoryUnits = 0,
                    LecPerUnit = 550,
                    LabPerUnit = 1200,
                };
                var unitDlg = new Views.Enrollments.Controls.SubjectUnitEditorDialog(sampleDraft, null, true) { XamlRoot = RootLayout.XamlRoot };
                var unitTask = unitDlg.ShowAsync().AsTask();
                await Task.Delay(900);
                await SaveElementSnapshotAsync(unitDlg, Path.Combine(outputDir, "05n_unit_editor_dialog_dark.png"));
                unitDlg.Hide();
                try { await unitTask; } catch { }
            }
            catch
            {
            }

            NavigateToTag("enrollments.batch");
            await Task.Delay(650);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05e_enrollment_batch_dark.png"));

            NavigateToTag("enrollments.waitlists");
            await Task.Delay(650);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05f_enrollment_waitlists_dark.png"));

            NavigateToTag("enrollments.period");
            await Task.Delay(650);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "05g_enrollment_period_dark.png"));

            // 4. Students, Finance, Academics, Administration, Settings
            NavigateToTag("students");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06_students_dark.png"));

            if (ActiveFrame?.Content is StudentsPage studentsPage)
            {
                await studentsPage.OpenFirstStudentForPreviewAsync();
                await Task.Delay(350);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06b_students_drawer_dark.png"));
            }

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06c_students_light.png"));
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(300);

            ActiveFrame?.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs("1", ["1", "2", "3", "4", "5", "6"]));
            await Task.Delay(650);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06d_student_detail_dark.png"));

            if (ActiveFrame?.Content is StudentDetailPage detailPage)
            {
                detailPage.ScrollToScheduleForPreview();
                await Task.Delay(250);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06d2_student_detail_schedule_dark.png"));
            }

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06e_student_detail_light.png"));
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(300);

            NavigateToTag("students.create");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06f_student_form_dark.png"));

            _themeService.ApplyTheme(AppThemePreference.Light, persist: false);
            await Task.Delay(300);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06f2_student_form_light.png"));
            _themeService.ApplyTheme(AppThemePreference.Dark, persist: false);
            await Task.Delay(250);

            NavigateToTag("students.batch");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06g_student_batch_dark.png"));

            NavigateToTag("students.documents");
            await Task.Delay(550);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06h_student_docs_hub_dark.png"));

            if (ActiveFrame?.Content is StudentDocumentsHubPage docsHubPage)
            {
                docsHubPage.SwitchToSplitModeForPreview();
                await Task.Delay(350);
                await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06h2_student_docs_split_dark.png"));
            }

            ActiveFrame?.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs("1"));
            await Task.Delay(550);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06i_student_docs_studio_dark.png"));

            NavigateToTag("students.duplicates");
            await Task.Delay(550);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "06j_student_duplicates_dark.png"));

            NavigateToTag("finance");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "07_finance_dark.png"));

            NavigateToTag("academics");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "08_academics_dark.png"));

            NavigateToTag("administration");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "09_administration_dark.png"));

            NavigateToTag("settings");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "10_settings_dark.png"));

            // Visually prove live WinUI 3 Fluent accent switching in-place (Amber -> Indigo -> Amber)
            _themeService.ApplyAccentColor("Indigo", null, matchInstitution: false, persist: false);
            await Task.Delay(350);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "10b_settings_indigo_dark.png"));
            _themeService.ApplyAccentColor("Amber", null, matchInstitution: false, persist: false);
            await Task.Delay(250);

            NavigateToTag("profile");
            await Task.Delay(500);
            await SaveVisualSnapshotAsync(Path.Combine(outputDir, "11_profile_dark.png"));
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(outputDir, "capture-error.txt"), ex.ToString());
            Environment.ExitCode = 1;
        }
        finally
        {
            Application.Current.Exit();
        }
    }

    private async Task OpenQuickSearchForPreviewAsync(string query)
    {
        TitleBarSearchBox.Text = query;
        OpenQuickSearch();
        await ExecuteQuickSearchAsync(query, immediate: true);
    }

    private async Task SaveVisualSnapshotAsync(string filePath)
    {
        // RenderTargetBitmap does not composite Win32 MicaBackdrop pixels; apply a matching solid canvas only during capture.
        var previousBg = RootLayout.Background;
        RootLayout.Background = ThemeBrushHelper.GetBrush(RootLayout, "KoWindowBgBrush");
        await Task.Delay(60);

        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(RootLayout);
        RootLayout.Background = previousBg;

        var pixelBuffer = await rtb.GetPixelsAsync();
        var bytes = pixelBuffer.ToArray();

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(filePath)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(filePath), CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)rtb.PixelWidth,
            (uint)rtb.PixelHeight,
            96,
            96,
            bytes);
        await encoder.FlushAsync();
    }

    private static async Task SaveElementSnapshotAsync(UIElement element, string filePath)
    {
        var rtb = new RenderTargetBitmap();
        await rtb.RenderAsync(element);
        if (rtb.PixelWidth <= 0 || rtb.PixelHeight <= 0)
        {
            return;
        }
        var pixelBuffer = await rtb.GetPixelsAsync();
        var bytes = pixelBuffer.ToArray();

        var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(filePath)!);
        var file = await folder.CreateFileAsync(Path.GetFileName(filePath), CreationCollisionOption.ReplaceExisting);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)rtb.PixelWidth,
            (uint)rtb.PixelHeight,
            96,
            96,
            bytes);
        await encoder.FlushAsync();
    }
#endif

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(RootLayout, key);

    private void RootLayout_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_themeService.IsRefreshingTheme)
        {
            return;
        }

        _themeService.UpdateTitleBarCaptionColors(sender.ActualTheme);
        UpdateThemeToggleIcon();
        RefreshTabIconColors();
        RefreshGlobalContextChrome();
        RefreshNotificationsBadgeAndList();
        if (_isQuickSearchOpen)
        {
            RenderQuickSearchItems(TitleBarSearchBox.Text.Trim());
        }
    }

    private void ThemeService_AppearanceChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            UpdateThemeToggleIcon();
            RefreshTabIconColors();
        });
    }

    private void BrandingService_BrandingChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyBrandingChrome();
            if (_profileService.Preferences.MatchInstitutionAccentColor)
            {
                _themeService.ApplyAccentColor(
                    _profileService.Preferences.AccentPreset,
                    _profileService.GetActiveProfile().BrandingThemeColor ?? _session.Branding?.ThemeColor,
                    matchInstitution: true,
                    persist: false);
            }
        });
    }

    private void ProfileService_ProfilesChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ApplyWorkspacePreferences();
            RefreshGlobalContextChrome();
        });
    }

    public void ApplyWorkspacePreferences()
    {
        var prefs = _profileService.Preferences;
        NavView.PaneDisplayMode = prefs.SidebarMode switch
        {
            "Expanded" => NavigationViewPaneDisplayMode.Left,
            "Compact" => NavigationViewPaneDisplayMode.LeftCompact,
            _ => NavigationViewPaneDisplayMode.Auto,
        };
    }

    private void PersistOpenTabRoutes()
    {
        if (_idMakerStandalone || _isDebugCaptureMode || !_session.IsAuthenticated || !_profileService.Preferences.RememberOpenTabs)
        {
            return;
        }

        var routes = _tabs
            .Select(t => t.RouteTag)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Take(6)
            .ToList();

        if ((_profileService.Preferences.SavedTabRoutes ?? []).SequenceEqual(routes, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        _ = Task.Run(() => _profileService.UpdatePreferences(p => p with { SavedTabRoutes = routes }));
    }

    private void ApplyBrandingChrome()
    {
        var appName = _brandingService.CurrentAppName;
        var windowTitle = _idMakerStandalone ? $"{appName} ID Maker" : appName;
        Title = windowTitle;
        TitleBarBrandText.Text = windowTitle;
        ToolTipService.SetToolTip(TitleBarBrandText, windowTitle);
        if (!_idMakerStandalone) _trayService.UpdateBranding(appName, _brandingService.CurrentIconIcoPath);

        if (_brandingService.HasCustomIcon && !string.IsNullOrWhiteSpace(_brandingService.CurrentIconPngPath))
        {
            try
            {
                var bitmap = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = new Uri(_brandingService.CurrentIconPngPath),
                };
                TitleBarBrandImage.Source = bitmap;
                TitleBarLogoContainer.Visibility = Visibility.Visible;
                TitleBarFallbackBadge.Visibility = Visibility.Collapsed;
                return;
            }
            catch
            {
                // Fall back to initial badge if image load fails.
            }
        }

        TitleBarBrandImage.Source = null;
        TitleBarLogoContainer.Visibility = Visibility.Collapsed;
        TitleBarFallbackBadge.Visibility = Visibility.Visible;
        TitleBarFallbackGlyph.Text = _brandingService.CurrentBrandInitial;
    }

    private void Session_SessionChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ApplyAuthVisibilityState);
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_idMakerStandalone)
            {
                RefreshIdMakerStandalone();
            }
            else
            {
                RefreshGlobalContextChrome();
                RebuildRoleAdaptiveNavigation(preserveSelection: true);
                _etagCache.Clear();
                if (_session.IsAuthenticated && !_session.IsDemoPreview && _session.ConnectionState == ConnectionState.Connected)
                {
                    _ = _deltaSync.SyncNowAsync();
                }
            }
        });
    }

    private void ApplyAuthVisibilityState()
    {
        var isAuth = _session.IsAuthenticated;
        if (!CanOpenIdMaker) CloseIdMakerWindow();

        if (_idMakerStandalone)
        {
            ApplyIdMakerAuthVisibility();
            return;
        }

        UnauthenticatedHost.Visibility = isAuth ? Visibility.Collapsed : Visibility.Visible;
        SignInControl.Visibility = isAuth ? Visibility.Collapsed : Visibility.Visible;
        NavView.Visibility = isAuth ? Visibility.Visible : Visibility.Collapsed;
        TitleBarRightControls.Visibility = isAuth ? Visibility.Visible : Visibility.Collapsed;
        TitleBarSearchBox.Visibility = isAuth ? Visibility.Visible : Visibility.Collapsed;
        EnterpriseStatusBar.Visibility = isAuth ? Visibility.Visible : Visibility.Collapsed;
        AppTitleBar.IsPaneToggleButtonVisible = isAuth;
        AppTitleBar.IsBackButtonVisible = isAuth && (ActiveFrame?.CanGoBack ?? false);

        if (isAuth)
        {
            UnlockWorkstationInternal();
            ApplyBrandingChrome();
            ApplyWorkspacePreferences();
            RefreshGlobalContextChrome();
            RebuildRoleAdaptiveNavigation(preserveSelection: false);
            ClearAllTabs();

            var prefs = _profileService.Preferences;
            if (!_isDebugCaptureMode
                && string.Equals(prefs.StartupLandingRoute, "restore_tabs", StringComparison.OrdinalIgnoreCase)
                && prefs.SavedTabRoutes is { Count: > 0 } savedRoutes)
            {
                foreach (var route in savedRoutes.Take(6))
                {
                    var (pageType, title, glyph) = ResolveRoute(route);
                    CreateWorkspaceTab(route, pageType, null, title, glyph, select: true);
                }
            }
            else if (!_isDebugCaptureMode && !string.IsNullOrWhiteSpace(prefs.StartupLandingRoute) && prefs.StartupLandingRoute != "restore_tabs")
            {
                NavigateToTag(prefs.StartupLandingRoute);
            }
            else
            {
                NavigateToTag("overview");
            }

            _notificationService.Start();
            _idleLockService.Start();
            StartPresenceHeartbeat();
            if (!_session.IsDemoPreview)
            {
                _ = Task.Run(async () =>
                {
                    await _quickSearchService.PreloadDiskIndexAsync();
                    var deltaChanged = await _deltaSync.SyncNowAsync();
                    if (deltaChanged == 0 && _deltaSync.GetCurrentStats().TotalRecords == 0)
                    {
                        await Task.Delay(800);
                        await _quickSearchService.WarmIndexAsync(force: false);
                    }
                });
            }
        }
        else
        {
            StopPresenceHeartbeat();
            _etagCache.Clear();
            _quickSearchService.ClearForSignOut();
            UnlockWorkstationInternal();
            _idleLockService.Stop();
            _notificationService.Stop();
            CloseQuickSearch(clearText: true);
            ApplyBrandingChrome();
            ShellInfoBar.IsOpen = false;
            OfflineSyncInfoBar.IsOpen = false;
            ClearAllTabs();
            foreach (var secondary in _secondaryWindows.ToList())
            {
                try { secondary.Close(); } catch { }
            }
            _secondaryWindows.Clear();
            SignInControl.RefreshServerState();
        }
    }

    private void SetupIdMakerStandalone()
    {
        // Reuse the real sign-in and workstation-lock surfaces, but no normal workspace navigation.
        RootLayout.AllowDrop = false;
        for (var i = RootLayout.KeyboardAccelerators.Count - 1; i >= 0; i--)
        {
            var shortcut = RootLayout.KeyboardAccelerators[i];
            if (shortcut.Key != VirtualKey.L || shortcut.Modifiers != VirtualKeyModifiers.Control)
                RootLayout.KeyboardAccelerators.RemoveAt(i);
        }
        if (SignInControl.FindName("PreviewWorkspaceButton") is FrameworkElement previewButton)
            previewButton.Visibility = Visibility.Collapsed;
        TitleBarRightControls.Visibility = Visibility.Collapsed;
        TitleBarSearchBox.Visibility = Visibility.Collapsed;
        EnterpriseStatusBar.Visibility = Visibility.Collapsed;
        AppTitleBar.IsPaneToggleButtonVisible = false;
        AppTitleBar.IsBackButtonVisible = false;

        var context = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var signOut = new Button
        {
            Content = SemanticIconHelper.CreateActionContent("Sign out", "\uF3B1", SemanticIconTone.Rose, 12, 12),
        };
        signOut.Click += SidebarSignOutButton_Click;
        var header = new Grid { Padding = new Thickness(24, 10, 24, 6), ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(context);
        Grid.SetColumn(signOut, 1);
        header.Children.Add(signOut);

        var access = new InfoBar
        {
            Margin = new Thickness(24, 8, 24, 0),
            Severity = InfoBarSeverity.Warning,
            Title = "ID Maker unavailable",
            IsClosable = false,
        };
        var top = new StackPanel();
        top.Children.Add(header);
        top.Children.Add(access);

        var frame = new Frame();
        Grid.SetRow(frame, 1);
        var host = new Grid { Visibility = Visibility.Collapsed };
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        host.Children.Add(top);
        host.Children.Add(frame);
        Grid.SetRow(host, 2);
        RootLayout.Children.Insert(RootLayout.Children.IndexOf(NavView) + 1, host);
        _idMakerContext = context;
        _idMakerAccess = access;
        _idMakerFrame = frame;
        _idMakerHost = host;
    }

    private void ApplyIdMakerAuthVisibility()
    {
        var isAuth = _session.IsAuthenticated;
        UnauthenticatedHost.Visibility = isAuth ? Visibility.Collapsed : Visibility.Visible;
        SignInControl.Visibility = isAuth ? Visibility.Collapsed : Visibility.Visible;
        UnlockWorkstationInternal();
        RefreshIdMakerStandalone();

        if (isAuth && !_session.IsDemoPreview)
            _idleLockService.Start();
        else
            _idleLockService.Stop();
        if (!isAuth) SignInControl.RefreshServerState();
    }

    private void RefreshIdMakerStandalone()
    {
        if (_idMakerHost is null || _idMakerContext is null || _idMakerAccess is null || _idMakerFrame is null) return;
        var isAuth = _session.IsAuthenticated;
        _idMakerHost.Visibility = isAuth ? Visibility.Visible : Visibility.Collapsed;
        var allowed = CanOpenIdMaker;
        _idMakerContext.Text = isAuth ? $"{_session.ActiveSchoolDisplay} | {_session.User?.Name}" : "";
        _idMakerAccess.Message = _session.IsDemoPreview
            ? $"Sign in to your {_brandingService.CurrentAppName} server to use standalone ID Maker."
            : $"ID Maker requires a {_brandingService.CurrentAppName} administrator account.";
        _idMakerAccess.IsOpen = isAuth && !allowed;
        if (allowed)
        {
            if (_idMakerFrame.Content is not IdMakerPage)
                _idMakerFrame.Navigate(typeof(IdMakerPage), this);
        }
        else
        {
            _idMakerFrame.Content = null;
            _idMakerFrame.BackStack.Clear();
        }
    }

    private void RefreshGlobalContextChrome()
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        // Staff profile footer
        var user = _session.User;
        SidebarUserAvatar.DisplayName = user?.Name ?? "Admin";
        ApplyAvatarImage(SidebarUserAvatar, user?.AvatarUrl);
        SidebarUserName.Text = user?.Name ?? "Administrator";
        SidebarUserRole.Text = user?.RoleLabel ?? "Administrator";

        RefreshConnectionChrome();
        StatusContextText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";

        var ctx = _session.Context;
        if (ctx is null)
        {
            return;
        }

        var schoolShort = ctx.CurrentSchool?.Code ?? ctx.CurrentSchool?.Name ?? "Campus";
        var semShort = ctx.Semester == 1 ? "1st Sem" : "2nd Sem";
        ContextPillText.Text = $"{schoolShort} · {semShort} {ctx.SchoolYearStart}–{ctx.SchoolYearStart + 1}";

        var isHistorical = ctx.IsHistoricalTerm;
        ContextPillIcon.Glyph = isHistorical ? "\uE81C" : "\uE787";
        ContextPillButton.Background = BrushOf(isHistorical ? "KoWarningSoftBrush" : "ControlFillColorDefaultBrush");
        ContextPillButton.BorderBrush = BrushOf(isHistorical ? "KoWarningBrush" : "ControlStrokeColorDefaultBrush");

        ContextSchoolComboBox.Items.Clear();
        var schoolIndex = 0;
        for (var i = 0; i < ctx.AccessibleSchools.Count; i++)
        {
            ContextSchoolComboBox.Items.Add(ctx.AccessibleSchools[i].DisplayLabel);
            if (ctx.AccessibleSchools[i].Id == ctx.CurrentSchoolId)
            {
                schoolIndex = i;
            }
        }
        ContextSchoolComboBox.Visibility = ctx.AccessibleSchools.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (ctx.AccessibleSchools.Count > 0)
        {
            ContextSchoolComboBox.SelectedIndex = schoolIndex;
        }

        TermYearComboBox.Items.Clear();
        var yearIndex = 0;
        for (var i = 0; i < ctx.AvailableSchoolYears.Count; i++)
        {
            TermYearComboBox.Items.Add(ctx.AvailableSchoolYears[i].Label);
            if (ctx.AvailableSchoolYears[i].StartYear == ctx.SchoolYearStart)
            {
                yearIndex = i;
            }
        }
        if (ctx.AvailableSchoolYears.Count > 0)
        {
            TermYearComboBox.SelectedIndex = yearIndex;
        }

        TermSemesterComboBox.Items.Clear();
        var semIndex = 0;
        for (var i = 0; i < ctx.AvailableSemesters.Count; i++)
        {
            TermSemesterComboBox.Items.Add(ctx.AvailableSemesters[i].Label);
            if (ctx.AvailableSemesters[i].Value == ctx.Semester)
            {
                semIndex = i;
            }
        }
        if (ctx.AvailableSemesters.Count > 0)
        {
            TermSemesterComboBox.SelectedIndex = semIndex;
        }

        ResetActiveTermButton.Visibility = isHistorical ? Visibility.Visible : Visibility.Collapsed;

        if (isHistorical)
        {
            ShellInfoBar.Severity = InfoBarSeverity.Warning;
            ShellInfoBar.Message = $"Viewing past term ({semShort} {ctx.SchoolYearString}). Switch back to the current term before making live changes.";
            ShellInfoBar.IsOpen = true;
        }
        else
        {
            ShellInfoBar.IsOpen = false;
        }
    }

    private void Session_ConnectionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppSessionContext.ConnectionState) or nameof(AppSessionContext.LastSyncedAt)
            or nameof(AppSessionContext.StatusMessage))
            DispatcherQueue.TryEnqueue(RefreshConnectionChrome);
    }

    private void OfflineSync_Changed(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(RefreshConnectionChrome);

    private void RefreshConnectionChrome()
    {
        if (!_session.IsAuthenticated) return;
        var (dotBrushKey, connectionLabel) = _session.ConnectionState switch
        {
            ConnectionState.Connected => ("KoSuccessBrush", $"Connected · {_session.ActiveServer?.Name ?? "Live"}"),
            ConnectionState.Syncing or ConnectionState.Connecting => ("KoInfoBrush", $"Syncing · {_session.ActiveServer?.Name ?? "Live"}"),
            ConnectionState.DemoPreview => ("KoWarningBrush", "Offline Preview"),
            ConnectionState.Offline => ("KoWarningBrush", "Offline · Saved Session"),
            _ => ("TextFillColorSecondaryBrush", "Disconnected"),
        };
        StatusConnectionDot.Fill = BrushOf(dotBrushKey);
        StatusConnectionText.Text = connectionLabel;
        var timeFormat = _profileService.Preferences.Use24HourClock ? "HH:mm" : "h:mm tt";
        StatusSyncText.Text = _session.LastSyncedAt is { } synced ? $"Synced {synced.LocalDateTime.ToString(timeFormat)}" : string.Empty;

        try
        {
            var edits = _offlineSync.GetEdits();
            var review = edits.Count(edit => edit.ReviewMessage is not null);
            var pending = edits.Count - review;
            var offline = _session.ConnectionState == ConnectionState.Offline;
            var summary = pending > 0 ? $"{pending} pending" : string.Empty;
            if (review > 0) summary = pending > 0 ? $"{summary} · {review} to review" : $"{review} to review";
            if (summary.Length > 0) StatusSyncText.Text = summary;

            OfflineSyncInfoBar.Severity = review > 0 || offline ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            OfflineSyncInfoBar.Title = offline ? $"{_brandingService.CurrentAppName} is offline" : "Offline student edits";
            OfflineSyncInfoBar.Message = edits.Count > 0 ? summary : _session.StatusMessage;
            OfflineSyncInfoBar.IsOpen = offline || edits.Count > 0;
        }
        catch (Exception ex) when (OfflineStudentSyncService.IsStorageError(ex))
        {
            OfflineSyncInfoBar.Title = "Pending student edits";
            OfflineSyncInfoBar.Message = "Windows could not read the local sync queue.";
            OfflineSyncInfoBar.Severity = InfoBarSeverity.Warning;
            OfflineSyncInfoBar.IsOpen = true;
        }
    }

    private void PendingStudentEdits_Click(object sender, RoutedEventArgs e) =>
        OpenPageInTab("settings", typeof(SettingsPage), "notifications", forceNewTab: true);

    private void RebuildRoleAdaptiveNavigation(bool preserveSelection)
    {
        var previousTag = preserveSelection && NavView.SelectedItem is NavigationViewItem selected
            ? selected.Tag?.ToString()
            : null;

        _suppressNavSelection = true;
        NavView.MenuItems.Clear();

        var pendingEnrollments = _session.SidebarCounts?.Enrollments;
        var canAcademics = _session.CanAccessDomain("academics");
        var canFinance = _session.CanAccessDomain("finance");
        var canCampus = _session.CanAccessDomain("campus");
        var canSystem = _session.CanAccessDomain("system");

        // Primary Home (no redundant section header — industry standard Fluent 2 layout)
        NavView.MenuItems.Add(CreateNavItem(
            "Dashboard",
            "overview",
            "\uE80F",
            tooltip: "Daily overview, pending approvals, and campus metrics"));

        // Student Services (Enrollments + Students grouped together; collapsed by default for a clean sidebar)
        if (canAcademics)
        {
            NavView.MenuItems.Add(new NavigationViewItemSeparator());
            NavView.MenuItems.Add(CreateNavHeader("Student Services"));

            var enrollmentsItem = CreateNavItem(
                "Enrollments",
                "enrollments",
                "\uE7BE",
                pendingEnrollments,
                tooltip: "Review, verify, and manage student enrollments");
            enrollmentsItem.IsExpanded = false;
            enrollmentsItem.MenuItems.Add(CreateNavItem("New Enrollment", "enrollments.create", "\uE710", tooltip: "Enroll a student into subjects for the current term"));
            enrollmentsItem.MenuItems.Add(CreateNavItem("Bulk Enrollment", "enrollments.batch", "\uE8FD", tooltip: "Enroll an entire block or student cohort at once"));
            enrollmentsItem.MenuItems.Add(CreateNavItem("Waitlists", "enrollments.waitlists", "\uE916", tooltip: "Manage section capacity and student waitlists"));
            enrollmentsItem.MenuItems.Add(CreateNavItem("Enrollment Period", "enrollments.period", "\uE787", tooltip: "Configure registration dates, deadlines, and rules"));
            NavView.MenuItems.Add(enrollmentsItem);

            var studentsItem = CreateNavItem(
                "Students",
                "students",
                "\uE716",
                tooltip: "Browse, search, and manage student records");
            studentsItem.IsExpanded = false;
            studentsItem.MenuItems.Add(CreateNavItem("Add Student", "students.create", "\uE8FA", tooltip: "Register a new student record"));
            studentsItem.MenuItems.Add(CreateNavItem("Import Students", "students.batch", "\uE898", tooltip: "Bulk import student records from CSV or Excel"));
            studentsItem.MenuItems.Add(CreateNavItem("Documents", "students.documents", "\uE8A5", tooltip: "Review and verify submitted student documents"));
            studentsItem.MenuItems.Add(CreateNavItem("Duplicate Records", "students.duplicates", "\uEA3C", tooltip: "Detect and merge duplicate student profiles"));
           NavView.MenuItems.Add(studentsItem);
        }

        // Finance & Academics
        var showAcademics = canAcademics || canCampus;
        var showReports = canFinance || showAcademics || canSystem;
        if (canFinance || showAcademics || showReports)
        {
            NavView.MenuItems.Add(new NavigationViewItemSeparator());
            var sectionTitle = (canFinance, showAcademics) switch
            {
                (true, true) => "Finance & Academics",
                (true, false) => "Finance",
                (false, true) => "Academics",
                _ => "Reporting",
            };
            NavView.MenuItems.Add(CreateNavHeader(sectionTitle));

            if (canFinance)
            {
                NavView.MenuItems.Add(CreateNavItem(
                    "Finance & Billing",
                    "finance",
                    "\uE8C7",
                    tooltip: "Cashier Desk, tuition payments, and student fee ledgers"));
            }

            if (showAcademics)
            {
                NavView.MenuItems.Add(CreateNavItem(
                    "Classes & Faculty",
                    "academics",
                    "\uE82D",
                    tooltip: "Manage classes, schedules, rooms, and teaching faculty"));
            }

            if (showReports)
            {
                NavView.MenuItems.Add(CreateNavItem(
                    "Reports & Exports",
                    "reports",
                    "\uE9F9",
                    tooltip: "Regulatory CHED exports, financial audit packs, academic census, and multi-campus reports"));
            }
        }

        // Administration
        if (canSystem)
        {
            NavView.MenuItems.Add(new NavigationViewItemSeparator());
            NavView.MenuItems.Add(CreateNavHeader("Administration"));
            NavView.MenuItems.Add(CreateNavItem(
                "Users & Access",
                "administration",
                "\uEA18",
                tooltip: "Manage staff accounts, roles, security, and active sessions"));
            if (CanOpenIdMaker)
            {
                var idMaker = CreateNavItem("ID Maker", IdMakerAction, "\uE779", tooltip: "Open the ID Maker in a separate window");
                idMaker.SelectsOnInvoked = false;
                NavView.MenuItems.Add(idMaker);
            }
        }

        if (!string.IsNullOrWhiteSpace(previousTag))
        {
            SelectNavItemByTag(previousTag);
        }

        _suppressNavSelection = false;
    }

    private static NavigationViewItemHeader CreateNavHeader(string text)
    {
        return new NavigationViewItemHeader
        {
            Content = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.65,
        };
    }

    private static NavigationViewItem CreateNavItem(
        string label,
        string tag,
        string glyph,
        int? badgeCount = null,
        string? tooltip = null)
    {
        var item = new NavigationViewItem
        {
            Content = label,
            Tag = tag,
            Icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 15,
            },
        };

        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            ToolTipService.SetToolTip(item, tooltip);
        }

        if (badgeCount is > 0)
        {
            item.InfoBadge = new InfoBadge { Value = badgeCount.Value };
        }

        return item;
    }

    private static (Type PageType, string Title, string Glyph) ResolveRoute(string tag) => tag.ToLowerInvariant() switch
    {
        "overview" => (typeof(AdminOverviewPage), "Dashboard", "\uE80F"),
        "enrollments" => (typeof(EnrollmentsPage), "Enrollments", "\uE7BE"),
        "enrollments.create" => (typeof(EnrollmentCreatePage), "New Enrollment", "\uE710"),
        "enrollments.batch" => (typeof(EnrollmentBatchPage), "Bulk Enrollment", "\uE8FD"),
        "enrollments.waitlists" => (typeof(EnrollmentWaitlistsPage), "Waitlists", "\uE916"),
        "enrollments.period" => (typeof(EnrollmentPeriodPage), "Enrollment Period", "\uE787"),
        "students" => (typeof(StudentsPage), "Students", "\uE716"),
        "students.create" => (typeof(StudentFormPage), "Add Student", "\uE8FA"),
        "students.batch" => (typeof(StudentBatchIntakePage), "Import Students", "\uE898"),
        "students.documents" => (typeof(StudentDocumentsHubPage), "Documents", "\uE8A5"),
        "students.duplicates" => (typeof(StudentDuplicatesPage), "Duplicate Records", "\uEA3C"),
       "finance" => (typeof(FinancePage), "Finance & Billing", "\uE8C7"),
        "academics" => (typeof(AcademicsPage), "Classes & Faculty", "\uE82D"),
        "reports" => (typeof(ReportsPage), "Reports & Exports", "\uE9F9"),
        "administration" => (typeof(AdministrationPage), "Users & Access", "\uEA18"),
        "profile" => (typeof(ProfilePage), "My Profile", "\uE77B"),
        "settings" => (typeof(SettingsPage), "Settings", "\uE713"),
        _ => (typeof(AdminOverviewPage), "Dashboard", "\uE80F"),
    };

    private static (string Tag, string Title, string Glyph) ResolvePageMetadata(Type pageType) => pageType switch
    {
        var t when t == typeof(AdminOverviewPage) => ("overview", "Dashboard", "\uE80F"),
        var t when t == typeof(EnrollmentsPage) => ("enrollments", "Enrollments", "\uE7BE"),
        var t when t == typeof(EnrollmentDetailPage) => ("enrollments", "Enrollment Detail", "\uE7BE"),
        var t when t == typeof(EnrollmentEditPage) => ("enrollments", "Edit Enrollment", "\uE70F"),
        var t when t == typeof(EnrollmentCreatePage) => ("enrollments.create", "New Enrollment", "\uE710"),
        var t when t == typeof(EnrollmentBatchPage) => ("enrollments.batch", "Bulk Enrollment", "\uE8FD"),
        var t when t == typeof(EnrollmentWaitlistsPage) => ("enrollments.waitlists", "Waitlists", "\uE916"),
        var t when t == typeof(EnrollmentPeriodPage) => ("enrollments.period", "Enrollment Period", "\uE787"),
        var t when t == typeof(StudentsPage) => ("students", "Students", "\uE716"),
        var t when t == typeof(StudentDetailPage) => ("students", "Student Profile", "\uE77B"),
        var t when t == typeof(StudentFormPage) => ("students.create", "Add Student", "\uE8FA"),
        var t when t == typeof(StudentBatchIntakePage) => ("students.batch", "Import Students", "\uE898"),
        var t when t == typeof(StudentDocumentsHubPage) => ("students.documents", "Documents", "\uE8A5"),
        var t when t == typeof(StudentDocumentsPage) => ("students.documents", "Student Documents", "\uE8A5"),
        var t when t == typeof(StudentDuplicatesPage) => ("students.duplicates", "Duplicate Records", "\uEA3C"),
       var t when t == typeof(FinancePage) => ("finance", "Finance & Billing", "\uE8C7"),
        var t when t == typeof(AcademicsPage) => ("academics", "Classes & Faculty", "\uE82D"),
        var t when t == typeof(ClassDetailPage) => ("academics", "Class Dossier", "\uE82D"),
        var t when t == typeof(ReportsPage) => ("reports", "Reports & Exports", "\uE9F9"),
        var t when t == typeof(AdministrationPage) => ("administration", "Users & Access", "\uEA18"),
        var t when t == typeof(ProfilePage) => ("profile", "My Profile", "\uE77B"),
        var t when t == typeof(SettingsPage) => ("settings", "Settings", "\uE713"),
        _ => ("overview", "Dashboard", "\uE80F"),
    };

    private void ClearAllTabs()
    {
        foreach (var tab in _tabs)
        {
            tab.Frame.Navigated -= TabFrame_Navigated;
            tab.Frame.BackStack.Clear();
            tab.Frame.Content = null;
        }

        _tabs.Clear();
        WorkspaceTabView.TabItems.Clear();
    }

    private WorkspaceTabState CreateWorkspaceTab(
        string tag,
        Type pageType,
        object? parameter = null,
        string? customTitle = null,
        string? customGlyph = null,
        bool select = true)
    {
        var (_, defaultTitle, defaultGlyph) = ResolveRoute(tag);
        var title = string.IsNullOrWhiteSpace(customTitle) ? defaultTitle : customTitle;
        var glyph = string.IsNullOrWhiteSpace(customGlyph) ? defaultGlyph : customGlyph;

        var frame = new Frame();
        var tabItem = new TabViewItem
        {
            Header = title,
            IconSource = SemanticIconHelper.CreateIconSource(glyph, SemanticIconHelper.GetNavTone(tag), RootLayout, 14),
            Content = frame,
            IsClosable = true,
        };

        var state = new WorkspaceTabState
        {
            TabItem = tabItem,
            Frame = frame,
            RouteTag = tag,
            Title = title,
            Glyph = glyph,
            PageType = pageType,
            Parameter = parameter,
            PendingCustomTitle = string.IsNullOrWhiteSpace(customTitle) ? null : customTitle,
            PendingCustomGlyph = string.IsNullOrWhiteSpace(customGlyph) ? null : customGlyph,
        };

        tabItem.Tag = state;
        tabItem.ContextFlyout = BuildTabContextFlyout(state);
        frame.Tag = state;
        frame.Navigated += TabFrame_Navigated;

        _tabs.Add(state);
        WorkspaceTabView.TabItems.Add(tabItem);

        if (select)
        {
            WorkspaceTabView.SelectedItem = tabItem;
        }

        frame.Navigate(pageType, parameter, EnterpriseVisualHelper.CreateNavigationTransition());
        UpdateTabClosableStates();
        SyncChromeForActiveTab();
        PersistOpenTabRoutes();
        return state;
    }

    private MenuFlyout BuildTabContextFlyout(WorkspaceTabState state)
    {
        var flyout = new MenuFlyout();

        var pinItem = SemanticIconHelper.CreateMenuItem(
            state.IsPinned ? "Unpin Tab" : "Pin Tab",
            "\uE718",
            SemanticIconTone.Amber);
        pinItem.Click += (_, _) =>
        {
            state.IsPinned = !state.IsPinned;
            UpdateTabVisuals(state);
            UpdateTabClosableStates();
            state.TabItem.ContextFlyout = BuildTabContextFlyout(state);
        };

        var duplicateItem = SemanticIconHelper.CreateMenuItem(
            "Duplicate Tab",
            "\uE8C8",
            SemanticIconTone.Orange);
        duplicateItem.Click += (_, _) =>
        {
            CreateWorkspaceTab(
                state.RouteTag,
                state.PageType ?? typeof(AdminOverviewPage),
                state.Parameter,
                state.Title,
                state.Glyph,
                select: true);
        };

        var tearOutItem = SemanticIconHelper.CreateMenuItem(
            "Open in New Window (Second Monitor)",
            "\uE8A7",
            SemanticIconTone.Blue);
        tearOutItem.Click += (_, _) => TearOutTab(state);

        var closeItem = SemanticIconHelper.CreateMenuItem(
            "Close Tab",
            "\uE711",
            SemanticIconTone.Rose);
        closeItem.IsEnabled = !state.IsPinned && _tabs.Count > 1;
        closeItem.Click += (_, _) => CloseTab(state);

        var closeOthersItem = SemanticIconHelper.CreateMenuItem(
            "Close Other Tabs",
            "\uE8BB",
            SemanticIconTone.Rose);
        closeOthersItem.Click += (_, _) =>
        {
            var others = _tabs.Where(t => t != state && !t.IsPinned).ToList();
            foreach (var other in others)
            {
                CloseTab(other);
            }
        };

        flyout.Items.Add(pinItem);
        flyout.Items.Add(duplicateItem);
        flyout.Items.Add(tearOutItem);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(closeItem);
        flyout.Items.Add(closeOthersItem);
        return flyout;
    }

    private void UpdateTabVisuals(WorkspaceTabState state)
    {
        state.TabItem.Header = state.IsPinned ? $"\uD83D\uDCCC {state.Title}" : state.Title;
        state.TabItem.IconSource = SemanticIconHelper.CreateIconSource(
            state.Glyph,
            SemanticIconHelper.GetNavTone(state.RouteTag),
            RootLayout,
            14);
    }

    private void RefreshTabIconColors()
    {
        foreach (var tab in _tabs)
        {
            tab.TabItem.IconSource = SemanticIconHelper.CreateIconSource(
                tab.Glyph,
                SemanticIconHelper.GetNavTone(tab.RouteTag),
                RootLayout,
                14);
        }
    }

    private void UpdateTabClosableStates()
    {
        var canCloseUnpinned = _tabs.Count > 1;
        foreach (var tab in _tabs)
        {
            tab.TabItem.IsClosable = !tab.IsPinned && canCloseUnpinned;
        }
    }

    private void CloseTab(WorkspaceTabState state)
    {
        if (state.IsPinned || _tabs.Count <= 1)
        {
            return;
        }

        var idx = _tabs.IndexOf(state);
        state.Frame.Navigated -= TabFrame_Navigated;
        state.Frame.BackStack.Clear();
        state.Frame.Content = null;
        _tabs.Remove(state);
        WorkspaceTabView.TabItems.Remove(state.TabItem);

        if (WorkspaceTabView.SelectedItem is null && _tabs.Count > 0)
        {
            var nextIdx = Math.Clamp(idx - 1, 0, _tabs.Count - 1);
            WorkspaceTabView.SelectedItem = _tabs[nextIdx].TabItem;
        }

        UpdateTabClosableStates();
        SyncChromeForActiveTab();
        PersistOpenTabRoutes();
    }

    public void TearOutActiveTab()
    {
        if (ActiveTab is not null)
        {
            TearOutTab(ActiveTab);
        }
    }

    private void TearOutTab(WorkspaceTabState state)
    {
        var pageType = state.PageType ?? state.Frame.CurrentSourcePageType ?? typeof(AdminOverviewPage);
        var secondary = new SecondaryWorkspaceWindow(
            state.RouteTag,
            pageType,
            state.Parameter,
            state.Title,
            state.Glyph);

        secondary.DockRequested += (tag, pType, param, title, glyph) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                CreateWorkspaceTab(tag, pType, param, title, glyph, select: true);
                Activate();
            });
        };
        secondary.Closed += (_, _) => _secondaryWindows.Remove(secondary);
        _secondaryWindows.Add(secondary);
        secondary.Activate();

        if (_tabs.Count > 1 && !state.IsPinned)
        {
            CloseTab(state);
        }
    }

    private void SyncChromeForActiveTab()
    {
        var active = ActiveTab;
        if (active is null)
        {
            AppTitleBar.IsBackButtonVisible = false;
            return;
        }

        AppTitleBar.IsBackButtonVisible = _session.IsAuthenticated && active.Frame.CanGoBack;
        if (string.Equals(active.RouteTag, "settings", StringComparison.OrdinalIgnoreCase))
        {
            _suppressNavSelection = true;
            NavView.SelectedItem = SettingsNavItem;
            _suppressNavSelection = false;
        }
        else
        {
            SelectNavItemByTag(active.RouteTag);
        }
    }

    private void WorkspaceTabView_AddTabButtonClick(TabView sender, object args)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        CreateWorkspaceTab("overview", typeof(AdminOverviewPage), select: true);
    }

    private void WorkspaceTabView_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Tab.Tag is WorkspaceTabState state)
        {
            CloseTab(state);
        }
    }

    private void WorkspaceTabView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        SyncChromeForActiveTab();
    }

    private void TearOutActiveTabButton_Click(object sender, RoutedEventArgs e)
    {
        TearOutActiveTab();
    }

    private void NewTabAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        args.Handled = true;
        CreateWorkspaceTab("overview", typeof(AdminOverviewPage), select: true);
    }

    private void CloseTabAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated || ActiveTab is null || ActiveTab.IsPinned || _tabs.Count <= 1)
        {
            return;
        }

        args.Handled = true;
        CloseTab(ActiveTab);
    }

    private void TearOutTabAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated || ActiveTab is null)
        {
            return;
        }

        args.Handled = true;
        TearOutActiveTab();
    }

    private void RootLayout_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_session.IsAuthenticated || _tabs.Count <= 1 || e.Key != VirtualKey.Tab)
        {
            return;
        }

        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        if (!ctrlDown)
        {
            return;
        }

        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);
        var currentIndex = WorkspaceTabView.SelectedIndex;
        if (currentIndex < 0)
        {
            currentIndex = 0;
        }

        var nextIndex = shiftDown
            ? (currentIndex - 1 + _tabs.Count) % _tabs.Count
            : (currentIndex + 1) % _tabs.Count;

        WorkspaceTabView.SelectedIndex = nextIndex;
        e.Handled = true;
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_idMakerStandalone && _profileService.Preferences.MinimizeToTray
            && !_isExplicitExit
            && !_isDebugCaptureMode
            && _session.IsAuthenticated)
        {
            args.Cancel = true;
            AppWindow.Hide();
        }
    }

    public void RestoreFromTray()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            try { AppWindow.Show(); } catch { }
            Activate();
            TryPresentDeferredUpdatePrompt();
        });
    }

    private void MainWindow_Activated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState != Microsoft.UI.Xaml.WindowActivationState.Deactivated)
        {
            TryPresentDeferredUpdatePrompt();
        }
    }

    public void ExitApplicationExplicitly()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _isExplicitExit = true;
            Close();
        });
    }

    private void TrayService_RestoreRequested() => RestoreFromTray();

    private void TrayService_ActionRequested(string action)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            switch (action)
            {
                case "pos":
                    RestoreFromTray();
                    if (_session.IsAuthenticated) NavigateToCashierPos();
                    break;
                case "scan":
                    RestoreFromTray();
                    if (_session.IsAuthenticated && !_isWorkstationLocked) await OpenWalkUpScanDialogAsync(null);
                    break;
                case "lock":
                    RestoreFromTray();
                    LockWorkstation();
                    break;
                case "updates":
                    RestoreFromTray();
                    await TriggerManualUpdateCheckAsync();
                    break;
                case "signout":
                    RestoreFromTray();
                    if (_session.IsAuthenticated)
                    {
                        await _authService.SignOutAsync();
                    }
                    break;
                case "exit":
                    ExitApplicationExplicitly();
                    break;
            }
        });
    }

    private void NotificationService_NotificationsChanged(object? sender, EventArgs e)
    {
        // Realtime server events (e.g., new enrollment or student update) keep the search index fresh.
        if (_session.IsAuthenticated && !_session.IsDemoPreview)
        {
            _quickSearchService.NotifyDataMutated(triggerBackgroundRefresh: true);
        }

        DispatcherQueue.TryEnqueue(RefreshNotificationsBadgeAndList);
    }

    private void NotificationService_NavigationRequested(string routeTag)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            RestoreFromTray();
            if (_session.IsAuthenticated)
            {
                NavigateToTag(routeTag);
            }
        });
    }

    private void RefreshNotificationsBadgeAndList()
    {
        var unreadCount = _notificationService.UnreadCount;
        var (streamLabel, streamDotKey) = _notificationService.RealtimeState switch
        {
            RealtimeConnectionState.Connected => ("Live realtime stream", "KoSuccessBrush"),
            RealtimeConnectionState.Connecting => ("Connecting realtime...", "KoWarningBrush"),
            RealtimeConnectionState.Reconnecting => ("Reconnecting · polling active", "KoWarningBrush"),
            _ => ("Auto-checking every 20s", "TextFillColorTertiaryBrush"),
        };

        NotificationsStreamDot.Fill = BrushOf(streamDotKey);

        if (unreadCount > 0)
        {
            NotificationsBadge.Visibility = Visibility.Visible;
            NotificationsBadgeText.Text = unreadCount > 9 ? "9+" : unreadCount.ToString();
            NotificationsHeaderCountPill.Visibility = Visibility.Visible;
            NotificationsHeaderCountText.Text = $"{unreadCount} new";
            NotificationsHeaderSubtext.Text = streamLabel;
        }
        else
        {
            NotificationsBadge.Visibility = Visibility.Collapsed;
            NotificationsHeaderCountPill.Visibility = Visibility.Collapsed;
            NotificationsHeaderSubtext.Text = _notificationService.DeliveryModeSummary;
        }

        var allItems = _notificationService.UnreadItems;
        NotificationsFilterStrip.Visibility = allItems.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (allItems.Count <= 1 && _activeNotificationFilter != "all")
        {
            _activeNotificationFilter = "all";
        }

        SyncNotificationFilterPills(allItems);

        var filtered = _activeNotificationFilter == "all"
            ? allItems
            : allItems.Where(n => string.Equals(DesktopNotificationService.ResolveRouteTag(n), _activeNotificationFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        NotificationsListPanel.Children.Clear();
        MarkAllReadButton.IsEnabled = allItems.Count > 0;

        if (filtered.Count == 0)
        {
            NotificationsScrollViewer.Visibility = Visibility.Collapsed;
            NotificationsEmptyState.Visibility = Visibility.Visible;
            NotificationsEmptyTitle.Text = allItems.Count == 0 ? "You're all caught up" : "No alerts in this category";
            NotificationsEmptyText.Text = allItems.Count == 0
                ? "New enrollments, tuition requests, and student alerts will appear here automatically."
                : "Switch back to All to view your other unread notifications.";
            return;
        }

        NotificationsScrollViewer.Visibility = Visibility.Visible;
        NotificationsEmptyState.Visibility = Visibility.Collapsed;

        var subtleStyle = Application.Current?.Resources.TryGetValue("KoSubtleButtonStyle", out var styleObj) == true
            ? styleObj as Style
            : null;

        foreach (var item in filtered)
        {
            var captured = item;
            var routeTag = DesktopNotificationService.ResolveRouteTag(captured);
            var (glyph, accentKey, softKey, moduleLabel) = ResolveNotificationVisuals(captured, routeTag);

            var cardBorder = new Border
            {
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(4, 4, 6, 4),
            };

            var outerGrid = new Grid { ColumnSpacing = 4 };
            outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var mainBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(7, 6, 6, 6),
                CornerRadius = new CornerRadius(8),
                Style = subtleStyle,
            };

            var rowGrid = new Grid { ColumnSpacing = 10 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var iconTile = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 0, 0),
                Background = BrushOf(softKey),
                Child = new FontIcon
                {
                    Glyph = glyph,
                    FontSize = 13.5,
                    Foreground = BrushOf(accentKey),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };

            var bodyStack = new StackPanel { Spacing = 3 };

            var titleRow = new Grid { ColumnSpacing = 6 };
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleText = new TextBlock
            {
                Text = captured.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("TextFillColorPrimaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(titleText, 0);
            titleRow.Children.Add(titleText);

            if (!string.IsNullOrWhiteSpace(captured.CreatedAt))
            {
                var (relativeTime, fullTimeTooltip) = FormatNotificationTimestamp(captured.CreatedAt);
                var timeRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                if (!string.IsNullOrWhiteSpace(fullTimeTooltip))
                {
                    ToolTipService.SetToolTip(timeRow, fullTimeTooltip);
                }
                timeRow.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = 6,
                    Height = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = BrushOf(accentKey),
                });
                timeRow.Children.Add(new TextBlock
                {
                    Text = relativeTime,
                    FontSize = 10.5,
                    Foreground = BrushOf("TextFillColorTertiaryBrush"),
                });
                Grid.SetColumn(timeRow, 1);
                titleRow.Children.Add(timeRow);
            }

            bodyStack.Children.Add(titleRow);

            if (!string.IsNullOrWhiteSpace(captured.Message))
            {
                bodyStack.Children.Add(new TextBlock
                {
                    Text = captured.Message,
                    FontSize = 11.5,
                    LineHeight = 16,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 2,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var metaRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(0, 2, 0, 0),
            };
            metaRow.Children.Add(new TextBlock
            {
                Text = moduleLabel,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(accentKey),
            });
            metaRow.Children.Add(new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 8.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            });
            bodyStack.Children.Add(metaRow);

            Grid.SetColumn(iconTile, 0);
            Grid.SetColumn(bodyStack, 1);
            rowGrid.Children.Add(iconTile);
            rowGrid.Children.Add(bodyStack);

            mainBtn.Content = rowGrid;
            mainBtn.Click += async (_, _) =>
            {
                NotificationsFlyout.Hide();
                NavigateToTag(routeTag);
                await _notificationService.MarkReadAsync(captured.Id);
            };

            var markReadBtn = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(13),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 5, 0, 0),
                Opacity = 0.65,
                Style = subtleStyle,
                Content = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                },
            };
            ToolTipService.SetToolTip(markReadBtn, "Mark as read");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(markReadBtn, $"Mark '{captured.Title}' as read");
            markReadBtn.Click += async (_, _) =>
            {
                markReadBtn.IsEnabled = false;
                await _notificationService.MarkReadAsync(captured.Id);
            };

            cardBorder.PointerEntered += (_, _) =>
            {
                cardBorder.BorderBrush = BrushOf("ControlStrongStrokeColorDefaultBrush");
                markReadBtn.Opacity = 1.0;
            };
            cardBorder.PointerExited += (_, _) =>
            {
                cardBorder.BorderBrush = BrushOf("CardStrokeColorDefaultBrush");
                markReadBtn.Opacity = 0.65;
            };

            Grid.SetColumn(mainBtn, 0);
            Grid.SetColumn(markReadBtn, 1);
            outerGrid.Children.Add(mainBtn);
            outerGrid.Children.Add(markReadBtn);

            cardBorder.Child = outerGrid;
            NotificationsListPanel.Children.Add(cardBorder);
        }
    }

    private static (string Display, string? FullTooltip) FormatNotificationTimestamp(string raw)
    {
        var trimmed = raw.Trim();
        if (!DateTimeOffset.TryParse(trimmed, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var dto)
            && !DateTimeOffset.TryParse(trimmed, out dto))
        {
            return (trimmed, null);
        }

        var local = dto.ToLocalTime();
        var now = DateTimeOffset.Now;
        var diff = now - local;
        var fullTooltip = local.ToString("MMM d, yyyy · h:mm tt");

        if (diff.TotalSeconds < 60)
        {
            return ("Just now", fullTooltip);
        }

        if (diff.TotalMinutes < 60)
        {
            return ($"{(int)diff.TotalMinutes}m ago", fullTooltip);
        }

        if (diff.TotalHours < 24 && local.Date == now.Date)
        {
            return ($"{(int)diff.TotalHours}h ago", fullTooltip);
        }

        if (local.Date == now.Date.AddDays(-1))
        {
            return ("Yesterday", fullTooltip);
        }

        return local.Year == now.Year
            ? (local.ToString("MMM d"), fullTooltip)
            : (local.ToString("MMM d, yyyy"), fullTooltip);
    }

    private void SyncNotificationFilterPills(IReadOnlyList<NotificationItemDto> allItems)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["all"] = allItems.Count,
            ["enrollments"] = allItems.Count(n => DesktopNotificationService.ResolveRouteTag(n) == "enrollments"),
            ["finance"] = allItems.Count(n => DesktopNotificationService.ResolveRouteTag(n) == "finance"),
            ["students"] = allItems.Count(n => DesktopNotificationService.ResolveRouteTag(n) == "students"),
        };

        (Microsoft.UI.Xaml.Controls.Primitives.ToggleButton Btn, string Tag, string BaseLabel)[] buttons =
        [
            (NotifFilterAllBtn, "all", "All"),
            (NotifFilterEnrollBtn, "enrollments", "Enrollments"),
            (NotifFilterFinanceBtn, "finance", "Finance"),
            (NotifFilterStudentsBtn, "students", "Students"),
        ];

        foreach (var (btn, tag, label) in buttons)
        {
            var c = counts.GetValueOrDefault(tag, 0);
            var active = string.Equals(_activeNotificationFilter, tag, StringComparison.OrdinalIgnoreCase);
            btn.Content = c > 0 && tag != "all" ? $"{label} ({c})" : label;
            btn.Visibility = tag == "all" || c > 0 || active ? Visibility.Visible : Visibility.Collapsed;
            btn.IsChecked = active;
        }
    }

    private static (string Glyph, string AccentKey, string SoftKey, string ModuleLabel) ResolveNotificationVisuals(
        NotificationItemDto item,
        string routeTag)
    {
        var sev = (item.NotificationType ?? string.Empty).Trim().ToLowerInvariant();
        var (accentKey, softKey) = sev switch
        {
            "danger" or "error" or "destructive" => ("KoDangerBrush", "KoDangerSoftBrush"),
            "warning" or "amber" => ("KoWarningBrush", "KoWarningSoftBrush"),
            "success" or "green" => ("KoSuccessBrush", "KoSuccessSoftBrush"),
            _ => ("KoInfoBrush", "KoInfoSoftBrush"),
        };

        return routeTag switch
        {
            "finance" => ("\uE8C7", accentKey, softKey, "Finance & Billing"),
            "enrollments" => ("\uE7BE", accentKey, softKey, "Enrollments"),
            "students" => (sev is "danger" or "error" or "warning" ? "\uE7BA" : "\uE716", accentKey, softKey, "Students"),
            "academics" => ("\uE82D", accentKey, softKey, "Classes & Faculty"),
            _ => ("\uEA8F", accentKey, softKey, "Dashboard"),
        };
    }

    private void NotificationFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Primitives.ToggleButton btn && btn.Tag is string tag)
        {
            _activeNotificationFilter = tag;
            RefreshNotificationsBadgeAndList();
        }
    }

    private void OpenNotificationSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        NotificationsFlyout.Hide();
        NavigateToTag("settings");
    }

    private void NotificationsFlyout_Opening(object? sender, object e)
    {
        RefreshNotificationsBadgeAndList();
    }

    private async void RefreshNotificationsButton_Click(object sender, RoutedEventArgs e)
    {
        await ActionModalHelper.RunButtonBusyAsync(sender as Button, string.Empty, async () =>
        {
            await _notificationService.RefreshNowAsync();
            RefreshNotificationsBadgeAndList();
        });
    }

    private async void MarkAllReadButton_Click(object sender, RoutedEventArgs e)
    {
        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Marking...", async () =>
        {
            await _notificationService.MarkAllReadAsync();
            RefreshNotificationsBadgeAndList();
        });
    }

    // ── Today on This PC Workstation Activity Log ──────────────────────────

    private void ActivityLogAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated || _isWorkstationLocked)
        {
            return;
        }

        args.Handled = true;
        ActivityLogFlyout.ShowAt(ActivityLogButton);
    }

    private void ActivityLogFlyout_Opening(object? sender, object e)
    {
        ActivityStatusText.Visibility = Visibility.Collapsed;
        RenderActivityLogFlyout();
    }

    private void ActivityFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            _activeActivityFilter = tag;
            RenderActivityLogFlyout();
        }
    }

    private void RenderActivityLogFlyout()
    {
        var all = _activityService.TodayEntries;
        var printsCount = all.Count(x => x.Category is "print_receipt" or "print_pdf");
        var paymentsCount = all.Count(x => x.Category == "payment");
        var filesCount = all.Count(x => x.Category == "download");
        var scansCount = all.Count(x => x.Category is "scan" or "ocr");

        ActivitySummaryText.Text = all.Count == 0
            ? "No workstation actions recorded yet today"
            : $"{printsCount} printed · {paymentsCount} payments · {filesCount} files · {scansCount} scans";

        var filtered = _activeActivityFilter switch
        {
            "prints" => all.Where(x => x.Category is "print_receipt" or "print_pdf" || x.ReceiptPayload is not null).ToList(),
            "payments" => all.Where(x => x.Category == "payment").ToList(),
            "files" => all.Where(x => x.Category is "download" or "ocr").ToList(),
            _ => all.ToList(),
        };

        ActivityListPanel.Children.Clear();
        ActivityEmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ActivityExportCsvButton.IsEnabled = all.Count > 0;
        ActivityClearButton.IsEnabled = all.Count > 0;

        foreach (var entry in filtered.Take(25))
        {
            var captured = entry;
            var (glyph, softBg, fgKey) = captured.Category switch
            {
                "print_receipt" or "print_pdf" => ("\uE749", "KoInfoSoftBrush", "KoInfoBrush"),
                "payment" => ("\uE8C7", "KoSuccessSoftBrush", "KoSuccessBrush"),
                "download" => ("\uE896", "KoBrandAccentSoftBrush", "KoBrandAccentBrush"),
                "scan" or "ocr" => ("\uED14", "KoWarningSoftBrush", "KoWarningBrush"),
                "enrollment" => ("\uE7BE", "KoSuccessSoftBrush", "KoSuccessBrush"),
                _ => ("\uE81C", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
            };

            var card = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };

            var grid = new Grid { ColumnSpacing = 9 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tile = EnterpriseVisualHelper.CreateCategoryTile(RootLayout, glyph, softBg, fgKey, size: 28);

            var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = captured.Title,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            textStack.Children.Add(new TextBlock
            {
                Text = $"{captured.Timestamp.LocalDateTime:h:mm tt} · {captured.Subtitle}",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            FrameworkElement? actionControl = null;
            if (captured.ReceiptPayload is not null)
            {
                var reprintBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Content = SemanticIconHelper.CreateActionContent("Reprint", "\uE749", SemanticIconTone.Amber, 11, 11, spacing: 5),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                reprintBtn.Click += async (_, _) =>
                {
                    if (_directPrintService.HasDefaultReceiptPrinter)
                    {
                        var res = _directPrintService.PrintThermalReceipt(captured.ReceiptPayload, kickCashDrawer: false);
                        ActivityStatusText.Text = res.IsSuccess
                            ? $"Reprinted {captured.ReceiptPayload.ReceiptNumber} to {res.PrinterName}."
                            : res.Message;
                        ActivityStatusText.Visibility = Visibility.Visible;
                    }
                    else if (RootLayout.XamlRoot is not null)
                    {
                        ActivityLogFlyout.Hide();
                        var preview = _directPrintService.BuildReceiptTextPreview(captured.ReceiptPayload);
                        var dlg = new ContentDialog
                        {
                            Title = $"Thermal Receipt Copy · {captured.ReceiptPayload.ReceiptNumber}",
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
                            XamlRoot = RootLayout.XamlRoot,
                        };
                        await dlg.ShowAsync();
                    }
                };
                actionControl = reprintBtn;
            }
            else if (!string.IsNullOrWhiteSpace(captured.FilePath) && File.Exists(captured.FilePath))
            {
                var openBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Content = SemanticIconHelper.CreateActionContent("Open", "\uE8E5", SemanticIconTone.Blue, 11, 11, spacing: 5),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                openBtn.Click += (_, _) =>
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(captured.FilePath) { UseShellExecute = true });
                    }
                    catch
                    {
                    }
                };
                actionControl = openBtn;
            }
            else if (!string.IsNullOrWhiteSpace(captured.RouteTag))
            {
                var goBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Content = SemanticIconHelper.CreateActionContent("Open", "\uE8A7", SemanticIconTone.Blue, 11, 11, spacing: 5),
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                goBtn.Click += (_, _) =>
                {
                    ActivityLogFlyout.Hide();
                    NavigateToTag(captured.RouteTag);
                };
                actionControl = goBtn;
            }

            Grid.SetColumn(tile, 0);
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(tile);
            grid.Children.Add(textStack);
            if (actionControl is not null)
            {
                Grid.SetColumn(actionControl, 2);
                grid.Children.Add(actionControl);
            }

            card.Child = grid;
            ActivityListPanel.Children.Add(card);
        }
    }

    private async void ActivityExportCsvButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var csv = _activityService.BuildTodayCsv();
            var path = await Services.Documents.DesktopFilePickerService.SaveTextWithPickerAsync(
                csv,
                $"KoAkademy_Activity_{DateTime.Now:yyyy-MM-dd_HHmm}.csv",
                xamlRoot: RootLayout.XamlRoot,
                ownerWindow: this,
                fileTypeLabel: "CSV (Comma delimited)",
                extension: ".csv");
            if (string.IsNullOrWhiteSpace(path)) return;

            ActivityStatusText.Foreground = ThemeBrushHelper.GetBrush(RootLayout, "KoSuccessBrush");
            ActivityStatusText.Text = $"Saved {Path.GetFileName(path)}";
            ActivityStatusText.Visibility = Visibility.Visible;
            _feedback.ShowSuccess("Activity Exported", $"Saved {Path.GetFileName(path)}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(path));
        }
        catch (Exception ex)
        {
            ActivityStatusText.Foreground = ThemeBrushHelper.GetBrush(RootLayout, "KoDangerBrush");
            ActivityStatusText.Text = $"Export failed: {ex.Message}";
            ActivityStatusText.Visibility = Visibility.Visible;
            _feedback.ShowError("Export Failed", ex.Message);
        }
    }

    private async void ActivityClearButton_Click(object sender, RoutedEventArgs e)
    {
        ActivityLogFlyout.Hide();
        if (!await ActionModalHelper.ConfirmAsync(
            RootLayout.XamlRoot,
            "Clear Today's Activity Log?",
            "Remove today's locally recorded prints, payments, and scans from this workstation?",
            "Clear Log",
            consequenceNote: "Export a CSV first if you need a copy for reconciliation.",
            isDanger: true))
        {
            return;
        }

        _activityService.ClearToday();
        RenderActivityLogFlyout();
        _feedback.ShowSuccess("Activity Log Cleared", "Today's workstation activity log was cleared.");
    }

    private void IdleLockService_IdleLockTriggered()
    {
        DispatcherQueue.TryEnqueue(LockWorkstation);
    }

    public void LockWorkstation()
    {
        if (!_session.IsAuthenticated || _isWorkstationLocked)
        {
            return;
        }

        CloseIdMakerWindow();
        _isWorkstationLocked = true;
        _idleLockService.SetLockedState(true);
        CloseQuickSearch(clearText: true);

        var user = _session.User;
        ShiftLockAvatar.DisplayName = user?.Name ?? "Administrator";
        ApplyAvatarImage(ShiftLockAvatar, user?.AvatarUrl);
        ShiftLockUserNameText.Text = user?.Name ?? "Administrator";
        ShiftLockMetaText.Text = $"{user?.RoleLabel ?? "Staff"} · Locked at {DateTime.Now:h:mm tt} · Open tabs preserved";
        ShiftUnlockPasswordBox.Password = string.Empty;
        ShiftLockErrorBanner.Visibility = Visibility.Collapsed;
        ShiftLockOverlay.Visibility = Visibility.Visible;
        AnimateShiftLockEntrance();
        TitleBarSearchBox.Visibility = Visibility.Collapsed;
        TitleBarRightControls.Visibility = Visibility.Collapsed;
        AppTitleBar.IsPaneToggleButtonVisible = false;
        AppTitleBar.IsBackButtonVisible = false;

        ShiftUnlockPasswordBox.Focus(FocusState.Programmatic);
    }

    private void UnlockWorkstationInternal()
    {
        _isWorkstationLocked = false;
        _idleLockService.SetLockedState(false);
        ShiftLockOverlay.Visibility = Visibility.Collapsed;
        ShiftUnlockPasswordBox.Password = string.Empty;
        ShiftLockErrorBanner.Visibility = Visibility.Collapsed;

        if (_session.IsAuthenticated && !_idMakerStandalone)
        {
            TitleBarSearchBox.Visibility = Visibility.Visible;
            TitleBarRightControls.Visibility = Visibility.Visible;
            AppTitleBar.IsPaneToggleButtonVisible = true;
            AppTitleBar.IsBackButtonVisible = ActiveFrame?.CanGoBack ?? false;
        }

        TryPresentDeferredUpdatePrompt();
        _ = SendImmediatePresenceHeartbeatAsync();
    }

    private void LockWorkstationAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated || _isWorkstationLocked)
        {
            return;
        }

        args.Handled = true;
        LockWorkstation();
    }

    private void SidebarLockButton_Click(object sender, RoutedEventArgs e)
    {
        LockWorkstation();
    }

    private async void SidebarSignOutButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        if (RootLayout.XamlRoot is not null)
        {
            var accountName = _session.User?.Name ?? _session.User?.Email ?? "this account";
            var confirm = new ContentDialog
            {
                Title = "Sign Out?",
                Content = $"Sign out of {accountName} on this workstation and return to the sign-in screen?",
                PrimaryButtonText = "Sign Out",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = RootLayout.XamlRoot,
            };

            if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        SidebarSignOutButton.IsEnabled = false;
        try
        {
            await _authService.SignOutAsync();
        }
        finally
        {
            SidebarSignOutButton.IsEnabled = true;
        }
    }

    private void SidebarProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (_session.IsAuthenticated && !_isWorkstationLocked)
        {
            NavigateToTag("profile");
        }
    }

    private static void ApplyAvatarImage(PersonPicture target, string? avatarUrl)
    {
        if (string.IsNullOrWhiteSpace(avatarUrl))
        {
            target.ProfilePicture = null;
            return;
        }

        try
        {
            var uri = Uri.TryCreate(avatarUrl, UriKind.Absolute, out var abs)
                ? abs
                : (File.Exists(avatarUrl) ? new Uri(avatarUrl) : null);

            if (uri is not null)
            {
                target.ProfilePicture = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    UriSource = uri,
                };
                return;
            }
        }
        catch
        {
        }

        target.ProfilePicture = null;
    }

    private async void ShiftUnlockPasswordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await TryUnlockWithPasswordAsync();
        }
    }

    private async void ShiftUnlockPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        await TryUnlockWithPasswordAsync();
    }

    private async Task TryUnlockWithPasswordAsync()
    {
        ShiftUnlockPasswordButton.IsEnabled = false;
        ShiftUnlockHelloButton.IsEnabled = false;
        ShiftLockErrorBanner.Visibility = Visibility.Collapsed;

        var (verified, message) = await _authService.VerifyShiftUnlockWithPasswordAsync(ShiftUnlockPasswordBox.Password);

        ShiftUnlockPasswordButton.IsEnabled = true;
        ShiftUnlockHelloButton.IsEnabled = true;

        if (verified)
        {
            UnlockWorkstationInternal();
        }
        else
        {
            ShiftLockErrorText.Text = message ?? "Could not verify password.";
            ShiftLockErrorBanner.Visibility = Visibility.Visible;
            PlayShiftLockErrorShake();
            ShiftUnlockPasswordBox.SelectAll();
            ShiftUnlockPasswordBox.Focus(FocusState.Programmatic);
        }
    }

    private async void ShiftUnlockHelloButton_Click(object sender, RoutedEventArgs e)
    {
        ShiftUnlockPasswordButton.IsEnabled = false;
        ShiftUnlockHelloButton.IsEnabled = false;
        ShiftLockErrorBanner.Visibility = Visibility.Collapsed;

        var (verified, _, message) = await _authService.VerifyShiftUnlockWithHelloAsync(
            $"Unlock {_brandingService.CurrentAppName} workstation");

        ShiftUnlockPasswordButton.IsEnabled = true;
        ShiftUnlockHelloButton.IsEnabled = true;

        if (verified)
        {
            UnlockWorkstationInternal();
        }
        else
        {
            ShiftLockErrorText.Text = message ?? "Windows Hello verification failed.";
            ShiftLockErrorBanner.Visibility = Visibility.Visible;
            PlayShiftLockErrorShake();
        }
    }

    private void AnimateShiftLockEntrance()
    {
        if (EnterpriseVisualHelper.ReduceAnimations)
        {
            ShiftLockCard.Opacity = 1;
            ShiftLockCardTransform.Y = 0;
            return;
        }

        ShiftLockCard.Opacity = 0;
        ShiftLockCardTransform.Y = 14;
        var ease = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut };
        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(200), EasingFunction = ease };
        var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { From = 14, To = 0, Duration = TimeSpan.FromMilliseconds(200), EasingFunction = ease };
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, ShiftLockCard);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, ShiftLockCardTransform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "Y");
        sb.Children.Add(fade);
        sb.Children.Add(slide);
        sb.Begin();
    }

    private void PlayShiftLockErrorShake()
    {
        if (EnterpriseVisualHelper.ReduceAnimations)
        {
            return;
        }

        var anim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.DiscreteDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(0), Value = 0 });
        anim.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(45), Value = -8 });
        anim.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(95), Value = 8 });
        anim.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(145), Value = -5 });
        anim.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(195), Value = 5 });
        anim.KeyFrames.Add(new Microsoft.UI.Xaml.Media.Animation.LinearDoubleKeyFrame { KeyTime = TimeSpan.FromMilliseconds(240), Value = 0 });
        var sb = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(anim, ShiftLockCardTransform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(anim, "X");
        sb.Children.Add(anim);
        sb.Begin();
    }

    private async void ShiftSwitchOperatorButton_Click(object sender, RoutedEventArgs e)
    {
        ShiftSwitchOperatorButton.IsEnabled = false;
        await _authService.SignOutAsync();
        ShiftSwitchOperatorButton.IsEnabled = true;
    }

    private void StartPresenceHeartbeat()
    {
        StopPresenceHeartbeat();
        if (_isDebugCaptureMode || !_session.IsAuthenticated || _session.IsDemoPreview)
        {
            return;
        }

        _heartbeatCts = new CancellationTokenSource();
        var ct = _heartbeatCts.Token;
        _ = RunPresenceHeartbeatLoopAsync(ct);
        _ = RunOfflineSyncLoopAsync(ct);
    }

    private void StopPresenceHeartbeat()
    {
        _heartbeatCts?.Cancel();
        _heartbeatCts?.Dispose();
        _heartbeatCts = null;
    }

    private async Task SendImmediatePresenceHeartbeatAsync(CancellationToken ct = default)
    {
        try
        {
            if (_isDebugCaptureMode || _isWorkstationLocked || !_session.IsAuthenticated || _session.IsDemoPreview)
            {
                return;
            }

            var server = _session.ActiveServer;
            var token = _session.AccessToken;
            if (server is not null && !string.IsNullOrWhiteSpace(token))
            {
                _ = await _apiClient.SendHeartbeatAsync(server.BaseUrl, token, ct);
            }
        }
        catch
        {
        }
    }

    private async Task RunPresenceHeartbeatLoopAsync(CancellationToken ct)
    {
        try
        {
            if (!_isWorkstationLocked && _session.ConnectionState == ConnectionState.Connected)
            {
                await SendImmediatePresenceHeartbeatAsync(ct);
            }

            var tickCount = 0;
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(45));
            while (await timer.WaitForNextTickAsync(ct))
            {
                tickCount++;
                if (!_session.IsAuthenticated || _session.IsDemoPreview)
                {
                    continue;
                }

                // If restored or running offline, automatically attempt to reconnect every 45 seconds.
                if (_session.ConnectionState is ConnectionState.Offline or ConnectionState.Syncing)
                {
                    _ = await _authService.RefreshBootstrapAsync(ct);
                    if (_session.ConnectionState == ConnectionState.Connected && !_isWorkstationLocked)
                    {
                        await SendImmediatePresenceHeartbeatAsync(ct);
                    }
                    continue;
                }

                if (_isWorkstationLocked || tickCount % 4 != 0)
                {
                    continue;
                }

                await SendImmediatePresenceHeartbeatAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private async Task RunOfflineSyncLoopAsync(CancellationToken ct)
    {
        var tick = 0;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            do
            {
                tick++;
                if (_isWorkstationLocked || _session.ConnectionState != ConnectionState.Connected) continue;
                try
                {
                    await _offlineSync.SyncPendingAsync(ct);
                }
                catch (Exception ex) when (OfflineStudentSyncService.IsStorageError(ex))
                {
                    RefreshConnectionChrome();
                }

                // Every 60s, pull incremental VPS deltas (0-byte 304 Not Modified when unchanged)
                if (tick % 3 == 0 && !_session.IsDemoPreview)
                {
                    _ = _deltaSync.SyncNowAsync(ct: ct);
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void SecurityService_UnauthorizedSessionDetected(object? sender, string reason)
    {
        if (!_session.IsAuthenticated || _session.IsDemoPreview || _handlingUnauthorized)
        {
            return;
        }

        _handlingUnauthorized = true;
        _ = Task.Run(async () =>
        {
            try
            {
                // Verify against /api/v1/desktop/bootstrap before signing out so a stray 401 from an
                // optional or legacy endpoint never wipes a valid saved session.
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var stillValid = await _authService.VerifySessionStillValidAsync(cts.Token);
                if (stillValid)
                {
                    return;
                }

                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_session.IsAuthenticated || _session.IsDemoPreview)
                    {
                        return;
                    }

                    _authService.ForceLocalSignOut(reason);
                });
            }
            catch
            {
                // Never sign out on a transient verification network error.
            }
            finally
            {
                _handlingUnauthorized = false;
            }
        });
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _isWindowClosed = true;
        Activated -= MainWindow_Activated;
        _updateService.UpdateStateChanged -= UpdateService_UpdateStateChanged;
        StopDeferredUpdatePromptTimer();
        if (_deferredUpdatePromptTimer is not null)
        {
            _deferredUpdatePromptTimer.Tick -= DeferredUpdatePromptTimer_Tick;
            _deferredUpdatePromptTimer = null;
        }
        _windowLifetimeCts.Cancel();
        _windowLifetimeCts.Dispose();

        CloseIdMakerWindow();
        PersistOpenTabRoutes();
        StopPresenceHeartbeat();
        _profileService.ProfilesChanged -= ProfileService_ProfilesChanged;
        _securityService.UnauthorizedSessionDetected -= SecurityService_UnauthorizedSessionDetected;

        _idleLockService.IdleLockTriggered -= IdleLockService_IdleLockTriggered;
        _idleLockService.Dispose();

        if (!_idMakerStandalone)
        {
            _session.PropertyChanged -= Session_ConnectionPropertyChanged;
            _offlineSync.Changed -= OfflineSync_Changed;
            _notificationService.NotificationsChanged -= NotificationService_NotificationsChanged;
            _notificationService.NavigationRequested -= NotificationService_NavigationRequested;
            _notificationService.Stop();

            _trayService.RestoreRequested -= TrayService_RestoreRequested;
            _trayService.ActionRequested -= TrayService_ActionRequested;
            _trayService.Dispose();
        }

        foreach (var secondary in _secondaryWindows.ToList())
        {
            try { secondary.Close(); } catch { }
        }
        _secondaryWindows.Clear();
    }

    public void NavigateToTag(string tag, bool forceNewTab = false)
    {
        CloseQuickSearch(clearText: false);
        if (string.Equals(tag, IdMakerAction, StringComparison.OrdinalIgnoreCase))
        {
            OpenIdMakerWindow();
            return;
        }

        var (pageType, title, glyph) = ResolveRoute(tag);

        if (!forceNewTab)
        {
            var existing = _tabs.FirstOrDefault(t =>
                string.Equals(t.RouteTag, tag, StringComparison.OrdinalIgnoreCase)
                && t.Frame.CurrentSourcePageType == pageType);
            if (existing is not null)
            {
                WorkspaceTabView.SelectedItem = existing.TabItem;
                SyncChromeForActiveTab();
                return;
            }
        }

        if (forceNewTab || ActiveTab is null || ActiveTab.IsPinned)
        {
            CreateWorkspaceTab(tag, pageType, null, title, glyph, select: true);
            return;
        }

        var active = ActiveTab;
        active.RouteTag = tag;
        active.Title = title;
        active.Glyph = glyph;
        active.PageType = pageType;
        active.Parameter = null;
        UpdateTabVisuals(active);
        active.Frame.Navigate(pageType);
        SyncChromeForActiveTab();
    }

    public void OpenPageInTab(
        string tag,
        Type pageType,
        object? parameter = null,
        string? customTitle = null,
        string? customGlyph = null,
        bool forceNewTab = false)
    {
        CloseQuickSearch(clearText: false);
        if (forceNewTab || ActiveTab is null || ActiveTab.IsPinned)
        {
            CreateWorkspaceTab(tag, pageType, parameter, customTitle, customGlyph, select: true);
            return;
        }

        var (_, defaultTitle, defaultGlyph) = ResolveRoute(tag);
        var active = ActiveTab;
        active.RouteTag = tag;
        active.Title = string.IsNullOrWhiteSpace(customTitle) ? defaultTitle : customTitle;
        active.Glyph = string.IsNullOrWhiteSpace(customGlyph) ? defaultGlyph : customGlyph;
        active.PendingCustomTitle = string.IsNullOrWhiteSpace(customTitle) ? null : customTitle;
        active.PendingCustomGlyph = string.IsNullOrWhiteSpace(customGlyph) ? null : customGlyph;
        active.PageType = pageType;
        active.Parameter = parameter;
        UpdateTabVisuals(active);
        active.Frame.Navigate(pageType, parameter, EnterpriseVisualHelper.CreateNavigationTransition());
        SyncChromeForActiveTab();
    }

    private void TabFrame_Navigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (sender is Frame frame && frame.Tag is WorkspaceTabState state)
        {
            var (matchedTag, pageTitle, pageGlyph) = ResolvePageMetadata(e.SourcePageType);
            state.RouteTag = matchedTag;
            state.PageType = e.SourcePageType;
            state.Parameter = e.Parameter;
            state.Title = !string.IsNullOrWhiteSpace(state.PendingCustomTitle) ? state.PendingCustomTitle : pageTitle;
            state.Glyph = !string.IsNullOrWhiteSpace(state.PendingCustomGlyph) ? state.PendingCustomGlyph : pageGlyph;
            state.PendingCustomTitle = null;
            state.PendingCustomGlyph = null;
            UpdateTabVisuals(state);

            if (ActiveTab == state)
            {
                SyncChromeForActiveTab();
            }

            if (e.Content is FrameworkElement navigatedPage)
            {
                DispatcherQueue.TryEnqueue(() => SemanticIconHelper.EnhanceVisualTree(navigatedPage));
            }

            PersistOpenTabRoutes();
        }
    }

    private void SelectNavItemByTag(string tag)
    {
        if (string.Equals(tag, "settings", StringComparison.OrdinalIgnoreCase))
        {
            _suppressNavSelection = true;
            NavView.SelectedItem = SettingsNavItem;
            _suppressNavSelection = false;
            return;
        }

        foreach (var obj in NavView.MenuItems)
        {
            if (obj is not NavigationViewItem item)
            {
                continue;
            }

            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                _suppressNavSelection = true;
                NavView.SelectedItem = item;
                _suppressNavSelection = false;
                return;
            }

            foreach (var childObj in item.MenuItems)
            {
                if (childObj is NavigationViewItem child
                    && string.Equals(child.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    _suppressNavSelection = true;
                    CollapseOtherNavGroups(item);
                    item.IsExpanded = true;
                    NavView.SelectedItem = child;
                    _suppressNavSelection = false;
                    return;
                }
            }
        }
    }

    private void NavView_Expanding(NavigationView sender, NavigationViewItemExpandingEventArgs args)
    {
        if (args.ExpandingItemContainer is NavigationViewItem expanding)
        {
            CollapseOtherNavGroups(expanding);
        }
    }

    private void CollapseOtherNavGroups(NavigationViewItem activeParent)
    {
        foreach (var obj in NavView.MenuItems)
        {
            if (obj is NavigationViewItem other && other != activeParent && other.MenuItems.Count > 0)
            {
                other.IsExpanded = false;
            }
        }
    }

    private void NavView_PaneOpening(NavigationView sender, object args)
    {
        SidebarUserTextStack.Visibility = Visibility.Visible;
        SidebarFooterActions.Visibility = Visibility.Visible;
        SidebarProfileFooter.Margin = new Thickness(10, 6, 10, 4);
        SidebarProfileFooter.Padding = new Thickness(6, 6, 6, 6);
    }

    private void NavView_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args)
    {
        SidebarUserTextStack.Visibility = Visibility.Collapsed;
        SidebarFooterActions.Visibility = Visibility.Collapsed;
        SidebarProfileFooter.Margin = new Thickness(4, 4, 4, 4);
        SidebarProfileFooter.Padding = new Thickness(2, 4, 2, 4);
    }

    private void UpdateThemeToggleIcon()
    {
        var isDark = RootLayout.ActualTheme == ElementTheme.Dark;
        ThemeToggleGlyph.Glyph = isDark ? "\uE706" : "\uE708";
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
    }

    private void TitleBar_BackRequested(TitleBar sender, object args)
    {
        if (ActiveFrame is { CanGoBack: true } frame)
        {
            frame.GoBack();
            AppTitleBar.IsBackButtonVisible = frame.CanGoBack;
        }
    }

    private bool CanOpenIdMaker => _session.IsAuthenticated && _session.IsSystemAdmin &&
        (!_session.IsDemoPreview || _isDebugCaptureMode);

    private void OpenIdMakerWindow()
    {
        if (_idMakerStandalone || _isWorkstationLocked || !CanOpenIdMaker) return;

        if (_idMakerWindow is { } existing)
        {
            if (existing.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
                presenter.Restore();
            existing.Activate();
            return;
        }

        var window = new Window { Title = $"{_brandingService.CurrentAppName} ID Maker" };
        var icoPath = _brandingService.CurrentIconIcoPath ?? Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icoPath))
        {
            try { window.AppWindow.SetIcon(icoPath); } catch { }
        }
        var maker = new IdMakerPage { PickerOwner = window };
        window.Content = maker;
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1240, 780));
        _idMakerWindow = window;
        window.Closed += (_, _) =>
        {
            window.Content = null;
            _themeService.UnregisterSecondaryWindow(window);
            if (ReferenceEquals(_idMakerWindow, window)) _idMakerWindow = null;
        };
        _themeService.RegisterSecondaryWindow(window);
        window.Activate();
    }

    private void CloseIdMakerWindow()
    {
        _idMakerWindow?.Close();
    }

    private void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer?.Tag is string tag && tag == IdMakerAction)
            NavigateToTag(IdMakerAction);
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavSelection)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            NavigateToTag("settings");
            return;
        }

        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            NavigateToTag(tag);
        }
    }

    private async void ApplyContextButton_Click(object sender, RoutedEventArgs e)
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            return;
        }

        int? selectedSchool = ContextSchoolComboBox.SelectedIndex >= 0 && ContextSchoolComboBox.SelectedIndex < ctx.AccessibleSchools.Count
            ? ctx.AccessibleSchools[ContextSchoolComboBox.SelectedIndex].Id
            : null;

        int? selectedYear = TermYearComboBox.SelectedIndex >= 0 && TermYearComboBox.SelectedIndex < ctx.AvailableSchoolYears.Count
            ? ctx.AvailableSchoolYears[TermYearComboBox.SelectedIndex].StartYear
            : null;

        int? selectedSem = TermSemesterComboBox.SelectedIndex >= 0 && TermSemesterComboBox.SelectedIndex < ctx.AvailableSemesters.Count
            ? ctx.AvailableSemesters[TermSemesterComboBox.SelectedIndex].Value
            : null;

        ContextFlyout.Hide();
        using var progress = _feedback.BeginProgress("Switching Context", "Loading campus and academic term...");
        var res = await _authService.SwitchContextAsync(selectedSchool, selectedSem, selectedYear);
        ReportContextSwitch(progress, res);
    }

    private static void ReportContextSwitch(ActionProgressScope progress, ApiResult<DesktopContextDto> res)
    {
        if (res.IsSuccess)
        {
            progress.CompleteSuccess("Context Updated", "Campus and academic term applied. Workspace data is reloading.");
        }
        else
        {
            progress.CompleteError("Could Not Switch Context", res.ErrorMessage ?? "The server rejected the campus / term selection.");
        }
    }

    private async void ResetActiveTermButton_Click(object sender, RoutedEventArgs e)
    {
        var ctx = _session.Context;
        if (ctx is null)
        {
            return;
        }

        ContextFlyout.Hide();
        using var progress = _feedback.BeginProgress("Switching Term", "Returning to the institution's current term...");
        var res = await _authService.SwitchContextAsync(
            semester: ctx.InstitutionSemester,
            schoolYearStart: ctx.InstitutionSchoolYearStart);
        ReportContextSwitch(progress, res);
    }

    private void ThemeToggleButton_Click(object sender, RoutedEventArgs e)
    {
        _themeService.ToggleLightDark();
    }

    private async void WalkUpScanButton_Click(object sender, RoutedEventArgs e)
    {
        await OpenWalkUpScanDialogAsync(initialScan: null);
    }

    private async void WalkUpScanAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        args.Handled = true;
        await OpenWalkUpScanDialogAsync(initialScan: null);
    }

    private void ScannerService_ScanDetected(object? sender, BarcodeScanEventArgs args)
    {
        if (!_session.IsAuthenticated || _isWorkstationLocked)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_activeScanDialog is not null)
            {
                await _activeScanDialog.ApplyExternalScanAsync(args.RawValue);
                return;
            }

            await OpenWalkUpScanDialogAsync(args.RawValue);
        });
    }

    public async Task OpenWalkUpScanDialogAsync(string? initialScan)
    {
        if (!_session.IsAuthenticated || RootLayout.XamlRoot is null || _activeScanDialog is not null)
        {
            return;
        }

        var dialog = new WalkUpScanDialog(initialScan)
        {
            XamlRoot = RootLayout.XamlRoot,
        };
        _activeScanDialog = dialog;
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            _activeScanDialog = null;
        }

        if (dialog.RequestedAction == "pos")
        {
            NavigateToCashierPos(dialog.RequestedStudentQuery);
        }
        else if (dialog.RequestedAction == "enrollment")
        {
            if (!string.IsNullOrWhiteSpace(dialog.RequestedEnrollmentId))
            {
                OpenPageInTab(
                    "enrollments",
                    typeof(EnrollmentDetailPage),
                    new EnrollmentDetailNavArgs(dialog.RequestedEnrollmentId, [dialog.RequestedEnrollmentId]),
                    customTitle: "Enrollment Detail",
                    customGlyph: "\uE7BE",
                    forceNewTab: ActiveTab is not null && ActiveTab.RouteTag != "enrollments");
            }
            else
            {
                NavigateToTag("enrollments");
            }
        }
        else if (dialog.RequestedAction == "students")
        {
            NavigateToTag("students");
        }
    }

    public void NavigateToCashierPos(
        string? studentQuery = null,
        double? prefillAmount = null,
        string? prefillReference = null,
        string? prefillPaymentMethod = null)
    {
        var openInFreshTab = !string.IsNullOrWhiteSpace(studentQuery)
            && ActiveTab is not null
            && !string.Equals(ActiveTab.RouteTag, "finance", StringComparison.OrdinalIgnoreCase);

        OpenPageInTab(
            "finance",
            typeof(FinancePage),
            new CashierPosNavArgs(studentQuery, OpenPosTab: true, prefillAmount, prefillReference, prefillPaymentMethod),
            customTitle: "Cashier POS",
            customGlyph: "\uE8C7",
            forceNewTab: openInFreshTab);
    }

    private void RootLayout_DragOver(object sender, DragEventArgs e)
    {
        if (!_session.IsAuthenticated || _isWorkstationLocked || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Scan Receipt / Document with Windows OCR";
        e.DragUIOverride.IsCaptionVisible = true;
    }

    private async void RootLayout_Drop(object sender, DragEventArgs e)
    {
        if (!_session.IsAuthenticated || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault(f => DocumentOcrService.IsSupportedFile(f.Name));
        if (file is not null)
        {
            await OpenDocumentOcrDialogAsync(file);
        }
    }

    private async void DocumentOcrAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        args.Handled = true;
        await OpenDocumentOcrDialogAsync(initialFile: null);
    }

    public async Task OpenDocumentOcrDialogAsync(StorageFile? initialFile = null)
    {
        if (!_session.IsAuthenticated || RootLayout.XamlRoot is null)
        {
            return;
        }

        var dialog = new DocumentOcrDialog(initialFile)
        {
            XamlRoot = RootLayout.XamlRoot,
        };
        await dialog.ShowAsync();

        var ocr = dialog.LatestResult;
        if (dialog.RequestedAction == "pos" && ocr is not null)
        {
            NavigateToCashierPos(
                studentQuery: ocr.DetectedStudentId ?? ocr.DetectedEmail,
                prefillAmount: ocr.DetectedAmount,
                prefillReference: ocr.DetectedReferenceNumber,
                prefillPaymentMethod: ocr.DetectedPaymentMethod);
        }
        else if (dialog.RequestedAction == "verify" && !string.IsNullOrWhiteSpace(dialog.RequestedStudentToken))
        {
            await OpenWalkUpScanDialogAsync(dialog.RequestedStudentToken);
        }
    }

    private void NewEnrollmentAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        args.Handled = true;
        NavigateToTag("enrollments.create");
    }

    private void CashierPosAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        args.Handled = true;
        NavigateToCashierPos();
    }

    private void ToggleThemeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _themeService.ToggleLightDark();
    }

    private void CommandPaletteAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated || _isWorkstationLocked)
        {
            return;
        }

        args.Handled = true;
        OpenQuickSearch();
        TitleBarSearchBox.Focus(FocusState.Programmatic);
    }

    private async void RefreshAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        args.Handled = true;
        await RefreshWorkspaceNowAsync();
    }

    // ── Non-Blocking TitleBar Action Command Palette & Search ──────────────

    private List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> BuildStaticCommands()
    {
        var list = new List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)>
        {
            ("Action", "\uE710", "New Term Enrollment", $"Open 4-step {_brandingService.CurrentAppName} guided enrollment workbench", "Ctrl+Shift+N", () => NavigateToTag("enrollments.create")),
            ("Action", "\uE8C7", "Open Cashier POS", "Collect walk-up payments & print thermal OR", "Ctrl+Shift+P", () => NavigateToCashierPos()),
            ("Action", "\uED14", "Walk-Up ID / QR Lookup", "Verify student clearance or simulate barcode scan", "Ctrl+Shift+S", () => _ = OpenWalkUpScanDialogAsync(null)),
            ("Action", "\uE8E5", "Document OCR & Receipt Scanner", "Drop or paste a receipt/ID/PDF to extract amount, ref # & student ID locally", "Ctrl+Shift+R", () => _ = OpenDocumentOcrDialogAsync(null)),
            ("Action", "\uE72E", "Lock Workstation (Shift-Lock)", "Blur & lock screen immediately while keeping tabs and shift totals open", "Ctrl+L", LockWorkstation),
            ("Action", "\uF3B1", "Sign Out / Log Out", "End your current session and return to the sign-in screen", null, () => _ = _authService.SignOutAsync()),
            ("Action", "\uE81C", "Today on This PC (Activity Log)", "View today's prints, payments, files & 1-click thermal OR reprint", "Ctrl+Shift+H", () => ActivityLogFlyout.ShowAt(ActivityLogButton)),
            ("Action", "\uE710", "New Workspace Tab", "Open a new multi-tab workspace view", "Ctrl+T", () => CreateWorkspaceTab("overview", typeof(AdminOverviewPage), select: true)),
            ("Action", "\uE8A7", "Pop Out Active Tab (2nd Monitor)", "Move the current tab to a separate window", "Ctrl+Shift+O", TearOutActiveTab),
            ("Action", "\uE72C", "Refresh Workspace", "Sync live server context & sidebar counts", "F5", () => _ = RefreshWorkspaceNowAsync()),
            ("Action", "\uE708", "Toggle Light / Dark Theme", "Switch appearance immediately", "Ctrl+Shift+T", () => _themeService.ToggleLightDark()),
            ("Action", "\uE8B3", "Toggle Comfortable / Compact Density", "Switch table and card row density", null, () =>
            {
                var next = _themeService.CurrentDensity == AppDensityPreference.Compact
                    ? AppDensityPreference.Comfortable
                    : AppDensityPreference.Compact;
                _themeService.ApplyDensity(next);
            }),
            ("Action", "\uE749", "Printers & Counter Hardware", "Configure thermal receipt printer, PDF printer & cash drawer", null, () => NavigateToTag("settings")),
            ("Action", "\uE8EF", "Shift X-Reading & Cashier Totals", "Open Cashier POS shift summary & drawer tools", null, () => NavigateToCashierPos()),
            ("Action", "\uE896", "Check for App Updates", $"Check GitHub Releases for newer {BrandConfig.AppName} builds", null, () => _ = TriggerManualUpdateCheckAsync()),
            ("Page", "\uE80F", "Dashboard", "Daily overview, priority queue & command center", null, () => NavigateToTag("overview")),
            ("Page", "\uE7BE", "Enrollments", "Review, verify, and advance student enrollments", null, () => NavigateToTag("enrollments")),
            ("Page", "\uE8FD", "Bulk Enrollment", "Enroll eligible student cohorts into block sections", null, () => NavigateToTag("enrollments.batch")),
            ("Page", "\uE916", "Waitlists", "Manage section capacity, open seats, and waitlists", null, () => NavigateToTag("enrollments.waitlists")),
            ("Page", "\uE787", "Enrollment Period", "Registration dates, term window, late fees, and add/drop rules", null, () => NavigateToTag("enrollments.period")),
            ("Page", "\uE716", "Students", "Student directory, triage queues, saved views & inspector drawer", null, () => NavigateToTag("students")),
            ("Action", "\uE8FA", "Add Student", "Full 5-step student admission & intake form with draft recovery", null, () => NavigateToTag("students.create")),
            ("Page", "\uE898", "Import Students", "Batch import & validate CSV / Excel student cohorts", null, () => NavigateToTag("students.batch")),
            ("Page", "\uE8A5", "Documents", "Student documents compliance hub, split reviewer & reminder queue", null, () => NavigateToTag("students.documents")),
            ("Page", "\uEA3C", "Duplicate Records", "Detect email/DOB duplicates and merge student records", null, () => NavigateToTag("students.duplicates")),
            ("Page", "\uE8C7", "Finance & Billing", "Cashier POS counter, tuition requests, and collection ledger", null, () => NavigateToTag("finance")),
            ("Page", "\uE82D", "Classes & Faculty", "Academics, classes, capacity, schedules, and teaching faculty", null, () => NavigateToTag("academics")),
            ("Page", "\uE9F9", "Reports & Exports", "Regulatory CHED exports, financial audit packs, academic census & multi-campus reports", null, () => NavigateToTag("reports")),
            ("Page", "\uEA18", "Users & Access", "Administration, staff accounts, roles, 2FA, and active sessions", null, () => NavigateToTag("administration")),
            ("Page", "\uE77B", "My Profile, 2FA & Active Devices", "Edit profile, upload avatar, change password, setup TOTP 2FA & revoke devices", null, () => NavigateToTag("profile")),
            ("Page", "\uE713", "Settings", "Appearance, hardware, security, notifications, and server session", null, () => NavigateToTag("settings")),
        };

        var ctx = _session.Context;
        if (ctx is not null)
        {
            foreach (var school in ctx.AccessibleSchools)
            {
                if (school.Id == ctx.CurrentSchoolId)
                {
                    continue;
                }

                var capturedId = school.Id;
                list.Add((
                    "Context",
                    "\uE80F",
                    $"Switch Campus: {school.DisplayLabel}",
                    "Switch active workspace campus context",
                    null,
                    () => _ = _authService.SwitchContextAsync(schoolId: capturedId)));
            }

            if (ctx.IsHistoricalTerm)
            {
                var instSem = ctx.InstitutionSemester;
                var instYear = ctx.InstitutionSchoolYearStart;
                list.Add((
                    "Context",
                    "\uE787",
                    $"Return to Active Term (SY {instYear}–{instYear + 1})",
                    "Exit historical term mode and resume live operations",
                    null,
                    () => _ = _authService.SwitchContextAsync(semester: instSem, schoolYearStart: instYear)));
            }
        }

        return list;
    }

    private async Task RefreshWorkspaceNowAsync()
    {
        var ok = await _authService.RefreshBootstrapAsync();
        _quickSearchService.NotifyDataMutated(triggerBackgroundRefresh: true);
        if (ok)
        {
            StatusSyncText.Text = $"Synced {DateTime.Now:h:mm tt}";
            _feedback.ShowSuccess("Workspace Refreshed", "Live server context and sidebar counts are up to date.", durationMs: 2500);
        }
        else
        {
            StatusSyncText.Text = $"Sync failed {DateTime.Now:h:mm tt}";
            _feedback.ShowWarning("Refresh Failed", "Could not reach the KoAkademy server. Showing last known data.");
        }
    }

    private async Task TriggerManualUpdateCheckAsync()
    {
        using var progress = _feedback.BeginProgress("Checking for Updates", "Querying GitHub Releases...");
        var result = await _updateService.CheckForUpdatesAsync(includeSkipped: true);
        if (result.IsSuccess && result.IsUpdateAvailable && result.LatestRelease is not null)
        {
            _pendingUpdateRelease = result.LatestRelease;
            if (_isWorkstationLocked)
            {
                progress.CompleteSuccess("Update Available", $"Version {result.LatestRelease.VersionString} is ready. Unlock workstation to review and install.");
                return;
            }

            if (RootLayout.XamlRoot is not null)
            {
                progress.CompleteSuccess("Update Available", $"Version {result.LatestRelease.VersionString} is ready to install.");
                await ShowUpdateAvailableDialogAsync(result.LatestRelease);
            }
        }
        else if (result.IsSuccess)
        {
            var msg = $"{BrandConfig.AppName} v{result.CurrentVersion} is up to date.";
            progress.CompleteSuccess("You're Up to Date", msg);
            ShellInfoBar.Severity = InfoBarSeverity.Success;
            ShellInfoBar.Message = msg;
            ShellInfoBar.IsOpen = true;
        }
        else
        {
            progress.CompleteError("Update Check Failed", result.Message ?? "Could not reach GitHub Releases.");
        }
    }

    private bool _isExecutingQuickSearchItem;

    private void OpenQuickSearch()
    {
        if (!_session.IsAuthenticated)
        {
            return;
        }

        _isQuickSearchOpen = true;
        QuickSearchDismissLayer.Visibility = Visibility.Visible;
        QuickSearchDropdownPanel.Visibility = Visibility.Visible;

        var query = TitleBarSearchBox.Text.Trim();
        var isCommandMode = query.StartsWith('>');
        var effectiveQuery = isCommandMode ? query[1..].Trim() : query;
        if (isCommandMode)
        {
            QuickSearchProgressBar.Visibility = Visibility.Collapsed;
            _quickSearchItems = FilterStaticCommands(effectiveQuery, actionsOnly: true);
            RenderQuickSearchItems(effectiveQuery, isCommandMode: true);
            return;
        }

        // Paint immediately (<2ms) from local indexed cache + actions, then live-fetch only when needed
        var instantItems = BuildInstantCachedQuickSearchItems(effectiveQuery);
        var localMatches = FilterStaticCommands(effectiveQuery, actionsOnly: false);
        if (string.IsNullOrWhiteSpace(effectiveQuery))
        {
            instantItems.AddRange(localMatches.Take(6));
        }
        else
        {
            instantItems.AddRange(localMatches);
        }

        _quickSearchSourceBadge = instantItems.Any(x => IsRecordKind(x.Kind)) ? "Instant" : string.Empty;
        _quickSearchItems = instantItems;
        RenderQuickSearchItems(effectiveQuery, isCommandMode: false);
        _ = ExecuteQuickSearchAsync(query, immediate: true);
    }

    private static bool IsRecordKind(string kind) =>
        kind is "Student" or "Enrollment" or "Class" or "Faculty" or "User" or "Course" or "Subject";

    private List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> BuildInstantCachedQuickSearchItems(string query)
    {
        var entries = _quickSearchService.SearchLocal(query, maxTotal: 12);
        if (entries.Count > 0)
        {
            return MapSearchEntriesToQuickSearchItems(entries);
        }

        // Fallback to any direct in-memory page caches before first index warm finishes
        var list = new List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)>();
        var q = string.IsNullOrWhiteSpace(query) ? null : query;

        if (_studentService.TryGetCachedDirectoryWorkspace(out var cachedStudents, query: q, perPage: 10)
            && cachedStudents?.Data is { Count: > 0 } stuRows)
        {
            _quickSearchService.IngestStudents(stuRows);
            AppendStudentQuickSearchItems(list, stuRows);
        }

        if (_enrollmentService.TryGetCachedWorkspace(out var cachedEnrollments, query: q, perPage: 10)
            && cachedEnrollments?.Data is { Count: > 0 } enrRows)
        {
            _quickSearchService.IngestEnrollments(enrRows);
            AppendEnrollmentQuickSearchItems(list, enrRows);
        }

        if (_workspaceService.TryGetCachedClasses(out var cachedClasses, query: q)
            && cachedClasses is { Count: > 0 })
        {
            _quickSearchService.IngestClasses(cachedClasses);
            AppendClassQuickSearchItems(list, cachedClasses);
        }

        return list;
    }

    private List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> MapSearchEntriesToQuickSearchItems(
        List<GlobalSearchIndexEntry> entries)
    {
        var target = new List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)>(entries.Count);
        var studentIds = entries.Where(e => e.Kind == "Student").Select(e => e.Id).ToList();
        var enrollmentIds = entries.Where(e => e.Kind == "Enrollment").Select(e => e.Id).ToList();

        foreach (var entry in entries)
        {
            var captured = entry;
            switch (entry.Kind)
            {
                case "Student":
                    target.Add((
                        "Student",
                        "\uE77B",
                        captured.Title,
                        captured.Subtitle,
                        null,
                        () => OpenPageInTab("students", typeof(StudentDetailPage), new StudentDetailNavArgs(captured.Id, studentIds), captured.Title, "\uE77B")));
                    break;
                case "Enrollment":
                    target.Add((
                        "Enrollment",
                        "\uE7BE",
                        captured.Title,
                        captured.Subtitle,
                        null,
                        () => OpenPageInTab("enrollments", typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(captured.Id, enrollmentIds), captured.Title, "\uE7BE")));
                    break;
                case "Class":
                    target.Add((
                        "Class",
                        "\uE82D",
                        captured.Title,
                        captured.Subtitle,
                        null,
                        () => OpenPageInTab("academics", typeof(ClassDetailPage), new ClassDetailNavArgs(captured.Id, captured.PrimaryCode), captured.PrimaryCode, "\uE82D")));
                    break;
                case "Faculty":
                    target.Add((
                        "Faculty",
                        "\uE716",
                        captured.Title,
                        captured.Subtitle,
                        null,
                        () => OpenPageInTab("academics", typeof(AcademicsPage), new AcademicsNavArgs(captured.NavigationHint ?? captured.Title), captured.Title, "\uE716")));
                    break;
                case "User":
                    target.Add((
                        "User",
                        "\uEA18",
                        captured.Title,
                        captured.Subtitle,
                        null,
                        () => NavigateToTag("administration")));
                    break;
                case "Course":
                case "Subject":
                    target.Add((
                        captured.Kind,
                        "\uE82D",
                        captured.Title,
                        captured.Subtitle,
                        null,
                        () => OpenPageInTab("academics", typeof(AcademicsPage), new AcademicsNavArgs(captured.NavigationHint ?? captured.PrimaryCode), captured.PrimaryCode, "\uE82D")));
                    break;
            }
        }

        return target;
    }

    private void AppendStudentQuickSearchItems(
        List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> target,
        IEnumerable<StudentDirectoryItemDto> stuRows)
    {
        var list = stuRows.Take(5).ToList();
        var queueIds = list.Select(s => s.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        foreach (var s in list)
        {
            var capturedId = s.Id;
            var capturedName = string.IsNullOrWhiteSpace(s.FullName) ? (s.StudentId ?? "Student") : s.FullName;
            target.Add((
                "Student",
                "\uE77B",
                capturedName,
                $"{s.StudentId} · {s.Program} · {s.YearLevel} · {s.Status}",
                null,
                () => OpenPageInTab("students", typeof(StudentDetailPage), new StudentDetailNavArgs(capturedId, queueIds), capturedName, "\uE77B")));
        }
    }

    private void AppendEnrollmentQuickSearchItems(
        List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> target,
        IEnumerable<EnrollmentListItemDto> enrRows)
    {
        var list = enrRows.Take(4).ToList();
        var queueIds = list.Select(e => e.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        foreach (var enr in list)
        {
            var capturedId = enr.Id;
            var capturedName = string.IsNullOrWhiteSpace(enr.StudentName) ? $"Enrollment #{enr.Id}" : enr.StudentName;
            target.Add((
                "Enrollment",
                "\uE7BE",
                capturedName,
                $"{enr.StudentId} · {enr.Program} Yr {enr.YearLevel} · {enr.Status}",
                null,
                () => OpenPageInTab("enrollments", typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(capturedId, queueIds), capturedName, "\uE7BE")));
        }
    }

    private void AppendClassQuickSearchItems(
        List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> target,
        IEnumerable<ClassItemDto> classRows)
    {
        foreach (var c in classRows.Take(4))
        {
            var capturedId = c.Id;
            var capturedCode = c.SubjectCode ?? string.Empty;
            var capturedSection = c.Section ?? string.Empty;
            var capturedTabTitle = $"{c.SubjectCode} · {c.Section}";
            target.Add((
                "Class",
                "\uE82D",
                $"{c.SubjectCode} · {c.SubjectTitle}",
                $"{c.Subtitle} · {c.CapacityLabel} seats",
                null,
                () => OpenPageInTab("academics", typeof(ClassDetailPage), new ClassDetailNavArgs(capturedId, capturedCode, capturedSection), capturedTabTitle, "\uE82D")));
        }
    }

    private void CloseQuickSearch(bool clearText)
    {
        _quickSearchCts?.Cancel();
        _isQuickSearchOpen = false;
        QuickSearchProgressBar.Visibility = Visibility.Collapsed;
        QuickSearchListView.Opacity = 1.0;
        QuickSearchDismissLayer.Visibility = Visibility.Collapsed;
        QuickSearchDropdownPanel.Visibility = Visibility.Collapsed;
        if (clearText)
        {
            TitleBarSearchBox.Text = string.Empty;
        }
    }

    private List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> FilterStaticCommands(
        string query,
        bool actionsOnly = false)
    {
        var all = BuildStaticCommands();
        if (actionsOnly)
        {
            all = all.Where(c => c.Kind is "Action" or "Context").ToList();
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return all;
        }

        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return all.Where(c =>
        {
            foreach (var token in tokens)
            {
                var matched = c.Title.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || c.Subtitle.Contains(token, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(c.Shortcut) && c.Shortcut.Contains(token, StringComparison.OrdinalIgnoreCase));
                if (!matched)
                {
                    return false;
                }
            }
            return true;
        }).ToList();
    }

    private void TitleBarSearchBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (!_isQuickSearchOpen)
        {
            OpenQuickSearch();
        }
    }

    private async void TitleBarSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!_session.IsAuthenticated || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        if (!_isQuickSearchOpen)
        {
            OpenQuickSearch();
        }

        await ExecuteQuickSearchAsync(sender.Text.Trim(), immediate: false);
    }

    private async Task ExecuteQuickSearchAsync(string query, bool immediate)
    {
        _quickSearchCts?.Cancel();
        _quickSearchCts = new CancellationTokenSource();
        var ct = _quickSearchCts.Token;

        var isCommandMode = query.StartsWith('>');
        var effectiveQuery = isCommandMode ? query[1..].Trim() : query;
        var localMatches = FilterStaticCommands(effectiveQuery, actionsOnly: isCommandMode);

        if (isCommandMode)
        {
            QuickSearchProgressBar.Visibility = Visibility.Collapsed;
            _quickSearchSourceBadge = string.Empty;
            _quickSearchItems = localMatches;
            RenderQuickSearchItems(effectiveQuery, isCommandMode: true);
            QuickSearchListView.Opacity = 1.0;
            return;
        }

        // Phase 1 (0-2ms): Paint instant ranked local index + matching actions immediately on every keystroke!
        var instantCombined = BuildInstantCachedQuickSearchItems(effectiveQuery);
        if (string.IsNullOrWhiteSpace(effectiveQuery))
        {
            instantCombined.AddRange(localMatches.Take(6));
        }
        else
        {
            instantCombined.AddRange(localMatches);
        }

        _quickSearchSourceBadge = instantCombined.Any(x => IsRecordKind(x.Kind)) ? "Instant" : string.Empty;
        _quickSearchItems = instantCombined;
        RenderQuickSearchItems(effectiveQuery, isCommandMode: false);
        QuickSearchListView.Opacity = 1.0;

        // Avoid hitting the network for empty or 1-character queries (matching GlobalSearchService::MIN_QUERY_LENGTH = 2)
        if (effectiveQuery.Length < 2)
        {
            QuickSearchProgressBar.Visibility = Visibility.Collapsed;
            if (effectiveQuery.Length == 0 && _quickSearchService.CurrentIndexedCount == 0)
            {
                // First-time cold empty box: warm index once silently and re-paint if still open
                _ = Task.Run(async () =>
                {
                    await _quickSearchService.WarmIndexAsync(force: false);
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isQuickSearchOpen && string.IsNullOrWhiteSpace(TitleBarSearchBox.Text.Trim()))
                        {
                            var refreshed = BuildInstantCachedQuickSearchItems(string.Empty);
                            refreshed.AddRange(FilterStaticCommands(string.Empty, actionsOnly: false).Take(6));
                            _quickSearchSourceBadge = refreshed.Any(x => IsRecordKind(x.Kind)) ? "Instant" : string.Empty;
                            _quickSearchItems = refreshed;
                            RenderQuickSearchItems(string.Empty, isCommandMode: false);
                        }
                    });
                });
            }
            return;
        }

        // Phase 2 (Live Scout / Meilisearch or lightweight parallel fallback to catch brand-new records)
        QuickSearchProgressBar.Visibility = Visibility.Visible;

        try
        {
            if (!immediate)
            {
                await Task.Delay(120, ct);
            }

            var liveResult = await _quickSearchService.SearchLiveAsync(effectiveQuery, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var combined = MapSearchEntriesToQuickSearchItems(liveResult.Entries);
            combined.AddRange(localMatches);

            var sameOrder = AreQuickSearchListsEquivalent(_quickSearchItems, combined);
            _quickSearchSourceBadge = liveResult.SourceLabel;
            _quickSearchItems = combined;
            if (sameOrder)
            {
                UpdateQuickSearchHeaderCounts(isCommandMode: false);
            }
            else
            {
                RenderQuickSearchItems(effectiveQuery, isCommandMode: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Instant local results are already displayed; keep them intact on transient network errors.
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                QuickSearchProgressBar.Visibility = Visibility.Collapsed;
                QuickSearchListView.Opacity = 1.0;
            }
        }
    }

    private static bool AreQuickSearchListsEquivalent(
        List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> a,
        List<(string Kind, string Glyph, string Title, string Subtitle, string? Shortcut, Action Execute)> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Kind, b[i].Kind, StringComparison.Ordinal)
                || !string.Equals(a[i].Title, b[i].Title, StringComparison.Ordinal)
                || !string.Equals(a[i].Subtitle, b[i].Subtitle, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void UpdateQuickSearchHeaderCounts(bool isCommandMode)
    {
        QuickSearchHeaderText.Text = isCommandMode
            ? "Command Mode ('>') · Actions & campus/term"
            : "Records & Quick Jump · '>' for commands · Enter to open";

        var liveCount = _quickSearchItems.Count(x => IsRecordKind(x.Kind));
        var badgeSuffix = !isCommandMode && !string.IsNullOrWhiteSpace(_quickSearchSourceBadge)
            ? $" · {_quickSearchSourceBadge}"
            : string.Empty;
        QuickSearchCountText.Text = isCommandMode
            ? $"{_quickSearchItems.Count} commands"
            : (liveCount > 0
                ? $"{liveCount} records · {_quickSearchItems.Count} total{badgeSuffix}"
                : $"{_quickSearchItems.Count} {(_quickSearchItems.Count == 1 ? "result" : "results")}");
    }

    private void RenderQuickSearchItems(string query, bool isCommandMode = false)
    {
        QuickSearchListView.Items.Clear();
        UpdateQuickSearchHeaderCounts(isCommandMode);

        if (_quickSearchItems.Count == 0)
        {
            QuickSearchListView.Items.Add(new TextBlock
            {
                Text = $"No matches found for \"{query}\".",
                Margin = new Thickness(10, 14, 10, 14),
                FontSize = 12.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        for (var i = 0; i < _quickSearchItems.Count; i++)
        {
            var item = _quickSearchItems[i];
            var row = new Grid
            {
                ColumnSpacing = 10,
                Padding = new Thickness(2, 5, 4, 5),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Tag = i,
            };
            var capturedIndex = i;
            row.Tapped += (_, tappedArgs) =>
            {
                tappedArgs.Handled = true;
                InvokeQuickSearchItem(capturedIndex);
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var tile = EnterpriseVisualHelper.CreateCategoryTile(
                RootLayout,
                item.Glyph,
                "KoSurfaceSubtleBrush",
                "TextFillColorPrimaryBrush",
                size: 30);

            var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(RootLayout, item.Title, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
            textStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(RootLayout, item.Subtitle, query, fontSize: 11.5, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush"));

            var rightBadges = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (!string.IsNullOrWhiteSpace(item.Shortcut))
            {
                rightBadges.Children.Add(new Border
                {
                    Padding = new Thickness(6, 2, 6, 2),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = item.Shortcut,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                        FontSize = 10,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    },
                });
            }

            rightBadges.Children.Add(new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = item.Kind,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                },
            });

            Grid.SetColumn(tile, 0);
            Grid.SetColumn(textStack, 1);
            Grid.SetColumn(rightBadges, 2);
            row.Children.Add(tile);
            row.Children.Add(textStack);
            row.Children.Add(rightBadges);

            QuickSearchListView.Items.Add(row);
        }

        if (_quickSearchItems.Count > 0)
        {
            QuickSearchListView.SelectedIndex = 0;
        }
    }

    private void InvokeQuickSearchItem(int idx)
    {
        if (_isExecutingQuickSearchItem || idx < 0 || idx >= _quickSearchItems.Count)
        {
            return;
        }

        _isExecutingQuickSearchItem = true;
        var action = _quickSearchItems[idx].Execute;
        CloseQuickSearch(clearText: true);
        DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                action();
            }
            finally
            {
                _isExecutingQuickSearchItem = false;
            }
        });
    }

    private void TitleBarSearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!_isQuickSearchOpen || _quickSearchItems.Count == 0)
        {
            return;
        }

        var idx = QuickSearchListView.SelectedIndex >= 0 && QuickSearchListView.SelectedIndex < _quickSearchItems.Count
            ? QuickSearchListView.SelectedIndex
            : 0;

        InvokeQuickSearchItem(idx);
    }

    private void TitleBarSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_isQuickSearchOpen)
        {
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            CloseQuickSearch(clearText: false);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Down && _quickSearchItems.Count > 0)
        {
            var next = Math.Min(_quickSearchItems.Count - 1, QuickSearchListView.SelectedIndex + 1);
            QuickSearchListView.SelectedIndex = next;
            QuickSearchListView.ScrollIntoView(QuickSearchListView.Items[next]);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Up && _quickSearchItems.Count > 0)
        {
            var prev = Math.Max(0, QuickSearchListView.SelectedIndex - 1);
            QuickSearchListView.SelectedIndex = prev;
            QuickSearchListView.ScrollIntoView(QuickSearchListView.Items[prev]);
            e.Handled = true;
        }
    }

    private void QuickSearchListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FrameworkElement fe && fe.Tag is int idx)
        {
            InvokeQuickSearchItem(idx);
        }
    }

    private void QuickSearchDismissLayer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        CloseQuickSearch(clearText: false);
    }
}
