using KoAkademyDesktop.Services.Hardware;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Services.Notifications;

public enum AppNotificationKind
{
    Success,
    Error,
    Warning,
    Info,
    Progress,
}

public sealed class AppNotificationItem
{
    public required string Id { get; init; }
    public AppNotificationKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string? ActionLabel { get; set; }
    public Action? ActionCallback { get; set; }
    public int DurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Central in-app toast notification, live progress-pill, and OS-toast escalation service.
/// Every resource mutation across MainWindow and SecondaryWorkspaceWindow broadcasts here so
/// users get immediate, unmistakable visual + optional audio feedback regardless of scroll
/// position, modal state, closed drawers, or page navigation.
/// </summary>
public sealed class AppFeedbackService
{
    private static readonly TimeSpan DedupeWindow = TimeSpan.FromMilliseconds(550);

    private readonly CounterSoundService _soundService;
    private readonly DesktopNotificationService _desktopNotifications;
    private readonly object _sync = new();
    private string? _lastFingerprint;
    private DateTimeOffset _lastFingerprintAt = DateTimeOffset.MinValue;

    public AppFeedbackService(
        CounterSoundService soundService,
        DesktopNotificationService desktopNotifications)
    {
        _soundService = soundService;
        _desktopNotifications = desktopNotifications;
    }

    public event Action<AppNotificationItem>? NotificationPosted;
    public event Action<AppNotificationItem>? NotificationUpdated;
    public event Action<string>? NotificationDismissed;
    public event Action? AllNotificationsDismissed;

    public string ShowSuccess(
        string title,
        string message,
        string? actionLabel = null,
        Action? actionCallback = null,
        int durationMs = 4500,
        bool alsoWindowsToast = false,
        string routeTag = "overview")
    {
        var id = Post(
            AppNotificationKind.Success,
            string.IsNullOrWhiteSpace(title) ? "Success" : title.Trim(),
            message,
            actionLabel,
            actionCallback,
            durationMs,
            playSound: true);

        if (alsoWindowsToast && !string.IsNullOrEmpty(id))
        {
            _desktopNotifications.ShowLocalActionToast(
                string.IsNullOrWhiteSpace(title) ? "Action Completed" : title.Trim(),
                message,
                routeTag,
                "success");
        }

        return id;
    }

    public string ShowError(
        string title,
        string message,
        string? actionLabel = null,
        Action? actionCallback = null,
        int durationMs = 8000,
        bool alsoWindowsToast = false,
        string routeTag = "overview")
    {
        var id = Post(
            AppNotificationKind.Error,
            string.IsNullOrWhiteSpace(title) ? "Action Failed" : title.Trim(),
            string.IsNullOrWhiteSpace(message) ? "The operation could not be completed. Please try again." : message,
            actionLabel,
            actionCallback,
            durationMs,
            playSound: true);

        if (alsoWindowsToast && !string.IsNullOrEmpty(id))
        {
            _desktopNotifications.ShowLocalActionToast(
                string.IsNullOrWhiteSpace(title) ? "Action Failed" : title.Trim(),
                message,
                routeTag,
                "error");
        }

        return id;
    }

    public string ShowWarning(
        string title,
        string message,
        string? actionLabel = null,
        Action? actionCallback = null,
        int durationMs = 6000)
    {
        return Post(
            AppNotificationKind.Warning,
            string.IsNullOrWhiteSpace(title) ? "Attention Required" : title.Trim(),
            message,
            actionLabel,
            actionCallback,
            durationMs,
            playSound: true);
    }

    public string ShowInfo(
        string title,
        string message,
        string? actionLabel = null,
        Action? actionCallback = null,
        int durationMs = 4200)
    {
        return Post(
            AppNotificationKind.Info,
            string.IsNullOrWhiteSpace(title) ? "Notice" : title.Trim(),
            message,
            actionLabel,
            actionCallback,
            durationMs,
            playSound: false);
    }

    public string Show(
        InfoBarSeverity severity,
        string message,
        string? title = null,
        string? actionLabel = null,
        Action? actionCallback = null,
        bool alsoWindowsToast = false,
        string routeTag = "overview")
    {
        return severity switch
        {
            InfoBarSeverity.Success => ShowSuccess(
                title ?? "Completed",
                message,
                actionLabel,
                actionCallback,
                alsoWindowsToast: alsoWindowsToast,
                routeTag: routeTag),
            InfoBarSeverity.Error => ShowError(
                title ?? "Action Failed",
                message,
                actionLabel,
                actionCallback,
                alsoWindowsToast: alsoWindowsToast,
                routeTag: routeTag),
            InfoBarSeverity.Warning => ShowWarning(
                title ?? "Check Required",
                message,
                actionLabel,
                actionCallback),
            _ => ShowInfo(
                title ?? "Update",
                message,
                actionLabel,
                actionCallback),
        };
    }

    public ActionProgressScope BeginProgress(string title, string? detail = null)
    {
        var item = new AppNotificationItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = AppNotificationKind.Progress,
            Title = string.IsNullOrWhiteSpace(title) ? "Working..." : title.Trim(),
            Message = detail?.Trim() ?? string.Empty,
            DurationMs = 0,
        };

        NotificationPosted?.Invoke(item);
        return new ActionProgressScope(this, item);
    }

    public void Dismiss(string id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            NotificationDismissed?.Invoke(id);
        }
    }

    public void DismissAll()
    {
        AllNotificationsDismissed?.Invoke();
    }

    internal void TransitionProgress(
        AppNotificationItem item,
        AppNotificationKind targetKind,
        string title,
        string message,
        string? actionLabel,
        Action? actionCallback,
        int durationMs,
        bool alsoWindowsToast,
        string routeTag)
    {
        item.Kind = targetKind;
        item.Title = title.Trim();
        item.Message = message.Trim();
        item.ActionLabel = actionLabel;
        item.ActionCallback = actionCallback;
        item.DurationMs = durationMs;

        PlayCue(targetKind);
        NotificationUpdated?.Invoke(item);

        if (alsoWindowsToast)
        {
            var severity = targetKind switch
            {
                AppNotificationKind.Success => "success",
                AppNotificationKind.Error => "error",
                AppNotificationKind.Warning => "warning",
                _ => "info",
            };
            _desktopNotifications.ShowLocalActionToast(item.Title, item.Message, routeTag, severity);
        }
    }

    internal void UpdateProgressDetail(AppNotificationItem item, string? title, string detail)
    {
        if (!string.IsNullOrWhiteSpace(title))
        {
            item.Title = title.Trim();
        }

        item.Message = detail.Trim();
        NotificationUpdated?.Invoke(item);
    }

    private string Post(
        AppNotificationKind kind,
        string title,
        string message,
        string? actionLabel,
        Action? actionCallback,
        int durationMs,
        bool playSound)
    {
        var safeMsg = message?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(safeMsg) && string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        var now = DateTimeOffset.UtcNow;
        var fingerprint = $"{kind}|{title}|{safeMsg}";
        lock (_sync)
        {
            if (string.Equals(_lastFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase)
                && now - _lastFingerprintAt < DedupeWindow)
            {
                return string.Empty;
            }

            _lastFingerprint = fingerprint;
            _lastFingerprintAt = now;
        }

        var item = new AppNotificationItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = kind,
            Title = title,
            Message = safeMsg,
            ActionLabel = actionLabel,
            ActionCallback = actionCallback,
            DurationMs = Math.Max(0, durationMs),
            CreatedAt = now,
        };

        if (playSound)
        {
            PlayCue(kind);
        }

        NotificationPosted?.Invoke(item);
        return item.Id;
    }

    private void PlayCue(AppNotificationKind kind)
    {
        try
        {
            switch (kind)
            {
                case AppNotificationKind.Success:
                    _soundService.PlaySuccess();
                    break;
                case AppNotificationKind.Warning:
                    _soundService.PlayWarning();
                    break;
                case AppNotificationKind.Error:
                    _soundService.PlayError();
                    break;
            }
        }
        catch
        {
        }
    }
}

public sealed class ActionProgressScope : IDisposable
{
    private readonly AppFeedbackService _service;
    private readonly AppNotificationItem _item;
    private bool _completed;

    internal ActionProgressScope(AppFeedbackService service, AppNotificationItem item)
    {
        _service = service;
        _item = item;
    }

    public void Update(string detail, string? title = null)
    {
        if (_completed)
        {
            return;
        }

        _service.UpdateProgressDetail(_item, title, detail);
    }

    public void CompleteSuccess(
        string title,
        string message,
        string? actionLabel = null,
        Action? actionCallback = null,
        int durationMs = 4500,
        bool alsoWindowsToast = false,
        string routeTag = "overview")
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _service.TransitionProgress(
            _item,
            AppNotificationKind.Success,
            string.IsNullOrWhiteSpace(title) ? "Success" : title,
            message,
            actionLabel,
            actionCallback,
            durationMs,
            alsoWindowsToast,
            routeTag);
    }

    public void CompleteError(
        string title,
        string message,
        string? actionLabel = null,
        Action? actionCallback = null,
        int durationMs = 8000,
        bool alsoWindowsToast = false,
        string routeTag = "overview")
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _service.TransitionProgress(
            _item,
            AppNotificationKind.Error,
            string.IsNullOrWhiteSpace(title) ? "Action Failed" : title,
            string.IsNullOrWhiteSpace(message) ? "The operation could not be completed." : message,
            actionLabel,
            actionCallback,
            durationMs,
            alsoWindowsToast,
            routeTag);
    }

    public void CompleteWarning(
        string title,
        string message,
        string? actionLabel = null,
        Action? actionCallback = null,
        int durationMs = 6000)
    {
        if (_completed)
        {
            return;
        }

        _completed = true;
        _service.TransitionProgress(
            _item,
            AppNotificationKind.Warning,
            string.IsNullOrWhiteSpace(title) ? "Attention Required" : title,
            message,
            actionLabel,
            actionCallback,
            durationMs,
            alsoWindowsToast: false,
            routeTag: "overview");
    }

    public void Dispose()
    {
        if (!_completed)
        {
            _completed = true;
            _service.Dismiss(_item.Id);
        }
    }
}
