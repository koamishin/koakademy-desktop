using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Windows.ApplicationModel.DataTransfer;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace KoAkademyDesktop.Services.Documents;

public sealed record OcrExtractionResult(
    bool IsSuccess,
    string SourceName,
    string DocumentKind,
    string RawText,
    string? DetectedStudentId,
    string? DetectedEmail,
    double? DetectedAmount,
    string? DetectedReferenceNumber,
    string? DetectedPaymentMethod,
    string? DetectedControlNumber,
    int PagesProcessed,
    string? ErrorMessage = null);

/// <summary>
/// Offline, native Windows OCR (Windows.Media.Ocr) + PDF rasterizer for receipt screenshots,
/// bank deposit slips, student IDs, and scanned registrar documents.
/// </summary>
public sealed partial class DocumentOcrService
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff", ".webp", ".pdf",
    };

    public static bool IsSupportedFile(string? fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
        {
            return false;
        }

        var ext = Path.GetExtension(fileNameOrPath);
        return SupportedExtensions.Contains(ext);
    }

    public async Task<OcrExtractionResult> ExtractFromFileAsync(StorageFile file, CancellationToken ct = default)
    {
        var engine = CreateOcrEngine();
        if (engine is null)
        {
            return Failed(file.Name, "Windows OCR language pack is unavailable on this PC. Install English OCR in Windows Settings → Time & language.");
        }

        try
        {
            var ext = Path.GetExtension(file.Name);
            var sb = new StringBuilder();
            var pagesProcessed = 0;

            if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                var pdf = await PdfDocument.LoadFromFileAsync(file);
                var count = (int)Math.Min(pdf.PageCount, 3u);
                for (uint i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    using var page = pdf.GetPage(i);
                    using var stream = new InMemoryRandomAccessStream();
                    var options = new PdfPageRenderOptions
                    {
                        DestinationWidth = (uint)Math.Max(1000, page.Size.Width * 1.5),
                    };
                    await page.RenderToStreamAsync(stream, options);
                    stream.Seek(0);

                    var pageText = await RecognizeStreamAsync(engine, stream);
                    if (!string.IsNullOrWhiteSpace(pageText))
                    {
                        if (sb.Length > 0)
                        {
                            sb.AppendLine();
                            sb.AppendLine($"--- Page {i + 1} ---");
                        }
                        sb.AppendLine(pageText.Trim());
                    }
                    pagesProcessed++;
                }
            }
            else
            {
                using var stream = await file.OpenReadAsync();
                var text = await RecognizeStreamAsync(engine, stream);
                sb.Append(text);
                pagesProcessed = 1;
            }

            return BuildParsedResult(file.Name, sb.ToString().Trim(), pagesProcessed);
        }
        catch (OperationCanceledException)
        {
            return Failed(file.Name, "OCR scan cancelled.");
        }
        catch (Exception ex)
        {
            return Failed(file.Name, $"Could not scan document: {ex.Message}");
        }
    }

    public async Task<OcrExtractionResult> ExtractFromClipboardBitmapAsync(CancellationToken ct = default)
    {
        var engine = CreateOcrEngine();
        if (engine is null)
        {
            return Failed("Clipboard Image", "Windows OCR language pack is unavailable on this PC.");
        }

        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.Bitmap))
            {
                var bitmapRef = await content.GetBitmapAsync();
                using var stream = await bitmapRef.OpenReadAsync();
                ct.ThrowIfCancellationRequested();
                var text = await RecognizeStreamAsync(engine, stream);
                return BuildParsedResult("Clipboard Screenshot", text.Trim(), pagesProcessed: 1);
            }

            if (content.Contains(StandardDataFormats.StorageItems))
            {
                var items = await content.GetStorageItemsAsync();
                var firstFile = items.OfType<StorageFile>().FirstOrDefault(f => IsSupportedFile(f.Name));
                if (firstFile is not null)
                {
                    return await ExtractFromFileAsync(firstFile, ct);
                }
            }

            return Failed("Clipboard", "No image or supported file found on the clipboard. Copy a receipt screenshot first.");
        }
        catch (Exception ex)
        {
            return Failed("Clipboard Image", $"Could not read clipboard image: {ex.Message}");
        }
    }

    public static OcrExtractionResult BuildParsedResult(string sourceName, string rawText, int pagesProcessed)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return new OcrExtractionResult(
                IsSuccess: true,
                SourceName: sourceName,
                DocumentKind: "No Readable Text Detected",
                RawText: string.Empty,
                DetectedStudentId: null,
                DetectedEmail: null,
                DetectedAmount: null,
                DetectedReferenceNumber: null,
                DetectedPaymentMethod: null,
                DetectedControlNumber: null,
                PagesProcessed: pagesProcessed);
        }

        var studentId = ExtractMatch(StudentIdRegex(), rawText);
        var email = ExtractMatch(EmailRegex(), rawText);
        var controlNo = ExtractMatch(ControlNoRegex(), rawText);
        var paymentMethod = DetectPaymentMethod(rawText);
        var referenceNo = ExtractReferenceNumber(rawText);
        var amount = ExtractAmount(rawText);

        var kind = ClassifyDocument(rawText, paymentMethod, referenceNo, amount, controlNo, studentId);

        return new OcrExtractionResult(
            IsSuccess: true,
            SourceName: sourceName,
            DocumentKind: kind,
            RawText: rawText,
            DetectedStudentId: studentId,
            DetectedEmail: email,
            DetectedAmount: amount,
            DetectedReferenceNumber: referenceNo,
            DetectedPaymentMethod: paymentMethod,
            DetectedControlNumber: controlNo,
            PagesProcessed: pagesProcessed);
    }

    private static OcrEngine? CreateOcrEngine()
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is not null)
        {
            return engine;
        }

        try
        {
            return OcrEngine.TryCreateFromLanguage(new Language("en-US"));
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> RecognizeStreamAsync(OcrEngine engine, IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied);

        var ocrResult = await engine.RecognizeAsync(softwareBitmap);
        var sb = new StringBuilder();
        foreach (var line in ocrResult.Lines)
        {
            sb.AppendLine(line.Text);
        }

        return sb.ToString();
    }

    private static string? DetectPaymentMethod(string text)
    {
        if (text.Contains("gcash", StringComparison.OrdinalIgnoreCase)) return "GCash";
        if (text.Contains("paymaya", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(text, @"\bmaya\b", RegexOptions.IgnoreCase)) return "Maya";
        if (text.Contains("instapay", StringComparison.OrdinalIgnoreCase)
            || text.Contains("pesonet", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bank transfer", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bpi", StringComparison.OrdinalIgnoreCase)
            || text.Contains("bdo", StringComparison.OrdinalIgnoreCase)
            || text.Contains("landbank", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unionbank", StringComparison.OrdinalIgnoreCase)
            || text.Contains("metrobank", StringComparison.OrdinalIgnoreCase))
        {
            return "Bank Transfer";
        }
        if (Regex.IsMatch(text, @"\bcheck\b|\bcheque\b", RegexOptions.IgnoreCase)) return "Check";
        return null;
    }

    private static string? ExtractReferenceNumber(string text)
    {
        var labeled = LabeledReferenceRegex().Match(text);
        if (labeled.Success)
        {
            return labeled.Groups[1].Value.Trim();
        }

        var gcashDigits = LongDigitRefRegex().Match(text);
        if (gcashDigits.Success)
        {
            return gcashDigits.Value.Replace(" ", string.Empty, StringComparison.Ordinal);
        }

        return null;
    }

    private static double? ExtractAmount(string text)
    {
        var matches = AmountRegex().Matches(text);
        double? best = null;
        foreach (Match m in matches)
        {
            var numeric = m.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
            if (double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val > 0 && val < 10_000_000)
            {
                if (best is null || val > best.Value)
                {
                    best = val;
                }
            }
        }

        return best;
    }

    private static string ClassifyDocument(
        string text,
        string? paymentMethod,
        string? refNo,
        double? amount,
        string? controlNo,
        string? studentId)
    {
        if (!string.IsNullOrWhiteSpace(paymentMethod)
            || (!string.IsNullOrWhiteSpace(refNo) && amount.HasValue)
            || text.Contains("successfully sent", StringComparison.OrdinalIgnoreCase)
            || text.Contains("official receipt", StringComparison.OrdinalIgnoreCase)
            || text.Contains("payment receipt", StringComparison.OrdinalIgnoreCase))
        {
            return "Payment Receipt / E-Wallet Slip";
        }

        if (!string.IsNullOrWhiteSpace(controlNo)
            || text.Contains("certificate of registration", StringComparison.OrdinalIgnoreCase)
            || text.Contains("assessment", StringComparison.OrdinalIgnoreCase)
            || text.Contains("study load", StringComparison.OrdinalIgnoreCase))
        {
            return "Enrollment / Assessment Document";
        }

        if (!string.IsNullOrWhiteSpace(studentId)
            || text.Contains("student id", StringComparison.OrdinalIgnoreCase)
            || text.Contains("transcript", StringComparison.OrdinalIgnoreCase))
        {
            return "Student ID / Academic Record";
        }

        return "Scanned Document";
    }

    private static string? ExtractMatch(Regex regex, string text)
    {
        var match = regex.Match(text);
        return match.Success ? match.Value.Trim() : null;
    }

    private static OcrExtractionResult Failed(string source, string error) =>
        new(false, source, "Scan Failed", string.Empty, null, null, null, null, null, null, 0, error);

    [GeneratedRegex(@"\b20\d{2}-\d{4,6}\b")]
    private static partial Regex StudentIdRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b(?:KOA|COR|ASSESS|OR)-\d{4,8}-[A-Z0-9\-]{2,16}\b", RegexOptions.IgnoreCase)]
    private static partial Regex ControlNoRegex();

    [GeneratedRegex(@"(?:Ref(?:erence)?|Trace|Confirmation|OR)\s*(?:No\.?|Num(?:ber)?|#|:)?\s*[:#]?\s*([A-Z0-9][A-Z0-9\-\s]{5,20})", RegexOptions.IgnoreCase)]
    private static partial Regex LabeledReferenceRegex();

    [GeneratedRegex(@"\b\d{4}\s?\d{3}\s?\d{6}\b|\b\d{10,13}\b")]
    private static partial Regex LongDigitRefRegex();

    [GeneratedRegex(@"(?:PHP|Php|₱|Amount|Total(?:\s+Amount)?|Paid)\s*[:.]?\s*(?:PHP|Php|₱)?\s*([0-9]{1,3}(?:,[0-9]{3})+(?:\.\d{2})?|[0-9]+(?:\.\d{2}))", RegexOptions.IgnoreCase)]
    private static partial Regex AmountRegex();
}
