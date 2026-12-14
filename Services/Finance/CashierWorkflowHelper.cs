using System.Globalization;
using System.Text.RegularExpressions;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Finance;

public sealed record CashierModeDescriptor(
    CashierWorkflowMode Mode,
    string Title,
    string ShortLabel,
    string Description,
    string PrimaryActionLabel,
    string PrimaryActionGlyph,
    string CollectionReportLabel,
    string WorkspaceSubtitle,
    bool UsesThermalHardware);

public sealed record AccountStandingInfo(
    string Label,
    string Tone, // "Success" | "Warning" | "Danger" | "Info" | "Neutral"
    string Tooltip);

public sealed record ComposedPaymentMetadata(
    string? ReferenceNumber,
    string? Remarks,
    string? ValidationError);

/// <summary>
/// Pure institutional cashier workflow rules:
/// adapts Desk mode, O.R. booklet numbering, display names, and financial standing badges
/// to match each institution's real collection process.
/// </summary>
public static partial class CashierWorkflowHelper
{
    public static readonly string[] PaymentMethods =
    [
        "Cash",
        "GCash",
        "Maya",
        "Bank Transfer",
        "Check",
        "Credit Card",
        "Debit Card",
        "Online Payment",
    ];

    public static readonly string[] QuickParticulars =
    [
        "Downpayment",
        "Prelim Payment",
        "Midterm Payment",
        "Finals Payment",
        "Full Tuition",
        "Partial Payment",
    ];

    public static CashierDeskSettings ResolveEffectiveSettings(
        IReadOnlyDictionary<string, CashierDeskSettings>? settingsByScope,
        string? defaultReceiptPrinter,
        bool autoPrintReceiptOnPayment,
        string scope)
    {
        if (settingsByScope is not null
            && settingsByScope.TryGetValue(scope, out var saved)
            && saved is not null)
        {
            return saved;
        }

        // Preserve thermal counter ergonomics automatically only if a workstation
        // already configured a real ESC/POS thermal receipt printer.
        if (!string.IsNullOrWhiteSpace(defaultReceiptPrinter))
        {
            return new CashierDeskSettings
            {
                Mode = CashierWorkflowMode.ThermalPos,
                OpenReceiptAfterPost = autoPrintReceiptOnPayment,
                ShowCashCalculatorOnCash = true,
            };
        }

        return new CashierDeskSettings
        {
            Mode = CashierWorkflowMode.StandardPdf,
            OpenReceiptAfterPost = true,
            ShowCashCalculatorOnCash = false,
        };
    }

    public static CashierModeDescriptor Describe(
        CashierWorkflowMode mode,
        bool hasDocumentPrinter = false,
        bool silentPrintDocuments = false) =>
        mode switch
        {
            CashierWorkflowMode.StandardPdf => new(
                Mode: mode,
                Title: "Official Receipt (A5 PDF)",
                ShortLabel: "Bursar · A5 PDF",
                Description: "Generates crisp A5 half-sheet Official Receipt PDFs for preview, archiving, or standard laser/inkjet office printers.",
                PrimaryActionLabel: hasDocumentPrinter && silentPrintDocuments
                    ? "Record & Print Official Receipt  (F9)"
                    : "Record Payment & Open Receipt  (F9)",
                PrimaryActionGlyph: hasDocumentPrinter && silentPrintDocuments ? "\uE749" : "\uE8A5",
                CollectionReportLabel: "Collection Summary",
                WorkspaceSubtitle: "Institutional collection desk, tuition requests, and payments ledger",
                UsesThermalHardware: false),

            CashierWorkflowMode.PaperBooklet => new(
                Mode: mode,
                Title: "Pre-Printed O.R. Booklet",
                ShortLabel: "O.R. Booklet",
                Description: "For bursar desks issuing manual pre-numbered BIR Official Receipt or Acknowledgement Receipt booklets.",
                PrimaryActionLabel: "Record Payment with O.R.  (F9)",
                PrimaryActionGlyph: "\uE73E",
                CollectionReportLabel: "Collection Summary",
                WorkspaceSubtitle: "Pre-printed O.R. booklet desk, tuition requests, and payments ledger",
                UsesThermalHardware: false),

            CashierWorkflowMode.Paperless => new(
                Mode: mode,
                Title: "Digital / Paperless",
                ShortLabel: "Paperless",
                Description: "Posts payments directly as digital records with no automatic printer prompts; PDF copies stay available on demand.",
                PrimaryActionLabel: "Record Digital Payment  (F9)",
                PrimaryActionGlyph: "\uE73E",
                CollectionReportLabel: "Collection Summary",
                WorkspaceSubtitle: "Digital collection desk, tuition requests, and payments ledger",
                UsesThermalHardware: false),

            CashierWorkflowMode.ThermalPos => new(
                Mode: mode,
                Title: "Thermal Counter (POS)",
                ShortLabel: "Thermal POS",
                Description: "Opt-in high-volume counter mode with 80mm/58mm ESC/POS thermal slips, cash drawer kick, and Shift X-Reading.",
                PrimaryActionLabel: "Post Payment & Print Thermal OR  (F9)",
                PrimaryActionGlyph: "\uE749",
                CollectionReportLabel: "Shift X-Reading",
                WorkspaceSubtitle: "Thermal counter terminal, tuition requests, and payments ledger",
                UsesThermalHardware: true),

            _ => Describe(CashierWorkflowMode.StandardPdf, hasDocumentPrinter, silentPrintDocuments),
        };

    public static string IncrementOrNumber(string? current)
    {
        if (string.IsNullOrWhiteSpace(current))
        {
            return string.Empty;
        }

        var trimmed = current.Trim();
        var match = TrailingDigitsRegex().Match(trimmed);
        if (!match.Success)
        {
            return trimmed;
        }

        var digits = match.Value;
        if (!long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numeric) || numeric < 0)
        {
            return trimmed;
        }

        var nextNumber = numeric + 1;
        var formatted = nextNumber.ToString(CultureInfo.InvariantCulture).PadLeft(digits.Length, '0');
        return string.Concat(trimmed.AsSpan(0, match.Index), formatted);
    }

    public static string CleanStudentDisplayName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return "Student";
        }

        var tokens = fullName
            .Trim()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token =>
            {
                var stripped = token.Trim('.', ',', '-', '(', ')');
                return !stripped.Equals("N/A", StringComparison.OrdinalIgnoreCase)
                    && !stripped.Equals("NA", StringComparison.OrdinalIgnoreCase)
                    && !stripped.Equals("NONE", StringComparison.OrdinalIgnoreCase)
                    && stripped.Length > 0;
            })
            .ToArray();

        if (tokens.Length == 0)
        {
            return fullName.Trim();
        }

        return string.Join(" ", tokens).TrimEnd(',', ' ');
    }

    public static AccountStandingInfo ResolveAccountStanding(StudentItemDto student)
    {
        if (student.ActiveHoldsCount > 0)
        {
            var suffix = student.ActiveHoldsCount == 1 ? string.Empty : "s";
            return new(
                $"{student.ActiveHoldsCount} Hold{suffix}",
                "Danger",
                "Student currently has active office hold(s) on record.");
        }

        if (student.OverallTuition <= 0 && student.Balance <= 0)
        {
            return new(
                "No Assessment",
                "Neutral",
                "No active tuition assessment is recorded for this term.");
        }

        if (student.Balance <= 0)
        {
            return new(
                "Fully Paid",
                "Success",
                "Assessed tuition for the current term is fully paid.");
        }

        if (student.IsCleared)
        {
            return new(
                "Cleared · Balance Due",
                "Info",
                "Student is academically cleared, with remaining tuition balance due.");
        }

        return new(
            "Balance Due",
            "Warning",
            "Student has an outstanding tuition balance for this term.");
    }

    public static ComposedPaymentMetadata ComposePaymentMetadata(
        CashierDeskSettings settings,
        string paymentMethod,
        string? paperOrNumber,
        string? channelReference,
        string? remarks,
        string fallbackRemarks)
    {
        var cleanPaperOr = string.IsNullOrWhiteSpace(paperOrNumber) ? null : paperOrNumber.Trim();
        var cleanChannelRef = string.IsNullOrWhiteSpace(channelReference) ? null : channelReference.Trim();
        var cleanRemarks = string.IsNullOrWhiteSpace(remarks) ? null : remarks.Trim();
        var isCash = string.Equals(paymentMethod, "Cash", StringComparison.OrdinalIgnoreCase);

        if (settings.Mode == CashierWorkflowMode.PaperBooklet)
        {
            if (settings.RequirePaperOrNumber && cleanPaperOr is null)
            {
                return new(null, cleanRemarks, "Enter the pre-printed Paper O.R. / A.R. number before recording this payment.");
            }

            string? finalRemarks = cleanRemarks;
            if (!isCash && cleanChannelRef is not null)
            {
                var channelNote = $"{paymentMethod} Ref: {cleanChannelRef}";
                finalRemarks = finalRemarks is null
                    ? channelNote
                    : finalRemarks.Contains(cleanChannelRef, StringComparison.OrdinalIgnoreCase)
                        ? finalRemarks
                        : $"{channelNote} · {finalRemarks}";
            }

            return new(
                ReferenceNumber: cleanPaperOr ?? cleanChannelRef,
                Remarks: finalRemarks ?? fallbackRemarks,
                ValidationError: null);
        }

        return new(
            ReferenceNumber: cleanChannelRef,
            Remarks: cleanRemarks ?? fallbackRemarks,
            ValidationError: null);
    }

    [GeneratedRegex(@"\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingDigitsRegex();
}
