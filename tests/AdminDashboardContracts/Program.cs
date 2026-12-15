using System.Text.Json;
using KoAkademyDesktop.Core.Models;

var checks = 0;

// 1. Desk Catalog deserialization via AOT AdminDashboardJsonContext
const string catalogJson = """
{
  "data": {
    "default_desk_id": "executive",
    "context": {
      "school_id": 1,
      "school_name": "School of Arts & Sciences",
      "school_code": "SAS",
      "school_year": "2025 - 2026",
      "semester": 1,
      "semester_label": "1st Semester",
      "is_historical_term": false
    },
    "desks": [
      { "id": "executive", "title": "Executive Desk", "description": "Institutional overview", "url": "/administrators/desks/executive" },
      { "id": "registrar", "title": "Registrar Desk", "description": "Admissions and records", "url": "/administrators/desks/registrar" },
      { "id": "accounting", "title": "Accounting & Cashier Desk", "description": "Collections and cashier", "url": "/administrators/desks/accounting" },
      { "id": "academic", "title": "Academic Desk", "description": "Classes and faculty", "url": "/administrators/desks/academic" },
      { "id": "student-affairs", "title": "Student Affairs Desk", "description": "Clearances and welfare", "url": "/administrators/desks/student-affairs" },
      { "id": "hr", "title": "Human Resources Desk", "description": "Personnel compliance", "url": "/administrators/desks/hr" },
      { "id": "it-admin", "title": "IT & System Desk", "description": "Telemetry and audit", "url": "/administrators/desks/it-admin" }
    ]
  }
}
""";

var catalogEnv = JsonSerializer.Deserialize(catalogJson, AdminDashboardJsonContext.Default.DeskCatalogEnvelope);
Check(catalogEnv?.Data is not null, "catalog envelope deserializes");
Check(catalogEnv!.Data!.Desks?.Count == 7, "catalog deserializes all 7 institutional desks");
Check(catalogEnv.Data.DefaultDeskId == "executive", "catalog default desk id");
Check(catalogEnv.Data.Context?.SchoolCode == "SAS" && !catalogEnv.Data.Context.IsHistoricalTerm, "catalog context summary");

// 2. Full DeskPayloadEnvelope deserialization with all institutional extensions & mixed-type table rows
const string fullDeskJson = """
{
  "data": {
    "id": "executive",
    "title": "Executive Desk",
    "description": "Institutional performance snapshot",
    "period_label": "SY 2025 - 2026 · 1st Semester",
    "range": "30d",
    "generated_at": "2026-12-14T04:00:00Z",
    "scope": { "id": 1, "name": "School of Arts & Sciences", "code": "SAS" },
    "kpis": [
      {
        "label": "Total Enrollment",
        "display_value": "1,248",
        "description": "Active students",
        "tone": "accent",
        "format": "number",
        "delta_percent": 8.4,
        "sparkline": [920, 980, 1050, 1180, 1248]
      }
    ],
    "queues": [
      {
        "id": 401,
        "title": "Pending Admissions",
        "description": "Awaiting registrar approval",
        "count": 18,
        "severity": "warning",
        "href": "/administrators/enrollments?status=pending",
        "icon": "E7BE"
      },
      {
        "id": "q-docs",
        "title": "Document Verification",
        "count": 27,
        "severity": "info",
        "desktop_route": "students.documents",
        "href": "/administrators/students/documents"
      }
    ],
    "trends": [
      {
        "id": "collections_30d",
        "title": "Daily Collections",
        "value_key": "amount",
        "format": "currency",
        "points": [
          { "date": "2026-12-01", "label": "Dec 1", "value": 415000, "secondary_value": 24 },
          { "date": "2026-12-02", "label": "Dec 2", "value": 520000, "secondary_value": 31 }
        ]
      }
    ],
    "tables": [
      {
        "id": "programs",
        "title": "Program Summary",
        "columns": [
          { "key": "program", "label": "Program", "align": "left" },
          { "key": "students", "label": "Students", "align": "right", "format": "number" },
          { "key": "active", "label": "Active", "align": "center" }
        ],
        "rows": [
          { "program": "BSCS", "students": 368, "active": true, "note": null },
          { "program": "BSIT", "students": "342", "active": false }
        ]
      }
    ],
    "finance_snapshot": {
      "total_revenue": 12420000,
      "total_collectibles": 3240000,
      "total_assessed": 15660000,
      "collection_rate": 79.3,
      "fully_paid_count": 990,
      "outstanding_count": 258,
      "today_collection": 184500,
      "today_transactions": 29,
      "prior_arrears_total": 412800,
      "prior_arrears_count": 34,
      "pending_tuition_requests_count": 9
    },
    "multi_campus": [
      { "school_id": 1, "name": "School of Arts & Sciences", "code": "SAS", "enrollments": 564, "students": 590, "courses": 14 }
    ],
    "demographics": [
      { "label": "BSCS", "count": 368, "percent": 29.5, "volume": 3820000 }
    ],
    "data_quality": {
      "total_records": 1248,
      "score_percent": 94.6,
      "missing_sex_count": 9,
      "unclassified_intake_count": 15,
      "pending_documents_count": 27,
      "pending_credentials_count": 16,
      "issues": [
        { "label": "Pending Documents", "count": 27, "severity": "warning" }
      ]
    },
    "grade_release": {
      "total_classes": 158,
      "published": 124,
      "in_progress": 23,
      "unstarted": 11,
      "waitlisted_count": 19
    },
    "ecosystem_health": {
      "online_total": 312,
      "online_students": 248,
      "online_faculty": 41,
      "online_admins": 23,
      "online_web": 190,
      "online_mobile": 78,
      "online_desktop": 44,
      "online_both": 12,
      "online_window_minutes": 15,
      "latest_mobile_version": "1.9.4",
      "latest_desktop_version": "0.31.0",
      "web_current_version": "1.35.0-edge",
      "online_app_versions": [
        { "version": "1.9.4", "users": 72, "share_percent": 92, "is_latest": true }
      ],
      "online_desktop_versions": [
        { "version": "0.31.0", "users": 40, "share_percent": 91, "is_latest": true },
        { "version": "0.30.0", "users": 4, "share_percent": 9, "is_latest": false }
      ],
      "online_web_versions": [
        { "version": "1.35.0-edge", "users": 190, "share_percent": 100, "is_latest": true }
      ],
      "online_users": [
        {
          "id": 7,
          "name": "Maria Cruz",
          "email": "maria@campus.edu",
          "role_label": "Registrar",
          "on_web": true,
          "on_mobile": false,
          "on_desktop": true,
          "desktop_platform": "windows",
          "active_desktop_version": "0.31.0",
          "desktop_variant": "official",
          "active_web_version": "1.35.0-edge",
          "last_seen_label": "Active now"
        }
      ],
      "platform_trend_7d": [
        { "date": "2026-12-13", "label": "Dec 13", "web": 180, "mobile": 62, "desktop": 38 }
      ],
      "runtime": {
        "php_version": "8.4.5",
        "laravel_version": "12.8.0",
        "environment": "production",
        "db_driver": "mysql",
        "cache_driver": "redis",
        "queue_driver": "redis",
        "session_driver": "redis",
        "broadcast_driver": "reverb",
        "memory_mb": 256,
        "disk_used_gb": 115.5,
        "disk_total_gb": 250.0,
        "disk_free_gb": 134.5,
        "refreshed_at": "2026-12-15T10:00:00Z"
      },
      "security_posture": {
        "total_users": 1400,
        "mfa_enabled_users": 1050,
        "mfa_adoption_percent": 75,
        "active_tokens_count": 318
      },
      "recent_failed_jobs": [
        {
          "id": 91,
          "queue": "notifications",
          "connection": "redis",
          "job_name": "SendEnrollmentReceiptJob",
          "exception_summary": "SMTP connection timed out",
          "failed_at": "2026-12-15T09:50:00Z"
        }
      ],
      "pending_jobs": 4,
      "failed_jobs": 1,
      "disk_used_percent": 46.2,
      "platform_usage_7d": [
        { "platform": "Web Portal", "count": 9512, "percent": 58.4 },
        { "platform": "Windows Desktop", "count": 2231, "percent": 13.7 }
      ],
      "activity_7d": [
        { "date": "2026-12-13", "label": "Sun", "value": 2340 }
      ],
      "observability_tools": [
        { "key": "pulse", "label": "Laravel Pulse", "installed": true, "enabled": true, "dashboard_url": "/pulse" }
      ],
      "recent_audit_events": [
        { "id": 9041, "event": "Posted Official Receipt", "actor": "Maria Cruz", "subject": "OR-2025-4418", "created_at": "4 mins ago", "severity": "info" }
      ],
      "feature_toggles": [
        { "key": "enterprise_reporting", "label": "Enterprise Analytics", "enabled": true }
      ],
      "open_tickets_count": 6,
      "overdue_borrowings_count": 9
    }
  }
}
""";

var deskEnv = JsonSerializer.Deserialize(fullDeskJson, AdminDashboardJsonContext.Default.DeskPayloadEnvelope);
var desk = deskEnv?.Data;
Check(desk is not null && desk.Id == "executive" && desk.Scope?.DisplayLabel == "School of Arts & Sciences (SAS)", "full desk payload & scope");
Check(desk!.Kpis is { Count: 1 } && desk.Kpis[0].Sparkline?.Count == 5 && desk.Kpis[0].DeltaPercent == 8.4, "kpi sparkline and delta");
Check(desk.Queues is { Count: 2 } && desk.Queues[0].Id == "401" && desk.Queues[0].EffectiveDesktopRoute == "enrollments", "numeric queue id and web href route mapping");
Check(desk.Queues![1].EffectiveDesktopRoute == "students.documents", "explicit desktop_route honored");
Check(desk.Trends is { Count: 1 } && desk.Trends[0].Points is { Count: 2 } && desk.Trends[0].Points![1].SecondaryValue == 31, "trend points and secondary value");
Check(desk.Tables is { Count: 1 } && desk.Tables[0].Rows is { Count: 2 }
    && desk.Tables[0].Rows![0]["students"] == "368"
    && desk.Tables[0].Rows![0]["active"] == "true"
    && desk.Tables[0].Rows![0]["note"] == "", "table rows converter handles strings, numbers, bools, and nulls");
Check(desk.FinanceSnapshot is { CollectionRate: 79.3, TodayCollection: 184500, PendingTuitionRequestsCount: 9 }, "finance snapshot fields");
Check(desk.MultiCampus is { Count: 1 } && desk.MultiCampus[0].Enrollments == 564, "multi-campus rows");
Check(desk.Demographics is { Count: 1 } && desk.Demographics[0].Volume == 3820000, "demographics breakdown");
Check(desk.DataQuality is { ScorePercent: 94.6, PendingDocumentsCount: 27, Issues.Count: 1 }, "data quality issues");
Check(desk.GradeRelease is { TotalClasses: 158, Published: 124, WaitlistedCount: 19 } && Math.Abs(desk.GradeRelease.PublishedPercent - 78.48) < 0.1, "grade release metrics");
Check(desk.EcosystemHealth is { OnlineTotal: 312, OnlineWeb: 190, OnlineMobile: 78, OnlineDesktop: 44, OnlineBoth: 12, OnlineWindowMinutes: 15, DiskUsedPercent: 46.2, OpenTicketsCount: 6, OverdueBorrowingsCount: 9 }, "ecosystem health summary and 3-platform live split");
Check(desk.EcosystemHealth!.OnlineDesktopVersions is { Count: 2 } && desk.EcosystemHealth.OnlineDesktopVersions[0].IsLatest && !desk.EcosystemHealth.OnlineDesktopVersions[1].IsLatest, "desktop fleet version matrix deserializes");
Check(desk.EcosystemHealth.OnlineUsers is { Count: 1 } && desk.EcosystemHealth.OnlineUsers[0].Id == "7" && desk.EcosystemHealth.OnlineUsers[0].OnDesktop && desk.EcosystemHealth.OnlineUsers[0].ActiveDesktopVersion == "0.31.0", "live online users roster deserializes with numeric id and desktop telemetry");
Check(desk.EcosystemHealth.PlatformTrend7d is { Count: 1 } && desk.EcosystemHealth.PlatformTrend7d[0].Desktop == 38, "7-day stacked platform trend deserializes");
Check(desk.EcosystemHealth.Runtime is { PhpVersion: "8.4.5", BroadcastDriver: "reverb", DiskTotalGb: 250.0, MemoryMb: 256 }, "runtime stack & disk GB telemetry deserializes");
Check(desk.EcosystemHealth.SecurityPosture is { MfaAdoptionPercent: 75, ActiveTokensCount: 318 }, "security posture MFA & token counts deserialize");
Check(desk.EcosystemHealth.RecentFailedJobs is { Count: 1 } && desk.EcosystemHealth.RecentFailedJobs[0].Id == "91" && desk.EcosystemHealth.RecentFailedJobs[0].JobName == "SendEnrollmentReceiptJob", "recent failed jobs list deserializes");
Check(desk.EcosystemHealth.RecentAuditEvents is { Count: 1 } && desk.EcosystemHealth.RecentAuditEvents[0].Id == "9041", "audit event numeric id converted cleanly");

// Round-trip serialization verification (used by LocalResilienceStore disk cache)
var reserializedDesk = JsonSerializer.Serialize(desk, AdminDashboardJsonContext.Default.DeskPayloadDto);
var roundTrippedDesk = JsonSerializer.Deserialize(reserializedDesk, AdminDashboardJsonContext.Default.DeskPayloadDto);
Check(roundTrippedDesk?.Id == "executive" && roundTrippedDesk.Tables?[0].Rows?[0]["students"] == "368" && roundTrippedDesk.EcosystemHealth?.OnlineDesktop == 44 && roundTrippedDesk.EcosystemHealth?.Runtime?.BroadcastDriver == "reverb", "desk payload and IT telemetry round-trip cleanly via source-gen context");

// 3. Transaction Analytics deserialization
const string txJson = """
{
  "data": {
    "range": "30d",
    "currency": "PHP",
    "total_volume": 12420000,
    "total_count": 954,
    "average_ticket": 13018.87,
    "today_volume": 184500,
    "today_count": 29,
    "period_growth_percent": 11.4,
    "previous_volume": 11149012,
    "methods": [
      { "method": "cash", "label": "Cash", "count": 412, "amount": 5365000, "percent": 43.2 },
      { "method": "gcash", "label": "GCash", "count": 268, "amount": 3328000, "percent": 26.8 }
    ],
    "categories": [
      { "key": "tuition", "label": "Tuition & Assessment", "count": 688, "amount": 10457640, "percent": 84.2 }
    ],
    "origins": [
      { "key": "desktop_cashier", "label": "Desktop Cashier Desk", "count": 554, "amount": 7253280, "percent": 58.4 }
    ],
    "programs": [
      { "program_code": "BSCS", "program_name": "BS Computer Science", "count": 282, "amount": 3825360, "percent": 30.8 }
    ],
    "top_cashiers": [
      { "cashier_id": 2, "name": "Maria Cruz", "count": 394, "amount": 5315760, "percent": 42.8 }
    ],
    "daily_series": [
      { "date": "2026-12-13", "label": "Dec 13", "amount": 892000, "count": 67 }
    ]
  }
}
""";

var txEnv = JsonSerializer.Deserialize(txJson, AdminDashboardJsonContext.Default.TransactionAnalyticsEnvelope);
var tx = txEnv?.Resolve();
Check(tx is { TotalVolume: 12420000, TotalCount: 954, PeriodGrowthPercent: 11.4 }, "transaction analytics headline figures");
Check(tx!.Methods is { Count: 2 } && tx.Methods[1].DisplayLabel == "GCash", "transaction methods breakdown");
Check(tx.Categories is { Count: 1 } && tx.Origins is { Count: 1 }, "transaction categories and origins");
Check(tx.Programs is { Count: 1 } && tx.Programs[0].DisplayLabel == "BSCS", "transaction program breakdown");
Check(tx.TopCashiers is { Count: 1 } && tx.TopCashiers[0].CashierId == "2", "cashier numeric id handled safely");
Check(tx.DailySeries is { Count: 1 } && tx.DailySeries[0].DisplayLabel == "Dec 13", "transaction daily series");

// 4. Monitoring Overview & Portal Fallback deserialization
const string monitoringJson = """
{
  "data": {
    "online_total": 145,
    "online_students": 120,
    "online_faculty": 18,
    "online_admins": 7,
    "pending_jobs": 2,
    "failed_jobs": 1,
    "disk_used_percent": 61.5,
    "observability_tools": [
      { "key": "horizon", "label": "Horizon", "installed": true, "enabled": true, "dashboard_url": "/horizon" }
    ],
    "open_tickets_count": 4,
    "overdue_borrowings_count": 3
  }
}
""";
var monEnv = JsonSerializer.Deserialize(monitoringJson, AdminDashboardJsonContext.Default.MonitoringOverviewEnvelope);
Check(monEnv?.Data is { OnlineTotal: 145, FailedJobs: 1, DiskUsedPercent: 61.5, ObservabilityTools.Count: 1 }, "monitoring overview envelope");

const string portalFallbackWrappedJson = """
{
  "data": {
    "stats": { "students": 1248, "overdue_borrowings": 7 },
    "online_students": 90,
    "online_faculty": 12,
    "online_admins": 4,
    "pending_jobs": 3,
    "failed_jobs": 0,
    "disk_used_percent": 52.8,
    "tickets": { "open": 5, "total": 19 },
    "platform_usage_7d": [
      { "platform": "Web", "count": 800, "percent": 80.0 },
      { "platform": "Desktop", "count": 200, "percent": 20.0 }
    ]
  }
}
""";
var portalWrapped = JsonSerializer.Deserialize(portalFallbackWrappedJson, AdminDashboardJsonContext.Default.PortalFallbackEnvelope);
var portalHealth = portalWrapped!.Resolve().ToEcosystemHealth();
Check(portalHealth is { OnlineTotal: 106, OpenTicketsCount: 5, OverdueBorrowingsCount: 7, DiskUsedPercent: 52.8 }, "portal wrapped fallback converts to ecosystem health");

const string portalFallbackFlatJson = """
{
  "online_students": 10,
  "online_faculty": 2,
  "online_admins": 1,
  "tickets": [{ "id": 1 }, { "id": 2 }, { "id": 3 }]
}
""";
var portalFlat = JsonSerializer.Deserialize(portalFallbackFlatJson, AdminDashboardJsonContext.Default.PortalFallbackEnvelope);
var portalFlatHealth = portalFlat!.Resolve().ToEcosystemHealth();
Check(portalFlatHealth is { OnlineTotal: 13, OpenTicketsCount: 3 }, "portal flat fallback with array tickets converts cleanly");

// 5. DashboardDeskHelper.ResolveInitialDeskId
var allDesks = catalogEnv.Data.Desks!;
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, "ACCOUNTING", "executive", "registrar") == "accounting", "preferred desk overrides default and role (case-insensitive)");
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, "nonexistent", "registrar", "cashier") == "registrar", "valid default desk used when preferred missing");
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, null, "unknown", "cashier") == "accounting", "cashier role maps to accounting desk");
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, null, null, "dean") == "academic", "dean role maps to academic desk");
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, null, null, "student_affairs_officer") == "student-affairs", "student affairs role maps to student-affairs desk");
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, null, null, "hr_manager") == "hr", "hr role maps to hr desk");
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, null, null, "it_support") == "it-admin", "it_support role maps to it-admin desk");
Check(DashboardDeskHelper.ResolveInitialDeskId(allDesks, null, null, "unknown_role") == "executive", "unknown role falls back to executive");
var limitedDesks = new List<DeskOptionDto> { new("registrar", "Registrar", "", null) };
Check(DashboardDeskHelper.ResolveInitialDeskId(limitedDesks, "accounting", "executive", "cashier") == "registrar", "falls back to first available desk when neither preferred, default, role, nor executive exist");
Check(DashboardDeskHelper.ResolveInitialDeskId(null, null, null, "cashier") == "accounting", "null desks falls back to role desk");
Check(DashboardDeskHelper.ResolveInitialDeskId([], null, null, null) == "executive", "empty desks falls back to executive");

// 6. DashboardDeskHelper.MapWebHrefToDesktopRoute
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/enrollments", "custom.route") == "custom.route", "explicit route takes precedence");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/enrollments", null) == "enrollments", "enrollments href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/enrollments/waitlists?section=1", null) == "enrollments.waitlists", "waitlists href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/enrollments/create", null) == "enrollments.create", "enrollment create href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/enrollments/batch", null) == "enrollments.batch", "enrollment batch href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/enrollments/period", null) == "enrollments.period", "enrollment period href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/finance/tuition-requests?status=open", null) == "finance", "finance tuition-requests href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("https://campus.koakademy.edu/administrators/finance/cashier#counter", null) == "finance", "absolute finance URL maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/students/documents?status=pending", null) == "students.documents", "student documents href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/students/duplicates", null) == "students.duplicates", "student duplicates href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/students/42", null) == "students", "student detail href maps");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/classes/201", null) == "academics", "classes href maps to academics");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/users", null) == "administration", "users href maps to administration");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/help-tickets?open=1", null) == "administration", "help-tickets href maps to administration");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute("/administrators/settings", null) == "settings", "settings href maps to settings");
Check(DashboardDeskHelper.MapWebHrefToDesktopRoute(null, null) == "overview", "null href defaults to overview");

// 7. DashboardDeskHelper.NormalizeChartPoints
Check(DashboardDeskHelper.NormalizeChartPoints([]).Length == 0, "empty chart points returns empty");
Check(DashboardDeskHelper.NormalizeChartPoints(null).Length == 0, "null chart points returns empty");
var singlePos = DashboardDeskHelper.NormalizeChartPoints([42.0]);
Check(singlePos.Length == 1 && singlePos[0] is > 0.0 and <= 1.0, "single positive point normalizes inside (0,1]");
var singleZero = DashboardDeskHelper.NormalizeChartPoints([0.0]);
Check(singleZero.Length == 1 && singleZero[0] == 0.0, "single zero point normalizes to 0");
var allZero = DashboardDeskHelper.NormalizeChartPoints([0, 0, 0]);
Check(allZero.All(v => v == 0.0), "constant zero normalizes to all 0");
var constPos = DashboardDeskHelper.NormalizeChartPoints([50, 50, 50]);
Check(constPos.All(v => Math.Abs(v - 0.5) < 1e-9), "constant positive normalizes flat at 0.5");
var negToPos = DashboardDeskHelper.NormalizeChartPoints([-10, 0, 10]);
Check(Math.Abs(negToPos[0] - 0.0) < 1e-9 && Math.Abs(negToPos[1] - 0.5) < 1e-9 && Math.Abs(negToPos[2] - 1.0) < 1e-9, "negative to positive normalizes linearly");
var withNan = DashboardDeskHelper.NormalizeChartPoints([double.NaN, 10, double.PositiveInfinity, 20]);
Check(withNan.All(v => double.IsFinite(v) && v >= 0.0 && v <= 1.0), "non-finite values sanitized cleanly");

// 8. DashboardDeskHelper.FormatCompactMetric
Check(DashboardDeskHelper.FormatCompactMetric(12_400_000, "currency") == "₱12.4M", "compact currency millions");
Check(DashboardDeskHelper.FormatCompactMetric(184_500, "currency") == "₱184,500", "compact currency thousands");
Check(DashboardDeskHelper.FormatCompactMetric(1_500_000_000, "currency") == "₱1.5B", "compact currency billions");
Check(DashboardDeskHelper.FormatCompactMetric(-45_000, "currency") == "-₱45,000", "negative currency formatting");
Check(DashboardDeskHelper.FormatCompactMetric(79.3, "percent") == "79.3%", "compact percent formatting");
Check(DashboardDeskHelper.FormatCompactMetric(0, "percent") == "0.0%", "zero percent formatting");
Check(DashboardDeskHelper.FormatCompactMetric(1248, "number") == "1,248", "compact number formatting");
Check(DashboardDeskHelper.FormatCompactMetric(2_500_000, "number") == "2.5M", "compact large number millions");
Check(DashboardDeskHelper.FormatCompactMetric(double.NaN, "number") == "0", "NaN metric formats safely as 0");

Console.WriteLine($"PASS: {checks} Admin Dashboard contract & helper checks");

void Check(bool condition, string label)
{
    if (!condition)
    {
        throw new InvalidOperationException($"FAILED: {label}");
    }
    checks++;
}
