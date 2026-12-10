using System.Globalization;
using KoAkademyDesktop.Core.Models;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;
using PdfSharp.Pdf;

namespace KoAkademyDesktop.Services.Documents;

internal static partial class EnrollmentAssessmentPdf
{
    private static readonly Color Ink = Color.FromRgb(30, 58, 100);
    private static readonly Color Rule = Color.FromRgb(210, 219, 228);
    private static readonly CultureInfo PhilippineCulture = CultureInfo.GetCultureInfo("en-PH");

    static EnrollmentAssessmentPdf() => GlobalFontSettings.UseWindowsFontsUnderWindows = true;

    internal static FetchedDocumentResult Render(
        EnrollmentDetailDto detail, string school, bool demo, AssessmentPdfSettings settings, string? logoPath)
    {
        if (detail.IsSummaryOnly)
            throw new InvalidOperationException("This server returned an enrollment summary. The full enrollment record is required to produce an assessment.");
        var page = settings.Paper switch
        {
            AssessmentPdfPaper.Letter => (Width: 279.4, Height: 215.9),
            AssessmentPdfPaper.LongBond => (Width: 330.2, Height: 215.9),
            _ => (Width: 297.0, Height: 210.0),
        };
        using var pdf = settings.Layout == AssessmentPdfLayout.Institutional
            ? RenderInstitutional(detail, school, demo, settings, logoPath, page.Width, page.Height)
            : RenderStandard(detail, school, demo, settings, logoPath, page.Width, page.Height);
        var title = demo ? "Sample Assessment Form" : $"Assessment Form · {detail.StudentName}";
        pdf.Info.Title = title;
        using var bytes = new MemoryStream();
        pdf.Save(bytes, false);
        var fileName = demo ? "Assessment_Sample.pdf" : $"Assessment_{detail.StudentId}.pdf";
        return new(true, title, fileName, "application/pdf", bytes.ToArray());
    }

    private static PdfDocument RenderStandard(
        EnrollmentDetailDto detail, string school, bool demo, AssessmentPdfSettings settings, string? logoPath,
        double pageWidth, double pageHeight)
    {
        const double margin = 12;
        var doc = CreateDocument(9);
        var section = AddSection(doc, pageWidth, pageHeight, margin, margin, margin);
        section.PageSetup.FooterDistance = Unit.FromMillimeter(6);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 8;
        footer.AddText($"{detail.StudentId}   ·   Enrollment {detail.Id}   ·   ");
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        if (File.Exists(logoPath))
        {
            var logo = section.AddImage(logoPath);
            logo.LockAspectRatio = true;
            logo.Height = Unit.FromMillimeter(10);
        }
        section.AddParagraph(school).Format.Font.Bold = true;
        var heading = section.AddParagraph(demo ? "Assessment Form · Sample" : "Assessment Form");
        heading.Format.Font.Size = 19;
        heading.Format.Font.Color = Ink;
        heading.Format.SpaceAfter = 6;
        section.AddParagraph($"{detail.StudentName}   ·   {detail.StudentId}").Format.Font.Bold = true;
        var program = string.IsNullOrWhiteSpace(detail.ProgramTitle) ? detail.Program : detail.ProgramTitle;
        section.AddParagraph($"{program}   ·   Year {detail.YearLevel}   ·   {detail.TermLabel}   ·   {detail.Status}");

        var contentWidth = pageWidth - 2 * margin;
        AddStudyLoad(section, detail, contentWidth);
        AddFinances(section, detail, contentWidth);
        if (settings.ShowSignatures)
        {
            var signatures = section.AddParagraph("Assessed by ____________________       Student ____________________       Registrar ____________________       Cashier ____________________");
            signatures.Format.SpaceBefore = 18;
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        return renderer.PdfDocument;
    }

    private static Document CreateDocument(double fontSize)
    {
        var doc = new Document();
        var font = doc.Styles[StyleNames.Normal]!.Font;
        font.Name = "Arial";
        font.Size = fontSize;
        return doc;
    }

    private static Section AddSection(
        Document document, double width, double height, double left, double right, double top)
    {
        var section = document.AddSection();
        section.PageSetup.PageWidth = Unit.FromMillimeter(width);
        section.PageSetup.PageHeight = Unit.FromMillimeter(height);
        section.PageSetup.LeftMargin = Unit.FromMillimeter(left);
        section.PageSetup.RightMargin = Unit.FromMillimeter(right);
        section.PageSetup.TopMargin = Unit.FromMillimeter(top);
        section.PageSetup.BottomMargin = Unit.FromMillimeter(10);
        return section;
    }

    private static void AddStudyLoad(Section section, EnrollmentDetailDto detail, double width)
    {
        var table = MakeTable(section, ScaleColumns(width, [25, 67, 22, 15, 89, 27, 27]),
            ["Code", "Subject / section", "Type", "Units", "Schedule", "Lecture fee", "Lab fee"]);
        foreach (var s in detail.Subjects ?? [])
        {
            var schedule = s.Schedules is { Count: > 0 }
                ? string.Join("\n", s.Schedules.Select(slot =>
                    $"{slot.Day} {slot.TimeRange ?? $"{slot.StartTime}–{slot.EndTime}"}  {slot.Room ?? slot.DeliveryLabel}".Trim()))
                : s.Schedule;
            var type = s.ExcludeFromTuition ? "Excluded" : s.IsModular ? "Modular" : "Regular";
            var subject = string.Join("\n", new[] { s.SubjectTitle, s.Section, s.Instructor }.Where(v => !string.IsNullOrWhiteSpace(v)));
            AddRow(table, s.SubjectCode, subject, type, s.Units.ToString("0.##"), schedule, Money(s.LectureFee), Money(s.LaboratoryFee));
        }
        var count = detail.Subjects?.Count ?? 0;
        AddRow(table, "Total", $"{count} subject(s)", "", (detail.Subjects?.Sum(s => s.Units) ?? 0).ToString("0.##"),
            "", Money(detail.GrossLectureFee), Money(detail.TotalLaboratory)).Format.Font.Bold = true;
        table.Columns[5].Format.Alignment = table.Columns[6].Format.Alignment = ParagraphAlignment.Right;
    }

    private static void AddFinances(Section section, EnrollmentDetailDto d, double width)
    {
        var fees = new List<(string Label, double Amount)>();
        fees.Add(("Gross lecture fee", d.GrossLectureFee));
        if (d.DiscountAmount != 0 || d.Discount != 0)
            fees.Add(($"Discount {d.Discount:0.##}% {d.DiscountName}".TrimEnd(), -d.DiscountAmount));
        fees.Add(("Laboratory fee", d.TotalLaboratory));
        fees.Add(("Miscellaneous fee", d.MiscellaneousFee));
        if (d.TotalModularFee != 0) fees.Add(("Modular fee", d.TotalModularFee));
        foreach (var fee in d.AdditionalFees ?? [])
            fees.Add((fee.IsSeparateTransaction ? $"{fee.FeeName} (separate receipt)" : fee.FeeName, fee.Amount));
        if (d.AdditionalFees is not { Count: > 0 } && d.AdditionalFeesTotal != 0)
            fees.Add(("Additional fees", d.AdditionalFeesTotal));
        if (d.AssessmentAdjustment != 0) fees.Add(("Finance adjustment", d.AssessmentAdjustment));

        var summary = new List<(string Label, double Amount)>
        {
            ("Total assessment", d.OverallTuition),
            ("Downpayment", d.Downpayment),
            ("Total payments posted", d.TotalPaid),
            ("Balance", d.Balance)
        };
        if (d.OverpaymentCredit > 0) summary.Add(("Credit balance", d.OverpaymentCredit));
        var billing = MakeTable(section, ScaleColumns(width, [99, 37, 99, 37]), ["Breakdown of fees", "Amount", "Payment summary", "Amount"]);
        billing.Columns[1].Format.Alignment = billing.Columns[3].Format.Alignment = ParagraphAlignment.Right;
        for (var i = 0; i < Math.Max(fees.Count, summary.Count); i++)
            AddRow(billing, i < fees.Count ? fees[i].Label : "", i < fees.Count ? Money(fees[i].Amount) : "",
                i < summary.Count ? summary[i].Label : "", i < summary.Count ? Money(summary[i].Amount) : "");

        if (d.Installments is { Count: > 0 })
        {
            var installments = MakeTable(section, [72, 28, 36], ["Payment schedule", "Share", "Amount"]);
            installments.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            foreach (var payment in d.Installments.OrderBy(p => p.Sequence))
                AddRow(installments, payment.Term, $"{payment.Percentage:0.##}%", Money(payment.Amount));
        }
    }

    private static string Money(double amount) => amount.ToString("C2", PhilippineCulture);

    private static double[] ScaleColumns(double width, double[] weights)
    {
        var total = weights.Sum();
        return weights.Select(weight => width * weight / total).ToArray();
    }

    private static Table MakeTable(Section section, double[] widthsMm, string[] headings, Color? accent = null)
    {
        var gap = section.AddParagraph();
        gap.Format.Font.Size = 6;
        gap.Format.KeepWithNext = true;
        var table = section.AddTable();
        table.Rows.LeftIndent = 0;
        table.TopPadding = table.BottomPadding = 2;
        table.Borders.Bottom.Width = 0.4;
        table.Borders.Bottom.Color = Rule;
        foreach (var width in widthsMm) table.AddColumn(Unit.FromMillimeter(width));
        var header = AddRow(table, headings);
        header.HeadingFormat = true;
        header.Format.Font.Bold = true;
        header.Format.Font.Color = Colors.White;
        header.Shading.Color = accent ?? Ink;
        return table;
    }

    private static Row AddRow(Table table, params string?[] values)
    {
        var row = table.AddRow();
        for (var i = 0; i < values.Length; i++)
            row.Cells[i].AddParagraph(values[i] ?? "—");
        return row;
    }
}
