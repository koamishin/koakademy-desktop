using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Search;

namespace KoAkademyDesktop.Services.Api;

public sealed class StudentManagementService
{
    public static readonly string[] DocumentRejectionPresets =
    [
        "Blurry or unreadable scan — please upload a clearer copy.",
        "Wrong document uploaded for this slot.",
        "Document is cut off or missing required pages.",
        "Missing official school seal, registrar signature, or dry stamp.",
        "Name or date on document does not match student record.",
    ];

    public static readonly string[] DynamicDocumentPresetTypes =
    [
        "Medical Certificate",
        "Scholarship Award Letter",
        "Parental Consent",
        "Affidavit / Undertaking",
        "NBI / Police Clearance",
        "Marriage Certificate",
        "Other",
    ];

    private readonly HttpClient _httpClient;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _cacheStore;
    private readonly GlobalQuickSearchService? _quickSearch;
    private readonly string _localStorageDir;

    // Shared across Transient HttpClient lifetimes so endpoint discovery & TTL caches survive page switches.
    private static readonly ConcurrentDictionary<string, bool> SupportsOptionsByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SupportsDossierEndpointByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SupportsDocumentsHubEndpointByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SupportsDuplicatesEndpointByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (StudentOptionsDto Data, DateTimeOffset ExpiresAt)> OptionsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (StudentDirectoryWorkspaceDto Data, DateTimeOffset ExpiresAt)> DirectoryCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (StudentDetailDto Data, DateTimeOffset ExpiresAt)> DetailCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (List<StudentEnrolledClassDto> Classes, DateTimeOffset ExpiresAt)> TermScheduleCache = new(StringComparer.OrdinalIgnoreCase);

    public static string MapSlotKeyToBackendDocumentType(string slotKey) => (slotKey ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "psa_birth_cert" or "psa" or "birth_cert" or "birth_certificate" => "birth_certificate",
        "good_moral" or "good_moral_cert" => "good_moral_cert",
        "form_138" => "form_138",
        "form_137" => "form_137",
        "picture_1x1" or "id_photo" => "picture_1x1",
        "transfer_credentials" or "tor" or "honorable_dismissal" => "transfer_credentials",
        "transcript_records" => "transcript_records",
        var other => other,
    };

    public static string BuildFixedDocumentPreviewUrl(string studentId, string slotKey, bool preview = true)
    {
        var docType = MapSlotKeyToBackendDocumentType(slotKey);
        var suffix = preview ? "?preview=1" : string.Empty;
        return $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/documents/fixed/{Uri.EscapeDataString(docType)}/file{suffix}";
    }

    private static readonly TimeSpan OptionsTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DirectoryTtl = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan DetailTtl = TimeSpan.FromSeconds(60);

    // Lazily allocated stateful preview store so live production mode pays zero constructor allocation cost.
    private List<StudentDetailDto>? _previewDetailsStorage;
    private HashSet<string>? _previewArchivedIdsStorage;

    private List<StudentDetailDto> _previewDetails => _previewDetailsStorage ??= BuildInitialPreviewData();
    private HashSet<string> _previewArchivedIds => _previewArchivedIdsStorage ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "7" };

    public StudentManagementService(
        HttpClient httpClient,
        AppSessionContext session,
        LocalResilienceStore cacheStore,
        GlobalQuickSearchService? quickSearch = null)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(25);
        _session = session;
        _cacheStore = cacheStore;
        _quickSearch = quickSearch;
        _localStorageDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoAkademyDesktop");
    }

    private bool IsOfflinePreview =>
        _session.IsDemoPreview
        || _session.ActiveServer is null
        || string.IsNullOrWhiteSpace(_session.AccessToken);

    private string HostKey => _session.ActiveServer?.BaseUrl.TrimEnd('/') ?? "preview";
    private string ScopeKey => OfflineAccountScope.Capture(_session)?.Key ?? "preview";

    internal static string StudentSnapshotKey(OfflineAccountScope scope, string studentId) =>
        $"student_{scope.Key[..24]}_{OfflineAccountScope.Hash(studentId)[..24]}";

    internal static void InvalidateSyncedStudent(OfflineAccountScope scope, string studentId)
    {
        DetailCache.TryRemove($"{scope.Key}|detail|{studentId}", out _);
        DetailCache.TryRemove($"{scope.Key}|detail-lite|{studentId}", out _);
        var prefix = $"{scope.Key}|";
        foreach (var key in DirectoryCache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal)) DirectoryCache.TryRemove(key, out _);
        }
    }

    public static void InvalidateAllDetailCaches()
    {
        DetailCache.Clear();
    }

    public void InvalidateCaches(bool includeOptions = false)
    {
        var prefix = $"{ScopeKey}|";
        foreach (var k in DirectoryCache.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) DirectoryCache.TryRemove(k, out _);
        }
        foreach (var k in DetailCache.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) DetailCache.TryRemove(k, out _);
        }
        foreach (var k in TermScheduleCache.Keys)
        {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) TermScheduleCache.TryRemove(k, out _);
        }
        _quickSearch?.NotifyDataMutated();
        if (includeOptions)
        {
            OptionsCache.TryRemove(ScopeKey, out _);
        }
    }

    public bool TryGetCachedDirectoryWorkspace(
        out StudentDirectoryWorkspaceDto? workspace,
        string? query = null,
        string triage = "all",
        string? status = null,
        string? courseId = null,
        string? studentType = null,
        string? yearLevel = null,
        string? clearance = null,
        string? currentEnrollment = null,
        string? scholarshipType = null,
        string? isIndigenous = null,
        string sort = "created_at",
        string direction = "desc",
        int page = 1,
        int perPage = 20)
    {
        workspace = null;
        if (IsOfflinePreview) return false;
        var key = BuildDirectoryCacheKey(query, triage, status, courseId, studentType, yearLevel, clearance, currentEnrollment, scholarshipType, isIndigenous, sort, direction, page, perPage);
        if (DirectoryCache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
        {
            workspace = entry.Data;
            return true;
        }
        return false;
    }

    public bool TryGetCachedStudentDetail(string studentId, out StudentDetailDto? detail, bool allowLightweight = false)
    {
        detail = null;
        if (IsOfflinePreview || string.IsNullOrWhiteSpace(studentId)) return false;
        var key = $"{ScopeKey}|detail|{studentId}";
        if (DetailCache.TryGetValue(key, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
        {
            detail = entry.Data;
            return true;
        }
        if (allowLightweight)
        {
            var liteKey = $"{ScopeKey}|detail-lite|{studentId}";
            if (DetailCache.TryGetValue(liteKey, out var liteEntry) && liteEntry.ExpiresAt > DateTimeOffset.UtcNow)
            {
                detail = liteEntry.Data;
                return true;
            }
        }
        return false;
    }

    private string BuildDirectoryCacheKey(
        string? query, string triage, string? status, string? courseId, string? studentType,
        string? yearLevel, string? clearance, string? currentEnrollment, string? scholarshipType,
        string? isIndigenous, string sort, string direction, int page, int perPage) =>
        $"{ScopeKey}|dir|{(query ?? string.Empty).Trim().ToLowerInvariant()}|{triage}|{status ?? "all"}|{courseId ?? "all"}|{studentType ?? "all"}|{yearLevel ?? "all"}|{clearance ?? "all"}|{currentEnrollment ?? "all"}|{scholarshipType ?? "all"}|{isIndigenous ?? "all"}|{sort}|{direction}|{page}|{perPage}";

    // ========================================================================
    // Options, Saved Views & Local Intake Draft
    // ========================================================================

    public async Task<ApiResult<StudentOptionsDto>> GetOptionsAsync(CancellationToken ct = default, bool bypassCache = false)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<StudentOptionsDto>.Success(BuildPreviewOptions());
        }

        if (!bypassCache && OptionsCache.TryGetValue(ScopeKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<StudentOptionsDto>.Success(cached.Data);
        }

        if (SupportsOptionsByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            var fallback = EnrichOptionsDefaults(new StudentOptionsDto(null, null, null, null, null));
            OptionsCache[ScopeKey] = (fallback, DateTimeOffset.UtcNow.Add(OptionsTtl));
            return ApiResult<StudentOptionsDto>.Success(fallback);
        }

        var scope = OfflineAccountScope.Capture(_session);
        var res = await SendGetAsync("/api/v1/admin/students/options", StudentManagementJsonContext.Default.StudentOptionsEnvelope, ct);
        if (scope != OfflineAccountScope.Capture(_session))
            return ApiResult<StudentOptionsDto>.Failure("The account or campus changed while loading student options.");

        var snapshotKey = $"student_options_{scope?.Key[..24]}";
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsOptionsByHost[HostKey] = true;
            var enriched = EnrichOptionsDefaults(res.Data.Data);
            OptionsCache[ScopeKey] = (enriched, DateTimeOffset.UtcNow.Add(OptionsTtl));
            if (scope is not null)
            {
                var saveScope = scope;
                var saveKey = snapshotKey;
                var savePayload = enriched;
                _ = Task.Run(() => _cacheStore.SaveCacheAsync(saveScope.ProfileId, saveKey, savePayload, StudentManagementJsonContext.Default.StudentOptionsDto, requireEncryption: true));
            }
            return ApiResult<StudentOptionsDto>.Success(enriched);
        }

        if (scope is not null && IsOfflineReadFailure(res) && !ct.IsCancellationRequested)
        {
            MarkStudentReadsOffline();
            var (options, _) = await _cacheStore.TryLoadCacheAsync(scope.ProfileId, snapshotKey, StudentManagementJsonContext.Default.StudentOptionsDto, ct);
            if (options is not null && scope == OfflineAccountScope.Capture(_session))
                return ApiResult<StudentOptionsDto>.Success(options);
        }

        if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            SupportsOptionsByHost[HostKey] = false;
            var fallback = EnrichOptionsDefaults(new StudentOptionsDto(null, null, null, null, null));
            OptionsCache[ScopeKey] = (fallback, DateTimeOffset.UtcNow.Add(OptionsTtl));
            return ApiResult<StudentOptionsDto>.Success(fallback);
        }

        return ApiResult<StudentOptionsDto>.Failure(res.ErrorMessage ?? "Could not load student options.");
    }

    public async Task<string> GenerateStudentIdAsync(string studentType = "college", CancellationToken ct = default)
    {
        var prefix = studentType.Equals("shs", StringComparison.OrdinalIgnoreCase)
            ? $"SHS-{DateTime.Now:yyyy}"
            : DateTime.Now.Year.ToString(CultureInfo.InvariantCulture);

        if (IsOfflinePreview)
        {
            return $"{prefix}-{Random.Shared.Next(1000, 9999)}";
        }

        // KoAkademy returns `suggested_student_id` from GET /api/v1/admin/students/options?student_type=...
        if (!SupportsOptionsByHost.TryGetValue(HostKey, out var supportsOpts) || supportsOpts)
        {
            var res = await SendGetAsync(
                $"/api/v1/admin/students/options?student_type={Uri.EscapeDataString(studentType)}",
                StudentManagementJsonContext.Default.StudentOptionsEnvelope,
                ct);
            if (res.IsSuccess && !string.IsNullOrWhiteSpace(res.Data?.Data?.SuggestedStudentId))
            {
                return res.Data.Data.SuggestedStudentId;
            }
        }

        return $"{prefix}-{Random.Shared.Next(1000, 9999)}";
    }

    public List<StudentSavedViewDto> LoadSavedViews()
    {
        try
        {
            var path = Path.Combine(_localStorageDir, "student_saved_views.json");
            if (!File.Exists(path))
            {
                return [];
            }

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, StudentManagementJsonContext.Default.ListStudentSavedViewDto) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public void SaveSavedViews(List<StudentSavedViewDto> views)
    {
        try
        {
            Directory.CreateDirectory(_localStorageDir);
            var path = Path.Combine(_localStorageDir, "student_saved_views.json");
            var json = JsonSerializer.Serialize(views.Take(6).ToList(), StudentManagementJsonContext.Default.ListStudentSavedViewDto);
            File.WriteAllText(path, json);
        }
        catch
        {
        }
    }

    public StudentDraftStorageModel? TryLoadIntakeDraft()
    {
        try
        {
            var path = Path.Combine(_localStorageDir, "student_intake_draft.json");
            if (!File.Exists(path))
            {
                return null;
            }

            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize(json, StudentManagementJsonContext.Default.StudentDraftStorageModel);
        }
        catch
        {
            return null;
        }
    }

    public void SaveIntakeDraft(CreateStudentRequest payload)
    {
        try
        {
            Directory.CreateDirectory(_localStorageDir);
            var path = Path.Combine(_localStorageDir, "student_intake_draft.json");
            var model = new StudentDraftStorageModel(DateTimeOffset.Now, payload);
            var json = JsonSerializer.Serialize(model, StudentManagementJsonContext.Default.StudentDraftStorageModel);
            File.WriteAllText(path, json);
        }
        catch
        {
        }
    }

    public void ClearIntakeDraft()
    {
        try
        {
            var path = Path.Combine(_localStorageDir, "student_intake_draft.json");
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    // ========================================================================
    // Directory Workspace (7 Triage Queues, Filters, Sort, Pagination)
    // ========================================================================

    public async Task<ApiResult<StudentDirectoryWorkspaceDto>> GetDirectoryWorkspaceAsync(
        string? query = null,
        string triage = "all",
        string? status = null,
        string? courseId = null,
        string? studentType = null,
        string? yearLevel = null,
        string? clearance = null,
        string? currentEnrollment = null,
        string? scholarshipType = null,
        string? isIndigenous = null,
        string sort = "created_at",
        string direction = "desc",
        int page = 1,
        int perPage = 20,
        CancellationToken ct = default,
        bool bypassCache = false)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<StudentDirectoryWorkspaceDto>.Success(
                BuildPreviewDirectoryWorkspace(
                    query, triage, status, courseId, studentType, yearLevel,
                    clearance, currentEnrollment, scholarshipType, isIndigenous,
                    sort, direction, page, perPage));
        }

        var scope = OfflineAccountScope.Capture(_session);
        var cacheKey = BuildDirectoryCacheKey(query, triage, status, courseId, studentType, yearLevel, clearance, currentEnrollment, scholarshipType, isIndigenous, sort, direction, page, perPage);
        if (!bypassCache && DirectoryCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<StudentDirectoryWorkspaceDto>.Success(cached.Data);
        }

        var qs = BuildQuery(
            ("q", query),
            ("search", query),
            ("triage", triage == "all" ? null : triage),
            ("trashed", triage == "trashed" ? "trashed" : null),
            ("archived", triage == "trashed" ? "only" : null),
            ("status", status == "all" ? null : status),
            ("course_id", courseId == "all" ? null : courseId),
            ("type", studentType == "all" ? null : studentType),
            ("year_level", yearLevel == "all" ? null : yearLevel),
            ("clearance", clearance == "all" ? null : clearance),
            ("current_enrollment", currentEnrollment == "all" ? null : currentEnrollment),
            ("scholarship_type", scholarshipType == "all" ? null : scholarshipType),
            ("is_indigenous_person", isIndigenous == "all" ? null : isIndigenous),
            ("sort", sort),
            ("direction", direction),
            ("page", Math.Max(1, page).ToString(CultureInfo.InvariantCulture)),
            ("per_page", Math.Clamp(perPage, 10, 100).ToString(CultureInfo.InvariantCulture)));

        // Direct call to KoAkademy's GET /api/v1/admin/students endpoint (zero 404/405 probe penalty)
        var legacy = await SendGetAsync($"/api/v1/admin/students{qs}", AdminWorkspaceJsonContext.Default.ListEnvelopeStudentItemDto, ct);
        if (ct.IsCancellationRequested || scope != OfflineAccountScope.Capture(_session))
        {
            return ApiResult<StudentDirectoryWorkspaceDto>.Failure("Cancelled.");
        }

        List<StudentItemDto>? rawStudents = null;
        PaginationMetaDto? rawMeta = null;
        var appliedServerQuery = false;
        var directorySnapshotKey = $"student_directory_{scope?.Key[..24]}";
        var canUseDirectorySnapshot = scope is not null && triage == "all";

        if (legacy.IsSuccess)
        {
            rawStudents = legacy.Data?.Data ?? [];
            rawMeta = legacy.Data?.Meta;
            appliedServerQuery = true;

            if (canUseDirectorySnapshot && string.IsNullOrWhiteSpace(query) && page == 1
                && new[] { status, courseId, studentType, yearLevel, clearance, currentEnrollment, scholarshipType, isIndigenous }
                    .All(value => string.IsNullOrEmpty(value) || value == "all"))
            {
                var saveScope = scope!;
                var saveKey = directorySnapshotKey;
                var savePayload = rawStudents;
                _ = Task.Run(() => _cacheStore.SaveCacheAsync(saveScope.ProfileId, saveKey, savePayload, AdminWorkspaceJsonContext.Default.ListStudentItemDto, requireEncryption: true));
            }
        }
        else if (canUseDirectorySnapshot && IsOfflineReadFailure(legacy))
        {
            MarkStudentReadsOffline();
            var (diskCached, cachedAt) = await _cacheStore.TryLoadCacheAsync(scope!.ProfileId, directorySnapshotKey, AdminWorkspaceJsonContext.Default.ListStudentItemDto, ct);
            if (scope != OfflineAccountScope.Capture(_session))
                return ApiResult<StudentDirectoryWorkspaceDto>.Failure("The account or campus changed while loading students.");
            if (diskCached is not null)
            {
                rawStudents = diskCached;
                _session.ConnectionState = ConnectionState.Offline;
                _session.StatusMessage = cachedAt.HasValue
                    ? $"Showing offline cache from {cachedAt.Value.LocalDateTime:h:mm tt} — server unreachable."
                    : "Showing offline cached students — server unreachable.";
            }
        }

        if (rawStudents is null)
        {
            return ApiResult<StudentDirectoryWorkspaceDto>.Failure(legacy.ErrorMessage ?? "Could not load students.", status: legacy.StatusCode);
        }

        var items = rawStudents.Select(s => FromLegacyItem(s, triage == "trashed")).ToList();
        // When the server already filtered by `q`, do not re-filter by query client-side (avoids dropping matches on LRN, middle name, phone, or course title).
        var filtered = ApplyClientSideDirectoryFilters(
            items,
            appliedServerQuery ? null : query,
            triage,
            status,
            courseId,
            studentType,
            yearLevel,
            clearance,
            currentEnrollment,
            scholarshipType,
            isIndigenous);
        var meta = rawMeta ?? new PaginationMetaDto(page, perPage, filtered.Count, Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)Math.Max(1, perPage))), false);

        var workspace = new StudentDirectoryWorkspaceDto(
            Data: filtered,
            Meta: meta,
            Stats: new StudentDirectoryStatsDto(
                TotalStudents: meta.Total,
                TotalEnrolled: items.Count(x => string.Equals(x.StatusKey, "enrolled", StringComparison.OrdinalIgnoreCase)),
                TotalApplicants: items.Count(x => string.Equals(x.StatusKey, "applicant", StringComparison.OrdinalIgnoreCase)),
                TotalGraduated: items.Count(x => string.Equals(x.StatusKey, "graduated", StringComparison.OrdinalIgnoreCase))),
            TriageCounts: ComputeTriageCounts(items));

        StoreDirectoryCache(cacheKey, workspace);
        _quickSearch?.IngestStudents(workspace.Data);
        return ApiResult<StudentDirectoryWorkspaceDto>.Success(workspace);
    }

    private static void StoreDirectoryCache(string key, StudentDirectoryWorkspaceDto data)
    {
        if (DirectoryCache.Count > 32)
        {
            DirectoryCache.Clear();
        }
        DirectoryCache[key] = (data, DateTimeOffset.UtcNow.Add(DirectoryTtl));
    }

    public async Task<ApiResult<List<StudentItemDto>>> GetStudentsAsync(
        string? query = null,
        string? status = null,
        string? courseId = null,
        string? clearance = null,
        string? archived = null,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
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

    public async Task<List<StudentDirectoryItemDto>> FindQuickDuplicateCandidatesAsync(
        string firstName,
        string lastName,
        string? birthDate,
        string? email,
        string? lrn,
        CancellationToken ct = default)
    {
        var query = !string.IsNullOrWhiteSpace(email) ? email.Trim() : $"{firstName} {lastName}".Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var ws = await GetDirectoryWorkspaceAsync(query: query, perPage: 50, ct: ct);
        if (!ws.IsSuccess || ws.Data?.Data is null)
        {
            return [];
        }

        var fn = firstName.Trim();
        var ln = lastName.Trim();
        var em = (email ?? string.Empty).Trim();
        var lr = (lrn ?? string.Empty).Trim();

        return ws.Data.Data.Where(s =>
            (!string.IsNullOrWhiteSpace(em) && string.Equals(s.Email, em, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(lr) && string.Equals(s.Lrn, lr, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(fn) && !string.IsNullOrWhiteSpace(ln)
                && s.FullName.Contains(fn, StringComparison.OrdinalIgnoreCase)
                && s.FullName.Contains(ln, StringComparison.OrdinalIgnoreCase)))
            .Take(5)
            .ToList();
    }

    // ========================================================================
    // Full Student Profile Detail & Core CRUD
    // ========================================================================

    public async Task<ApiResult<StudentDetailDto>> GetStudentDetailAsync(
        string studentId,
        CancellationToken ct = default,
        bool bypassCache = false,
        bool hydrateChecklist = true,
        bool hydrateSchedule = true)
    {
        if (IsOfflinePreview)
        {
            var match = _previewDetails.FirstOrDefault(d => d.Id == studentId);
            if (match is null)
            {
                return ApiResult<StudentDetailDto>.Failure("Student not found.");
            }

            return ApiResult<StudentDetailDto>.Success(match with
            {
                IsTrashed = _previewArchivedIds.Contains(match.Id),
                ProfileCompletion = ComputeProfileCompletion(match),
            });
        }

        var scope = OfflineAccountScope.Capture(_session);
        var fullCacheKey = $"{ScopeKey}|detail|{studentId}";
        var liteCacheKey = $"{ScopeKey}|detail-lite|{studentId}";
        if (!bypassCache)
        {
            if (DetailCache.TryGetValue(fullCacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return ApiResult<StudentDetailDto>.Success(cached.Data);
            }

            if (!hydrateChecklist && !hydrateSchedule && DetailCache.TryGetValue(liteCacheKey, out var cachedLite) && cachedLite.ExpiresAt > DateTimeOffset.UtcNow)
            {
                return ApiResult<StudentDetailDto>.Success(cachedLite.Data);
            }
        }

        // KoAkademy serves student detail on GET /api/v1/admin/records/students/{student}
        // (/api/v1/admin/students/{student} only accepts DELETE and returns 405 for GET).
        var res = await SendGetAsync(
            $"/api/v1/admin/records/students/{Uri.EscapeDataString(studentId)}",
            StudentManagementJsonContext.Default.StudentDetailEnvelope,
            ct).ConfigureAwait(false);

        if (ct.IsCancellationRequested || scope != OfflineAccountScope.Capture(_session))
        {
            return ApiResult<StudentDetailDto>.Failure("Cancelled.");
        }

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            var enriched = NormalizeStudentDetail(res.Data.Data);
            if (hydrateChecklist && (enriched.Checklist is null or { Count: 0 }))
            {
                enriched = await HydrateLiveChecklistAsync(enriched, ct).ConfigureAwait(false);
            }
            else if (hydrateSchedule && NeedsLiveScheduleHydration(enriched))
            {
                enriched = await HydrateScheduleClassesOnlyAsync(enriched, ct).ConfigureAwait(false);
            }
            if (ct.IsCancellationRequested || scope != OfflineAccountScope.Capture(_session))
                return ApiResult<StudentDetailDto>.Failure("The account or campus changed while loading the student.");

            if (scope is not null)
            {
                var saveScope = scope;
                var saveStudentId = studentId;
                var savePayload = enriched;
                _ = Task.Run(() => _cacheStore.SaveCacheAsync(saveScope.ProfileId, StudentSnapshotKey(saveScope, saveStudentId), savePayload,
                    StudentManagementJsonContext.Default.StudentDetailDto, requireEncryption: true));
            }
            if (DetailCache.Count > 64)
            {
                DetailCache.Clear();
            }
            if (hydrateChecklist)
            {
                DetailCache[fullCacheKey] = (enriched, DateTimeOffset.UtcNow.Add(DetailTtl));
                DetailCache[liteCacheKey] = (enriched, DateTimeOffset.UtcNow.Add(DetailTtl));
            }
            else if (!hydrateSchedule)
            {
                DetailCache[liteCacheKey] = (enriched, DateTimeOffset.UtcNow.Add(DetailTtl));
            }
            return ApiResult<StudentDetailDto>.Success(enriched);
        }

        if (scope is not null && IsOfflineReadFailure(res))
        {
            MarkStudentReadsOffline();
            var (detail, cachedAt) = await _cacheStore.TryLoadCacheAsync(scope.ProfileId, StudentSnapshotKey(scope, studentId),
                StudentManagementJsonContext.Default.StudentDetailDto, ct);
            if (detail is not null && scope == OfflineAccountScope.Capture(_session))
                return ApiResult<StudentDetailDto>.Success(NormalizeStudentDetail(detail) with { CachedAtUtc = cachedAt });
        }

        return ApiResult<StudentDetailDto>.Failure(res.ErrorMessage ?? "Could not load student profile.", res.ErrorCode, res.StatusCode);
    }

    private static StudentDetailDto NormalizeStudentDetail(StudentDetailDto d)
    {
        var normalizedClasses = d.EnrolledClasses?
            .Select(NormalizeEnrolledClass)
            .ToList();

        var normalizedHolds = d.ActiveHolds?
            .Select(h => h with
            {
                Id = h.Id ?? string.Empty,
                Title = h.Title ?? "Active Hold",
                Office = h.Office ?? "Registrar",
                Severity = h.Severity ?? "blocking",
            })
            .ToList();

        var normalizedPayments = d.RecentPayments?
            .Select(p => p with
            {
                Id = p.Id ?? string.Empty,
                ReceiptNumber = p.ReceiptNumber ?? string.Empty,
                PaymentMethod = p.PaymentMethod ?? "Cash",
                PaidAt = p.PaidAt ?? string.Empty,
            })
            .ToList();

        var normalizedDocs = d.Documents?
            .Select(doc => doc with
            {
                Id = doc.Id ?? string.Empty,
                Label = doc.Label ?? "Document",
                Status = doc.Status ?? "pending_review",
            })
            .ToList();

        var safe = d with
        {
            Id = d.Id ?? string.Empty,
            StudentId = d.StudentId ?? "—",
            Lrn = d.Lrn ?? string.Empty,
            FirstName = d.FirstName ?? string.Empty,
            MiddleName = d.MiddleName ?? string.Empty,
            LastName = d.LastName ?? string.Empty,
            Suffix = d.Suffix ?? string.Empty,
            FullName = !string.IsNullOrWhiteSpace(d.FullName)
                ? d.FullName
                : string.Join(" ", new[] { d.FirstName, d.LastName }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim() is { Length: > 0 } composed
                    ? composed
                    : (d.StudentId ?? "Student"),
            StudentType = string.IsNullOrWhiteSpace(d.StudentType) ? "college" : d.StudentType,
            StudentTypeLabel = string.IsNullOrWhiteSpace(d.StudentTypeLabel) ? FormatTypeLabel(d.StudentType ?? "college") : d.StudentTypeLabel,
            CourseId = d.CourseId ?? string.Empty,
            Program = d.Program ?? string.Empty,
            ProgramTitle = d.ProgramTitle ?? d.Program ?? string.Empty,
            YearLevel = string.IsNullOrWhiteSpace(d.YearLevel) ? FormatYearLabel(d.AcademicYear) : d.YearLevel,
            StatusKey = string.IsNullOrWhiteSpace(d.StatusKey) ? (d.Status ?? "enrolled").ToLowerInvariant().Replace(' ', '_') : d.StatusKey,
            Status = string.IsNullOrWhiteSpace(d.Status) ? FormatStatusLabel(d.StatusKey ?? "enrolled") : d.Status,
            ScholarshipType = d.ScholarshipType ?? string.Empty,
            ScholarshipDetails = d.ScholarshipDetails ?? string.Empty,
            Remarks = d.Remarks ?? string.Empty,
            Email = d.Email ?? string.Empty,
            Phone = d.Phone ?? string.Empty,
            BirthDate = d.BirthDate ?? string.Empty,
            BirthDateLabel = d.BirthDateLabel ?? d.BirthDate ?? string.Empty,
            Gender = d.Gender ?? string.Empty,
            CivilStatus = d.CivilStatus ?? string.Empty,
            Nationality = d.Nationality ?? string.Empty,
            Religion = d.Religion ?? string.Empty,
            Address = d.Address ?? string.Empty,
            EmergencyContactName = d.EmergencyContactName ?? string.Empty,
            EmergencyContactPhone = d.EmergencyContactPhone ?? string.Empty,
            EmergencyContactRelationship = d.EmergencyContactRelationship ?? string.Empty,
            FatherName = d.FatherName ?? string.Empty,
            FatherContact = d.FatherContact ?? string.Empty,
            MotherName = d.MotherName ?? string.Empty,
            MotherContact = d.MotherContact ?? string.Empty,
            GuardianName = d.GuardianName ?? string.Empty,
            GuardianRelationship = d.GuardianRelationship ?? string.Empty,
            GuardianContact = d.GuardianContact ?? string.Empty,
            SeniorHighSchool = d.SeniorHighSchool ?? string.Empty,
            CollegeSchool = d.CollegeSchool ?? string.Empty,
            ElementaryGraduateYear = !string.IsNullOrWhiteSpace(d.ElementaryGraduateYear) ? d.ElementaryGraduateYear : d.ElementaryYearGraduated,
            JuniorHighGraduateYear = !string.IsNullOrWhiteSpace(d.JuniorHighGraduateYear) ? d.JuniorHighGraduateYear : d.JuniorHighYearGraduated,
            SeniorHighGraduateYear = !string.IsNullOrWhiteSpace(d.SeniorHighGraduateYear) ? d.SeniorHighGraduateYear : d.SeniorHighYearGraduated,
            ActiveHolds = normalizedHolds,
            EnrolledClasses = normalizedClasses,
            RecentPayments = normalizedPayments,
            Documents = normalizedDocs,
        };

        return safe with
        {
            ProfileCompletion = safe.ProfileCompletion ?? ComputeProfileCompletion(safe),
            Dossier = safe.Dossier ?? SynthesizeLiveDossier(safe),
        };
    }

    private static readonly Regex ScheduleSegmentSplitRegex = new(
        @"(?:[;\n]+|(?<=\d{2}(?:\s*[AaPp][Mm])?|\))\s*,\s*)",
        RegexOptions.Compiled);

    private static readonly Regex ScheduleSegmentRegex = new(
        @"^(?<days>[A-Za-z/,\s&.-]+?)\s+(?<start>\d{1,2}:\d{2}(?::\d{2})?(?:\s*[AaPp][Mm])?)\s*(?:[-–—]|\bto\b)\s*(?<end>\d{1,2}:\d{2}(?::\d{2})?(?:\s*[AaPp][Mm])?)(?:\s*\((?<room>[^)]+)\)|\s*[·|]\s*(?<room2>[^,;]+))?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex TimeRangeSplitRegex = new(
        @"^(?<start>\d{1,2}:\d{2}(?::\d{2})?(?:\s*[AaPp][Mm])?)\s*(?:[-–—]|\bto\b)\s*(?<end>\d{1,2}:\d{2}(?::\d{2})?(?:\s*[AaPp][Mm])?)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static StudentEnrolledClassDto NormalizeEnrolledClass(StudentEnrolledClassDto c)
    {
        var rawSchedule = c.EffectiveSchedule;
        var slots = c.Schedules is { Count: > 0 }
            ? c.Schedules
                .Where(s => !string.IsNullOrWhiteSpace(s.Day) && !string.IsNullOrWhiteSpace(s.StartTime) && !string.IsNullOrWhiteSpace(s.EndTime))
                .Select(s => s with
                {
                    Day = ScheduleConflictEngine.NormalizeDay(s.Day),
                    Room = string.IsNullOrWhiteSpace(s.Room) ? c.RoomName : s.Room.Trim(),
                    IsOnline = s.IsOnline
                        || string.Equals(s.Room, "Online", StringComparison.OrdinalIgnoreCase)
                        || (s.DeliveryMode?.Contains("online", StringComparison.OrdinalIgnoreCase) == true),
                })
                .ToList()
            : ParseScheduleSummaryFallback(rawSchedule, c.RoomName, c.DeliveryMode);

        var formattedSchedule = FormatScheduleSlotsSummary(slots, rawSchedule, c.RoomName);
        var resolvedRoom = !string.IsNullOrWhiteSpace(c.RoomName)
            ? c.RoomName
            : slots.Select(s => s.Room).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r) && !string.Equals(r, "TBA", StringComparison.OrdinalIgnoreCase))
              ?? (slots.Any(s => s.IsOnline) ? "Online" : null);

        return c with
        {
            Id = !string.IsNullOrWhiteSpace(c.Id) ? c.Id : c.EffectiveId,
            ClassId = !string.IsNullOrWhiteSpace(c.ClassId) ? c.ClassId : (long.TryParse(c.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ? c.Id : null),
            SubjectCode = c.SubjectCode ?? string.Empty,
            SubjectTitle = c.SubjectTitle ?? string.Empty,
            Section = c.Section ?? string.Empty,
            FacultyName = string.IsNullOrWhiteSpace(c.FacultyName) ? "TBA" : c.FacultyName,
            RoomName = resolvedRoom,
            Schedule = formattedSchedule,
            ScheduleSummary = formattedSchedule,
            Schedules = slots,
        };
    }

    private static bool NeedsLiveScheduleHydration(StudentDetailDto detail) =>
        (detail.EnrollmentTerms is null or { Count: 0 } && !string.IsNullOrWhiteSpace(detail.Id))
        || (detail.EnrolledClasses ?? []).Any(c => c.Schedules is null or { Count: 0 });

    public async Task<ApiResult<List<StudentEnrolledClassDto>>> GetTermScheduleClassesAsync(
        string enrollmentId,
        string? schoolYear = null,
        int? semester = null,
        CancellationToken ct = default,
        bool bypassCache = false)
    {
        if (string.IsNullOrWhiteSpace(enrollmentId))
        {
            return ApiResult<List<StudentEnrolledClassDto>>.Failure("Enrollment ID is required.");
        }

        if (IsOfflinePreview)
        {
            var previewStudent = _previewDetails.FirstOrDefault(s =>
                string.Equals(s.CurrentEnrollmentId, enrollmentId, StringComparison.OrdinalIgnoreCase));
            return ApiResult<List<StudentEnrolledClassDto>>.Success(
                (previewStudent?.EnrolledClasses ?? []).Select(NormalizeEnrolledClass).ToList());
        }

        var cacheKey = $"{ScopeKey}|term-sched|{enrollmentId.Trim()}";
        if (!bypassCache && TermScheduleCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<List<StudentEnrolledClassDto>>.Success(cached.Classes);
        }

        var res = await SendGetAsync(
            $"/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId.Trim())}",
            EnrollmentManagementJsonContext.Default.EnrollmentDetailEnvelope,
            ct);

        if (!res.IsSuccess || res.Data?.Data is null)
        {
            return ApiResult<List<StudentEnrolledClassDto>>.Failure(
                res.ErrorMessage ?? "Could not load enrolled classes for this term.",
                res.ErrorCode,
                res.StatusCode);
        }

        var enr = res.Data.Data;
        var mapped = MapEnrollmentSubjectsToEnrolledClasses(
            enr,
            string.IsNullOrWhiteSpace(enr.SchoolYear) ? schoolYear : enr.SchoolYear,
            enr.Semester > 0 ? enr.Semester : semester);

        if (TermScheduleCache.Count > 64)
        {
            TermScheduleCache.Clear();
        }
        TermScheduleCache[cacheKey] = (mapped, DateTimeOffset.UtcNow.Add(DetailTtl));
        return ApiResult<List<StudentEnrolledClassDto>>.Success(mapped);
    }

    private async Task<StudentDetailDto> HydrateScheduleClassesOnlyAsync(StudentDetailDto detail, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(detail.Id))
        {
            return detail;
        }

        List<LiveTermEnrollmentRow> termEnrollments = [];
        if (string.IsNullOrWhiteSpace(detail.CurrentEnrollmentId) || detail.EnrollmentTerms is null or { Count: 0 })
        {
            termEnrollments = await FetchAllPaginatedAsync(
                $"/api/enrollments?student_id={Uri.EscapeDataString(detail.Id)}&per_page=100",
                ParseLiveTermEnrollments,
                ct);
        }

        var hadServerTerm = !string.IsNullOrWhiteSpace(detail.CurrentSchoolYear);
        var activeCampusSy = _session.Context?.SchoolYearString;
        var activeCampusSem = _session.Context?.Semester;
        var selectedTerm = SelectPreferredTermEnrollment(termEnrollments, activeCampusSy, activeCampusSem);
        var termOptions = BuildEnrollmentTermOptions(termEnrollments);

        if (selectedTerm is not null)
        {
            detail = detail with
            {
                CurrentEnrollmentId = !string.IsNullOrWhiteSpace(detail.CurrentEnrollmentId) ? detail.CurrentEnrollmentId : selectedTerm.Id,
                CurrentEnrollmentStatus = !string.IsNullOrWhiteSpace(detail.CurrentEnrollmentStatus) ? detail.CurrentEnrollmentStatus : selectedTerm.Status,
                CurrentSchoolYear = hadServerTerm ? detail.CurrentSchoolYear : selectedTerm.SchoolYear,
                CurrentSemester = hadServerTerm
                    ? detail.CurrentSemester
                    : (selectedTerm.Semester is > 0 ? selectedTerm.Semester.Value : (activeCampusSem is > 0 ? activeCampusSem.Value : 1)),
                EnrollmentTerms = termOptions.Count > 0 ? termOptions : detail.EnrollmentTerms,
            };
        }
        else if (termOptions.Count > 0)
        {
            detail = detail with { EnrollmentTerms = termOptions };
        }

        var hydrated = await HydrateCurrentTermClassesAsync(detail, selectedTerm, ct);
        return hydrated is not null ? detail with { EnrolledClasses = hydrated } : detail;
    }

    private async Task<List<StudentEnrolledClassDto>?> HydrateCurrentTermClassesAsync(
        StudentDetailDto detail,
        LiveTermEnrollmentRow? selectedTerm,
        CancellationToken ct)
    {
        var enrollmentId = !string.IsNullOrWhiteSpace(selectedTerm?.Id)
            ? selectedTerm.Id
            : detail.CurrentEnrollmentId;

        // Primary path: GET /api/v1/admin/enrollments/{enrollmentId} gives exact current-term
        // subjects, real lecture/lab units, rooms, instructors, and full structured schedule slots.
        if (!string.IsNullOrWhiteSpace(enrollmentId)
            && long.TryParse(enrollmentId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            var termRes = await GetTermScheduleClassesAsync(
                enrollmentId.Trim(),
                selectedTerm?.SchoolYear ?? detail.CurrentSchoolYear,
                selectedTerm?.Semester ?? (detail.CurrentSemester > 0 ? detail.CurrentSemester : null),
                ct);

            if (termRes.IsSuccess && termRes.Data is not null)
            {
                var result = termRes.Data;
                if (result.Any(c => c.HasClassSeat && !string.IsNullOrWhiteSpace(c.ClassId) && (c.Schedules is null or { Count: 0 })))
                {
                    result = await HydrateClassesFromRecordDetailsAsync(result, null, null, ct);
                }
                return result;
            }
        }

        // Secondary fallback: hydrate any classes returned on /api/v1/admin/records/students/{id}
        // via /api/v1/admin/records/classes/{classId} so structured schedule slots and current-term
        // filtering still work even when no StudentEnrollment record exists.
        var existing = detail.EnrolledClasses ?? [];
        if (existing.Count == 0)
        {
            return null;
        }

        var targetSy = selectedTerm?.SchoolYear ?? detail.CurrentSchoolYear ?? _session.Context?.SchoolYearString;
        var targetSem = selectedTerm?.Semester ?? (detail.CurrentSemester > 0 ? detail.CurrentSemester : _session.Context?.Semester);
        return await HydrateClassesFromRecordDetailsAsync(existing, targetSy, targetSem, ct);
    }

    private async Task<List<StudentEnrolledClassDto>> HydrateClassesFromRecordDetailsAsync(
        List<StudentEnrolledClassDto> classes,
        string? filterSchoolYear,
        int? filterSemester,
        CancellationToken ct)
    {
        if (classes.Count == 0)
        {
            return classes;
        }

        var candidateIds = classes
            .Select(c => c.ClassId ?? c.EffectiveId)
            .Where(id => !string.IsNullOrWhiteSpace(id) && long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(15)
            .ToList();

        if (candidateIds.Count == 0)
        {
            return classes.Select(NormalizeEnrolledClass).ToList();
        }

        var fetchedById = new ConcurrentDictionary<string, ClassDetailDto>(StringComparer.OrdinalIgnoreCase);
        using var gate = new SemaphoreSlim(6, 6);
        var tasks = candidateIds.Select(async id =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var res = await SendGetAsync(
                    $"/api/v1/admin/records/classes/{Uri.EscapeDataString(id)}",
                    AdminWorkspaceJsonContext.Default.ClassDetailEnvelope,
                    ct);
                if (res.IsSuccess && res.Data?.Data is { } cls)
                {
                    fetchedById[id] = cls;
                }
            }
            catch
            {
                // Best-effort enrichment per class.
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);

        var enriched = new List<(StudentEnrolledClassDto Item, string? SchoolYear, int? Semester)>(classes.Count);
        foreach (var c in classes)
        {
            var lookupId = c.ClassId ?? c.EffectiveId;
            if (!string.IsNullOrWhiteSpace(lookupId) && fetchedById.TryGetValue(lookupId, out var full))
            {
                var slots = MapClassDetailSchedules(full);
                var updated = c with
                {
                    ClassId = full.Id,
                    SubjectCode = !string.IsNullOrWhiteSpace(full.SubjectCode) ? full.SubjectCode : c.SubjectCode,
                    SubjectTitle = !string.IsNullOrWhiteSpace(full.SubjectTitle) ? full.SubjectTitle : c.SubjectTitle,
                    Section = !string.IsNullOrWhiteSpace(full.Section) ? full.Section : c.Section,
                    FacultyName = !string.IsNullOrWhiteSpace(full.FacultyName) ? full.FacultyName : c.FacultyName,
                    RoomName = !string.IsNullOrWhiteSpace(full.RoomName) ? full.RoomName : c.RoomName,
                    DeliveryMode = full.DeliveryMode ?? c.DeliveryMode,
                    Schedule = !string.IsNullOrWhiteSpace(full.ScheduleSummary) ? full.ScheduleSummary : c.Schedule,
                    ScheduleSummary = !string.IsNullOrWhiteSpace(full.ScheduleSummary) ? full.ScheduleSummary : c.ScheduleSummary,
                    Schedules = slots.Count > 0 ? slots : c.Schedules,
                    SchoolYear = full.SchoolYear ?? c.SchoolYear,
                    Semester = full.Semester > 0 ? full.Semester : c.Semester,
                };
                enriched.Add((NormalizeEnrolledClass(updated), full.SchoolYear, full.Semester > 0 ? full.Semester : null));
            }
            else
            {
                enriched.Add((NormalizeEnrolledClass(c), c.SchoolYear, c.Semester));
            }
        }

        if (!string.IsNullOrWhiteSpace(filterSchoolYear))
        {
            var normTargetSy = NormalizeSchoolYearKey(filterSchoolYear);
            var matchingTerm = enriched.Where(x =>
                !string.IsNullOrWhiteSpace(x.SchoolYear)
                && string.Equals(NormalizeSchoolYearKey(x.SchoolYear), normTargetSy, StringComparison.OrdinalIgnoreCase)
                && (!filterSemester.HasValue || filterSemester.Value <= 0 || x.Semester == filterSemester.Value))
                .Select(x => x.Item)
                .ToList();

            if (matchingTerm.Count > 0)
            {
                return matchingTerm;
            }
        }

        return enriched.Select(x => x.Item).ToList();
    }

    private static List<StudentEnrolledClassDto> MapEnrollmentSubjectsToEnrolledClasses(
        EnrollmentDetailDto enr,
        string? schoolYear,
        int? semester)
    {
        var result = new List<StudentEnrolledClassDto>();
        foreach (var s in enr.Subjects ?? [])
        {
            var slots = (s.Schedules ?? [])
                .Where(slot => !string.IsNullOrWhiteSpace(slot.Day)
                    && !string.IsNullOrWhiteSpace(slot.StartTime)
                    && !string.IsNullOrWhiteSpace(slot.EndTime))
                .Select(slot => new StudentClassScheduleSlotDto(
                    Day: ScheduleConflictEngine.NormalizeDay(slot.Day),
                    StartTime: slot.StartTime.Trim(),
                    EndTime: slot.EndTime.Trim(),
                    Room: string.IsNullOrWhiteSpace(slot.Room) ? null : slot.Room.Trim(),
                    TimeRange: slot.TimeRange,
                    DeliveryMode: slot.DeliveryMode ?? s.DeliveryMode,
                    DeliveryLabel: slot.DeliveryLabel,
                    IsOnline: slot.IsOnline
                        || string.Equals(slot.Room, "Online", StringComparison.OrdinalIgnoreCase)
                        || (slot.DeliveryMode?.Contains("online", StringComparison.OrdinalIgnoreCase) == true),
                    ChecksTimeConflicts: slot.ChecksTimeConflicts))
                .ToList();

            if (slots.Count == 0 && !string.IsNullOrWhiteSpace(s.Schedule))
            {
                slots = ParseScheduleSummaryFallback(s.Schedule, null, s.DeliveryMode);
            }

            var hasSeat = s.HasClassSeat && !string.IsNullOrWhiteSpace(s.ClassId);
            var firstRoom = slots
                .Select(sl => sl.Room)
                .FirstOrDefault(r => !string.IsNullOrWhiteSpace(r) && !string.Equals(r, "TBA", StringComparison.OrdinalIgnoreCase))
                ?? (slots.Any(sl => sl.IsOnline) ? "Online" : null);

            var units = s.Units > 0
                ? s.Units
                : ((s.EnrolledLectureUnits ?? 0) + (s.EnrolledLaboratoryUnits ?? 0));

            var scheduleText = FormatScheduleSlotsSummary(slots, s.Schedule, firstRoom);
            result.Add(new StudentEnrolledClassDto(
                Id: s.Id,
                SubjectCode: s.SubjectCode ?? string.Empty,
                SubjectTitle: s.SubjectTitle ?? string.Empty,
                Section: string.IsNullOrWhiteSpace(s.Section) ? (hasSeat ? "Section A" : "Unassigned") : s.Section,
                FacultyName: string.IsNullOrWhiteSpace(s.Instructor) ? "TBA" : s.Instructor,
                Schedule: scheduleText,
                Units: units,
                Schedules: slots,
                ClassId: string.IsNullOrWhiteSpace(s.ClassId) ? null : s.ClassId,
                RoomName: firstRoom,
                ScheduleSummary: scheduleText,
                HasClassSeat: hasSeat,
                DeliveryMode: s.DeliveryMode,
                EnrolledLectureUnits: s.EnrolledLectureUnits,
                EnrolledLaboratoryUnits: s.EnrolledLaboratoryUnits,
                EnrollmentId: enr.Id,
                SchoolYear: schoolYear,
                Semester: semester));
        }

        return result;
    }

    private static List<StudentClassScheduleSlotDto> MapClassDetailSchedules(ClassDetailDto cls)
    {
        var slots = new List<StudentClassScheduleSlotDto>();
        foreach (var s in cls.Schedules ?? [])
        {
            if (string.IsNullOrWhiteSpace(s.Day) || string.IsNullOrWhiteSpace(s.TimeRange)) continue;
            var match = TimeRangeSplitRegex.Match(s.TimeRange.Trim());
            if (!match.Success) continue;

            var day = ScheduleConflictEngine.NormalizeDay(s.Day);
            var start = match.Groups["start"].Value.Trim();
            var end = match.Groups["end"].Value.Trim();
            var room = !string.IsNullOrWhiteSpace(s.RoomName) ? s.RoomName.Trim() : cls.RoomName;
            var mode = s.DeliveryMode ?? cls.DeliveryMode;
            var isOnline = string.Equals(room, "Online", StringComparison.OrdinalIgnoreCase)
                || (mode?.Contains("online", StringComparison.OrdinalIgnoreCase) == true);

            slots.Add(new StudentClassScheduleSlotDto(
                Day: day,
                StartTime: start,
                EndTime: end,
                Room: room,
                TimeRange: s.TimeRange.Trim(),
                DeliveryMode: mode,
                DeliveryLabel: isOnline ? "Online" : mode,
                IsOnline: isOnline,
                ChecksTimeConflicts: true));
        }
        return slots;
    }

    internal static List<StudentClassScheduleSlotDto> ParseScheduleSummaryFallback(
        string? summary,
        string? fallbackRoom = null,
        string? deliveryMode = null)
    {
        var slots = new List<StudentClassScheduleSlotDto>();
        if (string.IsNullOrWhiteSpace(summary))
        {
            return slots;
        }

        var trimmedSummary = summary.Trim();
        if (trimmedSummary.Equals("TBA", StringComparison.OrdinalIgnoreCase)
            || trimmedSummary.Equals("Schedule TBA", StringComparison.OrdinalIgnoreCase)
            || trimmedSummary.Equals("Unassigned", StringComparison.OrdinalIgnoreCase)
            || !trimmedSummary.Any(char.IsDigit))
        {
            return slots;
        }

        var segments = ScheduleSegmentSplitRegex.Split(trimmedSummary);
        foreach (var rawSegment in segments)
        {
            var seg = rawSegment.Trim();
            if (string.IsNullOrWhiteSpace(seg)) continue;

            var match = ScheduleSegmentRegex.Match(seg);
            if (!match.Success) continue;

            var daysPart = match.Groups["days"].Value.Trim();
            var start = match.Groups["start"].Value.Trim();
            var end = match.Groups["end"].Value.Trim();
            var room = match.Groups["room"].Success
                ? match.Groups["room"].Value.Trim()
                : match.Groups["room2"].Success
                    ? match.Groups["room2"].Value.Trim()
                    : fallbackRoom;

            if (string.IsNullOrWhiteSpace(room)
                || room.Equals("TBA", StringComparison.OrdinalIgnoreCase)
                || room.Equals("Room TBA", StringComparison.OrdinalIgnoreCase))
            {
                room = null;
            }

            var startMin = ScheduleConflictEngine.ParseTimeToMinutes(start);
            var endMin = ScheduleConflictEngine.ParseTimeToMinutes(end);
            if (startMin < 0 || endMin <= startMin) continue;

            var isOnline = (room?.Contains("online", StringComparison.OrdinalIgnoreCase) == true)
                || (deliveryMode?.Contains("online", StringComparison.OrdinalIgnoreCase) == true);

            foreach (var day in ExpandScheduleDays(daysPart))
            {
                slots.Add(new StudentClassScheduleSlotDto(
                    Day: day,
                    StartTime: start,
                    EndTime: end,
                    Room: room,
                    TimeRange: $"{start} - {end}",
                    DeliveryMode: deliveryMode,
                    DeliveryLabel: isOnline ? (string.IsNullOrWhiteSpace(room) ? "Online" : room) : deliveryMode,
                    IsOnline: isOnline,
                    ChecksTimeConflicts: true));
            }
        }

        return slots;
    }

    private static List<string> ExpandScheduleDays(string daysPart)
    {
        var days = new List<string>();
        var tokens = daysPart.Split(['/', ',', ' ', '&', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var raw in tokens)
        {
            var upper = raw.Trim().TrimEnd('.').ToUpperInvariant();
            switch (upper)
            {
                case "M":
                    AddUnique(days, "Monday");
                    continue;
                case "T" or "TU" or "TUE" or "TUES":
                    AddUnique(days, "Tuesday");
                    continue;
                case "W" or "WE" or "WED":
                    AddUnique(days, "Wednesday");
                    continue;
                case "TH" or "THU" or "THUR" or "THURS" or "R":
                    AddUnique(days, "Thursday");
                    continue;
                case "F" or "FR" or "FRI":
                    AddUnique(days, "Friday");
                    continue;
                case "S" or "SA" or "SAT":
                    AddUnique(days, "Saturday");
                    continue;
                case "SU" or "SUN":
                    AddUnique(days, "Sunday");
                    continue;
                case "MWF":
                    AddUnique(days, "Monday"); AddUnique(days, "Wednesday"); AddUnique(days, "Friday");
                    continue;
                case "MWFS":
                    AddUnique(days, "Monday"); AddUnique(days, "Wednesday"); AddUnique(days, "Friday"); AddUnique(days, "Saturday");
                    continue;
                case "MW":
                    AddUnique(days, "Monday"); AddUnique(days, "Wednesday");
                    continue;
                case "MF":
                    AddUnique(days, "Monday"); AddUnique(days, "Friday");
                    continue;
                case "WF":
                    AddUnique(days, "Wednesday"); AddUnique(days, "Friday");
                    continue;
                case "TTH" or "TR":
                    AddUnique(days, "Tuesday"); AddUnique(days, "Thursday");
                    continue;
                case "TTHS":
                    AddUnique(days, "Tuesday"); AddUnique(days, "Thursday"); AddUnique(days, "Saturday");
                    continue;
                case "MTWTH":
                    AddUnique(days, "Monday"); AddUnique(days, "Tuesday"); AddUnique(days, "Wednesday"); AddUnique(days, "Thursday");
                    continue;
                case "DAILY" or "MTWTHF":
                    AddUnique(days, "Monday"); AddUnique(days, "Tuesday"); AddUnique(days, "Wednesday");
                    AddUnique(days, "Thursday"); AddUnique(days, "Friday");
                    continue;
                case "MTWTHFS":
                    AddUnique(days, "Monday"); AddUnique(days, "Tuesday"); AddUnique(days, "Wednesday");
                    AddUnique(days, "Thursday"); AddUnique(days, "Friday"); AddUnique(days, "Saturday");
                    continue;
            }

            var norm = ScheduleConflictEngine.NormalizeDay(raw.Trim().TrimEnd('.'));
            if (ScheduleConflictEngine.WeekDays.Any(w => string.Equals(w.Key, norm, StringComparison.OrdinalIgnoreCase)))
            {
                AddUnique(days, norm);
            }
        }
        return days;

        static void AddUnique(List<string> list, string value)
        {
            if (!list.Contains(value, StringComparer.OrdinalIgnoreCase)) list.Add(value);
        }
    }

    internal static string FormatScheduleSlotsSummary(
        IReadOnlyList<StudentClassScheduleSlotDto> slots,
        string? fallback,
        string? fallbackRoom = null)
    {
        if (slots is { Count: > 0 })
        {
            var grouped = new List<(List<string> Days, string TimeLabel, string? Room)>();
            foreach (var slot in slots)
            {
                var dayShort = ScheduleConflictEngine.WeekDays
                    .FirstOrDefault(w => string.Equals(w.Key, ScheduleConflictEngine.NormalizeDay(slot.Day), StringComparison.OrdinalIgnoreCase))
                    .Short ?? slot.Day;
                var startMin = ScheduleConflictEngine.ParseTimeToMinutes(slot.StartTime);
                var endMin = ScheduleConflictEngine.ParseTimeToMinutes(slot.EndTime);
                var timeLabel = startMin >= 0 && endMin > startMin
                    ? $"{FormatDisplay12Hour(startMin)}–{FormatDisplay12Hour(endMin)}"
                    : (slot.TimeRange ?? $"{slot.StartTime}–{slot.EndTime}");
                var room = slot.IsOnline
                    ? (string.IsNullOrWhiteSpace(slot.DeliveryLabel) ? "Online" : slot.DeliveryLabel)
                    : (string.IsNullOrWhiteSpace(slot.Room) ? null : slot.Room.Trim());

                var existingIdx = grouped.FindIndex(g =>
                    string.Equals(g.TimeLabel, timeLabel, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(g.Room ?? string.Empty, room ?? string.Empty, StringComparison.OrdinalIgnoreCase));
                if (existingIdx >= 0)
                {
                    if (!grouped[existingIdx].Days.Contains(dayShort, StringComparer.OrdinalIgnoreCase))
                    {
                        grouped[existingIdx].Days.Add(dayShort);
                    }
                }
                else
                {
                    grouped.Add(([dayShort], timeLabel, room));
                }
            }

            var parts = grouped.Select(g =>
            {
                g.Days.Sort((a, b) => DaySortOrder(a).CompareTo(DaySortOrder(b)));
                var dayPart = string.Join("/", g.Days);
                return !string.IsNullOrWhiteSpace(g.Room) && !string.Equals(g.Room, "TBA", StringComparison.OrdinalIgnoreCase)
                    ? $"{dayPart} {g.TimeLabel} ({g.Room})"
                    : $"{dayPart} {g.TimeLabel}";
            });

            var joined = string.Join(", ", parts);
            if (!string.IsNullOrWhiteSpace(joined))
            {
                return joined;
            }
        }

        if (!string.IsNullOrWhiteSpace(fallback))
        {
            return fallback;
        }

        return !string.IsNullOrWhiteSpace(fallbackRoom) ? fallbackRoom : "Schedule TBA";

        static int DaySortOrder(string shortDay) => shortDay.ToLowerInvariant() switch
        {
            "mon" => 0, "tue" => 1, "wed" => 2, "thu" => 3, "fri" => 4, "sat" => 5, "sun" => 6, _ => 9,
        };

        static string FormatDisplay12Hour(int totalMinutes)
        {
            var h24 = (totalMinutes / 60) % 24;
            var min = totalMinutes % 60;
            var suffix = h24 >= 12 ? "PM" : "AM";
            var h12 = h24 % 12;
            if (h12 == 0) h12 = 12;
            return $"{h12}:{min:D2} {suffix}";
        }
    }

    private static string NormalizeSchoolYearKey(string? schoolYear) =>
        string.IsNullOrWhiteSpace(schoolYear)
            ? string.Empty
            : schoolYear.Replace(" ", string.Empty, StringComparison.Ordinal).Trim();

    private static int ParseSchoolYearStart(string? schoolYear)
    {
        if (string.IsNullOrWhiteSpace(schoolYear)) return 0;
        var m = Regex.Match(schoolYear, @"\d{4}");
        return m.Success && int.TryParse(m.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var yr) ? yr : 0;
    }

    private static bool IsCancelledOrRejectedStatus(string? status) =>
        string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status, "rejected", StringComparison.OrdinalIgnoreCase);

    private static LiveTermEnrollmentRow? SelectPreferredTermEnrollment(
        List<LiveTermEnrollmentRow> terms,
        string? activeSchoolYear,
        int? activeSemester)
    {
        if (terms.Count == 0) return null;

        var activeKey = NormalizeSchoolYearKey(activeSchoolYear);
        var validTerms = terms.Where(t => !IsCancelledOrRejectedStatus(t.Status)).ToList();
        var pool = validTerms.Count > 0 ? validTerms : terms;

        if (!string.IsNullOrWhiteSpace(activeKey))
        {
            var exactTerm = pool
                .Where(t => string.Equals(NormalizeSchoolYearKey(t.SchoolYear), activeKey, StringComparison.OrdinalIgnoreCase)
                    && (!activeSemester.HasValue || activeSemester.Value <= 0 || t.Semester == activeSemester.Value))
                .OrderByDescending(t => long.TryParse(t.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .FirstOrDefault();
            if (exactTerm is not null)
            {
                return exactTerm;
            }
        }

        return pool
            .OrderByDescending(t => ParseSchoolYearStart(t.SchoolYear))
            .ThenByDescending(t => t.Semester ?? 0)
            .ThenByDescending(t => long.TryParse(t.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .FirstOrDefault();
    }

    private static List<StudentEnrollmentTermDto> BuildEnrollmentTermOptions(List<LiveTermEnrollmentRow> terms)
    {
        return terms
            .Where(t => !IsCancelledOrRejectedStatus(t.Status))
            .OrderByDescending(t => ParseSchoolYearStart(t.SchoolYear))
            .ThenByDescending(t => t.Semester ?? 0)
            .ThenByDescending(t => long.TryParse(t.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Select(t => new StudentEnrollmentTermDto(
                Id: t.Id,
                SchoolYear: t.SchoolYear ?? string.Empty,
                Semester: t.Semester is > 0 ? t.Semester.Value : 1,
                AcademicYear: t.AcademicYear is > 0 ? t.AcademicYear.Value : 1,
                Status: string.IsNullOrWhiteSpace(t.Status) ? "Enrolled" : t.Status,
                SubjectsCount: t.SubjectsEnrolled.Count))
            .ToList();
    }

    private sealed record LiveSubjectEnrollmentRow(
        string Id,
        string? SubjectId,
        string? ClassId,
        string? SchoolYear,
        int? Semester,
        int? AcademicYear,
        string? SubjectCode,
        string? SubjectTitle,
        double Units,
        string? Section,
        string? FacultyName,
        string? Grade = null,
        string? GradeSymbol = null,
        string? GradeOutcome = null,
        string? GradeQualityPoints = null,
        string? Remarks = null,
        string? Classification = null,
        bool IsCredited = false);

    private sealed record LiveTermEnrollmentRow(
        string Id,
        string? Status,
        string? SchoolYear,
        int? Semester,
        int? AcademicYear,
        string? CourseId,
        List<LiveSubjectEnrollmentRow> SubjectsEnrolled);

    private sealed record LiveClassEnrollmentRow(
        string Id,
        string? ClassId,
        bool IsActive,
        string? Remarks,
        string? PrelimGrade,
        string? MidtermGrade,
        double? SubjectUnits,
        string? TotalAverage,
        string? GradeSymbol,
        string? GradeOutcome,
        string? GradeQualityPoints,
        bool? IsPassing,
        bool IsGradesFinalized,
        bool IsGradesVerified,
        string? SubjectCode,
        string? SubjectTitle,
        string? Section,
        string? FacultyName,
        string? CreatedAt);

    private async Task<StudentDetailDto> HydrateLiveChecklistAsync(StudentDetailDto detail, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(detail.Id))
        {
            return detail;
        }

        var encodedStudentId = Uri.EscapeDataString(detail.Id);

        var intakeTask = !string.IsNullOrWhiteSpace(detail.CourseId)
            ? SendGetAsync(
                $"/api/v1/admin/enrollments/intake/subjects?course_id={Uri.EscapeDataString(detail.CourseId)}&student_id={encodedStudentId}",
                EnrollmentManagementJsonContext.Default.IntakeSubjectsEnvelope,
                ct)
            : Task.FromResult(ApiResult<IntakeSubjectsEnvelope>.Failure("No course assigned."));

        var termEnrollmentsTask = FetchAllPaginatedAsync(
            $"/api/enrollments?student_id={encodedStudentId}&per_page=100",
            ParseLiveTermEnrollments,
            ct);

        var classEnrollmentsTask = FetchAllPaginatedAsync(
            $"/api/class-enrollments?student_id={encodedStudentId}&per_page=100",
            ParseLiveClassEnrollments,
            ct);

        await Task.WhenAll(intakeTask, termEnrollmentsTask, classEnrollmentsTask);

        var intakeSubjects = intakeTask.Result.IsSuccess && intakeTask.Result.Data?.Data is { Count: > 0 } fetchedIntake
            ? fetchedIntake
            : [];

        var termEnrollments = termEnrollmentsTask.Result;
        var classEnrollments = classEnrollmentsTask.Result;

        // If the student detail omitted CourseId but a term enrollment has one, fetch the curriculum now.
        if (intakeSubjects.Count == 0 && string.IsNullOrWhiteSpace(detail.CourseId))
        {
            var fallbackCourseId = termEnrollments
                .Select(t => t.CourseId)
                .FirstOrDefault(cid => !string.IsNullOrWhiteSpace(cid));
            if (!string.IsNullOrWhiteSpace(fallbackCourseId))
            {
                var retryIntake = await SendGetAsync(
                    $"/api/v1/admin/enrollments/intake/subjects?course_id={Uri.EscapeDataString(fallbackCourseId)}&student_id={encodedStudentId}",
                    EnrollmentManagementJsonContext.Default.IntakeSubjectsEnvelope,
                    ct);
                if (retryIntake.IsSuccess && retryIntake.Data?.Data is { Count: > 0 } retryData)
                {
                    intakeSubjects = retryData;
                    detail = detail with { CourseId = fallbackCourseId };
                }
            }
        }

        // Hydrate active term enrollment metadata when omitted by /api/v1/admin/records/students/{id}
        var hadServerTerm = !string.IsNullOrWhiteSpace(detail.CurrentSchoolYear);
        var activeCampusSy = _session.Context?.SchoolYearString;
        var activeCampusSem = _session.Context?.Semester;
        var selectedTerm = SelectPreferredTermEnrollment(termEnrollments, activeCampusSy, activeCampusSem);
        var termOptions = BuildEnrollmentTermOptions(termEnrollments);
        var rawEnrolledClasses = detail.EnrolledClasses ?? [];

        if (selectedTerm is not null)
        {
            detail = detail with
            {
                CurrentEnrollmentId = !string.IsNullOrWhiteSpace(detail.CurrentEnrollmentId) ? detail.CurrentEnrollmentId : selectedTerm.Id,
                CurrentEnrollmentStatus = !string.IsNullOrWhiteSpace(detail.CurrentEnrollmentStatus) ? detail.CurrentEnrollmentStatus : selectedTerm.Status,
                CurrentSchoolYear = hadServerTerm ? detail.CurrentSchoolYear : selectedTerm.SchoolYear,
                CurrentSemester = hadServerTerm
                    ? detail.CurrentSemester
                    : (selectedTerm.Semester is > 0 ? selectedTerm.Semester.Value : (activeCampusSem is > 0 ? activeCampusSem.Value : 1)),
                EnrollmentTerms = termOptions.Count > 0 ? termOptions : detail.EnrollmentTerms,
            };
        }
        else if (termOptions.Count > 0)
        {
            detail = detail with { EnrollmentTerms = termOptions };
        }

        // Hydrate exact current-term enrolled classes + full structured schedule slots in parallel with dictionary prep.
        var scheduleHydrationTask = HydrateCurrentTermClassesAsync(detail, selectedTerm, ct);

        var allSubjectEnrollments = termEnrollments
            .SelectMany(t => t.SubjectsEnrolled)
            .ToList();

        var subjectEnrollmentsBySubjectId = allSubjectEnrollments
            .Where(s => !string.IsNullOrWhiteSpace(s.SubjectId))
            .GroupBy(s => s.SubjectId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var subjectEnrollmentsByCode = new Dictionary<string, List<LiveSubjectEnrollmentRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var se in allSubjectEnrollments)
        {
            foreach (var token in ExtractSubjectCodeTokens(se.SubjectCode))
            {
                if (!subjectEnrollmentsByCode.TryGetValue(token, out var bucket))
                {
                    bucket = [];
                    subjectEnrollmentsByCode[token] = bucket;
                }
                bucket.Add(se);
            }
        }

        var classEnrollmentsByClassId = classEnrollments
            .Where(c => !string.IsNullOrWhiteSpace(c.ClassId))
            .GroupBy(c => c.ClassId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var classEnrollmentsByCode = new Dictionary<string, List<LiveClassEnrollmentRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ce in classEnrollments)
        {
            foreach (var token in ExtractSubjectCodeTokens(ce.SubjectCode))
            {
                if (!classEnrollmentsByCode.TryGetValue(token, out var bucket))
                {
                    bucket = [];
                    classEnrollmentsByCode[token] = bucket;
                }
                bucket.Add(ce);
            }
        }

        var hydratedTermClasses = await scheduleHydrationTask;
        if (hydratedTermClasses is not null)
        {
            detail = detail with { EnrolledClasses = hydratedTermClasses };
        }

        var activeClassesByCode = new Dictionary<string, StudentEnrolledClassDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var ac in (detail.EnrolledClasses ?? []).Concat(rawEnrolledClasses))
        {
            foreach (var token in ExtractSubjectCodeTokens(ac.SubjectCode))
            {
                activeClassesByCode.TryAdd(token, ac);
            }
        }

        var hasBlockingHold = (detail.ActiveHolds ?? []).Any(h => h.BlocksGradeRelease);
        var builtSubjects = new List<(int Year, int Semester, StudentChecklistSubjectDto Subject)>();
        var consumedSubjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var consumedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var consumedClassEnrollmentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in intakeSubjects)
        {
            var year = item.AcademicYear > 0 ? item.AcademicYear : 1;
            var sem = item.Semester > 0 ? item.Semester : 1;
            var codeKey = NormalizeSubjectCode(item.Code);
            if (!string.IsNullOrWhiteSpace(item.Id)) consumedSubjectIds.Add(item.Id);
            if (!string.IsNullOrWhiteSpace(codeKey)) consumedCodes.Add(codeKey);

            var matchedSe = new List<LiveSubjectEnrollmentRow>();
            if (!string.IsNullOrWhiteSpace(item.Id) && subjectEnrollmentsBySubjectId.TryGetValue(item.Id, out var byId))
            {
                matchedSe.AddRange(byId);
            }
            if (!string.IsNullOrWhiteSpace(codeKey) && subjectEnrollmentsByCode.TryGetValue(codeKey, out var byCode))
            {
                foreach (var row in byCode)
                {
                    if (matchedSe.All(existing => !string.Equals(existing.Id, row.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedSe.Add(row);
                    }
                }
            }

            activeClassesByCode.TryGetValue(codeKey, out var activeClass);

            var matchedCe = new List<LiveClassEnrollmentRow>();
            foreach (var se in matchedSe)
            {
                if (!string.IsNullOrWhiteSpace(se.ClassId) && classEnrollmentsByClassId.TryGetValue(se.ClassId, out var ceByClass))
                {
                    foreach (var ce in ceByClass)
                    {
                        if (matchedCe.All(x => !string.Equals(x.Id, ce.Id, StringComparison.OrdinalIgnoreCase)))
                        {
                            matchedCe.Add(ce);
                        }
                    }
                }
            }
            if (activeClass is not null && !string.IsNullOrWhiteSpace(activeClass.EffectiveId)
                && classEnrollmentsByClassId.TryGetValue(activeClass.EffectiveId, out var ceByActiveClass))
            {
                foreach (var ce in ceByActiveClass)
                {
                    if (matchedCe.All(x => !string.Equals(x.Id, ce.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedCe.Add(ce);
                    }
                }
            }
            if (!string.IsNullOrWhiteSpace(codeKey) && classEnrollmentsByCode.TryGetValue(codeKey, out var ceByCode))
            {
                foreach (var ce in ceByCode)
                {
                    if (matchedCe.All(x => !string.Equals(x.Id, ce.Id, StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedCe.Add(ce);
                    }
                }
            }

            foreach (var ce in matchedCe)
            {
                consumedClassEnrollmentIds.Add(ce.Id);
            }

            var subjDto = BuildHydratedChecklistSubject(
                id: item.Id,
                code: item.Code,
                title: item.Title,
                units: item.Units > 0 ? item.Units : (item.Lecture + item.Laboratory),
                year: year,
                semester: sem,
                alreadyPassed: item.AlreadyPassed,
                isFailedRetake: item.IsFailedRetake,
                prerequisiteSatisfied: item.PrerequisiteSatisfied,
                missingPrerequisite: item.MissingPrerequisite,
                recommended: item.Recommended,
                matchedSubjectEnrollments: matchedSe,
                matchedClassEnrollments: matchedCe,
                activeClass: activeClass,
                detail: detail,
                hasBlockingHold: hasBlockingHold,
                intakeGrade: item.Grade,
                intakeGradeSymbol: item.GradeSymbol,
                intakeGradeOutcome: item.GradeOutcome,
                intakeGradeQualityPoints: item.GradeQualityPoints);

            builtSubjects.Add((year, sem, subjDto));
        }

        // Fallback / extra rows (supports SHS students without College CourseId, shifted subjects, or active classes)
        foreach (var se in allSubjectEnrollments)
        {
            var codeKey = NormalizeSubjectCode(se.SubjectCode);
            if ((!string.IsNullOrWhiteSpace(se.SubjectId) && consumedSubjectIds.Contains(se.SubjectId))
                || (!string.IsNullOrWhiteSpace(codeKey) && consumedCodes.Contains(codeKey)))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(se.SubjectId)) consumedSubjectIds.Add(se.SubjectId);
            if (!string.IsNullOrWhiteSpace(codeKey)) consumedCodes.Add(codeKey);

            var year = se.AcademicYear is > 0 ? se.AcademicYear.Value : (detail.AcademicYear > 0 ? detail.AcademicYear : 1);
            var sem = se.Semester is > 0 ? se.Semester.Value : (detail.CurrentSemester > 0 ? detail.CurrentSemester : 1);

            var matchedCe = new List<LiveClassEnrollmentRow>();
            if (!string.IsNullOrWhiteSpace(se.ClassId) && classEnrollmentsByClassId.TryGetValue(se.ClassId, out var ceByClass))
            {
                matchedCe.AddRange(ceByClass);
            }
            else if (!string.IsNullOrWhiteSpace(codeKey) && classEnrollmentsByCode.TryGetValue(codeKey, out var ceByCode))
            {
                matchedCe.AddRange(ceByCode);
            }
            foreach (var ce in matchedCe) consumedClassEnrollmentIds.Add(ce.Id);

            activeClassesByCode.TryGetValue(codeKey, out var activeClass);

            var subjDto = BuildHydratedChecklistSubject(
                id: se.SubjectId ?? se.Id,
                code: string.IsNullOrWhiteSpace(se.SubjectCode) ? $"SUBJ-{se.Id}" : se.SubjectCode,
                title: string.IsNullOrWhiteSpace(se.SubjectTitle) ? (se.SubjectCode ?? "Enrolled Subject") : se.SubjectTitle,
                units: se.Units,
                year: year,
                semester: sem,
                alreadyPassed: false,
                isFailedRetake: false,
                prerequisiteSatisfied: true,
                missingPrerequisite: string.Empty,
                recommended: false,
                matchedSubjectEnrollments: [se],
                matchedClassEnrollments: matchedCe,
                activeClass: activeClass,
                detail: detail,
                hasBlockingHold: hasBlockingHold);

            builtSubjects.Add((year, sem, subjDto));
        }

        foreach (var ce in classEnrollments)
        {
            if (consumedClassEnrollmentIds.Contains(ce.Id))
            {
                continue;
            }

            var codeKey = NormalizeSubjectCode(ce.SubjectCode);
            if (!string.IsNullOrWhiteSpace(codeKey) && consumedCodes.Contains(codeKey))
            {
                continue;
            }

            consumedClassEnrollmentIds.Add(ce.Id);
            if (!string.IsNullOrWhiteSpace(codeKey)) consumedCodes.Add(codeKey);

            var year = detail.AcademicYear > 0 ? detail.AcademicYear : 1;
            var sem = detail.CurrentSemester > 0 ? detail.CurrentSemester : 1;
            activeClassesByCode.TryGetValue(codeKey, out var activeClass);

            var subjDto = BuildHydratedChecklistSubject(
                id: !string.IsNullOrWhiteSpace(ce.ClassId) ? $"CLS-{ce.ClassId}" : $"CE-{ce.Id}",
                code: string.IsNullOrWhiteSpace(ce.SubjectCode) ? $"CLASS-{ce.ClassId ?? ce.Id}" : ce.SubjectCode,
                title: string.IsNullOrWhiteSpace(ce.SubjectTitle) ? (ce.SubjectCode ?? "Enrolled Class") : ce.SubjectTitle,
                units: activeClass?.Units ?? 0,
                year: year,
                semester: sem,
                alreadyPassed: false,
                isFailedRetake: false,
                prerequisiteSatisfied: true,
                missingPrerequisite: string.Empty,
                recommended: false,
                matchedSubjectEnrollments: [],
                matchedClassEnrollments: [ce],
                activeClass: activeClass,
                detail: detail,
                hasBlockingHold: hasBlockingHold);

            builtSubjects.Add((year, sem, subjDto));
        }

        foreach (var ac in (detail.EnrolledClasses ?? []).Concat(rawEnrolledClasses))
        {
            var codeKey = NormalizeSubjectCode(ac.SubjectCode);
            if (string.IsNullOrWhiteSpace(codeKey) || consumedCodes.Contains(codeKey))
            {
                continue;
            }

            consumedCodes.Add(codeKey);
            var year = detail.AcademicYear > 0 ? detail.AcademicYear : 1;
            var sem = detail.CurrentSemester > 0 ? detail.CurrentSemester : 1;

            var subjDto = BuildHydratedChecklistSubject(
                id: !string.IsNullOrWhiteSpace(ac.EffectiveId) ? $"CLS-{ac.EffectiveId}" : codeKey,
                code: ac.SubjectCode,
                title: string.IsNullOrWhiteSpace(ac.SubjectTitle) ? ac.SubjectCode : ac.SubjectTitle,
                units: ac.Units,
                year: year,
                semester: sem,
                alreadyPassed: false,
                isFailedRetake: false,
                prerequisiteSatisfied: true,
                missingPrerequisite: string.Empty,
                recommended: false,
                matchedSubjectEnrollments: [],
                matchedClassEnrollments: [],
                activeClass: ac,
                detail: detail,
                hasBlockingHold: hasBlockingHold);

            builtSubjects.Add((year, sem, subjDto));
        }

        if (builtSubjects.Count == 0)
        {
            return detail;
        }

        var checklist = builtSubjects
            .GroupBy(x => x.Year)
            .OrderBy(g => g.Key)
            .Select(yg => new StudentChecklistYearGroupDto(
                Year: yg.Key,
                Semesters: yg
                    .GroupBy(x => x.Semester)
                    .OrderBy(sg => sg.Key)
                    .Select(sg => new StudentChecklistSemesterGroupDto(
                        Semester: sg.Key,
                        Subjects: sg
                            .OrderBy(x => x.Subject.Code, StringComparer.OrdinalIgnoreCase)
                            .Select(x => x.Subject)
                            .ToList()))
                    .ToList()))
            .ToList();

        var updated = detail with { Checklist = checklist };

        if (updated.GradeReleasePeriods is null or { Count: 0 })
        {
            updated = updated with
            {
                GradeReleasePeriods = BuildLiveGradeReleasePeriods(updated, termEnrollments),
            };
        }

        return updated;
    }

    private static StudentChecklistSubjectDto BuildHydratedChecklistSubject(
        string id,
        string code,
        string title,
        double units,
        int year,
        int semester,
        bool alreadyPassed,
        bool isFailedRetake,
        bool prerequisiteSatisfied,
        string missingPrerequisite,
        bool recommended,
        List<LiveSubjectEnrollmentRow> matchedSubjectEnrollments,
        List<LiveClassEnrollmentRow> matchedClassEnrollments,
        StudentEnrolledClassDto? activeClass,
        StudentDetailDto detail,
        bool hasBlockingHold,
        string? intakeGrade = null,
        string? intakeGradeSymbol = null,
        string? intakeGradeOutcome = null,
        string? intakeGradeQualityPoints = null)
    {
        var bestCe = matchedClassEnrollments
            .OrderByDescending(c => !string.IsNullOrWhiteSpace(ResolveClassEnrollmentGrade(c)))
            .ThenByDescending(c => c.IsGradesVerified)
            .ThenByDescending(c => c.IsGradesFinalized)
            .ThenByDescending(c => int.TryParse(c.Id, out var cid) ? cid : 0)
            .FirstOrDefault();

        var latestSe = matchedSubjectEnrollments
            .OrderByDescending(s => !string.IsNullOrWhiteSpace(ResolveSubjectEnrollmentGrade(s)))
            .ThenByDescending(s => s.SchoolYear ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(s => s.Semester ?? 0)
            .ThenByDescending(s => int.TryParse(s.Id, out var sid) ? sid : 0)
            .FirstOrDefault();

        var subjectGrade = latestSe is not null ? ResolveSubjectEnrollmentGrade(latestSe) : null;
        var classGrade = bestCe is not null ? ResolveClassEnrollmentGrade(bestCe) : null;
        var resolvedIntakeGrade = ChecklistGwa.ResolveLiveGrade(intakeGradeSymbol, intakeGrade, intakeGradeQualityPoints);

        var finalGrade = !string.IsNullOrWhiteSpace(subjectGrade)
            ? subjectGrade
            : !string.IsNullOrWhiteSpace(classGrade)
                ? classGrade
                : !string.IsNullOrWhiteSpace(resolvedIntakeGrade)
                    ? resolvedIntakeGrade
                    : alreadyPassed
                        ? "Passed"
                        : isFailedRetake
                            ? "Failed"
                            : null;

        var resolvedSymbol = !string.IsNullOrWhiteSpace(latestSe?.GradeSymbol)
            ? latestSe.GradeSymbol
            : !string.IsNullOrWhiteSpace(bestCe?.GradeSymbol)
                ? bestCe.GradeSymbol
                : intakeGradeSymbol;
        var resolvedQualityPoints = !string.IsNullOrWhiteSpace(latestSe?.GradeQualityPoints)
            ? latestSe.GradeQualityPoints
            : !string.IsNullOrWhiteSpace(bestCe?.GradeQualityPoints)
                ? bestCe.GradeQualityPoints
                : intakeGradeQualityPoints;
        var rawOutcome = !string.IsNullOrWhiteSpace(latestSe?.GradeOutcome)
            ? latestSe.GradeOutcome
            : !string.IsNullOrWhiteSpace(bestCe?.GradeOutcome)
                ? bestCe.GradeOutcome
                : intakeGradeOutcome;

        var isEnrolled = alreadyPassed
            || isFailedRetake
            || matchedSubjectEnrollments.Count > 0
            || matchedClassEnrollments.Count > 0
            || activeClass is not null;

        var policy = ToChecklistPolicy(detail.GradingConfig);
        var evaluatedOutcome = ChecklistGwa.ResolveOutcome(
            finalGrade,
            resolvedSymbol,
            rawOutcome,
            classification: latestSe?.Classification ?? "internal",
            policy: policy);

        var isPassed = alreadyPassed
            || latestSe?.IsCredited == true
            || bestCe?.IsPassing == true
            || evaluatedOutcome == "pass";

        var isFailed = !isPassed && (
            isFailedRetake
            || bestCe?.IsPassing == false
            || evaluatedOutcome == "fail");

        var isDropped = !isPassed && !isFailed && evaluatedOutcome == "dropped";
        var isIncomplete = !isPassed && !isFailed && !isDropped && evaluatedOutcome == "incomplete";

        var status = isDropped
            ? "Dropped"
            : isIncomplete
                ? "Incomplete"
                : isPassed
                    ? "Completed"
                    : isFailed
                        ? "Failed"
                        : isEnrolled
                            ? "In Progress"
                            : "Not Completed";

        string? remarks = !string.IsNullOrWhiteSpace(latestSe?.Remarks)
            ? latestSe.Remarks.Trim()
            : !string.IsNullOrWhiteSpace(bestCe?.Remarks)
                ? bestCe.Remarks.Trim()
                : null;
        if (string.IsNullOrWhiteSpace(remarks) && bestCe is not null && string.IsNullOrWhiteSpace(classGrade) && string.IsNullOrWhiteSpace(subjectGrade))
        {
            var partials = new List<string>();
            if (!string.IsNullOrWhiteSpace(bestCe.PrelimGrade)) partials.Add($"Prelim {bestCe.PrelimGrade}");
            if (!string.IsNullOrWhiteSpace(bestCe.MidtermGrade)) partials.Add($"Midterm {bestCe.MidtermGrade}");
            if (partials.Count > 0)
            {
                remarks = string.Join(" · ", partials);
            }
        }
        if (string.IsNullOrWhiteSpace(remarks))
        {
            if (status == "In Progress" && activeClass is not null)
            {
                var sectionPart = string.IsNullOrWhiteSpace(activeClass.Section) ? "Enrolled" : activeClass.Section;
                var facultyPart = string.IsNullOrWhiteSpace(activeClass.FacultyName) || activeClass.FacultyName == "TBA"
                    ? string.Empty
                    : $" · {activeClass.FacultyName}";
                remarks = $"Currently enrolled ({sectionPart}{facultyPart})";
            }
            else if (status == "In Progress" && latestSe is not null && !string.IsNullOrWhiteSpace(latestSe.SchoolYear))
            {
                remarks = $"Enrolled ({latestSe.SchoolYear} · Sem {latestSe.Semester ?? semester})";
            }
            else if (isFailed)
            {
                remarks = "Failed — retake required";
            }
            else if (!isEnrolled && !prerequisiteSatisfied && !string.IsNullOrWhiteSpace(missingPrerequisite))
            {
                remarks = $"Prerequisite required: {missingPrerequisite}";
            }
            else if (!isEnrolled && recommended)
            {
                remarks = "Recommended for current term";
            }
        }

        var resolvedOutcome = !string.IsNullOrWhiteSpace(rawOutcome)
            ? rawOutcome.Trim().ToLowerInvariant()
            : isDropped
                ? "dropped"
                : isIncomplete
                    ? "incomplete"
                    : isPassed
                        ? "pass"
                        : isFailed
                            ? "fail"
                            : null;

        StudentSubjectVisibilityDto visibility;
        if (!string.IsNullOrWhiteSpace(finalGrade))
        {
            if (hasBlockingHold)
            {
                visibility = new StudentSubjectVisibilityDto(
                    "blocked_by_hold",
                    false,
                    null,
                    null,
                    "Grade hidden on student portal due to an active grade-release hold.");
            }
            else if (bestCe is not null && !bestCe.IsGradesVerified && !bestCe.IsGradesFinalized && !alreadyPassed && !isFailedRetake)
            {
                visibility = new StudentSubjectVisibilityDto(
                    "draft",
                    false,
                    null,
                    null,
                    "Grade recorded by faculty; awaiting finalization and publish.");
            }
            else if (!detail.IsCleared)
            {
                visibility = new StudentSubjectVisibilityDto(
                    "awaiting_clearance",
                    false,
                    null,
                    null,
                    "Grade recorded; awaiting term clearance for student visibility.");
            }
            else if (isFailed)
            {
                visibility = new StudentSubjectVisibilityDto(
                    "visible",
                    true,
                    finalGrade,
                    remarks,
                    "Failed grade visible on student checklist — retake required.",
                    resolvedSymbol,
                    resolvedOutcome);
            }
            else
            {
                visibility = new StudentSubjectVisibilityDto(
                    "visible",
                    true,
                    finalGrade,
                    remarks,
                    "Completed and visible on the student checklist.",
                    resolvedSymbol,
                    resolvedOutcome);
            }
        }
        else if (isEnrolled)
        {
            visibility = new StudentSubjectVisibilityDto(
                "no_grade",
                false,
                null,
                null,
                "Currently enrolled — final grade has not been submitted yet.");
        }
        else
        {
            var reason = !prerequisiteSatisfied && !string.IsNullOrWhiteSpace(missingPrerequisite)
                ? $"Prerequisite required: {missingPrerequisite}"
                : recommended
                    ? "Recommended for the current academic term."
                    : "Subject not yet taken.";
            visibility = new StudentSubjectVisibilityDto("not_enrolled", false, null, null, reason);
        }

        var history = new List<StudentChecklistHistoryDto>();
        if (matchedSubjectEnrollments.Count > 0)
        {
            foreach (var se in matchedSubjectEnrollments.OrderByDescending(s => s.SchoolYear ?? string.Empty).ThenByDescending(s => s.Semester ?? 0))
            {
                var ceForTake = !string.IsNullOrWhiteSpace(se.ClassId)
                    ? matchedClassEnrollments.FirstOrDefault(c => string.Equals(c.ClassId, se.ClassId, StringComparison.OrdinalIgnoreCase))
                    : null;
                var takeGrade = ResolveSubjectEnrollmentGrade(se)
                    ?? (ceForTake is not null ? ResolveClassEnrollmentGrade(ceForTake) : null)
                    ?? (matchedSubjectEnrollments.Count == 1 ? finalGrade : null);
                history.Add(new StudentChecklistHistoryDto(
                    Id: se.Id,
                    Grade: takeGrade,
                    Remarks: se.Remarks ?? ceForTake?.Remarks ?? remarks,
                    Classification: string.IsNullOrWhiteSpace(se.Classification) ? "internal" : se.Classification,
                    SchoolName: null,
                    ExternalSubjectCode: null,
                    ExternalSubjectTitle: null,
                    ExternalSubjectUnits: null,
                    SchoolYear: se.SchoolYear ?? detail.CurrentSchoolYear,
                    Semester: se.Semester ?? semester,
                    AcademicYear: se.AcademicYear ?? year,
                    Visibility: visibility,
                    GradeSymbol: se.GradeSymbol ?? ceForTake?.GradeSymbol,
                    GradeOutcome: se.GradeOutcome ?? ceForTake?.GradeOutcome,
                    GradeQualityPoints: se.GradeQualityPoints ?? ceForTake?.GradeQualityPoints));
            }
        }
        else if (matchedClassEnrollments.Count > 0)
        {
            foreach (var ce in matchedClassEnrollments.OrderByDescending(c => int.TryParse(c.Id, out var cid) ? cid : 0))
            {
                history.Add(new StudentChecklistHistoryDto(
                    Id: $"CE-{ce.Id}",
                    Grade: ResolveClassEnrollmentGrade(ce) ?? finalGrade,
                    Remarks: ce.Remarks ?? remarks,
                    Classification: "internal",
                    SchoolName: null,
                    ExternalSubjectCode: null,
                    ExternalSubjectTitle: null,
                    ExternalSubjectUnits: null,
                    SchoolYear: detail.CurrentSchoolYear,
                    Semester: semester,
                    AcademicYear: year,
                    Visibility: visibility,
                    GradeSymbol: ce.GradeSymbol,
                    GradeOutcome: ce.GradeOutcome));
            }
        }
        else if (isEnrolled)
        {
            history.Add(new StudentChecklistHistoryDto(
                Id: activeClass is not null && !string.IsNullOrWhiteSpace(activeClass.EffectiveId) ? $"CLS-{activeClass.EffectiveId}" : $"CHK-{id}",
                Grade: finalGrade,
                Remarks: remarks,
                Classification: "internal",
                SchoolName: null,
                ExternalSubjectCode: null,
                ExternalSubjectTitle: null,
                ExternalSubjectUnits: null,
                SchoolYear: detail.CurrentSchoolYear,
                Semester: semester,
                AcademicYear: year,
                Visibility: visibility));
        }

        return new StudentChecklistSubjectDto(
            Id: id,
            EnrollmentId: latestSe?.Id ?? history.FirstOrDefault()?.Id,
            IsEnrolled: isEnrolled,
            Code: code,
            Title: title,
            Units: ChecklistGwa.ValidUnits(units) is not null ? units : bestCe?.SubjectUnits ?? 0,
            Classification: isEnrolled ? (string.IsNullOrWhiteSpace(latestSe?.Classification) ? "internal" : latestSe.Classification) : null,
            Status: status,
            Grade: finalGrade,
            Remarks: remarks,
            Visibility: visibility,
            History: history,
            SchoolYear: latestSe?.SchoolYear ?? (activeClass is not null ? detail.CurrentSchoolYear : null),
            Semester: latestSe?.Semester ?? semester,
            AcademicYear: latestSe?.AcademicYear ?? year,
            GradeSymbol: resolvedSymbol,
            GradeOutcome: resolvedOutcome,
            GradeQualityPoints: resolvedQualityPoints);
    }

    private static List<StudentGradeReleasePeriodDto> BuildLiveGradeReleasePeriods(
        StudentDetailDto detail,
        List<LiveTermEnrollmentRow> termEnrollments)
    {
        var enrolledSubjects = (detail.Checklist ?? [])
            .SelectMany(y => y.Semesters)
            .SelectMany(s => s.Subjects)
            .Where(s => s.IsEnrolled)
            .ToList();

        var termKeys = new List<(string SchoolYear, int Semester)>();
        foreach (var te in termEnrollments)
        {
            if (!string.IsNullOrWhiteSpace(te.SchoolYear))
            {
                var sem = te.Semester is > 0 ? te.Semester.Value : 1;
                if (!termKeys.Any(k => string.Equals(k.SchoolYear, te.SchoolYear, StringComparison.OrdinalIgnoreCase) && k.Semester == sem))
                {
                    termKeys.Add((te.SchoolYear, sem));
                }
            }
        }

        foreach (var sub in enrolledSubjects)
        {
            if (!string.IsNullOrWhiteSpace(sub.SchoolYear))
            {
                var sem = sub.Semester is > 0 ? sub.Semester.Value : 1;
                if (!termKeys.Any(k => string.Equals(k.SchoolYear, sub.SchoolYear, StringComparison.OrdinalIgnoreCase) && k.Semester == sem))
                {
                    termKeys.Add((sub.SchoolYear, sem));
                }
            }
        }

        if (termKeys.Count == 0)
        {
            return [];
        }

        var blockedByHold = (detail.ActiveHolds ?? []).Any(h => h.BlocksGradeRelease);
        var currentSy = detail.CurrentSchoolYear ?? termKeys[0].SchoolYear;
        var currentSem = detail.CurrentSemester > 0 ? detail.CurrentSemester : termKeys[0].Semester;

        return termKeys
            .OrderByDescending(k => k.SchoolYear, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(k => k.Semester)
            .Select(k =>
            {
                var subjectsForTerm = enrolledSubjects
                    .Where(s => string.Equals(s.SchoolYear, k.SchoolYear, StringComparison.OrdinalIgnoreCase) && (s.Semester ?? 1) == k.Semester)
                    .ToList();
                var gradedCount = subjectsForTerm.Count(s => !string.IsNullOrWhiteSpace(s.Grade));
                var visibleCount = subjectsForTerm.Count(s => s.Visibility?.IsVisibleToStudent == true);
                var missingItems = subjectsForTerm.Where(s => string.IsNullOrWhiteSpace(s.Grade)).Select(s => s.Code).ToList();
                var isCurrent = string.Equals(k.SchoolYear, currentSy, StringComparison.OrdinalIgnoreCase) && k.Semester == currentSem;

                return new StudentGradeReleasePeriodDto(
                    SchoolYear: k.SchoolYear,
                    Semester: k.Semester,
                    IsCurrent: isCurrent,
                    ClearanceRequired: true,
                    BlockedByHold: blockedByHold,
                    Clearance: new StudentGradeClearanceRecordDto(
                        detail.IsCleared,
                        detail.IsCleared ? "Cleared for term" : "Pending clearance",
                        null,
                        null),
                    Total: subjectsForTerm.Count,
                    Graded: gradedCount,
                    Missing: missingItems.Count,
                    MissingItems: missingItems,
                    PublishedAt: visibleCount > 0 ? "Visible" : null,
                    Revision: visibleCount > 0 ? 1 : null,
                    NeedsCorrectionReason: false,
                    HasChanges: subjectsForTerm.Any(s => s.Visibility?.State == "draft"),
                    PendingChanges: [],
                    IsPartialRelease: visibleCount > 0 && missingItems.Count > 0,
                    PublishedGradedCount: visibleCount,
                    NotificationSummary: null,
                    Events: []);
            })
            .ToList();
    }

    private static List<LiveTermEnrollmentRow> ParseLiveTermEnrollments(JsonDocument? doc)
    {
        var result = new List<LiveTermEnrollmentRow>();
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var dataEl)
            || dataEl.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in dataEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var id = ReadJsonString(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;

            var schoolYear = ReadJsonString(item, "school_year");
            var semester = ReadJsonInt(item, "semester");
            var academicYear = ReadJsonInt(item, "academic_year");
            var status = ReadJsonString(item, "status");
            var courseId = ReadJsonString(item, "course_id");
            if (string.IsNullOrWhiteSpace(courseId) && item.TryGetProperty("course", out var courseObj) && courseObj.ValueKind == JsonValueKind.Object)
            {
                courseId = ReadJsonString(courseObj, "id");
            }

            var subjects = new List<LiveSubjectEnrollmentRow>();
            if (item.TryGetProperty("subjects_enrolled", out var seArr) && seArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var se in seArr.EnumerateArray())
                {
                    if (se.ValueKind != JsonValueKind.Object) continue;
                    var seId = ReadJsonString(se, "id");
                    if (string.IsNullOrWhiteSpace(seId)) continue;

                    string? subCode = null;
                    string? subTitle = null;
                    double subUnits = 0;
                    if (se.TryGetProperty("subject", out var subObj) && subObj.ValueKind == JsonValueKind.Object)
                    {
                        subCode = ReadJsonString(subObj, "code");
                        subTitle = ReadJsonString(subObj, "title");
                        subUnits = ReadJsonDouble(subObj, "units")
                            ?? ((ReadJsonDouble(subObj, "lecture") ?? 0) + (ReadJsonDouble(subObj, "laboratory") ?? 0));
                    }

                    string? section = null;
                    string? facultyName = null;
                    if (se.TryGetProperty("class", out var clsObj) && clsObj.ValueKind == JsonValueKind.Object)
                    {
                        section = ReadJsonString(clsObj, "section");
                        if (clsObj.TryGetProperty("faculty", out var facObj) && facObj.ValueKind == JsonValueKind.Object)
                        {
                            facultyName = ReadJsonString(facObj, "full_name");
                        }
                    }

                    subjects.Add(new LiveSubjectEnrollmentRow(
                        Id: seId,
                        SubjectId: ReadJsonString(se, "subject_id"),
                        ClassId: ReadJsonString(se, "class_id"),
                        SchoolYear: ReadJsonString(se, "school_year") ?? schoolYear,
                        Semester: ReadJsonInt(se, "semester") ?? semester,
                        AcademicYear: ReadJsonInt(se, "academic_year") ?? academicYear,
                        SubjectCode: subCode,
                        SubjectTitle: subTitle,
                        Units: subUnits,
                        Section: section,
                        FacultyName: facultyName,
                        Grade: ReadJsonString(se, "grade"),
                        GradeSymbol: ReadJsonString(se, "grade_symbol"),
                        GradeOutcome: ReadJsonString(se, "grade_outcome"),
                        GradeQualityPoints: ReadJsonString(se, "grade_quality_points"),
                        Remarks: ReadJsonString(se, "remarks"),
                        Classification: ReadJsonString(se, "classification"),
                        IsCredited: ReadJsonBool(se, "is_credited") ?? false));
                }
            }

            result.Add(new LiveTermEnrollmentRow(id, status, schoolYear, semester, academicYear, courseId, subjects));
        }

        return result;
    }

    private static List<LiveClassEnrollmentRow> ParseLiveClassEnrollments(JsonDocument? doc)
    {
        var result = new List<LiveClassEnrollmentRow>();
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var dataEl)
            || dataEl.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (var item in dataEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var id = ReadJsonString(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;

            string? subjectCode = null;
            string? subjectTitle = null;
            string? section = null;
            string? facultyName = null;
            double? subjectUnits = null;
            if (item.TryGetProperty("class", out var clsObj) && clsObj.ValueKind == JsonValueKind.Object)
            {
                subjectCode = ReadJsonString(clsObj, "subject_code");
                subjectTitle = ReadJsonString(clsObj, "subject_title");
                section = ReadJsonString(clsObj, "section");
                facultyName = ReadJsonString(clsObj, "faculty");
                subjectUnits = ReadJsonDouble(clsObj, "subject_units") ?? ReadJsonDouble(clsObj, "units");
                if (subjectUnits is null && clsObj.TryGetProperty("subject", out var subject) && subject.ValueKind == JsonValueKind.Object)
                {
                    subjectUnits = ReadJsonDouble(subject, "units")
                        ?? ((ReadJsonDouble(subject, "lecture") ?? 0) + (ReadJsonDouble(subject, "laboratory") ?? 0));
                }
            }

            result.Add(new LiveClassEnrollmentRow(
                Id: id,
                ClassId: ReadJsonString(item, "class_id"),
                IsActive: ReadJsonBool(item, "status") ?? true,
                Remarks: ReadJsonString(item, "remarks"),
                PrelimGrade: ReadJsonString(item, "prelim_grade"),
                MidtermGrade: ReadJsonString(item, "midterm_grade"),
                SubjectUnits: subjectUnits,
                TotalAverage: ReadJsonString(item, "total_average"),
                GradeSymbol: ReadJsonString(item, "grade_symbol") ?? ReadJsonString(item, "letter_grade"),
                GradeOutcome: ReadJsonString(item, "grade_outcome"),
                GradeQualityPoints: ReadJsonString(item, "grade_quality_points") ?? ReadJsonString(item, "grade_point"),
                IsPassing: ReadJsonBool(item, "is_passing"),
                IsGradesFinalized: ReadJsonBool(item, "is_grades_finalized") ?? false,
                IsGradesVerified: ReadJsonBool(item, "is_grades_verified") ?? false,
                SubjectCode: subjectCode,
                SubjectTitle: subjectTitle,
                Section: section,
                FacultyName: facultyName,
                CreatedAt: ReadJsonString(item, "created_at")));
        }

        return result;
    }

    private static string? ResolveClassEnrollmentGrade(LiveClassEnrollmentRow ce) =>
        ChecklistGwa.ResolveLiveGrade(ce.GradeSymbol, ce.TotalAverage, ce.GradeQualityPoints);

    private static string? ResolveSubjectEnrollmentGrade(LiveSubjectEnrollmentRow se) =>
        ChecklistGwa.ResolveLiveGrade(se.GradeSymbol, se.Grade, se.GradeQualityPoints);

    private async Task<List<T>> FetchAllPaginatedAsync<T>(
        string baseRelativePath,
        Func<JsonDocument?, List<T>> parser,
        CancellationToken ct,
        int maxPages = 5)
    {
        var items = new List<T>();
        var lastPage = 1;

        for (var page = 1; page <= lastPage && page <= maxPages; page++)
        {
            var path = page == 1
                ? baseRelativePath
                : $"{baseRelativePath}{(baseRelativePath.Contains('?') ? "&" : "?")}page={page}";
            using var doc = await SendGetJsonAsync(path, ct);
            if (doc is null)
            {
                break;
            }

            items.AddRange(parser(doc));

            if (page == 1
                && doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("meta", out var metaEl)
                && metaEl.ValueKind == JsonValueKind.Object)
            {
                lastPage = Math.Clamp(ReadJsonInt(metaEl, "last_page") ?? 1, 1, maxPages);
            }
        }

        return items;
    }

    private static string NormalizeSubjectCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        return string.Join(" ", raw.Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static IEnumerable<string> ExtractSubjectCodeTokens(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;
        var full = NormalizeSubjectCode(raw);
        if (!string.IsNullOrWhiteSpace(full)) yield return full;

        var parts = raw.Split([',', ';', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1)
        {
            foreach (var p in parts)
            {
                var norm = NormalizeSubjectCode(p);
                if (!string.IsNullOrWhiteSpace(norm) && !string.Equals(norm, full, StringComparison.OrdinalIgnoreCase))
                {
                    yield return norm;
                }
            }
        }
    }

    private static string? ReadJsonString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static int? ReadJsonInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var i)) return i;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static double? ReadJsonDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d)) return d;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    private static bool? ReadJsonBool(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetInt32(out var n) ? n != 0 : null,
            JsonValueKind.String => el.GetString()?.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" => true,
                "false" or "0" or "no" => false,
                _ => null,
            },
            _ => null,
        };
    }

    private async Task<JsonDocument?> SendGetJsonAsync(string relativePath, CancellationToken ct)
    {
        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return null;
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Get, relativePath);
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch
        {
            return null;
        }
    }

    public async Task<ApiResult<(string Message, string? CreatedId)>> CreateStudentWithIdAsync(CreateStudentRequest req, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var nextNum = _previewDetails.Select(d => int.TryParse(d.Id, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
            var nextId = nextNum.ToString(CultureInfo.InvariantCulture);
            var courseMap = BuildPreviewOptions().Courses!.ToDictionary(c => c.Id, c => (c.Code, c.Title));
            var courseKey = req.CourseId?.ToString(CultureInfo.InvariantCulture) ?? "1";
            var (code, title) = courseMap.TryGetValue(courseKey, out var c) ? c : ("BSCS", "BS Computer Science");
            var fullName = string.Join(" ", new[] { req.FirstName, req.MiddleName, req.LastName, req.Suffix }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var resolvedSid = string.IsNullOrWhiteSpace(req.StudentId)
                ? $"{DateTime.Now:yyyy}-{Random.Shared.Next(1000, 9999)}"
                : req.StudentId.Trim();

            var linkedUser = req.ProvisionPortalAccount == true && !string.IsNullOrWhiteSpace(req.Email)
                ? new StudentLinkedUserDto((100 + nextNum).ToString(CultureInfo.InvariantCulture), fullName, req.Email.Trim(), "Student", false, true, true)
                : null;

            var dossier = BuildDefaultDossier(nextId, req.StudentType, allMissing: true);

            var created = new StudentDetailDto(
                Id: nextId,
                StudentId: resolvedSid,
                Lrn: req.Lrn ?? string.Empty,
                FirstName: req.FirstName.Trim(),
                MiddleName: req.MiddleName?.Trim() ?? string.Empty,
                LastName: req.LastName.Trim(),
                Suffix: req.Suffix?.Trim() ?? string.Empty,
                FullName: fullName,
                StudentType: req.StudentType,
                StudentTypeLabel: FormatTypeLabel(req.StudentType),
                CourseId: courseKey,
                Program: code,
                ProgramTitle: title,
                AcademicYear: req.AcademicYear,
                YearLevel: FormatYearLabel(req.AcademicYear),
                StatusKey: req.Status,
                Status: FormatStatusLabel(req.Status),
                ScholarshipType: req.ScholarshipType ?? string.Empty,
                ScholarshipDetails: req.ScholarshipDetails ?? string.Empty,
                Remarks: req.Remarks ?? string.Empty,
                Email: req.Email?.Trim() ?? string.Empty,
                Phone: req.Phone?.Trim() ?? string.Empty,
                BirthDate: req.BirthDate ?? string.Empty,
                BirthDateLabel: FormatDateLabel(req.BirthDate),
                Gender: req.Gender ?? "Male",
                CivilStatus: req.CivilStatus ?? "Single",
                Nationality: req.Nationality ?? "Filipino",
                Religion: req.Religion ?? string.Empty,
                Address: req.CurrentAddress ?? req.Address ?? string.Empty,
                EmergencyContactName: req.EmergencyContactName ?? string.Empty,
                EmergencyContactPhone: req.EmergencyContactPhone ?? string.Empty,
                EmergencyContactRelationship: req.EmergencyContactRelationship ?? string.Empty,
                FatherName: req.FatherName ?? string.Empty,
                FatherContact: req.FatherContact ?? string.Empty,
                MotherName: req.MotherName ?? string.Empty,
                MotherContact: req.MotherContact ?? string.Empty,
                GuardianName: req.GuardianName ?? string.Empty,
                GuardianRelationship: req.GuardianRelationship ?? string.Empty,
                GuardianContact: req.GuardianContact ?? string.Empty,
                SeniorHighSchool: req.SeniorHighSchool ?? string.Empty,
                CollegeSchool: req.CollegeSchool ?? string.Empty,
                LinkedUser: linkedUser,
                IsCleared: true,
                OverallTuition: 0,
                TotalPaid: 0,
                Balance: 0,
                CollectionPercent: 100,
                ActiveHolds: [],
                EnrolledClasses: [],
                RecentPayments: [],
                Documents: dossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
                Birthplace: req.Birthplace,
                Citizenship: req.Citizenship ?? req.Nationality ?? "Filipino",
                CurrentAddress: req.CurrentAddress ?? req.Address,
                PermanentAddress: req.PermanentAddress,
                Facebook: req.Facebook,
                EmergencyContactAddress: req.EmergencyContactAddress,
                FatherOccupation: req.FatherOccupation,
                FatherEmail: req.FatherEmail,
                MotherOccupation: req.MotherOccupation,
                MotherEmail: req.MotherEmail,
                GuardianEmail: req.GuardianEmail,
                FamilyAddress: req.FamilyAddress,
                ElementarySchool: req.ElementarySchool,
                ElementaryGraduateYear: req.ElementaryGraduateYear,
                JuniorHighSchool: req.JuniorHighSchool,
                JuniorHighGraduateYear: req.JuniorHighGraduateYear,
                SeniorHighGraduateYear: req.SeniorHighGraduateYear,
                CollegeCourse: req.CollegeCourse,
                CollegeYearGraduated: req.CollegeYearGraduated,
                VocationalSchool: req.VocationalSchool,
                VocationalCourse: req.VocationalCourse,
                VocationalYearGraduated: req.VocationalYearGraduated,
                RegionOfOrigin: req.RegionOfOrigin,
                ProvinceOfOrigin: req.ProvinceOfOrigin,
                CityOfOrigin: req.CityOfOrigin,
                Ethnicity: req.Ethnicity,
                IsIndigenousPerson: req.IsIndigenousPerson ?? false,
                IndigenousGroup: req.IndigenousGroup,
                IsPwd: req.IsPwd ?? false,
                PwdType: req.PwdType,
                IsSoloParent: req.IsSoloParent ?? false,
                IsSoloParentDependent: req.IsSoloParentDependent ?? false,
                FamilyIncomeBracket: req.FamilyIncomeBracket,
                CurrentSchoolYear: "2025 - 2026",
                CurrentSemester: 1,
                PaymentStatus: "Unassessed",
                Dossier: dossier,
                Checklist: BuildCourseChecklist(code, passedCount: 0),
                NonCreditedSubjects: [],
                GradeReleaseSettings: new StudentGradeReleaseSettingsDto(true, true, true, true),
                GradeReleasePeriods: [],
                IdChanges: [],
                AuditLogs:
                [
                    new StudentAuditEntryDto("1", "created", $"Created student profile ({resolvedSid})", _session.User?.Name ?? "Administrator", "Just now"),
                ],
                CreatedAt: DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture),
                UpdatedAt: "Just now",
                IsTrashed: false);

            _previewDetails.Insert(0, created with { ProfileCompletion = ComputeProfileCompletion(created) });
            return ApiResult<(string, string?)>.Success(($"Created student record for {fullName} ({resolvedSid}).", nextId));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<(string, string?)>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, "/api/v1/admin/students");
            request.Content = new StringContent(
                JsonSerializer.Serialize(req, StudentManagementJsonContext.Default.CreateStudentRequest),
                Encoding.UTF8,
                "application/json");
            using var response = await _httpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            SimpleMessageResponse? parsed = null;
            try
            {
                parsed = JsonSerializer.Deserialize(body, StudentManagementJsonContext.Default.SimpleMessageResponse);
            }
            catch
            {
            }

            if (response.IsSuccessStatusCode)
            {
                InvalidateCaches();
                return ApiResult<(string, string?)>.Success((parsed?.Message ?? "Student created successfully.", parsed?.Id), response.StatusCode);
            }

            return ApiResult<(string, string?)>.Failure(
                ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, $"Create failed (HTTP {(int)response.StatusCode})."),
                status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<(string, string?)>.Failure(ApiErrorParser.DescribeTransportException(ex, "create this student"));
        }
    }

    public async Task<ApiResult<string>> CreateStudentAsync(CreateStudentRequest req, CancellationToken ct = default)
    {
        var res = await CreateStudentWithIdAsync(req, ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data.Message, res.StatusCode ?? HttpStatusCode.OK)
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not create student.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> UpdateStudentAsync(string id, UpdateStudentRequest req, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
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
            var typeKey = req.StudentType ?? cur.StudentType;

            var courseIdStr = req.CourseId?.ToString(CultureInfo.InvariantCulture) ?? cur.CourseId;
            var courseOpt = BuildPreviewOptions().Courses!.FirstOrDefault(c => c.Id == courseIdStr);

            var logs = new List<StudentAuditEntryDto>(cur.AuditLogs ?? []);
            logs.Insert(0, new StudentAuditEntryDto(
                (logs.Count + 1).ToString(CultureInfo.InvariantCulture),
                "updated",
                "Updated student profile details",
                _session.User?.Name ?? "Administrator",
                "Just now"));

            var updated = cur with
            {
                StudentId = req.StudentId ?? cur.StudentId,
                Lrn = req.Lrn ?? cur.Lrn,
                FirstName = first,
                MiddleName = middle,
                LastName = last,
                Suffix = suffix,
                FullName = full,
                StudentType = typeKey,
                StudentTypeLabel = FormatTypeLabel(typeKey),
                CourseId = courseIdStr,
                Program = courseOpt?.Code ?? cur.Program,
                ProgramTitle = courseOpt?.Title ?? cur.ProgramTitle,
                AcademicYear = year,
                YearLevel = FormatYearLabel(year),
                StatusKey = statusKey,
                Status = FormatStatusLabel(statusKey),
                Email = req.Email ?? cur.Email,
                Phone = req.Phone ?? cur.Phone,
                Gender = req.Gender ?? cur.Gender,
                BirthDate = req.BirthDate ?? cur.BirthDate,
                BirthDateLabel = req.BirthDate is not null ? FormatDateLabel(req.BirthDate) : cur.BirthDateLabel,
                CivilStatus = req.CivilStatus ?? cur.CivilStatus,
                Nationality = req.Nationality ?? cur.Nationality,
                Citizenship = req.Citizenship ?? cur.Citizenship,
                Religion = req.Religion ?? cur.Religion,
                Birthplace = req.Birthplace ?? cur.Birthplace,
                Address = req.CurrentAddress ?? req.Address ?? cur.Address,
                CurrentAddress = req.CurrentAddress ?? req.Address ?? cur.CurrentAddress,
                PermanentAddress = req.PermanentAddress ?? cur.PermanentAddress,
                Facebook = req.Facebook ?? cur.Facebook,
                EmergencyContactName = req.EmergencyContactName ?? cur.EmergencyContactName,
                EmergencyContactPhone = req.EmergencyContactPhone ?? cur.EmergencyContactPhone,
                EmergencyContactRelationship = req.EmergencyContactRelationship ?? cur.EmergencyContactRelationship,
                EmergencyContactAddress = req.EmergencyContactAddress ?? cur.EmergencyContactAddress,
                FatherName = req.FatherName ?? cur.FatherName,
                FatherOccupation = req.FatherOccupation ?? cur.FatherOccupation,
                FatherContact = req.FatherContact ?? cur.FatherContact,
                FatherEmail = req.FatherEmail ?? cur.FatherEmail,
                MotherName = req.MotherName ?? cur.MotherName,
                MotherOccupation = req.MotherOccupation ?? cur.MotherOccupation,
                MotherContact = req.MotherContact ?? cur.MotherContact,
                MotherEmail = req.MotherEmail ?? cur.MotherEmail,
                GuardianName = req.GuardianName ?? cur.GuardianName,
                GuardianRelationship = req.GuardianRelationship ?? cur.GuardianRelationship,
                GuardianContact = req.GuardianContact ?? cur.GuardianContact,
                GuardianEmail = req.GuardianEmail ?? cur.GuardianEmail,
                FamilyAddress = req.FamilyAddress ?? cur.FamilyAddress,
                ElementarySchool = req.ElementarySchool ?? cur.ElementarySchool,
                ElementaryGraduateYear = req.ElementaryGraduateYear ?? cur.ElementaryGraduateYear,
                JuniorHighSchool = req.JuniorHighSchool ?? cur.JuniorHighSchool,
                JuniorHighGraduateYear = req.JuniorHighGraduateYear ?? cur.JuniorHighGraduateYear,
                SeniorHighSchool = req.SeniorHighSchool ?? cur.SeniorHighSchool,
                SeniorHighGraduateYear = req.SeniorHighGraduateYear ?? cur.SeniorHighGraduateYear,
                CollegeSchool = req.CollegeSchool ?? cur.CollegeSchool,
                CollegeCourse = req.CollegeCourse ?? cur.CollegeCourse,
                CollegeYearGraduated = req.CollegeYearGraduated ?? cur.CollegeYearGraduated,
                VocationalSchool = req.VocationalSchool ?? cur.VocationalSchool,
                VocationalCourse = req.VocationalCourse ?? cur.VocationalCourse,
                VocationalYearGraduated = req.VocationalYearGraduated ?? cur.VocationalYearGraduated,
                ScholarshipType = req.ScholarshipType ?? cur.ScholarshipType,
                ScholarshipDetails = req.ScholarshipDetails ?? cur.ScholarshipDetails,
                RegionOfOrigin = req.RegionOfOrigin ?? cur.RegionOfOrigin,
                ProvinceOfOrigin = req.ProvinceOfOrigin ?? cur.ProvinceOfOrigin,
                CityOfOrigin = req.CityOfOrigin ?? cur.CityOfOrigin,
                Ethnicity = req.Ethnicity ?? cur.Ethnicity,
                IsIndigenousPerson = req.IsIndigenousPerson ?? cur.IsIndigenousPerson,
                IndigenousGroup = req.IndigenousGroup ?? cur.IndigenousGroup,
                IsPwd = req.IsPwd ?? cur.IsPwd,
                PwdType = req.PwdType ?? cur.PwdType,
                IsSoloParent = req.IsSoloParent ?? cur.IsSoloParent,
                IsSoloParentDependent = req.IsSoloParentDependent ?? cur.IsSoloParentDependent,
                FamilyIncomeBracket = req.FamilyIncomeBracket ?? cur.FamilyIncomeBracket,
                GraduationSchoolYear = req.GraduationSchoolYear ?? cur.GraduationSchoolYear,
                GraduationSemester = req.GraduationSemester ?? cur.GraduationSemester,
                HonorsReceived = req.HonorsReceived ?? cur.HonorsReceived,
                EmploymentStatus = req.EmploymentStatus ?? cur.EmploymentStatus,
                EmployerName = req.EmployerName ?? cur.EmployerName,
                Remarks = req.Remarks ?? cur.Remarks,
                AuditLogs = logs,
                UpdatedAt = "Just now",
            };

            _previewDetails[idx] = updated with { ProfileCompletion = ComputeProfileCompletion(updated) };
            return ApiResult<string>.Success($"Updated {full}.");
        }

        return await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/records/students/{Uri.EscapeDataString(id)}",
            req,
            StudentManagementJsonContext.Default.UpdateStudentRequest,
            ct);
    }

    public async Task<ApiResult<string>> QuickUpdateStudentAsync(string id, string status, int academicYear, CancellationToken ct = default)
    {
        return await UpdateStudentAsync(id, new UpdateStudentRequest(Status: status, AcademicYear: academicYear), ct);
    }

    public Task<ApiResult<string>> UpdateChangedStudentFieldsAsync(string id, Dictionary<string, JsonElement> edits) =>
        SendMutationAsync(HttpMethod.Patch, $"/api/v1/admin/records/students/{Uri.EscapeDataString(id)}",
            edits, StudentManagementJsonContext.Default.DictionaryStringJsonElement, CancellationToken.None);

    // ========================================================================
    // Student Actions (Status, ID Update/Undo, Course Shift, Retry Enrollment)
    // ========================================================================

    public async Task<ApiResult<string>> UpdateStatusAsync(
        string id,
        string status,
        string? remarks = null,
        string? graduationSchoolYear = null,
        int? graduationSemester = null,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == id);
            if (idx >= 0)
            {
                var cur = _previewDetails[idx];
                var logs = AppendAudit(cur.AuditLogs, "status_changed", $"Status updated to {FormatStatusLabel(status)}");
                _previewDetails[idx] = cur with
                {
                    StatusKey = status,
                    Status = FormatStatusLabel(status),
                    Remarks = remarks ?? cur.Remarks,
                    GraduationSchoolYear = status == "graduated" ? graduationSchoolYear : cur.GraduationSchoolYear,
                    GraduationSemester = status == "graduated" ? graduationSemester : cur.GraduationSemester,
                    AuditLogs = logs,
                    UpdatedAt = "Just now",
                };
            }
            return ApiResult<string>.Success($"Status updated to {FormatStatusLabel(status)}.");
        }

        return await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/students/{Uri.EscapeDataString(id)}/status",
            new UpdateStudentStatusRequest(status, remarks, graduationSchoolYear, graduationSemester),
            StudentManagementJsonContext.Default.UpdateStudentStatusRequest,
            ct);
    }

    public async Task<ApiResult<string>> UpdateStudentIdAsync(string id, string newStudentId, CancellationToken ct = default)
    {
        var trimmed = newStudentId.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return ApiResult<string>.Failure("Enter a valid new Student ID.");
        }

        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == id);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            if (_previewDetails.Any(d => d.Id != id && string.Equals(d.StudentId, trimmed, StringComparison.OrdinalIgnoreCase)))
            {
                return ApiResult<string>.Failure($"Student ID '{trimmed}' is already assigned to another student.");
            }

            var cur = _previewDetails[idx];
            var oldSid = cur.StudentId;
            var idChanges = new List<StudentIdChangeLogDto>(cur.IdChanges ?? []);
            idChanges.Insert(0, new StudentIdChangeLogDto(
                (idChanges.Count + 1).ToString(CultureInfo.InvariantCulture),
                oldSid,
                trimmed,
                _session.User?.Name ?? "Administrator",
                DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture)));

            _previewDetails[idx] = cur with
            {
                StudentId = trimmed,
                IdChanges = idChanges,
                AuditLogs = AppendAudit(cur.AuditLogs, "student_id_updated", $"Student ID changed from {oldSid} to {trimmed}"),
                UpdatedAt = "Just now",
            };
            return ApiResult<string>.Success($"Student ID updated to {trimmed}.");
        }

        return await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/students/{Uri.EscapeDataString(id)}/update-id",
            new UpdateStudentIdRequest(trimmed),
            StudentManagementJsonContext.Default.UpdateStudentIdRequest,
            ct);
    }

    public async Task<ApiResult<string>> UndoStudentIdChangeAsync(string id, string changeLogId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == id);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var log = (cur.IdChanges ?? []).FirstOrDefault(c => c.Id == changeLogId && !c.IsUndone && c.NewStudentId == cur.StudentId);
            if (log is null)
            {
                return ApiResult<string>.Failure("ID change log entry not found.");
            }

            var history = (cur.IdChanges ?? []).Select(c => c.Id == changeLogId ? c with { IsUndone = true } : c).ToList();
            _previewDetails[idx] = cur with
            {
                StudentId = log.OldStudentId,
                IdChanges = history,
                AuditLogs = AppendAudit(cur.AuditLogs, "student_id_reverted", $"Reverted Student ID back to {log.OldStudentId}"),
                UpdatedAt = "Just now",
            };
            return ApiResult<string>.Success($"Reverted Student ID back to {log.OldStudentId}.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(id)}/undo-id-change",
            new UndoStudentIdRequest(changeLogId, true),
            StudentManagementJsonContext.Default.UndoStudentIdRequest,
            ct);
    }

    public async Task<ApiResult<List<CourseCurriculumYearDto>>> GetCourseCurriculumAsync(string courseId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var course = BuildPreviewOptions().Courses!.FirstOrDefault(c => c.Id == courseId);
            var code = course?.Code ?? "BSCS";
            var checklist = BuildCourseChecklist(code, passedCount: 0);
            var mapped = checklist.Select(y => new CourseCurriculumYearDto(
                y.Year,
                y.Semesters.Select(s => new CourseCurriculumSemesterDto(
                    s.Semester,
                    s.Subjects.Select(sub => new CourseCurriculumSubjectDto(sub.Id, sub.Code, sub.Title, sub.Units)).ToList())).ToList())).ToList();
            return ApiResult<List<CourseCurriculumYearDto>>.Success(mapped);
        }

        var res = await SendGetAsync(
            $"/api/v1/admin/students/courses/{Uri.EscapeDataString(courseId)}/subjects",
            StudentManagementJsonContext.Default.CourseCurriculumEnvelope,
            ct);
        if (res.IsSuccess && res.Data?.Data is { } directCurriculum)
        {
            return ApiResult<List<CourseCurriculumYearDto>>.Success(directCurriculum);
        }

        if (res.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
        {
            return ApiResult<List<CourseCurriculumYearDto>>.Failure(res.ErrorMessage ?? "Could not load target curriculum.", status: res.StatusCode);
        }

        var intakeRes = await SendGetAsync(
            $"/api/v1/admin/enrollments/intake/subjects?course_id={Uri.EscapeDataString(courseId)}",
            EnrollmentManagementJsonContext.Default.IntakeSubjectsEnvelope,
            ct);
        if (intakeRes.IsSuccess && intakeRes.Data?.Data is { Count: > 0 } intakeList)
        {
            var grouped = intakeList
                .GroupBy(s => s.AcademicYear > 0 ? s.AcademicYear : 1)
                .OrderBy(g => g.Key)
                .Select(yg => new CourseCurriculumYearDto(
                    yg.Key,
                    yg.GroupBy(s => s.Semester > 0 ? s.Semester : 1)
                        .OrderBy(sg => sg.Key)
                        .Select(sg => new CourseCurriculumSemesterDto(
                            sg.Key,
                            sg.OrderBy(s => s.Code, StringComparer.OrdinalIgnoreCase)
                                .Select(s => new CourseCurriculumSubjectDto(
                                    s.Id,
                                    s.Code,
                                    s.Title,
                                    s.Units > 0 ? s.Units : (s.Lecture + s.Laboratory)))
                                .ToList()))
                        .ToList()))
                .ToList();
            return ApiResult<List<CourseCurriculumYearDto>>.Success(grouped);
        }

        return res.IsSuccess
            ? ApiResult<List<CourseCurriculumYearDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<CourseCurriculumYearDto>>.Failure(res.ErrorMessage ?? "Could not load target curriculum.");
    }

    public async Task<ApiResult<string>> ChangeCourseAsync(
        string studentId,
        string targetCourseId,
        List<CourseCreditMappingDto> credits,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var targetCourse = BuildPreviewOptions().Courses!.FirstOrDefault(c => c.Id == targetCourseId);
            if (targetCourse is null)
            {
                return ApiResult<string>.Failure("Target program not found.");
            }

            var sourceSubjects = (cur.Checklist ?? [])
                .SelectMany(y => y.Semesters)
                .SelectMany(s => s.Subjects)
                .ToDictionary(s => s.Id, s => s);

            var creditMap = credits.ToDictionary(c => c.TargetSubjectId, c => c.SourceSubjectId);
            var targetChecklist = BuildCourseChecklist(targetCourse.Code, passedCount: 0);

            var updatedChecklist = targetChecklist.Select(yg => yg with
            {
                Semesters = yg.Semesters.Select(sg => sg with
                {
                    Subjects = sg.Subjects.Select(sub =>
                    {
                        if (creditMap.TryGetValue(sub.Id, out var srcId) && sourceSubjects.TryGetValue(srcId, out var src))
                        {
                            return sub with
                            {
                                IsEnrolled = true,
                                Classification = "credited",
                                Status = "Completed",
                                Grade = src.Grade ?? "1.50",
                                Remarks = $"Credited from {src.Code} ({cur.Program})",
                                Visibility = new StudentSubjectVisibilityDto("visible", true, src.Grade ?? "1.50", $"Credited from {src.Code}", "Credited during program shift."),
                                History =
                                [
                                    new StudentChecklistHistoryDto($"CR-{sub.Id}", src.Grade ?? "1.50", $"Credited from {src.Code}", "credited", cur.ProgramTitle, src.Code, src.Title, src.Units, "2024 - 2025", sg.Semester, yg.Year),
                                ],
                            };
                        }

                        return sub;
                    }).ToList(),
                }).ToList(),
            }).ToList();

            _previewDetails[idx] = cur with
            {
                CourseId = targetCourse.Id,
                Program = targetCourse.Code,
                ProgramTitle = targetCourse.Title,
                Checklist = updatedChecklist,
                AuditLogs = AppendAudit(cur.AuditLogs, "course_changed", $"Shifted program from {cur.Program} to {targetCourse.Code} ({credits.Count} subject(s) credited)"),
                UpdatedAt = "Just now",
            };

            return ApiResult<string>.Success($"Program shifted to {targetCourse.Code} with {credits.Count} credited subject(s).");
        }

        return await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/change-course",
            new ChangeStudentCourseRequest(targetCourseId, credits),
            StudentManagementJsonContext.Default.ChangeStudentCourseRequest,
            ct);
    }

    public async Task<ApiResult<string>> RetryClassEnrollmentAsync(string studentId, string? enrollmentId = null, bool force = true, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                _previewDetails[idx] = _previewDetails[idx] with
                {
                    AuditLogs = AppendAudit(_previewDetails[idx].AuditLogs, "retry_enrollment", "Retried class roster synchronization for active term"),
                };
            }
            return ApiResult<string>.Success("Class enrollment sync completed. All enrolled subjects are synced to class rosters.");
        }

        if (!string.IsNullOrWhiteSpace(enrollmentId)
            && !string.Equals(enrollmentId, "all", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(enrollmentId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            var enrRes = await SendMutationAsync(
                HttpMethod.Post,
                $"/api/v1/admin/enrollments/{Uri.EscapeDataString(enrollmentId.Trim())}/retry-class-enrollment",
                new RetryEnrollmentRequest(enrollmentId.Trim(), force),
                StudentManagementJsonContext.Default.RetryEnrollmentRequest,
                ct);
            if (enrRes.IsSuccess || enrRes.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed))
            {
                return enrRes;
            }
        }

        var fallbackRes = await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/retry-enrollment",
            new RetryEnrollmentRequest(string.IsNullOrWhiteSpace(enrollmentId) ? "all" : enrollmentId, force),
            StudentManagementJsonContext.Default.RetryEnrollmentRequest,
            ct);

        if (!fallbackRes.IsSuccess && fallbackRes.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return ApiResult<string>.Failure(
                "This student does not have an active term enrollment record to sync class sections for.",
                status: fallbackRes.StatusCode);
        }

        return fallbackRes;
    }

    // ========================================================================
    // Curriculum Subject Grades & Grade Release / Clearance
    // ========================================================================

    public async Task<ApiResult<string>> SaveSubjectGradeAsync(
        string studentId,
        string subjectId,
        SaveSubjectGradeRequest req,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            if (string.Equals(req.Classification, "non_credited", StringComparison.OrdinalIgnoreCase))
            {
                var ncList = new List<StudentNonCreditedSubjectDto>(cur.NonCreditedSubjects ?? []);
                ncList.Add(new StudentNonCreditedSubjectDto(
                    Id: $"NC-{Random.Shared.Next(100, 999)}",
                    ExternalSubjectCode: req.ExternalSubjectCode ?? "EXT 101",
                    ExternalSubjectTitle: req.ExternalSubjectTitle ?? "External Subject",
                    ExternalSubjectUnits: req.ExternalSubjectUnits ?? 3,
                    SchoolName: req.SchoolName ?? "Previous Institution",
                    SchoolYear: req.SchoolYear ?? cur.CurrentSchoolYear ?? "2025 - 2026",
                    Semester: req.Semester ?? cur.CurrentSemester,
                    Grade: req.Grade,
                    Remarks: req.Remarks));

                _previewDetails[idx] = cur with
                {
                    NonCreditedSubjects = ncList,
                    AuditLogs = AppendAudit(cur.AuditLogs, "non_credited_added", $"Added non-credited subject {req.ExternalSubjectCode} ({req.Grade ?? "No grade"})"),
                };
                return ApiResult<string>.Success("Standalone non-credited subject recorded.");
            }

            var updatedChecklist = (cur.Checklist ?? []).Select(yg => yg with
            {
                Semesters = yg.Semesters.Select(sg => sg with
                {
                    Subjects = sg.Subjects.Select(sub =>
                    {
                        if (sub.Id != subjectId)
                        {
                            return sub;
                        }

                        var hasGrade = !string.IsNullOrWhiteSpace(req.Grade);
                        var nextStatus = hasGrade ? (IsPassingGrade(req.Grade) ? "Completed" : "Failed") : "In Progress";
                        var hist = new List<StudentChecklistHistoryDto>(sub.History ?? []);
                        var recordId = req.IsNewRecord || string.IsNullOrWhiteSpace(req.EnrollmentRecordId)
                            ? $"SE-{Random.Shared.Next(1000, 9999)}"
                            : req.EnrollmentRecordId;

                        var newEntry = new StudentChecklistHistoryDto(
                            Id: recordId,
                            Grade: req.Grade,
                            Remarks: req.Remarks,
                            Classification: req.Classification,
                            SchoolName: req.SchoolName,
                            ExternalSubjectCode: req.ExternalSubjectCode,
                            ExternalSubjectTitle: req.ExternalSubjectTitle,
                            ExternalSubjectUnits: req.ExternalSubjectUnits,
                            SchoolYear: req.SchoolYear ?? cur.CurrentSchoolYear ?? "2025 - 2026",
                            Semester: req.Semester ?? sg.Semester,
                            AcademicYear: req.AcademicYear ?? yg.Year);

                        var existingHistIdx = hist.FindIndex(h => h.Id == recordId);
                        if (existingHistIdx >= 0 && !req.IsNewRecord)
                        {
                            hist[existingHistIdx] = newEntry;
                        }
                        else
                        {
                            hist.Insert(0, newEntry);
                        }

                        var wasPublished = sub.Visibility?.State is "visible" or "modified";
                        var nextVis = !hasGrade
                            ? new StudentSubjectVisibilityDto("no_grade", false, null, null, "No grade recorded yet.")
                            : wasPublished
                                ? new StudentSubjectVisibilityDto("modified", true, sub.Visibility?.StudentGrade ?? sub.Grade, sub.Remarks, "Grade was edited after last publish. Republish to update student view.")
                                : new StudentSubjectVisibilityDto("draft", false, null, null, "Saved as draft. Publish semester grades to make visible to student.");

                        return sub with
                        {
                            EnrollmentId = recordId,
                            IsEnrolled = true,
                            Classification = req.Classification,
                            Status = nextStatus,
                            Grade = hasGrade ? req.Grade!.Trim() : null,
                            Remarks = req.Remarks,
                            SchoolYear = newEntry.SchoolYear,
                            Semester = newEntry.Semester,
                            AcademicYear = newEntry.AcademicYear,
                            Visibility = nextVis,
                            History = hist,
                        };
                    }).ToList(),
                }).ToList(),
            }).ToList();

            var periods = RecalculatePreviewGradeReleasePeriods(cur with { Checklist = updatedChecklist });
            _previewDetails[idx] = cur with
            {
                Checklist = updatedChecklist,
                GradeReleasePeriods = periods,
                AuditLogs = AppendAudit(cur.AuditLogs, "grade_saved", $"Updated subject grade ({req.Grade ?? "cleared"})"),
                UpdatedAt = "Just now",
            };

            return ApiResult<string>.Success(string.IsNullOrWhiteSpace(req.Grade)
                ? "Subject record updated."
                : "Subject grade saved as draft. Publish the semester for the student to see changes.");
        }

        var saveRes = await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/subjects/{Uri.EscapeDataString(subjectId)}",
            req,
            StudentManagementJsonContext.Default.SaveSubjectGradeRequest,
            ct);
        if (!saveRes.IsSuccess && saveRes.StatusCode == HttpStatusCode.MethodNotAllowed)
        {
            return ApiResult<string>.Failure(
                "This KoAkademy server does not support saving checklist records yet. Update the server or use the web portal.",
                status: saveRes.StatusCode);
        }

        return saveRes;
    }

    public async Task<ApiResult<string>> RemoveSubjectEnrollmentAsync(string studentId, string subjectEnrollmentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var nextNonCred = (cur.NonCreditedSubjects ?? []).Where(n => n.Id != subjectEnrollmentId).ToList();
            var updatedChecklist = (cur.Checklist ?? []).Select(yg => yg with
            {
                Semesters = yg.Semesters.Select(sg => sg with
                {
                    Subjects = sg.Subjects.Select(sub =>
                    {
                        var remaining = (sub.History ?? []).Where(h => h.Id != subjectEnrollmentId).ToList();
                        if (sub.EnrollmentId != subjectEnrollmentId && remaining.Count == (sub.History?.Count ?? 0))
                        {
                            return sub;
                        }

                        var latest = remaining.FirstOrDefault();
                        if (latest is null)
                        {
                            return sub with
                            {
                                EnrollmentId = null,
                                IsEnrolled = false,
                                Classification = null,
                                Status = "Not Completed",
                                Grade = null,
                                Remarks = null,
                                Visibility = null,
                                History = [],
                            };
                        }

                        return sub with
                        {
                            EnrollmentId = latest.Id,
                            Grade = latest.Grade,
                            Remarks = latest.Remarks,
                            Classification = latest.Classification,
                            History = remaining,
                        };
                    }).ToList(),
                }).ToList(),
            }).ToList();

            _previewDetails[idx] = cur with
            {
                Checklist = updatedChecklist,
                NonCreditedSubjects = nextNonCred,
                AuditLogs = AppendAudit(cur.AuditLogs, "subject_removed", $"Removed subject enrollment record {subjectEnrollmentId}"),
            };
            return ApiResult<string>.Success("Subject enrollment record removed.");
        }

        var delRes = await SendEmptyMutationAsync(
            HttpMethod.Delete,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/subjects/{Uri.EscapeDataString(subjectEnrollmentId)}",
            ct);
        if (!delRes.IsSuccess && delRes.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            return ApiResult<string>.Failure(
                "Removing curriculum subject records is not yet enabled on this server API. Use the web portal to modify checklist history.",
                status: delRes.StatusCode);
        }

        return delRes;
    }

    public async Task<ApiResult<string>> ManageClearanceAsync(
        string id,
        bool isCleared,
        string? remarks = null,
        string? schoolYear = null,
        int? semester = null,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == id);
            if (idx >= 0)
            {
                var cur = _previewDetails[idx];
                var targetSy = schoolYear ?? cur.CurrentSchoolYear ?? "2025 - 2026";
                var targetSem = semester ?? cur.CurrentSemester;

                var periods = (cur.GradeReleasePeriods ?? []).Select(p =>
                {
                    if (!string.Equals(p.SchoolYear, targetSy, StringComparison.OrdinalIgnoreCase) || p.Semester != targetSem)
                    {
                        return p;
                    }

                    return p with
                    {
                        Clearance = new StudentGradeClearanceRecordDto(
                            isCleared,
                            remarks,
                            _session.User?.Name ?? "Administrator",
                            DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture)),
                    };
                }).ToList();

                _previewDetails[idx] = cur with
                {
                    IsCleared = (schoolYear is null || (string.Equals(targetSy, cur.CurrentSchoolYear ?? "2025 - 2026", StringComparison.OrdinalIgnoreCase) && targetSem == cur.CurrentSemester))
                        ? isCleared
                        : cur.IsCleared,
                    GradeReleasePeriods = periods,
                    AuditLogs = AppendAudit(cur.AuditLogs, "clearance_updated", $"{targetSy} Sem {targetSem} marked {(isCleared ? "Cleared" : "Not Cleared")}"),
                };
            }
            return ApiResult<string>.Success(isCleared ? "Student marked as cleared." : "Student marked as not cleared.");
        }

        var encodedId = Uri.EscapeDataString(id);
        var clearancePath = schoolYear is null && semester is null
            ? $"/api/v1/admin/students/{encodedId}/clearance"
            : $"/api/v1/admin/students/{encodedId}/grade-release-clearance";
        return await SendMutationAsync(
            HttpMethod.Post,
            clearancePath,
            new ManageClearanceRequest(isCleared, remarks, schoolYear, semester),
            StudentManagementJsonContext.Default.ManageClearanceRequest,
            ct);
    }

    public async Task<ApiResult<string>> PublishGradesAsync(
        string studentId,
        string schoolYear,
        int semester,
        bool force = false,
        string? correctionReason = null,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var nowLabel = DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture);
            var blockedByHold = (cur.ActiveHolds ?? []).Any(h => h.BlocksGradeRelease);

            var updatedPeriods = (cur.GradeReleasePeriods ?? []).Select(p =>
            {
                if (!string.Equals(p.SchoolYear, schoolYear, StringComparison.OrdinalIgnoreCase) || p.Semester != semester)
                {
                    return p;
                }

                var rev = (p.Revision ?? 0) + 1;
                var events = new List<StudentGradeReleaseEventDto>(p.Events ?? []);
                events.Insert(0, new StudentGradeReleaseEventDto(
                    (events.Count + 1).ToString(CultureInfo.InvariantCulture),
                    force ? "force_published" : "published",
                    _session.User?.Name ?? "Administrator",
                    nowLabel,
                    rev,
                    correctionReason,
                    force));

                return p with
                {
                    PublishedAt = nowLabel,
                    Revision = rev,
                    HasChanges = false,
                    NeedsCorrectionReason = true,
                    PendingChanges = [],
                    IsPartialRelease = force && p.Missing > 0,
                    PublishedGradedCount = p.Graded,
                    BlockedByHold = blockedByHold,
                    NotificationSummary = blockedByHold || (p.ClearanceRequired && p.Clearance?.IsCleared != true)
                        ? "Deferred until clearance & holds allow visibility"
                        : "Email sent · In-app delivered",
                    Events = events,
                };
            }).ToList();

            var updatedChecklist = (cur.Checklist ?? []).Select(yg => yg with
            {
                Semesters = yg.Semesters.Select(sg => sg with
                {
                    Subjects = sg.Subjects.Select(sub =>
                    {
                        if (!sub.IsEnrolled || string.IsNullOrWhiteSpace(sub.Grade))
                        {
                            return sub;
                        }

                        var subSy = sub.SchoolYear ?? cur.CurrentSchoolYear ?? "2025 - 2026";
                        var subSem = sub.Semester ?? sg.Semester;
                        if (!string.Equals(subSy, schoolYear, StringComparison.OrdinalIgnoreCase) || subSem != semester)
                        {
                            return sub;
                        }

                        var period = updatedPeriods.FirstOrDefault(p => p.SchoolYear == schoolYear && p.Semester == semester);
                        var awaitingClearance = period is not null && period.ClearanceRequired && period.Clearance?.IsCleared != true;
                        var visState = blockedByHold ? "blocked_by_hold" : (awaitingClearance ? "awaiting_clearance" : "visible");
                        var visReason = blockedByHold
                            ? "Published, but hidden due to active grade-release hold."
                            : awaitingClearance
                                ? "Published, awaiting term clearance."
                                : "Published and visible to student.";

                        return sub with
                        {
                            Visibility = new StudentSubjectVisibilityDto(visState, visState == "visible", sub.Grade, sub.Remarks, visReason),
                        };
                    }).ToList(),
                }).ToList(),
            }).ToList();

            _previewDetails[idx] = cur with
            {
                Checklist = updatedChecklist,
                GradeReleasePeriods = updatedPeriods,
                AuditLogs = AppendAudit(cur.AuditLogs, force ? "grades_force_published" : "grades_published",
                    $"{(force ? "Force-published" : "Published")} grades for {schoolYear} Sem {semester}"),
            };

            return ApiResult<string>.Success(force
                ? $"Force-published available grades for {schoolYear} Sem {semester}."
                : $"Published grades for {schoolYear} Sem {semester}.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/grade-releases",
            new PublishGradesRequest(schoolYear, semester, force, correctionReason),
            StudentManagementJsonContext.Default.PublishGradesRequest,
            ct);
    }

    public async Task<ApiResult<string>> UnpublishGradesAsync(
        string studentId,
        string schoolYear,
        int semester,
        string reason,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<string>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var nowLabel = DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture);

            var updatedPeriods = (cur.GradeReleasePeriods ?? []).Select(p =>
            {
                if (!string.Equals(p.SchoolYear, schoolYear, StringComparison.OrdinalIgnoreCase) || p.Semester != semester)
                {
                    return p;
                }

                var events = new List<StudentGradeReleaseEventDto>(p.Events ?? []);
                events.Insert(0, new StudentGradeReleaseEventDto(
                    (events.Count + 1).ToString(CultureInfo.InvariantCulture),
                    "unpublished",
                    _session.User?.Name ?? "Administrator",
                    nowLabel,
                    p.Revision,
                    reason,
                    false));

                return p with
                {
                    PublishedAt = null,
                    PublishedGradedCount = 0,
                    IsPartialRelease = false,
                    HasChanges = false,
                    Events = events,
                };
            }).ToList();

            var updatedChecklist = (cur.Checklist ?? []).Select(yg => yg with
            {
                Semesters = yg.Semesters.Select(sg => sg with
                {
                    Subjects = sg.Subjects.Select(sub =>
                    {
                        if (!sub.IsEnrolled || string.IsNullOrWhiteSpace(sub.Grade))
                        {
                            return sub;
                        }

                        var subSy = sub.SchoolYear ?? cur.CurrentSchoolYear ?? "2025 - 2026";
                        var subSem = sub.Semester ?? sg.Semester;
                        if (!string.Equals(subSy, schoolYear, StringComparison.OrdinalIgnoreCase) || subSem != semester)
                        {
                            return sub;
                        }

                        return sub with
                        {
                            Visibility = new StudentSubjectVisibilityDto("draft", false, null, null, $"Unpublished: {reason}"),
                        };
                    }).ToList(),
                }).ToList(),
            }).ToList();

            _previewDetails[idx] = cur with
            {
                Checklist = updatedChecklist,
                GradeReleasePeriods = updatedPeriods,
                AuditLogs = AppendAudit(cur.AuditLogs, "grades_unpublished", $"Unpublished grades for {schoolYear} Sem {semester}: {reason}"),
            };

            return ApiResult<string>.Success($"Unpublished grades for {schoolYear} Sem {semester}.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/grade-releases/unpublish",
            new UnpublishGradesRequest(schoolYear, semester, reason),
            StudentManagementJsonContext.Default.UnpublishGradesRequest,
            ct);
    }

    public async Task<ApiResult<string>> RetryGradeNotificationsAsync(string studentId, string schoolYear, int semester, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success($"Queued grade-release notification retry for {schoolYear} Sem {semester}.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/grade-releases/retry-notifications",
            new RetryGradeNotificationsRequest(schoolYear, semester),
            StudentManagementJsonContext.Default.RetryGradeNotificationsRequest,
            ct);
    }

    // ========================================================================
    // Holds, Portal Account, Archive / Restore / Force Delete
    // ========================================================================

    public async Task<ApiResult<string>> PlaceHoldAsync(
        string studentId,
        string title,
        string office,
        string severity,
        string? reason,
        bool blocksEnrollment = true,
        bool blocksAddDrop = true,
        bool blocksGradeRelease = true,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                var cur = _previewDetails[idx];
                var holds = new List<StudentHoldDetailDto>(cur.ActiveHolds ?? [])
                {
                    new(
                        Id: $"HOLD-{Random.Shared.Next(100, 999)}",
                        Title: title,
                        Office: FormatOfficeLabel(office),
                        Severity: severity,
                        Reason: reason,
                        BlocksEnrollment: blocksEnrollment,
                        BlocksAddDrop: blocksAddDrop,
                        BlocksGradeRelease: blocksGradeRelease,
                        PlacedBy: _session.User?.Name ?? "Administrator",
                        PlacedAt: DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture)),
                };
                _previewDetails[idx] = cur with
                {
                    ActiveHolds = holds,
                    IsCleared = false,
                    AuditLogs = AppendAudit(cur.AuditLogs, "hold_placed", $"Placed {severity} hold: {title} ({FormatOfficeLabel(office)})"),
                };
            }
            return ApiResult<string>.Success("Hold placed on student.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/holds",
            new PlaceHoldRequest(title, office, severity, reason, blocksEnrollment, blocksAddDrop, blocksGradeRelease),
            StudentManagementJsonContext.Default.PlaceHoldRequest,
            ct);
    }

    public async Task<ApiResult<string>> ReleaseHoldAsync(string studentId, string holdId, string? note = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                var cur = _previewDetails[idx];
                var target = (cur.ActiveHolds ?? []).FirstOrDefault(h => h.Id == holdId);
                var remaining = (cur.ActiveHolds ?? []).Where(h => h.Id != holdId).ToList();
                _previewDetails[idx] = cur with
                {
                    ActiveHolds = remaining,
                    AuditLogs = AppendAudit(cur.AuditLogs, "hold_released", $"Released hold: {target?.Title ?? holdId}"),
                };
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

    public async Task<ApiResult<string>> ProvisionPortalAccountAsync(
        string studentId,
        string? email = null,
        string mode = "auto",
        bool sendResetLink = true,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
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

                var wasLinked = cur.LinkedUser is not null;
                _previewDetails[idx] = cur with
                {
                    Email = resolvedEmail,
                    LinkedUser = new StudentLinkedUserDto(
                        cur.LinkedUser?.Id ?? Random.Shared.Next(100, 999).ToString(CultureInfo.InvariantCulture),
                        cur.FullName,
                        resolvedEmail,
                        "Student",
                        false,
                        true,
                        true),
                    AuditLogs = AppendAudit(cur.AuditLogs, "portal_account", wasLinked
                        ? $"Resynced portal account ({resolvedEmail})" + (sendResetLink ? " & emailed reset link" : "")
                        : $"Provisioned portal account ({resolvedEmail})"),
                };
                return ApiResult<string>.Success(wasLinked
                    ? (sendResetLink ? "Portal account resynced and password reset link queued." : "Portal account role & campus synced.")
                    : (sendResetLink ? "Student portal account provisioned and activation link sent." : "Student portal account provisioned."));
            }
            return ApiResult<string>.Failure("Student not found.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/portal-account",
            new ProvisionPortalAccountRequest(email, mode, sendResetLink),
            StudentManagementJsonContext.Default.ProvisionPortalAccountRequest,
            ct);
    }

    public async Task<ApiResult<string>> ArchiveStudentAsync(string studentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewArchivedIds.Add(studentId);
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                _previewDetails[idx] = _previewDetails[idx] with
                {
                    IsTrashed = true,
                    DeletedAt = DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture),
                    AuditLogs = AppendAudit(_previewDetails[idx].AuditLogs, "trashed", "Moved student record to trash"),
                };
            }
            return ApiResult<string>.Success("Student moved to trash.");
        }

        return await SendEmptyMutationAsync(HttpMethod.Delete, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}", ct);
    }

    public async Task<ApiResult<string>> RestoreStudentAsync(string studentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewArchivedIds.Remove(studentId);
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx >= 0)
            {
                _previewDetails[idx] = _previewDetails[idx] with
                {
                    IsTrashed = false,
                    DeletedAt = null,
                    AuditLogs = AppendAudit(_previewDetails[idx].AuditLogs, "restored", "Restored student record from trash"),
                };
            }
            return ApiResult<string>.Success("Student restored to active directory.");
        }

        return await SendEmptyMutationAsync(HttpMethod.Post, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/restore", ct);
    }

    public async Task<ApiResult<string>> ForceDeleteStudentAsync(string studentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewArchivedIds.Remove(studentId);
            _previewDetails.RemoveAll(d => d.Id == studentId);
            return ApiResult<string>.Success("Student record permanently deleted.");
        }

        return await SendEmptyMutationAsync(HttpMethod.Delete, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/force", ct);
    }

    // ========================================================================
    // Bulk Actions (Full data-table.tsx parity)
    // ========================================================================

    public async Task<ApiResult<string>> RunBulkActionAsync(
        List<int> studentIds,
        string action,
        string? status = null,
        string? remarks = null,
        int? targetYearLevel = null,
        bool? force = null,
        string? confirmText = null,
        CancellationToken ct = default)
    {
        if (studentIds.Count == 0)
        {
            return ApiResult<string>.Failure("Select at least one student.");
        }

        if (IsOfflinePreview)
        {
            var idSet = studentIds.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToHashSet();
            var affected = 0;

            if (action == "force_delete")
            {
                affected = _previewDetails.RemoveAll(d => idSet.Contains(d.Id));
                foreach (var id in idSet) _previewArchivedIds.Remove(id);
                return ApiResult<string>.Success($"Permanently deleted {affected} student(s).");
            }

            for (var i = 0; i < _previewDetails.Count; i++)
            {
                if (!idSet.Contains(_previewDetails[i].Id))
                {
                    continue;
                }

                var cur = _previewDetails[i];
                affected++;

                switch (action)
                {
                    case "clear":
                        _previewDetails[i] = cur with { IsCleared = true };
                        break;
                    case "unclear":
                        _previewDetails[i] = cur with { IsCleared = false };
                        break;
                    case "promote":
                        var nextYr = targetYearLevel ?? (cur.AcademicYear < 5 ? cur.AcademicYear + 1 : cur.AcademicYear);
                        _previewDetails[i] = cur with { AcademicYear = nextYr, YearLevel = FormatYearLabel(nextYr) };
                        break;
                    case "update_status" when !string.IsNullOrWhiteSpace(status):
                        _previewDetails[i] = cur with { StatusKey = status, Status = FormatStatusLabel(status) };
                        break;
                    case "publish_grades":
                    case "force_publish_grades":
                        var isForce = action == "force_publish_grades" || force == true;
                        await PublishGradesAsync(cur.Id, cur.CurrentSchoolYear ?? "2025 - 2026", cur.CurrentSemester, isForce, null, ct);
                        break;
                    case "provision_portal":
                        if (!string.IsNullOrWhiteSpace(cur.Email) && cur.LinkedUser is null)
                        {
                            _previewDetails[i] = cur with
                            {
                                LinkedUser = new StudentLinkedUserDto(Random.Shared.Next(200, 999).ToString(CultureInfo.InvariantCulture), cur.FullName, cur.Email, "Student", false, true, true),
                            };
                        }
                        break;
                    case "archive":
                        _previewArchivedIds.Add(cur.Id);
                        _previewDetails[i] = cur with { IsTrashed = true, DeletedAt = DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture) };
                        break;
                    case "restore":
                        _previewArchivedIds.Remove(cur.Id);
                        _previewDetails[i] = cur with { IsTrashed = false, DeletedAt = null };
                        break;
                }
            }

            var verb = action switch
            {
                "clear" => "Marked cleared for",
                "unclear" => "Marked pending clearance for",
                "promote" => "Updated academic level for",
                "update_status" => "Updated status for",
                "publish_grades" => "Published complete grades for",
                "force_publish_grades" => "Force-published available grades for",
                "provision_portal" => "Provisioned portal accounts for",
                "archive" => "Moved to trash:",
                "restore" => "Restored",
                _ => "Updated",
            };
            return ApiResult<string>.Success($"{verb} {affected} student(s).");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            "/api/v1/admin/students/bulk-action",
            new BulkStudentActionRequest(studentIds, action, status, remarks, targetYearLevel, force, confirmText),
            StudentManagementJsonContext.Default.BulkStudentActionRequest,
            ct);
    }

    public async Task<ApiResult<string>> SendBulkEmailAsync(List<int> studentIds, string subject, string message, CancellationToken ct = default)
    {
        if (studentIds.Count == 0 || string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(message))
        {
            return ApiResult<string>.Failure("Provide subject, message, and at least one student.");
        }

        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success($"Email \"{subject.Trim()}\" queued for {studentIds.Count} student(s).");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            "/api/v1/admin/students/bulk-email",
            new BulkStudentEmailRequest(studentIds, subject.Trim(), message.Trim()),
            StudentManagementJsonContext.Default.BulkStudentEmailRequest,
            ct);
    }

    public async Task<ApiResult<string>> SendBulkDocumentRemindersAsync(List<int> studentIds, string? documentKey = null, CancellationToken ct = default)
    {
        if (studentIds.Count is 0 or > 500 || studentIds.Any(id => id <= 0))
        {
            return ApiResult<string>.Failure("Select between 1 and 500 students with valid IDs before sending reminders.");
        }

        if (IsOfflinePreview)
        {
            var targetDesc = string.IsNullOrWhiteSpace(documentKey) ? "missing documents" : documentKey.Replace('_', ' ');
            return ApiResult<string>.Success($"Preview only: no {targetDesc} reminders were sent.");
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            "/api/v1/admin/students/documents/bulk-remind",
            new BulkRemindDocsRequest(studentIds, documentKey is null ? null : MapSlotKeyToBackendDocumentType(documentKey)),
            StudentManagementJsonContext.Default.BulkRemindDocsRequest,
            ct);
    }

    // ========================================================================
    // Document Studio & Compliance Hub (documents/index.tsx & documents/list.tsx)
    // ========================================================================

    public async Task<ApiResult<StudentDocumentDossierDto>> GetDocumentDossierAsync(string studentId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var match = _previewDetails.FirstOrDefault(d => d.Id == studentId);
            if (match is null)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure("Student not found.");
            }

            var dossier = match.Dossier ?? BuildDefaultDossier(match.Id, match.StudentType, allMissing: false);
            return ApiResult<StudentDocumentDossierDto>.Success(dossier);
        }

        var tryEndpoint = !SupportsDossierEndpointByHost.TryGetValue(HostKey, out var supported) || supported;
        if (tryEndpoint)
        {
            var res = await SendGetAsync(
                $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/documents/dossier",
                StudentManagementJsonContext.Default.StudentDocumentDossierEnvelope,
                ct);
            var payload = res.Data?.Dossier ?? res.Data?.Data;
            if (res.IsSuccess && payload is not null)
            {
                SupportsDossierEndpointByHost[HostKey] = true;
                return ApiResult<StudentDocumentDossierDto>.Success(payload);
            }

            if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                SupportsDossierEndpointByHost[HostKey] = false;
            }
            else if (!res.IsSuccess)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure(res.ErrorMessage ?? "Could not load document dossier.", status: res.StatusCode);
            }
        }

        // Synthesize live dossier from GET /api/v1/admin/records/students/{student} + real fixed document routes
        var detailRes = await GetStudentDetailAsync(studentId, ct);
        if (!detailRes.IsSuccess || detailRes.Data is null)
        {
            return ApiResult<StudentDocumentDossierDto>.Failure(detailRes.ErrorMessage ?? "Could not load document dossier.", status: detailRes.StatusCode);
        }

        return ApiResult<StudentDocumentDossierDto>.Success(SynthesizeLiveDossier(detailRes.Data));
    }

    private static StudentDocumentDossierDto SynthesizeLiveDossier(StudentDetailDto detail)
    {
        var docsBySlot = new Dictionary<string, StudentDocumentItemDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in detail.Documents ?? [])
        {
            var mappedKey = NormalizeDocumentSlotKey(doc.Label);
            if (!string.IsNullOrWhiteSpace(mappedKey) && !docsBySlot.ContainsKey(mappedKey))
            {
                docsBySlot[mappedKey] = doc;
            }
        }

        StudentDocumentSlotDto MakeLiveSlot(string key, string label, string shortLabel, string desc, bool required)
        {
            docsBySlot.TryGetValue(key, out var rec);
            var status = string.IsNullOrWhiteSpace(rec?.Status) ? "missing" : rec.Status.Trim().ToLowerInvariant();
            var hasFile = rec is not null && status is not "missing" and not "waived" and not "physical_on_file";
            var isCompliant = status is "verified" or "physical_on_file" or "waived";
            return new StudentDocumentSlotDto(
                Key: key,
                Label: label,
                ShortLabel: shortLabel,
                Description: desc,
                Accepted: key == "picture_1x1" ? "JPG, PNG (max 5 MB)" : "PDF, JPG, PNG (max 10 MB)",
                Required: required,
                Status: status,
                IsCompliant: isCompliant,
                HasFile: hasFile,
                FileName: hasFile ? $"{shortLabel.Replace(" ", "_").Replace("/", "")}_{detail.StudentId}.pdf" : null,
                MimeType: hasFile ? (key == "picture_1x1" ? "image/jpeg" : "application/pdf") : null,
                FileSize: null,
                UploadedAtLabel: null,
                VerifiedAtLabel: null,
                VerifierName: null,
                RejectionReason: null,
                WaiverReason: null,
                PreviewUrl: BuildFixedDocumentPreviewUrl(detail.Id, key, preview: true),
                DownloadUrl: BuildFixedDocumentPreviewUrl(detail.Id, key, preview: false),
                History: []);
        }

        var slots = new List<StudentDocumentSlotDto>
        {
            MakeLiveSlot("form_138", "Form 138 / Report Card", "Form 138", "Official high school report card or SF9.", true),
            MakeLiveSlot("psa_birth_cert", "PSA Birth Certificate", "PSA Birth", "Authenticated PSA/NSO birth certificate.", true),
            MakeLiveSlot("good_moral", "Certificate of Good Moral", "Good Moral", "Issued by previous school's guidance office.", true),
            MakeLiveSlot("picture_1x1", "2x2 / 1x1 ID Photo", "ID Photo", "Recent studio photo on white background.", true),
            MakeLiveSlot("transfer_credentials", "Honorable Dismissal / TOR", "TOR / HD", "Required for transferees & returning students.", false),
        };

        var official = new List<StudentOfficialDocumentDto>
        {
            new("export_zip", "Student Documents Archive (ZIP)", "Download all verified and uploaded student documents as a ZIP archive.", $"/api/v1/admin/students/{Uri.EscapeDataString(detail.Id)}/documents/export-zip"),
        };

        return RebuildDossierSummary(new StudentDocumentDossierDto(
            Slots: slots,
            DynamicDocuments: [],
            OfficialDocuments: official,
            Summary: new StudentDocumentSummaryDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false)));
    }

    private static string NormalizeDocumentSlotKey(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Contains("138") || s.Contains("report card") || s.Contains("sf9")) return "form_138";
        if (s.Contains("birth") || s.Contains("psa") || s.Contains("nso")) return "psa_birth_cert";
        if (s.Contains("good moral") || s.Contains("good_moral")) return "good_moral";
        if (s.Contains("1x1") || s.Contains("2x2") || s.Contains("photo") || s.Contains("picture")) return "picture_1x1";
        if (s.Contains("transfer") || s.Contains("transcript") || s.Contains("tor") || s.Contains("dismissal")) return "transfer_credentials";
        return string.Empty;
    }

    public async Task<ApiResult<string>> DecideDocumentAsync(string studentId, string docId, string decision, string? reason = null, CancellationToken ct = default)
    {
        var action = decision.Equals("verified", StringComparison.OrdinalIgnoreCase) ? "verify" : "reject";
        var res = await ReviewDocumentSlotAsync(studentId, docId, action, reason, notifyStudent: true, ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(action == "verify" ? "Document verified." : "Document rejected and returned to student.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Document update failed.");
    }

    public async Task<ApiResult<StudentDocumentDossierDto>> ReviewDocumentSlotAsync(
        string studentId,
        string slotKey,
        string action,
        string? reason = null,
        bool notifyStudent = true,
        CancellationToken ct = default,
        string? expectedFileRevision = null)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var dossier = cur.Dossier ?? BuildDefaultDossier(cur.Id, cur.StudentType, allMissing: false);
            var nowLabel = DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture);
            var actor = _session.User?.Name ?? "Administrator";

            var nextStatus = action.ToLowerInvariant() switch
            {
                "verify" => "verified",
                "reject" => "rejected",
                "physical" => "physical_on_file",
                "waive" => "waived",
                "reset" => "missing",
                _ => "pending_review",
            };

            var updatedSlots = dossier.Slots.Select(slot =>
            {
                if (!string.Equals(slot.Key, slotKey, StringComparison.OrdinalIgnoreCase))
                {
                    return slot;
                }

                var hist = new List<StudentDocumentHistoryEntryDto>(slot.History ?? []);
                hist.Insert(0, new StudentDocumentHistoryEntryDto(action, nextStatus, reason, actor, nowLabel, slot.FileName));

                return slot with
                {
                    Status = nextStatus,
                    IsCompliant = nextStatus is "verified" or "physical_on_file" or "waived",
                    VerifiedAtLabel = nextStatus == "verified" ? nowLabel : slot.VerifiedAtLabel,
                    VerifierName = nextStatus is "verified" or "physical_on_file" or "waived" ? actor : slot.VerifierName,
                    RejectionReason = nextStatus == "rejected" ? reason : null,
                    WaiverReason = nextStatus == "waived" ? reason : null,
                    History = hist,
                };
            }).ToList();

            var nextDossier = RebuildDossierSummary(dossier with { Slots = updatedSlots });
            _previewDetails[idx] = cur with
            {
                Dossier = nextDossier,
                Documents = nextDossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
                AuditLogs = AppendAudit(cur.AuditLogs, "document_reviewed", $"Document '{slotKey}' marked as {FormatDocStatus(nextStatus)}"),
            };
            return ApiResult<StudentDocumentDossierDto>.Success(nextDossier);
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<StudentDocumentDossierDto>.Failure("Not authenticated.");
        }

        try
        {
            var documentType = MapSlotKeyToBackendDocumentType(slotKey);
            using var request = CreateRequest(HttpMethod.Post, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/documents/fixed/{Uri.EscapeDataString(documentType)}/review");
            var payloadRequest = new ReviewDocumentSlotRequest(action, reason, notifyStudent, expectedFileRevision);
            request.Content = new StringContent(
                JsonSerializer.Serialize(payloadRequest, StudentManagementJsonContext.Default.ReviewDocumentSlotRequest),
                Encoding.UTF8,
                "application/json");
            using var response = await _httpClient.SendAsync(request, ct);

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure(
                    "The document slot is unavailable or this server does not support document review in Desktop.",
                    status: response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            InvalidateCaches();

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var env = await JsonSerializer.DeserializeAsync(stream, StudentManagementJsonContext.Default.StudentDocumentDossierEnvelope, ct);
            var payload = env?.Dossier ?? env?.Data;
            return payload is not null
                ? ApiResult<StudentDocumentDossierDto>.Success(payload)
                : await GetDocumentDossierAsync(studentId, ct);
        }
        catch (Exception ex)
        {
            return ApiResult<StudentDocumentDossierDto>.Failure(ex.Message);
        }
    }

    public async Task<ApiResult<StudentDocumentDossierDto>> UploadFixedDocumentAsync(
        string studentId,
        string slotKey,
        string fileName,
        byte[] fileBytes,
        string contentType = "application/pdf",
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var dossier = cur.Dossier ?? BuildDefaultDossier(cur.Id, cur.StudentType, allMissing: false);
            var nowLabel = DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture);
            var actor = _session.User?.Name ?? "Administrator";

            var updatedSlots = dossier.Slots.Select(slot =>
            {
                if (!string.Equals(slot.Key, slotKey, StringComparison.OrdinalIgnoreCase))
                {
                    return slot;
                }

                var hist = new List<StudentDocumentHistoryEntryDto>(slot.History ?? []);
                hist.Insert(0, new StudentDocumentHistoryEntryDto("uploaded_and_verified", "verified", null, actor, nowLabel, fileName));

                return slot with
                {
                    Status = "verified",
                    IsCompliant = true,
                    HasFile = true,
                    FileName = fileName,
                    MimeType = contentType,
                    FileSize = fileBytes.Length,
                    UploadedAtLabel = nowLabel,
                    VerifiedAtLabel = nowLabel,
                    VerifierName = actor,
                    RejectionReason = null,
                    PreviewUrl = $"/api/v1/admin/students/{studentId}/documents/fixed/{slotKey}",
                    DownloadUrl = $"/api/v1/admin/students/{studentId}/documents/fixed/{slotKey}",
                    History = hist,
                };
            }).ToList();

            var nextDossier = RebuildDossierSummary(dossier with { Slots = updatedSlots });
            _previewDetails[idx] = cur with
            {
                Dossier = nextDossier,
                Documents = nextDossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
                AuditLogs = AppendAudit(cur.AuditLogs, "document_uploaded", $"Uploaded & verified {fileName} for {slotKey}"),
            };
            return ApiResult<StudentDocumentDossierDto>.Success(nextDossier);
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<StudentDocumentDossierDto>.Failure("Not authenticated.");
        }

        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(MapSlotKeyToBackendDocumentType(slotKey)), "document_type");
            form.Add(new StringContent("1"), "auto_verify");
            var byteContent = new ByteArrayContent(fileBytes);
            byteContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
            form.Add(byteContent, "file", fileName);

            using var request = CreateRequest(HttpMethod.Post, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/documents/fixed");
            request.Content = form;
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            InvalidateCaches();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var env = await JsonSerializer.DeserializeAsync(stream, StudentManagementJsonContext.Default.StudentDocumentDossierEnvelope, ct);
            var payload = env?.Dossier ?? env?.Data;
            return payload is not null
                ? ApiResult<StudentDocumentDossierDto>.Success(payload)
                : await GetDocumentDossierAsync(studentId, ct);
        }
        catch (Exception ex)
        {
            return ApiResult<StudentDocumentDossierDto>.Failure(ex.Message);
        }
    }

    public async Task<ApiResult<StudentDocumentDossierDto>> RemoveFixedDocumentAsync(string studentId, string slotKey, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var dossier = cur.Dossier ?? BuildDefaultDossier(cur.Id, cur.StudentType, allMissing: false);
            var updatedSlots = dossier.Slots.Select(slot =>
                string.Equals(slot.Key, slotKey, StringComparison.OrdinalIgnoreCase)
                    ? slot with
                    {
                        Status = "missing",
                        IsCompliant = false,
                        HasFile = false,
                        FileName = null,
                        FileSize = null,
                        UploadedAtLabel = null,
                        VerifiedAtLabel = null,
                        VerifierName = null,
                        RejectionReason = null,
                        PreviewUrl = null,
                        DownloadUrl = null,
                    }
                    : slot).ToList();

            var nextDossier = RebuildDossierSummary(dossier with { Slots = updatedSlots });
            _previewDetails[idx] = cur with { Dossier = nextDossier };
            return ApiResult<StudentDocumentDossierDto>.Success(nextDossier);
        }

        var documentType = MapSlotKeyToBackendDocumentType(slotKey);
        var del = await SendEmptyMutationAsync(
            HttpMethod.Delete,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/documents/fixed/{Uri.EscapeDataString(documentType)}",
            ct);
        return del.IsSuccess
            ? await GetDocumentDossierAsync(studentId, ct)
            : ApiResult<StudentDocumentDossierDto>.Failure(del.ErrorMessage ?? "Could not remove document.");
    }

    public async Task<ApiResult<StudentDocumentDossierDto>> UploadDynamicDocumentAsync(
        string studentId,
        string documentType,
        string fileName,
        byte[] fileBytes,
        string contentType = "application/pdf",
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var dossier = cur.Dossier ?? BuildDefaultDossier(cur.Id, cur.StudentType, allMissing: false);
            var dynList = new List<StudentDynamicDocumentDto>(dossier.DynamicDocuments);
            var newId = $"DYN-{Random.Shared.Next(100, 999)}";
            dynList.Insert(0, new StudentDynamicDocumentDto(
                Id: newId,
                Type: documentType.Trim(),
                FileName: fileName,
                MimeType: contentType,
                FileSize: fileBytes.Length,
                CreatedAtLabel: DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture),
                PreviewUrl: $"/api/v1/admin/students/{studentId}/documents/dynamic/{newId}",
                DownloadUrl: $"/api/v1/admin/students/{studentId}/documents/dynamic/{newId}"));

            var nextDossier = RebuildDossierSummary(dossier with { DynamicDocuments = dynList });
            _previewDetails[idx] = cur with
            {
                Dossier = nextDossier,
                AuditLogs = AppendAudit(cur.AuditLogs, "dynamic_document_added", $"Uploaded additional document: {documentType} ({fileName})"),
            };
            return ApiResult<StudentDocumentDossierDto>.Success(nextDossier);
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<StudentDocumentDossierDto>.Failure("Not authenticated.");
        }

        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(documentType.Trim()), "type");
            var byteContent = new ByteArrayContent(fileBytes);
            byteContent.Headers.ContentType = new MediaTypeHeaderValue(string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
            form.Add(byteContent, "file", fileName);

            using var request = CreateRequest(HttpMethod.Post, $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/documents/dynamic");
            request.Content = form;
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            InvalidateCaches();
            return await GetDocumentDossierAsync(studentId, ct);
        }
        catch (Exception ex)
        {
            return ApiResult<StudentDocumentDossierDto>.Failure(ex.Message);
        }
    }

    public async Task<ApiResult<StudentDocumentDossierDto>> DeleteDynamicDocumentAsync(string studentId, string dynamicDocId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var idx = _previewDetails.FindIndex(d => d.Id == studentId);
            if (idx < 0)
            {
                return ApiResult<StudentDocumentDossierDto>.Failure("Student not found.");
            }

            var cur = _previewDetails[idx];
            var dossier = cur.Dossier ?? BuildDefaultDossier(cur.Id, cur.StudentType, allMissing: false);
            var dynList = dossier.DynamicDocuments.Where(x => x.Id != dynamicDocId).ToList();
            var nextDossier = RebuildDossierSummary(dossier with { DynamicDocuments = dynList });
            _previewDetails[idx] = cur with { Dossier = nextDossier };
            return ApiResult<StudentDocumentDossierDto>.Success(nextDossier);
        }

        var del = await SendEmptyMutationAsync(
            HttpMethod.Delete,
            $"/api/v1/admin/students/{Uri.EscapeDataString(studentId)}/documents/dynamic/{Uri.EscapeDataString(dynamicDocId)}",
            ct);
        return del.IsSuccess
            ? await GetDocumentDossierAsync(studentId, ct)
            : ApiResult<StudentDocumentDossierDto>.Failure(del.ErrorMessage ?? "Could not delete document.");
    }

    public async Task<ApiResult<StudentDocumentsHubDto>> GetDocumentsHubAsync(
        string? search = null,
        string compliance = "all",
        string? missingDoc = null,
        string? studentType = null,
        string? courseId = null,
        string? yearLevel = null,
        int page = 1,
        int perPage = 25,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<StudentDocumentsHubDto>.Success(
                BuildPreviewDocumentsHub(search, compliance, missingDoc, studentType, courseId, yearLevel, page, perPage));
        }

        var qs = BuildQuery(
            ("search", search),
            ("compliance", compliance == "all" ? null : compliance),
            ("missing_doc", string.IsNullOrWhiteSpace(missingDoc) || missingDoc == "all" ? null : missingDoc),
            ("student_type", string.IsNullOrWhiteSpace(studentType) || studentType == "all" ? null : studentType),
            ("course_id", string.IsNullOrWhiteSpace(courseId) || courseId == "all" ? null : courseId),
            ("year_level", string.IsNullOrWhiteSpace(yearLevel) || yearLevel == "all" ? null : yearLevel),
            ("page", Math.Max(1, page).ToString(CultureInfo.InvariantCulture)),
            ("per_page", Math.Clamp(perPage, 10, 100).ToString(CultureInfo.InvariantCulture)));

        var tryHub = !SupportsDocumentsHubEndpointByHost.TryGetValue(HostKey, out var hubSupported) || hubSupported;
        if (tryHub)
        {
            var res = await SendGetAsync($"/api/v1/admin/students/documents/hub{qs}", StudentManagementJsonContext.Default.StudentDocumentsHubEnvelope, ct);
            if (res.IsSuccess && res.Data?.Data is not null)
            {
                SupportsDocumentsHubEndpointByHost[HostKey] = true;
                return ApiResult<StudentDocumentsHubDto>.Success(res.Data.Data);
            }

            if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                SupportsDocumentsHubEndpointByHost[HostKey] = false;
            }
            else if (!res.IsSuccess)
            {
                return ApiResult<StudentDocumentsHubDto>.Failure(res.ErrorMessage ?? "Could not load Documents Compliance Hub.", status: res.StatusCode);
            }
        }

        return await BuildLiveDocumentsHubFallbackAsync(search, compliance, missingDoc, studentType, courseId, yearLevel, page, perPage, ct);
    }

    private async Task<ApiResult<StudentDocumentsHubDto>> BuildLiveDocumentsHubFallbackAsync(
        string? search,
        string compliance,
        string? missingDoc,
        string? studentType,
        string? courseId,
        string? yearLevel,
        int page,
        int perPage,
        CancellationToken ct)
    {
        var stuTask = GetDirectoryWorkspaceAsync(
            query: search,
            courseId: courseId,
            studentType: studentType,
            yearLevel: yearLevel,
            page: page,
            perPage: perPage,
            ct: ct);
        var docsQs = BuildQuery(("q", search), ("per_page", "100"));
        var docsTask = SendGetAsync($"/api/v1/admin/records/documents{docsQs}", StudentManagementJsonContext.Default.StudentRecordDocumentsEnvelope, ct);
        await Task.WhenAll(stuTask, docsTask);

        if (!stuTask.Result.IsSuccess || stuTask.Result.Data is null)
        {
            return ApiResult<StudentDocumentsHubDto>.Failure(stuTask.Result.ErrorMessage ?? "Could not load Documents Compliance Hub.");
        }

        var ws = stuTask.Result.Data;
        var wsStudents = ws.Data ?? [];
        var wsMeta = ws.Meta ?? new PaginationMetaDto(page, perPage, wsStudents.Count, 1, false);
        var docRecords = docsTask.Result.IsSuccess ? (docsTask.Result.Data?.Data ?? []) : [];
        var docsByStudentCode = docRecords
            .GroupBy(d => (d.StudentId ?? string.Empty).Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var templateSlots = BuildDefaultDossier("0", "college", true).Slots;
        var columns = templateSlots.Select(s => new StudentMatrixColumnDto(s.Key, s.Label, s.ShortLabel, s.Required)).ToList();

        var allRows = new List<StudentDocumentMatrixRowDto>();
        foreach (var stu in wsStudents)
        {
            var studentCode = stu.StudentId ?? string.Empty;
            docsByStudentCode.TryGetValue(studentCode.Trim(), out var stuDocs);
            stuDocs ??= [];

            var slots = templateSlots.Select(tmpl =>
            {
                var matched = stuDocs.FirstOrDefault(r =>
                    string.Equals(NormalizeDocumentSlotKey(r.DocumentKey), tmpl.Key, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(NormalizeDocumentSlotKey(r.DocumentLabel), tmpl.Key, StringComparison.OrdinalIgnoreCase));
                var status = string.IsNullOrWhiteSpace(matched?.Status) ? "missing" : matched.Status.Trim().ToLowerInvariant();
                var hasFile = matched is not null && status is not "missing" and not "waived" and not "physical_on_file";
                var isCompliant = status is "verified" or "physical_on_file" or "waived";
                return tmpl with
                {
                    Status = status,
                    IsCompliant = isCompliant,
                    HasFile = hasFile,
                    FileName = !string.IsNullOrWhiteSpace(matched?.FileName) ? matched.FileName : null,
                    MimeType = !string.IsNullOrWhiteSpace(matched?.MimeType) ? matched.MimeType : null,
                    UploadedAtLabel = matched?.UploadedAt,
                    RejectionReason = matched?.RejectionReason,
                    PreviewUrl = BuildFixedDocumentPreviewUrl(stu.Id, tmpl.Key, preview: true),
                    DownloadUrl = BuildFixedDocumentPreviewUrl(stu.Id, tmpl.Key, preview: false),
                };
            }).ToList();

            var dossier = RebuildDossierSummary(new StudentDocumentDossierDto(
                Slots: slots,
                DynamicDocuments: [],
                OfficialDocuments: [],
                Summary: new StudentDocumentSummaryDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false)));

            allRows.Add(new StudentDocumentMatrixRowDto(
                Id: stu.Id,
                StudentId: studentCode,
                FullName: stu.FullName,
                Email: stu.Email,
                StudentType: stu.StudentType,
                AcademicYear: stu.YearLevel,
                CourseCode: stu.Program,
                DynamicCount: 0,
                Summary: dossier.Summary,
                Slots: slots));
        }

        var columnStats = columns.Select(col =>
        {
            var compliant = allRows.Count(r => r.Slots.Any(s => s.Key == col.Key && s.IsCompliant));
            var pending = allRows.Count(r => r.Slots.Any(s => s.Key == col.Key && s.Status == "pending_review"));
            var rejected = allRows.Count(r => r.Slots.Any(s => s.Key == col.Key && s.Status == "rejected"));
            var missing = Math.Max(0, allRows.Count - compliant - pending - rejected);
            var applicable = allRows.Count;
            var pct = applicable > 0 ? (int)Math.Round(compliant * 100.0 / applicable) : 100;
            return new StudentMatrixColumnStatDto(col.Key, col.Label, col.ShortLabel, col.Required, compliant, pending, rejected, missing, applicable, pct);
        }).ToList();

        var kpis = new StudentDocumentsKpisDto(
            TotalStudents: wsMeta.Total,
            FullyCompliant: allRows.Count(r => r.Summary.IsComplete),
            PendingReview: allRows.Count(r => r.Summary.PendingReviewCount > 0),
            MissingRequired: allRows.Count(r => r.Summary.MissingCount > 0),
            RejectedCount: allRows.Count(r => r.Summary.RejectedCount > 0));

        var filtered = allRows.Where(r => compliance switch
        {
            "complete" => r.Summary.IsComplete,
            "pending_review" => r.Summary.PendingReviewCount > 0,
            "missing" => r.Summary.MissingCount > 0,
            "rejected" => r.Summary.RejectedCount > 0,
            _ => true,
        }).ToList();

        if (!string.IsNullOrWhiteSpace(missingDoc) && missingDoc != "all")
        {
            filtered = filtered.Where(r => r.Slots.Any(s => s.Key == missingDoc && !s.IsCompliant)).ToList();
        }

        return ApiResult<StudentDocumentsHubDto>.Success(new StudentDocumentsHubDto(
            Students: filtered,
            Meta: wsMeta,
            MatrixColumns: columns,
            ColumnStats: columnStats,
            Kpis: kpis) { UsesLegacyFallback = true });
    }

    // ========================================================================
    // Duplicate Student Scanner & Merge (duplicates.tsx parity)
    // ========================================================================

    public async Task<ApiResult<StudentDuplicatesWorkspaceDto>> GetDuplicateClustersAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<StudentDuplicatesWorkspaceDto>.Success(BuildPreviewDuplicateClusters());
        }

        var tryDup = !SupportsDuplicatesEndpointByHost.TryGetValue(HostKey, out var dupSupported) || dupSupported;
        if (tryDup)
        {
            var res = await SendGetAsync("/api/v1/admin/students/duplicates", StudentManagementJsonContext.Default.StudentDuplicatesEnvelope, ct);
            if (res.IsSuccess && res.Data?.Data is not null)
            {
                SupportsDuplicatesEndpointByHost[HostKey] = true;
                return ApiResult<StudentDuplicatesWorkspaceDto>.Success(res.Data.Data);
            }

            if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                SupportsDuplicatesEndpointByHost[HostKey] = false;
            }
            else if (!res.IsSuccess)
            {
                return ApiResult<StudentDuplicatesWorkspaceDto>.Failure(res.ErrorMessage ?? "Could not scan for duplicate students.", status: res.StatusCode);
            }
        }

        // Client-side live duplicate scan fallback across GET /api/v1/admin/students
        var wsRes = await GetDirectoryWorkspaceAsync(perPage: 100, bypassCache: true, ct: ct);
        if (!wsRes.IsSuccess || wsRes.Data is null)
        {
            return ApiResult<StudentDuplicatesWorkspaceDto>.Failure(wsRes.ErrorMessage ?? "Could not scan for duplicate students.");
        }

        static DuplicateStudentCardDto ToCard(StudentDirectoryItemDto s) => new(
            Id: s.Id,
            StudentId: s.StudentId,
            FullName: s.FullName,
            Email: s.Email,
            BirthDate: string.Empty,
            Status: s.Status,
            Program: s.Program,
            EnrollmentsCount: s.IsCurrentTermEnrolled ? 1 : 0,
            ClassEnrollmentsCount: 0,
            PortalLinked: s.HasPortalAccount,
            CreatedAt: s.CreatedAt ?? string.Empty);

        var active = (wsRes.Data.Data ?? []).Where(s => !s.IsTrashed).ToList();
        var clusters = new List<DuplicateClusterDto>();

        var byEmail = active
            .Where(s => !string.IsNullOrWhiteSpace(s.Email))
            .GroupBy(s => s.Email.Trim().ToLowerInvariant())
            .Where(g => g.Count() > 1);

        var idx = 1;
        foreach (var grp in byEmail)
        {
            clusters.Add(new DuplicateClusterDto(
                Id: $"CL-{idx++}",
                MatchType: "email",
                MatchLabel: "Duplicate Email Address",
                MatchValue: grp.Key,
                Students: grp.Select(ToCard).ToList()));
        }

        var byName = active
            .Where(s => !string.IsNullOrWhiteSpace(s.FullName))
            .GroupBy(s => s.FullName.Trim().ToLowerInvariant())
            .Where(g => g.Count() > 1);

        foreach (var grp in byName)
        {
            var idKey = string.Join(",", grp.Select(x => x.Id).OrderBy(x => x));
            var existingIdx = clusters.FindIndex(c => string.Join(",", c.Students.Select(x => x.Id).OrderBy(x => x)) == idKey);
            if (existingIdx >= 0)
            {
                clusters[existingIdx] = clusters[existingIdx] with
                {
                    MatchType = "both",
                    MatchLabel = "Exact Email & Name Match",
                };
            }
            else
            {
                clusters.Add(new DuplicateClusterDto(
                    Id: $"CL-{idx++}",
                    MatchType: "name_dob",
                    MatchLabel: "Matching Full Name",
                    MatchValue: grp.First().FullName,
                    Students: grp.Select(ToCard).ToList()));
            }
        }

        var affectedIds = clusters.SelectMany(c => c.Students).Select(s => s.Id).Distinct().Count();
        return ApiResult<StudentDuplicatesWorkspaceDto>.Success(new StudentDuplicatesWorkspaceDto(
            Clusters: clusters,
            Stats: new DuplicateScannerStatsDto(
                TotalClusters: clusters.Count,
                EmailClusters: clusters.Count(c => c.MatchType is "email" or "both"),
                IdentityClusters: clusters.Count(c => c.MatchType is "name_dob" or "both"),
                AffectedStudents: affectedIds)));
    }

    public async Task<ApiResult<DuplicateTransferPreviewDto>> PreviewDuplicateMergeAsync(
        string sourceStudentId,
        string targetStudentId,
        CancellationToken ct = default)
    {
        if (sourceStudentId == targetStudentId)
        {
            return ApiResult<DuplicateTransferPreviewDto>.Failure("Choose two different students: one Source and one Target.");
        }

        if (IsOfflinePreview)
        {
            var src = _previewDetails.FirstOrDefault(d => d.Id == sourceStudentId);
            var dst = _previewDetails.FirstOrDefault(d => d.Id == targetStudentId);
            if (src is null || dst is null)
            {
                return ApiResult<DuplicateTransferPreviewDto>.Failure("One of the selected students was not found.");
            }

            var warnings = new List<string>();
            if (src.LinkedUser is not null && dst.LinkedUser is not null)
            {
                warnings.Add($"Both profiles have linked portal accounts ({src.LinkedUser.Email} and {dst.LinkedUser.Email}). The target portal login will be kept.");
            }
            if (src.CourseId != dst.CourseId)
            {
                warnings.Add($"Program differs ({src.Program} vs {dst.Program}). Transferred subjects will retain their historical curriculum linkage.");
            }
            if ((src.ActiveHolds?.Count ?? 0) > 0)
            {
                warnings.Add($"Source profile carries {src.ActiveHolds!.Count} active hold(s) that will be reviewed on the target profile.");
            }

            var counts = new DuplicateTransferCountsDto(
                EnrollmentsCount: src.CurrentEnrollmentId is not null ? 1 : 0,
                SubjectEnrollmentsCount: (src.Checklist ?? []).SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).Count(s => s.IsEnrolled),
                ClassEnrollmentsCount: src.EnrolledClasses?.Count ?? 0,
                TuitionLedgersCount: src.OverallTuition > 0 ? 1 : 0,
                TransactionsCount: src.RecentPayments?.Count ?? 0,
                ClearancesCount: src.GradeReleasePeriods?.Count ?? 0,
                AttendanceRecordsCount: (src.EnrolledClasses?.Count ?? 0) * 6);

            return ApiResult<DuplicateTransferPreviewDto>.Success(new DuplicateTransferPreviewDto(
                SourceId: src.Id,
                SourceName: src.FullName,
                SourceStudentId: src.StudentId,
                TargetId: dst.Id,
                TargetName: dst.FullName,
                TargetStudentId: dst.StudentId,
                RecordsToTransfer: counts,
                Warnings: warnings,
                SafeToProceed: true));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<DuplicateTransferPreviewDto>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, "/api/v1/admin/students/duplicates/preview");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new DuplicateMergePreviewRequest(sourceStudentId, targetStudentId), StudentManagementJsonContext.Default.DuplicateMergePreviewRequest),
                Encoding.UTF8,
                "application/json");
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return ApiResult<DuplicateTransferPreviewDto>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var env = await JsonSerializer.DeserializeAsync(stream, StudentManagementJsonContext.Default.DuplicateTransferPreviewEnvelope, ct);
            return env?.Data is not null
                ? ApiResult<DuplicateTransferPreviewDto>.Success(env.Data)
                : ApiResult<DuplicateTransferPreviewDto>.Failure("Empty transfer preview response.");
        }
        catch (Exception ex)
        {
            return ApiResult<DuplicateTransferPreviewDto>.Failure(ex.Message);
        }
    }

    public async Task<ApiResult<string>> MergeDuplicateStudentsAsync(
        string sourceStudentId,
        string targetStudentId,
        bool archiveSource = true,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var srcIdx = _previewDetails.FindIndex(d => d.Id == sourceStudentId);
            var dstIdx = _previewDetails.FindIndex(d => d.Id == targetStudentId);
            if (srcIdx < 0 || dstIdx < 0)
            {
                return ApiResult<string>.Failure("Source or target student not found.");
            }

            var src = _previewDetails[srcIdx];
            var dst = _previewDetails[dstIdx];

            var mergedPayments = new List<StudentRecentPaymentDto>(dst.RecentPayments ?? []);
            foreach (var p in src.RecentPayments ?? [])
            {
                if (mergedPayments.All(x => x.Id != p.Id))
                {
                    mergedPayments.Add(p);
                }
            }

            var mergedHolds = new List<StudentHoldDetailDto>(dst.ActiveHolds ?? []);
            foreach (var h in src.ActiveHolds ?? [])
            {
                if (mergedHolds.All(x => x.Id != h.Id))
                {
                    mergedHolds.Add(h);
                }
            }

            _previewDetails[dstIdx] = dst with
            {
                Phone = string.IsNullOrWhiteSpace(dst.Phone) ? src.Phone : dst.Phone,
                Address = string.IsNullOrWhiteSpace(dst.Address) ? src.Address : dst.Address,
                Lrn = string.IsNullOrWhiteSpace(dst.Lrn) ? src.Lrn : dst.Lrn,
                RecentPayments = mergedPayments,
                ActiveHolds = mergedHolds,
                AuditLogs = AppendAudit(dst.AuditLogs, "merged_duplicate", $"Merged duplicate profile {src.FullName} ({src.StudentId}) into this canonical record"),
                UpdatedAt = "Just now",
            };

            if (archiveSource)
            {
                _previewArchivedIds.Add(src.Id);
                _previewDetails[srcIdx] = src with
                {
                    IsTrashed = true,
                    DeletedAt = DateTime.Now.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture),
                    Remarks = $"Merged into {dst.StudentId}",
                };
            }
            else
            {
                _previewDetails[srcIdx] = src with
                {
                    Email = string.Empty,
                    Remarks = $"Merged into {dst.StudentId}",
                };
            }

            return ApiResult<string>.Success($"Merged {src.FullName} ({src.StudentId}) into {dst.FullName} ({dst.StudentId})" + (archiveSource ? " and archived source profile." : "."));
        }

        return await SendMutationAsync(
            HttpMethod.Post,
            "/api/v1/admin/students/duplicates/merge",
            new DuplicateMergeRequest(sourceStudentId, targetStudentId, archiveSource),
            StudentManagementJsonContext.Default.DuplicateMergeRequest,
            ct);
    }

    // ========================================================================
    // Batch CSV/TSV Intake (student-batch-intake.tsx parity)
    // ========================================================================

    public static (List<BatchInputRowDto> Rows, List<(int RowNumber, string Message)> ParseErrors) ParseDelimitedStudents(string input)
    {
        var normalized = (input ?? string.Empty).TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return ([], []);
        }

        var delimiter = DetectDelimiter(normalized);
        var records = new List<(List<string> Values, string? Malformed)>();

        var inQuotes = false;
        var justClosedQuote = false;
        var currentField = new StringBuilder();
        var currentRow = new List<string>();
        string? malformed = null;

        void PushRecord()
        {
            currentRow.Add(currentField.ToString());
            var isBlank = malformed is null && currentRow.All(c => string.IsNullOrWhiteSpace(c));
            if (!isBlank)
            {
                records.Add((new List<string>(currentRow), malformed));
            }
            currentField.Clear();
            currentRow.Clear();
            justClosedQuote = false;
            malformed = null;
        }

        for (var i = 0; i < normalized.Length; i++)
        {
            var ch = normalized[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < normalized.Length && normalized[i + 1] == '"')
                    {
                        currentField.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                        justClosedQuote = true;
                    }
                }
                else
                {
                    currentField.Append(ch);
                }
                continue;
            }

            if (justClosedQuote)
            {
                if (ch == delimiter)
                {
                    currentRow.Add(currentField.ToString());
                    currentField.Clear();
                    justClosedQuote = false;
                }
                else if (ch == '\n')
                {
                    PushRecord();
                }
                else if (ch == ' ' || (ch == '\t' && delimiter != '\t'))
                {
                }
                else
                {
                    malformed ??= "Unexpected characters after a closing quote.";
                    currentField.Append(ch);
                    justClosedQuote = false;
                }
                continue;
            }

            if (ch == '"')
            {
                if (string.IsNullOrWhiteSpace(currentField.ToString()))
                {
                    inQuotes = true;
                    currentField.Clear();
                }
                else
                {
                    malformed ??= "Unexpected quote inside an unquoted field.";
                    currentField.Append(ch);
                }
            }
            else if (ch == delimiter)
            {
                currentRow.Add(currentField.ToString());
                currentField.Clear();
            }
            else if (ch == '\n')
            {
                PushRecord();
            }
            else
            {
                currentField.Append(ch);
            }
        }

        if (inQuotes)
        {
            malformed ??= "Unclosed quoted field.";
            PushRecord();
        }
        else if (currentRow.Count > 0 || currentField.Length > 0 || justClosedQuote)
        {
            PushRecord();
        }

        if (records.Count < 2)
        {
            return ([], records.Count == 1 && records[0].Malformed is not null
                ? [(0, $"Header row: {records[0].Malformed}")]
                : []);
        }

        var headers = records[0].Values
            .Select(h => new string(h.Trim().ToLowerInvariant().Replace(' ', '_').Where(c => char.IsLetterOrDigit(c) || c == '_').ToArray()))
            .ToList();

        var rows = new List<BatchInputRowDto>();
        var errors = new List<(int, string)>();

        for (var idx = 1; idx < records.Count; idx++)
        {
            var rec = records[idx];
            if (rec.Malformed is not null)
            {
                errors.Add((idx, rec.Malformed));
                continue;
            }

            if (rec.Values.Count != headers.Count)
            {
                errors.Add((idx, $"Expected {headers.Count} column(s), found {rec.Values.Count}. Wrap values with commas in double quotes."));
                continue;
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var c = 0; c < headers.Count; c++)
            {
                if (!string.IsNullOrWhiteSpace(headers[c]))
                {
                    map[headers[c]] = rec.Values[c].Trim();
                }
            }

            string Get(params string[] keys)
            {
                foreach (var k in keys)
                {
                    if (map.TryGetValue(k, out var val) && !string.IsNullOrWhiteSpace(val))
                    {
                        return val;
                    }
                }
                return string.Empty;
            }

            rows.Add(new BatchInputRowDto(
                FirstName: Get("first_name", "firstname", "given_name"),
                MiddleName: NullIfEmpty(Get("middle_name", "middlename")),
                LastName: Get("last_name", "lastname", "surname"),
                Gender: NullIfEmpty(Get("gender", "sex")),
                BirthDate: NullIfEmpty(Get("birth_date", "birthdate", "dob")),
                Email: NullIfEmpty(Get("email", "email_address")),
                Phone: NullIfEmpty(Get("phone", "mobile", "contact")),
                Program: NullIfEmpty(Get("program", "course", "course_code")),
                YearLevel: NullIfEmpty(Get("year_level", "academic_year", "grade_level", "year")),
                Status: NullIfEmpty(Get("status")),
                StudentType: NullIfEmpty(Get("student_type", "type", "category")),
                Lrn: NullIfEmpty(Get("lrn", "external_id")),
                StudentId: NullIfEmpty(Get("student_id", "id_number"))));
        }

        return (rows, errors);
    }

    public static string BuildBatchTemplateCsv(string sampleProgramCode = "BSCS")
    {
        return string.Join(Environment.NewLine, new[]
        {
            "first_name,middle_name,last_name,gender,birth_date,email,phone,program,year_level,status,student_type,lrn",
            $"Ana,M.,Dela Cruz,Female,2006-04-15,ana.delacruz@school.edu,09171234567,{sampleProgramCode},1,enrolled,college,109876543210",
            $"Marco,R.,Villanueva,Male,2005-09-21,marco.villanueva@school.edu,09189876543,{sampleProgramCode},1,applicant,college,109876543211",
        });
    }

    public async Task<ApiResult<BatchValidateResponseDto>> ValidateBatchImportAsync(List<BatchInputRowDto> rows, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<BatchValidateResponseDto>.Success(ValidateBatchLocally(rows));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<BatchValidateResponseDto>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, "/api/v1/admin/students/batch-import/validate");
            request.Content = new StringContent(
                JsonSerializer.Serialize(new BatchValidateRequest(rows), StudentManagementJsonContext.Default.BatchValidateRequest),
                Encoding.UTF8,
                "application/json");
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return ApiResult<BatchValidateResponseDto>.Failure(
                    "This server does not support batch student import. Update the KoAkademy server or use batch import in the web app.",
                    status: response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                return ApiResult<BatchValidateResponseDto>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var data = await JsonSerializer.DeserializeAsync(stream, StudentManagementJsonContext.Default.BatchValidateResponseDto, ct);
            return data?.Summary is not null && data.Rows is not null
                && data.Rows.All(row => row.Normalized is not null && row.Errors is not null && row.Warnings is not null)
                ? ApiResult<BatchValidateResponseDto>.Success(data)
                : ApiResult<BatchValidateResponseDto>.Failure("Empty validation response.");
        }
        catch (Exception ex)
        {
            return ApiResult<BatchValidateResponseDto>.Failure(ex.Message);
        }
    }

    public async Task<ApiResult<BatchCommitResultDto>> CommitBatchImportAsync(
        List<BatchValidatedRowDto> rows,
        bool skipDuplicates = true,
        bool provisionPortals = false,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var created = new List<BatchCreatedStudentDto>();
            var failed = new List<BatchFailedRowDto>();

            foreach (var row in rows)
            {
                var student = row.Normalized;
                int? courseId = int.TryParse(student.CourseId, out var cid) ? cid : 1;
                var createRes = await CreateStudentWithIdAsync(new CreateStudentRequest(
                    StudentId: student.StudentId,
                    Lrn: student.Lrn,
                    FirstName: student.FirstName,
                    MiddleName: student.MiddleName,
                    LastName: student.LastName,
                    Suffix: null,
                    StudentType: student.StudentType,
                    Status: student.Status,
                    CourseId: courseId,
                    AcademicYear: student.AcademicYear ?? 1,
                    Email: student.Email,
                    Phone: student.Phone,
                    Gender: student.Gender,
                    BirthDate: student.BirthDate,
                    Address: null,
                    Remarks: "Batch CSV intake",
                    ProvisionPortalAccount: provisionPortals,
                    SendActivationLink: provisionPortals), ct);

                if (createRes.IsSuccess && createRes.Data.CreatedId is not null)
                {
                    var match = _previewDetails.FirstOrDefault(d => d.Id == createRes.Data.CreatedId);
                    created.Add(new BatchCreatedStudentDto(createRes.Data.CreatedId, match?.StudentId ?? "AUTO", row.FullName));
                }
                else
                {
                    failed.Add(new BatchFailedRowDto(row.RowNumber, row.FullName, createRes.ErrorMessage ?? "Could not create row"));
                }
            }

            return ApiResult<BatchCommitResultDto>.Success(new BatchCommitResultDto(created.Count, failed.Count, created, failed));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<BatchCommitResultDto>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Post, "/api/v1/admin/students/batch-import/commit");
            var payload = new BatchCommitRequest(rows.Select(row => row.Normalized).ToList(), !skipDuplicates, provisionPortals);
            request.Content = new StringContent(
                JsonSerializer.Serialize(payload, StudentManagementJsonContext.Default.BatchCommitRequest),
                Encoding.UTF8,
                "application/json");
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return ApiResult<BatchCommitResultDto>.Failure(
                    "This server does not support batch student import. Update the KoAkademy server or use batch import in the web app.",
                    status: response.StatusCode);
            }

            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.UnprocessableEntity)
            {
                return ApiResult<BatchCommitResultDto>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var data = JsonSerializer.Deserialize(body, StudentManagementJsonContext.Default.BatchCommitResultDto);
            if (data?.Created is null || data.Failed is null)
            {
                return ApiResult<BatchCommitResultDto>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            if (data.CreatedCount > 0)
            {
                InvalidateCaches();
            }

            int OriginalRowNumber(int submittedRow) =>
                submittedRow > 0 && submittedRow <= rows.Count ? rows[submittedRow - 1].RowNumber : submittedRow;

            return ApiResult<BatchCommitResultDto>.Success(data with
            {
                Failed = data.Failed.Select(failure => failure with { RowNumber = OriginalRowNumber(failure.RowNumber) }).ToList(),
                ActivationFailed = data.ActivationFailed?.Select(failure => failure with { RowNumber = OriginalRowNumber(failure.RowNumber) }).ToList(),
            });
        }
        catch (Exception ex)
        {
            return ApiResult<BatchCommitResultDto>.Failure(ex.Message);
        }
    }

    // ========================================================================
    // GWA Calculation Helper (show.tsx parity)
    // ========================================================================

    internal static ChecklistGwaPolicy? ToChecklistPolicy(GradingPolicyConfigDto? config)
    {
        if (config is null)
        {
            return null;
        }

        var bands = config.Bands?
            .Select(b => new ChecklistGwaBand(b.Symbol, b.Min, b.Max, b.Outcome, b.QualityPoints))
            .ToList();

        return new ChecklistGwaPolicy(
            InputType: config.InputType,
            NumericMin: config.NumericMin,
            NumericMax: config.NumericMax,
            Direction: config.Direction,
            DecimalPlaces: config.DecimalPlaces,
            IncludeFailedInGwa: config.IncludeFailedInGwa,
            GwaFormula: config.GwaFormula,
            GwaSubjectDivisorBasis: config.GwaSubjectDivisorBasis,
            GwaCalculationMetric: config.GwaCalculationMetric,
            IncludeCreditedInGwa: config.IncludeCreditedInGwa,
            ZeroIsDropped: config.ZeroIsDropped,
            TreatIncompleteAs: config.TreatIncompleteAs,
            ExcludeZeroUnitSubjects: config.ExcludeZeroUnitSubjects,
            TransfereeScaleEnabled: config.TransfereeScaleEnabled,
            TransfereePointScaleMin: config.TransfereePointScaleMin,
            TransfereePointScaleMax: config.TransfereePointScaleMax,
            TransfereePointPassingGrade: config.TransfereePointPassingGrade,
            TransfereePointDirection: config.TransfereePointDirection,
            TransfereeConversionMethod: config.TransfereeConversionMethod,
            ExcludedKeywords: config.ExcludedKeywords,
            ExcludedSubjectIds: config.ExcludedSubjectIds,
            Bands: bands,
            PolicyName: config.Name,
            PolicyVersion: config.PolicyVersion,
            RetakeStrategy: config.RetakeStrategy);
    }

    internal static ChecklistGwaExclusionMatch? GetChecklistGwaExclusion(
        StudentChecklistSubjectDto subject,
        GradingPolicyConfigDto? config = null) =>
        ChecklistGwa.GetExclusionMatch(ToSubjectInput(subject), ToChecklistPolicy(config));

    internal static ChecklistGwaBreakdown ComputeChecklistBreakdown(
        IEnumerable<StudentChecklistSubjectDto> subjects,
        GradingPolicyConfigDto? config = null)
    {
        var policy = ToChecklistPolicy(config);
        var subjectList = subjects as IList<StudentChecklistSubjectDto> ?? subjects.ToList();
        var baseInputs = subjectList.Select(ToSubjectInput);
        var baseBreakdown = ChecklistGwa.ComputeBreakdown(baseInputs, policy);

        if (string.Equals(config?.RetakeStrategy, "all", StringComparison.OrdinalIgnoreCase))
        {
            var expandedInputs = subjectList.SelectMany(s => s.History is { Count: > 1 }
                ? s.History.Select((h, idx) => new ChecklistGwaSubjectInput(
                    SubjectId: s.Id,
                    Code: s.Code,
                    Title: $"{s.Title} (Take {s.History.Count - idx})",
                    Units: s.Units,
                    Grade: h.Grade,
                    GradeSymbol: h.GradeSymbol,
                    GradeOutcome: h.GradeOutcome,
                    GradeQualityPoints: h.GradeQualityPoints,
                    Classification: string.IsNullOrWhiteSpace(h.Classification) ? s.Classification : h.Classification,
                    IsEnrolled: true,
                    Status: null))
                : (ChecklistGwaSubjectInput[])[ToSubjectInput(s)]);
            var expandedBreakdown = ChecklistGwa.ComputeBreakdown(expandedInputs, policy);
            return expandedBreakdown with
            {
                Summary = baseBreakdown.Summary with
                {
                    Gwa = expandedBreakdown.Summary.Gwa,
                    ExcludedFromGwaCount = expandedBreakdown.Summary.ExcludedFromGwaCount,
                },
            };
        }

        return baseBreakdown;
    }

    internal static ChecklistGwaSummary ComputeChecklistSummary(
        IEnumerable<StudentChecklistSubjectDto> subjects,
        GradingPolicyConfigDto? config = null) =>
        ComputeChecklistBreakdown(subjects, config).Summary;

    private static ChecklistGwaSubjectInput ToSubjectInput(StudentChecklistSubjectDto s) =>
        new(
            SubjectId: s.Id,
            Code: s.Code,
            Title: s.Title,
            Units: s.Units,
            Grade: s.Grade,
            GradeSymbol: s.GradeSymbol,
            GradeOutcome: s.GradeOutcome,
            GradeQualityPoints: s.GradeQualityPoints,
            Classification: s.Classification,
            IsEnrolled: s.IsEnrolled,
            Status: s.Status);

    public static (double? Gwa, int GradedCount, int TotalCount, double GradedUnits, double TotalUnits) ComputeGwa(
        IEnumerable<StudentChecklistSubjectDto> subjects,
        GradingPolicyConfigDto? config = null)
    {
        var summary = ComputeChecklistSummary(subjects, config);
        return (summary.Gwa, summary.GradedCount, summary.TotalCount, summary.EarnedUnits, summary.TotalUnits);
    }

    public static bool IsPassingGrade(
        string? grade,
        GradingPolicyConfigDto? config = null,
        string? classification = null) =>
        ChecklistGwa.IsPassing(
            grade: grade,
            symbol: null,
            storedOutcome: null,
            status: null,
            classification: classification,
            policy: ToChecklistPolicy(config));

    public static string FormatYearLabel(int year) => year switch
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

    public static string FormatStatusLabel(string status) => (status ?? string.Empty).ToLowerInvariant() switch
    {
        "enrolled" => "Enrolled",
        "applicant" => "Applicant",
        "on_leave" => "On Leave",
        "withdrawn" => "Withdrawn",
        "dropped" => "Dropped Out",
        "graduated" => "Graduated",
        "transferred" => "Transferred",
        _ => string.IsNullOrWhiteSpace(status) ? "Unknown" : status,
    };

    public static string FormatTypeLabel(string type) => (type ?? string.Empty).ToLowerInvariant() switch
    {
        "shs" => "Senior High School",
        "tesda" => "TESDA",
        "dhrt" => "DHRT",
        _ => "College Student",
    };

    public static string FormatDocStatus(string status) => (status ?? string.Empty).ToLowerInvariant() switch
    {
        "verified" => "Verified",
        "physical_on_file" => "Physical Copy",
        "waived" => "Waived (N/A)",
        "pending_review" => "Pending Review",
        "rejected" => "Rejected",
        _ => "Missing",
    };

    public static string FormatOfficeLabel(string office) => (office ?? string.Empty).ToLowerInvariant() switch
    {
        "registrar" => "Registrar",
        "accounting" or "finance" => "Accounting / Finance",
        "library" => "Library",
        "student_affairs" => "Student Affairs",
        _ => string.IsNullOrWhiteSpace(office) ? "Registrar" : office,
    };

    // ========================================================================
    // Internal Preview Builders & Filters
    // ========================================================================

    private BatchValidateResponseDto ValidateBatchLocally(List<BatchInputRowDto> rows)
    {
        var opts = BuildPreviewOptions();
        var courseList = opts.Courses ?? [];
        var existingEmails = _previewDetails
            .Where(d => !_previewArchivedIds.Contains(d.Id) && !string.IsNullOrWhiteSpace(d.Email))
            .Select(d => d.Email.Trim().ToLowerInvariant())
            .ToHashSet();

        var validatedRows = new List<BatchValidatedRowDto>();
        var validCount = 0;
        var errorCount = 0;
        var dupCount = 0;

        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            var errors = new List<string>();
            var warnings = new List<string>();

            if (string.IsNullOrWhiteSpace(r.FirstName)) errors.Add("Missing first name.");
            if (string.IsNullOrWhiteSpace(r.LastName)) errors.Add("Missing last name.");
            if (!string.IsNullOrWhiteSpace(r.Email) && !r.Email.Contains('@')) errors.Add("Invalid email format.");

            var matchedCourse = courseList.FirstOrDefault(c =>
                string.Equals(c.Code, r.Program, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Id, r.Program, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(r.Program) && matchedCourse is null)
            {
                warnings.Add($"Program '{r.Program}' not matched — defaulting to {courseList.FirstOrDefault()?.Code ?? "BSCS"}.");
            }
            matchedCourse ??= courseList.FirstOrDefault();

            var isDup = !string.IsNullOrWhiteSpace(r.Email) && existingEmails.Contains(r.Email.Trim().ToLowerInvariant());
            if (isDup)
            {
                dupCount++;
                warnings.Add("Matches an existing student's email address.");
            }

            var isValid = errors.Count == 0;
            if (isValid) validCount++;
            else errorCount++;

            var yr = int.TryParse(r.YearLevel, out var parsedYr) ? Math.Clamp(parsedYr, 1, 12) : 1;
            validatedRows.Add(new BatchValidatedRowDto(
                RowNumber: i + 1,
                Valid: isValid,
                Errors: errors,
                Warnings: warnings,
                Normalized: new BatchNormalizedRowDto(
                    StudentType: string.IsNullOrWhiteSpace(r.StudentType) ? "college" : r.StudentType.ToLowerInvariant(),
                    StudentId: r.StudentId,
                    Lrn: r.Lrn,
                    FirstName: r.FirstName,
                    MiddleName: r.MiddleName,
                    LastName: r.LastName,
                    Gender: string.IsNullOrWhiteSpace(r.Gender) ? "Male" : r.Gender,
                    BirthDate: r.BirthDate,
                    Email: r.Email,
                    Phone: r.Phone,
                    CourseId: matchedCourse?.Id ?? "1",
                    ProgramLabel: matchedCourse?.Code ?? "BSCS",
                    AcademicYear: yr,
                    Status: string.IsNullOrWhiteSpace(r.Status) ? "enrolled" : r.Status.ToLowerInvariant()),
                Duplicate: isDup));
        }

        return new BatchValidateResponseDto(
            Summary: new BatchValidateSummaryDto(rows.Count, validCount, errorCount, dupCount),
            Rows: validatedRows);
    }

    private StudentDirectoryWorkspaceDto BuildPreviewDirectoryWorkspace(
        string? query,
        string triage,
        string? status,
        string? courseId,
        string? studentType,
        string? yearLevel,
        string? clearance,
        string? currentEnrollment,
        string? scholarshipType,
        string? isIndigenous,
        string sort,
        string direction,
        int page,
        int perPage)
    {
        var allMapped = _previewDetails.Select(ToDirectoryItem).ToList();
        var activeOnly = allMapped.Where(s => !s.IsTrashed).ToList();

        var triageCounts = new StudentTriageCountsDto(
            All: activeOnly.Count,
            NeedsDocReview: activeOnly.Count(s => s.DocsPendingReviewCount > 0),
            MissingDocs: activeOnly.Count(s => s.DocsRequiredTotal > 0 && s.DocsCompliantCount < s.DocsRequiredTotal),
            ActiveHolds: activeOnly.Count(s => s.ActiveHoldsCount > 0),
            NoPortal: activeOnly.Count(s => !s.HasPortalAccount),
            IncompleteProfile: activeOnly.Count(s => s.ProfileCompletionPercent < 80),
            Trashed: allMapped.Count(s => s.IsTrashed));

        var stats = new StudentDirectoryStatsDto(
            TotalStudents: activeOnly.Count,
            TotalEnrolled: activeOnly.Count(s => string.Equals(s.StatusKey, "enrolled", StringComparison.OrdinalIgnoreCase)),
            TotalApplicants: activeOnly.Count(s => string.Equals(s.StatusKey, "applicant", StringComparison.OrdinalIgnoreCase)),
            TotalGraduated: activeOnly.Count(s => string.Equals(s.StatusKey, "graduated", StringComparison.OrdinalIgnoreCase)));

        var filtered = ApplyClientSideDirectoryFilters(
            allMapped, query, triage, status, courseId, studentType, yearLevel,
            clearance, currentEnrollment, scholarshipType, isIndigenous);

        var asc = string.Equals(direction, "asc", StringComparison.OrdinalIgnoreCase);
        filtered = sort switch
        {
            "name" => (asc ? filtered.OrderBy(s => s.FullName, StringComparer.OrdinalIgnoreCase) : filtered.OrderByDescending(s => s.FullName, StringComparer.OrdinalIgnoreCase)).ToList(),
            "student_id" => (asc ? filtered.OrderBy(s => s.StudentId, StringComparer.OrdinalIgnoreCase) : filtered.OrderByDescending(s => s.StudentId, StringComparer.OrdinalIgnoreCase)).ToList(),
            _ => asc ? filtered.AsEnumerable().Reverse().ToList() : filtered,
        };

        var safePerPage = Math.Clamp(perPage, 10, 100);
        var total = filtered.Count;
        var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)safePerPage));
        var safePage = Math.Clamp(page, 1, lastPage);
        var pageItems = filtered.Skip((safePage - 1) * safePerPage).Take(safePerPage).ToList();

        return new StudentDirectoryWorkspaceDto(
            Data: pageItems,
            Meta: new PaginationMetaDto(safePage, safePerPage, total, lastPage, safePage < lastPage),
            Stats: stats,
            TriageCounts: triageCounts);
    }

    private StudentDocumentsHubDto BuildPreviewDocumentsHub(
        string? search,
        string compliance,
        string? missingDoc,
        string? studentType,
        string? courseId,
        string? yearLevel,
        int page,
        int perPage)
    {
        var active = _previewDetails.Where(d => !_previewArchivedIds.Contains(d.Id)).ToList();

        var scoped = active
            .Where(d => string.IsNullOrWhiteSpace(studentType) || studentType == "all" || string.Equals(d.StudentType, studentType, StringComparison.OrdinalIgnoreCase))
            .Where(d => string.IsNullOrWhiteSpace(courseId) || courseId == "all" || d.CourseId == courseId)
            .Where(d => string.IsNullOrWhiteSpace(yearLevel) || yearLevel == "all" || d.AcademicYear.ToString(CultureInfo.InvariantCulture) == yearLevel)
            .Where(d => string.IsNullOrWhiteSpace(search)
                || d.FullName.Contains(search, StringComparison.OrdinalIgnoreCase)
                || d.StudentId.Contains(search, StringComparison.OrdinalIgnoreCase)
                || d.Lrn.Contains(search, StringComparison.OrdinalIgnoreCase)
                || d.Email.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var sampleSlots = BuildDefaultDossier("0", "college", false).Slots;
        var columns = sampleSlots.Select(s => new StudentMatrixColumnDto(s.Key, s.Label, s.ShortLabel, s.Required)).ToList();

        var columnStats = columns.Select(col =>
        {
            var compliant = 0;
            var pending = 0;
            var rejected = 0;
            var missing = 0;
            foreach (var d in scoped)
            {
                var slot = (d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false)).Slots.FirstOrDefault(s => s.Key == col.Key);
                if (slot is null) continue;
                if (slot.IsCompliant) compliant++;
                else if (slot.Status == "pending_review") pending++;
                else if (slot.Status == "rejected") rejected++;
                else missing++;
            }

            var applicable = scoped.Count;
            var pct = applicable > 0 ? (int)Math.Round(compliant * 100.0 / applicable) : 100;
            return new StudentMatrixColumnStatDto(col.Key, col.Label, col.ShortLabel, col.Required, compliant, pending, rejected, missing, applicable, pct);
        }).ToList();

        var kpis = new StudentDocumentsKpisDto(
            TotalStudents: scoped.Count,
            FullyCompliant: scoped.Count(d => (d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false)).Summary.IsComplete),
            PendingReview: scoped.Count(d => (d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false)).Summary.PendingReviewCount > 0),
            MissingRequired: scoped.Count(d => !(d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false)).Summary.IsComplete),
            RejectedCount: scoped.Count(d => (d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false)).Summary.RejectedCount > 0));

        var filtered = scoped.Where(d =>
        {
            var dos = d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false);
            var compOk = compliance switch
            {
                "complete" => dos.Summary.IsComplete,
                "pending_review" => dos.Summary.PendingReviewCount > 0,
                "missing" => !dos.Summary.IsComplete,
                "rejected" => dos.Summary.RejectedCount > 0,
                _ => true,
            };
            if (!compOk) return false;
            if (!string.IsNullOrWhiteSpace(missingDoc) && missingDoc != "all")
            {
                var targetSlot = dos.Slots.FirstOrDefault(s => s.Key == missingDoc);
                if (targetSlot is null || targetSlot.IsCompliant) return false;
            }
            return true;
        }).ToList();

        var safePerPage = Math.Clamp(perPage, 10, 100);
        var lastPage = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)safePerPage));
        var safePage = Math.Clamp(page, 1, lastPage);

        var rows = filtered.Skip((safePage - 1) * safePerPage).Take(safePerPage).Select(d =>
        {
            var dos = d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false);
            return new StudentDocumentMatrixRowDto(
                Id: d.Id,
                StudentId: d.StudentId,
                FullName: d.FullName,
                Email: d.Email,
                StudentType: d.StudentTypeLabel,
                AcademicYear: d.YearLevel,
                CourseCode: d.Program,
                DynamicCount: dos.DynamicDocuments.Count,
                Summary: dos.Summary,
                Slots: dos.Slots);
        }).ToList();

        return new StudentDocumentsHubDto(
            Students: rows,
            Meta: new PaginationMetaDto(safePage, safePerPage, filtered.Count, lastPage, safePage < lastPage),
            MatrixColumns: columns,
            ColumnStats: columnStats,
            Kpis: kpis);
    }

    private StudentDuplicatesWorkspaceDto BuildPreviewDuplicateClusters()
    {
        var active = _previewDetails.Where(d => !_previewArchivedIds.Contains(d.Id)).ToList();
        var clusters = new List<DuplicateClusterDto>();

        // 1. Exact email matches
        var emailGroups = active
            .Where(d => !string.IsNullOrWhiteSpace(d.Email))
            .GroupBy(d => d.Email.Trim().ToLowerInvariant())
            .Where(g => g.Count() > 1);

        var emailClusterCount = 0;
        var identityClusterCount = 0;
        var seenPairs = new HashSet<string>();

        foreach (var grp in emailGroups)
        {
            emailClusterCount++;
            var key = string.Join(",", grp.Select(x => x.Id).OrderBy(x => x));
            seenPairs.Add(key);
            clusters.Add(new DuplicateClusterDto(
                Id: $"email:{grp.Key}",
                MatchType: "email",
                MatchLabel: "Exact Email Match",
                MatchValue: grp.Key,
                Students: grp.Select(ToDuplicateCard).ToList()));
        }

        // 2. Normalized Name + DOB matches
        var identityGroups = active
            .Where(d => !string.IsNullOrWhiteSpace(d.BirthDate))
            .GroupBy(d => $"{d.FirstName.Trim().ToLowerInvariant()} {d.LastName.Trim().ToLowerInvariant()}|{d.BirthDate.Trim()}")
            .Where(g => g.Count() > 1);

        foreach (var grp in identityGroups)
        {
            var key = string.Join(",", grp.Select(x => x.Id).OrderBy(x => x));
            if (seenPairs.Contains(key))
            {
                var existingIdx = clusters.FindIndex(c => string.Join(",", c.Students.Select(x => x.Id).OrderBy(x => x)) == key);
                if (existingIdx >= 0)
                {
                    clusters[existingIdx] = clusters[existingIdx] with
                    {
                        MatchType = "both",
                        MatchLabel = "Email + Name & DOB Match",
                    };
                }
                identityClusterCount++;
                continue;
            }

            identityClusterCount++;
            var sample = grp.First();
            clusters.Add(new DuplicateClusterDto(
                Id: $"dob:{grp.Key}",
                MatchType: "name_dob",
                MatchLabel: "Name + Birth Date Match",
                MatchValue: $"{sample.FirstName} {sample.LastName} · {sample.BirthDateLabel}",
                Students: grp.Select(ToDuplicateCard).ToList()));
        }

        var affectedIds = clusters.SelectMany(c => c.Students).Select(s => s.Id).Distinct().Count();
        return new StudentDuplicatesWorkspaceDto(
            Clusters: clusters,
            Stats: new DuplicateScannerStatsDto(clusters.Count, emailClusterCount, identityClusterCount, affectedIds));
    }

    private static DuplicateStudentCardDto ToDuplicateCard(StudentDetailDto d) =>
        new(
            Id: d.Id,
            StudentId: d.StudentId,
            FullName: d.FullName,
            Email: d.Email,
            BirthDate: d.BirthDateLabel,
            Status: d.Status,
            Program: d.Program,
            EnrollmentsCount: d.CurrentEnrollmentId is not null ? 1 : 0,
            ClassEnrollmentsCount: d.EnrolledClasses?.Count ?? 0,
            PortalLinked: d.LinkedUser is not null,
            CreatedAt: d.CreatedAt ?? "Sep 02, 2025");

    private static List<StudentDirectoryItemDto> ApplyClientSideDirectoryFilters(
        List<StudentDirectoryItemDto> source,
        string? query,
        string triage,
        string? status,
        string? courseId,
        string? studentType,
        string? yearLevel,
        string? clearance,
        string? currentEnrollment,
        string? scholarshipType,
        string? isIndigenous)
    {
        return source
            .Where(s => triage switch
            {
                "trashed" => s.IsTrashed,
                "needs_doc_review" => !s.IsTrashed && s.DocsPendingReviewCount > 0,
                "missing_docs" => !s.IsTrashed && s.DocsRequiredTotal > 0 && s.DocsCompliantCount < s.DocsRequiredTotal,
                "active_holds" => !s.IsTrashed && s.ActiveHoldsCount > 0,
                "no_portal" => !s.IsTrashed && !s.HasPortalAccount,
                "incomplete_profile" => !s.IsTrashed && s.ProfileCompletionPercent < 80,
                _ => !s.IsTrashed,
            })
            .Where(s => string.IsNullOrWhiteSpace(status) || status == "all" || string.Equals(s.StatusKey, status, StringComparison.OrdinalIgnoreCase))
            .Where(s => string.IsNullOrWhiteSpace(courseId) || courseId == "all" || s.CourseId == courseId)
            .Where(s => string.IsNullOrWhiteSpace(studentType) || studentType == "all" || string.Equals(s.StudentType, studentType, StringComparison.OrdinalIgnoreCase))
            .Where(s => string.IsNullOrWhiteSpace(yearLevel) || yearLevel == "all" || s.AcademicYear.ToString(CultureInfo.InvariantCulture) == yearLevel)
            .Where(s => clearance switch
            {
                "cleared" => s.IsCleared && s.ActiveHoldsCount == 0,
                "not_cleared" => !s.IsCleared || s.ActiveHoldsCount > 0,
                _ => true,
            })
            .Where(s => currentEnrollment switch
            {
                "enrolled" => s.IsCurrentTermEnrolled,
                "not_enrolled" => !s.IsCurrentTermEnrolled,
                _ => true,
            })
            .Where(s => string.IsNullOrWhiteSpace(scholarshipType) || scholarshipType == "all" || string.Equals(s.ScholarshipType, scholarshipType, StringComparison.OrdinalIgnoreCase))
            .Where(s => isIndigenous switch
            {
                "yes" => s.IsIndigenousPerson,
                "no" => !s.IsIndigenousPerson,
                _ => true,
            })
            .Where(s => string.IsNullOrWhiteSpace(query)
                || (s.FullName ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (s.StudentId ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (s.Lrn ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (s.Program ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (s.ProgramTitle ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (s.Email ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase)
                || (s.Phone ?? string.Empty).Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private StudentDirectoryItemDto ToDirectoryItem(StudentDetailDto d)
    {
        var dossier = d.Dossier ?? BuildDefaultDossier(d.Id, d.StudentType, false);
        var completion = d.ProfileCompletion ?? ComputeProfileCompletion(d);
        var isTrashed = _previewArchivedIds.Contains(d.Id) || d.IsTrashed;

        return new StudentDirectoryItemDto(
            Id: d.Id,
            StudentId: d.StudentId,
            Lrn: d.Lrn,
            FullName: d.FullName,
            Email: d.Email,
            Phone: d.Phone,
            StudentType: d.StudentType,
            StudentTypeLabel: d.StudentTypeLabel,
            AcademicYear: d.AcademicYear,
            YearLevel: d.YearLevel,
            CourseId: d.CourseId,
            Program: d.Program,
            ProgramTitle: d.ProgramTitle,
            StatusKey: d.StatusKey,
            Status: d.Status,
            OverallTuition: d.OverallTuition,
            Balance: d.Balance,
            IsCleared: d.IsCleared,
            ActiveHoldsCount: d.ActiveHolds?.Count ?? 0,
            ActiveHolds: d.ActiveHolds?.Select(h => new StudentHoldItemDto(h.Id, h.Title, h.Office, h.Severity)).ToList(),
            DocsCompliantCount: dossier.Summary.CompliantCount,
            DocsRequiredTotal: dossier.Summary.RequiredTotal,
            DocsPendingReviewCount: dossier.Summary.PendingReviewCount,
            DocsRejectedCount: dossier.Summary.RejectedCount,
            HasPortalAccount: d.LinkedUser is not null,
            ProfileCompletionPercent: completion.Percentage,
            IsCurrentTermEnrolled: d.CurrentEnrollmentId is not null || (d.EnrolledClasses?.Count ?? 0) > 0,
            ScholarshipType: d.ScholarshipType,
            IsIndigenousPerson: d.IsIndigenousPerson,
            EmploymentStatus: d.EmploymentStatus ?? string.Empty,
            CreatedAt: d.CreatedAt ?? "Aug 14, 2025",
            DeletedAt: d.DeletedAt,
            IsTrashed: isTrashed);
    }

    private static StudentDirectoryItemDto FromLegacyItem(StudentItemDto s, bool isTrashed)
    {
        var yearLevelStr = s.YearLevel ?? string.Empty;
        var yearNum = s.AcademicYear > 0 ? s.AcademicYear : 1;
        if (s.AcademicYear <= 0)
        {
            if (yearLevelStr.Contains("12", StringComparison.OrdinalIgnoreCase)) yearNum = 12;
            else if (yearLevelStr.Contains("11", StringComparison.OrdinalIgnoreCase)) yearNum = 11;
            else if (yearLevelStr.Contains('5')) yearNum = 5;
            else if (yearLevelStr.Contains('4')) yearNum = 4;
            else if (yearLevelStr.Contains('3')) yearNum = 3;
            else if (yearLevelStr.Contains('2')) yearNum = 2;
        }

        var rawType = !string.IsNullOrWhiteSpace(s.StudentType)
            ? s.StudentType.ToLowerInvariant()
            : (yearNum >= 11 ? "shs" : "college");
        var statusStr = string.IsNullOrWhiteSpace(s.Status) ? "Active" : s.Status;
        var statusKey = statusStr.ToLowerInvariant().Replace(' ', '_');

        return new StudentDirectoryItemDto(
            Id: s.Id ?? string.Empty,
            StudentId: string.IsNullOrWhiteSpace(s.StudentId) ? "—" : s.StudentId,
            Lrn: s.Lrn ?? string.Empty,
            FullName: string.IsNullOrWhiteSpace(s.FullName) ? (s.StudentId ?? "Student") : s.FullName,
            Email: s.Email ?? string.Empty,
            Phone: s.Phone ?? string.Empty,
            StudentType: rawType,
            StudentTypeLabel: FormatTypeLabel(rawType),
            AcademicYear: yearNum,
            YearLevel: string.IsNullOrWhiteSpace(yearLevelStr) ? FormatYearLabel(yearNum) : yearLevelStr,
            CourseId: s.CourseId ?? string.Empty,
            Program: s.Program ?? string.Empty,
            ProgramTitle: s.ProgramTitle ?? s.Program ?? string.Empty,
            StatusKey: statusKey,
            Status: statusStr,
            OverallTuition: s.OverallTuition,
            Balance: s.Balance,
            IsCleared: s.IsCleared,
            ActiveHoldsCount: s.ActiveHoldsCount,
            ActiveHolds: s.ActiveHolds,
            DocsCompliantCount: 0,
            DocsRequiredTotal: 0,
            DocsPendingReviewCount: 0,
            DocsRejectedCount: 0,
            HasPortalAccount: !string.IsNullOrWhiteSpace(s.Email),
            ProfileCompletionPercent: string.IsNullOrWhiteSpace(s.Phone) ? 65 : 90,
            IsCurrentTermEnrolled: string.Equals(statusStr, "Enrolled", StringComparison.OrdinalIgnoreCase),
            ScholarshipType: string.Empty,
            IsIndigenousPerson: false,
            EmploymentStatus: string.Empty,
            CreatedAt: string.Empty,
            DeletedAt: isTrashed ? "Archived" : null,
            IsTrashed: isTrashed);
    }

    private static StudentTriageCountsDto ComputeTriageCounts(List<StudentDirectoryItemDto> items)
    {
        var active = items.Where(x => !x.IsTrashed).ToList();
        return new StudentTriageCountsDto(
            All: active.Count,
            NeedsDocReview: active.Count(x => x.DocsPendingReviewCount > 0),
            MissingDocs: active.Count(x => x.DocsRequiredTotal > 0 && x.DocsCompliantCount < x.DocsRequiredTotal),
            ActiveHolds: active.Count(x => x.ActiveHoldsCount > 0),
            NoPortal: active.Count(x => !x.HasPortalAccount),
            IncompleteProfile: active.Count(x => x.ProfileCompletionPercent < 80),
            Trashed: items.Count(x => x.IsTrashed));
    }

    private static StudentProfileCompletionDto ComputeProfileCompletion(StudentDetailDto d)
    {
        var checks = new (string Label, bool Filled)[]
        {
            ("Email", !string.IsNullOrWhiteSpace(d.Email)),
            ("Phone", !string.IsNullOrWhiteSpace(d.Phone)),
            ("Birth Date", !string.IsNullOrWhiteSpace(d.BirthDate)),
            ("Address", !string.IsNullOrWhiteSpace(d.CurrentAddress ?? d.Address)),
            ("Emergency Contact", !string.IsNullOrWhiteSpace(d.EmergencyContactName) && !string.IsNullOrWhiteSpace(d.EmergencyContactPhone)),
            ("Parent / Guardian", !string.IsNullOrWhiteSpace(d.FatherName) || !string.IsNullOrWhiteSpace(d.MotherName) || !string.IsNullOrWhiteSpace(d.GuardianName)),
            ("Prior School", !string.IsNullOrWhiteSpace(d.SeniorHighSchool) || !string.IsNullOrWhiteSpace(d.JuniorHighSchool) || !string.IsNullOrWhiteSpace(d.CollegeSchool)),
            ("LRN / External ID", !string.IsNullOrWhiteSpace(d.Lrn)),
        };

        var completed = checks.Count(c => c.Filled);
        var missing = checks.Where(c => !c.Filled).Select(c => c.Label).ToList();
        var pct = (int)Math.Round(completed * 100.0 / checks.Length);
        return new StudentProfileCompletionDto(pct, completed, checks.Length, missing);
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

    private static List<StudentAuditEntryDto> AppendAudit(List<StudentAuditEntryDto>? existing, string action, string description)
    {
        var list = new List<StudentAuditEntryDto>(existing ?? []);
        list.Insert(0, new StudentAuditEntryDto(
            (list.Count + 1).ToString(CultureInfo.InvariantCulture),
            action,
            description,
            "Administrator",
            DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture)));
        return list;
    }

    private static List<StudentGradeReleasePeriodDto> RecalculatePreviewGradeReleasePeriods(StudentDetailDto d)
    {
        var existing = d.GradeReleasePeriods ?? [];
        var allSubjects = (d.Checklist ?? []).SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).Where(s => s.IsEnrolled).ToList();
        var currentSy = d.CurrentSchoolYear ?? "2025 - 2026";
        var currentSem = d.CurrentSemester;

        var currentSubjects = allSubjects.Where(s => (s.SchoolYear ?? currentSy) == currentSy && (s.Semester ?? currentSem) == currentSem).ToList();
        var graded = currentSubjects.Count(s => !string.IsNullOrWhiteSpace(s.Grade));
        var missingItems = currentSubjects.Where(s => string.IsNullOrWhiteSpace(s.Grade)).Select(s => s.Code).ToList();
        var pendingChanges = currentSubjects
            .Where(s => s.Visibility?.State is "draft" or "modified")
            .Select(s => new StudentGradePendingChangeDto(
                s.EnrollmentId ?? s.Id,
                $"{s.Code} · {s.Title}",
                s.Visibility?.StudentGrade,
                s.Grade,
                s.Visibility?.State == "modified" ? "changed" : "added"))
            .ToList();

        var existingCurrent = existing.FirstOrDefault(p => p.SchoolYear == currentSy && p.Semester == currentSem);
        var updatedCurrent = new StudentGradeReleasePeriodDto(
            SchoolYear: currentSy,
            Semester: currentSem,
            IsCurrent: true,
            ClearanceRequired: true,
            BlockedByHold: (d.ActiveHolds ?? []).Any(h => h.BlocksGradeRelease),
            Clearance: existingCurrent?.Clearance ?? new StudentGradeClearanceRecordDto(d.IsCleared, d.IsCleared ? "Cleared for term" : "Pending clearance", "Registrar", "Nov 2025"),
            Total: currentSubjects.Count,
            Graded: graded,
            Missing: missingItems.Count,
            MissingItems: missingItems,
            PublishedAt: existingCurrent?.PublishedAt,
            Revision: existingCurrent?.Revision,
            NeedsCorrectionReason: existingCurrent?.PublishedAt is not null,
            HasChanges: pendingChanges.Count > 0,
            PendingChanges: pendingChanges,
            IsPartialRelease: existingCurrent?.IsPartialRelease ?? false,
            PublishedGradedCount: existingCurrent?.PublishedGradedCount ?? 0,
            NotificationSummary: existingCurrent?.NotificationSummary,
            Events: existingCurrent?.Events ?? []);

        var others = existing.Where(p => !(p.SchoolYear == currentSy && p.Semester == currentSem)).ToList();
        return [updatedCurrent, .. others];
    }

    private static StudentOptionsDto EnrichOptionsDefaults(StudentOptionsDto raw)
    {
        var fallback = BuildPreviewOptions();
        return raw with
        {
            Departments = raw.Departments is { Count: > 0 } ? raw.Departments : fallback.Departments,
            YearLevels = raw.YearLevels is { Count: > 0 } ? raw.YearLevels : fallback.YearLevels,
            ShsStrands = raw.ShsStrands is { Count: > 0 } ? raw.ShsStrands : fallback.ShsStrands,
            ScholarshipTypes = raw.ScholarshipTypes is { Count: > 0 } ? raw.ScholarshipTypes : fallback.ScholarshipTypes,
            EmploymentStatuses = raw.EmploymentStatuses is { Count: > 0 } ? raw.EmploymentStatuses : fallback.EmploymentStatuses,
            Regions = raw.Regions is { Count: > 0 } ? raw.Regions : fallback.Regions,
            Religions = raw.Religions is { Count: > 0 } ? raw.Religions : fallback.Religions,
            IncomeBrackets = raw.IncomeBrackets is { Count: > 0 } ? raw.IncomeBrackets : fallback.IncomeBrackets,
            SchoolYears = raw.SchoolYears is { Count: > 0 } ? raw.SchoolYears : fallback.SchoolYears,
            SchoolNames = raw.SchoolNames is { Count: > 0 } ? raw.SchoolNames : fallback.SchoolNames,
            SchoolLevelLabel = string.IsNullOrWhiteSpace(raw.SchoolLevelLabel) ? fallback.SchoolLevelLabel : raw.SchoolLevelLabel,
            IdentifierLabel = string.IsNullOrWhiteSpace(raw.IdentifierLabel) ? fallback.IdentifierLabel : raw.IdentifierLabel,
            IdentifierMode = string.IsNullOrWhiteSpace(raw.IdentifierMode) ? fallback.IdentifierMode : raw.IdentifierMode,
        };
    }

    private static StudentOptionsDto BuildPreviewOptions() =>
        new(
            SuggestedStudentId: $"{DateTime.Now:yyyy}-{Random.Shared.Next(1000, 9999)}",
            Courses:
            [
                new("1", "BSCS", "BS Computer Science", "Computing & IT", "program"),
                new("2", "BSIT", "BS Information Technology", "Computing & IT", "program"),
                new("3", "BSA", "BS Accountancy", "Business & Accountancy", "program"),
                new("4", "BSBA", "BS Business Administration", "Business & Accountancy", "program"),
                new("5", "BSEE", "BS Electrical Engineering", "Engineering", "program"),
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
                new("shs", "Senior High School"),
                new("tesda", "TESDA Qualification"),
            ],
            HoldOffices:
            [
                new("registrar", "Registrar"),
                new("accounting", "Accounting / Finance"),
                new("library", "Library"),
                new("student_affairs", "Student Affairs"),
            ],
            Departments:
            [
                new("1", "Computing & IT"),
                new("2", "Business & Accountancy"),
                new("3", "Engineering"),
                new("4", "Senior High School"),
            ],
            YearLevels:
            [
                new("1", "1st Year"),
                new("2", "2nd Year"),
                new("3", "3rd Year"),
                new("4", "4th Year"),
                new("5", "5th Year"),
                new("11", "Grade 11"),
                new("12", "Grade 12"),
            ],
            ShsStrands:
            [
                new("101", "STEM — Science, Technology, Engineering & Math"),
                new("102", "ABM — Accountancy, Business & Management"),
                new("103", "HUMSS — Humanities & Social Sciences"),
                new("104", "TVL-ICT — Information & Communications Technology"),
            ],
            ScholarshipTypes:
            [
                new("Dean's Lister", "Dean's Lister"),
                new("Academic Scholar", "Academic Scholar"),
                new("CHED UniFAST / TES", "CHED UniFAST / TES"),
                new("Athletic / Cultural", "Athletic / Cultural"),
                new("Working Student Grant", "Working Student Grant"),
            ],
            EmploymentStatuses:
            [
                new("employed", "Employed Full-Time"),
                new("self_employed", "Self-Employed / Freelance"),
                new("further_studies", "Pursuing Further Studies"),
                new("seeking", "Seeking Employment"),
            ],
            Regions:
            [
                new("CAR", "Cordillera Administrative Region (CAR)"),
                new("NCR", "National Capital Region (NCR)"),
                new("Region I", "Region I — Ilocos Region"),
                new("Region II", "Region II — Cagayan Valley"),
                new("Region III", "Region III — Central Luzon"),
                new("Region IV-A", "Region IV-A — CALABARZON"),
            ],
            Religions:
            [
                new("Roman Catholic", "Roman Catholic"),
                new("Christian", "Christian / Protestant"),
                new("Iglesia ni Cristo", "Iglesia ni Cristo"),
                new("Islam", "Islam"),
                new("Other", "Other / Prefer not to say"),
            ],
            IncomeBrackets:
            [
                new("below_10k", "Below ₱10,957 / month"),
                new("10k_21k", "₱10,957 – ₱21,914 / month"),
                new("21k_43k", "₱21,915 – ₱43,828 / month"),
                new("43k_76k", "₱43,829 – ₱76,669 / month"),
                new("above_76k", "Above ₱76,669 / month"),
            ],
            SchoolYears:
            [
                new("2025 - 2026", "2025 - 2026"),
                new("2024 - 2025", "2024 - 2025"),
                new("2023 - 2024", "2023 - 2024"),
            ],
            SchoolNames:
            [
                "Baguio City National High School",
                "Saint Louis Laboratory High School",
                "University of Baguio Science High",
                "Benguet National High School",
                "University of the Cordilleras",
            ],
            SchoolLevelLabel: "Higher Education",
            IdentifierLabel: "Student ID",
            IdentifierMode: "hybrid");

    private static StudentDocumentDossierDto BuildDefaultDossier(
        string studentId,
        string studentType,
        bool allMissing,
        string form138Status = "verified",
        string psaStatus = "pending_review",
        string goodMoralStatus = "verified",
        string pictureStatus = "verified",
        string torStatus = "missing")
    {
        if (allMissing)
        {
            form138Status = psaStatus = goodMoralStatus = pictureStatus = torStatus = "missing";
        }

        StudentDocumentSlotDto MakeSlot(string key, string label, string shortLabel, string desc, bool required, string status, string? sampleFile)
        {
            var hasFile = status is "verified" or "pending_review" or "rejected";
            var isCompliant = status is "verified" or "physical_on_file" or "waived";
            return new StudentDocumentSlotDto(
                Key: key,
                Label: label,
                ShortLabel: shortLabel,
                Description: desc,
                Accepted: key == "picture_1x1" ? "JPG, PNG (max 5 MB)" : "PDF, JPG, PNG (max 10 MB)",
                Required: required,
                Status: status,
                IsCompliant: isCompliant,
                HasFile: hasFile,
                FileName: hasFile ? sampleFile : null,
                MimeType: hasFile ? (sampleFile!.EndsWith(".jpg") ? "image/jpeg" : "application/pdf") : null,
                FileSize: hasFile ? 428_500 : null,
                UploadedAtLabel: hasFile ? "Oct 14, 2025" : null,
                VerifiedAtLabel: status == "verified" ? "Oct 16, 2025" : null,
                VerifierName: status is "verified" or "physical_on_file" ? "R. Lim (Registrar)" : null,
                RejectionReason: status == "rejected" ? "Blurry or unreadable scan — please upload a clearer copy." : null,
                WaiverReason: status == "waived" ? "Exempted per registrar memo" : null,
                PreviewUrl: hasFile ? $"/api/v1/admin/students/{studentId}/documents/fixed/{key}" : null,
                DownloadUrl: hasFile ? $"/api/v1/admin/students/{studentId}/documents/fixed/{key}" : null,
                History: hasFile
                    ? [new StudentDocumentHistoryEntryDto("uploaded", status, null, "Student Portal", "Oct 14, 2025", sampleFile)]
                    : []);
        }

        var slots = new List<StudentDocumentSlotDto>
        {
            MakeSlot("form_138", "Form 138 / Report Card", "Form 138", "Official high school report card or SF9.", true, form138Status, $"Form138_{studentId}.pdf"),
            MakeSlot("psa_birth_cert", "PSA Birth Certificate", "PSA Birth", "Authenticated PSA/NSO birth certificate.", true, psaStatus, $"PSA_BirthCert_{studentId}.pdf"),
            MakeSlot("good_moral", "Certificate of Good Moral", "Good Moral", "Issued by previous school's guidance office.", true, goodMoralStatus, $"GoodMoral_{studentId}.pdf"),
            MakeSlot("picture_1x1", "2x2 / 1x1 ID Photo", "ID Photo", "Recent studio photo on white background.", true, pictureStatus, $"ID_Photo_{studentId}.jpg"),
            MakeSlot("transfer_credentials", "Honorable Dismissal / TOR", "TOR / HD", "Required for transferees & returning students.", false, torStatus, $"TOR_{studentId}.pdf"),
        };

        var official = new List<StudentOfficialDocumentDto>
        {
            new("tor", "Transcript of Records (TOR)", "Official academic checklist & completed grade transcript.", $"/api/v1/admin/students/{studentId}/tor"),
            new("soa", "Statement of Account (SOA)", "Itemized tuition assessment, payments & remaining balance.", $"/api/v1/admin/students/{studentId}/soa"),
            new("export_zip", "Student Documents Archive (ZIP)", "Download all uploaded student documents as a ZIP archive.", $"/api/v1/admin/students/{studentId}/documents/export-zip"),
        };

        var dynamicDocs = !allMissing && studentId == "1"
            ? new List<StudentDynamicDocumentDto>
            {
                new("DYN-1", "Scholarship Award Letter", "DeansLister_Grant_2025.pdf", "application/pdf", 214_800, "Aug 20, 2025",
                    $"/api/v1/admin/students/{studentId}/documents/dynamic/DYN-1",
                    $"/api/v1/admin/students/{studentId}/documents/dynamic/DYN-1"),
            }
            : [];

        return RebuildDossierSummary(new StudentDocumentDossierDto(
            Slots: slots,
            DynamicDocuments: dynamicDocs,
            OfficialDocuments: official,
            Summary: new StudentDocumentSummaryDto(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false)));
    }

    private static StudentDocumentDossierDto RebuildDossierSummary(StudentDocumentDossierDto dossier)
    {
        var reqSlots = dossier.Slots.Where(s => s.Required).ToList();
        var reqTotal = reqSlots.Count;
        var compliant = reqSlots.Count(s => s.IsCompliant);
        var verified = dossier.Slots.Count(s => s.Status == "verified");
        var physical = dossier.Slots.Count(s => s.Status == "physical_on_file");
        var waived = dossier.Slots.Count(s => s.Status == "waived");
        var pending = dossier.Slots.Count(s => s.Status == "pending_review");
        var rejected = dossier.Slots.Count(s => s.Status == "rejected");
        var missing = reqSlots.Count(s => !s.IsCompliant);
        var pct = reqTotal > 0 ? (int)Math.Round(compliant * 100.0 / reqTotal) : 100;

        return dossier with
        {
            Summary = new StudentDocumentSummaryDto(
                RequiredTotal: reqTotal,
                CompliantCount: compliant,
                VerifiedCount: verified,
                PhysicalCount: physical,
                WaivedCount: waived,
                PendingReviewCount: pending,
                RejectedCount: rejected,
                MissingCount: missing,
                DynamicCount: dossier.DynamicDocuments.Count,
                CompliancePercent: pct,
                IsComplete: missing == 0),
        };
    }

    private static List<StudentChecklistYearGroupDto> BuildCourseChecklist(string programCode, int passedCount)
    {
        var templates = programCode.ToUpperInvariant() switch
        {
            "BSIT" => new (int Y, int S, string Id, string Code, string Title, double U)[]
            {
                (1, 1, "IT101", "IT 101", "Introduction to Information Technology", 3),
                (1, 1, "IT102", "IT 102", "Computer Programming 1", 3),
                (1, 1, "GE101", "GE 101", "Understanding the Self", 3),
                (1, 2, "IT103", "IT 103", "Computer Programming 2", 3),
                (1, 2, "IT104", "IT 104", "Human Computer Interaction", 3),
                (2, 1, "IT201", "IT 201", "Networking Fundamentals", 3),
                (2, 1, "IT202", "IT 202", "Database Management Systems", 3),
            },
            "BSA" => new (int Y, int S, string Id, string Code, string Title, double U)[]
            {
                (1, 1, "ACC101", "ACC 101", "Financial Accounting & Reporting", 6),
                (1, 1, "GE101", "GE 101", "Understanding the Self", 3),
                (1, 2, "ACC102", "ACC 102", "Conceptual Framework & Standards", 3),
                (2, 1, "ACC201", "ACC 201", "Intermediate Accounting 1", 3),
                (2, 1, "TAX201", "TAX 201", "Income Taxation", 3),
            },
            _ => new (int Y, int S, string Id, string Code, string Title, double U)[]
            {
                (1, 1, "CS101", "CS 101", "Introduction to Computing", 3),
                (1, 1, "CS102", "CS 102", "Computer Programming 1", 3),
                (1, 1, "GE101", "GE 101", "Understanding the Self", 3),
                (1, 2, "CS103", "CS 103", "Computer Programming 2", 3),
                (1, 2, "MATH102", "MATH 102", "Discrete Structures 1", 3),
                (2, 1, "CS201", "CS 201", "Data Structures & Algorithms", 3),
                (2, 1, "CS202", "CS 202", "Object-Oriented Programming", 3),
                (3, 1, "CS301", "CS 301", "Software Engineering", 3),
                (3, 1, "CS304", "CS 304", "Database Systems", 3),
                (3, 1, "GE108", "GE 108", "Ethics", 3),
            },
        };

        var idx = 0;
        var sampleGrades = new[] { "1.25", "1.50", "1.75", "1.50", "1.25", "1.75", "2.00" };

        return templates
            .GroupBy(t => t.Y)
            .OrderBy(g => g.Key)
            .Select(yg => new StudentChecklistYearGroupDto(
                Year: yg.Key,
                Semesters: yg.GroupBy(x => x.S).OrderBy(s => s.Key).Select(sg => new StudentChecklistSemesterGroupDto(
                    Semester: sg.Key,
                    Subjects: sg.Select(item =>
                    {
                        var curIdx = idx++;
                        if (curIdx < passedCount)
                        {
                            var g = sampleGrades[curIdx % sampleGrades.Length];
                            var sy = item.Y == 1 ? "2023 - 2024" : "2024 - 2025";
                            return new StudentChecklistSubjectDto(
                                Id: item.Id,
                                EnrollmentId: $"SE-{item.Id}",
                                IsEnrolled: true,
                                Code: item.Code,
                                Title: item.Title,
                                Units: item.U,
                                Classification: "internal",
                                Status: "Completed",
                                Grade: g,
                                Remarks: "Passed",
                                Visibility: new StudentSubjectVisibilityDto("visible", true, g, "Passed", "Published and visible to student."),
                                History: [new StudentChecklistHistoryDto($"SE-{item.Id}", g, "Passed", "internal", null, null, null, null, sy, item.S, item.Y)],
                                SchoolYear: sy,
                                Semester: item.S,
                                AcademicYear: item.Y);
                        }

                        if (curIdx < passedCount + 3)
                        {
                            var isDraftGraded = curIdx == passedCount;
                            return new StudentChecklistSubjectDto(
                                Id: item.Id,
                                EnrollmentId: $"SE-CUR-{item.Id}",
                                IsEnrolled: true,
                                Code: item.Code,
                                Title: item.Title,
                                Units: item.U,
                                Classification: "internal",
                                Status: isDraftGraded ? "Completed" : "In Progress",
                                Grade: isDraftGraded ? "1.50" : null,
                                Remarks: isDraftGraded ? "Draft final grade" : "Currently enrolled",
                                Visibility: isDraftGraded
                                    ? new StudentSubjectVisibilityDto("draft", false, null, null, "Saved as draft. Publish semester grades to make visible.")
                                    : new StudentSubjectVisibilityDto("no_grade", false, null, null, "Awaiting final grade entry."),
                                History: [new StudentChecklistHistoryDto($"SE-CUR-{item.Id}", isDraftGraded ? "1.50" : null, isDraftGraded ? "Draft final grade" : "Currently enrolled", "internal", null, null, null, null, "2025 - 2026", 1, item.Y)],
                                SchoolYear: "2025 - 2026",
                                Semester: 1,
                                AcademicYear: item.Y);
                        }

                        return new StudentChecklistSubjectDto(
                            Id: item.Id,
                            EnrollmentId: null,
                            IsEnrolled: false,
                            Code: item.Code,
                            Title: item.Title,
                            Units: item.U,
                            Classification: null,
                            Status: "Not Completed",
                            Grade: null,
                            Remarks: null,
                            Visibility: null,
                            History: [],
                            AcademicYear: item.Y);
                    }).ToList())).ToList())).ToList();
    }

    // ========================================================================
    // HTTP Helpers
    // ========================================================================

    private static bool IsOfflineReadFailure<T>(ApiResult<T> result) =>
        result.ErrorCode == "OFFLINE" || OfflineStudentSyncService.IsTemporaryUnavailable(result.StatusCode);

    private void MarkStudentReadsOffline()
    {
        _session.StatusMessage = "KoAkademy is offline. Previously loaded student profiles may be available on this PC.";
        _session.ConnectionState = ConnectionState.Offline;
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
                return ApiResult<T>.Failure(await ReadMessageAsync(response, ct), status: response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var data = await JsonSerializer.DeserializeAsync(stream, typeInfo, ct);
            return data is not null ? ApiResult<T>.Success(data, response.StatusCode) : ApiResult<T>.Failure("Empty response.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ApiResult<T>.Failure("Cancelled.");
        }
        catch (OperationCanceledException)
        {
            return ApiResult<T>.Failure("KoAkademy did not respond in time.", "OFFLINE");
        }
        catch (HttpRequestException ex) when (OfflineStudentSyncService.IsConnectionFailure(ex))
        {
            return ApiResult<T>.Failure("KoAkademy is unreachable.", "OFFLINE");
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
            if (response.IsSuccessStatusCode)
            {
                InvalidateCaches();
            }
            return response.IsSuccessStatusCode
                ? ApiResult<string>.Success(message, response.StatusCode)
                : ApiResult<string>.Failure(message, status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure(ApiErrorParser.DescribeTransportException(ex, "save changes"));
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
            if (response.IsSuccessStatusCode)
            {
                InvalidateCaches();
            }
            return response.IsSuccessStatusCode
                ? ApiResult<string>.Success(message, response.StatusCode)
                : ApiResult<string>.Failure(message, status: response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure(ApiErrorParser.DescribeTransportException(ex, "complete this action"));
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
            request.Headers.Add("X-KoAkademy-School", _session.Context.CurrentSchoolId.Value.ToString(CultureInfo.InvariantCulture));
        }

        return request;
    }

    private static async Task<string> ReadMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string? body = null;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch
        {
        }

        if (response.IsSuccessStatusCode)
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize(body, StudentManagementJsonContext.Default.SimpleMessageResponse);
                    if (!string.IsNullOrWhiteSpace(parsed?.Message))
                    {
                        return parsed.Message;
                    }
                }
                catch
                {
                }
            }

            return "Saved successfully.";
        }

        return ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, $"Request failed (HTTP {(int)response.StatusCode}).");
    }

    private static string BuildQuery(params (string Key, string? Value)[] parameters)
    {
        var parts = parameters
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!.Trim())}")
            .ToList();

        return parts.Count == 0 ? string.Empty : "?" + string.Join("&", parts);
    }

    private static char DetectDelimiter(string text)
    {
        var firstLineEnd = text.IndexOf('\n');
        var headerLine = firstLineEnd > 0 ? text[..firstLineEnd] : text;
        return headerLine.Contains('\t') ? '\t' : ',';
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string FormatDateLabel(string? isoDate)
    {
        if (string.IsNullOrWhiteSpace(isoDate))
        {
            return string.Empty;
        }

        return DateTime.TryParse(isoDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
            ? dt.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture)
            : isoDate;
    }

    // ========================================================================
    // Rich Initial Preview Dataset (Covers All 7 Triage Queues, Checklists,
    // Grade Releases, Documents Matrix, Alumni Tracer & Duplicate Clusters)
    // ========================================================================

    private static List<StudentDetailDto> BuildInitialPreviewData()
    {
        var s1Dossier = BuildDefaultDossier("1", "college", false, "verified", "pending_review", "verified", "verified", "missing");
        var s1Checklist = BuildCourseChecklist("BSCS", passedCount: 7);
        var s1 = new StudentDetailDto(
            Id: "1", StudentId: "2024-0192", Lrn: "109283746512", FirstName: "Alicia", MiddleName: "Gomez", LastName: "Mercado", Suffix: "",
            FullName: "Alicia Gomez Mercado", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "1", Program: "BSCS", ProgramTitle: "BS Computer Science", AcademicYear: 3, YearLevel: "3rd Year",
            StatusKey: "enrolled", Status: "Enrolled", ScholarshipType: "Dean's Lister", ScholarshipDetails: "25% tuition discount",
            Remarks: "Regular academic load · Honor roll candidate", Email: "alicia.mercado@school.edu", Phone: "0917-555-0142",
            BirthDate: "2004-06-14", BirthDateLabel: "Jun 14, 2004", Gender: "Female", CivilStatus: "Single", Nationality: "Filipino", Religion: "Roman Catholic",
            Address: "42 Mabini St, Baguio City", EmergencyContactName: "Elena Mercado", EmergencyContactPhone: "0917-555-0901", EmergencyContactRelationship: "Mother",
            FatherName: "Ramon Mercado", FatherContact: "0917-555-0900", MotherName: "Elena Mercado", MotherContact: "0917-555-0901",
            GuardianName: "Elena Mercado", GuardianRelationship: "Mother", GuardianContact: "0917-555-0901",
            SeniorHighSchool: "Baguio City National High School", CollegeSchool: "",
            LinkedUser: new("41", "Alicia Mercado", "alicia.mercado@school.edu", "Student", false, true, true),
            IsCleared: true, OverallTuition: 34500, TotalPaid: 22050, Balance: 12450, CollectionPercent: 64,
            ActiveHolds: [],
            EnrolledClasses:
            [
                new("201", "CS 301", "Software Engineering", "BSCS-3A", "Prof. Rafael Navarro", "Mon/Wed 9:00 AM–10:30 AM", 3,
                [
                    new("Monday", "09:00", "10:30", "Lab 204"),
                    new("Wednesday", "09:00", "10:30", "Lab 204"),
                ]),
                new("205", "CS 304", "Database Systems", "BSCS-3A", "Dr. Marco Aquino", "Tue/Thu 10:30 AM–12:00 PM", 3,
                [
                    new("Tuesday", "10:30", "12:00", "Lab 102"),
                    new("Thursday", "10:30", "12:00", "Lab 102"),
                ]),
                new("209", "GE 108", "Ethics", "BSCS-3A", "Prof. Liza Soriano", "Fri 1:00 PM–4:00 PM", 3,
                [
                    new("Friday", "13:00", "16:00", "Room 305"),
                ]),
            ],
            RecentPayments:
            [
                new("503", "OR-2025-4412", 22050, "Bank Transfer", "Nov 18, 2025"),
            ],
            Documents: s1Dossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
            Birthplace: "Baguio City", Citizenship: "Filipino", CurrentAddress: "42 Mabini St, Baguio City", PermanentAddress: "42 Mabini St, Baguio City",
            Facebook: "fb.com/alicia.mercado", EmergencyContactAddress: "42 Mabini St, Baguio City",
            FatherOccupation: "Civil Engineer", FatherEmail: "ramon.mercado@mail.com",
            MotherOccupation: "Public School Teacher", MotherEmail: "elena.mercado@mail.com",
            GuardianEmail: "elena.mercado@mail.com", FamilyAddress: "42 Mabini St, Baguio City",
            ElementarySchool: "Baguio Central School", ElementaryGraduateYear: "2016",
            JuniorHighSchool: "Baguio City National High School", JuniorHighGraduateYear: "2020",
            SeniorHighGraduateYear: "2022", RegionOfOrigin: "CAR", ProvinceOfOrigin: "Benguet", CityOfOrigin: "Baguio City",
            FamilyIncomeBracket: "43k_76k", CurrentEnrollmentId: "1", CurrentEnrollmentStatus: "Enrolled",
            CurrentSchoolYear: "2025 - 2026", CurrentSemester: 1,
            LectureFee: 24500, LaboratoryFee: 6500, MiscellaneousFee: 3500, DiscountLabel: "25% Dean's Lister", PaymentStatus: "Partially Paid",
            Dossier: s1Dossier,
            Checklist: s1Checklist,
            NonCreditedSubjects:
            [
                new("NC-1", "NSTP-CWTS", "Civic Welfare Training Service", 3, "Baguio City National High", "2023 - 2024", 1, "1.25", "Completed"),
            ],
            GradeReleaseSettings: new StudentGradeReleaseSettingsDto(true, true, true, true),
            GradeReleasePeriods:
            [
                new("2025 - 2026", 1, true, true, false,
                    new("Cleared" == "Cleared", "Cleared for finals", "R. Lim", "Nov 20, 2025"),
                    3, 1, 2, ["CS 304", "GE 108"], null, null, false, true,
                    [new("SE-CUR-CS301", "CS 301 · Software Engineering", null, "1.50", "added")],
                    false, 0, "Not yet sent", []),
                new("2024 - 2025", 2, false, false, false,
                    new(true, "Final clearance granted", "R. Lim", "May 18, 2025"),
                    4, 4, 0, [], "May 22, 2025 4:10 PM", 1, true, false, [], false, 4, "Email sent · In-app delivered",
                    [new("1", "published", "R. Lim (Registrar)", "May 22, 2025 4:10 PM", 1, null, false)]),
            ],
            IdChanges:
            [
                new("IDLOG-1", "2024-0092", "2024-0192", "Dr. Elena Reyes", "Aug 19, 2024 10:14 AM"),
            ],
            AuditLogs:
            [
                new("3", "payment_recorded", "Posted Bank Transfer payment ₱22,050.00 (OR-2025-4412)", "Maria Cruz", "Nov 18, 2025"),
                new("2", "document_verified", "Verified Form 138 / Report Card", "Roberto Lim", "Oct 16, 2025"),
                new("1", "student_id_updated", "Updated Student ID from 2024-0092 to 2024-0192", "Dr. Elena Reyes", "Aug 19, 2024"),
            ],
            CreatedAt: "Aug 10, 2024", UpdatedAt: "Nov 18, 2025");

        var s2Dossier = BuildDefaultDossier("2", "college", false, "verified", "verified", "verified", "verified", "waived");
        var s2Checklist = BuildCourseChecklist("BSIT", passedCount: 2);
        var s2 = new StudentDetailDto(
            Id: "2", StudentId: "2024-0411", Lrn: "109283746888", FirstName: "Miguel", MiddleName: "Reyes", LastName: "Santos", Suffix: "",
            FullName: "Miguel Reyes Santos", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "2", Program: "BSIT", ProgramTitle: "BS Information Technology", AcademicYear: 1, YearLevel: "1st Year",
            StatusKey: "enrolled", Status: "Enrolled", ScholarshipType: "", ScholarshipDetails: "",
            Remarks: "", Email: "miguel.santos@school.edu", Phone: "0917-555-0198",
            BirthDate: "2006-03-22", BirthDateLabel: "Mar 22, 2006", Gender: "Male", CivilStatus: "Single", Nationality: "Filipino", Religion: "Roman Catholic",
            Address: "18 Session Rd, Baguio City", EmergencyContactName: "Carlos Santos", EmergencyContactPhone: "0917-555-0811", EmergencyContactRelationship: "Father",
            FatherName: "Carlos Santos", FatherContact: "0917-555-0811", MotherName: "Lorna Santos", MotherContact: "0917-555-0812",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "Saint Louis Laboratory High School", CollegeSchool: "",
            LinkedUser: null, // Shows up in "No Portal Account" triage queue!
            IsCleared: true, OverallTuition: 31200, TotalPaid: 31200, Balance: 0, CollectionPercent: 100,
            ActiveHolds: [],
            EnrolledClasses:
            [
                new("202", "IT 102", "Computer Programming 1", "BSIT-1B", "Prof. Andrea Bautista", "Tue/Thu 1:00 PM–2:30 PM", 3,
                [
                    new("Tuesday", "13:00", "14:30", "Lab 102"),
                    new("Thursday", "13:00", "14:30", "Lab 102"),
                ]),
            ],
            RecentPayments:
            [
                new("501", "OR-2025-4418", 15600, "GCash", "Today"),
                new("490", "OR-2025-4102", 15600, "Cash", "Oct 12, 2025"),
            ],
            Documents: s2Dossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
            CurrentAddress: "18 Session Rd, Baguio City", CurrentEnrollmentId: "2", CurrentEnrollmentStatus: "Enrolled",
            CurrentSchoolYear: "2025 - 2026", CurrentSemester: 1,
            LectureFee: 21700, LaboratoryFee: 6000, MiscellaneousFee: 3500, DiscountLabel: "0%", PaymentStatus: "Fully Paid",
            Dossier: s2Dossier, Checklist: s2Checklist, NonCreditedSubjects: [],
            GradeReleaseSettings: new(true, true, true, true),
            GradeReleasePeriods: RecalculatePreviewGradeReleasePeriods(new StudentDetailDto(
                "2", "2024-0411", "", "Miguel", "", "Santos", "", "Miguel Santos", "college", "College Student", "2", "BSIT", "BSIT", 1, "1st Year", "enrolled", "Enrolled", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", null, true, 31200, 31200, 0, 100, [], [], [], [], Checklist: s2Checklist)),
            CreatedAt: "Aug 14, 2025", UpdatedAt: "Today");

        var s3Dossier = BuildDefaultDossier("3", "college", false, "verified", "missing", "rejected", "verified", "pending_review");
        var s3Checklist = BuildCourseChecklist("BSA", passedCount: 2);
        var s3 = new StudentDetailDto(
            Id: "3", StudentId: "2023-0884", Lrn: "109283749012", FirstName: "Clara", MiddleName: "Diaz", LastName: "Reyes", Suffix: "",
            FullName: "Clara Diaz Reyes", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "3", Program: "BSA", ProgramTitle: "BS Accountancy", AcademicYear: 2, YearLevel: "2nd Year",
            StatusKey: "enrolled", Status: "Enrolled", ScholarshipType: "", ScholarshipDetails: "",
            Remarks: "Follow up on overdue library books and returned Good Moral scan", Email: "clara.reyes@school.edu", Phone: "0918-555-0231",
            BirthDate: "2005-09-08", BirthDateLabel: "Sep 08, 2005", Gender: "Female", CivilStatus: "Single", Nationality: "Filipino", Religion: "Roman Catholic",
            Address: "92 Bonifacio St, La Trinidad", EmergencyContactName: "Marites Reyes", EmergencyContactPhone: "0918-555-0992", EmergencyContactRelationship: "Mother",
            FatherName: "Jose Reyes", FatherContact: "", MotherName: "Marites Reyes", MotherContact: "0918-555-0992",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "Benguet National High School", CollegeSchool: "",
            LinkedUser: new("43", "Clara Reyes", "clara.reyes@school.edu", "Student", false, true, true),
            IsCleared: false, OverallTuition: 36800, TotalPaid: 18400, Balance: 18400, CollectionPercent: 50,
            ActiveHolds:
            [
                new("HOLD-14", "Unsettled library balance", "Library", "blocking", "2 unreturned accounting textbooks", true, true, true, "Librarian M. Cruz", "Nov 04, 2025"),
            ],
            EnrolledClasses:
            [
                new("203", "ACC 201", "Intermediate Accounting", "BSA-2A", "Prof. Liza Soriano", "Mon/Wed 1:30 PM–3:00 PM", 3,
                [
                    new("Monday", "13:30", "15:00", "Room 305"),
                    new("Wednesday", "13:30", "15:00", "Room 305"),
                ]),
            ],
            RecentPayments:
            [
                new("498", "OR-2025-4201", 18400, "Cash", "Sep 15, 2025"),
            ],
            Documents: s3Dossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
            CurrentAddress: "92 Bonifacio St, La Trinidad", RegionOfOrigin: "CAR", ProvinceOfOrigin: "Benguet", IsIndigenousPerson: true, IndigenousGroup: "Ibaloi",
            CurrentEnrollmentId: "3", CurrentEnrollmentStatus: "Enrolled", CurrentSchoolYear: "2025 - 2026", CurrentSemester: 1,
            LectureFee: 29800, LaboratoryFee: 3500, MiscellaneousFee: 3500, DiscountLabel: "0%", PaymentStatus: "Balance Due",
            Dossier: s3Dossier, Checklist: s3Checklist, NonCreditedSubjects: [],
            GradeReleaseSettings: new(true, true, true, true),
            GradeReleasePeriods:
            [
                new("2025 - 2026", 1, true, true, true, new(false, "Pending library hold", null, null), 2, 1, 1, ["TAX 201"], null, null, false, true,
                    [new("SE-CUR-ACC201", "ACC 201 · Intermediate Accounting 1", null, "1.75", "added")], false, 0, "Blocked by hold", []),
            ],
            CreatedAt: "Jul 28, 2024", UpdatedAt: "Nov 04, 2025");

        var s4Dossier = BuildDefaultDossier("4", "college", false, "verified", "verified", "verified", "verified", "verified");
        var s4Checklist = BuildCourseChecklist("BSCS", passedCount: 10);
        var s4 = new StudentDetailDto(
            Id: "4", StudentId: "2022-0519", Lrn: "109283741102", FirstName: "Daniel", MiddleName: "Cruz", LastName: "Mendoza", Suffix: "",
            FullName: "Daniel Cruz Mendoza", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "1", Program: "BSCS", ProgramTitle: "BS Computer Science", AcademicYear: 4, YearLevel: "4th Year",
            StatusKey: "graduated", Status: "Graduated", ScholarshipType: "Academic Scholar", ScholarshipDetails: "50% grant",
            Remarks: "Cum Laude graduate · Alumni Tracer recorded", Email: "daniel.mendoza@school.edu", Phone: "0917-555-0315",
            BirthDate: "2003-11-30", BirthDateLabel: "Nov 30, 2003", Gender: "Male", CivilStatus: "Single", Nationality: "Filipino", Religion: "Christian",
            Address: "7 Marcos Highway, Baguio City", EmergencyContactName: "Arturo Mendoza", EmergencyContactPhone: "0917-555-0310", EmergencyContactRelationship: "Father",
            FatherName: "Arturo Mendoza", FatherContact: "0917-555-0310", MotherName: "Grace Mendoza", MotherContact: "",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "University of Baguio Science High", CollegeSchool: "",
            LinkedUser: new("44", "Daniel Mendoza", "daniel.mendoza@school.edu", "Student", false, true, true),
            IsCleared: true, OverallTuition: 29400, TotalPaid: 29400, Balance: 0, CollectionPercent: 100,
            ActiveHolds: [],
            EnrolledClasses: [],
            RecentPayments: [new("502", "OR-2025-4417", 8500, "Cash", "May 12, 2025")],
            Documents: s4Dossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
            CurrentAddress: "7 Marcos Highway, Baguio City", GraduationSchoolYear: "2024 - 2025", GraduationSemester: 2,
            YearGraduated: 2025, GraduationDate: "Jun 18, 2025", HonorsReceived: "Cum Laude",
            EmploymentStatus: "employed", EmploymentStatusLabel: "Employed Full-Time", EmployerName: "Cordillera Cloud Systems Inc.",
            EmploymentDate: "Aug 2025", EmployedByInstitution: false,
            LectureFee: 21400, LaboratoryFee: 4500, MiscellaneousFee: 3500, DiscountLabel: "50% Academic Scholar", PaymentStatus: "Fully Paid",
            Dossier: s4Dossier, Checklist: s4Checklist, NonCreditedSubjects: [],
            GradeReleaseSettings: new(true, true, true, true),
            GradeReleasePeriods:
            [
                new("2024 - 2025", 2, false, false, false, new(true, "Graduating clearance complete", "Registrar", "Jun 02, 2025"),
                    4, 4, 0, [], "Jun 05, 2025", 1, true, false, [], false, 4, "Delivered", []),
            ],
            CreatedAt: "Aug 05, 2022", UpdatedAt: "Aug 24, 2025");

        // Student 5: Applicant with incomplete profile & missing docs (also duplicate email with Student 6 for Duplicate Scanner!)
        var s5Dossier = BuildDefaultDossier("5", "college", false, "pending_review", "missing", "missing", "verified", "missing");
        var s5 = new StudentDetailDto(
            Id: "5", StudentId: "2025-0034", Lrn: "", FirstName: "Sofia", MiddleName: "Luna", LastName: "Villanueva", Suffix: "",
            FullName: "Sofia Luna Villanueva", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "4", Program: "BSBA", ProgramTitle: "BS Business Administration", AcademicYear: 1, YearLevel: "1st Year",
            StatusKey: "applicant", Status: "Applicant", ScholarshipType: "", ScholarshipDetails: "",
            Remarks: "Walk-in applicant awaiting PSA & Good Moral", Email: "sofia.villanueva@school.edu", Phone: "",
            BirthDate: "2006-08-19", BirthDateLabel: "Aug 19, 2006", Gender: "Female", CivilStatus: "Single", Nationality: "Filipino", Religion: "",
            Address: "", EmergencyContactName: "", EmergencyContactPhone: "", EmergencyContactRelationship: "",
            FatherName: "", FatherContact: "", MotherName: "", MotherContact: "",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "", CollegeSchool: "",
            LinkedUser: null,
            IsCleared: true, OverallTuition: 28900, TotalPaid: 0, Balance: 28900, CollectionPercent: 0,
            ActiveHolds: [],
            EnrolledClasses: [],
            RecentPayments: [],
            Documents: s5Dossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
            CurrentSchoolYear: "2025 - 2026", CurrentSemester: 1,
            LectureFee: 25400, LaboratoryFee: 0, MiscellaneousFee: 3500, PaymentStatus: "Unpaid",
            Dossier: s5Dossier, Checklist: BuildCourseChecklist("BSBA", 0), NonCreditedSubjects: [],
            GradeReleaseSettings: new(true, true, true, true), GradeReleasePeriods: [],
            CreatedAt: "Nov 10, 2025", UpdatedAt: "Nov 10, 2025");

        // Student 6: Duplicate record of Sofia Villanueva (same email + same name/DOB) for Duplicate Scanner!
        var s6Dossier = BuildDefaultDossier("6", "college", true);
        var s6 = new StudentDetailDto(
            Id: "6", StudentId: "2025-0099", Lrn: "", FirstName: "Sofia", MiddleName: "", LastName: "Villanueva", Suffix: "",
            FullName: "Sofia Villanueva", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "4", Program: "BSBA", ProgramTitle: "BS Business Administration", AcademicYear: 1, YearLevel: "1st Year",
            StatusKey: "applicant", Status: "Applicant", ScholarshipType: "", ScholarshipDetails: "",
            Remarks: "Online pre-registration duplicate submission", Email: "sofia.villanueva@school.edu", Phone: "0919-555-0412",
            BirthDate: "2006-08-19", BirthDateLabel: "Aug 19, 2006", Gender: "Female", CivilStatus: "Single", Nationality: "Filipino", Religion: "",
            Address: "La Trinidad, Benguet", EmergencyContactName: "Rosa Villanueva", EmergencyContactPhone: "0919-555-0400", EmergencyContactRelationship: "Mother",
            FatherName: "", FatherContact: "", MotherName: "Rosa Villanueva", MotherContact: "0919-555-0400",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "Benguet National High School", CollegeSchool: "",
            LinkedUser: null,
            IsCleared: true, OverallTuition: 0, TotalPaid: 0, Balance: 0, CollectionPercent: 100,
            ActiveHolds: [], EnrolledClasses: [], RecentPayments: [],
            Documents: s6Dossier.Slots.Select(s => new StudentDocumentItemDto(s.Key, s.Label, s.Status)).ToList(),
            Dossier: s6Dossier, Checklist: BuildCourseChecklist("BSBA", 0), NonCreditedSubjects: [],
            GradeReleaseSettings: new(true, true, true, true), GradeReleasePeriods: [],
            CreatedAt: "Nov 12, 2025", UpdatedAt: "Nov 12, 2025");

        // Student 7: Trashed student for Trashed queue & restore testing
        var s7Dossier = BuildDefaultDossier("7", "college", true);
        var s7 = new StudentDetailDto(
            Id: "7", StudentId: "2023-0102", Lrn: "", FirstName: "Marco", MiddleName: "P.", LastName: "Delgado", Suffix: "",
            FullName: "Marco P. Delgado", StudentType: "college", StudentTypeLabel: "College Student",
            CourseId: "5", Program: "BSEE", ProgramTitle: "BS Electrical Engineering", AcademicYear: 2, YearLevel: "2nd Year",
            StatusKey: "withdrawn", Status: "Withdrawn", ScholarshipType: "", ScholarshipDetails: "",
            Remarks: "Transferred out to another institution", Email: "marco.delgado@school.edu", Phone: "0917-555-0771",
            BirthDate: "2005-01-12", BirthDateLabel: "Jan 12, 2005", Gender: "Male", CivilStatus: "Single", Nationality: "Filipino", Religion: "",
            Address: "Baguio City", EmergencyContactName: "", EmergencyContactPhone: "", EmergencyContactRelationship: "",
            FatherName: "", FatherContact: "", MotherName: "", MotherContact: "",
            GuardianName: "", GuardianRelationship: "", GuardianContact: "",
            SeniorHighSchool: "", CollegeSchool: "",
            LinkedUser: null, IsCleared: true, OverallTuition: 0, TotalPaid: 0, Balance: 0, CollectionPercent: 100,
            ActiveHolds: [], EnrolledClasses: [], RecentPayments: [],
            Documents: [], Dossier: s7Dossier, Checklist: [], NonCreditedSubjects: [],
            GradeReleaseSettings: new(true, true, true, true), GradeReleasePeriods: [],
            CreatedAt: "Aug 01, 2023", UpdatedAt: "Sep 10, 2025", DeletedAt: "Sep 10, 2025", IsTrashed: true);

        return
        [
            s1 with { ProfileCompletion = ComputeProfileCompletion(s1) },
            s2 with { ProfileCompletion = ComputeProfileCompletion(s2) },
            s3 with { ProfileCompletion = ComputeProfileCompletion(s3) },
            s4 with { ProfileCompletion = ComputeProfileCompletion(s4) },
            s5 with { ProfileCompletion = ComputeProfileCompletion(s5) },
            s6 with { ProfileCompletion = ComputeProfileCompletion(s6) },
            s7 with { ProfileCompletion = ComputeProfileCompletion(s7) },
        ];
    }
}
