using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Security;

namespace KoAkademyDesktop.Services.Resilience;

public sealed record WorkstationActivityEntry(
    string Id,
    DateTimeOffset Timestamp,
    string Category, // "print_receipt" | "print_pdf" | "payment" | "download" | "scan" | "ocr" | "enrollment"
    string Title,
    string Subtitle,
    string? PrinterName = null,
    string? FilePath = null,
    string? RouteTag = null,
    ReceiptPrintPayload? ReceiptPayload = null);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(WorkstationActivityEntry))]
[JsonSerializable(typeof(List<WorkstationActivityEntry>))]
[JsonSerializable(typeof(ReceiptPrintPayload))]
[JsonSerializable(typeof(ReceiptLineItem))]
public sealed partial class ActivityLogJsonContext : JsonSerializerContext;

/// <summary>
/// Persists "Today on This PC" workstation actions (printed receipts with 1-click reprint,
/// printed PDFs, cashier payments, downloaded files, QR scans, OCR extractions, and enrollments).
/// </summary>
public sealed class WorkstationActivityService
{
    private const int MaxEntriesPerDay = 100;

    private readonly ServerProfileService _profileService;
    private readonly string _activityDir;
    private readonly List<WorkstationActivityEntry> _entries = [];
    private readonly object _sync = new();
    private string _loadedDateKey;

    public WorkstationActivityService(ServerProfileService profileService)
    {
        _profileService = profileService;
        _activityDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder,
            "Activity");
        _loadedDateKey = GetTodayKey();
        LoadTodayFromDisk();
        PruneOldFiles();
    }

    public event EventHandler? ActivityChanged;

    public IReadOnlyList<WorkstationActivityEntry> TodayEntries
    {
        get
        {
            lock (_sync)
            {
                EnsureCurrentDayLoadedLocked();
                return _entries.ToList();
            }
        }
    }

    public void Record(
        string category,
        string title,
        string subtitle,
        string? printerName = null,
        string? filePath = null,
        string? routeTag = null,
        ReceiptPrintPayload? receiptPayload = null)
    {
        var entry = new WorkstationActivityEntry(
            Id: Guid.NewGuid().ToString("N")[..12],
            Timestamp: DateTimeOffset.Now,
            Category: category,
            Title: title,
            Subtitle: subtitle,
            PrinterName: printerName,
            FilePath: filePath,
            RouteTag: routeTag,
            ReceiptPayload: receiptPayload);

        lock (_sync)
        {
            EnsureCurrentDayLoadedLocked();
            _entries.Insert(0, entry);
            if (_entries.Count > MaxEntriesPerDay)
            {
                _entries.RemoveRange(MaxEntriesPerDay, _entries.Count - MaxEntriesPerDay);
            }
            SaveTodayLocked();
        }

        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    public void ClearToday()
    {
        lock (_sync)
        {
            _entries.Clear();
            var path = GetDateFilePath(GetTodayKey());
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        ActivityChanged?.Invoke(this, EventArgs.Empty);
    }

    public string BuildTodayCsv()
    {
        var snapshot = TodayEntries;
        var sb = new StringBuilder();
        sb.AppendLine("Timestamp,Category,Title,Subtitle,Printer,FilePath");
        foreach (var e in snapshot)
        {
            sb.Append(Csv(e.Timestamp.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture))).Append(',');
            sb.Append(Csv(e.Category)).Append(',');
            sb.Append(Csv(e.Title)).Append(',');
            sb.Append(Csv(e.Subtitle)).Append(',');
            sb.Append(Csv(e.PrinterName ?? string.Empty)).Append(',');
            sb.AppendLine(Csv(e.FilePath ?? string.Empty));
        }

        return sb.ToString();
    }

    public async Task<string> ExportTodayCsvAsync()
    {
        var csv = BuildTodayCsv();
        var downloads = DesktopDocumentService.GetDownloadsDirectory();
        var fileName = $"KoAkademy_Activity_{DateTime.Now:yyyy-MM-dd_HHmm}.csv";
        var fullPath = Path.Combine(downloads, fileName);
        await File.WriteAllTextAsync(fullPath, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return fullPath;
    }

    private void EnsureCurrentDayLoadedLocked()
    {
        var today = GetTodayKey();
        if (!string.Equals(_loadedDateKey, today, StringComparison.Ordinal))
        {
            _loadedDateKey = today;
            _entries.Clear();
            LoadTodayFromDiskLocked();
        }
    }

    private void LoadTodayFromDisk()
    {
        lock (_sync)
        {
            LoadTodayFromDiskLocked();
        }
    }

    private void LoadTodayFromDiskLocked()
    {
        try
        {
            var path = GetDateFilePath(_loadedDateKey);
            if (!File.Exists(path))
            {
                return;
            }

            var rawBytes = File.ReadAllBytes(path);
            var json = WindowsDpapiHelper.UnprotectText(rawBytes);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }
            var parsed = JsonSerializer.Deserialize(json, ActivityLogJsonContext.Default.ListWorkstationActivityEntry);
            if (parsed is not null)
            {
                _entries.Clear();
                _entries.AddRange(parsed.Take(MaxEntriesPerDay));
            }
        }
        catch
        {
        }
    }

    private void SaveTodayLocked()
    {
        try
        {
            Directory.CreateDirectory(_activityDir);
            var path = GetDateFilePath(_loadedDateKey);
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(_entries, ActivityLogJsonContext.Default.ListWorkstationActivityEntry);
            var bytes = WindowsDpapiHelper.ProtectText(json, _profileService.Preferences.EncryptLocalCacheWithDpapi);
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
        }
    }

    private void PruneOldFiles()
    {
        try
        {
            if (!Directory.Exists(_activityDir))
            {
                return;
            }

            var cutoff = DateTime.UtcNow.AddDays(-7);
            foreach (var file in Directory.GetFiles(_activityDir, "activity_*.json"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    private string GetDateFilePath(string dateKey) =>
        Path.Combine(_activityDir, $"activity_{dateKey}.json");

    private static string GetTodayKey() =>
        DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Csv(string value)
    {
        var escaped = value.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }
}
