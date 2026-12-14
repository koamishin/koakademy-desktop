using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter<CashierWorkflowMode>))]
public enum CashierWorkflowMode
{
    /// <summary>
    /// Standard institutional bursar desk: generates crisp A5 Official Receipt PDFs
    /// for preview, archiving, or standard laser/inkjet office printers.
    /// </summary>
    StandardPdf = 0,

    /// <summary>
    /// Traditional school bursar using pre-printed BIR Official Receipt / Acknowledgement Receipt booklets.
    /// Highlights manual or auto-incrementing paper O.R. numbers without thermal POS prompts.
    /// </summary>
    PaperBooklet = 1,

    /// <summary>
    /// Paperless digital collection desk: posts immediately and issues digital receipt records
    /// with on-demand PDF copies.
    /// </summary>
    Paperless = 2,

    /// <summary>
    /// Opt-in counter terminal for institutions equipped with 80mm/58mm ESC/POS thermal printers
    /// and RJ11 cash drawers.
    /// </summary>
    ThermalPos = 3,
}

public sealed record CashierDeskSettings
{
    public CashierWorkflowMode Mode { get; init; } = CashierWorkflowMode.StandardPdf;
    public bool OpenReceiptAfterPost { get; init; } = true;
    public bool RequirePaperOrNumber { get; init; } = true;
    public bool AutoIncrementPaperOr { get; init; } = true;
    public string? NextPaperOrNumber { get; init; }
    public string DefaultPaymentMethod { get; init; } = "Cash";
    public bool ShowCashCalculatorOnCash { get; init; }
}
