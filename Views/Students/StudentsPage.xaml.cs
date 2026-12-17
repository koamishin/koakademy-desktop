using System.Globalization;
using System.Text;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentsPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly DesktopDocumentService _documentService;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private readonly (string Key, string Label, string Glyph, string ToneKey)[] _triageQueues =
    [
        ("all", "All Active", "\uE716", "KoBrandAccentTextBrush"),
        ("needs_doc_review", "Needs Doc Review", "\uE823", "KoWarningBrush"),
        ("missing_docs", "Missing Required Docs", "\uE7BA", "KoWarningBrush"),
        ("active_holds", "Active Holds", "\uE730", "KoDangerBrush"),
        ("no_portal", "No Portal Account", "\uE8D7", "KoInfoBrush"),
        ("incomplete_profile", "Incomplete Profile", "\uE946", "KoInfoBrush"),
        ("trashed", "Trashed", "\uE74D", "TextFillColorSecondaryBrush"),
    ];

    private string _activeTriage = "all";
    private string _selectedCourseId = "all";
    private string _selectedStatus = "all";
    private string _selectedType = "all";
    private string _selectedYear = "all";
    private string _selectedTermEnroll = "all";
    private string _selectedClearance = "all";
    private string _selectedScholarship = "all";
    private string _selectedIndigenous = "all";
    private string _sortField = "created_at";
    private string _sortDir = "desc";
    private int _currentPage = 1;
    private int _perPage = 20;
    private int _lastPage = 1;
    private int _totalCount;

    private string _viewMode = "split";
    private string _activeInspectorTab = "overview";
    private string _activeMasterTab = "summary";
    private bool _isReady;
    private bool _isMultiSelectMode;
    private bool _suppressFilters;
    private bool _suppressTriageChange;
    private bool _suppressDrawerQuickEdit;
    private bool _suppressMasterRosterSelection;
    private bool _suppressMasterClearanceToggle;
    private bool _suppressSearchSync;

    private StudentOptionsDto? _options;
    private StudentTriageCountsDto? _triageCounts;
    private StudentDirectoryStatsDto? _stats;
    private List<StudentDirectoryItemDto> _students = [];
    private List<StudentSavedViewDto> _savedViews = [];
    private StudentDetailDto? _selectedDetail;
    private string? _selectedStudentId;
    private CancellationTokenSource? _searchDebounceCts;
    private CancellationTokenSource? _directoryFetchCts;
    private CancellationTokenSource? _detailFetchCts;
    private CancellationTokenSource? _checklistHydrateCts;
    private bool _masterChecklistStudentPreview;
    private string _masterChecklistFilter = "all";
    private string _masterChecklistSearch = string.Empty;
    private int? _masterChecklistSelectedYear;
    private bool _isHydratingMasterChecklist;
    private static readonly SolidColorBrush ChecklistDangerSolidBgBrush = new(Windows.UI.Color.FromArgb(255, 220, 38, 38));
    private static readonly SolidColorBrush ChecklistWhiteBrush = new(Microsoft.UI.Colors.White);
    private static readonly SolidColorBrush ChecklistTransparentBrush = new(Microsoft.UI.Colors.Transparent);
    private readonly Dictionary<string, (Border Wrapper, Border AccentBar)> _rosterRowVisuals = new(StringComparer.OrdinalIgnoreCase);

    public StudentsPage()
    {
        InitializeComponent();
        _isReady = true;

        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(StudentsListView, 170);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(MasterRosterListView, 170);

        Loaded += StudentsPage_Loaded;
        Unloaded += StudentsPage_Unloaded;
        ActualThemeChanged += StudentsPage_ActualThemeChanged;
        PreviewKeyDown += StudentsPage_PreviewKeyDown;
    }

    private void AccelNewStudent_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        NavigateToStudentForm(null, isEdit: false);
    }

    private void AccelQuickAdd_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        QuickAddButton_Click(QuickAddButton, new RoutedEventArgs());
    }

    private async void AccelRefresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _studentService.InvalidateCaches();
        await LoadStudentsAsync(_selectedStudentId, bypassCache: true);
    }

    private async void StudentsPage_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && InspectorSplitView.IsPaneOpen)
        {
            InspectorSplitView.IsPaneOpen = false;
            e.Handled = true;
            return;
        }

        if (KeyboardTriageHelper.ShouldIgnoreTriageKey(XamlRoot))
        {
            return;
        }

        // `/` focuses active search box
        if (e.Key == (VirtualKey)191) // OEM_2 '/'
        {
            if (_viewMode == "split")
            {
                MasterSearchBox.Focus(FocusState.Programmatic);
            }
            else
            {
                SearchBox.Focus(FocusState.Programmatic);
            }
            e.Handled = true;
            return;
        }

        if (_isMultiSelectMode || _students.Count == 0)
        {
            return;
        }

        // Ctrl+Enter opens selected student in a new workspace tab
        var ctrlDown = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (ctrlDown && e.Key == VirtualKey.Enter && !string.IsNullOrWhiteSpace(_selectedStudentId))
        {
            e.Handled = true;
            OpenStudentInNewTab(_selectedStudentId, _selectedDetail?.FullName ?? _students.FirstOrDefault(s => s.Id == _selectedStudentId)?.FullName ?? "Student");
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.J:
            case VirtualKey.Down when _viewMode == "split":
                if (_viewMode == "split")
                {
                    await StepMasterRosterAsync(+1);
                    e.Handled = true;
                }
                else if (InspectorSplitView.IsPaneOpen)
                {
                    await StepInspectorAsync(+1);
                    e.Handled = true;
                }
                else
                {
                    KeyboardTriageHelper.MoveListSelection(StudentsListView, _students.Count, +1);
                    e.Handled = true;
                }
                break;
            case VirtualKey.K:
            case VirtualKey.Up when _viewMode == "split":
                if (_viewMode == "split")
                {
                    await StepMasterRosterAsync(-1);
                    e.Handled = true;
                }
                else if (InspectorSplitView.IsPaneOpen)
                {
                    await StepInspectorAsync(-1);
                    e.Handled = true;
                }
                else
                {
                    KeyboardTriageHelper.MoveListSelection(StudentsListView, _students.Count, -1);
                    e.Handled = true;
                }
                break;
            case VirtualKey.Enter:
                if (_viewMode == "split" && !string.IsNullOrWhiteSpace(_selectedStudentId))
                {
                    e.Handled = true;
                    NavigateToStudentDetail(_selectedStudentId);
                }
                else if (!InspectorSplitView.IsPaneOpen && StudentsListView.SelectedIndex >= 0 && StudentsListView.SelectedIndex < _students.Count)
                {
                    e.Handled = true;
                    await OpenStudentDrawerAsync(_students[StudentsListView.SelectedIndex]);
                }
                break;
        }
    }

    private void StudentsPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (App.Services.GetRequiredService<ThemeService>().IsRefreshingTheme)
        {
            return;
        }

        RepaintDynamicThemeSurfaces();
    }

    private void ThemeService_AppearanceChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(RepaintDynamicThemeSurfaces);
    }

    private void RepaintDynamicThemeSurfaces()
    {
        if (!IsLoaded)
        {
            return;
        }

        BuildTriageRail();
        BuildMasterTriageChips();
        RenderSavedViews();
        RenderStudents();
        BuildMasterTabStrip();
        if (_selectedDetail is not null)
        {
            if (_viewMode == "split")
            {
                RenderMasterDossier(_selectedDetail);
            }
            else if (InspectorSplitView.IsPaneOpen)
            {
                RenderDetailInspector(_selectedDetail);
            }
        }
    }

    private void InspectorSplitView_PaneOpened(SplitView sender, object args)
    {
        InspectorSelectorBar.Items.Clear();
        InspectorSelectorBar.Items.Add(TabItemOverview);
        InspectorSelectorBar.Items.Add(TabItemDocuments);
        InspectorSelectorBar.Items.Add(TabItemHolds);
        InspectorSelectorBar.Items.Add(TabItemPortal);
        InspectorSelectorBar.SelectedItem = _activeInspectorTab switch
        {
            "documents" => TabItemDocuments,
            "holds" => TabItemHolds,
            "portal" => TabItemPortal,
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
            if (_viewMode == "split")
            {
                await SelectMasterStudentAsync(_students[0], tab: "documents");
            }
            else
            {
                await OpenStudentDrawerAsync(_students[0]);
            }
        }
    }
#endif

    private async void StudentsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged -= Session_ContextChanged;
        _session.ContextChanged += Session_ContextChanged;
        var themeService = App.Services.GetRequiredService<ThemeService>();
        themeService.AppearanceChanged -= ThemeService_AppearanceChanged;
        themeService.AppearanceChanged += ThemeService_AppearanceChanged;
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";

        if (StudentPageFeedback.PendingResult is not null)
        {
            ShowPageActionResult(StudentPageFeedback.PendingResult);
            StudentPageFeedback.PendingResult = null;
        }

        _savedViews = _studentService.LoadSavedViews();
        SyncViewModeButtons();
        RenderSavedViews();
        BuildTriageRail();
        BuildMasterTriageChips();
        BuildMasterTabStrip();
        ApplyActiveInspectorTab();
        ApplyActiveMasterTab();

        // Instant 0ms paint from in-memory TTL cache if available, then run Options + Directory refresh in parallel!
        var hadWarmCache = _studentService.TryGetCachedDirectoryWorkspace(
            out var warmWorkspace,
            query: _viewMode == "split" ? MasterSearchBox.Text : SearchBox.Text,
            triage: _activeTriage,
            status: _selectedStatus,
            courseId: _selectedCourseId,
            studentType: _selectedType,
            yearLevel: _selectedYear,
            clearance: _selectedClearance,
            currentEnrollment: _selectedTermEnroll,
            scholarshipType: _selectedScholarship,
            isIndigenous: _selectedIndigenous,
            sort: _sortField,
            direction: _sortDir,
            page: _currentPage,
            perPage: _perPage);

        if (hadWarmCache && warmWorkspace is not null)
        {
            ApplyDirectoryWorkspaceData(warmWorkspace);
            if (_viewMode == "split" && _students.Count > 0)
            {
                var match = _students.FirstOrDefault(s => s.Id == _selectedStudentId) ?? _students[0];
                _ = SelectMasterStudentAsync(match);
            }
            await LoadOptionsAsync();
        }
        else
        {
            await Task.WhenAll(
                LoadOptionsAsync(),
                LoadStudentsAsync(isSoftRefresh: false));
        }
    }

    private void StudentsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _searchDebounceCts?.Cancel();
        _directoryFetchCts?.Cancel();
        _detailFetchCts?.Cancel();
        _checklistHydrateCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
        App.Services.GetRequiredService<ThemeService>().AppearanceChanged -= ThemeService_AppearanceChanged;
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
            InspectorSplitView.IsPaneOpen = false;
            _currentPage = 1;
            _studentService.InvalidateCaches(includeOptions: true);
            await Task.WhenAll(LoadOptionsAsync(), LoadStudentsAsync(bypassCache: true));
        });
    }

    // ========================================================================
    // Options & Filters Setup
    // ========================================================================

    private async Task LoadOptionsAsync()
    {
        var res = await _studentService.GetOptionsAsync();
        if (!res.IsSuccess || res.Data is null)
        {
            return;
        }

        _options = res.Data;
        _suppressFilters = true;

        PopulateCombo(ProgramFilterComboBox, "All Programs", (_options.Courses ?? []).Select(c => (c.Id, c.Code)));
        PopulateCombo(StatusFilterComboBox, "All Statuses", (_options.Statuses ?? []).Select(s => (s.Value, s.Label)));
        PopulateCombo(TypeFilterComboBox, "All Categories", (_options.StudentTypes ?? []).Select(t => (t.Value, t.Label)));
        PopulateCombo(YearFilterComboBox, "All Levels", (_options.YearLevels ?? []).Select(y => (y.Value, y.Label)));
        PopulateCombo(TermEnrollFilterComboBox, "Any Term Status", new (string, string)[] { ("enrolled", "Enrolled This Term"), ("not_enrolled", "Not Enrolled This Term") });
        PopulateCombo(ClearanceFilterComboBox, "Any Clearance", new (string, string)[] { ("cleared", "Cleared"), ("not_cleared", "Pending / Holds") });
        PopulateCombo(ScholarshipFilterComboBox, "All Scholarships", (_options.ScholarshipTypes ?? []).Select(s => (s.Value, s.Label)));
        PopulateCombo(IndigenousFilterComboBox, "All", new (string, string)[] { ("yes", "Yes — Indigenous Person"), ("no", "No") });

        PopulateCombo(MasterProgramFilterCombo, "All Programs", (_options.Courses ?? []).Select(c => (c.Id, c.Code)));
        PopulateCombo(MasterStatusFilterCombo, "All Statuses", (_options.Statuses ?? []).Select(s => (s.Value, s.Label)));
        PopulateCombo(MasterTypeFilterCombo, "All Categories", (_options.StudentTypes ?? []).Select(t => (t.Value, t.Label)));
        PopulateCombo(MasterYearFilterCombo, "All Levels", (_options.YearLevels ?? []).Select(y => (y.Value, y.Label)));
        PopulateCombo(MasterTermFilterCombo, "Any Term Status", new (string, string)[] { ("enrolled", "Enrolled This Term"), ("not_enrolled", "Not Enrolled This Term") });
        PopulateCombo(MasterClearanceFilterCombo, "Any Clearance", new (string, string)[] { ("cleared", "Cleared"), ("not_cleared", "Pending / Holds") });
        PopulateCombo(MasterScholarshipFilterCombo, "All Scholarships", (_options.ScholarshipTypes ?? []).Select(s => (s.Value, s.Label)));
        PopulateCombo(MasterIndigenousFilterCombo, "All", new (string, string)[] { ("yes", "Yes — Indigenous Person"), ("no", "No") });

        if (SortComboBox.SelectedIndex < 0) SortComboBox.SelectedIndex = 0;
        if (MasterSortComboBox.SelectedIndex < 0) MasterSortComboBox.SelectedIndex = 0;

        // Populate Bulk Status Flyout
        BulkStatusMenuFlyout.Items.Clear();
        foreach (var st in _options.Statuses ?? [])
        {
            var captured = st.Value;
            var item = new MenuFlyoutItem { Text = st.Label };
            item.Click += async (_, _) => await ExecuteBulkAsync("update_status", status: captured);
            BulkStatusMenuFlyout.Items.Add(item);
        }

        // Populate Bulk Promote Flyout
        BulkPromoteMenuFlyout.Items.Clear();
        var advItem = new MenuFlyoutItem { Text = "Advance to Next Level (+1)" };
        advItem.Click += async (_, _) => await ExecuteBulkAsync("promote");
        BulkPromoteMenuFlyout.Items.Add(advItem);
        BulkPromoteMenuFlyout.Items.Add(new MenuFlyoutSeparator());
        foreach (var yr in _options.YearLevels ?? [])
        {
            if (int.TryParse(yr.Value, out var yrInt))
            {
                var capturedYr = yrInt;
                var item = new MenuFlyoutItem { Text = $"Set to {yr.Label}" };
                item.Click += async (_, _) => await ExecuteBulkAsync("promote", targetYearLevel: capturedYr);
                BulkPromoteMenuFlyout.Items.Add(item);
            }
        }

        // Populate Drawer & Master Inline Quick Edit Combos
        _suppressDrawerQuickEdit = true;
        DrawerQuickStatusCombo.Items.Clear();
        MasterQuickStatusCombo.Items.Clear();
        foreach (var st in _options.Statuses ?? [])
        {
            DrawerQuickStatusCombo.Items.Add(new ComboBoxItem { Content = st.Label, Tag = st.Value });
            MasterQuickStatusCombo.Items.Add(new ComboBoxItem { Content = st.Label, Tag = st.Value });
        }
        DrawerQuickYearCombo.Items.Clear();
        MasterQuickYearCombo.Items.Clear();
        foreach (var yr in _options.YearLevels ?? [])
        {
            DrawerQuickYearCombo.Items.Add(new ComboBoxItem { Content = yr.Label, Tag = yr.Value });
            MasterQuickYearCombo.Items.Add(new ComboBoxItem { Content = yr.Label, Tag = yr.Value });
        }
        _suppressDrawerQuickEdit = false;

        // Re-sync quick-edit dropdowns if a student was already rendered before options finished loading.
        SyncCurrentStudentQuickEditSelections();

        _suppressFilters = false;
    }

    private static void PopulateCombo(ComboBox combo, string allLabel, IEnumerable<(string Value, string Label)> items)
    {
        combo.Items.Clear();
        combo.Items.Add(new ComboBoxItem { Content = allLabel, Tag = "all" });
        foreach (var (val, label) in items)
        {
            combo.Items.Add(new ComboBoxItem { Content = label, Tag = val });
        }
        combo.SelectedIndex = 0;
    }

    private static void SelectComboByTag(ComboBox combo, string? tag)
    {
        var target = string.IsNullOrWhiteSpace(tag) ? "all" : tag;
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), target, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static void SelectComboByTagOrLabel(ComboBox combo, string? tag, string? fallbackLabel)
    {
        if (combo.Items.Count == 0)
        {
            var display = !string.IsNullOrWhiteSpace(fallbackLabel) ? fallbackLabel : (tag ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(display))
            {
                combo.Items.Add(new ComboBoxItem { Content = display, Tag = tag ?? display });
                combo.SelectedIndex = 0;
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(tag))
        {
            for (var i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem cbi
                    && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(fallbackLabel))
        {
            for (var i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem cbi
                    && string.Equals(cbi.Content?.ToString(), fallbackLabel, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        combo.SelectedIndex = 0;
    }

    private void SyncCurrentStudentQuickEditSelections()
    {
        if (_selectedDetail is { } d)
        {
            var isTrashed = d.IsTrashed || _activeTriage == "trashed";
            SyncMasterQuickEditSelection(d.StatusKey, d.Status, d.AcademicYear, d.YearLevel, isTrashed);
            if (InspectorSplitView.IsPaneOpen)
            {
                _suppressDrawerQuickEdit = true;
                SelectComboByTagOrLabel(DrawerQuickStatusCombo, d.StatusKey, d.Status);
                SelectComboByTagOrLabel(DrawerQuickYearCombo, d.AcademicYear.ToString(CultureInfo.InvariantCulture), d.YearLevel);
                _suppressDrawerQuickEdit = false;
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(_selectedStudentId))
        {
            var summary = _students.FirstOrDefault(x => string.Equals(x.Id, _selectedStudentId, StringComparison.OrdinalIgnoreCase));
            if (summary is not null)
            {
                var isTrashed = summary.IsTrashed || _activeTriage == "trashed";
                SyncMasterQuickEditSelection(summary.StatusKey, summary.Status, summary.AcademicYear, summary.YearLevel, isTrashed);
            }
        }
    }

    private void SyncMasterQuickEditSelection(string? statusKey, string? statusLabel, int academicYear, string? yearLabel, bool isTrashed)
    {
        _suppressDrawerQuickEdit = true;
        SelectComboByTagOrLabel(MasterQuickStatusCombo, statusKey, statusLabel);
        var yearTag = academicYear > 0 ? academicYear.ToString(CultureInfo.InvariantCulture) : null;
        SelectComboByTagOrLabel(MasterQuickYearCombo, yearTag, yearLabel);
        MasterQuickSaveButton.IsEnabled = false;
        MasterQuickStatusCombo.IsEnabled = !isTrashed;
        MasterQuickYearCombo.IsEnabled = !isTrashed;
        _suppressDrawerQuickEdit = false;
    }

    // ========================================================================
    // Triage Queues Rail & Saved Views
    // ========================================================================

    private void BuildTriageRail()
    {
        _suppressTriageChange = true;
        TriageListView.Items.Clear();

        if (_stats is not null)
        {
            HeaderStatsText.Text = $"{_stats.TotalEnrolled:N0} Enrolled · {_stats.TotalApplicants:N0} Applicants";
        }

        var pendingReview = _triageCounts?.NeedsDocReview ?? 0;
        HeaderPendingDocsBadge.Visibility = pendingReview > 0 ? Visibility.Visible : Visibility.Collapsed;
        HeaderPendingDocsCountText.Text = pendingReview.ToString("N0");

        var selectedIdx = 0;
        for (var i = 0; i < _triageQueues.Length; i++)
        {
            var (key, label, glyph, toneKey) = _triageQueues[i];
            if (key == _activeTriage)
            {
                selectedIdx = i;
            }

            int? count = _triageCounts is null ? null : key switch
            {
                "all" => _triageCounts.All,
                "needs_doc_review" => _triageCounts.NeedsDocReview,
                "missing_docs" => _triageCounts.MissingDocs,
                "active_holds" => _triageCounts.ActiveHolds,
                "no_portal" => _triageCounts.NoPortal,
                "incomplete_profile" => _triageCounts.IncompleteProfile,
                "trashed" => _triageCounts.Trashed,
                _ => null,
            };

            var row = new Grid { ColumnSpacing = 7, Padding = new Thickness(0, 4, 0, 4) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf(key == _activeTriage ? "KoBrandAccentTextBrush" : toneKey),
            };

            var text = new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = key == _activeTriage ? FontWeights.SemiBold : FontWeights.Normal,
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
                    Background = BrushOf(key == _activeTriage ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush"),
                    Child = new TextBlock
                    {
                        Text = count.Value.ToString("N0"),
                        FontSize = 10.5,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        Foreground = BrushOf(key == _activeTriage ? "KoBrandAccentTextBrush" : "TextFillColorSecondaryBrush"),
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
                MinHeight = 34,
            });
        }

        TriageListView.SelectedIndex = selectedIdx;
        _suppressTriageChange = false;
    }

    private void BuildMasterTriageChips()
    {
        MasterTriageChipsPanel.Children.Clear();
        var primaryStyle = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];

        int? GetQueueCount(string key) => _triageCounts is null ? null : key switch
        {
            "all" => _triageCounts.All,
            "needs_doc_review" => _triageCounts.NeedsDocReview,
            "missing_docs" => _triageCounts.MissingDocs,
            "active_holds" => _triageCounts.ActiveHolds,
            "no_portal" => _triageCounts.NoPortal,
            "incomplete_profile" => _triageCounts.IncompleteProfile,
            "trashed" => _triageCounts.Trashed,
            _ => null,
        };

        async Task SelectQueueAsync(string key)
        {
            if (_activeTriage == key) return;
            _activeTriage = key;
            _currentPage = 1;
            UpdateBulkBarButtons();
            UpdateActiveFilterIndicators();
            InspectorSplitView.IsPaneOpen = false;
            BuildTriageRail();
            BuildMasterTriageChips();
            await LoadStudentsAsync();
        }

        // Top 3 everyday triage chips directly visible, plus "More ▾" for the remaining 4 queues (fits cleanly in 318px without horizontal scroll)
        var primaryKeys = new (string Key, string Short)[]
        {
            ("all", "All"),
            ("needs_doc_review", "Review"),
            ("active_holds", "Holds"),
        };

        foreach (var (key, shortLabel) in primaryKeys)
        {
            var capturedKey = key;
            var count = GetQueueCount(key);
            var active = string.Equals(key, _activeTriage, StringComparison.OrdinalIgnoreCase);
            var chipText = count.HasValue ? $"{shortLabel} ({count.Value})" : shortLabel;
            var btn = new Button
            {
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(13),
                BorderThickness = new Thickness(active ? 0 : 1),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                Content = new TextBlock
                {
                    Text = chipText,
                    FontSize = 11,
                    FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                },
            };
            if (active)
            {
                btn.ClearValue(Button.BackgroundProperty);
                btn.Style = primaryStyle;
            }
            else
            {
                btn.Background = BrushOf("KoSurfaceCardBrush");
            }

            btn.Click += async (_, _) => await SelectQueueAsync(capturedKey);
            MasterTriageChipsPanel.Children.Add(btn);
        }

        // Overflow Queues Chip ("More ▾" or active overflow queue label)
        var overflowQueues = new (string Key, string Label)[]
        {
            ("missing_docs", "Missing Required Docs"),
            ("no_portal", "No Portal Account"),
            ("incomplete_profile", "Incomplete Profile"),
            ("trashed", "Trashed"),
        };

        var activeOverflow = overflowQueues.FirstOrDefault(q => string.Equals(q.Key, _activeTriage, StringComparison.OrdinalIgnoreCase));
        var isOverflowActive = !string.IsNullOrEmpty(activeOverflow.Key);
        var overflowLabel = isOverflowActive
            ? activeOverflow.Key switch
            {
                "missing_docs" => $"Missing ({GetQueueCount("missing_docs") ?? 0})",
                "no_portal" => $"No Portal ({GetQueueCount("no_portal") ?? 0})",
                "incomplete_profile" => $"Incomplete ({GetQueueCount("incomplete_profile") ?? 0})",
                "trashed" => $"Trash ({GetQueueCount("trashed") ?? 0})",
                _ => "More",
            }
            : "Queues";

        var overflowFlyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (var (okey, olabel) in overflowQueues)
        {
            var capOkey = okey;
            var ocount = GetQueueCount(okey);
            var item = new MenuFlyoutItem { Text = ocount.HasValue ? $"{olabel} ({ocount.Value})" : olabel };
            item.Click += async (_, _) => await SelectQueueAsync(capOkey);
            overflowFlyout.Items.Add(item);
        }

        var moreChip = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 8, 0),
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(isOverflowActive ? 0 : 1),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            Flyout = overflowFlyout,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = overflowLabel, FontSize = 11, FontWeight = isOverflowActive ? FontWeights.SemiBold : FontWeights.Normal },
                    new FontIcon { Glyph = "\uE70D", FontSize = 8 },
                },
            },
        };
        if (isOverflowActive)
        {
            moreChip.ClearValue(Button.BackgroundProperty);
            moreChip.Style = primaryStyle;
        }
        else
        {
            moreChip.Background = BrushOf("KoSurfaceCardBrush");
        }
        MasterTriageChipsPanel.Children.Add(moreChip);
    }

    private void RenderSavedViews()
    {
        RenderSavedViewsInto(SavedViewsPanel);
        RenderSavedViewsInto(MasterSavedViewsPanel);
    }

    private void RenderSavedViewsInto(StackPanel host)
    {
        host.Children.Clear();
        if (_savedViews.Count == 0)
        {
            host.Children.Add(new TextBlock
            {
                Text = "Save any filter combo for 1-click daily access.",
                Margin = new Thickness(6, 2, 6, 2),
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var sv in _savedViews)
        {
            var captured = sv;
            var grid = new Grid { ColumnSpacing = 4 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var applyBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 5, 6, 5),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE8A4", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                        new TextBlock { Text = captured.Name, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis },
                    },
                },
            };
            applyBtn.Click += async (_, _) => await ApplySavedViewAsync(captured);

            var delBtn = new Button
            {
                Width = 22,
                Height = 22,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 9.5, Foreground = BrushOf("TextFillColorSecondaryBrush") },
            };
            ToolTipService.SetToolTip(delBtn, $"Delete \"{captured.Name}\"");
            delBtn.Click += (_, _) =>
            {
                _savedViews.RemoveAll(v => v.Id == captured.Id);
                _studentService.SaveSavedViews(_savedViews);
                RenderSavedViews();
            };

            Grid.SetColumn(applyBtn, 0);
            Grid.SetColumn(delBtn, 1);
            grid.Children.Add(applyBtn);
            grid.Children.Add(delBtn);
            host.Children.Add(grid);
        }
    }

    private void SyncAllFilterControlsFromState()
    {
        _suppressFilters = true;
        SelectComboByTag(ProgramFilterComboBox, _selectedCourseId);
        SelectComboByTag(StatusFilterComboBox, _selectedStatus);
        SelectComboByTag(TypeFilterComboBox, _selectedType);
        SelectComboByTag(YearFilterComboBox, _selectedYear);
        SelectComboByTag(ClearanceFilterComboBox, _selectedClearance);
        SelectComboByTag(TermEnrollFilterComboBox, _selectedTermEnroll);
        SelectComboByTag(ScholarshipFilterComboBox, _selectedScholarship);
        SelectComboByTag(IndigenousFilterComboBox, _selectedIndigenous);

        SelectComboByTag(MasterProgramFilterCombo, _selectedCourseId);
        SelectComboByTag(MasterStatusFilterCombo, _selectedStatus);
        SelectComboByTag(MasterTypeFilterCombo, _selectedType);
        SelectComboByTag(MasterYearFilterCombo, _selectedYear);
        SelectComboByTag(MasterClearanceFilterCombo, _selectedClearance);
        SelectComboByTag(MasterTermFilterCombo, _selectedTermEnroll);
        SelectComboByTag(MasterScholarshipFilterCombo, _selectedScholarship);
        SelectComboByTag(MasterIndigenousFilterCombo, _selectedIndigenous);

        var sortTag = $"{_sortField}:{_sortDir}";
        SelectComboByTag(SortComboBox, sortTag);
        SelectComboByTag(MasterSortComboBox, sortTag);
        _suppressFilters = false;
    }

    private async Task ApplySavedViewAsync(StudentSavedViewDto sv)
    {
        _activeTriage = string.IsNullOrWhiteSpace(sv.Triage) ? "all" : sv.Triage;
        _suppressSearchSync = true;
        SearchBox.Text = sv.Search ?? string.Empty;
        MasterSearchBox.Text = sv.Search ?? string.Empty;
        _suppressSearchSync = false;

        _selectedCourseId = sv.CourseId ?? "all";
        _selectedStatus = sv.Status ?? "all";
        _selectedType = sv.StudentType ?? "all";
        _selectedYear = sv.YearLevel ?? "all";
        _selectedClearance = sv.Clearance ?? "all";
        _selectedTermEnroll = sv.CurrentEnrollment ?? "all";
        _selectedScholarship = sv.ScholarshipType ?? "all";

        SyncAllFilterControlsFromState();

        _currentPage = 1;
        UpdateBulkBarButtons();
        UpdateActiveFilterIndicators();
        BuildTriageRail();
        BuildMasterTriageChips();
        await LoadStudentsAsync(isSoftRefresh: true);
    }

    private async void SaveCurrentViewButton_Click(object sender, RoutedEventArgs e)
    {
        if (_savedViews.Count >= 6)
        {
            ShowPageActionResult(ApiResult<string>.Failure("You can save up to 6 views. Delete one before saving a new view."));
            return;
        }

        var nameBox = new TextBox
        {
            Header = "Saved View Name",
            PlaceholderText = "e.g. Missing Docs — 1st Year",
        };
        var dlg = new ContentDialog
        {
            Title = "Save Current Directory View",
            Content = nameBox,
            PrimaryButtonText = "Save View",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(nameBox.Text))
        {
            return;
        }

        var trimmed = nameBox.Text.Trim();
        _savedViews.RemoveAll(v => string.Equals(v.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        _savedViews.Add(new StudentSavedViewDto(
            Id: Guid.NewGuid().ToString("N")[..8],
            Name: trimmed,
            Triage: _activeTriage,
            Search: SearchBox.Text.Trim(),
            Status: _selectedStatus == "all" ? null : _selectedStatus,
            CourseId: _selectedCourseId == "all" ? null : _selectedCourseId,
            StudentType: _selectedType == "all" ? null : _selectedType,
            YearLevel: _selectedYear == "all" ? null : _selectedYear,
            Clearance: _selectedClearance == "all" ? null : _selectedClearance,
            CurrentEnrollment: _selectedTermEnroll == "all" ? null : _selectedTermEnroll,
            ScholarshipType: _selectedScholarship == "all" ? null : _selectedScholarship));

        _studentService.SaveSavedViews(_savedViews);
        RenderSavedViews();
        ShowPageActionResult(ApiResult<string>.Success($"Saved view \"{trimmed}\"."));
    }

    private async void TriageListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressTriageChange)
        {
            return;
        }

        if (TriageListView.SelectedItem is ListViewItem item && item.Tag is string key && key != _activeTriage)
        {
            _activeTriage = key;
            _currentPage = 1;
            UpdateBulkBarButtons();
            UpdateActiveFilterIndicators();
            InspectorSplitView.IsPaneOpen = false;
            BuildTriageRail();
            await LoadStudentsAsync();
        }
    }

    // ========================================================================
    // Data Loading & Rendering (Table View + Card Grid View + Pagination)
    // ========================================================================

    private async Task LoadStudentsAsync(
        string? refreshDrawerId = null,
        bool isSoftRefresh = false,
        CancellationToken ct = default,
        bool bypassCache = false,
        bool isSearchTyping = false)
    {
        // Cancel any previous overlapping directory fetch so stale responses never race or overwrite newer results
        _directoryFetchCts?.Cancel();
        _directoryFetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var linkedCt = _directoryFetchCts.Token;

        if (isSoftRefresh)
        {
            SearchProgressBar.Visibility = Visibility.Visible;
            MasterSearchProgressBar.Visibility = Visibility.Visible;
            StudentsListView.Opacity = 0.62;
            MasterRosterListView.Opacity = 0.62;
        }
        else
        {
            LoadingSkeleton.Visibility = Visibility.Visible;
            MasterLoadingSkeleton.Visibility = Visibility.Visible;
            StudentsListView.Visibility = Visibility.Collapsed;
            MasterRosterListView.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            MasterRosterEmptyPanel.Visibility = Visibility.Collapsed;
        }

        var searchText = _viewMode == "split" ? MasterSearchBox.Text : SearchBox.Text;
        var result = await _studentService.GetDirectoryWorkspaceAsync(
            query: searchText,
            triage: _activeTriage,
            status: _selectedStatus,
            courseId: _selectedCourseId,
            studentType: _selectedType,
            yearLevel: _selectedYear,
            clearance: _selectedClearance,
            currentEnrollment: _selectedTermEnroll,
            scholarshipType: _selectedScholarship,
            isIndigenous: _selectedIndigenous,
            sort: _sortField,
            direction: _sortDir,
            page: _currentPage,
            perPage: _perPage,
            ct: linkedCt,
            bypassCache: bypassCache);

        if (linkedCt.IsCancellationRequested)
        {
            return;
        }

        SearchProgressBar.Visibility = Visibility.Collapsed;
        MasterSearchProgressBar.Visibility = Visibility.Collapsed;
        LoadingSkeleton.Visibility = Visibility.Collapsed;
        MasterLoadingSkeleton.Visibility = Visibility.Collapsed;
        StudentsListView.Visibility = Visibility.Visible;
        MasterRosterListView.Visibility = Visibility.Visible;

        if (result.IsSuccess && result.Data is not null)
        {
            ApplyDirectoryWorkspaceData(result.Data);
        }
        else
        {
            _students = [];
            _totalCount = 0;
            _lastPage = 1;
            BuildTriageRail();
            BuildMasterTriageChips();
            UpdatePaginationFooter();
            UpdateActiveFilterIndicators();
            RenderStudents();
            PageActionInfoBar.Severity = InfoBarSeverity.Error;
            PageActionInfoBar.Message = result.ErrorMessage ?? "Could not fetch student records from the server.";
            PageActionInfoBar.IsOpen = true;
        }

        StudentsListView.Opacity = 1.0;
        MasterRosterListView.Opacity = 1.0;

        if (_viewMode == "split")
        {
            if (_students.Count == 0)
            {
                _selectedStudentId = null;
                _selectedDetail = null;
                MasterDossierContentGrid.Visibility = Visibility.Collapsed;
                MasterDossierEmptyPanel.Visibility = Visibility.Visible;
            }
            else
            {
                var targetId = !string.IsNullOrWhiteSpace(refreshDrawerId) ? refreshDrawerId : _selectedStudentId;
                var match = _students.FirstOrDefault(s => s.Id == targetId) ?? _students[0];
                await SelectMasterStudentAsync(match, deferDetailFetch: isSearchTyping, bypassDetailCache: bypassCache);
            }
        }
        else if (!string.IsNullOrWhiteSpace(refreshDrawerId) && InspectorSplitView.IsPaneOpen)
        {
            var match = _students.FirstOrDefault(s => s.Id == refreshDrawerId);
            if (match is not null)
            {
                await LoadSelectedStudentDetailAsync(match, bypassCache: bypassCache);
            }
            else
            {
                InspectorSplitView.IsPaneOpen = false;
            }
        }
    }

    private void ApplyDirectoryWorkspaceData(StudentDirectoryWorkspaceDto data)
    {
        _students = data.Data ?? [];
        _stats = data.Stats ?? _stats;
        _triageCounts = data.TriageCounts ?? _triageCounts;
        _totalCount = data.Meta?.Total ?? _students.Count;
        _lastPage = Math.Max(1, data.Meta?.LastPage ?? 1);
        _currentPage = Math.Clamp(data.Meta?.CurrentPage ?? _currentPage, 1, _lastPage);

        BuildTriageRail();
        BuildMasterTriageChips();
        UpdatePaginationFooter();
        UpdateActiveFilterIndicators();
        RenderStudents();
    }

    private void UpdatePaginationFooter()
    {
        var from = _totalCount == 0 ? 0 : (_currentPage - 1) * _perPage + 1;
        var to = Math.Min(_currentPage * _perPage, _totalCount);
        CountSummaryText.Text = _totalCount == 0
            ? "No students"
            : $"Showing {from:N0}–{to:N0} of {_totalCount:N0} students";

        MasterCountText.Text = _totalCount == 0
            ? "0 students"
            : $"{from:N0}–{to:N0} of {_totalCount:N0}";

        PageIndicatorText.Text = $"{_currentPage} / {_lastPage}";
        MasterPageIndicatorText.Text = $"{_currentPage} / {_lastPage}";
        PrevPageButton.IsEnabled = _currentPage > 1;
        NextPageButton.IsEnabled = _currentPage < _lastPage;
        MasterPrevPageButton.IsEnabled = _currentPage > 1;
        MasterNextPageButton.IsEnabled = _currentPage < _lastPage;
    }

    private void UpdateActiveFilterIndicators()
    {
        var extraCount = 0;
        if (_selectedType != "all") extraCount++;
        if (_selectedYear != "all") extraCount++;
        if (_selectedTermEnroll != "all") extraCount++;
        if (_selectedClearance != "all") extraCount++;
        if (_selectedScholarship != "all") extraCount++;
        if (_selectedIndigenous != "all") extraCount++;

        var totalMasterFilters = extraCount
            + (_selectedCourseId != "all" ? 1 : 0)
            + (_selectedStatus != "all" ? 1 : 0);

        MoreFiltersLabel.Text = extraCount > 0 ? $"Filters ({extraCount})" : "Filters";
        MasterFilterBadge.Visibility = totalMasterFilters > 0 ? Visibility.Visible : Visibility.Collapsed;
        MasterFilterBadgeText.Text = totalMasterFilters.ToString(CultureInfo.InvariantCulture);

        var hasAny = !string.IsNullOrWhiteSpace(SearchBox.Text)
            || !string.IsNullOrWhiteSpace(MasterSearchBox.Text)
            || _activeTriage != "all"
            || totalMasterFilters > 0;
        ResetFiltersButton.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
        MasterResetFiltersButton.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderStudents()
    {
        var isSplit = _viewMode == "split";
        var isGrid = _viewMode == "grid";

        MasterDetailGrid.Visibility = isSplit ? Visibility.Visible : Visibility.Collapsed;
        TableCardsWorkbenchGrid.Visibility = isSplit ? Visibility.Collapsed : Visibility.Visible;

        if (isSplit)
        {
            RenderMasterRoster();
            return;
        }

        TableHeaderBar.Visibility = isGrid ? Visibility.Collapsed : Visibility.Visible;
        StudentsListView.Visibility = isGrid ? Visibility.Collapsed : Visibility.Visible;
        StudentsGridScrollViewer.Visibility = isGrid ? Visibility.Visible : Visibility.Collapsed;

        StudentsListView.Items.Clear();
        StudentsGridView.Items.Clear();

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
            if (isGrid)
            {
                StudentsGridView.Items.Add(BuildStudentGridCard(student, query, monoFont));
            }
            else
            {
                StudentsListView.Items.Add(BuildStudentTableRow(student, query, monoFont));
            }
        }

        UpdateBulkSelectionState();
    }

    private void RenderMasterRoster()
    {
        _suppressMasterRosterSelection = true;
        MasterRosterListView.Items.Clear();
        _rosterRowVisuals.Clear();

        if (_students.Count == 0)
        {
            MasterRosterEmptyPanel.Visibility = Visibility.Visible;
            MasterDossierContentGrid.Visibility = Visibility.Collapsed;
            MasterDossierEmptyPanel.Visibility = Visibility.Visible;
            _suppressMasterRosterSelection = false;
            return;
        }

        MasterRosterEmptyPanel.Visibility = Visibility.Collapsed;
        MasterDossierEmptyPanel.Visibility = Visibility.Collapsed;
        MasterDossierContentGrid.Visibility = Visibility.Visible;

        var query = MasterSearchBox.Text.Trim();
        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        var selectedIdx = -1;

        for (var i = 0; i < _students.Count; i++)
        {
            var student = _students[i];
            var isSelected = string.Equals(student.Id, _selectedStudentId, StringComparison.OrdinalIgnoreCase);
            if (isSelected) selectedIdx = i;
            MasterRosterListView.Items.Add(BuildMasterRosterRow(student, query, monoFont, isSelected));
        }

        if (selectedIdx >= 0)
        {
            MasterRosterListView.SelectedIndex = selectedIdx;
        }
        _suppressMasterRosterSelection = false;
    }

    private void UpdateMasterRosterSelectionVisuals(string? previousId, string? nextId)
    {
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        if (!string.IsNullOrWhiteSpace(previousId) && _rosterRowVisuals.TryGetValue(previousId, out var prev))
        {
            prev.Wrapper.Background = transparent;
            prev.Wrapper.BorderBrush = transparent;
            prev.AccentBar.Background = transparent;
        }
        if (!string.IsNullOrWhiteSpace(nextId) && _rosterRowVisuals.TryGetValue(nextId, out var next))
        {
            next.Wrapper.Background = BrushOf("KoSurfaceCardBrush");
            next.Wrapper.BorderBrush = BrushOf("KoHairlineBorderBrush");
            next.AccentBar.Background = BrushOf("KoBrandAccentBrush");
        }
    }

    private Border BuildMasterRosterRow(StudentDirectoryItemDto student, string query, FontFamily monoFont, bool isSelected)
    {
        var wrapper = new Border
        {
            Padding = new Thickness(0, 7, 10, 7),
            CornerRadius = new CornerRadius(6),
            Background = isSelected ? BrushOf("KoSurfaceCardBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderBrush = isSelected ? BrushOf("KoHairlineBorderBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(1),
            Tag = student,
            ContextFlyout = BuildStudentContextMenu(student),
        };
        wrapper.DoubleTapped += (_, _) => NavigateToStudentDetail(student.Id);

        var grid = new Grid { ColumnSpacing = 9 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Left Windows 11 Selection Accent Bar
        var accentBar = new Border
        {
            Width = 3,
            Margin = new Thickness(0, 4, 0, 4),
            CornerRadius = new CornerRadius(2),
            Background = isSelected ? BrushOf("KoBrandAccentBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        Grid.SetColumn(accentBar, 0);
        grid.Children.Add(accentBar);

        // Avatar
        var avatar = new PersonPicture
        {
            Width = 34,
            Height = 34,
            DisplayName = student.FullName,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(avatar, 1);
        grid.Children.Add(avatar);

        // Name + Status Dot + Monospace ID / Program / Level
        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var topRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var statusLabel = student.IsTrashed ? "Trashed" : student.Status;
        var (_, statusFgKey) = ResolveStatusTone(statusLabel);
        var statusDot = new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Background = BrushOf(statusFgKey),
        };
        ToolTipService.SetToolTip(statusDot, statusLabel);
        topRow.Children.Add(statusDot);
        topRow.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, student.FullName, query, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
        textStack.Children.Add(topRow);

        var subLine = $"{student.StudentId} · {student.YearLevel} · {student.Program}";
        textStack.Children.Add(new TextBlock
        {
            Text = subLine,
            FontFamily = monoFont,
            FontSize = 10.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(textStack, 2);
        grid.Children.Add(textStack);

        // Right Exception-First Status Signal (Hold > Pending Doc Review > Missing Docs > Pending Clearance > Unpaid Balance > Quiet Checkmark)
        FrameworkElement rightSignal;
        if (student.ActiveHoldsCount > 0)
        {
            rightSignal = CreateStatusTag($"{student.ActiveHoldsCount} Hold", "KoDangerSoftBrush", "KoDangerBrush", HorizontalAlignment.Right);
        }
        else if (student.DocsPendingReviewCount > 0)
        {
            rightSignal = CreateStatusTag("Review", "KoWarningSoftBrush", "KoWarningBrush", HorizontalAlignment.Right);
        }
        else if (student.DocsRequiredTotal > 0 && student.DocsCompliantCount < student.DocsRequiredTotal)
        {
            rightSignal = CreateStatusTag(student.DocsBadgeText, "KoWarningSoftBrush", "KoWarningBrush", HorizontalAlignment.Right);
        }
        else if (!student.IsCleared)
        {
            rightSignal = CreateStatusTag("Pend", "KoWarningSoftBrush", "KoWarningBrush", HorizontalAlignment.Right);
        }
        else if (student.Balance > 0)
        {
            var compactBal = student.Balance >= 1000
                ? $"₱{student.Balance / 1000.0:0.#}k"
                : $"₱{student.Balance:0}";
            rightSignal = CreateStatusTag(compactBal, "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush", HorizontalAlignment.Right);
            ToolTipService.SetToolTip(rightSignal, $"Remaining balance: {student.BalanceFormatted}");
        }
        else
        {
            var okIcon = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 11,
                Foreground = BrushOf("KoSuccessBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                Opacity = 0.78,
            };
            ToolTipService.SetToolTip(okIcon, "Cleared and settled");
            rightSignal = okIcon;
        }
        Grid.SetColumn(rightSignal, 3);
        grid.Children.Add(rightSignal);

        wrapper.Child = grid;
        _rosterRowVisuals[student.Id] = (wrapper, accentBar);
        return wrapper;
    }

    private Border BuildStudentTableRow(StudentDirectoryItemDto student, string query, FontFamily monoFont)
    {
        var wrapper = new Border
        {
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 8, 0, 9),
            Tag = student,
            ContextFlyout = BuildStudentContextMenu(student),
        };

        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(74) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });

        // Col 0: Copyable Monospace Student ID + LRN subline (exact parity with web columns.tsx)
        var idStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var idPill = new Button
        {
            Height = 23,
            Padding = new Thickness(5, 0, 5, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                Children =
                {
                    EnterpriseVisualHelper.BuildHighlightedText(this, student.StudentId, query, fontSize: 11, baseWeight: FontWeights.Medium, defaultFgKey: "TextFillColorPrimaryBrush", fontFamily: monoFont),
                    new FontIcon { Glyph = "\uE8C8", FontSize = 9, Foreground = BrushOf("TextFillColorTertiaryBrush") },
                },
            },
        };
        ToolTipService.SetToolTip(idPill, $"Copy {student.StudentId}");
        idPill.Click += (_, _) => CopyToClipboard(student.StudentId, $"Copied Student ID {student.StudentId}");
        idStack.Children.Add(idPill);
        if (!string.IsNullOrWhiteSpace(student.Lrn) && !string.Equals(student.Lrn, student.StudentId, StringComparison.OrdinalIgnoreCase))
        {
            idStack.Children.Add(new TextBlock
            {
                Text = $"LRN {student.Lrn}",
                FontSize = 9.5,
                FontFamily = monoFont,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(idStack, 0);
        row.Children.Add(idStack);

        // Col 1: Avatar + Name Link + Email/Phone + optional IP marker (clean web columns.tsx layout)
        var identityGrid = new Grid { ColumnSpacing = 8 };
        identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        identityGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var avatar = new PersonPicture { Width = 30, Height = 30, DisplayName = student.FullName, VerticalAlignment = VerticalAlignment.Center };
        var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var nameLink = new HyperlinkButton
        {
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = EnterpriseVisualHelper.BuildHighlightedText(this, student.FullName, query, fontSize: 12.5, baseWeight: FontWeights.SemiBold),
        };
        nameLink.Click += (_, _) => NavigateToStudentDetail(student.Id);
        nameStack.Children.Add(nameLink);
        var contactLine = string.IsNullOrWhiteSpace(student.Email)
            ? (string.IsNullOrWhiteSpace(student.Phone) ? "No contact info" : student.Phone)
            : student.Email;
        if (student.IsIndigenousPerson)
        {
            contactLine += " · IP";
        }
        nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(
            this,
            contactLine,
            query,
            fontSize: 11,
            baseWeight: FontWeights.Normal,
            defaultFgKey: "TextFillColorSecondaryBrush"));

        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(nameStack, 1);
        identityGrid.Children.Add(avatar);
        identityGrid.Children.Add(nameStack);
        Grid.SetColumn(identityGrid, 1);
        row.Children.Add(identityGrid);

        // Col 2: Program Code + Level Badge + Truncated Program Title
        var progStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var progTop = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        progTop.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, student.Program, query));
        progTop.Children.Add(CreateStatusTag(student.YearLevel, "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush", HorizontalAlignment.Left));
        progStack.Children.Add(progTop);
        if (!string.IsNullOrWhiteSpace(student.ProgramTitle))
        {
            progStack.Children.Add(new TextBlock
            {
                Text = student.ProgramTitle,
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(progStack, 2);
        row.Children.Add(progStack);

        // Col 3: Status Badge
        var statusLabel = student.IsTrashed ? "Trashed" : student.Status;
        var (statusBgKey, statusFgKey) = ResolveStatusTone(statusLabel);
        var statusBadge = CreateStatusTag(statusLabel, statusBgKey, statusFgKey, HorizontalAlignment.Left);
        Grid.SetColumn(statusBadge, 3);
        row.Children.Add(statusBadge);

        // Col 4: Clickable Docs Compliance Badge -> opens Inspector directly to Docs tab!
        var docsBg = student.DocsRequiredTotal == 0
            ? "KoSurfaceSubtleBrush"
            : student.DocsPendingReviewCount > 0
                ? "KoWarningSoftBrush"
                : student.DocsCompliantCount >= student.DocsRequiredTotal
                    ? "KoSuccessSoftBrush"
                    : "KoDangerSoftBrush";
        var docsFg = student.DocsRequiredTotal == 0
            ? "TextFillColorSecondaryBrush"
            : student.DocsPendingReviewCount > 0
                ? "KoWarningBrush"
                : student.DocsCompliantCount >= student.DocsRequiredTotal
                    ? "KoSuccessBrush"
                    : "KoDangerBrush";
        var docsBtn = new Button
        {
            Height = 24,
            Padding = new Thickness(7, 0, 7, 0),
            Background = BrushOf(docsBg),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = new TextBlock
            {
                Text = student.DocsRequiredTotal == 0 ? "—" : student.DocsBadgeText,
                FontSize = 11,
                FontFamily = monoFont,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(docsFg),
            },
        };
        ToolTipService.SetToolTip(docsBtn, $"{student.DocsCompliantCount} of {student.DocsRequiredTotal} required documents compliant — click to inspect Docs");
        docsBtn.Click += async (_, _) => await OpenStudentDrawerAsync(student, tab: "documents");
        Grid.SetColumn(docsBtn, 4);
        row.Children.Add(docsBtn);

        // Col 5: Holds & Clearance (compact vertical stack when holds exist so neither badge ever clips)
        var holdsPanel = new StackPanel { Orientation = Orientation.Vertical, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        if (student.ActiveHoldsCount > 0)
        {
            holdsPanel.Children.Add(CreateStatusTag(
                $"{student.ActiveHoldsCount} Hold{(student.ActiveHoldsCount == 1 ? "" : "s")}",
                "KoDangerSoftBrush",
                "KoDangerBrush",
                HorizontalAlignment.Left));
        }
        holdsPanel.Children.Add(CreateStatusTag(
            student.IsCleared ? "Cleared" : "Pending",
            student.IsCleared ? "KoSuccessSoftBrush" : "KoWarningSoftBrush",
            student.IsCleared ? "KoSuccessBrush" : "KoWarningBrush",
            HorizontalAlignment.Left));
        Grid.SetColumn(holdsPanel, 5);
        row.Children.Add(holdsPanel);

        // Col 6: Portal Status (clickable Unlinked button -> opens Inspector directly to Portal tab!)
        UIElement portalEl;
        if (student.HasPortalAccount)
        {
            portalEl = CreateStatusTag("Linked", "KoSuccessSoftBrush", "KoSuccessBrush", HorizontalAlignment.Left);
        }
        else
        {
            var portalBtn = new Button
            {
                Height = 23,
                Padding = new Thickness(6, 0, 6, 0),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE8D7", FontSize = 9.5, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                        new TextBlock { Text = "Unlinked", FontSize = 10, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                    },
                },
            };
            ToolTipService.SetToolTip(portalBtn, "Provision or link student portal account");
            portalBtn.Click += async (_, _) => await OpenStudentDrawerAsync(student, tab: "portal");
            portalEl = portalBtn;
        }
        Grid.SetColumn((FrameworkElement)portalEl, 6);
        row.Children.Add(portalEl);

        // Col 7: Quick Inspect (Eye) + Row Overflow Actions Menu
        var actStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        var eyeBtn = new Button
        {
            Width = 24,
            Height = 26,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE7B3", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") },
        };
        ToolTipService.SetToolTip(eyeBtn, "Quick Inspect");
        eyeBtn.Click += async (_, _) => await OpenStudentDrawerAsync(student, tab: "overview");
        actStack.Children.Add(eyeBtn);
        var rowMenuBtn = BuildRowActionsButton(student);
        rowMenuBtn.Width = 24;
        actStack.Children.Add(rowMenuBtn);
        Grid.SetColumn(actStack, 7);
        row.Children.Add(actStack);

        wrapper.Child = row;
        return wrapper;
    }

    private Border BuildStudentGridCard(StudentDirectoryItemDto student, string query, FontFamily monoFont)
    {
        var card = new Border
        {
            Width = 286,
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 10, 10),
            Background = BrushOf("KoSurfaceCardBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Tag = student,
            ContextFlyout = BuildStudentContextMenu(student),
        };

        var root = new StackPanel { Spacing = 10 };

        // Top row: Avatar + Name + Menu
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = new PersonPicture { Width = 36, Height = 36, DisplayName = student.FullName };
        var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, student.FullName, query, fontSize: 13.5, baseWeight: FontWeights.SemiBold));
        titleStack.Children.Add(new TextBlock { Text = student.StudentId, FontFamily = monoFont, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
        var menuBtn = BuildRowActionsButton(student);

        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(titleStack, 1);
        Grid.SetColumn(menuBtn, 2);
        header.Children.Add(avatar);
        header.Children.Add(titleStack);
        header.Children.Add(menuBtn);
        root.Children.Add(header);

        // Program & Status Badges
        var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        badges.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, student.Program, query));
        var (sbg, sfg) = ResolveStatusTone(student.IsTrashed ? "Trashed" : student.Status);
        badges.Children.Add(CreateStatusTag(student.IsTrashed ? "Trashed" : student.Status, sbg, sfg, HorizontalAlignment.Left));
        badges.Children.Add(CreateStatusTag($"Docs {student.DocsBadgeText}", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush", HorizontalAlignment.Left));
        root.Children.Add(badges);

        // Info rows
        root.Children.Add(new TextBlock
        {
            Text = $"{student.YearLevel} · {(string.IsNullOrWhiteSpace(student.Email) ? "No email" : student.Email)}",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        // Footer: Balance + Clearance + Open button
        var footer = new Grid { ColumnSpacing = 8 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var bal = new TextBlock
        {
            Text = student.Balance > 0 ? $"{student.BalanceFormatted} due" : "Settled",
            FontFamily = monoFont,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = BrushOf(student.Balance > 0 ? "TextFillColorPrimaryBrush" : "KoSuccessBrush"),
        };
        var clearance = BuildClearanceTag(student, HorizontalAlignment.Right);

        Grid.SetColumn(bal, 0);
        Grid.SetColumn(clearance, 1);
        footer.Children.Add(bal);
        footer.Children.Add(clearance);
        root.Children.Add(footer);

        card.Child = root;
        return card;
    }

    private MenuFlyout BuildStudentContextMenu(StudentDirectoryItemDto student)
    {
        var captured = student;
        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        var populated = false;

        // Build menu items lazily on first right-click / open so rendering 40+ rows never allocates hundreds of unused MenuFlyoutItems.
        flyout.Opening += (_, _) =>
        {
            if (populated) return;
            populated = true;
            PopulateStudentContextMenu(flyout, captured);
        };

        return flyout;
    }

    private void PopulateStudentContextMenu(MenuFlyout flyout, StudentDirectoryItemDto captured)
    {
        var openProfile = SemanticIconHelper.CreateMenuItem("Open Full Profile", "\uE8A7", SemanticIconTone.Blue);
        openProfile.Click += (_, _) => NavigateToStudentDetail(captured.Id);

        var openNewTab = SemanticIconHelper.CreateMenuItem("Open in New Tab", "\uE737", SemanticIconTone.Orange);
        openNewTab.Click += (_, _) => OpenStudentInNewTab(captured.Id, captured.FullName);

        var editItem = SemanticIconHelper.CreateMenuItem("Edit Student (Full Studio)", "\uE70F", SemanticIconTone.Amber);
        editItem.IsEnabled = !captured.IsTrashed;
        editItem.Click += (_, _) => NavigateToStudentForm(captured.Id, isEdit: true);

        var docsItem = SemanticIconHelper.CreateMenuItem("Open Document Studio", "\uE8A5", SemanticIconTone.Purple);
        docsItem.IsEnabled = !captured.IsTrashed;
        docsItem.Click += (_, _) => NavigateToStudentDocuments(captured.Id);

        var copyIdItem = SemanticIconHelper.CreateMenuItem($"Copy ID ({captured.StudentId})", "\uE8C8", SemanticIconTone.Orange);
        copyIdItem.Click += (_, _) => CopyToClipboard(captured.StudentId, $"Copied Student ID {captured.StudentId}");

        flyout.Items.Add(openProfile);
        flyout.Items.Add(openNewTab);
        if (_viewMode != "split")
        {
            var inspectItem = SemanticIconHelper.CreateMenuItem("Quick Inspect Drawer", "\uE7B3", SemanticIconTone.Cyan);
            inspectItem.Click += async (_, _) => await OpenStudentDrawerAsync(captured);
            flyout.Items.Add(inspectItem);
        }
        flyout.Items.Add(editItem);
        flyout.Items.Add(docsItem);
        flyout.Items.Add(copyIdItem);
        flyout.Items.Add(new MenuFlyoutSeparator());

        if (!captured.IsTrashed)
        {
            var statusItem = SemanticIconHelper.CreateMenuItem("Change Status...", "\uE70F", SemanticIconTone.Amber);
            statusItem.Click += async (_, _) =>
            {
                await EnsureDetailLoadedForActionAsync(captured);
                MenuChangeStatus_Click(this, new RoutedEventArgs());
            };
            flyout.Items.Add(statusItem);

            var clearanceItem = SemanticIconHelper.CreateMenuItem(
                captured.IsCleared ? "Mark Term Clearance Pending" : "Mark Term Cleared",
                "\uE73E",
                captured.IsCleared ? SemanticIconTone.Amber : SemanticIconTone.Emerald);
            clearanceItem.Click += async (_, _) =>
            {
                var nextCleared = !captured.IsCleared;
                var res = await _studentService.ManageClearanceAsync(captured.Id, nextCleared, nextCleared ? "Cleared via Desktop" : "Marked pending via Desktop");
                ShowPageActionResult(res);
                if (res.IsSuccess) await LoadStudentsAsync(captured.Id, isSoftRefresh: true, bypassCache: true);
            };
            flyout.Items.Add(clearanceItem);

            var holdItem = SemanticIconHelper.CreateMenuItem("Place Hold...", "\uE72E", SemanticIconTone.Amber);
            holdItem.Click += async (_, _) =>
            {
                await EnsureDetailLoadedForActionAsync(captured);
                MenuPlaceHold_Click(this, new RoutedEventArgs());
            };
            flyout.Items.Add(holdItem);

            var printSub = new MenuFlyoutSubItem
            {
                Text = "Print Official Document",
                Icon = SemanticIconHelper.CreateIcon("\uE749", SemanticIconTone.Amber, 13),
            };
            var soaItem = SemanticIconHelper.CreateMenuItem("Statement of Account (SOA)", "\uE8C7", SemanticIconTone.Emerald);
            soaItem.Click += async (_, _) => { await EnsureDetailLoadedForActionAsync(captured); await PrintOfficialDocumentAsync("soa"); };
            var torItem = SemanticIconHelper.CreateMenuItem("Transcript of Records (TOR)", "\uE8A5", SemanticIconTone.Purple);
            torItem.Click += async (_, _) => { await EnsureDetailLoadedForActionAsync(captured); await PrintOfficialDocumentAsync("tor"); };
            var schedItem = SemanticIconHelper.CreateMenuItem("Study Schedule", "\uE787", SemanticIconTone.Cyan);
            schedItem.Click += async (_, _) => { await EnsureDetailLoadedForActionAsync(captured); await PrintOfficialDocumentAsync("schedule"); };
            printSub.Items.Add(soaItem);
            printSub.Items.Add(torItem);
            printSub.Items.Add(schedItem);
            flyout.Items.Add(printSub);

            flyout.Items.Add(new MenuFlyoutSeparator());
        }

        if (captured.IsTrashed)
        {
            var restoreItem = SemanticIconHelper.CreateMenuItem("Restore Student", "\uE777", SemanticIconTone.Emerald);
            restoreItem.Click += async (_, _) =>
            {
                var res = await _studentService.RestoreStudentAsync(captured.Id);
                ShowPageActionResult(res);
                if (res.IsSuccess) await LoadStudentsAsync(bypassCache: true);
            };
            flyout.Items.Add(restoreItem);
        }
        else
        {
            var trashItem = SemanticIconHelper.CreateMenuItem("Move to Trash", "\uE74D", SemanticIconTone.Rose);
            trashItem.Click += async (_, _) => await ConfirmAndTrashStudentAsync(captured.Id, captured.FullName);
            flyout.Items.Add(trashItem);
        }

        var forceDelItem = SemanticIconHelper.CreateMenuItem("Force Delete Permanently...", "\uE945", SemanticIconTone.Rose);
        forceDelItem.Click += async (_, _) => await ConfirmAndForceDeleteStudentAsync(captured.Id, captured.FullName);
        flyout.Items.Add(forceDelItem);
    }

    private Button BuildRowActionsButton(StudentDirectoryItemDto student)
    {
        var btn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Flyout = BuildStudentContextMenu(student),
            Content = SemanticIconHelper.CreateIcon("\uE712", SemanticIconTone.Blue, 13),
        };
        ToolTipService.SetToolTip(btn, "Student actions");
        return btn;
    }

    private Border BuildClearanceTag(StudentDirectoryItemDto student, HorizontalAlignment align)
    {
        if (student.ActiveHoldsCount > 0)
        {
            return CreateStatusTag($"{student.ActiveHoldsCount} hold{(student.ActiveHoldsCount == 1 ? "" : "s")}", "KoDangerSoftBrush", "KoDangerBrush", align);
        }
        if (!student.IsCleared)
        {
            return CreateStatusTag("Not Cleared", "KoWarningSoftBrush", "KoWarningBrush", align);
        }
        return CreateStatusTag("Cleared", "KoSuccessSoftBrush", "KoSuccessBrush", align);
    }

    private static (string BgKey, string FgKey) ResolveStatusTone(string statusLabel) => statusLabel.ToLowerInvariant() switch
    {
        "enrolled" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
        "graduated" => ("KoInfoSoftBrush", "KoInfoBrush"),
        "dropped" or "dropped out" or "withdrawn" or "trashed" => ("KoDangerSoftBrush", "KoDangerBrush"),
        "on leave" or "on_leave" or "applicant" => ("KoWarningSoftBrush", "KoWarningBrush"),
        _ => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
    };

    private Border CreateStatusTag(string text, string bgResourceKey, string fgResourceKey, HorizontalAlignment align) =>
        new()
        {
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 2, 7, 3),
            Background = BrushOf(bgResourceKey),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(fgResourceKey),
            },
        };

    // ========================================================================
    // Navigation Helpers
    // ========================================================================

    private void NavigateToStudentDetail(string studentId, string? initialTab = null)
    {
        var queueIds = _students.Select(s => s.Id).ToList();
        Frame?.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(studentId, queueIds, initialTab));
    }

    private void OpenStudentInNewTab(string studentId, string fullName)
    {
        var queueIds = _students.Select(s => s.Id).ToList();
        if (App.MainWindowInstance is not null)
        {
            App.MainWindowInstance.OpenPageInTab(
                "students",
                typeof(StudentDetailPage),
                new StudentDetailNavArgs(studentId, queueIds),
                string.IsNullOrWhiteSpace(fullName) ? "Student Profile" : fullName,
                "\uE77B");
        }
        else
        {
            NavigateToStudentDetail(studentId);
        }
    }

    private void NavigateToStudentForm(string? studentId = null, bool isEdit = false)
    {
        Frame?.Navigate(typeof(StudentFormPage), new StudentFormNavArgs(studentId, isEdit));
    }

    private void NavigateToStudentDocuments(string studentId)
    {
        Frame?.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs(studentId));
    }

    private void DocumentsHubButton_Click(object sender, RoutedEventArgs e) => Frame?.Navigate(typeof(StudentDocumentsHubPage));

    private void DuplicatesButton_Click(object sender, RoutedEventArgs e) => Frame?.Navigate(typeof(StudentDuplicatesPage));

    private void BatchIntakeButton_Click(object sender, RoutedEventArgs e) => Frame?.Navigate(typeof(StudentBatchIntakePage));

    private void FullIntakeButton_Click(object sender, RoutedEventArgs e) => NavigateToStudentForm(null, isEdit: false);

    // ========================================================================
    // Inspector Drawer (4 Tabs: Overview + Inline Edit, Docs, Holds, Portal)
    // ========================================================================

    private async void StudentsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            return;
        }

        if (e.ClickedItem is FrameworkElement fe && fe.Tag is StudentDirectoryItemDto summary)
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

    private async Task OpenStudentDrawerAsync(StudentDirectoryItemDto summary, string? tab = null)
    {
        _selectedStudentId = summary.Id;
        if (!string.IsNullOrWhiteSpace(tab))
        {
            _activeInspectorTab = tab;
            var matchItem = InspectorSelectorBar.Items.OfType<SelectorBarItem>()
                .FirstOrDefault(i => string.Equals(i.Tag?.ToString(), tab, StringComparison.OrdinalIgnoreCase));
            if (matchItem is not null)
            {
                InspectorSelectorBar.SelectedItem = matchItem;
            }
            ApplyActiveInspectorTab();
        }
        InspectorSplitView.IsPaneOpen = true;
        UpdateDrawerStepperButtons();
        await LoadSelectedStudentDetailAsync(summary);
    }

    private async Task StepInspectorAsync(int delta)
    {
        var idx = _students.FindIndex(s => s.Id == _selectedStudentId);
        var next = idx + delta;
        if (next >= 0 && next < _students.Count)
        {
            StudentsListView.SelectedIndex = next;
            await OpenStudentDrawerAsync(_students[next]);
        }
    }

    private void UpdateDrawerStepperButtons()
    {
        var idx = _students.FindIndex(s => s.Id == _selectedStudentId);
        PrevStudentButton.IsEnabled = idx > 0;
        NextStudentButton.IsEnabled = idx >= 0 && idx < _students.Count - 1;
    }

    private async void PrevStudentButton_Click(object sender, RoutedEventArgs e) => await StepInspectorAsync(-1);

    private async void NextStudentButton_Click(object sender, RoutedEventArgs e) => await StepInspectorAsync(+1);

    private void CloseDrawerButton_Click(object sender, RoutedEventArgs e) => InspectorSplitView.IsPaneOpen = false;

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
        TabDocumentsPanel.Visibility = _activeInspectorTab == "documents" ? Visibility.Visible : Visibility.Collapsed;
        TabHoldsPanel.Visibility = _activeInspectorTab == "holds" ? Visibility.Visible : Visibility.Collapsed;
        TabPortalPanel.Visibility = _activeInspectorTab == "portal" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadSelectedStudentDetailAsync(StudentDirectoryItemDto summary, bool bypassCache = false, bool deferMs = false)
    {
        DetailAvatar.DisplayName = summary.FullName;
        DetailNameText.Text = summary.FullName;
        DetailProgramText.Text = $"{summary.StudentId} · {summary.Program} · {summary.YearLevel}";

        var isTrashed = summary.IsTrashed || _activeTriage == "trashed";
        MenuArchiveItem.Visibility = isTrashed ? Visibility.Collapsed : Visibility.Visible;
        MenuRestoreItem.Visibility = isTrashed ? Visibility.Visible : Visibility.Collapsed;
        DrawerFullEditButton.IsEnabled = !isTrashed;
        DrawerDocStudioButton.IsEnabled = !isTrashed;
        DrawerEnrollStudentButton.IsEnabled = !isTrashed;

        _detailFetchCts?.Cancel();
        _detailFetchCts = new CancellationTokenSource();
        var ct = _detailFetchCts.Token;

        // Instant 0ms render when this student's detail is already in our 60s memory cache!
        var needChecklist = _viewMode == "split" && string.Equals(_activeMasterTab, "checklist", StringComparison.OrdinalIgnoreCase);
        if (!bypassCache && _studentService.TryGetCachedStudentDetail(summary.Id, out var cachedDetail, allowLightweight: !needChecklist) && cachedDetail is not null)
        {
            _selectedDetail = cachedDetail;
            if (_viewMode == "split")
            {
                RenderMasterDossier(cachedDetail);
            }
            else if (InspectorSplitView.IsPaneOpen)
            {
                RenderDetailInspector(cachedDetail);
            }
            return;
        }

        if (deferMs)
        {
            try
            {
                await Task.Delay(160, ct);
            }
            catch (TaskCanceledException)
            {
                return;
            }
        }

        if (needChecklist)
        {
            MasterChecklistLoadingBar.Visibility = Visibility.Visible;
        }

        var res = await _studentService.GetStudentDetailAsync(
            summary.Id,
            ct: ct,
            bypassCache: bypassCache,
            hydrateChecklist: needChecklist,
            hydrateSchedule: false);
        if (ct.IsCancellationRequested || _selectedStudentId != summary.Id)
        {
            return;
        }

        MasterChecklistLoadingBar.Visibility = Visibility.Collapsed;

        if (res.IsSuccess && res.Data is not null)
        {
            _selectedDetail = res.Data;
            if (_viewMode == "split")
            {
                RenderMasterDossier(res.Data);
            }
            else if (InspectorSplitView.IsPaneOpen)
            {
                RenderDetailInspector(res.Data);
            }
        }
        else
        {
            if (_viewMode == "split")
            {
                RenderMasterSummaryOnly(summary);
            }
            else if (InspectorSplitView.IsPaneOpen)
            {
                RenderSummaryOnlyInspector(summary);
            }
        }
    }

    // ========================================================================
    // Master-Detail Live Student Dossier Engine (Milestone 2 Native Hub)
    // ========================================================================

    private async Task EnsureDetailLoadedForActionAsync(StudentDirectoryItemDto summary)
    {
        if (string.Equals(_selectedStudentId, summary.Id, StringComparison.OrdinalIgnoreCase) && _selectedDetail is not null)
        {
            return;
        }

        _selectedStudentId = summary.Id;
        await LoadSelectedStudentDetailAsync(summary);
    }

    private async Task SelectMasterStudentAsync(StudentDirectoryItemDto summary, string? tab = null, bool deferDetailFetch = false, bool bypassDetailCache = false)
    {
        var previousId = _selectedStudentId;
        var changed = !string.Equals(previousId, summary.Id, StringComparison.OrdinalIgnoreCase);
        _selectedStudentId = summary.Id;
        if (!string.IsNullOrWhiteSpace(tab))
        {
            _activeMasterTab = tab;
        }

        MasterDossierEmptyPanel.Visibility = Visibility.Collapsed;
        MasterDossierContentGrid.Visibility = Visibility.Visible;
        if (changed)
        {
            _selectedDetail = null;
            _masterChecklistSelectedYear = null;
            _checklistHydrateCts?.Cancel();
            MasterActionInfoBar.IsOpen = false;
            MasterQuickSaveButton.IsEnabled = false;
        }

        if (changed)
        {
            UpdateMasterRosterSelectionVisuals(previousId, summary.Id);
            var idx = _students.FindIndex(s => string.Equals(s.Id, summary.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && MasterRosterListView.SelectedIndex != idx)
            {
                _suppressMasterRosterSelection = true;
                MasterRosterListView.SelectedIndex = idx;
                _suppressMasterRosterSelection = false;
            }
        }
        BuildMasterTabStrip();
        ApplyActiveMasterTab();
        RenderMasterSummaryOnly(summary);
        await LoadSelectedStudentDetailAsync(summary, bypassCache: bypassDetailCache, deferMs: deferDetailFetch);
    }

    private async Task StepMasterRosterAsync(int delta)
    {
        if (_students.Count == 0) return;
        var idx = _students.FindIndex(s => s.Id == _selectedStudentId);
        var next = idx < 0 ? 0 : Math.Clamp(idx + delta, 0, _students.Count - 1);
        if (next != idx)
        {
            await SelectMasterStudentAsync(_students[next]);
            if (next >= 0 && next < MasterRosterListView.Items.Count)
            {
                MasterRosterListView.ScrollIntoView(MasterRosterListView.Items[next]);
            }
        }
    }

    private async void MasterRosterListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressMasterRosterSelection)
        {
            return;
        }

        if (MasterRosterListView.SelectedItem is FrameworkElement fe && fe.Tag is StudentDirectoryItemDto student)
        {
            await SelectMasterStudentAsync(student);
        }
    }

    private void BuildMasterTabStrip()
    {
        MasterTabStrip.Children.Clear();
        var dossier = _selectedDetail?.Dossier;
        var docsLabel = dossier is not null && dossier.Summary.RequiredTotal > 0
            ? $"Docs ({dossier.Summary.CompliantCount}/{dossier.Summary.RequiredTotal})"
            : "Docs";
        var holdsCount = _selectedDetail?.ActiveHolds?.Count ?? 0;
        var holdsLabel = holdsCount > 0 ? $"Holds ({holdsCount})" : "Holds";

        var checklistCount = _selectedDetail?.Checklist is { Count: > 0 } chk
            ? chk.SelectMany(y => y.Semesters).Sum(s => s.Subjects.Count)
            : 0;
        var checklistLabel = checklistCount > 0 ? $"Checklist ({checklistCount})" : "Checklist";

        var tabs = new (string Key, string Label, string Glyph, SemanticIconTone Tone)[]
        {
            ("summary", "Summary", "\uE80F", SemanticIconTone.Blue),
            ("checklist", checklistLabel, "\uE73A", SemanticIconTone.Cyan),
            ("documents", docsLabel, "\uE8A5", SemanticIconTone.Purple),
            ("holds", holdsLabel, "\uE72E", SemanticIconTone.Amber),
            ("portal", "Portal", "\uE774", SemanticIconTone.Teal),
            ("tuition", "Tuition", "\uE8C7", SemanticIconTone.Emerald),
            ("profile", "Profile", "\uE77B", SemanticIconTone.Indigo),
        };

        foreach (var (key, label, glyph, tone) in tabs)
        {
            var captured = key;
            var active = string.Equals(_activeMasterTab, key, StringComparison.OrdinalIgnoreCase);

            var content = new StackPanel { Spacing = 0 };
            var labelRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(10, 9, 10, 8),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var tabForeground = BrushOf(active ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
            labelRow.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontSize = 11.5,
                Foreground = active ? BrushOf("KoBrandAccentTextBrush") : BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            labelRow.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = tabForeground,
            });
            content.Children.Add(labelRow);
            content.Children.Add(new Border
            {
                Height = 2.5,
                CornerRadius = new CornerRadius(1.5),
                Background = active ? BrushOf("KoBrandAccentBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            });

            var btn = new Button
            {
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(4),
                Content = content,
            };
            btn.Click += (_, _) =>
            {
                _activeMasterTab = captured;
                BuildMasterTabStrip();
                ApplyActiveMasterTab();
            };

            MasterTabStrip.Children.Add(btn);
        }
    }

    private void ApplyActiveMasterTab()
    {
        MasterTabSummaryPanel.Visibility = _activeMasterTab == "summary" ? Visibility.Visible : Visibility.Collapsed;
        MasterTabChecklistPanel.Visibility = _activeMasterTab == "checklist" ? Visibility.Visible : Visibility.Collapsed;
        MasterTabDocumentsPanel.Visibility = _activeMasterTab == "documents" ? Visibility.Visible : Visibility.Collapsed;
        MasterTabHoldsPanel.Visibility = _activeMasterTab == "holds" ? Visibility.Visible : Visibility.Collapsed;
        MasterTabPortalPanel.Visibility = _activeMasterTab == "portal" ? Visibility.Visible : Visibility.Collapsed;
        MasterTabTuitionPanel.Visibility = _activeMasterTab == "tuition" ? Visibility.Visible : Visibility.Collapsed;
        MasterTabProfilePanel.Visibility = _activeMasterTab == "profile" ? Visibility.Visible : Visibility.Collapsed;
        MasterDossierScrollViewer.ChangeView(null, 0, null, disableAnimation: true);

        if (_activeMasterTab == "checklist")
        {
            _ = EnsureMasterChecklistHydratedAsync();
        }
    }

    private void MasterKpiDocs_Click(object sender, RoutedEventArgs e)
    {
        _activeMasterTab = "documents";
        BuildMasterTabStrip();
        ApplyActiveMasterTab();
    }

    private void MasterKpiTuition_Click(object sender, RoutedEventArgs e)
    {
        _activeMasterTab = "tuition";
        BuildMasterTabStrip();
        ApplyActiveMasterTab();
    }

    private void MasterKpiProfile_Click(object sender, RoutedEventArgs e)
    {
        _activeMasterTab = "profile";
        BuildMasterTabStrip();
        ApplyActiveMasterTab();
    }

    private bool _masterBentoCompactMode;

    private void MasterSummaryBentoGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var shouldCompact = e.NewSize.Width > 0 && e.NewSize.Width < 740;
        if (shouldCompact == _masterBentoCompactMode)
        {
            return;
        }

        _masterBentoCompactMode = shouldCompact;
        if (shouldCompact)
        {
            MasterBentoRightCol.Width = new GridLength(0);
            Grid.SetRow(MasterSummarySideRail, 1);
            Grid.SetColumn(MasterSummarySideRail, 0);
        }
        else
        {
            MasterBentoRightCol.Width = new GridLength(312);
            Grid.SetRow(MasterSummarySideRail, 0);
            Grid.SetColumn(MasterSummarySideRail, 1);
        }
    }

    private void RenderMasterSummaryOnly(StudentDirectoryItemDto s)
    {
        MasterDetailAvatar.DisplayName = s.FullName;
        MasterDetailNameText.Text = s.FullName;
        MasterDetailIdPillText.Text = s.StudentId;
        MasterDetailMetaText.Text = $"{s.Program} · {s.YearLevel}";

        var statusLabel = s.IsTrashed ? "Trashed" : s.Status;
        var (sbg, sfg) = ResolveStatusTone(statusLabel);
        MasterDetailStatusBadge.Background = BrushOf(sbg);
        MasterDetailStatusText.Foreground = BrushOf(sfg);
        MasterDetailStatusText.Text = statusLabel;

        ApplyMasterClearanceVisual(s.IsCleared && s.ActiveHoldsCount == 0, s.ActiveHoldsCount);

        var isTrashed = s.IsTrashed || _activeTriage == "trashed";
        MasterMenuArchiveItem.Visibility = isTrashed ? Visibility.Collapsed : Visibility.Visible;
        MasterMenuRestoreItem.Visibility = isTrashed ? Visibility.Visible : Visibility.Collapsed;
        MasterEditButton.IsEnabled = !isTrashed;
        MasterQuickCollectBtn.IsEnabled = !isTrashed;
        MasterQuickDocStudioBtn.IsEnabled = !isTrashed;
        MasterQuickEnrollBtn.IsEnabled = !isTrashed;
        MasterQuickPlaceHoldBtn.IsEnabled = !isTrashed;

        // KPI 1: Documents
        ApplyDocsKpi(s.DocsCompliantCount, s.DocsRequiredTotal, s.DocsPendingReviewCount);

        // KPI 2: Balance
        ApplyBalanceKpi(s.Balance, s.PaidPercent, isTrashed);

        // KPI 3: Profile Readiness
        ApplyProfileKpi(s.ProfileCompletionPercent, null, hasScore: true);

        // Sync Standing & Clearance immediately (prevents blank ComboBoxes while detail loads)
        SyncMasterQuickEditSelection(s.StatusKey, s.Status, s.AcademicYear, s.YearLevel, isTrashed);

        _suppressMasterClearanceToggle = true;
        MasterClearanceToggle.IsOn = s.IsCleared;
        MasterClearanceToggle.IsEnabled = !isTrashed;
        _suppressMasterClearanceToggle = false;
        MasterClearanceHintText.Text = s.IsCleared
            ? (s.ActiveHoldsCount > 0 ? $"{s.ActiveHoldsCount} hold(s) restrict actions" : "Cleared for enrollment & grades")
            : "Pending — blocked from grade release";

        // Contextual Needs Attention (summary-level blockers)
        RenderMasterNeedsAttention(
            holdsCount: s.ActiveHoldsCount,
            docsRequired: s.DocsRequiredTotal,
            docsCompliant: s.DocsCompliantCount,
            docsPendingReview: s.DocsPendingReviewCount,
            isCleared: s.IsCleared,
            balance: s.Balance,
            hasPortal: true,
            isTrashed: isTrashed);

        // Study Load placeholder while detail hydrates
        MasterOpenEnrollmentLinkBtn.Visibility = Visibility.Collapsed;
        MasterQuickEnrollLabel.Text = "Enroll in Subjects";
        MasterTermStageText.Text = statusLabel;
        MasterTermStageBadge.Background = BrushOf(sbg);
        MasterTermStageText.Foreground = BrushOf(sfg);
        MasterTermSubtitleText.Text = $"{_session.ActiveTermDisplay} · Loading enrolled classes...";
        MasterStudyLoadListPanel.Children.Clear();
        MasterStudyLoadListPanel.Children.Add(CreateMutedLabel("Loading current term study load..."));

        // Placement & Contact
        MasterPlacementCodeText.Text = Fallback(s.Program);
        MasterPlacementTitleText.Text = Fallback(s.ProgramTitle);
        MasterEmailText.Text = Fallback(s.Email);
        MasterCopyEmailBtn.Visibility = string.IsNullOrWhiteSpace(s.Email) ? Visibility.Collapsed : Visibility.Visible;
        MasterPhoneText.Text = Fallback(s.Phone);
        MasterCopyPhoneBtn.Visibility = string.IsNullOrWhiteSpace(s.Phone) ? Visibility.Collapsed : Visibility.Visible;
        MasterCategoryLrnText.Text = JoinNonEmpty(" · ", s.StudentType, string.IsNullOrWhiteSpace(s.Lrn) ? null : $"LRN {s.Lrn}");
        ApplyScholarshipDisplay(s.ScholarshipType, null);

        MasterPortalMiniBadge.Background = BrushOf("KoSurfaceSubtleBrush");
        MasterPortalMiniText.Foreground = BrushOf("TextFillColorSecondaryBrush");
        MasterPortalMiniText.Text = "Checking portal...";
        MasterEmergencyMiniText.Text = "—";
        MasterLastPaymentText.Text = "—";
        MasterQuickHoldLabel.Text = s.ActiveHoldsCount > 0 ? $"Manage Holds ({s.ActiveHoldsCount})" : "Place Administrative Hold";
    }

    private void RenderMasterDossier(StudentDetailDto d)
    {
        MasterDetailAvatar.DisplayName = d.FullName;
        MasterDetailNameText.Text = d.FullName;
        MasterDetailIdPillText.Text = d.StudentId;
        MasterDetailMetaText.Text = $"{d.Program} · {d.YearLevel}";

        var statusLabel = d.IsTrashed ? "Trashed" : d.Status;
        var (sbg, sfg) = ResolveStatusTone(statusLabel);
        MasterDetailStatusBadge.Background = BrushOf(sbg);
        MasterDetailStatusText.Foreground = BrushOf(sfg);
        MasterDetailStatusText.Text = statusLabel;

        var holdsCount = d.ActiveHolds?.Count ?? 0;
        ApplyMasterClearanceVisual(d.IsCleared && holdsCount == 0, holdsCount);

        var isTrashed = d.IsTrashed || _activeTriage == "trashed";
        MasterMenuArchiveItem.Visibility = isTrashed ? Visibility.Collapsed : Visibility.Visible;
        MasterMenuRestoreItem.Visibility = isTrashed ? Visibility.Visible : Visibility.Collapsed;
        MasterEditButton.IsEnabled = !isTrashed;
        MasterQuickCollectBtn.IsEnabled = !isTrashed;
        MasterQuickDocStudioBtn.IsEnabled = !isTrashed;
        MasterQuickEnrollBtn.IsEnabled = !isTrashed;
        MasterQuickPlaceHoldBtn.IsEnabled = !isTrashed;

        BuildMasterTabStrip();

        // KPI 1: Documents
        var dossier = d.Dossier;
        var reqTotal = dossier?.Summary.RequiredTotal ?? 0;
        var compliant = dossier?.Summary.CompliantCount ?? 0;
        var pendingReview = dossier?.Summary.PendingReviewCount ?? 0;
        ApplyDocsKpi(compliant, reqTotal, pendingReview);

        // KPI 2: Term Balance
        ApplyBalanceKpi(d.Balance, d.OverallTuition > 0 ? d.CollectionPercent : 100, isTrashed);

        // KPI 3: Profile Readiness (with real missing-field preview)
        ApplyProfileKpi(
            d.ProfileCompletion?.Percentage ?? 0,
            d.ProfileCompletion?.MissingFields,
            hasScore: d.ProfileCompletion is not null);

        // Guided Quick Edit Rail (race-safe)
        SyncMasterQuickEditSelection(d.StatusKey, d.Status, d.AcademicYear, d.YearLevel, isTrashed);

        // Guided Term Clearance Row
        _suppressMasterClearanceToggle = true;
        MasterClearanceToggle.IsOn = d.IsCleared;
        MasterClearanceToggle.IsEnabled = !isTrashed;
        _suppressMasterClearanceToggle = false;
        MasterClearanceHintText.Text = d.IsCleared
            ? (holdsCount > 0 ? $"{holdsCount} active hold(s) restrict actions." : "Cleared for enrollment & grade release.")
            : "Pending — blocked from grade release.";

        // Contextual Needs-Attention Strip
        RenderMasterNeedsAttention(
            holdsCount: holdsCount,
            docsRequired: reqTotal,
            docsCompliant: compliant,
            docsPendingReview: pendingReview,
            isCleared: d.IsCleared,
            balance: d.Balance,
            hasPortal: d.LinkedUser is not null,
            isTrashed: isTrashed);

        // Current Term & Study Load Bento Card
        RenderMasterStudyLoad(d, isTrashed);

        // Placement, Contact, Portal & Last Payment Snapshot
        MasterPlacementCodeText.Text = Fallback(d.Program);
        MasterPlacementTitleText.Text = Fallback(d.ProgramTitle);
        MasterEmailText.Text = Fallback(d.Email);
        MasterCopyEmailBtn.Visibility = string.IsNullOrWhiteSpace(d.Email) ? Visibility.Collapsed : Visibility.Visible;
        MasterPhoneText.Text = Fallback(d.Phone);
        MasterCopyPhoneBtn.Visibility = string.IsNullOrWhiteSpace(d.Phone) ? Visibility.Collapsed : Visibility.Visible;
        MasterCategoryLrnText.Text = JoinNonEmpty(" · ", d.StudentTypeLabel, string.IsNullOrWhiteSpace(d.Lrn) ? null : $"LRN {d.Lrn}");
        ApplyScholarshipDisplay(d.ScholarshipType, d.ScholarshipDetails);

        // Portal Mini Badge + Emergency + Last Payment
        if (d.LinkedUser is not null)
        {
            MasterPortalMiniBadge.Background = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerSoftBrush" : "KoSuccessSoftBrush");
            MasterPortalMiniText.Foreground = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerBrush" : "KoSuccessBrush");
            MasterPortalMiniText.Text = d.LinkedUser.IsSuspended ? "Portal Suspended" : "Portal Linked";
        }
        else
        {
            MasterPortalMiniBadge.Background = BrushOf("KoSurfaceSubtleBrush");
            MasterPortalMiniText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            MasterPortalMiniText.Text = "No Portal";
        }

        var emergencySummary = JoinNonEmpty(" · ", d.EmergencyContactName, d.EmergencyContactPhone);
        MasterEmergencyMiniText.Text = emergencySummary == "—" ? "No emergency contact" : $"ICE: {emergencySummary}";

        var latestPayment = d.RecentPayments is { Count: > 0 } ? d.RecentPayments[0] : null;
        MasterLastPaymentText.Text = latestPayment is not null
            ? $"₱{latestPayment.Amount:N2} · {latestPayment.PaymentMethod} ({latestPayment.ReceiptNumber})"
            : "No recorded payments yet";

        // Workflow Rail dynamic labels & hints
        MasterQuickHoldLabel.Text = holdsCount > 0 ? $"Manage Holds ({holdsCount})" : "Place Administrative Hold";

        // Tab 2: Checklist (render immediately if hydrated, or hydrate on demand when active)
        if (_activeMasterTab == "checklist")
        {
            if (d.Checklist is { Count: > 0 })
            {
                RenderMasterChecklistTab(d);
            }
            else if (!_isHydratingMasterChecklist)
            {
                _ = EnsureMasterChecklistHydratedAsync();
            }
        }
        else if (d.Checklist is { Count: > 0 })
        {
            RenderMasterChecklistTab(d);
        }

        // Tab 3: Documents
        RenderDocumentsInto(d, MasterDocsReadinessText, MasterDocsProgressBar, MasterDocumentsListPanel);

        // Tab 3: Holds
        RenderHoldsInto(d.Id, d.ActiveHolds ?? [], MasterHoldsListPanel);

        // Tab 4: Portal
        if (d.LinkedUser is not null)
        {
            MasterPortalBadgeBorder.Background = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerSoftBrush" : "KoSuccessSoftBrush");
            MasterPortalBadgeText.Foreground = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerBrush" : "KoSuccessBrush");
            MasterPortalBadgeText.Text = d.LinkedUser.IsSuspended ? "Suspended" : "Linked";
            MasterPortalStatusText.Text = $"UID #{d.LinkedUser.Id} · {d.LinkedUser.Email}";
            MasterProvisionPortalButton.Content = "Resync & Send Reset Link";
            MasterProvisionPortalButton.IsEnabled = !isTrashed;
        }
        else
        {
            MasterPortalBadgeBorder.Background = BrushOf("KoSurfaceSubtleBrush");
            MasterPortalBadgeText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            MasterPortalBadgeText.Text = "Not Provisioned";
            MasterPortalStatusText.Text = string.IsNullOrWhiteSpace(d.Email)
                ? "Add an email address to this student before provisioning a portal login."
                : $"Ready to create student portal login for {d.Email}.";
            MasterProvisionPortalButton.Content = "Provision Portal Account";
            MasterProvisionPortalButton.IsEnabled = !isTrashed && !string.IsNullOrWhiteSpace(d.Email);
        }

        // Tab 5: Tuition
        MasterTuitionBar.Value = d.OverallTuition > 0 ? d.CollectionPercent : 100;
        MasterTuitionPercentText.Text = d.OverallTuition > 0 ? $"{d.CollectionPercent}% collected this term" : "No assessed tuition";
        MasterTotalTuitionText.Text = $"₱{d.OverallTuition:N2}";
        MasterPaidText.Text = $"₱{d.TotalPaid:N2}";
        MasterBalanceText.Text = d.Balance > 0 ? $"₱{d.Balance:N2}" : "₱0.00";
        RenderMasterRecentPayments(d.RecentPayments ?? []);

        // Tab 6: Profile
        RenderMasterProfileSnapshot(d);
    }

    private void ApplyDocsKpi(int compliant, int requiredTotal, int pendingReview)
    {
        if (requiredTotal > 0)
        {
            var pct = (int)Math.Round(compliant * 100.0 / requiredTotal);
            MasterKpiDocsValue.Text = $"{compliant} / {requiredTotal}";
            MasterKpiDocsBar.Value = Math.Clamp(pct, 0, 100);
            MasterKpiDocsSub.Text = pendingReview > 0
                ? $"{pendingReview} pending review"
                : compliant >= requiredTotal
                    ? "All verified"
                    : $"{requiredTotal - compliant} missing";

            var toneKey = compliant >= requiredTotal
                ? "KoSuccessBrush"
                : compliant == 0 && pendingReview == 0
                    ? "KoDangerBrush"
                    : "KoWarningBrush";
            MasterKpiDocsBar.Foreground = BrushOf(toneKey);
            MasterKpiDocsValue.Foreground = BrushOf(compliant >= requiredTotal ? "KoSuccessBrush" : "TextFillColorPrimaryBrush");
            MasterKpiDocsCue.Text = compliant >= requiredTotal ? "Verified" : (pendingReview > 0 ? "Review ›" : "Upload ›");
            MasterKpiDocsCue.Foreground = BrushOf(compliant >= requiredTotal ? "KoSuccessBrush" : "KoBrandAccentTextBrush");
            MasterQuickDocHint.Text = compliant >= requiredTotal ? "Complete" : $"{compliant}/{requiredTotal}";
        }
        else
        {
            MasterKpiDocsValue.Text = "—";
            MasterKpiDocsValue.Foreground = BrushOf("TextFillColorPrimaryBrush");
            MasterKpiDocsBar.Value = 100;
            MasterKpiDocsBar.Foreground = BrushOf("KoHairlineBorderBrush");
            MasterKpiDocsSub.Text = "No required slots";
            MasterKpiDocsCue.Text = "View ›";
            MasterKpiDocsCue.Foreground = BrushOf("TextFillColorSecondaryBrush");
            MasterQuickDocHint.Text = string.Empty;
        }
    }

    private void ApplyBalanceKpi(double balance, double paidPercent, bool isTrashed)
    {
        var hasBalance = balance > 0.005;
        MasterKpiBalanceValue.Text = hasBalance ? $"₱{balance:N2}" : "₱0.00";
        MasterKpiBalanceValue.Foreground = BrushOf(hasBalance ? "TextFillColorPrimaryBrush" : "KoSuccessBrush");
        MasterKpiBalanceSub.Text = hasBalance ? $"{Math.Clamp((int)Math.Round(paidPercent), 0, 100)}% collected" : "Fully settled";
        MasterKpiBalanceBar.Value = hasBalance ? Math.Clamp(paidPercent, 0, 100) : 100;
        MasterKpiBalanceBar.Foreground = BrushOf(hasBalance ? "KoWarningBrush" : "KoSuccessBrush");
        MasterKpiCollectChipBtn.Visibility = hasBalance && !isTrashed ? Visibility.Visible : Visibility.Collapsed;
        MasterQuickCollectHint.Text = hasBalance ? $"₱{balance:N0}" : "Settled";
        MasterQuickCollectHint.Foreground = BrushOf(hasBalance ? "KoWarningBrush" : "KoSuccessBrush");
    }

    private void ApplyProfileKpi(int pct, List<string>? missingFields, bool hasScore)
    {
        if (!hasScore)
        {
            MasterKpiProfileValue.Text = "—";
            MasterKpiProfileBar.Value = 0;
            MasterKpiProfileSub.Text = "Completeness score";
            return;
        }

        MasterKpiProfileValue.Text = $"{pct}%";
        MasterKpiProfileBar.Value = Math.Clamp(pct, 0, 100);
        var toneKey = pct >= 85 ? "KoSuccessBrush" : (pct >= 55 ? "KoWarningBrush" : "KoDangerBrush");
        MasterKpiProfileBar.Foreground = BrushOf(toneKey);

        if (pct >= 85 || missingFields is null || missingFields.Count == 0)
        {
            MasterKpiProfileSub.Text = pct >= 85 ? "Complete profile" : "Inspect profile fields";
        }
        else
        {
            var topMissing = missingFields.Take(2).Select(FormatFieldLabel).ToList();
            var suffix = missingFields.Count > 2 ? $" +{missingFields.Count - 2}" : string.Empty;
            MasterKpiProfileSub.Text = $"Missing: {string.Join(", ", topMissing)}{suffix}";
        }
    }

    private void ApplyScholarshipDisplay(string? scholarshipType, string? scholarshipDetails)
    {
        var raw = (scholarshipType ?? string.Empty).Trim();
        var isNone = string.IsNullOrWhiteSpace(raw)
            || raw.Equals("none", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("n/a", StringComparison.OrdinalIgnoreCase)
            || raw.Equals("na", StringComparison.OrdinalIgnoreCase)
            || raw == "-";

        if (isNone)
        {
            MasterScholarshipText.Text = "None";
            MasterScholarshipText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            return;
        }

        var formatted = FormatFieldLabel(raw);
        MasterScholarshipText.Text = string.IsNullOrWhiteSpace(scholarshipDetails)
            ? formatted
            : $"{formatted} ({scholarshipDetails.Trim()})";
        MasterScholarshipText.Foreground = BrushOf("TextFillColorPrimaryBrush");
    }

    private static string FormatFieldLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var words = raw.Replace('_', ' ').Replace('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            if (w.Equals("lrn", StringComparison.OrdinalIgnoreCase)) words[i] = "LRN";
            else if (w.Equals("pwd", StringComparison.OrdinalIgnoreCase)) words[i] = "PWD";
            else if (w.Equals("shs", StringComparison.OrdinalIgnoreCase)) words[i] = "SHS";
            else words[i] = char.ToUpperInvariant(w[0]) + (w.Length > 1 ? w[1..].ToLowerInvariant() : string.Empty);
        }
        return string.Join(' ', words);
    }

    private void RenderMasterNeedsAttention(
        int holdsCount,
        int docsRequired,
        int docsCompliant,
        int docsPendingReview,
        bool isCleared,
        double balance,
        bool hasPortal,
        bool isTrashed)
    {
        MasterNeedsAttentionList.Children.Clear();
        if (isTrashed)
        {
            MasterNeedsAttentionBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var alerts = new List<(string Glyph, string ToneKey, string Text, string ActionLabel, Action Handler)>();

        if (holdsCount > 0)
        {
            alerts.Add((
                "\uE72E",
                "KoDangerBrush",
                $"{holdsCount} active administrative hold{(holdsCount == 1 ? "" : "s")} blocking registrar actions.",
                "View Holds",
                () =>
                {
                    _activeMasterTab = "holds";
                    BuildMasterTabStrip();
                    ApplyActiveMasterTab();
                }));
        }

        if (docsRequired > 0 && docsCompliant < docsRequired)
        {
            var missing = docsRequired - docsCompliant;
            var msg = docsPendingReview > 0
                ? $"{docsPendingReview} submitted document{(docsPendingReview == 1 ? "" : "s")} awaiting verification ({docsCompliant}/{docsRequired} compliant)."
                : $"{missing} required document{(missing == 1 ? "" : "s")} still missing ({docsCompliant}/{docsRequired} compliant).";
            alerts.Add((
                "\uE8A5",
                "KoWarningBrush",
                msg,
                docsPendingReview > 0 ? "Review Docs" : "Upload Docs",
                () =>
                {
                    _activeMasterTab = "documents";
                    BuildMasterTabStrip();
                    ApplyActiveMasterTab();
                }));
        }

        if (!isCleared)
        {
            alerts.Add((
                "\uE7BA",
                "KoWarningBrush",
                "Term clearance is pending — official grade release is currently blocked.",
                "Clear Now",
                () => MasterClearanceToggle.IsOn = true));
        }

        if (balance > 0.005 && alerts.Count < 3)
        {
            alerts.Add((
                "\uE8C7",
                "KoWarningBrush",
                $"Outstanding term balance of ₱{balance:N2} remaining.",
                "Collect in POS",
                () => MasterCollectPayment_Click(MasterQuickCollectBtn, new RoutedEventArgs())));
        }

        if (!hasPortal && alerts.Count < 2)
        {
            alerts.Add((
                "\uE774",
                "KoBrandAccentTextBrush",
                "Student portal login has not been provisioned yet.",
                "Provision",
                () =>
                {
                    _activeMasterTab = "portal";
                    BuildMasterTabStrip();
                    ApplyActiveMasterTab();
                }));
        }

        if (alerts.Count == 0)
        {
            MasterNeedsAttentionBorder.Visibility = Visibility.Collapsed;
            return;
        }

        var hasDanger = holdsCount > 0;
        MasterNeedsAttentionBorder.Background = BrushOf(hasDanger ? "KoDangerSoftBrush" : "KoWarningSoftBrush");
        MasterNeedsAttentionBorder.BorderBrush = BrushOf(hasDanger ? "KoDangerBrush" : "KoWarningBrush");
        MasterNeedsAttentionBorder.Visibility = Visibility.Visible;

        foreach (var (glyph, toneKey, text, actionLabel, handler) in alerts.Take(3))
        {
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon
            {
                Glyph = glyph,
                FontSize = 12,
                Foreground = BrushOf(toneKey),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var lbl = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var btn = new Button
            {
                Height = 24,
                Padding = new Thickness(9, 0, 9, 0),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Content = actionLabel,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var capturedHandler = handler;
            btn.Click += (_, _) => capturedHandler();

            Grid.SetColumn(icon, 0);
            Grid.SetColumn(lbl, 1);
            Grid.SetColumn(btn, 2);
            row.Children.Add(icon);
            row.Children.Add(lbl);
            row.Children.Add(btn);
            MasterNeedsAttentionList.Children.Add(row);
        }
    }

    private void RenderMasterStudyLoad(StudentDetailDto d, bool isTrashed)
    {
        MasterStudyLoadListPanel.Children.Clear();
        var classes = d.EnrolledClasses ?? [];
        var hasEnrollment = !string.IsNullOrWhiteSpace(d.CurrentEnrollmentId);

        MasterOpenEnrollmentLinkBtn.Visibility = hasEnrollment ? Visibility.Visible : Visibility.Collapsed;
        MasterQuickEnrollLabel.Text = hasEnrollment ? "Open Term Enrollment" : "Enroll in Subjects";

        var termLabel = !string.IsNullOrWhiteSpace(d.CurrentSchoolYear)
            ? $"SY {d.CurrentSchoolYear} · Sem {d.CurrentSemester}"
            : _session.ActiveTermDisplay;

        var stageText = !string.IsNullOrWhiteSpace(d.CurrentEnrollmentStatus)
            ? d.CurrentEnrollmentStatus
            : (classes.Count > 0 ? "Enrolled" : "Not Enrolled");
        var (stBg, stFg) = ResolveStatusTone(stageText);
        MasterTermStageBadge.Background = BrushOf(stBg);
        MasterTermStageText.Foreground = BrushOf(stFg);
        MasterTermStageText.Text = stageText;

        if (classes.Count > 0)
        {
            var totalUnits = classes.Sum(c => c.Units);
            MasterTermSubtitleText.Text = $"{termLabel} · {classes.Count} subject{(classes.Count == 1 ? "" : "s")} · {totalUnits:0.#} unit{(totalUnits == 1 ? "" : "s")}";

            var mono = new FontFamily("Cascadia Mono, Consolas");
            foreach (var cls in classes.Take(4))
            {
                var row = new Grid
                {
                    Padding = new Thickness(9, 6, 9, 6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    CornerRadius = new CornerRadius(6),
                    ColumnSpacing = 9,
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var codeBadge = new Border
                {
                    Padding = new Thickness(6, 2, 6, 2),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf("KoBrandAccentSoftBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(cls.SubjectCode) ? "SUBJ" : cls.SubjectCode,
                        FontFamily = mono,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf("KoBrandAccentTextBrush"),
                    },
                };

                var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                titleStack.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(cls.SubjectTitle) ? cls.SubjectCode : cls.SubjectTitle,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                var meta = JoinNonEmpty(" · ",
                    string.IsNullOrWhiteSpace(cls.Section) ? null : $"Sec {cls.Section}",
                    string.IsNullOrWhiteSpace(cls.EffectiveSchedule) ? cls.FacultyName : cls.EffectiveSchedule);
                if (meta != "—")
                {
                    titleStack.Children.Add(new TextBlock
                    {
                        Text = meta,
                        FontSize = 10.5,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                var unitsTb = new TextBlock
                {
                    Text = $"{cls.Units:0.#}u",
                    FontFamily = mono,
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                };

                Grid.SetColumn(codeBadge, 0);
                Grid.SetColumn(titleStack, 1);
                Grid.SetColumn(unitsTb, 2);
                row.Children.Add(codeBadge);
                row.Children.Add(titleStack);
                row.Children.Add(unitsTb);
                MasterStudyLoadListPanel.Children.Add(row);
            }

            if (classes.Count > 4)
            {
                MasterStudyLoadListPanel.Children.Add(new TextBlock
                {
                    Text = $"+ {classes.Count - 4} more subject(s) — open Full Profile or Term Enrollment to view complete schedule.",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    Margin = new Thickness(2, 2, 0, 0),
                });
            }
        }
        else
        {
            MasterTermSubtitleText.Text = $"{termLabel} · No active subjects assigned yet";
            var emptyRow = new Grid { ColumnSpacing = 10, Padding = new Thickness(2, 4, 2, 2) };
            emptyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            emptyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var msg = new TextBlock
            {
                Text = hasEnrollment
                    ? "Enrollment record exists, but no class sections have been assigned yet."
                    : "This student is not enrolled in any subjects for the current term.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(msg, 0);
            emptyRow.Children.Add(msg);

            if (!isTrashed)
            {
                var cta = new Button
                {
                    Height = 28,
                    Padding = new Thickness(10, 0, 10, 0),
                    FontSize = 11.5,
                    Content = hasEnrollment ? "Assign Subjects" : "Enroll Now",
                    VerticalAlignment = VerticalAlignment.Center,
                };
                cta.Click += MasterQuickEnrollOrOpen_Click;
                Grid.SetColumn(cta, 1);
                emptyRow.Children.Add(cta);
            }

            MasterStudyLoadListPanel.Children.Add(emptyRow);
        }
    }

    private void MasterCopyEmailButton_Click(object sender, RoutedEventArgs e)
    {
        var email = MasterEmailText.Text;
        if (!string.IsNullOrWhiteSpace(email) && email != "—")
        {
            CopyToClipboard(email, $"Copied email {email}");
        }
    }

    private void MasterCopyPhoneButton_Click(object sender, RoutedEventArgs e)
    {
        var phone = MasterPhoneText.Text;
        if (!string.IsNullOrWhiteSpace(phone) && phone != "—")
        {
            CopyToClipboard(phone, $"Copied mobile {phone}");
        }
    }

    private void MasterCollectPayment_Click(object sender, RoutedEventArgs e)
    {
        var studentId = _selectedDetail?.StudentId
            ?? _students.FirstOrDefault(s => string.Equals(s.Id, _selectedStudentId, StringComparison.OrdinalIgnoreCase))?.StudentId;
        var balance = _selectedDetail?.Balance
            ?? _students.FirstOrDefault(s => string.Equals(s.Id, _selectedStudentId, StringComparison.OrdinalIgnoreCase))?.Balance
            ?? 0;

        App.MainWindowInstance?.NavigateToCashierPos(
            studentQuery: studentId,
            prefillAmount: balance > 0 ? balance : null);
    }

    private void MasterOpenCurrentEnrollment_Click(object sender, RoutedEventArgs e)
    {
        var enrId = _selectedDetail?.CurrentEnrollmentId;
        if (string.IsNullOrWhiteSpace(enrId))
        {
            DrawerEnrollStudent_Click(sender, e);
            return;
        }

        Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(enrId, new List<string> { enrId }));
    }

    private void MasterQuickEnrollOrOpen_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedDetail?.CurrentEnrollmentId))
        {
            MasterOpenCurrentEnrollment_Click(sender, e);
        }
        else
        {
            DrawerEnrollStudent_Click(sender, e);
        }
    }

    private void MasterQuickHoldAction_Click(object sender, RoutedEventArgs e)
    {
        var holdsCount = _selectedDetail?.ActiveHolds?.Count ?? 0;
        if (holdsCount > 0)
        {
            _activeMasterTab = "holds";
            BuildMasterTabStrip();
            ApplyActiveMasterTab();
        }
        else
        {
            MenuPlaceHold_Click(sender, e);
        }
    }

    private void ApplyMasterClearanceVisual(bool isCleared, int holdsCount)
    {
        if (holdsCount > 0)
        {
            MasterDetailClearanceBadge.Background = BrushOf("KoDangerSoftBrush");
            MasterDetailClearanceText.Foreground = BrushOf("KoDangerBrush");
            MasterDetailClearanceText.Text = $"{holdsCount} Hold{(holdsCount == 1 ? "" : "s")}";
        }
        else
        {
            MasterDetailClearanceBadge.Background = BrushOf(isCleared ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
            MasterDetailClearanceText.Foreground = BrushOf(isCleared ? "KoSuccessBrush" : "KoWarningBrush");
            MasterDetailClearanceText.Text = isCleared ? "Cleared" : "Pending";
        }
    }

    private void RenderMasterRecentPayments(List<StudentRecentPaymentDto> payments)
    {
        MasterRecentPaymentsPanel.Children.Clear();
        if (payments.Count == 0)
        {
            MasterRecentPaymentsPanel.Children.Add(CreateMutedLabel("No recorded tuition payments for this student yet."));
            return;
        }

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        foreach (var p in payments.Take(6))
        {
            var row = new Grid
            {
                Padding = new Thickness(10, 7, 10, 7),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                CornerRadius = new CornerRadius(6),
                ColumnSpacing = 10,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1 };
            left.Children.Add(new TextBlock { Text = JoinNonEmpty(" · ", p.ReceiptNumber, p.PaymentMethod), FontSize = 12, FontWeight = FontWeights.SemiBold });
            left.Children.Add(new TextBlock { Text = Fallback(p.PaidAt), FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            var amt = new TextBlock
            {
                Text = $"₱{p.Amount:N2}",
                FontFamily = monoFont,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("KoSuccessBrush"),
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(amt, 1);
            row.Children.Add(left);
            row.Children.Add(amt);
            MasterRecentPaymentsPanel.Children.Add(row);
        }
    }

    private void RenderMasterProfileSnapshot(StudentDetailDto d)
    {
        MasterProfileDetailsPanel.Children.Clear();
        var rows = new (string Label, string Value)[]
        {
            ("Date of Birth & Gender", JoinNonEmpty(" · ", d.BirthDateLabel, d.Gender)),
            ("Civil Status & Nationality", JoinNonEmpty(" · ", d.CivilStatus, d.Nationality, d.Religion)),
            ("Current Address", Fallback(string.IsNullOrWhiteSpace(d.CurrentAddress) ? d.Address : d.CurrentAddress)),
            ("Permanent Address", Fallback(d.PermanentAddress)),
            ("Emergency Contact", JoinNonEmpty(" · ", d.EmergencyContactName, d.EmergencyContactRelationship, d.EmergencyContactPhone)),
            ("Parents / Guardian", JoinNonEmpty(" · ",
                string.IsNullOrWhiteSpace(d.FatherName) ? null : $"Father: {d.FatherName}",
                string.IsNullOrWhiteSpace(d.MotherName) ? null : $"Mother: {d.MotherName}",
                string.IsNullOrWhiteSpace(d.GuardianName) ? null : $"Guardian: {d.GuardianName}")),
            ("Prior School", JoinNonEmpty(" · ", d.SeniorHighSchool, d.CollegeSchool)),
            ("Remarks", Fallback(d.Remarks)),
        };

        foreach (var (label, val) in rows)
        {
            var g = new Grid { ColumnSpacing = 14 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(165) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var lbl = new TextBlock { Text = label, FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = val, FontSize = 12, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(lbl, 0);
            Grid.SetColumn(v, 1);
            g.Children.Add(lbl);
            g.Children.Add(v);
            MasterProfileDetailsPanel.Children.Add(g);
        }
    }

    private void MasterQuickEdit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressDrawerQuickEdit || _selectedDetail is null)
        {
            return;
        }

        var nextStatus = MasterQuickStatusCombo.SelectedItem is ComboBoxItem si ? si.Tag?.ToString() : _selectedDetail.StatusKey;
        var nextYrStr = MasterQuickYearCombo.SelectedItem is ComboBoxItem yi ? yi.Tag?.ToString() : _selectedDetail.AcademicYear.ToString(CultureInfo.InvariantCulture);
        MasterQuickSaveButton.IsEnabled = !string.Equals(nextStatus, _selectedDetail.StatusKey, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(nextYrStr, _selectedDetail.AcademicYear.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    private async void MasterQuickSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null) return;

        var detail = _selectedDetail;
        var nextStatus = MasterQuickStatusCombo.SelectedItem is ComboBoxItem si ? (si.Tag?.ToString() ?? detail.StatusKey) : detail.StatusKey;
        var nextYear = MasterQuickYearCombo.SelectedItem is ComboBoxItem yi && int.TryParse(yi.Tag?.ToString(), out var y) ? y : detail.AcademicYear;

        var succeeded = false;
        await ActionModalHelper.RunButtonBusyAsync(MasterQuickSaveButton, "Saving...", async () =>
        {
            using var progress = _feedback.BeginProgress("Updating Student", $"Saving status & year level for {detail.FullName}...");
            var res = await _studentService.QuickUpdateStudentAsync(detail.Id, nextStatus, nextYear);
            if (res.IsSuccess)
            {
                succeeded = true;
                var msg = res.Data ?? $"Updated {detail.FullName}.";
                progress.CompleteSuccess("Student Updated", msg);
                SetActionInfoBarOnly(InfoBarSeverity.Success, msg);
                await LoadStudentsAsync(detail.Id, isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not update student.";
                progress.CompleteError("Update Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
            }
        }, restoreEnabled: true);

        if (succeeded)
        {
            MasterQuickSaveButton.IsEnabled = false;
        }
    }

    private async void MasterClearanceToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady || _suppressMasterClearanceToggle || _selectedDetail is null)
        {
            return;
        }

        var detail = _selectedDetail;
        var nextCleared = MasterClearanceToggle.IsOn;
        if (nextCleared == detail.IsCleared)
        {
            return;
        }

        MasterClearanceToggle.IsEnabled = false;
        using var progress = _feedback.BeginProgress(
            nextCleared ? "Clearing Student" : "Updating Clearance",
            $"Updating term clearance for {detail.FullName}...");
        try
        {
            var res = await _studentService.ManageClearanceAsync(
                detail.Id,
                nextCleared,
                nextCleared ? "Cleared via Desktop" : "Marked pending via Desktop");
            if (res.IsSuccess)
            {
                var msg = res.Data ?? (nextCleared ? $"{detail.FullName} marked cleared." : $"{detail.FullName} clearance reverted to pending.");
                progress.CompleteSuccess("Clearance Updated", msg);
                SetActionInfoBarOnly(InfoBarSeverity.Success, msg);
                await LoadStudentsAsync(detail.Id, isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not update term clearance.";
                progress.CompleteError("Clearance Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
                _suppressMasterClearanceToggle = true;
                MasterClearanceToggle.IsOn = detail.IsCleared;
                _suppressMasterClearanceToggle = false;
            }
        }
        finally
        {
            MasterClearanceToggle.IsEnabled = true;
        }
    }

    private async void MasterProvisionPortal_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null) return;
        var detail = _selectedDetail;
        var mode = detail.LinkedUser is null ? "create" : "repair";
        await ActionModalHelper.RunButtonBusyAsync(sender as Button, mode == "create" ? "Provisioning..." : "Resyncing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Portal Account", $"Syncing portal account for {detail.FullName}...");
            var res = await _studentService.ProvisionPortalAccountAsync(detail.Id, detail.Email, mode, MasterPortalSendResetToggle.IsOn);
            if (res.IsSuccess)
            {
                var msg = res.Data ?? $"Portal account updated for {detail.FullName}.";
                progress.CompleteSuccess("Portal Account Ready", msg);
                SetActionInfoBarOnly(InfoBarSeverity.Success, msg);
                await LoadStudentsAsync(detail.Id, isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not provision portal account.";
                progress.CompleteError("Portal Action Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
            }
        });
    }

    private void MasterCopyIdButton_Click(object sender, RoutedEventArgs e)
    {
        var idText = MasterDetailIdPillText.Text;
        if (!string.IsNullOrWhiteSpace(idText) && idText != "—")
        {
            CopyToClipboard(idText, $"Copied Student ID {idText}");
        }
    }

    private void MasterOpenInNewTab_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedStudentId))
        {
            InspectorSplitView.IsPaneOpen = false;
            OpenStudentInNewTab(_selectedStudentId, _selectedDetail?.FullName ?? MasterDetailNameText.Text);
        }
    }

    private async void MasterPrintSoa_Click(object sender, RoutedEventArgs e) => await PrintOfficialDocumentAsync("soa");
    private async void MasterPrintTor_Click(object sender, RoutedEventArgs e) => await PrintOfficialDocumentAsync("tor");
    private async void MasterPrintSchedule_Click(object sender, RoutedEventArgs e) => await PrintOfficialDocumentAsync("schedule");

    private async Task PrintOfficialDocumentAsync(string kind)
    {
        if (_selectedDetail is null) return;
        var d = _selectedDetail;
        string apiPath;
        string fileName;
        string title;
        List<string> lines;

        switch (kind)
        {
            case "tor":
                apiPath = $"/api/v1/admin/students/{d.Id}/tor";
                fileName = $"TOR_{d.StudentId}.pdf";
                title = $"Transcript of Records — {d.FullName}";
                lines =
                [
                    "OFFICIAL TRANSCRIPT OF RECORDS (TOR)",
                    $"Student: {d.FullName} · ID: {d.StudentId} · LRN: {Fallback(d.Lrn)}",
                    $"Program: {d.Program} — {d.ProgramTitle} · {d.YearLevel}",
                    "----------------------------------------------------------------------",
                ];
                foreach (var subj in (d.Checklist ?? []).SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).Where(s => s.IsEnrolled).Take(20))
                {
                    lines.Add($"{subj.Code,-10} {subj.Title,-34} {subj.Units,4:0.#}u  Grade: {subj.Grade ?? "IP"}");
                }
                break;

            case "schedule":
                try
                {
                    var scheduleDetail = d;
                    if (scheduleDetail.EnrolledClasses is null or { Count: 0 })
                    {
                        var hydrated = await _studentService.GetStudentDetailAsync(d.Id, hydrateChecklist: false, hydrateSchedule: true);
                        if (hydrated.IsSuccess && hydrated.Data is not null)
                        {
                            scheduleDetail = hydrated.Data;
                            _selectedDetail = hydrated.Data;
                        }
                    }

                    var termLabel = string.IsNullOrWhiteSpace(scheduleDetail.CurrentSchoolYear)
                        ? "Current Term"
                        : $"{scheduleDetail.CurrentSchoolYear} · Semester {(scheduleDetail.CurrentSemester > 0 ? scheduleDetail.CurrentSemester : 1)}";
                    var localSchedule = await _documentService.RenderStudentScheduleAsync(scheduleDetail, scheduleDetail.EnrolledClasses ?? [], termLabel);
                    var schedDlg = new DocumentPreviewDialog(localSchedule) { XamlRoot = XamlRoot };
                    await schedDlg.ShowAsync();
                }
                catch (Exception ex)
                {
                    ShowActionResult(ApiResult<string>.Failure($"Could not generate study schedule PDF: {ex.Message}"));
                }
                return;

            default:
                apiPath = $"/api/v1/admin/students/{d.Id}/soa";
                fileName = $"SOA_{d.StudentId}.pdf";
                title = $"Statement of Account — {d.FullName}";
                lines =
                [
                    "STATEMENT OF ACCOUNT (SOA)",
                    $"Student: {d.FullName} · ID: {d.StudentId}",
                    $"Program: {d.Program} · {d.YearLevel}",
                    "----------------------------------------------------------------------",
                    $"Overall Assessment:  PHP {d.OverallTuition:N2}",
                    $"Total Paid:          PHP {d.TotalPaid:N2}",
                    $"Balance Due:         PHP {d.Balance:N2}",
                ];
                break;
        }

        var fetched = await _documentService.FetchDocumentAsync(apiPath, fileName, title, previewLines: lines);
        if (!fetched.IsSuccess)
        {
            ShowActionResult(ApiResult<string>.Failure(fetched.ErrorMessage ?? "Could not generate document preview."));
            return;
        }

        var dlg = new DocumentPreviewDialog(fetched) { XamlRoot = XamlRoot };
        await dlg.ShowAsync();
    }

    private void RenderSummaryOnlyInspector(StudentDirectoryItemDto s)
    {
        _selectedDetail = null;
        DetailAvatar.DisplayName = s.FullName;
        DetailNameText.Text = s.FullName;
        DetailProgramText.Text = $"{s.StudentId} · {s.Program} · {s.YearLevel}";
        DrawerPlacementCodeText.Text = Fallback(s.Program);
        DrawerPlacementTitleText.Text = Fallback(s.ProgramTitle);
        DrawerEmailText.Text = Fallback(s.Email);
        DrawerPhoneText.Text = Fallback(s.Phone);
        DetailIdText.Text = s.StudentId;
        DetailLrnText.Text = Fallback(s.Lrn);
        DetailScholarshipText.Text = Fallback(s.ScholarshipType);
        DetailProfilePctText.Text = $"{s.ProfileCompletionPercent}%";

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
        DetailProgramText.Text = $"{d.StudentId} · {d.Program} · {d.YearLevel}";

        var hasBlockingHolds = (d.ActiveHolds?.Count ?? 0) > 0;
        ApplyClearanceVisual(d.IsCleared && !hasBlockingHolds);

        // Tab labels with live counts
        var dossier = d.Dossier;
        TabItemDocuments.Text = dossier is not null && dossier.Summary.RequiredTotal > 0
            ? $"Docs ({dossier.Summary.CompliantCount}/{dossier.Summary.RequiredTotal})"
            : "Docs";
        TabItemHolds.Text = hasBlockingHolds ? $"Holds ({d.ActiveHolds!.Count})" : "Holds";

        // Overview Tab
        DrawerPlacementCodeText.Text = Fallback(d.Program);
        DrawerPlacementTitleText.Text = Fallback(d.ProgramTitle);
        DrawerEmailText.Text = Fallback(d.Email);
        DrawerPhoneText.Text = Fallback(d.Phone);

        _suppressDrawerQuickEdit = true;
        SelectComboByTag(DrawerQuickStatusCombo, d.StatusKey);
        SelectComboByTag(DrawerQuickYearCombo, d.AcademicYear.ToString(CultureInfo.InvariantCulture));
        DrawerQuickSaveButton.IsEnabled = false;
        _suppressDrawerQuickEdit = false;

        DetailTuitionBar.Value = d.OverallTuition > 0 ? d.CollectionPercent : 100;
        DetailBalanceText.Text = d.Balance > 0 ? $"₱{d.Balance:N2} due" : "Fully Settled";
        DetailPaidText.Text = $"Paid ₱{d.TotalPaid:N2}";
        DetailTotalTuitionText.Text = $"Total ₱{d.OverallTuition:N2}";
        ClearanceHintText.Text = d.IsCleared
            ? (hasBlockingHolds ? "Cleared, but has active holds" : "Cleared for enrollment and grade release")
            : "Blocked until clearance is granted";
        ToggleClearanceButton.Content = d.IsCleared ? "Mark Not Cleared" : "Mark Cleared";

        // Documents Tab
        RenderDrawerDocuments(d);

        // Holds Tab
        RenderHolds(d.Id, d.ActiveHolds ?? []);

        // Portal Tab
        DetailIdText.Text = d.StudentId;
        DetailLrnText.Text = Fallback(d.Lrn);
        DetailScholarshipText.Text = string.IsNullOrWhiteSpace(d.ScholarshipType)
            ? "None"
            : (string.IsNullOrWhiteSpace(d.ScholarshipDetails) ? d.ScholarshipType : $"{d.ScholarshipType} ({d.ScholarshipDetails})");
        DetailProfilePctText.Text = d.ProfileCompletion is not null ? $"{d.ProfileCompletion.Percentage}%" : "—";

        if (d.LinkedUser is not null)
        {
            PortalBadgeBorder.Background = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerSoftBrush" : "KoSuccessSoftBrush");
            PortalBadgeText.Foreground = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerBrush" : "KoSuccessBrush");
            PortalBadgeText.Text = d.LinkedUser.IsSuspended ? "Suspended" : "Linked";
            PortalAccountStatusText.Text = $"UID #{d.LinkedUser.Id} · {d.LinkedUser.Email}";
            ProvisionPortalButton.Content = "Resync & Send Reset Link";
        }
        else
        {
            PortalBadgeBorder.Background = BrushOf("KoSurfaceSubtleBrush");
            PortalBadgeText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            PortalBadgeText.Text = "Not Provisioned";
            PortalAccountStatusText.Text = string.IsNullOrWhiteSpace(d.Email)
                ? "Add an email address to this student before provisioning a portal account."
                : $"Ready to provision login for {d.Email}.";
            ProvisionPortalButton.Content = "Provision Portal Account";
            ProvisionPortalButton.IsEnabled = !string.IsNullOrWhiteSpace(d.Email);
        }
    }

    private void ApplyClearanceVisual(bool isCleared)
    {
        DetailClearanceBadge.Background = BrushOf(isCleared ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
        DetailClearanceText.Foreground = BrushOf(isCleared ? "KoSuccessBrush" : "KoWarningBrush");
        DetailClearanceText.Text = isCleared ? "Cleared" : "Not Cleared";
    }

    private void RenderDrawerDocuments(StudentDetailDto d) =>
        RenderDocumentsInto(d, DrawerDocsReadinessText, DrawerDocsProgressBar, DocumentsListPanel);

    private void RenderDocumentsInto(StudentDetailDto d, TextBlock readinessText, ProgressBar progressBar, StackPanel hostPanel)
    {
        hostPanel.Children.Clear();
        if (d.IsTrashed)
        {
            readinessText.Text = "Record is in Trash";
            progressBar.Value = 0;
            hostPanel.Children.Add(CreateMutedLabel("Restore this student first to manage their documents."));
            return;
        }

        var dossier = d.Dossier;
        if (dossier is null || dossier.Slots.Count == 0)
        {
            readinessText.Text = "Checklist Readiness";
            progressBar.Value = 0;
            hostPanel.Children.Add(CreateMutedLabel("No document slots configured."));
            return;
        }

        readinessText.Text = $"Checklist Readiness ({dossier.Summary.CompliantCount}/{dossier.Summary.RequiredTotal} · {dossier.Summary.CompliancePercent}%)";
        progressBar.Value = dossier.Summary.CompliancePercent;

        foreach (var slot in dossier.Slots)
        {
            var capturedSlot = slot;
            var (bgKey, fgKey) = slot.Status switch
            {
                "verified" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
                "physical_on_file" => ("KoInfoSoftBrush", "KoInfoBrush"),
                "waived" => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
                "pending_review" => ("KoWarningSoftBrush", "KoWarningBrush"),
                "rejected" => ("KoDangerSoftBrush", "KoDangerBrush"),
                _ => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
            };

            var card = new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                Background = BrushOf("KoSurfaceCardBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
            };

            var stack = new StackPanel { Spacing = 7 };
            var top = new Grid { ColumnSpacing = 8 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock { Text = slot.Label, FontWeight = FontWeights.SemiBold, FontSize = 12.5 });
            left.Children.Add(new TextBlock
            {
                Text = slot.HasFile ? (slot.FileName ?? "Uploaded file") : (slot.Required ? "Required document" : "Optional"),
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var badge = CreateStatusTag(StudentManagementService.FormatDocStatus(slot.Status), bgKey, fgKey, HorizontalAlignment.Right);
            Grid.SetColumn(left, 0);
            Grid.SetColumn(badge, 1);
            top.Children.Add(left);
            top.Children.Add(badge);
            stack.Children.Add(top);

            if (!string.IsNullOrWhiteSpace(slot.RejectionReason))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = $"Returned: {slot.RejectionReason}",
                    FontSize = 11,
                    Foreground = BrushOf("KoDangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            if (slot.HasFile)
            {
                var prevBtn = new Button { Content = "Preview", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
                prevBtn.Click += async (_, _) => await PreviewStudentDocAsync(d, capturedSlot);
                actions.Children.Add(prevBtn);
            }
            if (slot.HasFile && slot.Status != "verified")
            {
                var verBtn = new Button { Content = "Verify", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
                verBtn.Click += async (_, _) =>
                {
                    var res = await _studentService.ReviewDocumentSlotAsync(d.Id, capturedSlot.Key, "verify", expectedFileRevision: capturedSlot.FileRevision);
                    ShowActionResult(res.IsSuccess ? ApiResult<string>.Success($"Verified {capturedSlot.Label}.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Failed."));
                    if (res.IsSuccess) await LoadStudentsAsync(d.Id, isSoftRefresh: true);
                };
                actions.Children.Add(verBtn);
            }
            if (slot.HasFile && slot.Status != "rejected")
            {
                var rejBtn = new Button { Content = "Reject", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
                rejBtn.Click += async (_, _) => await ShowRejectDocumentDialogAsync(d.Id, capturedSlot);
                actions.Children.Add(rejBtn);
            }
            if (!slot.HasFile && slot.Status != "physical_on_file")
            {
                var physBtn = new Button { Content = "Physical", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
                physBtn.Click += async (_, _) =>
                {
                    var res = await _studentService.ReviewDocumentSlotAsync(d.Id, capturedSlot.Key, "physical");
                    ShowActionResult(res.IsSuccess ? ApiResult<string>.Success($"Marked {capturedSlot.Label} as physical copy on file.") : ApiResult<string>.Failure(res.ErrorMessage ?? "Failed."));
                    if (res.IsSuccess) await LoadStudentsAsync(d.Id, isSoftRefresh: true);
                };
                actions.Children.Add(physBtn);
            }
            var upBtn = new Button { Content = slot.HasFile ? "Replace" : "Upload", Padding = new Thickness(8, 3, 8, 3), FontSize = 11 };
            upBtn.Click += async (_, _) => await PickAndUploadFixedDocAsync(d.Id, capturedSlot.Key);
            actions.Children.Add(upBtn);

            stack.Children.Add(actions);
            card.Child = stack;
            hostPanel.Children.Add(card);
        }
    }

    private void RenderHolds(string studentId, List<StudentHoldDetailDto> holds) =>
        RenderHoldsInto(studentId, holds, HoldsListPanel);

    private void RenderHoldsInto(string studentId, List<StudentHoldDetailDto> holds, StackPanel hostPanel)
    {
        hostPanel.Children.Clear();
        if (holds.Count == 0)
        {
            hostPanel.Children.Add(CreateMutedLabel("No active holds — student is in good standing."));
            return;
        }

        foreach (var hold in holds)
        {
            var card = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                Background = BrushOf("KoDangerSoftBrush"),
                CornerRadius = new CornerRadius(6),
            };
            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3 };
            left.Children.Add(new TextBlock
            {
                Text = hold.Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 12.5,
                Foreground = BrushOf("KoDangerBrush"),
            });
            left.Children.Add(new TextBlock
            {
                Text = JoinNonEmpty(" · ", hold.Office, hold.Reason),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
            });
            var flags = new List<string>();
            if (hold.BlocksEnrollment) flags.Add("Blocks Enrollment");
            if (hold.BlocksAddDrop) flags.Add("Blocks Add/Drop");
            if (hold.BlocksGradeRelease) flags.Add("Blocks Grades");
            if (flags.Count > 0)
            {
                left.Children.Add(new TextBlock
                {
                    Text = string.Join(" · ", flags),
                    FontSize = 10.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
            }

            var releaseBtn = new Button
            {
                Content = "Release",
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var holdId = hold.Id;
            var holdTitle = hold.Title;
            releaseBtn.Click += async (_, _) =>
            {
                if (!await ActionModalHelper.ConfirmAsync(
                    XamlRoot,
                    "Release Student Hold?",
                    $"Release the hold \"{holdTitle}\" on this student record?",
                    "Release Hold"))
                {
                    return;
                }

                await ActionModalHelper.RunButtonBusyAsync(releaseBtn, "Releasing...", async () =>
                {
                    using var progress = _feedback.BeginProgress("Releasing Hold", $"Clearing \"{holdTitle}\"...");
                    var res = await _studentService.ReleaseHoldAsync(studentId, holdId, $"Released via {BrandConfig.AppName}");
                    if (res.IsSuccess)
                    {
                        var msg = res.Data ?? $"Hold \"{holdTitle}\" released.";
                        progress.CompleteSuccess("Hold Released", msg);
                        SetActionInfoBarOnly(InfoBarSeverity.Success, msg);
                        await LoadStudentsAsync(studentId, isSoftRefresh: true);
                    }
                    else
                    {
                        var err = res.ErrorMessage ?? "Could not release hold.";
                        progress.CompleteError("Release Failed", err);
                        SetActionInfoBarOnly(InfoBarSeverity.Error, err);
                    }
                });
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(releaseBtn, 1);
            grid.Children.Add(left);
            grid.Children.Add(releaseBtn);
            card.Child = grid;
            hostPanel.Children.Add(card);
        }
    }

    private void DrawerQuickEdit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressDrawerQuickEdit || _selectedDetail is null)
        {
            return;
        }

        var nextStatus = DrawerQuickStatusCombo.SelectedItem is ComboBoxItem si ? si.Tag?.ToString() : _selectedDetail.StatusKey;
        var nextYrStr = DrawerQuickYearCombo.SelectedItem is ComboBoxItem yi ? yi.Tag?.ToString() : _selectedDetail.AcademicYear.ToString(CultureInfo.InvariantCulture);
        DrawerQuickSaveButton.IsEnabled = !string.Equals(nextStatus, _selectedDetail.StatusKey, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(nextYrStr, _selectedDetail.AcademicYear.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    private async void DrawerQuickSaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null)
        {
            return;
        }

        var detail = _selectedDetail;
        var nextStatus = DrawerQuickStatusCombo.SelectedItem is ComboBoxItem si ? (si.Tag?.ToString() ?? detail.StatusKey) : detail.StatusKey;
        var nextYear = DrawerQuickYearCombo.SelectedItem is ComboBoxItem yi && int.TryParse(yi.Tag?.ToString(), out var y) ? y : detail.AcademicYear;

        var succeeded = false;
        await ActionModalHelper.RunButtonBusyAsync(DrawerQuickSaveButton, "Saving...", async () =>
        {
            using var progress = _feedback.BeginProgress("Updating Student", $"Saving status & year level for {detail.FullName}...");
            var res = await _studentService.QuickUpdateStudentAsync(detail.Id, nextStatus, nextYear);
            if (res.IsSuccess)
            {
                succeeded = true;
                var msg = res.Data ?? $"Updated {detail.FullName}.";
                progress.CompleteSuccess("Student Updated", msg);
                SetActionInfoBarOnly(InfoBarSeverity.Success, msg);
                await LoadStudentsAsync(detail.Id);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not update student.";
                progress.CompleteError("Update Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
            }
        }, restoreEnabled: true);

        if (succeeded)
        {
            DrawerQuickSaveButton.IsEnabled = false;
        }
    }

    private void DrawerOpenFullProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedStudentId))
        {
            InspectorSplitView.IsPaneOpen = false;
            NavigateToStudentDetail(_selectedStudentId);
        }
    }

    private void DrawerOpenFullEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedStudentId))
        {
            InspectorSplitView.IsPaneOpen = false;
            NavigateToStudentForm(_selectedStudentId, isEdit: true);
        }
    }

    private void DrawerOpenDocumentsStudio_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_selectedStudentId))
        {
            InspectorSplitView.IsPaneOpen = false;
            NavigateToStudentDocuments(_selectedStudentId);
        }
    }

    private void DrawerEnrollStudent_Click(object sender, RoutedEventArgs e)
    {
        InspectorSplitView.IsPaneOpen = false;
        Frame?.Navigate(typeof(EnrollmentCreatePage), new EnrollmentCreateNavArgs(PreselectStudentId: _selectedStudentId));
    }

    // ========================================================================
    // Walk-In Quick Add Dialog (Parity with school-adaptive-quick-create-drawer)
    // ========================================================================

    private async void QuickAddButton_Click(object sender, RoutedEventArgs e)
    {
        var opts = _options ?? (await _studentService.GetOptionsAsync()).Data;
        var primaryStyle = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        var cardStyle = (Style)Application.Current.Resources["KoSettingsCardStyle"];

        // 1. Segmented Student Type Pills
        var types = opts?.StudentTypes ?? [new("college", "College"), new("shs", "SHS"), new("jhs", "JHS")];
        var selectedType = types.FirstOrDefault()?.Value ?? "college";
        var typePillsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var typeButtons = new List<Button>();

        void SyncTypePills()
        {
            foreach (var b in typeButtons)
            {
                var active = string.Equals(b.Tag?.ToString(), selectedType, StringComparison.OrdinalIgnoreCase);
                if (active)
                {
                    b.ClearValue(Button.BackgroundProperty);
                    b.Style = primaryStyle;
                }
                else
                {
                    b.Style = null;
                    b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
            }
        }

        foreach (var t in types.Take(4))
        {
            var shortLbl = t.Value.ToLowerInvariant() switch
            {
                "college" => "College",
                "shs" or "senior_high" => "SHS",
                "jhs" or "junior_high" => "JHS",
                "elem" or "elementary" => "Elem",
                "tesda" or "tvet" or "tesda_qualification" => "TESDA",
                _ => t.Label.Length > 10 ? t.Label[..10] : t.Label,
            };
            var captured = t.Value;
            var btn = new Button
            {
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                BorderThickness = new Thickness(0),
                Tag = captured,
                Content = new TextBlock { Text = shortLbl, FontSize = 11.5 },
            };
            btn.Click += (_, _) => { selectedType = captured; SyncTypePills(); };
            typeButtons.Add(btn);
            typePillsPanel.Children.Add(btn);
        }
        SyncTypePills();

        var typePillHost = new Border
        {
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = typePillsPanel,
        };

        // 2. Legal Name (Required)
        var firstBox = new TextBox { Header = "First Name *", PlaceholderText = "e.g. Elena" };
        var lastBox = new TextBox { Header = "Last Name *", PlaceholderText = "e.g. Marquez" };

        // 3. Date of Birth (Native CalendarDatePicker + Live Age Pill) & Segmented Gender
        var ageBadgeText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoInfoBrush") };
        var ageBadge = new Border
        {
            Padding = new Thickness(7, 3, 7, 3),
            CornerRadius = new CornerRadius(4),
            Background = BrushOf("KoInfoSoftBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = ageBadgeText,
        };
        var dobPicker = new CalendarDatePicker
        {
            Header = "Date of Birth",
            PlaceholderText = "Pick a date",
            DateFormat = "{month.abbreviated} {day.integer}, {year.full}",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        dobPicker.DateChanged += (_, _) =>
        {
            if (dobPicker.Date.HasValue)
            {
                var dob = DateOnly.FromDateTime(dobPicker.Date.Value.DateTime);
                var today = DateOnly.FromDateTime(DateTime.Today);
                var age = today.Year - dob.Year;
                if (dob > today.AddYears(-age)) age--;
                ageBadgeText.Text = $"{age} yrs";
                ageBadge.Visibility = age is >= 3 and <= 100 ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                ageBadge.Visibility = Visibility.Collapsed;
            }
        };

        var selectedGender = "Male";
        var genderPills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var genderButtons = new List<Button>();
        void SyncGenderPills()
        {
            foreach (var b in genderButtons)
            {
                var active = string.Equals(b.Tag?.ToString(), selectedGender, StringComparison.OrdinalIgnoreCase);
                if (active)
                {
                    b.ClearValue(Button.BackgroundProperty);
                    b.Style = primaryStyle;
                }
                else
                {
                    b.Style = null;
                    b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
            }
        }
        foreach (var g in new[] { "Male", "Female", "Other" })
        {
            var capturedG = g;
            var gb = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                BorderThickness = new Thickness(0),
                Tag = capturedG,
                Content = new TextBlock { Text = capturedG, FontSize = 11.5 },
            };
            gb.Click += (_, _) => { selectedGender = capturedG; SyncGenderPills(); };
            genderButtons.Add(gb);
            genderPills.Children.Add(gb);
        }
        SyncGenderPills();
        var genderStack = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = "Gender", FontSize = 13.5 },
                new Border
                {
                    Padding = new Thickness(2),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = genderPills,
                },
            },
        };

        // 4. Program, Level & Status
        var courseCombo = new ComboBox { Header = "Program / Course *", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var c in opts?.Courses ?? [])
        {
            courseCombo.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        if (courseCombo.Items.Count > 0) courseCombo.SelectedIndex = 0;

        var yearCombo = new ComboBox { Header = "Academic Level *", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var yr in opts?.YearLevels ?? [new("1", "1st Year"), new("2", "2nd Year"), new("3", "3rd Year"), new("4", "4th Year")])
        {
            yearCombo.Items.Add(new ComboBoxItem { Content = yr.Label, Tag = yr.Value });
        }
        yearCombo.SelectedIndex = 0;

        var statusCombo = new ComboBox { Header = "Initial Status", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var st in opts?.Statuses ?? [new("enrolled", "Enrolled"), new("applicant", "Applicant")])
        {
            statusCombo.Items.Add(new ComboBoxItem { Content = st.Label, Tag = st.Value });
        }
        statusCombo.SelectedIndex = 0;

        // 5. Email + Guided Portal ToggleSwitch
        var emailBox = new TextBox { Header = "Email Address", PlaceholderText = "Used for Student Portal login & alerts" };
        var portalSwitch = new ToggleSwitch { IsOn = true, MinWidth = 0, OnContent = "Create", OffContent = "Skip" };
        var activationSwitch = new ToggleSwitch { IsOn = true, MinWidth = 0, OnContent = "Send", OffContent = "Off" };

        var activationRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        activationRow.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = "Email password setup link right away", FontSize = 11.5, FontWeight = FontWeights.SemiBold },
                new TextBlock { Text = "Student can activate their account immediately.", FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") },
            },
        });
        activationSwitch.HorizontalAlignment = HorizontalAlignment.Right;
        activationRow.Children.Add(activationSwitch);

        portalSwitch.Toggled += (_, _) => activationRow.Visibility = portalSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;

        // 6. Auto-ID Toggle + Collapsible Optional Expander (Middle Name, LRN, Phone)
        var idBox = new TextBox { PlaceholderText = opts?.SuggestedStudentId ?? "Custom Student ID" };
        var genIdBtn = new Button { Content = "Generate", Height = 32 };
        genIdBtn.Click += async (_, _) => idBox.Text = await _studentService.GenerateStudentIdAsync(selectedType);
        var manualIdGrid = new Grid { ColumnSpacing = 8, Visibility = Visibility.Collapsed };
        manualIdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        manualIdGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(idBox, 0);
        Grid.SetColumn(genIdBtn, 1);
        manualIdGrid.Children.Add(idBox);
        manualIdGrid.Children.Add(genIdBtn);

        var autoIdSwitch = new ToggleSwitch { IsOn = true, MinWidth = 0, OnContent = "Auto", OffContent = "Manual" };
        autoIdSwitch.Toggled += (_, _) => manualIdGrid.Visibility = autoIdSwitch.IsOn ? Visibility.Collapsed : Visibility.Visible;

        var middleBox = new TextBox { Header = "Middle Name", PlaceholderText = "Optional" };
        var phoneBox = new TextBox { Header = "Mobile Phone", PlaceholderText = "09xx-xxx-xxxx" };
        var lrnBox = new TextBox { Header = "DepEd LRN (12 digits)", PlaceholderText = "Optional Learner Reference Number", MaxLength = 16 };

        var dupWarningBar = new InfoBar
        {
            Title = "Possible duplicate student detected",
            Severity = InfoBarSeverity.Warning,
            IsClosable = false,
            IsOpen = false,
        };
        var allowDupSwitch = new ToggleSwitch
        {
            Header = "Confirm creating a separate record anyway",
            IsOn = false,
            OnContent = "Confirmed",
            OffContent = "Stop",
            Visibility = Visibility.Collapsed,
        };

        Grid TwoCol(FrameworkElement a, FrameworkElement b)
        {
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(a, 0);
            Grid.SetColumn(b, 1);
            g.Children.Add(a);
            g.Children.Add(b);
            return g;
        }

        Border GuidedRow(string title, string desc, UIElement rightControl, UIElement? below = null)
        {
            var stack = new StackPanel { Spacing = 8 };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.Children.Add(new StackPanel
            {
                Spacing = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = desc, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap },
                },
            });
            if (rightControl is FrameworkElement fe)
            {
                fe.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(fe, 1);
            }
            g.Children.Add(rightControl);
            stack.Children.Add(g);
            if (below is not null) stack.Children.Add(below);
            return new Border { Padding = new Thickness(12, 10, 12, 10), Style = cardStyle, Child = stack };
        }

        var dobRow = new Grid { ColumnSpacing = 8 };
        dobRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        dobRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(dobPicker, 0);
        Grid.SetColumn(ageBadge, 1);
        ageBadge.VerticalAlignment = VerticalAlignment.Bottom;
        ageBadge.Margin = new Thickness(0, 0, 0, 4);
        dobRow.Children.Add(dobPicker);
        dobRow.Children.Add(ageBadge);

        var optionalExpander = new Expander
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsExpanded = false,
            Header = new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock { Text = "Optional Walk-In Details", FontSize = 12.5, FontWeight = FontWeights.SemiBold },
                    new TextBlock { Text = "Middle name, mobile phone, and 12-digit DepEd LRN", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                },
            },
            Content = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    TwoCol(middleBox, phoneBox),
                    lrnBox,
                },
            },
        };

        var body = new StackPanel { Width = 500, Spacing = 10 };
        body.Children.Add(dupWarningBar);
        body.Children.Add(allowDupSwitch);
        body.Children.Add(GuidedRow("Student Type", "Sets available programs & required documents", typePillHost));
        body.Children.Add(TwoCol(firstBox, lastBox));
        body.Children.Add(TwoCol(dobRow, genderStack));
        body.Children.Add(courseCombo);
        body.Children.Add(TwoCol(yearCombo, statusCombo));
        body.Children.Add(emailBox);
        body.Children.Add(GuidedRow(
            "Assign Student ID Automatically",
            string.IsNullOrWhiteSpace(opts?.SuggestedStudentId)
                ? "Auto-generates the next sequential Student ID on save."
                : $"Next available ID is {opts.SuggestedStudentId}. Switch off for manual ID.",
            autoIdSwitch,
            manualIdGrid));
        body.Children.Add(GuidedRow(
            "Create Student Portal Account",
            "Automatically provisions student login if an email address is provided.",
            portalSwitch,
            activationRow));
        body.Children.Add(optionalExpander);

        var dialog = new ContentDialog
        {
            Title = "Quick Walk-In Student",
            Content = new ScrollViewer
            {
                Content = body,
                MaxHeight = 520,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            },
            PrimaryButtonText = "Create Student",
            SecondaryButtonText = "Create & Enroll",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        string? GetQuickDobIso() => dobPicker.Date?.DateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        var checkDuplicatesChecked = false;
        async Task ValidateQuickWalkInAsync(ContentDialogButtonClickEventArgs args)
        {
            var deferral = args.GetDeferral();
            try
            {
                if (string.IsNullOrWhiteSpace(firstBox.Text) || string.IsNullOrWhiteSpace(lastBox.Text))
                {
                    dupWarningBar.Title = "Required fields missing";
                    dupWarningBar.Message = "Please enter both First Name and Last Name.";
                    dupWarningBar.Severity = InfoBarSeverity.Error;
                    dupWarningBar.IsOpen = true;
                    args.Cancel = true;
                    return;
                }

                if (!checkDuplicatesChecked || !allowDupSwitch.IsOn)
                {
                    var dups = await _studentService.FindQuickDuplicateCandidatesAsync(firstBox.Text, lastBox.Text, GetQuickDobIso(), emailBox.Text, lrnBox.Text);
                    if (dups.Count > 0 && !allowDupSwitch.IsOn)
                    {
                        checkDuplicatesChecked = true;
                        dupWarningBar.Severity = InfoBarSeverity.Warning;
                        dupWarningBar.Title = $"Found {dups.Count} potential duplicate(s)";
                        dupWarningBar.Message = string.Join(", ", dups.Select(d => $"{d.FullName} ({d.StudentId})"));
                        dupWarningBar.IsOpen = true;
                        allowDupSwitch.Visibility = Visibility.Visible;
                        args.Cancel = true;
                    }
                }
            }
            finally
            {
                deferral.Complete();
            }
        }

        dialog.PrimaryButtonClick += async (_, args) => await ValidateQuickWalkInAsync(args);
        dialog.SecondaryButtonClick += async (_, args) => await ValidateQuickWalkInAsync(args);

        var confirmed = await dialog.ShowAsync();
        if (confirmed != ContentDialogResult.Primary && confirmed != ContentDialogResult.Secondary)
        {
            return;
        }

        int? courseId = courseCombo.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out var parsedCourse) ? parsedCourse : null;
        var yearVal = yearCombo.SelectedItem is ComboBoxItem yi && int.TryParse(yi.Tag?.ToString(), out var y) ? y : 1;
        var statusVal = statusCombo.SelectedItem is ComboBoxItem si ? (si.Tag?.ToString() ?? "enrolled") : "enrolled";

        var fullNamePreview = $"{firstBox.Text.Trim()} {lastBox.Text.Trim()}".Trim();
        using var progress = _feedback.BeginProgress("Registering Student", $"Creating record for {fullNamePreview}...");

        var req = new CreateStudentRequest(
            StudentId: autoIdSwitch.IsOn || string.IsNullOrWhiteSpace(idBox.Text) ? null : idBox.Text.Trim(),
            Lrn: string.IsNullOrWhiteSpace(lrnBox.Text) ? null : lrnBox.Text.Trim(),
            FirstName: firstBox.Text.Trim(),
            MiddleName: string.IsNullOrWhiteSpace(middleBox.Text) ? null : middleBox.Text.Trim(),
            LastName: lastBox.Text.Trim(),
            Suffix: null,
            StudentType: selectedType,
            Status: statusVal,
            CourseId: courseId,
            AcademicYear: yearVal,
            Email: string.IsNullOrWhiteSpace(emailBox.Text) ? null : emailBox.Text.Trim(),
            Phone: string.IsNullOrWhiteSpace(phoneBox.Text) ? null : phoneBox.Text.Trim(),
            Gender: selectedGender,
            BirthDate: GetQuickDobIso(),
            Address: null,
            Remarks: null,
            ProvisionPortalAccount: portalSwitch.IsOn,
            SendActivationLink: portalSwitch.IsOn && activationSwitch.IsOn);

        var res = await _studentService.CreateStudentWithIdAsync(req);
        if (res.IsSuccess)
        {
            var msg = res.Data.Message;
            progress.CompleteSuccess("Student Created", msg);
            PageActionInfoBar.Severity = InfoBarSeverity.Success;
            PageActionInfoBar.Message = msg;
            PageActionInfoBar.IsOpen = true;

            if (confirmed == ContentDialogResult.Secondary)
            {
                Frame?.Navigate(typeof(EnrollmentCreatePage), new EnrollmentCreateNavArgs(PreselectStudentId: res.Data.CreatedId));
            }
            else
            {
                await LoadStudentsAsync();
            }
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not create student.";
            progress.CompleteError("Registration Failed", err);
            PageActionInfoBar.Severity = InfoBarSeverity.Error;
            PageActionInfoBar.Message = err;
            PageActionInfoBar.IsOpen = true;
        }
    }

    // ========================================================================
    // Drawer Action Dialogs
    // ========================================================================

    private async Task PreviewStudentDocAsync(StudentDetailDto d, StudentDocumentSlotDto slot)
    {
        var fetched = await _documentService.FetchDocumentAsync(
            slot.PreviewUrl ?? StudentManagementService.BuildFixedDocumentPreviewUrl(d.Id, slot.Key, preview: true),
            slot.FileName ?? $"{slot.Key}_{d.StudentId}.pdf",
            $"{slot.Label} · {d.FullName}",
            $"{d.StudentId} · {d.Program} · {StudentManagementService.FormatDocStatus(slot.Status)}",
            [
                "## STUDENT REQUIREMENT DOCUMENT",
                $"Student: {d.FullName} ({d.StudentId})",
                $"Document Type: {slot.Label}",
                $"File: {slot.FileName ?? "Uploaded file"}",
                $"Status: {StudentManagementService.FormatDocStatus(slot.Status)}",
                $"Uploaded: {slot.UploadedAtLabel ?? "—"}   |   Verified By: {slot.VerifierName ?? "Pending"}",
            ]);

        var dlg = new DocumentPreviewDialog(fetched) { XamlRoot = XamlRoot };
        await dlg.ShowAsync();
    }

    private async Task ShowRejectDocumentDialogAsync(string studentId, StudentDocumentSlotDto slot)
    {
        var presetCombo = new ComboBox { Header = "Quick Rejection Reason", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var preset in StudentManagementService.DocumentRejectionPresets)
        {
            presetCombo.Items.Add(preset);
        }
        presetCombo.SelectedIndex = 0;

        var reasonBox = new TextBox
        {
            Header = "Rejection Note *",
            Text = StudentManagementService.DocumentRejectionPresets[0],
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 76,
        };
        presetCombo.SelectionChanged += (_, _) =>
        {
            if (presetCombo.SelectedItem is string s) reasonBox.Text = s;
        };

        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var notifyCheck = new CheckBox { Content = "Notify student to upload a replacement", IsChecked = true };
        var body = new StackPanel { Width = 400, Spacing = 10 };
        body.Children.Add(errBar);
        body.Children.Add(presetCombo);
        body.Children.Add(reasonBox);
        body.Children.Add(notifyCheck);

        var dlg = new ContentDialog
        {
            Title = $"Reject {slot.Label}",
            Content = body,
            PrimaryButtonText = "Reject & Return",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                args.Cancel = true;
                errBar.Message = "Enter a rejection reason so the student knows what to re-upload.";
                errBar.IsOpen = true;
                reasonBox.Focus(FocusState.Programmatic);
            }
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            using var progress = _feedback.BeginProgress("Rejecting Document", $"Returning {slot.Label}...");
            var res = await _studentService.ReviewDocumentSlotAsync(studentId, slot.Key, "reject", reasonBox.Text.Trim(), notifyCheck.IsChecked == true);
            if (res.IsSuccess)
            {
                var ok = $"Rejected {slot.Label}.";
                progress.CompleteSuccess("Document Rejected", ok);
                SetActionInfoBarOnly(InfoBarSeverity.Success, ok);
                await LoadStudentsAsync(studentId, isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not reject document.";
                progress.CompleteError("Reject Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
            }
        }
    }

    private async Task PickAndUploadFixedDocAsync(string studentId, string slotKey)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                ViewMode = PickerViewMode.List,
            };
            picker.FileTypeFilter.Add(".pdf");
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            if (App.MainWindowInstance is not null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
            }

            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            using var progress = _feedback.BeginProgress("Uploading Document", $"Uploading {file.Name}...");
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var ct = file.FileType.ToLowerInvariant() switch
            {
                ".pdf" => "application/pdf",
                ".png" => "image/png",
                _ => "image/jpeg",
            };
            var res = await _studentService.UploadFixedDocumentAsync(studentId, slotKey, file.Name, bytes, ct);
            if (res.IsSuccess)
            {
                var ok = $"Uploaded and verified {file.Name}.";
                progress.CompleteSuccess("Document Uploaded", ok);
                SetActionInfoBarOnly(InfoBarSeverity.Success, ok);
                await LoadStudentsAsync(studentId, isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Upload failed.";
                progress.CompleteError("Upload Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowActionResult(ApiResult<string>.Failure($"Upload error: {ex.Message}"));
        }
    }

    private async void ToggleClearanceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null) return;
        ToggleClearanceButton.IsEnabled = false;
        var nextCleared = !_selectedDetail.IsCleared;
        var res = await _studentService.ManageClearanceAsync(_selectedDetail.Id, nextCleared, nextCleared ? "Cleared via Desktop" : "Marked unclear via Desktop");
        ToggleClearanceButton.IsEnabled = true;
        ShowActionResult(res);
        if (res.IsSuccess) await LoadStudentsAsync(_selectedDetail.Id);
    }

    private async void MenuChangeStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null) return;
        var statuses = _options?.Statuses ?? [new("enrolled", "Enrolled"), new("applicant", "Applicant"), new("graduated", "Graduated")];

        var combo = new ComboBox { Header = "New Status", HorizontalAlignment = HorizontalAlignment.Stretch };
        var selectedIdx = 0;
        for (var i = 0; i < statuses.Count; i++)
        {
            combo.Items.Add(new ComboBoxItem { Content = statuses[i].Label, Tag = statuses[i].Value });
            if (string.Equals(statuses[i].Value, _selectedDetail.StatusKey, StringComparison.OrdinalIgnoreCase)) selectedIdx = i;
        }
        combo.SelectedIndex = selectedIdx;

        var gradYearBox = new TextBox { Header = "Graduation Academic Year (optional)", PlaceholderText = "2025 - 2026", Text = _selectedDetail.GraduationSchoolYear ?? string.Empty };
        var gradSemCombo = new ComboBox { Header = "Graduation Term", HorizontalAlignment = HorizontalAlignment.Stretch };
        gradSemCombo.Items.Add(new ComboBoxItem { Content = "Unverified / Not recorded", Tag = "" });
        gradSemCombo.Items.Add(new ComboBoxItem { Content = "1st Semester", Tag = "1" });
        gradSemCombo.Items.Add(new ComboBoxItem { Content = "2nd Semester", Tag = "2" });
        gradSemCombo.Items.Add(new ComboBoxItem { Content = "Summer Term", Tag = "3" });
        gradSemCombo.SelectedIndex = _selectedDetail.GraduationSemester ?? 0;

        var gradPanel = new StackPanel
        {
            Spacing = 8,
            Visibility = _selectedDetail.StatusKey == "graduated" ? Visibility.Visible : Visibility.Collapsed,
        };
        gradPanel.Children.Add(gradYearBox);
        gradPanel.Children.Add(gradSemCombo);

        combo.SelectionChanged += (_, _) =>
        {
            var key = combo.SelectedItem is ComboBoxItem cbi ? cbi.Tag?.ToString() : null;
            gradPanel.Visibility = string.Equals(key, "graduated", StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
        };

        var remarksBox = new TextBox { Header = "Remarks (optional)", Text = _selectedDetail.Remarks };
        var body = new StackPanel { Width = 360, Spacing = 12 };
        body.Children.Add(combo);
        body.Children.Add(gradPanel);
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
            int? gradSem = gradSemCombo.SelectedItem is ComboBoxItem gsi && int.TryParse(gsi.Tag?.ToString(), out var gs) ? gs : null;
            var res = await _studentService.UpdateStatusAsync(
                _selectedDetail.Id,
                statusKey,
                remarksBox.Text.Trim(),
                string.IsNullOrWhiteSpace(gradYearBox.Text) ? null : gradYearBox.Text.Trim(),
                gradSem);
            ShowActionResult(res);
            if (res.IsSuccess) await LoadStudentsAsync(_selectedDetail.Id);
        }
    }

    private async void MenuPlaceHold_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null) return;

        var titleBox = new TextBox { Header = "Hold Title *", PlaceholderText = "e.g. Unpaid balance or missing credentials" };
        var officeCombo = new ComboBox { Header = "Office", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var off in _options?.HoldOffices ?? [new("registrar", "Registrar"), new("accounting", "Accounting"), new("library", "Library")])
        {
            officeCombo.Items.Add(new ComboBoxItem { Content = off.Label, Tag = off.Key });
        }
        officeCombo.SelectedIndex = 0;

        var severityCombo = new ComboBox { Header = "Severity", HorizontalAlignment = HorizontalAlignment.Stretch };
        severityCombo.Items.Add(new ComboBoxItem { Content = "Blocking (restricts student actions)", Tag = "blocking" });
        severityCombo.Items.Add(new ComboBoxItem { Content = "Warning (advisory only)", Tag = "warning" });
        severityCombo.SelectedIndex = 0;

        var reasonBox = new TextBox { Header = "Details / Reason", PlaceholderText = "Optional explanation" };
        var blockEnrollCheck = new CheckBox { Content = "Block Enrollment", IsChecked = true };
        var blockAddDropCheck = new CheckBox { Content = "Block Add / Drop", IsChecked = true };
        var blockGradesCheck = new CheckBox { Content = "Block Grade Release", IsChecked = true };

        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var body = new StackPanel { Width = 390, Spacing = 10 };
        body.Children.Add(errBar);
        body.Children.Add(titleBox);
        body.Children.Add(officeCombo);
        body.Children.Add(severityCombo);
        body.Children.Add(reasonBox);
        body.Children.Add(blockEnrollCheck);
        body.Children.Add(blockAddDropCheck);
        body.Children.Add(blockGradesCheck);

        var dialog = new ContentDialog
        {
            Title = $"Place Hold · {_selectedDetail.FullName}",
            Content = body,
            PrimaryButtonText = "Place Hold",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                args.Cancel = true;
                errBar.Message = "Hold Title is required before placing a hold.";
                errBar.IsOpen = true;
                titleBox.Focus(FocusState.Programmatic);
            }
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var detail = _selectedDetail;
            var office = officeCombo.SelectedItem is ComboBoxItem oi ? (oi.Tag?.ToString() ?? "registrar") : "registrar";
            var severity = severityCombo.SelectedItem is ComboBoxItem si ? (si.Tag?.ToString() ?? "blocking") : "blocking";

            using var progress = _feedback.BeginProgress("Placing Hold", $"Recording hold on {detail.FullName}...");
            var res = await _studentService.PlaceHoldAsync(
                detail.Id,
                titleBox.Text.Trim(),
                office,
                severity,
                reasonBox.Text.Trim(),
                blockEnrollCheck.IsChecked == true,
                blockAddDropCheck.IsChecked == true,
                blockGradesCheck.IsChecked == true);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Hold placed on {detail.FullName}.";
                progress.CompleteSuccess("Hold Placed", ok);
                SetActionInfoBarOnly(InfoBarSeverity.Success, ok);
                await LoadStudentsAsync(detail.Id, isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not place hold.";
                progress.CompleteError("Hold Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
            }
        }
    }

    private async void MenuPortalAccount_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null) return;
        var detail = _selectedDetail;
        var mode = detail.LinkedUser is null ? "create" : "repair";
        await ActionModalHelper.RunButtonBusyAsync(sender as Button, mode == "create" ? "Provisioning..." : "Resyncing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Portal Account", $"Syncing portal access for {detail.FullName}...");
            var res = await _studentService.ProvisionPortalAccountAsync(detail.Id, detail.Email, mode, PortalSendResetCheckBox.IsChecked == true);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Portal account synced for {detail.FullName}.";
                progress.CompleteSuccess("Portal Account Ready", ok);
                SetActionInfoBarOnly(InfoBarSeverity.Success, ok);
                await LoadStudentsAsync(detail.Id, isSoftRefresh: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Portal provisioning failed.";
                progress.CompleteError("Portal Action Failed", err);
                SetActionInfoBarOnly(InfoBarSeverity.Error, err);
            }
        });
    }

    private async void MenuArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStudentId is not null)
        {
            var name = _selectedDetail?.FullName ?? (_viewMode == "split" ? MasterDetailNameText.Text : DetailNameText.Text);
            await ConfirmAndTrashStudentAsync(_selectedStudentId, string.IsNullOrWhiteSpace(name) ? "this student" : name);
        }
    }

    private async Task ConfirmAndTrashStudentAsync(string studentId, string fullName)
    {
        var dialog = new ContentDialog
        {
            Title = "Move Student to Trash?",
            Content = $"{fullName} will be moved to the Trashed queue and can be restored anytime.",
            PrimaryButtonText = "Move to Trash",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            var res = await _studentService.ArchiveStudentAsync(studentId);
            ShowPageActionResult(res);
            if (res.IsSuccess)
            {
                if (_selectedStudentId == studentId)
                {
                    _selectedStudentId = null;
                    InspectorSplitView.IsPaneOpen = false;
                }
                await LoadStudentsAsync();
            }
        }
    }

    private async void MenuRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStudentId is null) return;
        var res = await _studentService.RestoreStudentAsync(_selectedStudentId);
        ShowPageActionResult(res);
        if (res.IsSuccess)
        {
            _selectedStudentId = null;
            InspectorSplitView.IsPaneOpen = false;
            await LoadStudentsAsync();
        }
    }

    private async void MenuForceDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStudentId is not null)
        {
            var name = _selectedDetail?.FullName ?? (_viewMode == "split" ? MasterDetailNameText.Text : DetailNameText.Text);
            await ConfirmAndForceDeleteStudentAsync(_selectedStudentId, string.IsNullOrWhiteSpace(name) ? "this student" : name);
        }
    }

    private async Task ConfirmAndForceDeleteStudentAsync(string studentId, string fullName)
    {
        var confirmBox = new TextBox { Header = "Type DELETE to confirm permanent deletion", PlaceholderText = "DELETE" };
        var body = new StackPanel { Width = 380, Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = $"This permanently deletes {fullName} and associated records. This cannot be undone.",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(confirmBox);

        var dlg = new ContentDialog
        {
            Title = "Permanently Delete Student?",
            Content = body,
            PrimaryButtonText = "Delete Permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot,
        };
        confirmBox.TextChanged += (_, _) => dlg.IsPrimaryButtonEnabled = confirmBox.Text.Trim() == "DELETE";

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var res = await _studentService.ForceDeleteStudentAsync(studentId);
            ShowPageActionResult(res);
            if (res.IsSuccess)
            {
                if (_selectedStudentId == studentId)
                {
                    _selectedStudentId = null;
                    InspectorSplitView.IsPaneOpen = false;
                }
                await LoadStudentsAsync();
            }
        }
    }

    // ========================================================================
    // Full Bulk Action Bar (Parity with data-table.tsx)
    // ========================================================================

    private void SelectModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        _isMultiSelectMode = SelectModeToggle.IsChecked == true;
        var mode = _isMultiSelectMode ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        StudentsListView.SelectionMode = mode;
        StudentsGridView.SelectionMode = mode;
        if (_isMultiSelectMode)
        {
            InspectorSplitView.IsPaneOpen = false;
        }
        UpdateBulkBarButtons();
        UpdateBulkSelectionState();
    }

    private void BulkDeselectAll_Click(object sender, RoutedEventArgs e)
    {
        StudentsListView.SelectedItems.Clear();
        StudentsGridView.SelectedItems.Clear();
        UpdateBulkSelectionState();
    }

    private void UpdateBulkBarButtons()
    {
        var isTrashed = _activeTriage == "trashed";
        BulkPublishGradesButton.Visibility = isTrashed ? Visibility.Collapsed : Visibility.Visible;
        BulkPromoteButton.Visibility = isTrashed ? Visibility.Collapsed : Visibility.Visible;
        BulkTrashMenuItem.Visibility = isTrashed ? Visibility.Collapsed : Visibility.Visible;
        BulkRestoreButton.Visibility = isTrashed ? Visibility.Visible : Visibility.Collapsed;
    }

    private List<StudentDirectoryItemDto> GetSelectedStudents()
    {
        var source = _viewMode == "grid" ? StudentsGridView.SelectedItems : StudentsListView.SelectedItems;
        var list = new List<StudentDirectoryItemDto>();
        foreach (var item in source)
        {
            if (item is FrameworkElement fe && fe.Tag is StudentDirectoryItemDto s)
            {
                list.Add(s);
            }
        }
        return list;
    }

    private List<int> GetSelectedStudentNumericIds()
    {
        var ids = new List<int>();
        foreach (var s in GetSelectedStudents())
        {
            if (int.TryParse(s.Id, out var numericId))
            {
                ids.Add(numericId);
            }
        }
        return ids;
    }

    private void UpdateBulkSelectionState()
    {
        var count = _isMultiSelectMode ? GetSelectedStudents().Count : 0;
        BulkSelectionCountText.Text = $"{count} selected";
        BulkActionBar.Visibility = _isMultiSelectMode && count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void BulkClearButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("clear");

    private async void BulkUnclearButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("unclear");

    private async void BulkPublishComplete_Click(object sender, RoutedEventArgs e) => await ConfirmAndBulkPublishAsync(force: false);

    private async void BulkForcePublish_Click(object sender, RoutedEventArgs e) => await ConfirmAndBulkPublishAsync(force: true);

    private async void BulkRemindDocsButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedStudentNumericIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Students Selected", "Select at least one student first.");
            return;
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Send Document Reminders ({ids.Count})?",
            $"Queue missing-document reminder emails for {ids.Count} selected student(s)?",
            "Send Reminders"))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Sending...", async () =>
        {
            using var progress = _feedback.BeginProgress("Sending Reminders", $"Notifying {ids.Count} student(s)...");
            var res = await _studentService.SendBulkDocumentRemindersAsync(ids);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Sent reminders to {ids.Count} student(s).";
                progress.CompleteSuccess("Reminders Sent", ok);
                SetPageInfoBarOnly(InfoBarSeverity.Success, ok);
                SelectModeToggle.IsChecked = false;
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not send document reminders.";
                progress.CompleteError("Reminder Failed", err);
                SetPageInfoBarOnly(InfoBarSeverity.Error, err);
            }
        });
    }

    private async void BulkPortalButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("provision_portal");

    private async void BulkEmailButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedStudentNumericIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Students Selected", "Select at least one student first.");
            return;
        }

        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var subjectBox = new TextBox
        {
            Header = "Subject *",
            Text = "Important Update Regarding Your Student Record",
        };
        var msgBox = new TextBox
        {
            Header = "Message *",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 140,
            Text = "We are writing to inform you of an important update to your student record. Please review your portal at your earliest convenience and contact the Registrar's Office if any details require clarification.",
        };

        var body = new StackPanel { Width = 440, Spacing = 10 };
        body.Children.Add(errBar);
        body.Children.Add(new TextBlock
        {
            Text = $"Sending email to {ids.Count} selected student(s).",
            Style = (Style)Application.Current.Resources["KoCaptionMutedStyle"],
        });
        body.Children.Add(subjectBox);
        body.Children.Add(msgBox);

        var dlg = new ContentDialog
        {
            Title = "Send Bulk Email",
            Content = body,
            PrimaryButtonText = "Send Email",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(subjectBox.Text) || string.IsNullOrWhiteSpace(msgBox.Text))
            {
                args.Cancel = true;
                errBar.Message = "Both email subject and message are required.";
                errBar.IsOpen = true;
            }
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Sending...", async () =>
            {
                using var progress = _feedback.BeginProgress("Sending Bulk Email", $"Queuing message for {ids.Count} student(s)...");
                var res = await _studentService.SendBulkEmailAsync(ids, subjectBox.Text.Trim(), msgBox.Text.Trim());
                if (res.IsSuccess)
                {
                    var ok = res.Data ?? $"Queued email to {ids.Count} student(s).";
                    progress.CompleteSuccess("Bulk Email Queued", ok);
                    SetPageInfoBarOnly(InfoBarSeverity.Success, ok);
                    SelectModeToggle.IsChecked = false;
                }
                else
                {
                    var err = res.ErrorMessage ?? "Could not send bulk email.";
                    progress.CompleteError("Email Failed", err);
                    SetPageInfoBarOnly(InfoBarSeverity.Error, err);
                }
            });
        }
    }

    private async void BulkExportButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedStudents();
        if (selected.Count == 0) return;

        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("Student ID,Full Name,Email,Phone,Program,Year Level,Status,Docs,Balance,Cleared,Portal Account");
            foreach (var s in selected)
            {
                sb.AppendLine(string.Join(",", new[]
                {
                    Csv(s.StudentId), Csv(s.FullName), Csv(s.Email), Csv(s.Phone),
                    Csv(s.Program), Csv(s.YearLevel), Csv(s.Status), Csv(s.DocsBadgeText),
                    s.Balance.ToString("F2", CultureInfo.InvariantCulture),
                    s.IsCleared ? "Cleared" : "Not Cleared",
                    s.HasPortalAccount ? "Linked" : "Not Provisioned",
                }));
            }

            var path = await DesktopFilePickerService.SaveTextWithPickerAsync(
                sb.ToString(),
                $"KoAkademy_Students_{DateTime.Now:yyyyMMdd_HHmm}.csv",
                xamlRoot: XamlRoot,
                ownerWindow: App.MainWindowInstance,
                fileTypeLabel: "CSV (Comma delimited)",
                extension: ".csv");
            if (string.IsNullOrWhiteSpace(path)) return;
            var fileName = Path.GetFileName(path);
            SetPageInfoBarOnly(InfoBarSeverity.Success, $"Exported {selected.Count} student(s) to {path}");
            _feedback.ShowSuccess("Students Exported", $"Exported {selected.Count} student(s) to {fileName}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(path));
        }
        catch (Exception ex)
        {
            ShowPageActionResult(ApiResult<string>.Failure($"Could not export students CSV: {ex.Message}"));
        }
    }

    private async void BulkArchiveButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedStudentNumericIds();
        if (ids.Count == 0) return;
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Move {ids.Count} Student(s) to Trash?",
            $"Archive {ids.Count} selected student record(s) to the Trashed queue?",
            "Move to Trash",
            consequenceNote: "Archived students can be restored later from the Trashed triage queue.",
            isDanger: true))
        {
            return;
        }
        await ExecuteBulkAsync("archive");
    }

    private async void BulkRestoreButton_Click(object sender, RoutedEventArgs e) => await ExecuteBulkAsync("restore");

    private async void BulkForceDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var ids = GetSelectedStudentNumericIds();
        if (ids.Count == 0) return;

        var expected = $"PERMANENTLY DELETE {ids.Count} STUDENT{(ids.Count == 1 ? "" : "S")}";
        var confirmBox = new TextBox { Header = $"Type \"{expected}\" to confirm", PlaceholderText = expected };
        var body = new StackPanel { Width = 440, Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = $"This will permanently delete {ids.Count} student record(s) and cannot be undone.",
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(confirmBox);

        var dlg = new ContentDialog
        {
            Title = "Force Delete Selected Students?",
            Content = body,
            PrimaryButtonText = "Force Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            IsPrimaryButtonEnabled = false,
            XamlRoot = XamlRoot,
        };
        confirmBox.TextChanged += (_, _) => dlg.IsPrimaryButtonEnabled = confirmBox.Text.Trim() == expected;

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            await ExecuteBulkAsync("force_delete", confirmText: expected);
        }
    }

    private async Task ConfirmAndBulkPublishAsync(bool force)
    {
        var ids = GetSelectedStudentNumericIds();
        if (ids.Count == 0) return;

        var dlg = new ContentDialog
        {
            Title = force ? "Force Publish Available Grades?" : "Publish Complete Grades?",
            Content = force
                ? $"Release available admin-entered grades for {ids.Count} selected student(s) even when some subjects are still ungraded?"
                : $"Publish complete current-semester grades for {ids.Count} selected student(s)?",
            PrimaryButtonText = force ? "Force Publish" : "Publish Grades",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            await ExecuteBulkAsync(force ? "force_publish_grades" : "publish_grades", force: force);
        }
    }

    private async Task ExecuteBulkAsync(
        string action,
        string? status = null,
        int? targetYearLevel = null,
        bool? force = null,
        string? confirmText = null)
    {
        var ids = GetSelectedStudentNumericIds();
        if (ids.Count == 0)
        {
            _feedback.ShowWarning("No Students Selected", "Select at least one valid student record first.");
            return;
        }

        BulkActionBar.IsHitTestVisible = false;
        BulkActionBar.Opacity = 0.65;
        using var progress = _feedback.BeginProgress("Applying Bulk Action", $"Updating {ids.Count} selected student(s)...");
        try
        {
            var res = await _studentService.RunBulkActionAsync(ids, action, status, null, targetYearLevel, force, confirmText);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Updated {ids.Count} student(s).";
                progress.CompleteSuccess("Bulk Update Complete", ok);
                SetPageInfoBarOnly(InfoBarSeverity.Success, ok);
                SelectModeToggle.IsChecked = false;
                await LoadStudentsAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Bulk action failed.";
                progress.CompleteError("Bulk Action Failed", err);
                SetPageInfoBarOnly(InfoBarSeverity.Error, err);
            }
        }
        finally
        {
            BulkActionBar.IsHitTestVisible = true;
            BulkActionBar.Opacity = 1.0;
        }
    }

    // ========================================================================
    // Toolbar Events (Filters, Sort, View Switcher, Pagination, Search)
    // ========================================================================

    private async void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressFilters) return;

        _selectedCourseId = ProgramFilterComboBox.SelectedItem is ComboBoxItem c ? (c.Tag?.ToString() ?? "all") : "all";
        _selectedStatus = StatusFilterComboBox.SelectedItem is ComboBoxItem st ? (st.Tag?.ToString() ?? "all") : "all";
        _selectedType = TypeFilterComboBox.SelectedItem is ComboBoxItem tp ? (tp.Tag?.ToString() ?? "all") : "all";
        _selectedYear = YearFilterComboBox.SelectedItem is ComboBoxItem yr ? (yr.Tag?.ToString() ?? "all") : "all";
        _selectedTermEnroll = TermEnrollFilterComboBox.SelectedItem is ComboBoxItem te ? (te.Tag?.ToString() ?? "all") : "all";
        _selectedClearance = ClearanceFilterComboBox.SelectedItem is ComboBoxItem cl ? (cl.Tag?.ToString() ?? "all") : "all";
        _selectedScholarship = ScholarshipFilterComboBox.SelectedItem is ComboBoxItem sc ? (sc.Tag?.ToString() ?? "all") : "all";
        _selectedIndigenous = IndigenousFilterComboBox.SelectedItem is ComboBoxItem ip ? (ip.Tag?.ToString() ?? "all") : "all";

        SyncAllFilterControlsFromState();
        _currentPage = 1;
        await LoadStudentsAsync(isSoftRefresh: true);
    }

    private async void MasterFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressFilters) return;

        _selectedCourseId = MasterProgramFilterCombo.SelectedItem is ComboBoxItem c ? (c.Tag?.ToString() ?? "all") : "all";
        _selectedStatus = MasterStatusFilterCombo.SelectedItem is ComboBoxItem st ? (st.Tag?.ToString() ?? "all") : "all";
        _selectedType = MasterTypeFilterCombo.SelectedItem is ComboBoxItem tp ? (tp.Tag?.ToString() ?? "all") : "all";
        _selectedYear = MasterYearFilterCombo.SelectedItem is ComboBoxItem yr ? (yr.Tag?.ToString() ?? "all") : "all";
        _selectedTermEnroll = MasterTermFilterCombo.SelectedItem is ComboBoxItem te ? (te.Tag?.ToString() ?? "all") : "all";
        _selectedClearance = MasterClearanceFilterCombo.SelectedItem is ComboBoxItem cl ? (cl.Tag?.ToString() ?? "all") : "all";
        _selectedScholarship = MasterScholarshipFilterCombo.SelectedItem is ComboBoxItem sc ? (sc.Tag?.ToString() ?? "all") : "all";
        _selectedIndigenous = MasterIndigenousFilterCombo.SelectedItem is ComboBoxItem ip ? (ip.Tag?.ToString() ?? "all") : "all";

        SyncAllFilterControlsFromState();
        _currentPage = 1;
        await LoadStudentsAsync(isSoftRefresh: true);
    }

    private async void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressFilters) return;
        if (SortComboBox.SelectedItem is ComboBoxItem item && item.Tag is string raw)
        {
            var parts = raw.Split(':');
            _sortField = parts[0];
            _sortDir = parts.Length > 1 ? parts[1] : "desc";
            SyncAllFilterControlsFromState();
            _currentPage = 1;
            await LoadStudentsAsync(isSoftRefresh: true);
        }
    }

    private async void MasterSortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady || _suppressFilters) return;
        if (MasterSortComboBox.SelectedItem is ComboBoxItem item && item.Tag is string raw)
        {
            var parts = raw.Split(':');
            _sortField = parts[0];
            _sortDir = parts.Length > 1 ? parts[1] : "desc";
            SyncAllFilterControlsFromState();
            _currentPage = 1;
            await LoadStudentsAsync(isSoftRefresh: true);
        }
    }

    private void SyncViewModeButtons()
    {
        var primaryStyle = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        void ApplyPill(Button btn, bool active)
        {
            if (active)
            {
                btn.ClearValue(Button.BackgroundProperty);
                btn.Style = primaryStyle;
            }
            else
            {
                btn.Style = null;
                btn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
        }

        ApplyPill(SplitViewModeButton, _viewMode == "split");
        ApplyPill(TableViewModeButton, _viewMode == "list");
        ApplyPill(CardsViewModeButton, _viewMode == "grid");
        ListViewModeToggle.IsChecked = _viewMode == "list";
        GridViewModeToggle.IsChecked = _viewMode == "grid";
    }

    private async void SplitViewModeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewMode == "split") return;
        _viewMode = "split";
        InspectorSplitView.IsPaneOpen = false;
        if (_isMultiSelectMode)
        {
            SelectModeToggle.IsChecked = false;
        }
        SyncViewModeButtons();
        RenderStudents();
        if (_students.Count > 0)
        {
            var match = _students.FirstOrDefault(s => s.Id == _selectedStudentId) ?? _students[0];
            await SelectMasterStudentAsync(match);
        }
    }

    private void ListViewModeToggle_Click(object sender, RoutedEventArgs e)
    {
        _viewMode = "list";
        SyncViewModeButtons();
        RenderStudents();
    }

    private void GridViewModeToggle_Click(object sender, RoutedEventArgs e)
    {
        _viewMode = "grid";
        SyncViewModeButtons();
        RenderStudents();
    }

    private async void ResetFiltersButton_Click(object sender, RoutedEventArgs e)
    {
        _activeTriage = "all";
        _suppressSearchSync = true;
        SearchBox.Text = string.Empty;
        MasterSearchBox.Text = string.Empty;
        _suppressSearchSync = false;

        _selectedCourseId = _selectedStatus = _selectedType = _selectedYear = _selectedTermEnroll = _selectedClearance = _selectedScholarship = _selectedIndigenous = "all";
        _sortField = "created_at";
        _sortDir = "desc";
        _currentPage = 1;

        SyncAllFilterControlsFromState();
        UpdateBulkBarButtons();
        BuildTriageRail();
        BuildMasterTriageChips();
        await LoadStudentsAsync(isSoftRefresh: true);
    }

    private async void PerPageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (PerPageComboBox.SelectedItem is ComboBoxItem ci && int.TryParse(ci.Tag?.ToString(), out var n) && n != _perPage)
        {
            _perPage = n;
            _currentPage = 1;
            await LoadStudentsAsync(isSoftRefresh: true);
        }
    }

    private async void PrevPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage > 1)
        {
            _currentPage--;
            await LoadStudentsAsync(isSoftRefresh: true);
        }
    }

    private async void NextPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage < _lastPage)
        {
            _currentPage++;
            await LoadStudentsAsync(isSoftRefresh: true);
        }
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!_isReady || _suppressSearchSync || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        _suppressSearchSync = true;
        MasterSearchBox.Text = sender.Text;
        _suppressSearchSync = false;
        await TriggerDebouncedSearchAsync();
    }

    private async void MasterSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!_isReady || _suppressSearchSync || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput)
        {
            return;
        }

        _suppressSearchSync = true;
        SearchBox.Text = sender.Text;
        _suppressSearchSync = false;
        await TriggerDebouncedSearchAsync();
    }

    private async Task TriggerDebouncedSearchAsync()
    {
        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        try
        {
            await Task.Delay(250, ct);
            _currentPage = 1;
            await LoadStudentsAsync(isSoftRefresh: true, ct: ct, isSearchTyping: true);
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        _studentService.InvalidateCaches();
        await LoadStudentsAsync(_selectedStudentId, bypassCache: true);
    }

    // ========================================================================
    // Shared Utility Helpers
    // ========================================================================

    private void CopyToClipboard(string value, string toastMsg)
    {
        try
        {
            var pkg = new DataPackage();
            pkg.SetText(value);
            Clipboard.SetContent(pkg);
            ShowPageActionResult(ApiResult<string>.Success(toastMsg));
        }
        catch
        {
        }
    }

    private void SetActionInfoBarOnly(InfoBarSeverity severity, string message)
    {
        if (_viewMode == "split")
        {
            MasterActionInfoBar.Severity = severity;
            MasterActionInfoBar.Message = message;
            MasterActionInfoBar.IsOpen = true;
        }
        else if (InspectorSplitView.IsPaneOpen)
        {
            ActionInfoBar.Severity = severity;
            ActionInfoBar.Message = message;
            ActionInfoBar.IsOpen = true;
        }
        else
        {
            SetPageInfoBarOnly(severity, message);
        }
    }

    private void SetPageInfoBarOnly(InfoBarSeverity severity, string message)
    {
        PageActionInfoBar.Severity = severity;
        PageActionInfoBar.Message = message;
        PageActionInfoBar.IsOpen = true;
    }

    private void ShowActionResult(ApiResult<string> result)
    {
        var severity = result.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        var message = result.IsSuccess ? (result.Data ?? "Saved.") : (result.ErrorMessage ?? "Action failed.");

        SetActionInfoBarOnly(severity, message);
        _feedback.Show(severity, message, result.IsSuccess ? "Student Updated" : "Student Action Failed");
    }

    private void ShowPageActionResult(ApiResult<string> result)
    {
        var severity = result.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        var message = result.IsSuccess ? (result.Data ?? "Saved.") : (result.ErrorMessage ?? "Action failed.");

        SetPageInfoBarOnly(severity, message);
        _feedback.Show(severity, message, result.IsSuccess ? "Students Updated" : "Student Action Failed");
    }

    private TextBlock CreateMutedLabel(string text) =>
        new()
        {
            Text = text,
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

    private static string Fallback(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string JoinNonEmpty(string separator, params string?[] values)
    {
        var filtered = values.Where(v => !string.IsNullOrWhiteSpace(v)).ToArray();
        return filtered.Length == 0 ? "—" : string.Join(separator, filtered);
    }

    private static string Csv(string? value)
    {
        var v = value ?? string.Empty;
        return v.Contains(',') || v.Contains('"') || v.Contains('\n')
            ? $"\"{v.Replace("\"", "\"\"")}\""
            : v;
    }
}
