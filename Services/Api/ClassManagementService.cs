using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Search;

namespace KoAkademyDesktop.Services.Api;

public sealed class ClassManagementService
{
    private readonly HttpClient _httpClient;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _cacheStore;
    private readonly GlobalQuickSearchService? _quickSearch;

    private static readonly ConcurrentDictionary<string, (ClassesWorkspaceSnapshot Data, DateTimeOffset ExpiresAt)> WorkspaceCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (List<ClassEnrollmentResourceDto> Data, DateTimeOffset ExpiresAt)> EnrollmentsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (ClassFormOptionsDto Data, DateTimeOffset ExpiresAt)> FormOptionsCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan WorkspaceTtl = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan EnrollmentsTtl = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan FormOptionsTtl = TimeSpan.FromMinutes(5);

    private static readonly Dictionary<string, string> DayShortMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Monday"] = "M",
        ["Tuesday"] = "T",
        ["Wednesday"] = "W",
        ["Thursday"] = "Th",
        ["Friday"] = "F",
        ["Saturday"] = "Sa",
        ["Sunday"] = "Su",
    };

    private static readonly Dictionary<string, int> DayOrderMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Monday"] = 0,
        ["Tuesday"] = 1,
        ["Wednesday"] = 2,
        ["Thursday"] = 3,
        ["Friday"] = 4,
        ["Saturday"] = 5,
        ["Sunday"] = 6,
    };

    // Stateful Preview Mode Fixtures
    private static readonly object PreviewLock = new();
    private static List<ClassItemDto>? _previewClasses;
    private static List<ClassRoomDto>? _previewRooms;
    private static List<CampusScheduleSlotDto>? _previewSchedules;
    private static List<FacultyItemDto>? _previewFaculty;
    private static Dictionary<int, List<ClassEnrollmentResourceDto>>? _previewEnrollments;
    private static Dictionary<int, List<ClassPostItemDto>>? _previewPosts;
    private static ClassFormOptionsDto? _previewFormOptions;
    private static Dictionary<int, List<ClassScheduleAuditEntryDto>>? _previewAuditHistory;
    private static int _previewNextScheduleId = 900;
    private static int _previewNextEnrollmentId = 5000;
    private static int _previewNextPostId = 700;

    public ClassManagementService(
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
    }

    private bool IsOfflinePreview =>
        _session.IsDemoPreview
        || _session.ActiveServer is null
        || string.IsNullOrWhiteSpace(_session.AccessToken);

    private string CacheScopeId => _session.ActiveServer?.Id ?? "default";
    private string SchoolScopeSuffix => _session.Context?.CurrentSchoolId?.ToString() ?? "0";
    private string ScopeKey => $"{CacheScopeId}|{SchoolScopeSuffix}";
    private string TermCacheSuffix => $"term_v1_{SchoolScopeSuffix}_{_session.Context?.SchoolYearStart ?? 0}_{_session.Context?.Semester ?? 0}";
    private string WorkspaceScopeKey => $"{CacheScopeId}|{TermCacheSuffix}";

    public string? GetWebPortalUrl(string relativePath)
    {
        var baseUrl = _session.ActiveServer?.BaseUrl?.TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }
        return $"{baseUrl}/{(relativePath ?? string.Empty).TrimStart('/')}";
    }

    public bool TryGetCachedWorkspace(out ClassesWorkspaceSnapshot? snapshot)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                snapshot = BuildWorkspaceSnapshot(_previewClasses!, _previewRooms!, _previewSchedules!, _previewFaculty!, _previewFormOptions);
            }
            return true;
        }

        if (WorkspaceCache.TryGetValue(WorkspaceScopeKey, out var entry) && entry.ExpiresAt > DateTimeOffset.UtcNow)
        {
            snapshot = entry.Data;
            return true;
        }

        snapshot = null;
        return false;
    }

    public void InvalidateCaches(int? specificClassId = null)
    {
        foreach (var key in WorkspaceCache.Keys.Where(key => key.StartsWith($"{CacheScopeId}|term_v1_{SchoolScopeSuffix}_", StringComparison.Ordinal)))
        {
            WorkspaceCache.TryRemove(key, out _);
        }
        if (specificClassId.HasValue)
        {
            EnrollmentsCache.TryRemove($"{ScopeKey}|{specificClassId.Value}", out _);
        }
        else
        {
            foreach (var key in EnrollmentsCache.Keys.Where(k => k.StartsWith(ScopeKey + "|", StringComparison.OrdinalIgnoreCase)).ToList())
            {
                EnrollmentsCache.TryRemove(key, out _);
            }
        }
        _quickSearch?.NotifyDataMutated();
    }

    // ───────────────────────────────────────────────────────────────────────
    // 1. Workspace Snapshot (Classes + Room-Schedules + Faculty + Live Health)
    // ───────────────────────────────────────────────────────────────────────

    public async Task<ApiResult<ClassesWorkspaceSnapshot>> GetWorkspaceSnapshotAsync(
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var snap = BuildWorkspaceSnapshot(_previewClasses!, _previewRooms!, _previewSchedules!, _previewFaculty!, _previewFormOptions);
                return ApiResult<ClassesWorkspaceSnapshot>.Success(snap);
            }
        }

        if (!forceRefresh && WorkspaceCache.TryGetValue(WorkspaceScopeKey, out var mem) && mem.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<ClassesWorkspaceSnapshot>.Success(mem.Data);
        }

        var scopeKey = WorkspaceScopeKey;
        var serverCacheId = CacheScopeId;
        var suffix = TermCacheSuffix;
        var classesTask = FetchAllClassesAsync(ct);
        var roomSchedulesTask = SendGetAsync("/api/v1/admin/records/room-schedules?term=current", ClassManagementJsonContext.Default.RoomSchedulesEnvelope, ct);
        var facultyTask = SendGetAsync("/api/v1/admin/records/faculty?per_page=100", AdminWorkspaceJsonContext.Default.ListEnvelopeFacultyItemDto, ct);
        var formOptionsTask = GetClassFormOptionsAsync(forceRefresh: forceRefresh, ct: ct);

        await Task.WhenAll(classesTask, roomSchedulesTask, facultyTask, formOptionsTask);

        var classesRes = await classesTask;
        var rsRes = await roomSchedulesTask;
        var facRes = await facultyTask;
        var formOptionsRes = await formOptionsTask;

        if (ct.IsCancellationRequested || scopeKey != WorkspaceScopeKey)
        {
            return ApiResult<ClassesWorkspaceSnapshot>.Failure("The school or term changed. Reload Classes.");
        }

        if (!classesRes.IsSuccess && classesRes.StatusCode is null)
        {
            // Offline fallback from DPAPI disk cache
            var (cachedClasses, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                serverCacheId,
                $"classes_{suffix}",
                AdminWorkspaceJsonContext.Default.ListClassItemDto,
                ct);
            var (cachedRooms, _) = await _cacheStore.TryLoadCacheAsync(
                serverCacheId,
                $"class_rooms_{suffix}",
                ClassManagementJsonContext.Default.ListClassRoomDto,
                ct);
            var (cachedSchedules, _) = await _cacheStore.TryLoadCacheAsync(
                serverCacheId,
                $"campus_schedules_{suffix}",
                ClassManagementJsonContext.Default.ListCampusScheduleSlotDto,
                ct);

            if (cachedClasses is not null)
            {
                _session.ConnectionState = ConnectionState.Offline;
                _session.StatusMessage = cachedAt.HasValue
                    ? $"Showing offline classes cache from {cachedAt.Value.LocalDateTime:h:mm tt}."
                    : "Showing offline cached classes.";
                var offlineSnap = BuildWorkspaceSnapshot(
                    cachedClasses,
                    cachedRooms ?? [],
                    cachedSchedules ?? [],
                    []);
                return ApiResult<ClassesWorkspaceSnapshot>.Success(offlineSnap);
            }

            return ApiResult<ClassesWorkspaceSnapshot>.Failure(classesRes.ErrorMessage ?? "Could not load classes.");
        }

        if (!classesRes.IsSuccess)
        {
            return ApiResult<ClassesWorkspaceSnapshot>.Failure(classesRes.ErrorMessage ?? "Could not load classes.", status: classesRes.StatusCode);
        }

        var classes = classesRes.Data ?? [];
        var scheduleData = rsRes.IsSuccess ? rsRes.Data?.Data : null;
        var rooms = scheduleData?.Rooms ?? [];
        var schedules = scheduleData?.TermScope == "current" ? scheduleData.Schedules ?? [] : [];
        var faculty = facRes.IsSuccess ? (facRes.Data?.Data ?? []) : [];
        var formOptions = formOptionsRes.IsSuccess ? formOptionsRes.Data : null;

        var snapshot = await Task.Run(() => BuildWorkspaceSnapshot(classes, rooms, schedules, faculty, formOptions), ct).ConfigureAwait(false);

        if (WorkspaceCache.Count > 16)
        {
            WorkspaceCache.Clear();
        }
        WorkspaceCache[scopeKey] = (snapshot, DateTimeOffset.UtcNow.Add(WorkspaceTtl));

        _quickSearch?.IngestClasses(classes);
        if (faculty.Count > 0)
        {
            _quickSearch?.IngestFaculty(faculty);
        }

        _ = _cacheStore.SaveCacheAsync(serverCacheId, $"classes_{suffix}", classes, AdminWorkspaceJsonContext.Default.ListClassItemDto);
        if (rooms.Count > 0)
        {
            _ = _cacheStore.SaveCacheAsync(serverCacheId, $"class_rooms_{suffix}", rooms, ClassManagementJsonContext.Default.ListClassRoomDto);
        }
        if (schedules.Count > 0)
        {
            _ = _cacheStore.SaveCacheAsync(serverCacheId, $"campus_schedules_{suffix}", schedules, ClassManagementJsonContext.Default.ListCampusScheduleSlotDto);
        }

        return ApiResult<ClassesWorkspaceSnapshot>.Success(snapshot);
    }

    private async Task<ApiResult<List<ClassItemDto>>> FetchAllClassesAsync(CancellationToken ct)
    {
        var firstRes = await SendGetAsync("/api/v1/admin/classes?term=current&per_page=100&page=1", AdminWorkspaceJsonContext.Default.ListEnvelopeClassItemDto, ct);
        if (!firstRes.IsSuccess)
        {
            return ApiResult<List<ClassItemDto>>.Failure(firstRes.ErrorMessage ?? "Could not load classes.", status: firstRes.StatusCode);
        }

        if (firstRes.Data?.Meta?.TermScope != "current")
        {
            return ApiResult<List<ClassItemDto>>.Failure(
                "This server does not support term-filtered classes yet. Update the KoAkademy server first.",
                status: System.Net.HttpStatusCode.NotImplemented);
        }

        var combined = new List<ClassItemDto>(firstRes.Data?.Data ?? []);
        var meta = firstRes.Data?.Meta;
        var seen = new HashSet<string>(combined.Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
        for (var firstPage = 2; meta is not null && meta.HasMore && firstPage <= meta.LastPage; firstPage += 5)
        {
            var tasks = new List<Task<ApiResult<ListEnvelope<ClassItemDto>>>>();
            for (var p = firstPage; p <= Math.Min(firstPage + 4, meta.LastPage); p++)
            {
                tasks.Add(SendGetAsync($"/api/v1/admin/classes?term=current&per_page=100&page={p}", AdminWorkspaceJsonContext.Default.ListEnvelopeClassItemDto, ct));
            }

            foreach (var page in await Task.WhenAll(tasks))
            {
                if (!page.IsSuccess || page.Data?.Data is null)
                {
                    return ApiResult<List<ClassItemDto>>.Failure(page.ErrorMessage ?? "Could not load all classes for this term.", status: page.StatusCode);
                }
                if (page.Data.Meta?.TermScope != "current")
                {
                    return ApiResult<List<ClassItemDto>>.Failure("The server did not apply the class term filter.", status: System.Net.HttpStatusCode.NotImplemented);
                }
                combined.AddRange(page.Data.Data.Where(item => seen.Add(item.Id)));
            }
        }

        return ApiResult<List<ClassItemDto>>.Success(combined);
    }

    public async Task<ApiResult<ClassFormOptionsDto>> GetClassFormOptionsAsync(
        bool forceRefresh = false,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                return ApiResult<ClassFormOptionsDto>.Success(_previewFormOptions ?? ClassFormOptionsDto.Empty);
            }
        }

        var cacheKey = ScopeKey;
        if (!forceRefresh && FormOptionsCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<ClassFormOptionsDto>.Success(cached.Data);
        }

        var res = await SendGetAsync(
            "/api/v1/admin/records/classes-form-options",
            ClassManagementJsonContext.Default.ClassFormOptionsEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is { } options)
        {
            FormOptionsCache[cacheKey] = (options, DateTimeOffset.UtcNow.Add(FormOptionsTtl));
            return ApiResult<ClassFormOptionsDto>.Success(options);
        }

        return ApiResult<ClassFormOptionsDto>.Success(ClassFormOptionsDto.Empty);
    }

    // ───────────────────────────────────────────────────────────────────────
    // Pure Enricher & Live Conflict Engine (Testable Without Network)
    // ───────────────────────────────────────────────────────────────────────

    public static ClassesWorkspaceSnapshot BuildWorkspaceSnapshot(
        IReadOnlyList<ClassItemDto> classes,
        IReadOnlyList<ClassRoomDto> rooms,
        IReadOnlyList<CampusScheduleSlotDto> campusSchedules,
        IReadOnlyList<FacultyItemDto> faculty,
        ClassFormOptionsDto? formOptions = null)
    {
        var roomById = rooms
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var roomByName = rooms
            .Where(r => !string.IsNullOrWhiteSpace(r.Name))
            .GroupBy(r => r.Name.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var schedulesByClass = campusSchedules
            .Where(s => !string.IsNullOrWhiteSpace(s.ClassId))
            .GroupBy(s => s.ClassId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        // Compute pairwise Room & Faculty conflicts across active campus slots using
        // day-bucketed start-time sweep (O(N log N) instead of O(N^2) across all days).
        var roomConflictSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var facultyConflictSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var classConflictReasons = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        var slotsByDay = campusSchedules
            .Where(s => s.IsActiveSlot)
            .Select(s => (
                Slot: s,
                Day: ScheduleConflictEngine.NormalizeDay(s.Day),
                StartMin: ScheduleConflictEngine.ParseTimeToMinutes(s.StartTime24 ?? s.StartTime),
                EndMin: ScheduleConflictEngine.ParseTimeToMinutes(s.EndTime24 ?? s.EndTime)))
            .Where(x => !string.IsNullOrEmpty(x.Day) && x.StartMin >= 0 && x.EndMin > x.StartMin)
            .GroupBy(x => x.Day, StringComparer.OrdinalIgnoreCase);

        foreach (var dayGroup in slotsByDay)
        {
            var daySlots = dayGroup.OrderBy(x => x.StartMin).ThenBy(x => x.EndMin).ToList();
            for (var i = 0; i < daySlots.Count; i++)
            {
                var a = daySlots[i];
                for (var j = i + 1; j < daySlots.Count; j++)
                {
                    var b = daySlots[j];
                    if (b.StartMin >= a.EndMin) break;
                    if (string.Equals(a.Slot.ClassId, b.Slot.ClassId, StringComparison.OrdinalIgnoreCase)) continue;

                    // Room double-booking check (only non-online slots with same room)
                    if (!a.Slot.IsOnline && !b.Slot.IsOnline && SameRoom(a.Slot, b.Slot))
                    {
                        roomConflictSlots.Add(a.Slot.Id);
                        roomConflictSlots.Add(b.Slot.Id);
                        AddReason(classConflictReasons, a.Slot.ClassId,
                            $"Room clash ({a.Slot.RoomName}) with {b.Slot.SubjectCode} Sec {b.Slot.Section} ({a.Day[..3]} {a.Slot.TimeRange})");
                        AddReason(classConflictReasons, b.Slot.ClassId,
                            $"Room clash ({b.Slot.RoomName}) with {a.Slot.SubjectCode} Sec {a.Slot.Section} ({a.Day[..3]} {b.Slot.TimeRange})");
                    }

                    // Faculty double-booking check
                    if (SameFaculty(a.Slot, b.Slot))
                    {
                        facultyConflictSlots.Add(a.Slot.Id);
                        facultyConflictSlots.Add(b.Slot.Id);
                        AddReason(classConflictReasons, a.Slot.ClassId,
                            $"Faculty clash ({a.Slot.FacultyName}) with {b.Slot.SubjectCode} Sec {b.Slot.Section} ({a.Day[..3]})");
                        AddReason(classConflictReasons, b.Slot.ClassId,
                            $"Faculty clash ({b.Slot.FacultyName}) with {a.Slot.SubjectCode} Sec {a.Slot.Section} ({a.Day[..3]})");
                    }
                }
            }
        }

        var enriched = new List<EnrichedClassRow>(classes.Count);
        int collegeCount = 0, shsCount = 0, totalStudents = 0, totalCapacity = 0;
        int needsFaculty = 0, noSchedule = 0, overCap = 0, conflicts = 0;

        foreach (var cls in classes)
        {
            schedulesByClass.TryGetValue(cls.Id, out var classSlots);
            classSlots ??= [];

            var classification = InferClassification(cls);
            if (classification == "shs") shsCount++; else collegeCount++;

            var isUnassignedFaculty = IsMissingValue(cls.FacultyName);
            var isUnscheduled = classSlots.Count == 0 && (IsMissingValue(cls.ScheduleSummary) ||
                cls.ScheduleSummary.Contains("TBA", StringComparison.OrdinalIgnoreCase));
            var isOverCapacity = cls.Capacity > 0 && cls.EnrolledCount > cls.Capacity;
            var isFull = cls.Capacity > 0 && cls.EnrolledCount >= cls.Capacity;

            // Delivery mode
            string deliveryMode;
            bool isOnline;
            if (classSlots.Count > 0)
            {
                var onlineCount = classSlots.Count(s => s.IsOnline);
                if (onlineCount == classSlots.Count)
                {
                    deliveryMode = "Online";
                    isOnline = true;
                }
                else if (onlineCount > 0)
                {
                    deliveryMode = "Hybrid";
                    isOnline = false;
                }
                else
                {
                    deliveryMode = "Face to Face";
                    isOnline = false;
                }
            }
            else if ((cls.RoomName ?? string.Empty).Contains("online", StringComparison.OrdinalIgnoreCase))
            {
                deliveryMode = "Online";
                isOnline = true;
            }
            else
            {
                deliveryMode = "Face to Face";
                isOnline = false;
            }

            // Room metadata & overcrowding
            ClassRoomDto? primaryRoom = null;
            var firstPhysicalSlot = classSlots.FirstOrDefault(s => !s.IsOnline && !string.IsNullOrWhiteSpace(s.RoomId));
            if (firstPhysicalSlot is not null && roomById.TryGetValue(firstPhysicalSlot.RoomId!, out var rById))
            {
                primaryRoom = rById;
            }
            else if (!IsMissingValue(cls.RoomName) && roomByName.TryGetValue(cls.RoomName!.Trim(), out var rByName))
            {
                primaryRoom = rByName;
            }

            int? primaryRoomId = primaryRoom is not null && int.TryParse(primaryRoom.Id, out var rid) ? rid : null;
            int? primaryRoomCap = primaryRoom is { Capacity: > 0 } ? primaryRoom.Capacity : null;
            var isRoomOvercrowded = !isOnline && primaryRoomCap.HasValue && cls.EnrolledCount > primaryRoomCap.Value;

            // Weekly scheduled hours
            var totalMinutes = 0;
            foreach (var slot in classSlots)
            {
                var sm = ScheduleConflictEngine.ParseTimeToMinutes(slot.StartTime24 ?? slot.StartTime);
                var em = ScheduleConflictEngine.ParseTimeToMinutes(slot.EndTime24 ?? slot.EndTime);
                if (sm >= 0 && em > sm) totalMinutes += em - sm;
            }
            var scheduledHours = Math.Round(totalMinutes / 60.0, 1);

            var hasRoomConflict = classSlots.Any(s => roomConflictSlots.Contains(s.Id));
            var hasFacultyConflict = classSlots.Any(s => facultyConflictSlots.Contains(s.Id));

            var reasons = classConflictReasons.TryGetValue(cls.Id, out var set) ? set.ToList() : new List<string>();
            if (isRoomOvercrowded)
            {
                reasons.Add($"Room overcrowded: {cls.EnrolledCount} students in {primaryRoom?.Name ?? "Room"} ({primaryRoomCap} cap)");
            }
            var conflictSummary = reasons.Count > 0 ? string.Join(" · ", reasons.Take(3)) : null;

            var chips = BuildCompactScheduleChips(classSlots, roomConflictSlots, facultyConflictSlots, isRoomOvercrowded);
            var recordTitle = $"{cls.SubjectCode} — Sec {cls.Section}";

            var row = new EnrichedClassRow(
                Base: cls,
                RecordTitle: recordTitle,
                Classification: classification,
                DeliveryMode: deliveryMode,
                IsOnline: isOnline,
                NeedsFaculty: isUnassignedFaculty,
                NeedsSchedule: isUnscheduled,
                IsOverCapacity: isOverCapacity,
                IsFull: isFull,
                HasRoomConflict: hasRoomConflict,
                HasFacultyConflict: hasFacultyConflict,
                IsRoomOvercrowded: isRoomOvercrowded,
                PrimaryRoomId: primaryRoomId,
                PrimaryRoomCapacity: primaryRoomCap,
                PrimaryBuilding: primaryRoom?.Building,
                ScheduledHours: scheduledHours,
                ConflictSummary: conflictSummary,
                WaitlistCount: 0,
                Schedules: classSlots,
                ScheduleChips: chips);

            enriched.Add(row);

            totalStudents += cls.EnrolledCount;
            totalCapacity += cls.Capacity;
            if (isUnassignedFaculty) needsFaculty++;
            if (isUnscheduled) noSchedule++;
            if (isOverCapacity) overCap++;
            if (row.HasAnyConflict) conflicts++;
        }

        return new ClassesWorkspaceSnapshot(
            Classes: enriched,
            Rooms: rooms.ToList(),
            CampusSchedules: campusSchedules.ToList(),
            Faculty: faculty.ToList(),
            TotalClasses: enriched.Count,
            CollegeCount: collegeCount,
            ShsCount: shsCount,
            TotalEnrolled: totalStudents,
            TotalCapacity: totalCapacity,
            NeedsFacultyCount: needsFaculty,
            NoScheduleCount: noSchedule,
            OverCapacityCount: overCap,
            ConflictCount: conflicts,
            WaitlistedTotal: 0,
            FormOptions: formOptions);
    }

    public static List<ClassScheduleChip> BuildCompactScheduleChips(
        IReadOnlyList<CampusScheduleSlotDto> slots,
        HashSet<string>? roomConflicts = null,
        HashSet<string>? facultyConflicts = null,
        bool isRoomOvercrowded = false)
    {
        if (slots.Count == 0) return [];

        var grouped = new Dictionary<string, (List<string> Days, string TimeLabel, string? RoomLabel, bool IsOnline, bool HasConflict)>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in slots)
        {
            var day = ScheduleConflictEngine.NormalizeDay(s.Day);
            if (string.IsNullOrWhiteSpace(day)) day = s.Day;
            var start = !string.IsNullOrWhiteSpace(s.StartTime24) ? s.StartTime24[..Math.Min(5, s.StartTime24.Length)] : (s.StartTime ?? "TBA");
            var end = !string.IsNullOrWhiteSpace(s.EndTime24) ? s.EndTime24[..Math.Min(5, s.EndTime24.Length)] : (s.EndTime ?? string.Empty);
            var timeLabel = string.IsNullOrWhiteSpace(end) ? start : $"{start}–{end}";
            var roomLabel = s.IsOnline ? "Online" : (IsMissingValue(s.RoomName) ? null : s.RoomName);
            var key = $"{timeLabel}|{roomLabel ?? string.Empty}|{(s.IsOnline ? "1" : "0")}";
            var slotConflict = (roomConflicts?.Contains(s.Id) ?? false) || (facultyConflicts?.Contains(s.Id) ?? false);

            if (grouped.TryGetValue(key, out var existing))
            {
                if (!existing.Days.Contains(day, StringComparer.OrdinalIgnoreCase))
                {
                    existing.Days.Add(day);
                }
                grouped[key] = (existing.Days, existing.TimeLabel, existing.RoomLabel, existing.IsOnline, existing.HasConflict || slotConflict);
            }
            else
            {
                grouped[key] = ([day], timeLabel, roomLabel, s.IsOnline, slotConflict);
            }
        }

        return grouped.Select(kvp =>
        {
            var g = kvp.Value;
            var sortedDays = g.Days.OrderBy(d => DayOrderMap.TryGetValue(d, out var ord) ? ord : 9).ToList();
            var daysLabel = sortedDays.Count == 1
                ? (sortedDays[0].Length >= 3 ? sortedDays[0][..3] : sortedDays[0])
                : string.Concat(sortedDays.Select(d => DayShortMap.TryGetValue(d, out var code) ? code : d[..Math.Min(2, d.Length)]));

            return new ClassScheduleChip(
                Key: kvp.Key,
                DaysLabel: daysLabel,
                TimeLabel: g.TimeLabel,
                RoomLabel: g.RoomLabel,
                IsOnline: g.IsOnline,
                HasConflict: g.HasConflict,
                IsOvercrowded: !g.IsOnline && isRoomOvercrowded);
        }).ToList();
    }

    private static bool SameRoom(CampusScheduleSlotDto a, CampusScheduleSlotDto b)
    {
        if (!string.IsNullOrWhiteSpace(a.RoomId) && !string.IsNullOrWhiteSpace(b.RoomId))
        {
            return string.Equals(a.RoomId, b.RoomId, StringComparison.OrdinalIgnoreCase);
        }
        return !IsMissingValue(a.RoomName)
            && !IsMissingValue(b.RoomName)
            && string.Equals(a.RoomName!.Trim(), b.RoomName!.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameFaculty(CampusScheduleSlotDto a, CampusScheduleSlotDto b)
    {
        if (!string.IsNullOrWhiteSpace(a.FacultyId) && !string.IsNullOrWhiteSpace(b.FacultyId))
        {
            return string.Equals(a.FacultyId, b.FacultyId, StringComparison.OrdinalIgnoreCase);
        }
        return !IsMissingValue(a.FacultyName)
            && !IsMissingValue(b.FacultyName)
            && string.Equals(a.FacultyName!.Trim(), b.FacultyName!.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void AddReason(Dictionary<string, HashSet<string>> map, string classId, string reason)
    {
        if (!map.TryGetValue(classId, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            map[classId] = set;
        }
        set.Add(reason);
    }

    public static bool IsMissingValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var v = value.Trim();
        return v.Equals("TBA", StringComparison.OrdinalIgnoreCase)
            || v.Equals("Unassigned", StringComparison.OrdinalIgnoreCase)
            || v.Equals("N/A", StringComparison.OrdinalIgnoreCase)
            || v == "—";
    }

    private static string InferClassification(ClassItemDto cls)
    {
        if (!string.IsNullOrWhiteSpace(cls.Classification))
        {
            return string.Equals(cls.Classification.Trim(), "shs", StringComparison.OrdinalIgnoreCase)
                ? "shs"
                : "college";
        }
        var probe = $"{cls.Section} {cls.SubjectCode} {cls.SubjectTitle}";
        if (probe.Contains("SHS", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("Grade 11", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("Grade 12", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("G11", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("G12", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("HUMSS", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("STEM", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("ABM", StringComparison.OrdinalIgnoreCase)
            || probe.Contains("TVL", StringComparison.OrdinalIgnoreCase))
        {
            return "shs";
        }
        return "college";
    }

    // ───────────────────────────────────────────────────────────────────────
    // 2. Class Roster & Dossier Loading
    // ───────────────────────────────────────────────────────────────────────

    public async Task<ApiResult<List<ClassEnrollmentResourceDto>>> GetClassEnrollmentsAsync(
        int classId,
        bool forceRefresh = false,
        CancellationToken ct = default,
        bool requireCompleteRoster = false)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var list = _previewEnrollments!.TryGetValue(classId, out var rows) ? rows.ToList() : [];
                return ApiResult<List<ClassEnrollmentResourceDto>>.Success(list);
            }
        }

        var cacheKey = $"{ScopeKey}|{classId}";
        if (!forceRefresh && !requireCompleteRoster
            && EnrollmentsCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return ApiResult<List<ClassEnrollmentResourceDto>>.Success(cached.Data);
        }

        var res = await SendGetAsync(
            $"/api/class-enrollments/class/{classId}?per_page=100",
            ClassManagementJsonContext.Default.ClassEnrollmentCollectionEnvelope,
            ct);

        if (res.IsSuccess)
        {
            var list = res.Data?.Data?.ToList() ?? [];
            var meta = res.Data?.Meta;
            const string incomplete = "The full class roster could not be loaded. Refresh and try again.";

            if (requireCompleteRoster && (res.Data?.Data is null || meta is null || meta.CurrentPage != 1 || meta.LastPage < 1))
                return ApiResult<List<ClassEnrollmentResourceDto>>.Failure(incomplete);

            // Laravel's roster resource includes last_page, but does not include has_more.
            // Only cache after every page succeeds.
            for (var page = 2; meta is not null && page <= meta.LastPage; page++)
            {
                var next = await SendGetAsync(
                    $"/api/class-enrollments/class/{classId}?per_page=100&page={page}",
                    ClassManagementJsonContext.Default.ClassEnrollmentCollectionEnvelope,
                    ct);
                if (!next.IsSuccess || next.Data?.Data is not { } pageRows || next.Data.Meta?.CurrentPage != page)
                    return ApiResult<List<ClassEnrollmentResourceDto>>.Failure(next.ErrorMessage ?? incomplete, status: next.StatusCode);
                list.AddRange(pageRows);
            }

            if (requireCompleteRoster && (list.Count != meta!.Total
                || list.Any(row => row.ClassId != classId) || list.Select(row => row.Id).Distinct().Count() != list.Count))
                return ApiResult<List<ClassEnrollmentResourceDto>>.Failure(incomplete);

            EnrollmentsCache[cacheKey] = (list, DateTimeOffset.UtcNow.Add(EnrollmentsTtl));
            return ApiResult<List<ClassEnrollmentResourceDto>>.Success(list);
        }

        if (requireCompleteRoster)
            return ApiResult<List<ClassEnrollmentResourceDto>>.Failure(res.ErrorMessage ?? "Could not load the complete class roster.", status: res.StatusCode);

        // Graceful fallback to /api/v1/admin/records/classes/{classId} roster if /api/class-enrollments is restricted
        var detailRes = await SendGetAsync(
            $"/api/v1/admin/records/classes/{classId}",
            AdminWorkspaceJsonContext.Default.ClassDetailEnvelope,
            ct);
        if (detailRes.IsSuccess && detailRes.Data?.Data?.Roster is { } fallbackRoster)
        {
            var mapped = fallbackRoster.Select((r, idx) => new ClassEnrollmentResourceDto(
                Id: -(idx + 1),
                ClassId: classId,
                StudentId: int.TryParse(r.Id, out var sid) ? sid : 0,
                Status: JsonSerializer.SerializeToElement(r.Status ?? "enrolled", ClassManagementJsonContext.Default.String),
                Student: new ClassEnrollmentResourceStudentDto(
                    Id: JsonSerializer.SerializeToElement(r.Id, ClassManagementJsonContext.Default.String),
                    StudentId: JsonSerializer.SerializeToElement(r.StudentId, ClassManagementJsonContext.Default.String),
                    FullName: r.FullName))).ToList();
            return ApiResult<List<ClassEnrollmentResourceDto>>.Success(mapped);
        }

        return ApiResult<List<ClassEnrollmentResourceDto>>.Failure(res.ErrorMessage ?? "Could not load class roster.", status: res.StatusCode);
    }

    public async Task<ApiResult<ClassDossierBundle>> GetClassDossierAsync(
        int classId,
        bool forceRefresh = false,
        CancellationToken ct = default,
        bool forceRefreshWorkspace = false)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var snap = BuildWorkspaceSnapshot(_previewClasses!, _previewRooms!, _previewSchedules!, _previewFaculty!, _previewFormOptions);
                var row = snap.Classes.FirstOrDefault(c => c.NumericId == classId) ?? snap.Classes.First();
                var pEnrollments = _previewEnrollments!.TryGetValue(row.NumericId, out var er) ? er.ToList() : [];
                var pPosts = _previewPosts!.TryGetValue(row.NumericId, out var pr) ? pr.ToList() : [];
                var pAudit = _previewAuditHistory is not null && _previewAuditHistory.TryGetValue(row.NumericId, out var ar)
                    ? ar.ToList()
                    : [];
                var pDetail = new ClassDetailDto(
                    Id: row.Id,
                    SubjectCode: row.SubjectCode,
                    SubjectTitle: row.SubjectTitle,
                    Section: row.Section,
                    SchoolYear: _session.Context?.SchoolYearString ?? "2025 - 2026",
                    Semester: _session.Context?.Semester ?? 1,
                    DeliveryMode: row.DeliveryMode,
                    FacultyName: row.FacultyName,
                    FacultyEmail: _previewFaculty!.FirstOrDefault(f => f.FullName == row.FacultyName)?.Email,
                    RoomName: row.RoomName,
                    Building: row.PrimaryBuilding ?? "Main Academic Wing",
                    EnrolledCount: pEnrollments.Count(e => e.IsActive),
                    Capacity: row.Capacity,
                    FillPercent: (int)Math.Round(row.FillPercent),
                    ScheduleSummary: row.Base.ScheduleSummary,
                    FacultyId: row.Base.FacultyId,
                    RoomId: row.Base.RoomId,
                    DeliveryModeRaw: row.Base.DeliveryModeRaw,
                    Classification: row.Base.Classification ?? row.Classification,
                    AcademicYear: row.Base.AcademicYear,
                    GradeLevel: row.Base.GradeLevel,
                    CourseCodes: row.Base.CourseCodes,
                    SubjectId: row.Base.SubjectId,
                    SubjectIds: row.Base.SubjectIds,
                    ShsTrackId: row.Base.ShsTrackId,
                    ShsStrandId: row.Base.ShsStrandId,
                    AssociatedCourses: row.Base.AssociatedCourses,
                    ScheduleAuditHistory: pAudit);
                var pSiblings = snap.Classes.Where(c => string.Equals(c.SubjectCode, row.SubjectCode, StringComparison.OrdinalIgnoreCase)).ToList();
                var pStats = ComputeLocalGradeStatistics(row.NumericId, row.Section, pEnrollments);

                return ApiResult<ClassDossierBundle>.Success(new ClassDossierBundle(
                    Detail: pDetail,
                    Enrollments: pEnrollments,
                    Schedules: row.Schedules,
                    Posts: pPosts,
                    GradeStats: pStats,
                    ReleaseStatus: null,
                    SiblingSections: pSiblings,
                    AvailableRooms: snap.Rooms,
                    AllCampusSchedules: snap.CampusSchedules,
                    HasConflict: row.HasAnyConflict,
                    ConflictSummary: row.ConflictSummary,
                    ScheduledHours: row.ScheduledHours,
                    AvailableFaculty: snap.Faculty,
                    FormOptions: snap.FormOptions));
            }
        }

        var detailTask = SendGetAsync($"/api/v1/admin/records/classes/{classId}", AdminWorkspaceJsonContext.Default.ClassDetailEnvelope, ct);
        var enrollmentsTask = GetClassEnrollmentsAsync(classId, forceRefresh, ct);
        var postsTask = SendGetAsync($"/api/class-posts/class/{classId}?per_page=50", ClassManagementJsonContext.Default.ClassPostCollectionEnvelope, ct);
        var statsTask = SendGetAsync($"/api/class-enrollments/class/{classId}/statistics", ClassManagementJsonContext.Default.ClassGradeStatisticsEnvelope, ct);
        var releaseTask = SendGetAsync(ClassGradePublication.StatusPath(classId), ClassManagementJsonContext.Default.ClassGradeReleaseStatusEnvelope, ct);
        var workspaceTask = GetWorkspaceSnapshotAsync(forceRefresh: forceRefreshWorkspace, ct: ct);

        await Task.WhenAll(detailTask, enrollmentsTask, postsTask, statsTask, releaseTask, workspaceTask).ConfigureAwait(false);

        var detailRes = await detailTask;
        var enrollmentsRes = await enrollmentsTask;
        var postsRes = await postsTask;
        var statsRes = await statsTask;
        var releaseRes = await releaseTask;
        var workspaceRes = await workspaceTask;

        var snapData = workspaceRes.IsSuccess ? workspaceRes.Data : null;
        var enrichedRow = snapData?.Classes.FirstOrDefault(c => c.NumericId == classId);

        ClassDetailDto? detail = detailRes.IsSuccess ? detailRes.Data?.Data : null;
        if (detail is null && enrichedRow is not null)
        {
            detail = new ClassDetailDto(
                Id: enrichedRow.Id,
                SubjectCode: enrichedRow.SubjectCode,
                SubjectTitle: enrichedRow.SubjectTitle,
                Section: enrichedRow.Section,
                SchoolYear: _session.Context?.SchoolYearString,
                Semester: _session.Context?.Semester ?? 1,
                DeliveryMode: enrichedRow.DeliveryMode,
                FacultyName: enrichedRow.FacultyName,
                RoomName: enrichedRow.RoomName,
                Building: enrichedRow.PrimaryBuilding,
                EnrolledCount: enrichedRow.EnrolledCount,
                Capacity: enrichedRow.Capacity,
                FillPercent: (int)Math.Round(enrichedRow.FillPercent),
                ScheduleSummary: enrichedRow.Base.ScheduleSummary);
        }

        if (detail is null)
        {
            return ApiResult<ClassDossierBundle>.Failure(detailRes.ErrorMessage ?? "Class not found.", status: detailRes.StatusCode);
        }

        var enrollments = enrollmentsRes.IsSuccess && enrollmentsRes.Data is not null ? enrollmentsRes.Data : [];
        var posts = postsRes.IsSuccess && postsRes.Data?.Data is not null ? postsRes.Data.Data : [];
        var stats = (statsRes.IsSuccess && statsRes.Data?.Data is not null)
            ? statsRes.Data.Data
            : ComputeLocalGradeStatistics(classId, detail.Section, enrollments);

        var releaseItem = releaseRes.IsSuccess
            ? ClassGradePublication.Validate(classId, releaseRes.Data?.Data)
            : null;

        var schedules = ClassDossierSchedule.ResolveSlots(detail, enrichedRow?.Schedules);
        var availableRooms = snapData?.Rooms ?? [];
        var campusSchedules = snapData?.CampusSchedules ?? [];

        // Fetch complete per-room schedules for every physical room assigned to this class so large
        // campuses (>400 total schedule rows) never truncate sibling bookings in the current room(s).
        var referencedRoomIds = ClassDossierRoomTimetable.ResolveReferencedRoomIds(detail, schedules, availableRooms);
        if (referencedRoomIds.Count > 0)
        {
            var freshRoomSlots = await FetchRoomSchedulesForRoomsAsync(referencedRoomIds.Take(6), ct).ConfigureAwait(false);
            if (freshRoomSlots.Count > 0)
            {
                campusSchedules = ClassDossierRoomTimetable.MergeCampusSchedules(campusSchedules, freshRoomSlots);
            }
        }

        var siblings = snapData?.Classes
            .Where(c => string.Equals(c.SubjectCode, detail.SubjectCode, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Section, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];

        return ApiResult<ClassDossierBundle>.Success(new ClassDossierBundle(
            Detail: detail,
            Enrollments: enrollments,
            Schedules: schedules,
            Posts: posts,
            GradeStats: stats,
            ReleaseStatus: releaseItem,
            SiblingSections: siblings,
            AvailableRooms: availableRooms,
            AllCampusSchedules: campusSchedules,
            HasConflict: enrichedRow?.HasAnyConflict ?? false,
            ConflictSummary: enrichedRow?.ConflictSummary,
            ScheduledHours: ClassDossierSchedule.WeeklyHours(schedules),
            AvailableFaculty: snapData?.Faculty ?? [],
            FormOptions: snapData?.FormOptions ?? ClassFormOptionsDto.Empty));
    }

    private async Task<List<CampusScheduleSlotDto>> FetchRoomSchedulesForRoomsAsync(
        IEnumerable<string> roomIds,
        CancellationToken ct)
    {
        var tasks = roomIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(id => SendGetAsync(
                $"/api/v1/admin/records/room-schedules?term=current&room_id={Uri.EscapeDataString(id)}",
                ClassManagementJsonContext.Default.RoomSchedulesEnvelope,
                ct))
            .ToList();

        if (tasks.Count == 0) return [];

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var collected = new List<CampusScheduleSlotDto>();
        foreach (var res in results)
        {
            if (res.IsSuccess && res.Data?.Data is { TermScope: "current", Schedules: { Count: > 0 } rows })
            {
                collected.AddRange(rows);
            }
        }

        return collected;
    }

    public static ClassGradeStatisticsDto? ComputeLocalGradeStatistics(
        int classId,
        string? section,
        IReadOnlyList<ClassEnrollmentResourceDto> enrollments)
    {
        var averages = enrollments
            .Where(e => e.IsActive && e.TotalAverage.HasValue)
            .Select(e => e.TotalAverage!.Value)
            .OrderBy(v => v)
            .ToList();

        if (averages.Count == 0) return null;

        var median = averages.Count % 2 == 1
            ? averages[averages.Count / 2]
            : Math.Round((averages[(averages.Count / 2) - 1] + averages[averages.Count / 2]) / 2.0, 2);

        // Support both 1.0–5.0 Philippine GPA scale and 0–100 percentage scale gracefully
        var isPercentScale = averages.Max() > 5.0;
        var passingCount = isPercentScale
            ? averages.Count(v => v >= 75.0)
            : averages.Count(v => v <= 3.0 && v >= 1.0);

        var dist = isPercentScale
            ? new Dictionary<string, int>
            {
                ["93–100 (Excellent)"] = averages.Count(v => v >= 93),
                ["85–92 (Very Good)"] = averages.Count(v => v >= 85 && v < 93),
                ["77–84 (Good)"] = averages.Count(v => v >= 77 && v < 85),
                ["75–76 (Passing)"] = averages.Count(v => v >= 75 && v < 77),
                ["Below 75 (Failing)"] = averages.Count(v => v < 75),
            }
            : new Dictionary<string, int>
            {
                ["1.00–1.50 (Superior)"] = averages.Count(v => v >= 1.0 && v <= 1.5),
                ["1.51–2.00 (Very Good)"] = averages.Count(v => v > 1.5 && v <= 2.0),
                ["2.01–2.50 (Good)"] = averages.Count(v => v > 2.0 && v <= 2.5),
                ["2.51–3.00 (Passing)"] = averages.Count(v => v > 2.5 && v <= 3.0),
                ["Above 3.00 (Failing)"] = averages.Count(v => v > 3.0),
            };

        return new ClassGradeStatisticsDto(
            ClassId: classId,
            ClassSection: section,
            TotalStudents: averages.Count,
            HighestGrade: isPercentScale ? averages.Max() : averages.Min(),
            LowestGrade: isPercentScale ? averages.Min() : averages.Max(),
            AverageGrade: Math.Round(averages.Average(), 2),
            MedianGrade: median,
            PassingRate: Math.Round((double)passingCount / averages.Count * 100.0, 1),
            GradeDistribution: dist);
    }

    // ───────────────────────────────────────────────────────────────────────
    // 3. Roster Comparison (ClassCompareDialog Parity)
    // ───────────────────────────────────────────────────────────────────────

    public async Task<ApiResult<ClassComparisonResult>> CompareClassesAsync(
        EnrichedClassRow classA,
        EnrichedClassRow classB,
        CancellationToken ct = default)
    {
        var taskA = GetClassEnrollmentsAsync(classA.NumericId, forceRefresh: false, ct: ct);
        var taskB = GetClassEnrollmentsAsync(classB.NumericId, forceRefresh: false, ct: ct);
        await Task.WhenAll(taskA, taskB);

        var resA = await taskA;
        var resB = await taskB;
        if (!resA.IsSuccess) return ApiResult<ClassComparisonResult>.Failure(resA.ErrorMessage ?? "Could not load Class A roster.");
        if (!resB.IsSuccess) return ApiResult<ClassComparisonResult>.Failure(resB.ErrorMessage ?? "Could not load Class B roster.");

        return ApiResult<ClassComparisonResult>.Success(
            ComputeComparison(classA, resA.Data ?? [], classB, resB.Data ?? []));
    }

    public static ClassComparisonResult ComputeComparison(
        EnrichedClassRow classA,
        IReadOnlyList<ClassEnrollmentResourceDto> rosterA,
        EnrichedClassRow classB,
        IReadOnlyList<ClassEnrollmentResourceDto> rosterB)
    {
        var activeA = rosterA.Where(e => e.IsActive).GroupBy(e => e.StudentId).Select(g => g.First()).ToList();
        var activeB = rosterB.Where(e => e.IsActive).GroupBy(e => e.StudentId).Select(g => g.First()).ToList();

        var idsB = new HashSet<int>(activeB.Select(e => e.StudentId));
        var idsA = new HashSet<int>(activeA.Select(e => e.StudentId));

        var inBoth = activeA.Where(e => idsB.Contains(e.StudentId)).OrderBy(e => e.StudentName, StringComparer.OrdinalIgnoreCase).ToList();
        var onlyA = activeA.Where(e => !idsB.Contains(e.StudentId)).OrderBy(e => e.StudentName, StringComparer.OrdinalIgnoreCase).ToList();
        var onlyB = activeB.Where(e => !idsA.Contains(e.StudentId)).OrderBy(e => e.StudentName, StringComparer.OrdinalIgnoreCase).ToList();

        var allA = new List<ClassEnrollmentResourceDto>(inBoth.Count + onlyA.Count);
        allA.AddRange(inBoth);
        allA.AddRange(onlyA);

        var allB = new List<ClassEnrollmentResourceDto>(inBoth.Count + onlyB.Count);
        allB.AddRange(inBoth);
        allB.AddRange(onlyB);

        return new ClassComparisonResult(classA, classB, inBoth, onlyA, onlyB, allA, allB);
    }

    // ───────────────────────────────────────────────────────────────────────
    // 4. Roster & Student Enrollment Mutations (/api/class-enrollments/*)
    // ───────────────────────────────────────────────────────────────────────

    public async Task<ApiResult<List<StudentItemDto>>> SearchStudentsAsync(string query, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var previewList = GetPreviewStudentsList().Where(s =>
                string.IsNullOrWhiteSpace(query)
                || s.FullName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.StudentId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.Program.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            return ApiResult<List<StudentItemDto>>.Success(previewList);
        }

        var encoded = Uri.EscapeDataString((query ?? string.Empty).Trim());
        var res = await SendGetAsync(
            $"/api/v1/admin/students?q={encoded}&per_page=25",
            AdminWorkspaceJsonContext.Default.ListEnvelopeStudentItemDto,
            ct);
        return res.IsSuccess
            ? ApiResult<List<StudentItemDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<StudentItemDto>>.Failure(res.ErrorMessage ?? "Student search failed.", status: res.StatusCode);
    }

    public async Task<ApiResult<ClassEnrollmentResourceDto>> EnrollStudentAsync(
        int classId,
        int studentId,
        string? remarks = null,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (!_previewEnrollments!.TryGetValue(classId, out var list))
                {
                    list = [];
                    _previewEnrollments[classId] = list;
                }
                if (list.Any(e => e.StudentId == studentId && e.IsActive))
                {
                    return ApiResult<ClassEnrollmentResourceDto>.Failure("Student is already enrolled in this class.");
                }

                var stu = GetPreviewStudentsList().FirstOrDefault(s => int.TryParse(s.Id, out var id) && id == studentId);
                var created = new ClassEnrollmentResourceDto(
                    Id: ++_previewNextEnrollmentId,
                    ClassId: classId,
                    StudentId: studentId,
                    Status: JsonSerializer.SerializeToElement("enrolled", ClassManagementJsonContext.Default.String),
                    Remarks: remarks,
                    Student: new ClassEnrollmentResourceStudentDto(
                        Id: JsonSerializer.SerializeToElement(studentId, ClassManagementJsonContext.Default.Int32),
                        StudentId: JsonSerializer.SerializeToElement(stu?.StudentId ?? $"2025-{studentId:0000}", ClassManagementJsonContext.Default.String),
                        FullName: stu?.FullName ?? $"Student #{studentId}",
                        Email: stu?.Email));
                list.Add(created);
                SyncPreviewClassCounts();
                return ApiResult<ClassEnrollmentResourceDto>.Success(created);
            }
        }

        var body = new CreateClassEnrollmentRequest(classId, studentId, "enrolled", string.IsNullOrWhiteSpace(remarks) ? null : remarks.Trim());
        var res = await SendJsonAsync(
            HttpMethod.Post,
            "/api/class-enrollments",
            body,
            ClassManagementJsonContext.Default.CreateClassEnrollmentRequest,
            ClassManagementJsonContext.Default.SingleClassEnrollmentEnvelope,
            ct);

        if (res.IsSuccess)
        {
            InvalidateCaches(classId);
            return ApiResult<ClassEnrollmentResourceDto>.Success(res.Data?.Data!);
        }

        return ApiResult<ClassEnrollmentResourceDto>.Failure(res.ErrorMessage ?? "Could not enroll student.", status: res.StatusCode);
    }

    public async Task<ApiResult<ClassEnrollmentResourceDto>> UpdateEnrollmentAsync(
        int enrollmentId,
        int currentClassId,
        int? targetClassId = null,
        string? status = null,
        string? remarks = null,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (_previewEnrollments!.TryGetValue(currentClassId, out var list))
                {
                    var idx = list.FindIndex(e => e.Id == enrollmentId);
                    if (idx >= 0)
                    {
                        var item = list[idx];
                        var updated = item with
                        {
                            ClassId = targetClassId ?? item.ClassId,
                            Status = status is not null
                                ? JsonSerializer.SerializeToElement(status, ClassManagementJsonContext.Default.String)
                                : item.Status,
                            Remarks = remarks ?? item.Remarks,
                        };
                        if (targetClassId.HasValue && targetClassId.Value != currentClassId)
                        {
                            list.RemoveAt(idx);
                            if (!_previewEnrollments.TryGetValue(targetClassId.Value, out var dest))
                            {
                                dest = [];
                                _previewEnrollments[targetClassId.Value] = dest;
                            }
                            dest.Add(updated);
                        }
                        else
                        {
                            list[idx] = updated;
                        }
                        SyncPreviewClassCounts();
                        return ApiResult<ClassEnrollmentResourceDto>.Success(updated);
                    }
                }
                return ApiResult<ClassEnrollmentResourceDto>.Failure("Enrollment not found.");
            }
        }

        var body = new UpdateClassEnrollmentRequest(targetClassId, status, remarks);
        var res = await SendJsonAsync(
            HttpMethod.Patch,
            $"/api/class-enrollments/{enrollmentId}",
            body,
            ClassManagementJsonContext.Default.UpdateClassEnrollmentRequest,
            ClassManagementJsonContext.Default.SingleClassEnrollmentEnvelope,
            ct);

        if (res.IsSuccess)
        {
            InvalidateCaches(currentClassId);
            if (targetClassId.HasValue) InvalidateCaches(targetClassId.Value);
            return ApiResult<ClassEnrollmentResourceDto>.Success(res.Data?.Data!);
        }

        return ApiResult<ClassEnrollmentResourceDto>.Failure(res.ErrorMessage ?? "Could not update enrollment.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> DropEnrollmentAsync(int enrollmentId, int classId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (_previewEnrollments!.TryGetValue(classId, out var list))
                {
                    var idx = list.FindIndex(e => e.Id == enrollmentId);
                    if (idx >= 0)
                    {
                        list[idx] = list[idx] with
                        {
                            Status = JsonSerializer.SerializeToElement("dropped", ClassManagementJsonContext.Default.String),
                            DeletedAt = DateTimeOffset.UtcNow.ToString("O"),
                        };
                        SyncPreviewClassCounts();
                    }
                }
                return ApiResult<string>.Success("Student dropped from class.");
            }
        }

        var res = await SendSimpleAsync(HttpMethod.Delete, $"/api/class-enrollments/{enrollmentId}", ct);
        if (res.IsSuccess) InvalidateCaches(classId);
        return res;
    }

    public async Task<ApiResult<string>> RestoreEnrollmentAsync(int enrollmentId, int classId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (_previewEnrollments!.TryGetValue(classId, out var list))
                {
                    var idx = list.FindIndex(e => e.Id == enrollmentId);
                    if (idx >= 0)
                    {
                        list[idx] = list[idx] with
                        {
                            Status = JsonSerializer.SerializeToElement("enrolled", ClassManagementJsonContext.Default.String),
                            DeletedAt = null,
                        };
                        SyncPreviewClassCounts();
                    }
                }
                return ApiResult<string>.Success("Enrollment restored.");
            }
        }

        var res = await SendSimpleAsync(HttpMethod.Post, $"/api/class-enrollments/{enrollmentId}/restore", ct);
        if (res.IsSuccess) InvalidateCaches(classId);
        return res;
    }

    // ───────────────────────────────────────────────────────────────────────
    // 5. Grade Entry, Governance & Publishing
    // ───────────────────────────────────────────────────────────────────────

    public async Task<ApiResult<ClassEnrollmentResourceDto>> UpdateGradesAsync(
        int enrollmentId,
        int classId,
        double? prelim,
        double? midterm,
        double? finals,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (_previewEnrollments!.TryGetValue(classId, out var list))
                {
                    var idx = list.FindIndex(e => e.Id == enrollmentId);
                    if (idx >= 0)
                    {
                        double? avg = (prelim.HasValue && midterm.HasValue && finals.HasValue)
                            ? Math.Round((prelim.Value + midterm.Value + finals.Value) / 3.0, 2)
                            : list[idx].TotalAverage;
                        var updated = list[idx] with
                        {
                            PrelimGrade = prelim,
                            MidtermGrade = midterm,
                            FinalsGrade = finals,
                            TotalAverage = avg,
                            IsPassing = avg.HasValue ? avg.Value >= 75 : null,
                            GradeOutcome = avg.HasValue ? (avg.Value >= 75 ? "pass" : "fail") : null,
                        };
                        list[idx] = updated;
                        return ApiResult<ClassEnrollmentResourceDto>.Success(updated);
                    }
                }
                return ApiResult<ClassEnrollmentResourceDto>.Failure("Enrollment not found.");
            }
        }

        var body = new UpdateClassEnrollmentGradesRequest(prelim, midterm, finals);
        var res = await SendJsonAsync(
            HttpMethod.Patch,
            $"/api/class-enrollments/{enrollmentId}/grades",
            body,
            ClassManagementJsonContext.Default.UpdateClassEnrollmentGradesRequest,
            ClassManagementJsonContext.Default.SingleClassEnrollmentEnvelope,
            ct);

        if (res.IsSuccess)
        {
            InvalidateCaches(classId);
            return ApiResult<ClassEnrollmentResourceDto>.Success(res.Data?.Data!);
        }

        return ApiResult<ClassEnrollmentResourceDto>.Failure(res.ErrorMessage ?? "Could not save grades.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> BulkUpdateGradesAsync(
        int classId,
        List<BulkGradeRowRequest> grades,
        CancellationToken ct = default)
    {
        if (grades.Count == 0) return ApiResult<string>.Success("No grade changes to save.");

        if (IsOfflinePreview)
        {
            foreach (var g in grades)
            {
                await UpdateGradesAsync(g.EnrollmentId, classId, g.PrelimGrade, g.MidtermGrade, g.FinalsGrade, ct);
            }
            return ApiResult<string>.Success($"Saved {grades.Count} grade record(s).");
        }

        var body = new BulkUpdateGradesRequest(grades);
        var res = await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/class-enrollments/class/{classId}/bulk-grades",
            body,
            ClassManagementJsonContext.Default.BulkUpdateGradesRequest,
            ct);
        if (res.IsSuccess) InvalidateCaches(classId);
        return res;
    }

    public async Task<ApiResult<string>> FinalizeGradesAsync(int enrollmentId, int classId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (_previewEnrollments!.TryGetValue(classId, out var list))
                {
                    var idx = list.FindIndex(e => e.Id == enrollmentId);
                    if (idx >= 0)
                    {
                        var row = list[idx];
                        if (!row.PrelimGrade.HasValue || !row.MidtermGrade.HasValue || !row.FinalsGrade.HasValue)
                        {
                            return ApiResult<string>.Failure("Enter prelim, midterm, and finals grades before finalizing.");
                        }
                        list[idx] = row with { IsGradesFinalized = true };
                    }
                }
                return ApiResult<string>.Success("Grades finalized.");
            }
        }

        var res = await SendSimpleAsync(HttpMethod.Post, $"/api/class-enrollments/{enrollmentId}/finalize", ct);
        if (res.IsSuccess) InvalidateCaches(classId);
        return res;
    }

    public async Task<ApiResult<string>> VerifyGradesAsync(int enrollmentId, int classId, string? notes = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (_previewEnrollments!.TryGetValue(classId, out var list))
                {
                    var idx = list.FindIndex(e => e.Id == enrollmentId);
                    if (idx >= 0)
                    {
                        if (list[idx].IsGradesFinalized != true)
                        {
                            return ApiResult<string>.Failure("Grades must be finalized before verification.");
                        }
                        list[idx] = list[idx] with
                        {
                            IsGradesVerified = true,
                            VerifiedAt = DateTimeOffset.Now.ToString("g"),
                            VerificationNotes = notes,
                        };
                    }
                }
                return ApiResult<string>.Success("Grades verified.");
            }
        }

        var res = await SendMutationAsync(
            HttpMethod.Post,
            $"/api/class-enrollments/{enrollmentId}/verify",
            new VerifyClassGradesRequest(string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()),
            ClassManagementJsonContext.Default.VerifyClassGradesRequest,
            ct);
        if (res.IsSuccess) InvalidateCaches(classId);
        return res;
    }

    public async Task<ApiResult<string>> PublishClassGradesAsync(int classId, string? reason = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success("Published class grades to student portals (Preview Mode).");
        }

        var res = await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/grade-releases/{classId}/publish",
            new PublishClassGradesRequest(true, string.IsNullOrWhiteSpace(reason) ? $"Published from {BrandConfig.AppName}" : reason.Trim()),
            ClassManagementJsonContext.Default.PublishClassGradesRequest,
            ct);
        if (res.IsSuccess) InvalidateCaches(classId);
        return res;
    }

    // ───────────────────────────────────────────────────────────────────────
    // 6. Schedule & Room Mutations (/api/v1/admin/records/schedules*)
    // ───────────────────────────────────────────────────────────────────────

    public async Task<ApiResult<CampusScheduleSlotDto>> AddScheduleSlotAsync(
        StoreClassScheduleRequest request,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var cls = _previewClasses!.FirstOrDefault(c => c.Id == request.ClassId.ToString());
                var room = request.RoomId.HasValue
                    ? _previewRooms!.FirstOrDefault(r => r.Id == request.RoomId.Value.ToString())
                    : null;
                var isOnline = (request.DeliveryMode ?? string.Empty).Contains("online", StringComparison.OrdinalIgnoreCase);
                var startMin = ScheduleConflictEngine.ParseTimeToMinutes(request.StartTime);
                var endMin = ScheduleConflictEngine.ParseTimeToMinutes(request.EndTime);
                var range = $"{ScheduleConflictEngine.FormatFullTime(startMin)} – {ScheduleConflictEngine.FormatFullTime(endMin)}";

                var slot = new CampusScheduleSlotDto(
                    Id: (++_previewNextScheduleId).ToString(),
                    ClassId: request.ClassId.ToString(),
                    RoomId: isOnline ? string.Empty : (room?.Id ?? string.Empty),
                    Day: request.DayOfWeek,
                    DayShort: request.DayOfWeek[..Math.Min(3, request.DayOfWeek.Length)],
                    StartTime: ScheduleConflictEngine.FormatFullTime(startMin),
                    EndTime: ScheduleConflictEngine.FormatFullTime(endMin),
                    StartTime24: request.StartTime,
                    EndTime24: request.EndTime,
                    TimeRange: range,
                    SubjectCode: cls?.SubjectCode ?? "CLASS",
                    SubjectTitle: cls?.SubjectTitle ?? "Class",
                    Section: cls?.Section ?? "A",
                    FacultyName: cls?.FacultyName ?? "TBA",
                    RoomName: isOnline ? "Online" : (room?.Name ?? "TBA"),
                    Building: isOnline ? string.Empty : (room?.Building ?? string.Empty),
                    DeliveryMode: isOnline ? "Online Synchronous" : "Face To Face",
                    DeliveryModeRaw: request.DeliveryMode ?? "face_to_face",
                    Status: request.Status ?? "published",
                    EnrolledCount: cls?.EnrolledCount ?? 0,
                    Capacity: cls?.Capacity ?? 40);

                _previewSchedules!.Add(slot);
                SyncPreviewScheduleSummaries();
                AppendPreviewAuditEntry(request.ClassId, "schedule", "created",
                    $"Class schedule for {slot.SubjectCode} - {slot.Section} ({slot.Day} {slot.TimeRange}) was created");
                return ApiResult<CampusScheduleSlotDto>.Success(slot);
            }
        }

        var res = await SendJsonAsync(
            HttpMethod.Post,
            "/api/v1/admin/records/schedules",
            request,
            ClassManagementJsonContext.Default.StoreClassScheduleRequest,
            ClassManagementJsonContext.Default.SingleScheduleEnvelope,
            ct);

        if (res.IsSuccess)
        {
            InvalidateCaches(request.ClassId);
            return ApiResult<CampusScheduleSlotDto>.Success(res.Data?.Data!);
        }

        return ApiResult<CampusScheduleSlotDto>.Failure(res.ErrorMessage ?? "Could not add schedule slot.", status: res.StatusCode);
    }

    public async Task<ApiResult<CampusScheduleSlotDto>> UpdateScheduleSlotAsync(
        int scheduleId,
        int classId,
        UpdateClassScheduleRequest request,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var idx = _previewSchedules!.FindIndex(s => s.Id == scheduleId.ToString());
                if (idx >= 0)
                {
                    var old = _previewSchedules[idx];
                    var room = request.RoomId.HasValue
                        ? _previewRooms!.FirstOrDefault(r => r.Id == request.RoomId.Value.ToString())
                        : null;
                    var isOnline = (request.DeliveryMode ?? string.Empty).Contains("online", StringComparison.OrdinalIgnoreCase);
                    var startMin = ScheduleConflictEngine.ParseTimeToMinutes(request.StartTime);
                    var endMin = ScheduleConflictEngine.ParseTimeToMinutes(request.EndTime);
                    var range = $"{ScheduleConflictEngine.FormatFullTime(startMin)} – {ScheduleConflictEngine.FormatFullTime(endMin)}";

                    var updated = old with
                    {
                        Day = request.DayOfWeek,
                        DayShort = request.DayOfWeek[..Math.Min(3, request.DayOfWeek.Length)],
                        StartTime = ScheduleConflictEngine.FormatFullTime(startMin),
                        EndTime = ScheduleConflictEngine.FormatFullTime(endMin),
                        StartTime24 = request.StartTime,
                        EndTime24 = request.EndTime,
                        TimeRange = range,
                        RoomId = isOnline ? string.Empty : (room?.Id ?? string.Empty),
                        RoomName = isOnline ? "Online" : (room?.Name ?? "TBA"),
                        Building = isOnline ? string.Empty : (room?.Building ?? string.Empty),
                        DeliveryMode = isOnline ? "Online Synchronous" : "Face To Face",
                        DeliveryModeRaw = request.DeliveryMode ?? "face_to_face",
                        Status = request.Status ?? "published",
                    };
                    _previewSchedules[idx] = updated;
                    SyncPreviewScheduleSummaries();
                    AppendPreviewAuditEntry(classId, "schedule", "updated",
                        $"Class schedule for {updated.SubjectCode} - {updated.Section} ({updated.Day} {updated.TimeRange}) was updated");
                    return ApiResult<CampusScheduleSlotDto>.Success(updated);
                }
                return ApiResult<CampusScheduleSlotDto>.Failure("Schedule slot not found.");
            }
        }

        var res = await SendJsonAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/records/schedules/{scheduleId}",
            request,
            ClassManagementJsonContext.Default.UpdateClassScheduleRequest,
            ClassManagementJsonContext.Default.SingleScheduleEnvelope,
            ct);

        if (res.IsSuccess)
        {
            InvalidateCaches(classId);
            return ApiResult<CampusScheduleSlotDto>.Success(res.Data?.Data!);
        }

        return ApiResult<CampusScheduleSlotDto>.Failure(res.ErrorMessage ?? "Could not update schedule slot.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> DeleteScheduleSlotAsync(int scheduleId, int classId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var removedSlot = _previewSchedules!.FirstOrDefault(s => s.Id == scheduleId.ToString());
                _previewSchedules!.RemoveAll(s => s.Id == scheduleId.ToString());
                SyncPreviewScheduleSummaries();
                if (removedSlot is not null)
                {
                    AppendPreviewAuditEntry(classId, "schedule", "deleted",
                        $"Class schedule for {removedSlot.SubjectCode} - {removedSlot.Section} ({removedSlot.Day} {removedSlot.TimeRange}) was deleted");
                }
                return ApiResult<string>.Success("Schedule slot removed.");
            }
        }

        var res = await SendSimpleAsync(HttpMethod.Delete, $"/api/v1/admin/records/schedules/{scheduleId}", ct);
        if (res.IsSuccess) InvalidateCaches(classId);
        return res;
    }

    public async Task<ApiResult<string>> ToggleRoomActiveAsync(string roomId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var idx = _previewRooms!.FindIndex(r => r.Id == roomId);
                if (idx >= 0)
                {
                    var next = !_previewRooms[idx].IsActive;
                    _previewRooms[idx] = _previewRooms[idx] with { IsActive = next };
                    return ApiResult<string>.Success($"{_previewRooms[idx].Name} marked {(next ? "available" : "unavailable")}.");
                }
                return ApiResult<string>.Failure("Room not found.");
            }
        }

        var res = await SendSimpleAsync(HttpMethod.Post, $"/api/v1/admin/rooms/{Uri.EscapeDataString(roomId)}/toggle-active", ct);
        if (res.IsSuccess) InvalidateCaches();
        return res;
    }

    // ───────────────────────────────────────────────────────────────────────
    // 7. Class Posts & Faculty Mutations
    // ───────────────────────────────────────────────────────────────────────

    public async Task<ApiResult<ClassPostItemDto>> CreateClassPostAsync(
        int classId,
        string title,
        string? content,
        string type,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (!_previewPosts!.TryGetValue(classId, out var list))
                {
                    list = [];
                    _previewPosts[classId] = list;
                }
                var created = new ClassPostItemDto(
                    Id: ++_previewNextPostId,
                    ClassId: classId,
                    Title: title.Trim(),
                    Content: content?.Trim(),
                    Type: type,
                    TypeName: CultureInfo.InvariantCulture.TextInfo.ToTitleCase(type),
                    CreatedAt: DateTimeOffset.Now.ToString("O"),
                    CreatedAtFormatted: DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm"));
                list.Insert(0, created);
                return ApiResult<ClassPostItemDto>.Success(created);
            }
        }

        var res = await SendJsonAsync(
            HttpMethod.Post,
            "/api/class-posts",
            new CreateClassPostRequest(classId, title.Trim(), string.IsNullOrWhiteSpace(content) ? null : content.Trim(), type),
            ClassManagementJsonContext.Default.CreateClassPostRequest,
            ClassManagementJsonContext.Default.SingleClassPostEnvelope,
            ct);
        return res.IsSuccess
            ? ApiResult<ClassPostItemDto>.Success(res.Data?.Data!)
            : ApiResult<ClassPostItemDto>.Failure(res.ErrorMessage ?? "Could not create class post.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> DeleteClassPostAsync(int postId, int classId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                if (_previewPosts!.TryGetValue(classId, out var list))
                {
                    list.RemoveAll(p => p.Id == postId);
                }
                return ApiResult<string>.Success("Post deleted.");
            }
        }

        return await SendSimpleAsync(HttpMethod.Delete, $"/api/class-posts/{postId}", ct);
    }

    public async Task<ApiResult<string>> UpdateClassDetailsAsync(
        int classId,
        UpdateClassDetailsRequest request,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var idx = _previewClasses!.FindIndex(c => c.Id == classId.ToString(CultureInfo.InvariantCulture));
                if (idx < 0)
                {
                    return ApiResult<string>.Failure("Class not found.");
                }

                var current = _previewClasses[idx];
                var fac = !string.IsNullOrWhiteSpace(request.FacultyId)
                    ? _previewFaculty!.FirstOrDefault(f => string.Equals(f.Id, request.FacultyId, StringComparison.OrdinalIgnoreCase))
                    : null;
                var isOnline = Services.Academics.ClassDetailsEditorHelper.IsOnlineDelivery(request.DeliveryMode);
                var room = !isOnline && request.RoomId.HasValue
                    ? _previewRooms!.FirstOrDefault(r => string.Equals(r.Id, request.RoomId.Value.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase))
                    : null;

                var updatedCode = string.IsNullOrWhiteSpace(request.SubjectCode) ? current.SubjectCode : request.SubjectCode.Trim();
                var updatedSection = string.IsNullOrWhiteSpace(request.Section) ? current.Section : request.Section.Trim();
                var updatedFacultyName = fac?.FullName ?? "TBA";
                var updatedRoomName = isOnline ? "Online" : (room?.Name ?? "TBA");
                var updatedCapacity = request.MaximumSlots is > 0 ? request.MaximumSlots.Value : current.Capacity;
                var updatedClassification = string.Equals(request.Classification, "shs", StringComparison.OrdinalIgnoreCase)
                    ? "shs"
                    : (request.Classification ?? current.Classification ?? "college");

                var updatedCourses = updatedClassification == "shs"
                    ? new List<int>()
                    : (request.CourseCodes ?? current.CourseCodes ?? []);
                var updatedSubjectIds = updatedClassification == "shs"
                    ? new List<int>()
                    : (request.SubjectIds ?? current.SubjectIds ?? []);
                var updatedSubjectId = updatedClassification == "shs"
                    ? null
                    : (request.SubjectId ?? (updatedSubjectIds.Count > 0 ? updatedSubjectIds[0] : current.SubjectId));
                var updatedTrackId = updatedClassification == "shs" ? request.ShsTrackId : null;
                var updatedStrandId = updatedClassification == "shs" ? request.ShsStrandId : null;

                var updatedTitle = current.SubjectTitle;
                if (updatedClassification == "college" && updatedSubjectId.HasValue && _previewFormOptions?.Subjects is { } pSubs)
                {
                    var matchedSub = pSubs.FirstOrDefault(s => s.Id == updatedSubjectId.Value);
                    if (matchedSub is not null) updatedTitle = matchedSub.Title;
                }
                else if (updatedClassification == "shs" && _previewFormOptions?.ShsSubjects is { } pShsSubs)
                {
                    var matchedShs = pShsSubs.FirstOrDefault(s => string.Equals(s.Code, updatedCode, StringComparison.OrdinalIgnoreCase));
                    if (matchedShs is not null) updatedTitle = matchedShs.Title;
                }

                string? updatedAssocLabel = current.AssociatedCourses;
                if (updatedClassification == "college" && _previewFormOptions?.Courses is { } pCourses)
                {
                    updatedAssocLabel = string.Join(", ", pCourses
                        .Where(c => updatedCourses.Contains(c.Id))
                        .Select(c => c.DisplayLabel));
                }
                else if (updatedClassification == "shs")
                {
                    var trName = _previewFormOptions?.ShsTracks?.FirstOrDefault(t => t.Id == updatedTrackId)?.Name;
                    var stName = _previewFormOptions?.ShsStrands?.FirstOrDefault(s => s.Id == updatedStrandId)?.Name;
                    updatedAssocLabel = !string.IsNullOrWhiteSpace(trName) && !string.IsNullOrWhiteSpace(stName)
                        ? $"{trName} - {stName}"
                        : (trName ?? string.Empty);
                }

                _previewClasses[idx] = current with
                {
                    SubjectCode = updatedCode,
                    SubjectTitle = updatedTitle,
                    Section = updatedSection,
                    FacultyId = fac?.Id,
                    FacultyName = updatedFacultyName,
                    RoomId = room?.Id,
                    RoomName = updatedRoomName,
                    DeliveryModeRaw = Services.Academics.ClassDetailsEditorHelper.NormalizeDeliveryModeRaw(request.DeliveryMode),
                    Classification = updatedClassification,
                    AcademicYear = updatedClassification == "college" ? (request.AcademicYear ?? current.AcademicYear) : null,
                    GradeLevel = updatedClassification == "shs" ? (request.GradeLevel ?? current.GradeLevel) : null,
                    CourseCodes = updatedCourses,
                    SubjectId = updatedSubjectId,
                    SubjectIds = updatedSubjectIds,
                    ShsTrackId = updatedTrackId,
                    ShsStrandId = updatedStrandId,
                    AssociatedCourses = updatedAssocLabel,
                    Capacity = updatedCapacity,
                };

                AppendPreviewAuditEntry(classId, "class", "updated", $"Class {updatedCode} - {updatedSection} details updated");

                for (var s = 0; s < _previewSchedules!.Count; s++)
                {
                    var slot = _previewSchedules[s];
                    if (slot.ClassId == current.Id)
                    {
                        _previewSchedules[s] = slot with
                        {
                            SubjectCode = updatedCode,
                            Section = updatedSection,
                            FacultyId = fac?.Id ?? string.Empty,
                            FacultyName = updatedFacultyName,
                            Capacity = updatedCapacity,
                        };
                    }
                }

                return ApiResult<string>.Success("Class details updated.");
            }
        }

        // Prefer the dedicated v1 admin records endpoint when available, falling back seamlessly
        // to the live Rupadana PUT /api/classes/{id} endpoint on existing servers.
        var res = await SendMutationAsync(
            HttpMethod.Patch,
            $"/api/v1/admin/records/classes/{classId}",
            request,
            ClassManagementJsonContext.Default.UpdateClassDetailsRequest,
            ct);

        if (!res.IsSuccess && res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            res = await SendMutationAsync(
                HttpMethod.Put,
                $"/api/classes/{classId}",
                request,
                ClassManagementJsonContext.Default.UpdateClassDetailsRequest,
                ct);
        }

        if (res.IsSuccess)
        {
            InvalidateCaches(classId);
            return ApiResult<string>.Success(
                string.IsNullOrWhiteSpace(res.Data) || res.Data.Contains("Successfully Update Resource", StringComparison.OrdinalIgnoreCase)
                    ? "Class details updated."
                    : res.Data,
                res.StatusCode ?? HttpStatusCode.OK);
        }

        return res;
    }

    public async Task<ApiResult<string>> UpdateFacultyStatusAsync(string facultyId, string status, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            EnsurePreviewSeeded();
            lock (PreviewLock)
            {
                var idx = _previewFaculty!.FindIndex(f => f.Id == facultyId);
                if (idx >= 0)
                {
                    _previewFaculty[idx] = _previewFaculty[idx] with { Status = status };
                }
                return ApiResult<string>.Success($"Faculty status updated to {status}.");
            }
        }

        var res = await SendMutationAsync(
            HttpMethod.Post,
            $"/api/v1/admin/records/faculty/{Uri.EscapeDataString(facultyId)}/status",
            new ToggleFacultyStatusRequest(status),
            ClassManagementJsonContext.Default.ToggleFacultyStatusRequest,
            ct);
        if (res.IsSuccess) InvalidateCaches();
        return res;
    }

    // ───────────────────────────────────────────────────────────────────────
    // 8. CSV Export Helpers
    // ───────────────────────────────────────────────────────────────────────

    public static string ExportClassesToCsv(IEnumerable<EnrichedClassRow> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ID,Subject Code,Subject Title,Section,Type,Delivery,Faculty,Room,Schedule,Enrolled,Capacity,Fill %,Health");
        foreach (var r in rows)
        {
            var health = r.HasAnyConflict ? (r.ConflictSummary ?? "Conflict") : (r.NeedsSchedule ? "Unscheduled" : "Clear");
            sb.AppendLine(string.Join(",",
                Csv(r.Id), Csv(r.SubjectCode), Csv(r.SubjectTitle), Csv(r.Section),
                Csv(r.Classification == "shs" ? "SHS" : "College"), Csv(r.DeliveryMode),
                Csv(r.FacultyName), Csv(r.RoomName), Csv(r.Base.ScheduleSummary),
                r.EnrolledCount, r.Capacity, $"{Math.Round(r.FillPercent)}%", Csv(health)));
        }
        return sb.ToString();
    }

    public static string ExportRosterToCsv(ClassDetailDto detail, IEnumerable<ClassEnrollmentResourceDto> enrollments)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {detail.SubjectCode} — {detail.SubjectTitle} (Section {detail.Section})");
        sb.AppendLine("Student ID,Student Name,Status,Prelim,Midterm,Finals,Average,Symbol,Finalized,Verified,Remarks");
        foreach (var e in enrollments)
        {
            sb.AppendLine(string.Join(",",
                Csv(e.StudentNumber), Csv(e.StudentName), Csv(e.NormalizedStatus),
                e.PrelimGrade?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
                e.MidtermGrade?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
                e.FinalsGrade?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
                e.TotalAverage?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
                Csv(e.GradeSymbol ?? ""),
                e.IsGradesFinalized == true ? "Yes" : "No",
                e.IsGradesVerified == true ? "Yes" : "No",
                Csv(e.Remarks ?? "")));
        }
        return sb.ToString();
    }

    private static string Csv(string? value)
    {
        var s = value ?? string.Empty;
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
        {
            return $"\"{s.Replace("\"", "\"\"")}\"";
        }
        return s;
    }

    // ───────────────────────────────────────────────────────────────────────
    // Low-Level Authenticated HTTP Helpers
    // ───────────────────────────────────────────────────────────────────────

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var baseUrl = _session.ActiveServer?.BaseUrl?.TrimEnd('/')
            ?? throw new InvalidOperationException("No active server selected.");
        var req = new HttpRequestMessage(method, $"{baseUrl}{relativePath}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-KoAkademy-Client", "windows-desktop");
        if (!string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        }
        if (_session.Context?.CurrentSchoolId is int schoolId && schoolId > 0)
        {
            req.Headers.TryAddWithoutValidation("X-KoAkademy-School", schoolId.ToString(CultureInfo.InvariantCulture));
        }
        return req;
    }

    private async Task<ApiResult<T>> SendGetAsync<T>(string path, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(HttpMethod.Get, path);
            using var res = await _httpClient.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                return ApiResult<T>.Failure(ApiErrorParser.ExtractErrorMessage(body, res.StatusCode, $"Server returned HTTP {(int)res.StatusCode}"), status: res.StatusCode);
            }

            var parsed = JsonSerializer.Deserialize(body, typeInfo);
            return parsed is not null
                ? ApiResult<T>.Success(parsed, res.StatusCode)
                : ApiResult<T>.Failure("Empty response from server.", status: res.StatusCode);
        }
        catch (OperationCanceledException)
        {
            return ApiResult<T>.Failure("Request cancelled.");
        }
        catch (Exception ex)
        {
            return ApiResult<T>.Failure($"Network error: {ex.Message}");
        }
    }

    private async Task<ApiResult<TRes>> SendJsonAsync<TReq, TRes>(
        HttpMethod method,
        string path,
        TReq payload,
        JsonTypeInfo<TReq> reqTypeInfo,
        JsonTypeInfo<TRes> resTypeInfo,
        CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(method, path);
            var json = JsonSerializer.Serialize(payload, reqTypeInfo);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var res = await _httpClient.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                return ApiResult<TRes>.Failure(ApiErrorParser.ExtractErrorMessage(body, res.StatusCode, $"Request failed (HTTP {(int)res.StatusCode})"), status: res.StatusCode);
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                return ApiResult<TRes>.Success(default!, res.StatusCode);
            }

            var parsed = JsonSerializer.Deserialize(body, resTypeInfo);
            return ApiResult<TRes>.Success(parsed!, res.StatusCode);
        }
        catch (OperationCanceledException)
        {
            return ApiResult<TRes>.Failure("Request cancelled.");
        }
        catch (Exception ex)
        {
            return ApiResult<TRes>.Failure($"Network error: {ex.Message}");
        }
    }

    private async Task<ApiResult<string>> SendMutationAsync<TReq>(
        HttpMethod method,
        string path,
        TReq payload,
        JsonTypeInfo<TReq> reqTypeInfo,
        CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(method, path);
            var json = JsonSerializer.Serialize(payload, reqTypeInfo);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var res = await _httpClient.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                return ApiResult<string>.Failure(ApiErrorParser.ExtractErrorMessage(body, res.StatusCode, $"Request failed (HTTP {(int)res.StatusCode})"), status: res.StatusCode);
            }

            var msg = ExtractSuccessMessage(body, "Action completed.");
            return ApiResult<string>.Success(msg, res.StatusCode);
        }
        catch (OperationCanceledException)
        {
            return ApiResult<string>.Failure("Request cancelled.");
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure($"Network error: {ex.Message}");
        }
    }

    private async Task<ApiResult<string>> SendSimpleAsync(HttpMethod method, string path, CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(method, path);
            using var res = await _httpClient.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);

            if (!res.IsSuccessStatusCode)
            {
                return ApiResult<string>.Failure(ApiErrorParser.ExtractErrorMessage(body, res.StatusCode, $"Request failed (HTTP {(int)res.StatusCode})"), status: res.StatusCode);
            }

            return ApiResult<string>.Success(ExtractSuccessMessage(body, "Action completed."), res.StatusCode);
        }
        catch (OperationCanceledException)
        {
            return ApiResult<string>.Failure("Request cancelled.");
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure($"Network error: {ex.Message}");
        }
    }

    private static string ExtractErrorMessage(string body, string fallback)
        => ApiErrorParser.ExtractErrorMessage(body, HttpStatusCode.BadRequest, fallback);

    private static string ExtractSuccessMessage(string body, string fallback)
    {
        if (string.IsNullOrWhiteSpace(body)) return fallback;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                var s = msg.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        catch
        {
        }
        return fallback;
    }

    // ───────────────────────────────────────────────────────────────────────
    // Stateful Offline Preview Fixtures
    // ───────────────────────────────────────────────────────────────────────

    private static List<StudentItemDto> GetPreviewStudentsList() =>
    [
        new("1", "2024-0192", "Alicia Mercado", "alicia.mercado@school.edu", "0917-555-0142", "3rd Year", "BSCS", "BS Computer Science", "Active", 34500, 12450, true, 0),
        new("2", "2024-0411", "Miguel Santos", "miguel.santos@school.edu", "0917-555-0198", "1st Year", "BSIT", "BS Information Technology", "Active", 31200, 0, true, 0),
        new("3", "2023-0884", "Clara Reyes", "clara.reyes@school.edu", "0918-555-0231", "2nd Year", "BSA", "BS Accountancy", "Active", 36800, 18400, false, 1),
        new("4", "2022-0519", "Daniel Mendoza", "daniel.mendoza@school.edu", "0917-555-0315", "4th Year", "BSCS", "BS Computer Science", "Active", 29400, 4200, true, 0),
        new("5", "2025-0034", "Sofia Villanueva", "sofia.v@school.edu", "0919-555-0412", "1st Year", "BSBA", "BS Business Administration", "Active", 28900, 14450, true, 0),
        new("6", "2023-0612", "Gabriel Torres", "g.torres@school.edu", "0917-555-0612", "3rd Year", "BSCS", "BS Computer Science", "Active", 34500, 0, true, 0),
    ];

    private static void EnsurePreviewSeeded()
    {
        lock (PreviewLock)
        {
            if (_previewClasses is not null) return;

            _previewRooms =
            [
                new("10", "Lab 204", "IT Wing", "Computer Lab", 40, true, 3),
                new("11", "Lab 102", "IT Wing", "Computer Lab", 35, true, 2),
                new("12", "Room 305", "Main Academic", "Lecture Hall", 45, true, 2),
                new("13", "Room 201", "SHS Building", "Classroom", 30, true, 1),
            ];

            _previewFaculty =
            [
                new("301", "FAC-014", "Prof. Rafael Navarro", "r.navarro@school.edu", "Computer Science", "Associate Professor", "active", 3),
                new("302", "FAC-027", "Prof. Andrea Bautista", "a.bautista@school.edu", "Information Technology", "Assistant Professor", "active", 2),
                new("303", "FAC-031", "Prof. Liza Soriano", "l.soriano@school.edu", "Accountancy", "Senior Lecturer", "active", 2),
                new("304", "FAC-008", "Dr. Marco Aquino", "m.aquino@school.edu", "Computer Science", "Department Chair", "active", 1),
            ];

            _previewFormOptions = new ClassFormOptionsDto(
                Courses:
                [
                    new(1, "BSCS", "Bachelor of Science in Computer Science", "2024", "BSCS (2024)"),
                    new(2, "BSIT", "Bachelor of Science in Information Technology", "2024", "BSIT (2024)"),
                    new(3, "BSA", "Bachelor of Science in Accountancy", "2024", "BSA (2024)"),
                    new(4, "BSHM", "Bachelor of Science in Hospitality Management", "2024", "BSHM (2024)"),
                ],
                Subjects:
                [
                    new(101, "CS 301", "Software Engineering", 1, "BSCS", 3, "1", 3, "CS 301 - Software Engineering (BSCS 2024)"),
                    new(102, "CS 402", "Artificial Intelligence", 1, "BSCS", 4, "1", 3, "CS 402 - Artificial Intelligence (BSCS 2024)"),
                    new(103, "GE 104", "Ethics & Civic Responsibility", 1, "BSCS", 1, "1", 3, "GE 104 - Ethics & Civic Responsibility (BSCS 2024)"),
                    new(104, "IT 102", "Computer Programming 1", 2, "BSIT", 1, "1", 3, "IT 102 - Computer Programming 1 (BSIT 2024)"),
                    new(105, "IT 301", "Systems Integration & Architecture", 2, "BSIT", 3, "1", 3, "IT 301 - Systems Integration & Architecture (BSIT 2024)"),
                    new(106, "GE 104", "Ethics & Civic Responsibility", 2, "BSIT", 1, "1", 3, "GE 104 - Ethics & Civic Responsibility (BSIT 2024)"),
                    new(107, "ACC 201", "Intermediate Accounting", 3, "BSA", 2, "1", 3, "ACC 201 - Intermediate Accounting (BSA 2024)"),
                    new(108, "HM 202", "Culinary Operations & Safety", 4, "BSHM", 2, "1", 3, "HM 202 - Culinary Operations & Safety (BSHM 2024)"),
                ],
                ShsTracks:
                [
                    new(1, "Academic Track"),
                    new(2, "Technical-Vocational-Livelihood (TVL)"),
                ],
                ShsStrands:
                [
                    new(11, 1, "STEM"),
                    new(12, 1, "ABM"),
                    new(13, 2, "ICT"),
                ],
                ShsSubjects:
                [
                    new(501, 11, "STEM 111", "Pre-Calculus", "11", "STEM 111 - Pre-Calculus (Grade 11)"),
                    new(502, 11, "STEM 112", "General Physics 1", "12", "STEM 112 - General Physics 1 (Grade 12)"),
                    new(503, 12, "ABM 111", "Business Mathematics", "11", "ABM 111 - Business Mathematics (Grade 11)"),
                    new(504, 13, "ICT 111", "Computer Systems Servicing", "11", "ICT 111 - Computer Systems Servicing (Grade 11)"),
                ]);

            _previewClasses =
            [
                new("201", "CS 301", "Software Engineering", "BSCS-3A", "Prof. Rafael Navarro", "Lab 204", "Mon/Wed 9:00 AM–10:30 AM · Fri 1:00 PM–3:00 PM", 4, 40,
                    FacultyId: "301", RoomId: "10", DeliveryModeRaw: "face_to_face", Classification: "college", AcademicYear: "3",
                    CourseCodes: [1, 2], SubjectId: 101, SubjectIds: [101], AssociatedCourses: "BSCS (2024), BSIT (2024)"),
                new("202", "CS 301", "Software Engineering", "BSCS-3B", "Dr. Marco Aquino", "Lab 102", "Tue/Thu 9:00 AM–10:30 AM", 2, 40,
                    FacultyId: "304", RoomId: "11", DeliveryModeRaw: "face_to_face", Classification: "college", AcademicYear: "3",
                    CourseCodes: [1], SubjectId: 101, SubjectIds: [101], AssociatedCourses: "BSCS (2024)"),
                new("203", "IT 102", "Computer Programming 1", "BSIT-1B", "Prof. Andrea Bautista", "Lab 102", "Tue/Thu 1:00 PM–2:30 PM", 38, 35,
                    FacultyId: "302", RoomId: "11", DeliveryModeRaw: "face_to_face", Classification: "college", AcademicYear: "1",
                    CourseCodes: [2], SubjectId: 104, SubjectIds: [104], AssociatedCourses: "BSIT (2024)"),
                new("204", "ACC 201", "Intermediate Accounting", "BSA-2A", "Prof. Liza Soriano", "Room 305", "Mon/Wed 1:30 PM–3:00 PM", 28, 40,
                    FacultyId: "303", RoomId: "12", DeliveryModeRaw: "face_to_face", Classification: "college", AcademicYear: "2",
                    CourseCodes: [3], SubjectId: 107, SubjectIds: [107], AssociatedCourses: "BSA (2024)"),
                new("205", "CS 402", "Artificial Intelligence", "BSCS-4A", "TBA", "Lab 204", "Mon 9:30 AM–11:00 AM · Thu 10:00 AM–12:00 PM", 22, 30,
                    FacultyId: null, RoomId: "10", DeliveryModeRaw: "face_to_face", Classification: "college", AcademicYear: "4",
                    CourseCodes: [1], SubjectId: 102, SubjectIds: [102], AssociatedCourses: "BSCS (2024)"),
                new("206", "STEM 111", "Pre-Calculus", "SHS-STEM-11A", "Prof. Andrea Bautista", "Room 201", "Schedule TBA", 31, 35,
                    FacultyId: "302", RoomId: "13", DeliveryModeRaw: "face_to_face", Classification: "shs", GradeLevel: "Grade 11",
                    ShsTrackId: 1, ShsStrandId: 11, AssociatedCourses: "Academic Track - STEM"),
                new("207", "GE 104", "Ethics & Civic Responsibility", "BSCS-1A", "Prof. Liza Soriano", "Online", "Fri 10:00 AM–1:00 PM", 35, 45,
                    FacultyId: "303", RoomId: null, DeliveryModeRaw: "online_synchronous", Classification: "college", AcademicYear: "1",
                    CourseCodes: [1, 2], SubjectId: 103, SubjectIds: [103, 106], AssociatedCourses: "BSCS (2024), BSIT (2024)"),
            ];

            _previewAuditHistory = new Dictionary<int, List<ClassScheduleAuditEntryDto>>
            {
                [201] =
                [
                    new("act-101", "schedule", "updated", "Class schedule for CS 301 - BSCS-3A (Friday 1:00 PM-3:00 PM) was updated", "Dr. Elena Reyes", null, "Dec 14, 2026 · 2:15 PM"),
                    new("act-102", "schedule", "created", "Class schedule for CS 301 - BSCS-3A (Wednesday 9:00 AM-10:30 AM) was created", "Dr. Elena Reyes", null, "Dec 12, 2026 · 10:40 AM"),
                    new("act-103", "class", "updated", "Class CS 301 - BSCS-3A was updated (Programs: BSCS (2024), BSIT (2024))", "Dr. Elena Reyes", null, "Dec 10, 2026 · 9:05 AM"),
                ],
            };

            _previewSchedules =
            [
                new("801", "201", "10", "301", "Monday", "Mon", "9:00 AM", "10:30 AM", "09:00", "10:30", "9:00 AM – 10:30 AM", "CS 301", "Software Engineering", "BSCS-3A", "Prof. Rafael Navarro", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 4, 40),
                new("802", "201", "10", "301", "Wednesday", "Wed", "9:00 AM", "10:30 AM", "09:00", "10:30", "9:00 AM – 10:30 AM", "CS 301", "Software Engineering", "BSCS-3A", "Prof. Rafael Navarro", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 4, 40),
                new("810", "201", "12", "301", "Friday", "Fri", "1:00 PM", "3:00 PM", "13:00", "15:00", "1:00 PM – 3:00 PM", "CS 301", "Software Engineering", "BSCS-3A", "Prof. Rafael Navarro", "Room 305", "Main Academic", "Face To Face", "face_to_face", "published", 4, 40),
                new("803", "202", "11", "304", "Tuesday", "Tue", "9:00 AM", "10:30 AM", "09:00", "10:30", "9:00 AM – 10:30 AM", "CS 301", "Software Engineering", "BSCS-3B", "Dr. Marco Aquino", "Lab 102", "IT Wing", "Face To Face", "face_to_face", "published", 2, 40),
                new("804", "202", "11", "304", "Thursday", "Thu", "9:00 AM", "10:30 AM", "09:00", "10:30", "9:00 AM – 10:30 AM", "CS 301", "Software Engineering", "BSCS-3B", "Dr. Marco Aquino", "Lab 102", "IT Wing", "Face To Face", "face_to_face", "published", 2, 40),
                new("805", "203", "11", "302", "Tuesday", "Tue", "1:00 PM", "2:30 PM", "13:00", "14:30", "1:00 PM – 2:30 PM", "IT 102", "Computer Programming 1", "BSIT-1B", "Prof. Andrea Bautista", "Lab 102", "IT Wing", "Face To Face", "face_to_face", "published", 38, 35),
                new("806", "203", "11", "302", "Thursday", "Thu", "1:00 PM", "2:30 PM", "13:00", "14:30", "1:00 PM – 2:30 PM", "IT 102", "Computer Programming 1", "BSIT-1B", "Prof. Andrea Bautista", "Lab 102", "IT Wing", "Face To Face", "face_to_face", "published", 38, 35),
                new("811", "203", "10", "302", "Friday", "Fri", "8:00 AM", "10:00 AM", "08:00", "10:00", "8:00 AM – 10:00 AM", "IT 102", "Computer Programming 1", "BSIT-1B", "Prof. Andrea Bautista", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 38, 35),
                new("807", "204", "12", "303", "Monday", "Mon", "1:30 PM", "3:00 PM", "13:30", "15:00", "1:30 PM – 3:00 PM", "ACC 201", "Intermediate Accounting", "BSA-2A", "Prof. Liza Soriano", "Room 305", "Main Academic", "Face To Face", "face_to_face", "published", 28, 40),
                new("812", "204", "12", "303", "Wednesday", "Wed", "1:30 PM", "3:00 PM", "13:30", "15:00", "1:30 PM – 3:00 PM", "ACC 201", "Intermediate Accounting", "BSA-2A", "Prof. Liza Soriano", "Room 305", "Main Academic", "Face To Face", "face_to_face", "published", 28, 40),
                new("813", "204", "10", "303", "Tuesday", "Tue", "2:00 PM", "3:30 PM", "14:00", "15:30", "2:00 PM – 3:30 PM", "ACC 201", "Intermediate Accounting", "BSA-2A", "Prof. Liza Soriano", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 28, 40),
                new("808", "205", "10", "", "Monday", "Mon", "9:30 AM", "11:00 AM", "09:30", "11:00", "9:30 AM – 11:00 AM", "CS 402", "Artificial Intelligence", "BSCS-4A", "TBA", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 22, 30),
                new("814", "205", "12", "", "Thursday", "Thu", "10:00 AM", "12:00 PM", "10:00", "12:00", "10:00 AM – 12:00 PM", "CS 402", "Artificial Intelligence", "BSCS-4A", "TBA", "Room 305", "Main Academic", "Face To Face", "face_to_face", "published", 22, 30),
                new("815", "205", "11", "", "Wednesday", "Wed", "10:30 AM", "12:00 PM", "10:30", "12:00", "10:30 AM – 12:00 PM", "CS 402", "Artificial Intelligence", "BSCS-4A", "TBA", "Lab 102", "IT Wing", "Face To Face", "face_to_face", "published", 22, 30),
                new("809", "207", "", "303", "Friday", "Fri", "10:00 AM", "1:00 PM", "10:00", "13:00", "10:00 AM – 1:00 PM", "GE 104", "Ethics & Civic Responsibility", "BSCS-1A", "Prof. Liza Soriano", "Online", "", "Online Synchronous", "online_synchronous", "published", 35, 45),
            ];

            var students = GetPreviewStudentsList();
            _previewEnrollments = new Dictionary<int, List<ClassEnrollmentResourceDto>>
            {
                [201] =
                [
                    MakePreviewEnrollment(4001, 201, students[0], 92, 90, 94, 92, true, true),
                    MakePreviewEnrollment(4002, 201, students[3], 88, 86, 90, 88, true, false),
                    MakePreviewEnrollment(4003, 201, students[5], 84, 82, null, null, false, false),
                    MakePreviewEnrollment(4004, 201, students[1], null, null, null, null, false, false),
                ],
                [202] =
                [
                    MakePreviewEnrollment(4005, 202, students[2], 91, 93, 92, 92, true, true),
                    MakePreviewEnrollment(4006, 202, students[4], 79, 81, 83, 81, false, false),
                ],
                [203] =
                [
                    MakePreviewEnrollment(4007, 203, students[0], 89, 87, 90, 88.67, true, true),
                    MakePreviewEnrollment(4008, 203, students[1], 85, 83, 86, 84.67, true, false),
                ],
            };

            _previewPosts = new Dictionary<int, List<ClassPostItemDto>>
            {
                [201] =
                [
                    new(601, 201, "Midterm Sprint Architecture Review", "Please push your repository links and UML diagrams before Friday 5:00 PM.", "assignment", "Assignment", null, "2025-10-14 09:00"),
                    new(602, 201, "Lab 204 Workstation Check", "All git credentials and Docker runtimes are preconfigured on stations 1–40.", "announcement", "Announcement", null, "2025-10-08 13:15"),
                ],
            };
        }
    }

    private static ClassEnrollmentResourceDto MakePreviewEnrollment(
        int id,
        int classId,
        StudentItemDto stu,
        double? prelim,
        double? midterm,
        double? finals,
        double? avg,
        bool finalized,
        bool verified) =>
        new(
            Id: id,
            ClassId: classId,
            StudentId: int.Parse(stu.Id, CultureInfo.InvariantCulture),
            Status: JsonSerializer.SerializeToElement("enrolled", ClassManagementJsonContext.Default.String),
            PrelimGrade: prelim,
            MidtermGrade: midterm,
            FinalsGrade: finals,
            TotalAverage: avg,
            IsGradesFinalized: finalized,
            IsGradesVerified: verified,
            GradeSymbol: avg.HasValue ? (avg.Value >= 90 ? "1.25" : avg.Value >= 85 ? "1.75" : "2.25") : null,
            GradeOutcome: avg.HasValue ? (avg.Value >= 75 ? "pass" : "fail") : null,
            IsPassing: avg.HasValue ? avg.Value >= 75 : null,
            Student: new ClassEnrollmentResourceStudentDto(
                Id: JsonSerializer.SerializeToElement(int.Parse(stu.Id, CultureInfo.InvariantCulture), ClassManagementJsonContext.Default.Int32),
                StudentId: JsonSerializer.SerializeToElement(stu.StudentId, ClassManagementJsonContext.Default.String),
                FullName: stu.FullName,
                Email: stu.Email));

    private static void SyncPreviewClassCounts()
    {
        if (_previewClasses is null || _previewEnrollments is null) return;
        for (var i = 0; i < _previewClasses.Count; i++)
        {
            var c = _previewClasses[i];
            if (int.TryParse(c.Id, out var cid) && _previewEnrollments.TryGetValue(cid, out var rows))
            {
                _previewClasses[i] = c with { EnrolledCount = rows.Count(r => r.IsActive) };
            }
        }
    }

    private static void AppendPreviewAuditEntry(int classId, string source, string evt, string description)
    {
        _previewAuditHistory ??= [];
        if (!_previewAuditHistory.TryGetValue(classId, out var list))
        {
            list = [];
            _previewAuditHistory[classId] = list;
        }
        list.Insert(0, new ClassScheduleAuditEntryDto(
            Id: $"preview-{Guid.NewGuid():N}",
            Source: source,
            Event: evt,
            Description: description,
            Actor: "Dr. Elena Reyes",
            CreatedAt: DateTimeOffset.Now.ToString("O"),
            CreatedAtDisplay: DateTime.Now.ToString("MMM d, yyyy · h:mm tt", CultureInfo.InvariantCulture)));
    }

    private static void SyncPreviewScheduleSummaries()
    {
        if (_previewClasses is null || _previewSchedules is null) return;
        for (var i = 0; i < _previewClasses.Count; i++)
        {
            var c = _previewClasses[i];
            var slots = _previewSchedules.Where(s => s.ClassId == c.Id).ToList();
            if (slots.Count == 0)
            {
                _previewClasses[i] = c with { ScheduleSummary = "Schedule TBA" };
            }
            else
            {
                var days = string.Join("/", slots.Select(s => s.DayShort ?? s.Day[..Math.Min(3, s.Day.Length)]).Distinct());
                var first = slots[0];
                _previewClasses[i] = c with { ScheduleSummary = $"{days} {first.TimeRange}", RoomName = first.RoomName ?? c.RoomName };
            }
        }
    }
}
