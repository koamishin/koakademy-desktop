using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Dashboards;

public sealed partial class AdminOverviewPage : Page
{
    private readonly AppSessionContext _session;
    private readonly AuthSessionService _authService;
    private readonly EnrollmentManagementService _enrollmentService;
    private readonly AppFeedbackService _feedback;

    private EnrollmentWorkspaceEnvelope? _workspace;
    private List<EnrollmentListItemDto> _items = [];

    public AdminOverviewPage()
    {
        InitializeComponent();

        _session = App.Services.GetRequiredService<AppSessionContext>();
        _authService = App.Services.GetRequiredService<AuthSessionService>();
        _enrollmentService = App.Services.GetRequiredService<EnrollmentManagementService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        Loaded += AdminOverviewPage_Loaded;
        Unloaded += AdminOverviewPage_Unloaded;
        ActualThemeChanged += AdminOverviewPage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private async void AdminOverviewPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged += Session_ContextChanged;
        await LoadDashboardAsync();
    }

    private void AdminOverviewPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void AdminOverviewPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (App.Services.GetRequiredService<ThemeService>().IsRefreshingTheme)
        {
            return;
        }

        RenderWorkspacePanels();
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        if (_session.ConnectionState == ConnectionState.Offline)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(async () => await LoadDashboardAsync());
    }

    private async Task LoadDashboardAsync()
    {
        RenderSnapshot();

        QueueLoadingRing.IsActive = true;
        QueueLoadingRing.Visibility = Visibility.Visible;
        AttentionEmptyText.Visibility = Visibility.Collapsed;

        var res = await _enrollmentService.GetWorkspaceAsync(status: "all");

        QueueLoadingRing.IsActive = false;
        QueueLoadingRing.Visibility = Visibility.Collapsed;

        if (!res.IsSuccess)
        {
            _feedback.ShowWarning("Dashboard Refresh Incomplete", res.ErrorMessage ?? "Could not load latest enrollments overview from server.");
        }

        _workspace = res.IsSuccess ? res.Data : null;
        _items = _workspace?.Data ?? [];

        RenderWorkspacePanels();
    }

    private void RenderSnapshot()
    {
        var user = _session.User;
        var counts = _session.SidebarCounts;

        var firstName = ExtractFirstName(user?.Name);
        var greeting = DateTime.Now.Hour switch
        {
            < 12 => "Good morning",
            < 18 => "Good afternoon",
            _ => "Good evening",
        };
        GreetingText.Text = string.IsNullOrWhiteSpace(firstName) ? greeting : $"{greeting}, {firstName}";
        ContextSubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
        RoleLabelText.Text = user?.RoleLabel ?? "Administrator";

        var students = counts?.Students ?? 0;
        var enrollments = counts?.Enrollments ?? 0;
        var classes = counts?.Classes ?? 0;
        var faculty = counts?.Faculties ?? 0;
        var rooms = counts?.Rooms ?? 0;
        var departments = counts?.Departments ?? 0;
        var users = counts?.Users ?? 0;

        KpiStudentsValue.Text = students.ToString("N0");
        KpiEnrollmentsValue.Text = enrollments.ToString("N0");

        ClassesStatText.Text = classes.ToString("N0");
        FacultyStatText.Text = faculty.ToString("N0");
        FacilitiesStatText.Text = $"{rooms:N0} rooms · {departments:N0} depts";
        AccountsStatText.Text = users.ToString("N0");
    }

    private void RenderWorkspacePanels()
    {
        var activeItems = _items.Where(i => !i.IsCancelled && !i.IsTrashed).ToList();
        var analytics = _workspace?.Analytics;

        var totalActive = analytics?.ActiveCount ?? activeItems.Count;
        var completed = analytics?.CompletedCount ?? activeItems.Count(i => i.IsCompleted);
        var pct = totalActive > 0 ? (int)Math.Round((double)completed / totalActive * 100) : 0;

        var unpaidCount = analytics?.UnpaidCount ?? activeItems.Count(i => i.Balance > 0);
        var unpaidTotal = analytics?.UnpaidBalanceTotal ?? activeItems.Where(i => i.Balance > 0).Sum(i => i.Balance);

        var attentionItems = activeItems
            .Where(i => i.ActiveHoldsCount > 0 || !i.IsCompleted || i.Balance > 0)
            .OrderByDescending(i => i.ActiveHoldsCount > 0)
            .ThenBy(i => i.Status.Equals("Pending", StringComparison.OrdinalIgnoreCase) ? 0 : (i.IsCompleted ? 2 : 1))
            .ThenByDescending(i => i.Balance)
            .ToList();

        KpiEnrollmentsValue.Text = totalActive.ToString("N0");
        KpiEnrollmentsMeta.Text = $"{pct}% completed · {completed:N0} enrolled";
        KpiUnpaidValue.Text = $"₱{unpaidTotal:N0}";
        KpiUnpaidMeta.Text = unpaidCount > 0 ? $"{unpaidCount:N0} {(unpaidCount == 1 ? "account" : "accounts")} unpaid" : "All accounts settled";
        KpiAttentionValue.Text = attentionItems.Count.ToString("N0");
        var holdCount = activeItems.Count(i => i.ActiveHoldsCount > 0);
        KpiAttentionMeta.Text = holdCount > 0
            ? $"{holdCount} with active holds · {Math.Max(0, attentionItems.Count - holdCount)} awaiting handoff"
            : "Pending verification & cashier";

        RenderAttentionQueue(attentionItems, activeItems.Select(i => i.Id).ToList());
        RenderProgramDistribution(activeItems);
        RenderPipelineFunnel(totalActive, completed, activeItems, analytics);
    }

    private void RenderAttentionQueue(List<EnrollmentListItemDto> attentionItems, List<string> queueIds)
    {
        AttentionQueueListView.Items.Clear();

        if (attentionItems.Count == 0)
        {
            AttentionEmptyText.Visibility = Visibility.Visible;
            return;
        }

        AttentionEmptyText.Visibility = Visibility.Collapsed;
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        foreach (var item in attentionItems.Take(5))
        {
            var isHold = item.ActiveHoldsCount > 0;
            var isPending = string.Equals(item.Status, "Pending", StringComparison.OrdinalIgnoreCase);

            var accentKey = isHold ? "KoDangerBrush" : (isPending ? "KoWarningBrush" : "KoInfoBrush");
            var pillBgKey = isHold ? "KoDangerSoftBrush" : (isPending ? "KoWarningSoftBrush" : "KoInfoSoftBrush");
            var pillText = isHold
                ? $"{item.ActiveHoldsCount} hold{(item.ActiveHoldsCount == 1 ? "" : "s")}"
                : (isPending ? "Verify" : (item.Balance > 0 ? $"{item.BalanceFormatted} due" : item.Status));

            var wrapper = new Border
            {
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 8, 0, 8),
                Tag = (item, queueIds),
            };

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var strip = new Border
            {
                Width = 3,
                Height = 30,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(accentKey),
            };

            var avatar = new PersonPicture
            {
                Width = 28,
                Height = 28,
                DisplayName = item.StudentName,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock
            {
                Text = item.StudentName,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            nameStack.Children.Add(new TextBlock
            {
                Text = $"{item.StudentId} · Year {item.YearLevel}",
                FontSize = 11,
                FontFamily = monoFont,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var progBadge = EnterpriseVisualHelper.CreateProgramBadge(this, item.Program);
            progBadge.VerticalAlignment = VerticalAlignment.Center;

            var reasonPill = new Border
            {
                Padding = new Thickness(8, 2, 8, 3),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(pillBgKey),
                Child = new TextBlock
                {
                    Text = pillText,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(accentKey),
                },
            };

            var chevron = new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            };

            Grid.SetColumn(strip, 0);
            Grid.SetColumn(avatar, 1);
            Grid.SetColumn(nameStack, 2);
            Grid.SetColumn(progBadge, 3);
            Grid.SetColumn(reasonPill, 4);
            Grid.SetColumn(chevron, 5);

            row.Children.Add(strip);
            row.Children.Add(avatar);
            row.Children.Add(nameStack);
            row.Children.Add(progBadge);
            row.Children.Add(reasonPill);
            row.Children.Add(chevron);

            wrapper.Child = row;
            AttentionQueueListView.Items.Add(wrapper);
        }
    }

    private void RenderProgramDistribution(List<EnrollmentListItemDto> activeItems)
    {
        ProgramDistributionPanel.Children.Clear();
        ProgramTotalText.Text = $"{activeItems.Count:N0} active";

        if (activeItems.Count == 0)
        {
            ProgramDistributionPanel.Children.Add(new TextBlock
            {
                Text = "No active program enrollments yet.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var groups = activeItems
            .GroupBy(i => string.IsNullOrWhiteSpace(i.Program) ? "Unassigned" : i.Program.Trim())
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key)
            .ToList();

        var maxCount = Math.Max(1, groups[0].Count());
        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        var accentBrush = BrushOf("KoBrandAccentBrush");
        var rank = 0;

        foreach (var grp in groups)
        {
            var count = grp.Count();
            var sharePct = (int)Math.Round((double)count / activeItems.Count * 100);
            var barRatio = Math.Clamp((double)count / maxCount, 0.08, 1.0);
            var barOpacity = Math.Max(0.36, 1.0 - (rank * 0.16));
            rank++;

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });

            var badge = EnterpriseVisualHelper.CreateProgramBadge(this, grp.Key);
            badge.VerticalAlignment = VerticalAlignment.Center;

            var barGrid = new Grid { Height = 7, VerticalAlignment = VerticalAlignment.Center };
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(barRatio, GridUnitType.Star) });
            barGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, 1.0 - barRatio), GridUnitType.Star) });

            var track = new Border
            {
                CornerRadius = new CornerRadius(3.5),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            Grid.SetColumnSpan(track, 2);

            var fill = new Border
            {
                CornerRadius = new CornerRadius(3.5),
                Background = accentBrush,
                Opacity = barOpacity,
            };
            Grid.SetColumn(fill, 0);

            barGrid.Children.Add(track);
            barGrid.Children.Add(fill);

            var statText = new TextBlock
            {
                Text = $"{count} ({sharePct}%)",
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11.5,
                FontFamily = monoFont,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            };

            Grid.SetColumn(badge, 0);
            Grid.SetColumn(barGrid, 1);
            Grid.SetColumn(statText, 2);

            row.Children.Add(badge);
            row.Children.Add(barGrid);
            row.Children.Add(statText);

            ProgramDistributionPanel.Children.Add(row);
        }
    }

    private void RenderPipelineFunnel(
        int totalActive,
        int completed,
        List<EnrollmentListItemDto> activeItems,
        EnrollmentAnalyticsDto? analytics)
    {
        PipelineFunnelPanel.Children.Clear();
        var pct = totalActive > 0 ? (int)Math.Round((double)completed / totalActive * 100) : 0;
        FunnelCompletionText.Text = $"{pct}% enrolled";

        var byStatus = (analytics?.ByStatus ?? [])
            .ToDictionary(x => x.Status, x => x.Count, StringComparer.OrdinalIgnoreCase);

        var pendingKey = _workspace?.Pipeline?.PendingStatus ?? "Pending";
        var verifiedKey = _workspace?.Pipeline?.VerifiedStatus ?? "Verified";
        var completedKey = _workspace?.Pipeline?.CompletedStatus ?? "Enrolled";

        var pendingCnt = byStatus.GetValueOrDefault(pendingKey, activeItems.Count(i => string.Equals(i.Status, pendingKey, StringComparison.OrdinalIgnoreCase)));
        var verifiedCnt = byStatus.GetValueOrDefault(verifiedKey, activeItems.Count(i => string.Equals(i.Status, verifiedKey, StringComparison.OrdinalIgnoreCase)));
        var enrolledCnt = byStatus.GetValueOrDefault(completedKey, activeItems.Count(i => i.IsCompleted));

        var stages = new (string Label, int Count, string BrushKey)[]
        {
            ("Pending Verification", pendingCnt, "KoWarningBrush"),
            ("Verified · Cashier", verifiedCnt, "KoInfoBrush"),
            ("Officially Enrolled", enrolledCnt, "KoSuccessBrush"),
        };

        var denom = Math.Max(1, totalActive);
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        foreach (var (label, count, brushKey) in stages)
        {
            var stagePct = totalActive > 0 ? (int)Math.Round((double)count / denom * 100) : 0;
            var block = new StackPanel { Spacing = 5 };

            var header = new Grid();
            header.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
            });
            header.Children.Add(new TextBlock
            {
                Text = $"{count:N0} ({stagePct}%)",
                HorizontalAlignment = HorizontalAlignment.Right,
                FontSize = 11.5,
                FontFamily = monoFont,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });

            var bar = new ProgressBar
            {
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Maximum = 100,
                Value = stagePct,
                Foreground = BrushOf(brushKey),
            };

            block.Children.Add(header);
            block.Children.Add(bar);
            PipelineFunnelPanel.Children.Add(block);
        }
    }

    private void AttentionQueueListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FrameworkElement fe && fe.Tag is ValueTuple<EnrollmentListItemDto, List<string>> pair)
        {
            var (item, queueIds) = pair;
            var initialTab = item.ActiveHoldsCount > 0
                ? "governance"
                : (string.Equals(item.Status, "Verified", StringComparison.OrdinalIgnoreCase) ? "billing" : null);
            Frame.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(item.Id, queueIds, initialTab));
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await ActionModalHelper.RunButtonBusyAsync(RefreshButton, "Refreshing...", async () =>
        {
            var synced = await _authService.RefreshBootstrapAsync();
            await LoadDashboardAsync();
            if (synced)
            {
                _feedback.ShowSuccess("Dashboard Synced", "Campus KPIs and attention queue are up to date.");
            }
            else
            {
                _feedback.ShowWarning("Offline or Sync Failed", "Could not refresh campus snapshot from the server.");
            }
        });
    }

    private void OpenEnrollments_Click(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateToTag("enrollments");

    private void NewEnrollment_Click(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateToTag("enrollments.create");

    private void OpenBatch_Click(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateToTag("enrollments.batch");

    private void OpenWaitlists_Click(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateToTag("enrollments.waitlists");

    private void OpenPeriod_Click(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateToTag("enrollments.period");

    private static string? ExtractFirstName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return null;
        }

        var honorifics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Dr.", "Dr", "Mr.", "Mr", "Ms.", "Ms", "Mrs.", "Mrs", "Prof.", "Prof", "Engr.", "Engr", "Atty.", "Atty", "Rev.", "Rev", "Sr.", "Fr.",
        };

        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            if (!honorifics.Contains(part))
            {
                return part;
            }
        }

        return parts.FirstOrDefault();
    }
}
