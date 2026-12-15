using System.Globalization;
using System.Text.Json;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Scheduling;

var testCount = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException(name);
    testCount++;
}

// Real serialization shape from legacy GET /api/v1/admin/records/classes/{id},
// with synthetic IDs/subject and no student data.
CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
var legacy = JsonSerializer.Deserialize(
    """
    {"data":{"id":"10","subject_code":"DEMO-1","subject_title":"Demo","section":"A","schedules":[
      {"id":"101","day":"Monday","time_range":"11:00 AM – 12:00 PM","room_name":"Room 201","delivery_mode":"Face To Face"},
      {"id":"102","day":"Wednesday","time_range":"11:00 AM – 12:00 PM","room_name":"Room 201","delivery_mode":"Face To Face"}
    ]}}
    """, AdminWorkspaceJsonContext.Default.ClassDetailEnvelope)!.Data!;
var slots = ClassDossierSchedule.ResolveSlots(legacy, null);
var grid = slots.Select(ClassDossierSchedule.ToTimetableSlot).ToList();

Check(grid.Select(s => s.Day).SequenceEqual(["Monday", "Wednesday"]), "Both meetings are mapped to their weekdays");
Check(grid.Count == 2 && grid.All(s => s.StartTime == "11:00" && s.EndTime == "12:00"), "Legacy range gives both blocks without locale conversion");
Check(grid.All(s => ScheduleConflictEngine.ParseTimeToMinutes(s.StartTime) == 660
    && ScheduleConflictEngine.ParseTimeToMinutes(s.EndTime) == 720), "The timetable engine places both meetings from 11:00 to noon");
Check(grid.All(s => s.Room == "Room 201"), "Room label is retained");
Check(ClassDossierSchedule.WeeklyHours(slots) == 2, "Two one-hour meetings total 2h/wk without workspace feed");
Check(slots.All(s => s.StartTime24 == null && s.RoomId == null && s.DeliveryModeRaw == null), "Legacy read fallback does not add edit metadata");

var structured = legacy with
{
    Schedules =
    [
        new("103", "mon", "11:00 AM – 12:00 PM", "Room 202", RoomId: "2",
            StartTime24: "13:15", EndTime24: "14:45", DeliveryModeRaw: "face_to_face", Status: "published"),
    ],
};
var modernSlots = ClassDossierSchedule.ResolveSlots(structured, slots);
var modernGrid = ClassDossierSchedule.ToTimetableSlot(modernSlots.Single());
Check(modernGrid.Day == "Monday" && modernGrid.StartTime == "13:15" && modernGrid.EndTime == "14:45", "Explicit times take precedence over label and workspace");
Check(modernSlots[0].RoomId == "2" && modernSlots[0].Status == "published", "Structured edit metadata is preserved");
Check(ClassDossierSchedule.WeeklyHours(modernSlots) == 1.5, "Weekly hours use the same explicit pair");
Check(ClassDossierSchedule.ResolveSlots(legacy with { Schedules = [] }, slots).Count == 0, "Empty detail stays empty instead of using stale workspace");
Check(ClassDossierSchedule.ResolveSlots(legacy with { Schedules = null }, slots).SequenceEqual(slots), "Omitted detail uses workspace fallback");

var cached = new CampusScheduleSlotDto("105", "10", Day: "Tue",
    StartTime: "2026-12-08T11:00:25+08:00", EndTime: "2026-12-08T12:00:05+08:00");
var cachedGrid = ClassDossierSchedule.ToTimetableSlot(cached);
Check(cachedGrid.Day == "Tuesday" && cachedGrid.StartTime == "11:00" && cachedGrid.EndTime == "12:00",
    "Cached timestamps preserve their original wall-clock minute");
Check(ClassDossierSchedule.WeeklyHours([cached]) == 1, "Cached timestamp hours use the same minutes as the grid");

foreach (var badRange in new[] { "", "TBA", "11:00 AM", "12:00 PM – 11:00 AM", "29:00 – 30:00", "9:60 AM – 11:00 AM", "11:00 AM – 12:00 PM – 1:00 PM", "9:00 AM – 9:00 AM" })
{
    var invalid = new CampusScheduleSlotDto("199", "10", Day: "Monday", TimeRange: badRange);
    Check(ClassDossierSchedule.ToTimetableSlot(invalid).StartTime == string.Empty && ClassDossierSchedule.WeeklyHours([invalid]) == 0, $"Invalid range is not plotted or counted: '{badRange}'");
}

var edge = new CampusScheduleSlotDto("104", "10", Day: "Sunday", TimeRange: "12:00 AM - 1:00 AM");
var edgeGrid = ClassDossierSchedule.ToTimetableSlot(edge);
Check(edgeGrid.StartTime == "00:00" && edgeGrid.EndTime == "01:00", "Midnight and ASCII separator normalize correctly");
Check(ClassDossierSchedule.WeeklyHours([edge with { Day = "TBA" }]) == 0, "An unknown meeting day does not count toward weekly hours");

var load = new ClassDossierLoad();
var requested = load.Begin(10);
Check(load.IsPending && load.IsCurrent(requested), "A switch marks the dossier pending");
Check(requested.MatchesClassId("10") && !requested.MatchesClassId("11") && !requested.MatchesClassId("CLASS-10"),
    "Only the requested server class ID can become active");
load.Invalidate();
var reopened = load.Begin(10);
Check(!load.IsCurrent(requested) && !load.Finish(requested) && load.IsCurrent(reopened),
    "A response from a prior page visit cannot overwrite or finish the new request, even for the same class");
Check(load.Finish(reopened) && !load.IsPending, "The active request completes and clears the loading state");

var selectedRows = new HashSet<int> { 101, 102 };
var batch = ClassDossierLoad.CaptureGradeBatch(10, selectedRows);
var otherSection = load.Begin(11);
selectedRows.Clear();
selectedRows.Add(201);
Check(batch.ClassId == 10 && batch.EnrollmentIds.ToHashSet().SetEquals([101, 102]),
    "A grade batch remains scoped to the starting section and original rows after selection changes");
Check(otherSection.MatchesClassId("11"), "An independent section switch targets its own class");
load.Finish(otherSection);

// ───────────────────────────────────────────────────────────────────────────
// Room Occupancy Overlay & Multi-Room Tab Tests
// ───────────────────────────────────────────────────────────────────────────

var rooms = new List<ClassRoomDto>
{
    new("10", "Room 301", "Main Academic", "Classroom", 40, true, 5),
    new("11", "Lab 204", "IT Wing", "Computer Lab", 35, true, 3),
};

var campusFeed = new List<CampusScheduleSlotDto>
{
    // Current class (ID 50) in Room 301 on Saturday
    new("500", "50", "10", "1", "Saturday", "Sat", "8:00 AM", "10:00 AM", "08:00", "10:00", "8:00 AM – 10:00 AM",
        "PATHFIT 4", "Physical Activities Toward Health and Fitness", "BSCS-2A", "Prof. Cruz", "Room 301", "Main Academic", "Face To Face", "face_to_face", "published", 32, 40),
    // Other active class in Room 301 (Monday)
    new("501", "51", "10", "2", "Monday", "Mon", "9:00 AM", "10:30 AM", "09:00", "10:30", "9:00 AM – 10:30 AM",
        "CS 101", "Intro to Computing", "BSCS-1A", "Prof. Santos", "Room 301", "Main Academic", "Face To Face", "face_to_face", "published", 35, 40),
    // Other active class in Room 301 matched by RoomName when RoomId is blank
    new("502", "52", "", "3", "Wednesday", "Wed", "1:00 PM", "3:00 PM", "13:00", "15:00", "1:00 PM – 3:00 PM",
        "GE 102", "Readings in Philippine History", "BSIT-1A", "Prof. Reyes", "Room 301", "Main Academic", "Face To Face", "face_to_face", "published", 28, 40),
    // Cancelled slot in Room 301 (must be excluded!)
    new("503", "53", "10", "4", "Tuesday", "Tue", "8:00 AM", "10:00 AM", "08:00", "10:00", "8:00 AM – 10:00 AM",
        "ENG 101", "Cancelled Class", "BSBA-1A", "Prof. Lim", "Room 301", "Main Academic", "Face To Face", "face_to_face", "cancelled", 10, 40),
    // Online slot referencing room name (must be excluded from physical room!)
    new("504", "54", "10", "5", "Thursday", "Thu", "8:00 AM", "10:00 AM", "08:00", "10:00", "8:00 AM – 10:00 AM",
        "GE 105", "Online Class", "BSCS-1B", "Prof. Tan", "Room 301", "", "Online Synchronous", "online_synchronous", "published", 30, 40),
    // Other active class in Lab 204
    new("505", "55", "11", "6", "Friday", "Fri", "1:00 PM", "3:00 PM", "13:00", "15:00", "1:00 PM – 3:00 PM",
        "IT 204", "Database Systems", "BSIT-2A", "Prof. Bautista", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 30, 35),
    // Overlapping clash in Lab 204 (clashes with multi-room class slot on Wed 10:00–12:00)
    new("506", "56", "11", "7", "Wednesday", "Wed", "10:30 AM", "12:00 PM", "10:30", "12:00", "10:30 AM – 12:00 PM",
        "CS 402", "Artificial Intelligence", "BSCS-4A", "TBA", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 22, 35),
};

// 1. Single-room class: 1 tab, includes only other active physical classes in Room 301 (no self, no cancelled, no online, no Lab 204)
var singleRoomDetail = new ClassDetailDto("50", "PATHFIT 4", "Physical Activities Toward Health and Fitness", "BSCS-2A", RoomName: "Room 301", FacultyName: "Prof. Cruz");
var singleRoomTabs = ClassDossierRoomTimetable.BuildTabs(singleRoomDetail, [campusFeed[0]], campusFeed, rooms);
Check(singleRoomTabs.Count == 1, "Single-room class produces 1 tab without extra room tabs");
Check(singleRoomTabs[0].IsPhysicalRoom && singleRoomTabs[0].RoomId == "10" && singleRoomTabs[0].RoomName == "Room 301", "Single-room tab carries canonical room metadata");
Check(singleRoomTabs[0].CurrentClassSlots.Count == 1, "Single-room tab contains current class slot");
Check(singleRoomTabs[0].OtherRoomSlots.Select(s => s.Id).SequenceEqual(["501", "502"]), "Single-room tab includes active sibling room slots (by ID or name) and excludes self/cancelled/online/other rooms");

var singleBuilt = ClassDossierRoomTimetable.BuildTabTimetableInputs(singleRoomDetail, singleRoomTabs[0], includeOtherRoomSchedules: true);
Check(singleBuilt.Inputs.Count == 3, "Timetable inputs contain 1 highlighted current class + 2 muted sibling room classes");
Check(!singleBuilt.Inputs[0].IsMuted && singleBuilt.Inputs.Skip(1).All(i => i.IsMuted), "Current class is highlighted while other room classes are muted");
Check(singleBuilt.CurrentClassPlottedSlots == 1 && singleBuilt.OtherRoomPlottedSlots == 2, "Plotted slot counters distinguish current vs muted room slots");
Check(singleBuilt.SlotLookup.Count == 3 && singleBuilt.SlotLookup.Values.Count(v => v.IsCurrentClass) == 1, "Slot lookup maps every plotted block for quick actions");
Check(ScheduleConflictEngine.DetectConflicts(singleBuilt.Inputs).Count == 0, "Non-overlapping sibling room schedules produce zero conflicts");

var singleHiddenOthers = ClassDossierRoomTimetable.BuildTabTimetableInputs(singleRoomDetail, singleRoomTabs[0], includeOtherRoomSchedules: false);
Check(singleHiddenOthers.Inputs.Count == 1 && !singleHiddenOthers.Inputs[0].IsMuted, "Toggling off room occupancy shows only the current class");

// 2. Multi-room class (Room 301 + Lab 204): produces Room 301 tab, Lab 204 tab, and All Class Slots tab
var multiSlotLab = new CampusScheduleSlotDto("509", "50", "11", "1", "Wednesday", "Wed", "10:00 AM", "12:00 PM", "10:00", "12:00", "10:00 AM – 12:00 PM",
    "PATHFIT 4", "Physical Activities Toward Health and Fitness", "BSCS-2A", "Prof. Cruz", "Lab 204", "IT Wing", "Face To Face", "face_to_face", "published", 32, 40);
var multiTabs = ClassDossierRoomTimetable.BuildTabs(singleRoomDetail, [campusFeed[0], multiSlotLab], campusFeed, rooms);
Check(multiTabs.Count == 3, "Multi-room class creates per-room tabs plus All Class Slots tab");
Check(multiTabs.Select(t => t.Title).SequenceEqual(["Lab 204", "Room 301", "All Class Slots"]), "Tabs are ordered chronologically by first weekly meeting then All Class Slots");
Check(multiTabs[0].CurrentClassSlots.Select(s => s.Id).SequenceEqual(["509"]), "Lab 204 tab holds only this class's Lab 204 slot");
Check(multiTabs[0].OtherRoomSlots.Select(s => s.Id).SequenceEqual(["506", "505"]), "Lab 204 tab holds only Lab 204 sibling schedules ordered chronologically");
Check(multiTabs[1].CurrentClassSlots.Select(s => s.Id).SequenceEqual(["500"]), "Room 301 tab holds only this class's Room 301 slot");
Check(multiTabs[1].OtherRoomSlots.Select(s => s.Id).SequenceEqual(["501", "502"]), "Room 301 tab holds only Room 301 sibling schedules");
Check(multiTabs[2].IsAllClassSlotsTab && multiTabs[2].CurrentClassSlots.Count == 2 && multiTabs[2].OtherRoomSlots.Count == 0, "All Class Slots tab shows all meetings of this class without cross-room clutter");

var labBuilt = ClassDossierRoomTimetable.BuildTabTimetableInputs(singleRoomDetail, multiTabs[0], includeOtherRoomSchedules: true);
var labConflicts = ScheduleConflictEngine.DetectConflicts(labBuilt.Inputs);
Check(labConflicts.Count == 1 && labConflicts[0].SubjectACode == "PATHFIT 4" && labConflicts[0].SubjectBCode == "CS 402", "Room clash between current class and muted sibling in Lab 204 is detected");

// Highlighted block claims lane 0 ahead of muted block when both start at the same time
var laneBlocks = ScheduleConflictEngine.LayoutDayBlocks([
    new("m1", "other", "CS 402", "AI", "A", "TBA", "Wednesday", 600, 720, "10a–12p", "Lab 204", false, true, true, 0, IsMuted: true, SlotIndex: 0),
    new("p1", "self", "PATHFIT 4", "PE", "A", "Cruz", "Wednesday", 600, 720, "10a–12p", "Lab 204", false, true, true, 0, IsMuted: false, SlotIndex: 0),
]);
Check(laneBlocks.Single(b => !b.IsMuted).Lane == 0 && laneBlocks.Single(b => b.IsMuted).Lane == 1, "Highlighted current class takes primary lane 0 ahead of overlapping muted block");

// 3. Hybrid class (Room 301 + Online): generates Room 301, Online, and All Class Slots tabs
var onlineSlot = new CampusScheduleSlotDto("510", "50", "", "1", "Monday", "Mon", "7:00 AM", "8:00 AM", "07:00", "08:00", "7:00 AM – 8:00 AM",
    "PATHFIT 4", "Physical Activities", "BSCS-2A", "Prof. Cruz", "Online", "", "Online Synchronous", "online_synchronous", "published", 32, 40);
var hybridTabs = ClassDossierRoomTimetable.BuildTabs(singleRoomDetail, [campusFeed[0], onlineSlot], campusFeed, rooms);
Check(hybridTabs.Select(t => t.Title).SequenceEqual(["Room 301", "Online", "All Class Slots"]), "Hybrid class produces physical room tab, Online tab, and All Class Slots tab");

// 4. Unscheduled class with assigned primary Room 301 still displays room occupancy gaps
var unscheduledTabs = ClassDossierRoomTimetable.BuildTabs(singleRoomDetail, [], campusFeed, rooms);
Check(unscheduledTabs.Count == 1 && unscheduledTabs[0].IsPhysicalRoom && unscheduledTabs[0].CurrentClassSlots.Count == 0 && unscheduledTabs[0].OtherRoomSlots.Count == 2,
    "Unscheduled class with primary room shows room occupancy so registrars can spot open slots");

// 5. Referenced room ID resolution & schedule merge deduplication
var refIds = ClassDossierRoomTimetable.ResolveReferencedRoomIds(singleRoomDetail, [campusFeed[0] with { RoomId = null }, multiSlotLab], rooms);
Check(refIds.SequenceEqual(["11", "10"]), "Referenced room IDs recover missing RoomId via AvailableRooms name lookup");
var mergedFeed = ClassDossierRoomTimetable.MergeCampusSchedules(
    [campusFeed[1]],
    [campusFeed[1] with { FacultyName = "Prof. Santos Updated" }, campusFeed[5]]);
Check(mergedFeed.Count == 2 && mergedFeed.Single(s => s.Id == "501").FacultyName == "Prof. Santos Updated",
    "MergeCampusSchedules deduplicates by ID and prefers fresh per-room results");

var clipText = ClassDossierRoomTimetable.FormatScheduleClipboardText(campusFeed[1]);
Check(clipText.Contains("CS 101") && clipText.Contains("Room 301") && clipText.Contains("Prof. Santos"),
    "Clipboard summary includes code, room, and instructor");

Console.WriteLine($"Passed {testCount} class dossier schedule checks.");
