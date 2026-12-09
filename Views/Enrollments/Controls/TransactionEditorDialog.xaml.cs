using KoAkademyDesktop.Core.Models;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Views.Enrollments.Controls;

public sealed partial class TransactionEditorDialog : ContentDialog
{
    public string ResultInvoiceNumber { get; private set; } = string.Empty;
    public string ResultPaymentMethod { get; private set; } = "cash";
    public string ResultDescription { get; private set; } = string.Empty;
    public CashierSettlementsInput ResultSettlements { get; private set; } = new(0, 0, 0, 0);
    public double ResultTotalAmount { get; private set; }

    public TransactionEditorDialog(
        List<PaymentMethodOptionDto> paymentMethods,
        EnrollmentTransactionDto? existing = null,
        double suggestedAmount = 0)
    {
        InitializeComponent();

        var methods = paymentMethods.Count > 0
            ? paymentMethods
            :
            [
                new PaymentMethodOptionDto("cash", "Cash"),
                new PaymentMethodOptionDto("gcash", "GCash"),
                new PaymentMethodOptionDto("bank_transfer", "Bank Transfer"),
                new PaymentMethodOptionDto("maya", "Maya"),
                new PaymentMethodOptionDto("check", "Check"),
            ];

        var selectedIdx = 0;
        for (var i = 0; i < methods.Count; i++)
        {
            PaymentMethodCombo.Items.Add(new ComboBoxItem { Content = methods[i].Label, Tag = methods[i].Value });
            if (existing is not null &&
                (string.Equals(methods[i].Value, existing.PaymentMethod, StringComparison.OrdinalIgnoreCase)
                 || string.Equals(methods[i].Label, existing.PaymentMethod, StringComparison.OrdinalIgnoreCase)))
            {
                selectedIdx = i;
            }
        }
        if (PaymentMethodCombo.Items.Count > 0) PaymentMethodCombo.SelectedIndex = selectedIdx;

        if (existing is not null)
        {
            Title = $"Edit Transaction · {existing.InvoiceNumber}";
            PrimaryButtonText = "Update Transaction";
            SubtitleHintText.Text = "Update Official Receipt #, payment method, or settlement amounts. Tuition balance will automatically re-sync.";
            InvoiceNumberBox.Text = existing.InvoiceNumber;
            DescriptionBox.Text = existing.Description;

            if (existing.Settlements is not null &&
                (existing.Settlements.RegistrationFee + existing.Settlements.TuitionFee + existing.Settlements.MiscelanousFee + existing.Settlements.Others) > 0)
            {
                RegFeeBox.Value = existing.Settlements.RegistrationFee;
                TuitionFeeBox.Value = existing.Settlements.TuitionFee;
                MiscFeeBox.Value = existing.Settlements.MiscelanousFee;
                OthersFeeBox.Value = existing.Settlements.Others;
            }
            else
            {
                RegFeeBox.Value = 0;
                TuitionFeeBox.Value = existing.Amount;
                MiscFeeBox.Value = 0;
                OthersFeeBox.Value = 0;
            }
        }
        else
        {
            Title = "Record Payment Transaction";
            PrimaryButtonText = "Record Payment";
            TuitionFeeBox.Value = Math.Max(0, suggestedAmount);
            DescriptionBox.Text = "Enrollment tuition payment";
        }

        UpdateTotal();
        PrimaryButtonClick += TransactionEditorDialog_PrimaryButtonClick;
    }

    private static double SafeNum(NumberBox box) => double.IsNaN(box.Value) ? 0 : Math.Max(0, Math.Round(box.Value, 2));

    private void Settlement_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => UpdateTotal();

    private void UpdateTotal()
    {
        if (RegFeeBox is null || TuitionFeeBox is null || MiscFeeBox is null || OthersFeeBox is null || TotalAmountText is null) return;
        var total = SafeNum(RegFeeBox) + SafeNum(TuitionFeeBox) + SafeNum(MiscFeeBox) + SafeNum(OthersFeeBox);
        TotalAmountText.Text = $"₱{total:N2}";
    }

    private void TransactionEditorDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ValidationErrorBar.IsOpen = false;
        var inv = InvoiceNumberBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(inv))
        {
            args.Cancel = true;
            ValidationErrorBar.Message = "Official Receipt / Invoice number is required.";
            ValidationErrorBar.IsOpen = true;
            return;
        }

        var settlements = new CashierSettlementsInput(
            SafeNum(RegFeeBox),
            SafeNum(TuitionFeeBox),
            SafeNum(MiscFeeBox),
            SafeNum(OthersFeeBox));
        var total = Math.Round(settlements.RegistrationFee + settlements.TuitionFee + settlements.MiscelanousFee + settlements.Others, 2);
        if (total <= 0)
        {
            args.Cancel = true;
            ValidationErrorBar.Message = "Total payment amount must be greater than ₱0.00.";
            ValidationErrorBar.IsOpen = true;
            return;
        }

        ResultInvoiceNumber = inv;
        ResultPaymentMethod = (PaymentMethodCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "cash";
        ResultDescription = DescriptionBox.Text.Trim();
        ResultSettlements = settlements;
        ResultTotalAmount = total;
    }
}
