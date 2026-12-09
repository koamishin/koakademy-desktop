using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Students;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace KoAkademyDesktop.Views.Academics;

public sealed record AcademicsNavArgs(string? InitialQuery = null, string? OpenClassId = null);

public sealed partial class AcademicsPage : Page
{
    private readonly AdminWorkspaceService _workspaceService;
    private readonly AppSessionContext _session;
    private bool _showingClasses = true;
    private List<ClassItemDto> _classes = [];
    private List<FacultyItemDto> _faculty = [];
    private CancellationTokenSource? _searchDebounceCts;
    private string? _pendingOpenClassId;
    private string? _pendingInitialQuery;

    public AcademicsPage()
    {
        InitializeComponent();

        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(AcademicsListView, 170);

        Loaded += AcademicsPage_Loaded;
        Unloaded += AcademicsPage_Unloaded;
        ActualThemeChanged += AcademicsPage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void AcademicsPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RenderTable();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AcademicsNavArgs args)
        {
            _pendingInitialQuery = args.InitialQuery;
            _pendingOpenClassId = args.OpenClassId;
            _showingClasses = true;
            if (AcademicsSelectorBar is not null && ClassesTabItem is not null)
            {
                AcademicsSelectorBar.SelectedItem = ClassesTabItem;
            }
            if (!string.IsNullOrWhiteSpace(args.InitialQuery) && SearchBox is not null)
            {
                SearchBox.Text = args.InitialQuery;
            }
        }
    }

    private async void AcademicsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged += Session_ContextChanged;
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
        if (!string.IsNullOrWhiteSpace(_pendingInitialQuery))
        {
            SearchBox.Text = _pendingInitialQuery;
            _pendingInitialQuery = null;
        }
        await LoadDataAsync();
        if (!string.IsNullOrWhiteSpace(_pendingOpenClassId))
        {
            var classIdToOpen = _pendingOpenClassId;
            _pendingOpenClassId = null;
            var fallback = _classes.FirstOrDefault(c => string.Equals(c.Id, classIdToOpen, StringComparison.OrdinalIgnoreCase));
            await OpenClassDetailDialogAsync(classIdToOpen, fallback);
        }
    }

    private void AcademicsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
            await LoadDataAsync();
        });
    }

    private async void AcademicsSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded) return;

        var wantClasses = sender.SelectedItem?.Tag?.ToString() != "faculty";
        if (wantClasses == _showingClasses)
        {
            return;
        }

        _showingClasses = wantClasses;
        Col0Header.Text = _showingClasses ? "SUBJECT & SECTION" : "FACULTY MEMBER";
        Col1Header.Text = _showingClasses ? "SCHEDULE" : "DEPARTMENT";
        Col2Header.Text = _showingClasses ? "CAPACITY" : "TEACHING LOAD";
        await LoadDataAsync(isSoftRefresh: true);
    }

    private async Task LoadDataAsync(bool isSoftRefresh = false, CancellationToken ct = default)
    {
        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            AcademicsListView.Opacity = 0.62;
        }
        else
        {
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            EmptyStateText.Visibility = Visibility.Collapsed;
        }

        if (_showingClasses)
        {
            var res = await _workspaceService.GetClassesAsync(SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            _classes = res.IsSuccess && res.Data is not null ? res.Data : [];
            CountText.Text = $"{_classes.Count:N0} {(_classes.Count == 1 ? "section" : "sections")}";
        }
        else
        {
            var res = await _workspaceService.GetFacultyAsync(SearchBox.Text, ct);
            if (ct.IsCancellationRequested) return;
            _faculty = res.IsSuccess && res.Data is not null ? res.Data : [];
            CountText.Text = $"{_faculty.Count:N0} faculty";
        }

        SearchProgressBar.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;

        RenderTable();
        AcademicsListView.Opacity = 1.0;
    }

    private void RenderTable()
    {
        AcademicsListView.Items.Clear();
        var query = SearchBox.Text.Trim();
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        if (_showingClasses)
        {
            foreach (var cls in _classes)
            {
                var accentKey = cls.FillPercent >= 95
                    ? "KoDangerBrush"
                    : (cls.FillPercent >= 80 ? "KoWarningBrush" : "KoSuccessBrush");

                var wrapper = new Border
                {
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 7, 0, 7),
                    Tag = cls,
                };

                var row = new Grid { ColumnSpacing = 16 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });

                var leftGrid = new Grid { ColumnSpacing = 10 };
                leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var strip = new Border
                {
                    Width = 3,
                    Height = 30,
                    CornerRadius = new CornerRadius(2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf(accentKey),
                };

                var codeBadge = EnterpriseVisualHelper.CreateProgramBadge(this, cls.SubjectCode, query);
                codeBadge.VerticalAlignment = VerticalAlignment.Center;

                var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                titleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, cls.SubjectTitle, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
                titleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, cls.Subtitle, query, fontSize: 11.5, defaultFgKey: "TextFillColorSecondaryBrush"));

                Grid.SetColumn(strip, 0);
                Grid.SetColumn(codeBadge, 1);
                Grid.SetColumn(titleStack, 2);
                leftGrid.Children.Add(strip);
                leftGrid.Children.Add(codeBadge);
                leftGrid.Children.Add(titleStack);

                var mid = EnterpriseVisualHelper.BuildHighlightedText(this, cls.ScheduleSummary, query, fontSize: 12.5, defaultFgKey: "TextFillColorSecondaryBrush");
                mid.VerticalAlignment = VerticalAlignment.Center;

                var right = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 5 };
                right.Children.Add(new TextBlock
                {
                    Text = $"{cls.CapacityLabel} seats",
                    HorizontalAlignment = HorizontalAlignment.Right,
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = monoFont,
                    Foreground = BrushOf(cls.FillPercent >= 95 ? "KoDangerBrush" : "TextFillColorPrimaryBrush"),
                });
                right.Children.Add(EnterpriseVisualHelper.CreateMiniBar(this, cls.FillPercent, accentKey, width: 120));

                Grid.SetColumn(leftGrid, 0);
                Grid.SetColumn(mid, 1);
                Grid.SetColumn(right, 2);
                row.Children.Add(leftGrid);
                row.Children.Add(mid);
                row.Children.Add(right);

                wrapper.Child = row;
                AcademicsListView.Items.Add(wrapper);
            }

            EmptyStateText.Visibility = _classes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        else
        {
            foreach (var fac in _faculty)
            {
                var wrapper = new Border
                {
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 7, 0, 7),
                    Tag = fac,
                };

                var row = new Grid { ColumnSpacing = 16 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });

                var identity = new Grid { ColumnSpacing = 10 };
                identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                identity.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                identity.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var strip = new Border
                {
                    Width = 3,
                    Height = 30,
                    CornerRadius = new CornerRadius(2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf("KoInfoBrush"),
                };

                var avatar = new PersonPicture { Width = 30, Height = 30, DisplayName = fac.FullName, VerticalAlignment = VerticalAlignment.Center };
                var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, fac.FullName, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
                left.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, fac.Email, query, fontSize: 11.5, defaultFgKey: "TextFillColorSecondaryBrush"));

                Grid.SetColumn(strip, 0);
                Grid.SetColumn(avatar, 1);
                Grid.SetColumn(left, 2);
                identity.Children.Add(strip);
                identity.Children.Add(avatar);
                identity.Children.Add(left);
                Grid.SetColumn(identity, 0);
                row.Children.Add(identity);

                var dept = EnterpriseVisualHelper.BuildHighlightedText(this, fac.Subtitle, query, fontSize: 12.5, defaultFgKey: "TextFillColorSecondaryBrush");
                dept.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(dept, 1);
                row.Children.Add(dept);

                var badge = new Border
                {
                    Padding = new Thickness(8, 2, 8, 3),
                    CornerRadius = new CornerRadius(4),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf("KoInfoSoftBrush"),
                    Child = new TextBlock
                    {
                        Text = fac.LoadLabel,
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        FontFamily = monoFont,
                        Foreground = BrushOf("KoInfoBrush"),
                    },
                };
                Grid.SetColumn(badge, 2);
                row.Children.Add(badge);

                wrapper.Child = row;
                AcademicsListView.Items.Add(wrapper);
            }

            EmptyStateText.Visibility = _faculty.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        try
        {
            await Task.Delay(200, ct);
            await LoadDataAsync(isSoftRefresh: true, ct: ct);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadDataAsync();

    private async void AcademicsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (!_showingClasses)
        {
            return;
        }

        if (e.ClickedItem is FrameworkElement fe && fe.Tag is ClassItemDto cls)
        {
            await OpenClassDetailDialogAsync(cls.Id, cls);
        }
    }

    private async Task OpenClassDetailDialogAsync(string classId, ClassItemDto? fallback)
    {
        var res = await _workspaceService.GetClassDetailAsync(classId);
        var detail = res.IsSuccess && res.Data is not null
            ? res.Data
            : (fallback is not null
                ? new ClassDetailDto(
                    Id: fallback.Id,
                    SubjectCode: fallback.SubjectCode,
                    SubjectTitle: fallback.SubjectTitle,
                    Section: fallback.Section,
                    FacultyName: fallback.FacultyName,
                    RoomName: fallback.RoomName,
                    EnrolledCount: fallback.EnrolledCount,
                    Capacity: fallback.Capacity,
                    FillPercent: (int)Math.Round(fallback.FillPercent),
                    ScheduleSummary: fallback.ScheduleSummary)
                : null);

        if (detail is null || XamlRoot is null)
        {
            return;
        }

        var root = new StackPanel { Spacing = 14, MinWidth = 460 };

        // Header summary card
        var summaryCard = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
        };
        var summaryStack = new StackPanel { Spacing = 4 };
        summaryStack.Children.Add(new TextBlock
        {
            Text = $"{detail.SubjectCode} — {detail.SubjectTitle}",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        });
        var metaParts = new List<string> { detail.Section };
        if (!string.IsNullOrWhiteSpace(detail.FacultyName)) metaParts.Add(detail.FacultyName);
        if (!string.IsNullOrWhiteSpace(detail.RoomName)) metaParts.Add(detail.RoomName);
        if (!string.IsNullOrWhiteSpace(detail.DeliveryMode)) metaParts.Add(detail.DeliveryMode);
        summaryStack.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", metaParts),
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        summaryStack.Children.Add(new TextBlock
        {
            Text = $"Seats: {detail.EnrolledCount} / {detail.Capacity} ({detail.FillPercent}%) · {detail.ScheduleSummary ?? "Schedule TBA"}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("KoBrandAccentBrush"),
        });
        summaryCard.Child = summaryStack;
        root.Children.Add(summaryCard);

        // Schedules
        if (detail.Schedules is { Count: > 0 } slots)
        {
            var schedStack = new StackPanel { Spacing = 6 };
            schedStack.Children.Add(new TextBlock
            {
                Text = "CLASS SCHEDULE",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            foreach (var s in slots)
            {
                schedStack.Children.Add(new TextBlock
                {
                    Text = $"{s.Day} · {s.TimeRange} · {s.RoomName ?? "TBA"}" + (string.IsNullOrWhiteSpace(s.DeliveryMode) ? string.Empty : $" ({s.DeliveryMode})"),
                    FontSize = 12.5,
                });
            }
            root.Children.Add(schedStack);
        }

        // Enrolled Students Roster (clickable to jump to StudentDetailPage)
        var rosterHeader = new TextBlock
        {
            Text = detail.Roster is { Count: > 0 }
                ? $"ENROLLED STUDENTS ({detail.Roster.Count}) — Click a student to open profile"
                : "ENROLLED STUDENTS (0)",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        };
        root.Children.Add(rosterHeader);

        string? navigateStudentId = null;
        string? navigateStudentName = null;
        ContentDialog? dialog = null;

        if (detail.Roster is { Count: > 0 } roster)
        {
            var rosterList = new StackPanel { Spacing = 4 };
            foreach (var stu in roster)
            {
                var stuBtn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(6),
                };
                var rowGrid = new Grid { ColumnSpacing = 10 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var leftInfo = new StackPanel { Spacing = 1 };
                leftInfo.Children.Add(new TextBlock { Text = stu.FullName, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
                leftInfo.Children.Add(new TextBlock
                {
                    Text = $"{stu.StudentId} · {stu.Program ?? "Student"}",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
                Grid.SetColumn(leftInfo, 0);
                rowGrid.Children.Add(leftInfo);

                var openHint = new TextBlock
                {
                    Text = $"{stu.Status ?? "Active"} ›",
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = BrushOf("KoBrandAccentBrush"),
                };
                Grid.SetColumn(openHint, 1);
                rowGrid.Children.Add(openHint);

                stuBtn.Content = rowGrid;
                var capturedId = stu.Id;
                var capturedName = stu.FullName;
                stuBtn.Click += (_, _) =>
                {
                    navigateStudentId = capturedId;
                    navigateStudentName = capturedName;
                    dialog?.Hide();
                };
                rosterList.Children.Add(stuBtn);
            }

            root.Children.Add(new ScrollViewer
            {
                MaxHeight = 260,
                Content = rosterList,
            });
        }
        else
        {
            root.Children.Add(new TextBlock
            {
                Text = "No students enrolled in this class section yet.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }

        dialog = new ContentDialog
        {
            Title = $"{detail.SubjectCode} · {detail.Section}",
            Content = root,
            CloseButtonText = "Close",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        await dialog.ShowAsync();

        if (!string.IsNullOrWhiteSpace(navigateStudentId) && App.MainWindowInstance is not null)
        {
            var queue = detail.Roster?.Select(r => r.Id).ToList() ?? [];
            App.MainWindowInstance.OpenPageInTab(
                "students",
                typeof(StudentDetailPage),
                new StudentDetailNavArgs(navigateStudentId, queue),
                navigateStudentName ?? "Student Profile",
                "\uE77B");
        }
    }
}
