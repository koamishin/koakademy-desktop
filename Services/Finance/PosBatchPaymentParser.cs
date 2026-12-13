using System.Globalization;
using System.Text;

namespace KoAkademyDesktop.Services.Finance;

public sealed record PosBatchPaymentRow(
    int LineNumber,
    string StudentQuery,
    double Amount,
    string PaymentMethod,
    string? ReferenceNumber,
    string? Remarks);

public sealed record PosBatchParseIssue(
    int LineNumber,
    string RawLine,
    string Reason);

public sealed record PosBatchParseResult(
    bool SkippedHeaderRow,
    IReadOnlyList<PosBatchPaymentRow> ValidRows,
    IReadOnlyList<PosBatchParseIssue> Issues)
{
    public double TotalAmount => Math.Round(ValidRows.Sum(r => r.Amount), 2);
}

/// <summary>
/// Parses pasted Excel / GCash / bank-deposit batch payment rows into validated
/// Cashier POS posting requests.
/// Default column layout: Student ID | Amount | Payment Method (optional) | Reference No. (optional) | Remarks (optional).
/// Also auto-maps reordered columns when a header row is included.
/// </summary>
public static class PosBatchPaymentParser
{
    public static PosBatchParseResult Parse(string? rawText, string defaultPaymentMethod = "Bank Transfer")
    {
        var fallbackMethod = NormalizePaymentMethod(defaultPaymentMethod, "Bank Transfer");

        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new PosBatchParseResult(false, Array.Empty<PosBatchPaymentRow>(), Array.Empty<PosBatchParseIssue>());
        }

        var lines = SplitLines(rawText);
        if (lines.Count == 0)
        {
            return new PosBatchParseResult(false, Array.Empty<PosBatchPaymentRow>(), Array.Empty<PosBatchParseIssue>());
        }

        var delimiter = DetectDelimiter(lines);
        var rows = new List<(int LineNumber, string RawLine, List<string> Cells)>(lines.Count);
        foreach (var (lineNumber, rawLine) in lines)
        {
            rows.Add((lineNumber, rawLine, SplitRow(rawLine, delimiter)));
        }

        var skippedHeader = false;
        var startIndex = 0;
        var studentCol = 0;
        var amountCol = 1;
        var methodCol = 2;
        var refCol = 3;
        var remarksCol = 4;

        if (LooksLikeHeaderRow(rows[0].Cells))
        {
            skippedHeader = true;
            startIndex = 1;
            MapHeaderColumns(rows[0].Cells, ref studentCol, ref amountCol, ref methodCol, ref refCol, ref remarksCol);
        }

        var valid = new List<PosBatchPaymentRow>();
        var issues = new List<PosBatchParseIssue>();

        for (var i = startIndex; i < rows.Count; i++)
        {
            var (lineNumber, rawLine, cells) = rows[i];

            var studentRaw = GetCell(cells, studentCol);
            if (string.IsNullOrWhiteSpace(studentRaw))
            {
                issues.Add(new PosBatchParseIssue(lineNumber, rawLine, "Missing student ID or name."));
                continue;
            }

            var amountRaw = GetCell(cells, amountCol);
            if (!TryParseAmount(amountRaw, out var amount))
            {
                issues.Add(new PosBatchParseIssue(
                    lineNumber,
                    rawLine,
                    string.IsNullOrWhiteSpace(amountRaw)
                        ? $"Missing payment amount for \"{studentRaw}\"."
                        : $"Invalid amount \"{amountRaw}\" for \"{studentRaw}\" (must be > 0)."));
                continue;
            }

            var methodRaw = GetCell(cells, methodCol);
            var method = string.IsNullOrWhiteSpace(methodRaw)
                ? fallbackMethod
                : NormalizePaymentMethod(methodRaw, fallbackMethod);

            var referenceRaw = GetCell(cells, refCol);
            var remarksRaw = GetCell(cells, remarksCol);

            valid.Add(new PosBatchPaymentRow(
                LineNumber: lineNumber,
                StudentQuery: studentRaw.Trim(),
                Amount: amount,
                PaymentMethod: method,
                ReferenceNumber: string.IsNullOrWhiteSpace(referenceRaw) ? null : referenceRaw.Trim(),
                Remarks: string.IsNullOrWhiteSpace(remarksRaw) ? null : remarksRaw.Trim()));
        }

        return new PosBatchParseResult(skippedHeader, valid, issues);
    }

    public static bool TryParseAmount(string? raw, out double amount)
    {
        amount = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = raw.Trim()
            .Replace("₱", string.Empty, StringComparison.Ordinal)
            .Replace("PHP", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("Php", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();

        // Strip leading single "P" currency shorthand like "P5000" or "P 5,000.00"
        if (cleaned.Length >= 2
            && (cleaned[0] == 'P' || cleaned[0] == 'p')
            && (char.IsDigit(cleaned[1]) || cleaned[1] == ' ' || cleaned[1] == '.'))
        {
            cleaned = cleaned[1..].Trim();
        }

        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        if (double.IsNaN(parsed) || double.IsInfinity(parsed) || parsed <= 0)
        {
            return false;
        }

        amount = Math.Round(parsed, 2);
        return amount > 0;
    }

    public static string NormalizePaymentMethod(string? raw, string fallback = "Bank Transfer")
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var t = raw.Trim();
        return t.ToLowerInvariant() switch
        {
            "cash" or "counter cash" => "Cash",
            "gcash" or "g-cash" => "GCash",
            "maya" or "paymaya" => "Maya",
            "bank" or "bank transfer" or "bank deposit" or "instapay" or "pesonet" or "online bank" or "bdo" or "bpi" or "metrobank" or "landbank" or "unionbank" => "Bank Transfer",
            "check" or "cheque" => "Check",
            "credit" or "credit card" => "Credit Card",
            "debit" or "debit card" => "Debit Card",
            _ => t,
        };
    }

    private static bool LooksLikeHeaderRow(List<string> cells)
    {
        if (cells.Count < 2)
        {
            return false;
        }

        var hasHeaderKeyword = false;
        foreach (var cell in cells)
        {
            var h = cell.Trim().ToLowerInvariant();
            if (TryParseAmount(h, out _))
            {
                return false;
            }

            if (h.Contains("student")
                || h.Contains("amount")
                || h.Contains("method")
                || h.Contains("reference")
                || h.Contains("remarks")
                || h.Contains("channel")
                || h is "id" or "ref" or "ref#" or "ref no")
            {
                hasHeaderKeyword = true;
            }
        }

        return hasHeaderKeyword;
    }

    private static void MapHeaderColumns(
        List<string> headers,
        ref int studentCol,
        ref int amountCol,
        ref int methodCol,
        ref int refCol,
        ref int remarksCol)
    {
        int foundStudent = -1, foundAmount = -1, foundMethod = -1, foundRef = -1, foundRemarks = -1;

        for (var i = 0; i < headers.Count; i++)
        {
            var h = headers[i].Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(h)) continue;

            if (foundStudent < 0 && (h.Contains("student") || h is "id" or "lrn" or "student_id" or "student no"))
            {
                foundStudent = i;
            }
            else if (foundAmount < 0 && (h.Contains("amount") || h.Contains("paid") || h.Contains("peso") || h.Contains("total")))
            {
                foundAmount = i;
            }
            else if (foundMethod < 0 && (h.Contains("method") || h.Contains("channel") || h.Contains("mode") || h.Contains("type")))
            {
                foundMethod = i;
            }
            else if (foundRef < 0 && (h.Contains("ref") || h.Contains("trace") || h.Contains("or#") || h.Contains("transaction")))
            {
                foundRef = i;
            }
            else if (foundRemarks < 0 && (h.Contains("remark") || h.Contains("note") || h.Contains("memo") || h.Contains("desc")))
            {
                foundRemarks = i;
            }
        }

        if (foundStudent >= 0) studentCol = foundStudent;
        if (foundAmount >= 0) amountCol = foundAmount;
        if (foundMethod >= 0) methodCol = foundMethod;
        if (foundRef >= 0) refCol = foundRef;
        if (foundRemarks >= 0) remarksCol = foundRemarks;
    }

    private static List<(int LineNumber, string RawLine)> SplitLines(string text)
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
}
