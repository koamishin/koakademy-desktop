using System.Text;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentsPage : Page
{
    private readonly EnrollmentManagementService _enrollmentService;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private string _activeStatus = "all";
    private string _selectedCourseId = "all";
    private string _paymentFilter = "all";
    private int _currentPage = 1;
    private int _lastPage = 1;
    private bool _isBoardView;
    private bool _isMultiSelectMode;
    private bool _suppressStageChange;
    private bool _suppressProgramChange;

    private EnrollmentOptionsDto? _options;
    private EnrollmentWorkspaceEnvelope? _workspace;
    private List<EnrollmentListItemDto> _items = [];
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _fetchCts;

    public EnrollmentsPage()
    {
        InitializeComponent();

        _enrollmentService = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(EnrollmentsListView, 170);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(BoardColumnsGrid, 170);

        Loaded += EnrollmentsPage_Loaded;
        Unloaded += EnrollmentsPage_Unloaded;
        ActualThemeChanged += EnrollmentsPage_ActualThemeChanged;
        PreviewKeyDown += EnrollmentsPage_PreviewKeyDown;
    }

    private async void EnrollmentsPage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F5 && !KeyboardTriageHelper.ShouldIgnoreTriageKey(XamlRoot))
        {
            e.Handled = true;
            _enrollmentService.InvalidateCaches(includeOptions: false);
            await LoadDataAsync(isSoftRefresh: true, bypassCache: true);
            return;
        }

        if (_isBoardView || _isMultiSelectMode || _items.Count == 0 || KeyboardTriageHelper.ShouldIgnoreTriageKey(XamlRoot))
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.J:
                KeyboardTriageHelper.MoveListSelection(EnrollmentsListView, _items.Count, +1);
                e.Handled = true;
                break;
            case VirtualKey.K:
                KeyboardTriageHelper.MoveListSelection(EnrollmentsListView, _items.Count, -1);
                e.Handled = true;
                break;
            case VirtualKey.Enter:
                if (EnrollmentsListView.SelectedIndex >= 0 && EnrollmentsListView.SelectedIndex < _items.Count)
                {
                    OpenEnrollmentPage(_items[EnrollmentsListView.SelectedIndex]);
                    e.Handled = true;
                }
                break;
        }
    }

#if DEBUG
    internal async Task SwitchToBoardForPreviewAsync()
    {
        _isBoardView = true;
        TableViewToggle.IsChecked = false;
        BoardViewToggle.IsChecked = true;
        TableViewContainer.Visibility = Visibility.Collapsed;
        BoardViewContainer.Visibility = Visibility.Visible;
        if (_items.Count == 0)
        {
            await LoadDataAsync();
        }
        else
        {
            RenderBoard();
        }
    }
#endif

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (EnrollmentPageFeedback.PendingResult is not null)
        {
            var pending = EnrollmentPageFeedback.PendingResult;
            EnrollmentPageFeedback.PendingResult = null;
            ShowPageFeedback(pending);
        }
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void EnrollmentsPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdatePeriodBadge();
        UpdatePipelineRibbon();
        if (_isBoardView) RenderBoard();
        else RenderTable();
    }

    private async void EnrollmentsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged -= Session_ContextChanged;
        _session.ContextChanged += Session_ContextChanged;
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";

        var defaultView = App.Services.GetRequiredService<ServerProfileService>().Preferences.DefaultEnrollmentsView;
        if (string.Equals(defaultView, "board", StringComparison.OrdinalIgnoreCase) && !_isBoardView)
        {
            _isBoardView = true;
            TableViewToggle.IsChecked = false;
            BoardViewToggle.IsChecked = true;
            TableViewContainer.Visibility = Visibility.Collapsed;
            BoardViewContainer.Visibility = Visibility.Visible;
        }

        // Instant 0ms paint from in-memory TTL cache if warm, then fetch Options + Workspace in parallel!
        var hadWarmCache = _enrollmentService.TryGetCachedWorkspace(
            out var warmWorkspace,
            query: SearchBox.Text,
            status: _activeStatus,
            courseId: _selectedCourseId,
            payment: _paymentFilter,
            page: _currentPage,
            perPage: 40);

        if (hadWarmCache && warmWorkspace is not null)
        {
            ApplyWorkspaceResult(warmWorkspace);
            await LoadOptionsAsync();
        }
        else
        {
            await Task.WhenAll(
                LoadOptionsAsync(),
                LoadDataAsync(isSoftRefresh: false));
        }
    }

    private void EnrollmentsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _fetchCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        if (_session.ConnectionState == ConnectionState.Offline)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(async () =>
        {
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
            _enrollmentService.InvalidateCaches(includeOptions: true);
            await Task.WhenAll(LoadOptionsAsync(), LoadDataAsync(bypassCache: true));
        });
    }

    private async Task LoadOptionsAsync()
    {
        var res = await _enrollmentService.GetOptionsAsync();
        if (!res.IsSuccess || res.Data is null) return;

        _options = res.Data;
        _suppressProgramChange = true;
        var priorCourseId = string.IsNullOrWhiteSpace(_selectedCourseId) ? "all" : _selectedCourseId;
        ProgramFilterComboBox.Items.Clear();
        ProgramFilterComboBox.Items.Add(new ComboBoxItem { Content = "All Programs", Tag = "all" });
        var matchedIndex = 0;
        var idx = 1;
        foreach (var course in _options.Courses ?? [])
        {
            ProgramFilterComboBox.Items.Add(new ComboBoxItem { Content = course.Code, Tag = course.Id });
            if (string.Equals(course.Id, priorCourseId, StringComparison.OrdinalIgnoreCase))
            {
                matchedIndex = idx;
            }
            idx++;
        }
        ProgramFilterComboBox.SelectedIndex = matchedIndex;
        _selectedCourseId = matchedIndex > 0 ? priorCourseId : "all";
        _suppressProgramChange = false;
    }

    private async Task LoadDataAsync(bool isSoftRefresh = false, CancellationToken ct = default, bool bypassCache = false)
    {
        // Cancel any previous overlapping enrollment fetch so stale responses never race or overwrite newer searches
        _fetchCts?.Cancel();
        _fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var linkedCt = _fetchCts.Token;

        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            EnrollmentsListView.Opacity = 0.62;
            BoardColumnsGrid.Opacity = 0.62;
        }
        else
        {
            LoadingSkeleton.Visibility = Visibility.Visible;
            EnrollmentsListView.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }

        var result = await _enrollmentService.GetWorkspaceAsync(
            query: SearchBox.Text,
            status: _activeStatus,
            courseId: _selectedCourseId,
            payment: _paymentFilter,
            page: _currentPage,
            perPage: 40,
            ct: linkedCt,
            bypassCache: bypassCache);

        if (linkedCt.IsCancellationRequested)
        {
            return;
        }

        SearchProgressBar.Visibility = Visibility.Collapsed;
        LoadingSkeleton.Visibility = Visibility.Collapsed;
        EnrollmentsListView.Visibility = Visibility.Visible;

        if (!result.IsSuccess)
        {
            ShowPageFeedback(ApiResult<string>.Failure(result.ErrorMessage ?? "Could not load enrollments from server."), title: "Load Failed");
        }

        ApplyWorkspaceResult(result.IsSuccess ? result.Data : null);

        EnrollmentsListView.Opacity = 1.0;
        BoardColumnsGrid.Opacity = 1.0;
    }

    private void ApplyWorkspaceResult(EnrollmentWorkspaceEnvelope? workspace)
    {
        _workspace = workspace;
        _items = _workspace?.Data ?? [];

        var meta = _workspace?.Meta;
        var total = meta?.Total ?? _items.Count;
        var perPage = meta?.PerPage > 0 ? meta.PerPage : 40;
        _currentPage = meta?.CurrentPage > 0 ? meta.CurrentPage : _currentPage;
        _lastPage = meta?.LastPage > 0 ? meta.LastPage : 1;

        PaginationFooterBar.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        var startIdx = total == 0 ? 0 : ((_currentPage - 1) * perPage) + 1;
        var endIdx = Math.Min(total, startIdx + _items.Count - 1);
        PaginationRangeText.Text = total > 0 ? $"Showing {startIdx:N0}–{endIdx:N0} of {total:N0}" : "Showing 0 of 0";
        PageIndicatorText.Text = $"Page {_currentPage} of {_lastPage}";
        PrevPageButton.IsEnabled = _currentPage > 1;
        NextPageButton.IsEnabled = _currentPage < _lastPage;

        UpdatePeriodBadge();
        UpdatePipelineRibbon();
        UpdateBulkBarButtons();

        var query = SearchBox.Text.Trim();
        var hasFilters = _activeStatus != "all"
            || _selectedCourseId != "all"
            || _paymentFilter != "all"
            || !string.IsNullOrWhiteSpace(query);
        ResetFilterButton.Visibility = hasFilters ? Visibility.Visible : Visibility.Collapsed;
        CountSummaryText.Text = string.IsNullOrWhiteSpace(query)
            ? $"{total:N0} {(total == 1 ? "record" : "records")}"
            : $"{total:N0} {(total == 1 ? "match" : "matches")}";

        // Only build the currently visible view (skip building hidden 40-row table when in Board view!)
        if (_isBoardView) RenderBoard();
        else RenderTable();
    }

    private void UpdatePeriodBadge()
    {
        var period = _workspace?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;
        if (period is null)
        {
            PeriodBadgeText.Text = "Window Open";
            PeriodBadgeButton.Background = BrushOf("KoSurfaceSubtleBrush");
            PeriodBadgeDot.Fill = BrushOf("TextFillColorSecondaryBrush");
            PeriodBadgeText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            return;
        }

        var (bgKey, fgKey) = period.Tone?.ToLowerInvariant() switch
        {
            "success" or "green" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
            "warning" or "amber" => ("KoWarningSoftBrush", "KoWarningBrush"),
            "danger" or "red" or "destructive" => ("KoDangerSoftBrush", "KoDangerBrush"),
            "info" or "blue" => ("KoInfoSoftBrush", "KoInfoBrush"),
            _ => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
        };

        PeriodBadgeText.Text = string.IsNullOrWhiteSpace(period.PhaseLabel) ? "Enrollment Window" : period.PhaseLabel;
        PeriodBadgeButton.Background = BrushOf(bgKey);
        PeriodBadgeDot.Fill = BrushOf(fgKey);
        PeriodBadgeText.Foreground = BrushOf(fgKey);
    }

    private void UpdatePipelineRibbon()
    {
        var analytics = _workspace?.Analytics;
        var total = analytics?.ActiveCount ?? _items.Count;
        var completed = analytics?.CompletedCount ?? _items.Count(i => i.IsCompleted);
        var awaiting = analytics?.InPipelineCount ?? Math.Max(0, total - completed);
        var pct = total > 0 ? (int)Math.Round((double)completed / total * 100) : 0;

        PipelineActiveText.Text = $"{total:N0} active";
        PipelineCompletionText.Text = $"{pct}% completed";
        PipelineAwaitingText.Text = $"{awaiting:N0} awaiting";

        var unpaidCount = analytics?.UnpaidCount ?? _items.Count(i => i.Balance > 0);
        var unpaidTotal = analytics?.UnpaidBalanceTotal ?? _items.Where(i => i.Balance > 0).Sum(i => i.Balance);
        UnpaidSummaryText.Text = unpaidCount > 0 ? $"{unpaidCount} unpaid · ₱{unpaidTotal:N0}" : "All settled";

        var byStatus = (analytics?.ByStatus ?? [])
            .ToDictionary(x => x.Status, x => x.Count, StringComparer.OrdinalIgnoreCase);

        var pendingKey = _workspace?.Pipeline?.PendingStatus ?? "Pending";
        var verifiedKey = _workspace?.Pipeline?.VerifiedStatus ?? "Verified";
        var completedKey = _workspace?.Pipeline?.CompletedStatus ?? "Enrolled";

        var pendingCnt = byStatus.GetValueOrDefault(pendingKey, 0);
        var verifiedCnt = byStatus.GetValueOrDefault(verifiedKey, 0);
        var completedCnt = byStatus.GetValueOrDefault(completedKey, 0);
        var cancelledCnt = analytics?.CancelledCount ?? 0;
        var trashedCnt = analytics?.TrashedCount ?? 0;

        _suppressStageChange = true;
        StageItemAll.Text = $"All ({total})";
        StageItemPending.Tag = pendingKey;
        StageItemPending.Text = $"{pendingKey} ({pendingCnt})";
        StageItemVerified.Tag = verifiedKey;
        StageItemVerified.Text = $"{verifiedKey} ({verifiedCnt})";
        StageItemEnrolled.Tag = completedKey;
        StageItemEnrolled.Text = $"{completedKey} ({completedCnt})";
        StageItemCancelled.Text = cancelledCnt > 0 ? $"Cancelled ({cancelledCnt})" : "Cancelled";
        StageItemTrashed.Text = trashedCnt > 0 ? $"Trashed ({trashedCnt})" : "Trashed";
        _suppressStageChange = false;

        PipelineSegmentsGrid.Children.Clear();
        PipelineSegmentsGrid.ColumnDefinitions.Clear();
        if (total == 0) return;

        var segments = new (int Count, string BrushKey)[]
        {
            (pendingCnt, "KoWarningBrush"),
            (verifiedCnt, "KoInfoBrush"),
            (completedCnt, "KoSuccessBrush"),
        };

        var col = 0;
        foreach (var (count, brushKey) in segments)
        {
            if (count <= 0) continue;
            PipelineSegmentsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(count, GridUnitType.Star) });
            var bar = new Border { Background = BrushOf(brushKey), CornerRadius = new CornerRadius(3) };
            Grid.SetColumn(bar, col++);
            PipelineSegmentsGrid.Children.Add(bar);
        }
    }

    private void RenderTable()
    {
        EnrollmentsListView.Items.Clear();

        if (_items.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            UpdateBulkSelectionState();
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        var query = SearchBox.Text.Trim();
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        var queueIds = _items.Select(x => x.Id).ToList();

        foreach (var item in _items)
        {
            var stageLabel = item.IsTrashed ? "Trashed" : (item.IsCancelled ? "Cancelled" : item.Status);
            var (stageBg, stageFg) = GetStatusBrushes(stageLabel);
            var stageAccentKey = GetStageAccentBrushKey(stageLabel);

            var wrapper = new Border
            {
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 7, 0, 7),
                Tag = item,
            };

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.15, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(134) });

            // Col 0: Left 3px Semantic Stage Strip + Avatar + Highlighted Student Name + Meta/Hold Chip
            var identityGrid = new Grid { ColumnSpacing = 9 };
            identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var accentStrip = new Border
            {
                Width = 3,
                Height = 30,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(stageAccentKey),
            };

            var avatar = new PersonPicture { Width = 30, Height = 30, DisplayName = item.StudentName, VerticalAlignment = VerticalAlignment.Center };
            var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, item.StudentName, query, fontSize: 13, baseWeight: FontWeights.SemiBold));

            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (item.ActiveHoldsCount > 0)
            {
                metaRow.Children.Add(new Border
                {
                    Padding = new Thickness(5, 1, 5, 1),
                    CornerRadius = new CornerRadius(3),
                    Background = BrushOf("KoDangerSoftBrush"),
                    Child = new TextBlock
                    {
                        Text = $"{item.ActiveHoldsCount} hold{(item.ActiveHoldsCount == 1 ? "" : "s")}",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf("KoDangerBrush"),
                    },
                });
            }
            metaRow.Children.Add(new TextBlock
            {
                Text = item.SubjectsCount > 0 ? $"{item.SubjectsCount} subjects · {item.TermLabel}" : item.TermLabel,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            nameStack.Children.Add(metaRow);

            Grid.SetColumn(accentStrip, 0);
            Grid.SetColumn(avatar, 1);
            Grid.SetColumn(nameStack, 2);
            identityGrid.Children.Add(accentStrip);
            identityGrid.Children.Add(avatar);
            identityGrid.Children.Add(nameStack);
            Grid.SetColumn(identityGrid, 0);
            row.Children.Add(identityGrid);

            // Col 1: Monospace Student ID with Search Match Highlight
            var idText = EnterpriseVisualHelper.BuildHighlightedText(
                this, item.StudentId, query, fontSize: 12, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: monoFont);
            idText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(idText, 1);
            row.Children.Add(idText);

            // Col 2: Color-Coded Program Badge + Year Level
            var progStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            progStack.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, item.Program, query));
            progStack.Children.Add(new TextBlock
            {
                Text = $"Year {item.YearLevel}",
                FontSize = 11,
                Margin = new Thickness(2, 0, 0, 0),
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            Grid.SetColumn(progStack, 2);
            row.Children.Add(progStack);

            // Col 3: Tabular Balance + Visual Mini Settlement Bar
            var balStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            balStack.Children.Add(new TextBlock
            {
                Text = item.OverallTuition > 0 ? item.BalanceFormatted : "—",
                HorizontalAlignment = HorizontalAlignment.Right,
                FontFamily = monoFont,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Foreground = BrushOf(item.OverallTuition > 0 && item.Balance <= 0 ? "KoSuccessBrush" : "TextFillColorPrimaryBrush"),
            });
            if (item.OverallTuition > 0)
            {
                var barKey = item.Balance <= 0 ? "KoSuccessBrush" : (item.TotalPaid > 0 ? "KoInfoBrush" : "KoWarningBrush");
                balStack.Children.Add(EnterpriseVisualHelper.CreateMiniBar(this, item.PaymentPercent, barKey, width: 68));
            }
            Grid.SetColumn(balStack, 3);
            row.Children.Add(balStack);

            // Col 4: Crisp 4px Stage Tag + Mini Progress Dots
            var stageStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            stageStack.Children.Add(new Border
            {
                Padding = new Thickness(8, 2, 8, 2),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = stageBg,
                Child = new TextBlock { Text = stageLabel, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = stageFg },
            });
            var filledDots = item.IsCompleted ? 3 : (stageLabel.Contains("verif", StringComparison.OrdinalIgnoreCase) ? 2 : 1);
            stageStack.Children.Add(EnterpriseVisualHelper.CreateStageDots(this, filledDots, 3, stageAccentKey, item.IsCancelled || item.IsTrashed));
            Grid.SetColumn(stageStack, 4);
            row.Children.Add(stageStack);

            // Col 5: Submitted Timestamp
            var timeText = new TextBlock
            {
                Text = item.CreatedAt,
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(timeText, 5);
            row.Children.Add(timeText);

            // Col 6: Inline Contextual Quick Action
            var captured = item;
            var isPending = !item.IsCancelled && !item.IsTrashed && !item.IsCompleted && string.Equals(item.Status, "Pending", StringComparison.OrdinalIgnoreCase);
            var isVerified = !item.IsCancelled && !item.IsTrashed && !item.IsCompleted && item.Status.Contains("verif", StringComparison.OrdinalIgnoreCase);

            var actionBtn = new Button
            {
                Height = 26,
                MinWidth = 76,
                Padding = new Thickness(10, 0, 10, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(4),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
            };

            if (isPending)
            {
                actionBtn.Content = "Verify →";
                actionBtn.Background = BrushOf("KoWarningSoftBrush");
                actionBtn.Foreground = BrushOf("KoWarningBrush");
                actionBtn.BorderThickness = new Thickness(0);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(actionBtn, $"Verify {item.StudentName}");
                actionBtn.Click += async (_, _) => await InlineVerifyEnrollmentAsync(captured, actionBtn);
            }
            else if (isVerified)
            {
                actionBtn.Content = "Cashier";
                actionBtn.Background = BrushOf("KoInfoSoftBrush");
                actionBtn.Foreground = BrushOf("KoInfoBrush");
                actionBtn.BorderThickness = new Thickness(0);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(actionBtn, $"Open Cashier for {item.StudentName}");
                actionBtn.Click += (_, _) => Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(captured.Id, queueIds, "billing"));
            }
            else
            {
                actionBtn.Content = "Open";
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(actionBtn, $"Open {item.StudentName}");
                actionBtn.Click += (_, _) => OpenEnrollmentPage(captured);
            }

            var actionGroup = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (!item.IsTrashed && !item.IsCancelled)
            {
                var editBtn = new Button
                {
                    Width = 26,
                    Height = 26,
                    Padding = new Thickness(0),
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Content = new FontIcon
                    {
                        Glyph = "\uE70F",
                        FontSize = 11.5,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    },
                };
                ToolTipService.SetToolTip(editBtn, "Edit Enrollment");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editBtn, $"Edit {item.StudentName}");
                editBtn.Click += (_, _) => Frame?.Navigate(typeof(EnrollmentEditPage), new EnrollmentEditNavArgs(captured.Id, queueIds));
                actionGroup.Children.Add(editBtn);
            }

            actionGroup.Children.Add(actionBtn);
            Grid.SetColumn(actionGroup, 6);
            row.Children.Add(actionGroup);

            wrapper.Child = row;
            EnrollmentsListView.Items.Add(wrapper);
        }

        UpdateBulkSelectionState();
    }

    private void RenderBoard()
    {
        BoardColumnsGrid.Children.Clear();
        BoardColumnsGrid.ColumnDefinitions.Clear();

        var steps = _workspace?.Pipeline?.Steps ??
        [
            new("pending", "Pending", "Pending", "amber", false),
            new("verified", "Verified", "Verified", "blue", false),
            new("enrolled", "Enrolled", "Enrolled", "green", true),
        ];

        for (var col = 0; col < steps.Count; col++)
        {
            var step = steps[col];
            BoardColumnsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });

            var colItems = _items
                .Where(i => !i.IsCancelled && !i.IsTrashed && string.Equals(i.Status, step.Status, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var columnBorder = new Border
            {
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 12, 12, 12),
            };

            var colGrid = new Grid { RowSpacing = 10 };
            colGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            colGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var (bg, fg) = GetStatusBrushes(step.Status);
            var headerGrid = new Grid();
            headerGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 2, 8, 3),
                Background = bg,
                Child = new TextBlock { Text = step.Label, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
            });
            headerGrid.Children.Add(new TextBlock
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Text = colItems.Count.ToString("N0"),
            });
            Grid.SetRow(headerGrid, 0);
            colGrid.Children.Add(headerGrid);

            var cardsPanel = new StackPanel { Spacing = 8 };
            if (colItems.Count == 0)
            {
                cardsPanel.Children.Add(new TextBlock
                {
                    Text = "No enrollments in this stage.",
                    FontSize = 12,
                    Margin = new Thickness(4, 16, 4, 0),
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
            }
            else
            {
                var query = SearchBox.Text.Trim();
                var colAccentKey = GetStageAccentBrushKey(step.Status);
                foreach (var enr in colItems)
                {
                    var cardBtn = new Button
                    {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        Padding = new Thickness(10, 10, 12, 10),
                        CornerRadius = new CornerRadius(6),
                    };

                    var outerGrid = new Grid { ColumnSpacing = 9 };
                    outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                    var strip = new Border
                    {
                        Width = 3,
                        CornerRadius = new CornerRadius(2),
                        Background = BrushOf(colAccentKey),
                    };

                    var stack = new StackPanel { Spacing = 7 };
                    var topRow = new Grid { ColumnSpacing = 8 };
                    topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var av = new PersonPicture { Width = 28, Height = 28, DisplayName = enr.StudentName };
                    var titleStack = new StackPanel { Spacing = 2 };
                    titleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, enr.StudentName, query, fontSize: 13, baseWeight: FontWeights.SemiBold));

                    var subMetaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    subMetaRow.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, enr.Program, query));
                    subMetaRow.Children.Add(new TextBlock { Text = $"Yr {enr.YearLevel} · {enr.StudentId}", FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = BrushOf("TextFillColorSecondaryBrush") });
                    titleStack.Children.Add(subMetaRow);

                    Grid.SetColumn(av, 0); Grid.SetColumn(titleStack, 1);
                    topRow.Children.Add(av); topRow.Children.Add(titleStack);
                    stack.Children.Add(topRow);

                    var bottomRow = new Grid();
                    bottomRow.Children.Add(new TextBlock
                    {
                        Text = enr.OverallTuition > 0 ? enr.BalanceFormatted : enr.TermLabel,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf(enr.OverallTuition > 0 && enr.Balance <= 0 ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"),
                    });
                    bottomRow.Children.Add(new TextBlock
                    {
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Text = enr.CreatedAt,
                        FontSize = 11,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    });
                    stack.Children.Add(bottomRow);

                    Grid.SetColumn(strip, 0); Grid.SetColumn(stack, 1);
                    outerGrid.Children.Add(strip); outerGrid.Children.Add(stack);

                    cardBtn.Content = outerGrid;
                    var captured = enr;
                    cardBtn.Click += (_, _) => OpenEnrollmentPage(captured);
                    cardsPanel.Children.Add(cardBtn);
                }
            }

            var scroll = new ScrollViewer { Content = cardsPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetRow(scroll, 1);
            colGrid.Children.Add(scroll);

            columnBorder.Child = colGrid;
            Grid.SetColumn(columnBorder, col);
            BoardColumnsGrid.Children.Add(columnBorder);
        }
    }

    // --- Page Navigation (Dedicated Enterprise Pages — No Heavy Modals!) ---

    private void EnrollmentsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_isMultiSelectMode) return;
        if (e.ClickedItem is FrameworkElement fe && fe.Tag is EnrollmentListItemDto summary)
        {
            OpenEnrollmentPage(summary);
        }
    }

    private async Task InlineVerifyEnrollmentAsync(EnrollmentListItemDto item, Button triggerButton)
    {
        await ActionModalHelper.RunButtonBusyAsync(triggerButton, "Verifying...", async () =>
        {
            using var progress = _feedback.BeginProgress("Verifying Enrollment", $"Advancing {item.StudentName} to Cashier...");
            var res = await _enrollmentService.ExecuteTransitionAsync(item.Id);

            if (res.IsSuccess)
            {
                var msg = string.IsNullOrWhiteSpace(res.Data)
                    ? $"{item.StudentName} verified and advanced to Cashier."
                    : res.Data;
                progress.CompleteSuccess("Enrollment Verified", msg);
                SetLocalInfoBar(InfoBarSeverity.Success, msg);
                await LoadDataAsync(isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? $"Could not verify {item.StudentName}.";
                progress.CompleteError("Verification Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    private void OpenEnrollmentPage(EnrollmentListItemDto summary)
    {
        var queue = _items.Select(x => x.Id).ToList();
        Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(summary.Id, queue));
    }

    private void NewEnrollmentButton_Click(object sender, RoutedEventArgs e)
        => Frame?.Navigate(typeof(EnrollmentCreatePage), new EnrollmentCreateNavArgs(Options: _options));

    private void ConfigurePeriod_Click(object sender, RoutedEventArgs e)
        => Frame?.Navigate(typeof(EnrollmentPeriodPage));

    private void ToolsBatchEnrollment_Click(object sender, RoutedEventArgs e)
        => Frame?.Navigate(typeof(EnrollmentBatchPage), _options);

    private void ToolsWaitlists_Click(object sender, RoutedEventArgs e)
        => Frame?.Navigate(typeof(EnrollmentWaitlistsPage));

    private async void ToolsExportCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0)
        {
            ShowPageFeedback(ApiResult<string>.Failure("There are no enrollment records in the current view to export."));
            return;
        }

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Student ID,Student Name,Program,Year Level,School Year,Semester,Status,Subjects,Overall Tuition,Total Paid,Balance,Submitted");
            foreach (var item in _items)
            {
                var status = item.IsTrashed ? "Trashed" : (item.IsCancelled ? "Cancelled" : item.Status);
                sb.AppendLine(string.Join(",",
                    Csv(item.StudentId), Csv(item.StudentName), Csv(item.Program), item.YearLevel,
                    Csv(item.SchoolYear), item.Semester, Csv(status), item.SubjectsCount,
                    item.OverallTuition.ToString("F2"), item.TotalPaid.ToString("F2"), item.Balance.ToString("F2"),
                    Csv(item.CreatedAt)));
            }

            var fullPath = await DesktopFilePickerService.SaveTextWithPickerAsync(
                sb.ToString(),
                $"koakademy-enrollments-{DateTime.Now:yyyyMMdd-HHmm}.csv",
                xamlRoot: XamlRoot,
                ownerWindow: App.MainWindowInstance,
                fileTypeLabel: "CSV (Comma delimited)",
                extension: ".csv");
            if (string.IsNullOrWhiteSpace(fullPath)) return;

            var fileName = System.IO.Path.GetFileName(fullPath);
            var msg = $"Exported {_items.Count} enrollment(s) to {fileName}.";
            SetLocalInfoBar(InfoBarSeverity.Success, $"Exported {_items.Count} enrollment(s) to {fullPath}");
            _feedback.ShowSuccess("CSV Exported", msg, "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(fullPath));
        }
        catch (Exception ex)
        {
            ShowPageFeedback(ApiResult<string>.Failure($"CSV export failed: {ex.Message}"), title: "Export Failed");
        }
    }

    // --- Bulk Actions ---

    private void EnrollmentsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isMultiSelectMode) UpdateBulkSelectionState();
    }

    private void SelectModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        _isMultiSelectMode = SelectModeToggle.IsChecked == true;
        EnrollmentsListView.SelectionMode = _isMultiSelectMode ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        UpdateBulkBarButtons();
        UpdateBulkSelectionState();
    }

    private void UpdateBulkBarButtons()
    {
        var isTrashed = _activeStatus == "trashed";
        var isCancelled = _activeStatus == "cancelled";
        BulkAdvanceButton.Visibility = isTrashed || isCancelled ? Visibility.Collapsed : Visibility.Visible;
        BulkCancelButton.Visibility = isTrashed || isCancelled ? Visibility.Collapsed : Visibility.Visible;
        BulkResendButton.Visibility = isTrashed || isCancelled ? Visibility.Collapsed : Visibility.Visible;
        BulkArchiveButton.Visibility = isTrashed ? Visibility.Collapsed : Visibility.Visible;
        BulkRestoreButton.Visibility = isTrashed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateBulkSelectionState()
    {
        var count = _isMultiSelectMode ? EnrollmentsListView.SelectedItems.Count : 0;
        BulkSelectionCountText.Text = $"{count} selected";
        BulkActionBar.Visibility = _isMultiSelectMode && count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<int> GetSelectedEnrollmentIds()
    {
        var ids = new List<int>();
        foreach (var sel in EnrollmentsListView.SelectedItems)
        {
            if (sel is FrameworkElement fe && fe.Tag is EnrollmentListItemDto item && int.TryParse(item.Id, out var id))
            {
                ids.Add(id);
            }
        }
        return ids;
    }

    private async void BulkAdvanceButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedEnrollmentIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Enrollments Selected", "Select at least one enrollment first.");
            return;
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Advance {ids.Count} Enrollment(s)?",
            $"This will advance {ids.Count} selected enrollment record(s) to their next workflow stage.",
            "Advance Selected"))
        {
            return;
        }

        await ExecuteBulkAsync("advance", sender as Button, "Advancing...");
    }

    private async void BulkArchiveButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedEnrollmentIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Enrollments Selected", "Select at least one enrollment first.");
            return;
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Move {ids.Count} Enrollment(s) to Trash?",
            $"The {ids.Count} selected enrollment(s) will be moved to Trash and removed from active term lists.",
            "Move to Trash",
            consequenceNote: "Trashed enrollments can still be restored later from the Trashed tab.",
            isDanger: true))
        {
            return;
        }

        await ExecuteBulkAsync("delete", sender as Button, "Archiving...");
    }

    private async void BulkRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedEnrollmentIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Enrollments Selected", "Select at least one trashed enrollment first.");
            return;
        }

        await ExecuteBulkAsync("restore", sender as Button, "Restoring...");
    }

    private async void BulkCancelButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedEnrollmentIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Enrollments Selected", "Select at least one enrollment to cancel.");
            return;
        }

        var reason = await ActionModalHelper.PromptReasonAsync(
            XamlRoot,
            $"Cancel {ids.Count} Enrollment(s)",
            "Enter the registrar reason for cancelling these selected enrollments.",
            "Cancel Enrollments",
            "e.g. Student withdrew before classes started",
            minLength: 3,
            isDanger: true);
        if (reason is null)
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Cancelling...", async () =>
        {
            using var progress = _feedback.BeginProgress("Cancelling Enrollments", $"Processing {ids.Count} selected record(s)...");
            var res = await _enrollmentService.RunBulkActionAsync(ids, "cancel", reason);
            if (res.IsSuccess)
            {
                var msg = res.Data ?? $"Cancelled {ids.Count} enrollment(s).";
                progress.CompleteSuccess("Enrollments Cancelled", msg);
                SetLocalInfoBar(InfoBarSeverity.Success, msg);
                SelectModeToggle.IsChecked = false;
                await LoadDataAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not cancel selected enrollments.";
                progress.CompleteError("Bulk Cancel Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    private async void BulkResendButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedEnrollmentIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Enrollments Selected", "Select at least one enrollment first.");
            return;
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Resend Assessment Emails ({ids.Count})?",
            $"Queue assessment notification emails for {ids.Count} selected enrollment(s)?",
            "Send Emails"))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Sending...", async () =>
        {
            using var progress = _feedback.BeginProgress("Resending Assessments", $"0 of {ids.Count} sent...");
            var sent = 0;
            var failures = new List<string>();
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                progress.Update($"Sending {i + 1} of {ids.Count}...");
                var r = await _enrollmentService.ResendAssessmentAsync(id.ToString());
                if (r.IsSuccess)
                {
                    sent++;
                }
                else
                {
                    failures.Add($"Enrollment #{id}: {r.ErrorMessage ?? "Failed"}");
                }
            }

            if (failures.Count == 0)
            {
                var msg = $"Queued assessment email resend for all {sent} enrollment(s).";
                progress.CompleteSuccess("Assessments Queued", msg);
                SetLocalInfoBar(InfoBarSeverity.Success, msg);
                SelectModeToggle.IsChecked = false;
            }
            else if (sent > 0)
            {
                var msg = $"Queued {sent} of {ids.Count} email(s); {failures.Count} failed.";
                progress.CompleteWarning("Partial Assessment Resend", msg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Assessment Resend Results", msg, failures, isWarning: true));
                SetLocalInfoBar(InfoBarSeverity.Warning, msg);
            }
            else
            {
                var msg = $"Could not resend assessment emails ({failures.Count} failed).";
                progress.CompleteError("Assessment Resend Failed", failures.FirstOrDefault() ?? msg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Assessment Resend Errors", msg, failures, isError: true));
                SetLocalInfoBar(InfoBarSeverity.Error, msg);
            }
        });
    }

    private async void PrevPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage <= 1) return;
        _currentPage--;
        await LoadDataAsync(isSoftRefresh: true);
    }

    private async void NextPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage >= _lastPage) return;
        _currentPage++;
        await LoadDataAsync(isSoftRefresh: true);
    }

    private async Task ExecuteBulkAsync(string action, Button? triggerButton = null, string busyLabel = "Applying...")
    {
        var ids = GetSelectedEnrollmentIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Enrollments Selected", "Select at least one enrollment first.");
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(triggerButton, busyLabel, async () =>
        {
            using var progress = _feedback.BeginProgress("Applying Bulk Action", $"Updating {ids.Count} enrollment(s)...");
            var res = await _enrollmentService.RunBulkActionAsync(ids, action);
            if (res.IsSuccess)
            {
                var msg = res.Data ?? $"Updated {ids.Count} enrollment(s).";
                progress.CompleteSuccess("Bulk Update Complete", msg);
                SetLocalInfoBar(InfoBarSeverity.Success, msg);
                SelectModeToggle.IsChecked = false;
                await LoadDataAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Bulk action failed.";
                progress.CompleteError("Bulk Action Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    // --- Filters & View Switching ---

    private async void StageSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressStageChange) return;

        if (sender.SelectedItem?.Tag is string statusKey && statusKey != _activeStatus)
        {
            _activeStatus = statusKey;
            _currentPage = 1;
            if (_isBoardView && statusKey is "trashed" or "cancelled")
            {
                SwitchToTableMode();
            }
            await LoadDataAsync(isSoftRefresh: true);
        }
    }

    private async void UnpaidFilterToggle_Click(object sender, RoutedEventArgs e)
    {
        _paymentFilter = UnpaidFilterToggle.IsChecked == true ? "unpaid" : "all";
        _currentPage = 1;
        await LoadDataAsync(isSoftRefresh: true);
    }

    private async void ProgramFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProgramChange) return;
        _selectedCourseId = ProgramFilterComboBox.SelectedItem is ComboBoxItem ci ? (ci.Tag?.ToString() ?? "all") : "all";
        _currentPage = 1;
        await LoadDataAsync(isSoftRefresh: true);
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        try
        {
            await Task.Delay(250, ct);
            _currentPage = 1;
            await LoadDataAsync(isSoftRefresh: true, ct: ct);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void ResetFilterButton_Click(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _suppressStageChange = true;
        _suppressProgramChange = true;
        _activeStatus = "all";
        _selectedCourseId = "all";
        _paymentFilter = "all";
        _currentPage = 1;
        StageSelectorBar.SelectedItem = StageItemAll;
        if (ProgramFilterComboBox.Items.Count > 0) ProgramFilterComboBox.SelectedIndex = 0;
        UnpaidFilterToggle.IsChecked = false;
        SearchBox.Text = string.Empty;
        _suppressStageChange = false;
        _suppressProgramChange = false;
        await LoadDataAsync(isSoftRefresh: true);
    }

    private void TableViewToggle_Click(object sender, RoutedEventArgs e) => SwitchToTableMode();

    private void SwitchToTableMode()
    {
        _isBoardView = false;
        TableViewToggle.IsChecked = true;
        BoardViewToggle.IsChecked = false;
        TableViewContainer.Visibility = Visibility.Visible;
        BoardViewContainer.Visibility = Visibility.Collapsed;
        RenderTable();
    }

    private void BoardViewToggle_Click(object sender, RoutedEventArgs e)
    {
        _isBoardView = true;
        TableViewToggle.IsChecked = false;
        BoardViewToggle.IsChecked = true;
        SelectModeToggle.IsChecked = false;
        TableViewContainer.Visibility = Visibility.Collapsed;
        BoardViewContainer.Visibility = Visibility.Visible;
        RenderBoard();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _enrollmentService.InvalidateCaches();
        await LoadDataAsync(bypassCache: true);
    }

    // --- Helpers ---

    private void SetLocalInfoBar(InfoBarSeverity severity, string message)
    {
        PageActionInfoBar.Severity = severity;
        PageActionInfoBar.Message = message;
        PageActionInfoBar.IsOpen = true;
    }

    private void ShowPageFeedback(ApiResult<string> res, string? title = null)
    {
        var severity = res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        var msg = res.IsSuccess ? (res.Data ?? "Saved.") : (res.ErrorMessage ?? "Action failed.");
        SetLocalInfoBar(severity, msg);
        _feedback.Show(severity, msg, title ?? (res.IsSuccess ? "Enrollments Updated" : "Enrollment Action Failed"));
    }

    private static string Csv(string? value)
    {
        var text = value ?? string.Empty;
        return text.Contains(',') || text.Contains('"') || text.Contains('\n')
            ? $"\"{text.Replace("\"", "\"\"")}\""
            : text;
    }

    private static string GetStageAccentBrushKey(string status)
    {
        var lower = status.ToLowerInvariant();
        if (lower.Contains("enroll") || lower.Contains("approv") || lower.Contains("complet"))
            return "KoSuccessBrush";
        if (lower.Contains("verif"))
            return "KoInfoBrush";
        if (lower.Contains("cancel") || lower.Contains("reject") || lower.Contains("trash"))
            return "KoDangerBrush";
        return "KoWarningBrush";
    }

    private (Brush Background, Brush Foreground) GetStatusBrushes(string status)
    {
        var lower = status.ToLowerInvariant();
        if (lower.Contains("enroll") || lower.Contains("approv") || lower.Contains("complet"))
            return (BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"));
        if (lower.Contains("verif"))
            return (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush"));
        if (lower.Contains("cancel") || lower.Contains("reject") || lower.Contains("trash"))
            return (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush"));
        return (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"));
    }
}
