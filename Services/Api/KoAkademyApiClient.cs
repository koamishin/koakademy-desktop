using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using KoAkademyDesktop.Core.Branding;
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
    string? ShortName = null,
    string? LogoUrl = null,
    string? FaviconUrl = null,
    string? ThemeColor = null,
    string? Description = null,
    string? ErrorMessage = null);

public sealed partial class KoAkademyApiClient
{
    private static readonly HashSet<string> GenericPlatformNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "koakademy",
        "koakademy server",
        "koakademy desktop",
        "koakademy portal",
        "portal",
        "academic portal",
        "school portal",
        "student portal",
        "admin portal",
        "local development",
        "laravel",
        "app",
    };

    private static readonly HashSet<string> GenericTitleFragments = new(StringComparer.OrdinalIgnoreCase)
    {
        "login",
        "sign in",
        "signin",
        "log in",
        "student portal login",
        "admin login",
        "portal login",
        "administration",
        "dashboard",
        "home",
    };

    private readonly HttpClient _httpClient;

    public KoAkademyApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(25);
    }

    public static bool IsGenericPlatformName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        return GenericPlatformNames.Contains(value.Trim());
    }

    public async Task<ServerProbeResult> ProbeServerAsync(string baseUrl, CancellationToken ct = default)
    {
        var normalizedBaseUrl = baseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(normalizedBaseUrl))
        {
            return new ServerProbeResult(false, ErrorMessage: "Server URL is empty.");
        }

        try
        {
            var mobileConfigTask = TryFetchMobileConfigAsync(normalizedBaseUrl, ct);
            var publicSettingsTask = TryFetchPublicSettingsAsync(normalizedBaseUrl, ct);

            await Task.WhenAll(mobileConfigTask, publicSettingsTask);

            var (mobileOk, mobileData, mobileStatus, mobileError) = mobileConfigTask.Result;
            var (settingsOk, settingsData, settingsStatus, settingsError) = publicSettingsTask.Result;

            if (!mobileOk && !settingsOk)
            {
                // A reverse proxy, generic login page, or wrong site can return HTML
                // even when the KoAkademy API is not configured on this URL.
                var errorMessage = mobileStatus is not null || settingsStatus is not null
                    ? "The URL responded, but the KoAkademy API could not be verified. Check the Portal URL and server configuration."
                    : mobileError ?? settingsError ?? "Unable to reach server.";
                return new ServerProbeResult(false, ErrorMessage: errorMessage);
            }

            var institution = mobileData?.Institution;
            var shortName = FirstNonEmpty(institution?.ShortName);

            // Pass 1: Prefer specific, non-generic institution names over generic platform defaults ("KoAkademy", "Portal").
            var institutionName = FirstNonGeneric(
                institution?.Name,
                settingsData?.SchoolPortalTitle,
                shortName is { Length: >= 2 } ? shortName : null);

            // If API fields were generic or absent, try extracting the institution name from the server's HTML <title>.
            if (string.IsNullOrWhiteSpace(institutionName))
            {
                var (_, htmlTitle) = await TryProbeRootAndTitleAsync(normalizedBaseUrl, ct);
                institutionName = FirstNonGeneric(htmlTitle, settingsData?.SiteName);
            }

            // Pass 2: Fall back to whatever name was provided if every source was generic.
            institutionName ??= FirstNonEmpty(
                institution?.Name,
                settingsData?.SchoolPortalTitle,
                settingsData?.SiteName);

            var rawLogoUrl = FirstNonEmpty(
                institution?.LogoUrl,
                settingsData?.LogoUrl,
                settingsData?.SchoolPortalLogo,
                settingsData?.SiteLogo);

            var rawFaviconUrl = FirstNonEmpty(
                settingsData?.FaviconUrl,
                settingsData?.Favicon);

            var themeColor = FirstNonEmpty(
                institution?.PrimaryColor,
                settingsData?.ThemeColor);

            return new ServerProbeResult(
                IsReachable: true,
                InstitutionName: institutionName,
                ShortName: shortName,
                LogoUrl: ResolveAbsoluteUrl(normalizedBaseUrl, rawLogoUrl),
                FaviconUrl: ResolveAbsoluteUrl(normalizedBaseUrl, rawFaviconUrl),
                ThemeColor: themeColor,
                Description: FirstNonEmpty(settingsData?.SiteDescription));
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

    public static string? ResolveAbsoluteUrl(string baseUrl, string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var trimmed = rawUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute)
            && (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps))
        {
            return absolute.ToString();
        }

        if (Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri)
            && Uri.TryCreate(baseUri, trimmed, out var combined)
            && (combined.Scheme == Uri.UriSchemeHttp || combined.Scheme == Uri.UriSchemeHttps))
        {
            return combined.ToString();
        }

        return null;
    }

    private async Task<(bool Ok, MobileConfigEnvelope? Data, HttpStatusCode? Status, string? Error)> TryFetchMobileConfigAsync(
        string baseUrl,
        CancellationToken ct)
    {
        HttpStatusCode? responseStatus = null;
        try
        {
            using var request = BuildRequest(HttpMethod.Get, baseUrl, "/api/v1/public/mobile-config");
            using var response = await _httpClient.SendAsync(request, ct);
            responseStatus = response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return (false, null, response.StatusCode, null);
            }

            var data = await DeserializeAsync(response, DesktopJsonContext.Default.MobileConfigEnvelope, ct);
            var institution = data?.Institution;
            var hasInstitution = FirstNonEmpty(institution?.Name, institution?.ShortName) is not null;
            return hasInstitution
                ? (true, data, response.StatusCode, null)
                : (false, null, response.StatusCode, "The mobile configuration is missing institution details.");
        }
        catch (TaskCanceledException)
        {
            return (false, null, null, "Connection timed out. Check the server URL.");
        }
        catch (JsonException)
        {
            return (false, null, responseStatus, "The server did not return KoAkademy API data.");
        }
        catch (Exception ex)
        {
            return (false, null, null, $"Unable to reach server: {ex.Message}");
        }
    }

    private async Task<(bool Ok, PublicSettingsData? Data, HttpStatusCode? Status, string? Error)> TryFetchPublicSettingsAsync(
        string baseUrl,
        CancellationToken ct)
    {
        HttpStatusCode? responseStatus = null;
        try
        {
            using var request = BuildRequest(HttpMethod.Get, baseUrl, "/api/v1/public/settings");
            using var response = await _httpClient.SendAsync(request, ct);
            responseStatus = response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return (false, null, response.StatusCode, null);
            }

            var envelope = await DeserializeAsync(response, DesktopJsonContext.Default.PublicSettingsEnvelope, ct);
            var data = envelope?.Data;
            var hasSettings = FirstNonEmpty(
                data?.SiteName, data?.SchoolPortalTitle, data?.SiteDescription,
                data?.ThemeColor, data?.LogoUrl, data?.SchoolPortalLogo, data?.SiteLogo,
                data?.FaviconUrl, data?.Favicon) is not null;
            return hasSettings
                ? (true, data, response.StatusCode, null)
                : (false, null, response.StatusCode, "The public settings response did not contain recognizable settings.");
        }
        catch (TaskCanceledException)
        {
            return (false, null, null, "Connection timed out. Check the server URL.");
        }
        catch (JsonException)
        {
            return (false, null, responseStatus, "The server did not return KoAkademy API data.");
        }
        catch (Exception ex)
        {
            return (false, null, null, $"Unable to reach server: {ex.Message}");
        }
    }

    private async Task<(bool Reachable, string? CleanedTitle)> TryProbeRootAndTitleAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl + "/"));
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode >= 500)
            {
                return (false, null);
            }

            string? cleanedTitle = null;
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[64 * 1024];
                var read = await stream.ReadAsync(buffer, ct);
                if (read > 0)
                {
                    var head = Encoding.UTF8.GetString(buffer, 0, read);
                    var match = HtmlTitleRegex().Match(head);
                    if (match.Success)
                    {
                        cleanedTitle = ExtractInstitutionFromHtmlTitle(WebUtility.HtmlDecode(match.Groups["title"].Value));
                    }
                }
            }

            return (true, cleanedTitle);
        }
        catch
        {
            return (false, null);
        }
    }

    private static string? ExtractInstitutionFromHtmlTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            return null;
        }

        var parts = TitleSplitRegex().Split(rawTitle.Trim())
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Where(p => !IsGenericPlatformName(p) && !GenericTitleFragments.Contains(p))
            .ToList();

        if (parts.Count == 0)
        {
            return null;
        }

        return parts.OrderByDescending(p => p.Length).First();
    }

    private static string? FirstNonGeneric(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!IsGenericPlatformName(candidate))
            {
                return candidate!.Trim();
            }
        }

        return null;
    }

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return null;
    }

    [GeneratedRegex(@"<title\b[^>]*>(?<title>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTitleRegex();

    [GeneratedRegex(@"\s*(?:\||—|–| - )\s*", RegexOptions.CultureInvariant)]
    private static partial Regex TitleSplitRegex();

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
        var deviceName = $"{BrandConfig.AppName} ({Environment.MachineName})";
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

    public async Task<bool> SendHeartbeatAsync(string baseUrl, string token, CancellationToken ct = default)
    {
        try
        {
            using var request = BuildRequest(HttpMethod.Post, baseUrl, "/api/v1/auth/heartbeat", token);
            using var response = await _httpClient.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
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
        var deviceName = $"{BrandConfig.AppName} ({Environment.MachineName})";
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
                $"{BrandConfig.AppName} ({Environment.MachineName})");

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
