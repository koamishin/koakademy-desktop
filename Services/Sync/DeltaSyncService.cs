using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Sync;

/// <summary>
/// Background incremental delta synchronization engine that keeps LocalMirrorStore
/// up-to-date against GET /api/v1/admin/sync/delta with minimal WAN bandwidth (HTTP/2 + ETag 304).
/// </summary>
public sealed class DeltaSyncService
{
    private const int MaxPagesPerCycle = 8;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AppSessionContext _session;
    private readonly LocalMirrorStore _mirror;
    private readonly ConcurrentDictionary<string, bool> _endpointSupportedByHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _inFlightByScope = new(StringComparer.OrdinalIgnoreCase);

    public DeltaSyncService(
        IHttpClientFactory httpClientFactory,
        AppSessionContext session,
        LocalMirrorStore mirror)
    {
        _httpClientFactory = httpClientFactory;
        _session = session;
        _mirror = mirror;
    }

    public event EventHandler<int>? SyncApplied;

    public string CurrentScopeKey
    {
        get
        {
            var serverId = _session.ActiveServer?.Id ?? "default";
            var schoolId = _session.Context?.CurrentSchoolId?.ToString() ?? "0";
            return $"{serverId}|{schoolId}";
        }
    }

    public MirrorStatsSnapshot GetCurrentStats() => _mirror.GetStats(CurrentScopeKey);

    public async Task<int> SyncNowAsync(bool forceFull = false, CancellationToken ct = default)
    {
        if (!_session.IsAuthenticated || _session.IsDemoPreview)
        {
            return 0;
        }

        var baseUrl = _session.ActiveServer?.BaseUrl?.TrimEnd('/');
        var token = _session.AccessToken;
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(token))
        {
            return 0;
        }

        if (_endpointSupportedByHost.TryGetValue(baseUrl, out var supported) && !supported)
        {
            return 0;
        }

        var scopeKey = CurrentScopeKey;
        if (!_inFlightByScope.TryAdd(scopeKey, 1))
        {
            return 0;
        }

        try
        {
            if (forceFull)
            {
                await Task.Run(() => _mirror.ClearScope(scopeKey), ct).ConfigureAwait(false);
            }

            var totalChanged = 0;
            var cursor = forceFull ? null : await Task.Run(() => _mirror.GetCursor(scopeKey), ct).ConfigureAwait(false);
            using var client = _httpClientFactory.CreateClient("DeltaSync");

            for (var page = 0; page < MaxPagesPerCycle; page++)
            {
                if (ct.IsCancellationRequested || scopeKey != CurrentScopeKey)
                {
                    break;
                }

                var url = string.IsNullOrWhiteSpace(cursor)
                    ? $"{baseUrl}/api/v1/admin/sync/delta?limit=500&term=current"
                    : $"{baseUrl}/api/v1/admin/sync/delta?since={Uri.EscapeDataString(cursor)}&limit=500&term=current";

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (_session.Context?.CurrentSchoolId is { } schoolId)
                {
                    req.Headers.TryAddWithoutValidation("X-KoAkademy-School", schoolId.ToString());
                }

                using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
                {
                    _endpointSupportedByHost[baseUrl] = false;
                    break;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    break;
                }

                _endpointSupportedByHost[baseUrl] = true;

                // If ConditionalGetEtagHandler served a 304 cache hit, nothing changed on the VPS.
                if (resp.Headers.TryGetValues("X-KoAkademy-Cache", out var cacheTags)
                    && cacheTags.Contains("HIT-304", StringComparer.OrdinalIgnoreCase))
                {
                    break;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var envelope = await JsonSerializer.DeserializeAsync(
                    stream,
                    DeltaSyncJsonContext.Default.DeltaSyncEnvelope,
                    ct).ConfigureAwait(false);

                if (envelope?.Data is null)
                {
                    break;
                }

                var applied = await Task.Run(() => _mirror.ApplyDelta(scopeKey, envelope), ct).ConfigureAwait(false);
                totalChanged += applied;

                cursor = envelope.Meta?.NextCursor;
                if (envelope.Meta?.HasMore != true || string.IsNullOrWhiteSpace(cursor))
                {
                    break;
                }
            }

            if (totalChanged > 0)
            {
                SyncApplied?.Invoke(this, totalChanged);
            }

            return totalChanged;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch
        {
            return 0;
        }
        finally
        {
            _inFlightByScope.TryRemove(scopeKey, out _);
        }
    }
}
