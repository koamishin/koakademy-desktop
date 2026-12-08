using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Api;

public sealed class StudentManagementService
{
    private readonly HttpClient _httpClient;
    private readonly AppSessionContext _session;

    // Rich stateful preview store so every Student Management workflow works seamlessly in Preview Mode too
    private readonly List<StudentDetailDto> _previewDetails;
    private readonly HashSet<string> _previewArchivedIds = new(StringComparer.OrdinalIgnoreCase);

    public StudentManagementService(HttpClient httpClient, AppSessionContext session)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
        _session = session;

        _previewDetails = BuildInitialPreviewData();
    }

    public async Task<ApiResult<StudentOptionsDto>> GetOptionsAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<StudentOptionsDto>.Success(new StudentOptionsDto(
                SuggestedStudentId: $"2026-{Random.Shared.Next(1000, 9999)}",
                Courses:
                [
                    new("1", "BSCS", "BS Computer Science"),
                    new("2", "BSIT", "BS Information Technology"),
                    new("3", "BSA", "BS Accountancy"),
                    new("4", "BSBA", "BS Business Administration"),
                ],
                Statuses:
                [
                    new("enrolled", "Enrolled"),
                    new("applicant", "Applicant"),
                    new("on_leave", "On Leave"),
                    new("graduated", "Graduated"),
                    new("withdrawn", "Withdrawn"),
                    new("dropped", "Dropped Out"),
                    new("transferred", "Transferred"),
                ],
                StudentTypes:
                [
                    new("college", "College Student"),
                    new("shs", "Senior High School Student"),
                    new("tesda", "TESDA Student"),
                ],
                HoldOffices:
                [
                    new("registrar", "Registrar"),
                    new("accounting", "Accounting / Finance"),
                    new("library", "Library"),
                    new("student_affairs", "Student Affairs"),
                ]));
        }

        var res = await SendGetAsync("/api/v1/admin/students/options", StudentManagementJsonContext.Default.StudentOptionsEnvelope, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<StudentOptionsDto>.Success(res.Data.Data)
            : ApiResult<StudentOptionsDto>.Failure(res.ErrorMessage ?? "Could not load student options.");
    }

    public async Task<ApiResult<List<StudentItemDto>>> GetStudentsAsync(
        string? query = null,
        string? status = null,
        string? courseId = null,
        string? clearance = null,
        string? archived = null,
        CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var rows = _previewDetails
                .Where(d => archived == "only" ? _previewArchivedIds.Contains(d.Id) : !_previewArchivedIds.Contains(d.Id))
                .Where(d => string.IsNullOrWhiteSpace(status) || status == "all" || string.Equals(d.StatusKey, status, StringComparison.OrdinalIgnoreCase))
                .Where(d => string.IsNullOrWhiteSpace(courseId) || courseId == "all" || d.CourseId == courseId)
                .Where(d => clearance switch
                {
                    "not_cleared" => !d.IsCleared || (d.ActiveHolds?.Count ?? 0) > 0,
                    "cleared" => d.IsCleared && (d.ActiveHolds?.Count ?? 0) == 0,
                    _ => true,
                })
                .Where(d => string.IsNullOrWhiteSpace(query) ||
                    d.FullName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    d.StudentId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    d.Program.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    d.Email.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(ToSummaryItem)
                .ToList();

            return ApiResult<List<StudentItemDto>>.Success(rows);
        }

        var qs = BuildQuery(
            ("q", query),
            ("status", status == "all" ? null : status),
            ("course_id", courseId == "all" ? null : courseId),
            ("clearance", clearance == "all" ? null : clearance),
            ("archived", archived),
            ("per_page", "50"));

        var res = await SendGetAsync($"/api/v1/admin/students{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopeStudentItemDto, ct);
        return res.IsSuccess
            ? ApiResult<List<StudentItemDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<StudentItemDto>>.Failure(res.ErrorMessage ?? "Could not load students.");
    }

    public async Task<ApiResult<StudentDetailDto>> GetStudentDetailAsync(string studentId, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var match = _previewDetails.FirstOrDefault(d => d.Id == studentId);
            return match is not null
                ? ApiResult<StudentDetailDto>.Success(match)
                : ApiResult<StudentDetailDto>.Failure("Student not found.");
        }

        var res = await SendGetAsync(
            $"/api/v1/admin/records/students/{Uri.EscapeDataString(studentId)}",
            StudentManagementJsonContext.Default.StudentDetailEnvelope,
            ct);

        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<StudentDetailDto>.Success(res.Data.Data)
            : ApiResult<StudentDetailDto>.Failure(res.ErrorMessage ?? "Could not load student profile.");
    }

    public async Task<ApiResult<string>> CreateStudentAsync(CreateStudentRequest req, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var nextId = (_previewDetails.Count + 1).ToString();
            var courseMap = new Dictionary<int, (string Code, string Title)>
            {
                [1] = ("BSCS", "BS Computer Science"),
                [2] = ("BSIT", "BS Information Technology"),
                [3] = ("BSA", "BS Accountancy"),
                [4] = ("BSBA", "BS Business Administration"),
            };
            var (code, title) = req.CourseId is int cid && courseMap.TryGetValue(cid, out var c) ? c : ("BSCS", "BS Computer Science");
            var fullName = string.Join(" ", new[] { req.FirstName, req.MiddleName, req.LastName, req.Suffix }.Where(s => !string.IsNullOrWhiteSpace(s)));

            _previewDetails.Insert(0, new StudentDetailDto(
                Id: nextId,
                StudentId: string.IsNullOrWhiteSpace(req.StudentId) ? $"2026-{Random.Shared.Next(1000, 9999)}" : req.StudentId,
                Lrn: req.Lrn ?? string.Empty,
                FirstName: req.FirstName,
                MiddleName: req.MiddleName ?? string.Empty,
                LastName: req.LastName,
                Suffix: req.Suffix ?? string.Empty,
                FullName: fullName,
                StudentType: req.StudentType,
                StudentTypeLabel: FormatTypeLabel(req.StudentType),
                CourseId: req.CourseId?.ToString() ?? "1",
                Program: code,
                ProgramTitle: title,
                AcademicYear: req.AcademicYear,
                YearLevel: FormatYearLabel(req.AcademicYear),
                StatusKey: req.Status,
                Status: FormatStatusLabel(req.Status),
                ScholarshipType: string.Empty,
                ScholarshipDetails: string.Empty,
                Remarks: req.Remarks ?? string.Empty,
                Email: req.Email ?? string.Empty,
                Phone: req.Phone ?? string.Empty,
                BirthDate: req.BirthDate ?? string.Empty,
                BirthDateLabel: req.BirthDate ?? string.Empty,
                Gender: req.Gender ?? "Male",
                CivilStatus: "Single",
                Nationality: "Filipino",
                Religion: string.Empty,
                Address: req.Address ?? string.Empty,
                EmergencyContactName: string.Empty,
                EmergencyContactPhone: string.Empty,
                EmergencyContactRelationship: string.Empty,
                FatherName: string.Empty,
                FatherContact: string.Empty,
                MotherName: string.Empty,
                MotherContact: string.Empty,
                GuardianName: string.Empty,
                GuardianRelationship: string.Empty,
                GuardianContact: string.Empty,
                SeniorHighSchool: string.Empty,
                CollegeSchool: string.Empty,
                LinkedUser: null,
                IsCleared: true,
                OverallTuition: 0,
                TotalPaid: 0,
                Balance: 0,
                CollectionPercent: 100,
                ActiveHolds: [],
                EnrolledClasses: [],
                RecentPayments: [],
                Documents: []));

            return ApiResult<string>.Success($"Created student record for {fullName}.");
        }

        return await SendMutationAsync(HttpMethod.Post, "/api/v1/admin/students", req, StudentManagementJsonContext.Default.CreateStudentRequest, ct);
    }

    public async Task<ApiResult<string>> UpdateStudentAsync(string id, UpdateStudentRequest req, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == id);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var first = req.FirstName ?? cur.FirstName;
            var middle = req.MiddleName ?? cur.MiddleName;
            var last = req.LastName ?? cur.LastName;
            var suffix = req.Suffix ?? cur.Suffix;
            var full = string.Join(" ", new[] { first, middle, last, suffix }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var year = req.AcademicYear ?? cur.AcademicYear;
            var statusKey = req.Status ?? cur.StatusKey;

            _previewDetails[idx] = cur with
            {
                StudentId = req.StudentId ?? cur.StudentId,
                Lrn = req.Lrn ?? cur.Lrn,
                FirstName = first,
                MiddleName = middle,
                LastName = last,
                Suffix = suffix,
                FullName = full,
                AcademicYear = year,
                YearLevel = FormatYearLabel(year),
                StatusKey = statusKey,
                Status = FormatStatusLabel(statusKey),
                Email = req.Email ?? cur.Email,
                Phone = req.Phone ?? cur.Phone,
                Gender = req.Gender ?? cur.Gender,
                Address = req.Address ?? cur.Address,
                EmergencyContactName = req.EmergencyContactName ?? cur.EmergencyContactName,
                EmergencyContactPhone = req.EmergencyContactPhone ?? cur.EmergencyContactPhone,
                EmergencyContactRelationship = req.EmergencyContactRelationship ?? cur.EmergencyContactRelationship,
                FatherName = req.FatherName ?? cur.FatherName,
                FatherContact = req.FatherContact ?? cur.FatherContact,
                MotherName = req.MotherName ?? cur.MotherName,
                MotherContact = req.MotherContact ?? cur.MotherContact,
                GuardianName = req.GuardianName ?? cur.GuardianName,
                GuardianContact = req.GuardianContact ?? cur.GuardianContact,
                SeniorHighSchool = req.SeniorHighSchool ?? cur.SeniorHighSchool,
                Remarks = req.Remarks ?? cur.Remarks,
            };

            return ApiResult<string>.Success($"Updated {full}.");
        }

        return await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/records/students/{Uri.EscapeDataString(id)}",
            req,
            StudentManagementJsonContext.Default.UpdateStudentRequest,
            ct);
    }

    public async Task<ApiResult<string>> ManageClearanceAsync(string id, bool isCleared, string? remarks = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == id);
            if (idx >= 0)
            {
                _previewDetails[idx] = _previewDetails[idx] with { IsCleared = isCleared };
            }
            return ApiResult<string>.Success(isCleared ? "Student marked as cleared." : "Student marked as not cleared.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(id)}/clearance",
            new ManageClearanceRequest(isCleared, remarks),
            StudentManagementJsonContext.Default.ManageClearanceRequest,
            ct);
    }

    public async Task<ApiResult<string>> UpdateStatusAsync(string id, string status, string? remarks = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == id);
            if (idx >= 0)
            {
                _previewDetails[idx] = _previewDetails[idx] with
                {
                    StatusKey = status,
                    Status = FormatStatusLabel(status),
                    Remarks = remarks ?? _previewDetails[idx].Remarks,
                };
            }
            return ApiResult<string>.Success($"Status updated to {FormatStatusLabel(status)}.");
        }

        return await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/students/{Uri.EscapeDataString(id)}/status",
            new UpdateStudentStatusRequest(status, remarks),
            StudentManagementJsonContext.Default.UpdateStudentStatusRequest,
            ct);
    }

    public async Task<ApiResult<string>> PlaceHoldAsync(string studentId, string title, string office, string severity, string? reason, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                var holds = new List<StudentHoldDetailDto>(_previewDetails[idx].ActiveHolds ?? [])
                {
                    new($"HOLD-{Random.Shared.Next(100, 999)}", title, office, severity, reason),
                };
                _previewDetails[idx] = _previewDetails[idx] with { ActiveHolds = holds, IsCleared = false };
            }
            return ApiResult<string>.Success("Hold placed on student.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/holds",
            new PlaceHoldRequest(title, office, severity, reason),
            StudentManagementJsonContext.Default.PlaceHoldRequest,
            ct);
    }

    public async Task<ApiResult<string>> ReleaseHoldAsync(string studentId, string holdId, string? note = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                var remaining = (_previewDetails[idx].ActiveHolds ?? []).Where(h => h.Id != holdId).ToList();
                _previewDetails[idx] = _previewDetails[idx] with { ActiveHolds = remaining };
            }
            return ApiResult<string>.Success("Student hold released.");
        }

        var numericHoldId = holdId.Replace("HOLD-", "", StringComparison.OrdinalIgnoreCase);
        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/records/holds/{Uri.EscapeDataString(numericHoldId)}/release",
            new ReleaseHoldRequest(note),
            StudentManagementJsonContext.Default.ReleaseHoldRequest,
            ct);
    }

    public async Task<ApiResult<string>> DecideDocumentAsync(string studentId, string docId, string decision, string? reason = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                var docs = (_previewDetails[idx].Documents ?? [])
                    .Select(d => d.Id == docId ? d with { Status = decision } : d)
                    .ToList();
                _previewDetails[idx] = _previewDetails[idx] with { Documents = docs };
            }
            return ApiResult<string>.Success(decision == "verified" ? "Document verified." : "Document returned.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/records/documents/{Uri.EscapeDataString(docId)}/decide",
            new DecideDocumentRequest(decision, reason),
            StudentManagementJsonContext.Default.DecideDocumentRequest,
            ct);
    }

    public async Task<ApiResult<string>> ProvisionPortalAccountAsync(string studentId, string? email = null, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                var cur = _previewDetails[idx];
                var resolvedEmail = string.IsNullOrWhiteSpace(email) ? cur.Email : email.Trim();
                if (string.IsNullOrWhiteSpace(resolvedEmail))
                {
                    return ApiResult<string>.Failure("Add an email address to this student first.");
                }

                _previewDetails[idx] = cur with
                {
                    Email = resolvedEmail,
                    LinkedUser = new StudentLinkedUserDto("99", cur.FullName, resolvedEmail, "Student", false, true),
                };
            }
            return ApiResult<string>.Success("Student portal account provisioned.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/portal-account",
            new ProvisionPortalAccountRequest(email),
            StudentManagementJsonContext.Default.ProvisionPortalAccountRequest,
            ct);
    }

    public async Task<ApiResult<string>> ArchiveStudentAsync(string studentId, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            _previewArchivedIds.Add(studentId);
            return ApiResult<string>.Success("Student archived.");
        }

        return await SendEmptyMutationAsync(HttpMethod.Delete, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}", ct);
    }

    public async Task<ApiResult<string>> RestoreStudentAsync(string studentId, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            _previewArchivedIds.Remove(studentId);
            return ApiResult<string>.Success("Student restored.");
        }

        return await SendEmptyMutationAsync(HttpMethod.Post, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/restore", ct);
    }

    public async Task<ApiResult<string>> RunBulkActionAsync(
        List<int> studentIds,
        string action,
        string? status = null,
        string? remarks = null,
        CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            var idSet = studentIds.Select(i => i.ToString()).ToHashSet();
            for (var i = 0; i < _previewDetails.Count; i++)
            {
                if (!idSet.Contains(_previewDetails[i].Id))
                {
                    continue;
                }

                if (action == "clear")
                {
                    _previewDetails[i] = _previewDetails[i] with { IsCleared = true };
                }
                else if (action == "unclear")
                {
                    _previewDetails[i] = _previewDetails[i] with { IsCleared = false };
                }
                else if (action == "promote" && _previewDetails[i].AcademicYear < 5)
                {
                    var nextYear = _previewDetails[i].AcademicYear + 1;
                    _previewDetails[i] = _previewDetails[i] with { AcademicYear = nextYear, YearLevel = FormatYearLabel(nextYear) };
                }
                else if (action == "update_status" && !string.IsNullOrWhiteSpace(status))
                {
                    _previewDetails[i] = _previewDetails[i] with { StatusKey = status, Status = FormatStatusLabel(status) };
                }
                else if (action == "archive")
                {
                    _previewArchivedIds.Add(_previewDetails[i].Id);
                }
                else if (action == "restore")
                {
                    _previewArchivedIds.Remove(_previewDetails[i].Id);
                }
            }

            return ApiResult<string>.Success($"Updated {studentIds.Count} student(s).");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            "/api/v1/admin/students/bulk-action",
            new BulkStudentActionRequest(studentIds, action, status, remarks),
            StudentManagementJsonContext.Default.BulkStudentActionRequest,
            ct);
    }

    private static StudentItemDto ToSummaryItem(StudentDetailDto d) =>
        new(
            Id: d.Id,
            StudentId: d.StudentId,
            FullName: d.FullName,
            Email: d.Email,
            Phone: d.Phone,
            YearLevel: d.YearLevel,
            Program: d.Program,
            ProgramTitle: d.ProgramTitle,
            Status: d.Status,
            OverallTuition: d.OverallTuition,
            Balance: d.Balance,
            IsCleared: d.IsCleared,
            ActiveHoldsCount: d.ActiveHolds?.Count ?? 0,
            ActiveHolds: d.ActiveHolds?.Select(h => new StudentHoldItemDto(h.Id, h.Title, h.Office, h.Severity)).ToList());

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
                return ApiResult<T>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var data = await JsonSerializer.DeserializeAsync(stream, typeInfo, ct);
            return data is not null ? ApiResult<T>.Success(data, response.StatusCode) : ApiResult<T>.Failure("Empty response.");
        }
        catch (Exception ex)
        {
            return ApiResult<T>.Failure(ex.Message);
        }
    }

    private async Task<ApiResult<string>> SendMutationAsync<TPayload>(
        HttpMethod method,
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
            using var request = CreateRequest(method, relativePath);
            request.Content = new StringContent(JsonSerializer.Serialize(payload, typeInfo), Encoding.UTF8, "application/json");
            using var response = await _httpClient.SendAsync(request, ct);
            var message = await ReadMessageAsync(response, ct);
            return response.IsSuccessStatusCode
                ? ApiResult<string>.Success(message)
                : ApiResult<string>.Failure(message, status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure(ex.Message);
        }
    }

    private async Task<ApiResult<string>> SendEmptyMutationAsync(HttpMethod method, string relativePath, CancellationToken ct)
    {
        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<string>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(method, relativePath);
            using var response = await _httpClient.SendAsync(request, ct);
            var message = await ReadMessageAsync(response, ct);
            return response.IsSuccessStatusCode
                ? ApiResult<string>.Success(message)
                : ApiResult<string>.Failure(message, status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure(ex.Message);
        }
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

    private static async Task<string> ReadMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(body))
            {
                var parsed = JsonSerializer.Deserialize(body, StudentManagementJsonContext.Default.SimpleMessageResponse);
                if (!string.IsNullOrWhiteSpace(parsed?.Message))
                {
                    return parsed.Message;
                }
            }
        }
        catch
        {
        }

        return response.IsSuccessStatusCode ? "Saved successfully." : $"Request failed (HTTP {(int)response.StatusCode}).";
    }

    private static string BuildQuery(params (string Key, string? Value)[] parameters)
    {
        var parts = parameters
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!.Trim())}")
            .ToList();

        return parts.Count == 0 ? string.Empty : "?" + string.Join("&", parts);
    }

    private static string FormatYearLabel(int year) => year switch
    {
        1 => "1st Year",
        2 => "2nd Year",
        3 => "3rd Year",
        4 => "4th Year",
        5 => "5th Year",
        11 => "Grade 11",
        12 => "Grade 12",
        _ => $"Year {year}",
    };

    private static string FormatStatusLabel(string status) => status.ToLowerInvariant() switch
    {
        "enrolled" => "Enrolled",
        "applicant" => "Applicant",
        "on_leave" => "On Leave",
        "withdrawn" => "Withdrawn",
        "dropped" => "Dropped Out",
        "graduated" => "Graduated",
        "transferred" => "Transferred",
        _ => status,
    };

    private static string FormatTypeLabel(string type) => type.ToLowerInvariant() switch
    {
        "shs" => "Senior High School",
        "tesda" => "TESDA",
        "dhrt" => "DHRT",
        _ => "College Student",
    };

    private static List<StudentDetailDto> BuildInitialPreviewData() =>
    [
        new(
            Id: "1", StudentId: "2024-0192", Lrn: "109283746512", FirstName: "Alicia", MiddleName: "Gomez", LastName: "Mercado", Suffix: "",
            FullName: "Alicia Mercado", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "1", Program: "BSCS", ProgramTitle: "BS Computer Science", AcademicYear: 3, YearLevel: "3rd Year",
            StatusKey: "enrolled", Status: "Enrolled", ScholarshipType: "Dean's Lister", ScholarshipDetails: "25% tuition discount",
            Remarks: "Regular academic load", Email: "alicia.mercado@school.edu", Phone: "0917-555-0142",
            BirthDate: "2004-06-14", BirthDateLabel: "Jun 14, 2004", Gender: "Female", CivilStatus: "Single", Nationality: "Filipino", Religion: "Catholic",
            Address: "42 Mabini St, Baguio City", EmergencyContactName: "Elena Mercado", EmergencyContactPhone: "0917-555-0901", EmergencyContactRelationship: "Mother",
            FatherName: "Ramon Mercado", FatherContact: "0917-555-0900", MotherName: "Elena Mercado", MotherContact: "0917-555-0901",
            GuardianName: "Elena Mercado", GuardianRelationship: "Mother", GuardianContact: "0917-555-0901",
            SeniorHighSchool: "Baguio City National High School", CollegeSchool: "",
            LinkedUser: new("41", "Alicia Mercado", "alicia.mercado@school.edu", "Student", false, true),
            IsCleared: true, OverallTuition: 34500, TotalPaid: 22050, Balance: 12450, CollectionPercent: 64,
            ActiveHolds: [],
            EnrolledClasses:
            [
                new("201", "CS 301", "Software Engineering", "BSCS-3A", "Prof. Rafael Navarro", "Mon/Wed 9:00 AM–10:30 AM"),
                new("205", "CS 304", "Database Systems", "BSCS-3A", "Dr. Marco Aquino", "Tue/Thu 10:30 AM–12:00 PM"),
                new("209", "GE 108", "Ethics", "BSCS-3A", "Prof. Liza Soriano", "Fri 1:00 PM–4:00 PM"),
            ],
            RecentPayments:
            [
                new("503", "OR-2025-4412", 22050, "Bank Transfer", "Nov 18, 2025"),
            ],
            Documents:
            [
                new("901", "Form 138 / Report Card", "verified"),
                new("902", "PSA Birth Certificate", "pending_review"),
            ]),
        new(
            Id: "2", StudentId: "2024-0411", Lrn: "109283746888", FirstName: "Miguel", MiddleName: "Reyes", LastName: "Santos", Suffix: "",
            FullName: "Miguel Santos", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "2", Program: "BSIT", ProgramTitle: "BS Information Technology", AcademicYear: 1, YearLevel: "1st Year",
            StatusKey: "enrolled", Status: "Enrolled", ScholarshipType: "", ScholarshipDetails: "",
            Remarks: "", Email: "miguel.santos@school.edu", Phone: "0917-555-0198",
            BirthDate: "2006-03-22", BirthDateLabel: "Mar 22, 2006", Gender: "Male", CivilStatus: "Single", Nationality: "Filipino", Religion: "Catholic",
            Address: "18 Session Rd, Baguio City", EmergencyContactName: "Carlos Santos", EmergencyContactPhone: "0917-555-0811", EmergencyContactRelationship: "Father",
            FatherName: "Carlos Santos", FatherContact: "0917-555-0811", MotherName: "Lorna Santos", MotherContact: "0917-555-0812",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "Saint Louis Laboratory High School", CollegeSchool: "",
            LinkedUser: null,
            IsCleared: true, OverallTuition: 31200, TotalPaid: 31200, Balance: 0, CollectionPercent: 100,
            ActiveHolds: [],
            EnrolledClasses:
            [
                new("202", "IT 102", "Computer Programming 1", "BSIT-1B", "Prof. Andrea Bautista", "Tue/Thu 1:00 PM–2:30 PM"),
            ],
            RecentPayments:
            [
                new("501", "OR-2025-4418", 15600, "GCash", "Today"),
                new("490", "OR-2025-4102", 15600, "Cash", "Oct 12, 2025"),
            ],
            Documents:
            [
                new("905", "Good Moral Certificate", "verified"),
            ]),
        new(
            Id: "3", StudentId: "2023-0884", Lrn: "109283749012", FirstName: "Clara", MiddleName: "Diaz", LastName: "Reyes", Suffix: "",
            FullName: "Clara Reyes", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "3", Program: "BSA", ProgramTitle: "BS Accountancy", AcademicYear: 2, YearLevel: "2nd Year",
            StatusKey: "enrolled", Status: "Enrolled", ScholarshipType: "", ScholarshipDetails: "",
            Remarks: "Follow up on overdue library fine", Email: "clara.reyes@school.edu", Phone: "0918-555-0231",
            BirthDate: "2005-09-08", BirthDateLabel: "Sep 8, 2005", Gender: "Female", CivilStatus: "Single", Nationality: "Filipino", Religion: "Catholic",
            Address: "92 Bonifacio St, La Trinidad", EmergencyContactName: "Marites Reyes", EmergencyContactPhone: "0918-555-0992", EmergencyContactRelationship: "Mother",
            FatherName: "Jose Reyes", FatherContact: "", MotherName: "Marites Reyes", MotherContact: "0918-555-0992",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "Benguet National High School", CollegeSchool: "",
            LinkedUser: new("43", "Clara Reyes", "clara.reyes@school.edu", "Student", false, true),
            IsCleared: false, OverallTuition: 36800, TotalPaid: 18400, Balance: 18400, CollectionPercent: 50,
            ActiveHolds:
            [
                new("HOLD-14", "Unsettled library balance", "Library", "blocking", "2 unreturned accounting textbooks"),
            ],
            EnrolledClasses:
            [
                new("203", "ACC 201", "Intermediate Accounting", "BSA-2A", "Prof. Liza Soriano", "Mon/Wed 1:30 PM–3:00 PM"),
            ],
            RecentPayments:
            [
                new("498", "OR-2025-4201", 18400, "Cash", "Sep 15, 2025"),
            ],
            Documents:
            [
                new("910", "Transfer Credentials", "pending_review"),
            ]),
        new(
            Id: "4", StudentId: "2022-0519", Lrn: "109283741102", FirstName: "Daniel", MiddleName: "Cruz", LastName: "Mendoza", Suffix: "",
            FullName: "Daniel Mendoza", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "1", Program: "BSCS", ProgramTitle: "BS Computer Science", AcademicYear: 4, YearLevel: "4th Year",
            StatusKey: "enrolled", Status: "Enrolled", ScholarshipType: "Academic Scholar", ScholarshipDetails: "50% grant",
            Remarks: "Graduating candidate", Email: "daniel.mendoza@school.edu", Phone: "0917-555-0315",
            BirthDate: "2003-11-30", BirthDateLabel: "Nov 30, 2003", Gender: "Male", CivilStatus: "Single", Nationality: "Filipino", Religion: "Christian",
            Address: "7 Marcos Highway, Baguio City", EmergencyContactName: "Arturo Mendoza", EmergencyContactPhone: "0917-555-0310", EmergencyContactRelationship: "Father",
            FatherName: "Arturo Mendoza", FatherContact: "0917-555-0310", MotherName: "Grace Mendoza", MotherContact: "",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "University of Baguio Science High", CollegeSchool: "",
            LinkedUser: new("44", "Daniel Mendoza", "daniel.mendoza@school.edu", "Student", false, true),
            IsCleared: true, OverallTuition: 29400, TotalPaid: 25200, Balance: 4200, CollectionPercent: 86,
            ActiveHolds: [],
            EnrolledClasses:
            [
                new("204", "CS 402", "Artificial Intelligence", "BSCS-4A", "Dr. Marco Aquino", "Fri 8:00 AM–11:00 AM"),
            ],
            RecentPayments:
            [
                new("502", "OR-2025-4417", 8500, "Cash", "Today"),
            ],
            Documents: []),
    ];
}
