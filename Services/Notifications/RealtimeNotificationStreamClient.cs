using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Security;

namespace KoAkademyDesktop.Services.Notifications;

public enum RealtimeConnectionState
{
    Disabled,
    Connecting,
    Connected,
    Reconnecting,
}

/// <summary>
/// Trim-safe Pusher Protocol v7 / Laravel Reverb WebSocket client that authenticates
/// private user notification channels via Sanctum Bearer auth (<c>/api/v1/broadcasting/auth</c>)
/// and streams realtime server notifications as they arrive.
/// </summary>
public sealed class RealtimeNotificationStreamClient
{
    private const int MaxIncomingMessageBytes = 256 * 1024;
    private const string OnlinePresenceChannel = "presence-online-users";
    private static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(30);

    private readonly IHttpClientFactory _httpClientFactory;

    public RealtimeNotificationStreamClient(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public async Task RunAsync(
        string serverBaseUrl,
        string bearerToken,
        NotificationRealtimeConfigDto config,
        bool allowInsecureRemote,
        Action<RealtimeConnectionState> onStateChanged,
        Action<NotificationItemDto?> onNotificationReceived,
        CancellationToken ct)
    {
        if (!config.IsUsable
            || string.IsNullOrWhiteSpace(serverBaseUrl)
            || string.IsNullOrWhiteSpace(bearerToken))
        {
            onStateChanged(RealtimeConnectionState.Disabled);
            return;
        }

        if (!TryBuildWebSocketUri(config, allowInsecureRemote, out var wsUri))
        {
            onStateChanged(RealtimeConnectionState.Disabled);
            return;
        }

        var attempt = 0;

        while (!ct.IsCancellationRequested)
        {
            onStateChanged(attempt == 0
                ? RealtimeConnectionState.Connecting
                : RealtimeConnectionState.Reconnecting);

            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);

            using var sendGate = new SemaphoreSlim(1, 1);
            using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? pingTask = null;

            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await ws.ConnectAsync(wsUri, connectCts.Token);

                var pingInterval = DefaultPingInterval;
                pingTask = RunPingLoopAsync(ws, sendGate, () => pingInterval, connectionCts.Token);

                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var text = await ReceiveTextMessageAsync(ws, ct);
                    if (text is null)
                    {
                        break;
                    }

                    var (eventName, dataRaw) = ParsePusherEnvelope(text);
                    if (string.IsNullOrWhiteSpace(eventName))
                    {
                        continue;
                    }

                    if (string.Equals(eventName, "pusher:connection_established", StringComparison.Ordinal))
                    {
                        var (socketId, activityTimeoutSeconds) = ParseConnectionEstablished(dataRaw);
                        if (activityTimeoutSeconds is >= 25 and <= 110)
                        {
                            pingInterval = TimeSpan.FromSeconds(Math.Max(25, activityTimeoutSeconds.Value - 10));
                        }

                        if (!string.IsNullOrWhiteSpace(socketId))
                        {
                            var subscribed = await SubscribeChannelAsync(
                                ws,
                                sendGate,
                                serverBaseUrl,
                                bearerToken,
                                config,
                                socketId,
                                ct);

                            if (!subscribed)
                            {
                                break;
                            }

                            // Best-effort join of Laravel Reverb's global online presence channel
                            // so Desktop users appear immediately alongside Web users.
                            if (!string.Equals(config.Channel?.Trim(), OnlinePresenceChannel, StringComparison.OrdinalIgnoreCase))
                            {
                                await TrySubscribeOptionalChannelAsync(
                                    ws,
                                    sendGate,
                                    serverBaseUrl,
                                    bearerToken,
                                    config.AuthEndpoint,
                                    socketId,
                                    OnlinePresenceChannel,
                                    ct);
                            }
                        }
                    }
                    else if (string.Equals(eventName, "pusher_internal:subscription_succeeded", StringComparison.Ordinal))
                    {
                        attempt = 0;
                        onStateChanged(RealtimeConnectionState.Connected);
                    }
                    else if (string.Equals(eventName, "pusher:pong", StringComparison.Ordinal))
                    {
                        // Keepalive acknowledged.
                    }
                    else if (string.Equals(eventName, "pusher:error", StringComparison.Ordinal))
                    {
                        var errorCode = ParsePusherErrorCode(dataRaw);
                        if (errorCode is >= 4000 and <= 4099)
                        {
                            // Permanent configuration or authorization rejection (e.g., invalid key).
                            onStateChanged(RealtimeConnectionState.Disabled);
                            return;
                        }
                    }
                    else if (!eventName.StartsWith("pusher:", StringComparison.Ordinal)
                             && !eventName.StartsWith("pusher_internal:", StringComparison.Ordinal))
                    {
                        if (eventName.EndsWith(".progress", StringComparison.OrdinalIgnoreCase))
                        {
                            // Ignore background job progress ticks; notify only on actual notifications.
                            continue;
                        }

                        var parsed = ParseRealtimeBroadcastNotification(eventName, dataRaw);
                        onNotificationReceived(parsed);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Transient disconnect or network error; fall through to exponential backoff.
            }
            finally
            {
                connectionCts.Cancel();
                if (pingTask is not null)
                {
                    try { await pingTask; } catch { }
                }

                if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", closeCts.Token);
                    }
                    catch
                    {
                    }
                }
            }

            if (ct.IsCancellationRequested)
            {
                break;
            }

            attempt++;
            onStateChanged(RealtimeConnectionState.Reconnecting);

            var delaySeconds = attempt switch
            {
                1 => 3,
                2 => 6,
                3 => 12,
                _ => 25,
            };

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<bool> SubscribeChannelAsync(
        ClientWebSocket ws,
        SemaphoreSlim sendGate,
        string serverBaseUrl,
        string bearerToken,
        NotificationRealtimeConfigDto config,
        string socketId,
        CancellationToken ct)
    {
        var channel = config.Channel!.Trim();
        var requiresAuth = channel.StartsWith("private-", StringComparison.OrdinalIgnoreCase)
            || channel.StartsWith("presence-", StringComparison.OrdinalIgnoreCase);

        string? authToken = null;
        string? channelData = null;

        if (requiresAuth)
        {
            var auth = await AuthorizeChannelAsync(
                serverBaseUrl,
                bearerToken,
                config.AuthEndpoint,
                socketId,
                channel,
                ct);

            if (string.IsNullOrWhiteSpace(auth.AuthToken))
            {
                return false;
            }

            authToken = auth.AuthToken;
            channelData = auth.ChannelData;
        }

        var payload = BuildSubscribePayload(channel, authToken, channelData);
        await SendTextAsync(ws, sendGate, payload, ct);
        return true;
    }

    private async Task TrySubscribeOptionalChannelAsync(
        ClientWebSocket ws,
        SemaphoreSlim sendGate,
        string serverBaseUrl,
        string bearerToken,
        string? authEndpoint,
        string socketId,
        string channelName,
        CancellationToken ct)
    {
        try
        {
            var auth = await AuthorizeChannelAsync(
                serverBaseUrl,
                bearerToken,
                authEndpoint,
                socketId,
                channelName,
                ct);

            if (string.IsNullOrWhiteSpace(auth.AuthToken))
            {
                return;
            }

            var payload = BuildSubscribePayload(channelName, auth.AuthToken, auth.ChannelData);
            await SendTextAsync(ws, sendGate, payload, ct);
        }
        catch
        {
            // Presence channel membership is best-effort; never interrupt notifications.
        }
    }

    private async Task<(string? AuthToken, string? ChannelData)> AuthorizeChannelAsync(
        string serverBaseUrl,
        string bearerToken,
        string? authEndpoint,
        string socketId,
        string channelName,
        CancellationToken ct)
    {
        var endpointUri = ResolveSafeAuthEndpoint(serverBaseUrl, authEndpoint);
        if (endpointUri is null)
        {
            return (null, null);
        }

        try
        {
            var client = _httpClientFactory.CreateClient("RealtimeAuth");
            client.Timeout = TimeSpan.FromSeconds(10);

            using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            request.Headers.Add("X-KoAkademy-Client", "windows-desktop");
            request.Headers.Add("X-KoAkademy-App-Version", SecureApiDelegatingHandler.ClientAppVersion);
            request.Headers.Add("X-KoAkademy-App-Variant", SecureApiDelegatingHandler.ClientAppVariant);

            var bodyJson = BuildAuthRequestPayload(socketId, channelName);
            request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null);
            }

            var text = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(text))
            {
                return (null, null);
            }

            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var authToken = GetOptionalString(doc.RootElement, "auth");
            var channelData = GetOptionalString(doc.RootElement, "channel_data");
            return (authToken, channelData);
        }
        catch
        {
            return (null, null);
        }
    }

    private static async Task RunPingLoopAsync(
        ClientWebSocket ws,
        SemaphoreSlim sendGate,
        Func<TimeSpan> getInterval,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await Task.Delay(getInterval(), ct);
                if (ws.State != WebSocketState.Open)
                {
                    break;
                }

                await SendTextAsync(ws, sendGate, """{"event":"pusher:ping","data":{}}""", ct);
            }
        }
        catch
        {
        }
    }

    private static async Task SendTextAsync(ClientWebSocket ws, SemaphoreSlim sendGate, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await sendGate.WaitAsync(ct);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
            }
        }
        finally
        {
            sendGate.Release();
        }
    }

    private static async Task<string?> ReceiveTextMessageAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();

        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            if (result.MessageType == WebSocketMessageType.Binary)
            {
                if (result.EndOfMessage)
                {
                    return string.Empty;
                }
                continue;
            }

            if (ms.Length + result.Count > MaxIncomingMessageBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }

    private static bool TryBuildWebSocketUri(NotificationRealtimeConfigDto config, bool allowInsecureRemote, out Uri uri)
    {
        uri = null!;
        var host = config.WsHost?.Trim();
        var key = config.Key?.Trim();
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        // Strip scheme if server accidentally included ws:// or wss:// in ws_host.
        if (host.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            host = host[6..].TrimEnd('/');
        }
        else if (host.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            host = host[5..].TrimEnd('/');
        }

        var useTls = config.UseTls ?? true;
        if (!useTls && !allowInsecureRemote && !IsLocalHost(host))
        {
            return false;
        }

        var scheme = useTls ? "wss" : "ws";
        var port = config.WsPort is > 0 and <= 65535
            ? config.WsPort.Value
            : (useTls ? 443 : 80);

        var authority = (useTls && port == 443) || (!useTls && port == 80)
            ? host
            : $"{host}:{port}";

        var raw = $"{scheme}://{authority}/app/{Uri.EscapeDataString(key)}?protocol=7&client=koakademy-desktop&version=1.0&flash=false";
        return Uri.TryCreate(raw, UriKind.Absolute, out uri!);
    }

    private static Uri? ResolveSafeAuthEndpoint(string serverBaseUrl, string? authEndpoint)
    {
        if (!Uri.TryCreate(serverBaseUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var baseUri))
        {
            return null;
        }

        var rawEndpoint = string.IsNullOrWhiteSpace(authEndpoint)
            ? "/api/v1/broadcasting/auth"
            : authEndpoint.Trim();

        if (Uri.TryCreate(rawEndpoint, UriKind.Absolute, out var absolute))
        {
            var sameOrigin = string.Equals(absolute.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(absolute.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase)
                && absolute.Port == baseUri.Port;
            return sameOrigin ? absolute : null;
        }

        return Uri.TryCreate(baseUri, rawEndpoint.TrimStart('/'), out var combined)
            ? combined
            : null;
    }

    private static bool IsLocalHost(string host)
    {
        var clean = host.Trim().Trim('[', ']');
        return clean.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || clean.Equals("127.0.0.1", StringComparison.Ordinal)
            || clean.Equals("::1", StringComparison.Ordinal)
            || clean.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
            || clean.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildAuthRequestPayload(string socketId, string channelName)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("socket_id", socketId);
            writer.WriteString("channel_name", channelName);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildSubscribePayload(string channel, string? authToken, string? channelData)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("event", "pusher:subscribe");
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            writer.WriteString("channel", channel);
            if (!string.IsNullOrWhiteSpace(authToken))
            {
                writer.WriteString("auth", authToken);
            }
            if (!string.IsNullOrWhiteSpace(channelData))
            {
                writer.WriteString("channel_data", channelData);
            }
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static (string? EventName, string DataRaw) ParsePusherEnvelope(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, string.Empty);
            }

            var eventName = GetOptionalString(doc.RootElement, "event");
            var dataRaw = string.Empty;
            if (doc.RootElement.TryGetProperty("data", out var dataProp))
            {
                dataRaw = dataProp.ValueKind == JsonValueKind.String
                    ? dataProp.GetString() ?? string.Empty
                    : dataProp.GetRawText();
            }

            return (eventName, dataRaw);
        }
        catch
        {
            return (null, string.Empty);
        }
    }

    private static (string? SocketId, int? ActivityTimeoutSeconds) ParseConnectionEstablished(string dataRaw)
    {
        if (string.IsNullOrWhiteSpace(dataRaw))
        {
            return (null, null);
        }

        try
        {
            using var doc = JsonDocument.Parse(dataRaw);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            var socketId = GetOptionalString(doc.RootElement, "socket_id");
            int? timeout = null;
            if (doc.RootElement.TryGetProperty("activity_timeout", out var timeoutProp)
                && timeoutProp.ValueKind == JsonValueKind.Number
                && timeoutProp.TryGetInt32(out var secs))
            {
                timeout = secs;
            }

            return (socketId, timeout);
        }
        catch
        {
            return (null, null);
        }
    }

    private static int? ParsePusherErrorCode(string dataRaw)
    {
        if (string.IsNullOrWhiteSpace(dataRaw))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(dataRaw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("code", out var codeProp)
                && codeProp.ValueKind == JsonValueKind.Number
                && codeProp.TryGetInt32(out var code))
            {
                return code;
            }
        }
        catch
        {
        }

        return null;
    }

    /// <summary>
    /// Parses a Laravel <c>BroadcastNotificationCreated</c> or custom realtime notification payload
    /// into a <see cref="NotificationItemDto"/>.
    /// </summary>
    public static NotificationItemDto? ParseRealtimeBroadcastNotification(string eventName, string rawData)
    {
        if (string.IsNullOrWhiteSpace(rawData))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawData);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var hasNestedData = root.TryGetProperty("data", out var nestedData)
                && nestedData.ValueKind == JsonValueKind.Object;

            var title = FirstNonEmpty(
                GetOptionalString(root, "title"),
                hasNestedData ? GetOptionalString(nestedData, "title") : null,
                GetOptionalString(root, "subject"),
                hasNestedData ? GetOptionalString(nestedData, "subject") : null);

            var message = FirstNonEmpty(
                GetOptionalString(root, "message"),
                GetOptionalString(root, "body"),
                GetOptionalString(root, "description"),
                hasNestedData ? GetOptionalString(nestedData, "message") : null,
                hasNestedData ? GetOptionalString(nestedData, "body") : null,
                hasNestedData ? GetOptionalString(nestedData, "description") : null);

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(message))
            {
                return null;
            }

            var rawType = FirstNonEmpty(
                GetOptionalString(root, "type"),
                hasNestedData ? GetOptionalString(nestedData, "type") : null,
                eventName);

            var shortType = ExtractShortTypeName(rawType);
            title ??= HumanizeTypeName(shortType);
            message ??= title;

            var id = FirstNonEmpty(
                GetOptionalString(root, "id"),
                hasNestedData ? GetOptionalString(nestedData, "id") : null);

            if (string.IsNullOrWhiteSpace(id))
            {
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawData))).ToLowerInvariant()[..16];
                id = $"rt-{digest}";
            }

            var icon = FirstNonEmpty(
                GetOptionalString(root, "icon"),
                hasNestedData ? GetOptionalString(nestedData, "icon") : null) ?? "heroicon-o-bell";

            var notifType = FirstNonEmpty(
                GetOptionalString(root, "notificationType"),
                GetOptionalString(root, "status"),
                hasNestedData ? GetOptionalString(nestedData, "notificationType") : null,
                hasNestedData ? GetOptionalString(nestedData, "status") : null,
                hasNestedData ? GetOptionalString(nestedData, "type") : null)?.ToLowerInvariant() ?? "info";

            var actionUrl = FirstNonEmpty(
                GetOptionalString(root, "actionUrl"),
                GetOptionalString(root, "action_url"),
                GetOptionalString(root, "download_url"),
                hasNestedData ? GetOptionalString(nestedData, "actionUrl") : null,
                hasNestedData ? GetOptionalString(nestedData, "action_url") : null,
                hasNestedData ? GetOptionalString(nestedData, "download_url") : null,
                ExtractFirstActionUrl(hasNestedData ? nestedData : root),
                ExtractFirstActionUrl(root));

            var createdAt = FirstNonEmpty(
                GetOptionalString(root, "createdAt"),
                GetOptionalString(root, "created_at"),
                hasNestedData ? GetOptionalString(nestedData, "created_at") : null) ?? "Just now";

            return new NotificationItemDto(
                Id: id,
                Type: shortType,
                Title: title,
                Message: message,
                Icon: icon,
                NotificationType: notifType,
                ActionUrl: actionUrl,
                ReadAt: null,
                CreatedAt: createdAt);
        }
        catch
        {
            return null;
        }
    }

    private static string? ExtractFirstActionUrl(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object
            || !obj.TryGetProperty("actions", out var actions)
            || actions.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in actions.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var url = GetOptionalString(entry, "url");
            if (!string.IsNullOrWhiteSpace(url))
            {
                return url;
            }
        }

        return null;
    }

    private static string ExtractShortTypeName(string? rawType)
    {
        if (string.IsNullOrWhiteSpace(rawType))
        {
            return "Notification";
        }

        var trimmed = rawType.Trim().TrimStart('.');
        var slashIdx = trimmed.LastIndexOf('\\');
        if (slashIdx >= 0 && slashIdx < trimmed.Length - 1)
        {
            trimmed = trimmed[(slashIdx + 1)..];
        }

        return trimmed.Length > 0 ? trimmed : "Notification";
    }

    private static string HumanizeTypeName(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)
            || typeName.Equals("Notification", StringComparison.OrdinalIgnoreCase)
            || typeName.Equals("BroadcastNotificationCreated", StringComparison.OrdinalIgnoreCase))
        {
            return "New Notification";
        }

        var clean = typeName
            .Replace("Notification", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace('.', ' ')
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Trim();

        if (clean.Length == 0)
        {
            return "New Notification";
        }

        var sb = new StringBuilder(clean.Length + 6);
        for (var i = 0; i < clean.Length; i++)
        {
            var ch = clean[i];
            if (i > 0 && char.IsUpper(ch) && char.IsLower(clean[i - 1]))
            {
                sb.Append(' ');
            }

            sb.Append(i == 0 ? char.ToUpperInvariant(ch) : ch);
        }

        return sb.ToString();
    }

    private static string? GetOptionalString(JsonElement obj, string propertyName)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim() is { Length: > 0 } s ? s : null,
            JsonValueKind.Number => prop.GetRawText(),
            _ => null,
        };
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
}
