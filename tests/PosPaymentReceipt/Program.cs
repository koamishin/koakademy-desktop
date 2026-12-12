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
Console.WriteLine("PASS: 21 POS receipt context checks");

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
