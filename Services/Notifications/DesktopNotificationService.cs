using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace KoAkademyDesktop.Services.Notifications;

public sealed class DesktopNotificationService : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    private readonly AppSessionContext _session;
    private readonly AdminWorkspaceService _workspaceService;
    private readonly ServerProfileService _profileService;
    private readonly AppBrandingService _brandingService;

    private readonly HashSet<string> _seenNotificationIds = new(StringComparer.Ordinal);
    private readonly List<NotificationItemDto> _unreadItems = [];
    private readonly object _sync = new();

    private CancellationTokenSource? _pollCts;
    private bool _appNotificationsRegistered;
    private bool _initialSyncCompleted;
    private bool _disposed;

    public DesktopNotificationService(
        AppSessionContext session,
        AdminWorkspaceService workspaceService,
        ServerProfileService profileService,
        AppBrandingService brandingService)
    {
        _session = session;
        _workspaceService = workspaceService;
        _profileService = profileService;
        _brandingService = brandingService;
    }

    public bool SuppressToasts { get; set; }

    public int UnreadCount
    {
        get
        {
            lock (_sync)
            {
                return _unreadItems.Count;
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
        _pollCts?.Cancel();
        _pollCts?.Dispose();
        _pollCts = null;
        _initialSyncCompleted = false;

        lock (_sync)
        {
            _unreadItems.Clear();
            _seenNotificationIds.Clear();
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

        lock (_sync)
        {
            _unreadItems.Clear();
            _unreadItems.AddRange(incoming);

            foreach (var item in incoming)
            {
                if (_seenNotificationIds.Add(item.Id) && _initialSyncCompleted)
                {
                    newlyArrived.Add(item);
                }
            }

            _initialSyncCompleted = true;
        }

        var unreadCount = result.Data.Meta?.UnreadCount ?? incoming.Count;
        _brandingService.UpdateUnreadBadge(unreadCount);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);

        if (_profileService.Preferences.EnableDesktopNotifications && !SuppressToasts)
        {
            foreach (var item in newlyArrived.Take(2))
            {
                DispatchWindowsToast(item.Title, item.Message, ResolveRouteTag(item));
            }
        }
    }

    public async Task MarkReadAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        _ = await _workspaceService.MarkNotificationReadAsync(id, ct);
        lock (_sync)
        {
            _unreadItems.RemoveAll(n => string.Equals(n.Id, id, StringComparison.Ordinal));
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
        }

        _brandingService.UpdateUnreadBadge(0);
        NotificationsChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool SendTestNotification()
    {
        var appName = _brandingService.CurrentAppName;
        return DispatchWindowsToast(
            $"{appName} Desktop Alerts Ready",
            "Live enrollment, cashier, and hold alerts will appear here. Click to open Command Center.",
            "overview");
    }

    public static string ResolveRouteTag(NotificationItemDto item)
    {
        var url = item.ActionUrl ?? string.Empty;
        var type = $"{item.Type} {item.Icon} {item.Title}".ToLowerInvariant();

        if (url.Contains("finance", StringComparison.OrdinalIgnoreCase)
            || url.Contains("payment", StringComparison.OrdinalIgnoreCase)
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

        return "overview";
    }

    private async Task RunPollLoopAsync(CancellationToken ct)
    {
        try
        {
            await RefreshNowAsync(ct);

            using var timer = new PeriodicTimer(PollInterval);
            while (await timer.WaitForNextTickAsync(ct))
            {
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
            AppNotificationManager.Default.NotificationInvoked += AppNotificationManager_NotificationInvoked;
            AppNotificationManager.Default.Register();
            _appNotificationsRegistered = true;
        }
        catch
        {
            // Unpackaged or headless runs may not support AppNotificationManager; degrade gracefully.
            _appNotificationsRegistered = false;
        }
    }

    private void AppNotificationManager_NotificationInvoked(
        AppNotificationManager sender,
        AppNotificationActivatedEventArgs args)
    {
        var route = "overview";
        if (args.Arguments is not null && args.Arguments.TryGetValue("route", out var r) && !string.IsNullOrWhiteSpace(r))
        {
            route = r;
        }

        NavigationRequested?.Invoke(route);
    }

    private bool DispatchWindowsToast(string title, string message, string routeTag)
    {
        try
        {
            if (!_appNotificationsRegistered)
            {
                TryRegisterAppNotifications();
            }

            if (!_appNotificationsRegistered)
            {
                return false;
            }

            var builder = new AppNotificationBuilder()
                .AddArgument("route", routeTag)
                .AddText(title)
                .AddText(message);

            AppNotificationManager.Default.Show(builder.BuildNotification());
            return true;
        }
        catch
        {
            return false;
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

        if (_appNotificationsRegistered)
        {
            try
            {
                AppNotificationManager.Default.NotificationInvoked -= AppNotificationManager_NotificationInvoked;
                AppNotificationManager.Default.Unregister();
            }
            catch
            {
            }
            _appNotificationsRegistered = false;
        }
    }
}
