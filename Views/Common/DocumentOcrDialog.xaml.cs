using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class DocumentOcrDialog : ContentDialog
{
    private readonly DocumentOcrService _ocrService;
    private readonly StorageFile? _initialFile;

    public DocumentOcrDialog(StorageFile? initialFile = null)
    {
        InitializeComponent();
        Loaded += (_, _) => SemanticIconHelper.EnhanceVisualTree(this);

        _ocrService = App.Services.GetRequiredService<DocumentOcrService>();
        _initialFile = initialFile;
        Loaded += DocumentOcrDialog_Loaded;
    }

    public OcrExtractionResult? LatestResult { get; private set; }

    public string? RequestedAction { get; private set; } // "pos" | "verify"

    public string? RequestedStudentToken =>
        LatestResult?.DetectedStudentId ?? LatestResult?.DetectedEmail;

    private async void DocumentOcrDialog_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialFile is not null)
        {
            await RunFileScanAsync(_initialFile);
        }
    }

    private void DropZoneBorder_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Scan with Windows OCR";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void DropZoneBorder_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var items = await e.DataView.GetStorageItemsAsync();
        var file = items.OfType<StorageFile>().FirstOrDefault(f => DocumentOcrService.IsSupportedFile(f.Name));
        if (file is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Unsupported file type. Drop a PNG, JPG, BMP, WebP, TIFF, or PDF file.");
            return;
        }

        await RunFileScanAsync(file);
    }

    private async void BrowseFileButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                ViewMode = PickerViewMode.Thumbnail,
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".tif");
            picker.FileTypeFilter.Add(".pdf");

            if (App.MainWindowInstance is not null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
            }

            var file = await picker.PickSingleFileAsync();
            if (file is not null)
            {
                await RunFileScanAsync(file);
            }
        }
        catch (Exception ex)
        {
            ShowFeedback(InfoBarSeverity.Error, $"Could not open file picker: {ex.Message}");
        }
    }

    private async void PasteClipboardButton_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "Reading image from clipboard...");
        var result = await _ocrService.ExtractFromClipboardBitmapAsync();
        SetBusy(false);
        ApplyResult(result);
    }

    private async Task RunFileScanAsync(StorageFile file)
    {
        SetBusy(true, $"Scanning {file.Name} with native Windows OCR...");
        var result = await _ocrService.ExtractFromFileAsync(file);
        SetBusy(false);
        ApplyResult(result);
    }

    private void SetBusy(bool busy, string? message = null)
    {
        ScanProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BrowseFileButton.IsEnabled = !busy;
        PasteClipboardButton.IsEnabled = !busy;
        if (!string.IsNullOrWhiteSpace(message))
        {
            DropZoneSubtitleText.Text = message;
        }
    }

    private void ApplyResult(OcrExtractionResult result)
    {
        LatestResult = result;

        if (!result.IsSuccess)
        {
            DetectedFieldsCard.Visibility = Visibility.Collapsed;
            RawTextSection.Visibility = Visibility.Collapsed;
            ShowFeedback(InfoBarSeverity.Error, result.ErrorMessage ?? "OCR extraction failed.");
            return;
        }

        OcrFeedbackBar.IsOpen = false;
        DropZoneTitleText.Text = $"Scanned: {result.SourceName}";
        DropZoneSubtitleText.Text = $"Processed {result.PagesProcessed} {(result.PagesProcessed == 1 ? "page" : "pages")} locally. Drop another file to rescan.";

        DetectedFieldsCard.Visibility = Visibility.Visible;
        RawTextSection.Visibility = Visibility.Visible;

        DocumentKindText.Text = result.DocumentKind;
        SourceMetaText.Text = $"{result.SourceName} · {result.PagesProcessed} {(result.PagesProcessed == 1 ? "page" : "pages")}";
        DetectedStudentIdText.Text = result.DetectedStudentId ?? "—";
        DetectedAmountText.Text = result.DetectedAmount.HasValue ? $"₱{result.DetectedAmount.Value:N2}" : "—";
        DetectedMethodText.Text = result.DetectedPaymentMethod ?? "—";
        DetectedRefText.Text = result.DetectedReferenceNumber ?? "—";
        DetectedControlText.Text = result.DetectedControlNumber ?? "—";
        DetectedEmailText.Text = result.DetectedEmail ?? "—";

        VerifyStudentButton.Visibility = !string.IsNullOrWhiteSpace(RequestedStudentToken)
            ? Visibility.Visible
            : Visibility.Collapsed;
        CopyRefButton.Visibility = !string.IsNullOrWhiteSpace(result.DetectedReferenceNumber)
            ? Visibility.Visible
            : Visibility.Collapsed;

        ExtractedRawTextBox.Text = string.IsNullOrWhiteSpace(result.RawText)
            ? "(No readable text detected in this image/document.)"
            : result.RawText;

        App.Services.GetRequiredService<WorkstationActivityService>().Record(
            category: "ocr",
            title: $"OCR Scanned {result.SourceName}",
            subtitle: $"{result.DocumentKind}{(result.DetectedAmount.HasValue ? $" · ₱{result.DetectedAmount.Value:N2}" : string.Empty)}",
            routeTag: result.DetectedAmount.HasValue ? "finance" : "overview");
    }

    private void SendToPosButton_Click(object sender, RoutedEventArgs e)
    {
        RequestedAction = "pos";
        Hide();
    }

    private void VerifyStudentButton_Click(object sender, RoutedEventArgs e)
    {
        RequestedAction = "verify";
        Hide();
    }

    private void CopyRefButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LatestResult?.DetectedReferenceNumber))
        {
            return;
        }

        CopyToClipboard(LatestResult.DetectedReferenceNumber);
        ShowFeedback(InfoBarSeverity.Success, $"Copied reference number {LatestResult.DetectedReferenceNumber}.");
    }

    private void CopyAllTextButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LatestResult?.RawText))
        {
            return;
        }

        CopyToClipboard(LatestResult.RawText);
        ShowFeedback(InfoBarSeverity.Success, "Copied extracted OCR text to clipboard.");
    }

    private static void CopyToClipboard(string text)
    {
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
    }

    private void ShowFeedback(InfoBarSeverity severity, string message)
    {
        OcrFeedbackBar.Severity = severity;
        OcrFeedbackBar.Message = message;
        OcrFeedbackBar.IsOpen = true;
    }
}
