using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Security;

namespace KoAkademyDesktop.Services.Resilience;

public sealed record StudentProfileFieldChange(
    [property: JsonPropertyName("before")] string? Before,
    [property: JsonPropertyName("after")] string? After);

public sealed record StudentProfileSyncRequest(
    [property: JsonPropertyName("operation_id")] Guid OperationId,
    [property: JsonPropertyName("school_id")] int SchoolId,
    [property: JsonPropertyName("changes")] Dictionary<string, StudentProfileFieldChange> Changes);

public sealed record PendingStudentProfileEdit(
    string StudentId,
    string StudentName,
    StudentProfileSyncRequest Request,
    DateTimeOffset SavedAt,
    string? ReviewMessage = null,
    Dictionary<string, string?>? Current = null);

internal sealed record StudentProfileSyncResponse(
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("current")] Dictionary<string, string?>? Current);

[JsonSerializable(typeof(PendingStudentProfileEdit))]
[JsonSerializable(typeof(StudentProfileSyncRequest))]
[JsonSerializable(typeof(StudentProfileSyncResponse))]
internal sealed partial class OfflineStudentSyncJsonContext : JsonSerializerContext;

public sealed class OfflineStudentSyncService(
    IHttpClientFactory clients,
    AppSessionContext session,
    LocalResilienceStore cacheStore)
{
    private readonly string _root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        BrandConfig.StorageFolder, "PendingStudentEdits");
    private bool _syncing;

    public event EventHandler? Changed;

    public static bool IsTemporaryUnavailable(HttpStatusCode? status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    public static bool IsConnectionFailure(HttpRequestException exception) =>
        exception.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
            or HttpRequestError.ResponseEnded;

    public IReadOnlyList<PendingStudentProfileEdit> GetEdits()
    {
        if (OfflineAccountScope.Capture(session) is not { } scope) return [];

        var directory = GetDirectory(scope);
        if (!Directory.Exists(directory)) return [];

        return Directory.EnumerateFiles(directory, "*.json")
            .Select(ReadEdit).OfType<PendingStudentProfileEdit>()
            .OrderBy(edit => edit.SavedAt)
            .ToList();
    }

    public bool HasEdit(OfflineAccountScope scope, string studentId) =>
        File.Exists(GetEditPath(scope, studentId));

    public async Task<ApiResult<string>> SubmitAsync(
        OfflineAccountScope scope,
        StudentDetailDto student,
        Dictionary<string, StudentProfileFieldChange> changes)
    {
        if (scope != OfflineAccountScope.Capture(session) || student.OfflineProfile is not { } profile
            || (scope.SchoolId is { } campus && campus != profile.SchoolId))
        {
            return ApiResult<string>.Failure("Open the student again in the current account and campus before saving.");
        }

        var edit = new PendingStudentProfileEdit(student.Id, student.FullName,
            new StudentProfileSyncRequest(Guid.NewGuid(), profile.SchoolId, changes), DateTimeOffset.Now);
        try
        {
            using var claim = ClaimEdit(scope, student.Id);
            if (HasEdit(scope, student.Id))
            {
                return ApiResult<string>.Failure("This student already has a queued edit. Open Settings → Notifications & Cache to review it.");
            }

            SaveEdit(scope, edit, overwrite: false);
            return session.ConnectionState == ConnectionState.Offline
                ? ApiResult<string>.Success("Saved on this PC. KoAkademy will sync this edit automatically when it reconnects.", HttpStatusCode.Accepted)
                : await TrySendAsync(scope, edit, CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return ApiResult<string>.Failure("Windows could not access the offline queue. Check Pending Student Edits in Settings before trying again.");
        }
        finally
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public async Task SyncPendingAsync(CancellationToken ct = default)
    {
        if (_syncing || OfflineAccountScope.Capture(session) is not { } scope) return;

        _syncing = true;
        try
        {
            if (!Directory.Exists(GetDirectory(scope))) return;
            foreach (var edit in GetEdits().Where(edit => edit.ReviewMessage is null))
            {
                if (ct.IsCancellationRequested || scope != OfflineAccountScope.Capture(session)) break;
                using var claim = ClaimEdit(scope, edit.StudentId);
                var stored = ReadEdit(GetEditPath(scope, edit.StudentId));
                if (stored?.Request.OperationId == edit.Request.OperationId && stored.ReviewMessage is null)
                {
                    var result = await TrySendAsync(scope, stored, ct);
                    if (result.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.Unauthorized) break;
                }
            }
        }
        finally
        {
            _syncing = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool Resolve(OfflineAccountScope scope, PendingStudentProfileEdit edit, bool keepMyChanges)
    {
        if (scope != OfflineAccountScope.Capture(session) || edit.ReviewMessage is null) return false;
        try
        {
            using var claim = ClaimEdit(scope, edit.StudentId);
            var path = GetEditPath(scope, edit.StudentId);
            var stored = ReadEdit(path);
            if (stored?.Request.OperationId != edit.Request.OperationId) return false;
            if (!keepMyChanges)
            {
                File.Delete(path);
                return true;
            }

            if (stored.Current is not { Count: > 0 } current) return false;
            var changes = stored.Request.Changes.ToDictionary(
                pair => pair.Key,
                pair => current.TryGetValue(pair.Key, out var value) ? pair.Value with { Before = value } : pair.Value);
            SaveEdit(scope, stored with
            {
                Request = stored.Request with { OperationId = Guid.NewGuid(), Changes = changes },
                ReviewMessage = null,
                Current = null,
            }, overwrite: true);
            return true;
        }
        finally
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public static bool IsStorageError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException;

    private async Task<ApiResult<string>> TrySendAsync(
        OfflineAccountScope scope, PendingStudentProfileEdit edit, CancellationToken ct)
    {
        const string savedMessage = "Saved on this PC. KoAkademy will sync this edit automatically when it reconnects.";
        if (scope != OfflineAccountScope.Capture(session))
            return ApiResult<string>.Success(savedMessage, HttpStatusCode.Accepted);

        HttpStatusCode status;
        StudentProfileSyncResponse? data;
        try
        {
            using var client = CreateClient();
            var path = $"/api/v1/admin/records/students/{Uri.EscapeDataString(edit.StudentId)}/offline-profile";
            using var request = BuildRequest(HttpMethod.Patch, scope, path, edit.Request.SchoolId);
            var json = JsonSerializer.Serialize(edit.Request, OfflineStudentSyncJsonContext.Default.StudentProfileSyncRequest);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request, ct);
            status = response.StatusCode;
            if (IsTemporaryUnavailable(status))
            {
                MarkOffline(scope);
                return ApiResult<string>.Success(savedMessage, HttpStatusCode.Accepted);
            }
            if (status == HttpStatusCode.Unauthorized)
                return ApiResult<string>.Failure("Sign in again to sync the edit saved on this PC.", status: status);
            if (status is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError)
                return ApiResult<string>.Success("Saved on this PC. KoAkademy will retry the sync.", HttpStatusCode.Accepted);

            data = response.Content.Headers.ContentType?.MediaType == "application/json"
                ? JsonSerializer.Deserialize(await response.Content.ReadAsStringAsync(ct), OfflineStudentSyncJsonContext.Default.StudentProfileSyncResponse)
                : null;
        }
        catch (HttpRequestException ex) when (IsConnectionFailure(ex))
        {
            MarkOffline(scope);
            return ApiResult<string>.Success(savedMessage, HttpStatusCode.Accepted);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            MarkOffline(scope);
            return ApiResult<string>.Success(savedMessage, HttpStatusCode.Accepted);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            return ApiResult<string>.Success("Saved on this PC. Sync is waiting for a valid server response.", HttpStatusCode.Accepted);
        }

        if (status == HttpStatusCode.OK && data?.Code == "STUDENT_PROFILE_SYNCED")
        {
            StudentManagementService.InvalidateSyncedStudent(scope, edit.StudentId);
            cacheStore.RemoveCache(scope.ProfileId, StudentManagementService.StudentSnapshotKey(scope, edit.StudentId));
            File.Delete(GetEditPath(scope, edit.StudentId));
            MarkConnected(scope);
            return ApiResult<string>.Success("Student profile changes synced.");
        }

        if (status is HttpStatusCode.Conflict or HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.UnprocessableEntity)
        {
            var message = data?.Message ?? "KoAkademy could not apply this edit. Check the record and your access.";
            SaveEdit(scope, edit with
            {
                ReviewMessage = message,
                Current = data?.Code == "STUDENT_PROFILE_CONFLICT" ? data.Current : null,
            }, overwrite: true);
            return ApiResult<string>.Failure("Saved on this PC for review. Open Settings → Notifications & Cache to compare the changes.", status: status);
        }

        return ApiResult<string>.Success("Saved on this PC. Sync is waiting for a valid server response.", HttpStatusCode.Accepted);
    }

    private void MarkOffline(OfflineAccountScope scope)
    {
        if (scope != OfflineAccountScope.Capture(session)) return;
        session.StatusMessage = "KoAkademy is offline. Supported student profile edits are saved on this PC.";
        session.ConnectionState = ConnectionState.Offline;
    }

    private void MarkConnected(OfflineAccountScope scope)
    {
        if (scope != OfflineAccountScope.Capture(session)) return;
        session.LastSyncedAt = DateTimeOffset.Now;
        session.StatusMessage = $"Connected to {session.ActiveServer?.Name}";
        session.ConnectionState = ConnectionState.Connected;
    }

    private HttpClient CreateClient()
    {
        var client = clients.CreateClient(nameof(OfflineStudentSyncService));
        client.Timeout = TimeSpan.FromSeconds(8);
        return client;
    }

    private HttpRequestMessage BuildRequest(HttpMethod method, OfflineAccountScope scope, string path, int? schoolId = null)
    {
        var request = new HttpRequestMessage(method, $"{scope.BaseUrl}{path}");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.AccessToken);
        if ((schoolId ?? scope.SchoolId) is { } school)
            request.Headers.Add("X-KoAkademy-School", school.ToString(CultureInfo.InvariantCulture));
        return request;
    }

    private string GetDirectory(OfflineAccountScope scope) => Path.Combine(_root, scope.Key);

    private string GetEditPath(OfflineAccountScope scope, string studentId) =>
        Path.Combine(GetDirectory(scope), $"{OfflineAccountScope.Hash(studentId)}.json");

    private FileStream ClaimEdit(OfflineAccountScope scope, string studentId)
    {
        Directory.CreateDirectory(GetDirectory(scope));
        return new FileStream(Path.ChangeExtension(GetEditPath(scope, studentId), ".lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1, FileOptions.DeleteOnClose);
    }

    private static PendingStudentProfileEdit? ReadEdit(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            var text = WindowsDpapiHelper.IsProtectedPayload(bytes) ? WindowsDpapiHelper.UnprotectText(bytes) : null;
            return text is not null
                ? JsonSerializer.Deserialize(text, OfflineStudentSyncJsonContext.Default.PendingStudentProfileEdit)
                    ?? throw new IOException("Could not read the queued edit.")
                : throw new IOException("Could not decrypt the queued edit.");
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private void SaveEdit(OfflineAccountScope scope, PendingStudentProfileEdit edit, bool overwrite)
    {
        var path = GetEditPath(scope, edit.StudentId);
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(edit, OfflineStudentSyncJsonContext.Default.PendingStudentProfileEdit);
        var bytes = WindowsDpapiHelper.ProtectText(json, encrypt: true);
        if (!WindowsDpapiHelper.IsProtectedPayload(bytes))
            throw new IOException("Windows could not encrypt the queued edit.");

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tempPath, path, overwrite);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }
}
