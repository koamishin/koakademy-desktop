using System.Globalization;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Scheduling;

internal sealed record ClassRoomTimetableTab(
    string Key,
    string Title,
    string? RoomId,
    string? RoomName,
    string? Building,
    int? RoomCapacity,
    bool IsPhysicalRoom,
    bool IsAllClassSlotsTab,
    List<CampusScheduleSlotDto> CurrentClassSlots,
    List<CampusScheduleSlotDto> OtherRoomSlots)
{
    public int TotalPlotSlots => CurrentClassSlots.Count + OtherRoomSlots.Count;
}

internal sealed record ClassTimetableSlotMeta(
    CampusScheduleSlotDto Slot,
    bool IsCurrentClass,
    string SubjectKey,
    int SlotIndex);

internal sealed record ClassTabTimetableBuildResult(
    List<TimetableSubjectInput> Inputs,
    Dictionary<(string SubjectKey, int SlotIndex), ClassTimetableSlotMeta> SlotLookup,
    int CurrentClassPlottedSlots,
    int OtherRoomPlottedSlots);

internal static class ClassDossierRoomTimetable
{
    private const string AllTabKey = "all";
    private const string OnlineTabKey = "online";
    private const string TbaTabKey = "tba";

    private static readonly Dictionary<string, int> DayOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Monday"] = 0,
        ["Tuesday"] = 1,
        ["Wednesday"] = 2,
        ["Thursday"] = 3,
        ["Friday"] = 4,
        ["Saturday"] = 5,
        ["Sunday"] = 6,
    };

    public static List<string> ResolveReferencedRoomIds(
        ClassDetailDto detail,
        IReadOnlyList<CampusScheduleSlotDto> classSlots,
        IReadOnlyList<ClassRoomDto> availableRooms)
    {
        var (roomById, roomByName) = IndexRooms(availableRooms);
        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddRoom(string? rawRoomId, string? rawRoomName, bool isOnline)
        {
            if (isOnline) return;
            var resolvedId = ResolveRoomId(rawRoomId, rawRoomName, roomById, roomByName);
            if (!string.IsNullOrWhiteSpace(resolvedId)
                && int.TryParse(resolvedId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric)
                && numeric > 0
                && seen.Add(resolvedId))
            {
                ids.Add(resolvedId);
            }
        }

        foreach (var slot in SortSlotsChronologically(classSlots))
        {
            TryAddRoom(slot.RoomId, slot.RoomName, slot.IsOnline);
        }

        if (ids.Count == 0 && !IsMissingValue(detail.RoomName))
        {
            var isOnlineDetail = (detail.RoomName ?? string.Empty).Contains("online", StringComparison.OrdinalIgnoreCase);
            TryAddRoom(null, detail.RoomName, isOnlineDetail);
        }

        return ids;
    }

    public static List<CampusScheduleSlotDto> MergeCampusSchedules(
        IReadOnlyList<CampusScheduleSlotDto> baseSchedules,
        IEnumerable<CampusScheduleSlotDto> freshRoomSchedules)
    {
        var merged = new List<CampusScheduleSlotDto>();
        var byIdIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        void Upsert(CampusScheduleSlotDto slot, bool overwriteExisting)
        {
            var id = slot.Id?.Trim();
            if (!string.IsNullOrWhiteSpace(id))
            {
                if (byIdIndex.TryGetValue(id, out var existingIdx))
                {
                    if (overwriteExisting)
                    {
                        merged[existingIdx] = slot;
                    }
                    return;
                }

                byIdIndex[id] = merged.Count;
            }

            merged.Add(slot);
        }

        foreach (var slot in baseSchedules)
        {
            Upsert(slot, overwriteExisting: false);
        }

        foreach (var slot in freshRoomSchedules)
        {
            Upsert(slot, overwriteExisting: true);
        }

        return merged;
    }

    public static List<ClassRoomTimetableTab> BuildTabs(
        ClassDetailDto detail,
        IReadOnlyList<CampusScheduleSlotDto> classSlots,
        IReadOnlyList<CampusScheduleSlotDto> campusSchedules,
        IReadOnlyList<ClassRoomDto> availableRooms)
    {
        var (roomById, roomByName) = IndexRooms(availableRooms);
        var sortedClassSlots = SortSlotsChronologically(classSlots);

        var physicalBuckets = new Dictionary<string, (string? RoomId, string RoomName, string? Building, int? Capacity, List<CampusScheduleSlotDto> Slots)>(StringComparer.OrdinalIgnoreCase);
        var physicalOrder = new List<string>();
        var onlineSlots = new List<CampusScheduleSlotDto>();
        var tbaSlots = new List<CampusScheduleSlotDto>();

        foreach (var slot in sortedClassSlots)
        {
            if (slot.IsOnline)
            {
                onlineSlots.Add(slot);
                continue;
            }

            var resolvedId = ResolveRoomId(slot.RoomId, slot.RoomName, roomById, roomByName);
            var roomMeta = !string.IsNullOrWhiteSpace(resolvedId) && roomById.TryGetValue(resolvedId, out var r)
                ? r
                : (!IsMissingValue(slot.RoomName) && roomByName.TryGetValue(slot.RoomName!.Trim(), out var rByName) ? rByName : null);

            var roomName = !IsMissingValue(roomMeta?.Name)
                ? roomMeta!.Name.Trim()
                : (!IsMissingValue(slot.RoomName) ? slot.RoomName!.Trim() : null);

            if (string.IsNullOrWhiteSpace(resolvedId) && string.IsNullOrWhiteSpace(roomName))
            {
                tbaSlots.Add(slot);
                continue;
            }

            var bucketKey = !string.IsNullOrWhiteSpace(resolvedId)
                ? $"room:{resolvedId}"
                : $"room-name:{roomName!.ToLowerInvariant()}";

            if (!physicalBuckets.TryGetValue(bucketKey, out var bucket))
            {
                var displayName = roomName ?? $"Room {resolvedId}";
                var building = !string.IsNullOrWhiteSpace(roomMeta?.Building)
                    ? roomMeta!.Building
                    : (!string.IsNullOrWhiteSpace(slot.Building) ? slot.Building : null);
                int? cap = roomMeta is { Capacity: > 0 } ? roomMeta.Capacity : null;
                bucket = (resolvedId, displayName, building, cap, []);
                physicalBuckets[bucketKey] = bucket;
                physicalOrder.Add(bucketKey);
            }

            bucket.Slots.Add(slot);
        }

        // If the class has no slotted physical rooms yet, still fall back to its assigned primary room
        // so registrars can inspect current occupancy gaps before adding slots.
        if (physicalOrder.Count == 0
            && onlineSlots.Count == 0
            && tbaSlots.Count == 0
            && !IsMissingValue(detail.RoomName)
            && !(detail.RoomName ?? string.Empty).Contains("online", StringComparison.OrdinalIgnoreCase))
        {
            var fallbackName = detail.RoomName!.Trim();
            var resolvedId = ResolveRoomId(null, fallbackName, roomById, roomByName);
            var roomMeta = !string.IsNullOrWhiteSpace(resolvedId) && roomById.TryGetValue(resolvedId, out var r)
                ? r
                : (roomByName.TryGetValue(fallbackName, out var rByName) ? rByName : null);
            var bucketKey = !string.IsNullOrWhiteSpace(resolvedId)
                ? $"room:{resolvedId}"
                : $"room-name:{fallbackName.ToLowerInvariant()}";
            var building = !string.IsNullOrWhiteSpace(roomMeta?.Building) ? roomMeta!.Building : detail.Building;
            int? cap = roomMeta is { Capacity: > 0 } ? roomMeta.Capacity : null;
            physicalBuckets[bucketKey] = (resolvedId, roomMeta?.Name ?? fallbackName, building, cap, []);
            physicalOrder.Add(bucketKey);
        }

        var tabs = new List<ClassRoomTimetableTab>();

        foreach (var key in physicalOrder)
        {
            var b = physicalBuckets[key];
            var otherSlots = FindOtherRoomSlots(detail.Id, b.RoomId, b.RoomName, campusSchedules, roomById, roomByName);
            tabs.Add(new ClassRoomTimetableTab(
                Key: key,
                Title: b.RoomName,
                RoomId: b.RoomId,
                RoomName: b.RoomName,
                Building: b.Building,
                RoomCapacity: b.Capacity,
                IsPhysicalRoom: true,
                IsAllClassSlotsTab: false,
                CurrentClassSlots: b.Slots,
                OtherRoomSlots: otherSlots));
        }

        if (onlineSlots.Count > 0)
        {
            tabs.Add(new ClassRoomTimetableTab(
                Key: OnlineTabKey,
                Title: "Online",
                RoomId: null,
                RoomName: "Online",
                Building: null,
                RoomCapacity: null,
                IsPhysicalRoom: false,
                IsAllClassSlotsTab: false,
                CurrentClassSlots: onlineSlots,
                OtherRoomSlots: []));
        }

        if (tbaSlots.Count > 0)
        {
            tabs.Add(new ClassRoomTimetableTab(
                Key: TbaTabKey,
                Title: "Room TBA",
                RoomId: null,
                RoomName: "Room TBA",
                Building: null,
                RoomCapacity: null,
                IsPhysicalRoom: false,
                IsAllClassSlotsTab: false,
                CurrentClassSlots: tbaSlots,
                OtherRoomSlots: []));
        }

        // When a class spans 2+ rooms/venues, append an "All Class Slots" tab for a combined class-only view.
        if (tabs.Count > 1)
        {
            tabs.Add(new ClassRoomTimetableTab(
                Key: AllTabKey,
                Title: "All Class Slots",
                RoomId: null,
                RoomName: null,
                Building: null,
                RoomCapacity: null,
                IsPhysicalRoom: false,
                IsAllClassSlotsTab: true,
                CurrentClassSlots: sortedClassSlots,
                OtherRoomSlots: []));
        }
        else if (tabs.Count == 0)
        {
            tabs.Add(new ClassRoomTimetableTab(
                Key: AllTabKey,
                Title: "Class Schedule",
                RoomId: null,
                RoomName: null,
                Building: null,
                RoomCapacity: null,
                IsPhysicalRoom: false,
                IsAllClassSlotsTab: true,
                CurrentClassSlots: sortedClassSlots,
                OtherRoomSlots: []));
        }

        return tabs;
    }

    public static ClassTabTimetableBuildResult BuildTabTimetableInputs(
        ClassDetailDto detail,
        ClassRoomTimetableTab tab,
        bool includeOtherRoomSchedules)
    {
        var inputs = new List<TimetableSubjectInput>();
        var lookup = new Dictionary<(string SubjectKey, int SlotIndex), ClassTimetableSlotMeta>();
        var currentPlottedCount = 0;
        var otherPlottedCount = 0;

        // 1. Highlighted current class slots for this tab
        var currentKey = $"current:{detail.Id}";
        var currentDtoSlots = new List<ScheduleSlotDto>();
        foreach (var slot in tab.CurrentClassSlots)
        {
            var dto = ClassDossierSchedule.ToTimetableSlot(slot);
            if (!IsPlottable(dto)) continue;
            var slotIdx = currentDtoSlots.Count;
            currentDtoSlots.Add(dto);
            lookup[(currentKey, slotIdx)] = new ClassTimetableSlotMeta(slot, IsCurrentClass: true, currentKey, slotIdx);
            currentPlottedCount++;
        }

        if (currentDtoSlots.Count > 0)
        {
            inputs.Add(new TimetableSubjectInput(
                SubjectKey: currentKey,
                SubjectCode: detail.SubjectCode,
                SubjectTitle: detail.SubjectTitle,
                Section: detail.Section,
                Instructor: string.IsNullOrWhiteSpace(detail.FacultyName) ? "TBA" : detail.FacultyName,
                Schedules: currentDtoSlots,
                PaletteIndex: 0,
                HasSeat: true,
                IsMuted: false));
        }

        // 2. Unhighlighted / grayed-out sibling room schedules
        if (includeOtherRoomSchedules && tab.IsPhysicalRoom && tab.OtherRoomSlots.Count > 0)
        {
            var otherGroups = tab.OtherRoomSlots
                .GroupBy(s => string.IsNullOrWhiteSpace(s.ClassId) ? $"slot:{s.Id}" : s.ClassId, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.First().SubjectCode, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.First().Section, StringComparer.OrdinalIgnoreCase);

            foreach (var grp in otherGroups)
            {
                var subjectKey = $"room-other:{grp.Key}";
                var dtoSlots = new List<ScheduleSlotDto>();
                CampusScheduleSlotDto? representative = null;

                foreach (var slot in SortSlotsChronologically(grp.ToList()))
                {
                    var dto = ClassDossierSchedule.ToTimetableSlot(slot);
                    if (!IsPlottable(dto)) continue;
                    representative ??= slot;
                    var slotIdx = dtoSlots.Count;
                    dtoSlots.Add(dto);
                    lookup[(subjectKey, slotIdx)] = new ClassTimetableSlotMeta(slot, IsCurrentClass: false, subjectKey, slotIdx);
                    otherPlottedCount++;
                }

                if (dtoSlots.Count == 0 || representative is null) continue;

                inputs.Add(new TimetableSubjectInput(
                    SubjectKey: subjectKey,
                    SubjectCode: string.IsNullOrWhiteSpace(representative.SubjectCode) ? "CLASS" : representative.SubjectCode,
                    SubjectTitle: string.IsNullOrWhiteSpace(representative.SubjectTitle) ? "Scheduled Class" : representative.SubjectTitle,
                    Section: representative.Section ?? string.Empty,
                    Instructor: string.IsNullOrWhiteSpace(representative.FacultyName) ? "TBA" : representative.FacultyName,
                    Schedules: dtoSlots,
                    PaletteIndex: 0,
                    HasSeat: true,
                    IsMuted: true));
            }
        }

        return new ClassTabTimetableBuildResult(inputs, lookup, currentPlottedCount, otherPlottedCount);
    }

    public static string FormatScheduleClipboardText(CampusScheduleSlotDto slot)
    {
        var code = string.IsNullOrWhiteSpace(slot.SubjectCode) ? "CLASS" : slot.SubjectCode.Trim();
        var section = string.IsNullOrWhiteSpace(slot.Section) ? string.Empty : $" (Sec {slot.Section.Trim()})";
        var title = string.IsNullOrWhiteSpace(slot.SubjectTitle) ? string.Empty : $" — {slot.SubjectTitle.Trim()}";
        var day = ScheduleConflictEngine.NormalizeDay(slot.Day);
        if (string.IsNullOrWhiteSpace(day)) day = slot.Day;
        var time = !string.IsNullOrWhiteSpace(slot.TimeRange)
            ? slot.TimeRange.Trim()
            : $"{slot.StartTime24 ?? slot.StartTime ?? "TBA"}–{slot.EndTime24 ?? slot.EndTime ?? ""}".TrimEnd('–');
        var room = slot.IsOnline
            ? (string.IsNullOrWhiteSpace(slot.DeliveryMode) ? "Online" : slot.DeliveryMode.Trim())
            : (string.IsNullOrWhiteSpace(slot.RoomName) ? "Room TBA" : slot.RoomName.Trim());
        var instructor = string.IsNullOrWhiteSpace(slot.FacultyName) ? "TBA" : slot.FacultyName.Trim();

        return $"{code}{section}{title} | {day} {time} | {room} | Instructor: {instructor}";
    }

    private static List<CampusScheduleSlotDto> FindOtherRoomSlots(
        string currentClassId,
        string? targetRoomId,
        string? targetRoomName,
        IReadOnlyList<CampusScheduleSlotDto> campusSchedules,
        Dictionary<string, ClassRoomDto> roomById,
        Dictionary<string, ClassRoomDto> roomByName)
    {
        var results = new List<CampusScheduleSlotDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var slot in campusSchedules)
        {
            if (!slot.IsActiveSlot || slot.IsOnline) continue;
            if (string.Equals(slot.ClassId, currentClassId, StringComparison.OrdinalIgnoreCase)) continue;

            if (!MatchesRoom(slot, targetRoomId, targetRoomName, roomById, roomByName)) continue;

            var dto = ClassDossierSchedule.ToTimetableSlot(slot);
            if (!IsPlottable(dto)) continue;

            if (!string.IsNullOrWhiteSpace(slot.Id) && !seenIds.Add(slot.Id.Trim()))
            {
                continue;
            }

            results.Add(slot);
        }

        return SortSlotsChronologically(results);
    }

    private static bool MatchesRoom(
        CampusScheduleSlotDto slot,
        string? targetRoomId,
        string? targetRoomName,
        Dictionary<string, ClassRoomDto> roomById,
        Dictionary<string, ClassRoomDto> roomByName)
    {
        var slotRoomId = ResolveRoomId(slot.RoomId, slot.RoomName, roomById, roomByName);
        if (!string.IsNullOrWhiteSpace(targetRoomId) && !string.IsNullOrWhiteSpace(slotRoomId))
        {
            return string.Equals(targetRoomId.Trim(), slotRoomId.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        return !IsMissingValue(targetRoomName)
            && !IsMissingValue(slot.RoomName)
            && string.Equals(targetRoomName!.Trim(), slot.RoomName!.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static (Dictionary<string, ClassRoomDto> ById, Dictionary<string, ClassRoomDto> ByName) IndexRooms(
        IReadOnlyList<ClassRoomDto> availableRooms)
    {
        var byId = new Dictionary<string, ClassRoomDto>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, ClassRoomDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var room in availableRooms)
        {
            if (!string.IsNullOrWhiteSpace(room.Id) && !byId.ContainsKey(room.Id.Trim()))
            {
                byId[room.Id.Trim()] = room;
            }

            if (!IsMissingValue(room.Name) && !byName.ContainsKey(room.Name.Trim()))
            {
                byName[room.Name.Trim()] = room;
            }
        }

        return (byId, byName);
    }

    private static string? ResolveRoomId(
        string? rawRoomId,
        string? rawRoomName,
        Dictionary<string, ClassRoomDto> roomById,
        Dictionary<string, ClassRoomDto> roomByName)
    {
        if (!string.IsNullOrWhiteSpace(rawRoomId))
        {
            var trimmed = rawRoomId.Trim();
            return roomById.TryGetValue(trimmed, out var matched) ? matched.Id.Trim() : trimmed;
        }

        if (!IsMissingValue(rawRoomName) && roomByName.TryGetValue(rawRoomName!.Trim(), out var byName))
        {
            return byName.Id.Trim();
        }

        return null;
    }

    private static List<CampusScheduleSlotDto> SortSlotsChronologically(IReadOnlyList<CampusScheduleSlotDto> slots) =>
        slots
            .OrderBy(s =>
            {
                var day = ScheduleConflictEngine.NormalizeDay(s.Day);
                return DayOrder.TryGetValue(day, out var rank) ? rank : 99;
            })
            .ThenBy(s =>
            {
                var dto = ClassDossierSchedule.ToTimetableSlot(s);
                var start = ScheduleConflictEngine.ParseTimeToMinutes(dto.StartTime);
                return start >= 0 ? start : int.MaxValue;
            })
            .ThenBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool IsPlottable(ScheduleSlotDto slot)
    {
        var day = ScheduleConflictEngine.NormalizeDay(slot.Day);
        if (!DayOrder.ContainsKey(day)) return false;
        var start = ScheduleConflictEngine.ParseTimeToMinutes(slot.StartTime);
        var end = ScheduleConflictEngine.ParseTimeToMinutes(slot.EndTime);
        return start >= 0 && end > start;
    }

    private static bool IsMissingValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var v = value.Trim();
        return v.Equals("TBA", StringComparison.OrdinalIgnoreCase)
            || v.Equals("Unassigned", StringComparison.OrdinalIgnoreCase)
            || v.Equals("N/A", StringComparison.OrdinalIgnoreCase)
            || v == "—";
    }
}
