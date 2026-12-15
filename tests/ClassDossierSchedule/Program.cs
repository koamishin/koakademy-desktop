using System.Globalization;
using System.Text.Json;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Academics;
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

// ───────────────────────────────────────────────────────────────────────────
// Class Details Editor & Update Payload Tests
// ───────────────────────────────────────────────────────────────────────────

Check(ClassDetailsEditorHelper.NormalizeDeliveryModeRaw("Face To Face") == "face_to_face", "Normalizes Face To Face");
Check(ClassDetailsEditorHelper.NormalizeDeliveryModeRaw("Online Synchronous") == "online_synchronous", "Normalizes Online Synchronous");
Check(ClassDetailsEditorHelper.NormalizeDeliveryModeRaw("online_asynchronous") == "online", "Normalizes Online Asynchronous to server token");
Check(ClassDetailsEditorHelper.NormalizeDeliveryModeRaw("Online") == "online", "Normalizes Online");
Check(ClassDetailsEditorHelper.IsOnlineDelivery("online_synchronous") && !ClassDetailsEditorHelper.IsOnlineDelivery("face_to_face"), "Detects online delivery accurately");

var testFaculty = new List<FacultyItemDto>
{
    new("fac-uuid-1", "FAC-001", "Prof. Cruz", "cruz@school.edu", "CS", "Instructor", "Active", 3),
    new("fac-uuid-2", "FAC-002", "Prof. Santos", "santos@school.edu", "IT", "Assistant Professor", "Active", 4),
};

var dossierForEdit = new ClassDossierBundle(
    Detail: singleRoomDetail with { Capacity = 40, EnrolledCount = 32, DeliveryMode = "Face to Face", SchoolYear = "2026-2027", Semester = 2 },
    Enrollments: [],
    Schedules: [campusFeed[0] with { FacultyId = "", RoomId = "" }],
    Posts: [],
    GradeStats: null,
    ReleaseStatus: null,
    SiblingSections: [],
    AvailableRooms: rooms,
    AllCampusSchedules: campusFeed,
    HasConflict: false,
    ConflictSummary: null,
    ScheduledHours: 2,
    AvailableFaculty: testFaculty);

var snapshot = ClassDetailsEditorHelper.FromDossierBundle(dossierForEdit);
Check(snapshot.ClassId == 50 && snapshot.SubjectCode == "PATHFIT 4" && snapshot.Section == "BSCS-2A", "Dossier snapshot extracts identity");
Check(snapshot.FacultyId == "fac-uuid-1", "Dossier snapshot resolves faculty UUID by name when ID is absent");
Check(snapshot.RoomId == 10, "Dossier snapshot resolves primary room integer ID by name");
Check(snapshot.DeliveryModeRaw == "face_to_face" && snapshot.MaximumSlots == 40 && snapshot.EnrolledCount == 32, "Dossier snapshot captures delivery and seat counts");

var unchangedDraft = new ClassDetailsEditDraft(
    snapshot.SubjectCode, snapshot.Section, snapshot.FacultyId, snapshot.RoomId,
    snapshot.DeliveryModeRaw, snapshot.MaximumSlots, snapshot.Classification, snapshot.AcademicYear, snapshot.GradeLevel);
Check(!ClassDetailsEditorHelper.HasChanges(unchangedDraft, snapshot), "Unchanged draft reports no dirty changes");

var reassignedDraft = unchangedDraft with { FacultyId = "fac-uuid-2", MaximumSlots = 45 };
Check(ClassDetailsEditorHelper.HasChanges(reassignedDraft, snapshot), "Faculty and capacity edits trigger dirty state");

var (badCodeReq, badCodeErr) = ClassDetailsEditorHelper.ValidateAndBuildRequest(unchangedDraft with { SubjectCode = "   " }, snapshot);
Check(badCodeReq is null && !string.IsNullOrWhiteSpace(badCodeErr), "Blank subject code is rejected");

var (badCapReq, badCapErr) = ClassDetailsEditorHelper.ValidateAndBuildRequest(unchangedDraft with { MaximumSlots = 0 }, snapshot);
Check(badCapReq is null && !string.IsNullOrWhiteSpace(badCapErr), "Zero capacity is rejected");

// Switching to online clears room_id and unassigning faculty sends explicit JSON null (not omitted!)
var clearOnlineDraft = unchangedDraft with { FacultyId = null, DeliveryModeRaw = "online_synchronous", RoomId = 10 };
Check(ClassDetailsEditorHelper.HasChanges(clearOnlineDraft, snapshot), "Clearing faculty and switching to online marks dirty");
var (clearReq, clearErr) = ClassDetailsEditorHelper.ValidateAndBuildRequest(clearOnlineDraft, snapshot);
Check(clearReq is not null && clearErr is null && clearReq.FacultyId is null && clearReq.RoomId is null && clearReq.DeliveryMode == "online_synchronous",
    "Online delivery clears room_id and preserves explicit unassigned faculty_id");

var serialized = JsonSerializer.Serialize(clearReq!, ClassManagementJsonContext.Default.UpdateClassDetailsRequest);
using (var doc = JsonDocument.Parse(serialized))
{
    var root = doc.RootElement;
    Check(root.TryGetProperty("faculty_id", out var facProp) && facProp.ValueKind == JsonValueKind.Null,
        "Serialized UpdateClassDetailsRequest emits explicit null for faculty_id even under WhenWritingNull");
    Check(root.TryGetProperty("room_id", out var roomProp) && roomProp.ValueKind == JsonValueKind.Null,
        "Serialized UpdateClassDetailsRequest emits explicit null for room_id even under WhenWritingNull");
    Check(root.GetProperty("delivery_mode").GetString() == "online_synchronous",
        "Serialized UpdateClassDetailsRequest uses Laravel delivery_mode token");
    Check(root.GetProperty("maximum_slots").GetInt32() == 40,
        "Serialized UpdateClassDetailsRequest includes maximum_slots integer");
}

// Program/Course -> Subject cascading & SHS track/strand/subject checks
var testCatalog = new ClassFormOptionsDto(
    Courses:
    [
        new(1, "BSCS", "Computer Science", "2024", "BSCS (2024)"),
        new(2, "BSIT", "Information Technology", "2024", "BSIT (2024)"),
    ],
    Subjects:
    [
        new(101, "CS 301", "Software Engineering", 1, "BSCS", 3, "1", 3),
        new(102, "IT 301", "Systems Integration", 2, "BSIT", 3, "1", 3),
        new(103, "IT 101", "Intro to IT", 2, "BSIT", 1, "1", 3),
    ],
    ShsTracks: [new(1, "Academic Track")],
    ShsStrands: [new(11, 1, "STEM")],
    ShsSubjects: [new(501, 11, "STEM 111", "Pre-Calculus", "11")]);

Check(ClassDetailsEditorHelper.FilterSubjectsForCourses(testCatalog.Subjects, [1]).Select(s => s.Id).SequenceEqual([101]),
    "Course filter returns only subjects belonging to selected programs");
Check(ClassDetailsEditorHelper.PruneInvalidSubjectIds([101, 102], testCatalog.Subjects, [1]).SequenceEqual([101]),
    "Removing a program prunes subjects belonging to the removed program");
Check(ClassDetailsEditorHelper.BuildAutoSubjectCode([101, 102], testCatalog.Subjects) == "CS 301, IT 301",
    "Auto subject code joins unique selected subject codes like the Web Portal");
Check(ClassDetailsEditorHelper.InferUnanimousAcademicYear([101, 102], testCatalog.Subjects) == "3",
    "Unanimous curriculum year is inferred across shared subjects");
Check(ClassDetailsEditorHelper.InferUnanimousAcademicYear([101, 103], testCatalog.Subjects) is null,
    "Mixed curriculum years do not force a single academic year");

var mismatchedDraft = unchangedDraft with { CourseCodes = [1], SubjectIds = [102] };
var (mismatchReq, mismatchErr) = ClassDetailsEditorHelper.ValidateAndBuildRequest(mismatchedDraft, snapshot, testCatalog);
Check(mismatchReq is null && !string.IsNullOrWhiteSpace(mismatchErr),
    "Rejects subject that does not belong to selected programs");

var validProgramDraft = unchangedDraft with { SubjectCode = "", CourseCodes = [1, 2], SubjectIds = [101, 102] };
var (programReq, programErr) = ClassDetailsEditorHelper.ValidateAndBuildRequest(validProgramDraft, snapshot, testCatalog);
Check(programReq is not null && programErr is null
    && programReq.SubjectCode == "CS 301, IT 301"
    && programReq.SubjectId == 101
    && programReq.AcademicYear == "3"
    && programReq.CourseCodes is not null && programReq.CourseCodes.SequenceEqual([1, 2])
    && programReq.SubjectIds is not null && programReq.SubjectIds.SequenceEqual([101, 102]),
    "Builds complete college curriculum update payload matching Web Portal");

var progJson = JsonSerializer.Serialize(programReq!, ClassManagementJsonContext.Default.UpdateClassDetailsRequest);
using (var doc2 = JsonDocument.Parse(progJson))
{
    var r2 = doc2.RootElement;
    Check(r2.GetProperty("course_codes").EnumerateArray().Select(e => e.GetInt32()).SequenceEqual([1, 2]),
        "Serialized payload includes course_codes int array");
    Check(r2.GetProperty("subject_ids").EnumerateArray().Select(e => e.GetInt32()).SequenceEqual([101, 102]),
        "Serialized payload includes subject_ids int array");
    Check(r2.GetProperty("subject_id").GetInt32() == 101,
        "Serialized payload sets primary subject_id to first selected subject");
}

Check(ClassDetailsEditorHelper.FilterStrandsForTrack(testCatalog.ShsStrands, 1).Count == 1
    && ClassDetailsEditorHelper.FilterShsSubjectsForStrand(testCatalog.ShsSubjects, 11).Single().Code == "STEM 111",
    "SHS cascading track -> strand -> subject filters work accurately");

var shsSwitchDraft = unchangedDraft with
{
    Classification = "shs",
    SubjectCode = "STEM 111",
    ShsTrackId = 1,
    ShsStrandId = null,
    GradeLevel = "Grade 11",
};
var (shsReq, shsErr) = ClassDetailsEditorHelper.ValidateAndBuildRequest(shsSwitchDraft, snapshot, testCatalog);
Check(shsReq is not null && shsErr is null && shsReq.Classification == "shs" && shsReq.ShsTrackId == 1 && shsReq.ShsStrandId is null,
    "SHS update request builds cleanly with explicit track and cleared strand");
var shsJson = JsonSerializer.Serialize(shsReq!, ClassManagementJsonContext.Default.UpdateClassDetailsRequest);
using (var doc3 = JsonDocument.Parse(shsJson))
{
    var r3 = doc3.RootElement;
    Check(r3.GetProperty("shs_track_id").GetInt32() == 1, "Serialized SHS payload includes shs_track_id");
    Check(r3.TryGetProperty("shs_strand_id", out var strandProp) && strandProp.ValueKind == JsonValueKind.Null,
        "Serialized SHS payload emits explicit null for cleared shs_strand_id");
}

Console.WriteLine($"Passed {testCount} class dossier schedule & editor checks.");
