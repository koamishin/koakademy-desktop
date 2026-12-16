using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

// --- Desk Catalog & Scope DTOs ---

public sealed record DeskCatalogEnvelope(
    [property: JsonPropertyName("data")] DeskCatalogDto? Data);

public sealed record DeskCatalogDto(
    [property: JsonPropertyName("desks")] List<DeskOptionDto>? Desks,
    [property: JsonPropertyName("default_desk_id")] string? DefaultDeskId = null,
    [property: JsonPropertyName("context")] DeskContextSummaryDto? Context = null);

public sealed record DeskContextSummaryDto(
    [property: JsonPropertyName("school_id")] int? SchoolId = null,
    [property: JsonPropertyName("school_name")] string? SchoolName = null,
    [property: JsonPropertyName("school_code")] string? SchoolCode = null,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int? Semester = null,
    [property: JsonPropertyName("semester_label")] string? SemesterLabel = null,
    [property: JsonPropertyName("is_historical_term")] bool IsHistoricalTerm = false);

// --- Desk Payload & Institutional Widget DTOs ---

public sealed record DeskPayloadEnvelope(
    [property: JsonPropertyName("data")] DeskPayloadDto? Data);

public sealed record DeskScopeDto(
    [property: JsonPropertyName("id")] int? Id = null,
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("code")] string? Code = null)
{
    public string DisplayLabel =>
        string.IsNullOrWhiteSpace(Name)
            ? (Code ?? "All Campuses")
            : (string.IsNullOrWhiteSpace(Code) ? Name : $"{Name} ({Code})");
}

public sealed record DeskPayloadDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("period_label")] string? PeriodLabel = null,
    [property: JsonPropertyName("range")] string? Range = null,
    [property: JsonPropertyName("generated_at")] string? GeneratedAt = null,
    [property: JsonPropertyName("scope")] DeskScopeDto? Scope = null,
    [property: JsonPropertyName("kpis")] List<DashboardKpiDto>? Kpis = null,
    [property: JsonPropertyName("queues")] List<DashboardQueueItemDto>? Queues = null,
    [property: JsonPropertyName("trends")] List<DashboardTrendDto>? Trends = null,
    [property: JsonPropertyName("tables")] List<DashboardTableDto>? Tables = null,
    [property: JsonPropertyName("finance_snapshot")] DashboardFinanceSnapshotDto? FinanceSnapshot = null,
    [property: JsonPropertyName("multi_campus")] List<DashboardCampusRowDto>? MultiCampus = null,
    [property: JsonPropertyName("demographics")] List<DashboardBreakdownItemDto>? Demographics = null,
    [property: JsonPropertyName("data_quality")] DashboardDataQualityDto? DataQuality = null,
    [property: JsonPropertyName("grade_release")] DashboardGradeReleaseDto? GradeRelease = null,
    [property: JsonPropertyName("ecosystem_health")] DashboardEcosystemHealthDto? EcosystemHealth = null);

public sealed record DashboardKpiDto(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("display_value")] string DisplayValue,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("tone")] string? Tone = null,
    [property: JsonPropertyName("format")] string? Format = null,
    [property: JsonPropertyName("delta_percent")] double? DeltaPercent = null,
    [property: JsonPropertyName("sparkline")] List<double>? Sparkline = null);

public sealed record DashboardQueueItemDto(
    [property: JsonPropertyName("id")] [property: JsonConverter(typeof(DashboardFlexibleStringConverter))] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("severity")] string? Severity = null,
    [property: JsonPropertyName("desktop_route")] string? DesktopRoute = null,
    [property: JsonPropertyName("href")] string? Href = null,
    [property: JsonPropertyName("icon")] string? Icon = null)
{
    public string EffectiveDesktopRoute => DashboardDeskHelper.MapWebHrefToDesktopRoute(Href, DesktopRoute);
}

public sealed record DashboardTrendDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("value_key")] string? ValueKey = null,
    [property: JsonPropertyName("format")] string? Format = null,
    [property: JsonPropertyName("points")] List<DashboardTrendPointDto>? Points = null);

public sealed record DashboardTrendPointDto(
    [property: JsonPropertyName("date")] string? Date = null,
    [property: JsonPropertyName("label")] string Label = "",
    [property: JsonPropertyName("value")] double Value = 0,
    [property: JsonPropertyName("secondary_value")] double? SecondaryValue = null)
{
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Label) ? Label : (Date ?? string.Empty);
}

public sealed record DashboardTableDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("columns")] List<DashboardTableColumnDto>? Columns = null,
    [property: JsonPropertyName("rows")] [property: JsonConverter(typeof(DashboardFlexibleTableRowsConverter))] List<Dictionary<string, string>>? Rows = null);

public sealed record DashboardTableColumnDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("align")] string? Align = null,
    [property: JsonPropertyName("format")] string? Format = null);

public sealed record DashboardFinanceSnapshotDto(
    [property: JsonPropertyName("total_revenue")] double TotalRevenue = 0,
    [property: JsonPropertyName("total_collectibles")] double TotalCollectibles = 0,
    [property: JsonPropertyName("total_assessed")] double TotalAssessed = 0,
    [property: JsonPropertyName("collection_rate")] double CollectionRate = 0,
    [property: JsonPropertyName("fully_paid_count")] int FullyPaidCount = 0,
    [property: JsonPropertyName("outstanding_count")] int OutstandingCount = 0,
    [property: JsonPropertyName("today_collection")] double TodayCollection = 0,
    [property: JsonPropertyName("today_transactions")] int TodayTransactions = 0,
    [property: JsonPropertyName("prior_arrears_total")] double PriorArrearsTotal = 0,
    [property: JsonPropertyName("prior_arrears_count")] int PriorArrearsCount = 0,
    [property: JsonPropertyName("pending_tuition_requests_count")] int PendingTuitionRequestsCount = 0);

public sealed record DashboardCampusRowDto(
    [property: JsonPropertyName("school_id")] int SchoolId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("enrollments")] int Enrollments = 0,
    [property: JsonPropertyName("students")] int Students = 0,
    [property: JsonPropertyName("courses")] int Courses = 0)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Code) ? Name : $"{Name} ({Code})";
}

public sealed record DashboardBreakdownItemDto(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("percent")] double Percent = 0,
    [property: JsonPropertyName("volume")] double? Volume = null);

public sealed record DashboardDataQualityDto(
    [property: JsonPropertyName("total_records")] int TotalRecords = 0,
    [property: JsonPropertyName("score_percent")] double ScorePercent = 0,
    [property: JsonPropertyName("missing_sex_count")] int MissingSexCount = 0,
    [property: JsonPropertyName("unclassified_intake_count")] int UnclassifiedIntakeCount = 0,
    [property: JsonPropertyName("pending_documents_count")] int PendingDocumentsCount = 0,
    [property: JsonPropertyName("pending_credentials_count")] int PendingCredentialsCount = 0,
    [property: JsonPropertyName("issues")] List<DashboardQualityIssueDto>? Issues = null);

public sealed record DashboardQualityIssueDto(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("severity")] string? Severity = null);

public sealed record DashboardGradeReleaseDto(
    [property: JsonPropertyName("total_classes")] int TotalClasses = 0,
    [property: JsonPropertyName("published")] int Published = 0,
    [property: JsonPropertyName("in_progress")] int InProgress = 0,
    [property: JsonPropertyName("unstarted")] int Unstarted = 0,
    [property: JsonPropertyName("waitlisted_count")] int WaitlistedCount = 0)
{
    public double PublishedPercent => TotalClasses > 0
        ? Math.Clamp((double)Published / TotalClasses * 100.0, 0.0, 100.0)
        : 0.0;
}

public sealed record DashboardEcosystemHealthDto(
    [property: JsonPropertyName("online_total")] int OnlineTotal = 0,
    [property: JsonPropertyName("online_students")] int OnlineStudents = 0,
    [property: JsonPropertyName("online_faculty")] int OnlineFaculty = 0,
    [property: JsonPropertyName("online_admins")] int OnlineAdmins = 0,
    [property: JsonPropertyName("pending_jobs")] int PendingJobs = 0,
    [property: JsonPropertyName("failed_jobs")] int FailedJobs = 0,
    [property: JsonPropertyName("disk_used_percent")] double DiskUsedPercent = 0,
    [property: JsonPropertyName("platform_usage_7d")] List<DashboardPlatformUsageDto>? PlatformUsage7d = null,
    [property: JsonPropertyName("activity_7d")] List<DashboardTrendPointDto>? Activity7d = null,
    [property: JsonPropertyName("observability_tools")] List<DashboardObservabilityToolDto>? ObservabilityTools = null,
    [property: JsonPropertyName("recent_audit_events")] List<DashboardAuditEventDto>? RecentAuditEvents = null,
    [property: JsonPropertyName("feature_toggles")] List<DashboardFeatureToggleDto>? FeatureToggles = null,
    [property: JsonPropertyName("open_tickets_count")] int OpenTicketsCount = 0,
    [property: JsonPropertyName("overdue_borrowings_count")] int OverdueBorrowingsCount = 0,
    [property: JsonPropertyName("online_web")] int OnlineWeb = 0,
    [property: JsonPropertyName("online_mobile")] int OnlineMobile = 0,
    [property: JsonPropertyName("online_desktop")] int OnlineDesktop = 0,
    [property: JsonPropertyName("online_both")] int OnlineBoth = 0,
    [property: JsonPropertyName("online_window_minutes")] int OnlineWindowMinutes = 15,
    [property: JsonPropertyName("platform_trend_7d")] List<DashboardPlatformTrendPointDto>? PlatformTrend7d = null,
    [property: JsonPropertyName("web_current_version")] string? WebCurrentVersion = null,
    [property: JsonPropertyName("latest_mobile_version")] string? LatestMobileVersion = null,
    [property: JsonPropertyName("latest_desktop_version")] string? LatestDesktopVersion = null,
    [property: JsonPropertyName("online_web_versions")] List<DashboardClientVersionDto>? OnlineWebVersions = null,
    [property: JsonPropertyName("online_app_versions")] List<DashboardClientVersionDto>? OnlineAppVersions = null,
    [property: JsonPropertyName("online_desktop_versions")] List<DashboardClientVersionDto>? OnlineDesktopVersions = null,
    [property: JsonPropertyName("online_users")] List<DashboardOnlineUserDto>? OnlineUsers = null,
    [property: JsonPropertyName("runtime")] DashboardRuntimeInfoDto? Runtime = null,
    [property: JsonPropertyName("security_posture")] DashboardSecurityPostureDto? SecurityPosture = null,
    [property: JsonPropertyName("recent_failed_jobs")] List<DashboardFailedJobDto>? RecentFailedJobs = null);

public sealed record DashboardPlatformTrendPointDto(
    [property: JsonPropertyName("date")] string Date,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("web")] int Web = 0,
    [property: JsonPropertyName("mobile")] int Mobile = 0,
    [property: JsonPropertyName("desktop")] int Desktop = 0);

public sealed record DashboardClientVersionDto(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("users")] int Users = 0,
    [property: JsonPropertyName("share_percent")] int SharePercent = 0,
    [property: JsonPropertyName("is_latest")] bool IsLatest = false);

public sealed record DashboardOnlineUserDto(
    [property: JsonPropertyName("id")] [property: JsonConverter(typeof(DashboardFlexibleStringConverter))] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("role")] string? Role = null,
    [property: JsonPropertyName("role_label")] string? RoleLabel = null,
    [property: JsonPropertyName("on_web")] bool OnWeb = false,
    [property: JsonPropertyName("on_mobile")] bool OnMobile = false,
    [property: JsonPropertyName("on_desktop")] bool OnDesktop = false,
    [property: JsonPropertyName("mobile_platform")] string? MobilePlatform = null,
    [property: JsonPropertyName("desktop_platform")] string? DesktopPlatform = null,
    [property: JsonPropertyName("active_web_version")] string? ActiveWebVersion = null,
    [property: JsonPropertyName("active_mobile_version")] string? ActiveMobileVersion = null,
    [property: JsonPropertyName("active_desktop_version")] string? ActiveDesktopVersion = null,
    [property: JsonPropertyName("app_variant")] string? AppVariant = null,
    [property: JsonPropertyName("desktop_variant")] string? DesktopVariant = null,
    [property: JsonPropertyName("last_seen_at")] string? LastSeenAt = null,
    [property: JsonPropertyName("last_seen_label")] string? LastSeenLabel = null);

public sealed record DashboardRuntimeInfoDto(
    [property: JsonPropertyName("php_version")] string? PhpVersion = null,
    [property: JsonPropertyName("laravel_version")] string? LaravelVersion = null,
    [property: JsonPropertyName("environment")] string? Environment = null,
    [property: JsonPropertyName("db_driver")] string? DbDriver = null,
    [property: JsonPropertyName("cache_driver")] string? CacheDriver = null,
    [property: JsonPropertyName("queue_driver")] string? QueueDriver = null,
    [property: JsonPropertyName("session_driver")] string? SessionDriver = null,
    [property: JsonPropertyName("broadcast_driver")] string? BroadcastDriver = null,
    [property: JsonPropertyName("memory_mb")] int MemoryMb = 0,
    [property: JsonPropertyName("disk_total_gb")] double DiskTotalGb = 0,
    [property: JsonPropertyName("disk_used_gb")] double DiskUsedGb = 0,
    [property: JsonPropertyName("disk_free_gb")] double DiskFreeGb = 0,
    [property: JsonPropertyName("refreshed_at")] string? RefreshedAt = null);

public sealed record DashboardSecurityPostureDto(
    [property: JsonPropertyName("total_users")] int TotalUsers = 0,
    [property: JsonPropertyName("active_tokens_count")] int ActiveTokensCount = 0,
    [property: JsonPropertyName("mfa_enabled_users")] int MfaEnabledUsers = 0,
    [property: JsonPropertyName("mfa_adoption_percent")] int MfaAdoptionPercent = 0,
    [property: JsonPropertyName("suspended_users")] int SuspendedUsers = 0);

public sealed record DashboardFailedJobDto(
    [property: JsonPropertyName("id")] [property: JsonConverter(typeof(DashboardFlexibleStringConverter))] string Id,
    [property: JsonPropertyName("queue")] string? Queue = null,
    [property: JsonPropertyName("connection")] string? Connection = null,
    [property: JsonPropertyName("job_name")] string? JobName = null,
    [property: JsonPropertyName("exception_summary")] string? ExceptionSummary = null,
    [property: JsonPropertyName("failed_at")] string? FailedAt = null);

public sealed record DashboardPlatformUsageDto(
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("percent")] double Percent = 0);

public sealed record DashboardObservabilityToolDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("installed")] bool Installed = false,
    [property: JsonPropertyName("enabled")] bool Enabled = false,
    [property: JsonPropertyName("dashboard_url")] string? DashboardUrl = null);

public sealed record DashboardAuditEventDto(
    [property: JsonPropertyName("id")] [property: JsonConverter(typeof(DashboardFlexibleStringConverter))] string Id,
    [property: JsonPropertyName("event")] string Event,
    [property: JsonPropertyName("actor")] string? Actor = null,
    [property: JsonPropertyName("subject")] string? Subject = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("severity")] string? Severity = null);

public sealed record DashboardFeatureToggleDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("enabled")] bool Enabled = false);

// --- Live /api/v1/admin/transactions Analytics DTOs ---

public sealed record TransactionAnalyticsEnvelope(
    [property: JsonPropertyName("data")] TransactionAnalyticsDataDto? Data = null,
    [property: JsonPropertyName("analytics")] TransactionAnalyticsDataDto? Analytics = null)
{
    public TransactionAnalyticsDataDto? Resolve() => Data ?? Analytics;
}

public sealed record TransactionAnalyticsDataDto(
    [property: JsonPropertyName("range")] string? Range = null,
    [property: JsonPropertyName("currency")] string? Currency = "PHP",
    [property: JsonPropertyName("total_volume")] double TotalVolume = 0,
    [property: JsonPropertyName("total_count")] int TotalCount = 0,
    [property: JsonPropertyName("average_ticket")] double AverageTicket = 0,
    [property: JsonPropertyName("today_volume")] double TodayVolume = 0,
    [property: JsonPropertyName("today_count")] int TodayCount = 0,
    [property: JsonPropertyName("period_growth_percent")] double? PeriodGrowthPercent = null,
    [property: JsonPropertyName("previous_volume")] double? PreviousVolume = null,
    [property: JsonPropertyName("methods")] List<TransactionMethodBreakdownDto>? Methods = null,
    [property: JsonPropertyName("categories")] List<TransactionBreakdownItemDto>? Categories = null,
    [property: JsonPropertyName("origins")] List<TransactionBreakdownItemDto>? Origins = null,
    [property: JsonPropertyName("programs")] List<TransactionProgramBreakdownDto>? Programs = null,
    [property: JsonPropertyName("top_cashiers")] List<TransactionCashierLeaderboardDto>? TopCashiers = null,
    [property: JsonPropertyName("daily_series")] List<TransactionDailyPointDto>? DailySeries = null,
    [property: JsonPropertyName("is_partial")] bool IsPartial = false);

public sealed record TransactionBreakdownItemDto(
    [property: JsonPropertyName("key")] string? Key = null,
    [property: JsonPropertyName("label")] string Label = "",
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("amount")] double Amount = 0,
    [property: JsonPropertyName("percent")] double Percent = 0);

public sealed record TransactionMethodBreakdownDto(
    [property: JsonPropertyName("method")] string Method = "",
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("amount")] double Amount = 0,
    [property: JsonPropertyName("percent")] double Percent = 0)
{
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Label) ? Label! : Method;
}

public sealed record TransactionProgramBreakdownDto(
    [property: JsonPropertyName("program_code")] string? ProgramCode = null,
    [property: JsonPropertyName("program_name")] string ProgramName = "",
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("amount")] double Amount = 0,
    [property: JsonPropertyName("percent")] double Percent = 0)
{
    public string DisplayLabel => !string.IsNullOrWhiteSpace(ProgramCode) ? ProgramCode! : ProgramName;
}

public sealed record TransactionCashierLeaderboardDto(
    [property: JsonPropertyName("cashier_id")] [property: JsonConverter(typeof(DashboardFlexibleNullableStringConverter))] string? CashierId = null,
    [property: JsonPropertyName("name")] string Name = "",
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("amount")] double Amount = 0,
    [property: JsonPropertyName("percent")] double Percent = 0);

public sealed record TransactionDailyPointDto(
    [property: JsonPropertyName("date")] string Date = "",
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("amount")] double Amount = 0,
    [property: JsonPropertyName("count")] int Count = 0)
{
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Label) ? Label! : Date;
}

// --- Monitoring Overview & /api/v1/admin/portal Fallback DTOs ---

public sealed record MonitoringOverviewEnvelope(
    [property: JsonPropertyName("data")] DashboardEcosystemHealthDto? Data);

public sealed record AdminPresenceEnvelope(
    [property: JsonPropertyName("data")] AdminPresenceDataDto? Data = null);

public sealed record AdminPresenceDataDto(
    [property: JsonPropertyName("live_presence")] AdminLivePresenceDto? LivePresence = null,
    [property: JsonPropertyName("platform_usage")] AdminPlatformUsageSummaryDto? PlatformUsage = null);

public sealed record AdminLivePresenceDto(
    [property: JsonPropertyName("window_minutes")] int WindowMinutes = 15,
    [property: JsonPropertyName("online_total")] int OnlineTotal = 0,
    [property: JsonPropertyName("online_web")] int OnlineWeb = 0,
    [property: JsonPropertyName("online_mobile")] int OnlineMobile = 0,
    [property: JsonPropertyName("online_desktop")] int OnlineDesktop = 0,
    [property: JsonPropertyName("online_both")] int OnlineBoth = 0,
    [property: JsonPropertyName("online_students")] int OnlineStudents = 0,
    [property: JsonPropertyName("online_faculty")] int OnlineFaculty = 0,
    [property: JsonPropertyName("online_admins")] int OnlineAdmins = 0,
    [property: JsonPropertyName("web_current_version")] string? WebCurrentVersion = null,
    [property: JsonPropertyName("latest_mobile_version")] string? LatestMobileVersion = null,
    [property: JsonPropertyName("latest_desktop_version")] string? LatestDesktopVersion = null,
    [property: JsonPropertyName("online_web_versions")] List<DashboardClientVersionDto>? OnlineWebVersions = null,
    [property: JsonPropertyName("online_app_versions")] List<DashboardClientVersionDto>? OnlineAppVersions = null,
    [property: JsonPropertyName("online_desktop_versions")] List<DashboardClientVersionDto>? OnlineDesktopVersions = null,
    [property: JsonPropertyName("online_users")] List<DashboardOnlineUserDto>? OnlineUsers = null,
    [property: JsonPropertyName("refreshed_at")] string? RefreshedAt = null);

public sealed record AdminPlatformUsageSummaryDto(
    [property: JsonPropertyName("web_users")] int WebUsers = 0,
    [property: JsonPropertyName("mobile_users")] int MobileUsers = 0,
    [property: JsonPropertyName("desktop_users")] int DesktopUsers = 0,
    [property: JsonPropertyName("web_share_percent")] double WebSharePercent = 0,
    [property: JsonPropertyName("mobile_share_percent")] double MobileSharePercent = 0,
    [property: JsonPropertyName("desktop_share_percent")] double DesktopSharePercent = 0,
    [property: JsonPropertyName("daily_trend")] List<DashboardPlatformTrendPointDto>? DailyTrend = null);

public sealed record PortalFallbackStatsDto(
    [property: JsonPropertyName("students")] int Students = 0,
    [property: JsonPropertyName("enrollments")] int Enrollments = 0,
    [property: JsonPropertyName("faculties")] int Faculties = 0,
    [property: JsonPropertyName("classes")] int Classes = 0,
    [property: JsonPropertyName("users")] int Users = 0,
    [property: JsonPropertyName("total_revenue")] double TotalRevenue = 0,
    [property: JsonPropertyName("total_collectibles")] double TotalCollectibles = 0,
    [property: JsonPropertyName("open_tickets")] int OpenTickets = 0,
    [property: JsonPropertyName("overdue_borrowings")] int OverdueBorrowings = 0);

public sealed record PortalFallbackDataDto(
    [property: JsonPropertyName("stats")] PortalFallbackStatsDto? Stats = null,
    [property: JsonPropertyName("online_students")] int OnlineStudents = 0,
    [property: JsonPropertyName("online_faculty")] int OnlineFaculty = 0,
    [property: JsonPropertyName("online_admins")] int OnlineAdmins = 0,
    [property: JsonPropertyName("pending_jobs")] int PendingJobs = 0,
    [property: JsonPropertyName("failed_jobs")] int FailedJobs = 0,
    [property: JsonPropertyName("disk_used_percent")] double DiskUsedPercent = 0,
    [property: JsonPropertyName("activity_series")] List<DashboardTrendPointDto>? ActivitySeries = null,
    [property: JsonPropertyName("audit_logs")] List<DashboardAuditEventDto>? AuditLogs = null,
    [property: JsonPropertyName("feature_toggles")] List<DashboardFeatureToggleDto>? FeatureToggles = null,
    [property: JsonPropertyName("tickets")] JsonElement? Tickets = null,
    [property: JsonPropertyName("platform_usage_7d")] List<DashboardPlatformUsageDto>? PlatformUsage7d = null)
{
    public int ResolveOpenTicketsCount()
    {
        if (Tickets is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var num))
            {
                return Math.Max(0, num);
            }

            if (el.ValueKind == JsonValueKind.Array)
            {
                return el.GetArrayLength();
            }

            if (el.ValueKind == JsonValueKind.Object)
            {
                if (el.TryGetProperty("open", out var openProp) && openProp.ValueKind == JsonValueKind.Number && openProp.TryGetInt32(out var openNum))
                {
                    return Math.Max(0, openNum);
                }

                if (el.TryGetProperty("count", out var countProp) && countProp.ValueKind == JsonValueKind.Number && countProp.TryGetInt32(out var countNum))
                {
                    return Math.Max(0, countNum);
                }

                if (el.TryGetProperty("total", out var totalProp) && totalProp.ValueKind == JsonValueKind.Number && totalProp.TryGetInt32(out var totalNum))
                {
                    return Math.Max(0, totalNum);
                }
            }
        }

        return Math.Max(0, Stats?.OpenTickets ?? 0);
    }

    public DashboardEcosystemHealthDto ToEcosystemHealth()
    {
        var onlineTotal = Math.Max(0, OnlineStudents) + Math.Max(0, OnlineFaculty) + Math.Max(0, OnlineAdmins);
        return new DashboardEcosystemHealthDto(
            OnlineTotal: onlineTotal,
            OnlineStudents: Math.Max(0, OnlineStudents),
            OnlineFaculty: Math.Max(0, OnlineFaculty),
            OnlineAdmins: Math.Max(0, OnlineAdmins),
            PendingJobs: Math.Max(0, PendingJobs),
            FailedJobs: Math.Max(0, FailedJobs),
            DiskUsedPercent: Math.Clamp(DiskUsedPercent, 0.0, 100.0),
            PlatformUsage7d: PlatformUsage7d ?? [],
            Activity7d: ActivitySeries ?? [],
            ObservabilityTools: [],
            RecentAuditEvents: AuditLogs ?? [],
            FeatureToggles: FeatureToggles ?? [],
            OpenTicketsCount: ResolveOpenTicketsCount(),
            OverdueBorrowingsCount: Math.Max(0, Stats?.OverdueBorrowings ?? 0));
    }
}

public sealed record PortalFallbackEnvelope(
    [property: JsonPropertyName("data")] PortalFallbackDataDto? Data = null,
    [property: JsonPropertyName("stats")] PortalFallbackStatsDto? Stats = null,
    [property: JsonPropertyName("online_students")] int OnlineStudents = 0,
    [property: JsonPropertyName("online_faculty")] int OnlineFaculty = 0,
    [property: JsonPropertyName("online_admins")] int OnlineAdmins = 0,
    [property: JsonPropertyName("pending_jobs")] int PendingJobs = 0,
    [property: JsonPropertyName("failed_jobs")] int FailedJobs = 0,
    [property: JsonPropertyName("disk_used_percent")] double DiskUsedPercent = 0,
    [property: JsonPropertyName("activity_series")] List<DashboardTrendPointDto>? ActivitySeries = null,
    [property: JsonPropertyName("audit_logs")] List<DashboardAuditEventDto>? AuditLogs = null,
    [property: JsonPropertyName("feature_toggles")] List<DashboardFeatureToggleDto>? FeatureToggles = null,
    [property: JsonPropertyName("tickets")] JsonElement? Tickets = null,
    [property: JsonPropertyName("platform_usage_7d")] List<DashboardPlatformUsageDto>? PlatformUsage7d = null)
{
    public PortalFallbackDataDto Resolve() =>
        Data ?? new PortalFallbackDataDto(
            Stats,
            OnlineStudents,
            OnlineFaculty,
            OnlineAdmins,
            PendingJobs,
            FailedJobs,
            DiskUsedPercent,
            ActivitySeries,
            AuditLogs,
            FeatureToggles,
            Tickets,
            PlatformUsage7d);
}

// --- Pure Institutional Dashboard Helpers (Console-Testable, Zero WinUI Dependencies) ---

public static class DashboardDeskHelper
{
    public static string ResolveInitialDeskId(
        IReadOnlyList<DeskOptionDto>? desks,
        string? preferredDeskId,
        string? defaultDeskId,
        string? userRole)
    {
        var roleDesk = MapRoleToDeskId(userRole);

        if (desks is null || desks.Count == 0)
        {
            if (!string.IsNullOrWhiteSpace(preferredDeskId))
            {
                return preferredDeskId.Trim().ToLowerInvariant();
            }

            if (!string.IsNullOrWhiteSpace(defaultDeskId))
            {
                return defaultDeskId.Trim().ToLowerInvariant();
            }

            return roleDesk ?? "executive";
        }

        var matchedPreferred = FindDeskId(desks, preferredDeskId);
        if (matchedPreferred is not null)
        {
            return matchedPreferred;
        }

        var matchedDefault = FindDeskId(desks, defaultDeskId);
        if (matchedDefault is not null)
        {
            return matchedDefault;
        }

        var matchedRole = FindDeskId(desks, roleDesk);
        if (matchedRole is not null)
        {
            return matchedRole;
        }

        var matchedExecutive = FindDeskId(desks, "executive");
        if (matchedExecutive is not null)
        {
            return matchedExecutive;
        }

        return desks[0].Id;
    }

    public static string MapWebHrefToDesktopRoute(string? href, string? explicitRoute)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoute))
        {
            return explicitRoute.Trim();
        }

        if (string.IsNullOrWhiteSpace(href))
        {
            return "overview";
        }

        var path = ExtractNormalizedPath(href);
        if (string.IsNullOrEmpty(path))
        {
            return "overview";
        }

        if (ContainsSegment(path, "waitlists"))
        {
            return "enrollments.waitlists";
        }

        if (path.Contains("/enrollments/create", StringComparison.Ordinal))
        {
            return "enrollments.create";
        }

        if (path.Contains("/enrollments/batch", StringComparison.Ordinal))
        {
            return "enrollments.batch";
        }

        if (path.Contains("/enrollments/period", StringComparison.Ordinal) || ContainsSegment(path, "enrollment-period"))
        {
            return "enrollments.period";
        }

        if (ContainsSegment(path, "enrollments") || ContainsSegment(path, "admissions"))
        {
            return "enrollments";
        }

        if (ContainsSegment(path, "finance")
            || ContainsSegment(path, "cashier")
            || ContainsSegment(path, "payments")
            || ContainsSegment(path, "transactions")
            || ContainsSegment(path, "accounting")
            || ContainsSegment(path, "billing")
            || path.Contains("tuition", StringComparison.Ordinal))
        {
            return "finance";
        }

        if (path.Contains("/students/documents", StringComparison.Ordinal)
            || ContainsSegment(path, "documents")
            || ContainsSegment(path, "credentials"))
        {
            return "students.documents";
        }

        if (path.Contains("/students/duplicates", StringComparison.Ordinal))
        {
            return "students.duplicates";
        }

        if (path.Contains("/students/create", StringComparison.Ordinal))
        {
            return "students.create";
        }

        if (path.Contains("/students/batch", StringComparison.Ordinal) || path.Contains("/students/import", StringComparison.Ordinal))
        {
            return "students.batch";
        }

        if (ContainsSegment(path, "students") || ContainsSegment(path, "holds") || ContainsSegment(path, "clearances"))
        {
            return "students";
        }

        if (ContainsSegment(path, "classes")
            || ContainsSegment(path, "academics")
            || ContainsSegment(path, "subjects")
            || ContainsSegment(path, "courses")
            || ContainsSegment(path, "faculty")
            || ContainsSegment(path, "faculties")
            || ContainsSegment(path, "grades")
            || ContainsSegment(path, "schedules")
            || ContainsSegment(path, "rooms")
            || ContainsSegment(path, "departments"))
        {
            return "academics";
        }

        if (ContainsSegment(path, "settings"))
        {
            return "settings";
        }

        if (ContainsSegment(path, "profile"))
        {
            return "profile";
        }

        if (ContainsSegment(path, "users")
            || ContainsSegment(path, "help-tickets")
            || ContainsSegment(path, "tickets")
            || ContainsSegment(path, "audit")
            || ContainsSegment(path, "monitoring")
            || ContainsSegment(path, "roles")
            || ContainsSegment(path, "system")
            || ContainsSegment(path, "hr")
            || ContainsSegment(path, "employees")
            || ContainsSegment(path, "administration"))
        {
            return "administration";
        }

        return "overview";
    }

    public static double[] NormalizeChartPoints(double[]? values)
    {
        if (values is null || values.Length == 0)
        {
            return [];
        }

        var clean = new double[values.Length];
        var min = double.PositiveInfinity;
        var max = double.NegativeInfinity;

        for (var i = 0; i < values.Length; i++)
        {
            var v = double.IsFinite(values[i]) ? values[i] : 0.0;
            clean[i] = v;
            if (v < min) min = v;
            if (v > max) max = v;
        }

        var span = max - min;
        var normalized = new double[values.Length];

        if (span <= 1e-12)
        {
            var flatValue = max > 0 ? 0.5 : 0.0;
            for (var i = 0; i < normalized.Length; i++)
            {
                normalized[i] = flatValue;
            }
            return normalized;
        }

        for (var i = 0; i < clean.Length; i++)
        {
            normalized[i] = Math.Clamp((clean[i] - min) / span, 0.0, 1.0);
        }

        return normalized;
    }

    public static string FormatCompactMetric(double value, string? format) =>
        FormatCompactMetric(value, format, "₱");

    public static string FormatCompactMetric(double value, string? format, string currencySymbol)
    {
        if (!double.IsFinite(value))
        {
            value = 0.0;
        }

        var normalizedFormat = (format ?? "number").Trim().ToLowerInvariant();
        var sign = value < 0 ? "-" : string.Empty;
        var abs = Math.Abs(value);
        var symbol = string.IsNullOrWhiteSpace(currencySymbol) ? "₱" : currencySymbol;

        return normalizedFormat switch
        {
            "percent" or "percentage" or "%" =>
                $"{sign}{abs.ToString("F1", CultureInfo.InvariantCulture)}%",
            "currency" or "money" or "php" => abs switch
            {
                >= 1_000_000_000.0 => $"{sign}{symbol}{(abs / 1_000_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)}B",
                >= 1_000_000.0 => $"{sign}{symbol}{(abs / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)}M",
                _ => $"{sign}{symbol}{abs.ToString("N0", CultureInfo.InvariantCulture)}",
            },
            _ => abs switch
            {
                >= 1_000_000_000.0 => $"{sign}{(abs / 1_000_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)}B",
                >= 1_000_000.0 => $"{sign}{(abs / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)}M",
                _ => $"{sign}{abs.ToString("N0", CultureInfo.InvariantCulture)}",
            },
        };
    }

    private static string? MapRoleToDeskId(string? userRole)
    {
        if (string.IsNullOrWhiteSpace(userRole))
        {
            return null;
        }

        return userRole.Trim().ToLowerInvariant() switch
        {
            "cashier" or "accounting_officer" or "bursar_officer" or "accountant" or "finance" => "accounting",
            "registrar" or "assistant_registrar" or "admissions_officer" => "registrar",
            "dean" or "associate_dean" or "department_head" or "program_chair" or "faculty" or "academic_coordinator" => "academic",
            "student_affairs_officer" or "osa" or "guidance_counselor" or "student_affairs" => "student-affairs",
            "hr_manager" or "hr_officer" or "payroll_officer" or "hr" => "hr",
            "it_support" or "it_admin" or "developer" or "system_admin" => "it-admin",
            "president" or "vice_president" or "super_admin" or "admin" or "executive" => "executive",
            _ => null,
        };
    }

    private static string? FindDeskId(IReadOnlyList<DeskOptionDto> desks, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return null;
        }

        var trimmed = candidate.Trim();
        for (var i = 0; i < desks.Count; i++)
        {
            if (string.Equals(desks[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return desks[i].Id;
            }
        }

        return null;
    }

    private static string ExtractNormalizedPath(string rawHref)
    {
        var trimmed = rawHref.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri))
        {
            trimmed = absoluteUri.AbsolutePath;
        }
        else
        {
            var queryIdx = trimmed.IndexOfAny(['?', '#']);
            if (queryIdx >= 0)
            {
                trimmed = trimmed[..queryIdx];
            }
        }

        trimmed = trimmed.Trim().ToLowerInvariant();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        return trimmed.TrimEnd('/');
    }

    private static bool ContainsSegment(string normalizedPath, string segment)
    {
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return false;
        }

        return normalizedPath.Equals($"/{segment}", StringComparison.Ordinal)
            || normalizedPath.Contains($"/{segment}/", StringComparison.Ordinal)
            || normalizedPath.EndsWith($"/{segment}", StringComparison.Ordinal);
    }
}

// --- AOT-Safe Resilient Converters for Laravel JSON Payloads ---

public sealed class DashboardFlexibleStringConverter : JsonConverter<string>
{
    public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString() ?? string.Empty,
            JsonTokenType.Number => reader.TryGetInt64(out var i)
                ? i.ToString(CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            JsonTokenType.Null => string.Empty,
            _ => JsonDocument.ParseValue(ref reader).RootElement.GetRawText(),
        };

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value ?? string.Empty);
}

public sealed class DashboardFlexibleNullableStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.TryGetInt64(out var i)
                ? i.ToString(CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            _ => JsonDocument.ParseValue(ref reader).RootElement.GetRawText(),
        };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}

public sealed class DashboardFlexibleTableRowsConverter : JsonConverter<List<Dictionary<string, string>>?>
{
    public override List<Dictionary<string, string>>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected JSON array for dashboard table rows.");
        }

        var rows = new List<Dictionary<string, string>>();
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return rows;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var key = reader.GetString() ?? string.Empty;
                if (!reader.Read())
                {
                    break;
                }

                var val = reader.TokenType switch
                {
                    JsonTokenType.String => reader.GetString() ?? string.Empty,
                    JsonTokenType.Number => reader.TryGetInt64(out var i)
                        ? i.ToString(CultureInfo.InvariantCulture)
                        : reader.GetDouble().ToString("0.##", CultureInfo.InvariantCulture),
                    JsonTokenType.True => "true",
                    JsonTokenType.False => "false",
                    JsonTokenType.Null => string.Empty,
                    _ => ReadRawText(ref reader),
                };

                row[key] = val;
            }

            rows.Add(row);
        }

        return rows;
    }

    public override void Write(Utf8JsonWriter writer, List<Dictionary<string, string>>? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStartArray();
        foreach (var row in value)
        {
            writer.WriteStartObject();
            foreach (var kvp in row)
            {
                writer.WriteString(kvp.Key, kvp.Value ?? string.Empty);
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static string ReadRawText(ref Utf8JsonReader reader)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return doc.RootElement.GetRawText();
    }
}

// --- AOT Source-Generated JSON Context ---

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DeskCatalogEnvelope))]
[JsonSerializable(typeof(DeskCatalogDto))]
[JsonSerializable(typeof(DeskContextSummaryDto))]
[JsonSerializable(typeof(DeskOptionDto))]
[JsonSerializable(typeof(DeskPayloadEnvelope))]
[JsonSerializable(typeof(DeskPayloadDto))]
[JsonSerializable(typeof(DeskScopeDto))]
[JsonSerializable(typeof(DashboardKpiDto))]
[JsonSerializable(typeof(DashboardQueueItemDto))]
[JsonSerializable(typeof(DashboardTrendDto))]
[JsonSerializable(typeof(DashboardTrendPointDto))]
[JsonSerializable(typeof(DashboardTableDto))]
[JsonSerializable(typeof(DashboardTableColumnDto))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<Dictionary<string, string>>))]
[JsonSerializable(typeof(DashboardFinanceSnapshotDto))]
[JsonSerializable(typeof(DashboardCampusRowDto))]
[JsonSerializable(typeof(DashboardBreakdownItemDto))]
[JsonSerializable(typeof(DashboardDataQualityDto))]
[JsonSerializable(typeof(DashboardQualityIssueDto))]
[JsonSerializable(typeof(DashboardGradeReleaseDto))]
[JsonSerializable(typeof(DashboardEcosystemHealthDto))]
[JsonSerializable(typeof(DashboardPlatformUsageDto))]
[JsonSerializable(typeof(DashboardPlatformTrendPointDto))]
[JsonSerializable(typeof(DashboardClientVersionDto))]
[JsonSerializable(typeof(DashboardOnlineUserDto))]
[JsonSerializable(typeof(DashboardRuntimeInfoDto))]
[JsonSerializable(typeof(DashboardSecurityPostureDto))]
[JsonSerializable(typeof(DashboardFailedJobDto))]
[JsonSerializable(typeof(DashboardObservabilityToolDto))]
[JsonSerializable(typeof(DashboardAuditEventDto))]
[JsonSerializable(typeof(DashboardFeatureToggleDto))]
[JsonSerializable(typeof(TransactionAnalyticsEnvelope))]
[JsonSerializable(typeof(TransactionAnalyticsDataDto))]
[JsonSerializable(typeof(TransactionBreakdownItemDto))]
[JsonSerializable(typeof(TransactionMethodBreakdownDto))]
[JsonSerializable(typeof(TransactionProgramBreakdownDto))]
[JsonSerializable(typeof(TransactionCashierLeaderboardDto))]
[JsonSerializable(typeof(TransactionDailyPointDto))]
[JsonSerializable(typeof(MonitoringOverviewEnvelope))]
[JsonSerializable(typeof(AdminPresenceEnvelope))]
[JsonSerializable(typeof(AdminPresenceDataDto))]
[JsonSerializable(typeof(AdminLivePresenceDto))]
[JsonSerializable(typeof(AdminPlatformUsageSummaryDto))]
[JsonSerializable(typeof(PortalFallbackEnvelope))]
[JsonSerializable(typeof(PortalFallbackDataDto))]
[JsonSerializable(typeof(PortalFallbackStatsDto))]
public sealed partial class AdminDashboardJsonContext : JsonSerializerContext;
