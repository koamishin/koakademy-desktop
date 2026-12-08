using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentsPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly AppSessionContext _session;

    private readonly (string Key, string Label, string Glyph)[] _triageQueues =
    [
        ("all", "All Students", "\uE716"),
        ("enrolled", "Enrolled", "\uE73E"),
        ("not_cleared", "Not Cleared", "\uE7BA"),
        ("archived", "Archived", "\uE74D"),
    ];

    private string _activeFilter = "all";
    private string _selectedCourseId = "all";
    private string _activeInspectorTab = "overview";
    private bool _isMultiSelectMode;
    private bool _suppressProgramChange;
    private bool _suppressTriageChange;

    private StudentOptionsDto? _options;
    private List<StudentItemDto> _students = [];
    private List<StudentItemDto> _allSnapshot = [];
    private StudentDetailDto? _selectedDetail;
    private string? _selectedStudentId;
    private CancellationTokenSource? _searchDebounceCts;

    public StudentsPage()
    {
        InitializeComponent();

        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(StudentsListView, 170);

        Loaded += StudentsPage_Loaded;
        Unloaded += StudentsPage_Unloaded;
        ActualThemeChanged += StudentsPage_ActualThemeChanged;
        PreviewKeyDown += StudentsPage_PreviewKeyDown;
    }

    private async void StudentsPage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && InspectorSplitView.IsPaneOpen)
        {
            InspectorSplitView.IsPaneOpen = false;
            e.Handled = true;
            return;
        }

        if (_isMultiSelectMode || _students.Count == 0 || KeyboardTriageHelper.ShouldIgnoreTriageKey(XamlRoot))
        {
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.J:
                KeyboardTriageHelper.MoveListSelection(StudentsListView, _students.Count, +1);
                e.Handled = true;
                break;
            case VirtualKey.K:
                KeyboardTriageHelper.MoveListSelection(StudentsListView, _students.Count, -1);
                e.Handled = true;
                break;
            case VirtualKey.Enter:
                if (StudentsListView.SelectedIndex >= 0 && StudentsListView.SelectedIndex < _students.Count)
                {
                    e.Handled = true;
                    await OpenStudentDrawerAsync(_students[StudentsListView.SelectedIndex]);
                }
                break;
        }
    }

    private void StudentsPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        BuildTriageRail();
        RenderStudentTable();
        if (_selectedDetail is not null)
        {
            RenderDetailInspector(_selectedDetail);
        }
    }

    private void InspectorSplitView_PaneOpened(SplitView sender, object args)
    {
        // Force SelectorBar's internal ItemsView to realize all 4 tabs now that the pane has full width.
        InspectorSelectorBar.Items.Clear();
        InspectorSelectorBar.Items.Add(TabItemOverview);
        InspectorSelectorBar.Items.Add(TabItemProfile);
        InspectorSelectorBar.Items.Add(TabItemAcademics);
        InspectorSelectorBar.Items.Add(TabItemRecords);
        InspectorSelectorBar.SelectedItem = _activeInspectorTab switch
        {
            "profile" => TabItemProfile,
            "academics" => TabItemAcademics,
            "records" => TabItemRecords,
            _ => TabItemOverview,
        };
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

#if DEBUG
    internal async Task OpenFirstStudentForPreviewAsync()
    {
        if (_students.Count == 0)
        {
            await LoadStudentsAsync();
        }

        if (_students.Count > 0)
        {
            await OpenStudentDrawerAsync(_students[0]);
        }
    }
#endif

    private async void StudentsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged += Session_ContextChanged;
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";

        BuildTriageRail();
        ApplyActiveInspectorTab();
        await LoadOptionsAsync();
        await LoadStudentsAsync();
    }

    private void StudentsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
            InspectorSplitView.IsPaneOpen = false;
            await LoadOptionsAsync();
            await LoadStudentsAsync();
        });
    }

    private async Task LoadOptionsAsync()
    {
        var res = await _studentService.GetOptionsAsync();
        if (!res.IsSuccess || res.Data is null)
        {
            return;
        }

        _options = res.Data;
        _suppressProgramChange = true;
        ProgramFilterComboBox.Items.Clear();
        ProgramFilterComboBox.Items.Add(new ComboBoxItem { Content = "All Programs", Tag = "all" });
        foreach (var course in _options.Courses ?? [])
        {
            ProgramFilterComboBox.Items.Add(new ComboBoxItem { Content = course.Code, Tag = course.Id });
        }
        ProgramFilterComboBox.SelectedIndex = 0;
        _selectedCourseId = "all";
        _suppressProgramChange = false;
    }

    private void BuildTriageRail()
    {
        _suppressTriageChange = true;
        TriageListView.Items.Clear();

        var totalAll = _allSnapshot.Count;
        var enrolledCount = _allSnapshot.Count(s => string.Equals(s.Status, "Enrolled", StringComparison.OrdinalIgnoreCase));
        var notClearedCount = _allSnapshot.Count(s => !s.IsCleared || s.ActiveHoldsCount > 0);

        HeaderStatsText.Text = $"{enrolledCount} Enrolled · {notClearedCount} Not Cleared";

        var selectedIdx = 0;
        for (var i = 0; i < _triageQueues.Length; i++)
        {
            var (key, label, glyph) = _triageQueues[i];
            if (key == _activeFilter)
            {
                selectedIdx = i;
            }

            int? count = key switch
            {
                "all" => totalAll,
                "enrolled" => enrolledCount,
                "not_cleared" => notClearedCount,
                _ => null,
            };

            var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(2, 4, 2, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf(key == "not_cleared" ? "KoWarningBrush" : "TextFillColorSecondaryBrush"),
            };

            var text = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = key == _activeFilter ? FontWeights.SemiBold : FontWeights.Normal,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(text, 1);
            row.Children.Add(icon);
            row.Children.Add(text);

            if (count.HasValue)
            {
                var badge = new Border
                {
                    Padding = new Thickness(6, 1, 6, 1),
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    Child = new TextBlock
                    {
                        Text = count.Value.ToString("N0"),
                        FontSize = 11,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    },
                };
                Grid.SetColumn(badge, 2);
                row.Children.Add(badge);
            }

            TriageListView.Items.Add(new ListViewItem
            {
                Content = row,
                Tag = key,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                MinHeight = 36,
            });
        }

        TriageListView.SelectedIndex = selectedIdx;
        _suppressTriageChange = false;
    }

    private async void TriageListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTriageChange)
        {
            return;
        }

        if (TriageListView.SelectedItem is ListViewItem item && item.Tag is string key && key != _activeFilter)
        {
            _activeFilter = key;
            UpdateBulkBarButtons();
            InspectorSplitView.IsPaneOpen = false;
            await LoadStudentsAsync();
        }
    }

    private void InspectorSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (sender.SelectedItem?.Tag is string tabKey)
        {
            _activeInspectorTab = tabKey;
            ApplyActiveInspectorTab();
        }
    }

    private void ApplyActiveInspectorTab()
    {
        TabOverviewPanel.Visibility = _activeInspectorTab == "overview" ? Visibility.Visible : Visibility.Collapsed;
        TabProfilePanel.Visibility = _activeInspectorTab == "profile" ? Visibility.Visible : Visibility.Collapsed;
        TabAcademicsPanel.Visibility = _activeInspectorTab == "academics" ? Visibility.Visible : Visibility.Collapsed;
        TabRecordsPanel.Visibility = _activeInspectorTab == "records" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadStudentsAsync(string? refreshDrawerId = null, bool isSoftRefresh = false, CancellationToken ct = default)
    {
        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            StudentsListView.Opacity = 0.62;
        }
        else
        {
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }

        string? statusParam = _activeFilter == "enrolled" ? "enrolled" : null;
        string? clearanceParam = _activeFilter == "not_cleared" ? "not_cleared" : null;
        string? archivedParam = _activeFilter == "archived" ? "only" : null;

        var result = await _studentService.GetStudentsAsync(
            query: SearchBox.Text,
            status: statusParam,
            courseId: _selectedCourseId,
            clearance: clearanceParam,
            archived: archivedParam,
            ct: ct);

        if (ct.IsCancellationRequested)
        {
            return;
        }

        SearchProgressBar.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;

        _students = result.IsSuccess && result.Data is not null ? result.Data : [];

        if (_activeFilter == "all" && string.IsNullOrWhiteSpace(SearchBox.Text) && _selectedCourseId == "all")
        {
            _allSnapshot = _students;
            BuildTriageRail();
        }

        var query = SearchBox.Text.Trim();
        CountSummaryText.Text = string.IsNullOrWhiteSpace(query)
            ? $"{_students.Count:N0} {(_students.Count == 1 ? "student" : "students")}"
            : $"{_students.Count:N0} {(_students.Count == 1 ? "match" : "matches")}";
        RenderStudentTable();
        StudentsListView.Opacity = 1.0;

        if (!string.IsNullOrWhiteSpace(refreshDrawerId) && InspectorSplitView.IsPaneOpen)
        {
            var match = _students.FirstOrDefault(s => s.Id == refreshDrawerId);
            if (match is not null)
            {
                await LoadSelectedStudentDetailAsync(match);
            }
            else
            {
                InspectorSplitView.IsPaneOpen = false;
            }
        }
    }

    private void RenderStudentTable()
    {
        StudentsListView.Items.Clear();

        if (_students.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            UpdateBulkSelectionState();
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        var query = SearchBox.Text.Trim();
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        foreach (var student in _students)
        {
            var clearanceAccentKey = student.ActiveHoldsCount > 0 || _activeFilter == "archived"
                ? "KoDangerBrush"
                : (!student.IsCleared ? "KoWarningBrush" : "KoSuccessBrush");

            var wrapper = new Border
            {
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 8, 0, 9),
                Tag = student,
            };

            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.3, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });

            // Col 0: Left 3px Clearance Accent Strip + Avatar + Highlighted Name + Email
            var identityGrid = new Grid { ColumnSpacing = 10 };
            identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var accentStrip = new Border
            {
                Width = 3,
                Height = 32,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(clearanceAccentKey),
            };

            var avatar = new PersonPicture
            {
                Width = 32,
                Height = 32,
                DisplayName = student.FullName,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, student.FullName, query, fontSize: 13, baseWeight: FontWeights.SemiBold));
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(
                this,
                string.IsNullOrWhiteSpace(student.Email) ? student.ProgramTitle : student.Email,
                query,
                fontSize: 11.5,
                baseWeight: FontWeights.Normal,
                defaultFgKey: "TextFillColorSecondaryBrush"));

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
                this, student.StudentId, query, fontSize: 12, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: monoFont);
            idText.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(idText, 1);
            row.Children.Add(idText);

            // Col 2: Color-Coded Program Badge + Year
            var progStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            progStack.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, student.Program, query));
            progStack.Children.Add(new TextBlock
            {
                Text = student.YearLevel,
                FontSize = 11,
                Margin = new Thickness(2, 0, 0, 0),
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(progStack, 2);
            row.Children.Add(progStack);

            // Col 3: Crisp 4px Status Badge
            var statusLabel = _activeFilter == "archived" ? "Archived" : student.Status;
            var statusLower = statusLabel.ToLowerInvariant();
            var (statusBgKey, statusFgKey) = statusLower switch
            {
                "enrolled" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
                "graduated" => ("KoInfoSoftBrush", "KoInfoBrush"),
                "dropped" or "withdrawn" => ("KoDangerSoftBrush", "KoDangerBrush"),
                "on leave" or "on_leave" => ("KoWarningSoftBrush", "KoWarningBrush"),
                _ => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
            };
            var statusBadge = CreateStatusTag(statusLabel, statusBgKey, statusFgKey, HorizontalAlignment.Left);
            Grid.SetColumn(statusBadge, 3);
            row.Children.Add(statusBadge);

            // Col 4: Balance + Mini Settlement Bar
            var balStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            balStack.Children.Add(new TextBlock
            {
                Text = student.Balance > 0 ? student.BalanceFormatted : "Paid",
                HorizontalAlignment = HorizontalAlignment.Right,
                FontFamily = monoFont,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12,
                Foreground = BrushOf(student.Balance > 0 ? "TextFillColorPrimaryBrush" : "KoSuccessBrush"),
            });
            balStack.Children.Add(EnterpriseVisualHelper.CreateMiniBar(
                this,
                student.Balance <= 0 ? 100 : 35,
                student.Balance <= 0 ? "KoSuccessBrush" : "KoWarningBrush",
                width: 68));
            Grid.SetColumn(balStack, 4);
            row.Children.Add(balStack);

            // Col 5: Clearance / Hold Tag (right-aligned)
            Border clearanceTag;
            if (student.ActiveHoldsCount > 0)
            {
                clearanceTag = CreateStatusTag(
                    $"{student.ActiveHoldsCount} hold{(student.ActiveHoldsCount == 1 ? "" : "s")}",
                    "KoDangerSoftBrush",
                    "KoDangerBrush",
                    HorizontalAlignment.Right);
            }
            else if (!student.IsCleared)
            {
                clearanceTag = CreateStatusTag("Not Cleared", "KoWarningSoftBrush", "KoWarningBrush", HorizontalAlignment.Right);
            }
            else
            {
                clearanceTag = CreateStatusTag("Cleared", "KoSuccessSoftBrush", "KoSuccessBrush", HorizontalAlignment.Right);
            }
            Grid.SetColumn(clearanceTag, 5);
            row.Children.Add(clearanceTag);

            wrapper.Child = row;
            StudentsListView.Items.Add(wrapper);
        }

        UpdateBulkSelectionState();
    }

    private Border CreateStatusTag(string text, string bgResourceKey, string fgResourceKey, HorizontalAlignment align) =>
        new()
        {
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(8, 2, 8, 3),
            Background = BrushOf(bgResourceKey),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(fgResourceKey),
            },
        };

    private async void StudentsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            return;
        }

        if (e.ClickedItem is FrameworkElement fe && fe.Tag is StudentItemDto summary)
        {
            await OpenStudentDrawerAsync(summary);
        }
    }

    private void StudentsListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            UpdateBulkSelectionState();
        }
    }

    private async Task OpenStudentDrawerAsync(StudentItemDto summary)
    {
        _selectedStudentId = summary.Id;
        InspectorSplitView.IsPaneOpen = true;
        UpdateDrawerStepperButtons();
        await LoadSelectedStudentDetailAsync(summary);
    }

    private void UpdateDrawerStepperButtons()
    {
        var idx = _students.FindIndex(s => s.Id == _selectedStudentId);
        PrevStudentButton.IsEnabled = idx > 0;
        NextStudentButton.IsEnabled = idx >= 0 && idx < _students.Count - 1;
    }

    private async void PrevStudentButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = _students.FindIndex(s => s.Id == _selectedStudentId);
        if (idx > 0)
        {
            StudentsListView.SelectedIndex = idx - 1;
            await OpenStudentDrawerAsync(_students[idx - 1]);
        }
    }

    private async void NextStudentButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = _students.FindIndex(s => s.Id == _selectedStudentId);
        if (idx >= 0 && idx < _students.Count - 1)
        {
            StudentsListView.SelectedIndex = idx + 1;
            await OpenStudentDrawerAsync(_students[idx + 1]);
        }
    }

    private void CloseDrawerButton_Click(object sender, RoutedEventArgs e)
    {
        InspectorSplitView.IsPaneOpen = false;
    }

    private async Task LoadSelectedStudentDetailAsync(StudentItemDto summary)
    {
        DetailAvatar.DisplayName = summary.FullName;
        DetailNameText.Text = summary.FullName;
        DetailProgramText.Text = $"{summary.ProgramTitle} · {summary.YearLevel}";

        var isArchived = _activeFilter == "archived";
        MenuArchiveItem.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
        MenuRestoreItem.Visibility = isArchived ? Visibility.Visible : Visibility.Collapsed;
        EditStudentButton.IsEnabled = !isArchived;

        if (isArchived)
        {
            RenderSummaryOnlyInspector(summary);
            return;
        }

        var res = await _studentService.GetStudentDetailAsync(summary.Id);
        if (_selectedStudentId != summary.Id)
        {
            return;
        }

        if (res.IsSuccess && res.Data is not null)
        {
            _selectedDetail = res.Data;
            RenderDetailInspector(res.Data);
        }
        else
        {
            RenderSummaryOnlyInspector(summary);
        }
    }

    private void RenderSummaryOnlyInspector(StudentItemDto s)
    {
        _selectedDetail = null;
        DetailAvatar.DisplayName = s.FullName;
        DetailNameText.Text = s.FullName;
        DetailProgramText.Text = $"{s.ProgramTitle} · {s.YearLevel}";
        DetailIdText.Text = s.StudentId;
        DetailStatusText.Text = _activeFilter == "archived" ? "Archived" : s.Status;
        DetailScholarshipText.Text = "—";
        DetailRemarksText.Text = "—";

        DetailTuitionBar.Value = s.PaidPercent;
        DetailBalanceText.Text = s.Balance > 0 ? $"{s.BalanceFormatted} due" : "Fully Settled";
        DetailPaidText.Text = $"Paid {s.PaidFormatted}";
        DetailTotalTuitionText.Text = $"Total {s.TuitionFormatted}";

        ApplyClearanceVisual(s.IsCleared && s.ActiveHoldsCount == 0);
    }

    private void RenderDetailInspector(StudentDetailDto d)
    {
        DetailAvatar.DisplayName = d.FullName;
        DetailNameText.Text = d.FullName;
        DetailProgramText.Text = $"{d.ProgramTitle} · {d.YearLevel}";

        var hasBlockingHolds = (d.ActiveHolds?.Count ?? 0) > 0;
        ApplyClearanceVisual(d.IsCleared && !hasBlockingHolds);

        // Overview Tab
        DetailTuitionBar.Value = d.OverallTuition > 0 ? d.CollectionPercent : 100;
        DetailBalanceText.Text = d.Balance > 0 ? $"₱{d.Balance:N2} due" : "Fully Settled";
        DetailPaidText.Text = $"Paid ₱{d.TotalPaid:N2}";
        DetailTotalTuitionText.Text = $"Total ₱{d.OverallTuition:N2}";

        ClearanceHintText.Text = d.IsCleared
            ? (hasBlockingHolds ? "Cleared, but has active holds" : "Cleared for enrollment and grade release")
            : "Blocked until clearance is granted";
        ToggleClearanceButton.Content = d.IsCleared ? "Mark Not Cleared" : "Mark Cleared";

        if (d.LinkedUser is not null)
        {
            PortalAccountStatusText.Text = $"Active · {d.LinkedUser.Email}";
            ProvisionPortalButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            PortalAccountStatusText.Text = "No portal account linked yet";
            ProvisionPortalButton.Visibility = Visibility.Visible;
        }

        DetailIdText.Text = d.StudentId;
        DetailStatusText.Text = d.Status;
        DetailScholarshipText.Text = string.IsNullOrWhiteSpace(d.ScholarshipType)
            ? "None"
            : (string.IsNullOrWhiteSpace(d.ScholarshipDetails) ? d.ScholarshipType : $"{d.ScholarshipType} ({d.ScholarshipDetails})");
        DetailRemarksText.Text = string.IsNullOrWhiteSpace(d.Remarks) ? "None" : d.Remarks;

        // Profile Tab
        ProfileEmailText.Text = Fallback(d.Email);
        ProfilePhoneText.Text = Fallback(d.Phone);
        ProfileBirthText.Text = Fallback(d.BirthDateLabel);
        ProfileGenderText.Text = JoinNonEmpty(" · ", d.Gender, d.CivilStatus, d.Nationality);
        ProfileAddressText.Text = Fallback(d.Address);
        ProfileEmergencyText.Text = JoinNonEmpty(" · ", d.EmergencyContactName, d.EmergencyContactRelationship, d.EmergencyContactPhone);
        ProfileFatherText.Text = JoinNonEmpty(" · ", d.FatherName, d.FatherContact);
        ProfileMotherText.Text = JoinNonEmpty(" · ", d.MotherName, d.MotherContact);
        ProfileEducationText.Text = JoinNonEmpty(" · ", d.SeniorHighSchool, d.CollegeSchool);

        // Academics Tab
        AcadTypeText.Text = $"{d.StudentTypeLabel} · {d.YearLevel}";
        AcadLrnText.Text = Fallback(d.Lrn);
        RenderEnrolledClasses(d.EnrolledClasses ?? []);

        // Records Tab (Holds, Documents, Payments)
        RenderHolds(d.Id, d.ActiveHolds ?? []);
        RenderDocuments(d.Id, d.Documents ?? []);
        RenderPayments(d.RecentPayments ?? []);
    }

    private void ApplyClearanceVisual(bool isCleared)
    {
        DetailClearanceBadge.Background = BrushOf(isCleared ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
        DetailClearanceText.Foreground = BrushOf(isCleared ? "KoSuccessBrush" : "KoWarningBrush");
        DetailClearanceText.Text = isCleared ? "Cleared" : "Not Cleared";
    }

    private void RenderEnrolledClasses(List<StudentEnrolledClassDto> classes)
    {
        EnrolledClassesListPanel.Children.Clear();
        if (classes.Count == 0)
        {
            EnrolledClassesListPanel.Children.Add(CreateMutedLabel("No enrolled classes for this term."));
            return;
        }

        foreach (var cls in classes)
        {
            var card = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock
            {
                Text = $"{cls.SubjectCode} · {cls.SubjectTitle}",
                FontWeight = FontWeights.SemiBold,
                FontSize = 13,
            });
            stack.Children.Add(new TextBlock
            {
                Text = JoinNonEmpty(" · ", cls.Section, cls.FacultyName, cls.Schedule),
                FontSize = 11.5,
                Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                TextWrapping = TextWrapping.Wrap,
            });
            card.Child = stack;
            EnrolledClassesListPanel.Children.Add(card);
        }
    }

    private void RenderHolds(string studentId, List<StudentHoldDetailDto> holds)
    {
        HoldsListPanel.Children.Clear();
        if (holds.Count == 0)
        {
            HoldsListPanel.Children.Add(CreateMutedLabel("No active holds."));
            return;
        }

        foreach (var hold in holds)
        {
            var card = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                Background = (Brush)Application.Current.Resources["KoDangerSoftBrush"],
                CornerRadius = new CornerRadius(6),
            };
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock
            {
                Text = hold.Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                Foreground = (Brush)Application.Current.Resources["KoDangerBrush"],
            });
            left.Children.Add(new TextBlock
            {
                Text = JoinNonEmpty(" · ", hold.Office, hold.Reason),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
            });

            var releaseBtn = new Button
            {
                Content = "Release",
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var holdId = hold.Id;
            releaseBtn.Click += async (_, _) =>
            {
                releaseBtn.IsEnabled = false;
                var res = await _studentService.ReleaseHoldAsync(studentId, holdId, "Released via KoAkademy Desktop");
                ShowActionResult(res);
                if (res.IsSuccess)
                {
                    await LoadStudentsAsync(studentId);
                }
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(releaseBtn, 1);
            grid.Children.Add(left);
            grid.Children.Add(releaseBtn);
            card.Child = grid;
            HoldsListPanel.Children.Add(card);
        }
    }

    private void RenderDocuments(string studentId, List<StudentDocumentItemDto> docs)
    {
        DocumentsListPanel.Children.Clear();
        if (docs.Count == 0)
        {
            DocumentsListPanel.Children.Add(CreateMutedLabel("No submitted documents on file."));
            return;
        }

        foreach (var doc in docs)
        {
            var card = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                Background = (Brush)Application.Current.Resources["CardBackgroundFillColorDefaultBrush"],
                BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock { Text = doc.Label, FontWeight = FontWeights.SemiBold, FontSize = 12.5 });
            left.Children.Add(new TextBlock
            {
                Text = FormatDocStatus(doc.Status),
                FontSize = 11.5,
                Foreground = (Brush)Application.Current.Resources[
                    doc.Status == "verified" ? "KoSuccessBrush" : (doc.Status == "rejected" ? "KoDangerBrush" : "KoWarningBrush")],
            });

            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            if (doc.Status != "verified")
            {
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var verifyBtn = new Button { Content = "Verify", Padding = new Thickness(10, 4, 10, 4), FontSize = 11.5 };
                var returnBtn = new Button { Content = "Return", Padding = new Thickness(10, 4, 10, 4), FontSize = 11.5 };
                var docId = doc.Id;

                verifyBtn.Click += async (_, _) =>
                {
                    var res = await _studentService.DecideDocumentAsync(studentId, docId, "verified");
                    ShowActionResult(res);
                    if (res.IsSuccess)
                    {
                        await LoadStudentsAsync(studentId);
                    }
                };
                returnBtn.Click += async (_, _) =>
                {
                    var res = await _studentService.DecideDocumentAsync(studentId, docId, "rejected", "Please upload a clearer copy.");
                    ShowActionResult(res);
                    if (res.IsSuccess)
                    {
                        await LoadStudentsAsync(studentId);
                    }
                };

                actions.Children.Add(verifyBtn);
                actions.Children.Add(returnBtn);
                Grid.SetColumn(actions, 1);
                grid.Children.Add(actions);
            }

            card.Child = grid;
            DocumentsListPanel.Children.Add(card);
        }
    }

    private void RenderPayments(List<StudentRecentPaymentDto> payments)
    {
        PaymentsListPanel.Children.Clear();
        if (payments.Count == 0)
        {
            PaymentsListPanel.Children.Add(CreateMutedLabel("No payments recorded yet."));
            return;
        }

        foreach (var pay in payments)
        {
            var row = new Grid { Padding = new Thickness(4, 6, 4, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1 };
            left.Children.Add(new TextBlock { Text = pay.ReceiptNumber, FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, FontWeight = FontWeights.SemiBold });
            left.Children.Add(new TextBlock { Text = $"{pay.PaymentMethod} · {pay.PaidAt}", FontSize = 11.5, Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"] });

            var amt = new TextBlock
            {
                Text = pay.AmountFormatted,
                VerticalAlignment = VerticalAlignment.Center,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(amt, 1);
            row.Children.Add(left);
            row.Children.Add(amt);
            PaymentsListPanel.Children.Add(row);
        }
    }

    // --- Dialogs & Actions ---

    private async void NewStudentButton_Click(object sender, RoutedEventArgs e)
    {
        var opts = _options ?? (await _studentService.GetOptionsAsync()).Data;

        var firstBox = new TextBox { Header = "First Name *", PlaceholderText = "e.g. Maria" };
        var middleBox = new TextBox { Header = "Middle Name", PlaceholderText = "Optional" };
        var lastBox = new TextBox { Header = "Last Name *", PlaceholderText = "e.g. Clara" };
        var idBox = new TextBox
        {
            Header = "Student ID (leave blank to auto-generate)",
            PlaceholderText = opts?.SuggestedStudentId ?? "Auto-generated",
        };
        var emailBox = new TextBox { Header = "Email", PlaceholderText = "student@school.edu" };
        var phoneBox = new TextBox { Header = "Phone", PlaceholderText = "09xx-xxx-xxxx" };

        var courseCombo = new ComboBox { Header = "Program / Course", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var c in opts?.Courses ?? [])
        {
            courseCombo.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        if (courseCombo.Items.Count > 0)
        {
            courseCombo.SelectedIndex = 0;
        }

        var yearCombo = new ComboBox { Header = "Year Level", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var yr in new[] { (1, "1st Year"), (2, "2nd Year"), (3, "3rd Year"), (4, "4th Year"), (11, "Grade 11"), (12, "Grade 12") })
        {
            yearCombo.Items.Add(new ComboBoxItem { Content = yr.Item2, Tag = yr.Item1 });
        }
        yearCombo.SelectedIndex = 0;

        var typeCombo = new ComboBox { Header = "Student Type", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var t in opts?.StudentTypes ?? [new("college", "College Student")])
        {
            typeCombo.Items.Add(new ComboBoxItem { Content = t.Label, Tag = t.Value });
        }
        typeCombo.SelectedIndex = 0;

        var genderCombo = new ComboBox { Header = "Gender", HorizontalAlignment = HorizontalAlignment.Stretch };
        genderCombo.Items.Add("Male");
        genderCombo.Items.Add("Female");
        genderCombo.SelectedIndex = 0;

        var nameGrid = new Grid { ColumnSpacing = 10 };
        nameGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nameGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(firstBox, 0);
        Grid.SetColumn(lastBox, 1);
        nameGrid.Children.Add(firstBox);
        nameGrid.Children.Add(lastBox);

        var acadGrid = new Grid { ColumnSpacing = 10 };
        acadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        acadGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(yearCombo, 0);
        Grid.SetColumn(typeCombo, 1);
        acadGrid.Children.Add(yearCombo);
        acadGrid.Children.Add(typeCombo);

        var contactGrid = new Grid { ColumnSpacing = 10 };
        contactGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        contactGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(phoneBox, 0);
        Grid.SetColumn(genderCombo, 1);
        contactGrid.Children.Add(phoneBox);
        contactGrid.Children.Add(genderCombo);

        var body = new StackPanel { Width = 440, Spacing = 12 };
        body.Children.Add(nameGrid);
        body.Children.Add(middleBox);
        body.Children.Add(idBox);
        body.Children.Add(courseCombo);
        body.Children.Add(acadGrid);
        body.Children.Add(emailBox);
        body.Children.Add(contactGrid);

        var dialog = new ContentDialog
        {
            Title = "New Student",
            Content = new ScrollViewer { Content = body, MaxHeight = 480 },
            PrimaryButtonText = "Create Student",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var confirmed = await dialog.ShowAsync();
        if (confirmed != ContentDialogResult.Primary)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(firstBox.Text) || string.IsNullOrWhiteSpace(lastBox.Text))
        {
            ShowPageActionResult(ApiResult<string>.Failure("First name and last name are required."));
            return;
        }

        int? courseId = courseCombo.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out var parsedCourse) ? parsedCourse : null;
        var yearVal = yearCombo.SelectedItem is ComboBoxItem yi && yi.Tag is int y ? y : 1;
        var typeVal = typeCombo.SelectedItem is ComboBoxItem ti ? (ti.Tag?.ToString() ?? "college") : "college";

        var req = new CreateStudentRequest(
            StudentId: string.IsNullOrWhiteSpace(idBox.Text) ? null : idBox.Text.Trim(),
            Lrn: null,
            FirstName: firstBox.Text.Trim(),
            MiddleName: string.IsNullOrWhiteSpace(middleBox.Text) ? null : middleBox.Text.Trim(),
            LastName: lastBox.Text.Trim(),
            Suffix: null,
            StudentType: typeVal,
            Status: "enrolled",
            CourseId: courseId,
            AcademicYear: yearVal,
            Email: string.IsNullOrWhiteSpace(emailBox.Text) ? null : emailBox.Text.Trim(),
            Phone: string.IsNullOrWhiteSpace(phoneBox.Text) ? null : phoneBox.Text.Trim(),
            Gender: genderCombo.SelectedItem?.ToString(),
            BirthDate: null,
            Address: null,
            Remarks: null);

        var res = await _studentService.CreateStudentAsync(req);
        ShowPageActionResult(res);
        if (res.IsSuccess)
        {
            await LoadStudentsAsync();
        }
    }

    private async void EditStudentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null)
        {
            return;
        }

        var d = _selectedDetail;
        var firstBox = new TextBox { Header = "First Name", Text = d.FirstName };
        var middleBox = new TextBox { Header = "Middle Name", Text = d.MiddleName };
        var lastBox = new TextBox { Header = "Last Name", Text = d.LastName };
        var idBox = new TextBox { Header = "Student ID", Text = d.StudentId };
        var lrnBox = new TextBox { Header = "LRN", Text = d.Lrn };
        var yearBox = new NumberBox { Header = "Year Level", Value = Math.Max(1, d.AcademicYear), Minimum = 1, Maximum = 12, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        var remarksBox = new TextBox { Header = "Remarks", Text = d.Remarks, AcceptsReturn = true };

        var emailBox = new TextBox { Header = "Email", Text = d.Email };
        var phoneBox = new TextBox { Header = "Phone", Text = d.Phone };
        var addressBox = new TextBox { Header = "Address", Text = d.Address };
        var emergNameBox = new TextBox { Header = "Emergency Contact Name", Text = d.EmergencyContactName };
        var emergPhoneBox = new TextBox { Header = "Emergency Phone", Text = d.EmergencyContactPhone };

        var fatherBox = new TextBox { Header = "Father's Name", Text = d.FatherName };
        var motherBox = new TextBox { Header = "Mother's Name", Text = d.MotherName };
        var guardianBox = new TextBox { Header = "Guardian Name", Text = d.GuardianName };
        var shsBox = new TextBox { Header = "Senior High School", Text = d.SeniorHighSchool };

        var tabCore = new StackPanel { Spacing = 10, Padding = new Thickness(0, 10, 0, 0) };
        tabCore.Children.Add(firstBox);
        tabCore.Children.Add(middleBox);
        tabCore.Children.Add(lastBox);
        tabCore.Children.Add(idBox);
        tabCore.Children.Add(lrnBox);
        tabCore.Children.Add(yearBox);
        tabCore.Children.Add(remarksBox);

        var tabContact = new StackPanel { Spacing = 10, Padding = new Thickness(0, 10, 0, 0) };
        tabContact.Children.Add(emailBox);
        tabContact.Children.Add(phoneBox);
        tabContact.Children.Add(addressBox);
        tabContact.Children.Add(emergNameBox);
        tabContact.Children.Add(emergPhoneBox);

        var tabFamily = new StackPanel { Spacing = 10, Padding = new Thickness(0, 10, 0, 0) };
        tabFamily.Children.Add(fatherBox);
        tabFamily.Children.Add(motherBox);
        tabFamily.Children.Add(guardianBox);
        tabFamily.Children.Add(shsBox);

        var pivot = new Pivot { Width = 440, Height = 400 };
        pivot.Items.Add(new PivotItem { Header = "Core", Content = new ScrollViewer { Content = tabCore } });
        pivot.Items.Add(new PivotItem { Header = "Contact", Content = new ScrollViewer { Content = tabContact } });
        pivot.Items.Add(new PivotItem { Header = "Family", Content = new ScrollViewer { Content = tabFamily } });

        var dialog = new ContentDialog
        {
            Title = $"Edit {d.FullName}",
            Content = pivot,
            PrimaryButtonText = "Save Changes",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        var req = new UpdateStudentRequest(
            StudentId: idBox.Text.Trim(),
            Lrn: lrnBox.Text.Trim(),
            FirstName: firstBox.Text.Trim(),
            MiddleName: middleBox.Text.Trim(),
            LastName: lastBox.Text.Trim(),
            AcademicYear: double.IsNaN(yearBox.Value) ? d.AcademicYear : (int)yearBox.Value,
            Email: emailBox.Text.Trim(),
            Phone: phoneBox.Text.Trim(),
            Address: addressBox.Text.Trim(),
            EmergencyContactName: emergNameBox.Text.Trim(),
            EmergencyContactPhone: emergPhoneBox.Text.Trim(),
            FatherName: fatherBox.Text.Trim(),
            MotherName: motherBox.Text.Trim(),
            GuardianName: guardianBox.Text.Trim(),
            SeniorHighSchool: shsBox.Text.Trim(),
            Remarks: remarksBox.Text.Trim());

        var res = await _studentService.UpdateStudentAsync(d.Id, req);
        ShowActionResult(res);
        if (res.IsSuccess)
        {
            await LoadStudentsAsync(d.Id);
        }
    }

    private async void ToggleClearanceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null)
        {
            return;
        }

        ToggleClearanceButton.IsEnabled = false;
        var nextCleared = !_selectedDetail.IsCleared;
        var res = await _studentService.ManageClearanceAsync(_selectedDetail.Id, nextCleared, nextCleared ? "Cleared via Desktop" : "Marked unclear via Desktop");
        ToggleClearanceButton.IsEnabled = true;

        ShowActionResult(res);
        if (res.IsSuccess)
        {
            await LoadStudentsAsync(_selectedDetail.Id);
        }
    }

    private async void MenuChangeStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null)
        {
            return;
        }

        var statuses = _options?.Statuses ??
        [
            new("enrolled", "Enrolled"),
            new("applicant", "Applicant"),
            new("on_leave", "On Leave"),
            new("graduated", "Graduated"),
            new("withdrawn", "Withdrawn"),
            new("dropped", "Dropped Out"),
            new("transferred", "Transferred"),
        ];

        var combo = new ComboBox { Header = "New Status", HorizontalAlignment = HorizontalAlignment.Stretch };
        var selectedIdx = 0;
        for (var i = 0; i < statuses.Count; i++)
        {
            combo.Items.Add(new ComboBoxItem { Content = statuses[i].Label, Tag = statuses[i].Value });
            if (string.Equals(statuses[i].Value, _selectedDetail.StatusKey, StringComparison.OrdinalIgnoreCase))
            {
                selectedIdx = i;
            }
        }
        combo.SelectedIndex = selectedIdx;

        var remarksBox = new TextBox { Header = "Remarks (optional)", Text = _selectedDetail.Remarks };
        var body = new StackPanel { Width = 340, Spacing = 12 };
        body.Children.Add(combo);
        body.Children.Add(remarksBox);

        var dialog = new ContentDialog
        {
            Title = $"Change Status · {_selectedDetail.FullName}",
            Content = body,
            PrimaryButtonText = "Update Status",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && combo.SelectedItem is ComboBoxItem item && item.Tag is string statusKey)
        {
            var res = await _studentService.UpdateStatusAsync(_selectedDetail.Id, statusKey, remarksBox.Text.Trim());
            ShowActionResult(res);
            if (res.IsSuccess)
            {
                await LoadStudentsAsync(_selectedDetail.Id);
            }
        }
    }

    private async void MenuPlaceHold_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null)
        {
            return;
        }

        var titleBox = new TextBox { Header = "Hold Title *", PlaceholderText = "e.g. Unpaid balance or missing credentials" };
        var officeCombo = new ComboBox { Header = "Office", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var off in _options?.HoldOffices ?? [new("registrar", "Registrar"), new("accounting", "Accounting"), new("library", "Library")])
        {
            officeCombo.Items.Add(new ComboBoxItem { Content = off.Label, Tag = off.Key });
        }
        officeCombo.SelectedIndex = 0;

        var severityCombo = new ComboBox { Header = "Severity", HorizontalAlignment = HorizontalAlignment.Stretch };
        severityCombo.Items.Add(new ComboBoxItem { Content = "Blocking (blocks enrollment & grades)", Tag = "blocking" });
        severityCombo.Items.Add(new ComboBoxItem { Content = "Warning (advisory only)", Tag = "warning" });
        severityCombo.SelectedIndex = 0;

        var reasonBox = new TextBox { Header = "Details / Reason", PlaceholderText = "Optional explanation" };

        var body = new StackPanel { Width = 380, Spacing = 12 };
        body.Children.Add(titleBox);
        body.Children.Add(officeCombo);
        body.Children.Add(severityCombo);
        body.Children.Add(reasonBox);

        var dialog = new ContentDialog
        {
            Title = $"Place Hold · {_selectedDetail.FullName}",
            Content = body,
            PrimaryButtonText = "Place Hold",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(titleBox.Text))
        {
            var office = officeCombo.SelectedItem is ComboBoxItem oi ? (oi.Tag?.ToString() ?? "registrar") : "registrar";
            var severity = severityCombo.SelectedItem is ComboBoxItem si ? (si.Tag?.ToString() ?? "blocking") : "blocking";

            var res = await _studentService.PlaceHoldAsync(_selectedDetail.Id, titleBox.Text.Trim(), office, severity, reasonBox.Text.Trim());
            ShowActionResult(res);
            if (res.IsSuccess)
            {
                await LoadStudentsAsync(_selectedDetail.Id);
            }
        }
    }

    private async void MenuPortalAccount_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null)
        {
            return;
        }

        var res = await _studentService.ProvisionPortalAccountAsync(_selectedDetail.Id, _selectedDetail.Email);
        ShowActionResult(res);
        if (res.IsSuccess)
        {
            await LoadStudentsAsync(_selectedDetail.Id);
        }
    }

    private async void MenuArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStudentId is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = "Archive Student",
            Content = $"Archive {DetailNameText.Text}? You can restore archived students at any time from the Archived queue.",
            PrimaryButtonText = "Archive",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var res = await _studentService.ArchiveStudentAsync(_selectedStudentId);
            ShowPageActionResult(res);
            if (res.IsSuccess)
            {
                _selectedStudentId = null;
                InspectorSplitView.IsPaneOpen = false;
                await LoadStudentsAsync();
            }
        }
    }

    private async void MenuRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStudentId is null)
        {
            return;
        }

        var res = await _studentService.RestoreStudentAsync(_selectedStudentId);
        ShowPageActionResult(res);
        if (res.IsSuccess)
        {
            _selectedStudentId = null;
            InspectorSplitView.IsPaneOpen = false;
            await LoadStudentsAsync();
        }
    }

    // --- Bulk Actions ---

    private void SelectModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        _isMultiSelectMode = SelectModeToggle.IsChecked == true;
        StudentsListView.SelectionMode = _isMultiSelectMode ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        if (_isMultiSelectMode)
        {
            InspectorSplitView.IsPaneOpen = false;
        }
        UpdateBulkBarButtons();
        UpdateBulkSelectionState();
    }

    private void UpdateBulkBarButtons()
    {
        var isArchived = _activeFilter == "archived";
        BulkClearButton.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
        BulkPromoteButton.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
        BulkArchiveButton.Visibility = isArchived ? Visibility.Collapsed : Visibility.Visible;
        BulkRestoreButton.Visibility = isArchived ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateBulkSelectionState()
    {
        var count = _isMultiSelectMode ? StudentsListView.SelectedItems.Count : 0;
        BulkSelectionCountText.Text = $"{count} selected";
        BulkActionBar.Visibility = _isMultiSelectMode && count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<int> GetSelectedStudentNumericIds()
    {
        var ids = new List<int>();
        foreach (var selected in StudentsListView.SelectedItems)
        {
            if (selected is FrameworkElement fe && fe.Tag is StudentItemDto student && int.TryParse(student.Id, out var numericId))
            {
                ids.Add(numericId);
            }
        }
        return ids;
    }

    private async void BulkClearButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("clear");

    private async void BulkPromoteButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("promote");

    private async void BulkArchiveButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("archive");

    private async void BulkRestoreButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("restore");

    private async Task ExecuteBulkAsync(string action)
    {
        var ids = GetSelectedStudentNumericIds();
        if (ids.Count == 0)
        {
            return;
        }

        var res = await _studentService.RunBulkActionAsync(ids, action);
        ShowPageActionResult(res);
        if (res.IsSuccess)
        {
            SelectModeToggle.IsChecked = false;
            await LoadStudentsAsync();
        }
    }

    private void ShowActionResult(ApiResult<string> result)
    {
        ActionInfoBar.Severity = result.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        ActionInfoBar.Message = result.IsSuccess ? (result.Data ?? "Saved.") : (result.ErrorMessage ?? "Action failed.");
        ActionInfoBar.IsOpen = true;
    }

    private void ShowPageActionResult(ApiResult<string> result)
    {
        PageActionInfoBar.Severity = result.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        PageActionInfoBar.Message = result.IsSuccess ? (result.Data ?? "Saved.") : (result.ErrorMessage ?? "Action failed.");
        PageActionInfoBar.IsOpen = true;
    }

    private static TextBlock CreateMutedLabel(string text) =>
        new()
        {
            Text = text,
            FontSize = 12,
            Foreground = (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
        };

    private static string Fallback(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string JoinNonEmpty(string separator, params string?[] values)
    {
        var filtered = values.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
        return filtered.Length == 0 ? "—" : string.Join(separator, filtered);
    }

    private static string FormatDocStatus(string status) => status.ToLowerInvariant() switch
    {
        "verified" => "Verified",
        "rejected" => "Returned",
        "pending_review" => "Pending Review",
        _ => status,
    };

    private async void ProgramFilterComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressProgramChange)
        {
            return;
        }

        _selectedCourseId = ProgramFilterComboBox.SelectedItem is ComboBoxItem ci ? (ci.Tag?.ToString() ?? "all") : "all";
        await LoadStudentsAsync(isSoftRefresh: true);
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        try
        {
            await Task.Delay(200, ct);
            await LoadStudentsAsync(isSoftRefresh: true, ct: ct);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadStudentsAsync(_selectedStudentId);
}
