using System.Globalization;
using System.Text;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Common.Charts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;
using Windows.UI.Text;

namespace KoAkademyDesktop.Views.Reports;

public sealed partial class ReportsPage : Page
{
    private readonly AppSessionContext _session;
    private readonly AdminReportingService _reportingService;
    private readonly DesktopDocumentService _documentService;
    private readonly AppFeedbackService _feedback;
    private readonly WorkstationActivityService _activityService;

    private static readonly FontFamily DisplayFont = new("Segoe UI Variable Display");
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");
    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    private string _activeTab = "regulatory";
    private string _activeRange = "30d";
    private string _financialMixMode = "method";

    private ReportCatalogDto? _catalog;
    private List<ActiveExportJobDto> _activeJobs = [];
    private FinancialAuditReportDto? _financialReport;
    private string? _financialLoadedRange;
    private AcademicCensusReportDto? _academicReport;
    private ConsolidatedReportDto? _consolidatedReport;
    private List<int>? _selectedCampusIds;

    private StackPanel? _activeJobsListPanel;
    private TextBlock? _activeJobsSubtitleText;

    private DispatcherTimer? _jobsPollTimer;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _pollCts;
    private int _loadVersion;
    private bool _isLoaded;
    private bool _isLoadingTab;
    private bool _isPollingJobs;
    private bool _isDialogOpen;
    private bool _suppressTabSelection;
    private bool _suppressRangeSelection;

    public ReportsPage()
    {
        InitializeComponent();

        _session = App.Services.GetRequiredService<AppSessionContext>();
        _reportingService = App.Services.GetRequiredService<AdminReportingService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        _activityService = App.Services.GetRequiredService<WorkstationActivityService>();

        Loaded += ReportsPage_Loaded;
        Unloaded += ReportsPage_Unloaded;
        ActualThemeChanged += ReportsPage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private Style? StyleOf(string key) =>
        Application.Current.Resources.TryGetValue(key, out var val) && val is Style s ? s : null;

    // --- Lifecycle & Navigation ---

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is string tabParam && !string.IsNullOrWhiteSpace(tabParam))
        {
            var normalized = tabParam.Trim().ToLowerInvariant();
            if (normalized is "regulatory" or "financial" or "academic" or "consolidated")
            {
                _activeTab = normalized;
            }
        }
    }

    private async void ReportsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = true;
        _session.ContextChanged += Session_ContextChanged;

        EnsurePollTimerInitialized();
        SyncRangeSelectorSelection();
        SyncTabBarSelection();
        RenderHeader();
        UpdateQueueBadge();

        await LoadInitialStudioAsync(forceReload: false);
    }

    private void ReportsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _session.ContextChanged -= Session_ContextChanged;
        StopAndDetachPollTimer();
        CancelPendingLoad();
        CancelPendingPoll();
    }

    private void ReportsPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (!_isLoaded || App.Services.GetRequiredService<ThemeService>().IsRefreshingTheme)
        {
            return;
        }

        UpdateQueueBadge();
        RenderActiveTab();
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

            InvalidateCachedReports();
            RenderHeader();
            await LoadInitialStudioAsync(forceReload: true);
        });
    }

    private void InvalidateCachedReports()
    {
        _catalog = null;
        _financialReport = null;
        _financialLoadedRange = null;
        _academicReport = null;
        _consolidatedReport = null;
        _selectedCampusIds = null;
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

    private void CancelPendingPoll()
    {
        try
        {
            _pollCts?.Cancel();
            _pollCts?.Dispose();
        }
        catch
        {
        }
        finally
        {
            _pollCts = null;
        }
    }

    // --- Export Queue 5s Auto-Refresh Timer (Active ONLY when HasActive jobs exist) ---

    private void EnsurePollTimerInitialized()
    {
        if (_jobsPollTimer is not null)
        {
            return;
        }

        _jobsPollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        _jobsPollTimer.Tick += JobsPollTimer_Tick;
    }

    private void StopAndDetachPollTimer()
    {
        if (_jobsPollTimer is null)
        {
            return;
        }

        _jobsPollTimer.Stop();
        _jobsPollTimer.Tick -= JobsPollTimer_Tick;
        _jobsPollTimer = null;
    }

    private void SyncJobsPollingTimer()
    {
        if (!_isLoaded || _jobsPollTimer is null)
        {
            _jobsPollTimer?.Stop();
            return;
        }

        var hasActive = _activeJobs.Any(j => j.IsActive);
        if (hasActive && !_jobsPollTimer.IsEnabled)
        {
            _jobsPollTimer.Start();
        }
        else if (!hasActive && _jobsPollTimer.IsEnabled)
        {
            _jobsPollTimer.Stop();
        }
    }

    private async void JobsPollTimer_Tick(object? sender, object e)
    {
        if (!_isLoaded || _isPollingJobs)
        {
            return;
        }

        if (!_activeJobs.Any(j => j.IsActive))
        {
            SyncJobsPollingTimer();
            return;
        }

        _isPollingJobs = true;
        CancelPendingPoll();
        var pollCts = new CancellationTokenSource();
        _pollCts = pollCts;

        try
        {
            var res = await _reportingService.GetActiveJobsAsync(pollCts.Token);
            if (!_isLoaded || pollCts.IsCancellationRequested)
            {
                return;
            }

            if (res.IsSuccess && res.Data is not null)
            {
                _activeJobs = res.Data;
                SyncJobsPollingTimer();
                UpdateQueueBadge();
                if (string.Equals(_activeTab, "regulatory", StringComparison.OrdinalIgnoreCase))
                {
                    PopulateActiveJobsPanel();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Keep background polling silent on transient hiccups.
        }
        finally
        {
            _isPollingJobs = false;
        }
    }

    // --- Data Loading Orchestration ---

    private async Task LoadInitialStudioAsync(bool forceReload)
    {
        await LoadActiveTabDataAsync(forceReload, includeCatalog: true);
    }

    private async Task LoadActiveTabDataAsync(bool forceReload, bool includeCatalog = false)
    {
        CancelPendingLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;
        var version = Interlocked.Increment(ref _loadVersion);

        var targetTab = _activeTab;
        var targetRange = _activeRange;

        var needsCatalog = includeCatalog || forceReload || _catalog is null;
        var needsFinancial = targetTab == "financial" && (forceReload || _financialReport is null || !string.Equals(_financialLoadedRange, targetRange, StringComparison.OrdinalIgnoreCase));
        var needsAcademic = targetTab == "academic" && (forceReload || _academicReport is null);
        var needsConsolidated = targetTab == "consolidated" && (forceReload || _consolidatedReport is null);
        var needsJobs = targetTab == "regulatory" && (forceReload || _catalog is null);

        RenderHeader();

        if (!needsCatalog && !needsFinancial && !needsAcademic && !needsConsolidated && !needsJobs)
        {
            RenderActiveTab();
            UpdateQueueBadge();
            return;
        }

        SetLoadingState(true);
        WorkspaceNoticeBar.IsOpen = false;

        if (TabContentHost.Children.Count == 0 || !HasDataForTab(targetTab))
        {
            RenderLoadingPlaceholder(targetTab);
        }

        try
        {
            Task<ApiResult<ReportCatalogDto>>? catalogTask = needsCatalog
                ? _reportingService.GetCatalogAsync(ct)
                : null;
            Task<ApiResult<List<ActiveExportJobDto>>>? jobsTask = needsJobs
                ? _reportingService.GetActiveJobsAsync(ct)
                : null;
            Task<ApiResult<FinancialAuditReportDto>>? financialTask = needsFinancial
                ? _reportingService.GetFinancialAuditReportAsync(targetRange, ct)
                : null;
            Task<ApiResult<AcademicCensusReportDto>>? academicTask = needsAcademic
                ? _reportingService.GetAcademicCensusReportAsync(ct)
                : null;
            Task<ApiResult<ConsolidatedReportDto>>? consolidatedTask = needsConsolidated
                ? _reportingService.GetConsolidatedReportAsync(_selectedCampusIds, ct)
                : null;

            var tasks = new List<Task>();
            if (catalogTask is not null) tasks.Add(catalogTask);
            if (jobsTask is not null) tasks.Add(jobsTask);
            if (financialTask is not null) tasks.Add(financialTask);
            if (academicTask is not null) tasks.Add(academicTask);
            if (consolidatedTask is not null) tasks.Add(consolidatedTask);

            await Task.WhenAll(tasks);

            if (version != _loadVersion || !_isLoaded || ct.IsCancellationRequested)
            {
                return;
            }

            string? warningTitle = null;
            string? warningMessage = null;

            if (catalogTask is not null)
            {
                var catRes = catalogTask.Result;
                if (catRes.IsSuccess && catRes.Data is not null)
                {
                    _catalog = catRes.Data;
                    if (catRes.Data.ActiveJobs is not null)
                    {
                        _activeJobs = [.. catRes.Data.ActiveJobs];
                    }
                }
                else if (warningMessage is null)
                {
                    warningTitle = "Partial Catalog Sync";
                    warningMessage = catRes.ErrorMessage ?? "Could not load the institutional reporting catalog.";
                }
            }

            if (jobsTask is not null)
            {
                var jobsRes = jobsTask.Result;
                if (jobsRes.IsSuccess && jobsRes.Data is not null
                    && (jobsRes.Data.Count > 0 || _catalog?.ActiveJobs is null || _catalog.ActiveJobs.Count == 0))
                {
                    _activeJobs = jobsRes.Data;
                }
            }

            if (financialTask is not null)
            {
                var finRes = financialTask.Result;
                if (finRes.IsSuccess && finRes.Data is not null)
                {
                    _financialReport = finRes.Data;
                    _financialLoadedRange = targetRange;
                }
                else
                {
                    warningTitle = "Financial Audit Unavailable";
                    warningMessage = finRes.ErrorMessage ?? "Could not load the financial audit report.";
                }
            }

            if (academicTask is not null)
            {
                var acadRes = academicTask.Result;
                if (acadRes.IsSuccess && acadRes.Data is not null)
                {
                    _academicReport = acadRes.Data;
                }
                else
                {
                    warningTitle = "Academic Census Unavailable";
                    warningMessage = acadRes.ErrorMessage ?? "Could not load the academic census report.";
                }
            }

            if (consolidatedTask is not null)
            {
                var consRes = consolidatedTask.Result;
                if (consRes.IsSuccess && consRes.Data is not null)
                {
                    _consolidatedReport = consRes.Data;
                }
                else
                {
                    warningTitle = "Multi-Campus Rollup Unavailable";
                    warningMessage = consRes.ErrorMessage ?? "Could not load the consolidated campus report.";
                }
            }

            if (!string.IsNullOrWhiteSpace(warningMessage))
            {
                WorkspaceNoticeBar.Severity = InfoBarSeverity.Warning;
                WorkspaceNoticeBar.Title = warningTitle ?? "Reporting Sync Notice";
                WorkspaceNoticeBar.Message = warningMessage;
                WorkspaceNoticeBar.IsOpen = true;
            }
            else if (_session.ConnectionState == ConnectionState.Offline)
            {
                WorkspaceNoticeBar.Severity = InfoBarSeverity.Informational;
                WorkspaceNoticeBar.Title = "Offline Cache Active";
                WorkspaceNoticeBar.Message = _session.StatusMessage;
                WorkspaceNoticeBar.IsOpen = true;
            }

            SyncJobsPollingTimer();
            SetLoadingState(false);
            RenderHeader();
            RenderActiveTab();
            UpdateQueueBadge();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer tab/range/context request or page unload.
        }
        catch (Exception ex)
        {
            if (version != _loadVersion || !_isLoaded)
            {
                return;
            }

            SetLoadingState(false);
            WorkspaceNoticeBar.Severity = InfoBarSeverity.Warning;
            WorkspaceNoticeBar.Title = "Reporting Refresh Issue";
            WorkspaceNoticeBar.Message = $"Could not load reporting data: {ex.Message}";
            WorkspaceNoticeBar.IsOpen = true;
            RenderActiveTab();
            UpdateQueueBadge();
        }
    }

    private bool HasDataForTab(string tab) => tab switch
    {
        "financial" => _financialReport is not null,
        "academic" => _academicReport is not null,
        "consolidated" => _consolidatedReport is not null,
        _ => _catalog is not null,
    };

    // --- Header, Toolbar & Queue Badge Chrome ---

    private void RenderHeader()
    {
        var roleLabel = string.IsNullOrWhiteSpace(_session.User?.RoleLabel)
            ? "Administrator"
            : _session.User.RoleLabel;
        var multiCampus = IsMultiCampusEnabled();
        ScopeRoleText.Text = multiCampus ? $"{roleLabel} · Multi-Campus" : roleLabel;

        var schoolDisplay = !string.IsNullOrWhiteSpace(_catalog?.Context?.SchoolName)
            ? _catalog.Context.SchoolName
            : _session.ActiveSchoolDisplay;
        var termDisplay = !string.IsNullOrWhiteSpace(_catalog?.Context?.PeriodLabel)
            ? _catalog.Context.PeriodLabel
            : _session.ActiveTermDisplay;

        ContextSubtitleText.Text =
            $"{schoolDisplay} · {termDisplay} · Institutional regulatory, financial, academic, and multi-campus reporting";

        var (ctaGlyph, ctaLabel, ctaTooltip, csvLabel) = _activeTab switch
        {
            "financial" => ("\uE8A5", "Preview Financial Audit PDF", "Generate & preview A4 Financial & Cashier Audit Pack PDF", "Export CSV"),
            "academic" => ("\uE8A5", "Preview Academic Census PDF", "Generate & preview A4 Academic & Registrar Census Pack PDF", "Export CSV"),
            "consolidated" => ("\uE8A5", "Preview Multi-Campus PDF", "Generate & preview A4 Executive Multi-Campus Consolidated PDF", "Export CSV"),
            _ => ("\uE72C", "Refresh Export Queue", "Sync live CHED & regulatory export jobs from the server", "Export Audit CSV"),
        };

        PrimaryActionIcon.Glyph = ctaGlyph;
        PrimaryActionText.Text = ctaLabel;
        ToolTipService.SetToolTip(PrimaryActionButton, ctaTooltip);
        ExportCsvButtonText.Text = csvLabel;

        TimeRangeComboBox.Opacity = _activeTab == "financial" ? 1.0 : 0.78;

        PrimaryActionButton.IsEnabled = _activeTab switch
        {
            "financial" => _financialReport is not null,
            "academic" => _academicReport is not null,
            "consolidated" => _consolidatedReport is not null && IsMultiCampusEnabled(),
            _ => true,
        };

        ExportCsvButton.IsEnabled = _activeTab switch
        {
            "financial" => _financialReport is not null,
            "academic" => _academicReport is not null,
            "consolidated" => _consolidatedReport is not null && IsMultiCampusEnabled(),
            _ => _catalog is not null || _activeJobs.Count > 0,
        };
    }

    private void SetLoadingState(bool isLoading)
    {
        _isLoadingTab = isLoading;
        StudioLoadingRing.IsActive = isLoading;
        StudioLoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        QueueStatusDot.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;
        if (isLoading)
        {
            QueueStatusText.Text = _activeTab == "financial"
                ? $"Loading · {FormatRangeBadge(_activeRange)}"
                : "Syncing reports…";
        }
    }

    private void UpdateQueueBadge()
    {
        if (_isLoadingTab)
        {
            return;
        }

        var activeCount = _activeJobs.Count(j => j.IsActive);
        var failedCount = _activeJobs.Count(j =>
            string.Equals(j.Status, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(j.Status, "error", StringComparison.OrdinalIgnoreCase));
        var completedCount = _activeJobs.Count(j => IsCompletedStatus(j.Status));

        if (activeCount > 0)
        {
            QueueStatusDot.Fill = BrushOf("KoInfoBrush");
            QueueStatusText.Text = activeCount == 1
                ? "1 export running · Auto 5s"
                : $"{activeCount:N0} exports running · Auto 5s";
            ToolTipService.SetToolTip(ExportQueueBadgeButton, "Background exports are running — polling every 5 seconds. Click to view queue.");
            return;
        }

        if (_session.ConnectionState == ConnectionState.Offline)
        {
            QueueStatusDot.Fill = BrushOf("KoWarningBrush");
            QueueStatusText.Text = "Offline Cache";
            return;
        }

        if (failedCount > 0)
        {
            QueueStatusDot.Fill = BrushOf("KoWarningBrush");
            QueueStatusText.Text = $"Queue · {completedCount:N0} ready · {failedCount:N0} failed";
            return;
        }

        if (_activeJobs.Count > 0)
        {
            QueueStatusDot.Fill = BrushOf("KoSuccessBrush");
            QueueStatusText.Text = $"Queue · {completedCount:N0} ready";
            return;
        }

        QueueStatusDot.Fill = BrushOf(_session.IsDemoPreview ? "KoInfoBrush" : "KoSuccessBrush");
        QueueStatusText.Text = _activeTab == "financial"
            ? $"Queue Idle · {FormatRangeBadge(_activeRange)}"
            : "Export Queue · Idle";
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

            if (TimeRangeComboBox.Items.Count > 2)
            {
                TimeRangeComboBox.SelectedIndex = 2;
            }
        }
        finally
        {
            _suppressRangeSelection = false;
        }
    }

    private void SyncTabBarSelection()
    {
        _suppressTabSelection = true;
        try
        {
            foreach (var item in ReportsTabBar.Items)
            {
                if (item.Tag is string tag && string.Equals(tag, _activeTab, StringComparison.OrdinalIgnoreCase))
                {
                    item.IsSelected = true;
                    ReportsTabBar.SelectedItem = item;
                    return;
                }
            }

            if (ReportsTabBar.Items.Count > 0)
            {
                ReportsTabBar.Items[0].IsSelected = true;
                ReportsTabBar.SelectedItem = ReportsTabBar.Items[0];
                _activeTab = "regulatory";
            }
        }
        finally
        {
            _suppressTabSelection = false;
        }
    }

    // --- Tab Dispatcher ---

    private void RenderActiveTab()
    {
        _activeJobsListPanel = null;
        _activeJobsSubtitleText = null;
        TabContentHost.Children.Clear();
        RenderHeader();

        switch (_activeTab)
        {
            case "financial":
                RenderFinancialTab();
                break;
            case "academic":
                RenderAcademicTab();
                break;
            case "consolidated":
                RenderConsolidatedTab();
                break;
            default:
                RenderRegulatoryTab();
                break;
        }
    }

    private void RenderLoadingPlaceholder(string tab)
    {
        TabContentHost.Children.Clear();
        var label = tab switch
        {
            "financial" => "Loading financial audit totals, receivables aging, and cashier mix…",
            "academic" => "Loading program enrollment matrix and faculty grade release compliance…",
            "consolidated" => "Loading multi-campus institutional enrollment rollup…",
            _ => "Loading CHED regulatory catalog, data quality pre-flight, and export queue…",
        };

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 28, 0, 28),
        };
        panel.Children.Add(new ProgressRing { Width = 18, Height = 18, IsActive = true });
        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        TabContentHost.Children.Add(CreateCardBorder(new Thickness(20, 16, 20, 16), panel));
    }

    // =========================================================================
    // TAB 1: REGULATORY & CHED
    // =========================================================================

    private void RenderRegulatoryTab()
    {
        // Top 2-column layout: 1.45* CHED Export Cards + 1* Data Quality Pre-Flight
        var topGrid = new Grid { ColumnSpacing = 16 };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.45, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var leftCard = BuildRegulatoryExportsCard();
        var rightCard = BuildDataQualityPreflightCard();

        Grid.SetColumn(leftCard, 0);
        Grid.SetColumn(rightCard, 1);
        topGrid.Children.Add(leftCard);
        topGrid.Children.Add(rightCard);

        TabContentHost.Children.Add(topGrid);

        // Bottom full-width card: Live Export Jobs Queue
        TabContentHost.Children.Add(BuildActiveJobsQueueCard());
    }

    private Border BuildRegulatoryExportsCard()
    {
        var regulatoryReports = ResolveRegulatoryReports();
        var list = new StackPanel { Spacing = 10 };

        foreach (var report in regulatoryReports)
        {
            list.Children.Add(BuildRegulatoryReportCardRow(report));
        }

        var availableCount = regulatoryReports.Count(r => r.Available);
        var meta = regulatoryReports.Count > 0
            ? $"{availableCount:N0} of {regulatoryReports.Count:N0} ready"
            : "CHED";

        return BuildCardWithHeader(
            "CHED & REGULATORY COMPLIANCE EXPORTS",
            "Queue official server-generated Excel workbooks for Commission on Higher Education submissions",
            list,
            rightMeta: meta);
    }

    private Border BuildRegulatoryReportCardRow(ReportDefinitionDto report)
    {
        var card = new Border
        {
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14, 12, 14, 12),
        };

        var grid = new Grid { ColumnSpacing = 14 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };

        // Title + Agency + Format + Availability badges
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = report.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var agency = string.IsNullOrWhiteSpace(report.Agency) ? "CHED" : report.Agency.Trim();
        titleRow.Children.Add(CreatePillBadge(agency.ToUpperInvariant(), "KoInfoBrush", "KoInfoSoftBrush"));

        var format = string.IsNullOrWhiteSpace(report.Format) ? "XLSX" : report.Format.Trim();
        titleRow.Children.Add(CreatePillBadge(format.ToUpperInvariant(), "TextFillColorSecondaryBrush", "CardBackgroundFillColorDefaultBrush", withBorder: true));

        if (!report.Available)
        {
            titleRow.Children.Add(CreatePillBadge("Unavailable", "KoWarningBrush", "KoWarningSoftBrush"));
        }

        left.Children.Add(titleRow);

        if (!string.IsNullOrWhiteSpace(report.Description))
        {
            left.Children.Add(new TextBlock
            {
                Text = report.Description,
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        if (!report.Available && !string.IsNullOrWhiteSpace(report.UnavailableReason))
        {
            var reasonRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 2, 0, 0) };
            reasonRow.Children.Add(new FontIcon
            {
                Glyph = "\uE7BA",
                FontSize = 11,
                Foreground = BrushOf("KoWarningBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            reasonRow.Children.Add(new TextBlock
            {
                Text = report.UnavailableReason,
                FontSize = 11.5,
                Foreground = BrushOf("KoWarningBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            left.Children.Add(reasonRow);
        }

        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        var queueButton = new Button
        {
            Height = 32,
            Padding = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = report.Available,
        };
        if (!report.Available && !string.IsNullOrWhiteSpace(report.UnavailableReason))
        {
            ToolTipService.SetToolTip(queueButton, report.UnavailableReason);
        }
        else
        {
            ToolTipService.SetToolTip(queueButton, $"Queue background generation for {report.Title}");
        }

        var btnContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        btnContent.Children.Add(new FontIcon { Glyph = "\uE896", FontSize = 12 });
        btnContent.Children.Add(new TextBlock { Text = "Queue Excel Export", FontSize = 12, FontWeight = FontWeights.SemiBold });
        queueButton.Content = btnContent;

        var capturedReport = report;
        queueButton.Click += async (_, _) => await QueueRegulatoryExportAsync(capturedReport, queueButton);

        Grid.SetColumn(queueButton, 1);
        grid.Children.Add(queueButton);

        card.Child = grid;
        return card;
    }

    private Border BuildDataQualityPreflightCard()
    {
        var dq = _catalog?.DataQuality ?? _academicReport?.DataQuality;
        var body = new StackPanel { Spacing = 12 };

        if (dq is not null)
        {
            var tone = dq.ScorePercent >= 92 ? "success" : (dq.ScorePercent >= 80 ? "warning" : "danger");
            var gauge = new KoRingGaugeControl { RingSize = 104, StrokeThickness = 8.5 };
            gauge.SetValue(
                dq.ScorePercent,
                title: "CHED Readiness Score",
                subtitle: $"{dq.TotalRecords:N0} records audited",
                tone: tone);
            body.Children.Add(gauge);

            var rows = new StackPanel { Spacing = 0 };
            rows.Children.Add(CreateMetricRow(
                "Missing Sex / Gender",
                dq.MissingSexCount.ToString("N0", CultureInfo.InvariantCulture),
                dq.MissingSexCount > 0 ? "KoDangerBrush" : "KoSuccessBrush",
                hasDivider: true));
            rows.Children.Add(CreateMetricRow(
                "Unclassified Intake",
                dq.UnclassifiedIntakeCount.ToString("N0", CultureInfo.InvariantCulture),
                dq.UnclassifiedIntakeCount > 0 ? "KoInfoBrush" : "KoSuccessBrush",
                hasDivider: true));
            rows.Children.Add(CreateMetricRow(
                "Pending Documents",
                dq.PendingDocumentsCount.ToString("N0", CultureInfo.InvariantCulture),
                dq.PendingDocumentsCount > 0 ? "KoWarningBrush" : "KoSuccessBrush",
                hasDivider: true));
            rows.Children.Add(CreateMetricRow(
                "Pending Credentials",
                dq.PendingCredentialsCount.ToString("N0", CultureInfo.InvariantCulture),
                dq.PendingCredentialsCount > 0 ? "KoWarningBrush" : "KoSuccessBrush",
                hasDivider: false));
            body.Children.Add(rows);

            var totalGaps = dq.MissingSexCount + dq.UnclassifiedIntakeCount + dq.PendingDocumentsCount + dq.PendingCredentialsCount;
            if (totalGaps > 0)
            {
                body.Children.Add(CreateStatusCalloutRow(
                    totalGaps == 1 ? "1 record gap detected before export" : $"{totalGaps:N0} record gaps detected before export",
                    "Review",
                    "KoWarningBrush",
                    "KoWarningSoftBrush"));
            }
            else
            {
                body.Children.Add(CreateStatusCalloutRow(
                    "All audited CHED fields are complete",
                    "Ready",
                    "KoSuccessBrush",
                    "KoSuccessSoftBrush"));
            }
        }
        else
        {
            var gauge = new KoRingGaugeControl { RingSize = 96, StrokeThickness = 8 };
            gauge.SetValue(0, title: "Pre-Flight Telemetry", subtitle: "Connect to Reporting API", tone: "neutral");
            body.Children.Add(gauge);

            body.Children.Add(new TextBlock
            {
                Text = "CHED data quality pre-flight checks are supplied by KoAkademy Server reporting endpoints. You can still inspect student files directly in the Documents Hub.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
            });
        }

        var docsButton = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
        };
        docsButton.Click += (_, _) => NavigateToRoute("students.documents");
        var docsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, HorizontalAlignment = HorizontalAlignment.Center };
        docsRow.Children.Add(new FontIcon { Glyph = "\uE8A5", FontSize = 12.5 });
        docsRow.Children.Add(new TextBlock { Text = "Open Documents Hub", FontSize = 12, FontWeight = FontWeights.SemiBold });
        docsButton.Content = docsRow;
        body.Children.Add(docsButton);

        return BuildCardWithHeader(
            "CHED DATA QUALITY PRE-FLIGHT",
            "Resolve demographic and credential gaps before generating regulatory packs",
            body);
    }

    private Border BuildActiveJobsQueueCard()
    {
        var card = CreateCardBorder(new Thickness(0));
        var stack = new StackPanel { Spacing = 0 };

        var headerBorder = new Border
        {
            Padding = new Thickness(16, 12, 14, 12),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };

        var header = new Grid { ColumnSpacing = 12 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(CreateEyebrow("LIVE EXPORT JOBS QUEUE"));
        _activeJobsSubtitleText = new TextBlock
        {
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        left.Children.Add(_activeJobsSubtitleText);
        Grid.SetColumn(left, 0);
        header.Children.Add(left);

        var refreshQueueBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
        };
        var refreshContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        refreshContent.Children.Add(new FontIcon { Glyph = "\uE72C", FontSize = 11.5 });
        refreshContent.Children.Add(new TextBlock { Text = "Refresh Queue", FontSize = 11.5, FontWeight = FontWeights.SemiBold });
        refreshQueueBtn.Content = refreshContent;
        refreshQueueBtn.Click += async (_, _) => await RefreshJobsQueueAsync(refreshQueueBtn);

        Grid.SetColumn(refreshQueueBtn, 1);
        header.Children.Add(refreshQueueBtn);

        headerBorder.Child = header;
        stack.Children.Add(headerBorder);

        _activeJobsListPanel = new StackPanel { Spacing = 0 };
        stack.Children.Add(_activeJobsListPanel);

        PopulateActiveJobsPanel();

        card.Child = stack;
        return card;
    }

    private void PopulateActiveJobsPanel()
    {
        if (_activeJobsListPanel is null)
        {
            return;
        }

        _activeJobsListPanel.Children.Clear();

        var activeCount = _activeJobs.Count(j => j.IsActive);
        if (_activeJobsSubtitleText is not null)
        {
            _activeJobsSubtitleText.Text = activeCount > 0
                ? $"{activeCount:N0} active job{(activeCount == 1 ? string.Empty : "s")} · Auto-refreshing every 5 seconds · {_activeJobs.Count:N0} total in queue"
                : _activeJobs.Count > 0
                    ? $"{_activeJobs.Count:N0} recent export job{(_activeJobs.Count == 1 ? string.Empty : "s")} ready for download or management"
                    : "Server-side CHED & spreadsheet export jobs appear here with live progress and direct download";
        }

        if (_activeJobs.Count == 0)
        {
            _activeJobsListPanel.Children.Add(new TextBlock
            {
                Text = "No background export jobs queued yet. Select any CHED report card above to start an export.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(16, 18, 16, 18),
            });
            return;
        }

        for (var i = 0; i < _activeJobs.Count; i++)
        {
            var job = _activeJobs[i];
            var isLast = i == _activeJobs.Count - 1;
            _activeJobsListPanel.Children.Add(BuildActiveJobRow(job, isLast));
        }
    }

    private Border BuildActiveJobRow(ActiveExportJobDto job, bool isLast)
    {
        var rowBorder = new Border
        {
            Padding = new Thickness(16, 12, 16, 12),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
        };

        var root = new Grid { ColumnSpacing = 14 };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var infoStack = new StackPanel { Spacing = 5 };

        // Top line: Title + Status pill + Created timestamp
        var topLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        topLine.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(job.Title) ? $"Export Job #{job.Id}" : job.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var (badgeLabel, badgeTone) = ReportingStudioHelper.FormatJobStatusBadge(job.Status);
        var (fgKey, bgKey) = ResolveToneBrushKeys(badgeTone);
        topLine.Children.Add(CreatePillBadge(badgeLabel, fgKey, bgKey));

        var createdLabel = FormatTimestamp(job.CreatedAt);
        if (!string.IsNullOrWhiteSpace(createdLabel))
        {
            var timeTb = CreateTabularText(createdLabel, 11, BrushOf("TextFillColorSecondaryBrush"));
            timeTb.VerticalAlignment = VerticalAlignment.Center;
            topLine.Children.Add(timeTb);
        }

        infoStack.Children.Add(topLine);

        // Stage / Message line
        var detailParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(job.Stage)) detailParts.Add(job.Stage.Trim());
        if (!string.IsNullOrWhiteSpace(job.Message)) detailParts.Add(job.Message.Trim());
        if (detailParts.Count > 0)
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", detailParts),
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        // Progress bar when active or partially progressed
        var pct = double.IsFinite(job.Percentage) ? Math.Clamp(job.Percentage, 0.0, 100.0) : 0.0;
        if (job.IsActive || (pct > 0 && pct < 100))
        {
            var progGrid = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 2, 0, 0), MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left };
            progGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            progGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = pct,
                IsIndeterminate = job.IsActive && pct <= 0.5,
                MinWidth = 220,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(bar, 0);
            progGrid.Children.Add(bar);

            var pctLabel = CreateTabularText(
                $"{pct:F0}%",
                11.5,
                BrushOf("TextFillColorSecondaryBrush"),
                FontWeights.SemiBold);
            pctLabel.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(pctLabel, 1);
            progGrid.Children.Add(pctLabel);

            infoStack.Children.Add(progGrid);
        }

        // Error summary callout if failed
        if (job.Error is not null && !string.IsNullOrWhiteSpace(job.Error.Summary))
        {
            var errText = string.IsNullOrWhiteSpace(job.Error.Code)
                ? job.Error.Summary
                : $"[{job.Error.Code}] {job.Error.Summary}";
            infoStack.Children.Add(new Border
            {
                Padding = new Thickness(10, 5, 10, 5),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoDangerSoftBrush"),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 2, 0, 0),
                Child = new TextBlock
                {
                    Text = errText,
                    FontSize = 11.5,
                    Foreground = BrushOf("KoDangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            });
        }

        Grid.SetColumn(infoStack, 0);
        root.Children.Add(infoStack);

        // Action buttons
        var actionsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var canDownload = job.Actions?.CanDownload ?? IsCompletedStatus(job.Status);
        var canRetry = job.Actions?.CanRetry ?? IsRetryableStatus(job.Status);
        var canCancel = job.Actions?.CanCancel ?? job.IsActive;
        var canDismiss = job.Actions?.CanDismiss ?? !job.IsActive;

        var capturedJob = job;

        if (canDownload)
        {
            var dlBtn = CreateCompactActionButton("Download", "\uE896", isAccent: true);
            dlBtn.Click += async (_, _) => await DownloadJobAsync(capturedJob, dlBtn);
            actionsPanel.Children.Add(dlBtn);
        }

        if (canRetry)
        {
            var retryBtn = CreateCompactActionButton("Retry", "\uE72C", isAccent: false);
            retryBtn.Click += async (_, _) => await RetryJobAsync(capturedJob, retryBtn);
            actionsPanel.Children.Add(retryBtn);
        }

        if (canCancel)
        {
            var cancelBtn = CreateCompactActionButton("Cancel", "\uE711", isAccent: false);
            cancelBtn.Click += async (_, _) => await CancelJobAsync(capturedJob, cancelBtn);
            actionsPanel.Children.Add(cancelBtn);
        }

        if (canDismiss)
        {
            var dismissBtn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 12.5 },
            };
            if (StyleOf("KoIconButtonStyle") is { } iconStyle)
            {
                dismissBtn.Style = iconStyle;
            }
            ToolTipService.SetToolTip(dismissBtn, "Dismiss from queue");
            dismissBtn.Click += async (_, _) => await DismissJobAsync(capturedJob, dismissBtn);
            actionsPanel.Children.Add(dismissBtn);
        }

        Grid.SetColumn(actionsPanel, 1);
        root.Children.Add(actionsPanel);

        rowBorder.Child = root;
        return rowBorder;
    }

    private List<ReportDefinitionDto> ResolveRegulatoryReports()
    {
        if (_catalog?.Packs is { Count: > 0 } packs)
        {
            var regPack = packs.FirstOrDefault(p =>
                string.Equals(p.Key, "regulatory", StringComparison.OrdinalIgnoreCase)
                || p.Title.Contains("CHED", StringComparison.OrdinalIgnoreCase));
            if (regPack?.Reports is { Count: > 0 } regReports)
            {
                return regReports;
            }

            var collected = packs
                .Where(p => p.Reports is { Count: > 0 })
                .SelectMany(p => p.Reports!)
                .Where(r => string.Equals(r.Category, "regulatory", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(r.Agency, "CHED", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (collected.Count > 0)
            {
                return collected;
            }
        }

        // Clean fallback cards if catalog has not been populated yet
        return
        [
            new("ched_eform_bc", "CHED E-Form B/C", "Official CHED enrollment and curricular program summary workbook.", "regulatory", "CHED", "XLSX", "async", Available: false, UnavailableReason: "Connect to KoAkademy Server reporting API to queue CHED exports."),
            new("ched_baccalaureate", "CHED Baccalaureate", "Baccalaureate program enrollment distribution by year level and sex.", "regulatory", "CHED", "XLSX", "async", Available: false, UnavailableReason: "Connect to KoAkademy Server reporting API to queue CHED exports."),
            new("ched_special_equity", "CHED Special Equity Groups", "Enrollment count summary across CHED special equity classifications.", "regulatory", "CHED", "XLSX", "async", Available: false, UnavailableReason: "Connect to KoAkademy Server reporting API to queue CHED exports."),
            new("ched_actual_distribution_equity", "Actual Distribution by Special Equity Group", "Detailed program-level breakdown of special equity group learners.", "regulatory", "CHED", "XLSX", "async", Available: false, UnavailableReason: "Connect to KoAkademy Server reporting API to queue CHED exports."),
        ];
    }

    // =========================================================================
    // TAB 2: FINANCIAL & AUDIT
    // =========================================================================

    private void RenderFinancialTab()
    {
        var report = _financialReport;
        if (report is null)
        {
            TabContentHost.Children.Add(BuildEmptyStateCard(
                "FINANCIAL & CASHIER AUDIT",
                "No financial audit data is loaded yet. Click Refresh to sync tuition collections and receivables."));
            return;
        }

        var summary = report.Summary ?? new FinancialAuditSummaryDto();

        // 1. 4-Column Financial Audit KPI Strip
        var kpiGrid = CreateUniformGrid(4, 12);
        var rateTone = summary.CollectionRate >= 75 ? "success" : (summary.CollectionRate >= 55 ? "warning" : "danger");

        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "TOTAL COLLECTED",
            value: FormatCurrencyCompact(summary.TotalCollected),
            caption: $"Assessed {FormatCurrencyCompact(summary.TotalAssessed)} · {summary.CollectionRate:F1}% rate",
            pillText: $"{summary.CollectionRate:F1}%",
            pillTone: rateTone,
            valueTooltip: FormatCurrencyExact(summary.TotalCollected)), 0);

        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "CURRENT TERM DUE",
            value: FormatCurrencyCompact(summary.CurrentTermCollectibles),
            caption: "Active term outstanding tuition receivables",
            valueTooltip: FormatCurrencyExact(summary.CurrentTermCollectibles)), 1);

        var arrearsTone = summary.PriorArrearsTotal > 0 ? "danger" : "success";
        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "PRIOR-TERM ARREARS",
            value: FormatCurrencyCompact(summary.PriorArrearsTotal),
            caption: summary.PriorArrearsCount > 0
                ? $"{summary.PriorArrearsCount:N0} accounts carrying prior balances"
                : "No prior-semester arrears recorded",
            valueTone: arrearsTone,
            pillText: summary.PriorArrearsCount > 0 ? $"{summary.PriorArrearsCount:N0} accts" : "Clear",
            pillTone: arrearsTone,
            valueTooltip: FormatCurrencyExact(summary.PriorArrearsTotal)), 2);

        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: $"PERIOD VOLUME ({FormatRangeBadge(report.Range ?? _activeRange)})",
            value: FormatCurrencyCompact(summary.PeriodVolume),
            caption: $"{summary.PeriodTransactions:N0} receipts · Today: {FormatCurrencyCompact(summary.TodayVolume)} ({summary.TodayTransactions:N0})",
            valueTooltip: FormatCurrencyExact(summary.PeriodVolume)), 3);

        TabContentHost.Children.Add(kpiGrid);

        // 2. 2-Column Visual Row (1.2* Payment Mix + 1* Cashier Leaderboard)
        var visualGrid = new Grid { ColumnSpacing = 16 };
        visualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        visualGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        var mixCard = BuildFinancialReconciliationCard(report);
        var cashierCard = BuildCashierLeaderboardCard(report);

        Grid.SetColumn(mixCard, 0);
        Grid.SetColumn(cashierCard, 1);
        visualGrid.Children.Add(mixCard);
        visualGrid.Children.Add(cashierCard);

        TabContentHost.Children.Add(visualGrid);

        // 3. Full-Width Accounts Receivable Aging Table
        TabContentHost.Children.Add(BuildArAgingTableCard(report));
    }

    private Border BuildFinancialReconciliationCard(FinancialAuditReportDto report)
    {
        var card = CreateCardBorder(new Thickness(16, 14, 16, 14));
        var stack = new StackPanel { Spacing = 12 };

        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleStack = new StackPanel { Spacing = 1 };
        titleStack.Children.Add(CreateEyebrow("PAYMENT CHANNEL & CATEGORY RECONCILIATION"));
        var titleText = new TextBlock
        {
            Text = _financialMixMode == "category" ? "Collections by Charge Category" : "Collections by Payment Method",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        };
        titleStack.Children.Add(titleText);
        Grid.SetColumn(titleStack, 0);
        header.Children.Add(titleStack);

        var mixChart = new KoProportionBarControl
        {
            MaxLegendRows = 6,
            EmptyMessage = "No posted collections recorded in this window.",
        };

        Button? methodBtn = null;
        Button? categoryBtn = null;

        void ApplyMixMode(string mode)
        {
            _financialMixMode = mode;
            titleText.Text = mode == "category" ? "Collections by Charge Category" : "Collections by Payment Method";

            if (methodBtn is not null) StyleMiniToggleButton(methodBtn, mode == "method");
            if (categoryBtn is not null) StyleMiniToggleButton(categoryBtn, mode == "category");

            if (mode == "category")
            {
                mixChart.SetTransactionItems(report.ByCategory, "currency");
            }
            else
            {
                mixChart.SetTransactionMethods(report.ByMethod);
            }
        }

        var toggles = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        methodBtn = CreateMiniToggleButton("By Payment Method", _financialMixMode == "method", () => ApplyMixMode("method"));
        categoryBtn = CreateMiniToggleButton("By Charge Category", _financialMixMode == "category", () => ApplyMixMode("category"));
        toggles.Children.Add(methodBtn);
        toggles.Children.Add(categoryBtn);
        Grid.SetColumn(toggles, 1);
        header.Children.Add(toggles);

        stack.Children.Add(header);
        ApplyMixMode(_financialMixMode);
        stack.Children.Add(mixChart);

        card.Child = stack;
        return card;
    }

    private Border BuildCashierLeaderboardCard(FinancialAuditReportDto report)
    {
        var cashiers = report.ByCashier ?? [];
        var content = new StackPanel { Spacing = 0 };

        if (cashiers.Count == 0)
        {
            content.Children.Add(new TextBlock
            {
                Text = "No cashier posting volume recorded for this reporting window.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(16, 16, 16, 16),
            });
        }
        else
        {
            // Column header
            var colHeader = new Border
            {
                Padding = new Thickness(16, 7, 16, 7),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var hGrid = CreateCashierRowGrid();
            AddTableHeaderCell(hGrid, "Cashier", 0, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Receipts", 1, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Volume", 2, HorizontalAlignment.Right);
            colHeader.Child = hGrid;
            content.Children.Add(colHeader);

            for (var i = 0; i < cashiers.Count; i++)
            {
                var c = cashiers[i];
                var isLast = i == cashiers.Count - 1;
                var rowBorder = new Border
                {
                    Padding = new Thickness(16, 9, 16, 9),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
                };

                var rowGrid = CreateCashierRowGrid();

                var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                nameStack.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(c.Name) ? $"Cashier #{c.CashierId ?? (i + 1).ToString(CultureInfo.InvariantCulture)}" : c.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                nameStack.Children.Add(new TextBlock
                {
                    Text = $"Cashier Staff · #{i + 1} ({c.Percent:F1}% share)",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
                Grid.SetColumn(nameStack, 0);
                rowGrid.Children.Add(nameStack);

                var receiptsTb = CreateTabularText(c.Count.ToString("N0", CultureInfo.InvariantCulture), 12, BrushOf("TextFillColorSecondaryBrush"));
                receiptsTb.HorizontalAlignment = HorizontalAlignment.Right;
                receiptsTb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(receiptsTb, 1);
                rowGrid.Children.Add(receiptsTb);

                var volTb = CreateTabularText(FormatCurrencyExact(c.Amount), 12.5, BrushOf("TextFillColorPrimaryBrush"), FontWeights.SemiBold);
                volTb.HorizontalAlignment = HorizontalAlignment.Right;
                volTb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(volTb, 2);
                rowGrid.Children.Add(volTb);

                rowBorder.Child = rowGrid;
                content.Children.Add(rowBorder);
            }
        }

        return BuildFlushHeaderCard(
            "CASHIER STAFF COLLECTION LEADERBOARD",
            $"Posted receipts and counter volume ({FormatRangeBadge(report.Range ?? _activeRange)})",
            content,
            rightMeta: $"{cashiers.Count:N0} staff");
    }

    private Border BuildArAgingTableCard(FinancialAuditReportDto report)
    {
        var rows = report.ArAgingRows ?? [];
        var container = new StackPanel { Spacing = 0 };

        if (rows.Count == 0)
        {
            container.Children.Add(new TextBlock
            {
                Text = "No student ledger accounts with outstanding receivables for this scope.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(16, 18, 16, 18),
            });
        }
        else
        {
            var colHeader = new Border
            {
                Padding = new Thickness(16, 8, 16, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var hGrid = CreateArAgingRowGrid();
            AddTableHeaderCell(hGrid, "Student ID", 0, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Student Name", 1, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Program", 2, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Current Term Due", 3, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Prior Arrears", 4, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Total Balance", 5, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Unpaid Terms", 6, HorizontalAlignment.Center);
            AddTableHeaderCell(hGrid, "Standing", 7, HorizontalAlignment.Right);
            colHeader.Child = hGrid;
            container.Children.Add(colHeader);

            double sumCurrent = 0;
            double sumPrior = 0;
            double sumTotal = 0;

            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                sumCurrent += row.CurrentTermBalance;
                sumPrior += row.PriorArrearsBalance;
                sumTotal += row.TotalBalance;

                var rowGrid = CreateArAgingRowGrid();

                var idText = string.IsNullOrWhiteSpace(row.StudentNumber) ? row.StudentId : row.StudentNumber;
                var idTb = new TextBlock
                {
                    Text = idText,
                    FontFamily = MonoFont,
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                Typography.SetNumeralAlignment(idTb, FontNumeralAlignment.Tabular);
                Grid.SetColumn(idTb, 0);
                rowGrid.Children.Add(idTb);

                var nameTb = new TextBlock
                {
                    Text = row.StudentName,
                    FontSize = 12.5,
                    FontWeight = FontWeights.Medium,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                Grid.SetColumn(nameTb, 1);
                rowGrid.Children.Add(nameTb);

                var progBadge = EnterpriseVisualHelper.CreateProgramBadge(this, row.Program);
                progBadge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(progBadge, 2);
                rowGrid.Children.Add(progBadge);

                var currentTb = CreateTabularText(FormatCurrencyExact(row.CurrentTermBalance), 12, BrushOf("TextFillColorPrimaryBrush"));
                currentTb.HorizontalAlignment = HorizontalAlignment.Right;
                currentTb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(currentTb, 3);
                rowGrid.Children.Add(currentTb);

                var hasPrior = row.PriorArrearsBalance > 0;
                var priorTb = CreateTabularText(
                    hasPrior ? FormatCurrencyExact(row.PriorArrearsBalance) : "—",
                    12,
                    BrushOf(hasPrior ? "KoDangerBrush" : "TextFillColorSecondaryBrush"),
                    hasPrior ? FontWeights.SemiBold : FontWeights.Normal);
                priorTb.HorizontalAlignment = HorizontalAlignment.Right;
                priorTb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(priorTb, 4);
                rowGrid.Children.Add(priorTb);

                var totalTb = CreateTabularText(FormatCurrencyExact(row.TotalBalance), 12, BrushOf("TextFillColorPrimaryBrush"), FontWeights.SemiBold);
                totalTb.HorizontalAlignment = HorizontalAlignment.Right;
                totalTb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(totalTb, 5);
                rowGrid.Children.Add(totalTb);

                var termsTb = CreateTabularText(row.UnpaidTermsCount.ToString("N0", CultureInfo.InvariantCulture), 12, BrushOf("TextFillColorSecondaryBrush"));
                termsTb.HorizontalAlignment = HorizontalAlignment.Center;
                termsTb.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(termsTb, 6);
                rowGrid.Children.Add(termsTb);

                var (stFg, stBg) = ResolveStandingBrushes(row.Standing);
                var standingPill = CreatePillBadge(
                    string.IsNullOrWhiteSpace(row.Standing) ? "Current Due" : row.Standing,
                    stFg,
                    stBg);
                standingPill.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(standingPill, 7);
                rowGrid.Children.Add(standingPill);

                var rowButton = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(16, 9, 16, 9),
                    CornerRadius = new CornerRadius(0),
                    Content = rowGrid,
                };
                if (StyleOf("KoSubtleButtonStyle") is { } subtleStyle)
                {
                    rowButton.Style = subtleStyle;
                    rowButton.Padding = new Thickness(16, 9, 16, 9);
                    rowButton.CornerRadius = new CornerRadius(0);
                    rowButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                }
                ToolTipService.SetToolTip(rowButton, $"Open Cashier Desk for {row.StudentName} ({idText})");
                rowButton.Click += (_, _) => NavigateToRoute("finance");

                container.Children.Add(new Border
                {
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Child = rowButton,
                });
            }

            // Totals summary row
            var totalRowBorder = new Border
            {
                Padding = new Thickness(16, 10, 16, 10),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var tGrid = CreateArAgingRowGrid();
            AddTotalsCell(tGrid, "TOTAL", 0, HorizontalAlignment.Left);
            AddTotalsCell(tGrid, $"{rows.Count:N0} accounts", 1, HorizontalAlignment.Left, secondary: true);
            AddTotalsCell(tGrid, FormatCurrencyExact(sumCurrent), 3, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, FormatCurrencyExact(sumPrior), 4, HorizontalAlignment.Right, brushKey: sumPrior > 0 ? "KoDangerBrush" : null);
            AddTotalsCell(tGrid, FormatCurrencyExact(sumTotal), 5, HorizontalAlignment.Right);
            totalRowBorder.Child = tGrid;
            container.Children.Add(totalRowBorder);
        }

        return BuildFlushHeaderCard(
            "ACCOUNTS RECEIVABLE & PRIOR-TERM ARREARS AGING",
            "Click any student ledger row to open Finance & Billing (Cashier Desk)",
            container,
            actionLabel: "Open Cashier Desk",
            actionCallback: () => NavigateToRoute("finance"));
    }

    // =========================================================================
    // TAB 3: ACADEMIC & REGISTRAR
    // =========================================================================

    private void RenderAcademicTab()
    {
        var report = _academicReport;
        if (report is null)
        {
            TabContentHost.Children.Add(BuildEmptyStateCard(
                "ACADEMIC & REGISTRAR CENSUS",
                "No academic census data is loaded yet. Click Refresh to sync enrollment matrices and faculty compliance."));
            return;
        }

        var summary = report.Summary ?? new AcademicCensusSummaryDto();

        // 1. 4-Column Academic Census KPI Strip
        var kpiGrid = CreateUniformGrid(4, 12);

        string? enrolledPill = null;
        string enrolledPillTone = "neutral";
        if (summary.PreviousSemesterCount > 0)
        {
            var delta = summary.TotalEnrolled - summary.PreviousSemesterCount;
            var pct = (double)delta / summary.PreviousSemesterCount * 100.0;
            var sign = delta > 0 ? "+" : string.Empty;
            enrolledPill = $"{sign}{pct:F1}%";
            enrolledPillTone = delta >= 0 ? "success" : "warning";
        }

        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "TERM ENROLLED",
            value: summary.TotalEnrolled.ToString("N0", CultureInfo.InvariantCulture),
            caption: summary.PreviousSemesterCount > 0
                ? $"vs {summary.PreviousSemesterCount:N0} previous semester"
                : report.PeriodLabel ?? _session.ActiveTermDisplay,
            pillText: enrolledPill,
            pillTone: enrolledPillTone), 0);

        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "ACTIVE PROGRAMS",
            value: summary.TotalPrograms.ToString("N0", CultureInfo.InvariantCulture),
            caption: $"{summary.TotalClasses:N0} active scheduled classes"), 1);

        var pubPct = summary.GradePublicationPercent;
        var pubTone = pubPct >= 80 ? "success" : (pubPct >= 50 ? "info" : "warning");
        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "GRADE RELEASE",
            value: $"{summary.PublishedClasses:N0} / {summary.TotalClasses:N0}",
            caption: summary.UnassignedClasses > 0
                ? $"{summary.UnassignedClasses:N0} unassigned section{(summary.UnassignedClasses == 1 ? string.Empty : "s")}"
                : "All sections assigned to faculty",
            pillText: $"{pubPct:F1}%",
            pillTone: pubTone), 2);

        var dqScore = summary.DataQualityScore > 0 ? summary.DataQualityScore : (report.DataQuality?.ScorePercent ?? 0);
        var dqTone = dqScore >= 92 ? "success" : (dqScore >= 80 ? "warning" : "danger");
        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "DATA QUALITY SCORE",
            value: $"{dqScore:F1}%",
            caption: $"{summary.WaitlistedCount:N0} waitlisted seat{(summary.WaitlistedCount == 1 ? string.Empty : "s")}",
            valueTone: dqScore > 0 ? dqTone : "neutral"), 3);

        TabContentHost.Children.Add(kpiGrid);

        // 2. Full-Width Program × Year-Level Enrollment Census Matrix
        TabContentHost.Children.Add(BuildProgramCensusMatrixCard(report));

        // 3. Full-Width Faculty Teaching Load & Grade Release Compliance Table
        TabContentHost.Children.Add(BuildFacultyComplianceTableCard(report));
    }

    private Border BuildProgramCensusMatrixCard(AcademicCensusReportDto report)
    {
        var matrix = report.ProgramMatrix ?? [];
        var container = new StackPanel { Spacing = 0 };

        if (matrix.Count == 0)
        {
            container.Children.Add(new TextBlock
            {
                Text = "No program enrollment breakdown available for the current academic term.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(16, 18, 16, 18),
            });
        }
        else
        {
            var colHeader = new Border
            {
                Padding = new Thickness(16, 8, 16, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var hGrid = CreateProgramMatrixRowGrid();
            AddTableHeaderCell(hGrid, "Program", 0, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Year 1", 1, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Year 2", 2, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Year 3", 3, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Year 4", 4, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Male", 5, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Female", 6, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Total", 7, HorizontalAlignment.Right);
            colHeader.Child = hGrid;
            container.Children.Add(colHeader);

            int sumY1 = 0, sumY2 = 0, sumY3 = 0, sumY4 = 0, sumM = 0, sumF = 0, sumT = 0;

            for (var i = 0; i < matrix.Count; i++)
            {
                var p = matrix[i];
                sumY1 += p.Year1;
                sumY2 += p.Year2;
                sumY3 += p.Year3;
                sumY4 += p.Year4;
                sumM += p.Male;
                sumF += p.Female;
                sumT += p.Total;

                var rowBorder = new Border
                {
                    Padding = new Thickness(16, 9, 16, 9),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                };

                var rowGrid = CreateProgramMatrixRowGrid();

                var progStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                progStack.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, p.ProgramCode));
                progStack.Children.Add(new TextBlock
                {
                    Text = p.ProgramTitle,
                    FontSize = 12.5,
                    FontWeight = FontWeights.Medium,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                Grid.SetColumn(progStack, 0);
                rowGrid.Children.Add(progStack);

                AddNumericCell(rowGrid, p.Year1.ToString("N0", CultureInfo.InvariantCulture), 1);
                AddNumericCell(rowGrid, p.Year2.ToString("N0", CultureInfo.InvariantCulture), 2);
                AddNumericCell(rowGrid, p.Year3.ToString("N0", CultureInfo.InvariantCulture), 3);
                AddNumericCell(rowGrid, p.Year4.ToString("N0", CultureInfo.InvariantCulture), 4);
                AddNumericCell(rowGrid, p.Male.ToString("N0", CultureInfo.InvariantCulture), 5, secondary: true);
                AddNumericCell(rowGrid, p.Female.ToString("N0", CultureInfo.InvariantCulture), 6, secondary: true);
                AddNumericCell(rowGrid, p.Total.ToString("N0", CultureInfo.InvariantCulture), 7, bold: true);

                rowBorder.Child = rowGrid;
                container.Children.Add(rowBorder);
            }

            // Totals summary row
            var totalRow = new Border
            {
                Padding = new Thickness(16, 10, 16, 10),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var tGrid = CreateProgramMatrixRowGrid();
            AddTotalsCell(tGrid, $"TOTAL · {matrix.Count:N0} programs", 0, HorizontalAlignment.Left);
            AddTotalsCell(tGrid, sumY1.ToString("N0", CultureInfo.InvariantCulture), 1, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumY2.ToString("N0", CultureInfo.InvariantCulture), 2, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumY3.ToString("N0", CultureInfo.InvariantCulture), 3, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumY4.ToString("N0", CultureInfo.InvariantCulture), 4, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumM.ToString("N0", CultureInfo.InvariantCulture), 5, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumF.ToString("N0", CultureInfo.InvariantCulture), 6, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumT.ToString("N0", CultureInfo.InvariantCulture), 7, HorizontalAlignment.Right);
            totalRow.Child = tGrid;
            container.Children.Add(totalRow);
        }

        return BuildFlushHeaderCard(
            "PROGRAM × YEAR-LEVEL ENROLLMENT CENSUS MATRIX",
            "Disaggregated active headcount across curriculum levels and sex",
            container,
            rightMeta: $"{matrix.Count:N0} programs");
    }

    private Border BuildFacultyComplianceTableCard(AcademicCensusReportDto report)
    {
        var facultyRows = report.FacultyLoadRows ?? [];
        var container = new StackPanel { Spacing = 0 };

        if (facultyRows.Count == 0)
        {
            container.Children.Add(new TextBlock
            {
                Text = "No faculty grade release compliance records available for this term.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(16, 18, 16, 18),
            });
        }
        else
        {
            var colHeader = new Border
            {
                Padding = new Thickness(16, 8, 16, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var hGrid = CreateFacultyRowGrid();
            AddTableHeaderCell(hGrid, "Faculty", 0, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Department", 1, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Classes", 2, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Published", 3, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Pending", 4, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Compliance Status", 5, HorizontalAlignment.Right);
            colHeader.Child = hGrid;
            container.Children.Add(colHeader);

            int sumClasses = 0, sumPublished = 0, sumPending = 0;

            for (var i = 0; i < facultyRows.Count; i++)
            {
                var f = facultyRows[i];
                sumClasses += f.ClassesCount;
                sumPublished += f.PublishedCount;
                sumPending += f.PendingCount;

                var rowBorder = new Border
                {
                    Padding = new Thickness(16, 9, 16, 9),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                };

                var rowGrid = CreateFacultyRowGrid();

                var nameTb = new TextBlock
                {
                    Text = f.FacultyName,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                Grid.SetColumn(nameTb, 0);
                rowGrid.Children.Add(nameTb);

                var deptTb = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(f.Department) ? "—" : f.Department,
                    FontSize = 12,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                Grid.SetColumn(deptTb, 1);
                rowGrid.Children.Add(deptTb);

                AddNumericCell(rowGrid, f.ClassesCount.ToString("N0", CultureInfo.InvariantCulture), 2);
                AddNumericCell(rowGrid, f.PublishedCount.ToString("N0", CultureInfo.InvariantCulture), 3, brushKey: f.PublishedCount == f.ClassesCount && f.ClassesCount > 0 ? "KoSuccessBrush" : null);
                AddNumericCell(rowGrid, f.PendingCount.ToString("N0", CultureInfo.InvariantCulture), 4, brushKey: f.PendingCount > 0 ? "KoWarningBrush" : "TextFillColorSecondaryBrush");

                var (statusLabel, fgKey, bgKey) = ResolveFacultyComplianceBadge(f);
                var pill = CreatePillBadge(statusLabel, fgKey, bgKey);
                pill.HorizontalAlignment = HorizontalAlignment.Right;
                Grid.SetColumn(pill, 5);
                rowGrid.Children.Add(pill);

                rowBorder.Child = rowGrid;
                container.Children.Add(rowBorder);
            }

            // Summary footer
            var totalRow = new Border
            {
                Padding = new Thickness(16, 10, 16, 10),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var tGrid = CreateFacultyRowGrid();
            var overallPct = sumClasses > 0 ? (double)sumPublished / sumClasses * 100.0 : 0.0;
            AddTotalsCell(tGrid, $"TOTAL · {facultyRows.Count:N0} instructors", 0, HorizontalAlignment.Left);
            AddTotalsCell(tGrid, sumClasses.ToString("N0", CultureInfo.InvariantCulture), 2, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumPublished.ToString("N0", CultureInfo.InvariantCulture), 3, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, sumPending.ToString("N0", CultureInfo.InvariantCulture), 4, HorizontalAlignment.Right, brushKey: sumPending > 0 ? "KoWarningBrush" : null);
            AddTotalsCell(tGrid, $"{overallPct:F1}% released", 5, HorizontalAlignment.Right);
            totalRow.Child = tGrid;
            container.Children.Add(totalRow);
        }

        return BuildFlushHeaderCard(
            "FACULTY TEACHING LOAD & GRADE RELEASE COMPLIANCE",
            "Instructor section assignment and final grade publication tracking",
            container,
            actionLabel: "Classes & Faculty",
            actionCallback: () => NavigateToRoute("academics"));
    }

    // =========================================================================
    // TAB 4: MULTI-CAMPUS EXECUTIVE
    // =========================================================================

    private void RenderConsolidatedTab()
    {
        if (!IsMultiCampusEnabled())
        {
            RenderSingleCampusNotice();
            return;
        }

        var report = _consolidatedReport;
        if (report is null)
        {
            TabContentHost.Children.Add(BuildEmptyStateCard(
                "MULTI-CAMPUS EXECUTIVE ROLLUP",
                "No consolidated multi-campus data is loaded yet. Click Refresh to sync across accessible campuses."));
            return;
        }

        var rows = report.Rows ?? [];
        var totals = report.Totals ?? new ConsolidatedTotalsDto(
            Schools: rows.Count,
            Enrollments: rows.Sum(r => r.Enrollments),
            Students: rows.Sum(r => r.Students));
        var totalPrograms = rows.Sum(r => r.Courses);
        var avgPerCampus = totals.Schools > 0 ? (double)totals.Enrollments / totals.Schools : 0.0;

        // Optional Campus Scope Filter Bar when multiple schools exist
        if (report.AvailableSchools is { Count: > 1 } available)
        {
            TabContentHost.Children.Add(BuildCampusFilterBar(available));
        }

        // 1. 3-Column System-Wide KPI Strip
        var kpiGrid = CreateUniformGrid(3, 12);
        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "ACTIVE CAMPUSES",
            value: totals.Schools.ToString("N0", CultureInfo.InvariantCulture),
            caption: $"{totalPrograms:N0} total academic programs offered"), 0);

        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "CONSOLIDATED ENROLLMENTS",
            value: totals.Enrollments.ToString("N0", CultureInfo.InvariantCulture),
            caption: $"Average {avgPerCampus:N0} enrollments per campus"), 1);

        AddToGrid(kpiGrid, BuildKpiCard(
            eyebrow: "DISTINCT STUDENTS",
            value: totals.Students.ToString("N0", CultureInfo.InvariantCulture),
            caption: report.PeriodLabel ?? _session.ActiveTermDisplay), 2);

        TabContentHost.Children.Add(kpiGrid);

        // 2. Visual Share Card (KoProportionBarControl)
        var totalEnr = Math.Max(0, totals.Enrollments > 0 ? totals.Enrollments : rows.Sum(r => r.Enrollments));
        var shareSegments = rows.Select(c =>
        {
            var share = totalEnr > 0 ? (double)c.Enrollments / totalEnr * 100.0 : 0.0;
            return new KoProportionSegment(
                c.DisplayLabel,
                c.Enrollments,
                share,
                $"{c.Enrollments:N0} enr");
        }).ToList();

        var shareBar = new KoProportionBarControl
        {
            MaxLegendRows = 8,
            EmptyMessage = "No campus enrollment figures available for this term.",
        };
        shareBar.SetSegments(shareSegments, "number");

        TabContentHost.Children.Add(BuildCardWithHeader(
            "CAMPUS ENROLLMENT SHARE",
            "Proportional distribution of current-term enrollments across campuses",
            shareBar,
            rightMeta: $"{totalEnr:N0} total"));

        // 3. Campus Comparison Rollup Table
        TabContentHost.Children.Add(BuildCampusComparisonTableCard(rows, totals, totalPrograms, totalEnr));

        // 4. Executive Action Bar
        var actionsCard = CreateCardBorder(new Thickness(16, 12, 16, 12));
        var actionsGrid = new Grid { ColumnSpacing = 12 };
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var actionsDesc = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        actionsDesc.Children.Add(CreateEyebrow("EXECUTIVE DISTRIBUTION & BOARD PACK"));
        actionsDesc.Children.Add(new TextBlock
        {
            Text = "Generate a clean board-ready A4 PDF pack, export a spreadsheet rollup, or jump back to the Executive Desk.",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(actionsDesc, 0);
        actionsGrid.Children.Add(actionsDesc);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };

        var pdfBtn = new Button { Height = 32 };
        if (StyleOf("KoPrimaryButtonStyle") is { } primaryStyle)
        {
            pdfBtn.Style = primaryStyle;
        }
        pdfBtn.Content = BuildButtonLabel("\uE8A5", "Preview Multi-Campus PDF");
        pdfBtn.Click += async (_, _) => await PreviewActiveTabPdfAsync(pdfBtn);
        btns.Children.Add(pdfBtn);

        var csvBtn = new Button { Height = 32, Padding = new Thickness(12, 0, 12, 0) };
        csvBtn.Content = BuildButtonLabel("\uE896", "Export Multi-Campus CSV");
        csvBtn.Click += async (_, _) => await ExportActiveTabCsvAsync(csvBtn);
        btns.Children.Add(csvBtn);

        var execBtn = new Button { Height = 32, Padding = new Thickness(12, 0, 12, 0) };
        execBtn.Content = BuildButtonLabel("\uE80F", "Open Executive Desk");
        execBtn.Click += (_, _) => NavigateToRoute("overview");
        btns.Children.Add(execBtn);

        Grid.SetColumn(btns, 1);
        actionsGrid.Children.Add(btns);
        actionsCard.Child = actionsGrid;
        TabContentHost.Children.Add(actionsCard);
    }

    private void RenderSingleCampusNotice()
    {
        var body = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(16, 20, 16, 20),
            MaxWidth = 520,
        };

        body.Children.Add(new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(10),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = "\uE9D2",
                FontSize = 20,
                Foreground = BrushOf("KoIconNeutralBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        });

        body.Children.Add(new TextBlock
        {
            Text = "Single-Campus Workspace Scope",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        body.Children.Add(new TextBlock
        {
            Text = "Your current KoAkademy workspace is scoped to a single campus (or multi-campus consolidation is not enabled on this account). Cross-campus rollups unlock automatically when multiple campuses are configured.",
            FontSize = 12.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        });

        var openDeskBtn = new Button
        {
            Height = 32,
            Padding = new Thickness(14, 0, 14, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = BuildButtonLabel("\uE80F", "Open Executive Desk"),
        };
        openDeskBtn.Click += (_, _) => NavigateToRoute("overview");
        body.Children.Add(openDeskBtn);

        TabContentHost.Children.Add(CreateCardBorder(new Thickness(20, 20, 20, 20), body));
    }

    private Border BuildCampusFilterBar(List<ConsolidatedSchoolOptionDto> available)
    {
        var card = CreateCardBorder(new Thickness(14, 10, 14, 10));
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var label = CreateEyebrow("CAMPUS SCOPE");
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 0);
        row.Children.Add(label);

        var pills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var isAll = _selectedCampusIds is null || _selectedCampusIds.Count == 0;
        pills.Children.Add(CreateMiniToggleButton("All Campuses", isAll, async () =>
        {
            if (_selectedCampusIds is null) return;
            _selectedCampusIds = null;
            _consolidatedReport = null;
            await LoadActiveTabDataAsync(forceReload: true);
        }));

        foreach (var school in available)
        {
            var id = school.Id;
            var isSelected = _selectedCampusIds is { Count: > 0 } && _selectedCampusIds.Contains(id);
            var chipLabel = string.IsNullOrWhiteSpace(school.Code) ? school.Name : school.Code;
            var btn = CreateMiniToggleButton(chipLabel, isSelected, async () =>
            {
                var next = _selectedCampusIds is null ? new List<int>() : new List<int>(_selectedCampusIds);
                if (next.Contains(id))
                {
                    next.Remove(id);
                }
                else
                {
                    next.Add(id);
                }

                _selectedCampusIds = next.Count == 0 || next.Count == available.Count ? null : next;
                _consolidatedReport = null;
                await LoadActiveTabDataAsync(forceReload: true);
            });
            ToolTipService.SetToolTip(btn, school.DisplayLabel);
            pills.Children.Add(btn);
        }

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
            Content = pills,
        };
        Grid.SetColumn(scroller, 1);
        row.Children.Add(scroller);

        card.Child = row;
        return card;
    }

    private Border BuildCampusComparisonTableCard(
        List<DashboardCampusRowDto> rows,
        ConsolidatedTotalsDto totals,
        int totalPrograms,
        int totalEnr)
    {
        var container = new StackPanel { Spacing = 0 };

        if (rows.Count == 0)
        {
            container.Children.Add(new TextBlock
            {
                Text = "No campuses match the selected filter.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(16, 18, 16, 18),
            });
        }
        else
        {
            var colHeader = new Border
            {
                Padding = new Thickness(16, 8, 16, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var hGrid = CreateCampusTableRowGrid();
            AddTableHeaderCell(hGrid, "Code", 0, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Campus Name", 1, HorizontalAlignment.Left);
            AddTableHeaderCell(hGrid, "Programs", 2, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Distinct Students", 3, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Enrollments", 4, HorizontalAlignment.Right);
            AddTableHeaderCell(hGrid, "Share %", 5, HorizontalAlignment.Right);
            colHeader.Child = hGrid;
            container.Children.Add(colHeader);

            for (var i = 0; i < rows.Count; i++)
            {
                var c = rows[i];
                var share = totalEnr > 0 ? (double)c.Enrollments / totalEnr * 100.0 : 0.0;

                var rowBorder = new Border
                {
                    Padding = new Thickness(16, 10, 16, 10),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                };

                var rowGrid = CreateCampusTableRowGrid();

                var badge = EnterpriseVisualHelper.CreateProgramBadge(this, string.IsNullOrWhiteSpace(c.Code) ? $"#{c.SchoolId}" : c.Code);
                badge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(badge, 0);
                rowGrid.Children.Add(badge);

                var nameTb = new TextBlock
                {
                    Text = c.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                Grid.SetColumn(nameTb, 1);
                rowGrid.Children.Add(nameTb);

                AddNumericCell(rowGrid, c.Courses.ToString("N0", CultureInfo.InvariantCulture), 2, secondary: true);
                AddNumericCell(rowGrid, c.Students.ToString("N0", CultureInfo.InvariantCulture), 3);
                AddNumericCell(rowGrid, c.Enrollments.ToString("N0", CultureInfo.InvariantCulture), 4, bold: true);

                var shareStack = new StackPanel
                {
                    Spacing = 3,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var shareTb = CreateTabularText($"{share:F1}%", 12, BrushOf("TextFillColorPrimaryBrush"), FontWeights.SemiBold);
                shareTb.HorizontalAlignment = HorizontalAlignment.Right;
                shareStack.Children.Add(shareTb);
                shareStack.Children.Add(EnterpriseVisualHelper.CreateMiniBar(this, share, "KoBrandAccentBrush", width: 64));
                Grid.SetColumn(shareStack, 5);
                rowGrid.Children.Add(shareStack);

                rowBorder.Child = rowGrid;
                container.Children.Add(rowBorder);
            }

            // Institutional Totals Row
            var totalRow = new Border
            {
                Padding = new Thickness(16, 10, 16, 10),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var tGrid = CreateCampusTableRowGrid();
            AddTotalsCell(tGrid, "TOTAL", 0, HorizontalAlignment.Left);
            AddTotalsCell(tGrid, $"{totals.Schools:N0} campus{(totals.Schools == 1 ? string.Empty : "es")}", 1, HorizontalAlignment.Left, secondary: true);
            AddTotalsCell(tGrid, totalPrograms.ToString("N0", CultureInfo.InvariantCulture), 2, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, totals.Students.ToString("N0", CultureInfo.InvariantCulture), 3, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, totals.Enrollments.ToString("N0", CultureInfo.InvariantCulture), 4, HorizontalAlignment.Right);
            AddTotalsCell(tGrid, totalEnr > 0 ? "100.0%" : "0.0%", 5, HorizontalAlignment.Right);
            totalRow.Child = tGrid;
            container.Children.Add(totalRow);
        }

        return BuildFlushHeaderCard(
            "CAMPUS COMPARISON ROLLUP",
            "Comparative institutional enrollment, active student directory, and academic footprint",
            container,
            rightMeta: $"{rows.Count:N0} campuses");
    }

    // =========================================================================
    // ACTIONS: QUEUE / DOWNLOAD / RETRY / CANCEL / DISMISS / PDF / CSV
    // =========================================================================

    private async Task QueueRegulatoryExportAsync(ReportDefinitionDto report, Button triggerButton)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Queueing…", async () =>
        {
            var res = await _reportingService.QueueRegulatoryExportAsync(
                report.Key,
                _catalog?.Context?.SchoolYear,
                _catalog?.Context?.Semester);

            if (!_isLoaded)
            {
                return;
            }

            if (res.IsSuccess && res.Data is not null)
            {
                UpsertJob(res.Data);
                SyncJobsPollingTimer();
                UpdateQueueBadge();
                PopulateActiveJobsPanel();

                var created = res.Data;
                var canDownloadNow = created.Actions?.CanDownload ?? IsCompletedStatus(created.Status);
                if (canDownloadNow)
                {
                    _feedback.ShowSuccess(
                        "Export Ready",
                        $"{report.Title} is ready for download in the Export Queue.",
                        actionLabel: "Download",
                        actionCallback: () => _ = DownloadJobAsync(created, null));
                }
                else
                {
                    _feedback.ShowSuccess(
                        "Export Queued",
                        $"{report.Title} was queued for background generation.");
                }
            }
            else
            {
                _feedback.ShowError(
                    "Could Not Queue Export",
                    res.ErrorMessage ?? $"Failed to queue {report.Title}.");
            }
        });
    }

    private async Task RefreshJobsQueueAsync(Button? triggerButton)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Refreshing…", async () =>
        {
            var res = await _reportingService.GetActiveJobsAsync();
            if (!_isLoaded)
            {
                return;
            }

            if (res.IsSuccess && res.Data is not null)
            {
                _activeJobs = res.Data;
                SyncJobsPollingTimer();
                UpdateQueueBadge();
                PopulateActiveJobsPanel();
                _feedback.ShowInfo("Export Queue Synced", $"{_activeJobs.Count:N0} export job{(_activeJobs.Count == 1 ? string.Empty : "s")} in queue.");
            }
            else
            {
                _feedback.ShowWarning("Queue Refresh Failed", res.ErrorMessage ?? "Could not sync background export jobs.");
            }
        });
    }

    private async Task DownloadJobAsync(ActiveExportJobDto job, Button? triggerButton)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Downloading…", async () =>
        {
            var res = await _reportingService.DownloadExportAsync(job);
            if (!_isLoaded)
            {
                return;
            }

            if (!res.IsSuccess || res.Data.Bytes is null || res.Data.Bytes.Length == 0)
            {
                _feedback.ShowError("Download Failed", res.ErrorMessage ?? "Could not download the generated export file.");
                return;
            }

            try
            {
                var safeName = ReportingStudioHelper.SanitizeFileName(res.Data.FileName, $"export_{job.Id}.xlsx");
                var savedPath = await DesktopFilePickerService.SaveBytesWithPickerAsync(
                    res.Data.Bytes,
                    safeName,
                    xamlRoot: XamlRoot,
                    ownerWindow: App.MainWindowInstance);
                if (string.IsNullOrWhiteSpace(savedPath))
                {
                    return;
                }

                var savedName = Path.GetFileName(savedPath);
                _activityService.Record(
                    category: "download",
                    title: $"Downloaded {job.Title}",
                    subtitle: savedName,
                    filePath: savedPath,
                    routeTag: "reports");

                _feedback.ShowSuccess(
                    "Export Saved",
                    $"Saved {savedName}.",
                    actionLabel: "Open Folder",
                    actionCallback: () => DesktopDocumentService.RevealInFolder(savedPath));
            }
            catch (Exception ex)
            {
                _feedback.ShowError("Save Failed", $"Could not save export file: {ex.Message}");
            }
        });
    }

    private async Task RetryJobAsync(ActiveExportJobDto job, Button triggerButton)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Retrying…", async () =>
        {
            var res = await _reportingService.RetryJobAsync(job.Id);
            if (!_isLoaded)
            {
                return;
            }

            if (res.IsSuccess && res.Data is not null)
            {
                UpsertJob(res.Data);
                SyncJobsPollingTimer();
                UpdateQueueBadge();
                PopulateActiveJobsPanel();
                _feedback.ShowSuccess("Export Retried", $"{job.Title} has been re-queued.");
            }
            else
            {
                _feedback.ShowError("Retry Failed", res.ErrorMessage ?? "Could not retry the export job.");
            }
        });
    }

    private async Task CancelJobAsync(ActiveExportJobDto job, Button triggerButton)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Cancelling…", async () =>
        {
            var res = await _reportingService.CancelJobAsync(job.Id);
            if (!_isLoaded)
            {
                return;
            }

            if (res.IsSuccess && res.Data is not null)
            {
                UpsertJob(res.Data);
                SyncJobsPollingTimer();
                UpdateQueueBadge();
                PopulateActiveJobsPanel();
                _feedback.ShowInfo("Export Cancelled", $"{job.Title} was cancelled.");
            }
            else
            {
                _feedback.ShowError("Cancel Failed", res.ErrorMessage ?? "Could not cancel the export job.");
            }
        });
    }

    private async Task DismissJobAsync(ActiveExportJobDto job, Button triggerButton)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, string.Empty, async () =>
        {
            var res = await _reportingService.DismissJobAsync(job.Id);
            if (!_isLoaded)
            {
                return;
            }

            if (res.IsSuccess)
            {
                _activeJobs.RemoveAll(j => string.Equals(j.Id, job.Id, StringComparison.OrdinalIgnoreCase));
                SyncJobsPollingTimer();
                UpdateQueueBadge();
                PopulateActiveJobsPanel();
                _feedback.ShowInfo("Job Dismissed", $"Removed {job.Title} from the export queue.");
            }
            else
            {
                _feedback.ShowError("Dismiss Failed", res.ErrorMessage ?? "Could not dismiss the export job.");
            }
        });
    }

    private async Task PreviewActiveTabPdfAsync(Button triggerButton)
    {
        if (_isDialogOpen || XamlRoot is null)
        {
            return;
        }

        Func<Task<FetchedDocumentResult>>? generator = _activeTab switch
        {
            "financial" when _financialReport is not null =>
                () => _documentService.RenderFinancialAuditPdfAsync(_financialReport),
            "academic" when _academicReport is not null =>
                () => _documentService.RenderAcademicCensusPdfAsync(_academicReport),
            "consolidated" when _consolidatedReport is not null && IsMultiCampusEnabled() =>
                () => _documentService.RenderConsolidatedCampusPdfAsync(_consolidatedReport),
            _ => null,
        };

        if (generator is null)
        {
            _feedback.ShowWarning("Report Not Ready", "Wait for the active report data to finish loading before generating a PDF.");
            return;
        }

        _isDialogOpen = true;
        try
        {
            var doc = await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Rendering…", generator);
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
            _feedback.ShowError("PDF Generation Failed", $"Could not render institutional report PDF: {ex.Message}");
        }
        finally
        {
            _isDialogOpen = false;
        }
    }

    private async Task ExportActiveTabCsvAsync(Button triggerButton)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Exporting…", async () =>
        {
            byte[]? bytes = null;
            string? suggestedName = null;
            string activityTitle = "Exported Report CSV";

            switch (_activeTab)
            {
                case "financial" when _financialReport is not null:
                {
                    var report = _financialReport;
                    var rangeSlug = ReportingStudioHelper.SanitizeFileName(report.Range ?? _activeRange, "30d");
                    bytes = await Task.Run(() => InstitutionalReportPackExporter.BuildFinancialAuditCsv(report));
                    suggestedName = $"KoAkademy_Financial_Audit_{rangeSlug}_{stamp}.csv";
                    activityTitle = "Exported Financial Audit CSV";
                    break;
                }
                case "academic" when _academicReport is not null:
                {
                    var report = _academicReport;
                    bytes = await Task.Run(() => InstitutionalReportPackExporter.BuildAcademicCensusCsv(report));
                    suggestedName = $"KoAkademy_Academic_Census_{stamp}.csv";
                    activityTitle = "Exported Academic Census CSV";
                    break;
                }
                case "consolidated" when _consolidatedReport is not null && IsMultiCampusEnabled():
                {
                    var report = _consolidatedReport;
                    bytes = await Task.Run(() => InstitutionalReportPackExporter.BuildConsolidatedCsv(report));
                    suggestedName = $"KoAkademy_MultiCampus_Consolidated_{stamp}.csv";
                    activityTitle = "Exported Multi-Campus Consolidated CSV";
                    break;
                }
                case "regulatory":
                {
                    var catalog = _catalog;
                    var jobs = _activeJobs.ToList();
                    bytes = await Task.Run(() => BuildRegulatoryPreFlightCsv(catalog, jobs));
                    suggestedName = $"KoAkademy_CHED_PreFlight_Audit_{stamp}.csv";
                    activityTitle = "Exported CHED Pre-Flight Audit CSV";
                    break;
                }
            }

            if (bytes is null || string.IsNullOrWhiteSpace(suggestedName))
            {
                _feedback.ShowWarning("Nothing to Export", "Wait for report data to finish loading before exporting CSV.");
                return;
            }

            try
            {
                var safeName = ReportingStudioHelper.SanitizeFileName(suggestedName, $"KoAkademy_Report_{stamp}.csv");
                var savedPath = await DesktopFilePickerService.SaveBytesWithPickerAsync(
                    bytes,
                    safeName,
                    xamlRoot: XamlRoot,
                    ownerWindow: App.MainWindowInstance,
                    fileTypeLabel: "CSV (Comma delimited)",
                    extension: ".csv");
                if (string.IsNullOrWhiteSpace(savedPath))
                {
                    return;
                }

                var savedName = Path.GetFileName(savedPath);
                _activityService.Record(
                    category: "download",
                    title: activityTitle,
                    subtitle: savedName,
                    filePath: savedPath,
                    routeTag: "reports");

                _feedback.ShowSuccess(
                    "CSV Exported",
                    $"Saved {savedName}.",
                    actionLabel: "Open Folder",
                    actionCallback: () => DesktopDocumentService.RevealInFolder(savedPath));
            }
            catch (Exception ex)
            {
                _feedback.ShowError("CSV Export Failed", $"Could not save CSV file: {ex.Message}");
            }
        });
    }

    private byte[] BuildRegulatoryPreFlightCsv(ReportCatalogDto? catalog, List<ActiveExportJobDto> jobs)
    {
        var sb = new StringBuilder();

        static void AppendRow(StringBuilder builder, params string?[] cells)
        {
            for (var i = 0; i < cells.Length; i++)
            {
                if (i > 0) builder.Append(',');
                builder.Append(ReportingStudioHelper.SanitizeCsvCell(cells[i]));
            }
            builder.Append("\r\n");
        }

        AppendRow(sb, "CHED REGULATORY PRE-FLIGHT & EXPORT QUEUE SUMMARY");
        AppendRow(sb, "Campus", catalog?.Context?.SchoolName ?? _session.ActiveSchoolDisplay, "Term", catalog?.Context?.PeriodLabel ?? _session.ActiveTermDisplay, "Generated At", DateTimeOffset.Now.ToString("O"));
        AppendRow(sb);

        var dq = catalog?.DataQuality;
        if (dq is not null)
        {
            AppendRow(sb, "CHED DATA QUALITY PRE-FLIGHT");
            AppendRow(sb, "Metric", "Value");
            AppendRow(sb, "Quality Score (%)", dq.ScorePercent.ToString("F1", CultureInfo.InvariantCulture));
            AppendRow(sb, "Records Audited", dq.TotalRecords.ToString(CultureInfo.InvariantCulture));
            AppendRow(sb, "Missing Sex / Gender", dq.MissingSexCount.ToString(CultureInfo.InvariantCulture));
            AppendRow(sb, "Unclassified Intake", dq.UnclassifiedIntakeCount.ToString(CultureInfo.InvariantCulture));
            AppendRow(sb, "Pending Admission Documents", dq.PendingDocumentsCount.ToString(CultureInfo.InvariantCulture));
            AppendRow(sb, "Pending Credentials", dq.PendingCredentialsCount.ToString(CultureInfo.InvariantCulture));
            AppendRow(sb);
        }

        AppendRow(sb, "EXPORT JOBS QUEUE");
        AppendRow(sb, "Job ID", "Title", "Status", "Progress (%)", "Stage / Message", "Created At");
        foreach (var job in jobs)
        {
            var detail = string.Join(" - ", new[] { job.Stage, job.Message }.Where(s => !string.IsNullOrWhiteSpace(s)));
            AppendRow(
                sb,
                job.Id,
                job.Title,
                ReportingStudioHelper.FormatJobStatusBadge(job.Status).Label,
                Math.Clamp(job.Percentage, 0, 100).ToString("F0", CultureInfo.InvariantCulture),
                detail,
                job.CreatedAt ?? string.Empty);
        }

        var preamble = Utf8Bom.GetPreamble();
        var body = Utf8Bom.GetBytes(sb.ToString());
        var payload = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, payload, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, payload, preamble.Length, body.Length);
        return payload;
    }

    private void UpsertJob(ActiveExportJobDto updated)
    {
        var idx = _activeJobs.FindIndex(j => string.Equals(j.Id, updated.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            _activeJobs[idx] = updated;
        }
        else
        {
            _activeJobs.Insert(0, updated);
        }
    }

    // --- Event Handlers ---

    private async void ReportsTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressTabSelection || !_isLoaded)
        {
            return;
        }

        if (sender.SelectedItem?.Tag is string tabId
            && !string.IsNullOrWhiteSpace(tabId)
            && !string.Equals(tabId, _activeTab, StringComparison.OrdinalIgnoreCase))
        {
            _activeTab = tabId.Trim().ToLowerInvariant();
            await LoadActiveTabDataAsync(forceReload: false);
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
            && !string.IsNullOrWhiteSpace(newRange)
            && !string.Equals(newRange, _activeRange, StringComparison.OrdinalIgnoreCase))
        {
            _activeRange = newRange.Trim().ToLowerInvariant();
            _financialReport = null;
            _financialLoadedRange = null;

            if (_activeTab == "financial")
            {
                await LoadActiveTabDataAsync(forceReload: true);
            }
            else
            {
                UpdateQueueBadge();
            }
        }
    }

    private async void PrimaryActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeTab == "regulatory")
        {
            await RefreshJobsQueueAsync(PrimaryActionButton);
        }
        else
        {
            await PreviewActiveTabPdfAsync(PrimaryActionButton);
        }
    }

    private async void ExportCsvButton_Click(object sender, RoutedEventArgs e)
    {
        await ExportActiveTabCsvAsync(ExportCsvButton);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await ActionModalHelper.RunButtonBusyAsync(RefreshButton, string.Empty, async () =>
        {
            await LoadActiveTabDataAsync(forceReload: true, includeCatalog: _activeTab == "regulatory");
            if (_isLoaded)
            {
                _feedback.ShowSuccess("Reports Synced", "Institutional reporting studio data is up to date.");
            }
        });
    }

    private async void ExportQueueBadgeButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.Equals(_activeTab, "regulatory", StringComparison.OrdinalIgnoreCase))
        {
            _activeTab = "regulatory";
            SyncTabBarSelection();
            await LoadActiveTabDataAsync(forceReload: false);
        }
        else
        {
            await RefreshJobsQueueAsync(null);
        }
    }

    // --- Fluent 2 Component Builders ---

    private bool IsMultiCampusEnabled() =>
        (_catalog?.Context?.CanMultiCampus ?? false)
        || (_session.Context?.AccessibleSchools.Count ?? 0) > 1
        || (_session.User?.CanAccessAllOrganizations ?? false)
        || (_consolidatedReport?.Rows?.Count ?? 0) > 1
        || (_consolidatedReport?.AvailableSchools?.Count ?? 0) > 1;

    private Border CreateCardBorder(Thickness? padding = null, UIElement? child = null)
    {
        var border = new Border
        {
            Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = padding ?? new Thickness(16, 14, 16, 14),
            Child = child,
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

    private Border BuildEmptyStateCard(string eyebrow, string message) =>
        BuildCardWithHeader(eyebrow, null, new TextBlock
        {
            Text = message,
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            Margin = new Thickness(0, 8, 0, 8),
            TextWrapping = TextWrapping.Wrap,
        });

    private Border BuildKpiCard(
        string eyebrow,
        string value,
        string caption,
        string? valueTone = null,
        string? pillText = null,
        string? pillTone = null,
        string? valueTooltip = null)
    {
        var card = CreateCardBorder(new Thickness(16, 13, 16, 13));
        var root = new StackPanel { Spacing = 4 };

        var topRow = new Grid { ColumnSpacing = 8 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var eyebrowTb = new TextBlock
        {
            Text = eyebrow.ToUpperInvariant(),
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 55,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(eyebrowTb, 0);
        topRow.Children.Add(eyebrowTb);

        if (!string.IsNullOrWhiteSpace(pillText))
        {
            var (fgKey, bgKey) = ResolveToneBrushKeys(pillTone ?? "neutral");
            var pill = CreatePillBadge(pillText, fgKey, bgKey);
            Grid.SetColumn(pill, 1);
            topRow.Children.Add(pill);
        }

        root.Children.Add(topRow);

        var valueBrushKey = (valueTone ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "danger" or "error" => "KoDangerBrush",
            "warning" => "KoWarningBrush",
            "success" => "KoSuccessBrush",
            _ => "TextFillColorPrimaryBrush",
        };

        var valueTb = new TextBlock
        {
            Text = value,
            FontFamily = DisplayFont,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(valueBrushKey),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Typography.SetNumeralAlignment(valueTb, FontNumeralAlignment.Tabular);
        if (!string.IsNullOrWhiteSpace(valueTooltip))
        {
            ToolTipService.SetToolTip(valueTb, valueTooltip);
        }
        root.Children.Add(valueTb);

        root.Children.Add(new TextBlock
        {
            Text = caption,
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        card.Child = root;
        return card;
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

    private Border CreateStatusCalloutRow(string label, string badgeText, string fgKey, string bgKey)
    {
        var border = new Border
        {
            Padding = new Thickness(10, 6, 10, 6),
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
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var val = CreateTabularText(badgeText, 11.5, BrushOf(fgKey), FontWeights.SemiBold);
        val.VerticalAlignment = VerticalAlignment.Center;

        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(val, 1);
        grid.Children.Add(lbl);
        grid.Children.Add(val);

        border.Child = grid;
        return border;
    }

    private Border CreatePillBadge(string text, string fgBrushKey, string bgBrushKey, bool withBorder = false)
    {
        var border = new Border
        {
            Padding = new Thickness(7, 1.5, 7, 2),
            CornerRadius = new CornerRadius(4),
            Background = BrushOf(bgBrushKey),
            VerticalAlignment = VerticalAlignment.Center,
            Child = CreateTabularText(text, 10.5, BrushOf(fgBrushKey), FontWeights.SemiBold),
        };
        if (withBorder)
        {
            border.BorderBrush = BrushOf("KoHairlineBorderBrush");
            border.BorderThickness = new Thickness(1);
        }
        return border;
    }

    private Button CreateCompactActionButton(string label, string glyph, bool isAccent)
    {
        var btn = new Button
        {
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
            Content = BuildButtonLabel(glyph, label),
        };
        if (isAccent && StyleOf("KoPrimaryButtonStyle") is { } primaryStyle)
        {
            btn.Style = primaryStyle;
            btn.Height = 30;
            btn.Padding = new Thickness(11, 0, 11, 0);
        }
        return btn;
    }

    private static StackPanel BuildButtonLabel(string glyph, string label)
    {
        var sp = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sp.Children.Add(new FontIcon { Glyph = glyph, FontSize = 12 });
        sp.Children.Add(new TextBlock { Text = label, FontSize = 12, FontWeight = FontWeights.SemiBold });
        return sp;
    }

    private Button CreateMiniToggleButton(string label, bool isSelected, Action onClick)
    {
        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1),
            Content = new TextBlock { Text = label, FontSize = 11 },
        };
        StyleMiniToggleButton(btn, isSelected);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void StyleMiniToggleButton(Button btn, bool isSelected)
    {
        btn.Background = BrushOf(isSelected ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush");
        btn.BorderBrush = BrushOf(isSelected ? "KoBrandAccentBrush" : "KoHairlineBorderBrush");
        if (btn.Content is TextBlock tb)
        {
            tb.FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal;
            tb.Foreground = BrushOf(isSelected ? "KoBrandAccentTextBrush" : "TextFillColorSecondaryBrush");
        }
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

    private void AddTableHeaderCell(Grid grid, string label, int col, HorizontalAlignment align)
    {
        var tb = new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    private void AddNumericCell(Grid grid, string text, int col, bool bold = false, bool secondary = false, string? brushKey = null)
    {
        var key = !string.IsNullOrWhiteSpace(brushKey)
            ? brushKey
            : (secondary ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush");
        var tb = CreateTabularText(text, 12, BrushOf(key), bold ? FontWeights.SemiBold : FontWeights.Normal);
        tb.HorizontalAlignment = HorizontalAlignment.Right;
        tb.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    private void AddTotalsCell(Grid grid, string text, int col, HorizontalAlignment align, bool secondary = false, string? brushKey = null)
    {
        var key = !string.IsNullOrWhiteSpace(brushKey)
            ? brushKey
            : (secondary ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush");
        var tb = CreateTabularText(text, 12, BrushOf(key), secondary ? FontWeights.Medium : FontWeights.SemiBold);
        tb.HorizontalAlignment = align;
        tb.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    // --- Grid Layout Factories ---

    private static Grid CreateUniformGrid(int columns, double spacing)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        for (var i = 0; i < columns; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        return grid;
    }

    private static void AddToGrid(Grid grid, FrameworkElement child, int column)
    {
        Grid.SetColumn(child, column);
        grid.Children.Add(child);
    }

    private static Grid CreateCashierRowGrid()
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.65, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        return g;
    }

    private static Grid CreateArAgingRowGrid()
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });  // Student ID
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.85, GridUnitType.Star) }); // Student Name
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Program
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) }); // Current Term
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) }); // Prior Arrears
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });  // Total Balance
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Unpaid Terms
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) }); // Standing
        return g;
    }

    private static Grid CreateProgramMatrixRowGrid()
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.6, GridUnitType.Star) }); // Program
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Y1
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Y2
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Y3
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Y4
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });  // Male
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });  // Female
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });  // Total
        return g;
    }

    private static Grid CreateFacultyRowGrid()
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.85, GridUnitType.Star) }); // Faculty
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });  // Department
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });  // Classes
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Published
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.75, GridUnitType.Star) }); // Pending
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) }); // Status
        return g;
    }

    private static Grid CreateCampusTableRowGrid()
    {
        var g = new Grid { ColumnSpacing = 10 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });  // Code
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.2, GridUnitType.Star) });  // Campus Name
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) }); // Programs
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });  // Distinct Students
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });  // Enrollments
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });  // Share %
        return g;
    }

    // --- Pure Formatting & Tone Helpers ---

    private static void NavigateToRoute(string routeTag) =>
        App.MainWindowInstance?.NavigateToTag(string.IsNullOrWhiteSpace(routeTag) ? "overview" : routeTag);

    private static bool IsCompletedStatus(string? status) =>
        (status ?? string.Empty).Trim().ToLowerInvariant() is "completed" or "done" or "ready" or "succeeded";

    private static bool IsRetryableStatus(string? status) =>
        (status ?? string.Empty).Trim().ToLowerInvariant() is "failed" or "error" or "cancelled" or "canceled";

    private static (string FgKey, string BgKey) ResolveToneBrushKeys(string? tone) =>
        (tone ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "success" => ("KoSuccessBrush", "KoSuccessSoftBrush"),
            "warning" => ("KoWarningBrush", "KoWarningSoftBrush"),
            "danger" or "error" => ("KoDangerBrush", "KoDangerSoftBrush"),
            "info" => ("KoInfoBrush", "KoInfoSoftBrush"),
            "accent" => ("KoBrandAccentTextBrush", "KoBrandAccentSoftBrush"),
            _ => ("TextFillColorSecondaryBrush", "KoSurfaceSubtleBrush"),
        };

    private static (string FgKey, string BgKey) ResolveStandingBrushes(string? standing) =>
        (standing ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "delinquent" or "overdue" or "hold" => ("KoDangerBrush", "KoDangerSoftBrush"),
            "prior arrears" or "arrears" => ("KoWarningBrush", "KoWarningSoftBrush"),
            "payment plan" => ("KoInfoBrush", "KoInfoSoftBrush"),
            "cleared" or "paid" => ("KoSuccessBrush", "KoSuccessSoftBrush"),
            _ => ("TextFillColorSecondaryBrush", "KoSurfaceSubtleBrush"),
        };

    private static (string Label, string FgKey, string BgKey) ResolveFacultyComplianceBadge(FacultyComplianceRowDto row)
    {
        var raw = (row.Status ?? string.Empty).Trim();
        var lower = raw.ToLowerInvariant();
        if (lower is "complete" or "completed" or "published")
        {
            return ("Complete", "KoSuccessBrush", "KoSuccessSoftBrush");
        }
        if (lower is "in progress" or "in_progress")
        {
            return ("In Progress", "KoInfoBrush", "KoInfoSoftBrush");
        }
        if (lower is "overdue" or "late")
        {
            return ("Overdue", "KoDangerBrush", "KoDangerSoftBrush");
        }
        if (lower is "pending")
        {
            return ("Pending", "KoWarningBrush", "KoWarningSoftBrush");
        }

        if (row.ClassesCount > 0 && row.PendingCount == 0 && row.PublishedCount >= row.ClassesCount)
        {
            return ("Complete", "KoSuccessBrush", "KoSuccessSoftBrush");
        }
        if (row.PublishedCount > 0)
        {
            return ("In Progress", "KoInfoBrush", "KoInfoSoftBrush");
        }

        return (string.IsNullOrWhiteSpace(raw) ? "Pending" : raw, "KoWarningBrush", "KoWarningSoftBrush");
    }

    private static string FormatCurrencyCompact(double value) =>
        DashboardDeskHelper.FormatCompactMetric(value, "currency");

    private static string FormatCurrencyExact(double value) =>
        double.IsFinite(value)
            ? $"₱{value.ToString("N2", CultureInfo.InvariantCulture)}"
            : "₱0.00";

    private static string FormatRangeBadge(string? range) =>
        (range ?? "30d").Trim().ToLowerInvariant() switch
        {
            "today" => "Today",
            "7d" => "7D",
            "30d" => "30D",
            "90d" => "90D",
            "term" => "Term",
            var other => other.ToUpperInvariant(),
        };

    private static string FormatTimestamp(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso))
        {
            return string.Empty;
        }

        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.LocalDateTime.ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture);
        }

        return iso;
    }
}
