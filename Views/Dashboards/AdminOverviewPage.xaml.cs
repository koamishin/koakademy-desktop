using System.Globalization;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Common.Charts;
using KoAkademyDesktop.Views.Enrollments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.System;
using Windows.UI;
using Windows.UI.Text;

namespace KoAkademyDesktop.Views.Dashboards;

public sealed partial class AdminOverviewPage : Page
{
    private readonly AppSessionContext _session;
    private readonly AuthSessionService _authService;
    private readonly AdminDashboardService _dashboardService;
    private readonly EnrollmentManagementService _enrollmentService;
    private readonly DesktopDocumentService _documentService;
    private readonly AppFeedbackService _feedback;

    private static readonly FontFamily DisplayFont = new("Segoe UI Variable Display");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    private List<DeskOptionDto> _availableDesks = [];
    private string _activeDeskId = "executive";
    private string _activeRange = "30d";
    private bool _hasInitializedDesk;

    private DeskPayloadDto? _activeDeskPayload;
    private TransactionAnalyticsDataDto? _activeFinanceAnalytics;
    private DashboardEcosystemHealthDto? _activeEcosystemHealth;
    private EnrollmentWorkspaceEnvelope? _enrollmentWorkspace;

    private string _revenueMixTab = "methods";
    private string _registrarMixTab = "program";
    private int _executiveTrendIndex = -1;

    private int _loadVersion;
    private bool _suppressDeskSelection;
    private bool _suppressRangeSelection;
    private bool _isLoaded;
    private bool _isDialogOpen;
    private CancellationTokenSource? _loadCts;

    private sealed record DeskActionDescriptor(
        string Glyph,
        string Label,
        string? RouteTag,
        string? SpecialAction = null);

    public AdminOverviewPage()
    {
        InitializeComponent();

        _session = App.Services.GetRequiredService<AppSessionContext>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _dashboardService = App.Services.GetRequiredService<AdminDashboardService>();
        _enrollmentService = App.Services.GetRequiredService<EnrollmentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        Loaded += AdminOverviewPage_Loaded;
        Unloaded += AdminOverviewPage_Unloaded;
        ActualThemeChanged += AdminOverviewPage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private Style? StyleOf(string key) =>
        Application.Current.Resources.TryGetValue(key, out var val) && val is Style s ? s : null;

    // --- Lifecycle ---

    private async void AdminOverviewPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _session.ContextChanged += Session_ContextChanged;

        SyncRangeSelectorSelection();
        await InitializeDesksAndLoadAsync();
    }

    private void AdminOverviewPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _session.ContextChanged -= Session_ContextChanged;
        CancelPendingLoad();
        StopItAutoRefresh();
    }

    private void AdminOverviewPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!_isLoaded || App.Services.GetRequiredService<ThemeService>().IsRefreshingTheme)
        {
            return;
        }

        RenderActiveDesk();
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        if (!_isLoaded || _session.ConnectionState == ConnectionState.Offline)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(async () =>
        {
            if (!_isLoaded)
            {
                return;
            }

            await InitializeDesksAndLoadAsync();
        });
    }

    private void CancelPendingLoad()
    {
        try
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _loadCts = null;
        }
    }

    // --- Desk Catalog & Data Orchestration ---

    private async Task InitializeDesksAndLoadAsync()
    {
        var desks = _session.Desks;
        if (desks.Count == 0)
        {
            var catalogRes = await _dashboardService.GetDeskCatalogAsync();
            if (!_isLoaded)
            {
                return;
            }

            if (catalogRes.IsSuccess && catalogRes.Data?.Desks is { Count: > 0 })
            {
                desks = catalogRes.Data.Desks;
            }
        }

        if (desks.Count == 0)
        {
            desks =
            [
                new DeskOptionDto("executive", "Executive Desk", "Institutional enrollment, tuition collection, and campus health", null),
            ];
        }

        _availableDesks = [.. desks];

        var preferred = _hasInitializedDesk ? _activeDeskId : null;
        _activeDeskId = DashboardDeskHelper.ResolveInitialDeskId(
            _availableDesks,
            preferred,
            _session.DefaultDeskId,
            _session.User?.Role);
        _hasInitializedDesk = true;

        BuildDeskSelectorBar();
        RenderHeader();
        await LoadActiveDeskAsync();
    }

    private void BuildDeskSelectorBar()
    {
        _suppressDeskSelection = true;
        try
        {
            DeskSelectorBar.Items.Clear();
            SelectorBarItem? selectedItem = null;

            foreach (var desk in _availableDesks)
            {
                var (glyph, conciseLabel) = ResolveDeskTabMeta(desk);
                var item = new SelectorBarItem
                {
                    Tag = desk.Id,
                    Text = conciseLabel,
                    Icon = new FontIcon
                    {
                        Glyph = glyph,
                        FontSize = 13,
                    },
                };

                if (!string.IsNullOrWhiteSpace(desk.Description))
                {
                    ToolTipService.SetToolTip(item, desk.Description);
                }

                if (string.Equals(desk.Id, _activeDeskId, StringComparison.OrdinalIgnoreCase))
                {
                    item.IsSelected = true;
                    selectedItem = item;
                }

                DeskSelectorBar.Items.Add(item);
            }

            if (selectedItem is null && DeskSelectorBar.Items.Count > 0)
            {
                selectedItem = DeskSelectorBar.Items[0];
                selectedItem.IsSelected = true;
                _activeDeskId = selectedItem.Tag as string ?? "executive";
            }

            DeskSelectorBar.SelectedItem = selectedItem;
        }
        finally
        {
            _suppressDeskSelection = false;
        }
    }

    private async Task LoadActiveDeskAsync()
    {
        CancelPendingLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;
        var version = Interlocked.Increment(ref _loadVersion);

        var deskId = _activeDeskId;
        var range = _activeRange;

        RenderHeader();
        SetLoadingStatus(true);
        WorkspaceNoticeBar.IsOpen = false;

        try
        {
            var deskTask = _dashboardService.GetDeskPayloadAsync(deskId, range, ct);

            Task<ApiResult<TransactionAnalyticsDataDto>>? financeTask =
                string.Equals(deskId, "accounting", StringComparison.OrdinalIgnoreCase)
                    ? _dashboardService.GetTransactionAnalyticsAsync(range, ct)
                    : null;

            Task<ApiResult<EnrollmentWorkspaceEnvelope>>? enrollmentTask =
                string.Equals(deskId, "registrar", StringComparison.OrdinalIgnoreCase)
                || string.Equals(deskId, "executive", StringComparison.OrdinalIgnoreCase)
                    ? _enrollmentService.GetWorkspaceAsync(status: "all")
                    : null;

            var tasks = new List<Task> { deskTask };
            if (financeTask is not null) tasks.Add(financeTask);
            if (enrollmentTask is not null) tasks.Add(enrollmentTask);

            await Task.WhenAll(tasks);

            if (version != _loadVersion || !_isLoaded || ct.IsCancellationRequested)
            {
                return;
            }

            var deskRes = deskTask.Result;
            var financeRes = financeTask?.Result;
            var enrollmentRes = enrollmentTask?.Result;

            var payload = deskRes.IsSuccess ? deskRes.Data : null;
            var ecosystemHealth = payload?.EcosystemHealth;

            if (string.Equals(deskId, "it-admin", StringComparison.OrdinalIgnoreCase))
            {
                if (ecosystemHealth is null)
                {
                    var monRes = await _dashboardService.GetMonitoringOverviewAsync(ct);
                    if (version != _loadVersion || !_isLoaded || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    if (monRes.IsSuccess && monRes.Data is not null)
                    {
                        ecosystemHealth = monRes.Data;
                        if (payload is not null)
                        {
                            payload = payload with { EcosystemHealth = ecosystemHealth };
                        }
                    }
                }
                else if (ecosystemHealth.OnlineUsers is null || ecosystemHealth.PlatformTrend7d is null)
                {
                    ecosystemHealth = await _dashboardService.EnrichWithPresenceIfNeededAsync(ecosystemHealth, ct);
                    if (version != _loadVersion || !_isLoaded || ct.IsCancellationRequested)
                    {
                        return;
                    }

                    if (payload is not null)
                    {
                        payload = payload with { EcosystemHealth = ecosystemHealth };
                    }
                }
            }

            _activeDeskPayload = payload;
            _activeFinanceAnalytics = financeRes is { IsSuccess: true } ? financeRes.Data : null;
            _activeEcosystemHealth = ecosystemHealth;
            if (enrollmentRes is { IsSuccess: true })
            {
                _enrollmentWorkspace = enrollmentRes.Data;
            }

            _executiveTrendIndex = -1;

            if (!deskRes.IsSuccess)
            {
                WorkspaceNoticeBar.Severity = InfoBarSeverity.Warning;
                WorkspaceNoticeBar.Title = "Partial Dashboard Sync";
                WorkspaceNoticeBar.Message = deskRes.ErrorMessage ?? "Could not load the latest desk metrics from the server.";
                WorkspaceNoticeBar.IsOpen = true;
            }
            else if (_session.ConnectionState == ConnectionState.Offline)
            {
                WorkspaceNoticeBar.Severity = InfoBarSeverity.Informational;
                WorkspaceNoticeBar.Title = "Offline Cache Active";
                WorkspaceNoticeBar.Message = _session.StatusMessage;
                WorkspaceNoticeBar.IsOpen = true;
            }

            RenderActiveDesk();
            SetLoadingStatus(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer desk/range switch or page unload
        }
        catch (Exception ex)
        {
            if (version != _loadVersion || !_isLoaded)
            {
                return;
            }

            SetLoadingStatus(false);
            WorkspaceNoticeBar.Severity = InfoBarSeverity.Warning;
            WorkspaceNoticeBar.Title = "Dashboard Refresh Issue";
            WorkspaceNoticeBar.Message = $"Could not complete dashboard sync: {ex.Message}";
            WorkspaceNoticeBar.IsOpen = true;
        }
    }

    // --- Header & Status Chrome ---

    private void RenderHeader()
    {
        var user = _session.User;
        var firstName = ExtractFirstName(user?.Name);
        var greeting = DateTime.Now.Hour switch
        {
            < 12 => "Good morning",
            < 18 => "Good afternoon",
            _ => "Good evening",
        };

        GreetingText.Text = string.IsNullOrWhiteSpace(firstName) ? greeting : $"{greeting}, {firstName}";
        RoleLabelText.Text = string.IsNullOrWhiteSpace(user?.RoleLabel) ? "Administrator" : user.RoleLabel;

        var deskMeta = _availableDesks.FirstOrDefault(d => string.Equals(d.Id, _activeDeskId, StringComparison.OrdinalIgnoreCase));
        var deskDesc = IsItMonitorDeskActive
            ? "Live Server Telemetry · Multi-Platform Fleet Presence & Operations Console"
            : (!string.IsNullOrWhiteSpace(_activeDeskPayload?.Description)
                ? _activeDeskPayload.Description
                : deskMeta?.Description);

        var subtitleParts = new List<string>
        {
            _session.ActiveSchoolDisplay,
            _session.ActiveTermDisplay,
        };
        if (!string.IsNullOrWhiteSpace(deskDesc))
        {
            subtitleParts.Add(deskDesc);
        }

        ContextSubtitleText.Text = string.Join(" · ", subtitleParts);

        var primaryCta = ResolvePrimaryCta(_activeDeskId);
        PrimaryDeskActionIcon.Glyph = primaryCta.Glyph;
        PrimaryDeskActionText.Text = primaryCta.Label;
        ToolTipService.SetToolTip(PrimaryDeskActionButton, primaryCta.Label);
    }

    private void SetLoadingStatus(bool isLoading)
    {
        DeskLoadingRing.IsActive = isLoading;
        DeskLoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        DeskSyncStatusDot.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;

        if (isLoading)
        {
            DeskSyncStatusText.Text = $"Syncing · {FormatRangeBadge(_activeRange)}";
            return;
        }

        var rangeBadge = FormatRangeBadge(_activeRange);

        if (_session.ConnectionState == ConnectionState.Offline)
        {
            DeskSyncStatusDot.Fill = BrushOf("KoWarningBrush");
            DeskSyncStatusText.Text = $"Offline cache · {rangeBadge}";
            return;
        }

        if (_activeEcosystemHealth is { OnlineTotal: > 0 } health)
        {
            DeskSyncStatusDot.Fill = BrushOf("KoSuccessBrush");
            DeskSyncStatusText.Text = $"{health.OnlineTotal:N0} online · {rangeBadge}";
            return;
        }

        DeskSyncStatusDot.Fill = BrushOf(_session.IsDemoPreview ? "KoInfoBrush" : "KoSuccessBrush");
        DeskSyncStatusText.Text = _session.IsDemoPreview
            ? $"Preview · {rangeBadge}"
            : $"Synced · {rangeBadge}";
    }

    private void SyncRangeSelectorSelection()
    {
        _suppressRangeSelection = true;
        try
        {
            foreach (var obj in TimeRangeComboBox.Items)
            {
                if (obj is ComboBoxItem cbi && string.Equals(cbi.Tag as string, _activeRange, StringComparison.OrdinalIgnoreCase))
                {
                    TimeRangeComboBox.SelectedItem = cbi;
                    return;
                }
            }

            if (TimeRangeComboBox.Items.Count > 1)
            {
                TimeRangeComboBox.SelectedIndex = 1;
            }
        }
        finally
        {
            _suppressRangeSelection = false;
        }
    }

    // --- 4-Layer Dynamic Workspace Renderer ---

    private void RenderActiveDesk()
    {
        RenderHeader();

        var payload = _activeDeskPayload;
        ExportSnapshotButton.IsEnabled = payload is not null;

        if (IsItMonitorDeskActive)
        {
            KpiStripGrid.Visibility = Visibility.Collapsed;
            VisualAnalyticsGrid.Visibility = Visibility.Collapsed;
            OperationsGrid.Visibility = Visibility.Collapsed;
            QuickActionsCard.Visibility = Visibility.Collapsed;
            ItMonitorWorkspaceHost.Visibility = Visibility.Visible;

            RenderItMonitorWorkspace(payload);
            StartItAutoRefreshIfNeeded();
            return;
        }

        StopItAutoRefresh();
        ItMonitorWorkspaceHost.Visibility = Visibility.Collapsed;
        KpiStripGrid.Visibility = Visibility.Visible;
        VisualAnalyticsGrid.Visibility = Visibility.Visible;
        OperationsGrid.Visibility = Visibility.Visible;
        QuickActionsCard.Visibility = Visibility.Visible;

        RenderKpiStrip(payload);
        RenderVisualAnalytics(payload);
        RenderOperationsRow(payload);
        RenderQuickActions();
    }

    // --- Layer 1: Dynamic KPI Pulse Strip ---

    private void RenderKpiStrip(DeskPayloadDto? payload)
    {
        KpiStripGrid.Children.Clear();
        KpiStripGrid.ColumnDefinitions.Clear();

        var kpis = payload?.Kpis is { Count: > 0 }
            ? payload.Kpis.Take(4).ToList()
            : BuildFallbackKpis();

        var colCount = Math.Max(1, kpis.Count);
        for (var i = 0; i < colCount; i++)
        {
            KpiStripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        for (var i = 0; i < kpis.Count; i++)
        {
            var card = BuildKpiCard(kpis[i]);
            Grid.SetColumn(card, i);
            KpiStripGrid.Children.Add(card);
        }
    }

    private Border BuildKpiCard(DashboardKpiDto kpi)
    {
        var card = CreateCardBorder(new Thickness(16, 13, 16, 13));
        var root = new StackPanel { Spacing = 4 };

        // Top row: Eyebrow + Optional Delta Pill
        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var eyebrow = new TextBlock
        {
            Text = kpi.Label.ToUpperInvariant(),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 55,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(eyebrow, 0);
        topRow.Children.Add(eyebrow);

        if (kpi.DeltaPercent is double delta && double.IsFinite(delta))
        {
            var isPositive = delta >= 0;
            var fgKey = isPositive ? "KoSuccessBrush" : "KoWarningBrush";
            var bgKey = isPositive ? "KoSuccessSoftBrush" : "KoWarningSoftBrush";
            var sign = delta > 0 ? "+" : string.Empty;

            var deltaPill = new Border
            {
                Padding = new Thickness(6, 1, 6, 2),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf(bgKey),
                VerticalAlignment = VerticalAlignment.Center,
                Child = CreateTabularText(
                    $"{sign}{delta.ToString("F1", CultureInfo.InvariantCulture)}%",
                    10.5,
                    BrushOf(fgKey),
                    FontWeights.SemiBold),
            };
            Grid.SetColumn(deltaPill, 1);
            topRow.Children.Add(deltaPill);
        }

        root.Children.Add(topRow);

        // Middle row: Tabular KPI Readout + Optional Inline Sparkline
        var midRow = new Grid { ColumnSpacing = 10 };
        midRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        midRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var displayValue = string.IsNullOrWhiteSpace(kpi.DisplayValue)
            ? DashboardDeskHelper.FormatCompactMetric(0, kpi.Format)
            : kpi.DisplayValue;

        var valueBrush = (kpi.Tone ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "danger" or "error" => BrushOf("KoDangerBrush"),
            "warning" => BrushOf("KoWarningBrush"),
            _ => BrushOf("TextFillColorPrimaryBrush"),
        };

        var valueTb = new TextBlock
        {
            Text = displayValue,
            FontFamily = DisplayFont,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Foreground = valueBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Typography.SetNumeralAlignment(valueTb, FontNumeralAlignment.Tabular);
        Grid.SetColumn(valueTb, 0);
        midRow.Children.Add(valueTb);

        if (kpi.Sparkline is { Count: >= 2 })
        {
            var sparkline = new KoSparklineControl
            {
                Width = 76,
                SparklineHeight = 26,
                VerticalAlignment = VerticalAlignment.Center,
            };
            sparkline.SetValues(kpi.Sparkline, ResolveSparklineTone(kpi.Tone));
            Grid.SetColumn(sparkline, 1);
            midRow.Children.Add(sparkline);
        }

        root.Children.Add(midRow);

        // Bottom caption
        var caption = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(kpi.Description) ? "Current reporting scope" : kpi.Description,
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        root.Children.Add(caption);

        card.Child = root;
        return card;
    }

    private List<DashboardKpiDto> BuildFallbackKpis()
    {
        var c = _session.SidebarCounts;
        return
        [
            new("Active Students", (c?.Students ?? 0).ToString("N0", CultureInfo.InvariantCulture), _session.ActiveSchoolDisplay, "accent", "number"),
            new("Term Enrollments", (c?.Enrollments ?? 0).ToString("N0", CultureInfo.InvariantCulture), _session.ActiveTermDisplay, "info", "number"),
            new("Active Classes", (c?.Classes ?? 0).ToString("N0", CultureInfo.InvariantCulture), $"{c?.Faculties ?? 0:N0} faculty", "neutral", "number"),
            new("Portal Accounts", (c?.Users ?? 0).ToString("N0", CultureInfo.InvariantCulture), $"{c?.Departments ?? 0:N0} departments", "neutral", "number"),
        ];
    }

    // --- Layer 2: Role-Specific Visual Analytics Row ---

    private void RenderVisualAnalytics(DeskPayloadDto? payload)
    {
        VisualLeftColumn.Children.Clear();
        VisualRightColumn.Children.Clear();

        if (payload is null)
        {
            VisualLeftColumn.Children.Add(BuildEmptyStateCard("VISUAL TELEMETRY", "Loading desk analytics…"));
            return;
        }

        switch (_activeDeskId.ToLowerInvariant())
        {
            case "executive":
                RenderExecutiveVisuals(payload);
                break;
            case "accounting":
                RenderAccountingVisuals(payload);
                break;
            case "registrar":
                RenderRegistrarVisuals(payload);
                break;
            case "academic":
                RenderAcademicVisuals(payload);
                break;
            case "it-admin":
                RenderItAdminVisuals(payload);
                break;
            case "student-affairs":
                RenderStudentAffairsVisuals(payload);
                break;
            case "hr":
                RenderHrVisuals(payload);
                break;
            default:
                RenderGenericDeskVisuals(payload);
                break;
        }
    }

    // 2.1 Executive Desk Visuals
    private void RenderExecutiveVisuals(DeskPayloadDto payload)
    {
        // Left 1: Enrollment & Collections Trend Card (defaults to Enrollment Trend if present)
        if (payload.Trends is { Count: > 0 } trends)
        {
            if (_executiveTrendIndex < 0 || _executiveTrendIndex >= trends.Count)
            {
                var enrollmentIdx = trends.FindIndex(t =>
                    t.Id.Contains("enrollment", StringComparison.OrdinalIgnoreCase)
                    || t.Title.Contains("enrollment", StringComparison.OrdinalIgnoreCase));
                _executiveTrendIndex = enrollmentIdx >= 0 ? enrollmentIdx : 0;
            }

            VisualLeftColumn.Children.Add(BuildExecutiveTrendCard(trends));
        }
        else
        {
            VisualLeftColumn.Children.Add(BuildEmptyStateCard("ENROLLMENT TREND", "No trend series available for the selected reporting window."));
        }

        // Left 2: Multi-Campus Rollup (only when > 1 school)
        if (payload.MultiCampus is { Count: > 1 } campuses)
        {
            VisualLeftColumn.Children.Add(BuildMultiCampusCard(campuses));
        }

        // Right 1: Tuition Collection Rate (KoRingGaugeControl + Finance breakdown + Prior Arrears callout)
        if (payload.FinanceSnapshot is not null)
        {
            VisualRightColumn.Children.Add(BuildCollectionRateCard(payload.FinanceSnapshot, showDetailedSplit: false));
        }
        else
        {
            VisualRightColumn.Children.Add(BuildCampusOperationsSummaryCard());
        }

        // Right 2: Student Demographics / Program Mix
        if (payload.Demographics is { Count: > 0 })
        {
            var demoChart = new KoProportionBarControl { MaxLegendRows = 5 };
            demoChart.SetBreakdownItems(payload.Demographics, "number");
            VisualRightColumn.Children.Add(BuildCardWithHeader(
                "STUDENT DEMOGRAPHICS MIX",
                "Distribution across leading cohorts & programs",
                demoChart,
                rightMeta: $"{payload.Demographics.Sum(d => d.Count):N0} total"));
        }
    }

    private Border BuildExecutiveTrendCard(List<DashboardTrendDto> trends)
    {
        var activeTrend = trends[Math.Clamp(_executiveTrendIndex, 0, trends.Count - 1)];
        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 10 };

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 1 };
        titleStack.Children.Add(CreateEyebrow("INSTITUTIONAL TREND"));
        titleStack.Children.Add(new TextBlock
        {
            Text = activeTrend.Title,
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrWhiteSpace(activeTrend.Description))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = activeTrend.Description,
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        if (trends.Count > 1)
        {
            var pills = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Top,
            };
            for (var i = 0; i < Math.Min(trends.Count, 3); i++)
            {
                var idx = i;
                var label = ShortTrendLabel(trends[i].Title);
                var isSelected = idx == _executiveTrendIndex;
                pills.Children.Add(CreateMiniToggleButton(label, isSelected, () =>
                {
                    if (_executiveTrendIndex != idx)
                    {
                        _executiveTrendIndex = idx;
                        RenderVisualAnalytics(_activeDeskPayload);
                    }
                }));
            }
            Grid.SetColumn(pills, 1);
            header.Children.Add(pills);
        }

        stack.Children.Add(header);

        var fmt = activeTrend.Format ?? "number";
        var tone = string.Equals(fmt, "currency", StringComparison.OrdinalIgnoreCase) ? "success" : "accent";
        var chart = new KoTrendChartControl { ChartHeight = 168 };
        chart.SetPoints(activeTrend.Points, valueFormat: fmt, chartMode: "area", tone: tone);
        stack.Children.Add(chart);

        card.Child = stack;
        return card;
    }

    private Border BuildMultiCampusCard(List<DashboardCampusRowDto> campuses)
    {
        var maxEnroll = Math.Max(1, campuses.Max(c => c.Enrollments));
        var totalEnroll = campuses.Sum(c => c.Enrollments);
        var list = new StackPanel { Spacing = 9 };

        for (var i = 0; i < campuses.Count; i++)
        {
            var campus = campuses[i];
            var ratio = Math.Clamp((double)campus.Enrollments / maxEnroll, 0.08, 1.0);
            var share = totalEnroll > 0 ? (double)campus.Enrollments / totalEnroll * 100.0 : 0.0;

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var codeBadge = EnterpriseVisualHelper.CreateProgramBadge(this, string.IsNullOrWhiteSpace(campus.Code) ? $"#{campus.SchoolId}" : campus.Code);
            codeBadge.VerticalAlignment = VerticalAlignment.Center;

            var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock
            {
                Text = campus.Name,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            nameStack.Children.Add(new TextBlock
            {
                Text = $"{campus.Students:N0} students · {campus.Courses:N0} programs",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });

            var barGrid = new Grid { Height = 7, VerticalAlignment = VerticalAlignment.Center };
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ratio, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, 1.0 - ratio), GridUnitType.Star) });
            var track = new Border { CornerRadius = new CornerRadius(3.5), Background = BrushOf("KoSurfaceSubtleBrush") };
            Grid.SetColumnSpan(track, 2);
            var fill = new Border
            {
                CornerRadius = new CornerRadius(3.5),
                Background = BrushOf("KoBrandAccentBrush"),
                Opacity = Math.Max(0.42, 1.0 - (i * 0.18)),
            };
            Grid.SetColumn(fill, 0);
            barGrid.Children.Add(track);
            barGrid.Children.Add(fill);

            var statTb = CreateTabularText(
                $"{campus.Enrollments:N0} ({share:F0}%)",
                11.5,
                BrushOf("TextFillColorPrimaryBrush"),
                FontWeights.SemiBold);
            statTb.VerticalAlignment = VerticalAlignment.Center;
            statTb.HorizontalAlignment = HorizontalAlignment.Right;

            Grid.SetColumn(codeBadge, 0);
            Grid.SetColumn(nameStack, 1);
            Grid.SetColumn(barGrid, 2);
            Grid.SetColumn(statTb, 3);

            row.Children.Add(codeBadge);
            row.Children.Add(nameStack);
            row.Children.Add(barGrid);
            row.Children.Add(statTb);
            list.Children.Add(row);
        }

        return BuildCardWithHeader(
            "MULTI-CAMPUS ROLLUP",
            "Enrollment comparison across accessible campuses",
            list,
            rightMeta: $"{campuses.Count} campuses · {totalEnroll:N0} enrolled");
    }

    // 2.2 Accounting Desk Visuals
    private void RenderAccountingVisuals(DeskPayloadDto payload)
    {
        var tx = _activeFinanceAnalytics;

        // Left 1: Daily Collections Chart
        List<DashboardTrendPointDto> collectionPoints;
        string? chartSubtitle;
        if (tx?.DailySeries is { Count: > 0 })
        {
            collectionPoints = tx.DailySeries
                .Select(p => new DashboardTrendPointDto(p.Date, p.DisplayLabel, p.Amount, p.Count))
                .ToList();
            chartSubtitle = $"{tx.TotalCount:N0} posted receipts · avg {DashboardDeskHelper.FormatCompactMetric(tx.AverageTicket, "currency")}";
        }
        else if (payload.Trends is { Count: > 0 } && payload.Trends[0].Points is { Count: > 0 })
        {
            collectionPoints = payload.Trends[0].Points!;
            chartSubtitle = payload.Trends[0].Description;
        }
        else
        {
            collectionPoints = [];
            chartSubtitle = "Posted daily counter and electronic collections";
        }

        var chartMode = collectionPoints.Count <= 14 ? "bar" : "area";
        var collectionsChart = new KoTrendChartControl { ChartHeight = 166 };
        collectionsChart.SetPoints(collectionPoints, valueFormat: "currency", chartMode: chartMode, tone: "success");

        var rightSummary = tx is not null
            ? DashboardDeskHelper.FormatCompactMetric(tx.TotalVolume, "currency")
            : (payload.FinanceSnapshot is not null ? DashboardDeskHelper.FormatCompactMetric(payload.FinanceSnapshot.TotalRevenue, "currency") : null);

        VisualLeftColumn.Children.Add(BuildCardWithHeader(
            "DAILY COLLECTIONS",
            chartSubtitle,
            collectionsChart,
            rightMeta: rightSummary));

        // Left 2: 3-Way Revenue Mix Card (Payment Methods | Charge Categories | Origin Channels)
        VisualLeftColumn.Children.Add(BuildAccountingRevenueMixCard(tx, payload.Demographics));

        // Right 1: Collection Rate & Receivables Split
        if (payload.FinanceSnapshot is not null)
        {
            VisualRightColumn.Children.Add(BuildCollectionRateCard(payload.FinanceSnapshot, showDetailedSplit: true));
        }
        else if (tx is not null)
        {
            var finFallback = new DashboardFinanceSnapshotDto(
                TotalRevenue: tx.TotalVolume,
                TotalCollectibles: 0,
                TotalAssessed: tx.TotalVolume,
                CollectionRate: tx.TotalVolume > 0 ? 100.0 : 0.0,
                TodayCollection: tx.TodayVolume,
                TodayTransactions: tx.TodayCount);
            VisualRightColumn.Children.Add(BuildCollectionRateCard(finFallback, showDetailedSplit: true));
        }
    }

    private Border BuildAccountingRevenueMixCard(TransactionAnalyticsDataDto? tx, List<DashboardBreakdownItemDto>? fallbackDemographics)
    {
        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 12 };

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 1 };
        titleStack.Children.Add(CreateEyebrow("3-WAY REVENUE MIX"));
        titleStack.Children.Add(new TextBlock
        {
            Text = _revenueMixTab switch
            {
                "categories" => "Collections by Charge Category",
                "origins" => "Collections by Origin Channel",
                _ => "Collections by Payment Method",
            },
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        });
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        var tabStrip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        tabStrip.Children.Add(CreateMiniToggleButton("Payment Methods", _revenueMixTab == "methods", () =>
        {
            _revenueMixTab = "methods";
            RenderVisualAnalytics(_activeDeskPayload);
        }));
        tabStrip.Children.Add(CreateMiniToggleButton("Charge Categories", _revenueMixTab == "categories", () =>
        {
            _revenueMixTab = "categories";
            RenderVisualAnalytics(_activeDeskPayload);
        }));
        tabStrip.Children.Add(CreateMiniToggleButton("Origin Channels", _revenueMixTab == "origins", () =>
        {
            _revenueMixTab = "origins";
            RenderVisualAnalytics(_activeDeskPayload);
        }));
        Grid.SetColumn(tabStrip, 1);
        header.Children.Add(tabStrip);
        stack.Children.Add(header);

        var mixChart = new KoProportionBarControl
        {
            MaxLegendRows = 6,
            EmptyMessage = "No breakdown entries recorded in this time window.",
        };

        if (tx is not null)
        {
            switch (_revenueMixTab)
            {
                case "categories":
                    mixChart.SetTransactionItems(tx.Categories, "currency");
                    break;
                case "origins":
                    mixChart.SetTransactionItems(tx.Origins, "currency");
                    break;
                default:
                    mixChart.SetTransactionMethods(tx.Methods);
                    break;
            }
        }
        else if (fallbackDemographics is { Count: > 0 })
        {
            mixChart.SetBreakdownItems(fallbackDemographics, "currency");
        }
        else
        {
            mixChart.SetSegments(Array.Empty<KoProportionSegment>());
        }

        stack.Children.Add(mixChart);
        card.Child = stack;
        return card;
    }

    private Border BuildCollectionRateCard(DashboardFinanceSnapshotDto fin, bool showDetailedSplit)
    {
        var body = new StackPanel { Spacing = 12 };

        var gaugeTone = fin.CollectionRate >= 80 ? "success" : (fin.CollectionRate >= 60 ? "accent" : "warning");
        var gauge = new KoRingGaugeControl { RingSize = 104, StrokeThickness = 8.5 };
        gauge.SetValue(
            fin.CollectionRate,
            title: "Collection Rate",
            subtitle: $"{DashboardDeskHelper.FormatCompactMetric(fin.TotalRevenue, "currency")} of {DashboardDeskHelper.FormatCompactMetric(fin.TotalAssessed, "currency")}",
            tone: gaugeTone);
        body.Children.Add(gauge);

        var rows = new StackPanel { Spacing = 0 };
        rows.Children.Add(CreateMetricRow("Collected", DashboardDeskHelper.FormatCompactMetric(fin.TotalRevenue, "currency"), "KoSuccessBrush", hasDivider: true));
        rows.Children.Add(CreateMetricRow(showDetailedSplit ? "Current Term Due" : "Total Assessed",
            DashboardDeskHelper.FormatCompactMetric(showDetailedSplit ? fin.TotalCollectibles : fin.TotalAssessed, "currency"),
            null,
            hasDivider: true));

        if (!showDetailedSplit && fin.TotalCollectibles > 0)
        {
            rows.Children.Add(CreateMetricRow("Outstanding Balance", DashboardDeskHelper.FormatCompactMetric(fin.TotalCollectibles, "currency"), "KoWarningBrush", hasDivider: true));
        }

        if (showDetailedSplit)
        {
            rows.Children.Add(CreateMetricRow(
                "Prior Semester Arrears",
                fin.PriorArrearsCount > 0
                    ? $"{DashboardDeskHelper.FormatCompactMetric(fin.PriorArrearsTotal, "currency")} ({fin.PriorArrearsCount:N0})"
                    : DashboardDeskHelper.FormatCompactMetric(fin.PriorArrearsTotal, "currency"),
                fin.PriorArrearsTotal > 0 ? "KoDangerBrush" : null,
                hasDivider: true));

            rows.Children.Add(CreateMetricRow(
                "Pending Tuition Requests",
                fin.PendingTuitionRequestsCount.ToString("N0", CultureInfo.InvariantCulture),
                fin.PendingTuitionRequestsCount > 0 ? "KoWarningBrush" : "KoSuccessBrush",
                hasDivider: true));
        }

        rows.Children.Add(CreateMetricRow(
            "Today's Postings",
            $"{DashboardDeskHelper.FormatCompactMetric(fin.TodayCollection, "currency")} · {fin.TodayTransactions:N0} ORs",
            null,
            hasDivider: false));

        body.Children.Add(rows);

        if (!showDetailedSplit && fin.PriorArrearsTotal > 0)
        {
            var arrearsBanner = new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoWarningSoftBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var arrearsGrid = new Grid { ColumnSpacing = 8 };
            arrearsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            arrearsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var lbl = new TextBlock
            {
                Text = $"Prior Arrears ({fin.PriorArrearsCount:N0} accounts)",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("KoWarningBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var amt = CreateTabularText(
                DashboardDeskHelper.FormatCompactMetric(fin.PriorArrearsTotal, "currency"),
                11.5,
                BrushOf("KoWarningBrush"),
                FontWeights.SemiBold);
            amt.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(amt, 1);
            arrearsGrid.Children.Add(lbl);
            arrearsGrid.Children.Add(amt);
            arrearsBanner.Child = arrearsGrid;
            body.Children.Add(arrearsBanner);
        }

        return BuildCardWithHeader(
            showDetailedSplit ? "COLLECTION RATE & RECEIVABLES SPLIT" : "TUITION COLLECTION RATE",
            fin.FullyPaidCount > 0 || fin.OutstandingCount > 0
                ? $"{fin.FullyPaidCount:N0} settled · {fin.OutstandingCount:N0} with balance"
                : null,
            body,
            actionLabel: showDetailedSplit ? "Open Finance" : null,
            actionCallback: showDetailedSplit ? () => NavigateToRoute("finance") : null);
    }

    // 2.3 Registrar Desk Visuals
    private void RenderRegistrarVisuals(DeskPayloadDto payload)
    {
        // Left 1: Applications & Enrollment Velocity
        if (payload.Trends is { Count: > 0 } && payload.Trends[0].Points is { Count: > 0 })
        {
            var tr = payload.Trends[0];
            var chart = new KoTrendChartControl { ChartHeight = 156 };
            chart.SetPoints(tr.Points, valueFormat: tr.Format ?? "number", chartMode: "area", tone: "accent");
            VisualLeftColumn.Children.Add(BuildCardWithHeader(
                "APPLICATIONS & ENROLLMENT VELOCITY",
                tr.Description ?? tr.Title,
                chart,
                actionLabel: "Open Pipeline",
                actionCallback: () => NavigateToRoute("enrollments")));
        }

        // Left 2: Interactive Enrollment Pipeline Funnel
        VisualLeftColumn.Children.Add(BuildEnrollmentPipelineFunnelCard());

        // Left 3: Program & Student Type Mix
        VisualLeftColumn.Children.Add(BuildRegistrarMixCard(payload.Demographics));

        // Right 1: CHED Data Quality Health
        if (payload.DataQuality is not null)
        {
            VisualRightColumn.Children.Add(BuildDataQualityCard(payload.DataQuality));
        }
        else
        {
            VisualRightColumn.Children.Add(BuildCampusOperationsSummaryCard());
        }

        // Right 2: Grade Release / Registrar Quick Snapshot
        if (payload.GradeRelease is not null)
        {
            VisualRightColumn.Children.Add(BuildCompactGradeSnapshotCard(payload.GradeRelease));
        }
    }

    private Border BuildEnrollmentPipelineFunnelCard()
    {
        var activeItems = (_enrollmentWorkspace?.Data ?? [])
            .Where(i => !i.IsCancelled && !i.IsTrashed)
            .ToList();
        var analytics = _enrollmentWorkspace?.Analytics;

        var totalActive = analytics?.ActiveCount ?? activeItems.Count;
        var completed = analytics?.CompletedCount ?? activeItems.Count(i => i.IsCompleted);
        var pct = totalActive > 0 ? (int)Math.Round((double)completed / totalActive * 100.0) : 0;

        var byStatus = (analytics?.ByStatus ?? [])
            .ToDictionary(x => x.Status, x => x.Count, StringComparer.OrdinalIgnoreCase);

        var pendingKey = _enrollmentWorkspace?.Pipeline?.PendingStatus ?? "Pending";
        var verifiedKey = _enrollmentWorkspace?.Pipeline?.VerifiedStatus ?? "Verified";
        var completedKey = _enrollmentWorkspace?.Pipeline?.CompletedStatus ?? "Enrolled";

        var pendingCnt = byStatus.GetValueOrDefault(pendingKey, activeItems.Count(i => string.Equals(i.Status, pendingKey, StringComparison.OrdinalIgnoreCase)));
        var verifiedCnt = byStatus.GetValueOrDefault(verifiedKey, activeItems.Count(i => string.Equals(i.Status, verifiedKey, StringComparison.OrdinalIgnoreCase)));
        var enrolledCnt = byStatus.GetValueOrDefault(completedKey, activeItems.Count(i => i.IsCompleted));

        var stages = new (string Label, int Count, string BrushKey)[]
        {
            ("Pending Verification", pendingCnt, "KoWarningBrush"),
            ("Verified · Cashier", verifiedCnt, "KoInfoBrush"),
            ("Officially Enrolled", enrolledCnt, "KoSuccessBrush"),
        };

        var denom = Math.Max(1, totalActive);
        var panel = new StackPanel { Spacing = 8 };

        foreach (var (label, count, brushKey) in stages)
        {
            var stagePct = totalActive > 0 ? (int)Math.Round((double)count / denom * 100.0) : 0;
            var stageButton = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 6, 8, 6),
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
            };
            stageButton.Click += (_, _) => NavigateToRoute("enrollments");

            var block = new StackPanel { Spacing = 5 };
            var header = new Grid();
            header.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
            });
            var stat = CreateTabularText($"{count:N0} ({stagePct}%)", 11.5, BrushOf("TextFillColorSecondaryBrush"), FontWeights.SemiBold);
            stat.HorizontalAlignment = HorizontalAlignment.Right;
            header.Children.Add(stat);

            var bar = new ProgressBar
            {
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Maximum = 100,
                Value = stagePct,
                Foreground = BrushOf(brushKey),
            };

            block.Children.Add(header);
            block.Children.Add(bar);
            stageButton.Content = block;
            panel.Children.Add(stageButton);
        }

        return BuildCardWithHeader(
            "ENROLLMENT PIPELINE FUNNEL",
            "Click any stage to open the live admissions pipeline",
            panel,
            rightMeta: $"{pct}% enrolled");
    }

    private Border BuildRegistrarMixCard(List<DashboardBreakdownItemDto>? intakeDemographics)
    {
        var activeItems = (_enrollmentWorkspace?.Data ?? [])
            .Where(i => !i.IsCancelled && !i.IsTrashed)
            .ToList();
        var hasProgramData = activeItems.Count > 0;
        var hasIntakeData = intakeDemographics is { Count: > 0 };

        if (!hasProgramData && hasIntakeData)
        {
            _registrarMixTab = "intake";
        }
        else if (!hasIntakeData && hasProgramData)
        {
            _registrarMixTab = "program";
        }

        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 10 };

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 1 };
        titleStack.Children.Add(CreateEyebrow("PROGRAM & STUDENT TYPE MIX"));
        titleStack.Children.Add(new TextBlock
        {
            Text = _registrarMixTab == "intake" ? "Intake Cohort Composition" : "Active Enrollments by Program",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        });
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        if (hasProgramData && hasIntakeData)
        {
            var pills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            pills.Children.Add(CreateMiniToggleButton("By Program", _registrarMixTab == "program", () =>
            {
                _registrarMixTab = "program";
                RenderVisualAnalytics(_activeDeskPayload);
            }));
            pills.Children.Add(CreateMiniToggleButton("Student Type", _registrarMixTab == "intake", () =>
            {
                _registrarMixTab = "intake";
                RenderVisualAnalytics(_activeDeskPayload);
            }));
            Grid.SetColumn(pills, 1);
            header.Children.Add(pills);
        }

        stack.Children.Add(header);

        var mixBar = new KoProportionBarControl { MaxLegendRows = 6 };
        if (_registrarMixTab == "intake" && hasIntakeData)
        {
            mixBar.SetBreakdownItems(intakeDemographics, "number");
        }
        else if (hasProgramData)
        {
            var groups = activeItems
                .GroupBy(i => string.IsNullOrWhiteSpace(i.Program) ? "Unassigned" : i.Program.Trim())
                .OrderByDescending(g => g.Count())
                .ThenBy(g => g.Key)
                .Select(g => new KoProportionSegment(
                    g.Key,
                    g.Count(),
                    activeItems.Count > 0 ? (double)g.Count() / activeItems.Count * 100.0 : 0.0,
                    g.Count().ToString("N0", CultureInfo.InvariantCulture)))
                .ToList();
            mixBar.SetSegments(groups, "number");
        }
        else
        {
            mixBar.SetSegments(Array.Empty<KoProportionSegment>());
        }

        stack.Children.Add(mixBar);
        card.Child = stack;
        return card;
    }

    private Border BuildDataQualityCard(DashboardDataQualityDto dq)
    {
        var body = new StackPanel { Spacing = 12 };

        var tone = dq.ScorePercent >= 92 ? "success" : (dq.ScorePercent >= 80 ? "warning" : "danger");
        var gauge = new KoRingGaugeControl { RingSize = 104, StrokeThickness = 8.5 };
        gauge.SetValue(
            dq.ScorePercent,
            title: "CHED Compliance Score",
            subtitle: $"{dq.TotalRecords:N0} active records audited",
            tone: tone);
        body.Children.Add(gauge);

        var rows = new StackPanel { Spacing = 0 };
        rows.Children.Add(CreateMetricRow("Missing Sex / Gender", dq.MissingSexCount.ToString("N0", CultureInfo.InvariantCulture), dq.MissingSexCount > 0 ? "KoWarningBrush" : "KoSuccessBrush", hasDivider: true));
        rows.Children.Add(CreateMetricRow("Unclassified Intake", dq.UnclassifiedIntakeCount.ToString("N0", CultureInfo.InvariantCulture), dq.UnclassifiedIntakeCount > 0 ? "KoInfoBrush" : "KoSuccessBrush", hasDivider: true));
        rows.Children.Add(CreateMetricRow("Pending Documents", dq.PendingDocumentsCount.ToString("N0", CultureInfo.InvariantCulture), dq.PendingDocumentsCount > 0 ? "KoWarningBrush" : "KoSuccessBrush", hasDivider: true));
        rows.Children.Add(CreateMetricRow("Pending Credentials", dq.PendingCredentialsCount.ToString("N0", CultureInfo.InvariantCulture), dq.PendingCredentialsCount > 0 ? "KoWarningBrush" : "KoSuccessBrush", hasDivider: false));
        body.Children.Add(rows);

        var docsButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 7, 12, 7),
        };
        docsButton.Click += (_, _) => NavigateToRoute("students.documents");
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center };
        btnRow.Children.Add(new FontIcon { Glyph = "\uE8A5", FontSize = 12.5 });
        btnRow.Children.Add(new TextBlock { Text = "Open Documents Hub", FontSize = 12, FontWeight = FontWeights.SemiBold });
        docsButton.Content = btnRow;
        body.Children.Add(docsButton);

        return BuildCardWithHeader("CHED DATA QUALITY HEALTH", "Mandatory student metadata & credential completeness", body);
    }

    private Border BuildCompactGradeSnapshotCard(DashboardGradeReleaseDto gr)
    {
        var rows = new StackPanel { Spacing = 0 };
        rows.Children.Add(CreateMetricRow("Published Grade Sheets", $"{gr.Published:N0} / {gr.TotalClasses:N0} ({gr.PublishedPercent:F1}%)", "KoSuccessBrush", hasDivider: true));
        rows.Children.Add(CreateMetricRow("In-Progress Sheets", gr.InProgress.ToString("N0", CultureInfo.InvariantCulture), "KoInfoBrush", hasDivider: true));
        rows.Children.Add(CreateMetricRow("Unstarted Sheets", gr.Unstarted.ToString("N0", CultureInfo.InvariantCulture), gr.Unstarted > 0 ? "KoDangerBrush" : "KoSuccessBrush", hasDivider: true));
        rows.Children.Add(CreateMetricRow("Section Waitlists", gr.WaitlistedCount.ToString("N0", CultureInfo.InvariantCulture), gr.WaitlistedCount > 0 ? "KoWarningBrush" : null, hasDivider: false));

        return BuildCardWithHeader(
            "TERM GRADING & WAITLISTS",
            null,
            rows,
            actionLabel: "Waitlists",
            actionCallback: () => NavigateToRoute("enrollments.waitlists"));
    }

    // 2.4 Academic Desk Visuals
    private void RenderAcademicVisuals(DeskPayloadDto payload)
    {
        var gr = payload.GradeRelease;

        // Left 1: Grade Release Compliance Bar + Waitlisted Pill
        if (gr is not null)
        {
            var body = new StackPanel { Spacing = 12 };
            var bar = new KoProportionBarControl { MaxLegendRows = 4 };
            var total = Math.Max(1, gr.TotalClasses);
            bar.SetSegments(
                new KoProportionSegment[]
                {
                    new("Published", gr.Published, (double)gr.Published / total * 100.0, $"{gr.Published:N0} classes"),
                    new("In Progress", gr.InProgress, (double)gr.InProgress / total * 100.0, $"{gr.InProgress:N0} classes"),
                    new("Unstarted", gr.Unstarted, (double)gr.Unstarted / total * 100.0, $"{gr.Unstarted:N0} classes"),
                },
                "number");
            body.Children.Add(bar);

            var waitlistStrip = new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(gr.WaitlistedCount > 0 ? "KoWarningSoftBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var wGrid = new Grid { ColumnSpacing = 8 };
            wGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            wGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            wGrid.Children.Add(new TextBlock
            {
                Text = gr.WaitlistedCount > 0
                    ? $"{gr.WaitlistedCount:N0} waitlisted seat requests across high-demand sections"
                    : "No waitlisted seat requests pending",
                FontSize = 12,
                Foreground = BrushOf(gr.WaitlistedCount > 0 ? "KoWarningBrush" : "TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            var jumpBtn = CreateSubtleLinkButton("Review Waitlists", () => NavigateToRoute("enrollments.waitlists"));
            Grid.SetColumn(jumpBtn, 1);
            wGrid.Children.Add(jumpBtn);
            waitlistStrip.Child = wGrid;
            body.Children.Add(waitlistStrip);

            VisualLeftColumn.Children.Add(BuildCardWithHeader(
                "GRADE RELEASE COMPLIANCE",
                $"{gr.TotalClasses:N0} active class sections tracked this term",
                body,
                rightMeta: $"{gr.PublishedPercent:F1}% published"));
        }

        // Left 2: Academic Trend Chart (Cumulative Grade Publication)
        if (payload.Trends is { Count: > 0 } && payload.Trends[0].Points is { Count: > 0 })
        {
            var tr = payload.Trends[0];
            var chart = new KoTrendChartControl { ChartHeight = 156 };
            chart.SetPoints(tr.Points, valueFormat: tr.Format ?? "number", chartMode: "area", tone: "success");
            VisualLeftColumn.Children.Add(BuildCardWithHeader(
                "PUBLICATION TRAJECTORY",
                tr.Description ?? tr.Title,
                chart));
        }

        // Right: Academic Readiness Gauge + Quick Stats
        var readinessPct = gr?.PublishedPercent ?? ExtractPercentFromKpis(payload.Kpis, 0.0);
        var gaugeTone = readinessPct >= 80 ? "success" : (readinessPct >= 55 ? "accent" : "warning");
        var gaugeBody = new StackPanel { Spacing = 12 };
        var gauge = new KoRingGaugeControl { RingSize = 108, StrokeThickness = 8.5 };
        gauge.SetValue(
            readinessPct,
            title: "Academic Readiness",
            subtitle: gr is not null ? $"{gr.Published:N0} of {gr.TotalClasses:N0} sections published" : "Class section staffing & compliance",
            tone: gaugeTone);
        gaugeBody.Children.Add(gauge);

        var stats = new StackPanel { Spacing = 0 };
        var counts = _session.SidebarCounts;
        stats.Children.Add(CreateMetricRow("Running Classes", (gr?.TotalClasses ?? counts?.Classes ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        stats.Children.Add(CreateMetricRow("Active Faculty", (counts?.Faculties ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        stats.Children.Add(CreateMetricRow("Rooms & Labs", (counts?.Rooms ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        stats.Children.Add(CreateMetricRow("Departments", (counts?.Departments ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: false));
        gaugeBody.Children.Add(stats);

        VisualRightColumn.Children.Add(BuildCardWithHeader(
            "ACADEMIC READINESS GAUGE",
            null,
            gaugeBody,
            actionLabel: "Open Classes",
            actionCallback: () => NavigateToRoute("academics")));
    }

    // 2.5 IT & Monitor Desk Visuals
    private void RenderItAdminVisuals(DeskPayloadDto payload)
    {
        var health = _activeEcosystemHealth ?? payload.EcosystemHealth;

        // Left 1: 7-Day Platform Activity Trend
        var activityPoints = health?.Activity7d is { Count: > 0 }
            ? health.Activity7d
            : (payload.Trends?.FirstOrDefault()?.Points ?? []);
        var activityChart = new KoTrendChartControl { ChartHeight = 160 };
        activityChart.SetPoints(activityPoints, valueFormat: "number", chartMode: "area", tone: "info");
        VisualLeftColumn.Children.Add(BuildCardWithHeader(
            "7-DAY PLATFORM ACTIVITY TREND",
            "Authenticated sessions across Web, Mobile, and Desktop clients",
            activityChart,
            rightMeta: activityPoints.Count > 0 ? $"Peak {activityPoints.Max(p => p.Value):N0}" : null));

        // Left 2: Platform Adoption (7d)
        var platformBar = new KoProportionBarControl
        {
            MaxLegendRows = 5,
            EmptyMessage = "No client telemetry collected for the past 7 days.",
        };
        platformBar.SetPlatformUsage(health?.PlatformUsage7d);
        VisualLeftColumn.Children.Add(BuildCardWithHeader(
            "PLATFORM ADOPTION (7D)",
            "Web Portal vs Mobile App vs Windows Desktop share",
            platformBar));

        // Left 3: Live Security & Audit Activity Feed
        VisualLeftColumn.Children.Add(BuildAuditActivityFeedCard(health?.RecentAuditEvents));

        // Right 1: Live Ecosystem Presence
        VisualRightColumn.Children.Add(BuildEcosystemPresenceCard(health));

        // Right 2: Server Storage Gauge + Queue Diagnostics
        VisualRightColumn.Children.Add(BuildStorageAndQueueCard(health));

        // Right 3: Observability Tools Status Grid
        if (health?.ObservabilityTools is { Count: > 0 })
        {
            VisualRightColumn.Children.Add(BuildObservabilityToolsCard(health.ObservabilityTools));
        }

        // Right 4: Portal Feature Flags
        if (health?.FeatureToggles is { Count: > 0 })
        {
            VisualRightColumn.Children.Add(BuildFeatureFlagsCard(health.FeatureToggles));
        }
    }

    private Border BuildEcosystemPresenceCard(DashboardEcosystemHealthDto? health)
    {
        var body = new StackPanel { Spacing = 10 };

        var headlineRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        headlineRow.Children.Add(new Ellipse
        {
            Width = 8,
            Height = 8,
            Fill = BrushOf("KoSuccessBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var totalTb = new TextBlock
        {
            Text = (health?.OnlineTotal ?? 0).ToString("N0", CultureInfo.InvariantCulture),
            FontFamily = DisplayFont,
            FontSize = 28,
            FontWeight = FontWeights.SemiBold,
        };
        Typography.SetNumeralAlignment(totalTb, FontNumeralAlignment.Tabular);
        headlineRow.Children.Add(totalTb);
        headlineRow.Children.Add(new TextBlock
        {
            Text = "active sessions online",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 5),
        });
        body.Children.Add(headlineRow);

        var pillsGrid = new Grid { ColumnSpacing = 8 };
        pillsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pillsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pillsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var p0 = CreatePresencePill("Students", health?.OnlineStudents ?? 0);
        var p1 = CreatePresencePill("Faculty", health?.OnlineFaculty ?? 0);
        var p2 = CreatePresencePill("Admins", health?.OnlineAdmins ?? 0);
        Grid.SetColumn(p0, 0);
        Grid.SetColumn(p1, 1);
        Grid.SetColumn(p2, 2);
        pillsGrid.Children.Add(p0);
        pillsGrid.Children.Add(p1);
        pillsGrid.Children.Add(p2);
        body.Children.Add(pillsGrid);

        var onlineWeb = health?.OnlineWeb ?? 0;
        var onlineMobile = health?.OnlineMobile ?? 0;
        var onlineDesktop = health?.OnlineDesktop ?? 0;
        if (onlineWeb + onlineMobile + onlineDesktop > 0)
        {
            var clientGrid = new Grid { ColumnSpacing = 8 };
            clientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            clientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            clientGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var c0 = CreatePresencePill("Web", onlineWeb);
            var c1 = CreatePresencePill("Mobile", onlineMobile);
            var c2 = CreatePresencePill("Desktop", onlineDesktop);
            Grid.SetColumn(c0, 0);
            Grid.SetColumn(c1, 1);
            Grid.SetColumn(c2, 2);
            clientGrid.Children.Add(c0);
            clientGrid.Children.Add(c1);
            clientGrid.Children.Add(c2);
            body.Children.Add(clientGrid);
        }

        return BuildCardWithHeader("LIVE ECOSYSTEM PRESENCE", "Real-time concurrent authenticated users", body);
    }

    private Border CreatePresencePill(string label, int count)
    {
        var border = new Border
        {
            Padding = new Thickness(10, 7, 10, 7),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
        };
        var sp = new StackPanel { Spacing = 1 };
        sp.Children.Add(CreateTabularText(count.ToString("N0", CultureInfo.InvariantCulture), 15, BrushOf("TextFillColorPrimaryBrush"), FontWeights.SemiBold));
        sp.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });
        border.Child = sp;
        return border;
    }

    private Border BuildStorageAndQueueCard(DashboardEcosystemHealthDto? health)
    {
        var diskPct = health?.DiskUsedPercent ?? 0;
        var pendingJobs = health?.PendingJobs ?? 0;
        var failedJobs = health?.FailedJobs ?? 0;

        var layout = new Grid { ColumnSpacing = 14 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var diskTone = diskPct >= 85 ? "danger" : (diskPct >= 70 ? "warning" : "accent");
        var gauge = new KoRingGaugeControl { RingSize = 92, StrokeThickness = 7.5 };
        gauge.SetValue(diskPct, title: "Disk Used", tone: diskTone);
        Grid.SetColumn(gauge, 0);
        layout.Children.Add(gauge);

        var rightStack = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        rightStack.Children.Add(CreateEyebrow("QUEUE DIAGNOSTICS"));

        rightStack.Children.Add(CreateStatusPillRow(
            "Pending Jobs",
            pendingJobs.ToString("N0", CultureInfo.InvariantCulture),
            pendingJobs > 25 ? "KoWarningBrush" : "KoInfoBrush",
            pendingJobs > 25 ? "KoWarningSoftBrush" : "KoInfoSoftBrush"));

        rightStack.Children.Add(CreateStatusPillRow(
            "Failed Jobs",
            failedJobs.ToString("N0", CultureInfo.InvariantCulture),
            failedJobs > 0 ? "KoDangerBrush" : "KoSuccessBrush",
            failedJobs > 0 ? "KoDangerSoftBrush" : "KoSuccessSoftBrush"));

        rightStack.Children.Add(CreateStatusPillRow(
            "Open Tickets",
            (health?.OpenTicketsCount ?? 0).ToString("N0", CultureInfo.InvariantCulture),
            (health?.OpenTicketsCount ?? 0) > 0 ? "KoWarningBrush" : "TextFillColorSecondaryBrush",
            (health?.OpenTicketsCount ?? 0) > 0 ? "KoWarningSoftBrush" : "KoSurfaceSubtleBrush"));

        Grid.SetColumn(rightStack, 1);
        layout.Children.Add(rightStack);

        return BuildCardWithHeader("SERVER STORAGE & QUEUES", "Primary disk footprint and background workers", layout);
    }

    private Border BuildObservabilityToolsCard(List<DashboardObservabilityToolDto> tools)
    {
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rowCount = (int)Math.Ceiling(tools.Count / 2.0);
        for (var r = 0; r < rowCount; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var i = 0; i < tools.Count; i++)
        {
            var tool = tools[i];
            var isActive = tool.Installed && tool.Enabled;
            var dotBrush = BrushOf(isActive ? "KoSuccessBrush" : (tool.Installed ? "KoWarningBrush" : "TextFillColorTertiaryBrush"));
            var statusLabel = isActive ? "Active" : (tool.Installed ? "Disabled" : "Not Installed");
            var canLaunch = !string.IsNullOrWhiteSpace(tool.DashboardUrl);

            var content = new Grid { ColumnSpacing = 8 };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = dotBrush,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var textStack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = tool.Label,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            textStack.Children.Add(new TextBlock
            {
                Text = statusLabel,
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });

            Grid.SetColumn(dot, 0);
            Grid.SetColumn(textStack, 1);
            content.Children.Add(dot);
            content.Children.Add(textStack);

            if (canLaunch)
            {
                var arrow = new FontIcon
                {
                    Glyph = "\uE8A7",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(arrow, 2);
                content.Children.Add(arrow);
            }

            FrameworkElement tile;
            if (canLaunch)
            {
                var url = tool.DashboardUrl!;
                var label = tool.Label;
                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Content = content,
                };
                ToolTipService.SetToolTip(btn, $"Open {label} ({url})");
                btn.Click += async (_, _) => await LaunchObservabilityToolAsync(label, url);
                tile = btn;
            }
            else
            {
                tile = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Child = content,
                };
            }

            Grid.SetRow(tile, i / 2);
            Grid.SetColumn(tile, i % 2);
            grid.Children.Add(tile);
        }

        return BuildCardWithHeader("OBSERVABILITY TOOLS", "Connected telemetry and diagnostics suites", grid);
    }

    private Border BuildFeatureFlagsCard(List<DashboardFeatureToggleDto> toggles)
    {
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rowCount = (int)Math.Ceiling(toggles.Count / 2.0);
        for (var r = 0; r < rowCount; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var i = 0; i < toggles.Count; i++)
        {
            var flag = toggles[i];
            var chip = new Border
            {
                Padding = new Thickness(9, 5, 9, 5),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = BrushOf(flag.Enabled ? "KoSuccessBrush" : "TextFillColorTertiaryBrush"),
            };
            var lbl = new TextBlock
            {
                Text = flag.Label,
                FontSize = 11.5,
                Foreground = BrushOf(flag.Enabled ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(chip, $"{flag.Label}: {(flag.Enabled ? "Enabled" : "Disabled")}");

            Grid.SetColumn(dot, 0);
            Grid.SetColumn(lbl, 1);
            row.Children.Add(dot);
            row.Children.Add(lbl);
            chip.Child = row;

            Grid.SetRow(chip, i / 2);
            Grid.SetColumn(chip, i % 2);
            grid.Children.Add(chip);
        }

        return BuildCardWithHeader(
            "PORTAL FEATURE FLAGS",
            "Read-only server capability posture",
            grid,
            rightMeta: $"{toggles.Count(t => t.Enabled)}/{toggles.Count} active");
    }

    private Border BuildAuditActivityFeedCard(List<DashboardAuditEventDto>? events)
    {
        var list = new StackPanel { Spacing = 0 };
        if (events is not { Count: > 0 })
        {
            list.Children.Add(new TextBlock
            {
                Text = "No recent security or administrative audit events recorded.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        else
        {
            var visible = events.Take(6).ToList();
            for (var i = 0; i < visible.Count; i++)
            {
                var ev = visible[i];
                var wrapper = new Border
                {
                    Padding = new Thickness(0, 8, 0, 8),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = i < visible.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                };

                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var dot = new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = BrushOf(ResolveSeverityBrushKey(ev.Severity)),
                };

                var textStack = new StackPanel { Spacing = 1 };
                textStack.Children.Add(new TextBlock
                {
                    Text = ev.Event,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                var meta = string.Join(" · ", new[] { ev.Actor, ev.Subject }.Where(s => !string.IsNullOrWhiteSpace(s)));
                textStack.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(meta) ? "System" : meta,
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                var timeTb = CreateTabularText(ev.CreatedAt ?? "—", 11, BrushOf("TextFillColorSecondaryBrush"));
                timeTb.VerticalAlignment = VerticalAlignment.Center;

                Grid.SetColumn(dot, 0);
                Grid.SetColumn(textStack, 1);
                Grid.SetColumn(timeTb, 2);

                row.Children.Add(dot);
                row.Children.Add(textStack);
                row.Children.Add(timeTb);
                wrapper.Child = row;
                list.Children.Add(wrapper);
            }
        }

        return BuildCardWithHeader(
            "LIVE SECURITY & AUDIT ACTIVITY",
            "Latest privileged operations across the campus portal",
            list,
            actionLabel: "Users & Access",
            actionCallback: () => NavigateToRoute("administration"));
    }

    // 2.6 Student Affairs Desk Visuals
    private void RenderStudentAffairsVisuals(DeskPayloadDto payload)
    {
        if (payload.Trends is { Count: > 0 } && payload.Trends[0].Points is { Count: > 0 })
        {
            var tr = payload.Trends[0];
            var chart = new KoTrendChartControl { ChartHeight = 156 };
            chart.SetPoints(tr.Points, valueFormat: tr.Format ?? "percent", chartMode: "area", tone: "success");
            VisualLeftColumn.Children.Add(BuildCardWithHeader(
                "CLEARANCE COMPLIANCE TREND",
                tr.Description ?? tr.Title,
                chart));
        }

        if (payload.Demographics is { Count: > 0 })
        {
            var bar = new KoProportionBarControl { MaxLegendRows = 5 };
            bar.SetBreakdownItems(payload.Demographics, "number");
            VisualLeftColumn.Children.Add(BuildCardWithHeader(
                "STUDENT CLEARANCE STANDING",
                "Distribution of cleared students vs pending offices and holds",
                bar));
        }

        if (payload.DataQuality is not null)
        {
            VisualRightColumn.Children.Add(BuildDataQualityCard(payload.DataQuality));
        }
        else
        {
            VisualRightColumn.Children.Add(BuildCampusOperationsSummaryCard());
        }
    }

    // 2.7 HR & Staffing Desk Visuals
    private void RenderHrVisuals(DeskPayloadDto payload)
    {
        if (payload.Trends is { Count: > 0 } && payload.Trends[0].Points is { Count: > 0 })
        {
            var tr = payload.Trends[0];
            var chart = new KoTrendChartControl { ChartHeight = 156 };
            chart.SetPoints(tr.Points, valueFormat: tr.Format ?? "percent", chartMode: "area", tone: "info");
            VisualLeftColumn.Children.Add(BuildCardWithHeader(
                "STAFF ATTENDANCE & COMPLIANCE",
                tr.Description ?? tr.Title,
                chart));
        }

        if (payload.Demographics is { Count: > 0 })
        {
            var bar = new KoProportionBarControl { MaxLegendRows = 5 };
            bar.SetBreakdownItems(payload.Demographics, "number");
            VisualLeftColumn.Children.Add(BuildCardWithHeader(
                "WORKFORCE COMPOSITION",
                "Faculty and administrative staffing breakdown",
                bar,
                rightMeta: $"{payload.Demographics.Sum(d => d.Count):N0} personnel"));
        }

        var attendancePct = ExtractPercentFromKpis(payload.Kpis, 95.0);
        var gaugeBody = new StackPanel { Spacing = 12 };
        var gauge = new KoRingGaugeControl { RingSize = 104, StrokeThickness = 8.5 };
        gauge.SetValue(
            attendancePct,
            title: "Staff Compliance",
            subtitle: "Active roster check-in & onboarding",
            tone: attendancePct >= 90 ? "success" : "accent");
        gaugeBody.Children.Add(gauge);

        var counts = _session.SidebarCounts;
        var stats = new StackPanel { Spacing = 0 };
        stats.Children.Add(CreateMetricRow("Faculty Roster", (counts?.Faculties ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        stats.Children.Add(CreateMetricRow("Portal Accounts", (counts?.Users ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        stats.Children.Add(CreateMetricRow("Departments", (counts?.Departments ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        stats.Children.Add(CreateMetricRow("Active Classes", (counts?.Classes ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: false));
        gaugeBody.Children.Add(stats);

        VisualRightColumn.Children.Add(BuildCardWithHeader(
            "STAFFING & ROSTER SNAPSHOT",
            null,
            gaugeBody,
            actionLabel: "Faculty",
            actionCallback: () => NavigateToRoute("academics")));
    }

    // Fallback for any custom future server desk
    private void RenderGenericDeskVisuals(DeskPayloadDto payload)
    {
        if (payload.Trends is { Count: > 0 } && payload.Trends[0].Points is { Count: > 0 })
        {
            var tr = payload.Trends[0];
            var chart = new KoTrendChartControl { ChartHeight = 160 };
            chart.SetPoints(tr.Points, valueFormat: tr.Format ?? "number", chartMode: "auto", tone: "accent");
            VisualLeftColumn.Children.Add(BuildCardWithHeader(tr.Title.ToUpperInvariant(), tr.Description, chart));
        }

        if (payload.Demographics is { Count: > 0 })
        {
            var bar = new KoProportionBarControl { MaxLegendRows = 6 };
            bar.SetBreakdownItems(payload.Demographics, "number");
            VisualRightColumn.Children.Add(BuildCardWithHeader("DISTRIBUTION BREAKDOWN", null, bar));
        }
        else
        {
            VisualRightColumn.Children.Add(BuildCampusOperationsSummaryCard());
        }
    }

    private Border BuildCampusOperationsSummaryCard()
    {
        var counts = _session.SidebarCounts;
        var rows = new StackPanel { Spacing = 0 };
        rows.Children.Add(CreateMetricRow("Running Classes", (counts?.Classes ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        rows.Children.Add(CreateMetricRow("Teaching Faculty", (counts?.Faculties ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: true));
        rows.Children.Add(CreateMetricRow("Rooms & Departments", $"{counts?.Rooms ?? 0:N0} rooms · {counts?.Departments ?? 0:N0} depts", null, hasDivider: true));
        rows.Children.Add(CreateMetricRow("Staff Accounts", (counts?.Users ?? 0).ToString("N0", CultureInfo.InvariantCulture), null, hasDivider: false));

        return BuildCardWithHeader("CAMPUS OPERATIONS", "Live resource footprint", rows);
    }

    // --- Layer 3: Actionable Queues & Structured Data Tables ---

    private void RenderOperationsRow(DeskPayloadDto? payload)
    {
        ActionQueuesColumn.Children.Clear();
        StructuredTablesColumn.Children.Clear();

        if (payload is null)
        {
            return;
        }

        // Left: Desk Action Queues Card
        if (payload.Queues is { Count: > 0 })
        {
            ActionQueuesColumn.Children.Add(BuildActionQueuesCard(payload.Queues));
        }

        // Left (Executive & Registrar): Clickable Student-Level Needs Attention Queue
        if (string.Equals(_activeDeskId, "executive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_activeDeskId, "registrar", StringComparison.OrdinalIgnoreCase))
        {
            ActionQueuesColumn.Children.Add(BuildStudentAttentionQueueCard());
        }

        // Right: Structured Desk Tables
        if (payload.Tables is { Count: > 0 })
        {
            var hasAuditFeed = string.Equals(_activeDeskId, "it-admin", StringComparison.OrdinalIgnoreCase)
                && (_activeEcosystemHealth?.RecentAuditEvents is { Count: > 0 });

            foreach (var tableDto in payload.Tables)
            {
                if (tableDto.Columns is not { Count: > 0 })
                {
                    continue;
                }

                // Avoid duplicating the IT audit trail table when already rendered in the Live Audit Feed
                if (hasAuditFeed && string.Equals(tableDto.Id, "it_audit_trail", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                StructuredTablesColumn.Children.Add(BuildStructuredTableCard(tableDto));
            }
        }

        // Right (Accounting): Top Cashiers Leaderboard & Revenue by Program from live TransactionAnalytics
        if (string.Equals(_activeDeskId, "accounting", StringComparison.OrdinalIgnoreCase) && _activeFinanceAnalytics is not null)
        {
            if (_activeFinanceAnalytics.TopCashiers is { Count: > 0 })
            {
                StructuredTablesColumn.Children.Add(BuildTopCashiersTableCard(_activeFinanceAnalytics.TopCashiers));
            }

            if (_activeFinanceAnalytics.Programs is { Count: > 0 })
            {
                StructuredTablesColumn.Children.Add(BuildRevenueByProgramTableCard(_activeFinanceAnalytics.Programs));
            }
        }

        // Keep right column balanced if a desk (like IT with audit feed in Layer 2) has no extra tables
        if (StructuredTablesColumn.Children.Count == 0)
        {
            StructuredTablesColumn.Children.Add(BuildCampusOperationsSummaryCard());
        }

        OperationsGrid.Visibility = (ActionQueuesColumn.Children.Count > 0 || StructuredTablesColumn.Children.Count > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private Border BuildActionQueuesCard(List<DashboardQueueItemDto> queues)
    {
        var listPanel = new StackPanel { Spacing = 0 };

        for (var i = 0; i < queues.Count; i++)
        {
            var q = queues[i];
            var targetRoute = DashboardDeskHelper.MapWebHrefToDesktopRoute(q.Href, q.DesktopRoute);
            var sevKey = ResolveSeverityBrushKey(q.Severity);
            var softKey = ResolveSeveritySoftBrushKey(q.Severity);

            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 10, 12, 10),
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = i < queues.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                CornerRadius = new CornerRadius(0),
            };
            rowBtn.Click += (_, _) => NavigateToRoute(targetRoute);

            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var strip = new Border
            {
                Width = 3,
                Height = 28,
                CornerRadius = new CornerRadius(1.5),
                Background = BrushOf(sevKey),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var iconTile = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon
                {
                    Glyph = ResolveQueueGlyph(q.Icon, targetRoute),
                    FontSize = 13,
                    Foreground = BrushOf("KoIconNeutralBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };

            var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(new TextBlock
            {
                Text = q.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            if (!string.IsNullOrWhiteSpace(q.Description))
            {
                textStack.Children.Add(new TextBlock
                {
                    Text = q.Description,
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var countBadge = new Border
            {
                Padding = new Thickness(8, 2, 8, 3),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf(q.Count > 0 ? softKey : "KoSurfaceSubtleBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = CreateTabularText(
                    q.Count.ToString("N0", CultureInfo.InvariantCulture),
                    11.5,
                    BrushOf(q.Count > 0 ? sevKey : "TextFillColorSecondaryBrush"),
                    FontWeights.SemiBold),
            };

            var chevron = new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 10,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };

            Grid.SetColumn(strip, 0);
            Grid.SetColumn(iconTile, 1);
            Grid.SetColumn(textStack, 2);
            Grid.SetColumn(countBadge, 3);
            Grid.SetColumn(chevron, 4);

            grid.Children.Add(strip);
            grid.Children.Add(iconTile);
            grid.Children.Add(textStack);
            grid.Children.Add(countBadge);
            grid.Children.Add(chevron);

            rowBtn.Content = grid;
            listPanel.Children.Add(rowBtn);
        }

        return BuildFlushHeaderCard(
            "ACTION QUEUES",
            "Priority items routed to desktop modules",
            listPanel,
            rightMeta: $"{queues.Sum(q => q.Count):N0} items");
    }

    private Border BuildStudentAttentionQueueCard()
    {
        var activeItems = (_enrollmentWorkspace?.Data ?? [])
            .Where(i => !i.IsCancelled && !i.IsTrashed)
            .ToList();

        var attentionItems = activeItems
            .Where(i => i.ActiveHoldsCount > 0 || !i.IsCompleted || i.Balance > 0)
            .OrderByDescending(i => i.ActiveHoldsCount > 0)
            .ThenBy(i => i.Status.Equals("Pending", StringComparison.OrdinalIgnoreCase) ? 0 : (i.IsCompleted ? 2 : 1))
            .ThenByDescending(i => i.Balance)
            .Take(5)
            .ToList();

        var queueIds = activeItems.Select(i => i.Id).ToList();
        var body = new StackPanel { Spacing = 0 };

        if (attentionItems.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "All current term enrollments are settled and cleared.",
                Margin = new Thickness(16, 18, 16, 18),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        else
        {
            for (var i = 0; i < attentionItems.Count; i++)
            {
                var item = attentionItems[i];
                var isHold = item.ActiveHoldsCount > 0;
                var isPending = string.Equals(item.Status, "Pending", StringComparison.OrdinalIgnoreCase);

                var accentKey = isHold ? "KoDangerBrush" : (isPending ? "KoWarningBrush" : "KoInfoBrush");
                var pillBgKey = isHold ? "KoDangerSoftBrush" : (isPending ? "KoWarningSoftBrush" : "KoInfoSoftBrush");
                var pillText = isHold
                    ? $"{item.ActiveHoldsCount} hold{(item.ActiveHoldsCount == 1 ? "" : "s")}"
                    : (isPending ? "Verify" : (item.Balance > 0 ? $"{item.BalanceFormatted} due" : item.Status));

                var rowBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(12, 8, 12, 8),
                    Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = i < attentionItems.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                    CornerRadius = new CornerRadius(0),
                };

                var capturedItem = item;
                rowBtn.Click += (_, _) =>
                {
                    var initialTab = capturedItem.ActiveHoldsCount > 0
                        ? "governance"
                        : (string.Equals(capturedItem.Status, "Verified", StringComparison.OrdinalIgnoreCase) ? "billing" : null);
                    Frame.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(capturedItem.Id, queueIds, initialTab));
                };

                var row = new Grid { ColumnSpacing = 9 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var strip = new Border
                {
                    Width = 3,
                    Height = 28,
                    CornerRadius = new CornerRadius(1.5),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf(accentKey),
                };

                var avatar = new PersonPicture
                {
                    Width = 26,
                    Height = 26,
                    DisplayName = item.StudentName,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var nameStack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
                nameStack.Children.Add(new TextBlock
                {
                    Text = item.StudentName,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                nameStack.Children.Add(new TextBlock
                {
                    Text = $"{item.StudentId} · Year {item.YearLevel}",
                    FontSize = 11,
                    FontFamily = MonoFont,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                var progBadge = EnterpriseVisualHelper.CreateProgramBadge(this, item.Program);
                progBadge.VerticalAlignment = VerticalAlignment.Center;

                var reasonPill = new Border
                {
                    Padding = new Thickness(7, 2, 7, 3),
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf(pillBgKey),
                    Child = new TextBlock
                    {
                        Text = pillText,
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf(accentKey),
                    },
                };

                var chevron = new FontIcon
                {
                    Glyph = "\uE76C",
                    FontSize = 10,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = BrushOf("TextFillColorTertiaryBrush"),
                };

                Grid.SetColumn(strip, 0);
                Grid.SetColumn(avatar, 1);
                Grid.SetColumn(nameStack, 2);
                Grid.SetColumn(progBadge, 3);
                Grid.SetColumn(reasonPill, 4);
                Grid.SetColumn(chevron, 5);

                row.Children.Add(strip);
                row.Children.Add(avatar);
                row.Children.Add(nameStack);
                row.Children.Add(progBadge);
                row.Children.Add(reasonPill);
                row.Children.Add(chevron);

                rowBtn.Content = row;
                body.Children.Add(rowBtn);
            }
        }

        return BuildFlushHeaderCard(
            "NEEDS ATTENTION TODAY",
            "Student holds, pending approvals, and balances",
            body,
            actionLabel: "Open Pipeline",
            actionCallback: () => NavigateToRoute("enrollments"));
    }

    private Border BuildStructuredTableCard(DashboardTableDto tableDto)
    {
        var cols = tableDto.Columns!;
        var rows = tableDto.Rows ?? [];
        var container = new StackPanel { Spacing = 0 };

        // Header bar
        var headerBar = new Border
        {
            Padding = new Thickness(16, 7, 16, 7),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var headerGrid = BuildTableRowGrid(cols);
        for (var i = 0; i < cols.Count; i++)
        {
            var col = cols[i];
            var tb = new TextBlock
            {
                Text = col.Label,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                HorizontalAlignment = ResolveHorizontalAlignment(col.Align, col.Format),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(tb, i);
            headerGrid.Children.Add(tb);
        }
        headerBar.Child = headerGrid;
        container.Children.Add(headerBar);

        if (rows.Count == 0)
        {
            container.Children.Add(new TextBlock
            {
                Text = "No records available for the selected range.",
                Margin = new Thickness(16, 16, 16, 16),
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        else
        {
            for (var rIdx = 0; rIdx < rows.Count; rIdx++)
            {
                var dict = rows[rIdx];
                var rowBorder = new Border
                {
                    Padding = new Thickness(16, 9, 16, 9),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = rIdx < rows.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                };

                var rowGrid = BuildTableRowGrid(cols);
                for (var cIdx = 0; cIdx < cols.Count; cIdx++)
                {
                    var col = cols[cIdx];
                    var rawVal = dict.TryGetValue(col.Key, out var v) ? v : string.Empty;
                    var text = string.IsNullOrWhiteSpace(rawVal) ? "—" : rawVal;
                    var isNumeric = IsNumericColumn(col);
                    var align = ResolveHorizontalAlignment(col.Align, col.Format);

                    var cellTb = CreateTabularText(
                        text,
                        12,
                        BrushOf(cIdx == 0 || isNumeric ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                        cIdx == 0 ? FontWeights.Medium : FontWeights.Normal);
                    cellTb.HorizontalAlignment = align;
                    cellTb.VerticalAlignment = VerticalAlignment.Center;

                    Grid.SetColumn(cellTb, cIdx);
                    rowGrid.Children.Add(cellTb);
                }

                rowBorder.Child = rowGrid;
                container.Children.Add(rowBorder);
            }
        }

        return BuildFlushHeaderCard(
            tableDto.Title.ToUpperInvariant(),
            tableDto.Description,
            container,
            rightMeta: $"{rows.Count:N0} rows");
    }

    private Border BuildTopCashiersTableCard(List<TransactionCashierLeaderboardDto> cashiers)
    {
        var table = new DashboardTableDto(
            Id: "tx_top_cashiers",
            Title: "Top Cashiers Leaderboard",
            Description: $"Posted payment totals ({FormatRangeBadge(_activeRange)})",
            Columns:
            [
                new("name", "Cashier", "left"),
                new("count", "Receipts", "right", "number"),
                new("amount", "Collected", "right", "currency"),
                new("share", "Share", "right", "percent"),
            ],
            Rows: cashiers.Take(6).Select(c => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["name"] = c.Name,
                ["count"] = c.Count.ToString("N0", CultureInfo.InvariantCulture),
                ["amount"] = DashboardDeskHelper.FormatCompactMetric(c.Amount, "currency"),
                ["share"] = $"{c.Percent:F1}%",
            }).ToList());

        return BuildStructuredTableCard(table);
    }

    private Border BuildRevenueByProgramTableCard(List<TransactionProgramBreakdownDto> programs)
    {
        var table = new DashboardTableDto(
            Id: "tx_program_revenue",
            Title: "Revenue by Academic Program",
            Description: "Tuition and fee collections grouped by student program",
            Columns:
            [
                new("program", "Program", "left"),
                new("count", "Receipts", "right", "number"),
                new("amount", "Amount", "right", "currency"),
                new("share", "Share", "right", "percent"),
            ],
            Rows: programs.Take(6).Select(p => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["program"] = string.IsNullOrWhiteSpace(p.ProgramName) ? p.DisplayLabel : $"{p.DisplayLabel} · {p.ProgramName}",
                ["count"] = p.Count.ToString("N0", CultureInfo.InvariantCulture),
                ["amount"] = DashboardDeskHelper.FormatCompactMetric(p.Amount, "currency"),
                ["share"] = $"{p.Percent:F1}%",
            }).ToList());

        return BuildStructuredTableCard(table);
    }

    // --- Layer 4: Role-Aware Quick Actions Strip ---

    private void RenderQuickActions()
    {
        QuickActionsGrid.Children.Clear();
        var actions = ResolveQuickActions(_activeDeskId);

        for (var i = 0; i < Math.Min(4, actions.Count); i++)
        {
            var action = actions[i];
            var btn = new Button
            {
                Padding = new Thickness(12, 9, 12, 9),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(6),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new FontIcon
            {
                Glyph = action.Glyph,
                FontSize = 13,
                Foreground = BrushOf("KoIconNeutralBrush"),
            });
            row.Children.Add(new TextBlock
            {
                Text = action.Label,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            btn.Content = row;

            var captured = action;
            btn.Click += async (_, _) => await ExecuteDeskActionAsync(captured);

            Grid.SetColumn(btn, i);
            QuickActionsGrid.Children.Add(btn);
        }
    }

    // --- Event Handlers & Actions ---

    private async void DeskSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressDeskSelection || !_isLoaded)
        {
            return;
        }

        if (sender.SelectedItem?.Tag is string deskId
            && !string.IsNullOrWhiteSpace(deskId)
            && !string.Equals(deskId, _activeDeskId, StringComparison.OrdinalIgnoreCase))
        {
            _activeDeskId = deskId;
            await LoadActiveDeskAsync();
        }
    }

    private async void TimeRangeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressRangeSelection || !_isLoaded)
        {
            return;
        }

        if (TimeRangeComboBox.SelectedItem is ComboBoxItem cbi
            && cbi.Tag is string newRange
            && !string.Equals(newRange, _activeRange, StringComparison.OrdinalIgnoreCase))
        {
            _activeRange = newRange;
            await LoadActiveDeskAsync();
        }
    }

    private async void ExportSnapshotButton_Click(object sender, RoutedEventArgs e)
    {
        await ExportSnapshotPdfAsync();
    }

    private async Task ExportSnapshotPdfAsync()
    {
        if (_isDialogOpen || XamlRoot is null)
        {
            return;
        }

        var desk = _activeDeskPayload;
        if (desk is null)
        {
            _feedback.ShowWarning("Snapshot Unavailable", "Wait for the active desk data to finish loading before exporting.");
            return;
        }

        _isDialogOpen = true;
        try
        {
            var doc = await ActionModalHelper.RunButtonBusyAsync(
                ExportSnapshotButton,
                "Generating…",
                () => _documentService.RenderDashboardSnapshotAsync(desk, _activeFinanceAnalytics));

            if (doc is null || !_isLoaded || XamlRoot is null)
            {
                return;
            }

            var previewDialog = new DocumentPreviewDialog(doc)
            {
                XamlRoot = XamlRoot,
            };
            await previewDialog.ShowAsync();
        }
        catch (Exception ex)
        {
            _feedback.ShowError("Snapshot PDF Failed", $"Could not generate executive snapshot PDF: {ex.Message}");
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async void PrimaryDeskActionButton_Click(object sender, RoutedEventArgs e)
    {
        var primary = ResolvePrimaryCta(_activeDeskId);
        await ExecuteDeskActionAsync(primary);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshDashboardAsync();
    }

    private async Task RefreshDashboardAsync()
    {
        await ActionModalHelper.RunButtonBusyAsync(RefreshButton, string.Empty, async () =>
        {
            var synced = await _authService.RefreshBootstrapAsync();
            await LoadActiveDeskAsync();
            if (synced)
            {
                _feedback.ShowSuccess("Dashboard Synced", "Institutional metrics and telemetry are up to date.");
            }
            else if (_session.IsDemoPreview)
            {
                _feedback.ShowInfo("Preview Refreshed", "Demo desk metrics reloaded.");
            }
            else
            {
                _feedback.ShowWarning("Offline or Sync Failed", "Could not refresh institutional snapshot from the server.");
            }
        });
    }

    private async Task ExecuteDeskActionAsync(DeskActionDescriptor action)
    {
        switch (action.SpecialAction)
        {
            case "export_pdf":
                await ExportSnapshotPdfAsync();
                return;
            case "refresh":
                await RefreshDashboardAsync();
                return;
        }

        if (!string.IsNullOrWhiteSpace(action.RouteTag))
        {
            NavigateToRoute(action.RouteTag);
        }
    }

    private async Task LaunchObservabilityToolAsync(string label, string rawUrl)
    {
        if (_session.IsDemoPreview)
        {
            _feedback.ShowInfo(label, $"Connect to a live KoAkademy server to launch {label} ({rawUrl}) in your browser.");
            return;
        }

        Uri? target = null;
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var abs)
            && (abs.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || abs.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            target = abs;
        }
        else if (!string.IsNullOrWhiteSpace(_session.ActiveServer?.BaseUrl)
            && Uri.TryCreate(_session.ActiveServer.BaseUrl.TrimEnd('/') + "/" + rawUrl.TrimStart('/'), UriKind.Absolute, out var combined)
            && (combined.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || combined.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
        {
            target = combined;
        }

        if (target is null)
        {
            _feedback.ShowWarning("Unavailable Link", $"Could not resolve a valid web URL for {label}.");
            return;
        }

        try
        {
            await Launcher.LaunchUriAsync(target);
        }
        catch (Exception ex)
        {
            _feedback.ShowWarning("Browser Launch Failed", $"Could not open {label}: {ex.Message}");
        }
    }

    private static void NavigateToRoute(string routeTag) =>
        App.MainWindowInstance?.NavigateToTag(string.IsNullOrWhiteSpace(routeTag) ? "overview" : routeTag);

    // --- Fluent 2 Component Builders ---

    private Border CreateCardBorder(Thickness? padding = null)
    {
        var border = new Border
        {
            Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = padding ?? new Thickness(16, 14, 16, 14),
        };
        if (StyleOf("KoCardBorderStyle") is { } style)
        {
            border.Style = style;
            if (padding.HasValue)
            {
                border.Padding = padding.Value;
            }
        }
        return border;
    }

    private Border BuildCardWithHeader(
        string eyebrow,
        string? subtitle,
        UIElement content,
        string? rightMeta = null,
        string? actionLabel = null,
        Action? actionCallback = null)
    {
        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 10 };

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(CreateEyebrow(eyebrow));
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            left.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(left, 0);
        header.Children.Add(left);

        if (!string.IsNullOrWhiteSpace(actionLabel) && actionCallback is not null)
        {
            var linkBtn = CreateSubtleLinkButton(actionLabel, actionCallback);
            Grid.SetColumn(linkBtn, 1);
            header.Children.Add(linkBtn);
        }
        else if (!string.IsNullOrWhiteSpace(rightMeta))
        {
            var meta = CreateTabularText(rightMeta, 11.5, BrushOf("TextFillColorSecondaryBrush"), FontWeights.SemiBold);
            meta.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(meta, 1);
            header.Children.Add(meta);
        }

        stack.Children.Add(header);
        stack.Children.Add(content);
        card.Child = stack;
        return card;
    }

    private Border BuildFlushHeaderCard(
        string eyebrow,
        string? subtitle,
        UIElement content,
        string? rightMeta = null,
        string? actionLabel = null,
        Action? actionCallback = null)
    {
        var card = CreateCardBorder(new Thickness(0));
        var stack = new StackPanel { Spacing = 0 };

        var headerBorder = new Border
        {
            Padding = new Thickness(16, 11, 14, 11),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };

        var header = new Grid { ColumnSpacing = 8 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(CreateEyebrow(eyebrow));
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            left.Children.Add(new TextBlock
            {
                Text = subtitle,
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(left, 0);
        header.Children.Add(left);

        if (!string.IsNullOrWhiteSpace(actionLabel) && actionCallback is not null)
        {
            var linkBtn = CreateSubtleLinkButton(actionLabel, actionCallback);
            Grid.SetColumn(linkBtn, 1);
            header.Children.Add(linkBtn);
        }
        else if (!string.IsNullOrWhiteSpace(rightMeta))
        {
            var meta = CreateTabularText(rightMeta, 11.5, BrushOf("TextFillColorSecondaryBrush"), FontWeights.SemiBold);
            meta.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(meta, 1);
            header.Children.Add(meta);
        }

        headerBorder.Child = header;
        stack.Children.Add(headerBorder);
        stack.Children.Add(content);
        card.Child = stack;
        return card;
    }

    private Border BuildEmptyStateCard(string eyebrow, string message)
    {
        return BuildCardWithHeader(eyebrow, null, new TextBlock
        {
            Text = message,
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            Margin = new Thickness(0, 8, 0, 8),
        });
    }

    private TextBlock CreateEyebrow(string text) => new()
    {
        Text = text,
        FontSize = 11,
        FontWeight = FontWeights.SemiBold,
        CharacterSpacing = 60,
        Foreground = BrushOf("TextFillColorSecondaryBrush"),
    };

    private static TextBlock CreateTabularText(
        string text,
        double fontSize,
        Brush foreground,
        FontWeight? weight = null)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = foreground,
            FontWeight = weight ?? FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Typography.SetNumeralAlignment(tb, FontNumeralAlignment.Tabular);
        return tb;
    }

    private Border CreateMetricRow(string label, string value, string? valueBrushKey, bool hasDivider)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var val = CreateTabularText(
            value,
            12,
            BrushOf(string.IsNullOrWhiteSpace(valueBrushKey) ? "TextFillColorPrimaryBrush" : valueBrushKey),
            FontWeights.SemiBold);
        val.VerticalAlignment = VerticalAlignment.Center;

        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(val, 1);
        row.Children.Add(lbl);
        row.Children.Add(val);

        return new Border
        {
            Padding = hasDivider ? new Thickness(0, 6.5, 0, 6.5) : new Thickness(0, 6.5, 0, 0),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = hasDivider ? new Thickness(0, 0, 0, 1) : new Thickness(0),
            Child = row,
        };
    }

    private Border CreateStatusPillRow(string label, string value, string fgKey, string bgKey)
    {
        var border = new Border
        {
            Padding = new Thickness(9, 5, 9, 5),
            CornerRadius = new CornerRadius(5),
            Background = BrushOf(bgKey),
        };
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            Foreground = BrushOf(fgKey),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var val = CreateTabularText(value, 12, BrushOf(fgKey), FontWeights.SemiBold);
        val.VerticalAlignment = VerticalAlignment.Center;

        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(val, 1);
        grid.Children.Add(lbl);
        grid.Children.Add(val);

        border.Child = grid;
        return border;
    }

    private Button CreateMiniToggleButton(string label, bool isSelected, Action onClick)
    {
        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(5),
            Background = BrushOf(isSelected ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf(isSelected ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Content = new TextBlock
            {
                Text = label,
                FontSize = 11,
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = BrushOf(isSelected ? "KoBrandAccentTextBrush" : "TextFillColorSecondaryBrush"),
            },
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Button CreateSubtleLinkButton(string label, Action onClick)
    {
        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(8, 0, 6, 0),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            BorderThickness = new Thickness(0),
            Foreground = BrushOf("KoBrandAccentTextBrush"),
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeights.SemiBold });
        sp.Children.Add(new FontIcon { Glyph = "\uE72A", FontSize = 9.5 });
        btn.Content = sp;
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Grid BuildTableRowGrid(List<DashboardTableColumnDto> cols)
    {
        var grid = new Grid { ColumnSpacing = 10 };
        for (var i = 0; i < cols.Count; i++)
        {
            var isNumeric = IsNumericColumn(cols[i]);
            var weight = i == 0 ? 2.2 : (isNumeric ? 0.95 : 1.3);
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
        }
        return grid;
    }

    // --- Desk Metadata & Pure Helpers ---

    private static (string Glyph, string Label) ResolveDeskTabMeta(DeskOptionDto desk) =>
        desk.Id.Trim().ToLowerInvariant() switch
        {
            "executive" => ("\uE9D2", "Executive"),
            "registrar" => ("\uE7BE", "Registrar"),
            "accounting" => ("\uE8C7", "Accounting"),
            "academic" => ("\uE82D", "Academics"),
            "student-affairs" => ("\uE716", "Student Affairs"),
            "hr" => ("\uE77B", "HR & Staffing"),
            "it-admin" => ("\uE9D9", "IT & Monitor"),
            _ => ("\uE9D2", string.IsNullOrWhiteSpace(desk.Title) ? desk.Id : desk.Title),
        };

    private static DeskActionDescriptor ResolvePrimaryCta(string deskId) =>
        deskId.Trim().ToLowerInvariant() switch
        {
            "accounting" => new("\uE8C7", "Open Cashier Desk", "finance"),
            "academic" => new("\uE82D", "Open Classes", "academics"),
            "student-affairs" => new("\uE716", "Student Directory", "students"),
            "hr" => new("\uEA18", "Users & Access", "administration"),
            "it-admin" => new("\uEA18", "Users & Access", "administration"),
            _ => new("\uE710", "New Enrollment", "enrollments.create"),
        };

    private static List<DeskActionDescriptor> ResolveQuickActions(string deskId) =>
        deskId.Trim().ToLowerInvariant() switch
        {
            "accounting" =>
            [
                new("\uE8C7", "Open Cashier Desk", "finance"),
                new("\uE8A5", "Tuition Requests", "finance"),
                new("\uE9F9", "Reports Studio", "reports"),
                new("\uEA90", "Export Snapshot PDF", null, "export_pdf"),
            ],
            "registrar" =>
            [
                new("\uE710", "New Enrollment", "enrollments.create"),
                new("\uE8A5", "Documents Hub", "students.documents"),
                new("\uE916", "Waitlists", "enrollments.waitlists"),
                new("\uE9F9", "Reports Studio", "reports"),
            ],
            "academic" =>
            [
                new("\uE82D", "Classes & Sections", "academics"),
                new("\uE916", "Waitlists", "enrollments.waitlists"),
                new("\uE9F9", "Reports Studio", "reports"),
                new("\uEA90", "Export Snapshot PDF", null, "export_pdf"),
            ],
            "student-affairs" =>
            [
                new("\uE716", "Student Directory", "students"),
                new("\uE8A5", "Documents Hub", "students.documents"),
                new("\uE897", "Help Tickets", "administration"),
                new("\uEA90", "Export Snapshot PDF", null, "export_pdf"),
            ],
            "hr" =>
            [
                new("\uE82D", "Faculty Directory", "academics"),
                new("\uEA18", "Users & Access", "administration"),
                new("\uE713", "Settings", "settings"),
                new("\uEA90", "Export Snapshot PDF", null, "export_pdf"),
            ],
            "it-admin" =>
            [
                new("\uEA18", "Users & Access", "administration"),
                new("\uE72C", "Refresh Telemetry", null, "refresh"),
                new("\uEA90", "Export Snapshot PDF", null, "export_pdf"),
                new("\uE713", "Settings", "settings"),
            ],
            _ =>
            [
                new("\uE710", "New Enrollment", "enrollments.create"),
                new("\uE8C7", "Open Cashier Desk", "finance"),
                new("\uE82D", "Classes & Faculty", "academics"),
                new("\uE9F9", "Reports Studio", "reports"),
            ],
        };

    private static string ResolveQueueGlyph(string? rawIcon, string routeTag)
    {
        if (!string.IsNullOrWhiteSpace(rawIcon))
        {
            var trimmed = rawIcon.Trim();
            if (trimmed.Length == 1 && trimmed[0] >= 0xE000)
            {
                return trimmed;
            }

            var hex = trimmed
                .Replace("\\u", string.Empty, StringComparison.OrdinalIgnoreCase)
                .Replace("&#x", string.Empty, StringComparison.OrdinalIgnoreCase)
                .TrimEnd(';');
            if (hex.Length == 4
                && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codePoint)
                && codePoint >= 0xE000)
            {
                return char.ConvertFromUtf32(codePoint);
            }
        }

        return routeTag.ToLowerInvariant() switch
        {
            "enrollments" or "enrollments.create" or "enrollments.batch" => "\uE7BE",
            "enrollments.waitlists" => "\uE916",
            "finance" => "\uE8C7",
            "students.documents" => "\uE8A5",
            "students.duplicates" => "\uEA3C",
            "students" => "\uE716",
            "academics" => "\uE82D",
            "reports" => "\uE9F9",
            "administration" => "\uEA18",
            "settings" => "\uE713",
            _ => "\uE9D2",
        };
    }

    private static string ResolveSeverityBrushKey(string? severity) =>
        (severity ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "danger" or "error" or "critical" => "KoDangerBrush",
            "warning" or "warn" => "KoWarningBrush",
            "success" or "ok" => "KoSuccessBrush",
            "info" => "KoInfoBrush",
            _ => "TextFillColorSecondaryBrush",
        };

    private static string ResolveSeveritySoftBrushKey(string? severity) =>
        (severity ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "danger" or "error" or "critical" => "KoDangerSoftBrush",
            "warning" or "warn" => "KoWarningSoftBrush",
            "success" or "ok" => "KoSuccessSoftBrush",
            "info" => "KoInfoSoftBrush",
            _ => "KoSurfaceSubtleBrush",
        };

    private static string ResolveSparklineTone(string? tone) =>
        (tone ?? "accent").Trim().ToLowerInvariant() switch
        {
            "success" => "success",
            "warning" => "warning",
            "danger" or "error" => "danger",
            "info" => "info",
            _ => "accent",
        };

    private static bool IsNumericColumn(DashboardTableColumnDto col) =>
        string.Equals(col.Align, "right", StringComparison.OrdinalIgnoreCase)
        || (col.Format?.Trim().ToLowerInvariant() is "number" or "currency" or "money" or "percent" or "percentage");

    private static HorizontalAlignment ResolveHorizontalAlignment(string? align, string? format)
    {
        var a = (align ?? string.Empty).Trim().ToLowerInvariant();
        if (a == "right") return HorizontalAlignment.Right;
        if (a == "center") return HorizontalAlignment.Center;
        if (a == "left") return HorizontalAlignment.Left;

        var f = (format ?? string.Empty).Trim().ToLowerInvariant();
        return f is "number" or "currency" or "money" or "percent" or "percentage"
            ? HorizontalAlignment.Right
            : HorizontalAlignment.Left;
    }

    private static string FormatRangeBadge(string range) =>
        range.Trim().ToLowerInvariant() switch
        {
            "7d" => "7D",
            "30d" => "30D",
            "90d" => "90D",
            "term" => "Term",
            _ => range.ToUpperInvariant(),
        };

    private static string ShortTrendLabel(string title)
    {
        if (title.Contains("collection", StringComparison.OrdinalIgnoreCase)) return "Collections";
        if (title.Contains("enrollment", StringComparison.OrdinalIgnoreCase)) return "Enrollments";
        if (title.Contains("activity", StringComparison.OrdinalIgnoreCase)) return "Activity";
        var parts = title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0] : title;
    }

    private static double ExtractPercentFromKpis(List<DashboardKpiDto>? kpis, double fallback)
    {
        if (kpis is null) return fallback;
        foreach (var kpi in kpis)
        {
            if (string.Equals(kpi.Format, "percent", StringComparison.OrdinalIgnoreCase)
                || kpi.DisplayValue.Contains('%'))
            {
                var cleaned = kpi.DisplayValue.Replace("%", string.Empty, StringComparison.Ordinal).Trim();
                if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    return Math.Clamp(parsed, 0.0, 100.0);
                }
            }
        }
        return fallback;
    }

    private static string? ExtractFirstName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return null;
        }

        var honorifics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Dr.", "Dr", "Mr.", "Mr", "Ms.", "Ms", "Mrs.", "Mrs", "Prof.", "Prof", "Engr.", "Engr", "Atty.", "Atty", "Rev.", "Rev", "Sr.", "Fr.",
        };

        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (!honorifics.Contains(part))
            {
                return part;
            }
        }

        return parts.FirstOrDefault();
    }
}
