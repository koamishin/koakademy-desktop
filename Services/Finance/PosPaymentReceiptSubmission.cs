using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Hardware;

namespace KoAkademyDesktop.Services.Finance;

internal sealed record PosPaymentReceiptSubmission(
    string StudentRecordId,
    ReceiptPrintPayload Draft,
    bool AutoPrint,
    bool KickDrawer)
{
    private static bool IsCash(string method) => string.Equals(method, "Cash", StringComparison.OrdinalIgnoreCase);

    public bool MatchesStudent(RecordedPaymentDto recorded) =>
        string.Equals(Draft.StudentId, recorded.StudentId, StringComparison.OrdinalIgnoreCase);

    public bool CanUpdateBalance(StudentItemDto? current, RecordedPaymentDto recorded) =>
        current is not null
        && string.Equals(current.Id, StudentRecordId, StringComparison.Ordinal)
        && string.Equals(current.StudentId, Draft.StudentId, StringComparison.OrdinalIgnoreCase)
        && MatchesStudent(recorded);

    public bool ShouldKickDrawer(RecordedPaymentDto recorded) =>
        KickDrawer && MatchesStudent(recorded) && IsCash(Draft.PaymentMethod) && IsCash(recorded.PaymentMethod);

    public ReceiptPrintPayload Complete(RecordedPaymentDto recorded, bool isDemo)
    {
        var tendered = IsCash(Draft.PaymentMethod) && IsCash(recorded.PaymentMethod) && Draft.CashTendered > 0
            ? Draft.CashTendered
            : null;

        var lineItems = recorded.LineItems is { Count: > 0 }
            ? recorded.LineItems.Select(item => new ReceiptLineItem(item.Label, item.Amount)).ToList()
            : MatchesStudent(recorded)
                ? Draft.LineItems
                : null;

        return Draft with
        {
            ReceiptNumber = recorded.ReceiptNumber,
            StudentName = recorded.StudentName,
            StudentId = recorded.StudentId,
            Program = MatchesStudent(recorded) ? Draft.Program : string.Empty,
            // The live endpoint doesn't identify the tuition term; the workstation selector isn't authoritative.
            TermLabel = isDemo ? Draft.TermLabel : string.Empty,
            AmountPaid = recorded.Amount,
            PaymentMethod = recorded.PaymentMethod,
            BalanceAfter = recorded.BalanceAfter,
            CashTendered = tendered,
            ChangeDue = tendered is double cash && cash >= recorded.Amount ? Math.Round(cash - recorded.Amount, 2) : null,
            LineItems = lineItems,
        };
    }
}
