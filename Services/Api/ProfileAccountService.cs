using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using Windows.Storage;

namespace KoAkademyDesktop.Services.Api;

public sealed class ProfileAccountService
{
    private readonly HttpClient _http;
    private readonly AppSessionContext _session;

    // Stateful offline preview data so all profile & security tabs work live in Preview Mode.
    private ProfileUserDto _previewUser = new(
        Id: 1,
        Name: "Dr. Elena Reyes",
        Email: "registrar@koakademy.edu",
        Role: "super_admin",
        AvatarUrl: null,
        Phone: "+63 917 555 0108",
        Address: "Suite 204, Registrar Building",
        City: "Baguio City",
        State: "Benguet",
        Country: "Philippines",
        PostalCode: "2600",
        Bio: "University Registrar & Enrollment Operations Lead",
        Website: "https://koakademy.edu",
        Department: "Office of the Registrar",
        Position: "Super Administrator");

    private MfaSummaryDto _previewMfa = new(
        SecurityTwoFactorEnabled: true,
        RequiresTwoFactorChallenge: true,
        HasPassword: true,
        AuthenticatorApp: new MfaAppStateDto(Enabled: false, RecoveryCodesCount: 0),
        EmailAuthentication: new MfaEmailStateDto(Enabled: true, Email: "registrar@koakademy.edu"),
        Passkeys: new MfaPasskeysStateDto(Supported: true, Count: 1),
        ConfiguredMethodsCount: 2);

    private readonly List<ActiveTokenDto> _previewTokens =
    [
        new(901, $"{Environment.MachineName} · {BrandConfig.AppName}", ["mobile:read", "mobile:write"], DateTimeOffset.Now.AddMinutes(-1).ToString("O"), DateTimeOffset.Now.AddDays(30).ToString("O"), DateTimeOffset.Now.AddDays(-2).ToString("O")),
        new(902, $"Registrar-Window-2 · {BrandConfig.AppName}", ["mobile:read", "mobile:write"], DateTimeOffset.Now.AddHours(-3).ToString("O"), DateTimeOffset.Now.AddDays(28).ToString("O"), DateTimeOffset.Now.AddDays(-5).ToString("O")),
        new(903, "iPhone 15 Pro · KoAkademy Mobile", ["mobile:read", "mobile:write"], DateTimeOffset.Now.AddDays(-1).ToString("O"), DateTimeOffset.Now.AddDays(20).ToString("O"), DateTimeOffset.Now.AddDays(-10).ToString("O")),
    ];

    public ProfileAccountService(HttpClient http, AppSessionContext session)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(25);
        _session = session;
    }

    private bool IsOfflinePreview =>
        _session.IsDemoPreview
        || _session.ActiveServer is null
        || string.IsNullOrWhiteSpace(_session.AccessToken);

    private string BaseUrl => _session.ActiveServer!.BaseUrl.TrimEnd('/');

    public async Task<ApiResult<ProfilePayloadDto>> GetProfileAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<ProfilePayloadDto>.Success(new ProfilePayloadDto(_previewUser, null, _previewMfa));
        }

        var res = await SendAsync(HttpMethod.Get, "/api/v1/profile/me", ProfileAccountJsonContext.Default.ProfileEnvelope, ct);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SyncUserToSession(res.Data.Data.User);
            return ApiResult<ProfilePayloadDto>.Success(res.Data.Data, res.StatusCode ?? System.Net.HttpStatusCode.OK);
        }

        return ApiResult<ProfilePayloadDto>.Failure(res.ErrorMessage ?? "Could not load your profile.", status: res.StatusCode);
    }

    public async Task<ApiResult<ProfilePayloadDto>> UpdateProfileAsync(UpdateProfileRequest request, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewUser = _previewUser with
            {
                Name = request.Name.Trim(),
                Email = request.Email.Trim(),
                Phone = request.Phone,
                Address = request.Address,
                City = request.City,
                State = request.State,
                Country = request.Country,
                PostalCode = request.PostalCode,
                Bio = request.Bio,
                Website = request.Website,
            };
            SyncUserToSession(_previewUser);
            return ApiResult<ProfilePayloadDto>.Success(new ProfilePayloadDto(_previewUser, null, _previewMfa));
        }

        var res = await SendJsonAsync(
            HttpMethod.Put,
            "/api/v1/profile/me",
            request,
            ProfileAccountJsonContext.Default.UpdateProfileRequest,
            ProfileAccountJsonContext.Default.ProfileEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SyncUserToSession(res.Data.Data.User);
            return ApiResult<ProfilePayloadDto>.Success(res.Data.Data, res.StatusCode ?? System.Net.HttpStatusCode.OK);
        }

        return ApiResult<ProfilePayloadDto>.Failure(res.ErrorMessage ?? "Could not update profile.", status: res.StatusCode);
    }

    public async Task<ApiResult<ProfilePayloadDto>> UploadAvatarAsync(StorageFile file, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewUser = _previewUser with { AvatarUrl = file.Path };
            SyncUserToSession(_previewUser);
            return ApiResult<ProfilePayloadDto>.Success(new ProfilePayloadDto(_previewUser, null, _previewMfa));
        }

        try
        {
            var bytes = await File.ReadAllBytesAsync(file.Path, ct);
            if (bytes.Length > 5 * 1024 * 1024)
            {
                return ApiResult<ProfilePayloadDto>.Failure("Profile photo must be 5 MB or smaller.");
            }

            using var content = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(bytes);
            var ext = Path.GetExtension(file.Name).ToLowerInvariant();
            fileContent.Headers.ContentType = new MediaTypeHeaderValue(ext switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "image/jpeg",
            });
            content.Add(fileContent, "avatar", file.Name);

            using var req = CreateRequest(HttpMethod.Post, "/api/v1/profile/avatar");
            req.Content = content;

            using var resp = await _http.SendAsync(req, ct);
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var envelope = await JsonSerializer.DeserializeAsync(stream, ProfileAccountJsonContext.Default.ProfileEnvelope, ct);

            if (resp.IsSuccessStatusCode && envelope?.Data is not null)
            {
                SyncUserToSession(envelope.Data.User);
                return ApiResult<ProfilePayloadDto>.Success(envelope.Data, resp.StatusCode);
            }

            return ApiResult<ProfilePayloadDto>.Failure(
                envelope?.Message ?? $"Avatar upload failed (HTTP {(int)resp.StatusCode}).",
                status: resp.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<ProfilePayloadDto>.Failure($"Could not upload profile photo: {ex.Message}");
        }
    }

    public async Task<ApiResult<ProfilePayloadDto>> DeleteAvatarAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewUser = _previewUser with { AvatarUrl = null };
            SyncUserToSession(_previewUser);
            return ApiResult<ProfilePayloadDto>.Success(new ProfilePayloadDto(_previewUser, null, _previewMfa));
        }

        var res = await SendAsync(HttpMethod.Delete, "/api/v1/profile/avatar", ProfileAccountJsonContext.Default.ProfileEnvelope, ct);
        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SyncUserToSession(res.Data.Data.User);
            return ApiResult<ProfilePayloadDto>.Success(res.Data.Data, res.StatusCode ?? System.Net.HttpStatusCode.OK);
        }

        return ApiResult<ProfilePayloadDto>.Failure(res.ErrorMessage ?? "Could not remove profile photo.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> UpdatePasswordAsync(ChangePasswordRequest payload, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<string>.Success("Password updated (Preview Mode). Other sessions would be revoked on live servers.");
        }

        var res = await SendJsonAsync(
            HttpMethod.Put,
            "/api/v1/auth/password",
            payload,
            ProfileAccountJsonContext.Default.ChangePasswordRequest,
            ProfileAccountJsonContext.Default.SimpleApiMessageEnvelope,
            ct);

        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data?.Message ?? "Password updated successfully. Other devices were signed out.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not update password.", status: res.StatusCode);
    }

    public async Task<ApiResult<MfaActionEnvelope>> ToggleMfaProtectionAsync(bool enabled, string? password = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewMfa = _previewMfa with { SecurityTwoFactorEnabled = enabled, RequiresTwoFactorChallenge = enabled };
            return ApiResult<MfaActionEnvelope>.Success(new MfaActionEnvelope(
                enabled ? "Two-factor protection enabled." : "Two-factor protection paused.",
                null,
                _previewMfa));
        }

        return await SendJsonAsync(
            HttpMethod.Put,
            "/api/v1/auth/mfa/protection",
            new MfaToggleRequest(enabled, password),
            ProfileAccountJsonContext.Default.MfaToggleRequest,
            ProfileAccountJsonContext.Default.MfaActionEnvelope,
            ct);
    }

    public async Task<ApiResult<MfaActionEnvelope>> ToggleMfaEmailAsync(bool enabled, string? password = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewMfa = _previewMfa with
            {
                EmailAuthentication = new MfaEmailStateDto(enabled, _previewUser.Email),
            };
            return ApiResult<MfaActionEnvelope>.Success(new MfaActionEnvelope(
                enabled ? "Email verification codes enabled." : "Email verification codes disabled.",
                null,
                _previewMfa));
        }

        return await SendJsonAsync(
            HttpMethod.Put,
            "/api/v1/auth/mfa/email",
            new MfaToggleRequest(enabled, password),
            ProfileAccountJsonContext.Default.MfaToggleRequest,
            ProfileAccountJsonContext.Default.MfaActionEnvelope,
            ct);
    }

    public async Task<ApiResult<MfaAppSetupData>> BeginMfaAppSetupAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<MfaAppSetupData>.Success(new MfaAppSetupData(
                SetupId: "preview-setup-001",
                Secret: "KOAKADEMYPREVIEW2FAKEY",
                OtpauthUri: "otpauth://totp/KoAkademy:registrar@koakademy.edu?secret=KOAKADEMYPREVIEW2FAKEY&issuer=KoAkademy",
                QrCode: null,
                ExpiresAt: DateTimeOffset.Now.AddMinutes(15).ToString("O")));
        }

        var res = await SendAsync(HttpMethod.Post, "/api/v1/auth/mfa/app/setup", ProfileAccountJsonContext.Default.MfaAppSetupEnvelope, ct);
        return res.IsSuccess && res.Data?.Data is not null
            ? ApiResult<MfaAppSetupData>.Success(res.Data.Data, res.StatusCode ?? System.Net.HttpStatusCode.OK)
            : ApiResult<MfaAppSetupData>.Failure(res.ErrorMessage ?? "Could not start authenticator setup.", status: res.StatusCode);
    }

    public async Task<ApiResult<MfaActionEnvelope>> ConfirmMfaAppSetupAsync(string setupId, string code, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewMfa = _previewMfa with
            {
                AuthenticatorApp = new MfaAppStateDto(true, 8),
            };
            return ApiResult<MfaActionEnvelope>.Success(new MfaActionEnvelope(
                "Authenticator app enabled (Preview Mode).",
                ["KOA1-8842", "KOA2-9104", "KOA3-5521", "KOA4-7739", "KOA5-1190", "KOA6-3418", "KOA7-6205", "KOA8-4827"],
                _previewMfa));
        }

        return await SendJsonAsync(
            HttpMethod.Post,
            "/api/v1/auth/mfa/app/confirm",
            new MfaAppConfirmRequest(setupId, code),
            ProfileAccountJsonContext.Default.MfaAppConfirmRequest,
            ProfileAccountJsonContext.Default.MfaActionEnvelope,
            ct);
    }

    public async Task<ApiResult<MfaActionEnvelope>> RegenerateRecoveryCodesAsync(string? password = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<MfaActionEnvelope>.Success(new MfaActionEnvelope(
                "Recovery codes regenerated.",
                ["NEW1-4402", "NEW2-8195", "NEW3-2041", "NEW4-9930", "NEW5-5518", "NEW6-7124", "NEW7-3389", "NEW8-6012"],
                _previewMfa));
        }

        return await SendJsonAsync(
            HttpMethod.Post,
            "/api/v1/auth/mfa/app/recovery-codes",
            new MfaPasswordOnlyRequest(password),
            ProfileAccountJsonContext.Default.MfaPasswordOnlyRequest,
            ProfileAccountJsonContext.Default.MfaActionEnvelope,
            ct);
    }

    public async Task<ApiResult<MfaActionEnvelope>> DisableMfaAppAsync(string? password = null, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewMfa = _previewMfa with { AuthenticatorApp = new MfaAppStateDto(false, 0) };
            return ApiResult<MfaActionEnvelope>.Success(new MfaActionEnvelope("Authenticator app removed.", null, _previewMfa));
        }

        return await SendJsonAsync(
            HttpMethod.Delete,
            "/api/v1/auth/mfa/app",
            new MfaPasswordOnlyRequest(password),
            ProfileAccountJsonContext.Default.MfaPasswordOnlyRequest,
            ProfileAccountJsonContext.Default.MfaActionEnvelope,
            ct);
    }

    public async Task<ApiResult<List<ActiveTokenDto>>> GetActiveTokensAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            return ApiResult<List<ActiveTokenDto>>.Success(_previewTokens.ToList());
        }

        var res = await SendAsync(HttpMethod.Get, "/api/v1/auth/tokens", ProfileAccountJsonContext.Default.ActiveTokenListEnvelope, ct);
        return res.IsSuccess
            ? ApiResult<List<ActiveTokenDto>>.Success(res.Data?.Data ?? [])
            : ApiResult<List<ActiveTokenDto>>.Failure(res.ErrorMessage ?? "Could not load active sessions.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> RevokeTokenAsync(int tokenId, CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewTokens.RemoveAll(t => t.Id == tokenId);
            return ApiResult<string>.Success("Device session revoked.");
        }

        var res = await SendAsync(HttpMethod.Delete, $"/api/v1/auth/tokens/{tokenId}", ProfileAccountJsonContext.Default.SimpleApiMessageEnvelope, ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data?.Message ?? "Device session revoked.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not revoke device token.", status: res.StatusCode);
    }

    public async Task<ApiResult<string>> LogoutAllDevicesAsync(CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            _previewTokens.Clear();
            return ApiResult<string>.Success("All devices signed out (Preview Mode).");
        }

        var res = await SendAsync(HttpMethod.Post, "/api/v1/auth/logout-all", ProfileAccountJsonContext.Default.SimpleApiMessageEnvelope, ct);
        return res.IsSuccess
            ? ApiResult<string>.Success(res.Data?.Message ?? "All active devices were signed out.")
            : ApiResult<string>.Failure(res.ErrorMessage ?? "Could not sign out all devices.", status: res.StatusCode);
    }

    private void SyncUserToSession(ProfileUserDto? user)
    {
        if (user is not null)
        {
            _session.UpdateCurrentUserProfile(user.Name, user.Email, user.AvatarUrl);
        }
    }

    private async Task<ApiResult<TResponse>> SendAsync<TResponse>(
        HttpMethod method,
        string relativePath,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(method, relativePath);
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
            {
                var data = string.IsNullOrWhiteSpace(body) ? default : JsonSerializer.Deserialize(body, responseTypeInfo);
                return data is not null
                    ? ApiResult<TResponse>.Success(data, resp.StatusCode)
                    : ApiResult<TResponse>.Failure("Empty server response.", status: resp.StatusCode);
            }

            return ApiResult<TResponse>.Failure(ExtractMessage(body) ?? $"Request failed (HTTP {(int)resp.StatusCode}).", status: resp.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<TResponse>.Failure(ex.Message);
        }
    }

    private async Task<ApiResult<TResponse>> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method,
        string relativePath,
        TRequest payload,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct)
    {
        try
        {
            using var req = CreateRequest(method, relativePath);
            req.Content = new StringContent(JsonSerializer.Serialize(payload, requestTypeInfo), Encoding.UTF8, "application/json");
            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
            {
                var data = string.IsNullOrWhiteSpace(body) ? default : JsonSerializer.Deserialize(body, responseTypeInfo);
                return data is not null
                    ? ApiResult<TResponse>.Success(data, resp.StatusCode)
                    : ApiResult<TResponse>.Failure("Empty server response.", status: resp.StatusCode);
            }

            return ApiResult<TResponse>.Failure(ExtractMessage(body) ?? $"Request failed (HTTP {(int)resp.StatusCode}).", status: resp.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<TResponse>.Failure(ex.Message);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var req = new HttpRequestMessage(method, new Uri($"{BaseUrl}{relativePath}"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        if (_session.Context?.CurrentSchoolId is > 0)
        {
            req.Headers.Add("X-KoAkademy-School", _session.Context.CurrentSchoolId.Value.ToString());
        }
        return req;
    }

    private static string? ExtractMessage(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch
        {
        }
        return null;
    }
}
