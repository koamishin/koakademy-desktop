using System.Globalization;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Documents;

internal static class DocumentReminderRecipients
{
    internal static List<int> ForVisibleRows(IEnumerable<StudentDocumentMatrixRowDto> rows, string documentKey)
    {
        var recipients = new List<int>();
        var seen = new HashSet<int>();

        foreach (var row in rows)
        {
            if (!int.TryParse(row.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            {
                continue;
            }

            if (row.Slots?.Any(slot =>
                string.Equals(slot.Key, documentKey, StringComparison.OrdinalIgnoreCase)
                && slot.Required
                && !slot.IsCompliant
                && (string.Equals(slot.Status, "missing", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(slot.Status, "rejected", StringComparison.OrdinalIgnoreCase))) == true
                && seen.Add(id))
            {
                recipients.Add(id);
            }
        }

        return recipients;
    }
}
