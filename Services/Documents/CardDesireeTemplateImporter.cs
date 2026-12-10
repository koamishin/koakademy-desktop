using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Documents;

/// <summary>
/// Data-only importer for the HiTi CardDesiree CS v9 MDS family. Reads known layer names,
/// bounds and styles, and the separately tagged background. Never renders thumbnails or
/// decodes record-bound pictures and signatures. Unknown layouts fail closed.
/// </summary>
internal static class CardDesireeTemplateImporter
{
    private static ReadOnlySpan<byte> DocumentHeader => [0x20, 0, 0, 0, 2, 0, 0, 0, 0x48, 0x69, 0x54, 0x69, 9, 0, 0, 0];
    private static ReadOnlySpan<byte> SideHeader => [0x20, 0, 0, 0, 0, 0, 0, 1, 0x48, 0x69, 0x54, 0x69, 1, 1, 0, 0,
        0x3f, 0, 0, 0, 0x64, 0, 0, 0, 0x70, 0x4b, 0, 0];
    private static ReadOnlySpan<byte> ImageHeader => [0xbb, 0xe0, 4, 0, 0, 0, 1, 0, 0, 0, 0xbb, 0xe1, 12, 0, 0, 0];
    private static ReadOnlySpan<byte> TextMarker => [0xdd, 0, 0, 7, 0xdd, 1, 0, 0, 0];
    private static ReadOnlySpan<byte> StyleMarker => [0xdd, 3, 0, 0, 0, 0x52];

    internal static (IdCardTemplate Template, IReadOnlyList<string> Warnings) Import(byte[] input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length > IdCardTemplate.MaxTemplateBytes)
            throw new InvalidDataException("This CardDesiree template exceeds 20 MB.");
        if (!input.AsSpan().StartsWith(DocumentHeader))
            throw new NotSupportedException("This file is not a supported HiTi CardDesiree CS v9 MDS design.");

        // Each layout starts with its own 63 x 100 thumbnail block. Skip thumbnail pixels.
        int frontStart = Find(input, SideHeader, 28, input.Length);
        int backStart = frontStart < 0 ? -1 : Find(input, SideHeader, frontStart + 32 + 19_312, input.Length);
        if (frontStart < 0 || backStart < 0)
            throw new NotSupportedException("This MDS does not contain the expected front and back card layouts.");
        frontStart += 32 + 19_312;
        var backData = backStart + 32 + 19_312;
        if (frontStart >= backStart || backData >= input.Length)
            throw new InvalidDataException("The MDS layout is truncated.");

        var front = input.AsSpan(frontStart, backStart - frontStart);
        var back = input.AsSpan(backData);
        var bg = ReadBackground(front);
        bool portrait = bg.Width < bg.Height;
        if (Math.Max(bg.Width, bg.Height) / (double)Math.Min(bg.Width, bg.Height) is < 1.50 or > 1.69)
            throw new NotSupportedException("This MDS background does not use the expected CR80 card proportions.");
        var basis = new Basis(bg.Width, bg.Height, portrait);

        var template = new IdCardTemplate { Portrait = portrait };
        template.Front.Add(new IdCardLayer
        {
            Kind = "background", Title = "CardDesiree background", Width = basis.CardWidth, Height = basis.CardHeight,
            Locked = true, Artwork = bg.Png,
        });

        // Layer names are exact known roles. Never resolve stored asset paths, database
        // references, or literal values for these fields.
        AddKnown(front, basis, template.Front, "student_picture", "photo", "Student photo", image: true);
        AddKnown(front, basis, template.Front, "student_signature", "signature", "Student signature", image: true);
        AddKnown(front, basis, template.Front, "student_number", "number", "Student number");
        AddKnown(front, basis, template.Front, "student_name", "name", "Student name");
        AddKnown(front, basis, template.Front, "student_course", "program", "Program or grade");
        AddKnown(front, basis, template.Front, "school_year", "year", "School year");

        if (!new[] { "photo", "name", "number" }.All(kind => template.Front.Any(layer => layer.Kind == kind)))
            throw new NotSupportedException("The expected photo, student name, or student number layers could not be identified.");

        // Preserve only two explicitly identified institutional policy blocks. Never carry
        // back-side record values (date of birth, emergency contacts, student ID, etc.).
        AddPolicy(back, basis, template.Back, "Resin Rules1", "School rules");
        AddPolicy(back, basis, template.Back, "Resin Rules2", "Card use and return");
        AddKnown(back, basis, template.Back, "Contact person", "text", "Emergency contact name (blank)", forceBlank: true);
        AddKnown(back, basis, template.Back, "Contact#", "text", "Emergency contact number (blank)", forceBlank: true);
        AddKnown(back, basis, template.Back, "birthdate", "text", "Birth date (blank)", forceBlank: true);
        AddHeading(back, basis, template.Back, "Resin1 Text10", "Birth date heading", "BIRTH DATE");
        AddHeading(back, basis, template.Back, "Resin1 Text8", "Emergency contact heading", "IN CASE OF EMERGENCY, CONTACT:");
        if (!template.Back.Any(l => l.Kind == "text" && !string.IsNullOrWhiteSpace(l.Text)))
        {
            template.Back.Add(new IdCardLayer { Kind = "return", Title = "Return information", X = 18, Y = 104,
                Width = basis.CardWidth - 36, Height = 120, FontSize = 15 });
        }

        template.Validate();
        return (template, (string[])
        [
            "Check both sides before printing. Fonts, outlines, and unsupported legacy layers may differ.",
            "Student values, photos, signatures, and database connections were not copied. Re-enter any required back-side fields.",
        ]);
    }

    private readonly record struct Basis(int Width, int Height, bool Portrait)
    {
        internal double CardWidth => Portrait ? 270 : 428;
        internal double CardHeight => Portrait ? 428 : 270;
        internal double ScaleX => CardWidth / Width;
        internal double ScaleY => CardHeight / Height;
    }

    private static (int Width, int Height, byte[] Png) ReadBackground(ReadOnlySpan<byte> side)
    {
        if (!TryFindLabel(side, "background", out var label, ignoreCase: true) || label < 58 ||
            !TryFindData(side, label + 11, 128, ImageHeader, out var pos))
            throw new NotSupportedException("No supported, separately named blank Background layer was found.");

        // Require an image layer and exact offsets used by this MDS family; accepting a
        // first embedded image/thumbnail would accidentally include a record picture.
        if (U16(side, label - 58) != 10 || I32(side, label - 44) != I32(side, pos + 16) ||
            I32(side, label - 40) != I32(side, pos + 20) || pos != label + 105)
            throw new NotSupportedException("The MDS Background uses an unsupported encoding.");
        if (pos < 6 || side.Length - pos < 30 || !side.Slice(pos + 24, 6).SequenceEqual(new byte[] { 3, 0, 1, 0, 0xbb, 0xef }))
            throw new InvalidDataException("Invalid MDS background header.");

        int width = I32(side, pos + 16), height = I32(side, pos + 20);
        if (width < 32 || height < 32 || (long)width * height > 900_000)
            throw new InvalidDataException("The MDS background dimensions exceed the supported range.");
        int length = I32(side, pos - 6);
        int end = pos - 6;
        if (length < 36 || length > side.Length - end)
            throw new InvalidDataException("The MDS background is truncated.");

        var planes = Unpack(side.Slice(pos + 30, length - 36), checked(width * height * 3));
        return (width, height, EncodePng(planes, width, height));
    }

    private static byte[] Unpack(ReadOnlySpan<byte> packed, int exactSize)
    {
        var output = new byte[exactSize];
        int src = 0, dst = 0;
        while (src < packed.Length)
        {
            int code = packed[src++];
            if (code == 128) continue; // PackBits no-op.
            int count = code < 128 ? 1 + code : 257 - code;
            if (count > output.Length - dst || (code < 128 ? count : 1) > packed.Length - src)
                throw new InvalidDataException("Malformed MDS background raster.");
            if (code < 128)
            {
                packed.Slice(src, count).CopyTo(output.AsSpan(dst, count));
                src += count;
            }
            else output.AsSpan(dst, count).Fill(packed[src++]);
            dst += count;
        }
        if (dst != exactSize) throw new InvalidDataException("Incomplete MDS background raster.");
        return output;
    }

    private static byte[] EncodePng(byte[] planarBgr, int width, int height)
    {
        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
        {
            int plane = width * height;
            var row = new byte[1 + width * 3]; // PNG filter 0.
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int at = y * width + x, dst = 1 + x * 3;
                    row[dst] = planarBgr[2 * plane + at];
                    row[dst + 1] = planarBgr[plane + at];
                    row[dst + 2] = planarBgr[at];
                }
                z.Write(row);
            }
        }

        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8; header[9] = 2;
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, idat.GetBuffer().AsSpan(0, (int)idat.Length));
        WriteChunk(png, "IEND"u8, []);
        if (png.Length > IdCardTemplate.MaxArtworkBytes) throw new InvalidDataException("The converted background exceeds 3 MB.");
        return png.ToArray();
    }

    private static void WriteChunk(Stream target, ReadOnlySpan<byte> name, ReadOnlySpan<byte> data)
    {
        Span<byte> value = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(value, data.Length);
        target.Write(value); target.Write(name); target.Write(data);
        uint crc = uint.MaxValue;
        foreach (var c in name) crc = NextCrc(crc, c);
        foreach (var c in data) crc = NextCrc(crc, c);
        BinaryPrimitives.WriteUInt32BigEndian(value, ~crc);
        target.Write(value);
    }

    private static uint NextCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int b = 0; b < 8; b++) crc = (crc & 1) == 0 ? crc >> 1 : (crc >> 1) ^ 0xedb88320;
        return crc;
    }

    private static void AddKnown(ReadOnlySpan<byte> side, Basis basis, List<IdCardLayer> target, string legacyName,
        string kind, string title, bool image = false, bool forceBlank = false)
    {
        if (!TryFindLabel(side, legacyName, out int label)) return;
        int boundOffset = legacyName == "student_signature" ? -140 : -44;
        if (!TryBounds(side, label + boundOffset, basis, out var layer)) return;
        if (image)
        {
            if (!TryFindData(side, label + legacyName.Length + 1, 128, ImageHeader, out _)) return;
        }
        else
        {
            if (!TryFindData(side, label + legacyName.Length + 1, 20, TextMarker, out int text)) return;
            ApplyStyle(side, text, basis, layer);
        }
        layer.Kind = kind;
        layer.Title = title;
        layer.Text = "";
        layer.Center = !forceBlank;
        layer.Locked = false;
        target.Add(layer);
    }

    private static void AddHeading(ReadOnlySpan<byte> side, Basis basis, List<IdCardLayer> target,
        string legacyName, string title, string fixedText)
    {
        if (!TryFindLabel(side, legacyName, out var label) ||
            !TryBounds(side, label - 44, basis, out var layer) ||
            !TryFindData(side, label + legacyName.Length + 1, 20, TextMarker, out int text)) return;
        ApplyStyle(side, text, basis, layer);
        layer.Kind = "text";
        layer.Title = title;
        layer.Text = fixedText;
        target.Add(layer);
    }

    private static void AddPolicy(ReadOnlySpan<byte> side, Basis basis, List<IdCardLayer> target, string legacyName, string title)
    {
        if (!TryFindLabel(side, legacyName, out var label) ||
            !TryBounds(side, label - 44, basis, out var layer) ||
            !TryFindData(side, label + legacyName.Length + 1, 20, TextMarker, out var text) ||
            side.Length - text < 14) return;
        var count = side[text + 13]; // MFC's short UTF-16 string count.
        if (count is < 8 or > 240 || side.Length - text - 14 < 2 * count) return;
        var literal = Encoding.Unicode.GetString(side.Slice(text + 14, 2 * count)).Replace("\r\n", "\n").Trim();
        if (literal.Length < 8 || literal.Any(ch => char.IsControl(ch) && ch is not ('\r' or '\n' or '\t')) ||
            literal.Contains('@') || literal.Contains('\ufffd') ||
            !new[] { "school", "college", "student" }.Any(word => literal.Contains(word, StringComparison.OrdinalIgnoreCase)))
            return;
        // A policy block should not contain phone numbers or long numeric identifiers.
        int digits = 0;
        foreach (char ch in literal)
        {
            if (char.IsDigit(ch))
            {
                if (++digits >= 5) return;
            }
            else if (ch is not (' ' or '-' or '(' or ')')) digits = 0;
        }
        ApplyStyle(side, text, basis, layer);
        layer.Kind = "text";
        layer.Title = title;
        layer.Text = literal;
        layer.Color = "#111827";
        layer.Bold = false;
        target.Add(layer);
    }

    private static void ApplyStyle(ReadOnlySpan<byte> side, int text, Basis basis, IdCardLayer layer)
    {
        if (!TryFindData(side, text + TextMarker.Length, 620, StyleMarker, out var offset) || side.Length - offset < 88) return;
        var style = side[(offset + StyleMarker.Length)..];
        var height = I32(style, 0);
        if (height is >= -512 and <= -8)
            layer.FontSize = Math.Clamp(Math.Min(-height * basis.ScaleY, layer.Height / 1.18), 8, 72);
        layer.Bold = I32(style, 16) >= 600;
        layer.Color = $"#{style[65]:X2}{style[66]:X2}{style[67]:X2}";
    }

    private static bool TryBounds(ReadOnlySpan<byte> side, int at, Basis basis, out IdCardLayer layer)
    {
        layer = new IdCardLayer();
        if (at < 0 || side.Length - at < 16) return false;
        int width = I32(side, at), height = I32(side, at + 4);
        int cx = I32(side, at + 8), cy = I32(side, at + 12);
        if (width is < 1 or > 4_096 || height is < 1 or > 4_096 ||
            cx < -basis.Width || cx > 2 * basis.Width || cy < -basis.Height || cy > 2 * basis.Height)
            return false;
        double x1 = (cx - width / 2.0) * basis.ScaleX, x2 = (cx + width / 2.0) * basis.ScaleX;
        double y1 = (cy - height / 2.0) * basis.ScaleY, y2 = (cy + height / 2.0) * basis.ScaleY;
        if (x2 <= 0 || x1 >= basis.CardWidth || y2 <= 0 || y1 >= basis.CardHeight) return false;
        layer.X = Math.Clamp(x1, 0, basis.CardWidth - 12);
        layer.Y = Math.Clamp(y1, 0, basis.CardHeight - 12);
        layer.Width = Math.Clamp(x2 - layer.X, 12, basis.CardWidth - layer.X);
        layer.Height = Math.Clamp(y2 - layer.Y, 12, basis.CardHeight - layer.Y);
        layer.FontSize = Math.Clamp(layer.Height * 0.64, 8, 26);
        return true;
    }

    private static bool TryFindLabel(ReadOnlySpan<byte> side, string name, out int offset, bool ignoreCase = false)
    {
        byte[] key = Encoding.ASCII.GetBytes(name + '\0');
        offset = side.IndexOf(key);
        if (offset >= 0 || !ignoreCase) return offset >= 0;
        key[0] = (byte)char.ToUpperInvariant((char)key[0]);
        offset = side.IndexOf(key);
        return offset >= 0;
    }

    private static bool TryFindData(ReadOnlySpan<byte> input, int start, int limit, ReadOnlySpan<byte> signature, out int offset)
    {
        offset = -1;
        if (start < 0 || start >= input.Length) return false;
        var n = input.Slice(start, Math.Min(limit, input.Length - start)).IndexOf(signature);
        if (n < 0) return false;
        offset = start + n;
        return true;
    }

    private static int Find(byte[] input, ReadOnlySpan<byte> needle, int from, int to)
    {
        if (from < 0 || to > input.Length || from >= to) return -1;
        int at = input.AsSpan(from, to - from).IndexOf(needle);
        return at < 0 ? -1 : from + at;
    }

    private static int I32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
    private static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
}
