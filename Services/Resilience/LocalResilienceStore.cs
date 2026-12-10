using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Security;

namespace KoAkademyDesktop.Services.Resilience;

public sealed record DraftSubjectEntry(
    int SubjectId,
    int? ClassId,
    bool IsModular = false,
    bool ExcludeFromTuition = false,
    int? EnrolledLectureUnits = null,
    int? EnrolledLaboratoryUnits = null,
    double? LectureFeeOverride = null,
    double? LaboratoryFeeOverride = null);

public sealed record DraftAdditionalFeeEntry(
    string FeeName,
    double Amount,
    bool IsSeparateTransaction = false);

public sealed record EnrollmentDraftRecord(
    DateTimeOffset SavedAtUtc,
    string ServerProfileId,
    int? SchoolId,
    string StudentRecordId,
    string StudentDisplayName,
    string StudentIdNumber,
    string? CourseId,
    int AcademicYear,
    string? DiscountId,
    List<DraftSubjectEntry> SelectedSubjects,
    double? MiscFee,
    double? Downpayment,
    string? Remarks,
    bool OverrideWindow,
    bool OverrideHolds,
    string? OverrideHoldsReason,
    bool ForceOverload,
    bool OverrideConflicts,
    int Semester = 1,
    string? IntakeCategory = null,
    double CustomDiscountPercent = 0,
    List<DraftAdditionalFeeEntry>? AdditionalFees = null,
    double? ManualOverallTuition = null,
    int CurrentStep = 1);

public sealed record CacheSummaryInfo(
    int EntryCount,
    long TotalBytes,
    DateTimeOffset? LastUpdatedUtc);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DraftSubjectEntry))]
[JsonSerializable(typeof(DraftAdditionalFeeEntry))]
[JsonSerializable(typeof(EnrollmentDraftRecord))]
public sealed partial class ResilienceJsonContext : JsonSerializerContext;

/// <summary>
/// Atomic, zero-dependency, trim-safe local disk cache and enrollment draft recovery store.
/// </summary>
public sealed class LocalResilienceStore
{
    private readonly ServerProfileService _profileService;
    private readonly string _cacheRootDir;
    private readonly string _draftsRootDir;
    private readonly object _fileLock = new();

    public LocalResilienceStore(ServerProfileService profileService)
    {
        _profileService = profileService;
        var appRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder);
        _cacheRootDir = Path.Combine(appRoot, "Cache");
        _draftsRootDir = Path.Combine(appRoot, "Drafts");
    }

    private bool UseDpapi => _profileService.Preferences.EncryptLocalCacheWithDpapi;

    public async Task SaveCacheAsync<T>(string serverId, string key, T payload, JsonTypeInfo<T> typeInfo, bool requireEncryption = false)
    {
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        try
        {
            var serverDir = Path.Combine(_cacheRootDir, SanitizeSegment(serverId));
            Directory.CreateDirectory(serverDir);
            var targetPath = Path.Combine(serverDir, $"{SanitizeSegment(key)}.json");
            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";

            var json = JsonSerializer.Serialize(payload, typeInfo);
            var bytes = WindowsDpapiHelper.ProtectText(json, requireEncryption || UseDpapi);
            if (requireEncryption && !WindowsDpapiHelper.IsProtectedPayload(bytes)) return;
            await File.WriteAllBytesAsync(tempPath, bytes);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        catch
        {
            // Caching is strictly best-effort and must never break live operations.
        }
    }

    public void RemoveCache(string serverId, string key)
    {
        try
        {
            File.Delete(Path.Combine(_cacheRootDir, SanitizeSegment(serverId), $"{SanitizeSegment(key)}.json"));
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public async Task<(T? Value, DateTimeOffset? CachedAtUtc)> TryLoadCacheAsync<T>(
        string serverId,
        string key,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(key))
        {
            return (default, null);
        }

        try
        {
            var path = Path.Combine(_cacheRootDir, SanitizeSegment(serverId), $"{SanitizeSegment(key)}.json");
            if (!File.Exists(path))
            {
                return (default, null);
            }

            var updated = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            var rawBytes = await File.ReadAllBytesAsync(path, ct);
            var json = WindowsDpapiHelper.UnprotectText(rawBytes);
            if (string.IsNullOrWhiteSpace(json))
            {
                return (default, null);
            }
            var value = JsonSerializer.Deserialize(json, typeInfo);
            return (value, updated);
        }
        catch
        {
            return (default, null);
        }
    }

    public CacheSummaryInfo GetCacheSummary(string? serverId = null)
    {
        try
        {
            var targetDir = string.IsNullOrWhiteSpace(serverId)
                ? _cacheRootDir
                : Path.Combine(_cacheRootDir, SanitizeSegment(serverId));

            if (!Directory.Exists(targetDir))
            {
                return new CacheSummaryInfo(0, 0, null);
            }

            var files = Directory.GetFiles(targetDir, "*.json", SearchOption.AllDirectories);
            long totalBytes = 0;
            DateTimeOffset? latest = null;
            foreach (var file in files)
            {
                var fi = new FileInfo(file);
                totalBytes += fi.Length;
                var utc = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero);
                if (latest is null || utc > latest)
                {
                    latest = utc;
                }
            }

            return new CacheSummaryInfo(files.Length, totalBytes, latest);
        }
        catch
        {
            return new CacheSummaryInfo(0, 0, null);
        }
    }

    public void ClearCache(string? serverId = null)
    {
        try
        {
            var targetDir = string.IsNullOrWhiteSpace(serverId)
                ? _cacheRootDir
                : Path.Combine(_cacheRootDir, SanitizeSegment(serverId));

            if (Directory.Exists(targetDir))
            {
                Directory.Delete(targetDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    public void SaveEnrollmentDraft(EnrollmentDraftRecord draft)
    {
        lock (_fileLock)
        {
            try
            {
                Directory.CreateDirectory(_draftsRootDir);
                var path = GetDraftPath(draft.ServerProfileId, draft.SchoolId);
                var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
                var json = JsonSerializer.Serialize(draft, ResilienceJsonContext.Default.EnrollmentDraftRecord);
                var bytes = WindowsDpapiHelper.ProtectText(json, UseDpapi);
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    public EnrollmentDraftRecord? LoadEnrollmentDraft(string serverProfileId, int? schoolId)
    {
        lock (_fileLock)
        {
            try
            {
                var path = GetDraftPath(serverProfileId, schoolId);
                if (!File.Exists(path))
                {
                    return null;
                }

                var rawBytes = File.ReadAllBytes(path);
                var json = WindowsDpapiHelper.UnprotectText(rawBytes);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return null;
                }
                var draft = JsonSerializer.Deserialize(json, ResilienceJsonContext.Default.EnrollmentDraftRecord);
                if (draft is null)
                {
                    return null;
                }

                if (DateTimeOffset.UtcNow - draft.SavedAtUtc > TimeSpan.FromDays(7))
                {
                    ClearEnrollmentDraft(serverProfileId, schoolId);
                    return null;
                }

                return draft;
            }
            catch
            {
                return null;
            }
        }
    }

    public void ClearEnrollmentDraft(string serverProfileId, int? schoolId)
    {
        lock (_fileLock)
        {
            try
            {
                var path = GetDraftPath(serverProfileId, schoolId);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }

    private string GetDraftPath(string serverProfileId, int? schoolId)
    {
        var serverToken = SanitizeSegment(string.IsNullOrWhiteSpace(serverProfileId) ? "default" : serverProfileId);
        var schoolToken = schoolId?.ToString() ?? "0";
        return Path.Combine(_draftsRootDir, $"enrollment_{serverToken}_{schoolToken}.json");
    }

    private static string SanitizeSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        var result = sb.ToString();
        return result.Length == 0 ? "default" : (result.Length > 64 ? result[..64] : result);
    }
}
