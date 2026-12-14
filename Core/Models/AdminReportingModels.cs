using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

// --- Report Catalog & Context DTOs ---

public sealed record ReportCatalogEnvelope(
    [property: JsonPropertyName("data")] ReportCatalogDto? Data = null);

public sealed record ReportCatalogDto(
    [property: JsonPropertyName("context")] ReportContextDto? Context = null,
    [property: JsonPropertyName("packs")] List<ReportPackDto>? Packs = null,
    [property: JsonPropertyName("data_quality")] DashboardDataQualityDto? DataQuality = null,
    [property: JsonPropertyName("active_jobs")] List<ActiveExportJobDto>? ActiveJobs = null);

public sealed record ReportContextDto(
    [property: JsonPropertyName("school_id")] int? SchoolId = null,
    [property: JsonPropertyName("school_name")] string? SchoolName = null,
    [property: JsonPropertyName("school_year")] [property: JsonConverter(typeof(DashboardFlexibleNullableStringConverter))] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int? Semester = null,
    [property: JsonPropertyName("period_label")] string? PeriodLabel = null,
    [property: JsonPropertyName("can_multi_campus")] bool CanMultiCampus = false);

public sealed record ReportPackDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("reports")] List<ReportDefinitionDto>? Reports = null);

public sealed record ReportDefinitionDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string? Description = null,
    [property: JsonPropertyName("category")] string? Category = null,
    [property: JsonPropertyName("agency")] string? Agency = null,
    [property: JsonPropertyName("format")] string? Format = null,
    [property: JsonPropertyName("delivery")] string? Delivery = null,
    [property: JsonPropertyName("available")] bool Available = true,
    [property: JsonPropertyName("unavailable_reason")] string? UnavailableReason = null);

// --- Async Export Jobs & Queueing DTOs ---

public sealed record ActiveJobsListEnvelope(
    [property: JsonPropertyName("jobs")] List<ActiveExportJobDto>? Jobs = null,
    [property: JsonPropertyName("count")] int Count = 0,
    [property: JsonPropertyName("has_active")] bool HasActive = false,
    [property: JsonPropertyName("data")] List<ActiveExportJobDto>? Data = null)
{
    public List<ActiveExportJobDto> ResolveJobs() => Jobs ?? Data ?? [];
}

public sealed record ActiveJobSingleEnvelope(
    [property: JsonPropertyName("job")] ActiveExportJobDto? Job = null,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("data")] ActiveExportJobDto? Data = null)
{
    public ActiveExportJobDto? ResolveJob() => Job ?? Data;
}

public sealed record ActiveExportJobDto(
    [property: JsonPropertyName("id")] [property: JsonConverter(typeof(DashboardFlexibleStringConverter))] string Id,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("title")] string Title = "",
    [property: JsonPropertyName("status")] string Status = "queued",
    [property: JsonPropertyName("stage")] string? Stage = null,
    [property: JsonPropertyName("percentage")] double Percentage = 0,
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("download_url")] string? DownloadUrl = null,
    [property: JsonPropertyName("api_download_url")] string? ApiDownloadUrl = null,
    [property: JsonPropertyName("actions")] ActiveExportJobActionsDto? Actions = null,
    [property: JsonPropertyName("error")] ActiveExportJobErrorDto? Error = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("completed_at")] string? CompletedAt = null)
{
    [JsonIgnore]
    public bool IsActive =>
        string.Equals(Status, "queued", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "pending", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "processing", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Status, "running", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public (string Label, string Tone) StatusBadge => ReportingStudioHelper.FormatJobStatusBadge(Status);
}

public sealed record ActiveExportJobActionsDto(
    [property: JsonPropertyName("can_cancel")] bool CanCancel = false,
    [property: JsonPropertyName("can_retry")] bool CanRetry = false,
    [property: JsonPropertyName("can_dismiss")] bool CanDismiss = false,
    [property: JsonPropertyName("can_download")] bool CanDownload = false);

public sealed record ActiveExportJobErrorDto(
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("summary")] string? Summary = null);

public sealed record QueueRegulatoryExportRequest(
    [property: JsonPropertyName("report_key")] string ReportKey,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int? Semester = null,
    [property: JsonPropertyName("department_id")] int? DepartmentId = null,
    [property: JsonPropertyName("course_id")] int? CourseId = null);

public sealed record QueueRegulatoryExportEnvelope(
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("data")] ActiveExportJobDto? Data = null,
    [property: JsonPropertyName("job")] ActiveExportJobDto? Job = null)
{
    public ActiveExportJobDto? ResolveJob() => Data ?? Job;
}

// --- Financial & Cashier Audit Report DTOs ---

public sealed record FinancialAuditReportEnvelope(
    [property: JsonPropertyName("data")] FinancialAuditReportDto? Data = null);

public sealed record FinancialAuditReportDto(
    [property: JsonPropertyName("range")] string? Range = null,
    [property: JsonPropertyName("period_label")] string? PeriodLabel = null,
    [property: JsonPropertyName("generated_at")] string? GeneratedAt = null,
    [property: JsonPropertyName("summary")] FinancialAuditSummaryDto? Summary = null,
    [property: JsonPropertyName("ar_aging_rows")] List<ArAgingRowDto>? ArAgingRows = null,
    [property: JsonPropertyName("by_method")] List<TransactionMethodBreakdownDto>? ByMethod = null,
    [property: JsonPropertyName("by_category")] List<TransactionBreakdownItemDto>? ByCategory = null,
    [property: JsonPropertyName("by_cashier")] List<TransactionCashierLeaderboardDto>? ByCashier = null);

public sealed record FinancialAuditSummaryDto(
    [property: JsonPropertyName("total_assessed")] double TotalAssessed = 0,
    [property: JsonPropertyName("total_collected")] double TotalCollected = 0,
    [property: JsonPropertyName("current_term_collectibles")] double CurrentTermCollectibles = 0,
    [property: JsonPropertyName("prior_arrears_total")] double PriorArrearsTotal = 0,
    [property: JsonPropertyName("prior_arrears_count")] int PriorArrearsCount = 0,
    [property: JsonPropertyName("collection_rate")] double CollectionRate = 0,
    [property: JsonPropertyName("period_volume")] double PeriodVolume = 0,
    [property: JsonPropertyName("period_transactions")] int PeriodTransactions = 0,
    [property: JsonPropertyName("today_volume")] double TodayVolume = 0,
    [property: JsonPropertyName("today_transactions")] int TodayTransactions = 0);

public sealed record ArAgingRowDto(
    [property: JsonPropertyName("student_id")] [property: JsonConverter(typeof(DashboardFlexibleStringConverter))] string StudentId,
    [property: JsonPropertyName("student_number")] [property: JsonConverter(typeof(DashboardFlexibleStringConverter))] string StudentNumber = "",
    [property: JsonPropertyName("student_name")] string StudentName = "",
    [property: JsonPropertyName("program")] string? Program = null,
    [property: JsonPropertyName("current_term_balance")] double CurrentTermBalance = 0,
    [property: JsonPropertyName("prior_arrears_balance")] double PriorArrearsBalance = 0,
    [property: JsonPropertyName("total_balance")] double TotalBalance = 0,
    [property: JsonPropertyName("unpaid_terms_count")] int UnpaidTermsCount = 0,
    [property: JsonPropertyName("standing")] string? Standing = null);

// --- Academic & Registrar Census Report DTOs ---

public sealed record AcademicCensusReportEnvelope(
    [property: JsonPropertyName("data")] AcademicCensusReportDto? Data = null);

public sealed record AcademicCensusReportDto(
    [property: JsonPropertyName("period_label")] string? PeriodLabel = null,
    [property: JsonPropertyName("generated_at")] string? GeneratedAt = null,
    [property: JsonPropertyName("summary")] AcademicCensusSummaryDto? Summary = null,
    [property: JsonPropertyName("program_matrix")] List<ProgramCensusRowDto>? ProgramMatrix = null,
    [property: JsonPropertyName("faculty_load_rows")] List<FacultyComplianceRowDto>? FacultyLoadRows = null,
    [property: JsonPropertyName("data_quality")] DashboardDataQualityDto? DataQuality = null);

public sealed record AcademicCensusSummaryDto(
    [property: JsonPropertyName("total_enrolled")] int TotalEnrolled = 0,
    [property: JsonPropertyName("previous_semester_count")] int PreviousSemesterCount = 0,
    [property: JsonPropertyName("total_programs")] int TotalPrograms = 0,
    [property: JsonPropertyName("total_classes")] int TotalClasses = 0,
    [property: JsonPropertyName("published_classes")] int PublishedClasses = 0,
    [property: JsonPropertyName("unassigned_classes")] int UnassignedClasses = 0,
    [property: JsonPropertyName("waitlisted_count")] int WaitlistedCount = 0,
    [property: JsonPropertyName("data_quality_score")] double DataQualityScore = 0)
{
    [JsonIgnore]
    public double GradePublicationPercent => TotalClasses > 0
        ? Math.Clamp((double)PublishedClasses / TotalClasses * 100.0, 0.0, 100.0)
        : 0.0;
}

public sealed record ProgramCensusRowDto(
    [property: JsonPropertyName("program_code")] string ProgramCode,
    [property: JsonPropertyName("program_title")] string ProgramTitle,
    [property: JsonPropertyName("year_1")] int Year1 = 0,
    [property: JsonPropertyName("year_2")] int Year2 = 0,
    [property: JsonPropertyName("year_3")] int Year3 = 0,
    [property: JsonPropertyName("year_4")] int Year4 = 0,
    [property: JsonPropertyName("male")] int Male = 0,
    [property: JsonPropertyName("female")] int Female = 0,
    [property: JsonPropertyName("total")] int Total = 0);

public sealed record FacultyComplianceRowDto(
    [property: JsonPropertyName("faculty_name")] string FacultyName,
    [property: JsonPropertyName("department")] string? Department = null,
    [property: JsonPropertyName("classes_count")] int ClassesCount = 0,
    [property: JsonPropertyName("published_count")] int PublishedCount = 0,
    [property: JsonPropertyName("pending_count")] int PendingCount = 0,
    [property: JsonPropertyName("status")] string? Status = null);

// --- Executive Multi-Campus Consolidated Report DTOs ---

public sealed record ConsolidatedReportEnvelope(
    [property: JsonPropertyName("data")] ConsolidatedReportDto? Data = null);

public sealed record ConsolidatedReportDto(
    [property: JsonPropertyName("school_year")] [property: JsonConverter(typeof(DashboardFlexibleNullableStringConverter))] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int? Semester = null,
    [property: JsonPropertyName("period_label")] string? PeriodLabel = null,
    [property: JsonPropertyName("generated_at")] string? GeneratedAt = null,
    [property: JsonPropertyName("rows")] List<DashboardCampusRowDto>? Rows = null,
    [property: JsonPropertyName("totals")] ConsolidatedTotalsDto? Totals = null,
    [property: JsonPropertyName("available_schools")] List<ConsolidatedSchoolOptionDto>? AvailableSchools = null);

public sealed record ConsolidatedTotalsDto(
    [property: JsonPropertyName("schools")] int Schools = 0,
    [property: JsonPropertyName("enrollments")] int Enrollments = 0,
    [property: JsonPropertyName("students")] int Students = 0);

public sealed record ConsolidatedSchoolOptionDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("code")] string? Code = null)
{
    [JsonIgnore]
    public string DisplayLabel => string.IsNullOrWhiteSpace(Code) ? Name : $"{Name} ({Code})";
}

// --- Pure Institutional Reporting Helpers (Console-Testable, Zero WinUI Dependencies) ---

public static class ReportingStudioHelper
{
    private static readonly char[] CsvQuotingTriggers = [',', '"', '\r', '\n'];
    private static readonly char[] InvalidFileNameChars = BuildInvalidFileNameChars();
    private static readonly string[] WindowsReservedDeviceNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    ];

    /// <summary>
    /// RFC 4180 CSV cell encoding with Excel / LibreOffice formula-injection neutralization.
    /// Cells starting with '=', '+', '-', '@', '\t', or '\r' are prefixed with a single quote
    /// unless the raw cell is a pure signed numeric literal (e.g. "-2450.00").
    /// </summary>
    public static string SanitizeCsvCell(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var value = raw;
        if (IsFormulaInjectionPrefix(value[0]) && !IsPureNumeric(value))
        {
            value = "'" + value;
        }

        if (value.IndexOfAny(CsvQuotingTriggers) >= 0)
        {
            return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        return value;
    }

    /// <summary>
    /// Strips invalid path/filename characters, control characters, path traversal sequences,
    /// trailing dots/spaces, and Windows reserved device names.
    /// </summary>
    public static string SanitizeFileName(string? raw, string fallback = "report")
    {
        var sanitized = CleanSingleFileName(raw);
        if (!string.IsNullOrEmpty(sanitized))
        {
            return sanitized;
        }

        var safeFallback = CleanSingleFileName(fallback);
        return string.IsNullOrEmpty(safeFallback) ? "report" : safeFallback;
    }

    /// <summary>
    /// Maps a backend export job status string to a consistent display label and semantic badge tone.
    /// </summary>
    public static (string Label, string Tone) FormatJobStatusBadge(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return ("Unknown", "neutral");
        }

        return status.Trim().ToLowerInvariant() switch
        {
            "queued" or "pending" => ("Queued", "info"),
            "processing" or "running" or "in_progress" => ("Processing", "accent"),
            "completed" or "done" or "ready" or "succeeded" => ("Completed", "success"),
            "failed" or "error" => ("Failed", "danger"),
            "cancelled" or "canceled" => ("Cancelled", "warning"),
            var other => (CultureInfo.InvariantCulture.TextInfo.ToTitleCase(other.Replace('_', ' ')), "neutral"),
        };
    }

    private static bool IsFormulaInjectionPrefix(char c) =>
        c is '=' or '+' or '-' or '@' or '\t' or '\r';

    private static bool IsPureNumeric(string value)
    {
        if (value.Length == 0 || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]))
        {
            return false;
        }

        return decimal.TryParse(
            value,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out _);
    }

    private static string CleanSingleFileName(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(input.Length);
        var prevWasSpace = false;
        var prevWasDot = false;

        foreach (var ch in input)
        {
            if (ch < 32 || Array.IndexOf(InvalidFileNameChars, ch) >= 0)
            {
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!prevWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevWasSpace = true;
                }
                prevWasDot = false;
                continue;
            }

            if (ch == '.')
            {
                if (prevWasDot)
                {
                    continue;
                }
                prevWasDot = true;
                prevWasSpace = false;
                sb.Append('.');
                continue;
            }

            prevWasSpace = false;
            prevWasDot = false;
            sb.Append(ch);
        }

        var result = sb.ToString().Trim(' ', '.');
        if (result.Length == 0)
        {
            return string.Empty;
        }

        const int maxLength = 120;
        if (result.Length > maxLength)
        {
            var ext = Path.GetExtension(result);
            if (!string.IsNullOrEmpty(ext) && ext.Length < 16)
            {
                var stemMax = Math.Max(1, maxLength - ext.Length);
                result = result[..stemMax].TrimEnd(' ', '.') + ext;
            }
            else
            {
                result = result[..maxLength].TrimEnd(' ', '.');
            }
        }

        var baseName = Path.GetFileNameWithoutExtension(result);
        foreach (var reserved in WindowsReservedDeviceNames)
        {
            if (string.Equals(baseName, reserved, StringComparison.OrdinalIgnoreCase))
            {
                var ext = Path.GetExtension(result);
                result = $"{baseName}_file{ext}";
                break;
            }
        }

        return result;
    }

    private static char[] BuildInvalidFileNameChars()
    {
        var set = new HashSet<char>(Path.GetInvalidFileNameChars());
        foreach (var ch in Path.GetInvalidPathChars())
        {
            set.Add(ch);
        }

        set.Add('<');
        set.Add('>');
        set.Add(':');
        set.Add('"');
        set.Add('/');
        set.Add('\\');
        set.Add('|');
        set.Add('?');
        set.Add('*');
        return [.. set];
    }
}

// --- AOT Source-Generated JSON Context ---

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(ReportCatalogEnvelope))]
[JsonSerializable(typeof(ReportCatalogDto))]
[JsonSerializable(typeof(ReportContextDto))]
[JsonSerializable(typeof(ReportPackDto))]
[JsonSerializable(typeof(ReportDefinitionDto))]
[JsonSerializable(typeof(DashboardDataQualityDto))]
[JsonSerializable(typeof(DashboardQualityIssueDto))]
[JsonSerializable(typeof(ActiveJobsListEnvelope))]
[JsonSerializable(typeof(ActiveJobSingleEnvelope))]
[JsonSerializable(typeof(ActiveExportJobDto))]
[JsonSerializable(typeof(List<ActiveExportJobDto>))]
[JsonSerializable(typeof(ActiveExportJobActionsDto))]
[JsonSerializable(typeof(ActiveExportJobErrorDto))]
[JsonSerializable(typeof(QueueRegulatoryExportRequest))]
[JsonSerializable(typeof(QueueRegulatoryExportEnvelope))]
[JsonSerializable(typeof(FinancialAuditReportEnvelope))]
[JsonSerializable(typeof(FinancialAuditReportDto))]
[JsonSerializable(typeof(FinancialAuditSummaryDto))]
[JsonSerializable(typeof(ArAgingRowDto))]
[JsonSerializable(typeof(TransactionMethodBreakdownDto))]
[JsonSerializable(typeof(TransactionBreakdownItemDto))]
[JsonSerializable(typeof(TransactionCashierLeaderboardDto))]
[JsonSerializable(typeof(AcademicCensusReportEnvelope))]
[JsonSerializable(typeof(AcademicCensusReportDto))]
[JsonSerializable(typeof(AcademicCensusSummaryDto))]
[JsonSerializable(typeof(ProgramCensusRowDto))]
[JsonSerializable(typeof(FacultyComplianceRowDto))]
[JsonSerializable(typeof(ConsolidatedReportEnvelope))]
[JsonSerializable(typeof(ConsolidatedReportDto))]
[JsonSerializable(typeof(ConsolidatedTotalsDto))]
[JsonSerializable(typeof(ConsolidatedSchoolOptionDto))]
[JsonSerializable(typeof(DashboardCampusRowDto))]
public sealed partial class AdminReportingJsonContext : JsonSerializerContext;
