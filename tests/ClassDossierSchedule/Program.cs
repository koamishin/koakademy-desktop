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

Console.WriteLine($"Passed {testCount} class dossier schedule checks.");
