using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace KoAkademyDesktop.Services.Documents;

// CR80 portrait or landscape, nominal 300 DPI. Use physical dimensions in the PDF MediaBox;
// raster dimensions are independently rounded to the nearest pixel.
internal static class Cr80CardPdf
{
    internal const int PixelWidth = 1011;
    internal const int PixelHeight = 638;
    private const string PageWidth = "242.645669";
    private const string PageHeight = "153.014173";

    internal static byte[] Create(byte[] frontBgra, byte[] backBgra, bool portrait = false)
    {
        var width = portrait ? PixelHeight : PixelWidth;
        var height = portrait ? PixelWidth : PixelHeight;
        var pageWidth = portrait ? PageHeight : PageWidth;
        var pageHeight = portrait ? PageWidth : PageHeight;
        using var pdf = new MemoryStream();
        var offsets = new long[9];
        void Write(string text) => pdf.Write(Encoding.ASCII.GetBytes(text));
        void Begin(int id)
        {
            offsets[id] = pdf.Position;
            Write(FormattableString.Invariant($"{id} 0 obj\n"));
        }
        void End() => Write("endobj\n");
        void StreamObject(int id, string entries, byte[] bytes)
        {
            Begin(id);
            Write(FormattableString.Invariant($"<< {entries} /Length {bytes.Length} >>\nstream\n"));
            pdf.Write(bytes);
            Write("\nendstream\n");
            End();
        }

        Write("%PDF-1.4\n");
        Begin(1);
        Write("<< /Type /Catalog /Pages 2 0 R /ViewerPreferences << /PrintScaling /None >> >>\n");
        End();
        Begin(2);
        Write("<< /Type /Pages /Kids [3 0 R 6 0 R] /Count 2 >>\n");
        End();

        void AddSide(int page, byte[] pixels)
        {
            var image = page + 1;
            var contents = page + 2;
            Begin(page);
            Write(FormattableString.Invariant($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {pageWidth} {pageHeight}] /Resources << /XObject << /Card {image} 0 R >> >> /Contents {contents} 0 R >>\n"));
            End();
            StreamObject(image, FormattableString.Invariant($"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode"), CompressPixels(pixels, width, height));
            StreamObject(contents, "", Encoding.ASCII.GetBytes($"q\n{pageWidth} 0 0 {pageHeight} 0 0 cm\n/Card Do\nQ\n"));
        }

        AddSide(3, frontBgra);
        AddSide(6, backBgra);
        var start = pdf.Position;
        Write("xref\n0 9\n0000000000 65535 f \n");
        for (var i = 1; i < offsets.Length; i++)
            Write(offsets[i].ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write(FormattableString.Invariant($"trailer\n<< /Size 9 /Root 1 0 R >>\nstartxref\n{start}\n%%EOF\n"));
        return pdf.ToArray();
    }

    private static byte[] CompressPixels(byte[] bgra, int width, int height)
    {
        if (bgra.Length != width * height * 4)
            throw new ArgumentException("Expected a single opaque CR80 BGRA raster.", nameof(bgra));

        var row = new byte[width * 3];
        using var buffer = new MemoryStream();
        using (var zip = new ZLibStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var source = (y * width + x) * 4;
                    var dest = x * 3;
                    row[dest] = bgra[source + 2];
                    row[dest + 1] = bgra[source + 1];
                    row[dest + 2] = bgra[source];
                }

                zip.Write(row);
            }
        }
        return buffer.ToArray();
    }
}
