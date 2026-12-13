using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Sync;

namespace KoAkademyDesktop.Services.Search;

public sealed record GlobalSearchIndexEntry(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("primary_code")] string PrimaryCode,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subtitle")] string Subtitle,
    [property: JsonPropertyName("keywords")] string? Keywords = null,
    [property: JsonPropertyName("nav_hint")] string? NavigationHint = null,
    [property: JsonPropertyName("updated_at_utc")] DateTimeOffset UpdatedAtUtc = default);

public sealed record GlobalSearchLiveResult(
    List<GlobalSearchIndexEntry> Entries,
    string SourceLabel,
    bool UsedScoutEngine,
    bool FromCache);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<GlobalSearchIndexEntry>))]
public sealed partial class GlobalSearchJsonContext : JsonSerializerContext;

/// <summary>
/// Hybrid two-tier global search engine for KoAkademy Desktop:
/// - Tier 1 (&lt;2ms): In-memory + DPAPI-encrypted local index with Meilisearch-style multi-token prefix,
///   exact-ID, and 1-edit typo-tolerant ranking across Students, Enrollments, Classes, Faculty, Users,
///   Courses, and Subjects.
/// - Tier 2 (Live): Calls KoAkademy's Laravel Scout (Meilisearch / Typesense / Algolia / database)
///   unified search endpoint (/api/v1/admin/search) when available, with lightweight parallel API
///   fallback (per_page=8) and automatic merging into the local index so brand-new records are always
///   searchable immediately.
/// </summary>
public sealed class GlobalQuickSearchService
{
    private const int MinLiveQueryLength = 2;
    private static readonly TimeSpan QueryCacheTtl = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan WarmIndexTtl = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MutationRefreshCooldown = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _cacheStore;
    private readonly LocalMirrorStore _mirrorStore;
    private readonly DeltaSyncService? _deltaSync;

    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, GlobalSearchIndexEntry>> _indexByScope = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (List<GlobalSearchIndexEntry> Entries, string SourceLabel, bool UsedScout, DateTimeOffset ExpiresAt)> _queryCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _supportsScoutApiByHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastWarmedByScope = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _diskLoadedByScope = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _warmingGateByScope = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastDiskSaveByScope = new(StringComparer.OrdinalIgnoreCase);

    private DateTimeOffset _lastMutationRefreshUtc = DateTimeOffset.MinValue;

    public GlobalQuickSearchService(
        IHttpClientFactory httpClientFactory,
        AppSessionContext session,
        LocalResilienceStore cacheStore,
        LocalMirrorStore mirrorStore,
        DeltaSyncService? deltaSync = null)
    {
        _httpClientFactory = httpClientFactory;
        _session = session;
        _cacheStore = cacheStore;
        _mirrorStore = mirrorStore;
        _deltaSync = deltaSync;
    }

    private string ServerId => _session.ActiveServer?.Id ?? "default";
    private string BaseUrl => _session.ActiveServer?.BaseUrl?.TrimEnd('/') ?? string.Empty;
    private string SchoolScope => _session.Context?.CurrentSchoolId?.ToString() ?? "0";
    private string CurrentScopeKey => $"{ServerId}|{SchoolScope}";

    public int CurrentIndexedCount
    {
        get
        {
            var memCount = _indexByScope.TryGetValue(CurrentScopeKey, out var bucket) ? bucket.Count : 0;
            try
            {
                return Math.Max(memCount, _mirrorStore.GetStats(CurrentScopeKey).TotalRecords);
            }
            catch
            {
                return memCount;
            }
        }
    }

    /// <summary>
    /// Synchronously searches the local SQLite FTS5 mirror (&lt;1ms) merged with the in-memory
    /// typo-tolerant index across Students, Enrollments, Classes, Faculty, Users, and Courses.
    /// </summary>
    public List<GlobalSearchIndexEntry> SearchLocal(string? rawQuery, int maxTotal = 14)
    {
        if (_session.IsDemoPreview)
        {
            return SearchPreviewRecords(rawQuery);
        }

        var scope = CurrentScopeKey;
        var query = (rawQuery ?? string.Empty).Trim();

        // Tier 1A: Sub-millisecond SQLite FTS5 mirror search (persists across restarts & holds thousands of rows)
        List<GlobalSearchIndexEntry> sqliteHits = [];
        try
        {
            var mirrorRows = _mirrorStore.Search(scope, query, maxTotal);
            if (mirrorRows.Count > 0)
            {
                sqliteHits = mirrorRows.Select(r => new GlobalSearchIndexEntry(
                    Kind: r.Kind,
                    Id: r.Id,
                    PrimaryCode: r.PrimaryCode,
                    Title: r.Title,
                    Subtitle: r.Subtitle,
                    Keywords: r.Keywords,
                    NavigationHint: r.NavigationHint,
                    UpdatedAtUtc: r.UpdatedAtUtc)).ToList();
            }
        }
        catch
        {
            // Fall through gracefully to in-memory index if mirror file is busy
        }

        var bucket = GetOrCreateBucket(scope);
        if (bucket.IsEmpty)
        {
            _ = EnsureDiskIndexLoadedAsync(scope, ServerId, SchoolScope);
            return sqliteHits;
        }

        if (string.IsNullOrWhiteSpace(query))
        {
            return sqliteHits.Count >= maxTotal
                ? sqliteHits
                : MergeMirrorAndMemory(sqliteHits, BuildRecentSlice(bucket.Values, maxTotal), maxTotal);
        }

        var terms = Tokenize(query);
        if (terms.Length == 0)
        {
            return sqliteHits.Count > 0 ? sqliteHits : BuildRecentSlice(bucket.Values, maxTotal);
        }

        var scored = new List<(GlobalSearchIndexEntry Entry, int Score)>(32);
        foreach (var entry in bucket.Values)
        {
            var score = ScoreEntry(entry, query, terms);
            if (score > 0)
            {
                scored.Add((entry, score));
            }
        }

        var memHits = ShapeRankedResults(scored, maxTotal);
        return sqliteHits.Count == 0
            ? memHits
            : MergeMirrorAndMemory(sqliteHits, memHits, maxTotal);
    }

    private static List<GlobalSearchIndexEntry> MergeMirrorAndMemory(
        List<GlobalSearchIndexEntry> primary,
        List<GlobalSearchIndexEntry> secondary,
        int maxTotal)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var merged = new List<GlobalSearchIndexEntry>(maxTotal);

        foreach (var entry in primary)
        {
            if (merged.Count >= maxTotal) break;
            if (seen.Add($"{entry.Kind}:{entry.Id}")) merged.Add(entry);
        }

        foreach (var entry in secondary)
        {
            if (merged.Count >= maxTotal) break;
            if (seen.Add($"{entry.Kind}:{entry.Id}")) merged.Add(entry);
        }

        return merged;
    }

    /// <summary>
    /// Live search against KoAkademy's Laravel Scout endpoint (/api/v1/admin/search) first,
    /// falling back to lightweight parallel v1 endpoints (per_page=8). Merges all newly
    /// returned records directly into the local index so future keystrokes resolve in 0ms.
    /// </summary>
    public async Task<GlobalSearchLiveResult> SearchLiveAsync(string rawQuery, CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return new GlobalSearchLiveResult(SearchPreviewRecords(rawQuery), "Preview Index", false, true);
        }

        var query = (rawQuery ?? string.Empty).Trim();
        var scope = CurrentScopeKey;
        var serverId = ServerId;
        var schoolScope = SchoolScope;

        await EnsureDiskIndexLoadedAsync(scope, serverId, schoolScope, ct);

        if (query.Length < MinLiveQueryLength || string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            // Keep warm index fresh quietly when box opens empty
            if (query.Length == 0)
            {
                _ = WarmIndexAsync(force: false);
            }
            return new GlobalSearchLiveResult(SearchLocal(query), "Instant Index", false, true);
        }

        var qCacheKey = $"{scope}|{query.ToLowerInvariant()}";
        if (_queryCache.TryGetValue(qCacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            var mergedCached = MergeLocalAndLive(query, cached.Entries);
            return new GlobalSearchLiveResult(mergedCached, cached.SourceLabel, cached.UsedScout, true);
        }

        var liveHits = new List<GlobalSearchIndexEntry>();
        var usedScout = false;
        var sourceLabel = "Live Search";

        var tryScout = !_supportsScoutApiByHost.TryGetValue(BaseUrl, out var scoutSupported) || scoutSupported;
        if (tryScout)
        {
            var (ok, supported, scoutEntries) = await TryFetchScoutSearchAsync(query, ct);
            if (!supported)
            {
                _supportsScoutApiByHost[BaseUrl] = false;
            }
            else if (ok)
            {
                _supportsScoutApiByHost[BaseUrl] = true;
                usedScout = true;
                sourceLabel = "Scout";
                liveHits = scoutEntries;
            }
        }

        if (!usedScout)
        {
            liveHits = await FetchLightweightParallelFallbackAsync(query, ct);
            sourceLabel = "Live + Cache";
        }

        if (ct.IsCancellationRequested)
        {
            return new GlobalSearchLiveResult([], sourceLabel, usedScout, false);
        }

        if (liveHits.Count > 0)
        {
            UpsertEntries(scope, serverId, schoolScope, liveHits, persistToDisk: true);
        }

        if (_queryCache.Count > 64)
        {
            _queryCache.Clear();
        }
        _queryCache[qCacheKey] = (liveHits, sourceLabel, usedScout, DateTimeOffset.UtcNow.Add(QueryCacheTtl));

        var merged = MergeLocalAndLive(query, liveHits);
        return new GlobalSearchLiveResult(merged, sourceLabel, usedScout, false);
    }

    /// <summary>
    /// Immediately hydrates the persisted DPAPI search index from disk (no network)
    /// so Ctrl+K returns cached records in &lt;2ms right after app startup.
    /// </summary>
    public Task PreloadDiskIndexAsync(CancellationToken ct = default)
    {
        if (!_session.IsAuthenticated || _session.IsDemoPreview)
        {
            return Task.CompletedTask;
        }

        return EnsureDiskIndexLoadedAsync(CurrentScopeKey, ServerId, SchoolScope, ct);
    }

    /// <summary>
    /// Pre-warms the local search index asynchronously on launch, campus switch, or mutation so
    /// typing any student name/ID, enrollment, class, or faculty resolves in &lt;2ms.
    /// </summary>
    public async Task WarmIndexAsync(bool force = false, CancellationToken ct = default)
    {
        if (!_session.IsAuthenticated || _session.IsDemoPreview || string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return;
        }

        var scope = CurrentScopeKey;
        var serverId = ServerId;
        var schoolScope = SchoolScope;

        await EnsureDiskIndexLoadedAsync(scope, serverId, schoolScope, ct);

        if (!force
            && _lastWarmedByScope.TryGetValue(scope, out var lastWarmed)
            && DateTimeOffset.UtcNow - lastWarmed < WarmIndexTtl)
        {
            return;
        }

        if (!_warmingGateByScope.TryAdd(scope, 1))
        {
            return;
        }

        try
        {
            using var warmCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            warmCts.CancelAfter(TimeSpan.FromSeconds(18));

            var stuTask = FetchWarmStudentsAsync(warmCts.Token);
            var enrTask = FetchWarmEnrollmentsAsync(warmCts.Token);
            var clsTask = FetchWarmClassesAsync(warmCts.Token);
            var facTask = FetchWarmFacultyAsync(warmCts.Token);

            await Task.WhenAll(stuTask, enrTask, clsTask, facTask);

            var all = new List<GlobalSearchIndexEntry>(256);
            all.AddRange(stuTask.Result);
            all.AddRange(enrTask.Result);
            all.AddRange(clsTask.Result);
            all.AddRange(facTask.Result);

            if (all.Count > 0)
            {
                UpsertEntries(scope, serverId, schoolScope, all, persistToDisk: true);
                _lastWarmedByScope[scope] = DateTimeOffset.UtcNow;
            }
        }
        catch
        {
            // Background warming is strictly best-effort and non-blocking.
        }
        finally
        {
            _warmingGateByScope.TryRemove(scope, out _);
        }
    }

    /// <summary>
    /// Invalidates cached live query responses immediately and schedules a throttled background
    /// refresh so brand-new records (created locally or announced over realtime WebSocket) appear right away.
    /// </summary>
    public void NotifyDataMutated(bool triggerBackgroundRefresh = true)
    {
        _queryCache.Clear();

        if (!triggerBackgroundRefresh || !_session.IsAuthenticated || _session.IsDemoPreview)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _lastMutationRefreshUtc < MutationRefreshCooldown)
        {
            return;
        }

        _lastMutationRefreshUtc = now;
        if (_deltaSync is not null)
        {
            _ = _deltaSync.SyncNowAsync();
        }
        else
        {
            _ = WarmIndexAsync(force: true);
        }
    }

    public void IngestStudents(IEnumerable<StudentDirectoryItemDto>? students)
    {
        if (students is null || _session.IsDemoPreview)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var entries = students
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .Select(s => new GlobalSearchIndexEntry(
                Kind: "Student",
                Id: s.Id,
                PrimaryCode: s.StudentId ?? string.Empty,
                Title: string.IsNullOrWhiteSpace(s.FullName) ? (s.StudentId ?? "Student") : s.FullName,
                Subtitle: JoinDot(s.StudentId, s.Program, s.YearLevel, s.Status),
                Keywords: $"{s.Lrn} {s.Email} {s.Phone} {s.ProgramTitle}",
                NavigationHint: s.StudentId,
                UpdatedAtUtc: now))
            .ToList();

        if (entries.Count > 0)
        {
            UpsertEntries(CurrentScopeKey, ServerId, SchoolScope, entries, persistToDisk: false);
        }
    }

    public void IngestStudentSummaries(IEnumerable<StudentItemDto>? students)
    {
        if (students is null || _session.IsDemoPreview)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var entries = students
            .Where(s => !string.IsNullOrWhiteSpace(s.Id))
            .Select(s => new GlobalSearchIndexEntry(
                Kind: "Student",
                Id: s.Id,
                PrimaryCode: s.StudentId ?? string.Empty,
                Title: string.IsNullOrWhiteSpace(s.FullName) ? (s.StudentId ?? "Student") : s.FullName,
                Subtitle: JoinDot(s.StudentId, s.Program, s.YearLevel, s.Status),
                Keywords: $"{s.Email} {s.Phone} {s.ProgramTitle}",
                NavigationHint: s.StudentId,
                UpdatedAtUtc: now))
            .ToList();

        if (entries.Count > 0)
        {
            UpsertEntries(CurrentScopeKey, ServerId, SchoolScope, entries, persistToDisk: false);
        }
    }

    public void IngestEnrollments(IEnumerable<EnrollmentListItemDto>? enrollments)
    {
        if (enrollments is null || _session.IsDemoPreview)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var entries = enrollments
            .Where(e => !string.IsNullOrWhiteSpace(e.Id))
            .Select(e => new GlobalSearchIndexEntry(
                Kind: "Enrollment",
                Id: e.Id,
                PrimaryCode: e.StudentId ?? e.Id,
                Title: string.IsNullOrWhiteSpace(e.StudentName) ? $"Enrollment #{e.Id}" : e.StudentName,
                Subtitle: JoinDot(e.StudentId, $"{e.Program} Yr {e.YearLevel}".Trim(), e.Status),
                Keywords: $"{e.Email} {e.ProgramTitle} {e.SchoolYear} sem {e.Semester}",
                NavigationHint: e.StudentRecordId,
                UpdatedAtUtc: now))
            .ToList();

        if (entries.Count > 0)
        {
            UpsertEntries(CurrentScopeKey, ServerId, SchoolScope, entries, persistToDisk: false);
        }
    }

    public void IngestClasses(IEnumerable<ClassItemDto>? classes)
    {
        if (classes is null || _session.IsDemoPreview)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var entries = classes
            .Where(c => !string.IsNullOrWhiteSpace(c.Id))
            .Select(c => new GlobalSearchIndexEntry(
                Kind: "Class",
                Id: c.Id,
                PrimaryCode: c.SubjectCode ?? string.Empty,
                Title: $"{c.SubjectCode} · {c.SubjectTitle}",
                Subtitle: $"{c.Subtitle} · {c.CapacityLabel} seats",
                Keywords: $"{c.Section} {c.FacultyName} {c.RoomName} {c.ScheduleSummary}",
                NavigationHint: c.SubjectCode,
                UpdatedAtUtc: now))
            .ToList();

        if (entries.Count > 0)
        {
            UpsertEntries(CurrentScopeKey, ServerId, SchoolScope, entries, persistToDisk: false);
        }
    }

    public void IngestFaculty(IEnumerable<FacultyItemDto>? faculty)
    {
        if (faculty is null || _session.IsDemoPreview)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var entries = faculty
            .Where(f => !string.IsNullOrWhiteSpace(f.Id))
            .Select(f => new GlobalSearchIndexEntry(
                Kind: "Faculty",
                Id: f.Id,
                PrimaryCode: f.FacultyId ?? string.Empty,
                Title: f.FullName,
                Subtitle: JoinDot(f.Department, f.Position, f.Email),
                Keywords: $"{f.FacultyId} {f.Email} {f.Department} {f.Status}",
                NavigationHint: f.FullName,
                UpdatedAtUtc: now))
            .ToList();

        if (entries.Count > 0)
        {
            UpsertEntries(CurrentScopeKey, ServerId, SchoolScope, entries, persistToDisk: false);
        }
    }

    public void IngestUsers(IEnumerable<ManagedUserItemDto>? users)
    {
        if (users is null || _session.IsDemoPreview)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var entries = users
            .Where(u => !string.IsNullOrWhiteSpace(u.Id))
            .Select(u => new GlobalSearchIndexEntry(
                Kind: "User",
                Id: u.Id,
                PrimaryCode: u.Email ?? string.Empty,
                Title: u.Name,
                Subtitle: JoinDot(u.RoleLabel, u.Department, u.Email),
                Keywords: $"{u.Email} {u.Role} {u.Department}",
                NavigationHint: u.Email,
                UpdatedAtUtc: now))
            .ToList();

        if (entries.Count > 0)
        {
            UpsertEntries(CurrentScopeKey, ServerId, SchoolScope, entries, persistToDisk: false);
        }
    }

    public void ClearForSignOut()
    {
        _queryCache.Clear();
    }

    // ── Tier 2A: KoAkademy Laravel Scout / Meilisearch Unified Endpoint ─────

    private async Task<(bool Ok, bool EndpointSupported, List<GlobalSearchIndexEntry> Entries)> TryFetchScoutSearchAsync(
        string query,
        CancellationToken ct)
    {
        try
        {
            var url = $"{BaseUrl}/api/v1/admin/search?q={Uri.EscapeDataString(query)}";
            using var req = BuildRequest(url);
            using var client = _httpClientFactory.CreateClient("GlobalSearch");
            using var resp = await client.SendAsync(req, ct);

            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            {
                return (false, false, []);
            }

            if (!resp.IsSuccessStatusCode)
            {
                return (false, true, []);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var dataObj) && dataObj.ValueKind == JsonValueKind.Object)
            {
                root = dataObj;
            }

            var entries = ParseScoutSearchPayload(root);
            return (true, true, entries);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (false, true, []);
        }
    }

    private static List<GlobalSearchIndexEntry> ParseScoutSearchPayload(JsonElement root)
    {
        var results = new List<GlobalSearchIndexEntry>();
        var now = DateTimeOffset.UtcNow;

        if (root.TryGetProperty("students", out var students) && students.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in students.EnumerateArray())
            {
                var id = ReadString(s, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var studentId = ReadString(s, "student_id") ?? string.Empty;
                var name = ReadString(s, "name") ?? ReadString(s, "full_name") ?? studentId;
                var course = ReadString(s, "course") ?? ReadString(s, "program");
                var year = ReadString(s, "academic_year") ?? ReadString(s, "year_level");
                var status = ReadString(s, "status");
                results.Add(new GlobalSearchIndexEntry(
                    "Student",
                    id,
                    studentId,
                    name,
                    JoinDot(studentId, course, year, status),
                    $"{ReadString(s, "course_title")} {ReadString(s, "type")}",
                    studentId,
                    now));
            }
        }

        if (root.TryGetProperty("enrollments", out var enrollments) && enrollments.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in enrollments.EnumerateArray())
            {
                var id = ReadString(e, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var name = ReadString(e, "student_name") ?? $"Enrollment #{id}";
                var course = ReadString(e, "course_code") ?? ReadString(e, "program");
                var yr = ReadString(e, "year_level");
                var status = ReadString(e, "status");
                var sy = ReadString(e, "school_year");
                var sem = ReadString(e, "semester");
                results.Add(new GlobalSearchIndexEntry(
                    "Enrollment",
                    id,
                    ReadString(e, "student_id") ?? id,
                    name,
                    JoinDot(course, string.IsNullOrWhiteSpace(yr) ? null : $"Yr {yr}", status, sy),
                    $"sem {sem} {sy}",
                    ReadString(e, "student_id"),
                    now));
            }
        }

        if (root.TryGetProperty("classes", out var classes) && classes.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in classes.EnumerateArray())
            {
                var id = ReadString(c, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var code = ReadString(c, "subject_code") ?? "CLASS";
                var title = ReadString(c, "subject_title") ?? ReadString(c, "record_title") ?? code;
                var section = ReadString(c, "section");
                var faculty = ReadString(c, "faculty");
                var room = ReadString(c, "room");
                var count = ReadString(c, "students_count");
                var max = ReadString(c, "maximum_slots");
                var cap = !string.IsNullOrWhiteSpace(count) && !string.IsNullOrWhiteSpace(max) ? $"{count}/{max} seats" : null;
                results.Add(new GlobalSearchIndexEntry(
                    "Class",
                    id,
                    code,
                    $"{code} · {title}",
                    JoinDot(section, faculty, room, cap),
                    $"{ReadString(c, "courses")} {section} {faculty} {room}",
                    code,
                    now));
            }
        }

        if (root.TryGetProperty("faculty", out var facultyArr) && facultyArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in facultyArr.EnumerateArray())
            {
                var id = ReadString(f, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var name = ReadString(f, "name") ?? ReadString(f, "full_name") ?? "Faculty";
                var email = ReadString(f, "email");
                var dept = ReadString(f, "department");
                results.Add(new GlobalSearchIndexEntry(
                    "Faculty",
                    id,
                    email ?? id,
                    name,
                    JoinDot(dept, email),
                    $"{email} {dept}",
                    name,
                    now));
            }
        }

        if (root.TryGetProperty("users", out var usersArr) && usersArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in usersArr.EnumerateArray())
            {
                var id = ReadString(u, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var name = ReadString(u, "name") ?? "User";
                var email = ReadString(u, "email");
                var role = ReadString(u, "role");
                results.Add(new GlobalSearchIndexEntry(
                    "User",
                    id,
                    email ?? id,
                    name,
                    JoinDot(role, email),
                    $"{email} {role}",
                    email ?? name,
                    now));
            }
        }

        if (root.TryGetProperty("courses", out var coursesArr) && coursesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var cr in coursesArr.EnumerateArray())
            {
                var id = ReadString(cr, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var code = ReadString(cr, "code") ?? string.Empty;
                var title = ReadString(cr, "title") ?? code;
                var dept = ReadString(cr, "department");
                results.Add(new GlobalSearchIndexEntry(
                    "Course",
                    id,
                    code,
                    $"{code} · {title}",
                    JoinDot("Program", dept),
                    $"{code} {title} {dept}",
                    code,
                    now));
            }
        }

        if (root.TryGetProperty("subjects", out var subjectsArr) && subjectsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var sub in subjectsArr.EnumerateArray())
            {
                var id = ReadString(sub, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var code = ReadString(sub, "code") ?? string.Empty;
                var title = ReadString(sub, "title") ?? code;
                var courseCode = ReadString(sub, "course_code");
                var units = ReadString(sub, "units");
                results.Add(new GlobalSearchIndexEntry(
                    "Subject",
                    id,
                    code,
                    $"{code} · {title}",
                    JoinDot(courseCode, string.IsNullOrWhiteSpace(units) ? null : $"{units} units"),
                    $"{code} {title} {courseCode}",
                    code,
                    now));
            }
        }

        return results;
    }

    // ── Tier 2B: Fast Lightweight Parallel Fallback (per_page=8) ────────────

    private async Task<List<GlobalSearchIndexEntry>> FetchLightweightParallelFallbackAsync(string query, CancellationToken ct)
    {
        var stuTask = FetchStudentsLightAsync(query, perPage: 8, ct);
        var enrTask = FetchEnrollmentsLightAsync(query, perPage: 8, ct);
        var clsTask = FetchClassesLightAsync(query, perPage: 8, ct);

        await Task.WhenAll(stuTask, enrTask, clsTask);

        var combined = new List<GlobalSearchIndexEntry>(24);
        combined.AddRange(stuTask.Result);
        combined.AddRange(enrTask.Result);
        combined.AddRange(clsTask.Result);
        return combined;
    }

    private Task<List<GlobalSearchIndexEntry>> FetchWarmStudentsAsync(CancellationToken ct) =>
        FetchStudentsLightAsync(query: null, perPage: 100, ct);

    private Task<List<GlobalSearchIndexEntry>> FetchWarmEnrollmentsAsync(CancellationToken ct) =>
        FetchEnrollmentsLightAsync(query: null, perPage: 100, ct);

    private Task<List<GlobalSearchIndexEntry>> FetchWarmClassesAsync(CancellationToken ct) =>
        FetchClassesLightAsync(query: null, perPage: 100, ct);

    private async Task<List<GlobalSearchIndexEntry>> FetchStudentsLightAsync(string? query, int perPage, CancellationToken ct)
    {
        try
        {
            var qs = string.IsNullOrWhiteSpace(query)
                ? $"per_page={perPage}"
                : $"q={Uri.EscapeDataString(query)}&per_page={perPage}";
            using var doc = await SendJsonGetAsync($"{BaseUrl}/api/v1/admin/students?{qs}", ct);
            if (doc is null) return [];

            return ParseStudentsArray(doc.RootElement);
        }
        catch (OperationCanceledException) { throw; }
        catch { return []; }
    }

    private async Task<List<GlobalSearchIndexEntry>> FetchEnrollmentsLightAsync(string? query, int perPage, CancellationToken ct)
    {
        try
        {
            var qs = string.IsNullOrWhiteSpace(query)
                ? $"per_page={perPage}"
                : $"q={Uri.EscapeDataString(query)}&per_page={perPage}";
            using var doc = await SendJsonGetAsync($"{BaseUrl}/api/v1/admin/records/enrollments?{qs}", ct);
            if (doc is not null)
            {
                var parsed = ParseEnrollmentsArray(doc.RootElement);
                if (parsed.Count > 0 || !string.IsNullOrWhiteSpace(query))
                {
                    return parsed;
                }
            }

            var richQs = string.IsNullOrWhiteSpace(query)
                ? $"per_page={perPage}"
                : $"search={Uri.EscapeDataString(query)}&per_page={perPage}";
            using var richDoc = await SendJsonGetAsync($"{BaseUrl}/api/v1/admin/enrollments?{richQs}", ct);
            return richDoc is null ? [] : ParseEnrollmentsArray(richDoc.RootElement);
        }
        catch (OperationCanceledException) { throw; }
        catch { return []; }
    }

    private async Task<List<GlobalSearchIndexEntry>> FetchClassesLightAsync(string? query, int perPage, CancellationToken ct)
    {
        try
        {
            var qs = string.IsNullOrWhiteSpace(query)
                ? $"per_page={perPage}"
                : $"q={Uri.EscapeDataString(query)}&per_page={perPage}";
            using var doc = await SendJsonGetAsync($"{BaseUrl}/api/v1/admin/classes?{qs}", ct);
            return doc is null ? [] : ParseClassesArray(doc.RootElement);
        }
        catch (OperationCanceledException) { throw; }
        catch { return []; }
    }

    private async Task<List<GlobalSearchIndexEntry>> FetchWarmFacultyAsync(CancellationToken ct)
    {
        try
        {
            using var doc = await SendJsonGetAsync($"{BaseUrl}/api/v1/admin/records/faculty?per_page=50", ct);
            if (doc is null) return [];

            var list = new List<GlobalSearchIndexEntry>();
            var now = DateTimeOffset.UtcNow;
            if (TryGetDataArray(doc.RootElement, out var arr))
            {
                foreach (var f in arr.EnumerateArray())
                {
                    var id = ReadString(f, "id");
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    var name = ReadString(f, "full_name") ?? ReadString(f, "name") ?? "Faculty";
                    var empId = ReadString(f, "faculty_id") ?? ReadString(f, "employee_id") ?? string.Empty;
                    var email = ReadString(f, "email");
                    var dept = ReadString(f, "department");
                    var pos = ReadString(f, "position");
                    list.Add(new GlobalSearchIndexEntry(
                        "Faculty",
                        id,
                        string.IsNullOrWhiteSpace(empId) ? (email ?? id) : empId,
                        name,
                        JoinDot(dept, pos, email),
                        $"{empId} {email} {dept} {pos}",
                        name,
                        now));
                }
            }
            return list;
        }
        catch (OperationCanceledException) { throw; }
        catch { return []; }
    }

    private static List<GlobalSearchIndexEntry> ParseStudentsArray(JsonElement root)
    {
        var list = new List<GlobalSearchIndexEntry>();
        var now = DateTimeOffset.UtcNow;
        if (!TryGetDataArray(root, out var arr)) return list;

        foreach (var s in arr.EnumerateArray())
        {
            var id = ReadString(s, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var stuId = ReadString(s, "student_id") ?? string.Empty;
            var name = ReadString(s, "full_name") ?? ReadString(s, "name") ?? stuId;
            var prog = ReadString(s, "program") ?? ReadString(s, "course");
            var progTitle = ReadString(s, "program_title");
            var yr = ReadString(s, "year_level");
            var status = ReadString(s, "status");
            var email = ReadString(s, "email");
            var lrn = ReadString(s, "lrn");

            list.Add(new GlobalSearchIndexEntry(
                "Student",
                id,
                stuId,
                name,
                JoinDot(stuId, prog, yr, status),
                $"{lrn} {email} {progTitle}",
                stuId,
                now));
        }

        return list;
    }

    private static List<GlobalSearchIndexEntry> ParseEnrollmentsArray(JsonElement root)
    {
        var list = new List<GlobalSearchIndexEntry>();
        var now = DateTimeOffset.UtcNow;
        if (!TryGetDataArray(root, out var arr)) return list;

        foreach (var e in arr.EnumerateArray())
        {
            var id = ReadString(e, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var name = ReadString(e, "student_name") ?? $"Enrollment #{id}";
            var stuId = ReadString(e, "student_id") ?? string.Empty;
            var prog = ReadString(e, "program") ?? ReadString(e, "course_code");
            var yr = ReadString(e, "year_level");
            var status = ReadString(e, "status");
            var sy = ReadString(e, "school_year");
            var sem = ReadString(e, "semester");

            list.Add(new GlobalSearchIndexEntry(
                "Enrollment",
                id,
                string.IsNullOrWhiteSpace(stuId) ? id : stuId,
                name,
                JoinDot(stuId, string.IsNullOrWhiteSpace(prog) ? null : $"{prog} Yr {yr}".Trim(), status),
                $"{ReadString(e, "email")} {ReadString(e, "program_title")} {sy} sem {sem}",
                ReadString(e, "student_record_id") ?? stuId,
                now));
        }

        return list;
    }

    private static List<GlobalSearchIndexEntry> ParseClassesArray(JsonElement root)
    {
        var list = new List<GlobalSearchIndexEntry>();
        var now = DateTimeOffset.UtcNow;
        if (!TryGetDataArray(root, out var arr)) return list;

        foreach (var c in arr.EnumerateArray())
        {
            var id = ReadString(c, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var code = ReadString(c, "subject_code") ?? "CLASS";
            var title = ReadString(c, "subject_title") ?? code;
            var section = ReadString(c, "section");
            var faculty = ReadString(c, "faculty_name") ?? ReadString(c, "faculty");
            var room = ReadString(c, "room_name") ?? ReadString(c, "room");
            var schedule = ReadString(c, "schedule_summary") ?? ReadString(c, "schedule");
            var enrolled = ReadString(c, "enrolled_count") ?? ReadString(c, "students_count");
            var max = ReadString(c, "capacity") ?? ReadString(c, "max_slots") ?? ReadString(c, "maximum_slots");
            var cap = !string.IsNullOrWhiteSpace(enrolled) && !string.IsNullOrWhiteSpace(max) ? $"{enrolled}/{max} seats" : null;

            list.Add(new GlobalSearchIndexEntry(
                "Class",
                id,
                code,
                $"{code} · {title}",
                JoinDot(section, faculty, room, cap),
                $"{section} {faculty} {room} {schedule}",
                code,
                now));
        }

        return list;
    }

    private async Task<JsonDocument?> SendJsonGetAsync(string url, CancellationToken ct)
    {
        using var req = BuildRequest(url);
        using var client = _httpClientFactory.CreateClient("GlobalSearch");
        using var resp = await client.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private HttpRequestMessage BuildRequest(string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Add("X-KoAkademy-Client", "windows-desktop");
        if (!string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        }
        if (_session.Context?.CurrentSchoolId is int schoolId and > 0)
        {
            req.Headers.Add("X-KoAkademy-School", schoolId.ToString());
        }
        return req;
    }

    // ── Local Disk Hydrate + Persistence ────────────────────────────────────

    private async Task EnsureDiskIndexLoadedAsync(string scope, string serverId, string schoolScope, CancellationToken ct = default)
    {
        if (!_diskLoadedByScope.TryAdd(scope, true))
        {
            return;
        }

        try
        {
            var (savedEntries, _) = await _cacheStore.TryLoadCacheAsync(
                serverId,
                $"global_search_index_{schoolScope}",
                GlobalSearchJsonContext.Default.ListGlobalSearchIndexEntry,
                ct);

            if (savedEntries is { Count: > 0 })
            {
                UpsertEntries(scope, serverId, schoolScope, savedEntries, persistToDisk: false);
                return;
            }

            // Seed instantly from existing offline caches if the dedicated search index hasn't been written yet.
            var stuCacheTask = _cacheStore.TryLoadCacheAsync(serverId, $"students_{schoolScope}", AdminWorkspaceJsonContext.Default.ListStudentItemDto, ct);
            var clsCacheTask = _cacheStore.TryLoadCacheAsync(serverId, $"classes_{schoolScope}", AdminWorkspaceJsonContext.Default.ListClassItemDto, ct);
            var enrCacheTask = _cacheStore.TryLoadCacheAsync(serverId, $"enrollments_workspace_{schoolScope}", EnrollmentManagementJsonContext.Default.EnrollmentWorkspaceEnvelope, ct);
            await Task.WhenAll(stuCacheTask, clsCacheTask, enrCacheTask);

            if (stuCacheTask.Result.Value is { Count: > 0 } cachedStudents)
            {
                IngestStudentSummaries(cachedStudents);
            }
            if (clsCacheTask.Result.Value is { Count: > 0 } cachedClasses)
            {
                IngestClasses(cachedClasses);
            }
            if (enrCacheTask.Result.Value?.Data is { Count: > 0 } cachedEnrollments)
            {
                IngestEnrollments(cachedEnrollments);
            }
        }
        catch
        {
        }
    }

    private ConcurrentDictionary<string, GlobalSearchIndexEntry> GetOrCreateBucket(string scope) =>
        _indexByScope.GetOrAdd(scope, _ => new ConcurrentDictionary<string, GlobalSearchIndexEntry>(StringComparer.OrdinalIgnoreCase));

    private void UpsertEntries(
        string scope,
        string serverId,
        string schoolScope,
        IEnumerable<GlobalSearchIndexEntry> entries,
        bool persistToDisk)
    {
        var bucket = GetOrCreateBucket(scope);
        var addedOrUpdated = false;
        var mirrorBatch = new List<MirrorRecordRow>();
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.Kind) || string.IsNullOrWhiteSpace(entry.Id))
            {
                continue;
            }

            var key = $"{entry.Kind}:{entry.Id}";
            bucket[key] = entry;
            addedOrUpdated = true;
            mirrorBatch.Add(new MirrorRecordRow(
                Kind: entry.Kind,
                Id: entry.Id,
                PrimaryCode: entry.PrimaryCode,
                Title: entry.Title,
                Subtitle: entry.Subtitle,
                Keywords: entry.Keywords ?? string.Empty,
                NavigationHint: entry.NavigationHint ?? entry.PrimaryCode,
                Status: string.Empty,
                Balance: 0,
                UpdatedAtUtc: entry.UpdatedAtUtc == default ? DateTimeOffset.UtcNow : entry.UpdatedAtUtc));
        }

        if (mirrorBatch.Count > 0)
        {
            var capturedScope = scope;
            _ = Task.Run(() =>
            {
                try { _mirrorStore.UpsertRecords(capturedScope, mirrorBatch); } catch { }
            });
        }

        // Keep memory bounded per scope (up to 1,500 most recent records across entities)
        if (bucket.Count > 1500)
        {
            var evictKeys = bucket
                .OrderBy(kv => kv.Value.UpdatedAtUtc)
                .Take(bucket.Count - 1200)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var k in evictKeys)
            {
                bucket.TryRemove(k, out _);
            }
        }

        if (persistToDisk && addedOrUpdated)
        {
            var now = DateTimeOffset.UtcNow;
            var lastSave = _lastDiskSaveByScope.GetOrAdd(scope, DateTimeOffset.MinValue);
            if (now - lastSave >= TimeSpan.FromSeconds(10))
            {
                _lastDiskSaveByScope[scope] = now;
                var snapshot = bucket.Values.OrderByDescending(v => v.UpdatedAtUtc).Take(600).ToList();
                _ = _cacheStore.SaveCacheAsync(
                    serverId,
                    $"global_search_index_{schoolScope}",
                    snapshot,
                    GlobalSearchJsonContext.Default.ListGlobalSearchIndexEntry);
            }
        }
    }

    // ── Ranking & Merging (Meilisearch-inspired Multi-Token + Typo-Tolerant) ─

    private List<GlobalSearchIndexEntry> MergeLocalAndLive(string query, List<GlobalSearchIndexEntry> liveEntries)
    {
        var terms = Tokenize(query);
        var byKey = new Dictionary<string, (GlobalSearchIndexEntry Entry, int Score)>(StringComparer.OrdinalIgnoreCase);

        // Live server hits get a freshness boost (+40) so brand-new server records rank cleanly.
        for (var i = 0; i < liveEntries.Count; i++)
        {
            var entry = liveEntries[i];
            var key = $"{entry.Kind}:{entry.Id}";
            var baseScore = Math.Max(60, ScoreEntry(entry, query, terms));
            var serverRankBonus = Math.Max(0, 45 - i * 3);
            byKey[key] = (entry, baseScore + serverRankBonus);
        }

        var localHits = SearchLocal(query, maxTotal: 16);
        foreach (var entry in localHits)
        {
            var key = $"{entry.Kind}:{entry.Id}";
            if (!byKey.ContainsKey(key))
            {
                byKey[key] = (entry, ScoreEntry(entry, query, terms));
            }
        }

        return ShapeRankedResults(byKey.Values, maxTotal: 14);
    }

    private static List<GlobalSearchIndexEntry> BuildRecentSlice(IEnumerable<GlobalSearchIndexEntry> all, int maxTotal)
    {
        var ordered = all.OrderByDescending(x => x.UpdatedAtUtc).ToList();
        var list = new List<GlobalSearchIndexEntry>(maxTotal);
        list.AddRange(ordered.Where(x => x.Kind == "Student").Take(4));
        list.AddRange(ordered.Where(x => x.Kind == "Enrollment").Take(3));
        list.AddRange(ordered.Where(x => x.Kind == "Class").Take(3));
        return list.Take(maxTotal).ToList();
    }

    private static List<GlobalSearchIndexEntry> ShapeRankedResults(
        IEnumerable<(GlobalSearchIndexEntry Entry, int Score)> scored,
        int maxTotal)
    {
        var kindLimits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["Student"] = 5,
            ["Enrollment"] = 4,
            ["Class"] = 4,
            ["Faculty"] = 3,
            ["User"] = 3,
            ["Course"] = 3,
            ["Subject"] = 3,
        };

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<GlobalSearchIndexEntry>(maxTotal);

        foreach (var item in scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => KindSortPriority(x.Entry.Kind))
            .ThenBy(x => x.Entry.Title, StringComparer.OrdinalIgnoreCase))
        {
            var limit = kindLimits.GetValueOrDefault(item.Entry.Kind, 3);
            var current = counts.GetValueOrDefault(item.Entry.Kind, 0);
            if (current >= limit)
            {
                continue;
            }

            counts[item.Entry.Kind] = current + 1;
            result.Add(item.Entry);
            if (result.Count >= maxTotal)
            {
                break;
            }
        }

        return result;
    }

    private static int KindSortPriority(string kind) => kind switch
    {
        "Student" => 0,
        "Enrollment" => 1,
        "Class" => 2,
        "Faculty" => 3,
        "User" => 4,
        "Course" => 5,
        "Subject" => 6,
        _ => 7,
    };

    private static int ScoreEntry(GlobalSearchIndexEntry entry, string fullQuery, string[] terms)
    {
        var code = entry.PrimaryCode ?? string.Empty;
        var title = entry.Title ?? string.Empty;
        var subtitle = entry.Subtitle ?? string.Empty;
        var keywords = entry.Keywords ?? string.Empty;

        var totalScore = 0;

        if (!string.IsNullOrWhiteSpace(code) && string.Equals(code, fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            totalScore += 260;
        }
        else if (!string.IsNullOrWhiteSpace(code) && code.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            totalScore += 170;
        }
        else if (title.StartsWith(fullQuery, StringComparison.OrdinalIgnoreCase))
        {
            totalScore += 150;
        }

        string[]? titleWords = null;

        foreach (var term in terms)
        {
            var termScore = 0;
            if (!string.IsNullOrWhiteSpace(code) && code.Equals(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 180;
            }
            else if (!string.IsNullOrWhiteSpace(code) && code.StartsWith(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 135;
            }
            else if (MatchesWordPrefix(title, term))
            {
                termScore = 125;
            }
            else if (title.Contains(term, StringComparison.OrdinalIgnoreCase) || code.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 85;
            }
            else if (subtitle.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 58;
            }
            else if (keywords.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                termScore = 44;
            }
            else if (term.Length >= 4)
            {
                titleWords ??= Tokenize($"{title} {code}");
                foreach (var w in titleWords)
                {
                    if (w.Length >= 4 && Math.Abs(w.Length - term.Length) <= 1 && IsWithinOneEdit(term, w))
                    {
                        termScore = 40;
                        break;
                    }
                }
            }

            if (termScore == 0)
            {
                return 0;
            }

            totalScore += termScore;
        }

        return totalScore;
    }

    private static bool MatchesWordPrefix(string text, string term)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(term))
        {
            return false;
        }

        var idx = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            if (idx == 0 || !char.IsLetterOrDigit(text[idx - 1]))
            {
                return true;
            }
            idx = text.IndexOf(term, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Fast Damerau-Levenshtein distance &lt;= 1 check (handles 1 typo, insertion, deletion, or adjacent swap).
    /// </summary>
    private static bool IsWithinOneEdit(string a, string b)
    {
        var la = a.Length;
        var lb = b.Length;
        if (Math.Abs(la - lb) > 1) return false;

        int i = 0, j = 0, edits = 0;
        while (i < la && j < lb)
        {
            if (char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[j]))
            {
                i++;
                j++;
                continue;
            }

            edits++;
            if (edits > 1) return false;

            if (la > lb)
            {
                i++;
            }
            else if (lb > la)
            {
                j++;
            }
            else
            {
                // Allow single adjacent transposition (e.g. "cotillas" vs "costillas" / "gleenn")
                if (i + 1 < la
                    && char.ToLowerInvariant(a[i]) == char.ToLowerInvariant(b[j + 1])
                    && char.ToLowerInvariant(a[i + 1]) == char.ToLowerInvariant(b[j]))
                {
                    i += 2;
                    j += 2;
                }
                else
                {
                    i++;
                    j++;
                }
            }
        }

        if (i < la || j < lb)
        {
            edits++;
        }

        return edits <= 1;
    }

    private static string[] Tokenize(string input) =>
        input.Split([' ', '\t', ',', ';', '·', '/', '-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool TryGetDataArray(JsonElement root, out JsonElement array)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            array = root;
            return true;
        }
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Array)
            {
                array = data;
                return true;
            }
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("data", out var inner) && inner.ValueKind == JsonValueKind.Array)
            {
                array = inner;
                return true;
            }
        }
        array = default;
        return false;
    }

    private static string? ReadString(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el))
        {
            return null;
        }
        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString()?.Trim(),
            JsonValueKind.Number => el.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        };
    }

    private static string JoinDot(params string?[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    private static List<GlobalSearchIndexEntry> SearchPreviewRecords(string? rawQuery)
    {
        var now = DateTimeOffset.UtcNow;
        var preview = new List<GlobalSearchIndexEntry>
        {
            new("Student", "1", "2024-0192", "Alicia Mercado", "2024-0192 · BSCS · 3rd Year · Active", "alicia.mercado@school.edu BS Computer Science", "2024-0192", now),
            new("Student", "2", "2024-0411", "Miguel Santos", "2024-0411 · BSIT · 1st Year · Active", "miguel.santos@school.edu BS Information Technology", "2024-0411", now),
            new("Student", "3", "2023-0884", "Clara Reyes", "2023-0884 · BSA · 2nd Year · Active", "clara.reyes@school.edu BS Accountancy", "2023-0884", now),
            new("Enrollment", "101", "2024-0192", "Alicia Mercado", "2024-0192 · BSCS Yr 3 · Pending", "2025 - 2026 sem 1", "1", now),
            new("Enrollment", "102", "2024-0411", "Miguel Santos", "2024-0411 · BSIT Yr 1 · Verified", "2025 - 2026 sem 1", "2", now),
            new("Class", "201", "CS 301", "CS 301 · Software Engineering", "BSCS-3A · Prof. Rafael Navarro · Lab 204 · 36/40 seats", "Mon/Wed", "CS 301", now),
            new("Class", "202", "IT 102", "IT 102 · Computer Programming 1", "BSIT-1B · Prof. Andrea Bautista · Lab 102 · 39/40 seats", "Tue/Thu", "IT 102", now),
            new("Faculty", "301", "FAC-014", "Prof. Rafael Navarro", "Computer Science · Associate Professor · r.navarro@school.edu", "FAC-014", "Prof. Rafael Navarro", now),
        };

        var q = (rawQuery ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(q))
        {
            return preview;
        }

        var terms = Tokenize(q);
        return ShapeRankedResults(
            preview.Select(e => (e, ScoreEntry(e, q, terms))).Where(x => x.Item2 > 0),
            maxTotal: 14);
    }
}
