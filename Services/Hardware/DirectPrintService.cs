using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Resilience;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace KoAkademyDesktop.Services.Hardware;

public sealed record InstalledPrinterInfo(
    string Name,
    string PortName,
    string DriverName,
    bool IsDefault,
    bool IsOffline)
{
    public string DisplayLabel => IsDefault ? $"{Name} (Windows Default)" : Name;
}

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

public sealed record PrintJobRecord(
    DateTimeOffset PrintedAt,
    string Kind,
    string Title,
    string PrinterName,
    bool IsSuccess,
    string Message);

public sealed record DirectPrintResult(
    bool IsSuccess,
    string PrinterName,
    string Message);

/// <summary>
/// Trim-safe direct printing service for Windows counter workstations:
/// - Enumerates installed local and network printers via winspool.drv
/// - Sends raw ESC/POS thermal receipts (58mm / 80mm) and cash drawer kick pulses silently
/// - Renders and prints PDF documents directly to any Windows printer DC via Windows.Data.Pdf + GDI StretchDIBits
/// </summary>
public sealed class DirectPrintService
{
    private const uint PRINTER_ENUM_LOCAL = 0x00000002;
    private const uint PRINTER_ENUM_CONNECTIONS = 0x00000004;
    private const uint PRINTER_STATUS_OFFLINE = 0x00000080;
    private const int HORZRES = 8;
    private const int VERTRES = 10;
    private const uint DIB_RGB_COLORS = 0;
    private const uint SRCCOPY = 0x00CC0020;

    private readonly ServerProfileService _profileService;
    private readonly WorkstationActivityService _activityService;
    private readonly List<PrintJobRecord> _recentJobs = [];
    private readonly object _jobsLock = new();

    public DirectPrintService(ServerProfileService profileService, WorkstationActivityService activityService)
    {
        _profileService = profileService;
        _activityService = activityService;
    }

    public event EventHandler? PrintHistoryChanged;

    public IReadOnlyList<PrintJobRecord> RecentPrintJobs
    {
        get
        {
            lock (_jobsLock)
            {
                return _recentJobs.ToList();
            }
        }
    }

    public bool HasDefaultDocumentPrinter =>
        !string.IsNullOrWhiteSpace(_profileService.Preferences.DefaultDocumentPrinter);

    public bool HasDefaultReceiptPrinter =>
        !string.IsNullOrWhiteSpace(_profileService.Preferences.DefaultReceiptPrinter);

    public IReadOnlyList<InstalledPrinterInfo> GetInstalledPrinters()
    {
        var results = new List<InstalledPrinterInfo>();
        var defaultPrinter = GetWindowsDefaultPrinterName();

        try
        {
            uint flags = PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS;
            _ = EnumPrintersW(flags, null, 2, 0, 0, out var needed, out _);
            if (needed == 0)
            {
                return results;
            }

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumPrintersW(flags, null, 2, buffer, needed, out _, out var returned))
                {
                    return results;
                }

                var structSize = Marshal.SizeOf<PrinterInfo2>();
                for (var i = 0; i < returned; i++)
                {
                    var itemPtr = buffer + (i * structSize);
                    var info = Marshal.PtrToStructure<PrinterInfo2>(itemPtr);
                    var name = Marshal.PtrToStringUni(info.PrinterName);
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }

                    var port = Marshal.PtrToStringUni(info.PortName) ?? string.Empty;
                    var driver = Marshal.PtrToStringUni(info.DriverName) ?? string.Empty;
                    var isDefault = string.Equals(name, defaultPrinter, StringComparison.OrdinalIgnoreCase);
                    var isOffline = (info.Status & PRINTER_STATUS_OFFLINE) != 0;

                    results.Add(new InstalledPrinterInfo(name, port, driver, isDefault, isOffline));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            // Ignore enumeration failure on systems with spooler stopped.
        }

        return results
            .OrderByDescending(p => p.IsDefault)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string BuildReceiptTextPreview(ReceiptPrintPayload receipt, int? paperWidthMm = null)
    {
        var widthMm = paperWidthMm ?? _profileService.Preferences.ReceiptPaperWidthMm;
        var cols = widthMm <= 60 ? 32 : 48;
        var sb = new StringBuilder();
        var rule = new string('-', cols);
        var doubleRule = new string('=', cols);

        foreach (var line in WrapCentered(receipt.InstitutionName.ToUpperInvariant(), cols))
        {
            sb.AppendLine(line);
        }

        if (!string.IsNullOrWhiteSpace(receipt.CampusName))
        {
            foreach (var line in WrapCentered(receipt.CampusName, cols))
            {
                sb.AppendLine(line);
            }
        }

        sb.AppendLine(CenterLine("OFFICIAL RECEIPT", cols));
        sb.AppendLine(doubleRule);
        sb.AppendLine(FormatPair("OR No:", receipt.ReceiptNumber, cols));
        sb.AppendLine(FormatPair("Date:", receipt.PaidAt.ToLocalTime().ToString("yyyy-MM-dd h:mm tt", CultureInfo.InvariantCulture), cols));
        sb.AppendLine(FormatPair("Term:", receipt.TermLabel, cols));
        sb.AppendLine(FormatPair("Cashier:", receipt.CashierName, cols));
        sb.AppendLine(rule);
        sb.AppendLine(FormatPair("Student:", receipt.StudentName, cols));
        sb.AppendLine(FormatPair("ID No:", receipt.StudentId, cols));
        if (!string.IsNullOrWhiteSpace(receipt.Program))
        {
            sb.AppendLine(FormatPair("Program:", receipt.Program, cols));
        }

        sb.AppendLine(rule);
        if (receipt.LineItems is { Count: > 0 })
        {
            foreach (var item in receipt.LineItems)
            {
                sb.AppendLine(FormatPair(item.Label, FormatPesoAscii(item.Amount), cols));
            }
        }
        else
        {
            sb.AppendLine(FormatPair("Tuition & Fees", FormatPesoAscii(receipt.AmountPaid), cols));
        }

        sb.AppendLine(doubleRule);
        sb.AppendLine(FormatPair("TOTAL PAID", FormatPesoAscii(receipt.AmountPaid), cols));
        sb.AppendLine(FormatPair("Method:", receipt.PaymentMethod, cols));

        if (!string.IsNullOrWhiteSpace(receipt.ReferenceNumber))
        {
            sb.AppendLine(FormatPair("Ref No:", receipt.ReferenceNumber, cols));
        }

        if (receipt.CashTendered is double tendered && tendered > 0)
        {
            sb.AppendLine(FormatPair("Tendered:", FormatPesoAscii(tendered), cols));
        }

        if (receipt.ChangeDue is double change && change >= 0 && receipt.CashTendered is > 0)
        {
            sb.AppendLine(FormatPair("Change:", FormatPesoAscii(change), cols));
        }

        if (receipt.BalanceAfter is double bal)
        {
            sb.AppendLine(rule);
            sb.AppendLine(FormatPair("Remaining Balance:", FormatPesoAscii(bal), cols));
        }

        if (!string.IsNullOrWhiteSpace(receipt.Remarks))
        {
            sb.AppendLine(rule);
            sb.AppendLine($"Note: {SanitizeAscii(receipt.Remarks)}");
        }

        sb.AppendLine(rule);
        sb.AppendLine(CenterLine("THANK YOU · KEEP THIS RECEIPT", cols));
        sb.AppendLine(CenterLine($"Issued via {receipt.InstitutionName}", cols));

        return sb.ToString();
    }

    public DirectPrintResult PrintThermalReceipt(
        ReceiptPrintPayload receipt,
        string? printerNameOverride = null,
        bool? kickCashDrawer = null)
    {
        var printerName = !string.IsNullOrWhiteSpace(printerNameOverride)
            ? printerNameOverride.Trim()
            : _profileService.Preferences.DefaultReceiptPrinter;

        if (string.IsNullOrWhiteSpace(printerName))
        {
            var res = new DirectPrintResult(false, "None", "No default thermal receipt printer configured in Settings.");
            RecordJob("Receipt", receipt.ReceiptNumber, "None", false, res.Message);
            return res;
        }

        var shouldKick = kickCashDrawer
            ?? (_profileService.Preferences.OpenCashDrawerOnCashPayment
                && string.Equals(receipt.PaymentMethod, "Cash", StringComparison.OrdinalIgnoreCase));

        var payloadBytes = BuildEscPosReceiptBytes(receipt, _profileService.Preferences.ReceiptPaperWidthMm, shouldKick);
        var sent = SendRawBytesToPrinter(printerName, $"Receipt {receipt.ReceiptNumber}", payloadBytes);
        RecordJob("Receipt", $"OR {receipt.ReceiptNumber} · {receipt.StudentName}", printerName, sent.IsSuccess, sent.Message);
        if (sent.IsSuccess)
        {
            _activityService.Record(
                category: "print_receipt",
                title: $"Printed OR {receipt.ReceiptNumber}",
                subtitle: $"{receipt.StudentName} · ₱{receipt.AmountPaid:N2} ({receipt.PaymentMethod})",
                printerName: printerName,
                routeTag: "finance",
                receiptPayload: receipt);
        }
        return sent;
    }

    public DirectPrintResult PrintRawTextSlip(string title, string bodyText, string? printerNameOverride = null)
    {
        var printerName = !string.IsNullOrWhiteSpace(printerNameOverride)
            ? printerNameOverride.Trim()
            : _profileService.Preferences.DefaultReceiptPrinter;

        if (string.IsNullOrWhiteSpace(printerName))
        {
            var res = new DirectPrintResult(false, "None", "No default thermal receipt printer configured in Settings.");
            RecordJob("Slip", title, "None", false, res.Message);
            return res;
        }

        using var ms = new MemoryStream();
        ms.Write([0x1B, 0x40]); // ESC @ init
        ms.Write([0x1B, 0x61, 0x00]); // Left align
        ms.Write(Encoding.ASCII.GetBytes(SanitizeAsciiMultiline(bodyText)));
        ms.Write(Encoding.ASCII.GetBytes("\n\n\n\n"));
        ms.Write([0x1D, 0x56, 0x42, 0x03]); // GS V 66 3 partial cut

        var sent = SendRawBytesToPrinter(printerName, title, ms.ToArray());
        RecordJob("Slip", title, printerName, sent.IsSuccess, sent.Message);
        return sent;
    }

    public DirectPrintResult KickCashDrawer(string? printerNameOverride = null)
    {
        var printerName = !string.IsNullOrWhiteSpace(printerNameOverride)
            ? printerNameOverride.Trim()
            : _profileService.Preferences.DefaultReceiptPrinter;

        if (string.IsNullOrWhiteSpace(printerName))
        {
            return new DirectPrintResult(false, "None", "Select a default receipt printer first to kick the cash drawer.");
        }

        // Standard ESC/POS cash drawer pulse (pin 2, 50ms on, 500ms off)
        byte[] pulse = [0x1B, 0x70, 0x00, 0x19, 0xFA];
        var sent = SendRawBytesToPrinter(printerName, "Cash Drawer Pulse", pulse);
        RecordJob("Drawer", "Open Cash Drawer", printerName, sent.IsSuccess, sent.Message);
        return sent;
    }

    public async Task<DirectPrintResult> PrintPdfSilentlyAsync(
        byte[] pdfBytes,
        string documentTitle,
        string? printerNameOverride = null,
        CancellationToken ct = default)
    {
        var printerName = !string.IsNullOrWhiteSpace(printerNameOverride)
            ? printerNameOverride.Trim()
            : _profileService.Preferences.DefaultDocumentPrinter;

        if (string.IsNullOrWhiteSpace(printerName))
        {
            return new DirectPrintResult(false, "None", "No default document printer configured in Settings.");
        }

        if (pdfBytes.Length == 0)
        {
            return new DirectPrintResult(false, printerName, "Document payload is empty.");
        }

        try
        {
            // Render all PDF pages to BGRA pixel buffers first using WinRT Windows.Data.Pdf
            var renderedPages = new List<(uint Width, uint Height, byte[] BgraPixels)>();
            using (var memStream = new InMemoryRandomAccessStream())
            {
                await memStream.WriteAsync(pdfBytes.AsBuffer()).AsTask(ct);
                memStream.Seek(0);
                var pdfDoc = await PdfDocument.LoadFromStreamAsync(memStream).AsTask(ct);

                for (uint i = 0; i < pdfDoc.PageCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    using var page = pdfDoc.GetPage(i);
                    using var pageStream = new InMemoryRandomAccessStream();
                    await page.RenderToStreamAsync(pageStream, new PdfPageRenderOptions
                    {
                        DestinationWidth = 1654, // ~200 DPI A4 width for crisp vector text & QR codes
                        BackgroundColor = Microsoft.UI.Colors.White,
                    }).AsTask(ct);

                    pageStream.Seek(0);
                    var decoder = await BitmapDecoder.CreateAsync(pageStream).AsTask(ct);
                    var provider = await decoder.GetPixelDataAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore,
                        new BitmapTransform(),
                        ExifOrientationMode.RespectExifOrientation,
                        ColorManagementMode.DoNotColorManage).AsTask(ct);

                    renderedPages.Add((decoder.PixelWidth, decoder.PixelHeight, provider.DetachPixelData()));
                }
            }

            if (renderedPages.Count == 0)
            {
                return new DirectPrintResult(false, printerName, "PDF contains no printable pages.");
            }

            var result = await Task.Run(() => PrintRenderedPagesToGdiPrinter(printerName, documentTitle, renderedPages), ct);
            RecordJob("Document", documentTitle, printerName, result.IsSuccess, result.Message);
            if (result.IsSuccess)
            {
                _activityService.Record(
                    category: "print_pdf",
                    title: $"Printed {documentTitle}",
                    subtitle: $"{renderedPages.Count} {(renderedPages.Count == 1 ? "page" : "pages")} · {printerName}",
                    printerName: printerName);
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failure = new DirectPrintResult(false, printerName, $"Direct PDF print failed: {ex.Message}");
            RecordJob("Document", documentTitle, printerName, false, failure.Message);
            return failure;
        }
    }

    private static unsafe DirectPrintResult PrintRenderedPagesToGdiPrinter(
        string printerName,
        string documentTitle,
        List<(uint Width, uint Height, byte[] BgraPixels)> pages)
    {
        var hdc = CreateDCW("WINSPOOL", printerName, null, 0);
        if (hdc == 0)
        {
            var err = Marshal.GetLastWin32Error();
            return new DirectPrintResult(false, printerName, $"Could not open printer device context for '{printerName}' (Win32 error {err}).");
        }

        try
        {
            var pageW = GetDeviceCaps(hdc, HORZRES);
            var pageH = GetDeviceCaps(hdc, VERTRES);
            if (pageW <= 0 || pageH <= 0)
            {
                return new DirectPrintResult(false, printerName, $"Printer '{printerName}' reported an invalid printable surface.");
            }

            var docInfo = new DocInfoW
            {
                Size = Marshal.SizeOf<DocInfoW>(),
                DocName = documentTitle,
                Output = null,
                DataType = null,
                Type = 0,
            };

            var jobId = StartDocW(hdc, ref docInfo);
            if (jobId <= 0)
            {
                var err = Marshal.GetLastWin32Error();
                return new DirectPrintResult(false, printerName, $"StartDoc failed on '{printerName}' (Win32 error {err}).");
            }

            try
            {
                foreach (var (srcW, srcH, pixels) in pages)
                {
                    if (StartPage(hdc) <= 0)
                    {
                        return new DirectPrintResult(false, printerName, $"StartPage failed on '{printerName}'.");
                    }

                    var scale = Math.Min((double)pageW / srcW, (double)pageH / srcH);
                    var dstW = Math.Max(1, (int)Math.Round(srcW * scale));
                    var dstH = Math.Max(1, (int)Math.Round(srcH * scale));
                    var dstX = Math.Max(0, (pageW - dstW) / 2);
                    var dstY = Math.Max(0, (pageH - dstH) / 2);

                    var bmi = new BitmapInfoHeader
                    {
                        Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                        Width = (int)srcW,
                        Height = -(int)srcH, // Top-down DIB matches BitmapDecoder row order
                        Planes = 1,
                        BitCount = 32,
                        Compression = 0, // BI_RGB
                        SizeImage = (uint)pixels.Length,
                    };

                    fixed (byte* pixelPtr = pixels)
                    {
                        _ = StretchDIBits(
                            hdc,
                            dstX,
                            dstY,
                            dstW,
                            dstH,
                            0,
                            0,
                            (int)srcW,
                            (int)srcH,
                            (nint)pixelPtr,
                            ref bmi,
                            DIB_RGB_COLORS,
                            SRCCOPY);
                    }

                    _ = EndPage(hdc);
                }
            }
            finally
            {
                _ = EndDoc(hdc);
            }

            var pageWord = pages.Count == 1 ? "page" : "pages";
            return new DirectPrintResult(true, printerName, $"Printed {pages.Count} {pageWord} directly to {printerName}.");
        }
        finally
        {
            _ = DeleteDC(hdc);
        }
    }

    private static byte[] BuildEscPosReceiptBytes(ReceiptPrintPayload receipt, int paperWidthMm, bool kickCashDrawer)
    {
        var cols = paperWidthMm <= 60 ? 32 : 48;
        var rule = new string('-', cols);
        var doubleRule = new string('=', cols);

        using var ms = new MemoryStream();
        void WriteBytes(byte[] b) => ms.Write(b, 0, b.Length);
        void WriteLine(string s) => WriteBytes(Encoding.ASCII.GetBytes(SanitizeAscii(s) + "\n"));

        WriteBytes([0x1B, 0x40]); // ESC @ Initialize printer
        if (kickCashDrawer)
        {
            WriteBytes([0x1B, 0x70, 0x00, 0x19, 0xFA]); // ESC p Cash drawer pulse
        }

        // Centered bold institution header
        WriteBytes([0x1B, 0x61, 0x01]); // Center
        WriteBytes([0x1B, 0x45, 0x01]); // Bold on
        WriteBytes([0x1D, 0x21, 0x01]); // Double height
        foreach (var line in WrapText(receipt.InstitutionName.ToUpperInvariant(), cols))
        {
            WriteLine(line);
        }

        WriteBytes([0x1D, 0x21, 0x00]); // Normal size
        WriteBytes([0x1B, 0x45, 0x00]); // Bold off
        if (!string.IsNullOrWhiteSpace(receipt.CampusName))
        {
            foreach (var line in WrapText(receipt.CampusName, cols))
            {
                WriteLine(line);
            }
        }

        WriteBytes([0x1B, 0x45, 0x01]);
        WriteLine("OFFICIAL RECEIPT");
        WriteBytes([0x1B, 0x45, 0x00]);

        // Left aligned receipt details
        WriteBytes([0x1B, 0x61, 0x00]);
        WriteLine(doubleRule);
        WriteLine(FormatPair("OR No:", receipt.ReceiptNumber, cols));
        WriteLine(FormatPair("Date:", receipt.PaidAt.ToLocalTime().ToString("yyyy-MM-dd h:mm tt", CultureInfo.InvariantCulture), cols));
        WriteLine(FormatPair("Term:", receipt.TermLabel, cols));
        WriteLine(FormatPair("Cashier:", receipt.CashierName, cols));
        WriteLine(rule);
        WriteLine(FormatPair("Student:", receipt.StudentName, cols));
        WriteLine(FormatPair("ID No:", receipt.StudentId, cols));
        if (!string.IsNullOrWhiteSpace(receipt.Program))
        {
            WriteLine(FormatPair("Program:", receipt.Program, cols));
        }

        WriteLine(rule);
        if (receipt.LineItems is { Count: > 0 })
        {
            foreach (var item in receipt.LineItems)
            {
                WriteLine(FormatPair(item.Label, FormatPesoAscii(item.Amount), cols));
            }
        }
        else
        {
            WriteLine(FormatPair("Tuition & Fees", FormatPesoAscii(receipt.AmountPaid), cols));
        }

        WriteLine(doubleRule);
        WriteBytes([0x1B, 0x45, 0x01]);
        WriteLine(FormatPair("TOTAL PAID", FormatPesoAscii(receipt.AmountPaid), cols));
        WriteBytes([0x1B, 0x45, 0x00]);
        WriteLine(FormatPair("Method:", receipt.PaymentMethod, cols));

        if (!string.IsNullOrWhiteSpace(receipt.ReferenceNumber))
        {
            WriteLine(FormatPair("Ref No:", receipt.ReferenceNumber, cols));
        }

        if (receipt.CashTendered is double tendered && tendered > 0)
        {
            WriteLine(FormatPair("Tendered:", FormatPesoAscii(tendered), cols));
        }

        if (receipt.ChangeDue is double change && change >= 0 && receipt.CashTendered is > 0)
        {
            WriteLine(FormatPair("Change:", FormatPesoAscii(change), cols));
        }

        if (receipt.BalanceAfter is double bal)
        {
            WriteLine(rule);
            WriteLine(FormatPair("Remaining Balance:", FormatPesoAscii(bal), cols));
        }

        if (!string.IsNullOrWhiteSpace(receipt.Remarks))
        {
            WriteLine(rule);
            foreach (var line in WrapText($"Note: {receipt.Remarks}", cols))
            {
                WriteLine(line);
            }
        }

        WriteLine(rule);
        WriteBytes([0x1B, 0x61, 0x01]); // Center footer
        WriteLine("THANK YOU - KEEP THIS RECEIPT");
        WriteLine($"Issued via {receipt.InstitutionName}");
        WriteBytes(Encoding.ASCII.GetBytes("\n\n\n\n"));
        WriteBytes([0x1D, 0x56, 0x42, 0x03]); // Partial cut

        return ms.ToArray();
    }

    private static DirectPrintResult SendRawBytesToPrinter(string printerName, string docName, byte[] rawBytes)
    {
        if (!OpenPrinterW(printerName, out var hPrinter, 0) || hPrinter == 0)
        {
            var err = Marshal.GetLastWin32Error();
            return new DirectPrintResult(false, printerName, $"Could not open printer '{printerName}' (Win32 error {err}).");
        }

        try
        {
            var docInfo = new DocInfo1
            {
                DocName = docName,
                OutputFile = null,
                DataType = "RAW",
            };

            if (StartDocPrinterW(hPrinter, 1, ref docInfo) == 0)
            {
                var err = Marshal.GetLastWin32Error();
                return new DirectPrintResult(false, printerName, $"Could not start RAW print job on '{printerName}' (Win32 error {err}).");
            }

            try
            {
                if (!StartPagePrinter(hPrinter))
                {
                    var err = Marshal.GetLastWin32Error();
                    return new DirectPrintResult(false, printerName, $"StartPagePrinter failed on '{printerName}' (Win32 error {err}).");
                }

                try
                {
                    var unmanaged = Marshal.AllocCoTaskMem(rawBytes.Length);
                    try
                    {
                        Marshal.Copy(rawBytes, 0, unmanaged, rawBytes.Length);
                        if (!WritePrinter(hPrinter, unmanaged, (uint)rawBytes.Length, out var written) || written == 0)
                        {
                            var err = Marshal.GetLastWin32Error();
                            return new DirectPrintResult(false, printerName, $"WritePrinter failed on '{printerName}' (Win32 error {err}).");
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(unmanaged);
                    }
                }
                finally
                {
                    _ = EndPagePrinter(hPrinter);
                }
            }
            finally
            {
                _ = EndDocPrinter(hPrinter);
            }

            return new DirectPrintResult(true, printerName, $"Sent directly to {printerName}.");
        }
        finally
        {
            _ = ClosePrinter(hPrinter);
        }
    }

    private void RecordJob(string kind, string title, string printerName, bool isSuccess, string message)
    {
        lock (_jobsLock)
        {
            _recentJobs.Insert(0, new PrintJobRecord(DateTimeOffset.Now, kind, title, printerName, isSuccess, message));
            if (_recentJobs.Count > 30)
            {
                _recentJobs.RemoveRange(30, _recentJobs.Count - 30);
            }
        }

        PrintHistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private static string? GetWindowsDefaultPrinterName()
    {
        try
        {
            uint len = 0;
            _ = GetDefaultPrinterW(null, ref len);
            if (len == 0)
            {
                return null;
            }

            var sb = new StringBuilder((int)len);
            return GetDefaultPrinterW(sb, ref len) ? sb.ToString() : null;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatPesoAscii(double amount) =>
        $"PHP {amount.ToString("N2", CultureInfo.InvariantCulture)}";

    private static string FormatPair(string left, string right, int cols)
    {
        var cleanLeft = SanitizeAscii(left);
        var cleanRight = SanitizeAscii(right);
        var maxLeft = Math.Max(4, cols - cleanRight.Length - 1);
        if (cleanLeft.Length > maxLeft)
        {
            cleanLeft = cleanLeft[..maxLeft];
        }

        var spaces = Math.Max(1, cols - cleanLeft.Length - cleanRight.Length);
        return cleanLeft + new string(' ', spaces) + cleanRight;
    }

    private static string CenterLine(string text, int cols)
    {
        var clean = SanitizeAscii(text);
        if (clean.Length >= cols)
        {
            return clean[..cols];
        }

        var pad = (cols - clean.Length) / 2;
        return new string(' ', pad) + clean;
    }

    private static List<string> WrapCentered(string text, int cols) =>
        WrapText(text, cols).Select(line => CenterLine(line, cols)).ToList();

    private static List<string> WrapText(string text, int cols)
    {
        var clean = SanitizeAscii(text);
        var lines = new List<string>();
        var words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var current = new StringBuilder();

        foreach (var word in words)
        {
            if (current.Length == 0)
            {
                current.Append(word.Length > cols ? word[..cols] : word);
            }
            else if (current.Length + 1 + word.Length <= cols)
            {
                current.Append(' ').Append(word);
            }
            else
            {
                lines.Add(current.ToString());
                current.Clear();
                current.Append(word.Length > cols ? word[..cols] : word);
            }
        }

        if (current.Length > 0)
        {
            lines.Add(current.ToString());
        }

        return lines.Count > 0 ? lines : [string.Empty];
    }

    private static string SanitizeAscii(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Trim())
        {
            if (ch == '₱')
            {
                sb.Append("PHP ");
            }
            else if (ch is '·' or '–' or '—')
            {
                sb.Append('-');
            }
            else if (ch >= 32 && ch <= 126)
            {
                sb.Append(ch);
            }
            else if (char.IsWhiteSpace(ch))
            {
                sb.Append(' ');
            }
        }

        return sb.ToString();
    }

    private static string SanitizeAsciiMultiline(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        return string.Join("\n", lines.Select(SanitizeAscii));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo2
    {
        public nint ServerName;
        public nint PrinterName;
        public nint ShareName;
        public nint PortName;
        public nint DriverName;
        public nint Comment;
        public nint Location;
        public nint DevMode;
        public nint SepFile;
        public nint PrintProcessor;
        public nint Datatype;
        public nint Parameters;
        public nint SecurityDescriptor;
        public uint Attributes;
        public uint Priority;
        public uint DefaultPriority;
        public uint StartTime;
        public uint UntilTime;
        public uint Status;
        public uint Jobs;
        public uint AveragePPM;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo1
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string DocName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? OutputFile;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string DataType;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfoW
    {
        public int Size;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string DocName;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Output;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? DataType;

        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumPrintersW(
        uint flags,
        string? name,
        uint level,
        nint pPrinterEnum,
        uint cbBuf,
        out uint pcbNeeded,
        out uint pcReturned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDefaultPrinterW(StringBuilder? pszBuffer, ref uint pcchBuffer);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenPrinterW(string pPrinterName, out nint phPrinter, nint pDefault);

    [DllImport("winspool.drv", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClosePrinter(nint hPrinter);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint StartDocPrinterW(nint hPrinter, uint level, ref DocInfo1 pDocInfo);

    [DllImport("winspool.drv", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndDocPrinter(nint hPrinter);

    [DllImport("winspool.drv", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartPagePrinter(nint hPrinter);

    [DllImport("winspool.drv", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndPagePrinter(nint hPrinter);

    [DllImport("winspool.drv", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WritePrinter(nint hPrinter, nint pBytes, uint dwCount, out uint dwWritten);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateDCW(string driver, string device, string? port, nint pdm);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetDeviceCaps(nint hdc, int index);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int StartDocW(nint hdc, ref DocInfoW lpdi);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int EndDoc(nint hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int StartPage(nint hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int EndPage(nint hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int StretchDIBits(
        nint hdc,
        int xDest,
        int yDest,
        int destWidth,
        int destHeight,
        int xSrc,
        int ySrc,
        int srcWidth,
        int srcHeight,
        nint lpBits,
        ref BitmapInfoHeader lpbmi,
        uint iUsage,
        uint rop);
}
