using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Finance;
using KoAkademyDesktop.Services.Hardware;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace KoAkademyDesktop.Services.Documents;

/// <summary>
/// High-speed local PDFsharp-MigraDoc vector PDF generators for counter documents
/// (COR, Registration Form, Grade Report, Official Receipt).
/// Renders in ~40-120ms directly on the workstation CPU instead of blocking VPS
/// Gotenberg Chromium workers and streaming large PDFs over WAN.
/// </summary>
internal static class EnrollmentCounterPdf
{
    private static readonly Color Ink = Color.FromRgb(25, 52, 92);
    private static readonly Color Accent = Color.FromRgb(15, 118, 110);
    private static readonly Color Muted = Color.FromRgb(92, 106, 122);
    private static readonly Color Rule = Color.FromRgb(208, 217, 226);
    private static readonly Color HeaderFill = Color.FromRgb(241, 245, 249);
    private static readonly Color SubtleFill = Color.FromRgb(248, 250, 252);
    private static readonly CultureInfo PhilippineCulture = CultureInfo.GetCultureInfo("en-PH");

    static EnrollmentCounterPdf() => GlobalFontSettings.UseWindowsFontsUnderWindows = true;

    internal static FetchedDocumentResult RenderCor(
        EnrollmentDetailDto detail,
        string school,
        string? logoPath,
        bool showSignatures = true,
        bool demo = false)
    {
        EnsureFullDetail(detail, "Certificate of Enrollment (COR)");

        var doc = CreateBaseDocument(9);
        var section = AddPortraitA4(doc, detail.StudentId, $"COR-{detail.Id}");
        const double contentWidth = 210.0 - 28.0; // 182mm

        AddInstitutionalHeader(section, school, logoPath,
            demo ? "CERTIFICATE OF ENROLLMENT (SAMPLE)" : "CERTIFICATE OF ENROLLMENT",
            "Official Proof of Current Term Registration",
            contentWidth);

        AddStudentMetadataCard(section, detail, contentWidth, includeStatus: true);

        var cert = section.AddParagraph(
            $"This is to certify that {detail.StudentName} (Student ID: {detail.StudentId}) is officially registered for {detail.TermLabel} under the program {ProgramLabel(detail)}, Year Level {detail.YearLevel}, with the following approved study load:");
        cert.Format.SpaceBefore = 8;
        cert.Format.SpaceAfter = 6;
        cert.Format.LineSpacingRule = LineSpacingRule.Multiple;
        cert.Format.LineSpacing = 1.2;

        AddStudyLoadTable(section, detail, contentWidth, includeSchedule: true);
        AddFinancialStandingStrip(section, detail, contentWidth);

        if (showSignatures)
        {
            AddSignatureBlock(section, contentWidth, ["Verified by (Registrar)", "Cashier / Accounting", "Student Signature"]);
        }

        return FinalizePdf(doc,
            title: $"Certificate of Enrollment (COR) · {detail.StudentName}",
            fileName: $"COR_{SanitizeToken(detail.StudentId)}.pdf",
            documentNumber: $"COR-{detail.Id}");
    }

    internal static FetchedDocumentResult RenderRegistrationForm(
        EnrollmentDetailDto detail,
        string school,
        string? logoPath,
        bool showSignatures = true,
        bool demo = false)
    {
        EnsureFullDetail(detail, "Registration Form");

        var doc = CreateBaseDocument(8.5);
        var section = AddPortraitA4(doc, detail.StudentId, $"REG-{detail.Id}");
        const double contentWidth = 210.0 - 28.0;

        AddInstitutionalHeader(section, school, logoPath,
            demo ? "OFFICIAL REGISTRATION FORM (SAMPLE)" : "OFFICIAL REGISTRATION FORM",
            "Student Copy · Approved Study Load & Fee Assessment",
            contentWidth);

        AddStudentMetadataCard(section, detail, contentWidth, includeStatus: true);
        AddStudyLoadTable(section, detail, contentWidth, includeSchedule: true);
        AddFeeSummaryTable(section, detail, contentWidth);

        if (detail.Installments is { Count: > 0 })
        {
            var instTitle = section.AddParagraph("INSTALLMENT PAYMENT SCHEDULE");
            instTitle.Format.Font.Size = 8;
            instTitle.Format.Font.Bold = true;
            instTitle.Format.Font.Color = Ink;
            instTitle.Format.SpaceBefore = 8;
            instTitle.Format.SpaceAfter = 3;

            var instTable = MakeTable(section, Scale(contentWidth, [100, 32, 50]), ["Term / Milestone", "Share", "Amount"]);
            instTable.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            instTable.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            foreach (var inst in detail.Installments.OrderBy(i => i.Sequence))
            {
                AddRow(instTable, inst.Term, $"{inst.Percentage:0.##}%", Money(inst.Amount));
            }
        }

        var conforme = section.AddParagraph(
            "Student Conformé: I hereby certify that the subjects, schedules, and assessment fees listed above are correct and agree to abide by institutional academic and financial policies.");
        conforme.Format.Font.Size = 7.5;
        conforme.Format.Font.Color = Muted;
        conforme.Format.SpaceBefore = 8;

        if (showSignatures)
        {
            AddSignatureBlock(section, contentWidth, ["Student Signature", "Academic Adviser / Dean", "Registrar / Cashier"]);
        }

        return FinalizePdf(doc,
            title: $"Registration Form · {detail.StudentName}",
            fileName: $"RegistrationForm_{SanitizeToken(detail.StudentId)}.pdf",
            documentNumber: $"REG-{detail.Id}");
    }

    internal static FetchedDocumentResult RenderGradeReport(
        EnrollmentDetailDto detail,
        string school,
        string? logoPath,
        bool showSignatures = true,
        bool demo = false)
    {
        EnsureFullDetail(detail, "Grade Report");

        var doc = CreateBaseDocument(9);
        var section = AddPortraitA4(doc, detail.StudentId, $"GR-{detail.Id}");
        const double contentWidth = 210.0 - 28.0;

        AddInstitutionalHeader(section, school, logoPath,
            demo ? "TERM GRADE REPORT (SAMPLE)" : "TERM GRADE REPORT",
            $"{detail.TermLabel} · Academic Performance Summary",
            contentWidth);

        AddStudentMetadataCard(section, detail, contentWidth, includeStatus: true);

        var table = MakeTable(section, Scale(contentWidth, [26, 74, 24, 14, 24, 20]),
            ["Code", "Subject Description", "Section", "Units", "Grade", "Status"]);
        table.Columns[3].Format.Alignment = ParagraphAlignment.Right;
        table.Columns[4].Format.Alignment = ParagraphAlignment.Center;
        table.Columns[5].Format.Alignment = ParagraphAlignment.Center;

        double totalUnits = 0;
        var gradedCount = 0;
        foreach (var subj in detail.Subjects ?? [])
        {
            totalUnits += subj.Units;
            var hasGrade = subj.HasGrades && !string.IsNullOrWhiteSpace(subj.GradeSummary);
            if (hasGrade) gradedCount++;
            var gradeText = hasGrade ? subj.GradeSummary! : "—";
            var statusText = hasGrade ? "Recorded" : "In Progress";
            AddRow(table, subj.SubjectCode, subj.SubjectTitle, subj.Section, subj.Units.ToString("0.##", CultureInfo.InvariantCulture), gradeText, statusText);
        }

        var subjectCount = detail.Subjects?.Count ?? 0;
        var totalRow = AddRow(table, "TOTAL", $"{subjectCount} subject(s) · {gradedCount} graded", "", totalUnits.ToString("0.##", CultureInfo.InvariantCulture), "", "");
        totalRow.Format.Font.Bold = true;
        totalRow.Shading.Color = SubtleFill;

        var note = section.AddParagraph(
            gradedCount < subjectCount
                ? "Note: Subjects marked 'In Progress' do not yet have finalized grades recorded for this term."
                : "All enrolled subjects for this term have recorded grades.");
        note.Format.Font.Size = 8;
        note.Format.Font.Color = Muted;
        note.Format.SpaceBefore = 8;

        if (showSignatures)
        {
            AddSignatureBlock(section, contentWidth, ["Prepared by", "Checked by (Registrar)", "Student / Guardian Copy"]);
        }

        return FinalizePdf(doc,
            title: $"Grade Report · {detail.StudentName}",
            fileName: $"GradeReport_{SanitizeToken(detail.StudentId)}.pdf",
            documentNumber: $"GR-{detail.Id}");
    }

    internal static FetchedDocumentResult RenderOfficialReceipt(
        EnrollmentDetailDto detail,
        EnrollmentTransactionDto tx,
        string school,
        string? logoPath,
        bool showSignatures = true,
        bool demo = false)
    {
        var doc = CreateBaseDocument(9);
        var section = doc.AddSection();
        // Compact A5 Landscape (210mm x 148mm) — ideal for counter half-sheet receipts
        section.PageSetup.PageWidth = Unit.FromMillimeter(210);
        section.PageSetup.PageHeight = Unit.FromMillimeter(148);
        section.PageSetup.LeftMargin = Unit.FromMillimeter(14);
        section.PageSetup.RightMargin = Unit.FromMillimeter(14);
        section.PageSetup.TopMargin = Unit.FromMillimeter(11);
        section.PageSetup.BottomMargin = Unit.FromMillimeter(10);
        section.PageSetup.FooterDistance = Unit.FromMillimeter(5);

        var receiptNo = string.IsNullOrWhiteSpace(tx.InvoiceNumber) ? $"OR-{tx.Id}" : tx.InvoiceNumber;
        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 7.5;
        footer.Format.Font.Color = Muted;
        footer.AddText($"{school}   ·   Receipt {receiptNo}   ·   Printed {DateTime.Now:yyyy-MM-dd HH:mm}");

        const double contentWidth = 210.0 - 28.0;
        AddInstitutionalHeader(section, school, logoPath,
            demo ? "OFFICIAL PAYMENT RECEIPT (SAMPLE)" : "OFFICIAL PAYMENT RECEIPT",
            $"Receipt No.: {receiptNo}   ·   Date: {(string.IsNullOrWhiteSpace(tx.DateLabel) ? DateTime.Now.ToString("MMM dd, yyyy") : tx.DateLabel)}",
            contentWidth);

        // Payor & Payment metadata
        var infoTable = section.AddTable();
        infoTable.Borders.Color = Rule;
        infoTable.Borders.Width = 0.5;
        infoTable.TopPadding = 4;
        infoTable.BottomPadding = 4;
        infoTable.LeftPadding = 6;
        infoTable.RightPadding = 6;
        infoTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.55));
        infoTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.45));

        var r1 = infoTable.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "RECEIVED FROM", $"{detail.StudentName} ({detail.StudentId})");
        AddLabelValue(r1.Cells[1], "PROGRAM & TERM", $"{ProgramLabel(detail)} · {detail.TermLabel}");

        var r2 = infoTable.AddRow();
        AddLabelValue(r2.Cells[0], "PAYMENT METHOD", string.IsNullOrWhiteSpace(tx.PaymentMethod) ? "Cash" : tx.PaymentMethod);
        AddLabelValue(r2.Cells[1], "STATUS", string.IsNullOrWhiteSpace(tx.Status) ? "Paid" : tx.Status);

        // Line-item table (render itemized settlement breakdown when available)
        var ledger = MakeTable(section, Scale(contentWidth, [115, 25, 42]), ["Particulars / Description", "Type", "Amount"]);
        ledger.Columns[2].Format.Alignment = ParagraphAlignment.Right;
        var desc = string.IsNullOrWhiteSpace(tx.Description) ? $"Tuition & Assessment Payment ({detail.TermLabel})" : tx.Description;
        var txType = string.IsNullOrWhiteSpace(tx.TransactionType) ? "Tuition" : tx.TransactionType;
        var hasBreakdown = tx.Settlements is not null &&
            (tx.Settlements.RegistrationFee > 0 || tx.Settlements.TuitionFee > 0 || tx.Settlements.MiscelanousFee > 0 || tx.Settlements.Others > 0);
        if (hasBreakdown && tx.Settlements is not null)
        {
            if (tx.Settlements.RegistrationFee > 0)
                AddRow(ledger, "Registration Fee", txType, Money(tx.Settlements.RegistrationFee));
            if (tx.Settlements.TuitionFee > 0)
                AddRow(ledger, "Tuition Fee", txType, Money(tx.Settlements.TuitionFee));
            if (tx.Settlements.MiscelanousFee > 0)
                AddRow(ledger, "Miscellaneous Fee", txType, Money(tx.Settlements.MiscelanousFee));
            if (tx.Settlements.Others > 0)
                AddRow(ledger, "Other Fees", txType, Money(tx.Settlements.Others));
        }
        else
        {
            AddRow(ledger, desc, txType, Money(tx.Amount));
        }

        var totalRow = AddRow(ledger, "TOTAL AMOUNT RECEIVED", "", Money(tx.Amount));
        totalRow.Format.Font.Bold = true;
        totalRow.Format.Font.Size = 10;
        totalRow.Shading.Color = HeaderFill;
        totalRow.Cells[2].Format.Font.Color = Accent;

        // Remaining balance summary bar
        AddFinancialStandingStrip(section, detail, contentWidth);

        if (showSignatures)
        {
            AddSignatureBlock(section, contentWidth, ["Cashier / Authorized Collector", "Payor / Student Signature"]);
        }

        return FinalizePdf(doc,
            title: $"Official Receipt · {receiptNo}",
            fileName: $"receipt-{SanitizeToken(receiptNo)}.pdf",
            documentNumber: receiptNo);
    }

    internal static FetchedDocumentResult RenderCashierReceipt(
        ReceiptPrintPayload receipt,
        string school,
        string? logoPath,
        bool showSignatures = true,
        bool demo = false)
    {
        var doc = CreateBaseDocument(9);
        var section = doc.AddSection();
        // Compact A5 Landscape (210mm x 148mm) — crisp half-sheet institutional Official Receipt
        section.PageSetup.PageWidth = Unit.FromMillimeter(210);
        section.PageSetup.PageHeight = Unit.FromMillimeter(148);
        section.PageSetup.LeftMargin = Unit.FromMillimeter(14);
        section.PageSetup.RightMargin = Unit.FromMillimeter(14);
        section.PageSetup.TopMargin = Unit.FromMillimeter(11);
        section.PageSetup.BottomMargin = Unit.FromMillimeter(10);
        section.PageSetup.FooterDistance = Unit.FromMillimeter(5);

        var receiptNo = string.IsNullOrWhiteSpace(receipt.ReceiptNumber) ? "OR-DRAFT" : receipt.ReceiptNumber.Trim();
        var schoolHeading = string.IsNullOrWhiteSpace(school) ? receipt.InstitutionName : school;
        var paidDate = receipt.PaidAt.ToLocalTime().ToString("MMM dd, yyyy · h:mm tt", CultureInfo.InvariantCulture);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 7.5;
        footer.Format.Font.Color = Muted;
        footer.AddText($"{schoolHeading}   ·   Receipt {receiptNo}   ·   Printed {DateTime.Now:yyyy-MM-dd HH:mm}");

        const double contentWidth = 210.0 - 28.0;
        var subtitle = $"Receipt No.: {receiptNo}   ·   Date: {paidDate}";
        if (!string.IsNullOrWhiteSpace(receipt.CampusName)
            && !string.Equals(receipt.CampusName.Trim(), schoolHeading.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            subtitle = $"{receipt.CampusName.Trim()}   ·   {subtitle}";
        }

        AddInstitutionalHeader(section, schoolHeading, logoPath,
            demo ? "OFFICIAL PAYMENT RECEIPT (SAMPLE)" : "OFFICIAL PAYMENT RECEIPT",
            subtitle,
            contentWidth);

        var infoTable = section.AddTable();
        infoTable.Borders.Color = Rule;
        infoTable.Borders.Width = 0.5;
        infoTable.TopPadding = 4;
        infoTable.BottomPadding = 4;
        infoTable.LeftPadding = 6;
        infoTable.RightPadding = 6;
        infoTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.56));
        infoTable.AddColumn(Unit.FromMillimeter(contentWidth * 0.44));

        var cleanName = CashierWorkflowHelper.CleanStudentDisplayName(receipt.StudentName);
        var programTerm = string.Join(" · ", new[] { receipt.Program, receipt.TermLabel }.Where(s => !string.IsNullOrWhiteSpace(s)));

        var r1 = infoTable.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "RECEIVED FROM", $"{cleanName} ({receipt.StudentId})");
        AddLabelValue(r1.Cells[1], "PROGRAM & TERM", string.IsNullOrWhiteSpace(programTerm) ? "Student Account" : programTerm);

        var r2 = infoTable.AddRow();
        var methodLabel = string.IsNullOrWhiteSpace(receipt.PaymentMethod) ? "Cash" : receipt.PaymentMethod;
        var refLabel = string.IsNullOrWhiteSpace(receipt.ReferenceNumber) ? "—" : receipt.ReferenceNumber;
        AddLabelValue(r2.Cells[0], "PAYMENT METHOD", methodLabel);
        AddLabelValue(r2.Cells[1], "REFERENCE / O.R. NO.", refLabel);

        var ledger = MakeTable(section, Scale(contentWidth, [112, 28, 42]), ["Particulars / Description", "Channel", "Amount"]);
        ledger.Columns[2].Format.Alignment = ParagraphAlignment.Right;

        if (receipt.LineItems is { Count: > 0 })
        {
            foreach (var item in receipt.LineItems)
            {
                AddRow(ledger, item.Label, methodLabel, Money(item.Amount));
            }
        }
        else
        {
            var particulars = string.IsNullOrWhiteSpace(receipt.Remarks)
                ? "Tuition & Assessment Payment"
                : receipt.Remarks.Trim();
            AddRow(ledger, particulars, methodLabel, Money(receipt.AmountPaid));
        }

        var totalRow = AddRow(ledger, "TOTAL AMOUNT RECEIVED", "", Money(receipt.AmountPaid));
        totalRow.Format.Font.Bold = true;
        totalRow.Format.Font.Size = 10;
        totalRow.Shading.Color = HeaderFill;
        totalRow.Cells[2].Format.Font.Color = Accent;

        // Compact settlement / balance bar
        var summary = section.AddTable();
        summary.Format.SpaceBefore = Unit.FromPoint(7);
        summary.Borders.Color = Rule;
        summary.Borders.Width = 0.5;
        summary.TopPadding = 4;
        summary.BottomPadding = 4;
        summary.LeftPadding = 6;
        summary.RightPadding = 6;

        var hasTender = receipt.CashTendered is double cashIn && cashIn > 0;
        if (hasTender)
        {
            summary.AddColumn(Unit.FromMillimeter(contentWidth * 0.34));
            summary.AddColumn(Unit.FromMillimeter(contentWidth * 0.33));
            summary.AddColumn(Unit.FromMillimeter(contentWidth * 0.33));
            var sr = summary.AddRow();
            sr.Shading.Color = SubtleFill;
            AddLabelValue(sr.Cells[0], "CASH RECEIVED", Money(receipt.CashTendered!.Value));
            AddLabelValue(sr.Cells[1], "CHANGE DUE", Money(receipt.ChangeDue ?? 0));
            AddLabelValue(sr.Cells[2], "REMAINING BALANCE", receipt.BalanceAfter is double b ? Money(b) : "—");
        }
        else
        {
            summary.AddColumn(Unit.FromMillimeter(contentWidth * 0.56));
            summary.AddColumn(Unit.FromMillimeter(contentWidth * 0.44));
            var sr = summary.AddRow();
            sr.Shading.Color = SubtleFill;
            AddLabelValue(sr.Cells[0], "COLLECTED BY", string.IsNullOrWhiteSpace(receipt.CashierName) ? "Cashier" : receipt.CashierName);
            AddLabelValue(sr.Cells[1], "REMAINING BALANCE", receipt.BalanceAfter is double b ? Money(b) : "—");
        }

        if (showSignatures)
        {
            var collectorCaption = string.IsNullOrWhiteSpace(receipt.CashierName)
                ? "Cashier / Authorized Collector"
                : $"{receipt.CashierName} · Authorized Collector";
            AddSignatureBlock(section, contentWidth, [collectorCaption, "Payor / Student Signature"]);
        }

        return FinalizePdf(doc,
            title: $"Official Receipt · {receiptNo}",
            fileName: $"receipt-{SanitizeToken(receiptNo)}.pdf",
            documentNumber: receiptNo);
    }

    private static void EnsureFullDetail(EnrollmentDetailDto detail, string label)
    {
        if (detail.IsSummaryOnly)
        {
            throw new InvalidOperationException($"The full enrollment record is required to generate {label}.");
        }
    }

    private static Document CreateBaseDocument(double fontSize)
    {
        var doc = new Document();
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = "Arial";
        normal.Font.Size = fontSize;
        normal.Font.Color = Color.FromRgb(20, 28, 38);
        return doc;
    }

    private static Section AddPortraitA4(Document doc, string studentId, string docRef)
    {
        var section = doc.AddSection();
        section.PageSetup.PageWidth = Unit.FromMillimeter(210);
        section.PageSetup.PageHeight = Unit.FromMillimeter(297);
        section.PageSetup.LeftMargin = Unit.FromMillimeter(14);
        section.PageSetup.RightMargin = Unit.FromMillimeter(14);
        section.PageSetup.TopMargin = Unit.FromMillimeter(14);
        section.PageSetup.BottomMargin = Unit.FromMillimeter(14);
        section.PageSetup.FooterDistance = Unit.FromMillimeter(7);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 7.5;
        footer.Format.Font.Color = Muted;
        footer.AddText($"Student {studentId}   ·   Ref {docRef}   ·   Generated {DateTime.Now:yyyy-MM-dd HH:mm}   ·   Page ");
        footer.AddPageField();
        footer.AddText(" of ");
        footer.AddNumPagesField();

        return section;
    }

    private static void AddInstitutionalHeader(
        Section section,
        string school,
        string? logoPath,
        string documentTitle,
        string subtitle,
        double contentWidth)
    {
        var header = section.AddTable();
        header.Borders.Bottom.Color = Ink;
        header.Borders.Bottom.Width = 1.25;
        header.BottomPadding = 6;

        var hasLogo = !string.IsNullOrWhiteSpace(logoPath) && File.Exists(logoPath);
        if (hasLogo)
        {
            header.AddColumn(Unit.FromMillimeter(16));
            header.AddColumn(Unit.FromMillimeter(contentWidth - 16));
        }
        else
        {
            header.AddColumn(Unit.FromMillimeter(contentWidth));
        }

        var row = header.AddRow();
        var textCell = hasLogo ? row.Cells[1] : row.Cells[0];
        if (hasLogo)
        {
            var img = row.Cells[0].AddImage(logoPath!);
            img.LockAspectRatio = true;
            img.Height = Unit.FromMillimeter(13);
            row.Cells[0].VerticalAlignment = VerticalAlignment.Center;
        }

        var schoolP = textCell.AddParagraph(school.ToUpperInvariant());
        schoolP.Format.Font.Size = 9.5;
        schoolP.Format.Font.Bold = true;
        schoolP.Format.Font.Color = Muted;

        var titleP = textCell.AddParagraph(documentTitle);
        titleP.Format.Font.Size = 15;
        titleP.Format.Font.Bold = true;
        titleP.Format.Font.Color = Ink;
        titleP.Format.SpaceBefore = 1;

        var subP = textCell.AddParagraph(subtitle);
        subP.Format.Font.Size = 8.5;
        subP.Format.Font.Color = Muted;
        subP.Format.SpaceBefore = 1;
    }

    private static void AddStudentMetadataCard(Section section, EnrollmentDetailDto detail, double contentWidth, bool includeStatus)
    {
        var spacer = section.AddParagraph();
        spacer.Format.SpaceBefore = 4;
        spacer.Format.SpaceAfter = 0;

        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.5;
        table.TopPadding = 4;
        table.BottomPadding = 4;
        table.LeftPadding = 6;
        table.RightPadding = 6;
        table.AddColumn(Unit.FromMillimeter(contentWidth * 0.52));
        table.AddColumn(Unit.FromMillimeter(contentWidth * 0.28));
        table.AddColumn(Unit.FromMillimeter(contentWidth * 0.20));

        var r1 = table.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "STUDENT NAME", detail.StudentName);
        AddLabelValue(r1.Cells[1], "STUDENT ID", detail.StudentId);
        AddLabelValue(r1.Cells[2], "YEAR LEVEL", $"Year {detail.YearLevel}");

        var r2 = table.AddRow();
        AddLabelValue(r2.Cells[0], "PROGRAM / COURSE", ProgramLabel(detail));
        AddLabelValue(r2.Cells[1], "ACADEMIC TERM", detail.TermLabel);
        AddLabelValue(r2.Cells[2], includeStatus ? "STATUS" : "ENROLLMENT #", includeStatus ? detail.Status : detail.Id);
    }

    private static void AddStudyLoadTable(Section section, EnrollmentDetailDto detail, double contentWidth, bool includeSchedule)
    {
        var widths = includeSchedule
            ? Scale(contentWidth, [24, 54, 22, 12, 70])
            : Scale(contentWidth, [28, 84, 34, 16, 20]);
        var headers = includeSchedule
            ? new[] { "Code", "Subject / Instructor", "Section", "Units", "Schedule & Room" }
            : new[] { "Code", "Subject Description", "Instructor", "Units", "Section" };

        var table = MakeTable(section, widths, headers);
        table.Columns[3].Format.Alignment = ParagraphAlignment.Right;

        double totalUnits = 0;
        foreach (var s in detail.Subjects ?? [])
        {
            totalUnits += s.Units;
            var scheduleText = s.Schedules is { Count: > 0 }
                ? string.Join("\n", s.Schedules.Select(slot =>
                    $"{slot.Day} {slot.TimeRange ?? $"{slot.StartTime}–{slot.EndTime}"} {slot.Room ?? slot.DeliveryLabel}".Trim()))
                : (s.Schedule ?? "TBA");
            var desc = string.IsNullOrWhiteSpace(s.Instructor) ? s.SubjectTitle : $"{s.SubjectTitle}\n{s.Instructor}";

            if (includeSchedule)
                AddRow(table, s.SubjectCode, desc, s.Section, s.Units.ToString("0.##", CultureInfo.InvariantCulture), scheduleText);
            else
                AddRow(table, s.SubjectCode, s.SubjectTitle, s.Instructor, s.Units.ToString("0.##", CultureInfo.InvariantCulture), s.Section);
        }

        var totalRow = AddRow(table, "TOTAL", $"{detail.Subjects?.Count ?? 0} subject(s)", "", totalUnits.ToString("0.##", CultureInfo.InvariantCulture), "");
        totalRow.Format.Font.Bold = true;
        totalRow.Shading.Color = SubtleFill;
    }

    private static void AddFeeSummaryTable(Section section, EnrollmentDetailDto d, double contentWidth)
    {
        var table = MakeTable(section, Scale(contentWidth, [92, 34, 28, 28]), ["Fee Component", "Amount", "Summary", "Amount"]);
        table.Columns[1].Format.Alignment = ParagraphAlignment.Right;
        table.Columns[3].Format.Alignment = ParagraphAlignment.Right;

        var left = new List<(string Label, double Amount)>
        {
            ("Gross Lecture Fee", d.GrossLectureFee),
            ("Laboratory Fee", d.TotalLaboratory),
            ("Miscellaneous Fee", d.MiscellaneousFee),
        };
        if (d.DiscountAmount != 0 || d.Discount != 0)
            left.Insert(1, ($"Discount ({d.Discount:0.##}%)", -d.DiscountAmount));
        if (d.TotalModularFee != 0)
            left.Add(("Modular Fee", d.TotalModularFee));
        if (d.AdditionalFeesTotal != 0)
            left.Add(("Additional Fees", d.AdditionalFeesTotal));

        var right = new List<(string Label, double Amount)>
        {
            ("Total Assessment", d.OverallTuition),
            ("Required Downpayment", d.Downpayment),
            ("Total Paid", d.TotalPaid),
            ("Balance Due", d.Balance),
        };

        var rows = Math.Max(left.Count, right.Count);
        for (var i = 0; i < rows; i++)
        {
            var r = AddRow(
                table,
                i < left.Count ? left[i].Label : "",
                i < left.Count ? Money(left[i].Amount) : "",
                i < right.Count ? right[i].Label : "",
                i < right.Count ? Money(right[i].Amount) : "");
            if (i == right.Count - 1)
            {
                r.Cells[2].Format.Font.Bold = true;
                r.Cells[3].Format.Font.Bold = true;
            }
        }
    }

    private static void AddFinancialStandingStrip(Section section, EnrollmentDetailDto detail, double contentWidth)
    {
        var spacer = section.AddParagraph();
        spacer.Format.SpaceBefore = 6;
        spacer.Format.SpaceAfter = 0;

        var strip = section.AddTable();
        strip.Borders.Color = Rule;
        strip.Borders.Width = 0.5;
        strip.TopPadding = 4;
        strip.BottomPadding = 4;
        strip.LeftPadding = 6;
        strip.RightPadding = 6;
        var colW = contentWidth / 3.0;
        strip.AddColumn(Unit.FromMillimeter(colW));
        strip.AddColumn(Unit.FromMillimeter(colW));
        strip.AddColumn(Unit.FromMillimeter(colW));

        var row = strip.AddRow();
        row.Shading.Color = SubtleFill;
        AddLabelValue(row.Cells[0], "TOTAL ASSESSMENT", Money(detail.OverallTuition));
        AddLabelValue(row.Cells[1], "TOTAL PAID", Money(detail.TotalPaid));
        AddLabelValue(row.Cells[2], "REMAINING BALANCE", detail.Balance > 0 ? Money(detail.Balance) : "Settled (PHP 0.00)");
    }

    private static void AddSignatureBlock(Section section, double contentWidth, string[] labels)
    {
        var spacer = section.AddParagraph();
        spacer.Format.SpaceBefore = 18;
        spacer.Format.SpaceAfter = 0;

        var table = section.AddTable();
        var colWidth = contentWidth / labels.Length;
        for (var i = 0; i < labels.Length; i++)
        {
            table.AddColumn(Unit.FromMillimeter(colWidth));
        }

        var lineRow = table.AddRow();
        var labelRow = table.AddRow();
        for (var i = 0; i < labels.Length; i++)
        {
            var lp = lineRow.Cells[i].AddParagraph("_____________________________");
            lp.Format.Alignment = ParagraphAlignment.Center;
            lp.Format.Font.Color = Muted;

            var tp = labelRow.Cells[i].AddParagraph(labels[i]);
            tp.Format.Alignment = ParagraphAlignment.Center;
            tp.Format.Font.Size = 8;
            tp.Format.Font.Color = Muted;
            tp.Format.SpaceBefore = 2;
        }
    }

    private static void AddLabelValue(Cell cell, string label, string value)
    {
        var lp = cell.AddParagraph(label);
        lp.Format.Font.Size = 6.8;
        lp.Format.Font.Bold = true;
        lp.Format.Font.Color = Muted;

        var vp = cell.AddParagraph(string.IsNullOrWhiteSpace(value) ? "—" : value);
        vp.Format.Font.Size = 9;
        vp.Format.Font.Bold = true;
        vp.Format.SpaceBefore = 1;
    }

    private static Table MakeTable(Section section, double[] widthsMm, string[] headers)
    {
        var spacer = section.AddParagraph();
        spacer.Format.SpaceBefore = 5;
        spacer.Format.SpaceAfter = 0;

        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.4;
        table.TopPadding = 3.5;
        table.BottomPadding = 3.5;
        table.LeftPadding = 4.5;
        table.RightPadding = 4.5;

        foreach (var w in widthsMm)
        {
            table.AddColumn(Unit.FromMillimeter(w));
        }

        var headerRow = AddRow(table, headers);
        headerRow.HeadingFormat = true;
        headerRow.Format.Font.Bold = true;
        headerRow.Format.Font.Size = 8;
        headerRow.Format.Font.Color = Ink;
        headerRow.Shading.Color = HeaderFill;
        return table;
    }

    private static Row AddRow(Table table, params string[] values)
    {
        var row = table.AddRow();
        for (var i = 0; i < values.Length && i < table.Columns.Count; i++)
        {
            row.Cells[i].AddParagraph(values[i] ?? string.Empty);
        }
        return row;
    }

    private static FetchedDocumentResult FinalizePdf(Document doc, string title, string fileName, string documentNumber)
    {
        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var pdf = renderer.PdfDocument;
        pdf.Info.Title = title;
        using var ms = new MemoryStream();
        pdf.Save(ms, false);
        return new FetchedDocumentResult(true, title, fileName, "application/pdf", ms.ToArray(), documentNumber);
    }

    private static double[] Scale(double targetWidth, double[] weights)
    {
        var sum = weights.Sum();
        return weights.Select(w => w * targetWidth / sum).ToArray();
    }

    private static string ProgramLabel(EnrollmentDetailDto detail) =>
        string.IsNullOrWhiteSpace(detail.ProgramTitle) ? detail.Program : $"{detail.Program} · {detail.ProgramTitle}";

    private static string Money(double value) =>
        string.Format(PhilippineCulture, "PHP {0:N2}", value);

    private static string SanitizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "doc";
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
        }
        return sb.Length > 0 ? sb.ToString() : "doc";
    }
}
