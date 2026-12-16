using System.Net;
using System.Reflection;
using KoAkademyDesktop.Core.Branding;

namespace KoAkademyDesktop.Services.Security;

/// <summary>
/// Outbound security handler attached to every KoAkademy API HttpClient:
/// - Enforces Strict HTTPS on remote hosts before any request leaves the device
/// - Adds consistent client identity headers (User-Agent, X-KoAkademy-Client, X-KoAkademy-Device-Id)
/// - Safely follows same-origin HTTPS-only redirects without ever leaking Bearer tokens across origins or HTTP downgrades
/// - Intercepts 401 Unauthorized on authenticated calls so revoked/expired sessions are handled gracefully
/// </summary>
public sealed class SecureApiDelegatingHandler : DelegatingHandler
{
    private const int MaxSameOriginRedirects = 3;

    private static readonly string AppVersion =
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.35.0";

    internal static string ClientAppVersion => AppVersion;

    internal static string ClientAppVariant => BrandConfig.IsWhiteLabelBuild ? "whitelabel" : "official";

    private readonly SecureConnectionService _securityService;

    public SecureApiDelegatingHandler(SecureConnectionService securityService)
    {
        _securityService = securityService;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!_securityService.IsEndpointAllowed(request.RequestUri, out var blockReason))
        {
            throw new HttpRequestException(blockReason ?? "Blocked insecure server endpoint.");
        }

        ApplyStandardSecurityHeaders(request);
        ApplyHttp2Defaults(request);

        var currentRequest = request;
        var redirects = 0;

        while (true)
        {
            var response = await base.SendAsync(currentRequest, cancellationToken).ConfigureAwait(false);

            if (IsRedirectStatus(response.StatusCode)
                && response.Headers.Location is not null
                && redirects < MaxSameOriginRedirects
                && currentRequest.RequestUri is not null
                && (currentRequest.Method == HttpMethod.Get || currentRequest.Method == HttpMethod.Head))
            {
                var nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentRequest.RequestUri, response.Headers.Location);

                // Never allow HTTPS -> HTTP downgrade or cross-origin redirect with Authorization attached.
                var wasHttps = string.Equals(currentRequest.RequestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
                var isHttps = string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
                var sameOrigin = string.Equals(currentRequest.RequestUri.Host, nextUri.Host, StringComparison.OrdinalIgnoreCase)
                    && currentRequest.RequestUri.Port == nextUri.Port;

                if ((wasHttps && !isHttps) || !sameOrigin || !_securityService.IsEndpointAllowed(nextUri, out _))
                {
                    return response;
                }

                response.Dispose();
                var nextReq = new HttpRequestMessage(currentRequest.Method, nextUri);
                ApplyHttp2Defaults(nextReq);
                foreach (var header in currentRequest.Headers)
                {
                    nextReq.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                currentRequest = nextReq;
                redirects++;
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized
                && currentRequest.Headers.Authorization is not null
                && !IsAuthEndpoint(currentRequest.RequestUri))
            {
                _securityService.NotifyUnauthorizedSession(
                    "Your session expired or was revoked from another device. Please sign in again.");
            }

            return response;
        }
    }

    private static void ApplyHttp2Defaults(HttpRequestMessage request)
    {
        if (request.Version == HttpVersion.Version11)
        {
            request.Version = HttpVersion.Version20;
            request.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        }
    }

    private void ApplyStandardSecurityHeaders(HttpRequestMessage request)
    {
        if (!request.Headers.Contains("User-Agent"))
        {
            request.Headers.TryAddWithoutValidation("User-Agent", $"KoAkademyDesktop/{AppVersion} (Windows)");
        }

        if (!request.Headers.Contains("X-KoAkademy-Client"))
        {
            request.Headers.TryAddWithoutValidation("X-KoAkademy-Client", "windows-desktop");
        }

        if (!request.Headers.Contains("X-KoAkademy-App-Version"))
        {
            request.Headers.TryAddWithoutValidation("X-KoAkademy-App-Version", AppVersion);
        }

        if (!request.Headers.Contains("X-KoAkademy-App-Variant"))
        {
            request.Headers.TryAddWithoutValidation("X-KoAkademy-App-Variant", ClientAppVariant);
        }

        if (!request.Headers.Contains("X-KoAkademy-Device-Id"))
        {
            request.Headers.TryAddWithoutValidation("X-KoAkademy-Device-Id", _securityService.WorkstationDeviceId);
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool IsAuthEndpoint(Uri? uri)
    {
        var path = uri?.AbsolutePath ?? string.Empty;
        return path.Contains("/auth/login", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/auth/challenge", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/auth/logout", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/desktop/bootstrap", StringComparison.OrdinalIgnoreCase);
    }
}
