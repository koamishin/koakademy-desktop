using System.Globalization;
using System.Text.RegularExpressions;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Scheduling;

internal static partial class ClassDossierSchedule
{
    private static readonly string[] ClockFormats = ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss", "h:mm tt", "hh:mm tt", "h:mm:ss tt", "hh:mm:ss tt"];

    [GeneratedRegex(@"\s*[–—−-]\s*")]
    private static partial Regex RangeSeparator();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[T\s]+(?<clock>\d{1,2}:\d{2}(?::\d{2})?)(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})?$", RegexOptions.IgnoreCase)]
    private static partial Regex TimestampClock();

    public static List<CampusScheduleSlotDto> ResolveSlots(
        ClassDetailDto detail,
        List<CampusScheduleSlotDto>? workspaceSlots)
    {
        // The class detail response is authoritative. An explicit empty array
        // means a class has no meetings, even if the workspace cache is older.
        if (detail.Schedules is not { } detailSlots) return workspaceSlots ?? [];

        return detailSlots.Select(s => new CampusScheduleSlotDto(
            Id: s.Id,
            ClassId: detail.Id,
            Day: s.Day,
            RoomId: s.RoomId,
            StartTime24: s.StartTime24,
            EndTime24: s.EndTime24,
            TimeRange: s.TimeRange,
            SubjectCode: detail.SubjectCode,
            SubjectTitle: detail.SubjectTitle,
            Section: detail.Section,
            FacultyName: detail.FacultyName,
            RoomName: s.RoomName,
            Building: s.Building,
            DeliveryMode: s.DeliveryMode,
            DeliveryModeRaw: s.DeliveryModeRaw,
            Status: s.Status)).ToList();
    }

    public static double WeeklyHours(IEnumerable<CampusScheduleSlotDto> slots)
    {
        var minutes = slots.Sum(slot =>
            ScheduleConflictEngine.WeekDays.Any(day => day.Key == ScheduleConflictEngine.NormalizeDay(slot.Day))
            && ResolveTimes(slot) is { } range
                ? (range.End - range.Start).TotalMinutes
                : 0);
        return Math.Round(minutes / 60.0, 1);
    }

    public static ScheduleSlotDto ToTimetableSlot(CampusScheduleSlotDto slot)
    {
        var range = ResolveTimes(slot);
        return new ScheduleSlotDto(
            Day: ScheduleConflictEngine.NormalizeDay(slot.Day),
            StartTime: range?.Start.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
            EndTime: range?.End.ToString("HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
            TimeRange: slot.TimeRange,
            Room: slot.RoomName,
            DeliveryMode: slot.DeliveryModeRaw,
            DeliveryLabel: slot.DeliveryMode,
            IsOnline: slot.IsOnline,
            ChecksTimeConflicts: slot.IsActiveSlot && !slot.IsOnline);
    }

    private static (TimeOnly Start, TimeOnly End)? ResolveTimes(CampusScheduleSlotDto slot)
    {
        var explicitTimes = ParsePair(slot.StartTime24, slot.EndTime24)
            ?? ParsePair(slot.StartTime, slot.EndTime);
        if (explicitTimes is not null) return explicitTimes;

        // Older class detail payloads expose only a display range. Normalize it
        // for display and duration only; never fabricate edit metadata.
        if (string.IsNullOrWhiteSpace(slot.TimeRange)) return null;

        var parts = RangeSeparator().Split(slot.TimeRange);
        return parts.Length == 2 ? ParsePair(parts[0], parts[1]) : null;
    }

    private static (TimeOnly Start, TimeOnly End)? ParsePair(string? start, string? end)
    {
        var startTime = ParseClock(start);
        var endTime = ParseClock(end);
        return startTime is { } from && endTime is { } to && to > from
            ? (from, to)
            : null;
    }

    private static TimeOnly? ParseClock(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var text = value.Trim();
        // If a cached API row uses a full timestamp, keep its meeting wall-clock
        // time rather than shifting it to the computer's timezone.
        var timestamp = TimestampClock().Match(text);
        if (timestamp.Success) text = timestamp.Groups["clock"].Value;

        return TimeOnly.TryParseExact(text, ClockFormats, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var time)
            ? new TimeOnly(time.Hour, time.Minute)
            : null;
    }
}
