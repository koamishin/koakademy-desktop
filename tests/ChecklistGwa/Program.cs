using KoAkademyDesktop.Core.Models;

static void Expect<T>(string name, T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{name}: expected {expected}, got {actual}.");
    Console.WriteLine($"PASS: {name}");
}

Expect<double?>("Unequal units (270 + 80) / 4", 87.5,
    ChecklistGwa.Calculate([(3, "90", null), (1, "80", null)]));
Expect<double?>("Fractional units and numeric grade-point scale", 1.61,
    ChecklistGwa.Calculate([(2.5, "1.25", null), (1.5, "2.20", null)]));
Expect<double?>("Round only after division", 1.63,
    ChecklistGwa.Calculate([(3, "1.625", null)]));
Expect<double?>("Include numeric failing grades", 78,
    ChecklistGwa.Calculate([(3, "90", "A"), (2, "60", "F")]));
Expect<double?>("Include numeric zero if explicitly recorded", 60,
    ChecklistGwa.Calculate([(3, "80", null), (1, "0", null)]));
Expect<double?>("Ignore ungraded, status-only, non-finite, and invalid-unit rows", 90,
    ChecklistGwa.Calculate([
        (3, "90", null), (100, null, null), (10, "98", "INC"),
        (9, "99", "DRP"), (6, "100", "P"), (8, "100", "W"), (7, null, "F"),
        (5, "NaN", null), (4, "Infinity", null), (0, "100", null), (-2, "100", null),
        (double.PositiveInfinity, "100", null)
    ]));
Expect<double?>("No eligible subjects means no GWA", null,
    ChecklistGwa.Calculate([(3, null, "INC"), (0, "99", null)]));
Expect<double?>("A numeric grade sent in the symbol field still counts", 1.75,
    ChecklistGwa.Calculate([(3, null, "1.75")]));

var letter = ChecklistGwa.ResolveLiveGrade("A", "91.478");
Expect<string?>("Hydration keeps numeric total behind letter symbol", "91.478", letter);
Expect<string?>("Numeric official grade symbol keeps its grading scale", "1.25",
    ChecklistGwa.ResolveLiveGrade("1.25", "94"));
Expect<string?>("Use the reported point for a symbol-only grade", "3.5",
    ChecklistGwa.ResolveLiveGrade("B+", null, "3.5"));
Expect<string?>("No numeric final grade is invented from placeholders", null,
    ChecklistGwa.ResolveLiveGrade("-", null));
Expect<string?>("An incomplete result is not replaced with an average", "INC",
    ChecklistGwa.ResolveLiveGrade("INC", "96"));

var released = ChecklistGwa.PublishedGrade(true, "91.478", "A");
var hidden = ChecklistGwa.PublishedGrade(false, "99", "A");
Expect<string?>("Published letter remains the visible label", "A", released.Symbol);
Expect<(string?, string?)>("Hidden preview clears both fields", (null, null), hidden);
Expect<double?>("Preview uses published number and excludes hidden grade", 91.48,
    ChecklistGwa.Calculate([(3, released.Grade, released.Symbol), (3, hidden.Grade, hidden.Symbol)]));

var nstpPolicy = new ChecklistGwaPolicy(
    Direction: "higher_is_better",
    DecimalPlaces: 2,
    IncludeFailedInGwa: true,
    ExcludedKeywords: ["NSTP"],
    Bands:
    [
        new ChecklistGwaBand(null, 75, 100, "pass", null),
        new ChecklistGwaBand(null, 0, 74.9999, "fail", null),
    ]);

var nineSubjects = new[]
{
    new ChecklistGwaSubjectInput("1", "GE-1", "Understanding the Self", 3, "90", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("2", "GE-2", "Philippine History", 3, "88", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("3", "GE-3", "Contemporary World", 3, "86", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("4", "GE-4", "Art Appreciation", 3, "92", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("5", "GE-5", "Mathematics", 3, "85", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("6", "GE-6", "STS", 3, "87", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("7", "ITW 101", "Computing", 3, "91", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("8", "NSTP 1", "CWTS 1", 3, "99", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("9", "PE 1", "Self-Testing", 2, "95", null, "pass", null, "internal", true, "Completed"),
};

var nineSummary = ChecklistGwa.ComputeSummary(nineSubjects, nstpPolicy);
Expect("Checklist total subjects includes NSTP", 9, nineSummary.TotalCount);
Expect("Checklist graded subjects includes NSTP", 9, nineSummary.GradedCount);
Expect("Checklist total units includes NSTP", 26.0, nineSummary.TotalUnits);
Expect("Checklist earned units includes passed NSTP", 26.0, nineSummary.EarnedUnits);
Expect("GWA tracks NSTP exclusion separately", 1, nineSummary.ExcludedFromGwaCount);
// (90*3 + 88*3 + 86*3 + 92*3 + 85*3 + 87*3 + 91*3 + 95*2) / 23 = 2047 / 23 = 89.00
Expect<double?>("GWA excludes NSTP while keeping all 9 in totals", 89.0, nineSummary.Gwa);

var mixedPassFail = new[]
{
    new ChecklistGwaSubjectInput("1", "IT101", "Computing", 3, "90", null, "pass", null, "internal", true, "Completed"),
    new ChecklistGwaSubjectInput("2", "MATH101", "Calculus", 3, "65", null, "fail", null, "internal", true, "Failed"),
};
var mixedSummary = ChecklistGwa.ComputeSummary(mixedPassFail, nstpPolicy);
Expect("Failed college subject earns 0 units", 3.0, mixedSummary.EarnedUnits);
Expect("Total curriculum units still includes failed subject", 6.0, mixedSummary.TotalUnits);
Expect("GWA still weights failed grade by curriculum units", 77.5, mixedSummary.Gwa);
Expect("Failed college row displays 0 units", 0.0,
    ChecklistGwa.DisplayUnits(3, "65", null, "fail", "Failed", "internal", isCollege: true, nstpPolicy));
Expect("Passed college row displays full units", 3.0,
    ChecklistGwa.DisplayUnits(3, "90", null, "pass", "Completed", "internal", isCollege: true, nstpPolicy));
Expect("Failed SHS row preserves units", 3.0,
    ChecklistGwa.DisplayUnits(3, "65", null, "fail", "Failed", "internal", isCollege: false, nstpPolicy));

var breakdown = ChecklistGwa.ComputeBreakdown(nineSubjects, nstpPolicy);
Expect("Breakdown includes 8 eligible subjects", 8, breakdown.IncludedRows.Count);
Expect("Breakdown tracks 1 policy-excluded subject", 1, breakdown.ExcludedPolicyRows.Count);
Expect("Breakdown identifies NSTP 1 as excluded", "NSTP 1", breakdown.ExcludedPolicyRows[0].Code);
Expect("Breakdown weighted sum matches 2047", 2047.0, breakdown.WeightedSum);
Expect("Breakdown divisor matches 23 units", 23.0, breakdown.Divisor);
Expect("Exclusion match captures configured keyword NSTP", "NSTP",
    ChecklistGwa.GetExclusionMatch(nineSubjects[7], nstpPolicy)?.Keyword);
if (!breakdown.ExcludedPolicyRows[0].Reason.Contains("not hardcoded", StringComparison.OrdinalIgnoreCase))
{
    throw new InvalidOperationException($"Expected configured/not-hardcoded explanation, got: {breakdown.ExcludedPolicyRows[0].Reason}");
}
Console.WriteLine("PASS: Breakdown explains NSTP exclusion as configured policy, not hardcoded");
