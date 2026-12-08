using System.Globalization;
using System.Text;

namespace KoAkademyDesktop.Services.Finance;

public sealed record ShiftReceiptEntry(
    DateTimeOffset Timestamp,
    string ReceiptNumber,
    string StudentName,
    string StudentId,
    string PaymentMethod,
    double Amount,
    string? ReferenceNumber);

/// <summary>
/// Tracks counter shift collections for the active workstation session and builds
/// formatted X-Reading / Shift Reconciliation summaries for display and thermal printing.
/// </summary>
public sealed class CashierShiftService
{
    private readonly List<ShiftReceiptEntry> _entries = [];
    private readonly object _lock = new();

    public DateTimeOffset ShiftStartedAt { get; private set; } = DateTimeOffset.Now;

    public event EventHandler? ShiftUpdated;

    public IReadOnlyList<ShiftReceiptEntry> Entries
    {
        get
        {
            lock (_lock)
            {
                return _entries.ToList();
            }
        }
    }

    public int TransactionCount
    {
        get
        {
            lock (_lock) { return _entries.Count; }
        }
    }

    public double CashTotal
    {
        get
        {
            lock (_lock)
            {
                return _entries
                    .Where(e => string.Equals(e.PaymentMethod, "Cash", StringComparison.OrdinalIgnoreCase))
                    .Sum(e => e.Amount);
            }
        }
    }

    public double DigitalTotal
    {
        get
        {
            lock (_lock)
            {
                return _entries
                    .Where(e => e.PaymentMethod.Equals("GCash", StringComparison.OrdinalIgnoreCase)
                        || e.PaymentMethod.Equals("Maya", StringComparison.OrdinalIgnoreCase)
                        || e.PaymentMethod.Equals("Online Payment", StringComparison.OrdinalIgnoreCase))
                    .Sum(e => e.Amount);
            }
        }
    }

    public double BankCheckCardTotal
    {
        get
        {
            lock (_lock)
            {
                return _entries
                    .Where(e => !e.PaymentMethod.Equals("Cash", StringComparison.OrdinalIgnoreCase)
                        && !e.PaymentMethod.Equals("GCash", StringComparison.OrdinalIgnoreCase)
                        && !e.PaymentMethod.Equals("Maya", StringComparison.OrdinalIgnoreCase)
                        && !e.PaymentMethod.Equals("Online Payment", StringComparison.OrdinalIgnoreCase))
                    .Sum(e => e.Amount);
            }
        }
    }

    public double GrandTotal
    {
        get
        {
            lock (_lock) { return _entries.Sum(e => e.Amount); }
        }
    }

    public void RecordTransaction(
        string receiptNumber,
        string studentName,
        string studentId,
        string paymentMethod,
        double amount,
        string? referenceNumber = null)
    {
        lock (_lock)
        {
            _entries.Insert(0, new ShiftReceiptEntry(
                DateTimeOffset.Now,
                receiptNumber,
                studentName,
                studentId,
                paymentMethod,
                amount,
                referenceNumber));
        }

        ShiftUpdated?.Invoke(this, EventArgs.Empty);
    }

    public void ResetShift()
    {
        lock (_lock)
        {
            _entries.Clear();
            ShiftStartedAt = DateTimeOffset.Now;
        }

        ShiftUpdated?.Invoke(this, EventArgs.Empty);
    }

    public string BuildXReadingText(string institutionName, string cashierName, string termLabel, int paperWidthMm = 80)
    {
        var cols = paperWidthMm <= 60 ? 32 : 48;
        var rule = new string('-', cols);
        var doubleRule = new string('=', cols);
        var snapshot = Entries;
        var byMethod = snapshot
            .GroupBy(e => e.PaymentMethod, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.Amount))
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine(institutionName.ToUpperInvariant());
        sb.AppendLine("CASHIER SHIFT X-READING");
        sb.AppendLine(doubleRule);
        sb.AppendLine($"Workstation : {Environment.MachineName}");
        sb.AppendLine($"Operator    : {cashierName}");
        sb.AppendLine($"Term        : {termLabel}");
        sb.AppendLine($"Shift Start : {ShiftStartedAt.ToLocalTime():yyyy-MM-dd h:mm tt}");
        sb.AppendLine($"Printed At  : {DateTimeOffset.Now:yyyy-MM-dd h:mm tt}");
        sb.AppendLine(rule);
        sb.AppendLine($"Transactions: {snapshot.Count}");
        if (snapshot.Count > 0)
        {
            sb.AppendLine($"First OR    : {snapshot[^1].ReceiptNumber}");
            sb.AppendLine($"Last OR     : {snapshot[0].ReceiptNumber}");
        }

        sb.AppendLine(rule);
        sb.AppendLine("COLLECTION BY METHOD");
        if (byMethod.Count == 0)
        {
            sb.AppendLine("  (No counter receipts posted yet)");
        }
        else
        {
            foreach (var grp in byMethod)
            {
                var total = grp.Sum(x => x.Amount).ToString("N2", CultureInfo.InvariantCulture);
                sb.AppendLine($"  {grp.Key,-18} ({grp.Count(),2}) PHP {total,12}");
            }
        }

        sb.AppendLine(doubleRule);
        sb.AppendLine($"CASH IN DRAWER : PHP {CashTotal.ToString("N2", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"NON-CASH TOTAL : PHP {(DigitalTotal + BankCheckCardTotal).ToString("N2", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"GRAND TOTAL    : PHP {GrandTotal.ToString("N2", CultureInfo.InvariantCulture)}");
        sb.AppendLine(doubleRule);
        sb.AppendLine("Prepared by: _______________________");
        sb.AppendLine("Verified by: _______________________");
        return sb.ToString();
    }
}
