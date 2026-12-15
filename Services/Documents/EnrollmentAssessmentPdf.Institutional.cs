using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Scheduling;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace KoAkademyDesktop.Services.Documents;

internal static partial class EnrollmentAssessmentPdf
{
    private static readonly Color AssessmentBlue = Color.FromRgb(22, 61, 149);
    private static readonly Color AssessmentGrid = Color.FromRgb(196, 205, 217);
    private static readonly Color ScheduledCell = Color.FromRgb(218, 234, 252);
    private static readonly Color LabelPanel = Color.FromRgb(241, 243, 246);

    private static PdfDocument RenderInstitutional(
        EnrollmentDetailDto detail, string school, bool demo, AssessmentPdfSettings settings, string? logoPath,
        double width, double height)
    {
        const double margin = 6;
        const double gutter = 4;
        const double top = 22;
        var contentWidth = width - 2 * margin - gutter;
        var leftWidth = contentWidth * 0.69;
        var rightWidth = contentWidth - leftWidth;
        var rightStart = margin + leftWidth + gutter;

        // Format the academic and financial columns separately so either can paginate without clipping the other.
        var academics = CreateDocument(7.2);
        var academicSection = AddSection(academics, width, height, margin, width - margin - leftWidth, top);
        AddAssessmentStudent(academicSection, detail, leftWidth, DateTimeOffset.Now);
        AddAssessmentSubjects(academicSection, detail, leftWidth);
        AddWeeklySchedule(academicSection, detail.Subjects ?? [], leftWidth);

        var finances = CreateDocument(7.2);
        var financeSection = AddSection(finances, width, height, rightStart, margin, top);
        AddInstitutionalFees(financeSection, detail, rightWidth, settings.ShowSignatures);

        var left = new DocumentRenderer(academics);
        var right = new DocumentRenderer(finances);
        var pdf = new PdfDocument();
        try
        {
            left.PrepareDocument(pdf.RenderEvents);
            right.PrepareDocument(pdf.RenderEvents);
            var leftPages = left.FormattedDocument!.PageCount;
            var rightPages = right.FormattedDocument!.PageCount;
            var pageCount = Math.Max(leftPages, rightPages);
            using var logo = File.Exists(logoPath) ? XImage.FromFile(logoPath) : null;

            for (var number = 1; number <= pageCount; number++)
            {
                var page = pdf.AddPage();
                page.Width = XUnit.FromMillimeter(width);
                page.Height = XUnit.FromMillimeter(height);
                using var graphics = XGraphics.FromPdfPage(page);
                DrawAssessmentHeader(graphics, detail, school, demo, logo, width, margin);
                if (number <= leftPages) left.RenderPage(graphics, number, PageRenderOptions.RenderContent);
                if (number <= rightPages) right.RenderPage(graphics, number, PageRenderOptions.RenderContent);
                if (number <= leftPages && number <= rightPages)
                {
                    var divider = XUnit.FromMillimeter(rightStart - gutter / 2).Point;
                    var topPoint = XUnit.FromMillimeter(top).Point;
                    var bottom = (left.GetRenderInfoFromPage(number) ?? []).Concat(right.GetRenderInfoFromPage(number) ?? [])
                        .Select(info => info.LayoutInfo.ContentArea.Y.Point + info.LayoutInfo.ContentArea.Height.Point)
                        .DefaultIfEmpty(topPoint).Max();
                    graphics.DrawLine(new XPen(XColor.FromArgb(196, 205, 217), 0.4), divider,
                        topPoint, divider, bottom);
                }
                graphics.DrawString($"{number} / {pageCount}", new XFont("Arial", 7), XBrushes.DimGray,
                    new XRect(0, page.Height.Point - 19, page.Width.Point - XUnit.FromMillimeter(margin).Point, 10),
                    XStringFormats.CenterRight);
            }

            return pdf;
        }
        catch
        {
            pdf.Dispose();
            throw;
        }
    }

    private static void DrawAssessmentHeader(
        XGraphics graphics, EnrollmentDetailDto detail, string school, bool demo, XImage? logo, double width, double margin)
    {
        var left = XUnit.FromMillimeter(margin).Point;
        var pageWidth = XUnit.FromMillimeter(width).Point;
        var right = pageWidth - left;
        if (logo is not null)
        {
            var scale = 30.0 / Math.Max(logo.PixelWidth, logo.PixelHeight);
            graphics.DrawImage(logo, left, 19, logo.PixelWidth * scale, logo.PixelHeight * scale);
        }

        // Reserve the same space on either side to keep the institution name centered on the page.
        const double sideWidth = 92;
        var headingArea = new XRect(left + sideWidth, 19, right - left - 2 * sideWidth, 17);
        var heading = school.ToUpper(PhilippineCulture);
        var headingFont = new XFont("Arial", 12, XFontStyleEx.Bold);
        var measuredWidth = graphics.MeasureString(heading, headingFont).Width;
        if (measuredWidth > headingArea.Width)
            headingFont = new XFont("Arial", 12 * headingArea.Width / measuredWidth, XFontStyleEx.Bold);
        graphics.DrawString(heading, headingFont, XBrushes.Black, headingArea, XStringFormats.Center);
        graphics.DrawString("ASSESSMENT FORM", new XFont("Arial", 10, XFontStyleEx.Bold), XBrushes.Black,
            new XRect(left, 36, right - left, 13), XStringFormats.Center);

        var enrolled = !detail.IsCancelled && (detail.IsCompleted || string.Equals(detail.Status, "Enrolled", StringComparison.OrdinalIgnoreCase));
        var status = demo
            ? "SAMPLE ASSESSMENT"
            : detail.IsCancelled
                ? "CANCELLED / VOID"
                : enrolled
                    ? "OFFICIAL ASSESSMENT"
                    : "PRELIMINARY ASSESSMENT";
        var chip = new XRect(right - sideWidth, 24, sideWidth, 11);
        var statusInk = detail.IsCancelled && !demo
            ? XColor.FromArgb(165, 29, 45)
            : enrolled && !demo
                ? XColor.FromArgb(3, 95, 47)
                : XColor.FromArgb(132, 77, 11);
        var statusFill = detail.IsCancelled && !demo
            ? XColor.FromArgb(253, 232, 232)
            : enrolled && !demo
                ? XColor.FromArgb(225, 251, 232)
                : XColor.FromArgb(255, 246, 222);
        graphics.DrawRectangle(new XPen(statusInk, 0.55), new XSolidBrush(statusFill), chip);
        graphics.DrawString(status, new XFont("Arial", 6.2, XFontStyleEx.Bold), new XSolidBrush(statusInk), chip, XStringFormats.Center);

        var yearDigits = string.Concat((detail.SchoolYear ?? "").Where(char.IsAsciiDigit));
        var number = !demo && yearDigits.Length > 0 && long.TryParse(detail.Id, out var id)
            ? $"ASSMT-{yearDigits}-{id:D6}"
            : $"Enrollment {detail.Id}";
        graphics.DrawString(number, new XFont("Arial", 6), XBrushes.DimGray,
            new XRect(right - sideWidth, 36, sideWidth, 10), XStringFormats.CenterRight);
        graphics.DrawLine(XPens.Black, left, 56, right, 56);
    }

    private static void AddAssessmentStudent(Section section, EnrollmentDetailDto detail, double width, DateTimeOffset generatedAt)
    {
        var table = section.AddTable();
        table.Rows.LeftIndent = 0;
        table.AddColumn(Unit.FromMillimeter(width));
        table.TopPadding = table.BottomPadding = 3;
        table.Borders.Width = 0.45;
        table.Borders.Color = AssessmentGrid;
        var cell = table.AddRow().Cells[0];
        cell.Shading.Color = LabelPanel;
        var program = string.IsNullOrWhiteSpace(detail.ProgramTitle) || detail.ProgramTitle == detail.Program
            ? detail.Program : $"{detail.Program} — {detail.ProgramTitle}";
        var semester = detail.Semester switch
        {
            1 => "1st Semester",
            2 => "2nd Semester",
            3 => "Summer",
            _ => $"Semester {detail.Semester}",
        };
        var course = cell.AddParagraph();
        course.AddFormattedText("Course: ", TextFormat.Bold);
        course.AddText(program ?? "—");
        course.AddFormattedText("   |   Year Level: ", TextFormat.Bold);
        course.AddText(detail.YearLevel > 0 ? $"Year {detail.YearLevel}" : "—");
        var student = cell.AddParagraph();
        student.AddFormattedText("Full Name: ", TextFormat.Bold);
        student.AddText(detail.StudentName ?? "—");
        student.AddFormattedText("   |   ID: ", TextFormat.Bold);
        student.AddText(detail.StudentId ?? "—");
        student.AddFormattedText("   |   Scholarship: ", TextFormat.Bold);
        student.AddText(string.IsNullOrWhiteSpace(detail.ScholarshipLabel) ? "No Scholarship" : detail.ScholarshipLabel);
        var term = cell.AddParagraph();
        term.AddFormattedText("Semester/School Year: ", TextFormat.Bold);
        term.AddText($"{semester} {detail.SchoolYear}");
        term.AddFormattedText("   |   Date Generated: ", TextFormat.Bold);
        term.AddText(generatedAt.ToString("MMM dd, yyyy hh:mm tt", PhilippineCulture));
    }

    private static void AddAssessmentSubjects(Section section, EnrollmentDetailDto detail, double width)
    {
        var subjects = detail.Subjects ?? [];
        var table = MakeAssessmentGrid(section, ScaleColumns(width, [14, 38, 11, 9, 14, 14]),
            ["Code", "Subject Title", "Type", "Units", "Lec Fee", "Lab Fee"]);
        table.Columns[2].Format.Alignment = table.Columns[3].Format.Alignment = ParagraphAlignment.Center;
        table.Columns[4].Format.Alignment = table.Columns[5].Format.Alignment = ParagraphAlignment.Right;
        foreach (var subject in subjects)
        {
            var type = subject.ExcludeFromTuition ? "Excluded" : subject.IsModular ? "Modular" : "Regular";
            var row = AddRow(table, subject.SubjectCode, subject.SubjectTitle, type, $"{subject.Units:0.##}",
                Money(subject.LectureFee), Money(subject.LaboratoryFee));
            row.Cells[0].Format.Font.Bold = true;
            if (!string.IsNullOrWhiteSpace(subject.Section))
                row.Cells[1].AddParagraph($"Sec: {subject.Section}").Format.Font.Size = 6.2;
            var lecture = subject.EnrolledLectureUnits ?? subject.SubjectLectureUnits;
            var lab = subject.EnrolledLaboratoryUnits ?? subject.SubjectLaboratoryUnits;
            if (lecture is not null || lab is not null)
                row.Cells[3].AddParagraph($"({lecture ?? 0}/{lab ?? 0})").Format.Font.Size = 6.2;
        }
        var total = AddRow(table, $"TOTAL ({subjects.Count} Subjects)", "", "", $"{subjects.Sum(s => s.Units):0.##}",
            Money(detail.GrossLectureFee), Money(detail.TotalLaboratory));
        total.Cells[0].MergeRight = 2;
        total.Format.Font.Bold = true;
        total.Shading.Color = LabelPanel;
    }

    private static void AddWeeklySchedule(Section section, List<EnrollmentSubjectItemDto> subjects, double width)
    {
        if (subjects.Count == 0) return;
        var includesSunday = subjects.Any(subject => subject.Schedules?.Any(slot =>
            ScheduleConflictEngine.NormalizeDay(slot.Day) == "Sunday") == true);
        var days = ScheduleConflictEngine.WeekDays[..(includesSunday ? 7 : 6)];
        var dayWidth = width * 0.8 / days.Length;
        var table = MakeAssessmentGrid(section, [width * 0.2, .. Enumerable.Repeat(dayWidth, days.Length)],
            ["Subject", .. days.Select(day => day.Short)]);
        foreach (var dayColumn in table.Columns.Cast<Column>().Skip(1))
            dayColumn.Format.Alignment = ParagraphAlignment.Center;

        foreach (var subject in subjects)
        {
            var row = table.AddRow();
            row.Cells[0].AddParagraph(subject.SubjectCode ?? "—").Format.Font.Bold = true;
            row.Cells[0].AddParagraph(subject.SubjectTitle ?? "—").Format.Font.Size = 6.4;
            var schedule = (subject.Schedules ?? []).ToLookup(slot => ScheduleConflictEngine.NormalizeDay(slot.Day));
            if (!schedule.Any(group => days.Any(day => day.Key == group.Key)))
            {
                row.Cells[1].MergeRight = days.Length - 1;
                row.Cells[1].AddParagraph(string.IsNullOrWhiteSpace(subject.Schedule) ? "TBA" : subject.Schedule);
                continue;
            }

            for (var i = 0; i < days.Length; i++)
            {
                var cell = row.Cells[i + 1];
                if (!schedule.Contains(days[i].Key))
                {
                    cell.AddParagraph("·").Format.Font.Color = AssessmentGrid;
                    continue;
                }
                cell.Shading.Color = ScheduledCell;
                cell.Format.Alignment = ParagraphAlignment.Left;
                foreach (var slot in schedule[days[i].Key])
                    AddScheduleSlot(cell, slot, subject.Section);
            }
            foreach (var group in schedule.Where(group => !days.Any(day => day.Key == group.Key)))
            {
                foreach (var slot in group)
                    AddScheduleSlot(row.Cells[0], slot, subject.Section);
            }
        }
    }

    private static void AddScheduleSlot(Cell cell, ScheduleSlotDto slot, string? section)
    {
        var time = slot.TimeRange;
        if (string.IsNullOrWhiteSpace(time))
        {
            var start = ScheduleConflictEngine.ParseTimeToMinutes(slot.StartTime);
            var end = ScheduleConflictEngine.ParseTimeToMinutes(slot.EndTime);
            time = start >= 0 && end >= 0
                ? $"{ScheduleConflictEngine.FormatFullTime(start)}–{ScheduleConflictEngine.FormatFullTime(end)}"
                : "Time TBA";
        }

        var entry = cell.AddParagraph();
        entry.Format.Font.Size = 6.2;
        entry.AddFormattedText(time, TextFormat.Bold);
        if (!string.IsNullOrWhiteSpace(section))
        {
            entry.AddLineBreak();
            entry.AddText($"Sec: {section}");
        }
        entry.AddLineBreak();
        entry.AddText(slot.IsOnline
            ? string.IsNullOrWhiteSpace(slot.DeliveryLabel) ? "Online" : slot.DeliveryLabel
            : slot.Room ?? "Room TBA");
    }

    private static Table MakeAssessmentGrid(Section section, double[] widths, string[] headings)
    {
        var table = MakeTable(section, widths, headings, AssessmentBlue);
        table.Borders.Width = 0.4;
        table.Borders.Color = AssessmentGrid;
        table.TopPadding = table.BottomPadding = 1.4;
        table.LeftPadding = table.RightPadding = 3;
        return table;
    }

    private static void AddInstitutionalFees(Section section, EnrollmentDetailDto detail, double width, bool showSignatures)
    {
        var heading = section.AddParagraph("Breakdown of Fees");
        heading.Format.Font.Size = 10;
        heading.Format.Font.Bold = true;
        heading.Format.KeepWithNext = true;
        heading.Format.Borders.Bottom.Width = 0.9;
        heading.Format.Borders.Bottom.Color = AssessmentBlue;

        var tuition = MakeFeeBox(section, width, "Tuition Fee Details");
        AddFee(tuition, "Sub-Total (Tuition)", detail.GrossLectureFee);
        if (detail.Discount > 0 || detail.DiscountAmount > 0)
        {
            var discount = string.IsNullOrWhiteSpace(detail.DiscountName) ? "" : $" · {detail.DiscountName}";
            AddFee(tuition, $"Discount ({detail.Discount:0.##}%){discount}", -detail.DiscountAmount);
        }
        AddFee(tuition, "Net Lecture Tuition", detail.TotalLectures, bold: true);

        var fees = MakeFeeBox(section, width, "Additional Fees");
        AddAssessmentCharges(fees, detail);
        foreach (var fee in detail.AdditionalFees ?? [])
            AddFee(fees, fee.IsSeparateTransaction ? $"{fee.FeeName} (separate receipt)" : fee.FeeName, fee.Amount);
        if (detail.AdditionalFees is not { Count: > 0 } && detail.AdditionalFeesTotal != 0)
            AddFee(fees, "Other Fees", detail.AdditionalFeesTotal);

        var payment = MakeFeeBox(section, width, "Payment Summary");
        payment.Shading.Color = Color.FromRgb(237, 246, 255);
        AddFee(payment, "Tuition Fee", detail.TotalLectures);
        AddAssessmentCharges(payment, detail);
        if (detail.AdditionalFeesTotal != 0) AddFee(payment, "Additional Fees", detail.AdditionalFeesTotal);
        if (detail.AssessmentAdjustment != 0) AddFee(payment, "Finance Adjustment", detail.AssessmentAdjustment);
        AddFee(payment, "Total Amount", detail.OverallTuition, bold: true);
        AddFee(payment, "Required Downpayment", detail.Downpayment);
        if (detail.TotalPaid > 0)
            AddFee(payment, "Total Payments Posted", detail.TotalPaid);
        var balance = AddFee(payment, "Balance", detail.Balance, bold: true);
        balance.Format.Font.Color = AssessmentBlue;
        balance.Format.Font.Size = 9;
        if (detail.OverpaymentCredit > 0) AddFee(payment, "Credit Balance", detail.OverpaymentCredit);
        if (!string.IsNullOrWhiteSpace(detail.PaymentStatus))
        {
            var status = AddRow(payment, detail.PaymentStatus.ToUpper(PhilippineCulture), "");
            status.Cells[0].MergeRight = 1;
            status.Format.Alignment = ParagraphAlignment.Center;
            status.Format.Font.Bold = true;
            status.Shading.Color = detail.Balance > 0 ? Color.FromRgb(255, 242, 203) : Color.FromRgb(225, 251, 232);
        }

        if (detail.Installments is { Count: > 0 })
        {
            var installments = MakeFeeBox(section, width, "Payment Schedule");
            foreach (var entry in detail.Installments.OrderBy(entry => entry.Sequence))
                AddFee(installments, $"{entry.Term} ({entry.Percentage:0.##}%)", entry.Amount);
        }

        if (showSignatures) AddAssessmentSignatures(section, width, detail.StudentName);
    }

    private static void AddAssessmentCharges(Table table, EnrollmentDetailDto detail)
    {
        AddFee(table, "Laboratory Fee", detail.TotalLaboratory);
        AddFee(table, "Miscellaneous Fee", detail.MiscellaneousFee);
        if (detail.TotalModularFee != 0) AddFee(table, "Modular Fee", detail.TotalModularFee);
    }

    private static Table MakeFeeBox(Section section, double width, string title)
    {
        var gap = section.AddParagraph();
        gap.Format.Font.Size = 5;
        gap.Format.KeepWithNext = true;
        var table = section.AddTable();
        table.Rows.LeftIndent = 0;
        table.TopPadding = table.BottomPadding = 1.2;
        table.LeftPadding = table.RightPadding = 4;
        table.Borders.Color = AssessmentGrid;
        table.Borders.Width = 0;
        table.Borders.Left.Width = table.Borders.Right.Width = table.Borders.Bottom.Width = 0.55;
        table.AddColumn(Unit.FromMillimeter(width * 0.64));
        table.AddColumn(Unit.FromMillimeter(width * 0.36)).Format.Alignment = ParagraphAlignment.Right;
        var header = AddRow(table, title, "");
        header.Cells[0].MergeRight = 1;
        header.Borders.Top.Width = header.Borders.Bottom.Width = 0.55;
        header.Format.Font.Bold = true;
        header.Format.Font.Size = 8;
        header.HeadingFormat = true;
        return table;
    }

    private static Row AddFee(Table table, string label, double amount, bool bold = false)
    {
        var row = AddRow(table, label, Money(amount == 0 ? 0 : amount));
        row.Format.Font.Bold = bold;
        if (bold) row.Borders.Top.Width = 0.45;
        return row;
    }

    private static void AddAssessmentSignatures(Section section, double width, string? studentName)
    {
        var signatures = section.AddTable();
        signatures.Rows.LeftIndent = 0;
        signatures.TopPadding = 17;
        signatures.BottomPadding = 2;
        signatures.AddColumn(Unit.FromMillimeter(width * 0.48));
        signatures.AddColumn(Unit.FromMillimeter(width * 0.04));
        signatures.AddColumn(Unit.FromMillimeter(width * 0.48));
        AddRow(signatures, "", "", "").KeepWith = 3;
        var first = AddRow(signatures, "Assessed By", "", $"{studentName}\nStudent Signature");
        AddRow(signatures, "", "", "").KeepWith = 1;
        var second = AddRow(signatures, "Registrar", "", "Cashier");
        foreach (var row in new[] { first, second })
        {
            row.TopPadding = 2;
            row.Format.Font.Size = 6.5;
            row.Format.Font.Bold = true;
            row.Cells[0].Borders.Top.Width = row.Cells[2].Borders.Top.Width = 0.6;
        }
    }
}
