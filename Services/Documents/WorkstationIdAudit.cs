using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Services.Security;

namespace KoAkademyDesktop.Services.Documents;

internal sealed record WorkstationIdAuditFrame(string Key, StudentIdAuditEvent Event);

[JsonSerializable(typeof(WorkstationIdAuditFrame))]
internal partial class WorkstationIdAuditJson : JsonSerializerContext { }

internal sealed class WorkstationIdAudit
{
    private readonly string _folder, _key;
    private const int MaxFrame = 16 * 1024;

    internal WorkstationIdAudit(string scope, string recordId, string? testRoot = null)
    {
        if (string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(recordId))
            throw new ArgumentException("Student and school scope are required.");
        _key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{scope.Length}:{scope}:{recordId.Length}:{recordId}:id-audit-v1"))));
        var root = testRoot ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder, "IdMaker", "WorkstationAudit");
        if (!Path.IsPathFullyQualified(root)) throw new IOException("Workstation audit storage is unavailable.");
        _folder = Path.Combine(root, _key);
    }

    internal async Task AppendAsync(StudentIdAuditEvent entry)
    {
        if (entry.OperationId == Guid.Empty || string.IsNullOrWhiteSpace(entry.EventType) ||
            entry.EventType.Length > 40 || entry.OccurredAt == default) throw new InvalidDataException("Invalid audit event.");
        Directory.CreateDirectory(_folder);
        var filename = Path.Combine(_folder, entry.OperationId.ToString("N") + ".event");
        if (File.Exists(filename)) return;
        var raw = JsonSerializer.Serialize(new WorkstationIdAuditFrame(_key, entry), WorkstationIdAuditJson.Default.WorkstationIdAuditFrame);
        var cipher = WindowsDpapiHelper.ProtectText(raw, encrypt: true);
        if (!WindowsDpapiHelper.IsProtectedPayload(cipher) || cipher.Length > MaxFrame)
            throw new IOException("Cannot encrypt the workstation history.");
        var temp = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, cipher);
            File.Move(temp, filename, overwrite: false);
        }
        catch (IOException) when (File.Exists(filename)) { }
        finally { File.Delete(temp); }
    }

    internal async Task<IReadOnlyList<StudentIdAuditEvent>> ReadRecentAsync(int count = 50)
    {
        if (!Directory.Exists(_folder)) return [];
        var result = new List<StudentIdAuditEvent>();
        foreach (var file in new DirectoryInfo(_folder).EnumerateFiles("*.event").OrderByDescending(f => f.LastWriteTimeUtc)
            .Take(Math.Clamp(count, 1, 100)))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out var id) ||
                file.Length is <= 0 or > MaxFrame) continue;
            var bytes = await File.ReadAllBytesAsync(file.FullName);
            if (!WindowsDpapiHelper.IsProtectedPayload(bytes)) continue;
            var data = WindowsDpapiHelper.UnprotectText(bytes);
            if (data is null) continue;
            try
            {
                var frame = JsonSerializer.Deserialize(data, WorkstationIdAuditJson.Default.WorkstationIdAuditFrame);
                if (frame?.Key == _key && frame.Event?.OperationId == id) result.Add(frame.Event);
            }
            catch (JsonException) { }
        }
        return result.OrderByDescending(x => x.OccurredAt).ToList();
    }
}
