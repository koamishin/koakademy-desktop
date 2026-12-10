using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Services.Documents;

internal sealed record StudentIdAuditEvent(
    [property: JsonPropertyName("operation_id")] Guid OperationId,
    [property: JsonPropertyName("event_type")] string EventType,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("actor_name")] string? ActorName = null,
    [property: JsonPropertyName("actor_id")] long? ActorId = null);

internal sealed record StudentIdAuditRequest(
    [property: JsonPropertyName("operation_id")] Guid OperationId,
    [property: JsonPropertyName("event_type")] string EventType);

internal sealed record StudentIdAuditMeta(
    [property: JsonPropertyName("current_page")] int CurrentPage,
    [property: JsonPropertyName("last_page")] int LastPage);
internal sealed record StudentIdAuditPage(
    [property: JsonPropertyName("data")] List<StudentIdAuditEvent>? Data,
    [property: JsonPropertyName("meta")] StudentIdAuditMeta? Meta = null);

internal sealed record StudentIdAuditResponse([property: JsonPropertyName("data")] StudentIdAuditEvent? Data);

[JsonSerializable(typeof(StudentIdAuditEvent))]
[JsonSerializable(typeof(StudentIdAuditRequest))]
[JsonSerializable(typeof(StudentIdAuditPage))]
[JsonSerializable(typeof(StudentIdAuditResponse))]
internal partial class StudentIdAuditJson : JsonSerializerContext { }

public sealed partial class DesktopDocumentService
{
    private const int AuditResponseLimit = 256 * 1024;
    internal const int ServerSignatureLimit = 2 * 1024 * 1024;

    private HttpRequestMessage? CreateIdCardRequest(HttpMethod method, string studentId, string resource)
    {
        if (IsOfflinePreview || _session.Context?.CurrentSchoolId is not > 0 ||
            !long.TryParse(studentId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return null;
        var req = new HttpRequestMessage(method, $"{BaseUrl}/api/v1/admin/students/{id.ToString(CultureInfo.InvariantCulture)}/id-card/{resource}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        req.Headers.TryAddWithoutValidation("X-KoAkademy-School", _session.Context.CurrentSchoolId.Value.ToString(CultureInfo.InvariantCulture));
        return req;
    }

    internal async Task<StudentIdAuditPage?> ReadIdAuditAsync(string studentId, CancellationToken ct, int page = 1)
    {
        using var req = CreateIdCardRequest(HttpMethod.Get, studentId, FormattableString.Invariant($"events?page={Math.Clamp(page, 1, 10000)}&per_page=25"));
        if (req is null) return null;
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var payload = await ReadLimitedIdResponseAsync(resp, AuditResponseLimit, ct);
        var value = JsonSerializer.Deserialize(payload, StudentIdAuditJson.Default.StudentIdAuditPage);
        return value?.Data is { } rows ? value with { Data = rows.Where(ValidAudit).ToList() } : null;
    }

    internal async Task<StudentIdAuditEvent?> RecordIdAuditAsync(string studentId, StudentIdAuditRequest request, CancellationToken ct)
    {
        using var req = CreateIdCardRequest(HttpMethod.Post, studentId, "events");
        if (req is null) return null;
        req.Headers.Accept.ParseAdd("application/json");
        req.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request, StudentIdAuditJson.Default.StudentIdAuditRequest));
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadIdAuditReceiptAsync(resp, request.OperationId, request.EventType, ct);
    }

    internal async Task<byte[]?> ReadServerSignatureAsync(string studentId, CancellationToken ct)
    {
        using var req = CreateIdCardRequest(HttpMethod.Get, studentId, "signature");
        if (req is null) return null;
        req.Headers.Accept.ParseAdd("image/png");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode || resp.Content.Headers.ContentType?.MediaType != "image/png") return null;
        return await ReadLimitedIdResponseAsync(resp, ServerSignatureLimit, ct);
    }

    internal async Task<StudentIdAuditEvent?> UploadServerSignatureAsync(string studentId, byte[] png, Guid operation, CancellationToken ct)
    {
        if (png.Length is 0 or > ServerSignatureLimit) throw new InvalidDataException("Signature exceeds the server limit.");
        using var req = CreateIdCardRequest(HttpMethod.Post, studentId, "signature");
        if (req is null) return null;
        req.Headers.Accept.ParseAdd("application/json");
        var body = new MultipartFormDataContent();
        var image = new ByteArrayContent(png);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        body.Add(image, "signature", "signature.png");
        body.Add(new StringContent(operation.ToString("D")), "operation_id");
        req.Content = body;
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadIdAuditReceiptAsync(resp, operation, "signature_updated", ct);
    }

    private static async Task<StudentIdAuditEvent?> ReadIdAuditReceiptAsync(HttpResponseMessage response, Guid operation, string type, CancellationToken ct)
    {
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created)) return null;
        var payload = await ReadLimitedIdResponseAsync(response, AuditResponseLimit, ct);
        var value = JsonSerializer.Deserialize(payload, StudentIdAuditJson.Default.StudentIdAuditResponse)?.Data;
        return value is not null && ValidAudit(value) && value.OperationId == operation && value.EventType == type ? value : null;
    }

    private static bool ValidAudit(StudentIdAuditEvent? value) =>
        value is { OperationId: var id, OccurredAt: var time, EventType.Length: > 0 and <= 40 } &&
        id != Guid.Empty && time != default;

    private static async Task<byte[]> ReadLimitedIdResponseAsync(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength is < 1 || response.Content.Headers.ContentLength > limit)
            throw new InvalidDataException("ID response was empty or too large.");
        using var input = await response.Content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var block = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(block, ct)) != 0)
        {
            if (memory.Length + read > limit) throw new InvalidDataException("ID response exceeded its limit.");
            memory.Write(block, 0, read);
        }
        return memory.ToArray();
    }
}
