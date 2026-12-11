using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Documents;

var ns = (XNamespace)"http://schemas.openxmlformats.org/spreadsheetml/2006/main";
var synthetic = new ClassEnrollmentResourceDto(11, 22, 33,
    Status: JsonSerializer.SerializeToElement("enrolled"),
    Remarks: " =SAMPLE()\r\nUnicode: Ñ & 學 <_x0041_>\u0001 ",
    PrelimGrade: 91.25, MidtermGrade: double.NaN, IsGradesVerified: false,
    Student: new ClassEnrollmentResourceStudentDto(
        StudentId: JsonSerializer.SerializeToElement("001234567891234567890"),
        FullName: "=1+1"));
var second = new ClassEnrollmentResourceDto(12, 22, 34,
    Status: JsonSerializer.SerializeToElement("withdrawn"),
    Student: new ClassEnrollmentResourceStudentDto(
        StudentId: JsonSerializer.SerializeToElement("0042"),
        FullName: "Test, Student"));

int checks = 0;
void Assert(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
    checks++;
}

using var bytes = new MemoryStream();
var previous = CultureInfo.CurrentCulture;
try
{
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
    ClassRosterExcel.Write(bytes, ["remarks", "prelim", "student-name", "student-number", "midterm"], [synthetic, second]);
}
finally { CultureInfo.CurrentCulture = previous; }

if (args.Length == 1) File.WriteAllBytes(args[0], bytes.ToArray());

bytes.Position = 0;
using var zip = new ZipArchive(bytes, ZipArchiveMode.Read);
XDocument Read(string part)
{
    using var data = (zip.GetEntry(part) ?? throw new InvalidOperationException($"Missing {part}")).Open();
    return XDocument.Load(data, LoadOptions.PreserveWhitespace);
}

Assert(Read("[Content_Types].xml").Descendants().Any(node => (string?)node.Attribute("PartName") == "/xl/worksheets/sheet1.xml"), "worksheet registered");
Assert(Read("_rels/.rels").Descendants().Any(node => (string?)node.Attribute("Target") == "xl/workbook.xml"), "package root points to workbook");
Assert(Read("xl/_rels/workbook.xml.rels").Descendants().Any(node => (string?)node.Attribute("Target") == "worksheets/sheet1.xml"), "workbook points to worksheet");
Assert(Read("xl/workbook.xml").Descendants(ns + "sheet").Single().Attribute("name")?.Value == "Class Roster", "sheet named");
var worksheet = Read("xl/worksheets/sheet1.xml");
var rows = worksheet.Descendants(ns + "row").ToList();
Assert(rows.Count == 3, "one header plus two rows");
Assert(rows[0].Descendants(ns + "t").Select(el => el.Value).SequenceEqual(["Student ID", "Student Name", "Prelim", "Midterm", "Remarks"]), "only selected headers, in UI order");
var cells = rows[1].Elements(ns + "c").ToList();
Assert(cells.Count == 5 && cells.Select(c => c.Attribute("r")?.Value).SequenceEqual(["A2", "B2", "C2", "D2", "E2"]), "only selected cells");
Assert(cells[0].Attribute("t")?.Value == "inlineStr" && cells[0].Descendants(ns + "t").Single().Value == "001234567891234567890", "ID stays exact text");
Assert(cells[1].Attribute("t")?.Value == "inlineStr" && cells[1].Descendants(ns + "t").Single().Value == "=1+1", "formula-like name stays text");
Assert(cells[2].Element(ns + "v")?.Value == "91.25", "grade stays locale-independent number");
Assert(!cells[3].Nodes().Any(), "nonfinite value exported as blank");
Assert(cells[4].Descendants(ns + "t").Single().Value == " =SAMPLE()\r\nUnicode: Ñ & 學 <_x005F_x0041_>\uFFFD ", "remarks preserve whitespace and escape XML and Excel control sequences");
Assert(!worksheet.Descendants(ns + "f").Any(), "contains no formulas");
Assert(rows[2].Elements(ns + "c").ElementAt(2).IsEmpty, "missing grade stays blank");
Assert(worksheet.Descendants(ns + "autoFilter").Single().Attribute("ref")?.Value == "A1:E3", "filter covers all rows");
Assert(worksheet.Descendants(ns + "pane").Single().Attribute("state")?.Value == "frozen", "header frozen");
Assert(ClassRosterExcel.Columns.Where(col => col.IncludeByDefault).Select(col => col.Key).SequenceEqual(["student-number", "student-name", "status"]), "no grades or remarks selected by default");

foreach (string[] invalid in new[] { Array.Empty<string>(), new[] { "student-name", "hidden-api-field" } })
{
    using var sink = new MemoryStream();
    try
    {
        ClassRosterExcel.Write(sink, invalid, [synthetic]);
        throw new InvalidOperationException("invalid selection accepted");
    }
    catch (ArgumentException) { Assert(sink.Length == 0, "invalid selection rejected before writing"); }
}

Console.WriteLine($"{checks} roster export checks passed.");
