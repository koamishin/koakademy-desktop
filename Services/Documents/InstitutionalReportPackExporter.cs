using System.Globalization;
using System.Text;
using KoAkademyDesktop.Core.Models;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace KoAkademyDesktop.Services.Documents;

/// <summary>
/// High-speed local PDFsharp-MigraDoc &amp; Excel-ready UTF-8 BOM CSV exporter for Phase 3
/// Institutional Reporting Packs (Financial &amp; Cashier Audit, Academic &amp; Registrar Census,
/// and Executive Multi-Campus Consolidated Rollup).
/// </summary>
public static class InstitutionalReportPackExporter
{
    private const double ContentWidthMm = 210.0 - 28.0; // A4 portrait (210mm) - 14mm left/right margins = 182mm

    private static readonly Color Ink = Color.FromRgb(24, 34, 48);
    private static readonly Color Accent = Color.FromRgb(180, 83, 9);
    private static readonly Color Success = Color.FromRgb(15, 123, 15);
    private static readonly Color Warning = Color.FromRgb(157, 93, 0);
    private static readonly Color Danger = Color.FromRgb(196, 43, 28);
    private static readonly Color Info = Color.FromRgb(0, 103, 192);
    private static readonly Color Muted = Color.FromRgb(92, 106, 122);
    private static readonly Color Rule = Color.FromRgb(208, 217, 226);
    private static readonly Color HeaderFill = Color.FromRgb(241, 245, 249);
    private static readonly Color SubtleFill = Color.FromRgb(248, 250, 252);
    private static readonly Color ZebraFill = Color.FromRgb(251, 252, 254);
    private static readonly Color TotalFill = Color.FromRgb(236, 242, 248);

    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    static InstitutionalReportPackExporter() => GlobalFontSettings.UseWindowsFontsUnderWindows = true;

    // --- 1. Financial & Cashier Audit Pack ---

    public static byte[] RenderFinancialAuditPdf(
        FinancialAuditReportDto report,
        string institutionName,
        string campusName,
        string preparedBy)
    {
        ArgumentNullException.ThrowIfNull(report);

        var schoolTitle = NormalizeOrDefault(institutionName, "KoAkademy Institution");
        var campusLabel = NormalizeOrDefault(campusName, "All Campuses");
        var periodLabel = NormalizeOrDefault(report.PeriodLabel, "Current Academic Term");
        var rangeLabel = FormatRangeLabel(report.Range);
        var author = NormalizeOrDefault(preparedBy, "Administrator");
        var generatedDisplay = FormatGeneratedTimestamp(report.GeneratedAt);

        var (doc, section) = CreateDocument(
            schoolTitle,
            "Financial & Cashier Audit Pack",
            generatedDisplay);

        AddHeader(
            section,
            schoolTitle,
            "FINANCIAL & CASHIER AUDIT PACK",
            $"Collection standing, receivables aging, payment channels, and cashier reconciliation ({rangeLabel})");

        AddMetadataStrip(
            section,
            "CAMPUS / SCOPE", campusLabel,
            "ACADEMIC TERM & WINDOW", $"{periodLabel} ({rangeLabel})",
            "PREPARED BY", $"{author}\n{generatedDisplay}");

        var summary = report.Summary ?? new FinancialAuditSummaryDto();
        AddSectionHeading(
            section,
            "EXECUTIVE FINANCIAL STANDING",
            "Assessed tuition, posted collections, current receivables, and prior-semester arrears");
        AddFinancialSummaryBox(section, summary);

        if (report.ArAgingRows is { Count: > 0 } agingRows)
        {
            AddSectionHeading(
                section,
                "ACCOUNTS RECEIVABLE & PRIOR-TERM ARREARS AGING",
                $"{agingRows.Count:N0} student ledger accounts with outstanding balances");

            var t = MakeTable(
                section,
                Scale(ContentWidthMm, [22, 42, 16, 24, 24, 24, 11, 19]),
                ["Student No.", "Student Name", "Program", "Current Term", "Prior Arrears", "Total Balance", "Terms", "Standing"]);
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[4].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[5].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[6].Format.Alignment = ParagraphAlignment.Center;
            t.Columns[7].Format.Alignment = ParagraphAlignment.Center;

            double sumCurrent = 0;
            double sumPrior = 0;
            double sumTotal = 0;

            for (var i = 0; i < agingRows.Count; i++)
            {
                var row = agingRows[i];
                sumCurrent += row.CurrentTermBalance;
                sumPrior += row.PriorArrearsBalance;
                sumTotal += row.TotalBalance;

                var standingLabel = string.IsNullOrWhiteSpace(row.Standing) ? "Current Due" : SafeText(row.Standing);
                var tr = AddRow(
                    t,
                    SafeText(row.StudentNumber),
                    SafeText(row.StudentName),
                    SafeText(row.Program ?? "-"),
                    Money(row.CurrentTermBalance),
                    Money(row.PriorArrearsBalance),
                    Money(row.TotalBalance),
                    row.UnpaidTermsCount.ToString("N0", CultureInfo.InvariantCulture),
                    standingLabel);
                tr.Format.Font.Size = 7.4;
                tr.Cells[5].Format.Font.Bold = true;
                if (row.PriorArrearsBalance > 0)
                {
                    tr.Cells[4].Format.Font.Color = Danger;
                    tr.Cells[4].Format.Font.Bold = true;
                }
                tr.Cells[7].Format.Font.Bold = true;
                tr.Cells[7].Format.Font.Color = StandingColor(row.Standing);
                if (i % 2 == 1) tr.Shading.Color = ZebraFill;
            }

            var totalRow = AddRow(
                t,
                "TOTAL",
                $"{agingRows.Count:N0} accounts",
                string.Empty,
                Money(sumCurrent),
                Money(sumPrior),
                Money(sumTotal),
                string.Empty,
                string.Empty);
            StyleTotalsRow(totalRow, fontSize: 7.6);
        }

        if (report.ByMethod is { Count: > 0 } methods)
        {
            AddSectionHeading(
                section,
                "COLLECTIONS BY PAYMENT METHOD",
                $"{summary.PeriodTransactions:N0} receipts totaling {Money(summary.PeriodVolume)} ({rangeLabel})");

            var t = MakeTable(section, Scale(ContentWidthMm, [82, 26, 46, 28]), ["Payment Method", "Receipts", "Amount", "Share"]);
            t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;

            for (var i = 0; i < methods.Count; i++)
            {
                var m = methods[i];
                var r = AddRow(t, SafeText(m.DisplayLabel), m.Count.ToString("N0", CultureInfo.InvariantCulture), Money(m.Amount), $"{m.Percent:F1}%");
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }
        }

        if (report.ByCategory is { Count: > 0 } categories)
        {
            AddSectionHeading(section, "COLLECTIONS BY CHARGE CATEGORY", null);

            var t = MakeTable(section, Scale(ContentWidthMm, [82, 26, 46, 28]), ["Charge Category", "Receipts", "Amount", "Share"]);
            t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;

            for (var i = 0; i < categories.Count; i++)
            {
                var c = categories[i];
                var r = AddRow(t, SafeText(c.Label), c.Count.ToString("N0", CultureInfo.InvariantCulture), Money(c.Amount), $"{c.Percent:F1}%");
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }
        }

        if (report.ByCashier is { Count: > 0 } cashiers)
        {
            AddSectionHeading(section, "CASHIER COLLECTION LEADERBOARD", null);

            var t = MakeTable(section, Scale(ContentWidthMm, [82, 26, 46, 28]), ["Cashier", "Receipts", "Collected", "Share"]);
            t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;

            for (var i = 0; i < cashiers.Count; i++)
            {
                var c = cashiers[i];
                var r = AddRow(t, SafeText(c.Name), c.Count.ToString("N0", CultureInfo.InvariantCulture), Money(c.Amount), $"{c.Percent:F1}%");
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }
        }

        return FinalizePdf(
            doc,
            title: $"Financial & Cashier Audit Pack - {schoolTitle}",
            author: author,
            subject: $"Institutional Financial Audit ({periodLabel}, {rangeLabel})");
    }

    public static byte[] BuildFinancialAuditCsv(FinancialAuditReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        var summary = report.Summary ?? new FinancialAuditSummaryDto();

        AppendCsvRow(sb, "FINANCIAL & CASHIER AUDIT REPORT");
        AppendCsvRow(sb, "Period", report.PeriodLabel ?? "Current Term", "Window", FormatRangeLabel(report.Range), "Generated At", report.GeneratedAt ?? string.Empty);
        AppendCsvRow(sb);

        AppendCsvRow(sb, "SUMMARY METRICS");
        AppendCsvRow(sb, "Metric", "Value");
        AppendCsvRow(sb, "Total Assessed (PHP)", Numeric(summary.TotalAssessed));
        AppendCsvRow(sb, "Total Collected (PHP)", Numeric(summary.TotalCollected));
        AppendCsvRow(sb, "Current Term Collectibles (PHP)", Numeric(summary.CurrentTermCollectibles));
        AppendCsvRow(sb, "Prior-Term Arrears Total (PHP)", Numeric(summary.PriorArrearsTotal));
        AppendCsvRow(sb, "Prior-Term Arrears Accounts", IntText(summary.PriorArrearsCount));
        AppendCsvRow(sb, "Collection Rate (%)", PercentText(summary.CollectionRate));
        AppendCsvRow(sb, "Period Volume (PHP)", Numeric(summary.PeriodVolume));
        AppendCsvRow(sb, "Period Transactions", IntText(summary.PeriodTransactions));
        AppendCsvRow(sb, "Today Volume (PHP)", Numeric(summary.TodayVolume));
        AppendCsvRow(sb, "Today Transactions", IntText(summary.TodayTransactions));
        AppendCsvRow(sb);

        AppendCsvRow(sb, "ACCOUNTS RECEIVABLE & PRIOR-TERM ARREARS AGING");
        AppendCsvRow(sb, "Student ID", "Student Number", "Student Name", "Program", "Current Term Balance", "Prior Arrears Balance", "Total Balance", "Unpaid Terms", "Standing");
        if (report.ArAgingRows is { Count: > 0 } agingRows)
        {
            foreach (var row in agingRows)
            {
                AppendCsvRow(
                    sb,
                    row.StudentId,
                    row.StudentNumber,
                    row.StudentName,
                    row.Program ?? string.Empty,
                    Numeric(row.CurrentTermBalance),
                    Numeric(row.PriorArrearsBalance),
                    Numeric(row.TotalBalance),
                    IntText(row.UnpaidTermsCount),
                    row.Standing ?? string.Empty);
            }
        }
        AppendCsvRow(sb);

        AppendCsvRow(sb, "COLLECTIONS BY PAYMENT METHOD");
        AppendCsvRow(sb, "Payment Method", "Receipts", "Amount (PHP)", "Share (%)");
        if (report.ByMethod is { Count: > 0 } methods)
        {
            foreach (var m in methods)
            {
                AppendCsvRow(sb, m.DisplayLabel, IntText(m.Count), Numeric(m.Amount), PercentText(m.Percent));
            }
        }
        AppendCsvRow(sb);

        AppendCsvRow(sb, "COLLECTIONS BY CHARGE CATEGORY");
        AppendCsvRow(sb, "Charge Category", "Receipts", "Amount (PHP)", "Share (%)");
        if (report.ByCategory is { Count: > 0 } categories)
        {
            foreach (var c in categories)
            {
                AppendCsvRow(sb, c.Label, IntText(c.Count), Numeric(c.Amount), PercentText(c.Percent));
            }
        }
        AppendCsvRow(sb);

        AppendCsvRow(sb, "CASHIER COLLECTION LEADERBOARD");
        AppendCsvRow(sb, "Cashier", "Receipts", "Collected (PHP)", "Share (%)");
        if (report.ByCashier is { Count: > 0 } cashiers)
        {
            foreach (var c in cashiers)
            {
                AppendCsvRow(sb, c.Name, IntText(c.Count), Numeric(c.Amount), PercentText(c.Percent));
            }
        }

        return EncodeUtf8WithBom(sb.ToString());
    }

    // --- 2. Academic & Registrar Census Pack ---

    public static byte[] RenderAcademicCensusPdf(
        AcademicCensusReportDto report,
        string institutionName,
        string campusName,
        string preparedBy)
    {
        ArgumentNullException.ThrowIfNull(report);

        var schoolTitle = NormalizeOrDefault(institutionName, "KoAkademy Institution");
        var campusLabel = NormalizeOrDefault(campusName, "All Campuses");
        var periodLabel = NormalizeOrDefault(report.PeriodLabel, "Current Academic Term");
        var author = NormalizeOrDefault(preparedBy, "Administrator");
        var generatedDisplay = FormatGeneratedTimestamp(report.GeneratedAt);

        var (doc, section) = CreateDocument(
            schoolTitle,
            "Academic & Registrar Census Pack",
            generatedDisplay);

        AddHeader(
            section,
            schoolTitle,
            "ACADEMIC & REGISTRAR CENSUS PACK",
            "Program enrollment matrix, sex disaggregation, faculty grade compliance, and CHED data quality");

        AddMetadataStrip(
            section,
            "CAMPUS / SCOPE", campusLabel,
            "ACADEMIC TERM", periodLabel,
            "PREPARED BY", $"{author}\n{generatedDisplay}");

        var summary = report.Summary ?? new AcademicCensusSummaryDto();
        AddSectionHeading(
            section,
            "ENROLLMENT & SECTION COMPLIANCE OVERVIEW",
            "Term enrollment headcount, active offerings, grade sheet publication, and CHED quality score");
        AddAcademicSummaryBox(section, summary);

        if (report.ProgramMatrix is { Count: > 0 } matrix)
        {
            AddSectionHeading(
                section,
                "PROGRAM ENROLLMENT MATRIX (BY YEAR LEVEL & SEX)",
                $"{matrix.Count:N0} active degree programs");

            var t = MakeTable(
                section,
                Scale(ContentWidthMm, [18, 56, 13, 13, 13, 13, 16, 16, 24]),
                ["Code", "Program Title", "Yr 1", "Yr 2", "Yr 3", "Yr 4", "Male", "Female", "Total"]);
            for (var col = 2; col <= 8; col++)
            {
                t.Columns[col].Format.Alignment = ParagraphAlignment.Right;
            }

            int sumY1 = 0, sumY2 = 0, sumY3 = 0, sumY4 = 0, sumM = 0, sumF = 0, sumTotal = 0;

            for (var i = 0; i < matrix.Count; i++)
            {
                var p = matrix[i];
                sumY1 += p.Year1;
                sumY2 += p.Year2;
                sumY3 += p.Year3;
                sumY4 += p.Year4;
                sumM += p.Male;
                sumF += p.Female;
                sumTotal += p.Total;

                var r = AddRow(
                    t,
                    SafeText(p.ProgramCode),
                    SafeText(p.ProgramTitle),
                    p.Year1.ToString("N0", CultureInfo.InvariantCulture),
                    p.Year2.ToString("N0", CultureInfo.InvariantCulture),
                    p.Year3.ToString("N0", CultureInfo.InvariantCulture),
                    p.Year4.ToString("N0", CultureInfo.InvariantCulture),
                    p.Male.ToString("N0", CultureInfo.InvariantCulture),
                    p.Female.ToString("N0", CultureInfo.InvariantCulture),
                    p.Total.ToString("N0", CultureInfo.InvariantCulture));
                r.Format.Font.Size = 7.6;
                r.Cells[0].Format.Font.Bold = true;
                r.Cells[8].Format.Font.Bold = true;
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }

            var totalRow = AddRow(
                t,
                "TOTAL",
                $"{matrix.Count:N0} programs",
                sumY1.ToString("N0", CultureInfo.InvariantCulture),
                sumY2.ToString("N0", CultureInfo.InvariantCulture),
                sumY3.ToString("N0", CultureInfo.InvariantCulture),
                sumY4.ToString("N0", CultureInfo.InvariantCulture),
                sumM.ToString("N0", CultureInfo.InvariantCulture),
                sumF.ToString("N0", CultureInfo.InvariantCulture),
                sumTotal.ToString("N0", CultureInfo.InvariantCulture));
            StyleTotalsRow(totalRow, fontSize: 7.7);
        }

        if (report.FacultyLoadRows is { Count: > 0 } facultyRows)
        {
            AddSectionHeading(
                section,
                "FACULTY LOAD & GRADE RELEASE COMPLIANCE",
                $"{facultyRows.Count:N0} instructors tracked across active sections");

            var t = MakeTable(
                section,
                Scale(ContentWidthMm, [52, 44, 20, 22, 20, 24]),
                ["Faculty", "Department", "Classes", "Published", "Pending", "Status"]);
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[4].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[5].Format.Alignment = ParagraphAlignment.Center;

            int totalClasses = 0, totalPublished = 0, totalPending = 0;

            for (var i = 0; i < facultyRows.Count; i++)
            {
                var f = facultyRows[i];
                totalClasses += f.ClassesCount;
                totalPublished += f.PublishedCount;
                totalPending += f.PendingCount;

                var statusLabel = string.IsNullOrWhiteSpace(f.Status) ? "In Progress" : SafeText(f.Status);
                var r = AddRow(
                    t,
                    SafeText(f.FacultyName),
                    SafeText(f.Department ?? "-"),
                    f.ClassesCount.ToString("N0", CultureInfo.InvariantCulture),
                    f.PublishedCount.ToString("N0", CultureInfo.InvariantCulture),
                    f.PendingCount.ToString("N0", CultureInfo.InvariantCulture),
                    statusLabel);
                r.Format.Font.Size = 7.6;
                r.Cells[0].Format.Font.Bold = true;
                r.Cells[5].Format.Font.Bold = true;
                r.Cells[5].Format.Font.Color = FacultyStatusColor(f.Status);
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }

            var totalRow = AddRow(
                t,
                "TOTAL",
                $"{facultyRows.Count:N0} faculty",
                totalClasses.ToString("N0", CultureInfo.InvariantCulture),
                totalPublished.ToString("N0", CultureInfo.InvariantCulture),
                totalPending.ToString("N0", CultureInfo.InvariantCulture),
                totalClasses > 0 ? $"{(double)totalPublished / totalClasses * 100.0:F1}%" : "0.0%");
            StyleTotalsRow(totalRow, fontSize: 7.7);
        }

        if (report.DataQuality is not null)
        {
            AddSectionHeading(
                section,
                "CHED DATA QUALITY & RECORD INTEGRITY",
                "Completeness verification across required student demographic and admission fields");
            AddDataQualityBox(section, report.DataQuality);
        }

        return FinalizePdf(
            doc,
            title: $"Academic & Registrar Census Pack - {schoolTitle}",
            author: author,
            subject: $"Institutional Academic Census ({periodLabel})");
    }

    public static byte[] BuildAcademicCensusCsv(AcademicCensusReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        var summary = report.Summary ?? new AcademicCensusSummaryDto();

        AppendCsvRow(sb, "ACADEMIC & REGISTRAR CENSUS REPORT");
        AppendCsvRow(sb, "Period", report.PeriodLabel ?? "Current Term", "Generated At", report.GeneratedAt ?? string.Empty);
        AppendCsvRow(sb);

        AppendCsvRow(sb, "SUMMARY METRICS");
        AppendCsvRow(sb, "Metric", "Value");
        AppendCsvRow(sb, "Total Enrolled", IntText(summary.TotalEnrolled));
        AppendCsvRow(sb, "Previous Semester Count", IntText(summary.PreviousSemesterCount));
        AppendCsvRow(sb, "Total Programs", IntText(summary.TotalPrograms));
        AppendCsvRow(sb, "Total Classes", IntText(summary.TotalClasses));
        AppendCsvRow(sb, "Published Classes", IntText(summary.PublishedClasses));
        AppendCsvRow(sb, "Unassigned Classes", IntText(summary.UnassignedClasses));
        AppendCsvRow(sb, "Waitlisted Count", IntText(summary.WaitlistedCount));
        AppendCsvRow(sb, "CHED Data Quality Score (%)", PercentText(summary.DataQualityScore));
        AppendCsvRow(sb);

        AppendCsvRow(sb, "PROGRAM ENROLLMENT MATRIX");
        AppendCsvRow(sb, "Program Code", "Program Title", "Year 1", "Year 2", "Year 3", "Year 4", "Male", "Female", "Total");
        if (report.ProgramMatrix is { Count: > 0 } matrix)
        {
            int sumY1 = 0, sumY2 = 0, sumY3 = 0, sumY4 = 0, sumM = 0, sumF = 0, sumT = 0;
            foreach (var p in matrix)
            {
                sumY1 += p.Year1;
                sumY2 += p.Year2;
                sumY3 += p.Year3;
                sumY4 += p.Year4;
                sumM += p.Male;
                sumF += p.Female;
                sumT += p.Total;

                AppendCsvRow(
                    sb,
                    p.ProgramCode,
                    p.ProgramTitle,
                    IntText(p.Year1),
                    IntText(p.Year2),
                    IntText(p.Year3),
                    IntText(p.Year4),
                    IntText(p.Male),
                    IntText(p.Female),
                    IntText(p.Total));
            }

            AppendCsvRow(
                sb,
                "TOTAL",
                $"{matrix.Count} Programs",
                IntText(sumY1),
                IntText(sumY2),
                IntText(sumY3),
                IntText(sumY4),
                IntText(sumM),
                IntText(sumF),
                IntText(sumT));
        }
        AppendCsvRow(sb);

        AppendCsvRow(sb, "FACULTY LOAD & GRADE RELEASE COMPLIANCE");
        AppendCsvRow(sb, "Faculty Name", "Department", "Classes", "Published", "Pending", "Status");
        if (report.FacultyLoadRows is { Count: > 0 } facultyRows)
        {
            foreach (var f in facultyRows)
            {
                AppendCsvRow(
                    sb,
                    f.FacultyName,
                    f.Department ?? string.Empty,
                    IntText(f.ClassesCount),
                    IntText(f.PublishedCount),
                    IntText(f.PendingCount),
                    f.Status ?? string.Empty);
            }
        }

        if (report.DataQuality is not null)
        {
            var dq = report.DataQuality;
            AppendCsvRow(sb);
            AppendCsvRow(sb, "CHED DATA QUALITY AUDIT");
            AppendCsvRow(sb, "Metric", "Count / Score");
            AppendCsvRow(sb, "Total Records Audited", IntText(dq.TotalRecords));
            AppendCsvRow(sb, "Quality Score (%)", PercentText(dq.ScorePercent));
            AppendCsvRow(sb, "Missing Sex / Gender", IntText(dq.MissingSexCount));
            AppendCsvRow(sb, "Unclassified Intake", IntText(dq.UnclassifiedIntakeCount));
            AppendCsvRow(sb, "Pending Admission Documents", IntText(dq.PendingDocumentsCount));
            AppendCsvRow(sb, "Pending Transfer Credentials", IntText(dq.PendingCredentialsCount));
        }

        return EncodeUtf8WithBom(sb.ToString());
    }

    // --- 3. Executive Multi-Campus Consolidated Pack ---

    public static byte[] RenderConsolidatedCampusPdf(
        ConsolidatedReportDto report,
        string institutionName,
        string preparedBy)
    {
        ArgumentNullException.ThrowIfNull(report);

        var schoolTitle = NormalizeOrDefault(institutionName, "KoAkademy University System");
        var periodLabel = NormalizeOrDefault(report.PeriodLabel, FormatConsolidatedPeriod(report));
        var author = NormalizeOrDefault(preparedBy, "Administrator");
        var generatedDisplay = FormatGeneratedTimestamp(report.GeneratedAt);
        var rows = report.Rows ?? [];
        var totals = report.Totals ?? new ConsolidatedTotalsDto(
            Schools: rows.Count,
            Enrollments: rows.Sum(r => r.Enrollments),
            Students: rows.Sum(r => r.Students));
        var totalPrograms = rows.Sum(r => r.Courses);

        var (doc, section) = CreateDocument(
            schoolTitle,
            "Multi-Campus Consolidated Pack",
            generatedDisplay);

        AddHeader(
            section,
            schoolTitle,
            "EXECUTIVE MULTI-CAMPUS CONSOLIDATED PACK",
            "Cross-campus enrollment footprint, active student headcount, and academic program comparison");

        AddMetadataStrip(
            section,
            "INSTITUTIONAL SCOPE", $"{totals.Schools:N0} campus{(totals.Schools == 1 ? string.Empty : "es")} included",
            "ACADEMIC TERM", periodLabel,
            "PREPARED BY", $"{author}\n{generatedDisplay}");

        AddSectionHeading(
            section,
            "CONSOLIDATED INSTITUTIONAL HEADLINE",
            "Aggregated system-wide enrollment and campus footprint");
        AddConsolidatedSummaryBox(section, totals, totalPrograms);

        if (rows.Count > 0)
        {
            AddSectionHeading(
                section,
                "CAMPUS COMPARISON MATRIX",
                "Enrollment share, student directory count, and offered programs by campus");

            var t = MakeTable(
                section,
                Scale(ContentWidthMm, [68, 20, 26, 20, 26, 22]),
                ["Campus", "Code", "Enrollments", "Share", "Students", "Programs"]);
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[4].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[5].Format.Alignment = ParagraphAlignment.Right;

            var totalEnr = Math.Max(0, totals.Enrollments > 0 ? totals.Enrollments : rows.Sum(r => r.Enrollments));

            for (var i = 0; i < rows.Count; i++)
            {
                var c = rows[i];
                var share = totalEnr > 0 ? (double)c.Enrollments / totalEnr * 100.0 : 0.0;
                var r = AddRow(
                    t,
                    SafeText(c.Name),
                    SafeText(c.Code ?? "-"),
                    c.Enrollments.ToString("N0", CultureInfo.InvariantCulture),
                    $"{share:F1}%",
                    c.Students.ToString("N0", CultureInfo.InvariantCulture),
                    c.Courses.ToString("N0", CultureInfo.InvariantCulture));
                r.Cells[0].Format.Font.Bold = true;
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }

            var totalRow = AddRow(
                t,
                "INSTITUTIONAL TOTAL",
                $"{totals.Schools:N0} units",
                totals.Enrollments.ToString("N0", CultureInfo.InvariantCulture),
                totalEnr > 0 ? "100.0%" : "0.0%",
                totals.Students.ToString("N0", CultureInfo.InvariantCulture),
                totalPrograms.ToString("N0", CultureInfo.InvariantCulture));
            StyleTotalsRow(totalRow, fontSize: 8.0);
        }

        if (report.AvailableSchools is { Count: > 0 } available && available.Count > rows.Count)
        {
            var note = section.AddParagraph(
                $"Note: Filtered executive rollup covering {rows.Count:N0} of {available.Count:N0} accessible campuses ("
                + string.Join(", ", rows.Select(r => SafeText(string.IsNullOrWhiteSpace(r.Code) ? r.Name : r.Code)))
                + ").");
            note.Format.Font.Size = 7.4;
            note.Format.Font.Color = Muted;
            note.Format.SpaceBefore = 6;
        }

        return FinalizePdf(
            doc,
            title: $"Multi-Campus Consolidated Pack - {schoolTitle}",
            author: author,
            subject: $"Executive Multi-Campus Rollup ({periodLabel})");
    }

    public static byte[] BuildConsolidatedCsv(ConsolidatedReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var sb = new StringBuilder();
        var rows = report.Rows ?? [];
        var totals = report.Totals ?? new ConsolidatedTotalsDto(
            Schools: rows.Count,
            Enrollments: rows.Sum(r => r.Enrollments),
            Students: rows.Sum(r => r.Students));
        var totalEnr = totals.Enrollments > 0 ? totals.Enrollments : rows.Sum(r => r.Enrollments);
        var totalCourses = rows.Sum(r => r.Courses);

        AppendCsvRow(sb, "EXECUTIVE MULTI-CAMPUS CONSOLIDATED REPORT");
        AppendCsvRow(sb, "Period", report.PeriodLabel ?? FormatConsolidatedPeriod(report), "School Year", report.SchoolYear ?? string.Empty, "Semester", report.Semester?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, "Generated At", report.GeneratedAt ?? string.Empty);
        AppendCsvRow(sb);

        AppendCsvRow(sb, "CAMPUS COMPARISON MATRIX");
        AppendCsvRow(sb, "School ID", "Campus Name", "Code", "Enrollments", "Enrollment Share (%)", "Students", "Programs");
        foreach (var c in rows)
        {
            var share = totalEnr > 0 ? (double)c.Enrollments / totalEnr * 100.0 : 0.0;
            AppendCsvRow(
                sb,
                IntText(c.SchoolId),
                c.Name,
                c.Code ?? string.Empty,
                IntText(c.Enrollments),
                PercentText(share),
                IntText(c.Students),
                IntText(c.Courses));
        }

        AppendCsvRow(
            sb,
            string.Empty,
            "INSTITUTIONAL TOTAL",
            $"{totals.Schools} campuses",
            IntText(totals.Enrollments),
            totalEnr > 0 ? "100.0" : "0.0",
            IntText(totals.Students),
            IntText(totalCourses));

        return EncodeUtf8WithBom(sb.ToString());
    }

    // --- Shared MigraDoc Layout Helpers ---

    private static (Document Doc, Section Section) CreateDocument(
        string schoolTitle,
        string packTitle,
        string generatedDisplay)
    {
        var doc = new Document();
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = "Arial";
        normal.Font.Size = 8.5;
        normal.Font.Color = Color.FromRgb(20, 28, 38);

        var section = doc.AddSection();
        section.PageSetup.PageWidth = Unit.FromMillimeter(210);
        section.PageSetup.PageHeight = Unit.FromMillimeter(297);
        section.PageSetup.LeftMargin = Unit.FromMillimeter(14);
        section.PageSetup.RightMargin = Unit.FromMillimeter(14);
        section.PageSetup.TopMargin = Unit.FromMillimeter(14);
        section.PageSetup.BottomMargin = Unit.FromMillimeter(15);
        section.PageSetup.FooterDistance = Unit.FromMillimeter(7);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Format.Alignment = ParagraphAlignment.Right;
        footer.Format.Font.Size = 7.5;
        footer.Format.Font.Color = Muted;
        footer.AddText($"{schoolTitle}   |   {packTitle}   |   Generated {generatedDisplay}   |   Page ");
        footer.AddPageField();
        footer.AddText(" of ");
        footer.AddNumPagesField();

        return (doc, section);
    }

    private static byte[] FinalizePdf(Document doc, string title, string author, string subject)
    {
        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var pdf = renderer.PdfDocument;
        pdf.Info.Title = title;
        pdf.Info.Author = author;
        pdf.Info.Subject = subject;

        using var ms = new MemoryStream();
        pdf.Save(ms, false);
        return ms.ToArray();
    }

    private static void AddHeader(Section section, string school, string title, string subtitle)
    {
        var header = section.AddTable();
        header.Borders.Bottom.Color = Ink;
        header.Borders.Bottom.Width = 1.25;
        header.BottomPadding = 6;
        header.AddColumn(Unit.FromMillimeter(ContentWidthMm));

        var row = header.AddRow();
        var cell = row.Cells[0];

        var schoolP = cell.AddParagraph(school.ToUpperInvariant());
        schoolP.Format.Font.Size = 8.5;
        schoolP.Format.Font.Bold = true;
        schoolP.Format.Font.Color = Accent;

        var titleP = cell.AddParagraph(title);
        titleP.Format.Font.Size = 14;
        titleP.Format.Font.Bold = true;
        titleP.Format.Font.Color = Ink;
        titleP.Format.SpaceBefore = 1;

        var subP = cell.AddParagraph(SafeText(subtitle));
        subP.Format.Font.Size = 8;
        subP.Format.Font.Color = Muted;
        subP.Format.SpaceBefore = 1;
    }

    private static void AddMetadataStrip(
        Section section,
        string label1, string val1,
        string label2, string val2,
        string label3, string val3)
    {
        var spacer = section.AddParagraph();
        spacer.Format.SpaceBefore = 4;
        spacer.Format.SpaceAfter = 0;

        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.45;
        table.TopPadding = 4;
        table.BottomPadding = 4;
        table.LeftPadding = 5.5;
        table.RightPadding = 5.5;
        table.AddColumn(Unit.FromMillimeter(ContentWidthMm * 0.36));
        table.AddColumn(Unit.FromMillimeter(ContentWidthMm * 0.36));
        table.AddColumn(Unit.FromMillimeter(ContentWidthMm * 0.28));

        var r = table.AddRow();
        r.Shading.Color = SubtleFill;
        AddLabelValue(r.Cells[0], label1, val1);
        AddLabelValue(r.Cells[1], label2, val2);
        AddLabelValue(r.Cells[2], label3, val3, valueSize: 8.2);
    }

    private static void AddFinancialSummaryBox(Section section, FinancialAuditSummaryDto fin)
    {
        var table = CreateSummaryGrid(section, 4);

        var r1 = table.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "COLLECTION RATE", $"{fin.CollectionRate:F1}%", valueColor: fin.CollectionRate >= 75 ? Success : Warning);
        AddLabelValue(r1.Cells[1], "TOTAL COLLECTED", Money(fin.TotalCollected), valueColor: Success);
        AddLabelValue(r1.Cells[2], "CURRENT COLLECTIBLES", Money(fin.CurrentTermCollectibles));
        AddLabelValue(r1.Cells[3], "PRIOR-TERM ARREARS", $"{Money(fin.PriorArrearsTotal)} ({fin.PriorArrearsCount:N0})", valueColor: fin.PriorArrearsTotal > 0 ? Danger : Ink);

        var r2 = table.AddRow();
        AddLabelValue(r2.Cells[0], "TOTAL ASSESSED", Money(fin.TotalAssessed));
        AddLabelValue(r2.Cells[1], "PERIOD VOLUME", $"{Money(fin.PeriodVolume)} ({fin.PeriodTransactions:N0} ORs)");
        AddLabelValue(r2.Cells[2], "TODAY'S COLLECTIONS", $"{Money(fin.TodayVolume)} ({fin.TodayTransactions:N0} ORs)");
        AddLabelValue(r2.Cells[3], "TOTAL RECEIVABLES", Money(fin.CurrentTermCollectibles + fin.PriorArrearsTotal), valueColor: Warning);
    }

    private static void AddAcademicSummaryBox(Section section, AcademicCensusSummaryDto summary)
    {
        var table = CreateSummaryGrid(section, 4);
        var enrolledDelta = summary.PreviousSemesterCount > 0
            ? $" ({(summary.TotalEnrolled >= summary.PreviousSemesterCount ? "+" : string.Empty)}{(summary.TotalEnrolled - summary.PreviousSemesterCount):N0} vs prior)"
            : string.Empty;

        var r1 = table.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "TOTAL ENROLLED", $"{summary.TotalEnrolled:N0}{enrolledDelta}", valueColor: Info);
        AddLabelValue(r1.Cells[1], "DEGREE PROGRAMS", summary.TotalPrograms.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r1.Cells[2], "GRADE PUBLICATION", $"{summary.GradePublicationPercent:F1}% ({summary.PublishedClasses:N0}/{summary.TotalClasses:N0})", valueColor: summary.GradePublicationPercent >= 75 ? Success : Warning);
        AddLabelValue(r1.Cells[3], "CHED DATA QUALITY", $"{summary.DataQualityScore:F1}%", valueColor: summary.DataQualityScore >= 90 ? Success : Warning);

        var r2 = table.AddRow();
        AddLabelValue(r2.Cells[0], "PRIOR SEMESTER", summary.PreviousSemesterCount.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r2.Cells[1], "ACTIVE CLASSES", summary.TotalClasses.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r2.Cells[2], "UNASSIGNED CLASSES", summary.UnassignedClasses.ToString("N0", CultureInfo.InvariantCulture), valueColor: summary.UnassignedClasses > 0 ? Danger : Ink);
        AddLabelValue(r2.Cells[3], "WAITLISTED SEATS", summary.WaitlistedCount.ToString("N0", CultureInfo.InvariantCulture), valueColor: summary.WaitlistedCount > 0 ? Warning : Ink);
    }

    private static void AddConsolidatedSummaryBox(Section section, ConsolidatedTotalsDto totals, int totalPrograms)
    {
        var table = CreateSummaryGrid(section, 4);
        var avgPerCampus = totals.Schools > 0 ? (double)totals.Enrollments / totals.Schools : 0.0;

        var r = table.AddRow();
        r.Shading.Color = SubtleFill;
        AddLabelValue(r.Cells[0], "CAMPUSES INCLUDED", totals.Schools.ToString("N0", CultureInfo.InvariantCulture), valueColor: Accent);
        AddLabelValue(r.Cells[1], "TOTAL ENROLLMENTS", totals.Enrollments.ToString("N0", CultureInfo.InvariantCulture), valueColor: Info);
        AddLabelValue(r.Cells[2], "TOTAL STUDENTS", totals.Students.ToString("N0", CultureInfo.InvariantCulture), valueColor: Success);
        AddLabelValue(r.Cells[3], "PROGRAMS / AVG ENR", $"{totalPrograms:N0} progs | {avgPerCampus:N0}/campus");
    }

    private static void AddDataQualityBox(Section section, DashboardDataQualityDto dq)
    {
        var table = CreateSummaryGrid(section, 3);

        var r1 = table.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "QUALITY HEALTH SCORE", $"{dq.ScorePercent:F1}%", valueColor: dq.ScorePercent >= 90 ? Success : Warning);
        AddLabelValue(r1.Cells[1], "RECORDS AUDITED", dq.TotalRecords.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r1.Cells[2], "PENDING ADMISSION DOCS", dq.PendingDocumentsCount.ToString("N0", CultureInfo.InvariantCulture), valueColor: dq.PendingDocumentsCount > 0 ? Warning : Ink);

        var r2 = table.AddRow();
        AddLabelValue(r2.Cells[0], "PENDING CREDENTIALS", dq.PendingCredentialsCount.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r2.Cells[1], "UNCLASSIFIED INTAKE", dq.UnclassifiedIntakeCount.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r2.Cells[2], "MISSING SEX / GENDER", dq.MissingSexCount.ToString("N0", CultureInfo.InvariantCulture), valueColor: dq.MissingSexCount > 0 ? Danger : Ink);
    }

    private static Table CreateSummaryGrid(Section section, int columns)
    {
        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.45;
        table.TopPadding = 4;
        table.BottomPadding = 4;
        table.LeftPadding = 5.5;
        table.RightPadding = 5.5;

        var colW = ContentWidthMm / columns;
        for (var i = 0; i < columns; i++)
        {
            table.AddColumn(Unit.FromMillimeter(colW));
        }

        return table;
    }

    private static void AddSectionHeading(Section section, string title, string? subtitle)
    {
        var heading = section.AddParagraph(title);
        heading.Format.Font.Size = 8.5;
        heading.Format.Font.Bold = true;
        heading.Format.Font.Color = Ink;
        heading.Format.SpaceBefore = 9;
        heading.Format.SpaceAfter = string.IsNullOrWhiteSpace(subtitle) ? 3 : 1;
        heading.Format.KeepWithNext = true;

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = section.AddParagraph(SafeText(subtitle));
            sub.Format.Font.Size = 7.5;
            sub.Format.Font.Color = Muted;
            sub.Format.SpaceAfter = 3;
            sub.Format.KeepWithNext = true;
        }
    }

    private static void AddLabelValue(
        Cell cell,
        string label,
        string value,
        Color? valueColor = null,
        double valueSize = 9)
    {
        var lp = cell.AddParagraph(label);
        lp.Format.Font.Size = 6.6;
        lp.Format.Font.Bold = true;
        lp.Format.Font.Color = Muted;

        var vp = cell.AddParagraph(string.IsNullOrWhiteSpace(value) ? "-" : SafeText(value));
        vp.Format.Font.Size = valueSize;
        vp.Format.Font.Bold = true;
        vp.Format.Font.Color = valueColor ?? Ink;
        vp.Format.SpaceBefore = 1;
    }

    private static Table MakeTable(Section section, double[] widthsMm, string[] headers)
    {
        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.4;
        table.TopPadding = 3.2;
        table.BottomPadding = 3.2;
        table.LeftPadding = 4.2;
        table.RightPadding = 4.2;

        foreach (var w in widthsMm)
        {
            table.AddColumn(Unit.FromMillimeter(w));
        }

        var headerRow = AddRow(table, headers);
        headerRow.HeadingFormat = true;
        headerRow.Format.Font.Bold = true;
        headerRow.Format.Font.Size = 7.6;
        headerRow.Format.Font.Color = Ink;
        headerRow.Shading.Color = HeaderFill;
        return table;
    }

    private static Row AddRow(Table table, params string[] values)
    {
        var row = table.AddRow();
        row.KeepWith = 0;
        for (var i = 0; i < values.Length && i < table.Columns.Count; i++)
        {
            row.Cells[i].AddParagraph(values[i] ?? string.Empty);
        }
        return row;
    }

    private static void StyleTotalsRow(Row row, double fontSize)
    {
        row.Format.Font.Bold = true;
        row.Format.Font.Size = fontSize;
        row.Format.Font.Color = Ink;
        row.Shading.Color = TotalFill;
    }

    private static double[] Scale(double targetWidth, double[] weights)
    {
        var sum = weights.Sum();
        return sum <= 0
            ? weights.Select(_ => targetWidth / Math.Max(1, weights.Length)).ToArray()
            : weights.Select(w => w * targetWidth / sum).ToArray();
    }

    private static Color StandingColor(string? standing) =>
        (standing ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "delinquent" or "overdue" or "hold" => Danger,
            "prior arrears" or "arrears" => Warning,
            "payment plan" => Info,
            "cleared" or "paid" => Success,
            _ => Ink,
        };

    private static Color FacultyStatusColor(string? status) =>
        (status ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "complete" or "completed" or "published" => Success,
            "in progress" or "in_progress" => Info,
            "pending" => Warning,
            "overdue" or "late" => Danger,
            _ => Muted,
        };

    private static byte[] EncodeUtf8WithBom(string content)
    {
        var preamble = Utf8Bom.GetPreamble();
        var body = Utf8Bom.GetBytes(content);
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    private static void AppendCsvRow(StringBuilder sb, params string?[] cells)
    {
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(ReportingStudioHelper.SanitizeCsvCell(cells[i]));
        }
        sb.Append("\r\n");
    }

    private static string Money(double value) =>
        double.IsFinite(value)
            ? $"PHP {value.ToString("N2", CultureInfo.InvariantCulture)}"
            : "PHP 0.00";

    private static string Numeric(double value) =>
        double.IsFinite(value)
            ? value.ToString("F2", CultureInfo.InvariantCulture)
            : "0.00";

    private static string PercentText(double value) =>
        double.IsFinite(value)
            ? value.ToString("F1", CultureInfo.InvariantCulture)
            : "0.0";

    private static string IntText(int value) =>
        value.ToString(CultureInfo.InvariantCulture);

    private static string NormalizeOrDefault(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : SafeText(value.Trim());

    private static string FormatConsolidatedPeriod(ConsolidatedReportDto report)
    {
        var sy = string.IsNullOrWhiteSpace(report.SchoolYear) ? "Current SY" : $"SY {report.SchoolYear.Trim()}";
        var sem = report.Semester switch
        {
            1 => "1st Semester",
            2 => "2nd Semester",
            3 => "Summer",
            _ => null,
        };
        return sem is null ? sy : $"{sy} | {sem}";
    }

    private static string FormatRangeLabel(string? range) =>
        (range ?? "30d").Trim().ToLowerInvariant() switch
        {
            "today" => "Today",
            "7d" => "Last 7 Days",
            "30d" => "Last 30 Days",
            "90d" => "Last 90 Days",
            "term" => "This Term",
            var other => other.ToUpperInvariant(),
        };

    private static string FormatGeneratedTimestamp(string? isoTimestamp)
    {
        if (!string.IsNullOrWhiteSpace(isoTimestamp)
            && DateTimeOffset.TryParse(isoTimestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto))
        {
            return dto.LocalDateTime.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture);
        }

        return DateTime.Now.ToString("MMM dd, yyyy h:mm tt", CultureInfo.InvariantCulture);
    }

    private static string SafeText(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        return raw
            .Replace("₱", "PHP ", StringComparison.Ordinal)
            .Replace("·", " | ", StringComparison.Ordinal)
            .Replace("—", "-", StringComparison.Ordinal)
            .Replace("–", "-", StringComparison.Ordinal);
    }
}
