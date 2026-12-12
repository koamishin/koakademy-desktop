namespace KoAkademyDesktop.Services.Hardware;

public sealed record ReceiptLineItem(string Label, double Amount);

public sealed record ReceiptPrintPayload(
    string InstitutionName,
    string CampusName,
    string TermLabel,
    string ReceiptNumber,
    DateTimeOffset PaidAt,
    string CashierName,
    string StudentName,
    string StudentId,
    string Program,
    string PaymentMethod,
    string? ReferenceNumber,
    double AmountPaid,
    double? CashTendered,
    double? ChangeDue,
    double? BalanceAfter,
    string? Remarks,
    List<ReceiptLineItem>? LineItems = null);
