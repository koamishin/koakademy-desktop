using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Scheduling;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace KoAkademyDesktop.Services.Documents;

internal static class StudentSchedulePdf
{
    private static readonly Color HeaderBlue = Color.FromRgb(22, 61, 149);
    private static readonly Color BorderGray = Color.FromRgb(196, 205, 217);
    private static readonly Color SubtleFill = Color.FromRgb(241, 244, 248);
    private static readonly Color SlotFill = Color.FromRgb(224, 238, 255);
    private static readonly Color MutedText = Color.FromRgb(110, 120, 134);

    static StudentSchedulePdf() => GlobalFontSettings.UseWindowsFontsUnderWindows = true;

    internal static FetchedDocumentResult Render(
        StudentDetailDto student,
        IReadOnlyList<StudentEnrolledClassDto> classes,
        string termLabel,
        string schoolName,
        string? logoPath,
        bool isDemo)
    {
        const double pageWidth = 297.0;  // A4 landscape
        const double pageHeight = 210.0;
        const double margin = 9.0;
        var contentWidth = pageWidth - (2 * margin);

        var doc = new Document();
        var normal = doc.Styles[StyleNames.Normal]!.Font;
        normal.Name = "Arial";
        normal.Size = 8.0;

        var section = doc.AddSection();
        section.PageSetup.PageWidth = Unit.FromMillimeter(pageWidth);
        section.PageSetup.PageHeight = Unit.FromMillimeter(pageHeight);
        section.PageSetup.LeftMargin = Unit.FromMillimeter(margin);
        section.PageSetup.RightMargin = Unit.FromMillimeter(margin);
        section.PageSetup.TopMargin = Unit.FromMillimeter(margin);
        section.PageSetup.BottomMargin = Unit.FromMillimeter(10);
        section.PageSetup.FooterDistance = Unit.FromMillimeter(5);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 7.5;
        footer.Format.Font.Color = MutedText;
        footer.AddText($"{student.StudentId}   ·   {termLabel}   ·   Printed {DateTime.Now:MMM d, yyyy h:mm tt}   ·   Page ");
        footer.AddPageField();
        footer.AddText(" / ");
        footer.AddNumPagesField();

        // Top Header (Logo + School Name + Title)
        var headerTable = section.AddTable();
        headerTable.Rows.LeftIndent = 0;
        headerTable.Borders.Visible = false;
        headerTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.72));
        headerTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.28));
        var hRow = headerTable.AddRow();

        if (!string.IsNullOrWhiteSpace(logoPath) && File.Exists(logoPath))
        {
            var logoImg = hRow.Cells[0].AddImage(logoPath);
            logoImg.LockAspectRatio = true;
            logoImg.Height = Unit.FromMillimeter(9);
        }

        var schoolPara = hRow.Cells[0].AddParagraph(schoolName.ToUpper(CultureInfo.GetCultureInfo("en-PH")));
        schoolPara.Format.Font.Bold = true;
        schoolPara.Format.Font.Size = 10.5;
        schoolPara.Format.SpaceBefore = 2;

        var titlePara = hRow.Cells[0].AddParagraph(isDemo ? "Student Study Schedule · Demo" : "Official Student Study Schedule");
        titlePara.Format.Font.Bold = true;
        titlePara.Format.Font.Size = 15;
        titlePara.Format.Font.Color = HeaderBlue;
        titlePara.Format.SpaceAfter = 4;

        var rightMeta = hRow.Cells[1].AddParagraph(termLabel);
        rightMeta.Format.Alignment = ParagraphAlignment.Right;
        rightMeta.Format.Font.Bold = true;
        rightMeta.Format.Font.Size = 9.5;
        rightMeta.Format.Font.Color = HeaderBlue;

        var totalUnits = classes.Sum(c => c.Units);
        var loadMeta = hRow.Cells[1].AddParagraph($"{classes.Count} {(classes.Count == 1 ? "subject" : "subjects")} · {totalUnits:0.##} units");
        loadMeta.Format.Alignment = ParagraphAlignment.Right;
        loadMeta.Format.Font.Size = 8.5;
        loadMeta.Format.Font.Color = MutedText;

        // Student Info Box
        var infoTable = section.AddTable();
        infoTable.Rows.LeftIndent = 0;
        infoTable.Borders.Width = 0.45;
        infoTable.Borders.Color = BorderGray;
        infoTable.TopPadding = infoTable.BottomPadding = 3.5;
        infoTable.LeftPadding = infoTable.RightPadding = 5;
        infoTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.56));
        infoTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.44));
        var infoRow = infoTable.AddRow();
        infoRow.Shading.Color = SubtleFill;

        var leftInfo = infoRow.Cells[0].AddParagraph();
        leftInfo.AddFormattedText("Student: ", TextFormat.Bold);
        leftInfo.AddText(student.FullName);
        leftInfo.AddLineBreak();
        leftInfo.AddFormattedText("Program: ", TextFormat.Bold);
        var program = string.IsNullOrWhiteSpace(student.ProgramTitle) || string.Equals(student.ProgramTitle, student.Program, StringComparison.OrdinalIgnoreCase)
            ? student.Program
            : $"{student.Program} — {student.ProgramTitle}";
        leftInfo.AddText(string.IsNullOrWhiteSpace(program) ? "—" : program);

        var rightInfo = infoRow.Cells[1].AddParagraph();
        rightInfo.AddFormattedText("Student ID: ", TextFormat.Bold);
        rightInfo.AddText(string.IsNullOrWhiteSpace(student.StudentId) ? "—" : student.StudentId);
        rightInfo.AddFormattedText("    |    Year Level: ", TextFormat.Bold);
        rightInfo.AddText(string.IsNullOrWhiteSpace(student.YearLevel) ? "—" : student.YearLevel);
        rightInfo.AddLineBreak();
        rightInfo.AddFormattedText("Status: ", TextFormat.Bold);
        rightInfo.AddText(string.IsNullOrWhiteSpace(student.CurrentEnrollmentStatus) ? student.Status : student.CurrentEnrollmentStatus);

        // Enrolled Subjects Table
        var subjHeading = section.AddParagraph("Enrolled Class Load");
        subjHeading.Format.Font.Bold = true;
        subjHeading.Format.Font.Size = 9.5;
        subjHeading.Format.Font.Color = HeaderBlue;
        subjHeading.Format.SpaceBefore = 6;
        subjHeading.Format.SpaceAfter = 2;
        subjHeading.Format.KeepWithNext = true;

        var loadTable = MakeGrid(
            section,
            ScaleColumns(contentWidth, [26, 76, 22, 16, 52, 83]),
            ["Code", "Subject Title", "Section", "Units", "Faculty", "Schedule & Room"]);
        loadTable.Columns[3].Format.Alignment = ParagraphAlignment.Center;

        if (classes.Count == 0)
        {
            var emptyRow = loadTable.AddRow();
            emptyRow.Cells[0].MergeRight = 5;
            var p = emptyRow.Cells[0].AddParagraph("No enrolled class sections for this term.");
            p.Format.Font.Color = MutedText;
            p.Format.Alignment = ParagraphAlignment.Center;
        }
        else
        {
            foreach (var cls in classes)
            {
                var row = loadTable.AddRow();
                row.Cells[0].AddParagraph(cls.SubjectCode).Format.Font.Bold = true;
                row.Cells[1].AddParagraph(string.IsNullOrWhiteSpace(cls.SubjectTitle) ? "—" : cls.SubjectTitle);
                row.Cells[2].AddParagraph(string.IsNullOrWhiteSpace(cls.Section) ? "TBA" : cls.Section);
                row.Cells[3].AddParagraph($"{cls.Units:0.##}");
                row.Cells[4].AddParagraph(string.IsNullOrWhiteSpace(cls.FacultyName) ? "TBA" : cls.FacultyName);
                var scheduleDesc = cls.Schedules is { Count: > 0 }
                    ? string.Join("\n", cls.Schedules.Select(FormatSlotLine))
                    : (string.IsNullOrWhiteSpace(cls.EffectiveSchedule) ? "Schedule TBA" : cls.EffectiveSchedule);
                row.Cells[5].AddParagraph(scheduleDesc);
            }

            var totalRow = loadTable.AddRow();
            totalRow.Shading.Color = SubtleFill;
            totalRow.Format.Font.Bold = true;
            totalRow.Cells[0].MergeRight = 2;
            totalRow.Cells[0].AddParagraph($"TOTAL ({classes.Count} {(classes.Count == 1 ? "Class" : "Classes")})");
            totalRow.Cells[3].AddParagraph($"{totalUnits:0.##}");
            totalRow.Cells[4].MergeRight = 1;
            totalRow.Cells[4].AddParagraph(termLabel);
        }

        // Weekly Timetable Grid
        if (classes.Count > 0)
        {
            var matrixHeading = section.AddParagraph("Weekly Class Timetable");
            matrixHeading.Format.Font.Bold = true;
            matrixHeading.Format.Font.Size = 9.5;
            matrixHeading.Format.Font.Color = HeaderBlue;
            matrixHeading.Format.SpaceBefore = 7;
            matrixHeading.Format.SpaceAfter = 2;
            matrixHeading.Format.KeepWithNext = true;

            var hasSunday = classes.Any(c => (c.Schedules ?? []).Any(s => ScheduleConflictEngine.NormalizeDay(s.Day) == "Sunday"));
            var days = ScheduleConflictEngine.WeekDays[..(hasSunday ? 7 : 6)];
            var subjectColWidth = contentWidth * 0.22;
            var dayColWidth = (contentWidth - subjectColWidth) / days.Length;

            var matrixTable = MakeGrid(
                section,
                [subjectColWidth, .. Enumerable.Repeat(dayColWidth, days.Length)],
                ["Subject", .. days.Select(d => d.Short)]);
            foreach (var col in matrixTable.Columns.Cast<Column>().Skip(1))
            {
                col.Format.Alignment = ParagraphAlignment.Center;
            }

            foreach (var cls in classes)
            {
                var row = matrixTable.AddRow();
                row.Cells[0].AddParagraph(cls.SubjectCode).Format.Font.Bold = true;
                var titleP = row.Cells[0].AddParagraph(cls.SubjectTitle);
                titleP.Format.Font.Size = 7;
                titleP.Format.Font.Color = MutedText;

                var byDay = (cls.Schedules ?? []).ToLookup(s => ScheduleConflictEngine.NormalizeDay(s.Day), StringComparer.OrdinalIgnoreCase);
                if (!byDay.Any(g => days.Any(d => string.Equals(d.Key, g.Key, StringComparison.OrdinalIgnoreCase))))
                {
                    row.Cells[1].MergeRight = days.Length - 1;
                    var tbaP = row.Cells[1].AddParagraph(string.IsNullOrWhiteSpace(cls.EffectiveSchedule) ? "Schedule TBA" : cls.EffectiveSchedule);
                    tbaP.Format.Font.Color = MutedText;
                    continue;
                }

                for (var i = 0; i < days.Length; i++)
                {
                    var cell = row.Cells[i + 1];
                    if (!byDay.Contains(days[i].Key))
                    {
                        var dash = cell.AddParagraph("·");
                        dash.Format.Font.Color = BorderGray;
                        continue;
                    }

                    cell.Shading.Color = SlotFill;
                    cell.Format.Alignment = ParagraphAlignment.Left;
                    foreach (var slot in byDay[days[i].Key])
                    {
                        var entry = cell.AddParagraph();
                        entry.Format.Font.Size = 7;
                        entry.AddFormattedText(FormatTimeOnly(slot), TextFormat.Bold);
                        if (!string.IsNullOrWhiteSpace(cls.Section))
                        {
                            entry.AddLineBreak();
                            entry.AddText($"Sec: {cls.Section}");
                        }
                        var room = slot.IsOnline
                            ? (string.IsNullOrWhiteSpace(slot.DeliveryLabel) ? "Online" : slot.DeliveryLabel)
                            : (!string.IsNullOrWhiteSpace(slot.Room) ? slot.Room : (cls.RoomName ?? "Room TBA"));
                        entry.AddLineBreak();
                        entry.AddText(room);
                    }
                }
            }
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        var pdf = renderer.PdfDocument;
        var title = $"Study Schedule — {student.FullName}";
        pdf.Info.Title = title;
        using var stream = new MemoryStream();
        pdf.Save(stream, false);
        var safeId = string.IsNullOrWhiteSpace(student.StudentId) ? student.Id : student.StudentId;
        return new FetchedDocumentResult(
            IsSuccess: true,
            Title: title,
            FileName: $"Schedule_{safeId}.pdf",
            ContentType: "application/pdf",
            Bytes: stream.ToArray());
    }

    private static string FormatSlotLine(StudentClassScheduleSlotDto slot)
    {
        var day = ScheduleConflictEngine.WeekDays
            .FirstOrDefault(w => string.Equals(w.Key, ScheduleConflictEngine.NormalizeDay(slot.Day), StringComparison.OrdinalIgnoreCase))
            .Short ?? slot.Day;
        var room = slot.IsOnline
            ? (string.IsNullOrWhiteSpace(slot.DeliveryLabel) ? "Online" : slot.DeliveryLabel)
            : slot.Room;
        return string.IsNullOrWhiteSpace(room)
            ? $"{day} {FormatTimeOnly(slot)}"
            : $"{day} {FormatTimeOnly(slot)} ({room})";
    }

    private static string FormatTimeOnly(StudentClassScheduleSlotDto slot)
    {
        var start = ScheduleConflictEngine.ParseTimeToMinutes(slot.StartTime);
        var end = ScheduleConflictEngine.ParseTimeToMinutes(slot.EndTime);
        if (start >= 0 && end > start)
        {
            return $"{ScheduleConflictEngine.FormatFullTime(start)}–{ScheduleConflictEngine.FormatFullTime(end)}";
        }
        return !string.IsNullOrWhiteSpace(slot.TimeRange) ? slot.TimeRange : $"{slot.StartTime}–{slot.EndTime}";
    }

    private static double[] ScaleColumns(double targetWidth, double[] weights)
    {
        var sum = weights.Sum();
        return weights.Select(w => targetWidth * (w / sum)).ToArray();
    }

    private static Table MakeGrid(Section section, double[] widths, string[] headings)
    {
        var table = section.AddTable();
        table.Rows.LeftIndent = 0;
        table.Borders.Width = 0.4;
        table.Borders.Color = BorderGray;
        table.TopPadding = table.BottomPadding = 1.6;
        table.LeftPadding = table.RightPadding = 3.5;
        foreach (var w in widths)
        {
            table.AddColumn(Unit.FromMillimeter(w));
        }

        var header = table.AddRow();
        header.HeadingFormat = true;
        header.Shading.Color = HeaderBlue;
        header.Format.Font.Bold = true;
        header.Format.Font.Color = Colors.White;
        header.Format.Font.Size = 8;
        for (var i = 0; i < headings.Length; i++)
        {
            header.Cells[i].AddParagraph(headings[i]);
        }

        return table;
    }
}
