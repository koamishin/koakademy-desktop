using System.Globalization;

namespace KoAkademyDesktop.Core.Models;

/// <summary>Grade inputs shared by the live and student-visible checklist summaries.</summary>
internal static class ChecklistGwa
{
    internal static bool TryParseGrade(string? value, out decimal grade) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out grade) && grade >= 0;

    internal static bool IsNonNumericStatus(string? value) =>
        value?.Trim().ToUpperInvariant() is "INC" or "INCOMPLETE" or "DRP" or "DROPPED"
            or "W" or "WITHDRAWN" or "P" or "PASSED" or "S" or "SATISFACTORY";

    internal static decimal? NumericGrade(string? recordedGrade, string? symbol)
    {
        if (IsNonNumericStatus(recordedGrade) || IsNonNumericStatus(symbol))
            return null;

        if (TryParseGrade(recordedGrade, out var grade) || TryParseGrade(symbol, out grade))
            return grade;

        return null;
    }

    internal static string? ResolveLiveGrade(string? symbol, string? totalAverage, string? reportedGradePoint = null)
    {
        symbol = symbol?.Trim();
        // If the official symbol is numeric, keep that grading scale. Otherwise
        // preserve the full numeric subject grade separately from the display symbol.
        if (TryParseGrade(symbol, out _) || IsNonNumericStatus(symbol))
            return symbol;

        if (TryParseGrade(totalAverage, out _))
            return totalAverage?.Trim();

        // A symbol-based policy may send a grade point instead of a numeric mark.
        if (TryParseGrade(reportedGradePoint, out _))
            return reportedGradePoint?.Trim();

        return string.IsNullOrWhiteSpace(symbol) || symbol is "-" or "\u2014" ? null : symbol;
    }

    internal static (string? Grade, string? Symbol) PublishedGrade(
        bool visible, string? publishedGrade, string? publishedSymbol) =>
        visible ? (publishedGrade, publishedSymbol) : (null, null);

    internal static decimal? ValidUnits(double units) =>
        units > 0 && decimal.TryParse(units.ToString("R", CultureInfo.InvariantCulture),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;

    internal static double? Calculate(IEnumerable<(double Units, string? Grade, string? Symbol)> subjects)
    {
        decimal totalUnits = 0;
        decimal weightedSum = 0;

        foreach (var (units, grade, symbol) in subjects)
        {
            if (ValidUnits(units) is not { } weight || NumericGrade(grade, symbol) is not { } numeric)
                continue;

            weightedSum += numeric * weight;
            totalUnits += weight;
        }

        return totalUnits > 0 ? (double)Math.Round(weightedSum / totalUnits, 2, MidpointRounding.AwayFromZero) : null;
    }
}