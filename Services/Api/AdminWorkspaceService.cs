using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Search;

namespace KoAkademyDesktop.Services.Api;

public sealed class AdminWorkspaceService
{
    private readonly HttpClient _httpClient;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _cacheStore;
    private readonly GlobalQuickSearchService? _quickSearch;

    private static readonly ConcurrentDictionary<string, (List<ClassItemDto> Data, DateTimeOffset ExpiresAt)> ClassesCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ClassesTtl = TimeSpan.FromSeconds(25);

    // Lazily allocated preview collections so live production mode pays zero constructor allocation cost.
    private List<EnrollmentItemDto>? _previewEnrollmentsStorage;
    private List<StudentItemDto>? _previewStudentsStorage;
    private Dictionary<string, List<CashierUnpaidTuitionDto>>? _previewStudentTuitionsStorage;
    private List<PaymentItemDto>? _previewPaymentsStorage;
    private List<TuitionRequestItemDto>? _previewTuitionRequestsStorage;
    private List<ClassItemDto>? _previewClassesStorage;
    private List<FacultyItemDto>? _previewFacultyStorage;
    private List<ManagedUserItemDto>? _previewUsersStorage;

    private List<EnrollmentItemDto> _previewEnrollments => _previewEnrollmentsStorage ??=
    [
        new("101", "Alicia Mercado", "2024-0192", "BSCS", "2025 - 2026", 1, 3, "Pending", "12 mins ago"),
        new("102", "Miguel Santos", "2024-0411", "BSIT", "2025 - 2026", 1, 1, "Verified", "28 mins ago"),
        new("103", "Clara Reyes", "2023-0884", "BSA", "2025 - 2026", 1, 2, "Pending", "1 hour ago"),
        new("104", "Daniel Mendoza", "2022-0519", "BSCS", "2025 - 2026", 1, 4, "Enrolled", "2 hours ago"),
        new("105", "Sofia Villanueva", "2025-0034", "BSBA", "2025 - 2026", 1, 1, "Verified", "3 hours ago"),
        new("106", "Gabriel Torres", "2023-0612", "BSEE", "2025 - 2026", 1, 3, "Enrolled", "Yesterday"),
    ];

    private List<StudentItemDto> _previewStudents => _previewStudentsStorage ??=
    [
        new("1", "2024-0192", "Alicia Mercado", "alicia.mercado@school.edu", "0917-555-0142", "3rd Year", "BSCS", "BS Computer Science", "Active", 34500, 12450, true, 0),
        new("2", "2024-0411", "Miguel Santos", "miguel.santos@school.edu", "0917-555-0198", "1st Year", "BSIT", "BS Information Technology", "Active", 31200, 0, true, 0),
        new("3", "2023-0884", "Clara Reyes", "clara.reyes@school.edu", "0918-555-0231", "2nd Year", "BSA", "BS Accountancy", "Active", 36800, 18400, false, 1,
            [new("HOLD-14", "Unsettled library balance", "Library", "blocking")]),
        new("4", "2022-0519", "Daniel Mendoza", "daniel.mendoza@school.edu", "0917-555-0315", "4th Year", "BSCS", "BS Computer Science", "Active", 29400, 4200, true, 0),
        new("5", "2025-0034", "Sofia Villanueva", "sofia.v@school.edu", "0919-555-0412", "1st Year", "BSBA", "BS Business Administration", "Active", 28900, 14450, true, 0),
    ];

    private List<PaymentItemDto> _previewPayments => _previewPaymentsStorage ??=
    [
        new("501", "Miguel Santos", "2024-0411", "OR-2025-4418", "GCash", 15600, "Paid", "Today · 9:18 AM", "M. Cruz", "Tuition Fee", "Full downpayment"),
        new("502", "Daniel Mendoza", "2022-0519", "OR-2025-4417", "Cash", 8500, "Paid", "Today · 8:52 AM", "M. Cruz", "Tuition Fee", "Midterm installment"),
        new("503", "Alicia Mercado", "2024-0192", "OR-2025-4412", "Bank Transfer", 22050, "Paid", "Yesterday · 3:14 PM", "R. Lim", "Tuition Fee", "Enrollment payment"),
        new("504", "Gabriel Torres", "2023-0612", "OR-2025-4405", "Cash", 14200, "Paid", "Yesterday · 1:05 PM", "M. Cruz", "Laboratory Fee", "Lab + tuition installment"),
    ];

    private List<TuitionRequestItemDto> _previewTuitionRequests => _previewTuitionRequestsStorage ??=
    [
        new(81, "Alicia Mercado", "2024-0192", "2025 - 2026", 1, "Bank Deposit Verification", 6200, "BPI-884192", "Uploaded BPI transfer slip for prelim payment.", "pending", "18 mins ago", 12450),
        new(82, "Sofia Villanueva", "2025-0034", "2025 - 2026", 1, "GCash Payment Credit", 7225, "GC-992104", "GCash reference attached for 1st installment.", "pending", "1 hour ago", 14450),
        new(83, "Clara Reyes", "2023-0884", "2025 - 2026", 1, "Scholarship Discount Sync", 5000, "SCH-2025-19", "Dean's Lister 25% tuition discount memo.", "in_review", "Yesterday", 18400),
    ];

    private List<ClassItemDto> _previewClasses => _previewClassesStorage ??=
    [
        new("201", "CS 301", "Software Engineering", "BSCS-3A", "Prof. Rafael Navarro", "Lab 204", "Mon/Wed 9:00 AM–10:30 AM", 36, 40),
        new("202", "IT 102", "Computer Programming 1", "BSIT-1B", "Prof. Andrea Bautista", "Lab 102", "Tue/Thu 1:00 PM–2:30 PM", 39, 40),
        new("203", "ACC 201", "Intermediate Accounting", "BSA-2A", "Prof. Liza Soriano", "Room 305", "Mon/Wed 1:30 PM–3:00 PM", 28, 35),
        new("204", "CS 402", "Artificial Intelligence", "BSCS-4A", "Dr. Marco Aquino", "Lab 201", "Fri 8:00 AM–11:00 AM", 22, 30),
    ];

    private List<FacultyItemDto> _previewFaculty => _previewFacultyStorage ??=
    [
        new("301", "FAC-014", "Prof. Rafael Navarro", "r.navarro@school.edu", "Computer Science", "Associate Professor", "active", 5),
        new("302", "FAC-027", "Prof. Andrea Bautista", "a.bautista@school.edu", "Information Technology", "Assistant Professor", "active", 6),
        new("303", "FAC-031", "Prof. Liza Soriano", "l.soriano@school.edu", "Accountancy", "Senior Lecturer", "active", 4),
        new("304", "FAC-008", "Dr. Marco Aquino", "m.aquino@school.edu", "Computer Science", "Department Chair", "active", 3),
    ];

    private List<ManagedUserItemDto> _previewUsers => _previewUsersStorage ??=
    [
        new("1", "Dr. Elena Reyes", "registrar@koakademy.edu", "super_admin", "Super Administrator", "Administration", true, false, true, true, "Just now", 2, false),
        new("2", "Maria Cruz", "cashier@koakademy.edu", "cashier", "Cashier", "Finance Office", true, false, true, true, "4 mins ago", 1, true),
        new("3", "Roberto Lim", "registrar.staff@koakademy.edu", "registrar", "Registrar", "Registrar Office", false, false, true, true, "42 mins ago", 1, true),
        new("4", "Carlos Vega", "it.support@koakademy.edu", "it_support", "IT Support", "MIS", true, false, true, false, "12 mins ago", 3, true),
        new("5", "Ana Gomez", "a.gomez@koakademy.edu", "administrative_assistant", "Admin Assistant", "Student Affairs", false, true, true, false, "3 days ago", 0, true),
    ];

    public AdminWorkspaceService(
        HttpClient httpClient,
        AppSessionContext session,
        LocalResilienceStore cacheStore,
        GlobalQuickSearchService? quickSearch = null)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
        _session = session;
        _cacheStore = cacheStore;
        _quickSearch = quickSearch;
    }

    private string CacheScopeId => _session.ActiveServer?.Id ?? "default";
    private string SchoolScopeSuffix => _session.Context?.CurrentSchoolId?.ToString() ?? "0";

    private void MarkOfflineCacheFallback(DateTimeOffset? cachedAtUtc)
    {
        _session.ConnectionState = ConnectionState.Offline;
        var label = cachedAtUtc.HasValue
            ? $"Showing offline cache from {cachedAtUtc.Value.LocalDateTime:h:mm tt} — server unreachable."
            : "Showing offline cached snapshot — server unreachable.";
        _session.StatusMessage = label;
    }

    public async Task<ApiResult<List<EnrollmentItemDto>>> GetEnrollmentsAsync(string? query = null, string? status = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var filtered = _previewEnrollments.Where(e =>
                (string.IsNullOrWhiteSpace(status) || status == "all" || string.Equals(e.Status, status, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(query) ||
                    e.StudentName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    e.StudentId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    e.Program.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
            return ApiResult<List<EnrollmentItemDto>>.Success(filtered);
        }

        var qs = BuildQuery(("q", query), ("status", status == "all" ? null : status), ("per_page", "40"));
        var res = await SendGetAsync($"/api/v1/admin/records/enrollments{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopeEnrollmentItemDto, ct);
        return res.IsSuccess
            ? ApiResult<List<EnrollmentItemDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<EnrollmentItemDto>>.Failure(res.ErrorMessage ?? "Could not load enrollments.");
    }

    public async Task<ApiResult<List<StudentItemDto>>> GetStudentsAsync(string? query = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var filtered = _previewStudents.Where(s =>
                string.IsNullOrWhiteSpace(query) ||
                s.FullName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.StudentId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.Program.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            return ApiResult<List<StudentItemDto>>.Success(filtered);
        }

        var qs = BuildQuery(("q", query), ("per_page", "40"));
        var res = await SendGetAsync($"/api/v1/admin/students{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopeStudentItemDto, ct);
        if (res.IsSuccess)
        {
            var items = res.Data?.Data ?? [];
            _quickSearch?.IngestStudentSummaries(items);
            if (string.IsNullOrWhiteSpace(query))
            {
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, $"students_{SchoolScopeSuffix}", items, AdminWorkspaceJsonContext.Default.ListStudentItemDto);
            }
            return ApiResult<List<StudentItemDto>>.Success(items);
        }

        if (string.IsNullOrWhiteSpace(query) && res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(CacheScopeId, $"students_{SchoolScopeSuffix}", AdminWorkspaceJsonContext.Default.ListStudentItemDto, ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<List<StudentItemDto>>.Success(cached);
            }
        }

        return ApiResult<List<StudentItemDto>>.Failure(res.ErrorMessage ?? "Could not load students.");
    }

    public async Task<ApiResult<List<PaymentItemDto>>> GetPaymentsAsync(string? query = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var filtered = _previewPayments.Where(p =>
                string.IsNullOrWhiteSpace(query) ||
                p.StudentName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                p.ReceiptNumber.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            return ApiResult<List<PaymentItemDto>>.Success(filtered);
        }

        var qs = BuildQuery(("q", query), ("per_page", "40"));
        var res = await SendGetAsync($"/api/v1/admin/records/payments{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopePaymentItemDto, ct);
        if (res.IsSuccess)
        {
            var items = res.Data?.Data ?? [];
            if (string.IsNullOrWhiteSpace(query))
            {
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, $"payments_{SchoolScopeSuffix}", items, AdminWorkspaceJsonContext.Default.ListPaymentItemDto);
            }
            return ApiResult<List<PaymentItemDto>>.Success(items);
        }

        if (string.IsNullOrWhiteSpace(query) && res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(CacheScopeId, $"payments_{SchoolScopeSuffix}", AdminWorkspaceJsonContext.Default.ListPaymentItemDto, ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<List<PaymentItemDto>>.Success(cached);
            }
        }

        return ApiResult<List<PaymentItemDto>>.Failure(res.ErrorMessage ?? "Could not load payments.");
    }

    public async Task<ApiResult<TuitionRequestsPayloadDto>> GetTuitionRequestsAsync(string? status = "open", string? query = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var list = _previewTuitionRequests.Where(r =>
                (string.IsNullOrWhiteSpace(status) || status == "all" ||
                    (status == "open" ? r.Status is "pending" or "in_review" : string.Equals(r.Status, status, StringComparison.OrdinalIgnoreCase))) &&
                (string.IsNullOrWhiteSpace(query) ||
                    r.StudentName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    (r.ReceiptNumber?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))).ToList();

            var summary = new TuitionRequestsSummaryDto(
                Total: _previewTuitionRequests.Count,
                Open: _previewTuitionRequests.Count(r => r.Status is "pending" or "in_review"),
                Pending: _previewTuitionRequests.Count(r => r.Status == "pending"),
                InReview: _previewTuitionRequests.Count(r => r.Status == "in_review"),
                Resolved: _previewTuitionRequests.Count(r => r.Status == "resolved"),
                Rejected: _previewTuitionRequests.Count(r => r.Status == "rejected"));

            return ApiResult<TuitionRequestsPayloadDto>.Success(new TuitionRequestsPayloadDto("₱", summary, list));
        }

        var qs = BuildQuery(("status", status), ("q", query), ("per_page", "30"));
        var res = await SendGetAsync($"/api/v1/admin/tuition-update-requests{qs}", AdminWorkspaceJsonContext.Default.TuitionRequestsEnvelope, ct);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                var statusKey = string.IsNullOrWhiteSpace(status) ? "open" : status;
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, $"tuition_requests_{SchoolScopeSuffix}_{statusKey}", res.Data.Data, AdminWorkspaceJsonContext.Default.TuitionRequestsPayloadDto);
            }
            return ApiResult<TuitionRequestsPayloadDto>.Success(res.Data.Data);
        }

        if (string.IsNullOrWhiteSpace(query) && res.StatusCode is null)
        {
            var statusKey = string.IsNullOrWhiteSpace(status) ? "open" : status;
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(CacheScopeId, $"tuition_requests_{SchoolScopeSuffix}_{statusKey}", AdminWorkspaceJsonContext.Default.TuitionRequestsPayloadDto, ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<TuitionRequestsPayloadDto>.Success(cached);
            }
        }

        return ApiResult<TuitionRequestsPayloadDto>.Failure(res.ErrorMessage ?? "Could not load tuition requests.");
    }

    public async Task<ApiResult<string>> ApproveTuitionRequestAsync(int requestId, string? note = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewTuitionRequests.FindIndex(r => r.Id == requestId);
            if (idx >= 0)
            {
                _previewTuitionRequests[idx] = _previewTuitionRequests[idx] with { Status = "resolved" };
            }
            return ApiResult<string>.Success("Request approved.");
        }

        return await SendPostAsync(
            $"/api/v1/admin/tuition-update-requests/{requestId}/approve",
            new ApproveTuitionRequestBody(note),
            AdminWorkspaceJsonContext.Default.ApproveTuitionRequestBody,
            ct);
    }

    public async Task<ApiResult<string>> RejectTuitionRequestAsync(int requestId, string reason, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewTuitionRequests.FindIndex(r => r.Id == requestId);
            if (idx >= 0)
            {
                _previewTuitionRequests[idx] = _previewTuitionRequests[idx] with { Status = "rejected" };
            }
            return ApiResult<string>.Success("Request returned to student.");
        }

        return await SendPostAsync(
            $"/api/v1/admin/tuition-update-requests/{requestId}/reject",
            new RejectTuitionRequestBody(reason),
            AdminWorkspaceJsonContext.Default.RejectTuitionRequestBody,
            ct);
    }

    public bool TryGetCachedClasses(out List<ClassItemDto>? classes, string? query = null)
    {
        var key = $"{CacheScopeId}|{SchoolScopeSuffix}|{(query ?? string.Empty).Trim()}";
        if (ClassesCache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
        {
            classes = entry.Data;
            return true;
        }
        classes = null;
        return false;
    }

    public async Task<ApiResult<List<ClassItemDto>>> GetClassesAsync(string? query = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var filtered = _previewClasses.Where(c =>
                string.IsNullOrWhiteSpace(query) ||
                c.SubjectCode.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.SubjectTitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                c.FacultyName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            return ApiResult<List<ClassItemDto>>.Success(filtered);
        }

        var cacheKey = $"{CacheScopeId}|{SchoolScopeSuffix}|{(query ?? string.Empty).Trim()}";
        if (ClassesCache.TryGetValue(cacheKey, out var memCached) && memCached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<List<ClassItemDto>>.Success(memCached.Data);
        }

        var qs = BuildQuery(("q", query), ("per_page", "40"));
        var res = await SendGetAsync($"/api/v1/admin/classes{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopeClassItemDto, ct);
        if (res.IsSuccess)
        {
            var items = res.Data?.Data ?? [];
            if (ClassesCache.Count > 32)
            {
                ClassesCache.Clear();
            }
            ClassesCache[cacheKey] = (items, DateTimeOffset.UtcNow.Add(ClassesTtl));
            _quickSearch?.IngestClasses(items);
            if (string.IsNullOrWhiteSpace(query))
            {
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, $"classes_{SchoolScopeSuffix}", items, AdminWorkspaceJsonContext.Default.ListClassItemDto);
            }
            return ApiResult<List<ClassItemDto>>.Success(items);
        }

        if (string.IsNullOrWhiteSpace(query) && res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(CacheScopeId, $"classes_{SchoolScopeSuffix}", AdminWorkspaceJsonContext.Default.ListClassItemDto, ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<List<ClassItemDto>>.Success(cached);
            }
        }

        return ApiResult<List<ClassItemDto>>.Failure(res.ErrorMessage ?? "Could not load classes.");
    }

    public async Task<ApiResult<ClassDetailDto>> GetClassDetailAsync(string classId, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var cls = _previewClasses.FirstOrDefault(c => string.Equals(c.Id, classId, StringComparison.OrdinalIgnoreCase))
                ?? _previewClasses[0];
            var roster = _previewStudents.Take(4).Select(s => new ClassRosterStudentDto(
                Id: s.Id,
                StudentId: s.StudentId,
                FullName: s.FullName,
                Program: s.Program,
                Status: s.Status)).ToList();
            return ApiResult<ClassDetailDto>.Success(new ClassDetailDto(
                Id: cls.Id,
                SubjectCode: cls.SubjectCode,
                SubjectTitle: cls.SubjectTitle,
                Section: cls.Section,
                SchoolYear: _session.Context?.SchoolYearString ?? "2025 - 2026",
                Semester: _session.Context?.Semester ?? 1,
                DeliveryMode: "Face To Face",
                FacultyName: cls.FacultyName,
                FacultyEmail: "faculty@koakademy.edu",
                RoomName: cls.RoomName,
                Building: "Main Academic Wing",
                EnrolledCount: cls.EnrolledCount,
                Capacity: cls.Capacity,
                FillPercent: (int)Math.Round(cls.FillPercent),
                ScheduleSummary: cls.ScheduleSummary,
                Schedules:
                [
                    new("1", "Monday", "9:00 AM – 10:30 AM", cls.RoomName, "Main Academic Wing", "Face To Face"),
                    new("2", "Wednesday", "9:00 AM – 10:30 AM", cls.RoomName, "Main Academic Wing", "Face To Face"),
                ],
                Roster: roster));
        }

        var res = await SendGetAsync(
            $"/api/v1/admin/records/classes/{Uri.EscapeDataString(classId)}",
            AdminWorkspaceJsonContext.Default.ClassDetailEnvelope,
            ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<ClassDetailDto>.Success(res.Data.Data)
            : ApiResult<ClassDetailDto>.Failure(res.ErrorMessage ?? "Could not load class details.", status: res.StatusCode);
    }

    public async Task<ApiResult<List<FacultyItemDto>>> GetFacultyAsync(string? query = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var filtered = _previewFaculty.Where(f =>
                string.IsNullOrWhiteSpace(query) ||
                f.FullName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                f.Department.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            return ApiResult<List<FacultyItemDto>>.Success(filtered);
        }

        var qs = BuildQuery(("q", query), ("per_page", "40"));
        var res = await SendGetAsync($"/api/v1/admin/records/faculty{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopeFacultyItemDto, ct);
        if (res.IsSuccess)
        {
            var items = res.Data?.Data ?? [];
            _quickSearch?.IngestFaculty(items);
            return ApiResult<List<FacultyItemDto>>.Success(items);
        }
        return ApiResult<List<FacultyItemDto>>.Failure(res.ErrorMessage ?? "Could not load faculty.");
    }

    public async Task<ApiResult<List<ManagedUserItemDto>>> GetUsersAsync(string? query = null, string? filter = "all", CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var filtered = _previewUsers.Where(u =>
                (filter switch
                {
                    "online" => u.IsOnline,
                    "suspended" => u.IsSuspended,
                    "admin" => u.Role is "super_admin" or "admin" or "registrar" or "cashier" or "it_support",
                    _ => true,
                }) &&
                (string.IsNullOrWhiteSpace(query) ||
                    u.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    u.Email.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    u.RoleLabel.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
            return ApiResult<List<ManagedUserItemDto>>.Success(filtered);
        }

        var qs = BuildQuery(("q", query), ("filter", filter), ("per_page", "40"));
        var res = await SendGetAsync($"/api/v1/admin/users{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopeManagedUserItemDto, ct);
        if (res.IsSuccess)
        {
            var items = res.Data?.Data ?? [];
            _quickSearch?.IngestUsers(items);
            return ApiResult<List<ManagedUserItemDto>>.Success(items);
        }
        return ApiResult<List<ManagedUserItemDto>>.Failure(res.ErrorMessage ?? "Could not load accounts.");
    }

    public async Task<ApiResult<string>> ToggleSuspendUserAsync(string userId, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewUsers.FindIndex(u => u.Id == userId);
            if (idx >= 0)
            {
                _previewUsers[idx] = _previewUsers[idx] with { IsSuspended = !_previewUsers[idx].IsSuspended };
            }
            return ApiResult<string>.Success("Account status updated.");
        }

        return await SendPostEmptyAsync($"/api/v1/admin/users/{Uri.EscapeDataString(userId)}/toggle-suspend", ct);
    }

    public async Task<ApiResult<string>> RevokeUserSessionsAsync(string userId, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewUsers.FindIndex(u => u.Id == userId);
            if (idx >= 0)
            {
                _previewUsers[idx] = _previewUsers[idx] with { ActiveTokens = 0, IsOnline = false };
            }
            return ApiResult<string>.Success("Active sessions revoked.");
        }

        return await SendPostEmptyAsync($"/api/v1/admin/users/{Uri.EscapeDataString(userId)}/revoke-sessions", ct);
    }

    public async Task<ApiResult<VerifyStudentGateData>> VerifyStudentGateAsync(string query, CancellationToken ct = default)
    {
        var token = query.Trim();
        if (string.IsNullOrWhiteSpace(token))
        {
            return ApiResult<VerifyStudentGateData>.Failure("Enter or scan a Student ID or email address.");
        }

        if (_session.IsDemoPreview)
        {
            var matched = _previewStudents.FirstOrDefault(s =>
                string.Equals(s.StudentId, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Email, token, StringComparison.OrdinalIgnoreCase)
                || s.FullName.Contains(token, StringComparison.OrdinalIgnoreCase));

            if (matched is null)
            {
                return ApiResult<VerifyStudentGateData>.Success(new VerifyStudentGateData(
                    Exists: false,
                    StudentId: token,
                    Email: null,
                    FullName: null,
                    Program: null,
                    Status: "not_found",
                    StudentType: null,
                    Note: $"No student found matching '{token}'."));
            }

            var hasHold = matched.ActiveHoldsCount > 0 || !matched.IsCleared;
            return ApiResult<VerifyStudentGateData>.Success(new VerifyStudentGateData(
                Exists: true,
                StudentId: matched.StudentId,
                Email: matched.Email,
                FullName: matched.FullName,
                Program: matched.Program,
                Status: hasHold ? "hold" : "active",
                StudentType: matched.YearLevel,
                Note: hasHold
                    ? (matched.ActiveHolds?.FirstOrDefault()?.Title ?? "Active blocking hold on student account")
                    : $"{matched.ProgramTitle} · {matched.YearLevel} · Cleared"));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<VerifyStudentGateData>.Failure("Not authenticated.");
        }

        try
        {
            var isEmail = token.Contains('@', StringComparison.Ordinal);
            var payload = isEmail
                ? new VerifyStudentGateRequest(Email: token)
                : new VerifyStudentGateRequest(StudentId: token);

            using var request = CreateRequest(HttpMethod.Post, "/api/v1/admin/students/verify");
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload, AdminWorkspaceJsonContext.Default.VerifyStudentGateRequest),
                Encoding.UTF8,
                "application/json");

            using var response = await _httpClient.SendAsync(request, ct);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var envelope = await JsonSerializer.DeserializeAsync(stream, AdminWorkspaceJsonContext.Default.VerifyStudentGateEnvelope, ct);

            if (envelope?.Data is not null)
            {
                return ApiResult<VerifyStudentGateData>.Success(envelope.Data, response.StatusCode);
            }

            return response.IsSuccessStatusCode
                ? ApiResult<VerifyStudentGateData>.Failure("Empty verification response.")
                : ApiResult<VerifyStudentGateData>.Failure(envelope?.Message ?? $"Verification failed (HTTP {(int)response.StatusCode}).", status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<VerifyStudentGateData>.Failure($"Could not verify student: {ex.Message}");
        }
    }

    private static readonly List<CashierFeeOptionDto> DefaultFeeCatalog =
    [
        new("transcript_of_records", "Transcript of Records"),
        new("certification", "Certification"),
        new("special_exam", "Special Exam"),
        new("id_replacement", "ID Replacement"),
        new("lace_replacement", "Lace Replacement"),
        new("registration_fee", "Registration Fee"),
        new("miscelanous_fee", "Miscellaneous Fee"),
        new("diploma_or_certificate", "Diploma / Certificate"),
        new("others", "Other Fee"),
    ];

    private static readonly List<CashierInventoryItemDto> DemoInventoryItems =
    [
        new("901", "PE Uniform Set", 650, "UNI-PE", "Uniforms", true, 42),
        new("902", "Student Handbook", 180, "BK-HB", "Publications", true, 85),
        new("903", "Institutional ID Lace & Case", 120, "ID-LACE", "ID Supplies", true, 110),
    ];

    private Dictionary<string, List<CashierUnpaidTuitionDto>> _previewStudentTuitions => _previewStudentTuitionsStorage ??=
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["1"] =
            [
                new("1001", "91", "2024 - 2025", 2, "SY 2024 - 2025 · 2nd Semester", 16500, 14050, 2450, false),
                new("1002", "101", "2025 - 2026", 1, "SY 2025 - 2026 · 1st Semester", 18000, 8000, 10000, true),
            ],
            ["2"] = [],
            ["3"] =
            [
                new("3001", "93", "2024 - 2025", 2, "SY 2024 - 2025 · 2nd Semester", 17400, 13000, 4400, false),
                new("3002", "103", "2025 - 2026", 1, "SY 2025 - 2026 · 1st Semester", 19400, 5400, 14000, true),
            ],
            ["4"] =
            [
                new("4001", "104", "2025 - 2026", 1, "SY 2025 - 2026 · 1st Semester", 29400, 25200, 4200, true),
            ],
            ["5"] =
            [
                new("5001", "105", "2025 - 2026", 1, "SY 2025 - 2026 · 1st Semester", 28900, 14450, 14450, true),
            ],
        };

    public async Task<ApiResult<StudentCashierContextDto>> GetStudentCashierContextAsync(
        StudentItemDto student,
        CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var terms = _previewStudentTuitions.TryGetValue(student.Id, out var list)
                ? list.Where(t => t.Balance > 0.005).ToList()
                : [];
            var currentBal = Math.Round(terms.Where(t => t.IsCurrentTerm).Sum(t => t.Balance), 2);
            var priorBal = Math.Round(terms.Where(t => !t.IsCurrentTerm).Sum(t => t.Balance), 2);
            return ApiResult<StudentCashierContextDto>.Success(new StudentCashierContextDto(
                StudentId: student.Id,
                StudentNumber: student.StudentId,
                FullName: student.FullName,
                Program: student.Program,
                OutstandingBalance: Math.Round(currentBal + priorBal, 2),
                CurrentTermBalance: currentBal,
                PreviousTermsBalance: priorBal,
                UnpaidTuitions: terms,
                FeeCatalog: DefaultFeeCatalog,
                InventoryItems: DemoInventoryItems));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<StudentCashierContextDto>.Failure("Not authenticated.");
        }

        var res = await SendGetAsync(
            $"/api/v1/admin/records/students/{Uri.EscapeDataString(student.Id)}/cashier-context",
            AdminWorkspaceJsonContext.Default.StudentCashierContextEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            return ApiResult<StudentCashierContextDto>.Success(res.Data.Data, res.StatusCode ?? HttpStatusCode.OK);
        }

        // Graceful fallback when connected to a server that has not yet deployed /cashier-context.
        if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            var fallbackTerms = student.Balance > 0
                ? new List<CashierUnpaidTuitionDto>
                {
                    new(
                        Id: "0",
                        EnrollmentId: null,
                        SchoolYear: _session.ActiveTermDisplay,
                        Semester: 1,
                        TermLabel: $"Current Assessment ({_session.ActiveTermDisplay})",
                        TotalAmount: student.OverallTuition,
                        Paid: student.PaidAmount,
                        Balance: student.Balance,
                        IsCurrentTerm: true),
                }
                : [];

            return ApiResult<StudentCashierContextDto>.Success(new StudentCashierContextDto(
                StudentId: student.Id,
                StudentNumber: student.StudentId,
                FullName: student.FullName,
                Program: student.Program,
                OutstandingBalance: student.Balance,
                CurrentTermBalance: student.Balance,
                PreviousTermsBalance: 0,
                UnpaidTuitions: fallbackTerms,
                FeeCatalog: DefaultFeeCatalog,
                InventoryItems: []));
        }

        return ApiResult<StudentCashierContextDto>.Failure(res.ErrorMessage ?? "Could not load student cashier balances.", status: res.StatusCode);
    }

    public async Task<ApiResult<RecordedPaymentDto>> RecordPaymentAsync(RecordPaymentRequest payload, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(payload.StudentQuery) || (payload.Amount <= 0 && (payload.Items is null || payload.Items.Count == 0)))
        {
            return ApiResult<RecordedPaymentDto>.Failure("Select a student and add at least one payment amount.");
        }

        if (_session.IsDemoPreview)
        {
            var idx = _previewStudents.FindIndex(s =>
                string.Equals(s.StudentId, payload.StudentQuery, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Id, payload.StudentQuery, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Email, payload.StudentQuery, StringComparison.OrdinalIgnoreCase));

            if (idx < 0)
            {
                return ApiResult<RecordedPaymentDto>.Failure($"No student found matching '{payload.StudentQuery}'.");
            }

            var student = _previewStudents[idx];
            var lineItems = new List<RecordedPaymentLineItemDto>();
            var totalPaidNow = 0.0;
            var tuitionDeducted = 0.0;

            if (payload.Items is { Count: > 0 })
            {
                var termList = _previewStudentTuitions.TryGetValue(student.Id, out var existing) ? existing : [];
                foreach (var item in payload.Items)
                {
                    if (string.Equals(item.Type, "tuition", StringComparison.OrdinalIgnoreCase) && item.Amount is > 0)
                    {
                        var amt = Math.Round(item.Amount.Value, 2);
                        var termIdStr = item.TuitionId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                        var tIdx = termList.FindIndex(t => string.Equals(t.Id, termIdStr, StringComparison.Ordinal));
                        var label = "Tuition Payment";
                        if (tIdx >= 0)
                        {
                            var term = termList[tIdx];
                            var applied = Math.Min(amt, term.Balance);
                            termList[tIdx] = term with
                            {
                                Paid = Math.Round(term.Paid + applied, 2),
                                Balance = Math.Max(0, Math.Round(term.Balance - applied, 2)),
                            };
                            label = $"Tuition · {term.TermLabel}";
                            amt = applied;
                        }

                        tuitionDeducted = Math.Round(tuitionDeducted + amt, 2);
                        totalPaidNow = Math.Round(totalPaidNow + amt, 2);
                        lineItems.Add(new RecordedPaymentLineItemDto(label, amt));
                    }
                    else if (string.Equals(item.Type, "fee", StringComparison.OrdinalIgnoreCase) && item.Amount is > 0)
                    {
                        var amt = Math.Round(item.Amount.Value, 2);
                        var label = DefaultFeeCatalog.FirstOrDefault(f => string.Equals(f.Key, item.FeeKey, StringComparison.OrdinalIgnoreCase))?.Label
                            ?? item.FeeKey ?? "School Fee";
                        totalPaidNow = Math.Round(totalPaidNow + amt, 2);
                        lineItems.Add(new RecordedPaymentLineItemDto(label, amt));
                    }
                    else if (string.Equals(item.Type, "item", StringComparison.OrdinalIgnoreCase))
                    {
                        var prodId = item.Id?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
                        var prod = DemoInventoryItems.FirstOrDefault(p => string.Equals(p.Id, prodId, StringComparison.Ordinal));
                        var qty = Math.Max(1, item.Quantity ?? 1);
                        var amt = Math.Round((prod?.Price ?? item.Amount ?? 0) * qty, 2);
                        var label = prod is null ? "Campus Store Item" : (qty > 1 ? $"{prod.Name} × {qty}" : prod.Name);
                        totalPaidNow = Math.Round(totalPaidNow + amt, 2);
                        lineItems.Add(new RecordedPaymentLineItemDto(label, amt));
                    }
                }
            }
            else
            {
                totalPaidNow = Math.Round(payload.Amount, 2);
                tuitionDeducted = totalPaidNow;
                lineItems.Add(new RecordedPaymentLineItemDto("Tuition Payment", totalPaidNow));
                if (_previewStudentTuitions.TryGetValue(student.Id, out var termList))
                {
                    var rem = totalPaidNow;
                    for (var ti = termList.Count - 1; ti >= 0 && rem > 0; ti--)
                    {
                        var term = termList[ti];
                        if (term.Balance <= 0) continue;
                        var apply = Math.Min(rem, term.Balance);
                        termList[ti] = term with
                        {
                            Paid = Math.Round(term.Paid + apply, 2),
                            Balance = Math.Max(0, Math.Round(term.Balance - apply, 2)),
                        };
                        rem = Math.Round(rem - apply, 2);
                    }
                }
            }

            var nextBalance = _previewStudentTuitions.TryGetValue(student.Id, out var refreshedTerms)
                ? Math.Round(refreshedTerms.Sum(t => t.Balance), 2)
                : Math.Max(0, Math.Round(student.Balance - tuitionDeducted, 2));
            _previewStudents[idx] = student with { Balance = nextBalance };

            var nextOrNum = !string.IsNullOrWhiteSpace(payload.ReferenceNumber) && payload.ReferenceNumber.StartsWith("OR", StringComparison.OrdinalIgnoreCase)
                ? payload.ReferenceNumber.Trim()
                : $"OR-{DateTime.Now:yyyy}-{4420 + _previewPayments.Count}";
            var txId = (600 + _previewPayments.Count).ToString(CultureInfo.InvariantCulture);
            var cashier = _session.User?.Name ?? "Cashier";
            var summaryDesc = !string.IsNullOrWhiteSpace(payload.Remarks)
                ? payload.Remarks!
                : string.Join(", ", lineItems.Select(l => l.Label));

            _previewPayments.Insert(0, new PaymentItemDto(
                Id: txId,
                StudentName: student.FullName,
                StudentId: student.StudentId,
                ReceiptNumber: nextOrNum,
                PaymentMethod: payload.PaymentMethod,
                Amount: totalPaidNow,
                Status: "Paid",
                PaidAt: $"Today · {DateTime.Now:h:mm tt}",
                CashierName: cashier,
                PrimaryCategoryLabel: lineItems.Count == 1 ? lineItems[0].Label : $"{lineItems.Count} Line Items",
                Description: summaryDesc));

            return ApiResult<RecordedPaymentDto>.Success(new RecordedPaymentDto(
                Id: txId,
                ReceiptNumber: nextOrNum,
                StudentName: student.FullName,
                StudentId: student.StudentId,
                Amount: totalPaidNow,
                PaymentMethod: payload.PaymentMethod,
                BalanceAfter: nextBalance,
                LineItems: lineItems));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<RecordedPaymentDto>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, "/api/v1/admin/records/payments");
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload, AdminWorkspaceJsonContext.Default.RecordPaymentRequest),
                Encoding.UTF8,
                "application/json");

            using var response = await _httpClient.SendAsync(request, ct);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var envelope = await JsonSerializer.DeserializeAsync(stream, AdminWorkspaceJsonContext.Default.RecordPaymentEnvelope, ct);

            if (response.IsSuccessStatusCode && envelope?.Data is not null)
            {
                return ApiResult<RecordedPaymentDto>.Success(envelope.Data, response.StatusCode);
            }

            return ApiResult<RecordedPaymentDto>.Failure(
                envelope?.Message ?? $"Payment posting failed (HTTP {(int)response.StatusCode}).",
                status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<RecordedPaymentDto>.Failure($"Could not record payment: {ex.Message}");
        }
    }

    private readonly List<NotificationItemDto> _previewNotifications =
    [
        new("notif-1", "enrollment", "New Enrollment Pending Verification", "Alicia Mercado (2024-0192) submitted a 1st Sem study load for verification.", "enrollment", "info", "/admin/enrollments", null, "5 mins ago"),
        new("notif-2", "finance", "Tuition Payment Request Submitted", "Miguel Santos (2024-0411) uploaded a GCash receipt for ₱5,000.00.", "payment", "warning", "/admin/finance", null, "18 mins ago"),
        new("notif-3", "hold", "Student Hold Requires Clearance", "Clara Reyes (2023-0884) has an unresolved library hold before cashier handoff.", "hold", "danger", "/admin/students", null, "42 mins ago"),
    ];

    public async Task<ApiResult<NotificationListEnvelope>> GetUnreadNotificationsAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var unread = _previewNotifications.Where(n => string.IsNullOrWhiteSpace(n.ReadAt)).ToList();
            return ApiResult<NotificationListEnvelope>.Success(new NotificationListEnvelope(
                Data: unread,
                Meta: new NotificationMetaDto(1, 1, 10, unread.Count, unread.Count)));
        }

        return await SendGetAsync(
            "/api/v1/notifications?status=unread&per_page=10",
            AdminWorkspaceJsonContext.Default.NotificationListEnvelope,
            ct);
    }

    public async Task<ApiResult<string>> MarkNotificationReadAsync(string id, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewNotifications.FindIndex(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _previewNotifications[idx] = _previewNotifications[idx] with { ReadAt = DateTimeOffset.UtcNow.ToString("O") };
            }
            return ApiResult<string>.Success("Marked as read.");
        }

        return await SendPostEmptyAsync($"/api/v1/notifications/{Uri.EscapeDataString(id)}/read", ct);
    }

    public async Task<ApiResult<string>> MarkAllNotificationsReadAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            for (var i = 0; i < _previewNotifications.Count; i++)
            {
                _previewNotifications[i] = _previewNotifications[i] with { ReadAt = now };
            }
            return ApiResult<string>.Success("All notifications marked as read.");
        }

        return await SendPostEmptyAsync("/api/v1/notifications/read-all", ct);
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
                : ApiResult<T>.Failure("Empty response from server.");
        }
        catch (Exception ex)
        {
            return ApiResult<T>.Failure(ex.Message);
        }
    }

    private async Task<ApiResult<string>> SendPostAsync<TPayload>(
        string relativePath,
        TPayload payload,
        JsonTypeInfo<TPayload> typeInfo,
        CancellationToken ct)
    {
        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<string>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, relativePath);
            request.Content = new StringContent(JsonSerializer.Serialize(payload, typeInfo), Encoding.UTF8, "application/json");
            using var response = await _httpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                var msg = TryExtractSuccessMessage(body, "Updated successfully.");
                return ApiResult<string>.Success(msg, response.StatusCode);
            }

            return ApiResult<string>.Failure(
                ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, $"Action failed (HTTP {(int)response.StatusCode})."),
                status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure(ApiErrorParser.DescribeTransportException(ex, "complete this action"));
        }
    }

    private async Task<ApiResult<string>> SendPostEmptyAsync(string relativePath, CancellationToken ct)
    {
        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<string>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, relativePath);
            using var response = await _httpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                var msg = TryExtractSuccessMessage(body, "Completed successfully.");
                return ApiResult<string>.Success(msg, response.StatusCode);
            }

            return ApiResult<string>.Failure(
                ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, $"Action failed (HTTP {(int)response.StatusCode})."),
                status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure(ApiErrorParser.DescribeTransportException(ex, "complete this action"));
        }
    }

    private static string TryExtractSuccessMessage(string? body, string fallback)
    {
        if (string.IsNullOrWhiteSpace(body)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("message", out var msg)
                && msg.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(msg.GetString()))
            {
                return msg.GetString()!;
            }
        }
        catch
        {
        }
        return fallback;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var uri = new Uri($"{_session.ActiveServer!.BaseUrl.TrimEnd('/')}{relativePath}");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        request.Headers.Add("X-KoAkademy-Client", "windows-desktop");

        if (_session.Context?.CurrentSchoolId is > 0)
        {
            request.Headers.Add("X-KoAkademy-School", _session.Context.CurrentSchoolId.Value.ToString());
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
