using System.Diagnostics;
using System.Text;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Academics;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Finance;

var passed = 0;

void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new Exception($"ASSERTION FAILED: {message}");
    }
}

void RunTest(string name, Action test)
{
    var sw = Stopwatch.StartNew();
    test();
    sw.Stop();
    passed++;
    Console.WriteLine($"  [PASS] {name} ({sw.ElapsedMilliseconds} ms)");
}

static EnrollmentDetailDto BuildSampleEnrollment() => new(
    Id: "42",
    StudentRecordId: "101",
    StudentName: "Dela Cruz, Juan Miguel",
    StudentId: "2026-0042",
    Email: "juan.delacruz@koakademy.test",
    Phone: "09171234567",
    Program: "BSCS",
    ProgramTitle: "Bachelor of Science in Computer Science",
    CourseId: "3",
    SchoolYear: "2026-2027",
    Semester: 1,
    YearLevel: 3,
    Status: "Enrolled",
    TerminalOutcome: "active",
    IsCancelled: false,
    IsTrashed: false,
    IsCompleted: true,
    StageIndex: 4,
    StageTotal: 4,
    NextStageStatus: "Enrolled",
    NextStageLabel: "Completed",
    PipelineSteps: null,
    OverallTuition: 24500.00,
    TotalPaid: 12000.00,
    Balance: 12500.00,
    Downpayment: 5000.00,
    Discount: 1500.00,
    Remarks: "Regular 3rd Year load",
    CreatedAt: "2026-08-12",
    Subjects: new List<EnrollmentSubjectItemDto>
    {
        new("1", "10", "501", "CS301", "Data Structures & Algorithms", 3, "BSCS-3A", "Prof. Reyes", true, "Mon/Wed 09:00-10:30 · Room 204", HasGrades: true, GradeSummary: "1.25 (96.5)"),
        new("2", "11", "502", "CS302", "Operating Systems", 3, "BSCS-3A", "Prof. Santos", true, "Tue/Thu 13:00-14:30 · Lab 3", HasGrades: true, GradeSummary: "1.75 (89.0)"),
        new("3", "12", "503", "GE108", "Ethics in Computing", 3, "BSCS-3A", "Prof. Lim", true, "Fri 08:00-11:00 · Room 101", HasGrades: false, GradeSummary: null),
    },
    ActiveHolds: null,
    AdditionalFees: new List<EnrollmentAdditionalFeeDto>
    {
        new("1", "Computer Laboratory Fee", 2500.00, false, ""),
        new("2", "Student Publication Fee", 250.00, false, ""),
    },
    Transactions: new List<EnrollmentTransactionDto>
    {
        new("901", "OR-2026-00901", "GCash", "Downpayment & Midterm Tuition", "verified", 12000.00, "Aug 12, 2026 09:42 AM"),
    },
    Installments: new List<EnrollmentInstallmentDto>
    {
        new("Downpayment", 1, 30, 7350.00),
        new("Prelim", 2, 25, 6125.00),
        new("Midterm", 3, 25, 6125.00),
        new("Finals", 4, 20, 4900.00),
    },
    TotalLectures: 14000.00,
    TotalLaboratory: 4500.00,
    TotalModularFee: 0.00,
    TotalTuition: 18500.00,
    MiscellaneousFee: 4750.00,
    AdditionalFeesTotal: 2750.00,
    DiscountName: "Dean's Lister 10%",
    DiscountAmount: 1500.00);

void AssertValidPdf(FetchedDocumentResult doc, string expectedFileFragment)
{
    Assert(doc.IsSuccess, $"Expected IsSuccess=true for {doc.Title}");
    Assert(doc.ContentType == "application/pdf", $"Expected application/pdf, got {doc.ContentType}");
    Assert(doc.FileName.Contains(expectedFileFragment, StringComparison.OrdinalIgnoreCase), $"FileName '{doc.FileName}' missing '{expectedFileFragment}'");
    Assert(doc.Bytes is { Length: > 1500 }, $"Expected PDF bytes > 1500, got {doc.Bytes?.Length ?? 0}");
    var header = Encoding.ASCII.GetString(doc.Bytes!, 0, 5);
    Assert(header == "%PDF-", $"Expected %PDF- header, got '{header}'");
}

Console.WriteLine("Running Phase 3 Native Tools Tests...");

RunTest("EnrollmentCounterPdf renders COR locally in <500ms", () =>
{
    var detail = BuildSampleEnrollment();
    // Warm up MigraDoc fonts once
    var warm = EnrollmentCounterPdf.RenderCor(detail, "KoAkademy Main Campus", null);
    AssertValidPdf(warm, "COR_2026-0042");
    Assert(warm.DocumentNumber == "COR-42", $"Unexpected COR doc number: {warm.DocumentNumber}");

    var sw = Stopwatch.StartNew();
    var doc = EnrollmentCounterPdf.RenderCor(detail, "KoAkademy Main Campus", null, showSignatures: true, demo: false);
    sw.Stop();
    AssertValidPdf(doc, "COR_2026-0042");
    Assert(sw.ElapsedMilliseconds < 500, $"Expected fast local COR render (<500ms), took {sw.ElapsedMilliseconds}ms");
});

RunTest("EnrollmentCounterPdf renders Registration Form with fees and installments", () =>
{
    var detail = BuildSampleEnrollment();
    var doc = EnrollmentCounterPdf.RenderRegistrationForm(detail, "KoAkademy Main Campus", null);
    AssertValidPdf(doc, "RegistrationForm_2026-0042");
    Assert(doc.DocumentNumber == "REG-42", $"Unexpected RegForm doc number: {doc.DocumentNumber}");
});

RunTest("EnrollmentCounterPdf renders Grade Report with mixed graded and in-progress subjects", () =>
{
    var detail = BuildSampleEnrollment();
    var doc = EnrollmentCounterPdf.RenderGradeReport(detail, "KoAkademy Main Campus", null);
    AssertValidPdf(doc, "GradeReport_2026-0042");
    Assert(doc.DocumentNumber == "GR-42", $"Unexpected GradeReport doc number: {doc.DocumentNumber}");
});

RunTest("EnrollmentCounterPdf renders A5 Official Receipt for transaction", () =>
{
    var detail = BuildSampleEnrollment();
    var tx = detail.Transactions![0];
    var doc = EnrollmentCounterPdf.RenderOfficialReceipt(detail, tx, "KoAkademy Main Campus", null, showSignatures: true, demo: false);
    AssertValidPdf(doc, "receipt-OR-2026-00901");
    Assert(doc.DocumentNumber == "OR-2026-00901", $"Unexpected OR doc number: {doc.DocumentNumber}");
});

RunTest("EnrollmentCounterPdf rejects summary-only enrollment records", () =>
{
    var stub = BuildSampleEnrollment() with { IsSummaryOnly = true };
    var threw = false;
    try
    {
        EnrollmentCounterPdf.RenderCor(stub, "KoAkademy", null);
    }
    catch (InvalidOperationException)
    {
        threw = true;
    }
    Assert(threw, "Expected InvalidOperationException for IsSummaryOnly detail");
});

RunTest("GradePasteParser parses keyed Excel TSV with header, locked skip, blank preservation, and errors", () =>
{
    var roster = new List<GradePasteRosterEntry>
    {
        new(101, "2026-0001", "Dela Cruz, Juan", true, 80.0, 82.0, null),
        new(102, "2026-0002", "Santos, Maria", false, 90.0, 91.0, 92.0), // locked (verified)
        new(103, "2026-0003", "Reyes, Pedro", true, 75.0, null, null),
    };

    var excelPaste =
        "Student ID\tStudent Name\tPrelim\tMidterm\tFinals\r\n" +
        "2026-0001\tDela Cruz, Juan\t88.5\t\t94\r\n" +
        "2026-0002\tSantos, Maria\t95\t95\t95\r\n" +
        "2026-0003\tReyes, Pedro\t105\t80\t85\r\n" +
        "2026-0001\tDela Cruz, Juan\t70\t70\t70\r\n" +
        "2026-9999\tUnknown Student\t85\t85\t85\r\n";

    var result = GradePasteParser.Parse(excelPaste, roster);

    Assert(result.DetectedMode == "keyed", $"Expected keyed mode, got {result.DetectedMode}");
    Assert(result.SkippedHeaderRow, "Expected SkippedHeaderRow=true");
    Assert(result.MatchedCount == 1, $"Expected 1 matched editable student, got {result.MatchedCount}");
    Assert(result.LockedSkipCount == 1, $"Expected 1 locked skip, got {result.LockedSkipCount}");
    Assert(result.ErrorCount == 3, $"Expected 3 errors (out-of-range, duplicate, unknown), got {result.ErrorCount}");

    var m = result.Matches[0];
    Assert(m.EnrollmentId == 101, "Expected enrollment 101");
    Assert(m.Prelim == 88.5 && m.HasPrelimUpdate, "Expected Prelim=88.5 updated");
    Assert(m.Midterm == 82.0 && !m.HasMidtermUpdate, "Expected blank Midterm to preserve 82.0");
    Assert(m.Finals == 94.0 && m.HasFinalsUpdate, "Expected Finals=94 updated");
});

RunTest("GradePasteParser positional paste preserves row alignment across locked rows", () =>
{
    var roster = new List<GradePasteRosterEntry>
    {
        new(201, "2026-0010", "Alpha One", true, null, null, null),
        new(202, "2026-0011", "Beta Locked", false, 90, 90, 90),
        new(203, "2026-0012", "Gamma Three", true, null, null, null),
    };

    var positionalPaste =
        "85\t86\t87\n" +
        "91\t92\t93\n" +
        "78\t79\t80\n";

    var result = GradePasteParser.Parse(positionalPaste, roster);

    Assert(result.DetectedMode == "positional", $"Expected positional mode, got {result.DetectedMode}");
    Assert(result.MatchedCount == 2, $"Expected 2 editable matches, got {result.MatchedCount}");
    Assert(result.LockedSkipCount == 1, $"Expected 1 locked skip, got {result.LockedSkipCount}");
    Assert(result.Matches[0].EnrollmentId == 201 && result.Matches[0].Prelim == 85, "Row 1 should map to Alpha One");
    Assert(result.Matches[1].EnrollmentId == 203 && result.Matches[1].Prelim == 78, "Row 3 must map to Gamma Three without shifting");
});

RunTest("GradePasteParser supports quoted CSV student names", () =>
{
    var roster = new List<GradePasteRosterEntry>
    {
        new(301, "2026-0100", "Dela Cruz, Juan", true, null, null, null),
    };

    var csv = "\"Dela Cruz, Juan\",88.25,90.5,91.75";
    var result = GradePasteParser.Parse(csv, roster);

    Assert(result.DetectedMode == "keyed", "Expected keyed mode for CSV name");
    Assert(result.MatchedCount == 1, $"Expected 1 match, got {result.MatchedCount}");
    Assert(result.Matches[0].Prelim == 88.25 && result.Matches[0].Midterm == 90.5 && result.Matches[0].Finals == 91.75, "CSV grades mismatch");
});

RunTest("PosBatchPaymentParser parses currency formats, aliases, defaults, and invalid rows", () =>
{
    var tsv =
        "Student ID\tAmount\tMethod\tReference\tRemarks\r\n" +
        "2026-0001\t₱12,500.50\tg-cash\tGC-901234\tMidterm installment\r\n" +
        "2026-0002\tPHP 8,000\tBDO\tBDO-5510\tBank deposit\r\n" +
        "2026-0003\tP3,500.00\t\t\tCounter drop\r\n" +
        "2026-0004\t0\tCash\t\tZero should fail\r\n" +
        "\t5000\tCash\t\tMissing ID\r\n" +
        "2026-0005\tabc\tMaya\t\tBad amount\r\n";

    var parsed = PosBatchPaymentParser.Parse(tsv, defaultPaymentMethod: "Bank Transfer");

    Assert(parsed.SkippedHeaderRow, "Expected header skipped");
    Assert(parsed.ValidRows.Count == 3, $"Expected 3 valid rows, got {parsed.ValidRows.Count}");
    Assert(parsed.Issues.Count == 3, $"Expected 3 invalid rows, got {parsed.Issues.Count}");
    Assert(parsed.TotalAmount == 24000.50, $"Expected TotalAmount=24000.50, got {parsed.TotalAmount}");

    Assert(parsed.ValidRows[0].PaymentMethod == "GCash", $"Expected GCash, got {parsed.ValidRows[0].PaymentMethod}");
    Assert(parsed.ValidRows[1].PaymentMethod == "Bank Transfer", $"Expected Bank Transfer for BDO alias, got {parsed.ValidRows[1].PaymentMethod}");
    Assert(parsed.ValidRows[2].PaymentMethod == "Bank Transfer", $"Expected fallback Bank Transfer, got {parsed.ValidRows[2].PaymentMethod}");
    Assert(parsed.Issues[0].LineNumber == 5, $"Expected line 5 for zero amount, got {parsed.Issues[0].LineNumber}");
});

RunTest("PosBatchPaymentParser remaps reordered CSV header columns with quoted thousands", () =>
{
    var csv =
        "Reference,Student ID,Amount Paid,Channel,Notes\n" +
        "REF-1001,2026-0011,\"12,500.00\",PayMaya,\"Midterm, Sem 1\"\n";

    var parsed = PosBatchPaymentParser.Parse(csv);

    Assert(parsed.SkippedHeaderRow, "Expected header skipped");
    Assert(parsed.ValidRows.Count == 1, $"Expected 1 valid row, got {parsed.ValidRows.Count}");
    var r = parsed.ValidRows[0];
    Assert(r.StudentQuery == "2026-0011", $"Unexpected student: {r.StudentQuery}");
    Assert(r.Amount == 12500.00, $"Unexpected amount: {r.Amount}");
    Assert(r.PaymentMethod == "Maya", $"Unexpected method: {r.PaymentMethod}");
    Assert(r.ReferenceNumber == "REF-1001", $"Unexpected ref: {r.ReferenceNumber}");
    Assert(r.Remarks == "Midterm, Sem 1", $"Unexpected remarks: {r.Remarks}");
});

Console.WriteLine($"All {passed} Phase 3 native tools tests passed.");
