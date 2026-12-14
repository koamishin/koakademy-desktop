using System.Globalization;
using System.Text;
using KoAkademyDesktop.Core.Models;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace KoAkademyDesktop.Services.Documents;

/// <summary>
/// High-speed local PDFsharp-MigraDoc executive briefing generator for the Admin Dashboard.
/// Produces a crisp A4 portrait institutional snapshot across all 7 desks (Executive, Registrar,
/// Accounting, Academic, Student Affairs, HR, IT & System) in &lt;150ms without server round-trips.
/// </summary>
public static class DashboardReportPdf
{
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

    static DashboardReportPdf() => GlobalFontSettings.UseWindowsFontsUnderWindows = true;

    public static byte[] RenderSnapshot(
        DeskPayloadDto desk,
        TransactionAnalyticsDataDto? financeAnalytics,
        string institutionName,
        string campusName,
        string preparedBy)
    {
        ArgumentNullException.ThrowIfNull(desk);
        return BuildPdfBytes(desk, financeAnalytics, institutionName, campusName, preparedBy, logoPath: null, isDemo: false);
    }

    internal static FetchedDocumentResult RenderSnapshotDocument(
        DeskPayloadDto desk,
        TransactionAnalyticsDataDto? financeAnalytics,
        string institutionName,
        string campusName,
        string preparedBy,
        string? logoPath = null,
        bool isDemo = false)
    {
        ArgumentNullException.ThrowIfNull(desk);

        var bytes = BuildPdfBytes(desk, financeAnalytics, institutionName, campusName, preparedBy, logoPath, isDemo);
        var deskSlug = SanitizeToken(string.IsNullOrWhiteSpace(desk.Id) ? "executive" : desk.Id);
        var rangeSlug = SanitizeToken(string.IsNullOrWhiteSpace(desk.Range) ? "30d" : desk.Range);
        var stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var deskTitle = string.IsNullOrWhiteSpace(desk.Title) ? "Executive Desk" : desk.Title.Trim();
        var docNumber = $"SNAP-{deskSlug.ToUpperInvariant()}-{stamp}";

        return new FetchedDocumentResult(
            IsSuccess: true,
            Title: $"{deskTitle} Snapshot",
            FileName: $"KoAkademy_{deskSlug}_Snapshot_{rangeSlug}_{stamp}.pdf",
            ContentType: "application/pdf",
            Bytes: bytes,
            DocumentNumber: docNumber);
    }

    private static byte[] BuildPdfBytes(
        DeskPayloadDto desk,
        TransactionAnalyticsDataDto? financeAnalytics,
        string institutionName,
        string campusName,
        string preparedBy,
        string? logoPath,
        bool isDemo)
    {
        const double contentWidth = 210.0 - 28.0; // A4 portrait (210mm) - 14mm margins each side = 182mm

        var schoolTitle = string.IsNullOrWhiteSpace(institutionName) ? "KoAkademy Institution" : SafeText(institutionName.Trim());
        var campusLabel = string.IsNullOrWhiteSpace(campusName)
            ? SafeText(desk.Scope?.DisplayLabel ?? "All Campuses")
            : SafeText(campusName.Trim());
        var deskTitle = string.IsNullOrWhiteSpace(desk.Title) ? "Executive Desk" : SafeText(desk.Title.Trim());
        var periodLabel = string.IsNullOrWhiteSpace(desk.PeriodLabel) ? "Current Academic Term" : SafeText(desk.PeriodLabel.Trim());
        var rangeLabel = FormatRangeLabel(desk.Range);
        var author = string.IsNullOrWhiteSpace(preparedBy) ? "Administrator" : SafeText(preparedBy.Trim());
        var generatedDisplay = FormatGeneratedTimestamp(desk.GeneratedAt);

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
        footer.AddText($"{schoolTitle}   |   {deskTitle}   |   Generated {generatedDisplay}   |   Page ");
        footer.AddPageField();
        footer.AddText(" of ");
        footer.AddNumPagesField();

        // 1. Institutional Header
        AddHeader(
            section,
            schoolTitle,
            logoPath,
            isDemo ? $"{deskTitle.ToUpperInvariant()} — SNAPSHOT (PREVIEW)" : $"{deskTitle.ToUpperInvariant()} — EXECUTIVE SNAPSHOT",
            string.IsNullOrWhiteSpace(desk.Description)
                ? $"{campusLabel}  |  {periodLabel}  |  Window: {rangeLabel}"
                : SafeText(desk.Description.Trim()),
            contentWidth);

        // 2. Report Metadata Strip
        AddMetadataStrip(section, campusLabel, periodLabel, rangeLabel, author, generatedDisplay, contentWidth);

        // 3. KPI Summary Strip
        if (desk.Kpis is { Count: > 0 })
        {
            AddSectionHeading(section, "KEY PERFORMANCE INDICATORS", null);
            AddKpiSummaryGrid(section, desk.Kpis, contentWidth);
        }

        // 4. Domain Highlight Sections
        if (desk.FinanceSnapshot is not null)
        {
            AddSectionHeading(section, "FINANCIAL STANDING & RECEIVABLES", "Tuition collection efficiency, current receivables, and prior-term arrears");
            AddFinanceSnapshotBox(section, desk.FinanceSnapshot, contentWidth);
        }

        if (financeAnalytics is not null)
        {
            AddTransactionAnalyticsSection(section, financeAnalytics, contentWidth);
        }

        if (desk.DataQuality is not null)
        {
            AddSectionHeading(section, "CHED DATA QUALITY & RECORD INTEGRITY", "Completeness audit across active student records and required credentials");
            AddDataQualityBox(section, desk.DataQuality, contentWidth);
        }

        if (desk.GradeRelease is not null)
        {
            AddSectionHeading(section, "ACADEMIC GRADE RELEASE COMPLIANCE", "Section publication status and seat waitlist telemetry");
            AddGradeReleaseBox(section, desk.GradeRelease, contentWidth);
        }

        if (desk.EcosystemHealth is not null)
        {
            AddSectionHeading(section, "SYSTEM TELEMETRY & ECOSYSTEM HEALTH", "Live presence, background queue status, storage utilization, and observability tools");
            AddEcosystemHealthSection(section, desk.EcosystemHealth, contentWidth);
        }

        if (desk.MultiCampus is { Count: > 1 })
        {
            AddSectionHeading(section, "MULTI-CAMPUS ROLLUP", "Comparative institutional enrollment and program footprint across accessible campuses");
            AddMultiCampusTable(section, desk.MultiCampus, contentWidth);
        }

        if (desk.Demographics is { Count: > 0 } && financeAnalytics is null)
        {
            AddSectionHeading(section, "DISTRIBUTION & SEGMENT MIX", "Proportional share across leading institutional categories");
            AddBreakdownTable(section, desk.Demographics, contentWidth);
        }

        // 5. Actionable Queues
        if (desk.Queues is { Count: > 0 })
        {
            AddSectionHeading(section, "OPERATIONAL ACTION QUEUES", "Active items requiring administrative review or follow-up");
            AddQueuesTable(section, desk.Queues, contentWidth);
        }

        // 6. Trend Summary Table (compact latest/peak/total overview if trends are present)
        if (desk.Trends is { Count: > 0 })
        {
            AddTrendsSummaryTable(section, desk.Trends, contentWidth);
        }

        // 7. Structured Desk Tables
        if (desk.Tables is { Count: > 0 })
        {
            foreach (var tableDto in desk.Tables)
            {
                if (tableDto.Columns is not { Count: > 0 } || tableDto.Rows is not { Count: > 0 })
                {
                    continue;
                }

                AddSectionHeading(
                    section,
                    SafeText(tableDto.Title).ToUpperInvariant(),
                    string.IsNullOrWhiteSpace(tableDto.Description) ? null : SafeText(tableDto.Description));
                AddStructuredTable(section, tableDto, contentWidth);
            }
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        using var pdf = renderer.PdfDocument;
        pdf.Info.Title = $"{deskTitle} — {schoolTitle}";
        pdf.Info.Author = author;
        pdf.Info.Subject = $"Institutional Dashboard Snapshot ({periodLabel}, {rangeLabel})";

        using var ms = new MemoryStream();
        pdf.Save(ms, false);
        return ms.ToArray();
    }

    private static void AddHeader(
        Section section,
        string school,
        string? logoPath,
        string title,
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
            header.AddColumn(Unit.FromMillimeter(15));
            header.AddColumn(Unit.FromMillimeter(contentWidth - 15));
        }
        else
        {
            header.AddColumn(Unit.FromMillimeter(contentWidth));
        }

        var row = header.AddRow();
        var textCell = hasLogo ? row.Cells[1] : row.Cells[0];
        if (hasLogo)
        {
            try
            {
                var img = row.Cells[0].AddImage(logoPath!);
                img.LockAspectRatio = true;
                img.Height = Unit.FromMillimeter(12);
                row.Cells[0].VerticalAlignment = VerticalAlignment.Center;
            }
            catch
            {
                // Non-fatal: continue cleanly without logo if image decode fails
            }
        }

        var schoolP = textCell.AddParagraph(school.ToUpperInvariant());
        schoolP.Format.Font.Size = 8.5;
        schoolP.Format.Font.Bold = true;
        schoolP.Format.Font.Color = Accent;

        var titleP = textCell.AddParagraph(title);
        titleP.Format.Font.Size = 14;
        titleP.Format.Font.Bold = true;
        titleP.Format.Font.Color = Ink;
        titleP.Format.SpaceBefore = 1;

        var subP = textCell.AddParagraph(subtitle);
        subP.Format.Font.Size = 8;
        subP.Format.Font.Color = Muted;
        subP.Format.SpaceBefore = 1;
    }

    private static void AddMetadataStrip(
        Section section,
        string campusLabel,
        string periodLabel,
        string rangeLabel,
        string preparedBy,
        string generatedDisplay,
        double contentWidth)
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
        table.AddColumn(Unit.FromMillimeter(contentWidth * 0.38));
        table.AddColumn(Unit.FromMillimeter(contentWidth * 0.34));
        table.AddColumn(Unit.FromMillimeter(contentWidth * 0.28));

        var r = table.AddRow();
        r.Shading.Color = SubtleFill;
        AddLabelValue(r.Cells[0], "CAMPUS / SCOPE", campusLabel);
        AddLabelValue(r.Cells[1], "ACADEMIC TERM & WINDOW", $"{periodLabel} ({rangeLabel})");
        AddLabelValue(r.Cells[2], "PREPARED BY", $"{preparedBy}\n{generatedDisplay}", valueSize: 8.2);
    }

    private static void AddKpiSummaryGrid(Section section, IReadOnlyList<DashboardKpiDto> kpis, double contentWidth)
    {
        var items = kpis.Take(4).ToList();
        if (items.Count == 0)
        {
            return;
        }

        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.45;
        table.TopPadding = 5;
        table.BottomPadding = 5;
        table.LeftPadding = 5.5;
        table.RightPadding = 5.5;

        var colW = contentWidth / items.Count;
        for (var i = 0; i < items.Count; i++)
        {
            table.AddColumn(Unit.FromMillimeter(colW));
        }

        var row = table.AddRow();
        row.Shading.Color = SubtleFill;

        for (var i = 0; i < items.Count; i++)
        {
            var kpi = items[i];
            var cell = row.Cells[i];

            var labelP = cell.AddParagraph(SafeText(kpi.Label).ToUpperInvariant());
            labelP.Format.Font.Size = 6.8;
            labelP.Format.Font.Bold = true;
            labelP.Format.Font.Color = Muted;

            var valP = cell.AddParagraph(SafeText(kpi.DisplayValue));
            valP.Format.Font.Size = 13.5;
            valP.Format.Font.Bold = true;
            valP.Format.Font.Color = ToneColor(kpi.Tone, defaultInk: true);
            valP.Format.SpaceBefore = 1.5;

            if (kpi.DeltaPercent is double delta)
            {
                var sign = delta > 0 ? "+" : string.Empty;
                var deltaP = cell.AddParagraph($"{sign}{delta.ToString("F1", CultureInfo.InvariantCulture)}% vs prior period");
                deltaP.Format.Font.Size = 7;
                deltaP.Format.Font.Bold = true;
                deltaP.Format.Font.Color = delta >= 0 ? Success : Warning;
                deltaP.Format.SpaceBefore = 0.5;
            }

            if (!string.IsNullOrWhiteSpace(kpi.Description))
            {
                var descP = cell.AddParagraph(SafeText(kpi.Description));
                descP.Format.Font.Size = 7.2;
                descP.Format.Font.Color = Muted;
                descP.Format.SpaceBefore = 1;
            }
        }
    }

    private static void AddFinanceSnapshotBox(Section section, DashboardFinanceSnapshotDto fin, double contentWidth)
    {
        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.45;
        table.TopPadding = 4;
        table.BottomPadding = 4;
        table.LeftPadding = 5.5;
        table.RightPadding = 5.5;

        var colW = contentWidth / 4.0;
        for (var i = 0; i < 4; i++)
        {
            table.AddColumn(Unit.FromMillimeter(colW));
        }

        var r1 = table.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "COLLECTION RATE", $"{fin.CollectionRate.ToString("F1", CultureInfo.InvariantCulture)}%", valueColor: fin.CollectionRate >= 75 ? Success : Warning);
        AddLabelValue(r1.Cells[1], "TOTAL COLLECTED", Money(fin.TotalRevenue));
        AddLabelValue(r1.Cells[2], "CURRENT COLLECTIBLES", Money(fin.TotalCollectibles));
        AddLabelValue(r1.Cells[3], "PRIOR-TERM ARREARS", $"{Money(fin.PriorArrearsTotal)} ({fin.PriorArrearsCount:N0})", valueColor: fin.PriorArrearsTotal > 0 ? Danger : Ink);

        var r2 = table.AddRow();
        AddLabelValue(r2.Cells[0], "TOTAL ASSESSED", Money(fin.TotalAssessed));
        AddLabelValue(r2.Cells[1], "TODAY'S COLLECTIONS", $"{Money(fin.TodayCollection)} ({fin.TodayTransactions:N0} ORs)");
        AddLabelValue(r2.Cells[2], "ACCOUNT STANDING", $"{fin.FullyPaidCount:N0} paid / {fin.OutstandingCount:N0} due");
        AddLabelValue(r2.Cells[3], "PENDING TUITION REQUESTS", fin.PendingTuitionRequestsCount.ToString("N0", CultureInfo.InvariantCulture), valueColor: fin.PendingTuitionRequestsCount > 0 ? Warning : Ink);
    }

    private static void AddTransactionAnalyticsSection(Section section, TransactionAnalyticsDataDto tx, double contentWidth)
    {
        if (tx.Methods is { Count: > 0 })
        {
            AddSectionHeading(section, "REVENUE MIX BY PAYMENT METHOD", $"{tx.TotalCount:N0} posted receipts totaling {Money(tx.TotalVolume)} (avg {Money(tx.AverageTicket)})");
            var t = MakeTable(section, Scale(contentWidth, [82, 26, 46, 28]), ["Payment Method", "Receipts", "Amount", "Share"]);
            t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;

            for (var i = 0; i < tx.Methods.Count; i++)
            {
                var m = tx.Methods[i];
                var r = AddRow(t, SafeText(m.DisplayLabel), m.Count.ToString("N0", CultureInfo.InvariantCulture), Money(m.Amount), $"{m.Percent:F1}%");
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }
        }

        if (tx.Categories is { Count: > 0 })
        {
            AddSectionHeading(section, "REVENUE MIX BY CHARGE CATEGORY", null);
            var t = MakeTable(section, Scale(contentWidth, [82, 26, 46, 28]), ["Category", "Receipts", "Amount", "Share"]);
            t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;

            for (var i = 0; i < tx.Categories.Count; i++)
            {
                var c = tx.Categories[i];
                var r = AddRow(t, SafeText(c.Label), c.Count.ToString("N0", CultureInfo.InvariantCulture), Money(c.Amount), $"{c.Percent:F1}%");
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }
        }

        if (tx.TopCashiers is { Count: > 0 })
        {
            AddSectionHeading(section, "TOP CASHIERS LEADERBOARD", null);
            var t = MakeTable(section, Scale(contentWidth, [82, 26, 46, 28]), ["Cashier", "Receipts", "Collected", "Share"]);
            t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;

            for (var i = 0; i < tx.TopCashiers.Count; i++)
            {
                var c = tx.TopCashiers[i];
                var r = AddRow(t, SafeText(c.Name), c.Count.ToString("N0", CultureInfo.InvariantCulture), Money(c.Amount), $"{c.Percent:F1}%");
                if (i % 2 == 1) r.Shading.Color = ZebraFill;
            }
        }
    }

    private static void AddDataQualityBox(Section section, DashboardDataQualityDto dq, double contentWidth)
    {
        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.45;
        table.TopPadding = 4;
        table.BottomPadding = 4;
        table.LeftPadding = 5.5;
        table.RightPadding = 5.5;

        var colW = contentWidth / 3.0;
        for (var i = 0; i < 3; i++)
        {
            table.AddColumn(Unit.FromMillimeter(colW));
        }

        var r1 = table.AddRow();
        r1.Shading.Color = SubtleFill;
        AddLabelValue(r1.Cells[0], "QUALITY HEALTH SCORE", $"{dq.ScorePercent:F1}%", valueColor: dq.ScorePercent >= 90 ? Success : Warning);
        AddLabelValue(r1.Cells[1], "RECORDS AUDITED", dq.TotalRecords.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r1.Cells[2], "PENDING ADMISSION DOCS", dq.PendingDocumentsCount.ToString("N0", CultureInfo.InvariantCulture), valueColor: dq.PendingDocumentsCount > 0 ? Warning : Ink);

        var r2 = table.AddRow();
        AddLabelValue(r2.Cells[0], "PENDING CREDENTIALS", dq.PendingCredentialsCount.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r2.Cells[1], "UNCLASSIFIED INTAKE", dq.UnclassifiedIntakeCount.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r2.Cells[2], "MISSING SEX / GENDER", dq.MissingSexCount.ToString("N0", CultureInfo.InvariantCulture));
    }

    private static void AddGradeReleaseBox(Section section, DashboardGradeReleaseDto gr, double contentWidth)
    {
        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.45;
        table.TopPadding = 4;
        table.BottomPadding = 4;
        table.LeftPadding = 5.5;
        table.RightPadding = 5.5;

        var colW = contentWidth / 5.0;
        for (var i = 0; i < 5; i++)
        {
            table.AddColumn(Unit.FromMillimeter(colW));
        }

        var r = table.AddRow();
        r.Shading.Color = SubtleFill;
        AddLabelValue(r.Cells[0], "PUBLISHED %", $"{gr.PublishedPercent:F1}%", valueColor: gr.PublishedPercent >= 75 ? Success : Warning);
        AddLabelValue(r.Cells[1], "PUBLISHED", $"{gr.Published:N0} / {gr.TotalClasses:N0}");
        AddLabelValue(r.Cells[2], "IN PROGRESS", gr.InProgress.ToString("N0", CultureInfo.InvariantCulture));
        AddLabelValue(r.Cells[3], "UNSTARTED", gr.Unstarted.ToString("N0", CultureInfo.InvariantCulture), valueColor: gr.Unstarted > 0 ? Danger : Ink);
        AddLabelValue(r.Cells[4], "WAITLISTED SEATS", gr.WaitlistedCount.ToString("N0", CultureInfo.InvariantCulture), valueColor: gr.WaitlistedCount > 0 ? Warning : Ink);
    }

    private static void AddEcosystemHealthSection(Section section, DashboardEcosystemHealthDto health, double contentWidth)
    {
        var table = section.AddTable();
        table.Borders.Color = Rule;
        table.Borders.Width = 0.45;
        table.TopPadding = 4;
        table.BottomPadding = 4;
        table.LeftPadding = 5.5;
        table.RightPadding = 5.5;

        var colW = contentWidth / 4.0;
        for (var i = 0; i < 4; i++)
        {
            table.AddColumn(Unit.FromMillimeter(colW));
        }

        var r = table.AddRow();
        r.Shading.Color = SubtleFill;
        AddLabelValue(r.Cells[0], "ONLINE PRESENCE", $"{health.OnlineTotal:N0} ({health.OnlineStudents}S / {health.OnlineFaculty}F / {health.OnlineAdmins}A)");
        AddLabelValue(r.Cells[1], "QUEUE DIAGNOSTICS", $"{health.PendingJobs:N0} pending / {health.FailedJobs:N0} failed", valueColor: health.FailedJobs > 0 ? Danger : Success);
        AddLabelValue(r.Cells[2], "STORAGE UTILIZATION", $"{health.DiskUsedPercent:F1}%", valueColor: health.DiskUsedPercent >= 85 ? Danger : (health.DiskUsedPercent >= 70 ? Warning : Ink));
        AddLabelValue(r.Cells[3], "SUPPORT & ASSETS", $"{health.OpenTicketsCount:N0} tickets / {health.OverdueBorrowingsCount:N0} overdue");

        if (health.PlatformUsage7d is { Count: > 0 })
        {
            var pt = MakeTable(section, Scale(contentWidth, [98, 42, 42]), ["Client Platform (7d)", "Sessions", "Share"]);
            pt.Columns[1].Format.Alignment = ParagraphAlignment.Right;
            pt.Columns[2].Format.Alignment = ParagraphAlignment.Right;
            for (var i = 0; i < health.PlatformUsage7d.Count; i++)
            {
                var p = health.PlatformUsage7d[i];
                var pr = AddRow(pt, SafeText(p.Platform), p.Count.ToString("N0", CultureInfo.InvariantCulture), $"{p.Percent:F1}%");
                if (i % 2 == 1) pr.Shading.Color = ZebraFill;
            }
        }

        if (health.ObservabilityTools is { Count: > 0 })
        {
            var ot = MakeTable(section, Scale(contentWidth, [74, 34, 34, 40]), ["Observability Tool", "Installed", "Status", "Route"]);
            ot.Columns[1].Format.Alignment = ParagraphAlignment.Center;
            ot.Columns[2].Format.Alignment = ParagraphAlignment.Center;
            for (var i = 0; i < health.ObservabilityTools.Count; i++)
            {
                var tool = health.ObservabilityTools[i];
                var tr = AddRow(
                    ot,
                    SafeText(tool.Label),
                    tool.Installed ? "Yes" : "No",
                    tool.Enabled ? "Active" : "Inactive",
                    SafeText(tool.DashboardUrl ?? "—"));
                if (i % 2 == 1) tr.Shading.Color = ZebraFill;
            }
        }
    }

    private static void AddMultiCampusTable(Section section, IReadOnlyList<DashboardCampusRowDto> campuses, double contentWidth)
    {
        var t = MakeTable(section, Scale(contentWidth, [82, 22, 26, 26, 26]), ["Campus", "Code", "Enrollments", "Students", "Programs"]);
        t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
        t.Columns[3].Format.Alignment = ParagraphAlignment.Right;
        t.Columns[4].Format.Alignment = ParagraphAlignment.Right;

        for (var i = 0; i < campuses.Count; i++)
        {
            var c = campuses[i];
            var r = AddRow(
                t,
                SafeText(c.Name),
                SafeText(c.Code ?? "—"),
                c.Enrollments.ToString("N0", CultureInfo.InvariantCulture),
                c.Students.ToString("N0", CultureInfo.InvariantCulture),
                c.Courses.ToString("N0", CultureInfo.InvariantCulture));
            if (i % 2 == 1) r.Shading.Color = ZebraFill;
        }
    }

    private static void AddBreakdownTable(Section section, IReadOnlyList<DashboardBreakdownItemDto> items, double contentWidth)
    {
        var hasVolume = items.Any(i => i.Volume.HasValue);
        var t = hasVolume
            ? MakeTable(section, Scale(contentWidth, [80, 28, 46, 28]), ["Segment", "Count", "Volume", "Share"])
            : MakeTable(section, Scale(contentWidth, [110, 36, 36]), ["Segment", "Count", "Share"]);

        t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
        t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
        if (hasVolume)
        {
            t.Columns[3].Format.Alignment = ParagraphAlignment.Right;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var r = hasVolume
                ? AddRow(t, SafeText(item.Label), item.Count.ToString("N0", CultureInfo.InvariantCulture), item.Volume.HasValue ? Money(item.Volume.Value) : "—", $"{item.Percent:F1}%")
                : AddRow(t, SafeText(item.Label), item.Count.ToString("N0", CultureInfo.InvariantCulture), $"{item.Percent:F1}%");
            if (i % 2 == 1) r.Shading.Color = ZebraFill;
        }
    }

    private static void AddQueuesTable(Section section, IReadOnlyList<DashboardQueueItemDto> queues, double contentWidth)
    {
        var t = MakeTable(section, Scale(contentWidth, [58, 84, 22, 18]), ["Queue", "Description", "Priority", "Count"]);
        t.Columns[2].Format.Alignment = ParagraphAlignment.Center;
        t.Columns[3].Format.Alignment = ParagraphAlignment.Right;

        for (var i = 0; i < queues.Count; i++)
        {
            var q = queues[i];
            var severityLabel = string.IsNullOrWhiteSpace(q.Severity) ? "Normal" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(q.Severity.Trim().ToLowerInvariant());
            var r = AddRow(
                t,
                SafeText(q.Title),
                SafeText(q.Description ?? "—"),
                SafeText(severityLabel),
                q.Count.ToString("N0", CultureInfo.InvariantCulture));
            r.Cells[0].Format.Font.Bold = true;
            r.Cells[2].Format.Font.Bold = true;
            r.Cells[2].Format.Font.Color = ToneColor(q.Severity, defaultInk: false);
            r.Cells[3].Format.Font.Bold = true;
            if (i % 2 == 1) r.Shading.Color = ZebraFill;
        }
    }

    private static void AddTrendsSummaryTable(Section section, IReadOnlyList<DashboardTrendDto> trends, double contentWidth)
    {
        var populated = trends.Where(t => t.Points is { Count: > 0 }).ToList();
        if (populated.Count == 0)
        {
            return;
        }

        AddSectionHeading(section, "TREND SERIES SUMMARY", "Period trajectory bounds and latest observations");
        var t = MakeTable(section, Scale(contentWidth, [68, 30, 28, 28, 28]), ["Series", "Observations", "Latest", "Peak", "Period Avg"]);
        t.Columns[1].Format.Alignment = ParagraphAlignment.Right;
        t.Columns[2].Format.Alignment = ParagraphAlignment.Right;
        t.Columns[3].Format.Alignment = ParagraphAlignment.Right;
        t.Columns[4].Format.Alignment = ParagraphAlignment.Right;

        for (var i = 0; i < populated.Count; i++)
        {
            var tr = populated[i];
            var pts = tr.Points!;
            var fmt = tr.Format ?? "number";
            var latest = pts[^1].Value;
            var peak = pts.Max(p => p.Value);
            var avg = pts.Average(p => p.Value);

            var r = AddRow(
                t,
                SafeText(tr.Title),
                $"{pts.Count} pts",
                SafeText(DashboardDeskHelper.FormatCompactMetric(latest, fmt, "PHP ")),
                SafeText(DashboardDeskHelper.FormatCompactMetric(peak, fmt, "PHP ")),
                SafeText(DashboardDeskHelper.FormatCompactMetric(avg, fmt, "PHP ")));
            r.Cells[0].Format.Font.Bold = true;
            if (i % 2 == 1) r.Shading.Color = ZebraFill;
        }
    }

    private static void AddStructuredTable(Section section, DashboardTableDto tableDto, double contentWidth)
    {
        var cols = tableDto.Columns!;
        var weights = new double[cols.Count];
        for (var i = 0; i < cols.Count; i++)
        {
            var align = (cols[i].Align ?? "left").Trim().ToLowerInvariant();
            weights[i] = i == 0 ? 2.1 : (align == "right" ? 1.0 : 1.35);
        }

        var t = MakeTable(section, Scale(contentWidth, weights), cols.Select(c => SafeText(c.Label)).ToArray());
        for (var i = 0; i < cols.Count; i++)
        {
            var align = (cols[i].Align ?? "left").Trim().ToLowerInvariant();
            t.Columns[i].Format.Alignment = align switch
            {
                "right" => ParagraphAlignment.Right,
                "center" => ParagraphAlignment.Center,
                _ => ParagraphAlignment.Left,
            };
        }

        var rows = tableDto.Rows!;
        for (var rIdx = 0; rIdx < rows.Count; rIdx++)
        {
            var dict = rows[rIdx];
            var cells = new string[cols.Count];
            for (var cIdx = 0; cIdx < cols.Count; cIdx++)
            {
                var col = cols[cIdx];
                var rawVal = dict.TryGetValue(col.Key, out var v) ? v : string.Empty;
                cells[cIdx] = SafeText(string.IsNullOrWhiteSpace(rawVal) ? "—" : rawVal);
            }

            var row = AddRow(t, cells);
            if (rIdx % 2 == 1) row.Shading.Color = ZebraFill;
        }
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
            var sub = section.AddParagraph(subtitle);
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

        var vp = cell.AddParagraph(string.IsNullOrWhiteSpace(value) ? "—" : SafeText(value));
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
        table.LeftPadding = 4.5;
        table.RightPadding = 4.5;

        foreach (var w in widthsMm)
        {
            table.AddColumn(Unit.FromMillimeter(w));
        }

        var headerRow = AddRow(table, headers);
        headerRow.HeadingFormat = true;
        headerRow.Format.Font.Bold = true;
        headerRow.Format.Font.Size = 7.8;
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

    private static double[] Scale(double targetWidth, double[] weights)
    {
        var sum = weights.Sum();
        return sum <= 0
            ? weights.Select(_ => targetWidth / Math.Max(1, weights.Length)).ToArray()
            : weights.Select(w => w * targetWidth / sum).ToArray();
    }

    private static Color ToneColor(string? tone, bool defaultInk) =>
        (tone ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "success" => Success,
            "warning" => Warning,
            "danger" or "error" => Danger,
            "info" => Info,
            "accent" => defaultInk ? Ink : Accent,
            _ => defaultInk ? Ink : Muted,
        };

    private static string Money(double value) =>
        double.IsFinite(value)
            ? $"PHP {value.ToString("N2", CultureInfo.InvariantCulture)}"
            : "PHP 0.00";

    private static string FormatRangeLabel(string? range) =>
        (range ?? "30d").Trim().ToLowerInvariant() switch
        {
            "today" => "Today",
            "7d" => "Last 7 Days",
            "30d" => "Last 30 Days",
            "90d" => "Last 90 Days",
            "term" => "This Term",
            "12m" => "Last 12 Months",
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

    private static string SanitizeToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "desk";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_')
            {
                sb.Append(c);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "desk";
    }
}
