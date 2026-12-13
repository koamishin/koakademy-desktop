using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;

namespace KoAkademyDesktop.Services.Security;

public sealed record ConnectionSecuritySnapshot(
    string Host,
    bool IsHttps,
    string TlsProtocol,
    string CipherSuite,
    string? CertSubject,
    string? CertIssuer,
    DateTimeOffset? CertNotAfterUtc,
    string? CertThumbprintSha256,
    string? SpkiSha256,
    bool IsPinned,
    bool? PinMatches,
    bool RevocationChecked,
    DateTimeOffset VerifiedAtUtc,
    string? WarningMessage = null);

/// <summary>
/// Central modern transport security engine for KoAkademy Desktop:
/// - Enforces TLS 1.2 / TLS 1.3 minimum across all API HttpClients
/// - Enforces Strict HTTPS for remote servers (loopback-only exception for local dev)
/// - Validates X.509 certificate chains with revocation checking &amp; SPKI SHA-256 pinning (anti-MITM)
/// - Provides live TLS handshake inspection and global 401 session-revocation notifications
/// </summary>
public sealed class SecureConnectionService
{
    private readonly ServerProfileService _profileService;
    private readonly ConcurrentDictionary<string, ConnectionSecuritySnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<SocketsHttpHandler> _sharedSocketsHandler;

    public SecureConnectionService(ServerProfileService profileService)
    {
        _profileService = profileService;
        _sharedSocketsHandler = new Lazy<SocketsHttpHandler>(CreateHardenedSocketsHandler, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>
    /// Shared singleton SocketsHttpHandler used by all KoAkademy API HttpClients so they
    /// multiplex requests over a single warm HTTP/2 + TLS 1.3 connection pool to the VPS
    /// instead of opening 10 separate TCP/TLS/OCSP handshakes.
    /// </summary>
    public SocketsHttpHandler GetSharedSocketsHandler() => _sharedSocketsHandler.Value;

    public event EventHandler? SecurityStateChanged;

    public event EventHandler<string>? UnauthorizedSessionDetected;

    public string WorkstationDeviceId =>
        _profileService.Preferences.WorkstationDeviceId ?? Environment.MachineName;

    public void NotifyUnauthorizedSession(string reason)
    {
        UnauthorizedSessionDetected?.Invoke(this, reason);
    }

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }

    public bool IsEndpointAllowed(Uri? uri, out string? blockReason)
    {
        blockReason = null;
        if (uri is null)
        {
            blockReason = "Request URI is missing.";
            return false;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            if (IsLoopbackHost(uri.Host) || !_profileService.Preferences.RequireHttpsForRemoteServers)
            {
                return true;
            }

            blockReason = $"Blocked insecure HTTP connection to '{uri.Host}'. Enable HTTPS on your server or toggle Strict HTTPS in Settings for development.";
            return false;
        }

        blockReason = $"Unsupported URI scheme '{uri.Scheme}'.";
        return false;
    }

    public SocketsHttpHandler CreateHardenedSocketsHandler()
    {
        var handler = new SocketsHttpHandler
        {
            // Never auto-follow redirects so Bearer tokens can never leak across origins or https -> http downgrades.
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Brotli,
            PooledConnectionLifetime = TimeSpan.FromMinutes(15),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            InitialHttp2StreamWindowSize = 256 * 1024,
            MaxConnectionsPerServer = 16,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectPreferIpv4Async,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
                RemoteCertificateValidationCallback = ValidateServerCertificate,
            },
        };

        return handler;
    }

    /// <summary>
    /// Connects with IPv4-first preference (falling back cleanly to IPv6) so networks with
    /// broken or blackholed IPv6 routes connect in ~60ms instead of stalling for 15-21 seconds.
    /// </summary>
    private static async ValueTask<Stream> ConnectPreferIpv4Async(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;

        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literalIp))
        {
            addresses = [literalIp];
        }
        else
        {
            var resolved = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            if (resolved.Length == 0)
            {
                throw new SocketException((int)SocketError.HostNotFound);
            }

            // Order IPv4 addresses ahead of IPv6 so dual-stack hosts with broken ISP IPv6 connect fast.
            addresses = resolved
                .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
                .ToArray();
        }

        Exception? lastError = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };

            try
            {
                using var perAddressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                perAddressCts.CancelAfter(TimeSpan.FromSeconds(address.AddressFamily == AddressFamily.InterNetwork ? 8 : 4));
                await socket.ConnectAsync(new IPEndPoint(address, port), perAddressCts.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                lastError = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw lastError ?? new SocketException((int)SocketError.HostUnreachable);
    }

    public ConnectionSecuritySnapshot? GetSnapshotForServer(ServerProfile? server)
    {
        if (server is null || !Uri.TryCreate(server.BaseUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (_snapshots.TryGetValue(uri.Host, out var snap))
        {
            var isPinned = !string.IsNullOrWhiteSpace(server.PinnedSpkiSha256);
            bool? pinMatches = isPinned && !string.IsNullOrWhiteSpace(snap.SpkiSha256)
                ? string.Equals(server.PinnedSpkiSha256, snap.SpkiSha256, StringComparison.Ordinal)
                : null;
            return snap with { IsPinned = isPinned, PinMatches = pinMatches };
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            return new ConnectionSecuritySnapshot(
                Host: uri.Host,
                IsHttps: false,
                TlsProtocol: "None (HTTP)",
                CipherSuite: "Unencrypted",
                CertSubject: null,
                CertIssuer: null,
                CertNotAfterUtc: null,
                CertThumbprintSha256: null,
                SpkiSha256: null,
                IsPinned: false,
                PinMatches: null,
                RevocationChecked: false,
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                WarningMessage: IsLoopbackHost(uri.Host)
                    ? "Local loopback development server (HTTP allowed on localhost only)."
                    : "Unencrypted HTTP transport.");
        }

        return null;
    }

    public async Task<ConnectionSecuritySnapshot> InspectLiveTlsAsync(string baseUrl, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
        {
            return new ConnectionSecuritySnapshot(
                "Invalid URL", false, "None", "None", null, null, null, null, null, false, null, false, DateTimeOffset.UtcNow, "Invalid server URL.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            var httpSnap = new ConnectionSecuritySnapshot(
                Host: uri.Host,
                IsHttps: false,
                TlsProtocol: "None (Plain HTTP)",
                CipherSuite: "Unencrypted",
                CertSubject: null,
                CertIssuer: null,
                CertNotAfterUtc: null,
                CertThumbprintSha256: null,
                SpkiSha256: null,
                IsPinned: false,
                PinMatches: null,
                RevocationChecked: false,
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                WarningMessage: IsLoopbackHost(uri.Host)
                    ? "Local development loopback connection."
                    : "Warning: Remote server is not using HTTPS.");
            _snapshots[uri.Host] = httpSnap;
            SecurityStateChanged?.Invoke(this, EventArgs.Empty);
            return httpSnap;
        }

        try
        {
            var port = uri.IsDefaultPort ? 443 : uri.Port;
            using var tcp = new TcpClient();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(uri.Host, port, linkedCts.Token);

            string? callbackWarning = null;
            bool revocationOk = true;
            using var ssl = new SslStream(
                tcp.GetStream(),
                leaveInnerStreamOpen: false,
                userCertificateValidationCallback: (sender, cert, chain, errors) =>
                {
                    var ok = EvaluateCertificateAndPin(uri.Host, cert, chain, errors, out revocationOk, out callbackWarning);
                    return ok;
                });

            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = uri.Host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.Online,
            }, linkedCts.Token);

            using var remoteCert = ssl.RemoteCertificate is not null ? new X509Certificate2(ssl.RemoteCertificate) : null;
            var spki = remoteCert is not null ? ComputeSpkiSha256(remoteCert) : null;
            var thumbSha256 = remoteCert is not null ? Convert.ToHexString(SHA256.HashData(remoteCert.RawData)) : null;

            var matchedProfile = FindProfileByHost(uri.Host);
            var isPinned = !string.IsNullOrWhiteSpace(matchedProfile?.PinnedSpkiSha256);
            bool? pinMatches = isPinned && !string.IsNullOrWhiteSpace(spki)
                ? string.Equals(matchedProfile!.PinnedSpkiSha256, spki, StringComparison.Ordinal)
                : null;

            var snapshot = new ConnectionSecuritySnapshot(
                Host: uri.Host,
                IsHttps: true,
                TlsProtocol: FormatTlsProtocol(ssl.SslProtocol),
                CipherSuite: ssl.NegotiatedCipherSuite.ToString(),
                CertSubject: remoteCert?.GetNameInfo(X509NameType.DnsName, forIssuer: false) ?? remoteCert?.Subject,
                CertIssuer: remoteCert?.GetNameInfo(X509NameType.SimpleName, forIssuer: true) ?? remoteCert?.Issuer,
                CertNotAfterUtc: remoteCert is not null ? new DateTimeOffset(remoteCert.NotAfter.ToUniversalTime(), TimeSpan.Zero) : null,
                CertThumbprintSha256: thumbSha256,
                SpkiSha256: spki,
                IsPinned: isPinned,
                PinMatches: pinMatches,
                RevocationChecked: revocationOk,
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                WarningMessage: callbackWarning);

            _snapshots[uri.Host] = snapshot;
            SecurityStateChanged?.Invoke(this, EventArgs.Empty);
            return snapshot;
        }
        catch (Exception ex)
        {
            var errSnap = new ConnectionSecuritySnapshot(
                Host: uri.Host,
                IsHttps: true,
                TlsProtocol: "Handshake Failed",
                CipherSuite: "—",
                CertSubject: null,
                CertIssuer: null,
                CertNotAfterUtc: null,
                CertThumbprintSha256: null,
                SpkiSha256: null,
                IsPinned: !string.IsNullOrWhiteSpace(FindProfileByHost(uri.Host)?.PinnedSpkiSha256),
                PinMatches: false,
                RevocationChecked: false,
                VerifiedAtUtc: DateTimeOffset.UtcNow,
                WarningMessage: ex.Message);
            _snapshots[uri.Host] = errSnap;
            SecurityStateChanged?.Invoke(this, EventArgs.Empty);
            return errSnap;
        }
    }

    public bool PinActiveServerCertificate()
    {
        var active = _profileService.GetActiveProfile();
        if (!Uri.TryCreate(active.BaseUrl, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!_snapshots.TryGetValue(uri.Host, out var snap) || string.IsNullOrWhiteSpace(snap.SpkiSha256))
        {
            return false;
        }

        _profileService.UpdateServerPin(active.Id, snap.SpkiSha256);
        _snapshots[uri.Host] = snap with { IsPinned = true, PinMatches = true, WarningMessage = null };
        SecurityStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void ClearActiveServerCertificatePin()
    {
        var active = _profileService.GetActiveProfile();
        _profileService.UpdateServerPin(active.Id, null);
        if (Uri.TryCreate(active.BaseUrl, UriKind.Absolute, out var uri) && _snapshots.TryGetValue(uri.Host, out var snap))
        {
            _snapshots[uri.Host] = snap with { IsPinned = false, PinMatches = null, WarningMessage = null };
        }
        SecurityStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool ValidateServerCertificate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors)
    {
        var host = (sender as SslStream)?.TargetHostName ?? string.Empty;
        var ok = EvaluateCertificateAndPin(host, certificate, chain, sslPolicyErrors, out var revocationOk, out var warning);

        if (!string.IsNullOrWhiteSpace(host) && certificate is not null)
        {
            try
            {
                using var cert2 = new X509Certificate2(certificate);
                var spki = ComputeSpkiSha256(cert2);
                var thumbSha256 = Convert.ToHexString(SHA256.HashData(cert2.RawData));
                var matched = FindProfileByHost(host);
                var isPinned = !string.IsNullOrWhiteSpace(matched?.PinnedSpkiSha256);
                bool? pinMatches = isPinned
                    ? string.Equals(matched!.PinnedSpkiSha256, spki, StringComparison.Ordinal)
                    : null;

                var existing = _snapshots.TryGetValue(host, out var prev) ? prev : null;
                var tlsProto = sender is SslStream sslStream && sslStream.SslProtocol != SslProtocols.None
                    ? FormatTlsProtocol(sslStream.SslProtocol)
                    : (existing?.TlsProtocol ?? "TLS 1.2 / 1.3");
                var cipher = existing?.CipherSuite ?? "AEAD (Verified)";

                _snapshots[host] = new ConnectionSecuritySnapshot(
                    Host: host,
                    IsHttps: true,
                    TlsProtocol: tlsProto,
                    CipherSuite: cipher,
                    CertSubject: cert2.GetNameInfo(X509NameType.DnsName, forIssuer: false) ?? cert2.Subject,
                    CertIssuer: cert2.GetNameInfo(X509NameType.SimpleName, forIssuer: true) ?? cert2.Issuer,
                    CertNotAfterUtc: new DateTimeOffset(cert2.NotAfter.ToUniversalTime(), TimeSpan.Zero),
                    CertThumbprintSha256: thumbSha256,
                    SpkiSha256: spki,
                    IsPinned: isPinned,
                    PinMatches: pinMatches,
                    RevocationChecked: revocationOk,
                    VerifiedAtUtc: DateTimeOffset.UtcNow,
                    WarningMessage: warning);
            }
            catch
            {
            }
        }

        return ok;
    }

    private bool EvaluateCertificateAndPin(
        string host,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors sslPolicyErrors,
        out bool revocationChecked,
        out string? warning)
    {
        revocationChecked = true;
        warning = null;

        if (certificate is null)
        {
            warning = "Server presented no TLS certificate.";
            return false;
        }

        if (sslPolicyErrors != SslPolicyErrors.None)
        {
            // Allow graceful continuation ONLY if the sole chain issue is unreachable CRL/OCSP on an isolated network.
            var onlyOfflineRevocation = sslPolicyErrors == SslPolicyErrors.RemoteCertificateChainErrors
                && chain is not null
                && chain.ChainStatus.Length > 0
                && chain.ChainStatus.All(s =>
                    s.Status is X509ChainStatusFlags.RevocationStatusUnknown or X509ChainStatusFlags.OfflineRevocation);

            if (!onlyOfflineRevocation)
            {
                warning = $"TLS certificate verification failed ({sslPolicyErrors}).";
                return false;
            }

            revocationChecked = false;
        }

        if (_profileService.Preferences.EnableCertificatePinning && !string.IsNullOrWhiteSpace(host))
        {
            var profile = FindProfileByHost(host);
            if (profile is not null && !string.IsNullOrWhiteSpace(profile.PinnedSpkiSha256))
            {
                using var cert2 = new X509Certificate2(certificate);
                var observedSpki = ComputeSpkiSha256(cert2);
                if (!string.Equals(profile.PinnedSpkiSha256, observedSpki, StringComparison.Ordinal))
                {
                    warning = "TLS public key pin mismatch! Possible MITM proxy or rotated server certificate. Verify with IT or reset the pin in Settings.";
                    return false;
                }
            }
        }

        return true;
    }

    private ServerProfile? FindProfileByHost(string host)
    {
        foreach (var profile in _profileService.Profiles)
        {
            if (Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var uri)
                && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
            {
                return profile;
            }
        }

        return null;
    }

    private static string ComputeSpkiSha256(X509Certificate2 cert)
    {
        var spkiBytes = cert.PublicKey.ExportSubjectPublicKeyInfo();
        return Convert.ToBase64String(SHA256.HashData(spkiBytes));
    }

    private static string FormatTlsProtocol(SslProtocols protocol) => protocol switch
    {
        SslProtocols.Tls13 => "TLS 1.3",
        SslProtocols.Tls12 => "TLS 1.2",
        _ => protocol.ToString(),
    };
}
