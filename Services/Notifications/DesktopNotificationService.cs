using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Shell;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.ApplicationModel;

namespace KoAkademyDesktop.Services.Notifications;

public sealed class DesktopNotificationService : IDisposable
{
    private static readonly TimeSpan FallbackPollInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ConnectedReconcileInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ContentDedupeWindow = TimeSpan.FromSeconds(90);

    private readonly AppSessionContext _session;
    private readonly AdminWorkspaceService _workspaceService;
    private readonly ServerProfileService _profileService;
    private readonly AppBrandingService _brandingService;
    private readonly SystemTrayService _trayService;
    private readonly RealtimeNotificationStreamClient _realtimeClient;

    private readonly HashSet<string> _seenNotificationIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _recentFingerprints = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<NotificationItemDto> _unreadItems = [];
    private readonly object _sync = new();

    private CancellationTokenSource? _pollCts;
    private CancellationTokenSource? _realtimeCts;
    private NotificationRealtimeConfigDto? _activeRealtimeConfig;
    private string? _activeRealtimeSessionKey;
    private RealtimeConnectionState _realtimeState = RealtimeConnectionState.Disabled;
    private int _serverUnreadCount;
    private bool _appNotificationsRegistered;
    private bool _appNotificationsHandlerHooked;
    private bool _trayHandlerHooked;
    private bool _initialSyncCompleted;
    private bool _disposed;

    public DesktopNotificationService(
        AppSessionContext session,
        AdminWorkspaceService workspaceService,
        ServerProfileService profileService,
        AppBrandingService brandingService,
        SystemTrayService trayService,
        RealtimeNotificationStreamClient realtimeClient)
    {
        _session = session;
        _workspaceService = workspaceService;
        _profileService = profileService;
        _brandingService = brandingService;
        _trayService = trayService;
        _realtimeClient = realtimeClient;
    }

    public bool SuppressToasts { get; set; }

    public RealtimeConnectionState RealtimeState => _realtimeState;

    public string DeliveryModeSummary => _realtimeState switch
    {
        RealtimeConnectionState.Connected => "Live realtime stream connected",
        RealtimeConnectionState.Connecting => "Connecting realtime stream...",
        RealtimeConnectionState.Reconnecting => "Reconnecting realtime stream (polling active)",
        _ => "Live server polling (every 20s)",
    };

    public int UnreadCount
    {
        get
        {
            lock (_sync)
            {
                return Math.Max(_serverUnreadCount, _unreadItems.Count);
            }
        }
    }

    public IReadOnlyList<NotificationItemDto> UnreadItems
    {
        get
        {
            lock (_sync)
            {
                return _unreadItems.ToList();
            }
        }
    }

    public event EventHandler? NotificationsChanged;

    public event Action<string>? NavigationRequested;

    public void Initialize()
    {
        TryRegisterAppNotifications();

        if (!_trayHandlerHooked)
        {
            _trayService.NotificationClicked += TrayService_NotificationClicked;
            _trayHandlerHooked = true;
        }
    }

    public void Start()
    {
        Stop();
        if (!_session.IsAuthenticated || _disposed)
        {
            return;
        }

        _pollCts = new CancellationTokenSource();
        var token = _pollCts.Token;
        _ = RunPollLoopAsync(token);
    }

    public void Stop()
    {
        StopRealtimeStream();

        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
        _initialSyncCompleted = false;

        lock (_sync)
        {
            _unreadItems.Clear();
            _seenNotificationIds.Clear();
            _recentFingerprints.Clear();
            _serverUnreadCount = 0;
        }

        _brandingService.UpdateUnreadBadge(0);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task RefreshNowAsync(CancellationToken ct = default)
    {
        if (!_session.IsAuthenticated || _disposed)
        {
            return;
        }

        var result = await _workspaceService.GetUnreadNotificationsAsync(ct);
        if (!result.IsSuccess || result.Data is null)
        {
            return;
        }

        var incoming = result.Data.Data ?? [];
        var newlyArrived = new List<NotificationItemDto>();
        var now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            PruneOldFingerprintsLocked(now);

            _unreadItems.Clear();
            _unreadItems.AddRange(incoming);
            _serverUnreadCount = result.Data.Meta?.UnreadCount ?? incoming.Count;

            foreach (var item in incoming)
            {
                var isNewId = _seenNotificationIds.Add(item.Id);
                if (isNewId && _initialSyncCompleted)
                {
                    var fp = BuildFingerprint(item.Title, item.Message);
                    if (!_recentFingerprints.ContainsKey(fp))
                    {
                        _recentFingerprints[fp] = now;
                        newlyArrived.Add(item);
                    }
                }
            }

            _initialSyncCompleted = true;
        }

        // Start or update the realtime WebSocket stream if the server advertised Pusher/Reverb config.
        if (!_session.IsDemoPreview && result.Data.Realtime is { IsUsable: true } realtimeConfig)
        {
            EnsureRealtimeStream(realtimeConfig);
        }

        _brandingService.UpdateUnreadBadge(UnreadCount);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);

        if (_profileService.Preferences.EnableDesktopNotifications && !SuppressToasts && newlyArrived.Count > 0)
        {
            DispatchNotificationBatch(newlyArrived);
        }
    }

    public async Task MarkReadAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (!id.StartsWith("rt-", StringComparison.Ordinal))
        {
            _ = await _workspaceService.MarkNotificationReadAsync(id, ct);
        }

        lock (_sync)
        {
            var removed = _unreadItems.RemoveAll(n => string.Equals(n.Id, id, StringComparison.Ordinal));
            if (removed > 0 && _serverUnreadCount > 0)
            {
                _serverUnreadCount = Math.Max(_unreadItems.Count, _serverUnreadCount - removed);
            }
        }

        _brandingService.UpdateUnreadBadge(UnreadCount);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task MarkAllReadAsync(CancellationToken ct = default)
    {
        _ = await _workspaceService.MarkAllNotificationsReadAsync(ct);
        lock (_sync)
        {
            _unreadItems.Clear();
            _serverUnreadCount = 0;
        }

        _brandingService.UpdateUnreadBadge(0);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool SendTestNotification()
    {
        var appName = _brandingService.CurrentAppName;
        return DispatchWindowsToast(
            $"{appName} Desktop Alerts Ready",
            "Live realtime server notifications will appear natively in Windows. Click to open Command Center.",
            "overview",
            notificationId: null,
            severity: "info");
    }

    public bool ShowLocalActionToast(
        string title,
        string message,
        string routeTag = "overview",
        string severity = "info")
    {
        if (_disposed || !_profileService.Preferences.EnableDesktopNotifications || SuppressToasts)
        {
            return false;
        }

        return DispatchWindowsToast(
            title,
            message,
            string.IsNullOrWhiteSpace(routeTag) ? "overview" : routeTag,
            notificationId: null,
            severity: severity);
    }

    public static string ResolveRouteTag(NotificationItemDto item)
    {
        var url = item.ActionUrl ?? string.Empty;
        var type = $"{item.Type} {item.Icon} {item.Title}".ToLowerInvariant();

        if (url.Contains("finance", StringComparison.OrdinalIgnoreCase)
            || url.Contains("payment", StringComparison.OrdinalIgnoreCase)
            || url.Contains("tuition", StringComparison.OrdinalIgnoreCase)
            || type.Contains("payment", StringComparison.Ordinal)
            || type.Contains("tuition", StringComparison.Ordinal)
            || type.Contains("cashier", StringComparison.Ordinal))
        {
            return "finance";
        }

        if (url.Contains("enrollment", StringComparison.OrdinalIgnoreCase)
            || type.Contains("enrollment", StringComparison.Ordinal))
        {
            return "enrollments";
        }

        if (url.Contains("student", StringComparison.OrdinalIgnoreCase)
            || type.Contains("hold", StringComparison.Ordinal)
            || type.Contains("student", StringComparison.Ordinal))
        {
            return "students";
        }

        if (url.Contains("class", StringComparison.OrdinalIgnoreCase)
            || url.Contains("academic", StringComparison.OrdinalIgnoreCase)
            || url.Contains("grade", StringComparison.OrdinalIgnoreCase)
            || type.Contains("grade", StringComparison.Ordinal)
            || type.Contains("schedule", StringComparison.Ordinal))
        {
            return "academics";
        }

        return "overview";
    }

    private void EnsureRealtimeStream(NotificationRealtimeConfigDto config)
    {
        var serverUrl = _session.ActiveServer?.BaseUrl;
        var token = _session.AccessToken;
        if (_disposed
            || !_session.IsAuthenticated
            || _session.IsDemoPreview
            || string.IsNullOrWhiteSpace(serverUrl)
            || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var sessionKey = $"{serverUrl}|{token}|{config.WsHost}|{config.WsPort}|{config.Key}|{config.Channel}|{config.UseTls}";
        lock (_sync)
        {
            if (_realtimeCts is not null
                && !_realtimeCts.IsCancellationRequested
                && string.Equals(_activeRealtimeSessionKey, sessionKey, StringComparison.Ordinal))
            {
                return;
            }
        }

        StopRealtimeStream();

        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _realtimeCts = cts;
            _activeRealtimeConfig = config;
            _activeRealtimeSessionKey = sessionKey;
        }

        _ = RunRealtimeStreamAsync(serverUrl, token, config, cts.Token);
    }

    private void StopRealtimeStream()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _realtimeCts;
            _realtimeCts = null;
            _activeRealtimeConfig = null;
            _activeRealtimeSessionKey = null;
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }

        SetRealtimeState(RealtimeConnectionState.Disabled);
    }

    private async Task RunRealtimeStreamAsync(
        string serverUrl,
        string bearerToken,
        NotificationRealtimeConfigDto config,
        CancellationToken ct)
    {
        try
        {
            await _realtimeClient.RunAsync(
                serverUrl,
                bearerToken,
                config,
                allowInsecureRemote: !_profileService.Preferences.RequireHttpsForRemoteServers,
                onStateChanged: SetRealtimeState,
                onNotificationReceived: HandleRealtimeNotification,
                ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            SetRealtimeState(RealtimeConnectionState.Disabled);
        }
    }

    private void SetRealtimeState(RealtimeConnectionState next)
    {
        if (_realtimeState == next)
        {
            return;
        }

        _realtimeState = next;
        NotificationsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void HandleRealtimeNotification(NotificationItemDto? incoming)
    {
        if (_disposed || !_session.IsAuthenticated)
        {
            return;
        }

        if (incoming is null)
        {
            // Event payload did not include inline notification fields; sync from server immediately.
            _ = RefreshNowAsync();
            return;
        }

        var shouldToast = false;
        var now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            PruneOldFingerprintsLocked(now);

            var isNewId = _seenNotificationIds.Add(incoming.Id);
            var fp = BuildFingerprint(incoming.Title, incoming.Message);
            var isNewContent = !_recentFingerprints.ContainsKey(fp);

            if (isNewId && isNewContent)
            {
                _recentFingerprints[fp] = now;
                shouldToast = true;

                _unreadItems.RemoveAll(n => string.Equals(n.Id, incoming.Id, StringComparison.Ordinal));
                _unreadItems.Insert(0, incoming);
                if (_unreadItems.Count > 25)
                {
                    _unreadItems.RemoveRange(25, _unreadItems.Count - 25);
                }

                _serverUnreadCount = Math.Max(_serverUnreadCount + 1, _unreadItems.Count);
            }
        }

        if (!shouldToast)
        {
            return;
        }

        _brandingService.UpdateUnreadBadge(UnreadCount);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);

        // Treat every realtime server notification as a native Windows desktop notification.
        if (_profileService.Preferences.EnableDesktopNotifications && !SuppressToasts)
        {
            DispatchWindowsToast(
                incoming.Title,
                incoming.Message,
                ResolveRouteTag(incoming),
                incoming.Id,
                incoming.NotificationType);
        }

        // If the broadcast payload lacked a database UUID, reconcile shortly so click-to-mark-read has the real ID.
        if (incoming.Id.StartsWith("rt-", StringComparison.Ordinal))
        {
            _ = ReconcileAfterRealtimeAsync();
        }
    }

    private async Task ReconcileAfterRealtimeAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            await RefreshNowAsync();
        }
        catch
        {
        }
    }

    private void DispatchNotificationBatch(List<NotificationItemDto> newlyArrived)
    {
        const int maxIndividualToasts = 5;

        if (newlyArrived.Count <= maxIndividualToasts)
        {
            foreach (var item in newlyArrived)
            {
                DispatchWindowsToast(
                    item.Title,
                    item.Message,
                    ResolveRouteTag(item),
                    item.Id,
                    item.NotificationType);
            }
            return;
        }

        foreach (var item in newlyArrived.Take(maxIndividualToasts - 1))
        {
            DispatchWindowsToast(
                item.Title,
                item.Message,
                ResolveRouteTag(item),
                item.Id,
                item.NotificationType);
        }

        var remaining = newlyArrived.Count - (maxIndividualToasts - 1);
        DispatchWindowsToast(
            $"{_brandingService.CurrentAppName} · {remaining} More Alerts",
            $"You have {remaining} additional unread notifications. Click to review in {_brandingService.CurrentAppName}.",
            "overview",
            notificationId: null,
            severity: "info");
    }

    private async Task RunPollLoopAsync(CancellationToken ct)
    {
        try
        {
            await RefreshNowAsync(ct);

            while (!ct.IsCancellationRequested)
            {
                var interval = _realtimeState == RealtimeConnectionState.Connected
                    ? ConnectedReconcileInterval
                    : FallbackPollInterval;

                await Task.Delay(interval, ct);

                if (_session.IsAuthenticated)
                {
                    await RefreshNowAsync(ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // Keep polling failures silent so background notifications never crash the shell.
        }
    }

    private void TryRegisterAppNotifications()
    {
        if (_appNotificationsRegistered)
        {
            return;
        }

        try
        {
            if (!_appNotificationsHandlerHooked)
            {
                AppNotificationManager.Default.NotificationInvoked += AppNotificationManager_NotificationInvoked;
                _appNotificationsHandlerHooked = true;
            }

            if (IsPackagedApp())
            {
                AppNotificationManager.Default.Register();
            }
            else
            {
                var displayName = string.IsNullOrWhiteSpace(_brandingService.CurrentAppName)
                    ? BrandConfig.AppName
                    : _brandingService.CurrentAppName;
                var iconUri = ResolveNativeNotificationIconUri();
                if (iconUri is not null)
                {
                    AppNotificationManager.Default.Register(displayName, iconUri);
                }
                else
                {
                    AppNotificationManager.Default.Register();
                }
            }

            _appNotificationsRegistered = true;
        }
        catch
        {
            // Fall back seamlessly to Win32 Shell_NotifyIconW native Action Center notifications.
            _appNotificationsRegistered = false;
        }
    }

    private Uri? ResolveNativeNotificationIconUri()
    {
        var candidates = new[]
        {
            _brandingService.CurrentIconPngPath,
            _brandingService.CurrentIconIcoPath,
            Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"),
        };

        foreach (var path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
            {
                return uri;
            }
        }

        return null;
    }

    private static bool IsPackagedApp()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void AppNotificationManager_NotificationInvoked(
        AppNotificationManager sender,
        AppNotificationActivatedEventArgs args)
    {
        var route = "overview";
        string? notificationId = null;

        if (args.Arguments is not null)
        {
            if (args.Arguments.TryGetValue("route", out var r) && !string.IsNullOrWhiteSpace(r))
            {
                route = r;
            }

            if (args.Arguments.TryGetValue("notificationId", out var id) && !string.IsNullOrWhiteSpace(id))
            {
                notificationId = id;
            }
        }

        HandleNotificationActivation(route, notificationId);
    }

    private void TrayService_NotificationClicked(string routeTag, string? notificationId)
    {
        HandleNotificationActivation(routeTag, notificationId);
    }

    private void HandleNotificationActivation(string routeTag, string? notificationId)
    {
        if (!string.IsNullOrWhiteSpace(notificationId))
        {
            _ = MarkReadAsync(notificationId);
        }

        NavigationRequested?.Invoke(string.IsNullOrWhiteSpace(routeTag) ? "overview" : routeTag);
    }

    private bool DispatchWindowsToast(
        string title,
        string message,
        string routeTag,
        string? notificationId = null,
        string? severity = null)
    {
        var safeTitle = string.IsNullOrWhiteSpace(title) ? _brandingService.CurrentAppName : title.Trim();
        var safeMessage = string.IsNullOrWhiteSpace(message) ? safeTitle : message.Trim();

        try
        {
            if (!_appNotificationsRegistered)
            {
                TryRegisterAppNotifications();
            }

            if (_appNotificationsRegistered)
            {
                var builder = new AppNotificationBuilder()
                    .AddArgument("route", routeTag)
                    .AddText(safeTitle)
                    .AddText(safeMessage)
                    .SetAttributionText(_brandingService.CurrentAppName);

                if (!string.IsNullOrWhiteSpace(notificationId) && !notificationId.StartsWith("rt-", StringComparison.Ordinal))
                {
                    builder.AddArgument("notificationId", notificationId);
                }

                if (_brandingService.HasCustomIcon
                    && !string.IsNullOrWhiteSpace(_brandingService.CurrentIconPngPath)
                    && File.Exists(_brandingService.CurrentIconPngPath)
                    && Uri.TryCreate(_brandingService.CurrentIconPngPath, UriKind.Absolute, out var logoUri))
                {
                    builder.SetAppLogoOverride(logoUri, AppNotificationImageCrop.Circle);
                }

                AppNotificationManager.Default.Show(builder.BuildNotification());
                return true;
            }
        }
        catch
        {
            // Fall through to Win32 Shell_NotifyIconW native Action Center banner.
        }

        return _trayService.ShowNativeNotification(safeTitle, safeMessage, routeTag, notificationId, severity);
    }

    private static string BuildFingerprint(string? title, string? message) =>
        $"{title?.Trim() ?? string.Empty}|{message?.Trim() ?? string.Empty}";

    private void PruneOldFingerprintsLocked(DateTimeOffset now)
    {
        if (_recentFingerprints.Count == 0)
        {
            return;
        }

        var expired = _recentFingerprints
            .Where(kvp => now - kvp.Value > ContentDedupeWindow)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in expired)
        {
            _recentFingerprints.Remove(key);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();

        if (_trayHandlerHooked)
        {
            _trayService.NotificationClicked -= TrayService_NotificationClicked;
            _trayHandlerHooked = false;
        }

        if (_appNotificationsRegistered || _appNotificationsHandlerHooked)
        {
            try
            {
                if (_appNotificationsHandlerHooked)
                {
                    AppNotificationManager.Default.NotificationInvoked -= AppNotificationManager_NotificationInvoked;
                    _appNotificationsHandlerHooked = false;
                }

                if (_appNotificationsRegistered)
                {
                    AppNotificationManager.Default.Unregister();
                    _appNotificationsRegistered = false;
                }
            }
            catch
            {
                _appNotificationsRegistered = false;
                _appNotificationsHandlerHooked = false;
            }
        }
    }
}
