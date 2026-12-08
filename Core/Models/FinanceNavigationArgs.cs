namespace KoAkademyDesktop.Core.Models;

public sealed record CashierPosNavArgs(
    string? StudentQuery = null,
    bool OpenPosTab = true,
    double? PrefillAmount = null,
    string? PrefillReference = null,
    string? PrefillPaymentMethod = null);
