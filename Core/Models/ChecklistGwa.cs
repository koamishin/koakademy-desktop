using System.Globalization;

namespace KoAkademyDesktop.Core.Models;

internal sealed record ChecklistGwaBand(
    string? Symbol,
    double? Min,
    double? Max,
    string Outcome,
    double? QualityPoints);

internal sealed record ChecklistGwaPolicy(
    string InputType = "numeric",
    double NumericMin = 0,
    double NumericMax = 100,
    string Direction = "higher_is_better",
    int DecimalPlaces = 2,
    bool IncludeFailedInGwa = true,
    string GwaFormula = "weighted_units",
    string GwaSubjectDivisorBasis = "enrolled_subjects",
    string GwaCalculationMetric = "numeric_grade",
    bool IncludeCreditedInGwa = true,
    bool ZeroIsDropped = false,
    string TreatIncompleteAs = "exclude",
    bool ExcludeZeroUnitSubjects = true,
    bool TransfereeScaleEnabled = true,
    double TransfereePointScaleMin = 1.0,
    double TransfereePointScaleMax = 5.0,
    double TransfereePointPassingGrade = 3.0,
    string TransfereePointDirection = "lower_is_better",
    string TransfereeConversionMethod = "formula",
    IReadOnlyList<string>? ExcludedKeywords = null,
    IReadOnlyList<int>? ExcludedSubjectIds = null,
    IReadOnlyList<ChecklistGwaBand>? Bands = null,
    string? PolicyName = null,
    int? PolicyVersion = null,
    string RetakeStrategy = "latest");

internal sealed record ChecklistGwaExclusionMatch(
    string Kind,
    string? Keyword,
    string ShortLabel,
    string Reason);

internal sealed record ChecklistGwaBreakdownRow(
    string Code,
    string Title,
    double Units,
    string? RawGrade,
    double? EffectiveScore,
    string? ScoreNote,
    double WeightUsed,
    double? Contribution,
    string Category,
    string BadgeLabel,
    string Reason,
    string? Outcome);

internal sealed record ChecklistGwaBreakdownRule(
    string Label,
    string Value,
    bool IsHighlight = false);

internal sealed record ChecklistGwaBreakdown(
    ChecklistGwaSummary Summary,
    double WeightedSum,
    double Divisor,
    string DivisorLabel,
    double? RawGwa,
    string Formula,
    string FormulaLabel,
    string FormulaExpression,
    string PolicyName,
    int? PolicyVersion,
    IReadOnlyList<string> ExcludedKeywords,
    int ExcludedSubjectIdsCount,
    IReadOnlyList<ChecklistGwaBreakdownRule> ActiveRules,
    IReadOnlyList<ChecklistGwaBreakdownRow> IncludedRows,
    IReadOnlyList<ChecklistGwaBreakdownRow> ExcludedPolicyRows,
    IReadOnlyList<ChecklistGwaBreakdownRow> ExcludedStatusRows,
    IReadOnlyList<ChecklistGwaBreakdownRow> PendingRows);

internal sealed record ChecklistGwaSubjectInput(
    string? SubjectId,
    string? Code,
    string? Title,
    double Units,
    string? Grade,
    string? GradeSymbol,
    string? GradeOutcome,
    string? GradeQualityPoints,
    string? Classification,
    bool IsEnrolled,
    string? Status = null);

internal sealed record ChecklistGwaSummary(
    double? Gwa,
    int GradedCount,
    int TotalCount,
    double EarnedUnits,
    double TotalUnits,
    int ExcludedFromGwaCount,
    int DecimalPlaces);

/// <summary>Grade inputs and policy-aware GWA / checklist summary helpers.</summary>
internal static class ChecklistGwa
{
    internal static bool IsCollegeStudentType(string? studentType) =>
        !(studentType ?? "college").Trim().Equals("shs", StringComparison.OrdinalIgnoreCase);

    internal static bool TryParseGrade(string? value, out decimal grade) =>
        decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out grade) && grade >= 0;

    internal static bool IsNonNumericStatus(string? value) =>
        value?.Trim().ToUpperInvariant() is "INC" or "INCOMPLETE" or "DRP" or "DROP" or "DROPPED"
            or "W" or "WITHDRAWN" or "P" or "PASSED" or "S" or "SATISFACTORY" or "FAILED" or "FAIL";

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
        units > 0 && double.IsFinite(units) && decimal.TryParse(units.ToString("R", CultureInfo.InvariantCulture),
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

    internal static string? FindMatchedExcludedKeyword(ChecklistGwaSubjectInput item, ChecklistGwaPolicy? policy)
    {
        if (policy?.ExcludedKeywords is not { Count: > 0 } keywords)
            return null;

        var haystack = $"{item.Code ?? string.Empty} {item.Title ?? string.Empty}".Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(haystack))
            return null;

        foreach (var kw in keywords)
        {
            var trimmed = kw?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed)
                && haystack.Contains(trimmed.ToLowerInvariant(), StringComparison.Ordinal))
            {
                return trimmed;
            }
        }

        return null;
    }

    internal static bool IsExcludedFromGwa(ChecklistGwaSubjectInput item, ChecklistGwaPolicy? policy)
    {
        if (policy is null)
            return false;

        if (policy.ExcludedSubjectIds is { Count: > 0 } excludedIds
            && int.TryParse(item.SubjectId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid)
            && excludedIds.Contains(sid))
        {
            return true;
        }

        return FindMatchedExcludedKeyword(item, policy) is not null;
    }

    internal static ChecklistGwaExclusionMatch? GetExclusionMatch(ChecklistGwaSubjectInput item, ChecklistGwaPolicy? policy)
    {
        var includeCredited = policy?.IncludeCreditedInGwa ?? true;
        var excludeZeroUnits = policy?.ExcludeZeroUnitSubjects ?? true;

        if (policy?.ExcludedSubjectIds is { Count: > 0 } excludedIds
            && int.TryParse(item.SubjectId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sid)
            && excludedIds.Contains(sid))
        {
            return new ChecklistGwaExclusionMatch(
                Kind: "excluded_subject",
                Keyword: null,
                ShortLabel: "Excluded by policy",
                Reason: "Explicitly exempted in your school's Grading Policy subject exclusions (configured setting, not hardcoded).");
        }

        if (FindMatchedExcludedKeyword(item, policy) is { } matchedKeyword)
        {
            return new ChecklistGwaExclusionMatch(
                Kind: "excluded_keyword",
                Keyword: matchedKeyword,
                ShortLabel: $"Excl. (\"{matchedKeyword}\")",
                Reason: $"Excluded because \"{matchedKeyword}\" is listed in your school's Grading Policy keyword exclusions (configured setting, not hardcoded).");
        }

        if (string.Equals(item.Classification, "non_credited", StringComparison.OrdinalIgnoreCase))
        {
            return new ChecklistGwaExclusionMatch(
                Kind: "non_credited",
                Keyword: null,
                ShortLabel: "Non-credited",
                Reason: "Non-credited external subjects are recorded for reference only and do not count toward GWA.");
        }

        if (string.Equals(item.Classification, "credited", StringComparison.OrdinalIgnoreCase) && !includeCredited)
        {
            return new ChecklistGwaExclusionMatch(
                Kind: "credited_disabled",
                Keyword: null,
                ShortLabel: "Credited excl.",
                Reason: "Excluded because your school's Grading Policy has \"Include credited / transfer subjects\" turned OFF.");
        }

        var units = ValidUnits(item.Units) ?? 0m;
        if (excludeZeroUnits && units <= 0m)
        {
            return new ChecklistGwaExclusionMatch(
                Kind: "zero_units",
                Keyword: null,
                ShortLabel: "0 units",
                Reason: "Excluded because this subject has 0 units and your school's Grading Policy excludes 0-unit subjects.");
        }

        return null;
    }

    internal static string BuildFormulaTooltip(ChecklistGwaPolicy? policy)
    {
        var formula = policy?.GwaFormula ?? "weighted_units";
        var expr = formula.ToLowerInvariant() switch
        {
            "unweighted" => "Unweighted Mean: sum(Grade) / subject count",
            "weighted_subjects" => "Weighted by Units / Subjects: sum(Grade x Units) / subject count",
            _ => "Standard Weighted (Units): sum(Grade x Units) / sum(Graded Units)",
        };
        var keywords = (policy?.ExcludedKeywords ?? []).Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToList();
        var exclNote = keywords.Count > 0
            ? $" | Configured exclusions: {string.Join(", ", keywords)} (not hardcoded)"
            : string.Empty;
        return $"{expr}{exclNote}. Click 'How it's calculated' to see every included and excluded subject.";
    }

    internal static bool IsTransfereeDecimalGrade(decimal numericGrade, string? classification, ChecklistGwaPolicy? policy)
    {
        if (policy is null || !policy.TransfereeScaleEnabled)
            return false;

        if (string.Equals(classification, "internal", StringComparison.OrdinalIgnoreCase))
            return false;

        var d = (double)numericGrade;
        return policy.NumericMax >= 50.0
            && d >= policy.TransfereePointScaleMin
            && d <= policy.TransfereePointScaleMax;
    }

    internal static (bool IsPass, decimal Equivalent) ConvertTransfereePointToPercentage(decimal grade, ChecklistGwaPolicy policy)
    {
        var g = (double)grade;
        var pointMin = policy.TransfereePointScaleMin;
        var pointMax = policy.TransfereePointScaleMax;
        var pointPassing = policy.TransfereePointPassingGrade;
        var higherIsBetter = string.Equals(policy.TransfereePointDirection, "higher_is_better", StringComparison.OrdinalIgnoreCase);
        var isPass = higherIsBetter ? g >= pointPassing : g <= pointPassing;

        var passMins = (policy.Bands ?? [])
            .Where(b => string.Equals(b.Outcome, "pass", StringComparison.OrdinalIgnoreCase) && b.Min.HasValue)
            .Select(b => b.Min!.Value)
            .ToList();
        var passMaxs = (policy.Bands ?? [])
            .Where(b => string.Equals(b.Outcome, "pass", StringComparison.OrdinalIgnoreCase) && b.Max.HasValue)
            .Select(b => b.Max!.Value)
            .ToList();

        var instPassing = passMins.Count > 0 ? passMins.Min() : 75.0;
        var instMax = passMaxs.Count > 0 ? passMaxs.Max() : 100.0;

        double equivalent;
        if (string.Equals(policy.TransfereeConversionMethod, "table", StringComparison.OrdinalIgnoreCase))
        {
            if (higherIsBetter)
            {
                equivalent = g >= 5.0 ? 99.0
                    : g >= 4.75 ? 96.0
                    : g >= 4.5 ? 93.0
                    : g >= 4.25 ? 90.0
                    : g >= 4.0 ? 87.0
                    : g >= 3.75 ? 84.0
                    : g >= 3.5 ? 81.0
                    : g >= 3.25 ? 78.0
                    : g >= 3.0 ? instPassing
                    : g >= 2.0 ? Math.Max(0, instPassing - 5.0)
                    : Math.Max(0, instPassing - 10.0);
            }
            else
            {
                equivalent = g <= 1.0 ? 99.0
                    : g <= 1.25 ? 96.0
                    : g <= 1.5 ? 93.0
                    : g <= 1.75 ? 90.0
                    : g <= 2.0 ? 87.0
                    : g <= 2.25 ? 84.0
                    : g <= 2.5 ? 81.0
                    : g <= 2.75 ? 78.0
                    : g <= 3.0 ? instPassing
                    : g <= 4.0 ? Math.Max(0, instPassing - 5.0)
                    : Math.Max(0, instPassing - 10.0);
            }
        }
        else if (higherIsBetter)
        {
            if (isPass)
            {
                var span = Math.Max(0.01, pointMax - pointPassing);
                equivalent = instPassing + ((g - pointPassing) / span) * (instMax - instPassing);
            }
            else
            {
                var span = Math.Max(0.01, pointPassing - pointMin);
                equivalent = Math.Max(0, instPassing - 1.0 - ((pointPassing - g) / span) * 15.0);
            }
        }
        else
        {
            if (isPass)
            {
                var span = Math.Max(0.01, pointPassing - pointMin);
                equivalent = instPassing + ((pointPassing - g) / span) * (instMax - instPassing);
            }
            else
            {
                var span = Math.Max(0.01, pointMax - pointPassing);
                equivalent = Math.Max(0, instPassing - 1.0 - ((g - pointPassing) / span) * 15.0);
            }
        }

        var clamped = Math.Round(Math.Clamp(equivalent, 0.0, instMax), 2, MidpointRounding.AwayFromZero);
        return (isPass, (decimal)clamped);
    }

    internal static ChecklistGwaBand? ResolveBand(
        string? grade,
        string? symbol,
        string? classification,
        ChecklistGwaPolicy? policy)
    {
        if (policy?.Bands is not { Count: > 0 } bands)
            return null;

        var symbolToken = symbol?.Trim().ToUpperInvariant();
        var gradeToken = grade?.Trim().ToUpperInvariant();

        if (!string.IsNullOrWhiteSpace(symbolToken))
        {
            var match = bands.FirstOrDefault(b =>
                !string.IsNullOrWhiteSpace(b.Symbol)
                && string.Equals(b.Symbol.Trim(), symbolToken, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        if (!string.IsNullOrWhiteSpace(gradeToken))
        {
            var match = bands.FirstOrDefault(b =>
                !string.IsNullOrWhiteSpace(b.Symbol)
                && string.Equals(b.Symbol.Trim(), gradeToken, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        if (NumericGrade(grade, symbol) is { } numeric)
        {
            if (IsTransfereeDecimalGrade(numeric, classification, policy))
            {
                var (isPass, _) = ConvertTransfereePointToPercentage(numeric, policy);
                var target = isPass ? "pass" : "fail";
                return bands.FirstOrDefault(b => string.Equals(b.Outcome, target, StringComparison.OrdinalIgnoreCase));
            }

            var d = (double)numeric;
            return bands.FirstOrDefault(b => b.Min.HasValue && b.Max.HasValue && d >= b.Min.Value && d <= b.Max.Value);
        }

        return null;
    }

    internal static string? ResolveOutcome(
        string? grade,
        string? symbol,
        string? storedOutcome,
        string? status = null,
        string? classification = null,
        ChecklistGwaPolicy? policy = null)
    {
        var numeric = NumericGrade(grade, symbol);
        var normalizedOutcome = storedOutcome?.Trim().ToLowerInvariant();

        if (normalizedOutcome is "withdrawn" or "dropped")
            return "dropped";
        if (policy?.ZeroIsDropped == true && numeric == 0m)
            return "dropped";
        if (normalizedOutcome is "pass" or "passed")
            return "pass";
        if (normalizedOutcome is "fail" or "failed")
            return "fail";
        if (normalizedOutcome == "incomplete")
            return "incomplete";
        if (normalizedOutcome == "non_credit")
            return "non_credit";

        if (ResolveBand(grade, symbol, classification, policy) is { } band)
        {
            return band.Outcome.Trim().ToLowerInvariant() switch
            {
                "pass" or "passed" => "pass",
                "fail" or "failed" => "fail",
                "withdrawn" or "dropped" => "dropped",
                "incomplete" => "incomplete",
                "non_credit" => "non_credit",
                _ => null,
            };
        }

        var token = (string.IsNullOrWhiteSpace(symbol) ? grade : symbol)?.Trim().ToUpperInvariant();
        if (token is "P" or "PASSED" or "S" or "SATISFACTORY")
            return "pass";
        if (token is "F" or "FAILED" or "FAIL")
            return "fail";
        if (token is "DRP" or "DROP" or "DROPPED" or "W" or "WITHDRAWN")
            return "dropped";
        if (token is "INC" or "INCOMPLETE")
            return "incomplete";

        if (numeric is { } num)
        {
            if (policy is not null && IsTransfereeDecimalGrade(num, classification, policy))
            {
                var (isPass, _) = ConvertTransfereePointToPercentage(num, policy);
                return isPass ? "pass" : "fail";
            }

            // Fallback heuristic when server didn't send grading policy bands:
            // Philippine 1.0–5.0 point scale (<= 3.0 passes) vs percentage scale (>= 75 passes).
            var d = (double)num;
            var passes = policy is not null && string.Equals(policy.Direction, "lower_is_better", StringComparison.OrdinalIgnoreCase)
                ? d <= 3.0
                : (d <= 5.0 ? d <= 3.0 : d >= 75.0);
            return passes ? "pass" : "fail";
        }

        var normalizedStatus = status?.Trim().ToLowerInvariant();
        return normalizedStatus switch
        {
            "completed" or "passed" => "pass",
            "failed" => "fail",
            "dropped" or "withdrawn" => "dropped",
            "incomplete" => "incomplete",
            _ => null,
        };
    }

    internal static bool IsPassing(
        string? grade,
        string? symbol,
        string? storedOutcome,
        string? status = null,
        string? classification = null,
        ChecklistGwaPolicy? policy = null) =>
        ResolveOutcome(grade, symbol, storedOutcome, status, classification, policy) == "pass";

    internal static bool IsFailed(
        string? grade,
        string? symbol,
        string? storedOutcome,
        string? status = null,
        string? classification = null,
        ChecklistGwaPolicy? policy = null) =>
        ResolveOutcome(grade, symbol, storedOutcome, status, classification, policy) == "fail";

    internal static double DisplayUnits(
        double curriculumUnits,
        string? grade,
        string? symbol,
        string? storedOutcome,
        string? status,
        string? classification,
        bool isCollege,
        ChecklistGwaPolicy? policy = null)
    {
        var units = curriculumUnits > 0 && double.IsFinite(curriculumUnits) ? curriculumUnits : 0.0;
        if (isCollege && IsFailed(grade, symbol, storedOutcome, status, classification, policy))
            return 0.0;

        return units;
    }

    internal static ChecklistGwaBreakdown ComputeBreakdown(
        IEnumerable<ChecklistGwaSubjectInput> subjects,
        ChecklistGwaPolicy? policy = null)
    {
        var decimalPlaces = Math.Clamp(policy?.DecimalPlaces ?? 2, 0, 6);
        var formula = policy?.GwaFormula ?? "weighted_units";
        var divisorBasis = policy?.GwaSubjectDivisorBasis ?? "enrolled_subjects";
        var inputType = policy?.InputType ?? "numeric";
        var metric = policy?.GwaCalculationMetric ?? (string.Equals(inputType, "symbol", StringComparison.OrdinalIgnoreCase) ? "quality_points" : "numeric_grade");
        var includeFailed = policy?.IncludeFailedInGwa ?? true;
        var includeCredited = policy?.IncludeCreditedInGwa ?? true;
        var treatIncompleteAs = policy?.TreatIncompleteAs ?? "exclude";
        var excludeZeroUnits = policy?.ExcludeZeroUnitSubjects ?? true;

        var totalSubjects = 0;
        var gradedSubjects = 0;
        decimal totalUnits = 0m;
        decimal earnedUnits = 0m;

        decimal weightedSum = 0m;
        decimal gwaGradedUnits = 0m;
        var gwaGradedCount = 0;
        var gwaEnrolledCount = 0;
        var gwaEligibleCount = 0;
        var excludedFromGwaCount = 0;

        var includedRows = new List<ChecklistGwaBreakdownRow>();
        var excludedPolicyRows = new List<ChecklistGwaBreakdownRow>();
        var excludedStatusRows = new List<ChecklistGwaBreakdownRow>();
        var pendingRows = new List<ChecklistGwaBreakdownRow>();

        var idx = 0;
        foreach (var item in subjects)
        {
            idx++;
            var code = !string.IsNullOrWhiteSpace(item.Code) ? item.Code.Trim() : $"SUBJ-{idx}";
            var title = !string.IsNullOrWhiteSpace(item.Title) ? item.Title.Trim() : code;
            var rawGradeToken = HasRecordedToken(item.GradeSymbol)
                ? item.GradeSymbol!.Trim()
                : (HasRecordedToken(item.Grade) ? item.Grade!.Trim() : null);

            if (string.Equals(item.Classification, "non_credited", StringComparison.OrdinalIgnoreCase))
            {
                excludedPolicyRows.Add(new ChecklistGwaBreakdownRow(
                    Code: code,
                    Title: title,
                    Units: Math.Max(0, double.IsFinite(item.Units) ? item.Units : 0),
                    RawGrade: rawGradeToken,
                    EffectiveScore: null,
                    ScoreNote: null,
                    WeightUsed: 0,
                    Contribution: null,
                    Category: "excluded_policy",
                    BadgeLabel: "Non-credited",
                    Reason: "Non-credited external subjects are recorded for reference only and do not count toward GWA.",
                    Outcome: item.GradeOutcome));
                continue;
            }

            var validUnits = ValidUnits(item.Units);
            var units = validUnits ?? 0m;
            var unitsDouble = (double)units;

            // Always include every curriculum subject in checklist totals & earned units.
            totalSubjects++;
            totalUnits += units;

            var outcome = ResolveOutcome(item.Grade, item.GradeSymbol, item.GradeOutcome, item.Status, item.Classification, policy);
            var hasDisplayedGrade = HasRecordedToken(item.Grade) || HasRecordedToken(item.GradeSymbol) || !string.IsNullOrWhiteSpace(item.GradeOutcome);
            if (hasDisplayedGrade || outcome is "pass" or "fail" or "dropped" or "incomplete")
            {
                gradedSubjects++;
            }

            if (outcome == "pass" && validUnits is { } earned)
            {
                earnedUnits += earned;
            }

            // Policy exclusions (keyword, explicit subject ID, credited disabled, 0-unit).
            var exclusion = GetExclusionMatch(item, policy);
            if (exclusion is not null)
            {
                excludedFromGwaCount++;
                excludedPolicyRows.Add(new ChecklistGwaBreakdownRow(
                    Code: code,
                    Title: title,
                    Units: unitsDouble,
                    RawGrade: rawGradeToken,
                    EffectiveScore: null,
                    ScoreNote: null,
                    WeightUsed: 0,
                    Contribution: null,
                    Category: "excluded_policy",
                    BadgeLabel: exclusion.ShortLabel,
                    Reason: exclusion.Reason,
                    Outcome: outcome));
                continue;
            }

            gwaEligibleCount++;
            if (item.IsEnrolled)
            {
                gwaEnrolledCount++;
            }

            if (outcome is "dropped" or "non_credit")
            {
                var numericCheck = NumericGrade(item.Grade, item.GradeSymbol);
                var isZeroDrop = outcome == "dropped" && policy?.ZeroIsDropped == true && numericCheck == 0m;
                excludedStatusRows.Add(new ChecklistGwaBreakdownRow(
                    Code: code,
                    Title: title,
                    Units: unitsDouble,
                    RawGrade: rawGradeToken,
                    EffectiveScore: null,
                    ScoreNote: null,
                    WeightUsed: 0,
                    Contribution: null,
                    Category: "excluded_status",
                    BadgeLabel: outcome == "non_credit" ? "Non-credit band" : "Dropped",
                    Reason: outcome == "non_credit"
                        ? "Not counted because this grade maps to a Non-credit achievement band in the active Grading Policy."
                        : isZeroDrop
                            ? "Not counted because grade 0 is treated as Dropped under the active Grading Policy."
                            : "Dropped and withdrawn subjects are excluded from GWA.",
                    Outcome: outcome));
                continue;
            }

            if (outcome == "incomplete" && !string.Equals(treatIncompleteAs, "fail", StringComparison.OrdinalIgnoreCase))
            {
                excludedStatusRows.Add(new ChecklistGwaBreakdownRow(
                    Code: code,
                    Title: title,
                    Units: unitsDouble,
                    RawGrade: rawGradeToken,
                    EffectiveScore: null,
                    ScoreNote: null,
                    WeightUsed: 0,
                    Contribution: null,
                    Category: "excluded_status",
                    BadgeLabel: "Incomplete (INC)",
                    Reason: "Not counted because Incomplete (INC) grades are excluded until completed under the active Grading Policy.",
                    Outcome: outcome));
                continue;
            }

            var numericGrade = NumericGrade(item.Grade, item.GradeSymbol);
            var band = ResolveBand(item.Grade, item.GradeSymbol, item.Classification, policy);
            var isTransfereeDecimal = numericGrade is { } ng && IsTransfereeDecimalGrade(ng, item.Classification, policy);

            decimal? gradeValue = null;
            string? scoreNote = null;
            if (string.Equals(metric, "quality_points", StringComparison.OrdinalIgnoreCase)
                || string.Equals(inputType, "symbol", StringComparison.OrdinalIgnoreCase))
            {
                if (TryParseGrade(item.GradeQualityPoints, out var qp))
                {
                    gradeValue = qp;
                    scoreNote = rawGradeToken is not null ? $"Quality points for {rawGradeToken}" : "Band quality points";
                }
                else if (band?.QualityPoints is { } bandQp && double.IsFinite(bandQp))
                {
                    gradeValue = (decimal)bandQp;
                    scoreNote = rawGradeToken is not null ? $"Quality points for {rawGradeToken}" : "Band quality points";
                }
                else if (numericGrade is { } n && !isTransfereeDecimal)
                {
                    gradeValue = n;
                }
            }
            else if (isTransfereeDecimal && policy is not null && numericGrade is { } tGrade)
            {
                var (_, equivalent) = ConvertTransfereePointToPercentage(tGrade, policy);
                gradeValue = equivalent;
                scoreNote = $"Transferee {tGrade.ToString("0.##", CultureInfo.InvariantCulture)} \u2192 {equivalent.ToString("0.##", CultureInfo.InvariantCulture)}% eq.";
            }
            else if (numericGrade is { } directGrade)
            {
                gradeValue = directGrade;
            }
            else if (TryParseGrade(item.GradeQualityPoints, out var fallbackQp))
            {
                gradeValue = fallbackQp;
            }

            if (gradeValue is null)
            {
                pendingRows.Add(new ChecklistGwaBreakdownRow(
                    Code: code,
                    Title: title,
                    Units: unitsDouble,
                    RawGrade: rawGradeToken,
                    EffectiveScore: null,
                    ScoreNote: null,
                    WeightUsed: 0,
                    Contribution: null,
                    Category: "pending",
                    BadgeLabel: rawGradeToken is not null ? "Non-numeric grade" : (item.IsEnrolled ? "Pending grade" : "Not taken"),
                    Reason: rawGradeToken is not null
                        ? $"Grade \"{rawGradeToken}\" has no numeric or quality-point value configured for GWA."
                        : item.IsEnrolled
                            ? "Enrolled, but no numeric grade is recorded yet."
                            : "Subject not taken or graded yet.",
                    Outcome: outcome));
                continue;
            }

            if (!includeFailed && outcome != "pass")
            {
                excludedStatusRows.Add(new ChecklistGwaBreakdownRow(
                    Code: code,
                    Title: title,
                    Units: unitsDouble,
                    RawGrade: rawGradeToken,
                    EffectiveScore: (double)gradeValue.Value,
                    ScoreNote: scoreNote,
                    WeightUsed: 0,
                    Contribution: null,
                    Category: "excluded_status",
                    BadgeLabel: "Failed (excl.)",
                    Reason: "Not counted because your school's Grading Policy has \"Include failed grades in GWA\" turned OFF.",
                    Outcome: outcome ?? "fail"));
                continue;
            }

            var isUnweighted = string.Equals(formula, "unweighted", StringComparison.OrdinalIgnoreCase);
            var contribution = isUnweighted ? gradeValue.Value : gradeValue.Value * units;
            weightedSum += contribution;
            gwaGradedUnits += units;
            gwaGradedCount++;

            includedRows.Add(new ChecklistGwaBreakdownRow(
                Code: code,
                Title: title,
                Units: unitsDouble,
                RawGrade: rawGradeToken ?? gradeValue.Value.ToString("0.##", CultureInfo.InvariantCulture),
                EffectiveScore: (double)gradeValue.Value,
                ScoreNote: scoreNote,
                WeightUsed: isUnweighted ? 1.0 : unitsDouble,
                Contribution: (double)contribution,
                Category: "included",
                BadgeLabel: "Included",
                Reason: isUnweighted
                    ? $"Counted with equal weight ({gradeValue.Value.ToString("0.##", CultureInfo.InvariantCulture)})."
                    : $"{gradeValue.Value.ToString("0.##", CultureInfo.InvariantCulture)} \u00D7 {unitsDouble:0.##}u = {contribution.ToString("0.##", CultureInfo.InvariantCulture)}",
                Outcome: outcome));
        }

        decimal divisor;
        string divisorLabel;
        if (string.Equals(formula, "weighted_units", StringComparison.OrdinalIgnoreCase))
        {
            divisor = gwaGradedUnits;
            divisorLabel = $"{(double)gwaGradedUnits:0.##} graded unit{(gwaGradedUnits == 1m ? "" : "s")}";
        }
        else if (string.Equals(divisorBasis, "graded_subjects", StringComparison.OrdinalIgnoreCase))
        {
            divisor = gwaGradedCount;
            divisorLabel = $"{gwaGradedCount} graded subject{(gwaGradedCount == 1 ? "" : "s")}";
        }
        else if (string.Equals(divisorBasis, "curriculum_subjects", StringComparison.OrdinalIgnoreCase))
        {
            divisor = gwaEligibleCount;
            divisorLabel = $"{gwaEligibleCount} curriculum subject{(gwaEligibleCount == 1 ? "" : "s")}";
        }
        else
        {
            var enrolledOrGraded = gwaEnrolledCount > 0 ? gwaEnrolledCount : gwaGradedCount;
            divisor = enrolledOrGraded;
            divisorLabel = $"{enrolledOrGraded} enrolled subject{(enrolledOrGraded == 1 ? "" : "s")}";
        }

        double? rawGwa = divisor > 0m && gwaGradedCount > 0 ? (double)(weightedSum / divisor) : null;
        double? gwa = divisor > 0m && gwaGradedCount > 0
            ? (double)Math.Round(weightedSum / divisor, decimalPlaces, MidpointRounding.AwayFromZero)
            : null;

        var summary = new ChecklistGwaSummary(
            Gwa: gwa,
            GradedCount: gradedSubjects,
            TotalCount: totalSubjects,
            EarnedUnits: (double)Math.Round(earnedUnits, 2, MidpointRounding.AwayFromZero),
            TotalUnits: (double)Math.Round(totalUnits, 2, MidpointRounding.AwayFromZero),
            ExcludedFromGwaCount: excludedFromGwaCount,
            DecimalPlaces: decimalPlaces);

        var formulaLabel = formula.ToLowerInvariant() switch
        {
            "unweighted" => "Unweighted Mean",
            "weighted_subjects" => "Weighted by Units \u00F7 Subjects",
            _ => "Standard Weighted (by Units)",
        };
        var formulaExpression = formula.ToLowerInvariant() switch
        {
            "unweighted" => "\u03A3(Grade) \u00F7 Subject Count",
            "weighted_subjects" => "\u03A3(Grade \u00D7 Units) \u00F7 Subject Count",
            _ => "\u03A3(Grade \u00D7 Units) \u00F7 \u03A3(Graded Units)",
        };

        var excludedKeywords = (policy?.ExcludedKeywords ?? [])
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim())
            .ToList();
        var excludedSubjectIdsCount = policy?.ExcludedSubjectIds?.Count ?? 0;

        var retakeLabel = (policy?.RetakeStrategy ?? "latest").ToLowerInvariant() switch
        {
            "highest" => "Highest / best attempt used",
            "first" => "First graded attempt kept",
            "all" => "All attempts counted",
            _ => "Latest attempt replaces prior",
        };
        var directionLabel = string.Equals(policy?.Direction, "lower_is_better", StringComparison.OrdinalIgnoreCase)
            ? "lower is better"
            : "higher is better";

        var rules = new List<ChecklistGwaBreakdownRule>
        {
            new("Formula", $"{formulaLabel} ({formulaExpression})"),
            new("Grade Metric", string.Equals(metric, "quality_points", StringComparison.OrdinalIgnoreCase) || string.Equals(inputType, "symbol", StringComparison.OrdinalIgnoreCase)
                ? "Band Quality Points"
                : $"Numeric Grade ({policy?.NumericMin ?? 0}\u2013{policy?.NumericMax ?? 100}, {directionLabel})"),
            new("Retakes", retakeLabel),
            new("Failed Grades", includeFailed ? "Included in GWA" : "Excluded from GWA", IsHighlight: !includeFailed),
            new("Credited Subjects", includeCredited ? "Included in GWA" : "Excluded from GWA", IsHighlight: !includeCredited),
            new("Incomplete (INC)", string.Equals(treatIncompleteAs, "fail", StringComparison.OrdinalIgnoreCase) ? "Treated as failing" : "Excluded until completed"),
            new("0-Unit Subjects", excludeZeroUnits ? "Excluded from GWA" : "Included"),
            new("Keyword Exclusions", excludedKeywords.Count > 0
                ? $"{string.Join(", ", excludedKeywords)} (configured in Grading Policy)"
                : "None configured", IsHighlight: excludedKeywords.Count > 0),
        };
        if (excludedSubjectIdsCount > 0)
        {
            rules.Add(new ChecklistGwaBreakdownRule(
                "Subject Exclusions",
                $"{excludedSubjectIdsCount} specific subject{(excludedSubjectIdsCount == 1 ? "" : "s")} exempted in Grading Policy",
                IsHighlight: true));
        }

        return new ChecklistGwaBreakdown(
            Summary: summary,
            WeightedSum: (double)weightedSum,
            Divisor: (double)divisor,
            DivisorLabel: divisorLabel,
            RawGwa: rawGwa,
            Formula: formula,
            FormulaLabel: formulaLabel,
            FormulaExpression: formulaExpression,
            PolicyName: string.IsNullOrWhiteSpace(policy?.PolicyName) ? "School Grading Policy" : policy!.PolicyName!,
            PolicyVersion: policy?.PolicyVersion,
            ExcludedKeywords: excludedKeywords,
            ExcludedSubjectIdsCount: excludedSubjectIdsCount,
            ActiveRules: rules,
            IncludedRows: includedRows,
            ExcludedPolicyRows: excludedPolicyRows,
            ExcludedStatusRows: excludedStatusRows,
            PendingRows: pendingRows);
    }

    internal static ChecklistGwaSummary ComputeSummary(
        IEnumerable<ChecklistGwaSubjectInput> subjects,
        ChecklistGwaPolicy? policy = null) =>
        ComputeBreakdown(subjects, policy).Summary;

    private static bool HasRecordedToken(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim();
        return trimmed != "-" && trimmed != "\u2014";
    }
}
