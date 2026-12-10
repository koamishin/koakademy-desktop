using System.ComponentModel;
using System.Runtime.InteropServices;

namespace KoAkademyDesktop.Services.Documents;

public sealed record CardPrinterOption(
    string PrinterName,
    string DriverName,
    string PaperName,
    short PaperId,
    int PaperWidthTenthsMm,
    int PaperHeightTenthsMm)
{
    public bool SupportsDuplex { get; init; }
    internal string PortName { get; init; } = string.Empty;
}

/// <summary>
/// Submits one or two already-rendered opaque BGRA CR80 sides to a verified Windows card
/// printer. A returned job ID means Windows accepted the job, not that a card
/// was physically printed.
/// </summary>
public static class CardPrinterService
{
    private const uint LocalQueues = 2;
    private const int InsufficientBuffer = 122;
    private const int MaxForms = 4096;
    private const int DeviceModeHeaderSize = 96;
    private const int DeviceModeSize = 68;
    private const int DeviceModeFields = 72;
    private const int DeviceModeOrientation = 76;
    private const int DeviceModePaper = 78;
    private const int DeviceModeCopies = 86;
    private const int DeviceModeDuplex = 94;

    private const int DmOrientation = 0x1;
    private const int DmPaperSize = 0x2;
    private const int DmPaperLength = 0x4;
    private const int DmPaperWidth = 0x8;
    private const int DmScale = 0x10;
    private const int DmCopies = 0x100;
    private const int DmDuplex = 0x1000;
    private const int DmFormName = 0x10000;

    public static Task<IReadOnlyList<CardPrinterOption>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<CardPrinterOption>>(() => Enumerate(cancellationToken)
            .Select(item => item.Option)
            .OrderBy(option => option.PrinterName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(option => option.PaperName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray(), cancellationToken);

    internal enum CardDuplex : short { Simplex = 1, LongEdge = 2, ShortEdge = 3 }

    public static Task<int> SubmitAsync(
        CardPrinterOption selection, byte[] bgraPixels, int pixelWidth, int pixelHeight,
        CancellationToken cancellationToken = default) =>
        SubmitPagesAsync(selection, new[] { bgraPixels }, pixelWidth, pixelHeight, CardDuplex.Simplex, cancellationToken);

    internal static Task<int> SubmitPagesAsync(
        CardPrinterOption selection, IReadOnlyList<byte[]> pages, int pixelWidth, int pixelHeight,
        CardDuplex duplex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(pages);
        var documentPages = pages.ToArray();
        ValidatePages(selection, documentPages, pixelWidth, pixelHeight, duplex);
        return Task.Run(() => Submit(selection, documentPages, pixelWidth, pixelHeight, duplex, cancellationToken), cancellationToken);
    }

    internal static void ValidatePages(CardPrinterOption selection, IReadOnlyList<byte[]> pages,
        int pixelWidth, int pixelHeight, CardDuplex duplex)
    {
        var wide = Cr80CardPdf.PixelWidth;
        var narrow = Cr80CardPdf.PixelHeight;
        if (!Enum.IsDefined(duplex) || pages.Count != (duplex == CardDuplex.Simplex ? 1 : 2))
            throw new ArgumentException("Provide exactly one page for a single side or two pages for duplex.", nameof(pages));
        if (!((pixelWidth == wide && pixelHeight == narrow) || (pixelWidth == narrow && pixelHeight == wide))
            || pages.Any(page => page is null || page.Length != pixelWidth * pixelHeight * 4))
            throw new ArgumentException("Provide 300-DPI CR80 card pages in tightly packed BGRA format.", nameof(pages));
        if (duplex != CardDuplex.Simplex && !selection.SupportsDuplex)
            throw new InvalidOperationException("The HiTi printer driver does not report support for two-sided printing.");
    }

    internal static bool HasCardDimensions(int width, int height) =>
        Math.Abs(Math.Min(width, height) - 540L) <= 10 && Math.Abs(Math.Max(width, height) - 856L) <= 10;

    private static List<DetectedTarget> Enumerate(CancellationToken cancellationToken)
    {
        var targets = new List<DetectedTarget>();
        if (!EnumPrintersW(LocalQueues, null, 2, 0, 0, out var needed, out _))
        {
            var exit = Marshal.GetLastWin32Error();
            if (exit != InsufficientBuffer)
                throw PrintFailure("Windows could not list local printer queues", exit);
        }

        if (needed == 0)
            return targets;

        if (needed > 16 * 1024 * 1024)
            throw new InvalidOperationException("Windows returned an invalid printer queue list.");

        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!EnumPrintersW(LocalQueues, null, 2, buffer, needed, out _, out var count))
                throw PrintFailure("Windows could not read local printer queues");

            var stride = Marshal.SizeOf<PrinterInfo2>();
            if (count > needed / stride)
                throw new InvalidOperationException("Windows returned an invalid printer queue list.");

            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var queue = Marshal.PtrToStructure<PrinterInfo2>(buffer + index * stride);
                var printer = Marshal.PtrToStringUni(queue.PrinterName);
                var driver = Marshal.PtrToStringUni(queue.DriverName);
                var port = Marshal.PtrToStringUni(queue.PortName);
                // V1 is intentionally allowlisted to the verified physical driver, not
                // Windows' default printer or another device with a custom CR80 form.
                if (string.IsNullOrWhiteSpace(printer) || string.IsNullOrWhiteSpace(driver)
                    || !driver.Equals("HiTi CS-200e", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(port) || !IsPhysicalPort(port)
                    || (queue.Attributes & (0x00000010u | 0x00000400u | 0x00008000u)) != 0)
                {
                    continue;
                }

                var duplex = DeviceCapabilitiesW(printer, port, 7 /* DC_DUPLEX */, 0, 0) == 1;
                foreach (var option in ReadForms(printer, driver, port))
                    targets.Add(new DetectedTarget(option with { PortName = port, SupportsDuplex = duplex }));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return targets;
    }

    // Only the tested local USB port family is accepted. No file, virtual,
    // printer pool, remote session, or print-server forwarding in v1.
    private static bool IsPhysicalPort(string port) =>
        port.StartsWith("USB", StringComparison.OrdinalIgnoreCase) && port.Length > 3
        && port.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0;

    private static List<CardPrinterOption> ReadForms(string printer, string driver, string port)
    {
        const ushort PaperIds = 2;
        const ushort PaperSizes = 3;
        const ushort PaperNames = 16;
        var options = new List<CardPrinterOption>();
        var count = DeviceCapabilitiesW(printer, port, PaperIds, 0, 0);
        if (count is < 1 or > MaxForms || count != DeviceCapabilitiesW(printer, port, PaperSizes, 0, 0)
            || count != DeviceCapabilitiesW(printer, port, PaperNames, 0, 0))
        {
            return options;
        }

        // Allocate ample headroom because the API does not take an output capacity.
        // Detect changing counts rather than matching IDs and dimensions by stale indices.
        var ids = Marshal.AllocHGlobal(MaxForms * sizeof(short));
        var sizes = Marshal.AllocHGlobal(MaxForms * 2 * sizeof(int));
        var names = Marshal.AllocHGlobal(MaxForms * 64 * sizeof(char));
        try
        {
            if (count != DeviceCapabilitiesW(printer, port, PaperIds, ids, 0)
                || count != DeviceCapabilitiesW(printer, port, PaperSizes, sizes, 0)
                || count != DeviceCapabilitiesW(printer, port, PaperNames, names, 0))
            {
                return options;
            }

            for (var i = 0; i < count; i++)
            {
                var name = Marshal.PtrToStringUni(names + i * 128, 64).Split('\0', 2)[0].Trim();
                var width = Marshal.ReadInt32(sizes, i * 8);
                var height = Marshal.ReadInt32(sizes, i * 8 + 4);
                var paperId = Marshal.ReadInt16(ids, i * sizeof(short));
                if (paperId > 0 && name.Length != 0 && HasCardDimensions(width, height))
                    options.Add(new CardPrinterOption(printer, driver, name, paperId, width, height));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(names);
            Marshal.FreeHGlobal(sizes);
            Marshal.FreeHGlobal(ids);
        }

        return options;
    }

    private static unsafe int Submit(
        CardPrinterOption selection, IReadOnlyList<byte[]> pages, int width, int height,
        CardDuplex duplex, CancellationToken cancellationToken)
    {
        var live = Enumerate(cancellationToken).SingleOrDefault(target => target.Option == selection);
        if (live is null)
            throw new InvalidOperationException("The selected card printer or its CR80 form changed. Refresh the printer list before printing.");

        if (!OpenPrinterW(selection.PrinterName, out var printer, 0))
            throw PrintFailure("Windows could not open the selected card printer");

        nint dc = 0;
        bool documentOpen = false;
        try
        {
            using var mode = ConfigureJob(printer, selection, width > height, duplex);
            dc = CreateDCW("WINSPOOL", selection.PrinterName, null, mode.Pointer);
            if (dc == 0)
                throw PrintFailure("The driver could not create a CR80 printer context");

            var (left, top, outputWidth, outputHeight) = GetPlacement(dc, width, height);
            cancellationToken.ThrowIfCancellationRequested();
            var document = new DocInfo { Size = Marshal.SizeOf<DocInfo>(), Name = "KoAkademy ID Card" };
            var jobId = StartDocW(dc, ref document);
            if (jobId <= 0)
                throw PrintFailure("Windows did not start the card print job");

            documentOpen = true;
            // One Windows document. The caller supplies front first and back second.
            foreach (var pixels in pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (StartPage(dc) <= 0)
                    throw PrintFailure("The driver could not begin the card page");

                var bitmap = new BitmapHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapHeader>(),
                    Width = width,
                    Height = -height, // Windows top-down DIB; BGRA alpha is ignored.
                    Planes = 1,
                    BitsPerPixel = 32,
                    ImageSize = (uint)pixels.Length
                };

                if (SetStretchBltMode(dc, 4) != 0) // HALFTONE
                    _ = SetBrushOrgEx(dc, 0, 0, 0);

                fixed (byte* source = pixels)
                {
                    var copied = StretchDIBits(dc, left, top, outputWidth, outputHeight,
                        0, 0, width, height, (nint)source, ref bitmap, 0, 0x00CC0020);
                    if (copied <= 0)
                        throw PrintFailure("The printer driver could not render the card");
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (EndPage(dc) <= 0)
                    throw PrintFailure("The printer driver could not close the card page");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (EndDoc(dc) <= 0)
            {
                throw new InvalidOperationException(
                    "Windows could not confirm submission. Check the printer queue before retrying to avoid a duplicate.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            }

            documentOpen = false;
            return jobId;
        }
        finally
        {
            var abortFailed = documentOpen && AbortDoc(dc) <= 0;
            if (dc != 0)
                _ = DeleteDC(dc);
            _ = ClosePrinter(printer);
            if (abortFailed)
            {
                throw new InvalidOperationException(
                    "Windows could not confirm cancellation. Check the printer queue before retrying to avoid a duplicate.");
            }
        }
    }

    private static NativeBuffer ConfigureJob(nint printer, CardPrinterOption option, bool landscape, CardDuplex duplex)
    {
        const uint Output = 2;
        const uint Input = 8;
        var size = DocumentPropertiesW(0, printer, option.PrinterName, 0, 0, 0);
        if (size < DeviceModeHeaderSize || size > 1024 * 1024)
            throw PrintFailure("The card printer returned invalid driver settings");

        using var original = new NativeBuffer(size);
        var negotiated = new NativeBuffer(size);
        try
        {
            if (DocumentPropertiesW(0, printer, option.PrinterName, original.Pointer, 0, Output) != 1
                || Marshal.ReadInt16(original.Pointer, DeviceModeSize) < DeviceModeHeaderSize)
            {
                throw PrintFailure("Windows could not read the card printer settings");
            }

            var orientation = landscape ? (short)2 : (short)1;
            var fields = Marshal.ReadInt32(original.Pointer, DeviceModeFields);
            fields = (fields | DmOrientation | DmPaperSize) & ~(DmPaperLength | DmPaperWidth | DmFormName);
            // One output card, not the user's persisted copy/duplex preference.
            if ((fields & DmCopies) != 0)
                Marshal.WriteInt16(original.Pointer, DeviceModeCopies, 1);
            if (duplex != CardDuplex.Simplex)
                fields |= DmDuplex;
            if ((fields & DmDuplex) != 0)
                Marshal.WriteInt16(original.Pointer, DeviceModeDuplex, (short)duplex);
            if ((fields & DmScale) != 0)
                Marshal.WriteInt16(original.Pointer, 84, 100);

            Marshal.WriteInt32(original.Pointer, DeviceModeFields, fields);
            Marshal.WriteInt16(original.Pointer, DeviceModeOrientation, orientation);
            Marshal.WriteInt16(original.Pointer, DeviceModePaper, option.PaperId);
            if (DocumentPropertiesW(0, printer, option.PrinterName, negotiated.Pointer, original.Pointer, Output | Input) != 1
                || Marshal.ReadInt16(negotiated.Pointer, DeviceModeSize) < DeviceModeHeaderSize)
            {
                throw PrintFailure("The driver rejected the CR80 print settings");
            }

            var actualFields = Marshal.ReadInt32(negotiated.Pointer, DeviceModeFields);
            if (Marshal.ReadInt16(negotiated.Pointer, DeviceModeOrientation) != orientation
                || Marshal.ReadInt16(negotiated.Pointer, DeviceModePaper) != option.PaperId
                || ((actualFields & DmCopies) != 0 && Marshal.ReadInt16(negotiated.Pointer, DeviceModeCopies) != 1)
                || (duplex != CardDuplex.Simplex && (actualFields & DmDuplex) == 0)
                || ((actualFields & DmDuplex) != 0 && Marshal.ReadInt16(negotiated.Pointer, DeviceModeDuplex) != (short)duplex)
                || ((actualFields & DmScale) != 0 && Marshal.ReadInt16(negotiated.Pointer, 84) != 100))
            {
                throw new InvalidOperationException("The printer driver would not use the requested CR80 page orientation or duplex mode. Check its preferences.");
            }

            return negotiated;
        }
        catch
        {
            negotiated.Dispose();
            throw;
        }
    }

    private static (int Left, int Top, int Width, int Height) GetPlacement(nint dc, int width, int height)
    {
        var dpiX = GetDeviceCaps(dc, 88);
        var dpiY = GetDeviceCaps(dc, 90);
        var pageWidth = GetDeviceCaps(dc, 110);
        var pageHeight = GetDeviceCaps(dc, 111);
        var printableWidth = GetDeviceCaps(dc, 8);
        var printableHeight = GetDeviceCaps(dc, 10);
        var offsetX = GetDeviceCaps(dc, 112);
        var offsetY = GetDeviceCaps(dc, 113);
        if (dpiX <= 0 || dpiY <= 0 || printableWidth <= 0 || printableHeight <= 0
            || offsetX < 0 || offsetY < 0 || (pageWidth > pageHeight) != (width > height)
            || !HasCardDimensions((int)Math.Round(pageWidth * 254d / dpiX), (int)Math.Round(pageHeight * 254d / dpiY))
            || printableWidth + offsetX > pageWidth + 2 || printableHeight + offsetY > pageHeight + 2)
        {
            throw new InvalidOperationException("The driver did not report a usable CR80 page in the selected orientation.");
        }

        var nominalWidth = (width > height ? 85.60d : 53.98d) * dpiX / 25.4d;
        var nominalHeight = (width > height ? 53.98d : 85.60d) * dpiY / 25.4d;
        var scale = Math.Min(1d, Math.Min(printableWidth / nominalWidth, printableHeight / nominalHeight));
        if (scale < 0.97d)
            throw new InvalidOperationException("The driver has too little printable area for the CR80 design. Check its card settings.");

        var targetWidth = Math.Min(printableWidth, (int)Math.Round(nominalWidth * scale));
        var targetHeight = Math.Min(printableHeight, (int)Math.Round(nominalHeight * scale));
        var left = Math.Clamp((pageWidth - targetWidth) / 2 - offsetX, 0, printableWidth - targetWidth);
        var top = Math.Clamp((pageHeight - targetHeight) / 2 - offsetY, 0, printableHeight - targetHeight);
        return (left, top, targetWidth, targetHeight);
    }

    private static InvalidOperationException PrintFailure(string message, int? error = null) =>
        new(message + ".", new Win32Exception(error ?? Marshal.GetLastWin32Error()));

    private sealed record DetectedTarget(CardPrinterOption Option);

    private sealed class NativeBuffer(int size) : IDisposable
    {
        public nint Pointer { get; } = Marshal.AllocHGlobal(size);
        public void Dispose() => Marshal.FreeHGlobal(Pointer);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo2
    {
        internal nint ServerName, PrinterName, ShareName, PortName, DriverName, Comment, Location,
            DeviceMode, Separator, PrintProcessor, DataType, Parameters, SecurityDescriptor;
        internal uint Attributes, Priority, DefaultPriority, StartTime, UntilTime, Status, Jobs, AveragePpm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DocInfo
    {
        internal int Size;
        [MarshalAs(UnmanagedType.LPWStr)] internal string? Name, Output, DataType;
        internal uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size;
        internal int Width, Height;
        internal ushort Planes, BitsPerPixel;
        internal uint Compression, ImageSize;
        internal int XPelsPerMeter, YPelsPerMeter;
        internal uint ColorsUsed, ColorsImportant;
    }

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumPrintersW(uint flags, string? name, uint level, nint buffer, uint bufferSize,
        out uint bytesNeeded, out uint printersReturned);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenPrinterW(string printerName, out nint printer, nint settings);

    [DllImport("winspool.drv", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClosePrinter(nint printer);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int DocumentPropertiesW(nint window, nint printer, string device, nint output, nint input, uint mode);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int DeviceCapabilitiesW(string device, string port, ushort capability, nint output, nint mode);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateDCW(string driver, string device, string? port, nint mode);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int GetDeviceCaps(nint dc, int index);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint dc);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern int StartDocW(nint dc, ref DocInfo info);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int StartPage(nint dc);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int EndPage(nint dc);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int EndDoc(nint dc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int AbortDoc(nint dc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int SetStretchBltMode(nint dc, int mode);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetBrushOrgEx(nint dc, int x, int y, nint previousPoint);

    [DllImport("gdi32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern int StretchDIBits(nint dc, int xOut, int yOut, int widthOut, int heightOut, int xIn, int yIn,
        int widthIn, int heightIn, nint pixels, ref BitmapHeader header, uint usage, uint rasterOperation);
}
