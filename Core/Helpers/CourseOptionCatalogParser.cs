using System.Text.RegularExpressions;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Core.Helpers;

public sealed record ParsedCourseOption(
    CourseOptionDto Course,
    string GroupKey,
    string BaseCode,
    string DisplayTitle,
    string Specialization,
    string CurriculumYear,
    int YearSortKey,
    string Track,
    string CategoryKey,
    string CategoryLabel,
    bool IsLatestInGroup,
    string SearchBlob)
{
    public string ShortBadgeCode => BaseCode.Length > 10 ? BaseCode[..10] : BaseCode;

    public string CompactSummary
    {
        get
        {
            var parts = new List<string> { BaseCode };
            if (!string.IsNullOrWhiteSpace(CurriculumYear)) parts.Add(CurriculumYear);
            if (!string.IsNullOrWhiteSpace(Track)) parts.Add(Track);
            return string.Join(" · ", parts);
        }
    }
}

public sealed record CourseYearBucket(
    string YearLabel,
    int YearSortKey,
    bool IsLatest,
    IReadOnlyList<ParsedCourseOption> Options);

public sealed record CourseProgramGroup(
    string GroupKey,
    string BaseCode,
    string DisplayTitle,
    string CategoryKey,
    string CategoryLabel,
    int LatestYearSortKey,
    string LatestYearLabel,
    IReadOnlyList<CourseYearBucket> YearBuckets,
    int TotalCount)
{
    public bool IsSingleOption => TotalCount == 1;

    public ParsedCourseOption PrimaryOption => YearBuckets[0].Options[0];

    public bool HasOlderCurricula => YearBuckets.Count > 1;
}

public static partial class CourseOptionCatalogParser
{
    private static readonly HashSet<string> ShsStrandTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "STEM", "ABM", "HUMSS", "GAS", "TVL", "ICT", "HE", "IA", "AFA", "ADT", "SPORTS", "SHS",
    };

    private static readonly Regex YearRangeRegex = BuildYearRangeRegex();
    private static readonly Regex SingleYearRegex = BuildSingleYearRegex();
    private static readonly Regex NcLevelRegex = BuildNcLevelRegex();
    private static readonly Regex SpecializationRegex = BuildSpecializationRegex();
    private static readonly Regex ParentheticalRegex = BuildParentheticalRegex();
    private static readonly Regex WhitespaceRegex = BuildWhitespaceRegex();

    public static IReadOnlyList<ParsedCourseOption> ParseAll(IEnumerable<CourseOptionDto> courses)
    {
        var rawParsed = new List<ParsedCourseOption>();
        foreach (var course in courses)
        {
            if (course is null) continue;
            rawParsed.Add(ParseSingle(course));
        }

        // Compute newest curriculum year per program group
        var maxYearByGroup = rawParsed
            .GroupBy(p => p.GroupKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Max(x => x.YearSortKey),
                StringComparer.OrdinalIgnoreCase);

        var countByGroup = rawParsed
            .GroupBy(p => p.GroupKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.Count(),
                StringComparer.OrdinalIgnoreCase);

        var finalized = new List<ParsedCourseOption>(rawParsed.Count);
        foreach (var p in rawParsed)
        {
            var maxYear = maxYearByGroup.GetValueOrDefault(p.GroupKey, 0);
            var isLatest = maxYear == 0
                ? countByGroup.GetValueOrDefault(p.GroupKey, 1) == 1
                : p.YearSortKey == maxYear;

            finalized.Add(p with { IsLatestInGroup = isLatest });
        }

        return finalized;
    }

    public static IReadOnlyList<CourseProgramGroup> BuildGroups(IEnumerable<CourseOptionDto> courses)
    {
        var parsed = ParseAll(courses);
        return BuildGroupsFromParsed(parsed);
    }

    public static IReadOnlyList<CourseProgramGroup> BuildGroupsFromParsed(IEnumerable<ParsedCourseOption> parsed)
    {
        var groups = new List<CourseProgramGroup>();

        foreach (var family in parsed.GroupBy(p => p.GroupKey, StringComparer.OrdinalIgnoreCase))
        {
            var items = family.ToList();
            var latestYear = items.Max(x => x.YearSortKey);
            var latestItem = items
                .OrderByDescending(x => x.YearSortKey)
                .ThenBy(x => x.Track, StringComparer.OrdinalIgnoreCase)
                .First();

            var buckets = items
                .GroupBy(x => x.YearSortKey)
                .OrderByDescending(g => g.Key)
                .Select(g =>
                {
                    var orderedOptions = g
                        .OrderBy(o => string.IsNullOrWhiteSpace(o.Track) ? 0 : 1)
                        .ThenBy(o => o.Track, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(o => o.Course.Code, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var label = orderedOptions[0].CurriculumYear;
                    return new CourseYearBucket(
                        YearLabel: string.IsNullOrWhiteSpace(label) ? "Standard" : label,
                        YearSortKey: g.Key,
                        IsLatest: latestYear > 0 && g.Key == latestYear,
                        Options: orderedOptions);
                })
                .ToList();

            groups.Add(new CourseProgramGroup(
                GroupKey: family.Key,
                BaseCode: latestItem.BaseCode,
                DisplayTitle: latestItem.DisplayTitle,
                CategoryKey: latestItem.CategoryKey,
                CategoryLabel: latestItem.CategoryLabel,
                LatestYearSortKey: latestYear,
                LatestYearLabel: latestItem.CurriculumYear,
                YearBuckets: buckets,
                TotalCount: items.Count));
        }

        return groups
            .OrderBy(g => CategorySortRank(g.CategoryKey))
            .ThenBy(g => g.BaseCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<CourseOptionDto> FilterForStudentType(IReadOnlyList<CourseOptionDto> allCourses, string studentType)
    {
        if (allCourses.Count == 0) return [];
        var normalized = (studentType ?? string.Empty).Trim().ToLowerInvariant();
        var parsed = ParseAll(allCourses);

        List<CourseOptionDto> matched = normalized switch
        {
            "tesda" or "tvet" or "tesda_qualification" => parsed
                .Where(p => p.CategoryKey == "tesda")
                .Select(p => p.Course)
                .ToList(),
            "shs" or "senior_high" => parsed
                .Where(p => p.CategoryKey == "shs")
                .Select(p => p.Course)
                .ToList(),
            "college" => parsed
                .Where(p => p.CategoryKey is "degree" or "associate" or "other")
                .Select(p => p.Course)
                .ToList(),
            _ => allCourses.ToList(),
        };

        return matched.Count > 0 ? matched : allCourses.ToList();
    }

    public static CourseOptionDto? PickBestDefaultCourse(IReadOnlyList<CourseOptionDto> courses)
    {
        if (courses.Count == 0) return null;
        var groups = BuildGroups(courses);
        return groups.Count > 0 ? groups[0].PrimaryOption.Course : courses[0];
    }

    public static bool MatchesQuery(ParsedCourseOption option, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            if (!option.SearchBlob.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return true;
    }

    private static ParsedCourseOption ParseSingle(CourseOptionDto course)
    {
        var rawCode = CleanSpaces(course.Code ?? string.Empty);
        var rawTitle = CleanSpaces(string.IsNullOrWhiteSpace(course.Title) ? rawCode : course.Title);

        // 1. Extract curriculum year range such as "(2024 - 2025)" or "(2022-2023)"
        var curriculumYear = string.Empty;
        var yearSortKey = 0;
        var codeWithoutYear = rawCode;

        var rangeMatch = YearRangeRegex.Match(rawCode);
        if (rangeMatch.Success)
        {
            var startYr = int.Parse(rangeMatch.Groups[1].Value);
            var endYr = int.Parse(rangeMatch.Groups[2].Value);
            curriculumYear = $"{startYr}–{endYr}";
            yearSortKey = startYr;
            codeWithoutYear = CleanSpaces(rawCode[..rangeMatch.Index] + " " + rawCode[(rangeMatch.Index + rangeMatch.Length)..]);
        }
        else
        {
            var singleMatch = SingleYearRegex.Match(rawCode);
            if (singleMatch.Success)
            {
                var yr = int.Parse(singleMatch.Groups[1].Value);
                curriculumYear = yr.ToString();
                yearSortKey = yr;
                codeWithoutYear = CleanSpaces(rawCode[..singleMatch.Index] + " " + rawCode[(singleMatch.Index + singleMatch.Length)..]);
            }
        }

        // 2. Determine category (explicit curriculum_kind takes priority, then smart inference)
        var ncMatch = NcLevelRegex.Match(rawCode);
        if (!ncMatch.Success) ncMatch = NcLevelRegex.Match(rawTitle);

        var (categoryKey, categoryLabel) = ResolveCategory(course.CurriculumKind, rawCode, rawTitle, ncMatch.Success);

        // 3. Extract BaseCode and Track / Variant cleanly
        string baseCode;
        string track;

        if (categoryKey == "tesda" && ncMatch.Success)
        {
            var ncRoman = NormalizeNcLevel(ncMatch.Groups[1].Value);
            track = $"NC {ncRoman}";
            var strippedCode = CleanSpaces(NcLevelRegex.Replace(codeWithoutYear, string.Empty).Trim(' ', '-', '–', '/'));
            baseCode = string.IsNullOrWhiteSpace(strippedCode) ? rawCode : strippedCode;
        }
        else if (rangeMatch.Success)
        {
            var beforeYear = CleanSpaces(rawCode[..rangeMatch.Index].Trim(' ', '-', '–', '/'));
            var afterYear = CleanSpaces(rawCode[(rangeMatch.Index + rangeMatch.Length)..].Trim(' ', '-', '–', '/'));
            baseCode = string.IsNullOrWhiteSpace(beforeYear) ? codeWithoutYear : beforeYear;
            track = FormatTrackLabel(afterYear);
        }
        else
        {
            var parts = codeWithoutYear.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[0].Length is >= 2 and <= 8 && !parts[0].Contains('-'))
            {
                baseCode = parts[0];
                track = FormatTrackLabel(parts[1]);
            }
            else
            {
                baseCode = codeWithoutYear;
                track = string.Empty;
            }
        }

        if (string.IsNullOrWhiteSpace(baseCode))
        {
            baseCode = rawCode;
        }

        // 4. Clean DisplayTitle & extract optional specialization note
        var displayTitle = rawTitle;
        var specialization = string.Empty;

        var specMatch = SpecializationRegex.Match(displayTitle);
        if (specMatch.Success && specMatch.Index > 8)
        {
            specialization = CleanSpaces(displayTitle[specMatch.Index..]);
            displayTitle = CleanSpaces(displayTitle[..specMatch.Index].Trim(' ', '-', '–', ','));
        }

        // Remove redundant parenthetical track already shown as a badge (e.g. "(Ladderized BSIT)")
        if (!string.IsNullOrWhiteSpace(track))
        {
            displayTitle = CleanSpaces(ParentheticalRegex.Replace(displayTitle, m =>
            {
                var inner = CleanSpaces(m.Groups[1].Value);
                return inner.Equals(track, StringComparison.OrdinalIgnoreCase) ? string.Empty : m.Value;
            }));
        }

        // Build canonical group key so BSBA (2009-2010)..BSBA (2024-2025) NON-ABM all group into one card
        var groupKey = categoryKey == "tesda"
            ? $"{categoryKey}:{baseCode.ToUpperInvariant()}:{displayTitle.ToUpperInvariant()}"
            : $"{categoryKey}:{baseCode.ToUpperInvariant()}:{displayTitle.ToUpperInvariant()}";

        var searchBlob = string.Join(" ", new[]
        {
            rawCode,
            rawTitle,
            baseCode,
            displayTitle,
            specialization,
            curriculumYear,
            curriculumYear.Replace("–", "-"),
            track,
            categoryLabel,
            course.Department ?? string.Empty,
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        return new ParsedCourseOption(
            Course: course,
            GroupKey: groupKey,
            BaseCode: baseCode,
            DisplayTitle: displayTitle,
            Specialization: specialization,
            CurriculumYear: curriculumYear,
            YearSortKey: yearSortKey,
            Track: track,
            CategoryKey: categoryKey,
            CategoryLabel: categoryLabel,
            IsLatestInGroup: false,
            SearchBlob: searchBlob);
    }

    private static (string Key, string Label) ResolveCategory(string? curriculumKind, string rawCode, string rawTitle, bool hasNcLevel)
    {
        var kind = (curriculumKind ?? string.Empty).Trim().ToLowerInvariant();
        if (kind is "tesda_qualification" or "tesda" or "tvet")
        {
            return ("tesda", "TESDA");
        }

        if (kind is "shs" or "senior_high")
        {
            return ("shs", "SHS");
        }

        if (hasNcLevel
            || rawCode.Contains("TESDA", StringComparison.OrdinalIgnoreCase)
            || rawTitle.Contains("TESDA", StringComparison.OrdinalIgnoreCase))
        {
            return ("tesda", "TESDA");
        }

        var firstToken = rawCode.Split([' ', '(', '-'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        if (ShsStrandTokens.Contains(firstToken)
            || rawTitle.Contains("Senior High", StringComparison.OrdinalIgnoreCase)
            || rawTitle.Contains("Strand", StringComparison.OrdinalIgnoreCase))
        {
            return ("shs", "SHS");
        }

        if (rawTitle.StartsWith("Associate", StringComparison.OrdinalIgnoreCase)
            || firstToken.Equals("ACT", StringComparison.OrdinalIgnoreCase)
            || rawTitle.Contains("Diploma", StringComparison.OrdinalIgnoreCase))
        {
            return ("associate", "Associate");
        }

        if (rawTitle.StartsWith("Bachelor", StringComparison.OrdinalIgnoreCase)
            || firstToken.StartsWith("BS", StringComparison.OrdinalIgnoreCase)
            || firstToken.StartsWith("BA", StringComparison.OrdinalIgnoreCase)
            || firstToken.StartsWith("AB", StringComparison.OrdinalIgnoreCase)
            || firstToken.StartsWith("BE", StringComparison.OrdinalIgnoreCase)
            || kind == "college")
        {
            return ("degree", "Degree");
        }

        return ("other", "Program");
    }

    private static int CategorySortRank(string categoryKey) => categoryKey switch
    {
        "degree" => 0,
        "associate" => 1,
        "shs" => 2,
        "tesda" => 3,
        _ => 4,
    };

    private static string NormalizeNcLevel(string raw) => raw.Trim().ToUpperInvariant() switch
    {
        "1" or "I" => "I",
        "2" or "II" => "II",
        "3" or "III" => "III",
        "4" or "IV" => "IV",
        "5" or "V" => "V",
        var other => other,
    };

    private static string FormatTrackLabel(string raw)
    {
        var cleaned = CleanSpaces(raw);
        if (string.IsNullOrWhiteSpace(cleaned)) return string.Empty;

        // Preserve uppercase acronyms like ABM, NON-ABM, STEM, BSIT, ICT, NC II
        if (cleaned.Length <= 8 && cleaned.All(c => char.IsUpper(c) || c is '-' or ' ' or '/' || char.IsDigit(c)))
        {
            return cleaned;
        }

        // Smart casing for mixed phrases like "LADDERIZED BSIT" -> "Ladderized BSIT"
        var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w.Length <= 4 && w.All(c => char.IsUpper(c) || char.IsDigit(c) || c == '-'))
            {
                continue;
            }
            if (w.Contains('-'))
            {
                continue;
            }
            words[i] = char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant();
        }
        return string.Join(" ", words);
    }

    private static string CleanSpaces(string input) =>
        WhitespaceRegex.Replace(input.Trim(), " ");

    [GeneratedRegex(@"\(\s*(19\d{2}|20\d{2})\s*[-–]\s*(19\d{2}|20\d{2})\s*\)", RegexOptions.Compiled)]
    private static partial Regex BuildYearRangeRegex();

    [GeneratedRegex(@"\(\s*(19\d{2}|20\d{2})\s*\)", RegexOptions.Compiled)]
    private static partial Regex BuildSingleYearRegex();

    [GeneratedRegex(@"(?:^|[\s\-/])NC\s*-?\s*(IV|III|II|I|V|[1-5])(?=$|[\s\-/)])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BuildNcLevelRegex();

    [GeneratedRegex(@"\b(?:Specialized in|Major in|Track:)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BuildSpecializationRegex();

    [GeneratedRegex(@"\(([^)]+)\)", RegexOptions.Compiled)]
    private static partial Regex BuildParentheticalRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex BuildWhitespaceRegex();
}
