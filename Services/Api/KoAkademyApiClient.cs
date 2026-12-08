using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Api;

public sealed record ApiResult<T>(
    bool IsSuccess,
    T? Data,
    string? ErrorMessage = null,
    string? ErrorCode = null,
    HttpStatusCode? StatusCode = null)
{
    public static ApiResult<T> Success(T data, HttpStatusCode status = HttpStatusCode.OK) =>
        new(true, data, null, null, status);

    public static ApiResult<T> Failure(string message, string? code = null, HttpStatusCode? status = null) =>
        new(false, default, message, code, status);
}

public sealed record LoginOutcome(
    bool IsAuthenticated,
    bool RequiresMfa,
    string? Token = null,
    MfaChallengeData? Challenge = null,
    string? Message = null,
    string? ErrorCode = null);

public sealed record ServerProbeResult(
    bool IsReachable,
    string? InstitutionName = null,
    string? Description = null,
    string? ErrorMessage = null);

public sealed class KoAkademyApiClient
{
    private readonly HttpClient _httpClient;

    public KoAkademyApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
    }

    public async Task<ServerProbeResult> ProbeServerAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var request = BuildRequest(HttpMethod.Get, baseUrl, "/api/v1/public/settings");
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return new ServerProbeResult(false, ErrorMessage: $"Server returned HTTP {(int)response.StatusCode}");
            }

            var envelope = await DeserializeAsync(response, DesktopJsonContext.Default.PublicSettingsEnvelope, ct);
            var siteName = envelope?.Data?.SiteName ?? envelope?.Data?.SchoolPortalTitle ?? "KoAkademy Server";
            return new ServerProbeResult(true, siteName, envelope?.Data?.SiteDescription);
        }
        catch (TaskCanceledException)
        {
            return new ServerProbeResult(false, ErrorMessage: "Connection timed out. Check the server URL.");
        }
        catch (Exception ex)
        {
            return new ServerProbeResult(false, ErrorMessage: $"Unable to reach server: {ex.Message}");
        }
    }

    public async Task<IReadOnlyList<SocialProviderOptionDto>> GetSocialProvidersAsync(string baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var request = BuildRequest(HttpMethod.Get, baseUrl, "/api/v1/auth/methods");
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            var envelope = await DeserializeAsync(response, DesktopJsonContext.Default.AuthMethodsEnvelope, ct);
            return envelope?.Data?.Social?.Providers ?? [];
        }
        catch
        {
            return [];
        }
    }

    public async Task<LoginOutcome> ExchangeSocialCodeAsync(
        string baseUrl,
        string code,
        string codeVerifier,
        CancellationToken ct = default)
    {
        var deviceName = $"KoAkademy Desktop ({Environment.MachineName})";
        var payload = new SocialExchangeRequest(code, codeVerifier, deviceName);

        try
        {
            using var request = BuildJsonRequest(
                HttpMethod.Post,
                baseUrl,
                "/api/v1/auth/social/exchange",
                payload,
                DesktopJsonContext.Default.SocialExchangeRequest);
            using var response = await _httpClient.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                var challenge = await DeserializeAsync(response, DesktopJsonContext.Default.MfaChallengeEnvelope, ct);
                if (challenge?.Data is not null)
                {
                    return new LoginOutcome(
                        IsAuthenticated: false,
                        RequiresMfa: true,
                        Challenge: challenge.Data,
                        Message: challenge.Message);
                }
            }

            if (response.IsSuccessStatusCode)
            {
                var auth = await DeserializeAsync(response, DesktopJsonContext.Default.AuthTokenEnvelope, ct);
                if (!string.IsNullOrWhiteSpace(auth?.Data?.Token))
                {
                    return new LoginOutcome(
                        IsAuthenticated: true,
                        RequiresMfa: false,
                        Token: auth.Data.Token,
                        Message: auth.Message);
                }
            }

            var err = await ReadErrorAsync(response, ct);
            return new LoginOutcome(false, false, Message: err.Message, ErrorCode: err.Code);
        }
        catch (Exception ex)
        {
            return new LoginOutcome(false, false, Message: $"Could not complete social sign-in: {ex.Message}", ErrorCode: "NETWORK_ERROR");
        }
    }

    public async Task<ApiResult<MfaStatusData>> GetMfaStatusAsync(string baseUrl, string token, CancellationToken ct = default)
    {
        try
        {
            using var request = BuildRequest(HttpMethod.Get, baseUrl, "/api/v1/auth/mfa", token);
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                var envelope = await DeserializeAsync(response, DesktopJsonContext.Default.MfaStatusEnvelope, ct);
                if (envelope?.Data is not null)
                {
                    return ApiResult<MfaStatusData>.Success(envelope.Data, response.StatusCode);
                }
            }

            var err = await ReadErrorAsync(response, ct);
            return ApiResult<MfaStatusData>.Failure(err.Message, err.Code, response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<MfaStatusData>.Failure(ex.Message, "NETWORK_ERROR");
        }
    }

    public async Task<LoginOutcome> LoginAsync(string baseUrl, string email, string password, CancellationToken ct = default)
    {
        var deviceName = $"KoAkademy Desktop ({Environment.MachineName})";
        var payload = new LoginRequest(email.Trim(), password, deviceName);

        try
        {
            using var request = BuildJsonRequest(HttpMethod.Post, baseUrl, "/api/v1/auth/login", payload, DesktopJsonContext.Default.LoginRequest);
            using var response = await _httpClient.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                var challenge = await DeserializeAsync(response, DesktopJsonContext.Default.MfaChallengeEnvelope, ct);
                if (challenge?.Data is not null)
                {
                    return new LoginOutcome(
                        IsAuthenticated: false,
                        RequiresMfa: true,
                        Challenge: challenge.Data,
                        Message: challenge.Message);
                }
            }

            if (response.IsSuccessStatusCode)
            {
                var auth = await DeserializeAsync(response, DesktopJsonContext.Default.AuthTokenEnvelope, ct);
                if (!string.IsNullOrWhiteSpace(auth?.Data?.Token))
                {
                    return new LoginOutcome(
                        IsAuthenticated: true,
                        RequiresMfa: false,
                        Token: auth.Data.Token,
                        Message: auth.Message);
                }
            }

            var err = await ReadErrorAsync(response, ct);
            return new LoginOutcome(false, false, Message: err.Message, ErrorCode: err.Code);
        }
        catch (TaskCanceledException)
        {
            return new LoginOutcome(false, false, Message: "Sign-in request timed out. Verify your server is reachable.", ErrorCode: "TIMEOUT");
        }
        catch (Exception ex)
        {
            return new LoginOutcome(false, false, Message: $"Network error: {ex.Message}", ErrorCode: "NETWORK_ERROR");
        }
    }

    public async Task<ApiResult<string>> SendEmailChallengeAsync(string baseUrl, string challengeId, CancellationToken ct = default)
    {
        try
        {
            var payload = new SendEmailChallengeRequest(challengeId);
            using var request = BuildJsonRequest(HttpMethod.Post, baseUrl, "/api/v1/auth/challenge/email", payload, DesktopJsonContext.Default.SendEmailChallengeRequest);
            using var response = await _httpClient.SendAsync(request, ct);

            if (response.IsSuccessStatusCode)
            {
                return ApiResult<string>.Success("Verification code sent to your email.");
            }

            var err = await ReadErrorAsync(response, ct);
            return ApiResult<string>.Failure(err.Message, err.Code, response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<string>.Failure($"Failed to send code: {ex.Message}", "NETWORK_ERROR");
        }
    }

    public async Task<LoginOutcome> VerifyChallengeAsync(
        string baseUrl,
        string challengeId,
        string? code,
        string? recoveryCode = null,
        CancellationToken ct = default)
    {
        try
        {
            var payload = new VerifyChallengeRequest(
                challengeId,
                string.IsNullOrWhiteSpace(code) ? null : code.Trim(),
                string.IsNullOrWhiteSpace(recoveryCode) ? null : recoveryCode.Trim(),
                $"KoAkademy Desktop ({Environment.MachineName})");

            using var request = BuildJsonRequest(HttpMethod.Post, baseUrl, "/api/v1/auth/challenge/verify", payload, DesktopJsonContext.Default.VerifyChallengeRequest);
            using var response = await _httpClient.SendAsync(request, ct);

            if (response.IsSuccessStatusCode)
            {
                var auth = await DeserializeAsync(response, DesktopJsonContext.Default.AuthTokenEnvelope, ct);
                if (!string.IsNullOrWhiteSpace(auth?.Data?.Token))
                {
                    return new LoginOutcome(true, false, Token: auth.Data.Token, Message: auth.Message);
                }
            }

            var err = await ReadErrorAsync(response, ct);
            return new LoginOutcome(false, true, Message: err.Message, ErrorCode: err.Code);
        }
        catch (Exception ex)
        {
            return new LoginOutcome(false, true, Message: $"Verification failed: {ex.Message}", ErrorCode: "NETWORK_ERROR");
        }
    }

    public async Task<ApiResult<DesktopBootstrapData>> GetBootstrapAsync(
        string baseUrl,
        string token,
        int? schoolId = null,
        CancellationToken ct = default)
    {
        try
        {
            using var request = BuildRequest(HttpMethod.Get, baseUrl, "/api/v1/desktop/bootstrap", token, schoolId);
            using var response = await _httpClient.SendAsync(request, ct);

            if (response.IsSuccessStatusCode)
            {
                var envelope = await DeserializeAsync(response, DesktopJsonContext.Default.DesktopBootstrapEnvelope, ct);
                if (envelope?.Data is not null)
                {
                    return ApiResult<DesktopBootstrapData>.Success(envelope.Data, response.StatusCode);
                }

                return ApiResult<DesktopBootstrapData>.Failure("Server returned an empty bootstrap payload.", "EMPTY_RESPONSE", response.StatusCode);
            }

            var err = await ReadErrorAsync(response, ct);
            return ApiResult<DesktopBootstrapData>.Failure(err.Message, err.Code, response.StatusCode);
        }
        catch (TaskCanceledException)
        {
            return ApiResult<DesktopBootstrapData>.Failure("Bootstrap request timed out.", "TIMEOUT");
        }
        catch (Exception ex)
        {
            return ApiResult<DesktopBootstrapData>.Failure($"Unable to load workspace: {ex.Message}", "NETWORK_ERROR");
        }
    }

    public async Task<ApiResult<UpdateContextData>> UpdateContextAsync(
        string baseUrl,
        string token,
        int? currentHeaderSchoolId,
        UpdateContextRequest payload,
        CancellationToken ct = default)
    {
        try
        {
            using var request = BuildJsonRequest(
                HttpMethod.Put,
                baseUrl,
                "/api/v1/admin/context",
                payload,
                DesktopJsonContext.Default.UpdateContextRequest,
                token,
                payload.SchoolId ?? currentHeaderSchoolId);

            using var response = await _httpClient.SendAsync(request, ct);

            if (response.IsSuccessStatusCode)
            {
                var envelope = await DeserializeAsync(response, DesktopJsonContext.Default.UpdateContextEnvelope, ct);
                if (envelope?.Data is not null)
                {
                    return ApiResult<UpdateContextData>.Success(envelope.Data, response.StatusCode);
                }
            }

            var err = await ReadErrorAsync(response, ct);
            return ApiResult<UpdateContextData>.Failure(err.Message, err.Code, response.StatusCode);
        }
        catch (Exception ex)
        {
            return ApiResult<UpdateContextData>.Failure($"Could not update term/school context: {ex.Message}", "NETWORK_ERROR");
        }
    }

    public async Task LogoutAsync(string baseUrl, string token, CancellationToken ct = default)
    {
        try
        {
            using var request = BuildRequest(HttpMethod.Post, baseUrl, "/api/v1/auth/logout", token);
            using var _ = await _httpClient.SendAsync(request, ct);
        }
        catch
        {
            // Local session still clears cleanly even if server is unreachable.
        }
    }

    private static HttpRequestMessage BuildRequest(
        HttpMethod method,
        string baseUrl,
        string relativePath,
        string? token = null,
        int? schoolId = null)
    {
        var uri = new Uri($"{baseUrl.TrimEnd('/')}{relativePath}");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("X-KoAkademy-Client", "windows-desktop");

        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (schoolId is > 0)
        {
            request.Headers.Add("X-KoAkademy-School", schoolId.Value.ToString());
        }

        return request;
    }

    private static HttpRequestMessage BuildJsonRequest<TPayload>(
        HttpMethod method,
        string baseUrl,
        string relativePath,
        TPayload payload,
        JsonTypeInfo<TPayload> typeInfo,
        string? token = null,
        int? schoolId = null)
    {
        var request = BuildRequest(method, baseUrl, relativePath, token, schoolId);
        var json = JsonSerializer.Serialize(payload, typeInfo);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }

    private static async Task<T?> DeserializeAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonSerializer.DeserializeAsync(stream, typeInfo, ct);
    }

    private static async Task<(string Message, string? Code)> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!string.IsNullOrWhiteSpace(body))
            {
                var error = JsonSerializer.Deserialize(body, DesktopJsonContext.Default.ApiErrorResponse);
                if (!string.IsNullOrWhiteSpace(error?.Message))
                {
                    return (error.Message, error.Code);
                }
            }
        }
        catch
        {
            // Fall through to status-based message.
        }

        var fallback = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "Your session has expired or credentials are invalid.",
            HttpStatusCode.Forbidden => "Your account does not have Administrative Portal access.",
            HttpStatusCode.TooManyRequests => "Too many attempts. Please wait a moment and try again.",
            _ => $"Request failed with HTTP {(int)response.StatusCode}.",
        };
        return (fallback, response.StatusCode.ToString());
    }
}
