using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;

namespace KoAkademyDesktop.Services.Api;

public sealed class AdminDashboardService
{
    private readonly HttpClient _httpClient;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _cacheStore;

    // Shared across Transient HttpClient lifetimes so endpoint discovery persists across page switches.
    private static readonly ConcurrentDictionary<string, bool> SupportsDesksEndpointByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SupportsMonitoringEndpointByHost = new(StringComparer.OrdinalIgnoreCase);

    public AdminDashboardService(
        HttpClient httpClient,
        AppSessionContext session,
        LocalResilienceStore cacheStore)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(20);
        _session = session;
        _cacheStore = cacheStore;
    }

    private string CacheScopeId => _session.ActiveServer?.Id ?? "default";
    private string HostKey => _session.ActiveServer?.BaseUrl.TrimEnd('/') ?? "preview";
    private string SchoolScopeSuffix =>
        $"{_session.Context?.CurrentSchoolId?.ToString(CultureInfo.InvariantCulture) ?? "0"}_{_session.Context?.SchoolYearStart.ToString(CultureInfo.InvariantCulture) ?? "0"}_{_session.Context?.Semester.ToString(CultureInfo.InvariantCulture) ?? "0"}";

    public async Task<ApiResult<DeskCatalogDto>> GetDeskCatalogAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<DeskCatalogDto>.Success(BuildSessionCatalogFallback());
        }

        if (SupportsDesksEndpointByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            return ApiResult<DeskCatalogDto>.Success(BuildSessionCatalogFallback());
        }

        var res = await SendGetAsync("/api/v1/admin/desks", AdminDashboardJsonContext.Default.DeskCatalogEnvelope, ct);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsDesksEndpointByHost[HostKey] = true;
            return ApiResult<DeskCatalogDto>.Success(res.Data.Data, res.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(res.StatusCode))
        {
            SupportsDesksEndpointByHost[HostKey] = false;
            return ApiResult<DeskCatalogDto>.Success(BuildSessionCatalogFallback());
        }

        if (_session.Desks.Count > 0)
        {
            return ApiResult<DeskCatalogDto>.Success(BuildSessionCatalogFallback());
        }

        return ApiResult<DeskCatalogDto>.Failure(res.ErrorMessage ?? "Could not load available desks.", status: res.StatusCode);
    }

    public async Task<ApiResult<DeskPayloadDto>> GetDeskPayloadAsync(
        string deskId,
        string range = "30d",
        CancellationToken ct = default)
    {
        var normalizedDesk = NormalizeDeskId(deskId);
        var normalizedRange = NormalizeRange(range);

        if (_session.IsDemoPreview)
        {
            return ApiResult<DeskPayloadDto>.Success(BuildPreviewDeskPayload(normalizedDesk, normalizedRange));
        }

        var cacheKey = $"dashboard_desk_{SchoolScopeSuffix}_{normalizedDesk}_{normalizedRange}";

        if (SupportsDesksEndpointByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            var synthesized = await SynthesizeFallbackDeskAsync(normalizedDesk, normalizedRange, ct);
            if (synthesized.IsSuccess && synthesized.Data is not null)
            {
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, synthesized.Data, AdminDashboardJsonContext.Default.DeskPayloadDto);
            }
            return synthesized;
        }

        var qs = BuildQuery(("range", normalizedRange));
        var res = await SendGetAsync(
            $"/api/v1/admin/desks/{Uri.EscapeDataString(normalizedDesk)}{qs}",
            AdminDashboardJsonContext.Default.DeskPayloadEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsDesksEndpointByHost[HostKey] = true;
            _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, res.Data.Data, AdminDashboardJsonContext.Default.DeskPayloadDto);
            return ApiResult<DeskPayloadDto>.Success(res.Data.Data, res.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(res.StatusCode))
        {
            SupportsDesksEndpointByHost[HostKey] = false;
            var synthesized = await SynthesizeFallbackDeskAsync(normalizedDesk, normalizedRange, ct);
            if (synthesized.IsSuccess && synthesized.Data is not null)
            {
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, synthesized.Data, AdminDashboardJsonContext.Default.DeskPayloadDto);
            }
            return synthesized;
        }

        if (res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                CacheScopeId,
                cacheKey,
                AdminDashboardJsonContext.Default.DeskPayloadDto,
                ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<DeskPayloadDto>.Success(cached);
            }
        }

        return ApiResult<DeskPayloadDto>.Failure(
            res.ErrorMessage ?? $"Could not load {normalizedDesk} desk metrics.",
            status: res.StatusCode);
    }

    public async Task<ApiResult<TransactionAnalyticsDataDto>> GetTransactionAnalyticsAsync(
        string range = "30d",
        CancellationToken ct = default)
    {
        var normalizedRange = NormalizeRange(range);

        if (_session.IsDemoPreview)
        {
            return ApiResult<TransactionAnalyticsDataDto>.Success(BuildPreviewTransactionAnalytics(normalizedRange));
        }

        var cacheKey = $"dashboard_transactions_{SchoolScopeSuffix}_{normalizedRange}";
        var qs = BuildQuery(("range", normalizedRange), ("per_page", "10"));
        var res = await SendGetAsync(
            $"/api/v1/admin/transactions{qs}",
            AdminDashboardJsonContext.Default.TransactionAnalyticsEnvelope,
            ct);

        var resolved = res.Data?.Resolve();
        if (res.IsSuccess && resolved is not null)
        {
            _ = _cacheStore.SaveCacheAsync(
                CacheScopeId,
                cacheKey,
                resolved,
                AdminDashboardJsonContext.Default.TransactionAnalyticsDataDto);
            return ApiResult<TransactionAnalyticsDataDto>.Success(resolved, res.StatusCode ?? HttpStatusCode.OK);
        }

        if (res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                CacheScopeId,
                cacheKey,
                AdminDashboardJsonContext.Default.TransactionAnalyticsDataDto,
                ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<TransactionAnalyticsDataDto>.Success(cached);
            }
        }

        return ApiResult<TransactionAnalyticsDataDto>.Failure(
            res.ErrorMessage ?? "Could not load transaction analytics.",
            status: res.StatusCode);
    }

    public async Task<ApiResult<DashboardEcosystemHealthDto>> GetMonitoringOverviewAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<DashboardEcosystemHealthDto>.Success(BuildPreviewEcosystemHealth());
        }

        var cacheKey = $"dashboard_monitoring_{SchoolScopeSuffix}";

        if (!SupportsMonitoringEndpointByHost.TryGetValue(HostKey, out var supported) || supported)
        {
            var res = await SendGetAsync(
                "/api/v1/admin/monitoring/overview",
                AdminDashboardJsonContext.Default.MonitoringOverviewEnvelope,
                ct);

            if (res.IsSuccess && res.Data?.Data is not null)
            {
                SupportsMonitoringEndpointByHost[HostKey] = true;
                var enriched = await EnrichWithPresenceIfNeededAsync(res.Data.Data, ct);
                _ = _cacheStore.SaveCacheAsync(
                    CacheScopeId,
                    cacheKey,
                    enriched,
                    AdminDashboardJsonContext.Default.DashboardEcosystemHealthDto);
                return ApiResult<DashboardEcosystemHealthDto>.Success(enriched, res.StatusCode ?? HttpStatusCode.OK);
            }

            if (IsUnsupportedEndpointStatus(res.StatusCode))
            {
                SupportsMonitoringEndpointByHost[HostKey] = false;
            }
            else if (res.StatusCode is null)
            {
                var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                    CacheScopeId,
                    cacheKey,
                    AdminDashboardJsonContext.Default.DashboardEcosystemHealthDto,
                    ct);
                if (cached is not null)
                {
                    MarkOfflineCacheFallback(cachedAt);
                    return ApiResult<DashboardEcosystemHealthDto>.Success(cached);
                }

                return ApiResult<DashboardEcosystemHealthDto>.Failure(
                    res.ErrorMessage ?? "Could not load monitoring overview.",
                    status: res.StatusCode);
            }
        }

        // Seamless fallback to /api/v1/admin/portal for servers without /monitoring/overview
        var portalRes = await SendGetAsync(
            "/api/v1/admin/portal",
            AdminDashboardJsonContext.Default.PortalFallbackEnvelope,
            ct);

        if (portalRes.IsSuccess && portalRes.Data is not null)
        {
            var health = await EnrichWithPresenceIfNeededAsync(portalRes.Data.Resolve().ToEcosystemHealth(), ct);
            _ = _cacheStore.SaveCacheAsync(
                CacheScopeId,
                cacheKey,
                health,
                AdminDashboardJsonContext.Default.DashboardEcosystemHealthDto);
            return ApiResult<DashboardEcosystemHealthDto>.Success(health, portalRes.StatusCode ?? HttpStatusCode.OK);
        }

        if (portalRes.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                CacheScopeId,
                cacheKey,
                AdminDashboardJsonContext.Default.DashboardEcosystemHealthDto,
                ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<DashboardEcosystemHealthDto>.Success(cached);
            }
        }

        return ApiResult<DashboardEcosystemHealthDto>.Failure(
            portalRes.ErrorMessage ?? "Could not load system health overview.",
            status: portalRes.StatusCode);
    }

    public async Task<DashboardEcosystemHealthDto> EnrichWithPresenceIfNeededAsync(
        DashboardEcosystemHealthDto health,
        CancellationToken ct = default)
    {
        if (_session.IsDemoPreview || (health.OnlineUsers is not null && health.PlatformTrend7d is not null))
        {
            return health;
        }

        try
        {
            var presRes = await SendGetAsync(
                "/api/v1/admin/presence",
                AdminDashboardJsonContext.Default.AdminPresenceEnvelope,
                ct);

            var data = presRes.IsSuccess ? presRes.Data?.Data : null;
            if (data is null)
            {
                return health;
            }

            var live = data.LivePresence;
            var usage = data.PlatformUsage;

            var platformUsage = health.PlatformUsage7d;
            if (usage is not null)
            {
                platformUsage =
                [
                    new("Web", usage.WebUsers, usage.WebSharePercent),
                    new("Mobile", usage.MobileUsers, usage.MobileSharePercent),
                    new("Desktop", usage.DesktopUsers, usage.DesktopSharePercent),
                ];
            }

            return health with
            {
                OnlineTotal = live is not null && live.OnlineTotal > 0 ? live.OnlineTotal : health.OnlineTotal,
                OnlineWeb = live?.OnlineWeb ?? health.OnlineWeb,
                OnlineMobile = live?.OnlineMobile ?? health.OnlineMobile,
                OnlineDesktop = live?.OnlineDesktop ?? health.OnlineDesktop,
                OnlineBoth = live?.OnlineBoth ?? health.OnlineBoth,
                OnlineStudents = live is not null && live.OnlineTotal > 0 ? live.OnlineStudents : health.OnlineStudents,
                OnlineFaculty = live is not null && live.OnlineTotal > 0 ? live.OnlineFaculty : health.OnlineFaculty,
                OnlineAdmins = live is not null && live.OnlineTotal > 0 ? live.OnlineAdmins : health.OnlineAdmins,
                OnlineWindowMinutes = live?.WindowMinutes ?? health.OnlineWindowMinutes,
                PlatformUsage7d = platformUsage,
                PlatformTrend7d = health.PlatformTrend7d ?? usage?.DailyTrend,
                WebCurrentVersion = health.WebCurrentVersion ?? live?.WebCurrentVersion,
                LatestMobileVersion = health.LatestMobileVersion ?? live?.LatestMobileVersion,
                LatestDesktopVersion = health.LatestDesktopVersion ?? live?.LatestDesktopVersion,
                OnlineWebVersions = health.OnlineWebVersions ?? live?.OnlineWebVersions,
                OnlineAppVersions = health.OnlineAppVersions ?? live?.OnlineAppVersions,
                OnlineDesktopVersions = health.OnlineDesktopVersions ?? live?.OnlineDesktopVersions,
                OnlineUsers = health.OnlineUsers ?? live?.OnlineUsers,
            };
        }
        catch
        {
            return health;
        }
    }

    // --- Older-Server Graceful Synthesis ---

    private async Task<ApiResult<DeskPayloadDto>> SynthesizeFallbackDeskAsync(
        string deskId,
        string range,
        CancellationToken ct)
    {
        var counts = _session.SidebarCounts;
        var scope = BuildCurrentScope();
        var periodLabel = _session.ActiveTermDisplay;
        var generatedAt = DateTimeOffset.Now.ToString("O");

        if (string.Equals(deskId, "accounting", StringComparison.OrdinalIgnoreCase))
        {
            var txRes = await GetTransactionAnalyticsAsync(range, ct);
            var tx = txRes.IsSuccess ? txRes.Data : null;

            var totalVolume = tx?.TotalVolume ?? 0;
            var todayVolume = tx?.TodayVolume ?? 0;
            var todayCount = tx?.TodayCount ?? 0;
            var totalCount = tx?.TotalCount ?? 0;
            var avgTicket = tx?.AverageTicket ?? (totalCount > 0 ? totalVolume / totalCount : 0);

            var trendPoints = tx?.DailySeries?
                .Select(p => new DashboardTrendPointDto(p.Date, p.DisplayLabel, p.Amount, p.Count))
                .ToList() ?? [];

            var methodRows = tx?.Methods?
                .Select(m => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["channel"] = m.DisplayLabel,
                    ["count"] = m.Count.ToString("N0", CultureInfo.InvariantCulture),
                    ["amount"] = DashboardDeskHelper.FormatCompactMetric(m.Amount, "currency"),
                    ["share"] = DashboardDeskHelper.FormatCompactMetric(m.Percent, "percent"),
                })
                .ToList() ?? [];

            var payload = new DeskPayloadDto(
                Id: "accounting",
                Title: "Accounting & Cashier Desk",
                Description: "Live collections, payment mix, and cashier postings synthesized from transaction ledger.",
                PeriodLabel: periodLabel,
                Range: range,
                GeneratedAt: generatedAt,
                Scope: scope,
                Kpis:
                [
                    new("Collected Volume", DashboardDeskHelper.FormatCompactMetric(totalVolume, "currency"), $"{totalCount:N0} posted receipts ({RangeCaption(range)})", "success", "currency", tx?.PeriodGrowthPercent, trendPoints.Select(p => p.Value).ToList()),
                    new("Today's Collections", DashboardDeskHelper.FormatCompactMetric(todayVolume, "currency"), $"{todayCount:N0} transactions today", "accent", "currency"),
                    new("Average Receipt", DashboardDeskHelper.FormatCompactMetric(avgTicket, "currency"), "Per posted payment entry", "info", "currency"),
                    new("Active Students", DashboardDeskHelper.FormatCompactMetric(counts?.Students ?? 0, "number"), "In current campus scope", "neutral", "number"),
                ],
                Queues:
                [
                    new("cashier-pos", "Open Cashier Desk & POS", "Post student tuition, miscellaneous fees, and official receipts", todayCount, "info", "finance", "/administrators/finance/cashier", "\uE8C7"),
                    new("tuition-requests", "Review Tuition Update Requests", "Verify bank transfer slips, GCash references, and discount memos", 0, "warning", "finance", "/administrators/finance/tuition-requests", "\uE8A5"),
                ],
                Trends: trendPoints.Count > 0
                    ? [new("collections_trend", "Daily Collections", $"Posted receipts across {RangeCaption(range)}", "amount", "currency", trendPoints)]
                    : [],
                Tables: methodRows.Count > 0
                    ?
                    [
                        new(
                            "payment_channels",
                            "Collection Channels",
                            "Payment volume grouped by payment method",
                            [
                                new("channel", "Method", "left"),
                                new("count", "Receipts", "right", "number"),
                                new("amount", "Amount", "right", "currency"),
                                new("share", "Share", "right", "percent"),
                            ],
                            methodRows),
                    ]
                    : [],
                FinanceSnapshot: new DashboardFinanceSnapshotDto(
                    TotalRevenue: totalVolume,
                    TotalCollectibles: 0,
                    TotalAssessed: totalVolume,
                    CollectionRate: totalVolume > 0 ? 100.0 : 0.0,
                    FullyPaidCount: 0,
                    OutstandingCount: 0,
                    TodayCollection: todayVolume,
                    TodayTransactions: todayCount,
                    PriorArrearsTotal: 0,
                    PriorArrearsCount: 0,
                    PendingTuitionRequestsCount: 0));

            return ApiResult<DeskPayloadDto>.Success(payload);
        }

        if (string.Equals(deskId, "it-admin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(deskId, "executive", StringComparison.OrdinalIgnoreCase))
        {
            var portalTask = SendGetAsync("/api/v1/admin/portal", AdminDashboardJsonContext.Default.PortalFallbackEnvelope, ct);
            Task<ApiResult<TransactionAnalyticsDataDto>>? txTask = string.Equals(deskId, "executive", StringComparison.OrdinalIgnoreCase)
                ? GetTransactionAnalyticsAsync(range, ct)
                : null;

            await portalTask;
            var portalData = portalTask.Result.IsSuccess ? portalTask.Result.Data?.Resolve() : null;
            var health = portalData?.ToEcosystemHealth();

            TransactionAnalyticsDataDto? tx = null;
            if (txTask is not null)
            {
                var txRes = await txTask;
                tx = txRes.IsSuccess ? txRes.Data : null;
            }

            if (string.Equals(deskId, "it-admin", StringComparison.OrdinalIgnoreCase))
            {
                var online = health?.OnlineTotal ?? 0;
                var pendingJobs = health?.PendingJobs ?? 0;
                var failedJobs = health?.FailedJobs ?? 0;
                var diskPct = health?.DiskUsedPercent ?? 0;
                var openTickets = health?.OpenTicketsCount ?? 0;

                var payload = new DeskPayloadDto(
                    Id: "it-admin",
                    Title: "IT & System Desk",
                    Description: "Live platform presence, queue telemetry, and system operations.",
                    PeriodLabel: periodLabel,
                    Range: range,
                    GeneratedAt: generatedAt,
                    Scope: scope,
                    Kpis:
                    [
                        new("Online Now", DashboardDeskHelper.FormatCompactMetric(online, "number"), $"{health?.OnlineStudents ?? 0} students · {health?.OnlineFaculty ?? 0} faculty · {health?.OnlineAdmins ?? 0} staff", "info", "number"),
                        new("Queue Backlog", DashboardDeskHelper.FormatCompactMetric(pendingJobs, "number"), failedJobs > 0 ? $"{failedJobs} failed jobs require retry" : "No failed queue jobs", failedJobs > 0 ? "danger" : "success", "number"),
                        new("Disk Utilization", DashboardDeskHelper.FormatCompactMetric(diskPct, "percent"), "Server storage footprint", diskPct >= 85 ? "danger" : (diskPct >= 70 ? "warning" : "neutral"), "percent"),
                        new("Open Tickets", DashboardDeskHelper.FormatCompactMetric(openTickets, "number"), $"{counts?.Users ?? 0:N0} managed portal accounts", openTickets > 0 ? "warning" : "success", "number"),
                    ],
                    Queues:
                    [
                        new("it-failed-jobs", "Failed Background Jobs", "Inspect and retry failed queue workers", failedJobs, failedJobs > 0 ? "danger" : "success", "administration", "/administrators/monitoring", "\uE9D9"),
                        new("it-tickets", "Open Help Tickets", "Respond to campus technical and account support tickets", openTickets, openTickets > 0 ? "warning" : "info", "administration", "/administrators/help-tickets", "\uE897"),
                        new("it-users", "Manage Portal Accounts", "Review active staff, MFA posture, and suspended users", counts?.Users ?? 0, "neutral", "administration", "/administrators/users", "\uEA18"),
                    ],
                    Trends: health?.Activity7d is { Count: > 0 }
                        ? [new("platform_activity_7d", "7-Day Platform Activity", "Daily authenticated requests across all clients", "value", "number", health.Activity7d)]
                        : [],
                    EcosystemHealth: health);

                return ApiResult<DeskPayloadDto>.Success(payload);
            }

            // Executive fallback
            var totalStudents = portalData?.Stats?.Students > 0 ? portalData.Stats.Students : (counts?.Students ?? 0);
            var totalEnrollments = portalData?.Stats?.Enrollments > 0 ? portalData.Stats.Enrollments : (counts?.Enrollments ?? 0);
            var totalClasses = portalData?.Stats?.Classes > 0 ? portalData.Stats.Classes : (counts?.Classes ?? 0);
            var totalFaculty = portalData?.Stats?.Faculties > 0 ? portalData.Stats.Faculties : (counts?.Faculties ?? 0);
            var revenue = tx?.TotalVolume > 0 ? tx.TotalVolume : (portalData?.Stats?.TotalRevenue ?? 0);
            var collectibles = portalData?.Stats?.TotalCollectibles ?? 0;
            var assessed = revenue + collectibles;
            var rate = assessed > 0 ? Math.Clamp(revenue / assessed * 100.0, 0.0, 100.0) : 0.0;

            var execTrends = new List<DashboardTrendDto>();
            if (tx?.DailySeries is { Count: > 0 })
            {
                execTrends.Add(new(
                    "collections_trend",
                    "Daily Collections",
                    $"Posted collections over {RangeCaption(range)}",
                    "amount",
                    "currency",
                    tx.DailySeries.Select(p => new DashboardTrendPointDto(p.Date, p.DisplayLabel, p.Amount, p.Count)).ToList()));
            }
            else if (health?.Activity7d is { Count: > 0 })
            {
                execTrends.Add(new(
                    "activity_7d",
                    "Platform Activity",
                    "Recent 7-day institutional activity",
                    "value",
                    "number",
                    health.Activity7d));
            }

            var execPayload = new DeskPayloadDto(
                Id: "executive",
                Title: "Executive Desk",
                Description: "Institutional enrollment, revenue performance, and live campus operations.",
                PeriodLabel: periodLabel,
                Range: range,
                GeneratedAt: generatedAt,
                Scope: scope,
                Kpis:
                [
                    new("Active Students", DashboardDeskHelper.FormatCompactMetric(totalStudents, "number"), $"{totalEnrollments:N0} current-term enrollments", "accent", "number"),
                    new("Collected Revenue", DashboardDeskHelper.FormatCompactMetric(revenue, "currency"), tx is not null ? $"{tx.TotalCount:N0} receipts ({RangeCaption(range)})" : "Current term posted payments", "success", "currency", tx?.PeriodGrowthPercent),
                    new("Active Classes", DashboardDeskHelper.FormatCompactMetric(totalClasses, "number"), $"{totalFaculty:N0} faculty · {counts?.Rooms ?? 0:N0} rooms", "info", "number"),
                    new("Portal Accounts", DashboardDeskHelper.FormatCompactMetric(counts?.Users ?? 0, "number"), health is not null ? $"{health.OnlineTotal:N0} currently online" : $"{counts?.Departments ?? 0:N0} departments", "neutral", "number"),
                ],
                Queues:
                [
                    new("exec-enrollments", "Active Enrollments Queue", "Track pending admissions and term enrollment completion", totalEnrollments, "info", "enrollments", "/administrators/enrollments", "\uE7BE"),
                    new("exec-finance", "Finance & Cashier Operations", "Monitor daily collections and tuition reconciliation", tx?.TodayCount ?? 0, "success", "finance", "/administrators/finance", "\uE8C7"),
                    new("exec-academics", "Classes & Faculty Schedules", "Inspect section capacity and teaching loads", totalClasses, "neutral", "academics", "/administrators/classes", "\uE82D"),
                ],
                Trends: execTrends,
                FinanceSnapshot: (revenue > 0 || collectibles > 0)
                    ? new DashboardFinanceSnapshotDto(
                        TotalRevenue: revenue,
                        TotalCollectibles: collectibles,
                        TotalAssessed: assessed,
                        CollectionRate: rate,
                        TodayCollection: tx?.TodayVolume ?? 0,
                        TodayTransactions: tx?.TodayCount ?? 0)
                    : null,
                EcosystemHealth: health);

            return ApiResult<DeskPayloadDto>.Success(execPayload);
        }

        // Registrar, Academic, Student Affairs, HR synthesized fallback from sidebar counts
        var deskMeta = _session.Desks.FirstOrDefault(d => string.Equals(d.Id, deskId, StringComparison.OrdinalIgnoreCase));
        var fallbackPayload = deskId switch
        {
            "registrar" => new DeskPayloadDto(
                Id: "registrar",
                Title: deskMeta?.Title ?? "Registrar Desk",
                Description: deskMeta?.Description ?? "Admissions queue, student records, documents, and clearances.",
                PeriodLabel: periodLabel,
                Range: range,
                GeneratedAt: generatedAt,
                Scope: scope,
                Kpis:
                [
                    new("Enrolled Students", DashboardDeskHelper.FormatCompactMetric(counts?.Students ?? 0, "number"), "Active campus directory", "accent", "number"),
                    new("Active Enrollments", DashboardDeskHelper.FormatCompactMetric(counts?.Enrollments ?? 0, "number"), periodLabel, "info", "number"),
                    new("Academic Sections", DashboardDeskHelper.FormatCompactMetric(counts?.Classes ?? 0, "number"), $"{counts?.Departments ?? 0:N0} departments", "neutral", "number"),
                    new("Unread Alerts", DashboardDeskHelper.FormatCompactMetric(counts?.UnreadNotifications ?? 0, "number"), "Pending registrar notifications", (counts?.UnreadNotifications ?? 0) > 0 ? "warning" : "success", "number"),
                ],
                Queues:
                [
                    new("reg-enrollments", "Review Enrollments", "Verify submitted enrollment packets and section assignments", counts?.Enrollments ?? 0, "warning", "enrollments", "/administrators/enrollments", "\uE7BE"),
                    new("reg-documents", "Student Documents Hub", "Audit birth certificates, Form 138, and transfer credentials", 0, "info", "students.documents", "/administrators/students/documents", "\uE8A5"),
                    new("reg-duplicates", "Duplicate Record Screening", "Resolve potential duplicate student profiles", 0, "neutral", "students.duplicates", "/administrators/students/duplicates", "\uEA3C"),
                ]),
            "academic" => new DeskPayloadDto(
                Id: "academic",
                Title: deskMeta?.Title ?? "Academic Desk",
                Description: deskMeta?.Description ?? "Sections, faculty load, curriculum, and room schedules.",
                PeriodLabel: periodLabel,
                Range: range,
                GeneratedAt: generatedAt,
                Scope: scope,
                Kpis:
                [
                    new("Active Classes", DashboardDeskHelper.FormatCompactMetric(counts?.Classes ?? 0, "number"), periodLabel, "accent", "number"),
                    new("Active Faculty", DashboardDeskHelper.FormatCompactMetric(counts?.Faculties ?? 0, "number"), "Assigned instructors", "info", "number"),
                    new("Classrooms & Labs", DashboardDeskHelper.FormatCompactMetric(counts?.Rooms ?? 0, "number"), $"{counts?.Departments ?? 0:N0} departments", "neutral", "number"),
                    new("Student Population", DashboardDeskHelper.FormatCompactMetric(counts?.Students ?? 0, "number"), "Across active sections", "success", "number"),
                ],
                Queues:
                [
                    new("acad-classes", "Manage Class Sections", "Review section capacities, room assignments, and schedules", counts?.Classes ?? 0, "info", "academics", "/administrators/classes", "\uE82D"),
                    new("acad-waitlists", "Section Waitlists", "Approve or balance over-subscribed sections", 0, "warning", "enrollments.waitlists", "/administrators/enrollments/waitlists", "\uE916"),
                ]),
            "student-affairs" => new DeskPayloadDto(
                Id: "student-affairs",
                Title: deskMeta?.Title ?? "Student Affairs Desk",
                Description: deskMeta?.Description ?? "Student welfare, clearances, holds, and campus engagement.",
                PeriodLabel: periodLabel,
                Range: range,
                GeneratedAt: generatedAt,
                Scope: scope,
                Kpis:
                [
                    new("Student Body", DashboardDeskHelper.FormatCompactMetric(counts?.Students ?? 0, "number"), "Active student records", "accent", "number"),
                    new("Term Enrollments", DashboardDeskHelper.FormatCompactMetric(counts?.Enrollments ?? 0, "number"), periodLabel, "info", "number"),
                    new("Departments", DashboardDeskHelper.FormatCompactMetric(counts?.Departments ?? 0, "number"), "Academic units supported", "neutral", "number"),
                    new("Pending Alerts", DashboardDeskHelper.FormatCompactMetric(counts?.UnreadNotifications ?? 0, "number"), "Student affairs notifications", "warning", "number"),
                ],
                Queues:
                [
                    new("osa-students", "Student Clearances & Holds", "Review active holds and clearance standings", counts?.Students ?? 0, "info", "students", "/administrators/students", "\uE716"),
                    new("osa-documents", "Good Moral & Student Docs", "Verify student compliance documentation", 0, "neutral", "students.documents", "/administrators/students/documents", "\uE8A5"),
                ]),
            "hr" => new DeskPayloadDto(
                Id: "hr",
                Title: deskMeta?.Title ?? "Human Resources Desk",
                Description: deskMeta?.Description ?? "Faculty staffing, department rosters, and personnel compliance.",
                PeriodLabel: periodLabel,
                Range: range,
                GeneratedAt: generatedAt,
                Scope: scope,
                Kpis:
                [
                    new("Faculty Roster", DashboardDeskHelper.FormatCompactMetric(counts?.Faculties ?? 0, "number"), "Active teaching personnel", "accent", "number"),
                    new("Portal Staff Accounts", DashboardDeskHelper.FormatCompactMetric(counts?.Users ?? 0, "number"), "Administrative & academic staff", "info", "number"),
                    new("Academic Units", DashboardDeskHelper.FormatCompactMetric(counts?.Departments ?? 0, "number"), "Active departments", "neutral", "number"),
                    new("Active Classes", DashboardDeskHelper.FormatCompactMetric(counts?.Classes ?? 0, "number"), "Current faculty assignments", "success", "number"),
                ],
                Queues:
                [
                    new("hr-faculty", "Faculty Directory & Load", "Inspect teaching assignments across departments", counts?.Faculties ?? 0, "info", "academics", "/administrators/faculty", "\uE82D"),
                    new("hr-users", "Staff Accounts & Access", "Manage role permissions and account standing", counts?.Users ?? 0, "neutral", "administration", "/administrators/users", "\uEA18"),
                ]),
            _ => new DeskPayloadDto(
                Id: deskId,
                Title: deskMeta?.Title ?? "Institutional Desk",
                Description: deskMeta?.Description ?? "Live institutional workspace metrics.",
                PeriodLabel: periodLabel,
                Range: range,
                GeneratedAt: generatedAt,
                Scope: scope,
                Kpis:
                [
                    new("Students", DashboardDeskHelper.FormatCompactMetric(counts?.Students ?? 0, "number"), periodLabel, "accent", "number"),
                    new("Enrollments", DashboardDeskHelper.FormatCompactMetric(counts?.Enrollments ?? 0, "number"), "Current term", "info", "number"),
                    new("Classes", DashboardDeskHelper.FormatCompactMetric(counts?.Classes ?? 0, "number"), $"{counts?.Faculties ?? 0:N0} faculty", "neutral", "number"),
                    new("Accounts", DashboardDeskHelper.FormatCompactMetric(counts?.Users ?? 0, "number"), $"{counts?.Departments ?? 0:N0} departments", "neutral", "number"),
                ]),
        };

        return ApiResult<DeskPayloadDto>.Success(fallbackPayload);
    }

    // --- Rich Demo Preview Data Generators (All 7 Institutional Desks) ---

    private DeskPayloadDto BuildPreviewDeskPayload(string deskId, string range)
    {
        var scope = BuildCurrentScope();
        var schoolLabel = _session.ActiveSchoolDisplay;
        var termLabel = _session.ActiveTermDisplay;
        var generatedAt = DateTimeOffset.Now.ToString("O");
        var scale = RangeMultiplier(range);

        return deskId switch
        {
            "registrar" => BuildPreviewRegistrarDesk(scope, schoolLabel, termLabel, range, generatedAt, scale),
            "accounting" => BuildPreviewAccountingDesk(scope, schoolLabel, termLabel, range, generatedAt, scale),
            "academic" => BuildPreviewAcademicDesk(scope, schoolLabel, termLabel, range, generatedAt, scale),
            "student-affairs" => BuildPreviewStudentAffairsDesk(scope, schoolLabel, termLabel, range, generatedAt, scale),
            "hr" => BuildPreviewHrDesk(scope, schoolLabel, termLabel, range, generatedAt, scale),
            "it-admin" => BuildPreviewItAdminDesk(scope, schoolLabel, termLabel, range, generatedAt, scale),
            _ => BuildPreviewExecutiveDesk(scope, schoolLabel, termLabel, range, generatedAt, scale),
        };
    }

    private DeskPayloadDto BuildPreviewExecutiveDesk(
        DeskScopeDto scope,
        string schoolLabel,
        string termLabel,
        string range,
        string generatedAt,
        double scale)
    {
        var totalRevenue = Math.Round(12_420_000 * scale);
        var totalCollectibles = Math.Round(3_240_000 * scale);
        var totalAssessed = totalRevenue + totalCollectibles;
        var collectionRate = Math.Round(totalRevenue / totalAssessed * 100.0, 1);

        var enrollmentPoints = BuildDailySeries(range, [42, 58, 65, 51, 74, 88, 79, 92, 68, 84, 96, 112, 98, 105]);
        var collectionPoints = BuildDailySeries(range, [415000, 520000, 488000, 612000, 594000, 728000, 645000, 792000, 684000, 815000, 760000, 910000, 845000, 892000]);

        return new DeskPayloadDto(
            Id: "executive",
            Title: "Executive Desk",
            Description: $"Institutional enrollment, tuition collection, and campus health for {schoolLabel}.",
            PeriodLabel: termLabel,
            Range: range,
            GeneratedAt: generatedAt,
            Scope: scope,
            Kpis:
            [
                new("Total Enrollment", "1,248", $"Active students · {termLabel}", "accent", "number", 8.4, [920, 980, 1035, 1110, 1168, 1212, 1248]),
                new("Collection Rate", $"{collectionRate:F1}%", $"{DashboardDeskHelper.FormatCompactMetric(totalRevenue, "currency")} of {DashboardDeskHelper.FormatCompactMetric(totalAssessed, "currency")}", "success", "percent", 3.2, [68.4, 71.0, 73.2, 75.5, 77.1, 78.6, collectionRate]),
                new("Outstanding Balance", DashboardDeskHelper.FormatCompactMetric(totalCollectibles, "currency"), "258 student accounts with balance", "warning", "currency", -4.8, [4.6, 4.3, 4.1, 3.8, 3.6, 3.4, 3.24]),
                new("Active Classes", "158", "84 faculty · 91.4% section fill", "info", "number", 2.1, [146, 148, 150, 152, 154, 156, 158]),
            ],
            Queues:
            [
                new("exec-q1", "Pending Enrollment Verifications", "Submitted registration packets awaiting registrar sign-off", 18, "warning", "enrollments", "/administrators/enrollments", "\uE7BE"),
                new("exec-q2", "Tuition Update Requests", "Student bank transfer & GCash slips awaiting cashier posting", 9, "warning", "finance", "/administrators/finance/tuition-requests", "\uE8C7"),
                new("exec-q3", "Pending Document Reviews", "Uploaded PSA, Form 138, and transfer credentials", 14, "info", "students.documents", "/administrators/students/documents", "\uE8A5"),
                new("exec-q4", "Unpublished Class Grades", "Sections still finalizing midterm or final grade sheets", 11, "neutral", "academics", "/administrators/classes", "\uE82D"),
            ],
            Trends:
            [
                new("exec_collections", "Collections Trajectory", $"Daily posted revenue ({RangeCaption(range)})", "value", "currency", collectionPoints),
                new("exec_enrollments", "Enrollment Velocity", $"Confirmed registrations ({RangeCaption(range)})", "value", "number", enrollmentPoints),
            ],
            Tables:
            [
                new(
                    "exec_program_summary",
                    "Program Performance Summary",
                    $"Enrollment standing and collection rate across {schoolLabel}",
                    [
                        new("program", "Program", "left"),
                        new("students", "Enrolled", "right", "number"),
                        new("collected", "Collected", "right", "currency"),
                        new("rate", "Collection %", "right", "percent"),
                    ],
                    [
                        new() { ["program"] = "BS Computer Science (BSCS)", ["students"] = "368", ["collected"] = "₱3.8M", ["rate"] = "83.4%" },
                        new() { ["program"] = "BS Information Technology (BSIT)", ["students"] = "342", ["collected"] = "₱3.4M", ["rate"] = "80.1%" },
                        new() { ["program"] = "BS Accountancy (BSA)", ["students"] = "224", ["collected"] = "₱2.5M", ["rate"] = "78.6%" },
                        new() { ["program"] = "BS Business Administration (BSBA)", ["students"] = "186", ["collected"] = "₱1.6M", ["rate"] = "74.9%" },
                        new() { ["program"] = "BS Electrical Engineering (BSEE)", ["students"] = "128", ["collected"] = "₱1.1M", ["rate"] = "76.2%" },
                    ]),
            ],
            FinanceSnapshot: new DashboardFinanceSnapshotDto(
                TotalRevenue: totalRevenue,
                TotalCollectibles: totalCollectibles,
                TotalAssessed: totalAssessed,
                CollectionRate: collectionRate,
                FullyPaidCount: 990,
                OutstandingCount: 258,
                TodayCollection: 184_500,
                TodayTransactions: 29,
                PriorArrearsTotal: 412_800,
                PriorArrearsCount: 34,
                PendingTuitionRequestsCount: 9),
            MultiCampus:
            [
                new(1, "School of Arts & Sciences", "SAS", 564, 590, 14),
                new(2, "College of Engineering", "COE", 412, 428, 11),
                new(3, "School of Business", "SBA", 272, 294, 8),
            ],
            Demographics:
            [
                new("BSCS", 368, 29.5, 3_820_000),
                new("BSIT", 342, 27.4, 3_410_000),
                new("BSA", 224, 17.9, 2_510_000),
                new("BSBA", 186, 14.9, 1_580_000),
                new("BSEE", 128, 10.3, 1_100_000),
            ],
            DataQuality: new DashboardDataQualityDto(
                TotalRecords: 1248,
                ScorePercent: 94.6,
                MissingSexCount: 9,
                UnclassifiedIntakeCount: 15,
                PendingDocumentsCount: 27,
                PendingCredentialsCount: 16,
                Issues:
                [
                    new("Pending Admission Documents", 27, "warning"),
                    new("Unverified Transfer Credentials", 16, "info"),
                    new("Unclassified Student Intake Type", 15, "info"),
                    new("Missing Gender / Sex Field", 9, "neutral"),
                ]),
            GradeRelease: new DashboardGradeReleaseDto(
                TotalClasses: 158,
                Published: 124,
                InProgress: 23,
                Unstarted: 11,
                WaitlistedCount: 19),
            EcosystemHealth: BuildPreviewEcosystemHealth());
    }

    private DeskPayloadDto BuildPreviewRegistrarDesk(
        DeskScopeDto scope,
        string schoolLabel,
        string termLabel,
        string range,
        string generatedAt,
        double scale)
    {
        var intakePoints = BuildDailySeries(range, [18, 26, 31, 22, 38, 44, 35, 49, 41, 52, 46, 58, 51, 47]);
        var verifiedCount = (int)Math.Round(1184 * Math.Min(1.0, 0.85 + 0.15 * scale));

        return new DeskPayloadDto(
            Id: "registrar",
            Title: "Registrar Desk",
            Description: $"Admissions pipeline, student documents, clearances, and record integrity for {schoolLabel}.",
            PeriodLabel: termLabel,
            Range: range,
            GeneratedAt: generatedAt,
            Scope: scope,
            Kpis:
            [
                new("Verified Enrollments", verifiedCount.ToString("N0", CultureInfo.InvariantCulture), $"94.9% of {termLabel} registrants", "success", "number", 6.8, [720, 810, 895, 970, 1042, 1118, verifiedCount]),
                new("Pending Verifications", "18", "6 freshmen · 8 continuing · 4 transferees", "warning", "number", -14.2, [42, 39, 34, 29, 25, 21, 18]),
                new("Record Quality Score", "94.6%", "67 records with minor metadata gaps", "info", "percent", 2.4, [89.5, 90.8, 91.9, 92.6, 93.4, 94.1, 94.6]),
                new("Active Holds & Waitlists", "31", "12 clearance holds · 19 section waitlists", "danger", "number", -5.0, [44, 41, 38, 37, 35, 33, 31]),
            ],
            Queues:
            [
                new("reg-pending", "Pending Enrollment Approvals", "Review assessed subjects and confirm official enrollment", 18, "warning", "enrollments", "/administrators/enrollments", "\uE7BE"),
                new("reg-docs", "Document Verification Queue", "PSA birth certificates, Form 138, and Honorable Dismissal", 27, "warning", "students.documents", "/administrators/students/documents", "\uE8A5"),
                new("reg-waitlist", "Over-Subscribed Section Waitlists", "Allocate seats or open additional lab sections", 19, "info", "enrollments.waitlists", "/administrators/enrollments/waitlists", "\uE916"),
                new("reg-dupes", "Potential Duplicate Profiles", "Review name + birthdate collisions before final lock", 4, "danger", "students.duplicates", "/administrators/students/duplicates", "\uEA3C"),
            ],
            Trends:
            [
                new("reg_velocity", "Daily Enrollment Approvals", $"Registrar-verified registrations ({RangeCaption(range)})", "value", "number", intakePoints),
            ],
            Tables:
            [
                new(
                    "reg_intake_cohort",
                    "Enrollment Breakdown by Intake Type",
                    $"Current term cohort standing for {schoolLabel}",
                    [
                        new("cohort", "Intake Category", "left"),
                        new("submitted", "Submitted", "right", "number"),
                        new("enrolled", "Enrolled", "right", "number"),
                        new("pending_docs", "Pending Docs", "right", "number"),
                    ],
                    [
                        new() { ["cohort"] = "Continuing / Regular", ["submitted"] = "842", ["enrolled"] = "824", ["pending_docs"] = "5" },
                        new() { ["cohort"] = "Incoming Freshmen", ["submitted"] = "286", ["enrolled"] = "254", ["pending_docs"] = "14" },
                        new() { ["cohort"] = "Transferees", ["submitted"] = "78", ["enrolled"] = "66", ["pending_docs"] = "6" },
                        new() { ["cohort"] = "Returnees & Shiftees", ["submitted"] = "42", ["enrolled"] = "40", ["pending_docs"] = "2" },
                    ]),
            ],
            Demographics:
            [
                new("Continuing", 842, 67.5),
                new("Freshmen", 286, 22.9),
                new("Transferees", 78, 6.2),
                new("Returnees / Shiftees", 42, 3.4),
            ],
            DataQuality: new DashboardDataQualityDto(
                TotalRecords: 1248,
                ScorePercent: 94.6,
                MissingSexCount: 9,
                UnclassifiedIntakeCount: 15,
                PendingDocumentsCount: 27,
                PendingCredentialsCount: 16,
                Issues:
                [
                    new("Pending Admission Documents", 27, "warning"),
                    new("Pending Transfer Credentials", 16, "warning"),
                    new("Unclassified Student Intake", 15, "info"),
                    new("Missing Sex / Gender Field", 9, "neutral"),
                ]),
            GradeRelease: new DashboardGradeReleaseDto(
                TotalClasses: 158,
                Published: 124,
                InProgress: 23,
                Unstarted: 11,
                WaitlistedCount: 19));
    }

    private DeskPayloadDto BuildPreviewAccountingDesk(
        DeskScopeDto scope,
        string schoolLabel,
        string termLabel,
        string range,
        string generatedAt,
        double scale)
    {
        var totalRevenue = Math.Round(12_420_000 * scale);
        var totalCollectibles = Math.Round(3_240_000 * scale);
        var totalAssessed = totalRevenue + totalCollectibles;
        var collectionRate = Math.Round(totalRevenue / totalAssessed * 100.0, 1);

        var dailyCollections = BuildDailySeries(range, [382000, 468000, 515000, 442000, 628000, 710000, 590000, 685000, 742000, 810000, 695000, 848000, 776000, 892000]);

        return new DeskPayloadDto(
            Id: "accounting",
            Title: "Accounting & Cashier Desk",
            Description: $"Daily collections, payment posting, receivables, and tuition requests for {schoolLabel}.",
            PeriodLabel: termLabel,
            Range: range,
            GeneratedAt: generatedAt,
            Scope: scope,
            Kpis:
            [
                new("Total Collections", DashboardDeskHelper.FormatCompactMetric(totalRevenue, "currency"), $"Posted receipts ({RangeCaption(range)})", "success", "currency", 11.4, [4.2, 5.6, 6.8, 8.1, 9.5, 11.1, 12.42]),
                new("Collection Efficiency", $"{collectionRate:F1}%", "990 fully paid · 258 with balance", "accent", "percent", 3.6, [68.2, 70.5, 72.8, 74.9, 76.4, 78.1, collectionRate]),
                new("Today's Counter Total", "₱184,500", "29 official receipts posted today", "info", "currency", 6.2, [122, 145, 138, 162, 158, 174, 184.5]),
                new("Prior-Term Arrears", "₱412,800", "34 accounts carrying prior balances", "danger", "currency", -8.5, [620, 585, 540, 510, 475, 442, 412.8]),
            ],
            Queues:
            [
                new("fin-requests", "Pending Tuition Update Requests", "Student bank deposit & GCash proofs awaiting approval", 9, "warning", "finance", "/administrators/finance/tuition-requests", "\uE8A5"),
                new("fin-arrears", "Prior-Term Arrears Follow-Up", "Students with unpaid balances carried from prior semesters", 34, "danger", "finance", "/administrators/finance/arrears", "\uE8C7"),
                new("fin-unpaid", "Current-Term Outstanding Balances", "Monitor upcoming exam permit payment clearances", 258, "info", "finance", "/administrators/finance", "\uE8C7"),
                new("fin-reconcile", "Daily Cashier Shift Summary", "Review counter drawer and electronic payment totals", 4, "neutral", "finance", "/administrators/finance/cashier", "\uE9D2"),
            ],
            Trends:
            [
                new("fin_daily_collections", "Daily Collections Trend", $"Gross counter & portal receipts ({RangeCaption(range)})", "value", "currency", dailyCollections),
            ],
            Tables:
            [
                new(
                    "fin_recent_receipts",
                    "Recent High-Value Postings",
                    "Latest verified receipts across desktop cashier and web channels",
                    [
                        new("receipt", "Receipt #", "left"),
                        new("student", "Student", "left"),
                        new("channel", "Channel", "left"),
                        new("amount", "Amount", "right", "currency"),
                    ],
                    [
                        new() { ["receipt"] = "OR-2025-4418", ["student"] = "Miguel Santos · BSIT", ["channel"] = "GCash", ["amount"] = "₱15,600" },
                        new() { ["receipt"] = "OR-2025-4417", ["student"] = "Daniel Mendoza · BSCS", ["channel"] = "Cash", ["amount"] = "₱8,500" },
                        new() { ["receipt"] = "OR-2025-4412", ["student"] = "Alicia Mercado · BSCS", ["channel"] = "Bank Transfer", ["amount"] = "₱22,050" },
                        new() { ["receipt"] = "OR-2025-4405", ["student"] = "Gabriel Torres · BSEE", ["channel"] = "Cash", ["amount"] = "₱14,200" },
                        new() { ["receipt"] = "OR-2025-4401", ["student"] = "Clara Reyes · BSA", ["channel"] = "Maya", ["amount"] = "₱18,400" },
                    ]),
            ],
            FinanceSnapshot: new DashboardFinanceSnapshotDto(
                TotalRevenue: totalRevenue,
                TotalCollectibles: totalCollectibles,
                TotalAssessed: totalAssessed,
                CollectionRate: collectionRate,
                FullyPaidCount: 990,
                OutstandingCount: 258,
                TodayCollection: 184_500,
                TodayTransactions: 29,
                PriorArrearsTotal: 412_800,
                PriorArrearsCount: 34,
                PendingTuitionRequestsCount: 9),
            Demographics:
            [
                new("Cash", 412, 43.2, 5_365_000),
                new("GCash", 268, 26.8, 3_328_000),
                new("Bank Transfer", 164, 19.4, 2_410_000),
                new("Maya", 74, 6.8, 845_000),
                new("Card / Check", 36, 3.8, 472_000),
            ]);
    }

    private DeskPayloadDto BuildPreviewAcademicDesk(
        DeskScopeDto scope,
        string schoolLabel,
        string termLabel,
        string range,
        string generatedAt,
        double scale)
    {
        var submissionPoints = BuildDailySeries(range, [12, 18, 24, 31, 45, 58, 66, 74, 88, 96, 108, 115, 121, 124]);

        return new DeskPayloadDto(
            Id: "academic",
            Title: "Academic Desk",
            Description: $"Sections, faculty teaching load, grade publication, and room schedules for {schoolLabel}.",
            PeriodLabel: termLabel,
            Range: range,
            GeneratedAt: generatedAt,
            Scope: scope,
            Kpis:
            [
                new("Active Sections", "158", $"42 rooms · {termLabel}", "accent", "number", 3.9, [142, 146, 149, 151, 154, 156, 158]),
                new("Grade Release Rate", "78.5%", "124 of 158 class sheets published", "success", "percent", 9.4, [32.0, 44.5, 53.0, 61.2, 68.4, 73.8, 78.5]),
                new("Faculty Utilization", "91.7%", "84 instructors · avg 18.4 units", "info", "percent", 1.8, [86.0, 87.5, 88.4, 89.2, 90.1, 91.0, 91.7]),
                new("Waitlisted Seats", "19", "Across 6 high-demand lab sections", "warning", "number", -12.0, [36, 33, 29, 27, 24, 21, 19]),
            ],
            Queues:
            [
                new("acad-unstarted", "Unstarted Grade Sheets", "Classes without preliminary grade entries yet", 11, "danger", "academics", "/administrators/classes", "\uE82D"),
                new("acad-inprogress", "In-Progress Grade Submissions", "Draft grade sheets awaiting dean sign-off", 23, "warning", "academics", "/administrators/classes", "\uE70F"),
                new("acad-waitlist", "Waitlisted Class Sections", "Approve seat overrides or split overflowing sections", 19, "info", "enrollments.waitlists", "/administrators/enrollments/waitlists", "\uE916"),
                new("acad-rooms", "Peak-Hour Lab Capacity", "Computer labs above 90% seat occupancy", 5, "neutral", "academics", "/administrators/classes", "\uE80F"),
            ],
            Trends:
            [
                new("acad_grade_release", "Cumulative Grade Publication", $"Published class sections ({RangeCaption(range)})", "value", "number", submissionPoints),
            ],
            Tables:
            [
                new(
                    "acad_dept_load",
                    "Department Class Load & Grade Status",
                    "Teaching volume and grading compliance by department",
                    [
                        new("department", "Department", "left"),
                        new("classes", "Classes", "right", "number"),
                        new("faculty", "Faculty", "right", "number"),
                        new("published", "Published %", "right", "percent"),
                    ],
                    [
                        new() { ["department"] = "Computer Science", ["classes"] = "42", ["faculty"] = "21", ["published"] = "85.7%" },
                        new() { ["department"] = "Information Technology", ["classes"] = "38", ["faculty"] = "19", ["published"] = "81.6%" },
                        new() { ["department"] = "Accountancy", ["classes"] = "31", ["faculty"] = "16", ["published"] = "74.2%" },
                        new() { ["department"] = "Business Administration", ["classes"] = "26", ["faculty"] = "15", ["published"] = "73.1%" },
                        new() { ["department"] = "Electrical Engineering", ["classes"] = "21", ["faculty"] = "13", ["published"] = "71.4%" },
                    ]),
            ],
            Demographics:
            [
                new("Published", 124, 78.5),
                new("In Progress", 23, 14.5),
                new("Unstarted", 11, 7.0),
            ],
            GradeRelease: new DashboardGradeReleaseDto(
                TotalClasses: 158,
                Published: 124,
                InProgress: 23,
                Unstarted: 11,
                WaitlistedCount: 19));
    }

    private DeskPayloadDto BuildPreviewStudentAffairsDesk(
        DeskScopeDto scope,
        string schoolLabel,
        string termLabel,
        string range,
        string generatedAt,
        double scale)
    {
        var clearancePoints = BuildDailySeries(range, [82, 84, 85, 87, 88, 90, 91, 92, 93, 94, 95, 96, 96, 97]);

        return new DeskPayloadDto(
            Id: "student-affairs",
            Title: "Student Affairs Desk",
            Description: $"Student clearances, welfare holds, medical records, and campus engagement for {schoolLabel}.",
            PeriodLabel: termLabel,
            Range: range,
            GeneratedAt: generatedAt,
            Scope: scope,
            Kpis:
            [
                new("Clearance Compliance", "96.8%", "1,208 cleared · 40 pending offices", "success", "percent", 2.9, [88.0, 90.2, 91.8, 93.4, 94.9, 96.0, 96.8]),
                new("Active Blocking Holds", "12", "7 library · 3 clinic · 2 OSA guidance", "danger", "number", -18.5, [24, 21, 19, 17, 15, 13, 12]),
                new("Medical & Good Moral", "93.4%", "82 profiles awaiting annual check", "info", "percent", 4.1, [84.5, 86.2, 88.0, 89.7, 91.0, 92.3, 93.4]),
                new("Student Support Cases", "6", "Open counseling & assistance tickets", "warning", "number", -10.0, [11, 10, 9, 8, 8, 7, 6]),
            ],
            Queues:
            [
                new("osa-holds", "Blocking Student Holds", "Resolve library, clinic, and student conduct holds", 12, "danger", "students", "/administrators/students", "\uE716"),
                new("osa-docs", "Good Moral & Conduct Certificates", "Pending student character & compliance uploads", 15, "warning", "students.documents", "/administrators/students/documents", "\uE8A5"),
                new("osa-tickets", "Student Support Tickets", "Active student welfare and portal help requests", 6, "info", "administration", "/administrators/help-tickets", "\uE897"),
            ],
            Trends:
            [
                new("osa_clearances", "Clearance Completion Rate", $"Cumulative cleared student body ({RangeCaption(range)})", "value", "percent", clearancePoints),
            ],
            Tables:
            [
                new(
                    "osa_hold_offices",
                    "Pending Clearances by Office",
                    "Breakdown of unresolved student clearance requirements",
                    [
                        new("office", "Issuing Office", "left"),
                        new("blocking", "Blocking Holds", "right", "number"),
                        new("advisory", "Advisory", "right", "number"),
                        new("resolved_7d", "Resolved (7d)", "right", "number"),
                    ],
                    [
                        new() { ["office"] = "Campus Library", ["blocking"] = "7", ["advisory"] = "11", ["resolved_7d"] = "24" },
                        new() { ["office"] = "University Clinic", ["blocking"] = "3", ["advisory"] = "9", ["resolved_7d"] = "19" },
                        new() { ["office"] = "Office of Student Affairs", ["blocking"] = "2", ["advisory"] = "6", ["resolved_7d"] = "14" },
                        new() { ["office"] = "Guidance & Counseling", ["blocking"] = "0", ["advisory"] = "5", ["resolved_7d"] = "9" },
                    ]),
            ],
            Demographics:
            [
                new("Cleared", 1208, 96.8),
                new("Advisory Pending", 28, 2.2),
                new("Blocking Hold", 12, 1.0),
            ],
            DataQuality: new DashboardDataQualityDto(
                TotalRecords: 1248,
                ScorePercent: 95.2,
                MissingSexCount: 9,
                UnclassifiedIntakeCount: 15,
                PendingDocumentsCount: 15,
                PendingCredentialsCount: 8,
                Issues:
                [
                    new("Pending Good Moral Certificates", 15, "warning"),
                    new("Unclassified Student Cohort", 15, "info"),
                    new("Missing Demographic Profile Fields", 9, "neutral"),
                ]));
    }

    private DeskPayloadDto BuildPreviewHrDesk(
        DeskScopeDto scope,
        string schoolLabel,
        string termLabel,
        string range,
        string generatedAt,
        double scale)
    {
        var attendancePoints = BuildDailySeries(range, [94, 95, 96, 95, 97, 96, 98, 97, 96, 98, 97, 98, 97, 98]);

        return new DeskPayloadDto(
            Id: "hr",
            Title: "Human Resources Desk",
            Description: $"Faculty rosters, administrative staffing, account compliance, and load balance for {schoolLabel}.",
            PeriodLabel: termLabel,
            Range: range,
            GeneratedAt: generatedAt,
            Scope: scope,
            Kpis:
            [
                new("Active Personnel", "114", "84 faculty · 30 administrative staff", "accent", "number", 2.7, [106, 108, 109, 110, 112, 113, 114]),
                new("Faculty-to-Student Ratio", "1 : 14.9", "Within institutional accreditation target", "success", "number", 1.2, [15.8, 15.6, 15.4, 15.2, 15.1, 15.0, 14.9]),
                new("Staff Attendance Rate", "97.4%", "On-time check-ins across campuses", "info", "percent", 0.9, [95.2, 95.8, 96.1, 96.7, 97.0, 97.2, 97.4]),
                new("Pending HR Reviews", "7", "4 load adjustments · 3 contract renewals", "warning", "number", -12.5, [14, 13, 11, 10, 9, 8, 7]),
            ],
            Queues:
            [
                new("hr-loads", "Faculty Load Adjustments", "Overload and substitute assignments pending review", 4, "warning", "academics", "/administrators/faculty", "\uE82D"),
                new("hr-accounts", "Staff Onboarding & Access", "Verify MFA setup and role assignments for new hires", 3, "info", "administration", "/administrators/users", "\uEA18"),
                new("hr-suspended", "Inactive / Suspended Accounts", "Audit dormant personnel accounts for offboarding", 2, "neutral", "administration", "/administrators/users", "\uE72E"),
            ],
            Trends:
            [
                new("hr_attendance", "Daily Personnel Attendance %", $"Campus check-in compliance ({RangeCaption(range)})", "value", "percent", attendancePoints),
            ],
            Tables:
            [
                new(
                    "hr_unit_roster",
                    "Department Staffing Overview",
                    "Active headcount and teaching capacity by academic unit",
                    [
                        new("unit", "Department / Office", "left"),
                        new("full_time", "Full-Time", "right", "number"),
                        new("part_time", "Part-Time", "right", "number"),
                        new("load_avg", "Avg Load", "right"),
                    ],
                    [
                        new() { ["unit"] = "Computer Science", ["full_time"] = "16", ["part_time"] = "5", ["load_avg"] = "19.2 u" },
                        new() { ["unit"] = "Information Technology", ["full_time"] = "14", ["part_time"] = "5", ["load_avg"] = "18.8 u" },
                        new() { ["unit"] = "Accountancy", ["full_time"] = "12", ["part_time"] = "4", ["load_avg"] = "17.6 u" },
                        new() { ["unit"] = "Business Administration", ["full_time"] = "11", ["part_time"] = "4", ["load_avg"] = "18.0 u" },
                        new() { ["unit"] = "Registrar & Finance Staff", ["full_time"] = "28", ["part_time"] = "2", ["load_avg"] = "Full-time" },
                    ]),
            ],
            Demographics:
            [
                new("Full-Time Faculty", 62, 54.4),
                new("Part-Time Lecturers", 22, 19.3),
                new("Administrative Staff", 24, 21.1),
                new("IT & Support Staff", 6, 5.2),
            ]);
    }

    private DeskPayloadDto BuildPreviewItAdminDesk(
        DeskScopeDto scope,
        string schoolLabel,
        string termLabel,
        string range,
        string generatedAt,
        double scale)
    {
        var health = BuildPreviewEcosystemHealth();

        return new DeskPayloadDto(
            Id: "it-admin",
            Title: "IT & System Desk",
            Description: $"Live user presence, queue health, observability tools, and audit activity for {schoolLabel}.",
            PeriodLabel: termLabel,
            Range: range,
            GeneratedAt: generatedAt,
            Scope: scope,
            Kpis:
            [
                new("Online Now", health.OnlineTotal.ToString("N0", CultureInfo.InvariantCulture), $"{health.OnlineStudents} students · {health.OnlineFaculty} faculty · {health.OnlineAdmins} admins", "info", "number", 12.6, [184, 212, 240, 265, 288, 301, health.OnlineTotal]),
                new("Queue Health", "Healthy", $"{health.PendingJobs} pending · {health.FailedJobs} failed jobs", "success", "number", 0.0, [8, 6, 9, 5, 7, 3, health.PendingJobs]),
                new("Disk Utilization", $"{health.DiskUsedPercent:F1}%", "Primary database & document vault", "neutral", "percent", 1.1, [44.2, 44.6, 44.9, 45.3, 45.6, 45.9, health.DiskUsedPercent]),
                new("Open Help Tickets", health.OpenTicketsCount.ToString("N0", CultureInfo.InvariantCulture), $"{health.OverdueBorrowingsCount} overdue library items", "warning", "number", -14.3, [12, 11, 9, 9, 8, 7, health.OpenTicketsCount]),
            ],
            Queues:
            [
                new("it-tickets", "Open Technical Help Tickets", "MFA resets, receipt printer configuration, and account recovery", health.OpenTicketsCount, "warning", "administration", "/administrators/help-tickets", "\uE897"),
                new("it-mfa", "Staff Accounts Without 2FA", "Enforce passkeys or authenticator app on privileged roles", 5, "danger", "administration", "/administrators/users", "\uEA18"),
                new("it-overdue", "Overdue Library & Asset Syncs", "Automated overdue notices queued for dispatch", health.OverdueBorrowingsCount, "info", "administration", "/administrators/monitoring", "\uE8F1"),
            ],
            Trends:
            [
                new("it_activity_7d", "7-Day Platform Activity", "Daily authenticated sessions across Web, Mobile, and Desktop", "value", "number", health.Activity7d),
            ],
            Tables:
            [
                new(
                    "it_audit_trail",
                    "Recent Security & Audit Events",
                    "Latest privileged administrative operations logged by the server",
                    [
                        new("time", "Time", "left"),
                        new("actor", "Actor", "left"),
                        new("event", "Event", "left"),
                        new("subject", "Subject", "left"),
                    ],
                    (health.RecentAuditEvents ?? []).Select(e => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["time"] = e.CreatedAt ?? "—",
                        ["actor"] = e.Actor ?? "System",
                        ["event"] = e.Event,
                        ["subject"] = e.Subject ?? "—",
                    }).ToList()),
            ],
            EcosystemHealth: health);
    }

    private TransactionAnalyticsDataDto BuildPreviewTransactionAnalytics(string range)
    {
        var scale = RangeMultiplier(range);
        var totalVolume = Math.Round(12_420_000 * scale);
        var totalCount = (int)Math.Round(954 * scale);
        var avgTicket = totalCount > 0 ? Math.Round(totalVolume / totalCount, 2) : 0;
        var prevVolume = Math.Round(totalVolume / 1.114);

        var dailyRaw = new double[] { 382000, 468000, 515000, 442000, 628000, 710000, 590000, 685000, 742000, 810000, 695000, 848000, 776000, 892000 };
        var countRaw = new int[] { 28, 35, 39, 31, 46, 52, 43, 49, 55, 61, 51, 63, 58, 67 };
        var countToTake = range switch
        {
            "7d" => 7,
            "90d" => 14,
            "term" => 14,
            _ => 12,
        };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var dailySeries = new List<TransactionDailyPointDto>(countToTake);
        for (var i = 0; i < countToTake; i++)
        {
            var idx = dailyRaw.Length - countToTake + i;
            var date = today.AddDays(-(countToTake - 1 - i));
            dailySeries.Add(new TransactionDailyPointDto(
                Date: date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Label: date.ToString("MMM d", CultureInfo.InvariantCulture),
                Amount: Math.Round(dailyRaw[idx] * (range == "90d" ? 1.35 : 1.0)),
                Count: countRaw[idx]));
        }

        return new TransactionAnalyticsDataDto(
            Range: range,
            Currency: "PHP",
            TotalVolume: totalVolume,
            TotalCount: totalCount,
            AverageTicket: avgTicket,
            TodayVolume: 184_500,
            TodayCount: 29,
            PeriodGrowthPercent: 11.4,
            PreviousVolume: prevVolume,
            Methods:
            [
                new("cash", "Cash", (int)Math.Round(412 * scale), Math.Round(totalVolume * 0.432), 43.2),
                new("gcash", "GCash", (int)Math.Round(268 * scale), Math.Round(totalVolume * 0.268), 26.8),
                new("bank_transfer", "Bank Transfer", (int)Math.Round(164 * scale), Math.Round(totalVolume * 0.194), 19.4),
                new("maya", "Maya", (int)Math.Round(74 * scale), Math.Round(totalVolume * 0.068), 6.8),
                new("card", "Card / Check", (int)Math.Round(36 * scale), Math.Round(totalVolume * 0.038), 3.8),
            ],
            Categories:
            [
                new("tuition", "Tuition & Assessment", (int)Math.Round(688 * scale), Math.Round(totalVolume * 0.842), 84.2),
                new("tor", "Transcript of Records (TOR)", (int)Math.Round(96 * scale), Math.Round(totalVolume * 0.058), 5.8),
                new("certification", "Certifications & Good Moral", (int)Math.Round(78 * scale), Math.Round(totalVolume * 0.041), 4.1),
                new("id_replacement", "ID Replacement & Cards", (int)Math.Round(52 * scale), Math.Round(totalVolume * 0.031), 3.1),
                new("campus_store", "Campus Store & Uniforms", (int)Math.Round(40 * scale), Math.Round(totalVolume * 0.028), 2.8),
            ],
            Origins:
            [
                new("desktop_cashier", "Desktop Cashier Desk", (int)Math.Round(554 * scale), Math.Round(totalVolume * 0.584), 58.4),
                new("web_cashier", "Web Cashier Portal", (int)Math.Round(248 * scale), Math.Round(totalVolume * 0.261), 26.1),
                new("student_portal", "Student Self-Service Portal", (int)Math.Round(152 * scale), Math.Round(totalVolume * 0.155), 15.5),
            ],
            Programs:
            [
                new("BSCS", "BS Computer Science", (int)Math.Round(282 * scale), Math.Round(totalVolume * 0.308), 30.8),
                new("BSIT", "BS Information Technology", (int)Math.Round(264 * scale), Math.Round(totalVolume * 0.275), 27.5),
                new("BSA", "BS Accountancy", (int)Math.Round(176 * scale), Math.Round(totalVolume * 0.202), 20.2),
                new("BSBA", "BS Business Administration", (int)Math.Round(138 * scale), Math.Round(totalVolume * 0.127), 12.7),
                new("BSEE", "BS Electrical Engineering", (int)Math.Round(94 * scale), Math.Round(totalVolume * 0.088), 8.8),
            ],
            TopCashiers:
            [
                new("2", "Maria Cruz", (int)Math.Round(394 * scale), Math.Round(totalVolume * 0.428), 42.8),
                new("3", "Roberto Lim", (int)Math.Round(276 * scale), Math.Round(totalVolume * 0.304), 30.4),
                new("6", "Ana Santos", (int)Math.Round(168 * scale), Math.Round(totalVolume * 0.172), 17.2),
                new("8", "Carlo Reyes", (int)Math.Round(116 * scale), Math.Round(totalVolume * 0.096), 9.6),
            ],
            DailySeries: dailySeries);
    }

    private static DashboardEcosystemHealthDto BuildPreviewEcosystemHealth()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var activityValues = new double[] { 1840, 2120, 2295, 2410, 2680, 2340, 2790 };
        var webValues = new[] { 142, 168, 179, 185, 204, 174, 198 };
        var mobileValues = new[] { 68, 84, 92, 97, 112, 95, 118 };
        var desktopValues = new[] { 24, 31, 35, 38, 42, 33, 46 };
        var activity7d = new List<DashboardTrendPointDto>(7);
        var platformTrend7d = new List<DashboardPlatformTrendPointDto>(7);
        for (var i = 0; i < 7; i++)
        {
            var d = today.AddDays(-(6 - i));
            var dateStr = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var labelStr = d.ToString("MMM d", CultureInfo.InvariantCulture);
            activity7d.Add(new DashboardTrendPointDto(
                Date: dateStr,
                Label: d.ToString("ddd", CultureInfo.InvariantCulture),
                Value: activityValues[i]));
            platformTrend7d.Add(new DashboardPlatformTrendPointDto(
                Date: dateStr,
                Label: labelStr,
                Web: webValues[i],
                Mobile: mobileValues[i],
                Desktop: desktopValues[i]));
        }

        return new DashboardEcosystemHealthDto(
            OnlineTotal: 312,
            OnlineStudents: 248,
            OnlineFaculty: 41,
            OnlineAdmins: 23,
            PendingJobs: 4,
            FailedJobs: 0,
            DiskUsedPercent: 46.2,
            PlatformUsage7d:
            [
                new("Web", 198, 55.0),
                new("Mobile", 118, 32.8),
                new("Desktop", 44, 12.2),
            ],
            Activity7d: activity7d,
            ObservabilityTools:
            [
                new("laralyze", "Laralyze", true, true, "/laralyze"),
                new("pulse", "Laravel Pulse", true, true, "/pulse"),
                new("horizon", "Laravel Horizon", true, true, "/horizon"),
                new("trail_ai", "Trail AI Diagnostics", true, true, "/administrators/monitoring/trail-ai"),
            ],
            RecentAuditEvents:
            [
                new("9041", "Posted Official Receipt", "Maria Cruz", "OR-2025-4418 · ₱15,600", "4 mins ago", "info"),
                new("9040", "Published Final Grades", "Prof. Rafael Navarro", "CS 301 · BSCS-3A (36 students)", "19 mins ago", "info"),
                new("9039", "Updated Grading Policy", "System Admin", "Excluded NSTP from GWA", "34 mins ago", "warning"),
                new("9038", "Suspended Dormant Account", "Dr. Elena Reyes", "a.gomez@koakademy.edu", "1 hour ago", "danger"),
                new("9037", "Completed Delta Sync Snapshot", "System Scheduler", "SAS · SY 2025-2026", "2 hours ago", "info"),
            ],
            FeatureToggles:
            [
                new("realtime_notifications", "WebSocket Realtime Notifications", true),
                new("cashier_pos_printing", "Direct Receipt & Booklet Printing", true),
                new("enterprise_reporting", "Enterprise Analytics & Desks", true),
                new("ai_assistant", "KoAkademy AI Assistant", true),
                new("strict_mfa_admins", "Enforce MFA for Administrators", true),
                new("maintenance_mode", "Maintenance Banner Mode", false),
            ],
            OpenTicketsCount: 6,
            OverdueBorrowingsCount: 9,
            OnlineWeb: 182,
            OnlineMobile: 87,
            OnlineDesktop: 43,
            OnlineBoth: 14,
            OnlineWindowMinutes: 15,
            PlatformTrend7d: platformTrend7d,
            WebCurrentVersion: "1.42.0",
            LatestMobileVersion: "0.6.2",
            LatestDesktopVersion: "0.31.0",
            OnlineWebVersions:
            [
                new("1.42.0", 176, 97, true),
                new("Previous build", 6, 3, false),
            ],
            OnlineAppVersions:
            [
                new("0.6.2", 71, 82, true),
                new("0.6.1", 16, 18, false),
            ],
            OnlineDesktopVersions:
            [
                new("0.31.0", 36, 84, true),
                new("0.30.0", 7, 16, false),
            ],
            OnlineUsers:
            [
                new("1", "Maria Cruz", "m.cruz@koakademy.edu", "cashier", "Cashier", OnWeb: false, OnMobile: false, OnDesktop: true, DesktopPlatform: "windows", ActiveDesktopVersion: "0.31.0", DesktopVariant: "official", LastSeenLabel: "Active now"),
                new("2", "Roberto Lim", "r.lim@koakademy.edu", "registrar", "Registrar", OnWeb: true, OnMobile: false, OnDesktop: true, DesktopPlatform: "windows", ActiveWebVersion: "1.42.0", ActiveDesktopVersion: "0.31.0", DesktopVariant: "official", LastSeenLabel: "Active now"),
                new("3", "Prof. Rafael Navarro", "r.navarro@koakademy.edu", "faculty", "Faculty", OnWeb: true, OnMobile: true, OnDesktop: false, MobilePlatform: "android", ActiveWebVersion: "1.42.0", ActiveMobileVersion: "0.6.2", AppVariant: "official", LastSeenLabel: "1 min ago"),
                new("4", "Miguel Santos", "m.santos@koakademy.edu", "student", "Student", OnWeb: false, OnMobile: true, OnDesktop: false, MobilePlatform: "ios", ActiveMobileVersion: "0.6.2", AppVariant: "whitelabel", LastSeenLabel: "2 mins ago"),
                new("5", "Dr. Elena Reyes", "e.reyes@koakademy.edu", "admin", "Administrator", OnWeb: false, OnMobile: false, OnDesktop: true, DesktopPlatform: "windows", ActiveDesktopVersion: "0.30.0", DesktopVariant: "official", LastSeenLabel: "3 mins ago"),
                new("6", "Alicia Mercado", "a.mercado@koakademy.edu", "student", "Student", OnWeb: true, OnMobile: false, OnDesktop: false, ActiveWebVersion: "1.42.0", LastSeenLabel: "5 mins ago"),
            ],
            Runtime: new DashboardRuntimeInfoDto(
                PhpVersion: "8.4.5",
                LaravelVersion: "12.9.0",
                Environment: "production",
                DbDriver: "mysql",
                CacheDriver: "redis",
                QueueDriver: "redis",
                SessionDriver: "redis",
                BroadcastDriver: "reverb",
                MemoryMb: 42,
                DiskTotalGb: 240.0,
                DiskUsedGb: 110.9,
                DiskFreeGb: 129.1,
                RefreshedAt: DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture)),
            SecurityPosture: new DashboardSecurityPostureDto(
                TotalUsers: 1842,
                ActiveTokensCount: 286,
                MfaEnabledUsers: 1326,
                MfaAdoptionPercent: 72,
                SuspendedUsers: 11),
            RecentFailedJobs: []);
    }

    // --- Shared HTTP & Helper Utilities ---

    private DeskCatalogDto BuildSessionCatalogFallback()
    {
        var ctx = _session.Context;
        return new DeskCatalogDto(
            Desks: _session.Desks.Count > 0
                ? [.. _session.Desks]
                : [new DeskOptionDto("executive", "Executive Desk", "Institutional overview and key metrics", null)],
            DefaultDeskId: _session.DefaultDeskId ?? "executive",
            Context: new DeskContextSummaryDto(
                SchoolId: ctx?.CurrentSchoolId,
                SchoolName: ctx?.CurrentSchool?.Name,
                SchoolCode: ctx?.CurrentSchool?.Code,
                SchoolYear: ctx?.SchoolYearString,
                Semester: ctx?.Semester,
                SemesterLabel: ctx?.SemesterLabel,
                IsHistoricalTerm: ctx?.IsHistoricalTerm ?? false));
    }

    private DeskScopeDto BuildCurrentScope() =>
        new(
            Id: _session.Context?.CurrentSchoolId,
            Name: _session.Context?.CurrentSchool?.Name ?? _session.Branding?.OrganizationShortName ?? "All Campuses",
            Code: _session.Context?.CurrentSchool?.Code);

    private static List<DashboardTrendPointDto> BuildDailySeries(string range, double[] baseSeries)
    {
        var take = range switch
        {
            "7d" => Math.Min(7, baseSeries.Length),
            "90d" => baseSeries.Length,
            "term" => baseSeries.Length,
            _ => Math.Min(12, baseSeries.Length),
        };
        var stepDays = range switch
        {
            "90d" => 6,
            "term" => 10,
            _ => 1,
        };
        var today = DateOnly.FromDateTime(DateTime.Today);
        var list = new List<DashboardTrendPointDto>(take);
        for (var i = 0; i < take; i++)
        {
            var srcIdx = baseSeries.Length - take + i;
            var d = today.AddDays(-(take - 1 - i) * stepDays);
            list.Add(new DashboardTrendPointDto(
                Date: d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Label: d.ToString("MMM d", CultureInfo.InvariantCulture),
                Value: baseSeries[srcIdx]));
        }
        return list;
    }

    private static string NormalizeDeskId(string? deskId) =>
        string.IsNullOrWhiteSpace(deskId) ? "executive" : deskId.Trim().ToLowerInvariant();

    private static string NormalizeRange(string? range) =>
        (range ?? "30d").Trim().ToLowerInvariant() switch
        {
            "7d" => "7d",
            "30d" => "30d",
            "90d" => "90d",
            "term" => "term",
            _ => "30d",
        };

    private static double RangeMultiplier(string range) => range switch
    {
        "7d" => 0.28,
        "90d" => 2.45,
        "term" => 3.10,
        _ => 1.0,
    };

    private static string RangeCaption(string range) => range switch
    {
        "7d" => "Last 7 days",
        "90d" => "Last 90 days",
        "term" => "Current term",
        _ => "Last 30 days",
    };

    private static bool IsUnsupportedEndpointStatus(HttpStatusCode? status) =>
        status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed;

    private void MarkOfflineCacheFallback(DateTimeOffset? cachedAtUtc)
    {
        _session.ConnectionState = ConnectionState.Offline;
        _session.StatusMessage = cachedAtUtc.HasValue
            ? $"Showing offline dashboard cache from {cachedAtUtc.Value.LocalDateTime:h:mm tt} — server unreachable."
            : "Showing offline cached dashboard snapshot — server unreachable.";
    }

    private async Task<ApiResult<T>> SendGetAsync<T>(string relativePath, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<T>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Get, relativePath);
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return ApiResult<T>.Failure($"Server returned HTTP {(int)response.StatusCode}.", status: response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var data = await JsonSerializer.DeserializeAsync(stream, typeInfo, ct);
            return data is not null
                ? ApiResult<T>.Success(data, response.StatusCode)
                : ApiResult<T>.Failure("Empty response from server.", status: response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApiResult<T>.Failure(ApiErrorParser.DescribeTransportException(ex, "load dashboard data"));
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var uri = new Uri($"{_session.ActiveServer!.BaseUrl.TrimEnd('/')}{relativePath}");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        request.Headers.Add("X-KoAkademy-Client", "windows-desktop");

        var ctx = _session.Context;
        if (ctx?.CurrentSchoolId is > 0)
        {
            request.Headers.Add("X-KoAkademy-School", ctx.CurrentSchoolId.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (ctx?.SchoolYearStart is > 0)
        {
            request.Headers.Add("X-KoAkademy-School-Year", ctx.SchoolYearStart.ToString(CultureInfo.InvariantCulture));
        }

        if (ctx?.Semester is > 0)
        {
            request.Headers.Add("X-KoAkademy-Semester", ctx.Semester.ToString(CultureInfo.InvariantCulture));
        }

        return request;
    }

    private static string BuildQuery(params (string Key, string? Value)[] parameters)
    {
        var parts = parameters
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!.Trim())}")
            .ToList();

        return parts.Count == 0 ? string.Empty : "?" + string.Join("&", parts);
    }
}
