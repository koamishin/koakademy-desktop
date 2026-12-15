using System.Globalization;
using System.Text.RegularExpressions;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Scheduling;

public sealed record TimetableSubjectInput(
    string SubjectKey,
    string SubjectCode,
    string SubjectTitle,
    string Section,
    string Instructor,
    List<ScheduleSlotDto> Schedules,
    int PaletteIndex,
    bool HasSeat = true,
    bool IsMuted = false);

public sealed record ScheduleConflictDto(
    string SubjectAKey,
    string SubjectACode,
    string SubjectBKey,
    string SubjectBCode,
    string Day,
    string OverlapWindow,
    int SlotAIndex,
    int SlotBIndex);

public sealed record PositionedTimetableBlock(
    string Id,
    string SubjectKey,
    string SubjectCode,
    string SubjectTitle,
    string Section,
    string Instructor,
    string Day,
    int StartMin,
    int EndMin,
    string TimeLabel,
    string? RoomLabel,
    bool IsOnline,
    bool ChecksConflicts,
    bool HasConflict,
    int PaletteIndex,
    int Lane,
    int LaneCount,
    bool IsMuted = false,
    int SlotIndex = 0);

public static partial class ScheduleConflictEngine
{
    public static readonly (string Key, string Short)[] WeekDays =
    [
        ("Monday", "Mon"),
        ("Tuesday", "Tue"),
        ("Wednesday", "Wed"),
        ("Thursday", "Thu"),
        ("Friday", "Fri"),
        ("Saturday", "Sat"),
        ("Sunday", "Sun"),
    ];

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}[T\s]+(.+)$")]
    private static partial Regex IsoDatePrefixRegex();

    [GeneratedRegex(@"^(\d{1,2}):(\d{2})(?::\d{2})?\s*(AM|PM)$", RegexOptions.IgnoreCase)]
    private static partial Regex Time12Regex();

    [GeneratedRegex(@"^(\d{1,2}):(\d{2})")]
    private static partial Regex Time24Regex();

    public static string NormalizeDay(string? day)
    {
        if (string.IsNullOrWhiteSpace(day))
        {
            return string.Empty;
        }

        var trimmed = day.Trim();
        var prefix = trimmed.Length >= 3 ? trimmed[..3].ToLowerInvariant() : trimmed.ToLowerInvariant();
        return prefix switch
        {
            "mon" => "Monday",
            "tue" => "Tuesday",
            "wed" => "Wednesday",
            "thu" => "Thursday",
            "fri" => "Friday",
            "sat" => "Saturday",
            "sun" => "Sunday",
            _ => trimmed,
        };
    }

    public static int ParseTimeToMinutes(string? time)
    {
        if (string.IsNullOrWhiteSpace(time))
        {
            return -1;
        }

        var clean = time.Trim().ToUpperInvariant();
        var iso = IsoDatePrefixRegex().Match(clean);
        if (iso.Success)
        {
            clean = iso.Groups[1].Value.Trim();
        }

        var m12 = Time12Regex().Match(clean);
        if (m12.Success)
        {
            var h = int.Parse(m12.Groups[1].Value, CultureInfo.InvariantCulture);
            var m = int.Parse(m12.Groups[2].Value, CultureInfo.InvariantCulture);
            var period = m12.Groups[3].Value;
            if (period == "PM" && h < 12) h += 12;
            if (period == "AM" && h == 12) h = 0;
            return (h * 60) + m;
        }

        var m24 = Time24Regex().Match(clean);
        if (m24.Success)
        {
            var h = int.Parse(m24.Groups[1].Value, CultureInfo.InvariantCulture);
            var m = int.Parse(m24.Groups[2].Value, CultureInfo.InvariantCulture);
            return (h * 60) + m;
        }

        return -1;
    }

    public static string FormatHourAxis(int hour24)
    {
        var period = hour24 >= 12 ? "PM" : "AM";
        var h12 = hour24 % 12 == 0 ? 12 : hour24 % 12;
        return $"{h12} {period}";
    }

    public static string FormatCompactTime(int minutes)
    {
        var h24 = minutes / 60;
        var m = minutes % 60;
        var period = h24 >= 12 ? "p" : "a";
        var h12 = h24 % 12 == 0 ? 12 : h24 % 12;
        return m == 0 ? $"{h12}{period}" : $"{h12}:{m:00}{period}";
    }

    public static string FormatFullTime(int minutes)
    {
        var h24 = minutes / 60;
        var m = minutes % 60;
        var period = h24 >= 12 ? "PM" : "AM";
        var h12 = h24 % 12 == 0 ? 12 : h24 % 12;
        return $"{h12}:{m:00} {period}";
    }

    public static string? SlotsOverlap(ScheduleSlotDto a, ScheduleSlotDto b)
    {
        if (!a.ChecksTimeConflicts || !b.ChecksTimeConflicts)
        {
            return null;
        }

        var dayA = NormalizeDay(a.Day);
        var dayB = NormalizeDay(b.Day);
        if (string.IsNullOrEmpty(dayA) || !string.Equals(dayA, dayB, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var startA = ParseTimeToMinutes(a.StartTime);
        var endA = ParseTimeToMinutes(a.EndTime);
        var startB = ParseTimeToMinutes(b.StartTime);
        var endB = ParseTimeToMinutes(b.EndTime);
        if (startA < 0 || endA <= startA || startB < 0 || endB <= startB)
        {
            return null;
        }

        var overlapStart = Math.Max(startA, startB);
        var overlapEnd = Math.Min(endA, endB);
        if (overlapStart < overlapEnd)
        {
            var shortDay = dayA.Length >= 3 ? dayA[..3] : dayA;
            return $"{shortDay} {FormatFullTime(overlapStart)}–{FormatFullTime(overlapEnd)}";
        }

        return null;
    }

    public static List<ScheduleConflictDto> DetectConflicts(IReadOnlyList<TimetableSubjectInput> items)
    {
        var found = new List<ScheduleConflictDto>();
        for (var i = 0; i < items.Count; i++)
        {
            var a = items[i];
            if (a.Schedules is null || a.Schedules.Count == 0) continue;

            for (var j = i + 1; j < items.Count; j++)
            {
                var b = items[j];
                if (b.Schedules is null || b.Schedules.Count == 0) continue;

                for (var sA = 0; sA < a.Schedules.Count; sA++)
                {
                    var slotA = a.Schedules[sA];
                    for (var sB = 0; sB < b.Schedules.Count; sB++)
                    {
                        var slotB = b.Schedules[sB];
                        var overlap = SlotsOverlap(slotA, slotB);
                        if (overlap is not null)
                        {
                            found.Add(new ScheduleConflictDto(
                                a.SubjectKey,
                                a.SubjectCode,
                                b.SubjectKey,
                                b.SubjectCode,
                                NormalizeDay(slotA.Day),
                                overlap,
                                sA,
                                sB));
                        }
                    }
                }
            }
        }

        return found;
    }

    public static List<string> FindCandidateSectionConflicts(
        string subjectKey,
        IntakeSectionDto candidate,
        IReadOnlyList<TimetableSubjectInput> otherItems)
    {
        if (candidate.Schedules is null || candidate.Schedules.Count == 0)
        {
            return [];
        }

        var warnings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in otherItems)
        {
            if (string.Equals(other.SubjectKey, subjectKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (other.Schedules is null || other.Schedules.Count == 0) continue;

            foreach (var slotA in candidate.Schedules)
            {
                foreach (var slotB in other.Schedules)
                {
                    var overlap = SlotsOverlap(slotA, slotB);
                    if (overlap is not null)
                    {
                        warnings.Add($"{other.SubjectCode} ({overlap})");
                    }
                }
            }
        }

        return warnings.ToList();
    }

    public sealed record RawDayBlock(
        string Id,
        string SubjectKey,
        string SubjectCode,
        string SubjectTitle,
        string Section,
        string Instructor,
        string Day,
        int StartMin,
        int EndMin,
        string TimeLabel,
        string? RoomLabel,
        bool IsOnline,
        bool ChecksConflicts,
        bool HasConflict,
        int PaletteIndex,
        bool IsMuted = false,
        int SlotIndex = 0);

    public static List<PositionedTimetableBlock> LayoutDayBlocks(IReadOnlyList<RawDayBlock> blocks)
    {
        if (blocks.Count == 0)
        {
            return [];
        }

        var sorted = blocks
            .OrderBy(b => b.StartMin)
            .ThenBy(b => b.IsMuted ? 1 : 0)
            .ThenByDescending(b => b.EndMin)
            .ToList();

        // Group overlapping blocks into connected clusters
        var clusters = new List<List<RawDayBlock>>();
        var currentCluster = new List<RawDayBlock>();
        var clusterEnd = -1;

        foreach (var block in sorted)
        {
            if (currentCluster.Count == 0 || block.StartMin < clusterEnd)
            {
                currentCluster.Add(block);
                clusterEnd = Math.Max(clusterEnd, block.EndMin);
            }
            else
            {
                clusters.Add(currentCluster);
                currentCluster = [block];
                clusterEnd = block.EndMin;
            }
        }

        if (currentCluster.Count > 0)
        {
            clusters.Add(currentCluster);
        }

        var positioned = new List<PositionedTimetableBlock>();
        foreach (var cluster in clusters)
        {
            var laneEnds = new List<int>();
            var assigned = new List<(RawDayBlock Block, int Lane)>();

            foreach (var block in cluster)
            {
                var laneIndex = laneEnds.FindIndex(end => end <= block.StartMin);
                if (laneIndex < 0)
                {
                    laneIndex = laneEnds.Count;
                    laneEnds.Add(block.EndMin);
                }
                else
                {
                    laneEnds[laneIndex] = block.EndMin;
                }

                assigned.Add((block, laneIndex));
            }

            var totalLanes = Math.Max(1, laneEnds.Count);
            foreach (var (b, lane) in assigned)
            {
                positioned.Add(new PositionedTimetableBlock(
                    b.Id,
                    b.SubjectKey,
                    b.SubjectCode,
                    b.SubjectTitle,
                    b.Section,
                    b.Instructor,
                    b.Day,
                    b.StartMin,
                    b.EndMin,
                    b.TimeLabel,
                    b.RoomLabel,
                    b.IsOnline,
                    b.ChecksConflicts,
                    b.HasConflict,
                    b.PaletteIndex,
                    lane,
                    totalLanes,
                    b.IsMuted,
                    b.SlotIndex));
            }
        }

        return positioned;
    }
}
