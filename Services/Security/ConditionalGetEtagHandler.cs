using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace KoAkademyDesktop.Services.Security;

/// <summary>
/// Thread-safe, tenant-and-token-scoped in-memory ETag response store that enables
/// transparent HTTP conditional GETs (If-None-Match -> 304 Not Modified) across all
/// KoAkademy API HttpClients so unchanged WAN reads transfer 0 payload bytes.
/// </summary>
public sealed class DesktopEtagCache
{
    private const int MaxEntries = 128;
    private const int MaxCachedBodyBytes = 2 * 1024 * 1024; // 2 MB cap

    private sealed record CachedEntry(
        string ETag,
        byte[] Body,
        string MediaType,
        string? CharSet,
        DateTimeOffset StoredAtUtc);

    private readonly ConcurrentDictionary<string, CachedEntry> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public bool TryGet(string key, out string etag, out byte[] body, out string mediaType, out string? charSet)
    {
        if (_entries.TryGetValue(key, out var entry))
        {
            etag = entry.ETag;
            body = entry.Body;
            mediaType = entry.MediaType;
            charSet = entry.CharSet;
            return true;
        }

        etag = string.Empty;
        body = [];
        mediaType = "application/json";
        charSet = "utf-8";
        return false;
    }

    public void Put(string key, string etag, byte[] body, string mediaType, string? charSet)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(etag) || body.Length > MaxCachedBodyBytes)
        {
            return;
        }

        if (_entries.Count >= MaxEntries)
        {
            // Evict oldest quarter instead of wiping everything
            var toDrop = _entries
                .OrderBy(kv => kv.Value.StoredAtUtc)
                .Take(MaxEntries / 4)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var oldKey in toDrop)
            {
                _entries.TryRemove(oldKey, out _);
            }
        }

        _entries[key] = new CachedEntry(etag, body, mediaType, charSet, DateTimeOffset.UtcNow);
    }

    public void Clear() => _entries.Clear();

    public static string BuildCacheKey(HttpRequestMessage request)
    {
        var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
        var authParam = request.Headers.Authorization?.Parameter ?? string.Empty;
        var authHash = string.IsNullOrEmpty(authParam)
            ? "anon"
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(authParam)))[..16];

        var school = request.Headers.TryGetValues("X-KoAkademy-School", out var vals)
            ? vals.FirstOrDefault() ?? "0"
            : "0";

        return $"{authHash}|{school}|{uri}";
    }
}

/// <summary>
/// Outbound DelegatingHandler that attaches If-None-Match on cacheable GET requests
/// and seamlessly materializes 304 Not Modified responses from DesktopEtagCache as 200 OK.
/// </summary>
public sealed class ConditionalGetEtagHandler : DelegatingHandler
{
    private readonly DesktopEtagCache _cache;

    public ConditionalGetEtagHandler(DesktopEtagCache cache)
    {
        _cache = cache;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is null || request.Headers.IfNoneMatch.Count > 0)
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var key = DesktopEtagCache.BuildCacheKey(request);
        var hadCached = _cache.TryGet(key, out var cachedEtag, out var cachedBody, out var cachedMediaType, out var cachedCharSet);

        if (hadCached && EntityTagHeaderValue.TryParse(cachedEtag, out var parsedEtag))
        {
            request.Headers.IfNoneMatch.Add(parsedEtag);
        }

        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotModified && hadCached)
        {
            var replayed = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Version = response.Version,
                Content = new ByteArrayContent(cachedBody),
            };
            replayed.Content.Headers.ContentType = new MediaTypeHeaderValue(cachedMediaType)
            {
                CharSet = cachedCharSet,
            };
            if (response.Headers.ETag is not null)
            {
                replayed.Headers.ETag = response.Headers.ETag;
            }
            else if (EntityTagHeaderValue.TryParse(cachedEtag, out var replayTag))
            {
                replayed.Headers.ETag = replayTag;
            }
            replayed.Headers.TryAddWithoutValidation("X-KoAkademy-Cache", "HIT-304");
            response.Dispose();
            return replayed;
        }

        if (response.StatusCode == HttpStatusCode.OK
            && response.Headers.ETag is { } responseEtag
            && response.Content is not null)
        {
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/json";
            if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                var charSet = response.Content.Headers.ContentType?.CharSet;
                _cache.Put(key, responseEtag.ToString(), bytes, mediaType, charSet);

                // Replace content with a fresh ByteArrayContent so downstream stream readers can read from position 0
                var newContent = new ByteArrayContent(bytes);
                newContent.Headers.ContentType = new MediaTypeHeaderValue(mediaType)
                {
                    CharSet = charSet,
                };
                response.Content = newContent;
            }
        }

        return response;
    }
}
