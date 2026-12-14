using System.Diagnostics;
using System.Text;
using System.Text.Json;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Documents;

var checks = 0;

// 1. ReportCatalogEnvelope deserialization via AOT AdminReportingJsonContext
const string catalogJson = """
{
  "data": {
    "context": {
      "school_id": 1,
      "school_name": "School of Arts & Sciences",
      "school_year": "2025 - 2026",
      "semester": 1,
      "period_label": "SY 2025 - 2026 · 1st Semester",
      "can_multi_campus": true
    },
    "packs": [
      {
        "key": "regulatory",
        "title": "CHED & Regulatory Compliance",
        "description": "Official CHED export packages",
        "reports": [
          {
            "key": "ched_enrollment_list",
            "title": "CHED Enrollment List (Form B)",
            "description": "Enrolled student roster",
            "category": "regulatory",
            "agency": "CHED",
            "format": "XLSX / CSV",
            "delivery": "async",
            "available": true,
            "unavailable_reason": null
          },
          {
            "key": "ched_graduates_list",
            "title": "CHED List of Graduates",
            "category": "regulatory",
            "agency": "CHED",
            "format": "XLSX",
            "delivery": "async",
            "available": false,
            "unavailable_reason": "No graduation cohort configured for term."
          }
        ]
      }
    ],
    "data_quality": {
      "total_records": 1248,
      "score_percent": 94.6,
      "missing_sex_count": 9,
      "unclassified_intake_count": 15,
      "pending_documents_count": 27,
      "pending_credentials_count": 16,
      "issues": [
        { "label": "Missing Sex / Gender", "count": 9, "severity": "danger" }
      ]
    },
    "active_jobs": [
      {
        "id": 9001,
        "type": "ched_enrollment_list",
        "title": "CHED Enrollment List (Form B)",
        "status": "completed",
        "stage": "Ready",
        "percentage": 100,
        "message": "1,248 records exported",
        "download_url": "/administrators/reports/exports/9001/download",
        "api_download_url": "/api/v1/admin/reports/exports/9001/download",
        "actions": {
          "can_cancel": false,
          "can_retry": false,
          "can_dismiss": true,
          "can_download": true
        },
        "error": null,
        "created_at": "2026-12-14T04:10:00Z",
        "completed_at": "2026-12-14T04:12:00Z"
      }
    ]
  }
}
""";

var catalogEnv = JsonSerializer.Deserialize(catalogJson, AdminReportingJsonContext.Default.ReportCatalogEnvelope);
Check(catalogEnv?.Data is not null, "catalog envelope deserializes");
Check(catalogEnv!.Data!.Context is { SchoolId: 1, SchoolYear: "2025 - 2026", Semester: 1, CanMultiCampus: true }, "catalog context fields");
Check(catalogEnv.Data.Packs is { Count: 1 } && catalogEnv.Data.Packs[0].Reports?.Count == 2, "catalog packs and reports");
Check(catalogEnv.Data.Packs![0].Reports![1] is { Available: false, UnavailableReason: "No graduation cohort configured for term." }, "unavailable report metadata");
Check(catalogEnv.Data.DataQuality is { TotalRecords: 1248, ScorePercent: 94.6, Issues.Count: 1 }, "catalog CHED data quality");
Check(catalogEnv.Data.ActiveJobs is { Count: 1 } && catalogEnv.Data.ActiveJobs[0].Id == "9001" && catalogEnv.Data.ActiveJobs[0].Actions?.CanDownload == true, "catalog active jobs numeric id & actions");

// 2. ActiveJobsListEnvelope, ActiveJobSingleEnvelope, QueueRegulatoryExportRequest/Envelope
const string activeJobsJson = """
{
  "jobs": [
    {
      "id": "job-uuid-42",
      "type": "ched_promotional_report",
      "title": "CHED Promotional Report",
      "status": "processing",
      "stage": "Compiling grades",
      "percentage": 64.5,
      "message": "Processing batch 3 of 5",
      "actions": { "can_cancel": true, "can_retry": false, "can_dismiss": false, "can_download": false },
      "created_at": "2026-12-14T04:15:00Z"
    },
    {
      "id": 9002,
      "type": "ched_faculty_profile",
      "title": "CHED Faculty Profile",
      "status": "failed",
      "stage": "Validation error",
      "percentage": 40,
      "actions": { "can_cancel": false, "can_retry": true, "can_dismiss": true, "can_download": false },
      "error": { "code": "MISSING_DEGREE", "summary": "3 faculty missing degree metadata." }
    }
  ],
  "count": 2,
  "has_active": true
}
""";

var jobsEnv = JsonSerializer.Deserialize(activeJobsJson, AdminReportingJsonContext.Default.ActiveJobsListEnvelope);
Check(jobsEnv is { Count: 2, HasActive: true } && jobsEnv.ResolveJobs().Count == 2, "active jobs list envelope");
Check(jobsEnv!.Jobs![0].IsActive && Math.Abs(jobsEnv.Jobs[0].Percentage - 64.5) < 0.01, "processing job IsActive and decimal percentage");
Check(jobsEnv.Jobs[1].Id == "9002" && jobsEnv.Jobs[1].Error?.Code == "MISSING_DEGREE" && jobsEnv.Jobs[1].Actions?.CanRetry == true, "failed job error and retry action");

const string singleJobJson = """
{
  "job": {
    "id": "job-uuid-42",
    "title": "CHED Promotional Report",
    "status": "cancelled",
    "actions": { "can_cancel": false, "can_retry": true, "can_dismiss": true, "can_download": false }
  }
}
""";
var singleJobEnv = JsonSerializer.Deserialize(singleJobJson, AdminReportingJsonContext.Default.ActiveJobSingleEnvelope);
Check(singleJobEnv?.ResolveJob() is { Id: "job-uuid-42", Status: "cancelled", IsActive: false }, "single job envelope");

var queueReq = new QueueRegulatoryExportRequest("ched_enrollment_list", "2025 - 2026", 1, DepartmentId: 4, CourseId: null);
var queueReqJson = JsonSerializer.Serialize(queueReq, AdminReportingJsonContext.Default.QueueRegulatoryExportRequest);
Check(queueReqJson.Contains("\"report_key\":\"ched_enrollment_list\"", StringComparison.Ordinal)
    && queueReqJson.Contains("\"department_id\":4", StringComparison.Ordinal)
    && !queueReqJson.Contains("course_id", StringComparison.Ordinal), "queue request serializes omitting null fields");

const string queueRespJson = """
{
  "message": "Export queued.",
  "data": {
    "id": "job-uuid-99",
    "type": "ched_enrollment_list",
    "title": "CHED Enrollment List",
    "status": "queued",
    "percentage": 0,
    "actions": { "can_cancel": true, "can_retry": false, "can_dismiss": false, "can_download": false }
  }
}
""";
var queueResp = JsonSerializer.Deserialize(queueRespJson, AdminReportingJsonContext.Default.QueueRegulatoryExportEnvelope);
Check(queueResp?.Data is { Id: "job-uuid-99", Status: "queued", IsActive: true }, "queue response envelope");

// 3. FinancialAuditReportEnvelope deserialization (including quoted numeric strings from PDO/MySQL)
const string financialJson = """
{
  "data": {
    "range": "30d",
    "period_label": "SY 2025 - 2026 · 1st Semester",
    "generated_at": "2026-12-14T04:30:00Z",
    "summary": {
      "total_assessed": 15660000,
      "total_collected": "12420000.00",
      "current_term_collectibles": 2827200,
      "prior_arrears_total": 412800,
      "prior_arrears_count": 34,
      "collection_rate": 79.3,
      "period_volume": 12420000,
      "period_transactions": 954,
      "today_volume": 184500,
      "today_transactions": 29
    },
    "ar_aging_rows": [
      {
        "student_id": 101,
        "student_number": "2022-00148",
        "student_name": "Alvarez, Miguel Antonio",
        "program": "BSCS",
        "current_term_balance": 18450.00,
        "prior_arrears_balance": 24600.00,
        "total_balance": 43050.00,
        "unpaid_terms_count": 3,
        "standing": "Prior Arrears"
      },
      {
        "student_id": "102",
        "student_number": "2023-00412",
        "student_name": "=HYPERLINK(\"http://evil\",\"Bautista, Clarisse\")",
        "program": "BSA",
        "current_term_balance": 21200.00,
        "prior_arrears_balance": 0.00,
        "total_balance": 21200.00,
        "unpaid_terms_count": 1,
        "standing": "Current Due"
      }
    ],
    "by_method": [
      { "method": "cash", "label": "Cash", "count": 412, "amount": 5365440, "percent": 43.2 },
      { "method": "gcash", "label": "GCash", "count": 268, "amount": 3328560, "percent": 26.8 }
    ],
    "by_category": [
      { "key": "tuition", "label": "Tuition & Assessment", "count": 688, "amount": 10457640, "percent": 84.2 }
    ],
    "by_cashier": [
      { "cashier_id": 2, "name": "Maria Cruz", "count": 394, "amount": 5315760, "percent": 42.8 }
    ]
  }
}
""";

var financialEnv = JsonSerializer.Deserialize(financialJson, AdminReportingJsonContext.Default.FinancialAuditReportEnvelope);
var financial = financialEnv?.Data;
Check(financial is not null && financial.Summary is { TotalAssessed: 15660000, TotalCollected: 12420000, PriorArrearsCount: 34, CollectionRate: 79.3 }, "financial audit summary & string number handling");
Check(financial!.ArAgingRows is { Count: 2 } && financial.ArAgingRows[0].StudentId == "101" && financial.ArAgingRows[1].StudentId == "102", "financial AR aging numeric & string student_id");
Check(financial.ByMethod is { Count: 2 } && financial.ByCategory is { Count: 1 } && financial.ByCashier is { Count: 1 } && financial.ByCashier[0].CashierId == "2", "financial breakdowns");

// 4. AcademicCensusReportEnvelope deserialization
const string academicJson = """
{
  "data": {
    "period_label": "SY 2025 - 2026 · 1st Semester",
    "generated_at": "2026-12-14T04:30:00Z",
    "summary": {
      "total_enrolled": 1248,
      "previous_semester_count": 1152,
      "total_programs": 6,
      "total_classes": 158,
      "published_classes": 124,
      "unassigned_classes": 6,
      "waitlisted_count": 19,
      "data_quality_score": 94.6
    },
    "program_matrix": [
      { "program_code": "BSCS", "program_title": "BS Computer Science", "year_1": 96, "year_2": 84, "year_3": 74, "year_4": 66, "male": 198, "female": 122, "total": 320 },
      { "program_code": "BSIT", "program_title": "BS Information Technology", "year_1": 92, "year_2": 78, "year_3": 68, "year_4": 62, "male": 184, "female": 116, "total": 300 }
    ],
    "faculty_load_rows": [
      { "faculty_name": "Prof. Rafael Navarro", "department": "Computer Studies", "classes_count": 6, "published_count": 6, "pending_count": 0, "status": "Complete" },
      { "faculty_name": "Engr. Noel Panganiban", "department": "Electrical Engineering", "classes_count": 4, "published_count": 1, "pending_count": 3, "status": "Overdue" }
    ],
    "data_quality": {
      "total_records": 1248,
      "score_percent": 94.6,
      "missing_sex_count": 9,
      "unclassified_intake_count": 15,
      "pending_documents_count": 27,
      "pending_credentials_count": 16
    }
  }
}
""";

var academicEnv = JsonSerializer.Deserialize(academicJson, AdminReportingJsonContext.Default.AcademicCensusReportEnvelope);
var academic = academicEnv?.Data;
Check(academic is not null && academic.Summary is { TotalEnrolled: 1248, PublishedClasses: 124, WaitlistedCount: 19 }, "academic census summary");
Check(academic!.ProgramMatrix is { Count: 2 } && academic.ProgramMatrix[0] is { ProgramCode: "BSCS", Year1: 96, Year4: 66, Total: 320 }, "academic program matrix");
Check(academic.FacultyLoadRows is { Count: 2 } && academic.FacultyLoadRows[1].Status == "Overdue", "academic faculty compliance rows");
Check(academic.DataQuality is { MissingSexCount: 9, PendingDocumentsCount: 27 }, "academic CHED data quality");

// 5. ConsolidatedReportEnvelope deserialization + round-trip serialization
const string consolidatedJson = """
{
  "data": {
    "school_year": "2025 - 2026",
    "semester": 1,
    "period_label": "SY 2025 - 2026 · 1st Semester",
    "generated_at": "2026-12-14T04:30:00Z",
    "rows": [
      { "school_id": 1, "name": "School of Arts & Sciences", "code": "SAS", "enrollments": 564, "students": 590, "courses": 14 },
      { "school_id": 2, "name": "College of Engineering", "code": "COE", "enrollments": 412, "students": 428, "courses": 11 },
      { "school_id": 3, "name": "School of Business", "code": "SBA", "enrollments": 272, "students": 294, "courses": 8 }
    ],
    "totals": { "schools": 3, "enrollments": 1248, "students": 1312 },
    "available_schools": [
      { "id": 1, "name": "School of Arts & Sciences", "code": "SAS" },
      { "id": 2, "name": "College of Engineering", "code": "COE" },
      { "id": 3, "name": "School of Business", "code": "SBA" }
    ]
  }
}
""";

var consolidatedEnv = JsonSerializer.Deserialize(consolidatedJson, AdminReportingJsonContext.Default.ConsolidatedReportEnvelope);
var consolidated = consolidatedEnv?.Data;
Check(consolidated is not null && consolidated.Rows?.Count == 3 && consolidated.Totals is { Schools: 3, Enrollments: 1248, Students: 1312 }, "consolidated report rows & totals");
Check(consolidated!.AvailableSchools is { Count: 3 } && consolidated.AvailableSchools[0].DisplayLabel == "School of Arts & Sciences (SAS)", "consolidated available schools");

var roundTrippedJson = JsonSerializer.Serialize(consolidated, AdminReportingJsonContext.Default.ConsolidatedReportDto);
var roundTripped = JsonSerializer.Deserialize(roundTrippedJson, AdminReportingJsonContext.Default.ConsolidatedReportDto);
Check(roundTripped?.Totals?.Enrollments == 1248 && roundTripped.Rows?.Count == 3, "consolidated report round-trips cleanly via AOT context");

// 6. ReportingStudioHelper.SanitizeCsvCell (RFC 4180 + Excel formula-injection neutralization)
Check(ReportingStudioHelper.SanitizeCsvCell(null) == "", "null csv cell returns empty");
Check(ReportingStudioHelper.SanitizeCsvCell("") == "", "empty csv cell returns empty");
Check(ReportingStudioHelper.SanitizeCsvCell("Plain Text") == "Plain Text", "plain text unchanged");
Check(ReportingStudioHelper.SanitizeCsvCell("=SUM(A1)") == "'=SUM(A1)", "formula = neutralized");
Check(ReportingStudioHelper.SanitizeCsvCell("+cmd") == "'+cmd", "formula +cmd neutralized");
Check(ReportingStudioHelper.SanitizeCsvCell("-1+1") == "'-1+1", "formula -1+1 neutralized");
Check(ReportingStudioHelper.SanitizeCsvCell("@evil") == "'@evil", "formula @evil neutralized");
Check(ReportingStudioHelper.SanitizeCsvCell("\t=1+1") == "'\t=1+1", "tab-prefixed formula neutralized");
Check(ReportingStudioHelper.SanitizeCsvCell("\r=1+1") == "\"'\r=1+1\"", "CR-prefixed formula neutralized and RFC 4180 quoted");
Check(ReportingStudioHelper.SanitizeCsvCell("=SUM(A1,B1)") == "\"'=SUM(A1,B1)\"", "comma formula neutralized and quoted");
Check(ReportingStudioHelper.SanitizeCsvCell("-2450.00") == "-2450.00", "negative decimal number kept intact");
Check(ReportingStudioHelper.SanitizeCsvCell("-42") == "-42", "negative integer kept intact");
Check(ReportingStudioHelper.SanitizeCsvCell("+15.50") == "+15.50", "positive signed decimal kept intact");
Check(ReportingStudioHelper.SanitizeCsvCell("Reyes, Maria \"M\"") == "\"Reyes, Maria \"\"M\"\"\"", "RFC 4180 comma & quote escaping");
Check(ReportingStudioHelper.SanitizeCsvCell("Line 1\nLine 2") == "\"Line 1\nLine 2\"", "RFC 4180 newline quoting");

// 7. ReportingStudioHelper.SanitizeFileName
Check(ReportingStudioHelper.SanitizeFileName("Financial: Audit / 2026?.pdf", "fallback.pdf") == "Financial Audit 2026.pdf", "removes invalid path chars cleanly");
Check(ReportingStudioHelper.SanitizeFileName("../../etc/passwd", "safe.csv") == "etcpasswd", "strips path traversal");
Check(ReportingStudioHelper.SanitizeFileName("   ***???///   ", "default_report.csv") == "default_report.csv", "falls back when input has only invalid chars");
Check(ReportingStudioHelper.SanitizeFileName("CON", "report") == "CON_file", "guards Windows reserved device name");
Check(ReportingStudioHelper.SanitizeFileName("KoAkademy_Financial_Audit_2026.pdf", "fallback.pdf") == "KoAkademy_Financial_Audit_2026.pdf", "preserves clean filenames");

// 8. ReportingStudioHelper.FormatJobStatusBadge
Check(ReportingStudioHelper.FormatJobStatusBadge("queued") == ("Queued", "info"), "queued badge");
Check(ReportingStudioHelper.FormatJobStatusBadge("PROCESSING") == ("Processing", "accent"), "processing badge case-insensitive");
Check(ReportingStudioHelper.FormatJobStatusBadge("completed") == ("Completed", "success"), "completed badge");
Check(ReportingStudioHelper.FormatJobStatusBadge("failed") == ("Failed", "danger"), "failed badge");
Check(ReportingStudioHelper.FormatJobStatusBadge("cancelled") == ("Cancelled", "warning"), "cancelled badge");
Check(ReportingStudioHelper.FormatJobStatusBadge("canceled") == ("Cancelled", "warning"), "canceled US spelling badge");
Check(ReportingStudioHelper.FormatJobStatusBadge(null) == ("Unknown", "neutral"), "null status badge fallback");

// 9. PDF Generators (valid %PDF- header, non-trivial output, fast <500ms render)
// Warm up PDFsharp font resolver once, then assert each report renders well under 500ms.
_ = InstitutionalReportPackExporter.RenderConsolidatedCampusPdf(
    new ConsolidatedReportDto(Rows: [], Totals: new ConsolidatedTotalsDto()),
    "Warmup",
    "Tester");

var sw = Stopwatch.StartNew();
var finPdf = InstitutionalReportPackExporter.RenderFinancialAuditPdf(
    financial,
    "KoAkademy University System",
    "School of Arts & Sciences (SAS)",
    "Dr. Elena Reyes");
sw.Stop();
Check(StartsWithPdfHeader(finPdf) && finPdf.Length > 2000, $"Financial Audit PDF valid ({finPdf.Length:N0} bytes)");
Check(sw.ElapsedMilliseconds < 500, $"Financial Audit PDF renders in <500ms (actual: {sw.ElapsedMilliseconds}ms)");

sw.Restart();
var acadPdf = InstitutionalReportPackExporter.RenderAcademicCensusPdf(
    academic,
    "KoAkademy University System",
    "School of Arts & Sciences (SAS)",
    "Dr. Elena Reyes");
sw.Stop();
Check(StartsWithPdfHeader(acadPdf) && acadPdf.Length > 2000, $"Academic Census PDF valid ({acadPdf.Length:N0} bytes)");
Check(sw.ElapsedMilliseconds < 500, $"Academic Census PDF renders in <500ms (actual: {sw.ElapsedMilliseconds}ms)");

sw.Restart();
var consPdf = InstitutionalReportPackExporter.RenderConsolidatedCampusPdf(
    consolidated,
    "KoAkademy University System",
    "Dr. Elena Reyes");
sw.Stop();
Check(StartsWithPdfHeader(consPdf) && consPdf.Length > 2000, $"Consolidated Campus PDF valid ({consPdf.Length:N0} bytes)");
Check(sw.ElapsedMilliseconds < 500, $"Consolidated Campus PDF renders in <500ms (actual: {sw.ElapsedMilliseconds}ms)");

// Empty-list resilience checks
var emptyFinPdf = InstitutionalReportPackExporter.RenderFinancialAuditPdf(new FinancialAuditReportDto(), "", "", "");
var emptyAcadPdf = InstitutionalReportPackExporter.RenderAcademicCensusPdf(new AcademicCensusReportDto(), "", "", "");
Check(StartsWithPdfHeader(emptyFinPdf) && StartsWithPdfHeader(emptyAcadPdf), "empty-payload PDFs render without throwing");

// 10. CSV Builders (UTF-8 BOM, expected headers/rows, formula-injection neutralization)
var finCsvBytes = InstitutionalReportPackExporter.BuildFinancialAuditCsv(financial);
Check(StartsWithUtf8Bom(finCsvBytes), "Financial Audit CSV starts with UTF-8 BOM");
var finCsvText = DecodeCsvWithoutBom(finCsvBytes);
Check(finCsvText.Contains("ACCOUNTS RECEIVABLE & PRIOR-TERM ARREARS AGING", StringComparison.Ordinal)
    && finCsvText.Contains("2022-00148", StringComparison.Ordinal)
    && finCsvText.Contains("Alvarez, Miguel Antonio", StringComparison.Ordinal)
    && finCsvText.Contains("Maria Cruz", StringComparison.Ordinal), "Financial Audit CSV contains AR aging and cashier rows");
Check(finCsvText.Contains("\"'=HYPERLINK(\"\"http://evil\"\",\"\"Bautista, Clarisse\"\")\"", StringComparison.Ordinal), "Financial Audit CSV neutralizes formula injection in student name");

var acadCsvBytes = InstitutionalReportPackExporter.BuildAcademicCensusCsv(academic);
Check(StartsWithUtf8Bom(acadCsvBytes), "Academic Census CSV starts with UTF-8 BOM");
var acadCsvText = DecodeCsvWithoutBom(acadCsvBytes);
Check(acadCsvText.Contains("PROGRAM ENROLLMENT MATRIX", StringComparison.Ordinal)
    && acadCsvText.Contains("BSCS,BS Computer Science,96,84,74,66,198,122,320", StringComparison.Ordinal)
    && acadCsvText.Contains("Prof. Rafael Navarro,Computer Studies,6,6,0,Complete", StringComparison.Ordinal)
    && acadCsvText.Contains("CHED DATA QUALITY AUDIT", StringComparison.Ordinal), "Academic Census CSV contains program matrix, faculty rows, and CHED quality");

var consCsvBytes = InstitutionalReportPackExporter.BuildConsolidatedCsv(consolidated);
Check(StartsWithUtf8Bom(consCsvBytes), "Consolidated CSV starts with UTF-8 BOM");
var consCsvText = DecodeCsvWithoutBom(consCsvBytes);
Check(consCsvText.Contains("1,School of Arts & Sciences,SAS,564,45.2,590,14", StringComparison.Ordinal)
    && consCsvText.Contains("INSTITUTIONAL TOTAL,3 campuses,1248,100.0,1312,33", StringComparison.Ordinal), "Consolidated CSV contains campus rows, shares, and totals");

Console.WriteLine($"PASS: {checks} Admin Reporting contract, helper, PDF & CSV checks");

static bool StartsWithPdfHeader(byte[] bytes) =>
    bytes.Length >= 5
    && bytes[0] == (byte)'%'
    && bytes[1] == (byte)'P'
    && bytes[2] == (byte)'D'
    && bytes[3] == (byte)'F'
    && bytes[4] == (byte)'-';

static bool StartsWithUtf8Bom(byte[] bytes) =>
    bytes.Length >= 3
    && bytes[0] == 0xEF
    && bytes[1] == 0xBB
    && bytes[2] == 0xBF;

static string DecodeCsvWithoutBom(byte[] bytes) =>
    Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);

void Check(bool condition, string label)
{
    if (!condition)
    {
        throw new InvalidOperationException($"FAILED: {label}");
    }
    checks++;
}
