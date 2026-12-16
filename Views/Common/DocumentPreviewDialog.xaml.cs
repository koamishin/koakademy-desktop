using System.Runtime.InteropServices.WindowsRuntime;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Printing;
using Windows.Data.Pdf;
using Windows.Graphics.Printing;
using Windows.Storage.Streams;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class DocumentPreviewDialog : ContentDialog
{
    private readonly FetchedDocumentResult _document;
    private readonly DirectPrintService _directPrintService;
    private readonly ServerProfileService _profileService;
    private readonly List<BitmapImage> _pageImages = [];
    private readonly List<Border> _pageFrames = [];
    private double _zoom = 1.0;
    private string? _savedDownloadsPath;

    // Native Windows Print pipeline
    private PrintDocument? _printDocument;
    private IPrintDocumentSource? _printDocumentSource;
    private PrintManager? _printManager;
    private readonly List<UIElement> _printPreviewPages = [];

    public DocumentPreviewDialog(FetchedDocumentResult document)
    {
        InitializeComponent();
        Loaded += (_, _) => SemanticIconHelper.EnhanceVisualTree(this);
        _document = document;
        _directPrintService = App.Services.GetRequiredService<DirectPrintService>();
        _profileService = App.Services.GetRequiredService<ServerProfileService>();
        Loaded += DocumentPreviewDialog_Loaded;
        Unloaded += DocumentPreviewDialog_Unloaded;
    }

    private async void DocumentPreviewDialog_Loaded(object sender, RoutedEventArgs e)
    {
        var prefs = _profileService.Preferences;
        var hasSilentPrinter = prefs.SilentPrintDocuments && !string.IsNullOrWhiteSpace(prefs.DefaultDocumentPrinter);
        PrintButtonLabel.Text = hasSilentPrinter ? "Quick Print" : "Print";
        SilentPrintMenuItem.Text = !string.IsNullOrWhiteSpace(prefs.DefaultDocumentPrinter)
            ? $"Silent Direct Print ({prefs.DefaultDocumentPrinter})"
            : "Silent Direct Print (configure in Settings)";
        SilentPrintMenuItem.IsEnabled = !string.IsNullOrWhiteSpace(prefs.DefaultDocumentPrinter);
        ToolTipService.SetToolTip(
            PrintButton,
            hasSilentPrinter
                ? $"1-click silent print to {prefs.DefaultDocumentPrinter}"
                : "Print document via Windows Print Dialog");

        DocTitleText.Text = _document.Title;
        var sizeKb = Math.Max(1, _document.Bytes.Length / 1024);
        var docPart = string.IsNullOrWhiteSpace(_document.DocumentNumber) ? _document.FileName : $"{_document.DocumentNumber} · {_document.FileName}";
        DocMetaText.Text = $"{docPart} · {sizeKb:N0} KB";

        if (!_document.IsSuccess || _document.Bytes.Length == 0)
        {
            ShowError(_document.ErrorMessage ?? "The document could not be loaded from the server.");
            return;
        }

        DownloadButton.IsEnabled = true;

        try
        {
            await RenderDocumentAsync();
            LoadingRing.IsActive = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
            PagesScrollViewer.Visibility = Visibility.Visible;
            PrintButton.IsEnabled = true;
            DocMetaText.Text = $"{docPart} · {_pageImages.Count} {(_pageImages.Count == 1 ? "page" : "pages")} · {sizeKb:N0} KB";
        }
        catch (Exception ex)
        {
            ShowError($"Preview rendering failed ({ex.Message}). You can still save the file directly to your Downloads folder.");
            PrintButton.IsEnabled = true;
        }
    }

    private void DocumentPreviewDialog_Unloaded(object sender, RoutedEventArgs e)
    {
        CleanupPrintPipeline();
    }

    private async Task RenderDocumentAsync()
    {
        _pageImages.Clear();
        _pageFrames.Clear();
        PagesHost.Children.Clear();

        var isPdf = _document.ContentType.Contains("pdf", StringComparison.OrdinalIgnoreCase)
            || _document.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
            || (_document.Bytes.Length >= 4 && _document.Bytes[0] == '%' && _document.Bytes[1] == 'P' && _document.Bytes[2] == 'D' && _document.Bytes[3] == 'F');

        using var memStream = new InMemoryRandomAccessStream();
        await memStream.WriteAsync(_document.Bytes.AsBuffer());
        memStream.Seek(0);

        if (isPdf)
        {
            var pdfDoc = await PdfDocument.LoadFromStreamAsync(memStream);
            for (uint i = 0; i < pdfDoc.PageCount; i++)
            {
                using var page = pdfDoc.GetPage(i);
                using var pageStream = new InMemoryRandomAccessStream();
                await page.RenderToStreamAsync(pageStream, new PdfPageRenderOptions
                {
                    DestinationWidth = 1400,
                    BackgroundColor = Microsoft.UI.Colors.White,
                });
                pageStream.Seek(0);

                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(pageStream);
                _pageImages.Add(bmp);
                AddPageFrame(bmp, (int)i + 1, (int)pdfDoc.PageCount);
            }
        }
        else if (_document.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            || _document.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
            || _document.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
            || _document.FileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
            || _document.FileName.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
        {
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(memStream);
            _pageImages.Add(bmp);
            AddPageFrame(bmp, 1, 1);
        }
        else
        {
            throw new NotSupportedException($"Unsupported preview format ({_document.ContentType}).");
        }

        ApplyZoom();
    }

    private void AddPageFrame(BitmapImage bmp, int pageNum, int totalPages)
    {
        var pageCard = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };

        var frame = new Border
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = new Image
            {
                Source = bmp,
                Stretch = Stretch.Uniform,
            },
        };
        _pageFrames.Add(frame);
        pageCard.Children.Add(frame);

        if (totalPages > 1)
        {
            pageCard.Children.Add(new TextBlock
            {
                Text = $"Page {pageNum} of {totalPages}",
                HorizontalAlignment = HorizontalAlignment.Center,
                FontSize = 11,
                Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush"),
            });
        }

        PagesHost.Children.Add(pageCard);
    }

    private void ApplyZoom()
    {
        ZoomLabelText.Text = $"{Math.Round(_zoom * 100):0}%";
        var targetWidth = 760.0 * _zoom;
        foreach (var frame in _pageFrames)
        {
            frame.Width = targetWidth;
        }
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Max(0.6, Math.Round(_zoom - 0.15, 2));
        ApplyZoom();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _zoom = Math.Min(1.75, Math.Round(_zoom + 0.15, 2));
        ApplyZoom();
    }

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        DownloadButton.IsEnabled = false;
        try
        {
            var savedPath = await DesktopFilePickerService.SaveBytesWithPickerAsync(
                _document.Bytes,
                _document.FileName,
                xamlRoot: XamlRoot,
                ownerWindow: App.MainWindowInstance);
            if (string.IsNullOrWhiteSpace(savedPath))
            {
                return;
            }

            _savedDownloadsPath = savedPath;
            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                category: "download",
                title: $"Saved {_document.Title}",
                subtitle: Path.GetFileName(_savedDownloadsPath),
                filePath: _savedDownloadsPath);
            ShowFeedback($"Saved {Path.GetFileName(_savedDownloadsPath)}", isError: false, showSavedActions: true);
        }
        catch (Exception ex)
        {
            ShowFeedback($"Save failed: {ex.Message}", isError: true, showSavedActions: false);
        }
        finally
        {
            DownloadButton.IsEnabled = true;
        }
    }

    private async void PrintButton_Click(SplitButton sender, SplitButtonClickEventArgs args)
    {
        var prefs = _profileService.Preferences;
        if (prefs.SilentPrintDocuments && !string.IsNullOrWhiteSpace(prefs.DefaultDocumentPrinter))
        {
            await ExecuteSilentPrintAsync();
        }
        else
        {
            await ExecuteInteractivePrintAsync();
        }
    }

    private async void SilentPrintMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteSilentPrintAsync();
    }

    private async void PrintWithDialogMenuItem_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteInteractivePrintAsync();
    }

    private async Task ExecuteSilentPrintAsync()
    {
        PrintButton.IsEnabled = false;
        var prevLabel = PrintButtonLabel.Text;
        PrintButtonLabel.Text = "Printing...";
        try
        {
            var result = await _directPrintService.PrintPdfSilentlyAsync(_document.Bytes, _document.Title);
            ShowFeedback(result.Message, isError: !result.IsSuccess, showSavedActions: _savedDownloadsPath is not null);
        }
        finally
        {
            PrintButtonLabel.Text = prevLabel;
            PrintButton.IsEnabled = true;
        }
    }

    private async Task ExecuteInteractivePrintAsync()
    {
        PrintButton.IsEnabled = false;
        try
        {
            var mainWindow = App.MainWindowInstance;
            if (mainWindow is not null && _pageImages.Count > 0)
            {
                var hwnd = WindowNative.GetWindowHandle(mainWindow);
                RegisterPrintPipeline(hwnd);
                await PrintManagerInterop.ShowPrintUIForWindowAsync(hwnd);
            }
            else
            {
                var tempPath = await DesktopDocumentService.WriteTempCopyAsync(_document.Bytes, _document.FileName);
                DesktopDocumentService.ShellPrintFile(tempPath);
                ShowFeedback("Sent document to Windows print handler.", isError: false, showSavedActions: false);
            }
        }
        catch
        {
            // Fallback cleanly to OS print verb / default PDF viewer
            var tempPath = await DesktopDocumentService.WriteTempCopyAsync(_document.Bytes, _document.FileName);
            DesktopDocumentService.ShellPrintFile(tempPath);
            ShowFeedback("Opened document with Windows default print handler.", isError: false, showSavedActions: false);
        }
        finally
        {
            PrintButton.IsEnabled = true;
        }
    }

    private void RegisterPrintPipeline(IntPtr hwnd)
    {
        CleanupPrintPipeline();

        _printDocument = new PrintDocument();
        _printDocumentSource = _printDocument.DocumentSource;
        _printDocument.Paginate += PrintDocument_Paginate;
        _printDocument.GetPreviewPage += PrintDocument_GetPreviewPage;
        _printDocument.AddPages += PrintDocument_AddPages;

        _printManager = PrintManagerInterop.GetForWindow(hwnd);
        _printManager.PrintTaskRequested += PrintManager_PrintTaskRequested;
    }

    private void CleanupPrintPipeline()
    {
        if (_printManager is not null)
        {
            _printManager.PrintTaskRequested -= PrintManager_PrintTaskRequested;
            _printManager = null;
        }
        if (_printDocument is not null)
        {
            _printDocument.Paginate -= PrintDocument_Paginate;
            _printDocument.GetPreviewPage -= PrintDocument_GetPreviewPage;
            _printDocument.AddPages -= PrintDocument_AddPages;
            _printDocument = null;
        }
        _printDocumentSource = null;
        _printPreviewPages.Clear();
    }

    private void PrintManager_PrintTaskRequested(PrintManager sender, PrintTaskRequestedEventArgs args)
    {
        var task = args.Request.CreatePrintTask(_document.Title, sourceRequested =>
        {
            if (_printDocumentSource is not null)
            {
                sourceRequested.SetSource(_printDocumentSource);
            }
        });

        task.Completed += (_, completedArgs) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (completedArgs.Completion == PrintTaskCompletion.Submitted)
                {
                    ShowFeedback("Document sent to printer.", isError: false, showSavedActions: _savedDownloadsPath is not null);
                }
            });
        };
    }

    private void PrintDocument_Paginate(object sender, PaginateEventArgs e)
    {
        _printPreviewPages.Clear();
        var desc = e.PrintTaskOptions.GetPageDescription(0);
        foreach (var bmp in _pageImages)
        {
            var img = new Image
            {
                Source = bmp,
                Stretch = Stretch.Uniform,
                Width = desc.ImageableRect.Width,
                Height = desc.ImageableRect.Height,
            };
            _printPreviewPages.Add(img);
        }

        _printDocument?.SetPreviewPageCount(_printPreviewPages.Count, PreviewPageCountType.Final);
    }

    private void PrintDocument_GetPreviewPage(object sender, GetPreviewPageEventArgs e)
    {
        var idx = e.PageNumber - 1;
        if (idx >= 0 && idx < _printPreviewPages.Count)
        {
            _printDocument?.SetPreviewPage(e.PageNumber, _printPreviewPages[idx]);
        }
    }

    private void PrintDocument_AddPages(object sender, AddPagesEventArgs e)
    {
        foreach (var page in _printPreviewPages)
        {
            _printDocument?.AddPage(page);
        }
        _printDocument?.AddPagesComplete();
    }

    private void OpenSavedFile_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_savedDownloadsPath))
        {
            DesktopDocumentService.OpenFile(_savedDownloadsPath);
        }
    }

    private void RevealSavedFile_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_savedDownloadsPath))
        {
            DesktopDocumentService.RevealInFolder(_savedDownloadsPath);
        }
    }

    private void ShowError(string message)
    {
        LoadingRing.IsActive = false;
        LoadingPanel.Visibility = Visibility.Collapsed;
        PagesScrollViewer.Visibility = Visibility.Collapsed;
        ErrorBodyText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
    }

    private void ShowFeedback(string message, bool isError, bool showSavedActions)
    {
        FeedbackBanner.Visibility = Visibility.Visible;
        FeedbackBanner.Background = ThemeBrushHelper.GetBrush(this, isError ? "KoDangerSoftBrush" : "KoSuccessSoftBrush");
        FeedbackBanner.BorderBrush = ThemeBrushHelper.GetBrush(this, isError ? "KoDangerBrush" : "KoSuccessBrush");
        FeedbackIcon.Glyph = isError ? "\uE7BA" : "\uE73E";
        FeedbackIcon.Foreground = ThemeBrushHelper.GetBrush(this, isError ? "KoDangerBrush" : "KoSuccessBrush");
        FeedbackText.Text = message;
        SavedFileActionsPanel.Visibility = showSavedActions ? Visibility.Visible : Visibility.Collapsed;
    }
}
