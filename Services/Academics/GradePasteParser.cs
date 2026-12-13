using System.Globalization;
using System.Text;

namespace KoAkademyDesktop.Services.Academics;

public sealed record GradePasteRosterEntry(
    int EnrollmentId,
    string StudentNumber,
    string StudentName,
    bool IsEditable,
    double? CurrentPrelim,
    double? CurrentMidterm,
    double? CurrentFinals);

public sealed record GradePasteMatch(
    int LineNumber,
    int EnrollmentId,
    string StudentNumber,
    string StudentName,
    double? Prelim,
    double? Midterm,
    double? Finals,
    bool HasPrelimUpdate,
    bool HasMidtermUpdate,
    bool HasFinalsUpdate);

public sealed record GradePasteIssue(
    int LineNumber,
    string RawLine,
    string Reason,
    bool IsLockedSkip = false);

public sealed record GradePasteResult(
    string DetectedMode,
    bool SkippedHeaderRow,
    IReadOnlyList<GradePasteMatch> Matches,
    IReadOnlyList<GradePasteIssue> Issues)
{
    public int MatchedCount => Matches.Count;
    public int LockedSkipCount => Issues.Count(i => i.IsLockedSkip);
    public int ErrorCount => Issues.Count(i => !i.IsLockedSkip);
}

/// <summary>
/// Parses Excel / Google Sheets tab-separated or CSV clipboard text into validated
/// Prelim / Midterm / Finals grade updates mapped to an active class roster.
/// Supports both keyed pastes (Student ID [Name] | Prelim | Midterm | Finals) and
/// positional pastes (Prelim | Midterm | Finals in displayed roster order).
/// </summary>
public static class GradePasteParser
{
    public static GradePasteResult Parse(string? rawText, IReadOnlyList<GradePasteRosterEntry> roster)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new GradePasteResult("empty", false, Array.Empty<GradePasteMatch>(), Array.Empty<GradePasteIssue>());
        }

        var rawLines = SplitLinesPreservingLineNumbers(rawText);
        if (rawLines.Count == 0)
        {
            return new GradePasteResult("empty", false, Array.Empty<GradePasteMatch>(), Array.Empty<GradePasteIssue>());
        }

        var delimiter = DetectDelimiter(rawLines);
        var parsedRows = new List<(int LineNumber, string RawLine, List<string> Cells)>(rawLines.Count);
        foreach (var (lineNumber, rawLine) in rawLines)
        {
            parsedRows.Add((lineNumber, rawLine, SplitRow(rawLine, delimiter)));
        }

        // Lookup indexes for keyed matching (StudentNumber first, then normalized StudentName)
        var byStudentNumber = new Dictionary<string, GradePasteRosterEntry>(StringComparer.OrdinalIgnoreCase);
        var byStudentName = new Dictionary<string, GradePasteRosterEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in roster)
        {
            var numKey = NormalizeKey(entry.StudentNumber);
            if (!string.IsNullOrEmpty(numKey) && !byStudentNumber.ContainsKey(numKey))
            {
                byStudentNumber[numKey] = entry;
            }

            var nameKey = NormalizeKey(entry.StudentName);
            if (!string.IsNullOrEmpty(nameKey) && !byStudentName.ContainsKey(nameKey))
            {
                byStudentName[nameKey] = entry;
            }
        }

        // Check for optional header row and extract explicit column positions if present
        var skippedHeader = false;
        HeaderMap? headerMap = null;
        var startIndex = 0;

        if (LooksLikeHeaderRow(parsedRows[0].Cells))
        {
            skippedHeader = true;
            headerMap = BuildHeaderMap(parsedRows[0].Cells);
            startIndex = 1;
        }

        if (startIndex >= parsedRows.Count)
        {
            return new GradePasteResult("empty", skippedHeader, Array.Empty<GradePasteMatch>(), Array.Empty<GradePasteIssue>());
        }

        var isKeyed = DetermineIsKeyed(parsedRows[startIndex].Cells, headerMap, byStudentNumber, byStudentName);
        var mode = isKeyed ? "keyed" : "positional";

        var matches = new List<GradePasteMatch>();
        var issues = new List<GradePasteIssue>();
        var seenEnrollmentIds = new HashSet<int>();

        var positionalIndex = 0;
        for (var i = startIndex; i < parsedRows.Count; i++)
        {
            var (lineNumber, rawLine, cells) = parsedRows[i];

            GradePasteRosterEntry? entry;
            int prelimCol;
            int midtermCol;
            int finalsCol;

            if (isKeyed)
            {
                var keyCol = headerMap?.KeyCol ?? 0;
                var keyRaw = GetCell(cells, keyCol);
                if (string.IsNullOrWhiteSpace(keyRaw))
                {
                    issues.Add(new GradePasteIssue(lineNumber, rawLine, "Missing student ID or name."));
                    continue;
                }

                entry = LookupRosterEntry(keyRaw, cells, headerMap, byStudentNumber, byStudentName);
                if (entry is null)
                {
                    issues.Add(new GradePasteIssue(lineNumber, rawLine, $"Student \"{keyRaw}\" was not found in this class roster."));
                    continue;
                }

                if (headerMap is { HasExplicitGradeCols: true })
                {
                    prelimCol = headerMap.PrelimCol;
                    midtermCol = headerMap.MidtermCol;
                    finalsCol = headerMap.FinalsCol;
                }
                else
                {
                    // Auto-detect whether column 1 is a Student Name label (ID | Name | P | M | F)
                    var hasNameColumn = cells.Count >= 3
                        && !IsBlankOrPlaceholder(GetCell(cells, 1))
                        && !TryParseGradeCell(GetCell(cells, 1), out _);
                    var gradeStart = hasNameColumn ? 2 : 1;
                    prelimCol = gradeStart;
                    midtermCol = gradeStart + 1;
                    finalsCol = gradeStart + 2;
                }
            }
            else
            {
                // Positional mode aligns 1:1 with visible active roster order so locked rows never shift students below them.
                if (positionalIndex >= roster.Count)
                {
                    issues.Add(new GradePasteIssue(lineNumber, rawLine, $"Row exceeds active roster count ({roster.Count} student(s))."));
                    positionalIndex++;
                    continue;
                }

                entry = roster[positionalIndex];
                positionalIndex++;

                if (headerMap is { HasExplicitGradeCols: true })
                {
                    prelimCol = headerMap.PrelimCol;
                    midtermCol = headerMap.MidtermCol;
                    finalsCol = headerMap.FinalsCol;
                }
                else
                {
                    prelimCol = 0;
                    midtermCol = 1;
                    finalsCol = 2;
                }
            }

            if (!entry.IsEditable)
            {
                issues.Add(new GradePasteIssue(
                    lineNumber,
                    rawLine,
                    $"{entry.StudentNumber} ({entry.StudentName}) is locked (finalized or verified).",
                    IsLockedSkip: true));
                continue;
            }

            if (!seenEnrollmentIds.Add(entry.EnrollmentId))
            {
                issues.Add(new GradePasteIssue(
                    lineNumber,
                    rawLine,
                    $"Duplicate paste row for {entry.StudentNumber}; kept the earlier row."));
                continue;
            }

            if (!TryExtractGradeColumn(cells, prelimCol, "Prelim", entry.CurrentPrelim, out var prelimVal, out var hasPrelim, out var err)
                || !TryExtractGradeColumn(cells, midtermCol, "Midterm", entry.CurrentMidterm, out var midtermVal, out var hasMidterm, out err)
                || !TryExtractGradeColumn(cells, finalsCol, "Finals", entry.CurrentFinals, out var finalsVal, out var hasFinals, out err))
            {
                issues.Add(new GradePasteIssue(lineNumber, rawLine, err!));
                continue;
            }

            if (!hasPrelim && !hasMidterm && !hasFinals)
            {
                issues.Add(new GradePasteIssue(lineNumber, rawLine, $"No numeric grade values found for {entry.StudentNumber}."));
                continue;
            }

            matches.Add(new GradePasteMatch(
                LineNumber: lineNumber,
                EnrollmentId: entry.EnrollmentId,
                StudentNumber: entry.StudentNumber,
                StudentName: entry.StudentName,
                Prelim: prelimVal,
                Midterm: midtermVal,
                Finals: finalsVal,
                HasPrelimUpdate: hasPrelim,
                HasMidtermUpdate: hasMidterm,
                HasFinalsUpdate: hasFinals));
        }

        return new GradePasteResult(mode, skippedHeader, matches, issues);
    }

    private static GradePasteRosterEntry? LookupRosterEntry(
        string keyRaw,
        List<string> cells,
        HeaderMap? headerMap,
        Dictionary<string, GradePasteRosterEntry> byStudentNumber,
        Dictionary<string, GradePasteRosterEntry> byStudentName)
    {
        var norm = NormalizeKey(keyRaw);
        if (byStudentNumber.TryGetValue(norm, out var byNum))
        {
            return byNum;
        }

        if (byStudentName.TryGetValue(norm, out var byName))
        {
            return byName;
        }

        // If header specifies a secondary name column (or col 1 looks like a name), try matching it too
        var altCol = headerMap?.NameCol ?? 1;
        if (altCol >= 0 && altCol < cells.Count && altCol != (headerMap?.KeyCol ?? 0))
        {
            var altNorm = NormalizeKey(cells[altCol]);
            if (!string.IsNullOrEmpty(altNorm))
            {
                if (byStudentNumber.TryGetValue(altNorm, out var altByNum)) return altByNum;
                if (byStudentName.TryGetValue(altNorm, out var altByName)) return altByName;
            }
        }

        return null;
    }

    private static bool DetermineIsKeyed(
        List<string> firstDataCells,
        HeaderMap? headerMap,
        Dictionary<string, GradePasteRosterEntry> byStudentNumber,
        Dictionary<string, GradePasteRosterEntry> byStudentName)
    {
        if (headerMap is { KeyCol: >= 0 })
        {
            return true;
        }

        if (firstDataCells.Count >= 4)
        {
            return true;
        }

        var first = GetCell(firstDataCells, 0);
        if (string.IsNullOrWhiteSpace(first))
        {
            return false;
        }

        var norm = NormalizeKey(first);
        if (byStudentNumber.ContainsKey(norm) || byStudentName.ContainsKey(norm))
        {
            return true;
        }

        // If column 0 is NOT a valid 0..100 numeric grade (e.g. "2026-0001" or "Dela Cruz"), treat as keyed
        return !IsBlankOrPlaceholder(first) && !TryParseGradeCell(first, out _);
    }

    private static bool TryExtractGradeColumn(
        List<string> cells,
        int colIndex,
        string label,
        double? existingValue,
        out double? value,
        out bool hasUpdate,
        out string? error)
    {
        value = existingValue;
        hasUpdate = false;
        error = null;

        if (colIndex < 0 || colIndex >= cells.Count)
        {
            return true;
        }

        var raw = cells[colIndex];
        if (IsBlankOrPlaceholder(raw))
        {
            return true;
        }

        if (!TryParseGradeCell(raw, out var parsed))
        {
            error = $"{label} value \"{raw.Trim()}\" is not a valid grade (0–100).";
            return false;
        }

        value = Math.Round(parsed, 2);
        hasUpdate = true;
        return true;
    }

    public static bool TryParseGradeCell(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = raw.Trim().TrimEnd('%').Trim();
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        if (double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed < 0 || parsed > 100)
        {
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool IsBlankOrPlaceholder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var t = raw.Trim();
        return t is "-" or "—" or "–" or "N/A" or "n/a" or "NA";
    }

    private static bool LooksLikeHeaderRow(List<string> cells)
    {
        if (cells.Count == 0)
        {
            return false;
        }

        var keywordHits = 0;
        var numericCount = 0;

        foreach (var raw in cells)
        {
            var token = raw.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(token)) continue;

            if (TryParseGradeCell(token, out _))
            {
                numericCount++;
                continue;
            }

            if (token.Contains("prelim")
                || token.Contains("midterm")
                || token.Contains("final")
                || token.Contains("student")
                || token is "id" or "student_id" or "student no" or "student number" or "name" or "grade" or "grades")
            {
                keywordHits++;
            }
        }

        return keywordHits >= 1 && numericCount == 0;
    }

    private sealed record HeaderMap(int KeyCol, int NameCol, int PrelimCol, int MidtermCol, int FinalsCol)
    {
        public bool HasExplicitGradeCols => PrelimCol >= 0 || MidtermCol >= 0 || FinalsCol >= 0;
    }

    private static HeaderMap BuildHeaderMap(List<string> cells)
    {
        int keyCol = -1, nameCol = -1, prelimCol = -1, midtermCol = -1, finalsCol = -1;

        for (var i = 0; i < cells.Count; i++)
        {
            var h = cells[i].Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(h)) continue;

            if (keyCol < 0 && (h.Contains("student_id") || h.Contains("student id") || h.Contains("student no") || h.Contains("student number") || h == "id" || h == "lrn"))
            {
                keyCol = i;
            }
            else if (nameCol < 0 && (h.Contains("name") || h == "student"))
            {
                nameCol = i;
            }
            else if (prelimCol < 0 && h.Contains("prelim"))
            {
                prelimCol = i;
            }
            else if (midtermCol < 0 && h.Contains("midterm"))
            {
                midtermCol = i;
            }
            else if (finalsCol < 0 && h.Contains("final"))
            {
                finalsCol = i;
            }
        }

        if (keyCol < 0 && nameCol >= 0)
        {
            keyCol = nameCol;
        }

        return new HeaderMap(keyCol, nameCol, prelimCol, midtermCol, finalsCol);
    }

    private static List<(int LineNumber, string RawLine)> SplitLinesPreservingLineNumbers(string text)
    {
        var result = new List<(int, string)>();
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var parts = normalized.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(parts[i]))
            {
                result.Add((i + 1, parts[i]));
            }
        }
        return result;
    }

    private static char DetectDelimiter(List<(int LineNumber, string RawLine)> lines)
    {
        foreach (var (_, line) in lines)
        {
            if (line.Contains('\t')) return '\t';
        }
        foreach (var (_, line) in lines)
        {
            if (line.Contains(',')) return ',';
        }
        foreach (var (_, line) in lines)
        {
            if (line.Contains(';')) return ';';
        }
        return '\t';
    }

    private static List<string> SplitRow(string line, char delimiter)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (c == delimiter && !inQuotes)
            {
                cells.Add(sb.ToString().Trim());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        cells.Add(sb.ToString().Trim());
        return cells;
    }

    private static string GetCell(List<string> cells, int index) =>
        index >= 0 && index < cells.Count ? cells[index] : string.Empty;

    private static string NormalizeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var parts = value.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts);
    }
}
