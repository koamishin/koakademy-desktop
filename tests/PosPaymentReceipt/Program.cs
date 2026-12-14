using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Finance;
using KoAkademyDesktop.Services.Hardware;

var submitted = Student("72", "0007", "Original Student", 2000);
StudentItemDto? selected = submitted;
var draft = new ReceiptPrintPayload(
    "Example school", "Original campus", "SY 2026–2027 · First Semester", "OR-PREVIEW",
    new DateTimeOffset(2026, 12, 12, 10, 5, 0, TimeSpan.FromHours(8)), "Original cashier",
    submitted.FullName, submitted.StudentId, "Original program", "Cash", "ORIGINAL-REF",
    1000, 1200, null, 1000, "Original remark");
var submission = new PosPaymentReceiptSubmission(submitted.Id, draft, AutoPrint: true, KickDrawer: true);
var waiter = new TaskCompletionSource<RecordedPaymentDto>(TaskCreationOptions.RunContinuationsAsynchronously);
var completed = CompleteAfterResponseAsync();
selected = Student("73", "0008", "Later Selection", 900);
var response = new RecordedPaymentDto("5", "OR-555", "Authoritative Name", "0007", 999.75, "cash", 1000.25);
waiter.SetResult(response);
var (printed, mayUpdate) = await completed;

Check(printed.ReceiptNumber == "OR-555", "server receipt number");
Check(printed.StudentId == "0007" && printed.StudentName == "Authoritative Name", "server student, not the later selection");
Check(printed.AmountPaid == 999.75 && printed.PaymentMethod == "cash" && printed.BalanceAfter == 1000.25, "server amount, method and balance");
Check(printed.CashTendered == 1200 && printed.ChangeDue == 200.25, "change uses submitted tender and recorded amount");
Check(printed.ReferenceNumber == "ORIGINAL-REF" && printed.Remarks == "Original remark", "submitted reference and remarks");
Check(printed.CampusName == "Original campus" && printed.CashierName == "Original cashier" && printed.PaidAt == draft.PaidAt, "submitted campus, cashier and local time");
Check(printed.Program == "Original program", "program stays with the submitted student");
Check(printed.TermLabel == "", "unreported live tuition term is not inferred from workstation");
Check(submission.Complete(response, isDemo: true).TermLabel == draft.TermLabel, "demo retains its simulated term");
Check(!mayUpdate && selected.Balance == 900, "later selection must not receive old transaction balance");
Check(submission.CanUpdateBalance(submitted, response), "same student balance can be refreshed");
Check(!submission.CanUpdateBalance(null, response), "cleared selection cannot be updated");
Check(!submission.CanUpdateBalance(submitted with { Id = "wrong-record" }, response), "same display ID does not override the expected record");
Check(!submission.CanUpdateBalance(submitted with { StudentId = "changed-ID" }, response), "changed public ID requires a fresh lookup");
Check(submission.ShouldKickDrawer(response), "captured cash drawer instruction applies to recorded cash");
var nonCash = response with { PaymentMethod = "GCash" };
Check(submission.Complete(nonCash, isDemo: false) is { CashTendered: null, ChangeDue: null }, "non-cash response clears cash figures");
Check(!submission.ShouldKickDrawer(nonCash), "non-cash response doesn't open cash drawer");
Check(!(submission with { Draft = draft with { PaymentMethod = "GCash" } }).ShouldKickDrawer(response), "cash fallback for non-cash request doesn't open drawer");
Check(!submission.ShouldKickDrawer(response with { StudentId = "0009" }), "mismatched response identity doesn't open cash drawer");
Check(submission.Complete(response with { StudentId = "0009" }, isDemo: false).Program == "", "mismatched response does not inherit submitted student's program");
Check(submission.Complete(response with { Amount = 1201 }, isDemo: false).ChangeDue is null, "no negative change when recorded amount exceeds tender");

// Multi-term & multi-service authoritative line items on receipt completion
var itemizedDraft = draft with
{
    LineItems =
    [
        new ReceiptLineItem("Tuition · SY 2024 - 2025 · 2nd Semester", 2500),
        new ReceiptLineItem("Transcript of Records", 350),
    ],
};
var itemizedSubmission = new PosPaymentReceiptSubmission(submitted.Id, itemizedDraft, AutoPrint: false, KickDrawer: false);
var itemizedResponse = response with
{
    Amount = 2950,
    LineItems =
    [
        new RecordedPaymentLineItemDto("Tuition · SY 2024 - 2025 · 2nd Semester", 2500),
        new RecordedPaymentLineItemDto("Transcript of Records", 350),
        new RecordedPaymentLineItemDto("ID Replacement", 100),
    ],
};
var completedItemized = itemizedSubmission.Complete(itemizedResponse, isDemo: false);
Check(completedItemized.LineItems is { Count: 3 } && completedItemized.LineItems[2].Label == "ID Replacement" && completedItemized.LineItems[2].Amount == 100,
    "server line_items are authoritative on completed receipt");
Check(itemizedSubmission.Complete(response with { StudentId = "0009" }, isDemo: false).LineItems is null,
    "mismatched response does not inherit submitted student's draft line items");

// Dynamic institutional Cashier Desk workflow checks
var defaultNoThermal = CashierWorkflowHelper.ResolveEffectiveSettings(null, null, autoPrintReceiptOnPayment: true, "dccp");
Check(defaultNoThermal.Mode == CashierWorkflowMode.StandardPdf, "institutions without a thermal printer default to Official Receipt (A5 PDF)");
Check(!defaultNoThermal.ShowCashCalculatorOnCash, "Official Receipt (A5 PDF) mode keeps optional change calculator collapsed by default");

var legacyThermal = CashierWorkflowHelper.ResolveEffectiveSettings(null, "EPSON TM-T82", autoPrintReceiptOnPayment: true, "canteen");
Check(legacyThermal.Mode == CashierWorkflowMode.ThermalPos, "workstations with a configured thermal printer preserve Thermal POS mode");
Check(legacyThermal.ShowCashCalculatorOnCash, "Thermal POS mode auto-expands the cash change calculator");

var explicitBooklet = CashierWorkflowHelper.ResolveEffectiveSettings(
    new Dictionary<string, CashierDeskSettings> { ["dccp"] = new() { Mode = CashierWorkflowMode.PaperBooklet, NextPaperOrNumber = "OR-004125" } },
    "EPSON TM-T82",
    autoPrintReceiptOnPayment: true,
    "dccp");
Check(explicitBooklet.Mode == CashierWorkflowMode.PaperBooklet && explicitBooklet.NextPaperOrNumber == "OR-004125", "explicit per-institution mode overrides printer heuristic");

Check(CashierWorkflowHelper.IncrementOrNumber("004125") == "004126", "zero-padded numeric booklet O.R. increments preserving width");
Check(CashierWorkflowHelper.IncrementOrNumber("OR-004125") == "OR-004126", "prefixed booklet O.R. increments preserving prefix and padding");
Check(CashierWorkflowHelper.IncrementOrNumber("AR-2026-0099") == "AR-2026-0100", "carryover rollover increments cleanly");
Check(CashierWorkflowHelper.IncrementOrNumber("MANUAL") == "MANUAL", "non-numeric suffix stays unchanged");

Check(CashierWorkflowHelper.CleanStudentDisplayName("Mondol, Deborah N/A") == "Mondol, Deborah", "removes trailing N/A middle-name artifact");
Check(CashierWorkflowHelper.CleanStudentDisplayName("Juan N/A Dela Cruz") == "Juan Dela Cruz", "removes inline N/A middle-name artifact");
Check(CashierWorkflowHelper.CleanStudentDisplayName("Narne, Russel Jay Mayos") == "Narne, Russel Jay Mayos", "preserves normal names untouched");

Check(CashierWorkflowHelper.ResolveAccountStanding(Student("1", "208539", "Mondol, Deborah", 13450)).Label == "Cleared · Balance Due", "cleared student with balance does not show misleading plain Cleared badge");
Check(CashierWorkflowHelper.ResolveAccountStanding(Student("2", "208540", "Paid Student", 0)).Label == "Fully Paid", "zero-balance assessed student shows Fully Paid");
Check(CashierWorkflowHelper.ResolveAccountStanding(Student("3", "208541", "Hold Student", 5000) with { ActiveHoldsCount = 2 }).Label == "2 Holds", "holds take precedence over balance");

var missingPaperOr = CashierWorkflowHelper.ComposePaymentMetadata(explicitBooklet, "Cash", "", "", "", "fallback");
Check(missingPaperOr.ValidationError is not null, "required Paper O.R. mode blocks blank booklet number");

var bookletWithGcash = CashierWorkflowHelper.ComposePaymentMetadata(explicitBooklet, "GCash", "OR-004125", "GC-992104", "Midterm", "fallback");
Check(bookletWithGcash.ValidationError is null && bookletWithGcash.ReferenceNumber == "OR-004125" && bookletWithGcash.Remarks == "GCash Ref: GC-992104 · Midterm",
    "Paper O.R. booklet mode keeps BIR O.R. as reference and preserves channel trace in remarks");

Console.WriteLine("PASS: 40 Cashier desk & POS receipt checks");

async Task<(ReceiptPrintPayload Printed, bool CanUpdate)> CompleteAfterResponseAsync()
{
    var recorded = await waiter.Task;
    return (submission.Complete(recorded, isDemo: false), submission.CanUpdateBalance(selected, recorded));
}

static StudentItemDto Student(string id, string studentId, string name, double balance) =>
    new(id, studentId, name, "", "", "Year 1", "BSIT", "Information Technology", "Active", 4000, balance, true, 0);

static void Check(bool outcome, string label)
{
    if (!outcome)
    {
        throw new InvalidOperationException(label);
    }
}
