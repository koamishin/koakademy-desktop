using System.Text;

namespace KoAkademyDesktop.Services.Documents;

/// <summary>
/// Pure, console-testable filename and file-type helpers used by <see cref="DesktopFilePickerService"/>.
/// </summary>
public static class DesktopFileSaveHelper
{
    public static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    public static (string Label, string Extension) InferFileType(string? fileName, string? explicitExtension = null)
    {
        var ext = NormalizeExtension(explicitExtension);
        if (string.IsNullOrEmpty(ext) && !string.IsNullOrWhiteSpace(fileName))
        {
            ext = NormalizeExtension(Path.GetExtension(fileName.Trim().Trim('"')));
        }

        if (string.IsNullOrEmpty(ext))
        {
            ext = ".xlsx";
        }

        var label = ext switch
        {
            ".xlsx" => "Excel Workbook",
            ".xls" => "Excel 97-2003 Workbook",
            ".csv" => "CSV (Comma delimited)",
            ".tsv" => "Tab-Separated Values",
            ".pdf" => "PDF Document",
            ".zip" => "ZIP Archive",
            ".json" => "JSON File",
            ".png" => "PNG Image",
            ".jpg" or ".jpeg" => "JPEG Image",
            ".txt" => "Text Document",
            _ => $"{ext.TrimStart('.').ToUpperInvariant()} File",
        };

        return (label, ext);
    }

    public static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return string.Empty;
        }

        var trimmed = extension.Trim().Trim('"');
        if (!trimmed.StartsWith('.'))
        {
            trimmed = "." + trimmed;
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new StringBuilder(trimmed.Length);
        cleaned.Append('.');
        for (var i = 1; i < trimmed.Length; i++)
        {
            var ch = trimmed[i];
            if (char.IsLetterOrDigit(ch) && !invalid.Contains(ch))
            {
                cleaned.Append(char.ToLowerInvariant(ch));
            }
        }

        return cleaned.Length > 1 ? cleaned.ToString() : string.Empty;
    }

    /// <summary>
    /// Sanitizes a suggested filename for FileSavePicker, stripping any trailing duplicate
    /// extension so Windows File Explorer does not produce names like "Roster.xlsx.xlsx".
    /// </summary>
    public static string PrepareSuggestedFileName(string? rawName, string extension, string fallbackBase = "KoAkademy_Export")
    {
        var normalizedExt = NormalizeExtension(extension);
        var candidate = (rawName ?? string.Empty).Trim().Trim('"');

        if (!string.IsNullOrEmpty(normalizedExt)
            && candidate.EndsWith(normalizedExt, StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[..^normalizedExt.Length];
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(candidate.Length);
        foreach (var ch in candidate)
        {
            if (ch < 0x20 || invalid.Contains(ch))
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = fallbackBase;
        }

        if (cleaned.Length > 140)
        {
            cleaned = cleaned[..140].TrimEnd('.', ' ');
        }

        return string.IsNullOrWhiteSpace(cleaned) ? fallbackBase : cleaned;
    }

    public static string EnsureExtension(string path, string extension)
    {
        var normalizedExt = NormalizeExtension(extension);
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(normalizedExt))
        {
            return path;
        }

        var currentExt = Path.GetExtension(path);
        return string.IsNullOrWhiteSpace(currentExt) ? path + normalizedExt : path;
    }
}
