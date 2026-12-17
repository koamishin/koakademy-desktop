using System.Globalization;
using System.Net;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace KoAkademyDesktop.Views.Dashboards;

public sealed partial class AdminOverviewPage
{
    private static readonly TimeSpan NavigationFreshness = TimeSpan.FromSeconds(20);
    private readonly DashboardSection<DeskPayloadDto> _desk = new("desk metrics");
    private readonly DashboardSection<TransactionAnalyticsDataDto> _finance = new("transaction analytics");
    private readonly DashboardSection<EnrollmentWorkspaceEnvelope> _enrollment = new("enrollment details");
    private readonly DashboardSection<DashboardEcosystemHealthDto> _monitoring = new("system monitoring");
    private CancellationTokenSource? _loadCts;
    private DispatcherQueueTimer? _refreshTimer;
    private (DashboardCacheScope? Scope, string Desk, string Range, bool Preview)? _displayedView;
    private bool _accessDenied;
    private string? _dashboardError;

    private sealed class DashboardSection<T>(string label) where T : class
    {
        public string Label { get; } = label;
        public DashboardSnapshot<T>? Snapshot { get; set; }
        public string? Error { get; set; }
    }

    private async void AdminOverviewPage_Loaded(object sender, RoutedEventArgs e)
    {
        if (_isLoaded)
        {
            return;
        }

        _isLoaded = true;
        _session.ContextChanged += Session_ContextChanged;
        SyncRangeSelectorSelection();
        RestartAutoRefresh();
        await LoadActiveDeskAsync(reloadCatalog: true);
    }

    private void AdminOverviewPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        _session.ContextChanged -= Session_ContextChanged;
        _loadCts?.Cancel();
        _refreshTimer?.Stop();
    }

    private void AdminOverviewPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_isLoaded && !App.Services.GetRequiredService<ThemeService>().IsRefreshingTheme)
        {
            RenderActiveDesk();
            RenderDataStatus();
        }
    }

    private void Session_ContextChanged(object? sender, EventArgs e) =>
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_isLoaded)
            {
                await LoadActiveDeskAsync(reloadCatalog: true);
            }
        });

    private async Task LoadActiveDeskAsync(bool reloadCatalog = false, bool force = false)
    {
        if (!_isLoaded)
        {
            return;
        }

        _loadCts?.Cancel();
        using var load = new CancellationTokenSource();
        _loadCts = load;
        var ct = load.Token;
        var scope = _dashboardService.CaptureCacheScope();
        var token = _session.AccessToken;
        var preview = _session.IsDemoPreview;
        bool IsCurrent() => _isLoaded && !ct.IsCancellationRequested &&
            scope == _dashboardService.CaptureCacheScope() && token == _session.AccessToken && preview == _session.IsDemoPreview;

        _dashboardError = null;
        if (_displayedView is not { } displayed || displayed.Scope != scope || displayed.Preview != preview)
        {
            if (reloadCatalog)
            {
                _availableDesks.Clear();
                BuildDeskSelectorBar();
            }
            ResetDisplayedData();
        }
        RenderDataStatus();

        try
        {
            if (reloadCatalog)
            {
                var desks = _session.Desks;
                var defaultDesk = _session.DefaultDeskId;
                if (desks.Count == 0 && _session.IsAuthenticated)
                {
                    var catalog = await _dashboardService.GetDeskCatalogAsync(ct);
                    if (!IsCurrent())
                    {
                        return;
                    }

                    if (catalog.IsSuccess && catalog.Data is { } data)
                    {
                        desks = data.Desks ?? [];
                        defaultDesk = data.DefaultDeskId ?? defaultDesk;
                    }
                    else
                    {
                        _dashboardError = catalog.ErrorMessage ?? "The dashboard could not load available desks.";
                    }
                }

                _availableDesks = [.. desks];
                _activeDeskId = DashboardDeskHelper.ResolveInitialDeskId(
                    _availableDesks, _hasInitializedDesk ? _activeDeskId : null, defaultDesk, _session.User?.Role);
                _hasInitializedDesk = _availableDesks.Count > 0;
                BuildDeskSelectorBar();
            }

            var view = (scope, _activeDeskId, _activeRange, preview);
            if (_displayedView != view)
            {
                _displayedView = view;
                ResetDisplayedData();
                WorkspaceScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
                RestartAutoRefresh();
            }
            else
            {
                _accessDenied = false;
                RenderHeader();
            }

            if (_availableDesks.Count == 0 || (!preview && scope is null))
            {
                _dashboardError ??= "No dashboard desk is available for this account.";
                return;
            }

            var deskId = _activeDeskId;
            var range = _activeRange;
            var deskKey = $"desk_{deskId}_{range}";
            var financeKey = $"finance_{deskId}_{range}";
            var enrollmentKey = $"enrollments_{deskId}";
            var monitoringKey = $"monitoring_{deskId}";
            var transactions = new Lazy<Task<ApiResult<TransactionAnalyticsDataDto>>>(
                () => _dashboardService.GetTransactionAnalyticsAsync(range, ct));
            var deskRequest = new Lazy<Task<ApiResult<DeskPayloadDto>>>(
                () => _dashboardService.GetDeskPayloadAsync(deskId, range, () => transactions.Value, ct));
            var canDisplay = () => IsCurrent() && !_accessDenied;
            var readLive = force || _session.ConnectionState != ConnectionState.Offline;

            async Task OnDeskAccessDeniedAsync()
            {
                _accessDenied = true;
                _finance.Snapshot = null;
                _enrollment.Snapshot = null;
                _monitoring.Snapshot = null;
                RenderActiveDesk();
                if (scope is not null)
                {
                    await Task.WhenAll(
                        _dashboardService.RemoveSnapshotAsync(scope, financeKey),
                        _dashboardService.RemoveSnapshotAsync(scope, enrollmentKey),
                        _dashboardService.RemoveSnapshotAsync(scope, monitoringKey));
                }
            }

            var deskLoad = LoadSectionAsync(_desk, scope, deskKey, AdminDashboardJsonContext.Default.DeskPayloadDto,
                () => deskRequest.Value, canDisplay, readLive, force, RenderActiveDesk, ct, OnDeskAccessDeniedAsync);
            var otherLoad = deskId switch
            {
                "accounting" => LoadSectionAsync(_finance, scope, financeKey, AdminDashboardJsonContext.Default.TransactionAnalyticsDataDto,
                    () => transactions.Value, canDisplay, readLive, force, () => RenderDashboardDetails(), ct),
                "registrar" or "executive" => LoadSectionAsync(_enrollment, scope, enrollmentKey,
                    EnrollmentManagementJsonContext.Default.EnrollmentWorkspaceEnvelope,
                    () => _enrollmentService.GetWorkspaceAsync(status: "all", ct: ct, bypassCache: true, useDiskCache: false),
                    canDisplay, readLive, force, () => RenderDashboardDetails(), ct),
                "it-admin" => LoadSectionAsync(_monitoring, scope, monitoringKey, AdminDashboardJsonContext.Default.DashboardEcosystemHealthDto,
                    async () =>
                    {
                        await deskLoad;
                        ct.ThrowIfCancellationRequested();
                        if (_accessDenied)
                        {
                            return ApiResult<DashboardEcosystemHealthDto>.Failure("Access to monitoring is unavailable.");
                        }

                        // Use the live desk response when it contains monitoring data.
                        if (deskRequest.IsValueCreated && (await deskRequest.Value) is { IsSuccess: true, Data.EcosystemHealth: { } health })
                        {
                            return ApiResult<DashboardEcosystemHealthDto>.Success(
                                await _dashboardService.EnrichWithPresenceIfNeededAsync(health, ct));
                        }

                        return await _dashboardService.GetMonitoringOverviewAsync(ct);
                    }, canDisplay, readLive, force, () => RenderDashboardDetails(), ct),
                _ => Task.CompletedTask,
            };
            await Task.WhenAll(deskLoad, otherLoad);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsCurrent())
            {
                _dashboardError = ApiErrorParser.DescribeTransportException(ex, "refresh the dashboard");
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, load))
            {
                _loadCts = null;
                if (IsCurrent())
                {
                    RenderDataStatus();
                }
            }
        }
    }

    private async Task LoadSectionAsync<T>(DashboardSection<T> section, DashboardCacheScope? scope,
        string key, JsonTypeInfo<T> typeInfo, Func<Task<ApiResult<T>>> fetch, Func<bool> isCurrent,
        bool readLive, bool force, Action render, CancellationToken ct, Func<Task>? onAccessDenied = null) where T : class
    {
        var cached = section.Snapshot;
        if (cached is null && scope is not null)
        {
            cached = await _dashboardService.ReadSnapshotAsync(scope, key, typeInfo, ct);
            if (!isCurrent())
            {
                return;
            }

            if (cached is not null)
            {
                section.Snapshot = cached;
                render();
                RenderDataStatus();
            }
        }

        if (!isCurrent() || !readLive ||
            (!force && section.Error is null && cached is not null && DateTimeOffset.UtcNow - cached.CheckedAt < NavigationFreshness))
        {
            return;
        }

        var result = await fetch();
        if (!isCurrent())
        {
            return;
        }

        if (result.IsSuccess && result.Data is { } data)
        {
            section.Error = null;
            var snapshot = new DashboardSnapshot<T>(data, DateTimeOffset.UtcNow);
            section.Snapshot = snapshot;
            if (scope is not null)
            {
                _dashboardService.SaveSnapshot(scope, key, snapshot, typeInfo);
            }
            render();
        }
        else
        {
            section.Error = $"Could not refresh {section.Label}. {result.ErrorMessage}".TrimEnd();
            if (result.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                section.Snapshot = null;
                var clearRelated = onAccessDenied?.Invoke() ?? Task.CompletedTask;
                render();
                if (scope is not null)
                {
                    await _dashboardService.RemoveSnapshotAsync(scope, key);
                }
                await clearRelated;
            }
        }
        if (_isLoaded && !ct.IsCancellationRequested)
        {
            RenderDataStatus();
        }
    }

    private void ResetDisplayedData()
    {
        _accessDenied = false;
        _executiveTrendIndex = -1;
        _desk.Snapshot = null;
        _desk.Error = null;
        _finance.Snapshot = null;
        _finance.Error = null;
        _enrollment.Snapshot = null;
        _enrollment.Error = null;
        _monitoring.Snapshot = null;
        _monitoring.Error = null;
        RenderActiveDesk();
    }

    private void RenderDataStatus()
    {
        var isLoading = _loadCts is not null;
        var mainDate = IsItMonitorDeskActive
            ? _monitoring.Snapshot?.CheckedAt ?? (_activeEcosystemHealth is not null ? _desk.Snapshot?.CheckedAt : null)
            : _desk.Snapshot?.CheckedAt;
        if (!IsItMonitorDeskActive && mainDate is not null &&
            DateTimeOffset.TryParse(_activeDeskPayload?.GeneratedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var generatedAt))
        {
            mainDate = generatedAt <= mainDate ? generatedAt : mainDate;
        }
        var offline = _session.ConnectionState == ConnectionState.Offline;
        var errors = new[] { _dashboardError, _desk.Error, _finance.Error, _enrollment.Error, _monitoring.Error }
            .OfType<string>().Distinct().ToArray();
        var partial = errors.Length > 0;
        var hasData = mainDate is not null;
        var stamp = mainDate?.ToLocalTime().ToString("MMM d, h:mm tt");

        DeskLoadingRing.IsActive = isLoading;
        DeskLoadingRing.Visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        DeskSyncStatusDot.Visibility = isLoading ? Visibility.Collapsed : Visibility.Visible;
        var (status, brush) = _session.IsDemoPreview ? ("Demo data", "KoInfoBrush")
            : _accessDenied ? ("Access unavailable", "KoWarningBrush")
            : isLoading && hasData ? ($"Refreshing · {stamp}", "KoInfoBrush")
            : isLoading ? ("Loading dashboard", "KoInfoBrush")
            : offline && hasData ? ($"Offline · saved {stamp}", "KoWarningBrush")
            : partial && hasData ? ($"Last available · {stamp}", "KoWarningBrush")
            : hasData ? ($"Updated {stamp}", "KoSuccessBrush")
            : ("Data unavailable", "KoWarningBrush");

        DeskSyncStatusText.Text = status;
        DeskSyncStatusDot.Fill = BrushOf(brush);
        WorkspaceNoticeBar.Title = hasData ? "Some dashboard data could not refresh" : "Dashboard data is unavailable";
        WorkspaceNoticeBar.Message = string.Join(" ", errors);
        WorkspaceNoticeBar.IsOpen = partial;
        WorkspaceNoticeBar.Visibility = partial ? Visibility.Visible : Visibility.Collapsed;
        var showSkeleton = isLoading && !hasData && !_session.IsDemoPreview;
        DashboardLoadingSkeleton.Visibility = showSkeleton ? Visibility.Visible : Visibility.Collapsed;
        EmptyDashboardPanel.Visibility = !hasData && !isLoading && !_session.IsDemoPreview ? Visibility.Visible : Visibility.Collapsed;
        if (showSkeleton)
        {
            KpiStripGrid.Visibility = Visibility.Collapsed;
            VisualAnalyticsGrid.Visibility = Visibility.Collapsed;
            QuickActionsCard.Visibility = Visibility.Collapsed;
            OperationsGrid.Visibility = Visibility.Collapsed;
            ItMonitorWorkspaceHost.Visibility = Visibility.Collapsed;
        }
        EmptyDashboardTitle.Text = "No dashboard snapshot";
        EmptyDashboardText.Text = offline ? "Reconnect to refresh the data for this desk and date range."
            : "Use Refresh dashboard to try loading this view again.";
    }

    private void RestartAutoRefresh()
    {
        if (_refreshTimer is null)
        {
            _refreshTimer = DispatcherQueue.CreateTimer();
            _refreshTimer.Tick += AutoRefreshTimer_Tick;
        }

        _refreshTimer.Stop();
        _refreshTimer.Interval = TimeSpan.FromSeconds(IsItMonitorDeskActive ? 30 : 60);
        LiveStatsToggle.Content = LiveStatsToggle.IsChecked != true ? "Auto-refresh off"
            : IsItMonitorDeskActive ? "Live · 30s" : "Live · 60s";
        LiveStatsToggle.Visibility = _session.IsDemoPreview ? Visibility.Collapsed : Visibility.Visible;
        TimeRangeComboBox.Visibility = IsItMonitorDeskActive && _availableDesks.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_isLoaded && !_session.IsDemoPreview && LiveStatsToggle.IsChecked == true)
        {
            _refreshTimer.Start();
        }
    }

    private async void AutoRefreshTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        var focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        if (_loadCts is null && !_isDialogOpen && !_accessDenied && _availableDesks.Count > 0 &&
            _session.ConnectionState != ConnectionState.Offline &&
            focused is not (TextBox or ComboBox { IsDropDownOpen: true }))
        {
            await LoadActiveDeskAsync();
        }
    }

    private void LiveStatsToggle_Click(object sender, RoutedEventArgs e) => RestartAutoRefresh();
}
