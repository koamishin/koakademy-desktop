using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;

namespace KoAkademyDesktop.Services.Api;

public sealed record CancelEnrollmentResult(bool IsSuccess, string Message, bool RequiresPaymentAcknowledgment = false);

public sealed class EnrollmentManagementService
{
    private readonly HttpClient _http;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _cacheStore;

    // Shared across Transient HttpClient lifetimes so endpoint discovery & TTL caches persist across page switches.
    private static readonly ConcurrentDictionary<string, bool> SupportsRichWorkspaceByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SupportsRichDetailByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SupportsOptionsByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (EnrollmentWorkspaceEnvelope Data, DateTimeOffset ExpiresAt)> WorkspaceCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (EnrollmentOptionsDto Data, DateTimeOffset ExpiresAt)> OptionsCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan OptionsTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan WorkspaceTtl = TimeSpan.FromSeconds(25);

    private static List<EnrollmentListItemDto>? _previewStore;
    private static EnrollmentPeriodDto _previewPeriod = new(
        Configured: true,
        SchoolYear: "2025 - 2026",
        Semester: 1,
        Phase: "regular",
        PhaseLabel: "Regular Window",
        Tone: "success",
        CanEnroll: true,
        IsLate: false,
        AddDropOpen: true,
        EnforceWindows: true,
        IsManuallyClosed: false,
        AutoApplyLateFee: true,
        LateFeeAmount: 500,
        LateFeeLabel: "Late Registration Fee",
        RegularStartsAt: "2025-08-01",
        RegularEndsAt: "2025-08-22",
        LateStartsAt: "2025-08-23",
        LateEndsAt: "2025-09-05",
        AddDropDeadlineAt: "2025-09-12",
        Notes: "Standard 1st Semester registration schedule.");

    public EnrollmentManagementService(HttpClient http, AppSessionContext session, LocalResilienceStore cacheStore)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(25);
        _session = session;
        _cacheStore = cacheStore;
    }

    private string CacheScopeId => _session.ActiveServer?.Id ?? "default";
    private string SchoolScopeSuffix => _session.Context?.CurrentSchoolId?.ToString() ?? "0";

    private bool IsOfflinePreview =>
        _session.IsDemoPreview
        || _session.ActiveServer is null
        || string.IsNullOrWhiteSpace(_session.AccessToken);

    private string BaseUrl => _session.ActiveServer!.BaseUrl.TrimEnd('/');
    private string ScopeKey => $"{BaseUrl}|{SchoolScopeSuffix}";

    public void InvalidateCaches(bool includeOptions = false)
    {
        if (IsOfflinePreview) return;
        var prefix = $"{ScopeKey}|";
        foreach (var k in WorkspaceCache.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) WorkspaceCache.TryRemove(k, out _);
        }
        if (includeOptions)
        {
            OptionsCache.TryRemove(ScopeKey, out _);
        }
    }

    public bool TryGetCachedWorkspace(
        out EnrollmentWorkspaceEnvelope? workspace,
        string? query = null,
        string? status = null,
        string? courseId = null,
        string? payment = null,
        int page = 1,
        int perPage = 40)
    {
        workspace = null;
        if (IsOfflinePreview) return false;
        var key = BuildWorkspaceCacheKey(query, status, courseId, payment, page, perPage);
        if (WorkspaceCache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
        {
            workspace = entry.Data;
            return true;
        }
        return false;
    }

    private string BuildWorkspaceCacheKey(string? query, string? status, string? courseId, string? payment, int page, int perPage) =>
        $"{ScopeKey}|ws|{(query ?? string.Empty).Trim().ToLowerInvariant()}|{status ?? "all"}|{courseId ?? "all"}|{payment ?? "all"}|{Math.Max(1, page)}|{Math.Clamp(perPage, 10, 100)}";

    private static void StoreWorkspaceCache(string key, EnrollmentWorkspaceEnvelope data)
    {
        if (WorkspaceCache.Count > 32) WorkspaceCache.Clear();
        WorkspaceCache[key] = (data, DateTimeOffset.UtcNow.Add(WorkspaceTtl));
    }

    // --- Workspace & Options ---

    public async Task<ApiResult<EnrollmentWorkspaceEnvelope>> GetWorkspaceAsync(
        string? query = null,
        string? status = null,
        string? courseId = null,
        string? payment = null,
        int page = 1,
        int perPage = 40,
        CancellationToken ct = default,
        bool bypassCache = false)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<EnrollmentWorkspaceEnvelope>.Success(BuildPreviewWorkspace(query, status, courseId, payment, page, perPage));
        }

        var safePage = Math.Max(1, page);
        var safePerPage = Math.Clamp(perPage, 10, 100);
        var cacheKey = BuildWorkspaceCacheKey(query, status, courseId, payment, safePage, safePerPage);
        if (!bypassCache && WorkspaceCache.TryGetValue(cacheKey, out var cachedWs) && cachedWs.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<EnrollmentWorkspaceEnvelope>.Success(cachedWs.Data);
        }

        var isDefaultPage = safePage == 1
            && string.IsNullOrWhiteSpace(query)
            && (string.IsNullOrWhiteSpace(status) || status == "all")
            && (string.IsNullOrWhiteSpace(courseId) || courseId == "all")
            && (string.IsNullOrWhiteSpace(payment) || payment == "all");

        var tryRich = !SupportsRichWorkspaceByHost.TryGetValue(BaseUrl, out var supportsRich) || supportsRich;
        ApiResult<EnrollmentWorkspaceEnvelope>? res = null;

        if (tryRich)
        {
            var parts = new List<string> { $"page={safePage}", $"per_page={safePerPage}" };
            if (!string.IsNullOrWhiteSpace(query)) parts.Add($"q={Uri.EscapeDataString(query.Trim())}");
            if (!string.IsNullOrWhiteSpace(status) && status != "all") parts.Add($"status={Uri.EscapeDataString(status)}");
            if (!string.IsNullOrWhiteSpace(courseId) && courseId != "all") parts.Add($"course_id={Uri.EscapeDataString(courseId)}");
            if (!string.IsNullOrWhiteSpace(payment) && payment != "all") parts.Add($"payment={Uri.EscapeDataString(payment)}");

            var url = $"{BaseUrl}/api/v1/admin/enrollments?{string.Join("&", parts)}";
            res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.EnrollmentWorkspaceEnvelope, null, null, ct);

            if (ct.IsCancellationRequested)
            {
                return ApiResult<EnrollmentWorkspaceEnvelope>.Failure("Cancelled.");
            }

            if (res.IsSuccess && res.Data is not null)
            {
                SupportsRichWorkspaceByHost[BaseUrl] = true;
                StoreWorkspaceCache(cacheKey, res.Data);
                if (isDefaultPage)
                {
                    _ = _cacheStore.SaveCacheAsync(CacheScopeId, $"enrollments_workspace_{SchoolScopeSuffix}", res.Data, EnrollmentManagementJsonContext.Default.EnrollmentWorkspaceEnvelope);
                }
                return res;
            }

            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                SupportsRichWorkspaceByHost[BaseUrl] = false;
            }
        }

        if (!tryRich || res?.StatusCode == HttpStatusCode.NotFound)
        {
            var legacyParts = new List<string> { $"page={safePage}", $"per_page={safePerPage}" };
            if (!string.IsNullOrWhiteSpace(query)) legacyParts.Add($"q={Uri.EscapeDataString(query.Trim())}");
            if (!string.IsNullOrWhiteSpace(status) && status != "all") legacyParts.Add($"status={Uri.EscapeDataString(status)}");
            var legacyUrl = $"{BaseUrl}/api/v1/admin/records/enrollments?{string.Join("&", legacyParts)}";
            var legacyRes = await SendAsync(HttpMethod.Get, legacyUrl, EnrollmentManagementJsonContext.Default.ListEnvelopeEnrollmentItemDto, null, null, ct);
            if (ct.IsCancellationRequested)
            {
                return ApiResult<EnrollmentWorkspaceEnvelope>.Failure("Cancelled.");
            }
            if (legacyRes.IsSuccess)
            {
                var mapped = (legacyRes.Data?.Data ?? []).Select(e => new EnrollmentListItemDto(
                    Id: e.Id ?? string.Empty, StudentRecordId: e.Id ?? string.Empty, StudentName: e.StudentName ?? "Student", StudentId: e.StudentId ?? "—", Email: string.Empty,
                    Program: e.Program ?? string.Empty, ProgramTitle: e.Program ?? string.Empty, CourseId: string.Empty, SchoolYear: e.SchoolYear ?? string.Empty,
                    Semester: e.Semester, YearLevel: e.YearLevel, Status: e.Status ?? "Pending", TerminalOutcome: string.Empty,
                    IsCancelled: false, IsTrashed: false, IsCompleted: (e.Status ?? string.Empty).Contains("enroll", StringComparison.OrdinalIgnoreCase),
                    OverallTuition: 0, TotalPaid: 0, Balance: 0, Downpayment: 0, SubjectsCount: 0, ActiveHoldsCount: 0,
                    NextStageStatus: string.Empty, NextStageLabel: string.Empty, Remarks: string.Empty, CreatedAt: e.CreatedAt ?? string.Empty)).ToList();

                var envelope = BuildEnvelopeFromItems(mapped, mapped, safePage, safePerPage);
                StoreWorkspaceCache(cacheKey, envelope);
                if (isDefaultPage)
                {
                    _ = _cacheStore.SaveCacheAsync(CacheScopeId, $"enrollments_workspace_{SchoolScopeSuffix}", envelope, EnrollmentManagementJsonContext.Default.EnrollmentWorkspaceEnvelope);
                }
                return ApiResult<EnrollmentWorkspaceEnvelope>.Success(envelope);
            }

            if (isDefaultPage && legacyRes.StatusCode is null)
            {
                var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(CacheScopeId, $"enrollments_workspace_{SchoolScopeSuffix}", EnrollmentManagementJsonContext.Default.EnrollmentWorkspaceEnvelope, ct);
                if (cached is not null)
                {
                    _session.ConnectionState = ConnectionState.Offline;
                    _session.StatusMessage = cachedAt.HasValue
                        ? $"Showing offline cache from {cachedAt.Value.LocalDateTime:h:mm tt} — server unreachable."
                        : "Showing offline cached enrollments — server unreachable.";
                    return ApiResult<EnrollmentWorkspaceEnvelope>.Success(cached);
                }
            }

            return ApiResult<EnrollmentWorkspaceEnvelope>.Failure(legacyRes.ErrorMessage ?? "Could not load enrollments.", status: legacyRes.StatusCode);
        }

        if (isDefaultPage && res?.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(CacheScopeId, $"enrollments_workspace_{SchoolScopeSuffix}", EnrollmentManagementJsonContext.Default.EnrollmentWorkspaceEnvelope, ct);
            if (cached is not null)
            {
                _session.ConnectionState = ConnectionState.Offline;
                _session.StatusMessage = cachedAt.HasValue
                    ? $"Showing offline cache from {cachedAt.Value.LocalDateTime:h:mm tt} — server unreachable."
                    : "Showing offline cached enrollments — server unreachable.";
                return ApiResult<EnrollmentWorkspaceEnvelope>.Success(cached);
            }
        }

        return res ?? ApiResult<EnrollmentWorkspaceEnvelope>.Failure("Could not load enrollments.");
    }

    public async Task<ApiResult<List<EnrollmentStudentOptionDto>>> SearchIntakeStudentsAsync(string query, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var opts = await GetOptionsAsync(ct);
            var q = (query ?? string.Empty).Trim();
            var list = opts.Data?.Students ?? [];
            if (!string.IsNullOrWhiteSpace(q))
            {
                list = list.Where(s =>
                    s.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || s.StudentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || s.CourseCode.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            return ApiResult<List<EnrollmentStudentOptionDto>>.Success(list);
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/intake/students?q={Uri.EscapeDataString(query.Trim())}&limit=50";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.IntakeStudentsEnvelope, null, null, ct);
        return res.IsSuccess
            ? ApiResult<List<EnrollmentStudentOptionDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<EnrollmentStudentOptionDto>>.Failure(res.ErrorMessage ?? "Student search failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> RegenerateAssessmentPdfAsync(string enrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Assessment PDF regeneration queued (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/documents/assessment/regenerate";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, null, null, ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data?.Message ?? "Assessment PDF regeneration queued.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not queue PDF regeneration.", status: res.StatusCode);
    }

    public async Task<ApiResult<EnrollmentOptionsDto>> GetOptionsAsync(CancellationToken ct = default, bool bypassCache = false)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<EnrollmentOptionsDto>.Success(new EnrollmentOptionsDto(
                SchoolYear: "2025 - 2026",
                Semester: 1,
                Courses:
                [
                    new("1", "BSCS", "BS Computer Science"),
                    new("2", "BSIT", "BS Information Technology"),
                    new("3", "BSA", "BS Accountancy"),
                    new("4", "BSBA", "BS Business Administration"),
                    new("5", "BSEE", "BS Electrical Engineering"),
                ],
                Students:
                [
                    new("101", "2024-0192", "Alicia Mercado", "1", "BSCS", 3),
                    new("102", "2024-0411", "Miguel Santos", "2", "BSIT", 1),
                    new("103", "2023-0884", "Clara Reyes", "3", "BSA", 2),
                    new("104", "2022-0519", "Daniel Mendoza", "1", "BSCS", 4),
                    new("105", "2025-0034", "Sofia Villanueva", "4", "BSBA", 1),
                    new("106", "2023-0612", "Gabriel Torres", "5", "BSEE", 3),
                    new("107", "2025-0188", "Lukas Navarro", "1", "BSCS", 1),
                ],
                PipelineSteps: DefaultPreviewSteps(),
                PaymentMethods:
                [
                    new("cash", "Cash"),
                    new("gcash", "GCash"),
                    new("bank_transfer", "Bank Transfer"),
                    new("maya", "Maya"),
                    new("check", "Check"),
                ],
                Discounts:
                [
                    new("1", "Dean's Lister", 25),
                    new("2", "Academic Scholar", 50),
                    new("3", "Sibling Discount", 10),
                ],
                HoldOffices:
                [
                    new("registrar", "Registrar"),
                    new("accounting", "Accounting / Finance"),
                    new("library", "Library"),
                    new("student_affairs", "Student Affairs"),
                ],
                EnrollmentPeriod: _previewPeriod));
        }

        if (!bypassCache && OptionsCache.TryGetValue(ScopeKey, out var cachedOpts) && cachedOpts.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<EnrollmentOptionsDto>.Success(cachedOpts.Data);
        }

        if (SupportsOptionsByHost.TryGetValue(BaseUrl, out var optsSupported) && !optsSupported)
        {
            var fallback = new EnrollmentOptionsDto(
                SchoolYear: _session.Context?.SchoolYearString ?? "2025 - 2026",
                Semester: _session.Context?.Semester ?? 1,
                Courses: [],
                Students: [],
                PipelineSteps: DefaultPreviewSteps(),
                PaymentMethods: [],
                Discounts: [],
                HoldOffices: [],
                EnrollmentPeriod: null);
            OptionsCache[ScopeKey] = (fallback, DateTimeOffset.UtcNow.Add(OptionsTtl));
            return ApiResult<EnrollmentOptionsDto>.Success(fallback);
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/options";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.EnrollmentOptionsEnvelope, null, null, ct);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsOptionsByHost[BaseUrl] = true;
            OptionsCache[ScopeKey] = (res.Data.Data, DateTimeOffset.UtcNow.Add(OptionsTtl));
            _ = _cacheStore.SaveCacheAsync(CacheScopeId, $"enrollments_options_{SchoolScopeSuffix}", res.Data.Data, EnrollmentManagementJsonContext.Default.EnrollmentOptionsDto);
            return ApiResult<EnrollmentOptionsDto>.Success(res.Data.Data);
        }

        if (res.StatusCode == HttpStatusCode.NotFound)
        {
            SupportsOptionsByHost[BaseUrl] = false;
            var fallback = new EnrollmentOptionsDto(
                SchoolYear: _session.Context?.SchoolYearString ?? "2025 - 2026",
                Semester: _session.Context?.Semester ?? 1,
                Courses: [],
                Students: [],
                PipelineSteps: DefaultPreviewSteps(),
                PaymentMethods: [],
                Discounts: [],
                HoldOffices: [],
                EnrollmentPeriod: null);
            OptionsCache[ScopeKey] = (fallback, DateTimeOffset.UtcNow.Add(OptionsTtl));
            return ApiResult<EnrollmentOptionsDto>.Success(fallback);
        }

        if (res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(CacheScopeId, $"enrollments_options_{SchoolScopeSuffix}", EnrollmentManagementJsonContext.Default.EnrollmentOptionsDto, ct);
            if (cached is not null)
            {
                _session.ConnectionState = ConnectionState.Offline;
                _session.StatusMessage = cachedAt.HasValue
                    ? $"Showing offline cache from {cachedAt.Value.LocalDateTime:h:mm tt} — server unreachable."
                    : "Showing offline cached enrollment catalog — server unreachable.";
                return ApiResult<EnrollmentOptionsDto>.Success(cached);
            }
        }

        return ApiResult<EnrollmentOptionsDto>.Failure(res.ErrorMessage ?? "Unable to load enrollment options.", status: res.StatusCode);
    }

    public async Task<ApiResult<EnrollmentDetailDto>> GetDetailAsync(string enrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var match = store.FirstOrDefault(e => e.Id == enrollmentId) ?? store[0];
            return ApiResult<EnrollmentDetailDto>.Success(BuildPreviewDetail(match));
        }

        var tryRich = !SupportsRichDetailByHost.TryGetValue(BaseUrl, out var supportsRich) || supportsRich;
        if (!tryRich)
        {
            var cachedFallback = await TryBuildLegacyEnrollmentDetailAsync(enrollmentId, ct);
            if (cachedFallback is not null)
            {
                return ApiResult<EnrollmentDetailDto>.Success(cachedFallback);
            }
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, null, null, ct);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsRichDetailByHost[BaseUrl] = true;
            return ApiResult<EnrollmentDetailDto>.Success(res.Data.Data);
        }

        if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            SupportsRichDetailByHost[BaseUrl] = false;
            var fallback = await TryBuildLegacyEnrollmentDetailAsync(enrollmentId, ct);
            if (fallback is not null)
            {
                return ApiResult<EnrollmentDetailDto>.Success(fallback);
            }
        }

        return ApiResult<EnrollmentDetailDto>.Failure(res.ErrorMessage ?? "Unable to load enrollment dossier.", status: res.StatusCode);
    }

    private async Task<EnrollmentDetailDto?> TryBuildLegacyEnrollmentDetailAsync(string enrollmentId, CancellationToken ct)
    {
        EnrollmentListItemDto? match = null;
        foreach (var entry in WorkspaceCache.Values)
        {
            match = entry.Data.Data?.FirstOrDefault(e => string.Equals(e.Id, enrollmentId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                break;
            }
        }

        if (match is null)
        {
            var ws = await GetWorkspaceAsync(perPage: 100, ct: ct);
            match = ws.Data?.Data?.FirstOrDefault(e => string.Equals(e.Id, enrollmentId, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null)
        {
            return null;
        }

        var steps = DefaultPreviewSteps();
        var statusLower = (match.Status ?? string.Empty).ToLowerInvariant();
        var idx = statusLower.Contains("enroll") ? 2 : (statusLower.Contains("verif") ? 1 : 0);

        return new EnrollmentDetailDto(
            Id: match.Id,
            StudentRecordId: match.StudentRecordId,
            StudentName: match.StudentName,
            StudentId: match.StudentId,
            Email: match.Email,
            Phone: string.Empty,
            Program: match.Program,
            ProgramTitle: match.ProgramTitle,
            CourseId: match.CourseId,
            SchoolYear: match.SchoolYear,
            Semester: match.Semester,
            YearLevel: match.YearLevel,
            Status: match.Status ?? "Pending",
            TerminalOutcome: match.TerminalOutcome,
            IsCancelled: match.IsCancelled,
            IsTrashed: match.IsTrashed,
            IsCompleted: match.IsCompleted,
            StageIndex: idx,
            StageTotal: steps.Count,
            NextStageStatus: match.NextStageStatus,
            NextStageLabel: match.NextStageLabel,
            PipelineSteps: steps,
            OverallTuition: match.OverallTuition,
            TotalPaid: match.TotalPaid,
            Balance: match.Balance,
            Downpayment: match.Downpayment,
            Discount: 0,
            Remarks: string.IsNullOrWhiteSpace(match.Remarks)
                ? "Loaded from /api/v1/admin/records/enrollments summary record."
                : match.Remarks,
            CreatedAt: match.CreatedAt,
            Subjects: [],
            ActiveHolds: [],
            WorkflowRuntime: match.WorkflowRuntime,
            AllowsNoReceiptTransition: false,
            CanUndoAcademic: false,
            CanUndoCashier: false,
            MissingClassesCount: 0,
            AllowedTransitions: [],
            AdditionalFees: [],
            Requirements: [],
            Transactions: [],
            Timeline:
            [
                new("sync-1", "sync", "Enrollment Record Synced", $"{match.StudentName} ({match.StudentId}) · {match.Program} · {match.Status}", match.CreatedAt, "info"),
            ]);
    }

    // --- Authentic Intake Procedure ---

    public async Task<ApiResult<IntakeStudentContextDto>> GetIntakeStudentContextAsync(string studentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var optsStudents = new List<EnrollmentStudentOptionDto>
            {
                new("101", "2024-0192", "Alicia Mercado", "1", "BSCS", 3),
                new("102", "2024-0411", "Miguel Santos", "2", "BSIT", 1),
                new("103", "2023-0884", "Clara Reyes", "3", "BSA", 2),
                new("104", "2022-0519", "Daniel Mendoza", "1", "BSCS", 4),
                new("105", "2025-0034", "Sofia Villanueva", "4", "BSBA", 1),
                new("106", "2023-0612", "Gabriel Torres", "5", "BSEE", 3),
                new("107", "2025-0188", "Lukas Navarro", "1", "BSCS", 1),
            };
            var match = optsStudents.FirstOrDefault(s => s.Id == studentId) ?? optsStudents[^1];
            var email = $"{match.FullName.ToLowerInvariant().Replace(' ', '.')}@school.edu";
            return ApiResult<IntakeStudentContextDto>.Success(new IntakeStudentContextDto(
                Id: match.Id,
                StudentId: match.StudentId,
                FullName: match.FullName,
                Email: email,
                CourseId: match.CourseId,
                CourseCode: match.CourseCode,
                CourseName: match.CourseCode switch
                {
                    "BSIT" => "BS Information Technology",
                    "BSA" => "BS Accountancy",
                    "BSBA" => "BS Business Administration",
                    "BSEE" => "BS Electrical Engineering",
                    _ => "BS Computer Science",
                },
                AcademicYear: match.AcademicYear,
                MiscellaneousFee: 3500,
                DefaultDownpayment: 5000,
                RecommendedUnitCap: 24,
                ExistingEnrollment: null,
                ChecklistSummary: new IntakeChecklistSummaryDto(24, 0, 6),
                BlockingHoldsCount: 0,
                EnrollmentPeriod: _previewPeriod,
                Discounts: [new("1", "Dean's Lister", 25), new("2", "Academic Scholar", 50)]));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/intake/student-context/{Uri.EscapeDataString(studentId)}";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.IntakeStudentContextEnvelope, null, null, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<IntakeStudentContextDto>.Success(res.Data.Data)
            : ApiResult<IntakeStudentContextDto>.Failure(res.ErrorMessage ?? "Unable to load student intake context.", status: res.StatusCode);
    }

    public async Task<ApiResult<List<IntakeSubjectDto>>> GetIntakeSubjectsAsync(string courseId, string? studentId = null, int? academicYear = null, int? semester = null, string? search = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<List<IntakeSubjectDto>>.Success(
            [
                new("11", "CS 101", "Introduction to Computing", 1, 1, 3, 0, 3, true, false, false, true, "", true),
                new("12", "CS 102", "Computer Programming 1", 1, 1, 2, 1, 3, true, false, false, true, "", true),
                new("13", "MATH 101", "Discrete Structures", 1, 1, 3, 0, 3, true, false, false, true, "", true),
                new("14", "GE 101", "Understanding the Self", 1, 1, 3, 0, 3, true, false, false, true, "", true),
                new("15", "NSTP 1", "National Service Training Program 1", 1, 1, 3, 0, 3, true, false, false, true, "", true),
            ]);
        }

        var parts = new List<string> { $"course_id={Uri.EscapeDataString(courseId)}" };
        if (!string.IsNullOrWhiteSpace(studentId)) parts.Add($"student_id={Uri.EscapeDataString(studentId)}");
        if (academicYear.HasValue) parts.Add($"academic_year={academicYear.Value}");
        if (semester.HasValue) parts.Add($"semester={semester.Value}");
        if (!string.IsNullOrWhiteSpace(search)) parts.Add($"search={Uri.EscapeDataString(search.Trim())}");

        var url = $"{BaseUrl}/api/v1/admin/enrollments/intake/subjects?{string.Join("&", parts)}";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.IntakeSubjectsEnvelope, null, null, ct);
        return res.IsSuccess
            ? ApiResult<List<IntakeSubjectDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<IntakeSubjectDto>>.Failure(res.ErrorMessage ?? "Unable to load curriculum subjects.", status: res.StatusCode);
    }

    public async Task<ApiResult<List<IntakeSectionDto>>> GetIntakeSubjectSectionsAsync(string subjectId, string courseId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var previewSections = subjectId switch
            {
                "11" => new List<IntakeSectionDto>
                {
                    new("101", "BSCS-1A", "Prof. Rafael Navarro", 28, 40, false, "Mon/Wed 8:30 AM–10:00 AM (Lab 204)", "BSCS-1A · 28/40 · MW 8:30–10:00 AM", "face_to_face",
                    [
                        new("Monday", "08:30", "10:00", "8:30 AM - 10:00 AM", "Lab 204", "face_to_face", "F2F", false, true),
                        new("Wednesday", "08:30", "10:00", "8:30 AM - 10:00 AM", "Lab 204", "face_to_face", "F2F", false, true),
                    ]),
                    new("102", "BSCS-1B", "Prof. Liza Soriano", 34, 40, false, "Tue/Thu 1:00 PM–2:30 PM (Lab 202)", "BSCS-1B · 34/40 · TTh 1:00–2:30 PM", "face_to_face",
                    [
                        new("Tuesday", "13:00", "14:30", "1:00 PM - 2:30 PM", "Lab 202", "face_to_face", "F2F", false, true),
                        new("Thursday", "13:00", "14:30", "1:00 PM - 2:30 PM", "Lab 202", "face_to_face", "F2F", false, true),
                    ]),
                },
                "12" => new List<IntakeSectionDto>
                {
                    new("103", "BSCS-1A", "Prof. Andrea Bautista", 31, 40, false, "Tue/Thu 9:00 AM–10:30 AM (Lab 102)", "BSCS-1A · 31/40 · TTh 9:00–10:30 AM", "face_to_face",
                    [
                        new("Tuesday", "09:00", "10:30", "9:00 AM - 10:30 AM", "Lab 102", "face_to_face", "F2F", false, true),
                        new("Thursday", "09:00", "10:30", "9:00 AM - 10:30 AM", "Lab 102", "face_to_face", "F2F", false, true),
                    ]),
                    new("104", "BSCS-1B", "Prof. Carlos Vega", 37, 40, false, "Mon/Wed 9:00 AM–10:30 AM (Lab 105)", "BSCS-1B · 37/40 · MW 9:00–10:30 AM", "face_to_face",
                    [
                        new("Monday", "09:00", "10:30", "9:00 AM - 10:30 AM", "Lab 105", "face_to_face", "F2F", false, true),
                        new("Wednesday", "09:00", "10:30", "9:00 AM - 10:30 AM", "Lab 105", "face_to_face", "F2F", false, true),
                    ]),
                },
                "13" => new List<IntakeSectionDto>
                {
                    new("105", "BSCS-1A", "Dr. Marco Aquino", 24, 35, false, "Mon/Wed 10:30 AM–12:00 PM (Room 305)", "BSCS-1A · 24/35 · MW 10:30–12:00 PM", "face_to_face",
                    [
                        new("Monday", "10:30", "12:00", "10:30 AM - 12:00 PM", "Room 305", "face_to_face", "F2F", false, true),
                        new("Wednesday", "10:30", "12:00", "10:30 AM - 12:00 PM", "Room 305", "face_to_face", "F2F", false, true),
                    ]),
                    new("106", "BSCS-1B", "Dr. Marco Aquino", 29, 35, false, "Fri 9:00 AM–12:00 PM (Room 301)", "BSCS-1B · 29/35 · Fri 9:00–12:00 PM", "face_to_face",
                    [
                        new("Friday", "09:00", "12:00", "9:00 AM - 12:00 PM", "Room 301", "face_to_face", "F2F", false, true),
                    ]),
                },
                "14" => new List<IntakeSectionDto>
                {
                    new("107", "BSCS-1A", "Prof. Elena Cruz", 26, 45, false, "Tue/Thu 1:30 PM–3:00 PM · Online Sync", "BSCS-1A · 26/45 · TTh 1:30–3:00 PM (Online)", "online_sync",
                    [
                        new("Tuesday", "13:30", "15:00", "1:30 PM - 3:00 PM", null, "online_sync", "Online Sync", true, true),
                        new("Thursday", "13:30", "15:00", "1:30 PM - 3:00 PM", null, "online_sync", "Online Sync", true, true),
                    ]),
                    new("108", "BSCS-1B", "Prof. Elena Cruz", 19, 45, false, "Fri 1:00 PM–4:00 PM · Online Async", "BSCS-1B · 19/45 · Fri 1:00–4:00 PM (Async)", "online_async",
                    [
                        new("Friday", "13:00", "16:00", "1:00 PM - 4:00 PM", null, "online_async", "Online Async", true, false),
                    ]),
                },
                _ => new List<IntakeSectionDto>
                {
                    new("109", "NSTP-1A", "Prof. Ramon Santos", 32, 50, false, "Sat 8:00 AM–11:00 AM (Gymnasium)", "NSTP-1A · 32/50 · Sat 8:00–11:00 AM", "face_to_face",
                    [
                        new("Saturday", "08:00", "11:00", "8:00 AM - 11:00 AM", "Gymnasium", "face_to_face", "F2F", false, true),
                    ]),
                },
            };

            return ApiResult<List<IntakeSectionDto>>.Success(previewSections);
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/intake/subject-sections?subject_id={Uri.EscapeDataString(subjectId)}&course_id={Uri.EscapeDataString(courseId)}";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.IntakeSectionsEnvelope, null, null, ct);
        return res.IsSuccess
            ? ApiResult<List<IntakeSectionDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<IntakeSectionDto>>.Failure(res.ErrorMessage ?? "Unable to load sections.", status: res.StatusCode);
    }

    public async Task<ApiResult<IntakeFeeCalculationDto>> CalculateIntakeFeesAsync(IntakeCalculateFeesRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var lecUnits = request.Subjects.Count * 3.0;
            var lecFee = lecUnits * 550;
            var labFee = request.Subjects.Count > 1 ? 1500 : 0;
            var misc = request.MiscellaneousFee ?? 3500;
            var discPct = request.DiscountId == 1 ? 25 : (request.DiscountId == 2 ? 50 : 0);
            var discAmt = Math.Round(lecFee * (discPct / 100.0), 2);
            var total = Math.Max(0, lecFee - discAmt + labFee + misc);
            return ApiResult<IntakeFeeCalculationDto>.Success(new IntakeFeeCalculationDto(
                lecUnits, request.Subjects.Count > 1 ? 1 : 0, lecFee, labFee, misc, 0, 0, discPct, discAmt, total, Math.Min(total, 5000)));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/intake/calculate-fees";
        var res = await SendAsync(
            HttpMethod.Post, url,
            EnrollmentManagementJsonContext.Default.IntakeFeeCalculationEnvelope,
            request,
            EnrollmentManagementJsonContext.Default.IntakeCalculateFeesRequest,
            ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<IntakeFeeCalculationDto>.Success(res.Data.Data)
            : ApiResult<IntakeFeeCalculationDto>.Failure(res.ErrorMessage ?? "Could not calculate fees.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> CreateEnrollmentAsync(CreateEnrollmentRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var nextId = (store.Count + 201).ToString();
            var total = Math.Max(request.OverallTuition ?? ((request.Subjects?.Count ?? 4) * 1650 + 3500), request.Downpayment ?? 0);
            store.Insert(0, new EnrollmentListItemDto(
                Id: nextId, StudentRecordId: request.StudentId.ToString(), StudentName: "Lukas Navarro",
                StudentId: $"2025-0{nextId}", Email: "lukas.navarro@school.edu",
                Program: request.CourseId switch { 2 => "BSIT", 3 => "BSA", 4 => "BSBA", 5 => "BSEE", _ => "BSCS" },
                ProgramTitle: "BS Computer Science", CourseId: (request.CourseId ?? 1).ToString(),
                SchoolYear: request.SchoolYear ?? "2025 - 2026", Semester: request.Semester ?? 1, YearLevel: request.AcademicYear,
                Status: string.IsNullOrWhiteSpace(request.Status) ? "Pending" : request.Status, TerminalOutcome: string.Empty,
                IsCancelled: false, IsTrashed: false, IsCompleted: false,
                OverallTuition: total, TotalPaid: 0, Balance: total, Downpayment: request.Downpayment ?? 5000,
                SubjectsCount: request.Subjects?.Count ?? 5, ActiveHoldsCount: 0,
                NextStageStatus: "Verified", NextStageLabel: "Verify Dept",
                Remarks: request.Remarks ?? "Created via intake wizard (preview)", CreatedAt: "Just now"));
            return ApiResult<string>.Success("Enrollment created via KoAkademy intake procedure (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments";
        var res = await SendAsync(
            HttpMethod.Post, url,
            EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope,
            request,
            EnrollmentManagementJsonContext.Default.CreateEnrollmentRequest,
            ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data?.Message ?? "Enrollment created.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not create enrollment.", status: res.StatusCode);
    }

    // --- Workflow Transitions, Cashier, Undo, Cancel, Reopen, Resend ---

    public async Task<ApiResult<string>> ExecuteTransitionAsync(string enrollmentId, string? transitionKey = null, string? reason = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0)
            {
                var cur = store[idx];
                var next = cur.Status.Equals("Pending", StringComparison.OrdinalIgnoreCase) ? "Verified" : "Enrolled";
                var done = next == "Enrolled";
                store[idx] = cur with
                {
                    Status = next,
                    IsCompleted = done,
                    NextStageStatus = done ? string.Empty : "Enrolled",
                    NextStageLabel = done ? string.Empty : "Cashier Verify",
                    Remarks = string.IsNullOrWhiteSpace(reason) ? cur.Remarks : reason,
                };
            }
            return ApiResult<string>.Success("Workflow transition completed (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/transition";
        var res = await SendAsync(
            HttpMethod.Post, url,
            EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope,
            new TransitionEnrollmentRequest(transitionKey, reason),
            EnrollmentManagementJsonContext.Default.TransitionEnrollmentRequest,
            ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data?.Message ?? "Enrollment transitioned.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Transition failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> VerifyPaymentAsync(string enrollmentId, VerifyEnrollmentPaymentRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0)
            {
                var cur = store[idx];
                var paidNow = request.WithoutReceipt
                    ? 0
                    : request.Settlements.RegistrationFee + request.Settlements.TuitionFee + request.Settlements.MiscelanousFee + request.Settlements.Others;
                var newPaid = Math.Min(cur.OverallTuition, cur.TotalPaid + paidNow);
                var newBal = Math.Max(0, cur.OverallTuition - newPaid);
                store[idx] = cur with
                {
                    TotalPaid = newPaid,
                    Balance = newBal,
                    Status = "Enrolled",
                    IsCompleted = true,
                    NextStageStatus = string.Empty,
                    NextStageLabel = string.Empty,
                };
            }
            return ApiResult<string>.Success(request.WithoutReceipt
                ? "Verified without receipt and marked Enrolled (preview)."
                : "Cashier verification recorded and marked Enrolled (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/verify-payment";
        var res = await SendAsync(
            HttpMethod.Post, url,
            EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope,
            request,
            EnrollmentManagementJsonContext.Default.VerifyEnrollmentPaymentRequest,
            ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data?.Message ?? "Cashier verification completed.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Cashier verification failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> UndoAcademicAsync(string enrollmentId, string reason, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0) store[idx] = store[idx] with { Status = "Pending", IsCompleted = false, NextStageStatus = "Verified", NextStageLabel = "Verify Dept" };
            return ApiResult<string>.Success("Academic verification undone (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/undo-academic";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, new EnrollmentReasonRequest(reason), EnrollmentManagementJsonContext.Default.EnrollmentReasonRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Academic verification undone.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not undo academic verification.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> UndoCashierAsync(string enrollmentId, string reason, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0) store[idx] = store[idx] with { Status = "Verified", IsCompleted = false, NextStageStatus = "Enrolled", NextStageLabel = "Cashier Verify" };
            return ApiResult<string>.Success("Cashier verification undone (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/undo-cashier";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, new EnrollmentReasonRequest(reason), EnrollmentManagementJsonContext.Default.EnrollmentReasonRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Cashier verification undone.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not undo cashier verification.", status: res.StatusCode);
    }

    public async Task<CancelEnrollmentResult> CancelEnrollmentAsync(string enrollmentId, string reason, bool acknowledgeOutstandingPayments = false, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0)
            {
                if (store[idx].TotalPaid > 0 && !acknowledgeOutstandingPayments)
                {
                    return new CancelEnrollmentResult(false, $"This enrollment holds ₱{store[idx].TotalPaid:N2} in recorded payments. Confirm to proceed while leaving receipts intact.", RequiresPaymentAcknowledgment: true);
                }

                store[idx] = store[idx] with { TerminalOutcome = "cancelled", IsCancelled = true, NextStageStatus = string.Empty, NextStageLabel = string.Empty, Remarks = $"Cancelled: {reason}" };
            }
            return new CancelEnrollmentResult(true, "Enrollment cancelled (preview).");
        }

        try
        {
            using var req = BuildHttpRequest(HttpMethod.Post, $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/cancel");
            req.Content = new StringContent(
                JsonSerializer.Serialize(new CancelEnrollmentRequest(reason, acknowledgeOutstandingPayments), EnrollmentManagementJsonContext.Default.CancelEnrollmentRequest),
                Encoding.UTF8,
                "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
            {
                var ok = JsonSerializer.Deserialize(raw, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope);
                return new CancelEnrollmentResult(true, ok?.Message ?? "Enrollment cancelled.");
            }

            var err = JsonSerializer.Deserialize(raw, EnrollmentManagementJsonContext.Default.EnrollmentCancelErrorResponse);
            return new CancelEnrollmentResult(false, err?.Message ?? $"Cancel failed ({(int)resp.StatusCode}).", err?.RequiresPaymentAcknowledgment == true);
        }
        catch (Exception ex)
        {
            return new CancelEnrollmentResult(false, ex.Message);
        }
    }

    public async Task<ApiResult<string>> ReopenEnrollmentAsync(string enrollmentId, string reason, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0) store[idx] = store[idx] with { TerminalOutcome = string.Empty, IsCancelled = false };
            return ApiResult<string>.Success("Enrollment reopened (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/undo-cancellation";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, new EnrollmentReasonRequest(reason), EnrollmentManagementJsonContext.Default.EnrollmentReasonRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Enrollment reopened.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not reopen enrollment.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> ResendAssessmentAsync(string enrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success("Assessment notification email queued (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/resend-assessment";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, null, null, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Assessment email queued.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not send assessment email.", status: res.StatusCode);
    }

    // --- Requirements & Holds ---

    public async Task<ApiResult<string>> ReviewRequirementAsync(string enrollmentId, string requirementId, string action, string? reason = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success($"Requirement marked as '{action}' (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/requirements/{Uri.EscapeDataString(requirementId)}/review";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, new ReviewRequirementRequest(action, reason), EnrollmentManagementJsonContext.Default.ReviewRequirementRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Requirement updated.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not update requirement.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> PlaceHoldAsync(string enrollmentId, EnrollmentPlaceHoldRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success("Hold placed on student record (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/holds";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, request, EnrollmentManagementJsonContext.Default.EnrollmentPlaceHoldRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Hold placed.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not place hold.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> ReleaseHoldAsync(string enrollmentId, string holdId, string notes, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success("Hold released (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/holds/{Uri.EscapeDataString(holdId)}/release";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, new EnrollmentHoldNotesRequest(notes), EnrollmentManagementJsonContext.Default.EnrollmentHoldNotesRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Hold released.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not release hold.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> OverrideHoldAsync(string enrollmentId, string holdId, string reason, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success("Hold overridden with audit reason (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/holds/{Uri.EscapeDataString(holdId)}/override";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope, new EnrollmentReasonRequest(reason), EnrollmentManagementJsonContext.Default.EnrollmentReasonRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Hold overridden.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not override hold.", status: res.StatusCode);
    }

    // --- Archive, Restore & Bulk ---

    public async Task<ApiResult<string>> ArchiveEnrollmentAsync(string enrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0) store[idx] = store[idx] with { IsTrashed = true };
            return ApiResult<string>.Success("Enrollment moved to trash (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}";
        var res = await SendAsync(HttpMethod.Delete, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, null, null, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Enrollment moved to trash.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not archive enrollment.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> RestoreEnrollmentAsync(string enrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var store = EnsurePreviewStore();
            var idx = store.FindIndex(e => e.Id == enrollmentId);
            if (idx >= 0) store[idx] = store[idx] with { IsTrashed = false };
            return ApiResult<string>.Success("Enrollment restored (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/restore";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, null, null, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Enrollment restored.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not restore enrollment.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> RunBulkActionAsync(List<int> ids, string action, string? reason = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idSet = ids.Select(i => i.ToString()).ToHashSet();
            var store = EnsurePreviewStore();
            for (var i = 0; i < store.Count; i++)
            {
                if (!idSet.Contains(store[i].Id)) continue;
                var cur = store[i];
                if (action == "advance" && !cur.IsCompleted && !cur.IsCancelled)
                {
                    var next = cur.Status == "Pending" ? "Verified" : "Enrolled";
                    store[i] = cur with { Status = next, IsCompleted = next == "Enrolled" };
                }
                else if (action == "delete") store[i] = cur with { IsTrashed = true };
                else if (action == "restore") store[i] = cur with { IsTrashed = false };
            }
            return ApiResult<string>.Success($"Applied '{action}' to {ids.Count} enrollment(s) (preview).");
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/bulk-action";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, new BulkEnrollmentActionRequest(action, ids, reason), EnrollmentManagementJsonContext.Default.BulkEnrollmentActionRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Bulk action applied.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Bulk action failed.", status: res.StatusCode);
    }

    // --- Post-Enrollment Operations (Load Change, Transfers, Waitlists, Batch, Period) ---

    public async Task<ApiResult<LoadChangesIndexDto>> GetLoadChangesAsync(string enrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<LoadChangesIndexDto>.Success(new LoadChangesIndexDto(
                "1",
                [new("1", "CS 301", "Software Engineering", 3, "BSCS-3A"), new("2", "CS 305", "Database Systems", 3, "BSCS-3A")],
                [new("20", "CS 320", "Mobile App Development", 3), new("21", "CS 322", "Cloud Computing", 3)],
                [],
                true,
                0));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/load-changes";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.LoadChangesIndexEnvelope, null, null, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<LoadChangesIndexDto>.Success(res.Data.Data)
            : ApiResult<LoadChangesIndexDto>.Failure(res.ErrorMessage ?? "Could not load change-of-load options.", status: res.StatusCode);
    }

    public async Task<ApiResult<LoadChangePreviewDto>> PreviewLoadChangeAsync(string enrollmentId, LoadChangeSubmitRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var delta = request.ChangeType == "drop" ? -3 : (request.ChangeType == "add" ? 3 : 0);
            return ApiResult<LoadChangePreviewDto>.Success(new LoadChangePreviewDto(delta, delta * 550, 34500, 34500 + delta * 550, []));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/load-changes/preview";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.LoadChangePreviewEnvelope, request, EnrollmentManagementJsonContext.Default.LoadChangeSubmitRequest, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<LoadChangePreviewDto>.Success(res.Data.Data)
            : ApiResult<LoadChangePreviewDto>.Failure(res.ErrorMessage ?? "Preview failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> SubmitLoadChangeAsync(string enrollmentId, LoadChangeSubmitRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Change-of-Load applied and tuition recalculated (preview).");

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/load-changes";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, request, EnrollmentManagementJsonContext.Default.LoadChangeSubmitRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Change-of-Load submitted.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Change-of-Load failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> ApproveLoadChangeAsync(string enrollmentId, int loadChangeId, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Change-of-Load approved (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/load-changes/{loadChangeId}/approve";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, null, null, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Approved.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Approval failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> RejectLoadChangeAsync(string enrollmentId, int loadChangeId, string reason, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Change-of-Load rejected (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/load-changes/{loadChangeId}/reject";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, new LoadChangeRejectRequest(reason), EnrollmentManagementJsonContext.Default.LoadChangeRejectRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Rejected.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Rejection failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<TransferOptionsDto>> GetTransferOptionsAsync(string enrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<TransferOptionsDto>.Success(new TransferOptionsDto(
                "BSCS-3A",
                new TransferCourseOptionDto(1, "BSCS", "BS Computer Science"),
                ["BSCS-3A", "BSCS-3B", "BSCS-3C"],
                [new(1, "BSCS", "BS Computer Science"), new(2, "BSIT", "BS Information Technology"), new(3, "BSA", "BS Accountancy")]));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/transfers";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.TransferOptionsEnvelope, null, null, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<TransferOptionsDto>.Success(res.Data.Data)
            : ApiResult<TransferOptionsDto>.Failure(res.ErrorMessage ?? "Could not load transfer options.", status: res.StatusCode);
    }

    public async Task<ApiResult<TransferPreviewDto>> PreviewTransferAsync(string enrollmentId, TransferPreviewRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<TransferPreviewDto>.Success(new TransferPreviewDto(
                TransferType: request.TransferType,
                MovableCount: 3,
                FullCount: 0,
                UnmatchedCount: 0,
                CreditedSubjects: [new("CS 301", "Software Engineering", 3), new("CS 305", "Database Systems", 3)],
                AddedSubjects: [new("IT 310", "Systems Administration", 3)],
                DroppedSubjects: [new("CS 310", "Operating Systems", 3)],
                FeeDelta: 0,
                NewTuitionTotal: 34500));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/transfers/preview";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.TransferPreviewEnvelope, request, EnrollmentManagementJsonContext.Default.TransferPreviewRequest, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<TransferPreviewDto>.Success(res.Data.Data)
            : ApiResult<TransferPreviewDto>.Failure(res.ErrorMessage ?? "Transfer preview failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> ExecuteSectionTransferAsync(string enrollmentId, SectionTransferRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success($"Transferred student to Section {request.TargetSection} (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/transfers/section";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, request, EnrollmentManagementJsonContext.Default.SectionTransferRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Section transfer completed.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Section transfer failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> ExecuteProgramShiftAsync(string enrollmentId, ProgramShiftRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Program shift completed and curriculum reconciled (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId)}/transfers/program";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, request, EnrollmentManagementJsonContext.Default.ProgramShiftRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Program shift completed.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Program shift failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<WaitlistSnapshotDto>> GetWaitlistSnapshotAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<WaitlistSnapshotDto>.Success(new WaitlistSnapshotDto(
                new WaitlistStatsDto(3, 2, 1, 2, 5),
                [
                    new(901, "Alicia Mercado", "2024-0192", "BSCS", "CS 310", "Operating Systems",
                        OpenClasses: [new(301, "BSCS-3A", 28, 40), new(303, "BSCS-3B", 34, 40)],
                        FullClasses: []),
                    new(902, "Clara Reyes", "2023-0884", "BSA", "ACC 204", "Cost Accounting",
                        OpenClasses: [new(302, "BSA-2A", 31, 40)],
                        FullClasses: []),
                    new(903, "Sofia Villanueva", "2025-0034", "BSBA", "MGT 102", "Organizational Management",
                        OpenClasses: [],
                        FullClasses: [new(304, "BSBA-1A", 40, 40), new(305, "BSBA-1B", 40, 40)],
                        IsWaitlisted: false),
                ],
                Waitlists:
                [
                    new(701, 904, "Miguel Santos", "2024-0411", "BSIT", "IT 105", "Networking Fundamentals", 1, "waiting", 306, "BSIT-1A", "Morning block preference", [new(307, "BSIT-1B", 36, 40)]),
                    new(702, 905, "Gabriel Torres", "2023-0612", "BSEE", "EE 302", "Power Systems Analysis", 2, "waiting", 308, "BSEE-3A", "Needs lab schedule", []),
                ]));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/waitlists";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.WaitlistSnapshotEnvelope, null, null, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<WaitlistSnapshotDto>.Success(res.Data.Data)
            : ApiResult<WaitlistSnapshotDto>.Failure(res.ErrorMessage ?? "Unable to load waitlist queue.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> AutoAssignSeatsAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Auto-assigned 2 unassigned seat(s) into open sections (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/waitlists/auto-assign";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, null, null, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Auto-assign completed.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Auto-assign failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> AssignSeatAsync(int subjectEnrollmentId, int classId, bool forceOverload = false, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success(forceOverload ? "Assigned class section via force overload (preview)." : "Assigned class section (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/waitlists/{subjectEnrollmentId}/assign";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, new WaitlistAssignRequest(classId, forceOverload), EnrollmentManagementJsonContext.Default.WaitlistAssignRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Seat assigned.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Seat assignment failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> AddToWaitlistAsync(int subjectEnrollmentId, int? preferredClassId = null, string? notes = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Added student to full-section waitlist queue (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/waitlists";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, new AddToWaitlistRequest(subjectEnrollmentId, preferredClassId, notes), EnrollmentManagementJsonContext.Default.AddToWaitlistRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Added to waitlist.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not add to waitlist.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> PromoteWaitlistAsync(int waitlistId, int? targetClassId = null, bool forceOverload = false, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Promoted waitlisted student into class section (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/waitlists/{waitlistId}/promote";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, new PromoteWaitlistRequest(targetClassId, forceOverload), EnrollmentManagementJsonContext.Default.PromoteWaitlistRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Student promoted from waitlist.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Promotion failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> CancelWaitlistAsync(int waitlistId, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success("Removed entry from waitlist queue (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/waitlists/{waitlistId}";
        var res = await SendAsync(HttpMethod.Delete, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, null, null, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Removed from waitlist.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not remove from waitlist.", status: res.StatusCode);
    }

    public async Task<ApiResult<BatchPreviewDto>> PreviewBatchEnrollmentAsync(int courseId, int sourceYear, int targetYear, int semester, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<BatchPreviewDto>.Success(new BatchPreviewDto(
                [
                    new(107, "2025-0188", "Lukas Navarro", false, 0),
                    new(108, "2025-0195", "Hannah Lim", false, 0),
                    new(109, "2025-0201", "Marco Dela Cruz", false, 1),
                    new(101, "2024-0192", "Alicia Mercado", true, 0),
                ],
                [
                    new(11, "CS 101", "Introduction to Computing", 3),
                    new(12, "CS 102", "Computer Programming 1", 3),
                    new(13, "MATH 101", "Discrete Structures", 3),
                    new(14, "GE 101", "Understanding the Self", 3),
                ],
                [
                    new("BSCS-1A", 4, 4, 12, false),
                    new("BSCS-1B", 4, 4, 8, false),
                    new("BSCS-1C", 3, 4, 5, false),
                ]));
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/batch/preview?course_id={courseId}&source_year_level={sourceYear}&target_year_level={targetYear}&target_semester={semester}";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.BatchPreviewEnvelope, null, null, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<BatchPreviewDto>.Success(res.Data.Data)
            : ApiResult<BatchPreviewDto>.Failure(res.ErrorMessage ?? "Batch preview failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> ExecuteBatchEnrollmentAsync(BatchEnrollmentExecuteRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<string>.Success($"Batch enrolled {request.StudentIds.Count} student(s) (preview).");
        var url = $"{BaseUrl}/api/v1/admin/enrollments/batch";
        var res = await SendAsync(HttpMethod.Post, url, EnrollmentManagementJsonContext.Default.ApiErrorResponse, request, EnrollmentManagementJsonContext.Default.BatchEnrollmentExecuteRequest, ct);
        return res.IsSuccess ? ApiResult<string>.Success(res.Data?.Message ?? "Batch enrollment finished.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Batch enrollment failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<EnrollmentPeriodDto>> GetEnrollmentPeriodAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview) return ApiResult<EnrollmentPeriodDto>.Success(_previewPeriod);
        var url = $"{BaseUrl}/api/v1/admin/enrollments/period";
        var res = await SendAsync(HttpMethod.Get, url, EnrollmentManagementJsonContext.Default.EnrollmentPeriodEnvelope, null, null, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<EnrollmentPeriodDto>.Success(res.Data.Data)
            : ApiResult<EnrollmentPeriodDto>.Failure(res.ErrorMessage ?? "Could not load enrollment window.", status: res.StatusCode);
    }

    public async Task<ApiResult<EnrollmentPeriodDto>> SaveEnrollmentPeriodAsync(UpsertEnrollmentPeriodRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewPeriod = _previewPeriod with
            {
                Configured = true,
                Phase = request.IsManuallyClosed ? "closed" : "regular",
                PhaseLabel = request.IsManuallyClosed ? "Closed" : "Regular Window",
                Tone = request.IsManuallyClosed ? "destructive" : "success",
                CanEnroll = !request.IsManuallyClosed,
                LateFeeAmount = request.LateFeeAmount,
                LateFeeLabel = request.LateFeeLabel,
                AutoApplyLateFee = request.AutoApplyLateFee,
                EnforceWindows = request.EnforceWindows,
                IsManuallyClosed = request.IsManuallyClosed,
            };
            return ApiResult<EnrollmentPeriodDto>.Success(_previewPeriod);
        }

        var url = $"{BaseUrl}/api/v1/admin/enrollments/period";
        var res = await SendAsync(HttpMethod.Put, url, EnrollmentManagementJsonContext.Default.EnrollmentPeriodEnvelope, request, EnrollmentManagementJsonContext.Default.UpsertEnrollmentPeriodRequest, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<EnrollmentPeriodDto>.Success(res.Data.Data)
            : ApiResult<EnrollmentPeriodDto>.Failure(res.ErrorMessage ?? "Could not save enrollment window.", status: res.StatusCode);
    }

    // --- Offline Preview Helpers ---

    private List<EnrollmentListItemDto> EnsurePreviewStore()
    {
        return _previewStore ??=
        [
            new("1", "101", "Alicia Mercado", "2024-0192", "alicia.mercado@school.edu", "BSCS", "BS Computer Science", "1", "2025 - 2026", 1, 3, "Pending", "", false, false, false, 34500, 0, 34500, 6000, 6, 0, "Verified", "Verify Dept", "Regular load submitted online", "12 mins ago", "legacy", true),
            new("2", "102", "Miguel Santos", "2024-0411", "miguel.santos@school.edu", "BSIT", "BS Information Technology", "2", "2025 - 2026", 1, 1, "Verified", "", false, false, false, 28000, 5000, 23000, 5000, 7, 0, "Enrolled", "Cashier Verify", "Department approved; awaiting cashier", "28 mins ago", "legacy", true),
            new("3", "103", "Clara Reyes", "2023-0884", "clara.reyes@school.edu", "BSA", "BS Accountancy", "3", "2025 - 2026", 1, 2, "Pending", "", false, false, false, 31200, 0, 31200, 6000, 6, 1, "Verified", "Verify Dept", "1 library hold pending", "1 hour ago", "legacy", false),
            new("4", "104", "Daniel Mendoza", "2022-0519", "daniel.mendoza@school.edu", "BSCS", "BS Computer Science", "1", "2025 - 2026", 1, 4, "Enrolled", "", false, false, true, 32000, 32000, 0, 6000, 5, 0, "", "", "Fully settled and enrolled", "2 hours ago", "legacy", false),
            new("5", "105", "Sofia Villanueva", "2025-0034", "sofia.villanueva@school.edu", "BSBA", "BS Business Administration", "4", "2025 - 2026", 1, 1, "Verified", "", false, false, false, 26500, 6500, 20000, 5000, 6, 0, "Enrolled", "Cashier Verify", "Verified by Business Dept", "3 hours ago", "legacy", true),
            new("6", "106", "Gabriel Torres", "2023-0612", "gabriel.torres@school.edu", "BSEE", "BS Electrical Engineering", "5", "2025 - 2026", 1, 3, "Enrolled", "", false, false, true, 36000, 36000, 0, 7000, 7, 0, "", "", "Cleared and officially enrolled", "Yesterday", "legacy", false),
        ];
    }

    private EnrollmentWorkspaceEnvelope BuildPreviewWorkspace(string? query, string? status, string? courseId, string? payment, int page = 1, int perPage = 40)
    {
        var all = EnsurePreviewStore();
        var filtered = all.AsEnumerable();

        if (status == "trashed") filtered = filtered.Where(e => e.IsTrashed);
        else if (status == "cancelled") filtered = filtered.Where(e => !e.IsTrashed && e.IsCancelled);
        else
        {
            filtered = filtered.Where(e => !e.IsTrashed && !e.IsCancelled);
            if (!string.IsNullOrWhiteSpace(status) && status != "all")
                filtered = filtered.Where(e => string.Equals(e.Status, status, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(courseId) && courseId != "all") filtered = filtered.Where(e => e.CourseId == courseId);
        if (payment == "unpaid") filtered = filtered.Where(e => e.Balance > 0);
        else if (payment == "paid") filtered = filtered.Where(e => e.Balance <= 0);

        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            filtered = filtered.Where(e =>
                e.StudentName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || e.StudentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                || e.Program.Contains(q, StringComparison.OrdinalIgnoreCase)
                || e.Status.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        return BuildEnvelopeFromItems(all, filtered.ToList(), page, perPage);
    }

    private EnrollmentWorkspaceEnvelope BuildEnvelopeFromItems(List<EnrollmentListItemDto> all, List<EnrollmentListItemDto> rows, int page = 1, int perPage = 40)
    {
        var nonTrashed = all.Where(e => !e.IsTrashed).ToList();
        var active = nonTrashed.Where(e => !e.IsCancelled).ToList();
        var byStatus = active.GroupBy(e => e.Status).Select(g => new EnrollmentStatusCountDto(g.Key, g.Count())).ToList();
        var completedCount = active.Count(e => e.IsCompleted);
        var unpaid = active.Where(e => e.Balance > 0).ToList();

        var safePerPage = Math.Max(1, perPage);
        var total = rows.Count;
        var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)safePerPage));
        var safePage = Math.Clamp(page, 1, lastPage);
        var pageRows = rows.Skip((safePage - 1) * safePerPage).Take(safePerPage).ToList();

        return new EnrollmentWorkspaceEnvelope(
            Data: pageRows,
            Pipeline: new EnrollmentPipelineConfigDto(DefaultPreviewSteps(), "Pending", "Verified", "Enrolled"),
            EnrollmentPeriod: _previewPeriod,
            Analytics: new EnrollmentAnalyticsDto(
                active.Count, completedCount, Math.Max(0, active.Count - completedCount),
                nonTrashed.Count(e => e.IsCancelled), all.Count(e => e.IsTrashed),
                unpaid.Count, unpaid.Sum(e => e.Balance), byStatus),
            Meta: new PaginationMetaDto(safePage, safePerPage, total, lastPage, safePage < lastPage));
    }

    private static List<EnrollmentPipelineStepDto> DefaultPreviewSteps() =>
    [
        new("pending", "Pending", "Pending", "amber", false),
        new("verified", "Verified", "Verified", "blue", false),
        new("enrolled", "Enrolled", "Enrolled", "green", true),
    ];

    private static EnrollmentDetailDto BuildPreviewDetail(EnrollmentListItemDto e)
    {
        var steps = DefaultPreviewSteps();
        var idx = e.Status.Equals("Enrolled", StringComparison.OrdinalIgnoreCase) ? 2 : (e.Status.Equals("Verified", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        var transitions = new List<EnrollmentTransitionOptionDto>();
        if (!e.IsCancelled && !e.IsTrashed && !e.IsCompleted)
        {
            if (idx == 0)
            {
                transitions.Add(new("verify_dept", "Verify Dept", "verified", "Verified", "department_verification", false, false));
            }
            else
            {
                transitions.Add(new("verify_cashier", "Cashier Verify", "enrolled", "Enrolled", "cashier_verification", false, true));
            }
        }

        return new EnrollmentDetailDto(
            Id: e.Id, StudentRecordId: e.StudentRecordId, StudentName: e.StudentName, StudentId: e.StudentId,
            Email: e.Email, Phone: "+63 917 555 0142", Program: e.Program, ProgramTitle: e.ProgramTitle,
            CourseId: e.CourseId, SchoolYear: e.SchoolYear, Semester: e.Semester, YearLevel: e.YearLevel,
            Status: e.Status, TerminalOutcome: e.TerminalOutcome, IsCancelled: e.IsCancelled, IsTrashed: e.IsTrashed,
            IsCompleted: e.IsCompleted, StageIndex: idx, StageTotal: steps.Count,
            NextStageStatus: e.NextStageStatus, NextStageLabel: e.NextStageLabel, PipelineSteps: steps,
            OverallTuition: e.OverallTuition, TotalPaid: e.TotalPaid, Balance: e.Balance, Downpayment: e.Downpayment,
            Discount: 0, Remarks: e.Remarks, CreatedAt: e.CreatedAt,
            Subjects:
            [
                new("1", "11", "101", "CS 301", "Software Engineering", 3, $"{e.Program}-{e.YearLevel}A", "Prof. Rafael Navarro", true,
                    "Mon/Wed 8:30 AM–10:00 AM (Lab 204)",
                    [
                        new("Monday", "08:30", "10:00", "8:30 AM - 10:00 AM", "Lab 204", "face_to_face", "F2F", false, true),
                        new("Wednesday", "08:30", "10:00", "8:30 AM - 10:00 AM", "Lab 204", "face_to_face", "F2F", false, true),
                    ]),
                new("2", "12", "102", "CS 305", "Database Systems", 3, $"{e.Program}-{e.YearLevel}A", "Prof. Liza Soriano", true,
                    "Tue/Thu 10:00 AM–11:30 AM (Room 302)",
                    [
                        new("Tuesday", "10:00", "11:30", "10:00 AM - 11:30 AM", "Room 302", "face_to_face", "F2F", false, true),
                        new("Thursday", "10:00", "11:30", "10:00 AM - 11:30 AM", "Room 302", "face_to_face", "F2F", false, true),
                    ]),
                new("3", "14", "104", "CS 308", "Web Systems & Technologies", 3, $"{e.Program}-{e.YearLevel}A", "Prof. Andrea Bautista", true,
                    "Mon/Wed 1:00 PM–2:30 PM · Online Sync",
                    [
                        new("Monday", "13:00", "14:30", "1:00 PM - 2:30 PM", null, "online_sync", "Online Sync", true, true),
                        new("Wednesday", "13:00", "14:30", "1:00 PM - 2:30 PM", null, "online_sync", "Online Sync", true, true),
                    ]),
                new("4", "15", "105", "CS 312", "Information Assurance", 3, $"{e.Program}-{e.YearLevel}A", "Dr. Marco Aquino", true,
                    "Fri 9:00 AM–12:00 PM (Lab 201)",
                    [
                        new("Friday", "09:00", "12:00", "9:00 AM - 12:00 PM", "Lab 201", "face_to_face", "F2F", false, true),
                    ]),
                new("5", "13", "", "CS 310", "Operating Systems", 3, "Unassigned", "TBA", false, "TBA", []),
            ],
            ActiveHolds: e.ActiveHoldsCount > 0
                ? [new("90", "Unreturned Library Materials", "library", "Library", "blocking", "active", "2 overdue textbooks from previous term", true, true, true, "Librarian", "", "")]
                : [],
            WorkflowRuntime: e.WorkflowRuntime,
            AllowsNoReceiptTransition: e.AllowsNoReceiptTransition,
            CanUndoAcademic: !e.IsCancelled && !e.IsTrashed && idx == 1,
            CanUndoCashier: !e.IsCancelled && !e.IsTrashed && e.IsCompleted,
            MissingClassesCount: 1,
            AllowedTransitions: transitions,
            AdditionalFees: [],
            Requirements:
            [
                new("1", "form_137", "Form 137 / Transcript of Records", "verified", true, "Oct 12, 2025", "", true, "form_137_transcript.pdf"),
                new("2", "good_moral", "Certificate of Good Moral Character", "pending", true, "", "", true, "good_moral_cert.pdf"),
            ],
            Transactions: e.TotalPaid > 0
                ? [new("501", "OR-2025-4418", "Cash", "Downpayment settlement", "Settled", e.TotalPaid, "Today · 9:15 AM", true)]
                : [new("501", "OR-2025-4418", "Cash", "Initial Registration Fee", "Settled", 1500, "Oct 10, 2025 · 10:20 AM", true)],
            Timeline:
            [
                new("ev-1", "created", "Enrollment record created", $"{e.Program} · SY {e.SchoolYear} (Sem {e.Semester})", e.CreatedAt, "info"),
                new("ev-2", "workflow", $"Current stage: {e.Status}", e.Remarks, "Just now", e.IsCancelled ? "danger" : "success"),
            ],
            Documents: new EnrollmentDocumentsMetaDto(
                AssessmentResources: [new("1", $"assessment-{e.StudentId}.pdf", "Today · 8:00 AM")],
                CanDownloadCor: !e.IsCancelled && !e.IsTrashed,
                CanDownloadRegistrationForm: !e.IsTrashed,
                CanDownloadGradeReport: !e.IsTrashed),
            Installments:
            [
                new("Prelim", 1, 40, Math.Round(e.OverallTuition * 0.40, 2)),
                new("Midterm", 2, 30, Math.Round(e.OverallTuition * 0.30, 2)),
                new("Finals", 3, 30, Math.Round(e.OverallTuition * 0.30, 2)),
            ]);
    }

    private HttpRequestMessage BuildHttpRequest(HttpMethod method, string url)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("KoAkademyDesktop/1.0");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        req.Headers.Add("X-KoAkademy-Client", "windows-desktop");
        if (_session.Context?.CurrentSchoolId is > 0)
        {
            req.Headers.Add("X-KoAkademy-School", _session.Context.CurrentSchoolId.Value.ToString());
        }
        return req;
    }

    private async Task<ApiResult<TResponse>> SendAsync<TResponse>(
        HttpMethod method,
        string url,
        JsonTypeInfo<TResponse> responseTypeInfo,
        object? payload,
        JsonTypeInfo? payloadTypeInfo,
        CancellationToken ct)
    {
        try
        {
            using var req = BuildHttpRequest(method, url);
            if (payload is not null && payloadTypeInfo is not null)
            {
                var json = JsonSerializer.Serialize(payload, payloadTypeInfo);
                req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            }

            using var resp = await _http.SendAsync(req, ct);

            if (resp.IsSuccessStatusCode)
            {
                if (method != HttpMethod.Get)
                {
                    InvalidateCaches();
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                if (stream.CanSeek && stream.Length == 0)
                {
                    return ApiResult<TResponse>.Success(default!);
                }

                try
                {
                    var data = await JsonSerializer.DeserializeAsync(stream, responseTypeInfo, ct);
                    return ApiResult<TResponse>.Success(data!);
                }
                catch (JsonException)
                {
                    return ApiResult<TResponse>.Success(default!);
                }
            }

            var raw = await resp.Content.ReadAsStringAsync(ct);
            var message = TryExtractError(raw) ?? $"Request failed ({(int)resp.StatusCode}).";
            return ApiResult<TResponse>.Failure(message, status: resp.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ApiResult<TResponse>.Failure("Cancelled.");
        }
        catch (TaskCanceledException)
        {
            return ApiResult<TResponse>.Failure("Request timed out.", status: HttpStatusCode.RequestTimeout);
        }
        catch (HttpRequestException ex)
        {
            return ApiResult<TResponse>.Failure($"Network error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return ApiResult<TResponse>.Failure($"Unexpected error: {ex.Message}");
        }
    }

    private static string? TryExtractError(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var err = JsonSerializer.Deserialize(raw, EnrollmentManagementJsonContext.Default.ApiErrorResponse);
            return err?.Message;
        }
        catch
        {
            return null;
        }
    }
}
