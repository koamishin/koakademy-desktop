using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Documents;

internal static partial class ClassRosterExcel
{
    internal sealed record Column(string Key, string Label, bool IncludeByDefault, double Width, Func<ClassEnrollmentResourceDto, object?> Value);

    public static IReadOnlyList<Column> Columns { get; } = Array.AsReadOnly<Column>(
    [
        new("student-number", "Student ID", true, 18, row => row.StudentNumber),
        new("student-name", "Student Name", true, 34, row => row.StudentName),
        new("status", "Enrollment Status", true, 20, row => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(row.NormalizedStatus)),
        new("prelim", "Prelim", false, 12, row => row.PrelimGrade),
        new("midterm", "Midterm", false, 12, row => row.MidtermGrade),
        new("finals", "Finals", false, 12, row => row.FinalsGrade),
        new("average", "Average", false, 12, row => row.TotalAverage),
        new("symbol", "Grade Symbol", false, 15, row => row.GradeSymbol),
        new("finalized", "Finalized", false, 12, row => YesNo(row.IsGradesFinalized)),
        new("verified", "Verified", false, 12, row => YesNo(row.IsGradesVerified)),
        new("remarks", "Remarks", false, 34, row => row.Remarks),
    ]);

    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    public static void Write(Stream destination, IEnumerable<string> selectedColumns, IReadOnlyList<ClassEnrollmentResourceDto> rows)
    {
        var selected = selectedColumns.ToHashSet(StringComparer.Ordinal);
        var columns = Columns.Where(col => selected.Contains(col.Key)).ToArray();
        if (columns.Length == 0 || columns.Length != selected.Count)
            throw new ArgumentException("Choose one or more valid roster columns.", nameof(selectedColumns));
        if (rows.Count > 1_048_575)
            throw new ArgumentOutOfRangeException(nameof(rows), "The class roster exceeds Excel's worksheet row limit.");

        using var archive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        WritePart(archive, "[Content_Types].xml", """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
              <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
              <Default Extension="xml" ContentType="application/xml" />
              <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml" />
              <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml" />
              <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml" />
            </Types>
            """);
        WritePart(archive, "_rels/.rels", """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml" />
            </Relationships>
            """);
        WritePart(archive, "xl/workbook.xml", """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
              <bookViews><workbookView /></bookViews>
              <sheets><sheet name="Class Roster" sheetId="1" r:id="rId1" /></sheets>
            </workbook>
            """);
        WritePart(archive, "xl/_rels/workbook.xml.rels", """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml" />
              <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml" />
            </Relationships>
            """);
        WritePart(archive, "xl/styles.xml", """
            <?xml version="1.0" encoding="utf-8" standalone="yes"?>
            <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts>
              <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
              <borders count="1"><border/></borders>
              <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
              <cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs>
              <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
            </styleSheet>
            """);

        using var sheet = archive.CreateEntry("xl/worksheets/sheet1.xml").Open();
        using var xml = XmlWriter.Create(sheet, new XmlWriterSettings { NewLineHandling = NewLineHandling.Entitize });
        xml.WriteStartDocument();
        xml.WriteStartElement("worksheet", MainNs);
        xml.WriteStartElement("sheetViews", MainNs);
        xml.WriteStartElement("sheetView", MainNs);
        xml.WriteAttributeString("workbookViewId", "0");
        xml.WriteStartElement("pane", MainNs);
        xml.WriteAttributeString("ySplit", "1");
        xml.WriteAttributeString("topLeftCell", "A2");
        xml.WriteAttributeString("activePane", "bottomLeft");
        xml.WriteAttributeString("state", "frozen");
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();

        xml.WriteStartElement("cols", MainNs);
        for (var c = 0; c < columns.Length; c++)
        {
            var index = Invariant(c + 1);
            xml.WriteStartElement("col", MainNs);
            xml.WriteAttributeString("min", index);
            xml.WriteAttributeString("max", index);
            xml.WriteAttributeString("width", Invariant(columns[c].Width));
            xml.WriteAttributeString("customWidth", "1");
            xml.WriteEndElement();
        }
        xml.WriteEndElement();

        xml.WriteStartElement("sheetData", MainNs);
        StartRow(xml, 1);
        for (var c = 0; c < columns.Length; c++) WriteCell(xml, c, 1, columns[c].Label, bold: true);
        xml.WriteEndElement();

        for (var row = 0; row < rows.Count; row++)
        {
            StartRow(xml, row + 2);
            for (var col = 0; col < columns.Length; col++) WriteCell(xml, col, row + 2, columns[col].Value(rows[row]));
            xml.WriteEndElement();
        }
        xml.WriteEndElement();

        xml.WriteStartElement("autoFilter", MainNs);
        xml.WriteAttributeString("ref", $"A1:{CellReference(columns.Length - 1, rows.Count + 1)}");
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndDocument();
    }

    private static string? YesNo(bool? flag) => flag switch { true => "Yes", false => "No", _ => null };

    private static string Invariant(IFormattable value) => value.ToString(null, CultureInfo.InvariantCulture);

    private static string CellReference(int zeroBasedColumn, int row)
    {
        var n = zeroBasedColumn + 1;
        var letters = new Stack<char>();
        while (n > 0)
        {
            n--;
            letters.Push((char)('A' + (n % 26)));
            n /= 26;
        }
        return $"{new string(letters.ToArray())}{Invariant(row)}";
    }

    private static void WritePart(ZipArchive archive, string path, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(path).Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(content);
    }

    private static void StartRow(XmlWriter xml, int row)
    {
        xml.WriteStartElement("row", MainNs);
        xml.WriteAttributeString("r", Invariant(row));
    }

    private static void WriteCell(XmlWriter xml, int col, int row, object? value, bool bold = false)
    {
        xml.WriteStartElement("c", MainNs);
        xml.WriteAttributeString("r", CellReference(col, row));
        if (bold) xml.WriteAttributeString("s", "1");

        if (value is double number && double.IsFinite(number))
        {
            xml.WriteElementString("v", MainNs, Invariant(number));
        }
        else if (value is string text)
        {
            // Never turn names, identifiers or remarks into formulas. Keep them literal
            // even when they begin with a formula marker or have leading zeroes.
            xml.WriteAttributeString("t", "inlineStr");
            xml.WriteStartElement("is", MainNs);
            xml.WriteStartElement("t", MainNs);
            xml.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
            xml.WriteString(ExcelText(text));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }

        xml.WriteEndElement();
    }

    [GeneratedRegex("_(?=[xX][0-9a-fA-F]{4}_)")]
    private static partial Regex ExcelEscapePattern();

    private static string ExcelText(string input)
    {
        var sanitized = new StringBuilder(Math.Min(input.Length, 32_767));
        foreach (var rune in input.EnumerateRunes())
        {
            if (sanitized.Length + rune.Utf16SequenceLength > 32_767) break;
            var code = rune.Value;
            if (code is 0x9 or 0xA or 0xD or (>= 0x20 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or >= 0x10000)
                sanitized.Append(rune.ToString());
            else
                sanitized.Append('\uFFFD');
        }

        // OOXML interprets _xHHHH_ as encoded data even in inline text.
        return ExcelEscapePattern().Replace(sanitized.ToString(), "_x005F_");
    }
}
