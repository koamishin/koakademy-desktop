using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace KoAkademyDesktop.Services.Auth;

public sealed record SocialOAuthCallbackResult(
    bool IsSuccess,
    string? Code = null,
    string? CodeVerifier = null,
    string? ErrorMessage = null,
    bool IsCancelled = false);

public sealed class DesktopSocialOAuthService
{
    public async Task<SocialOAuthCallbackResult> AuthorizeInBrowserAsync(
        string serverBaseUrl,
        string providerKey,
        CancellationToken ct = default)
    {
        var port = GetFreeLoopbackPort();
        var callbackUrl = $"http://127.0.0.1:{port}/callback";
        var prefix = $"http://127.0.0.1:{port}/";

        var codeVerifier = GenerateBase64UrlToken(48);
        var codeChallenge = ComputeS256Challenge(codeVerifier);
        var state = GenerateBase64UrlToken(24);

        var authorizeUrl = $"{serverBaseUrl.TrimEnd('/')}/api/v1/auth/social/{Uri.EscapeDataString(providerKey)}/redirect"
            + $"?code_challenge={Uri.EscapeDataString(codeChallenge)}"
            + $"&desktop_redirect={Uri.EscapeDataString(callbackUrl)}"
            + $"&desktop_state={Uri.EscapeDataString(state)}";

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);

        try
        {
            listener.Start();
        }
        catch (Exception ex)
        {
            return new SocialOAuthCallbackResult(false, ErrorMessage: $"Could not start local sign-in listener: {ex.Message}");
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = authorizeUrl,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            return new SocialOAuthCallbackResult(false, ErrorMessage: $"Could not open browser for sign-in: {ex.Message}");
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(TimeSpan.FromMinutes(3));

        using var registration = linkedCts.Token.Register(() =>
        {
            try
            {
                listener.Stop();
            }
            catch
            {
                // Ignore listener stop races on cancellation.
            }
        });

        try
        {
            while (!linkedCts.Token.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync();
                if (!string.Equals(context.Request.Url?.AbsolutePath, "/callback", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue;
                }

                var query = ParseQuery(context.Request.Url?.Query);
                query.TryGetValue("state", out var returnedState);
                query.TryGetValue("code", out var code);
                query.TryGetValue("error", out var error);

                var stateMatches = !string.IsNullOrWhiteSpace(returnedState)
                    && CryptographicOperations.FixedTimeEquals(
                        Encoding.UTF8.GetBytes(returnedState),
                        Encoding.UTF8.GetBytes(state));

                if (!stateMatches)
                {
                    await WriteBrowserResponseAsync(context.Response, false, "Sign-in session mismatch. Please try again from KoAkademy.");
                    return new SocialOAuthCallbackResult(false, ErrorMessage: "Social sign-in state mismatch. Please try again.");
                }

                if (!string.IsNullOrWhiteSpace(error))
                {
                    await WriteBrowserResponseAsync(context.Response, false, error);
                    return new SocialOAuthCallbackResult(false, ErrorMessage: error);
                }

                if (string.IsNullOrWhiteSpace(code))
                {
                    await WriteBrowserResponseAsync(context.Response, false, "No sign-in code was returned.");
                    return new SocialOAuthCallbackResult(false, ErrorMessage: "No sign-in code was returned by the server.");
                }

                await WriteBrowserResponseAsync(context.Response, true, "You can close this tab and return to KoAkademy.");
                return new SocialOAuthCallbackResult(true, Code: code, CodeVerifier: codeVerifier);
            }

            return new SocialOAuthCallbackResult(false, IsCancelled: true, ErrorMessage: "Sign-in cancelled.");
        }
        catch (HttpListenerException) when (linkedCts.IsCancellationRequested)
        {
            return new SocialOAuthCallbackResult(
                false,
                IsCancelled: ct.IsCancellationRequested,
                ErrorMessage: ct.IsCancellationRequested ? "Sign-in cancelled." : "Browser sign-in timed out. Please try again.");
        }
        catch (ObjectDisposedException) when (linkedCts.IsCancellationRequested)
        {
            return new SocialOAuthCallbackResult(false, IsCancelled: true, ErrorMessage: "Sign-in cancelled.");
        }
        catch (Exception ex)
        {
            return new SocialOAuthCallbackResult(false, ErrorMessage: $"Social sign-in failed: {ex.Message}");
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    private static string GenerateBase64UrlToken(int byteLength)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string ComputeS256Challenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(verifier));
        return Convert.ToBase64String(hash)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static Dictionary<string, string> ParseQuery(string? query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return result;
        }

        var trimmed = query.TrimStart('?');
        foreach (var part in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
            var val = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            result[key] = val;
        }

        return result;
    }

    private static async Task WriteBrowserResponseAsync(HttpListenerResponse response, bool success, string subtitle)
    {
        var title = success ? "Signed in to KoAkademy" : "Could not complete sign-in";
        var safeSubtitle = WebUtility.HtmlEncode(subtitle);
        var accent = success ? "#F59E0B" : "#E11D48";

        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1" />
                <title>{{title}}</title>
                <style>
                    body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif;background:#18181b;color:#f4f4f5;}
                    .card{max-width:380px;padding:32px;border-radius:14px;background:#242428;border:1px solid rgba(255,255,255,.08);text-align:center;}
                    .mark{width:38px;height:38px;margin:0 auto 16px;border-radius:10px;background:{{accent}};color:#18181b;font-weight:700;font-size:20px;line-height:38px;}
                    h1{margin:0 0 8px;font-size:18px;font-weight:600;}
                    p{margin:0;font-size:13.5px;line-height:1.5;color:#a1a1aa;}
                </style>
            </head>
            <body>
                <main class="card">
                    <div class="mark">K</div>
                    <h1>{{title}}</h1>
                    <p>{{safeSubtitle}}</p>
                </main>
            </body>
            </html>
            """;

        var buffer = Encoding.UTF8.GetBytes(html);
        response.StatusCode = success ? 200 : 400;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = buffer.Length;
        await response.OutputStream.WriteAsync(buffer);
        response.Close();
    }
}
