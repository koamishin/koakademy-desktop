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
