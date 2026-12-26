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
using Windows.Foundation;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class InAppNotificationHost : UserControl
{
    private const int MaxVisibleToasts = 4;
    private const int MinResumeDurationMs = 1500;
    private const double SwipeDismissDistance = 76.0;
    private const double SwipeDismissVelocity = 0.35;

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
        ActualThemeChanged += InAppNotificationHost_ActualThemeChanged;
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
        _feedbackService.AllNotificationsDismissed += OnAllNotificationsDismissed;
        _subscribed = true;
    }

    private void InAppNotificationHost_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_subscribed)
        {
            _feedbackService.NotificationPosted -= OnNotificationPosted;
            _feedbackService.NotificationUpdated -= OnNotificationUpdated;
            _feedbackService.NotificationDismissed -= OnNotificationDismissed;
            _feedbackService.AllNotificationsDismissed -= OnAllNotificationsDismissed;
            _subscribed = false;
        }

        foreach (var entry in _entries.Values)
        {
            StopEntryTimers(entry);
        }

        _entries.Clear();
        ToastStack.Children.Clear();
        UpdateClearAllVisibility();
    }

    private void InAppNotificationHost_ActualThemeChanged(FrameworkElement sender, object args)
    {
        foreach (var entry in _entries.Values)
        {
            ApplyVisualState(entry, animateMorph: false);
        }
    }

    private void ClearAllButton_Click(object sender, RoutedEventArgs e)
    {
        _feedbackService.DismissAll();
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

    private void OnAllNotificationsDismissed()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var dismissibleIds = _entries.Values
                .Where(e => e.Item.Kind != AppNotificationKind.Progress)
                .Select(e => e.Item.Id)
                .ToList();

            foreach (var id in dismissibleIds)
            {
                RemoveToast(id, animate: true);
            }
        });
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

        AnimateEnter(entry);
        ConfigureAutoDismiss(entry, resetDuration: true);
        UpdateClearAllVisibility();
    }

    private void UpdateToastInPlace(AppNotificationItem item)
    {
        if (!_entries.TryGetValue(item.Id, out var entry))
        {
            AddOrReplaceToast(item);
            return;
        }

        var kindChanged = entry.RenderedKind != item.Kind;
        entry.Item = item;
        ApplyVisualState(entry, animateMorph: kindChanged);
        ConfigureAutoDismiss(entry, resetDuration: true);
        UpdateClearAllVisibility();
    }

    private ToastVisualEntry BuildToastEntry(AppNotificationItem item)
    {
        var iconHost = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, 0, 0),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new CompositeTransform(),
        };

        var titleText = new TextBlock
        {
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };

        var messageText = new TextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 3,
            LineHeight = 17,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var actionButton = new Button
        {
            Height = 26,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 7, 0, 0),
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            CornerRadius = new CornerRadius(6),
            Visibility = Visibility.Collapsed,
        };

        var closeIcon = new FontIcon
        {
            Glyph = "\uE711",
            FontSize = 9.5,
        };

        var closeBtn = new Button
        {
            Width = 24,
            Height = 24,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Top,
            Opacity = 0.62,
            Content = closeIcon,
        };
        if (Application.Current?.Resources.TryGetValue("KoSubtleButtonStyle", out var subtleObj) == true
            && subtleObj is Style subtleStyle)
        {
            closeBtn.Style = subtleStyle;
        }
        else
        {
            closeBtn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            closeBtn.BorderThickness = new Thickness(0);
        }
        ToolTipService.SetToolTip(closeBtn, "Dismiss (or swipe right)");
        AutomationProperties.SetName(closeBtn, "Dismiss notification");

        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(titleText);
        textStack.Children.Add(messageText);
        textStack.Children.Add(actionButton);

        var contentGrid = new Grid
        {
            Padding = new Thickness(12, 11, 10, 11),
            ColumnSpacing = 11,
        };
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        contentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Grid.SetColumn(iconHost, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(closeBtn, 2);
        contentGrid.Children.Add(iconHost);
        contentGrid.Children.Add(textStack);
        contentGrid.Children.Add(closeBtn);

        // Whisper-thin GPU-animated countdown hairline tucked cleanly along the bottom edge
        var progressScale = new ScaleTransform { ScaleX = 1.0 };
        var progressBarFill = new Border
        {
            Height = 2,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = progressScale,
            Opacity = 0.85,
        };

        var progressTrack = new Border
        {
            Height = 2,
            Margin = new Thickness(12, 0, 12, 0),
            CornerRadius = new CornerRadius(1),
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed,
            Child = progressBarFill,
        };

        var layoutStack = new Grid();
        layoutStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layoutStack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(contentGrid, 0);
        Grid.SetRow(progressTrack, 1);
        layoutStack.Children.Add(contentGrid);
        layoutStack.Children.Add(progressTrack);

        var rootTransform = new CompositeTransform();
        var root = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Shadow = new ThemeShadow(),
            Translation = new Vector3(0, 0, 42),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = rootTransform,
            ManipulationMode = ManipulationModes.TranslateX,
            Child = layoutStack,
        };

        var entry = new ToastVisualEntry
        {
            Item = item,
            Root = root,
            RootTransform = rootTransform,
            IconHost = iconHost,
            TitleText = titleText,
            MessageText = messageText,
            ActionButton = actionButton,
            CloseButton = closeBtn,
            CloseIcon = closeIcon,
            ProgressTrack = progressTrack,
            ProgressFill = progressBarFill,
            ProgressScale = progressScale,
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
            if (entry.IsRemoving) return;
            entry.IsHovered = true;
            entry.CloseButton.Opacity = 1.0;
            PauseAutoDismiss(entry);
        };

        root.PointerExited += (_, _) =>
        {
            if (entry.IsRemoving) return;
            entry.IsHovered = false;
            entry.CloseButton.Opacity = 0.62;
            ResumeAutoDismiss(entry);
        };

        root.ManipulationStarted += (_, _) =>
        {
            if (entry.IsRemoving || entry.Item.Kind == AppNotificationKind.Progress) return;
            entry.IsDragging = true;
            PauseAutoDismiss(entry);
        };

        root.ManipulationDelta += (_, deltaArgs) =>
        {
            if (entry.IsRemoving || entry.Item.Kind == AppNotificationKind.Progress) return;
            var rawX = deltaArgs.Cumulative.Translation.X;
            // Gentle rubber-band resistance when dragging left; direct 1:1 tracking when swiping right to dismiss
            var effectiveX = rawX >= 0 ? rawX : rawX * 0.16;
            entry.RootTransform.TranslateX = effectiveX;
            entry.Root.Opacity = rawX > 0 ? Math.Clamp(1.0 - (rawX / 240.0), 0.28, 1.0) : 1.0;
        };

        root.ManipulationCompleted += (_, completedArgs) =>
        {
            if (entry.IsRemoving || entry.Item.Kind == AppNotificationKind.Progress) return;
            entry.IsDragging = false;
            var tx = entry.RootTransform.TranslateX;
            var vx = completedArgs.Velocities.Linear.X;

            if (tx >= SwipeDismissDistance || vx >= SwipeDismissVelocity)
            {
                RemoveToast(entry.Item.Id, animate: true, slideOutDistance: Math.Max(tx + 56, 120));
            }
            else
            {
                SnapBackFromDrag(entry);
                if (!entry.IsHovered)
                {
                    ResumeAutoDismiss(entry);
                }
            }
        };

        ApplyVisualState(entry, animateMorph: false);
        return entry;
    }

    private void ApplyVisualState(ToastVisualEntry entry, bool animateMorph)
    {
        var item = entry.Item;
        entry.RenderedKind = item.Kind;

        var (accentKey, softKey, glyph) = item.Kind switch
        {
            AppNotificationKind.Success => ("KoSuccessBrush", "KoSuccessSoftBrush", "\uE73E"),
            AppNotificationKind.Error => ("KoDangerBrush", "KoDangerSoftBrush", "\uEA39"),
            AppNotificationKind.Warning => ("KoWarningBrush", "KoWarningSoftBrush", "\uE7BA"),
            AppNotificationKind.Progress => ("KoBrandAccentBrush", "KoBrandAccentSoftBrush", string.Empty),
            _ => ("KoInfoBrush", "KoInfoSoftBrush", "\uE946"),
        };

        var accentBrush = ThemeBrushHelper.GetBrush(this, accentKey);
        var softBrush = ThemeBrushHelper.GetBrush(this, softKey);

        entry.Root.Background = ThemeBrushHelper.GetBrush(this, "SolidBackgroundFillColorTertiaryBrush");
        entry.Root.BorderBrush = ThemeBrushHelper.GetBrush(this, "SurfaceStrokeColorFlyoutBrush");
        entry.TitleText.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush");
        entry.MessageText.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
        entry.CloseIcon.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");

        entry.IconHost.Background = softBrush;
        entry.ProgressTrack.Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");
        entry.ProgressFill.Background = accentBrush;

        if (item.Kind == AppNotificationKind.Progress)
        {
            entry.IconHost.Child = new ProgressRing
            {
                Width = 14,
                Height = 14,
                IsActive = true,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }
        else
        {
            entry.IconHost.Child = new FontIcon
            {
                Glyph = glyph,
                FontSize = 12.5,
                Foreground = accentBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        if (animateMorph && !_profileService.Preferences.ReduceAnimations)
        {
            AnimateIconMorph(entry.IconHost);
        }

        entry.TitleText.Text = item.Title;
        entry.MessageText.Text = item.Message;
        entry.MessageText.Visibility = string.IsNullOrWhiteSpace(item.Message)
            ? Visibility.Collapsed
            : Visibility.Visible;

        if (!string.IsNullOrWhiteSpace(item.ActionLabel) && item.ActionCallback is not null)
        {
            entry.ActionButton.Content = item.ActionLabel;
            entry.ActionButton.Background = softBrush;
            entry.ActionButton.Foreground = accentBrush;
            entry.ActionButton.BorderThickness = new Thickness(0);
            entry.ActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            entry.ActionButton.Visibility = Visibility.Collapsed;
        }

        entry.CloseButton.Visibility = item.Kind == AppNotificationKind.Progress
            ? Visibility.Collapsed
            : Visibility.Visible;

        var hasCountdown = item.Kind != AppNotificationKind.Progress && item.DurationMs > 0;
        entry.ProgressTrack.Visibility = hasCountdown ? Visibility.Visible : Visibility.Collapsed;

        AutomationProperties.SetName(entry.Root, $"{item.Title}: {item.Message}");
        AutomationProperties.SetLiveSetting(
            entry.Root,
            item.Kind == AppNotificationKind.Error
                ? AutomationLiveSetting.Assertive
                : AutomationLiveSetting.Polite);
    }

    private void ConfigureAutoDismiss(ToastVisualEntry entry, bool resetDuration)
    {
        StopEntryTimers(entry);

        if (entry.Item.Kind == AppNotificationKind.Progress || entry.Item.DurationMs <= 0)
        {
            entry.RemainingMs = 0;
            entry.ProgressTrack.Visibility = Visibility.Collapsed;
            return;
        }

        if (resetDuration || entry.RemainingMs <= 0)
        {
            entry.RemainingMs = entry.Item.DurationMs;
            entry.ProgressScale.ScaleX = 1.0;
        }

        entry.ProgressTrack.Visibility = Visibility.Visible;
        if (entry.IsHovered || entry.IsDragging)
        {
            return;
        }

        StartAutoDismissCountdown(entry, entry.RemainingMs);
    }

    private void PauseAutoDismiss(ToastVisualEntry entry)
    {
        if (entry.Timer is null)
        {
            return;
        }

        var elapsedMs = (DateTimeOffset.UtcNow - entry.CountdownStartedAt).TotalMilliseconds;
        entry.RemainingMs = Math.Max(0, entry.RemainingMs - elapsedMs);
        var currentFraction = entry.Item.DurationMs > 0
            ? Math.Clamp(entry.RemainingMs / entry.Item.DurationMs, 0.0, 1.0)
            : 0.0;

        entry.Timer.Stop();
        entry.Timer = null;

        entry.ProgressStoryboard?.Stop();
        entry.ProgressStoryboard = null;
        entry.ProgressScale.ScaleX = currentFraction;
    }

    private void ResumeAutoDismiss(ToastVisualEntry entry)
    {
        if (entry.IsRemoving || entry.IsDragging || entry.Item.Kind == AppNotificationKind.Progress || entry.Item.DurationMs <= 0)
        {
            return;
        }

        var resumeMs = Math.Max(MinResumeDurationMs, entry.RemainingMs);
        entry.RemainingMs = resumeMs;
        StartAutoDismissCountdown(entry, resumeMs);
    }

    private void StartAutoDismissCountdown(ToastVisualEntry entry, double durationMs)
    {
        StopEntryTimers(entry);
        entry.CountdownStartedAt = DateTimeOffset.UtcNow;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(100, durationMs)) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RemoveToast(entry.Item.Id, animate: true);
        };
        entry.Timer = timer;
        timer.Start();

        if (!_profileService.Preferences.ReduceAnimations)
        {
            var sb = new Storyboard();
            var shrink = new DoubleAnimation
            {
                From = entry.ProgressScale.ScaleX,
                To = 0.0,
                Duration = new Duration(TimeSpan.FromMilliseconds(Math.Max(100, durationMs))),
            };
            Storyboard.SetTarget(shrink, entry.ProgressFill);
            Storyboard.SetTargetProperty(shrink, "(UIElement.RenderTransform).(ScaleTransform.ScaleX)");
            sb.Children.Add(shrink);
            entry.ProgressStoryboard = sb;
            sb.Begin();
        }
    }

    private static void StopEntryTimers(ToastVisualEntry entry)
    {
        entry.Timer?.Stop();
        entry.Timer = null;
        entry.ProgressStoryboard?.Stop();
        entry.ProgressStoryboard = null;
    }

    private void RemoveToast(string id, bool animate, double slideOutDistance = 26)
    {
        if (!_entries.TryGetValue(id, out var entry))
        {
            return;
        }

        entry.IsRemoving = true;
        StopEntryTimers(entry);
        _entries.Remove(id);
        UpdateClearAllVisibility();

        if (!animate || _profileService.Preferences.ReduceAnimations)
        {
            ToastStack.Children.Remove(entry.Root);
            return;
        }

        entry.Root.IsHitTestVisible = false;

        var sb = new Storyboard();
        var exitEase = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation
        {
            From = entry.Root.Opacity,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(165)),
            EasingFunction = exitEase,
        };
        Storyboard.SetTarget(fade, entry.Root);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slideX = new DoubleAnimation
        {
            From = entry.RootTransform.TranslateX,
            To = slideOutDistance,
            Duration = new Duration(TimeSpan.FromMilliseconds(175)),
            EasingFunction = exitEase,
        };
        Storyboard.SetTarget(slideX, entry.Root);
        Storyboard.SetTargetProperty(slideX, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");

        var scaleX = new DoubleAnimation
        {
            From = entry.RootTransform.ScaleX,
            To = 0.96,
            Duration = new Duration(TimeSpan.FromMilliseconds(165)),
            EasingFunction = exitEase,
        };
        Storyboard.SetTarget(scaleX, entry.Root);
        Storyboard.SetTargetProperty(scaleX, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)");

        var scaleY = new DoubleAnimation
        {
            From = entry.RootTransform.ScaleY,
            To = 0.96,
            Duration = new Duration(TimeSpan.FromMilliseconds(165)),
            EasingFunction = exitEase,
        };
        Storyboard.SetTarget(scaleY, entry.Root);
        Storyboard.SetTargetProperty(scaleY, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)");

        sb.Children.Add(fade);
        sb.Children.Add(slideX);
        sb.Children.Add(scaleX);
        sb.Children.Add(scaleY);
        sb.Completed += (_, _) => ToastStack.Children.Remove(entry.Root);
        sb.Begin();
    }

    private void AnimateEnter(ToastVisualEntry entry)
    {
        if (_profileService.Preferences.ReduceAnimations)
        {
            entry.Root.Opacity = 1;
            entry.RootTransform.TranslateY = 0;
            entry.RootTransform.TranslateX = 0;
            entry.RootTransform.ScaleX = 1;
            entry.RootTransform.ScaleY = 1;
            return;
        }

        entry.Root.Opacity = 0;
        entry.RootTransform.TranslateY = 16;
        entry.RootTransform.TranslateX = 0;
        entry.RootTransform.ScaleX = 0.96;
        entry.RootTransform.ScaleY = 0.96;

        var sb = new Storyboard();
        var enterEase = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4.5 };

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = enterEase,
        };
        Storyboard.SetTarget(fade, entry.Root);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slideY = new DoubleAnimation
        {
            From = 16,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(240)),
            EasingFunction = enterEase,
        };
        Storyboard.SetTarget(slideY, entry.Root);
        Storyboard.SetTargetProperty(slideY, "(UIElement.RenderTransform).(CompositeTransform.TranslateY)");

        var scaleX = new DoubleAnimation
        {
            From = 0.96,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(230)),
            EasingFunction = enterEase,
        };
        Storyboard.SetTarget(scaleX, entry.Root);
        Storyboard.SetTargetProperty(scaleX, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)");

        var scaleY = new DoubleAnimation
        {
            From = 0.96,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(230)),
            EasingFunction = enterEase,
        };
        Storyboard.SetTarget(scaleY, entry.Root);
        Storyboard.SetTargetProperty(scaleY, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)");

        sb.Children.Add(fade);
        sb.Children.Add(slideY);
        sb.Children.Add(scaleX);
        sb.Children.Add(scaleY);
        sb.Begin();
    }

    private static void AnimateIconMorph(Border iconHost)
    {
        if (iconHost.RenderTransform is not CompositeTransform)
        {
            iconHost.RenderTransform = new CompositeTransform();
        }

        var sb = new Storyboard();
        var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4 };

        var fade = new DoubleAnimation
        {
            From = 0.45,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, iconHost);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var sx = new DoubleAnimation
        {
            From = 0.84,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(210)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(sx, iconHost);
        Storyboard.SetTargetProperty(sx, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)");

        var sy = new DoubleAnimation
        {
            From = 0.84,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(210)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(sy, iconHost);
        Storyboard.SetTargetProperty(sy, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)");

        sb.Children.Add(fade);
        sb.Children.Add(sx);
        sb.Children.Add(sy);
        sb.Begin();
    }

    private void SnapBackFromDrag(ToastVisualEntry entry)
    {
        if (_profileService.Preferences.ReduceAnimations)
        {
            entry.RootTransform.TranslateX = 0;
            entry.Root.Opacity = 1;
            return;
        }

        var sb = new Storyboard();
        var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4 };

        var slideBack = new DoubleAnimation
        {
            From = entry.RootTransform.TranslateX,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(slideBack, entry.Root);
        Storyboard.SetTargetProperty(slideBack, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");

        var fadeBack = new DoubleAnimation
        {
            From = entry.Root.Opacity,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fadeBack, entry.Root);
        Storyboard.SetTargetProperty(fadeBack, "Opacity");

        sb.Children.Add(slideBack);
        sb.Children.Add(fadeBack);
        sb.Begin();
    }

    private void UpdateClearAllVisibility()
    {
        var dismissibleCount = _entries.Values.Count(e => e.Item.Kind != AppNotificationKind.Progress);
        ClearAllButton.Visibility = dismissibleCount >= 3 ? Visibility.Visible : Visibility.Collapsed;
        if (dismissibleCount >= 3)
        {
            ClearAllButtonText.Text = $"Dismiss all ({dismissibleCount})";
        }
    }

    private sealed class ToastVisualEntry
    {
        public required AppNotificationItem Item { get; set; }
        public AppNotificationKind RenderedKind { get; set; }
        public required Border Root { get; init; }
        public required CompositeTransform RootTransform { get; init; }
        public required Border IconHost { get; init; }
        public required TextBlock TitleText { get; init; }
        public required TextBlock MessageText { get; init; }
        public required Button ActionButton { get; init; }
        public required Button CloseButton { get; init; }
        public required FontIcon CloseIcon { get; init; }
        public required Border ProgressTrack { get; init; }
        public required Border ProgressFill { get; init; }
        public required ScaleTransform ProgressScale { get; init; }
        public DispatcherTimer? Timer { get; set; }
        public Storyboard? ProgressStoryboard { get; set; }
        public DateTimeOffset CountdownStartedAt { get; set; }
        public double RemainingMs { get; set; }
        public bool IsHovered { get; set; }
        public bool IsDragging { get; set; }
        public bool IsRemoving { get; set; }
    }
}
