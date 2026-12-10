using System.Numerics;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class InAppNotificationHost : UserControl
{
    private const int MaxVisibleToasts = 4;

    private readonly AppFeedbackService _feedbackService;
    private readonly ServerProfileService _profileService;
    private readonly Dictionary<string, ToastVisualEntry> _entries = new(StringComparer.Ordinal);
    private bool _subscribed;

    public InAppNotificationHost()
    {
        InitializeComponent();
        _feedbackService = App.Services.GetRequiredService<AppFeedbackService>();
        _profileService = App.Services.GetRequiredService<ServerProfileService>();

        Loaded += InAppNotificationHost_Loaded;
        Unloaded += InAppNotificationHost_Unloaded;
    }

    private void InAppNotificationHost_Loaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            return;
        }

        _feedbackService.NotificationPosted += OnNotificationPosted;
        _feedbackService.NotificationUpdated += OnNotificationUpdated;
        _feedbackService.NotificationDismissed += OnNotificationDismissed;
        _subscribed = true;
    }

    private void InAppNotificationHost_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            _feedbackService.NotificationPosted -= OnNotificationPosted;
            _feedbackService.NotificationUpdated -= OnNotificationUpdated;
            _feedbackService.NotificationDismissed -= OnNotificationDismissed;
            _subscribed = false;
        }

        foreach (var entry in _entries.Values)
        {
            entry.Timer?.Stop();
        }

        _entries.Clear();
        ToastStack.Children.Clear();
    }

    private void OnNotificationPosted(AppNotificationItem item)
    {
        DispatcherQueue.TryEnqueue(() => AddOrReplaceToast(item));
    }

    private void OnNotificationUpdated(AppNotificationItem item)
    {
        DispatcherQueue.TryEnqueue(() => UpdateToastInPlace(item));
    }

    private void OnNotificationDismissed(string id)
    {
        DispatcherQueue.TryEnqueue(() => RemoveToast(id, animate: true));
    }

    private void AddOrReplaceToast(AppNotificationItem item)
    {
        if (_entries.ContainsKey(item.Id))
        {
            UpdateToastInPlace(item);
            return;
        }

        // Enforce maximum stack capacity by evicting the oldest non-progress toast.
        while (ToastStack.Children.Count >= MaxVisibleToasts)
        {
            var victim = _entries.Values
                .Where(e => e.Item.Kind != AppNotificationKind.Progress)
                .OrderBy(e => e.Item.CreatedAt)
                .FirstOrDefault()
                ?? _entries.Values.OrderBy(e => e.Item.CreatedAt).FirstOrDefault();

            if (victim is null)
            {
                break;
            }

            RemoveToast(victim.Item.Id, animate: false);
        }

        var entry = BuildToastEntry(item);
        _entries[item.Id] = entry;
        ToastStack.Children.Add(entry.Root);

        AnimateEnter(entry.Root);
        ConfigureAutoDismiss(entry);
    }

    private void UpdateToastInPlace(AppNotificationItem item)
    {
        if (!_entries.TryGetValue(item.Id, out var entry))
        {
            AddOrReplaceToast(item);
            return;
        }

        entry.Item = item;
        ApplyVisualState(entry);
        ConfigureAutoDismiss(entry);
    }

    private ToastVisualEntry BuildToastEntry(AppNotificationItem item)
    {
        var accentStrip = new Border
        {
            Width = 4,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(8, 0, 0, 8),
        };

        var iconTile = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(7),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
        };

        var titleText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };

        var messageText = new TextBlock
        {
            FontSize = 12,
            Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 5,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var actionButton = new Button
        {
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 11.5,
            CornerRadius = new CornerRadius(5),
            Visibility = Visibility.Collapsed,
        };

        var closeBtn = new Button
        {
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Top,
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 10,
                Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush"),
            },
        };
        ToolTipService.SetToolTip(closeBtn, "Dismiss notification");
        AutomationProperties.SetName(closeBtn, "Dismiss notification");

        var textStack = new StackPanel { Spacing = 2 };
        textStack.Children.Add(titleText);
        textStack.Children.Add(messageText);
        textStack.Children.Add(actionButton);

        var contentGrid = new Grid
        {
            Padding = new Thickness(14, 11, 10, 11),
            ColumnSpacing = 11,
        };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(iconTile, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(closeBtn, 2);
        contentGrid.Children.Add(iconTile);
        contentGrid.Children.Add(textStack);
        contentGrid.Children.Add(closeBtn);

        var outerGrid = new Grid();
        outerGrid.Children.Add(accentStrip);
        outerGrid.Children.Add(contentGrid);

        var root = new Border
        {
            Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceCardBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Shadow = new ThemeShadow(),
            Translation = new Vector3(0, 0, 28),
            RenderTransform = new TranslateTransform(),
            Child = outerGrid,
        };

        var entry = new ToastVisualEntry
        {
            Item = item,
            Root = root,
            AccentStrip = accentStrip,
            IconTile = iconTile,
            TitleText = titleText,
            MessageText = messageText,
            ActionButton = actionButton,
            CloseButton = closeBtn,
        };

        closeBtn.Click += (_, _) => RemoveToast(entry.Item.Id, animate: true);
        actionButton.Click += (_, _) =>
        {
            var cb = entry.Item.ActionCallback;
            RemoveToast(entry.Item.Id, animate: true);
            try
            {
                cb?.Invoke();
            }
            catch
            {
            }
        };

        root.PointerEntered += (_, _) =>
        {
            entry.IsHovered = true;
            entry.Timer?.Stop();
        };

        root.PointerExited += (_, _) =>
        {
            entry.IsHovered = false;
            if (entry.Item.DurationMs > 0 && entry.Item.Kind != AppNotificationKind.Progress)
            {
                ConfigureAutoDismiss(entry, remainingOverrideMs: Math.Min(entry.Item.DurationMs, 2600));
            }
        };

        ApplyVisualState(entry);
        return entry;
    }

    private void ApplyVisualState(ToastVisualEntry entry)
    {
        var item = entry.Item;

        var (accentKey, softKey, glyph) = item.Kind switch
        {
            AppNotificationKind.Success => ("KoSuccessBrush", "KoSuccessSoftBrush", "\uE73E"),
            AppNotificationKind.Error => ("KoDangerBrush", "KoDangerSoftBrush", "\uEA39"),
            AppNotificationKind.Warning => ("KoWarningBrush", "KoWarningSoftBrush", "\uE7BA"),
            AppNotificationKind.Progress => ("KoBrandAccentBrush", "KoBrandAccentSoftBrush", ""),
            _ => ("KoInfoBrush", "KoInfoSoftBrush", "\uE946"),
        };

        var accentBrush = ThemeBrushHelper.GetBrush(this, accentKey);
        var softBrush = ThemeBrushHelper.GetBrush(this, softKey);

        entry.AccentStrip.Background = accentBrush;
        entry.IconTile.Background = softBrush;

        if (item.Kind == AppNotificationKind.Progress)
        {
            entry.IconTile.Child = new ProgressRing
            {
                Width = 15,
                Height = 15,
                IsActive = true,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            entry.IconTile.Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 14,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        entry.TitleText.Text = item.Title;
        entry.MessageText.Text = item.Message;
        entry.MessageText.Visibility = string.IsNullOrWhiteSpace(item.Message)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(item.ActionLabel) && item.ActionCallback is not null)
        {
            entry.ActionButton.Content = item.ActionLabel;
            entry.ActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            entry.ActionButton.Visibility = Visibility.Collapsed;
        }

        entry.CloseButton.Visibility = item.Kind == AppNotificationKind.Progress
            ? Visibility.Collapsed
            : Visibility.Visible;

        AutomationProperties.SetName(entry.Root, $"{item.Title}: {item.Message}");
        AutomationProperties.SetLiveSetting(
            entry.Root,
            item.Kind == AppNotificationKind.Error
                ? AutomationLiveSetting.Assertive
                : AutomationLiveSetting.Polite);
    }

    private void ConfigureAutoDismiss(ToastVisualEntry entry, int? remainingOverrideMs = null)
    {
        entry.Timer?.Stop();
        entry.Timer = null;

        if (entry.Item.Kind == AppNotificationKind.Progress || entry.Item.DurationMs <= 0 || entry.IsHovered)
        {
            return;
        }

        var ms = remainingOverrideMs ?? entry.Item.DurationMs;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RemoveToast(entry.Item.Id, animate: true);
        };
        entry.Timer = timer;
        timer.Start();
    }

    private void RemoveToast(string id, bool animate)
    {
        if (!_entries.TryGetValue(id, out var entry))
        {
            return;
        }

        entry.Timer?.Stop();
        entry.Timer = null;
        _entries.Remove(id);

        if (!animate || _profileService.Preferences.ReduceAnimations)
        {
            ToastStack.Children.Remove(entry.Root);
            return;
        }

        var sb = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = entry.Root.Opacity,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        Storyboard.SetTarget(fade, entry.Root);
        Storyboard.SetTargetProperty(fade, "Opacity");
        sb.Children.Add(fade);
        sb.Completed += (_, _) => ToastStack.Children.Remove(entry.Root);
        sb.Begin();
    }

    private void AnimateEnter(Border root)
    {
        if (_profileService.Preferences.ReduceAnimations)
        {
            root.Opacity = 1;
            if (root.RenderTransform is TranslateTransform t)
            {
                t.Y = 0;
            }
            return;
        }

        root.Opacity = 0;
        if (root.RenderTransform is TranslateTransform transform)
        {
            transform.Y = 14;
        }

        var sb = new Storyboard();

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(190)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, root);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation
        {
            From = 14,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(210)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, root);
        Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(TranslateTransform.Y)");

        sb.Children.Add(fade);
        sb.Children.Add(slide);
        sb.Begin();
    }

    private sealed class ToastVisualEntry
    {
        public required AppNotificationItem Item { get; set; }
        public required Border Root { get; init; }
        public required Border AccentStrip { get; init; }
        public required Border IconTile { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock MessageText { get; init; }
        public required Button ActionButton { get; init; }
        public required Button CloseButton { get; init; }
        public DispatcherTimer? Timer { get; set; }
        public bool IsHovered { get; set; }
    }
}
