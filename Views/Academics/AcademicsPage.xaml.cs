using System.Globalization;
using System.IO;
using System.Text;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Students;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace KoAkademyDesktop.Views.Academics;

public sealed record AcademicsNavArgs(string? InitialQuery = null, string? OpenClassId = null);

public sealed partial class AcademicsPage : Page
{
    private readonly ClassManagementService _classService;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private ClassesWorkspaceSnapshot? _snapshot;
    private List<EnrichedClassRow> _filteredClasses = [];
    private List<EnrichedClassRow> _pageClasses = [];

    // Navigation & View States
    private bool _isFacultyMode;
    private bool _isPlannerOpen;
    private string _viewMode = "ledger";          // "ledger" | "cards" | "studio"
    private int _currentPage = 1;
    private int _pageSize = 20;
    private string _sortKey = "id:desc";

    // Filter & Triage State
    private bool _filterNeedsFaculty;
    private bool _filterNoSchedule;
    private bool _filterOverCapacity;
    private bool _filterConflicts;
    private string _filterClassification = "all";
    private string _filterDelivery = "all";
    private string _filterFaculty = "all";
    private string _filterRoom = "all";
    private string _filterDay = "all";
    private string _filterSeatStatus = "all";
    private string _searchText = string.Empty;
    private string _facultySearchText = string.Empty;

    // Selection, Expansion & Docked Dual-Mode Studio State
    private readonly HashSet<string> _selectedClassIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _expandedClassIds = [];
    private readonly Dictionary<int, List<ClassEnrollmentResourceDto>> _inlineRosterCache = [];
    private readonly HashSet<int> _inlineRosterLoading = [];
    private readonly Dictionary<int, string> _inlineRosterStatusFilter = [];
    private readonly Dictionary<int, string> _inlineRosterSearch = [];

    private int? _activeStudioClassId;
    private string _studioMode = "details";       // "details" | "schedule"
    private bool _suppressInspectorTabEvent;
    private int? _editingScheduleId;

    // Section Rebalancer Studio State
    private string? _sectionStudioSubjectCode;
    private readonly List<StagedSectionMove> _stagedMoves = [];
    private readonly Dictionary<int, string> _sectionSearchTerms = [];

    // Async / Event Guards
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _searchDebounceCts;
    private bool _suppressFilterEvents;
    private string? _pendingInitialQuery;
    private string? _pendingOpenClassId;

    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    public AcademicsPage()
    {
        InitializeComponent();

        _classService = App.Services.GetRequiredService<ClassManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        Loaded += AcademicsPage_Loaded;
        Unloaded += AcademicsPage_Unloaded;
        ActualThemeChanged += AcademicsPage_ActualThemeChanged;
        SizeChanged += AcademicsPage_SizeChanged;
        KeyDown += AcademicsPage_KeyDown;
        CampusTimetableControl.SubjectClicked += CampusTimetableControl_SubjectClicked;
        QuickDetailsEditor.SaveRequested += QuickDetailsEditor_SaveRequested;
        QuickDetailsEditor.SavedSuccessfully += QuickDetailsEditor_SavedSuccessfully;
    }

    private void AcademicsPage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveChrome(e.NewSize.Width);
    }

    private void UpdateResponsiveChrome(double width)
    {
        if (width <= 0) return;

        // Dock Quick Edit Inspector side-by-side on wide windows; slide-over overlay on narrower windows
        ApplyStudioDockLayout(width);
    }

    private void ApplyStudioDockLayout(double width)
    {
        if (!_activeStudioClassId.HasValue)
        {
            StudioColumnDef.Width = new GridLength(0);
            StudioOverlayBackdrop.Visibility = Visibility.Collapsed;
            DualModeStudioPane.Visibility = Visibility.Collapsed;
            return;
        }

        var dockSideBySide = width >= 1220;
        if (dockSideBySide)
        {
            Grid.SetColumn(DualModeStudioPane, 1);
            Grid.SetColumnSpan(DualModeStudioPane, 1);
            StudioColumnDef.Width = new GridLength(420);
            StudioOverlayBackdrop.Visibility = Visibility.Collapsed;
        }
        else
        {
            StudioColumnDef.Width = new GridLength(0);
            Grid.SetColumn(DualModeStudioPane, 0);
            Grid.SetColumnSpan(DualModeStudioPane, 2);
            StudioOverlayBackdrop.Visibility = Visibility.Visible;
        }
        DualModeStudioPane.Visibility = Visibility.Visible;
    }

    private void StudioOverlayBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseStudio();

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is AcademicsNavArgs args)
        {
            _pendingInitialQuery = args.InitialQuery;
            _pendingOpenClassId = args.OpenClassId;
            _isFacultyMode = false;
            _isPlannerOpen = false;
            if (!string.IsNullOrWhiteSpace(args.InitialQuery) && ClassSearchBox is not null)
            {
                ClassSearchBox.Text = args.InitialQuery;
                _searchText = args.InitialQuery.Trim();
            }
        }
    }

    private async void AcademicsPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged -= Session_ContextChanged;
        _session.ContextChanged += Session_ContextChanged;
        UpdateHeaderContext();
        UpdateResponsiveChrome(ActualWidth);

        if (!string.IsNullOrWhiteSpace(ClassPageFeedback.PendingMessage))
        {
            ShowBanner(ClassPageFeedback.PendingMessage, InfoBarSeverity.Success);
            ClassPageFeedback.PendingMessage = null;
        }

        if (!string.IsNullOrWhiteSpace(_pendingInitialQuery))
        {
            _suppressFilterEvents = true;
            ClassSearchBox.Text = _pendingInitialQuery;
            _searchText = _pendingInitialQuery.Trim();
            _suppressFilterEvents = false;
            _pendingInitialQuery = null;
        }

        // Instant paint from memory cache if warm; avoid immediate duplicate reload
        if (_classService.TryGetCachedWorkspace(out var cached) && cached is not null)
        {
            ApplySnapshot(cached);
        }
        else
        {
            await LoadWorkspaceAsync(forceRefresh: false, isSoftRefresh: false);
        }

        if (!string.IsNullOrWhiteSpace(_pendingOpenClassId))
        {
            var openId = _pendingOpenClassId;
            _pendingOpenClassId = null;
            if (int.TryParse(openId, out var numericId))
            {
                var found = _snapshot?.Classes.FirstOrDefault(c => c.NumericId == numericId);
                if (found is not null)
                {
                    OpenClassDossierTab(found);
                }
            }
        }
    }

    private void AcademicsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _loadCts?.Cancel();
        _searchDebounceCts?.Cancel();
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void AcademicsPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (App.Services.GetRequiredService<ThemeService>().IsRefreshingTheme)
        {
            return;
        }

        UpdateTriageButtonHighlights();
        RenderCurrentView();
        if (_activeStudioClassId.HasValue)
        {
            RefreshStudioDisplay();
        }
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        if (_session.ConnectionState == ConnectionState.Offline)
        {
            return;
        }

        DispatcherQueue.TryEnqueue(async () =>
        {
            UpdateHeaderContext();
            _inlineRosterCache.Clear();
            _expandedClassIds.Clear();
            _selectedClassIds.Clear();
            _stagedMoves.Clear();
            ApplySnapshot(ClassManagementService.BuildWorkspaceSnapshot([], [], [], []));
            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: false);
        });
    }

    private void UpdateHeaderContext()
    {
        TermBadgeText.Text = string.IsNullOrWhiteSpace(_session.ActiveTermDisplay)
            ? "Current Term"
            : _session.ActiveTermDisplay;

        if (_isFacultyMode)
        {
            var facCount = _snapshot?.Faculty.Count ?? 0;
            SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {facCount:N0} teaching faculty";
            return;
        }

        if (_isPlannerOpen)
        {
            var roomCount = _snapshot?.Rooms.Count ?? 0;
            SubtitleText.Text = $"Campus room schedules across {roomCount:N0} room(s) · Click any block to open its class.";
            return;
        }

        if (_snapshot is { } snap)
        {
            var fillPct = snap.TotalCapacity > 0
                ? Math.Round(Math.Clamp((double)snap.TotalEnrolled / snap.TotalCapacity * 100.0, 0, 100))
                : 0;
            var parts = new List<string> { $"{snap.TotalClasses:N0} {(snap.TotalClasses == 1 ? "class" : "classes")}" };
            if (snap.CollegeCount > 0 && snap.ShsCount > 0)
            {
                parts.Add($"{snap.CollegeCount:N0} College · {snap.ShsCount:N0} SHS");
            }
            parts.Add($"{snap.TotalEnrolled:N0} / {snap.TotalCapacity:N0} seats ({fillPct:0}%)");
            SubtitleText.Text = string.Join(" · ", parts);
        }
        else
        {
            SubtitleText.Text = "Click Edit on any class for fast side-by-side editing, or click a class name to open its full dossier.";
        }
    }

    private void SetLocalBannerOnly(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        PageInfoBar.Message = message;
        PageInfoBar.Severity = severity;
        PageInfoBar.IsOpen = true;
    }

    private void ShowBanner(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        SetLocalBannerOnly(message, severity);
        _feedback.Show(severity, message);
    }

    // ───────────────────────────────────────────────────────────────────────
    // Keyboard Shortcuts (J / K step, E enroll, S schedule, / search, Esc, F5)
    // ───────────────────────────────────────────────────────────────────────

    private void AccelRefresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
    }

    private void AccelEscape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_isPlannerOpen)
        {
            _isPlannerOpen = false;
            UpdateTopLevelVisibility();
            args.Handled = true;
            return;
        }

        if (_activeStudioClassId.HasValue)
        {
            CloseStudio();
            args.Handled = true;
        }
    }

    private void AcademicsPage_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_isFacultyMode || _isPlannerOpen) return;
        if (KeyboardTriageHelper.ShouldIgnoreTriageKey(XamlRoot)) return;

        if (e.Key == (VirtualKey)191) // '/' key
        {
            ClassSearchBox.Focus(FocusState.Programmatic);
            e.Handled = true;
            return;
        }

        if (_pageClasses.Count == 0) return;

        switch (e.Key)
        {
            case VirtualKey.E:
                if (_viewMode != "ledger") SetViewMode("ledger");
                OpenStudio(_activeStudioClassId ?? _pageClasses[0].NumericId, "details");
                e.Handled = true;
                break;

            case VirtualKey.S:
                if (_viewMode != "ledger") SetViewMode("ledger");
                OpenStudio(_activeStudioClassId ?? _pageClasses[0].NumericId, "schedule");
                e.Handled = true;
                break;

            case VirtualKey.J:
            case VirtualKey.K:
            {
                var curIdx = _activeStudioClassId.HasValue
                    ? _pageClasses.FindIndex(c => c.NumericId == _activeStudioClassId.Value)
                    : -1;
                var nextIdx = e.Key == VirtualKey.J
                    ? (curIdx < 0 ? 0 : Math.Min(_pageClasses.Count - 1, curIdx + 1))
                    : (curIdx <= 0 ? 0 : curIdx - 1);
                if (_viewMode != "ledger") SetViewMode("ledger");
                OpenStudio(_pageClasses[nextIdx].NumericId, _studioMode);
                e.Handled = true;
                break;
            }
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // Data Loading & Snapshot Application
    // ───────────────────────────────────────────────────────────────────────

    private async Task LoadWorkspaceAsync(bool forceRefresh, bool isSoftRefresh)
    {
        _loadCts?.Cancel();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;

        if (isSoftRefresh)
        {
            TopProgressBar.Visibility = Visibility.Visible;
        }
        else
        {
            LoadingRing.IsActive = true;
            LoadingRing.Visibility = Visibility.Visible;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }

        var res = await _classService.GetWorkspaceSnapshotAsync(forceRefresh, ct);
        if (ct.IsCancellationRequested) return;

        TopProgressBar.Visibility = Visibility.Collapsed;
        LoadingRing.IsActive = false;
        LoadingRing.Visibility = Visibility.Collapsed;

        if (!res.IsSuccess || res.Data is null)
        {
            ShowBanner(res.ErrorMessage ?? "Could not load classes workspace.", InfoBarSeverity.Error);
            return;
        }

        ApplySnapshot(res.Data);
    }

    private void ApplySnapshot(ClassesWorkspaceSnapshot snap)
    {
        _snapshot = snap;
        PopulateFilterDropdowns(snap);
        UpdateKpiAndTriageRibbon(snap);
        RecomputeFilteredAndRender();

        if (_activeStudioClassId.HasValue)
        {
            RefreshStudioDisplay();
        }
        if (_isPlannerOpen)
        {
            RenderSchedulePlanner();
        }
        if (_isFacultyMode)
        {
            RenderFacultyList();
        }
    }

    private void PopulateFilterDropdowns(ClassesWorkspaceSnapshot snap)
    {
        _suppressFilterEvents = true;
        try
        {
            // Faculty Filter
            var prevFac = _filterFaculty;
            FacultyFilterCombo.Items.Clear();
            FacultyFilterCombo.Items.Add(new ComboBoxItem { Content = "All faculty", Tag = "all" });
            var facultyNames = snap.Classes
                .Select(c => c.FacultyName)
                .Where(n => !ClassManagementService.IsMissingValue(n))
                .Concat(snap.Faculty.Select(f => f.FullName))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var name in facultyNames)
            {
                FacultyFilterCombo.Items.Add(new ComboBoxItem { Content = name, Tag = name });
            }
            SelectComboByTag(FacultyFilterCombo, prevFac);

            // Room Filter & Studio Room Picker & Planner Room Picker
            var prevRoom = _filterRoom;
            RoomFilterCombo.Items.Clear();
            RoomFilterCombo.Items.Add(new ComboBoxItem { Content = "All rooms", Tag = "all" });

            var prevPlannerRoom = (PlannerRoomFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
            PlannerRoomFilterCombo.Items.Clear();
            PlannerRoomFilterCombo.Items.Add(new ComboBoxItem { Content = "All Campus Rooms", Tag = "all" });

            var prevSlotRoom = (SlotRoomCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            SlotRoomCombo.Items.Clear();
            SlotRoomCombo.Items.Add(new ComboBoxItem { Content = "Unassigned / TBA", Tag = "" });

            foreach (var room in snap.Rooms.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                RoomFilterCombo.Items.Add(new ComboBoxItem { Content = room.DisplayLabel, Tag = room.Name });
                PlannerRoomFilterCombo.Items.Add(new ComboBoxItem { Content = room.DisplayLabel, Tag = room.Id });
                SlotRoomCombo.Items.Add(new ComboBoxItem { Content = room.DisplayLabel, Tag = room.Id });
            }
            SelectComboByTag(RoomFilterCombo, prevRoom);
            SelectComboByTag(PlannerRoomFilterCombo, prevPlannerRoom);
            SelectComboByTag(SlotRoomCombo, prevSlotRoom ?? "");

            // Section Studio Subject Picker (prioritize subjects with 2-10 parallel sections first!)
            var subjectGroups = snap.Classes
                .GroupBy(c => c.SubjectCode, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count() is >= 2 and <= 10 ? 2 : (g.Count() >= 2 ? 1 : 0))
                .ThenByDescending(g => g.Sum(x => x.EnrolledCount))
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            SectionSubjectPicker.Items.Clear();
            foreach (var grp in subjectGroups)
            {
                var first = grp.First();
                SectionSubjectPicker.Items.Add(new ComboBoxItem
                {
                    Content = $"{grp.Key} — {first.SubjectTitle} ({grp.Count()} {(grp.Count() == 1 ? "sec" : "secs")})",
                    Tag = grp.Key,
                });
            }
            if (string.IsNullOrWhiteSpace(_sectionStudioSubjectCode) && subjectGroups.Count > 0)
            {
                _sectionStudioSubjectCode = subjectGroups[0].Key;
            }
            SelectComboByTag(SectionSubjectPicker, _sectionStudioSubjectCode ?? string.Empty);
        }
        finally
        {
            _suppressFilterEvents = false;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void UpdateKpiAndTriageRibbon(ClassesWorkspaceSnapshot snap)
    {
        UpdateHeaderContext();

        TriageNeedsFacultyCount.Text = snap.NeedsFacultyCount.ToString("N0");
        TriageNoScheduleCount.Text = snap.NoScheduleCount.ToString("N0");
        TriageOverCapCount.Text = snap.OverCapacityCount.ToString("N0");
        TriageConflictsCount.Text = snap.ConflictCount.ToString("N0");

        TriageNeedsFacultyBtn.Visibility = snap.NeedsFacultyCount > 0 || _filterNeedsFaculty ? Visibility.Visible : Visibility.Collapsed;
        TriageNoScheduleBtn.Visibility = snap.NoScheduleCount > 0 || _filterNoSchedule ? Visibility.Visible : Visibility.Collapsed;
        TriageOverCapBtn.Visibility = snap.OverCapacityCount > 0 || _filterOverCapacity ? Visibility.Visible : Visibility.Collapsed;
        TriageConflictsBtn.Visibility = snap.ConflictCount > 0 || _filterConflicts ? Visibility.Visible : Visibility.Collapsed;

        var anyIssueVisible = TriageNeedsFacultyBtn.Visibility == Visibility.Visible
            || TriageNoScheduleBtn.Visibility == Visibility.Visible
            || TriageOverCapBtn.Visibility == Visibility.Visible
            || TriageConflictsBtn.Visibility == Visibility.Visible;
        TriageStrip.Visibility = anyIssueVisible && _viewMode != "studio" ? Visibility.Visible : Visibility.Collapsed;

        UpdateTriageButtonHighlights();
    }

    private void UpdateTriageButtonHighlights()
    {
        ApplyTriagePillStyle(TriageNeedsFacultyBtn, _filterNeedsFaculty, "KoWarningSoftBrush", "KoWarningBrush");
        ApplyTriagePillStyle(TriageNoScheduleBtn, _filterNoSchedule, "KoInfoSoftBrush", "KoInfoBrush");
        ApplyTriagePillStyle(TriageOverCapBtn, _filterOverCapacity, "KoDangerSoftBrush", "KoDangerBrush");
        ApplyTriagePillStyle(TriageConflictsBtn, _filterConflicts, "KoDangerSoftBrush", "KoDangerBrush");
    }

    private void ApplyTriagePillStyle(Button btn, bool active, string softBgKey, string borderKey)
    {
        btn.Background = active ? BrushOf(softBgKey) : BrushOf("KoSurfaceCardBrush");
        btn.BorderBrush = active ? BrushOf(borderKey) : BrushOf("KoHairlineBorderBrush");
        btn.BorderThickness = new Thickness(1);
    }

    // ───────────────────────────────────────────────────────────────────────
    // Filtering, Sorting & Pagination
    // ───────────────────────────────────────────────────────────────────────

    private void RecomputeFilteredAndRender()
    {
        var all = _snapshot?.Classes ?? [];
        IEnumerable<EnrichedClassRow> q = all;

        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            var needle = _searchText.Trim();
            q = q.Where(c =>
                c.SubjectCode.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || c.SubjectTitle.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || c.Section.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || c.RecordTitle.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || c.FacultyName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || c.RoomName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || c.Base.ScheduleSummary.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }

        if (_filterClassification != "all")
        {
            q = q.Where(c => string.Equals(c.Classification, _filterClassification, StringComparison.OrdinalIgnoreCase));
        }

        if (_filterDelivery != "all")
        {
            q = q.Where(c => string.Equals(c.DeliveryMode, _filterDelivery, StringComparison.OrdinalIgnoreCase));
        }

        if (_filterFaculty != "all")
        {
            q = q.Where(c => string.Equals(c.FacultyName, _filterFaculty, StringComparison.OrdinalIgnoreCase));
        }

        if (_filterRoom != "all")
        {
            q = q.Where(c =>
                string.Equals(c.RoomName, _filterRoom, StringComparison.OrdinalIgnoreCase)
                || c.Schedules.Any(s => string.Equals(s.RoomName, _filterRoom, StringComparison.OrdinalIgnoreCase)));
        }

        if (_filterDay != "all")
        {
            q = q.Where(c => c.Schedules.Any(s => string.Equals(ScheduleConflictEngine.NormalizeDay(s.Day), _filterDay, StringComparison.OrdinalIgnoreCase)));
        }

        if (_filterSeatStatus == "open")
        {
            q = q.Where(c => c.Capacity == 0 || c.EnrolledCount < c.Capacity);
        }
        else if (_filterSeatStatus == "full")
        {
            q = q.Where(c => c.IsFull || c.IsOverCapacity);
        }
        else if (_filterSeatStatus == "empty")
        {
            q = q.Where(c => c.EnrolledCount == 0);
        }

        if (_filterNeedsFaculty) q = q.Where(c => c.NeedsFaculty);
        if (_filterNoSchedule) q = q.Where(c => c.NeedsSchedule);
        if (_filterOverCapacity) q = q.Where(c => c.IsOverCapacity || c.IsRoomOvercrowded);
        if (_filterConflicts) q = q.Where(c => c.HasAnyConflict);

        q = _sortKey switch
        {
            "id:asc" => q.OrderBy(c => c.NumericId),
            "title:asc" => q.OrderBy(c => c.SubjectCode, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Section, StringComparer.OrdinalIgnoreCase),
            "title:desc" => q.OrderByDescending(c => c.SubjectCode, StringComparer.OrdinalIgnoreCase).ThenByDescending(c => c.Section, StringComparer.OrdinalIgnoreCase),
            "faculty:asc" => q.OrderBy(c => c.FacultyName, StringComparer.OrdinalIgnoreCase),
            "faculty:desc" => q.OrderByDescending(c => c.FacultyName, StringComparer.OrdinalIgnoreCase),
            "enrolled:desc" => q.OrderByDescending(c => c.EnrolledCount).ThenBy(c => c.SubjectCode, StringComparer.OrdinalIgnoreCase),
            "enrolled:asc" => q.OrderBy(c => c.EnrolledCount).ThenBy(c => c.SubjectCode, StringComparer.OrdinalIgnoreCase),
            "fill:desc" => q.OrderByDescending(c => c.FillPercent).ThenByDescending(c => c.EnrolledCount),
            _ => q.OrderByDescending(c => c.NumericId),
        };

        _filteredClasses = q.ToList();

        var totalPages = Math.Max(1, (int)Math.Ceiling(_filteredClasses.Count / (double)_pageSize));
        if (_currentPage > totalPages) _currentPage = totalPages;
        if (_currentPage < 1) _currentPage = 1;

        var skip = (_currentPage - 1) * _pageSize;
        _pageClasses = _filteredClasses.Skip(skip).Take(_pageSize).ToList();

        // Update active filters badge & pagination UI
        var filterCount = 0;
        if (_filterClassification != "all") filterCount++;
        if (_filterDelivery != "all") filterCount++;
        if (_filterFaculty != "all") filterCount++;
        if (_filterRoom != "all") filterCount++;
        if (_filterDay != "all") filterCount++;
        if (_filterSeatStatus != "all") filterCount++;
        if (_sortKey != "id:desc") filterCount++;

        ToggleFiltersText.Text = filterCount > 0 ? $"Filters ({filterCount})" : "Filters";
        var anyFilter = filterCount > 0
            || _filterNeedsFaculty
            || _filterNoSchedule
            || _filterOverCapacity
            || _filterConflicts
            || !string.IsNullOrWhiteSpace(_searchText);
        ResetFiltersBtn.Visibility = anyFilter ? Visibility.Visible : Visibility.Collapsed;

        var from = _filteredClasses.Count == 0 ? 0 : skip + 1;
        var to = Math.Min(skip + _pageClasses.Count, _filteredClasses.Count);
        PaginationSummaryText.Text = $"Showing {from}–{to} of {_filteredClasses.Count:N0} classes";
        PageIndicatorText.Text = $"Page {_currentPage} / {totalPages}";
        PrevPageBtn.IsEnabled = _currentPage > 1;
        NextPageBtn.IsEnabled = _currentPage < totalPages;

        UpdateSelectAllCheckBoxState();
        UpdateBulkDockVisibility();
        RenderCurrentView();
    }

    private void RenderCurrentView()
    {
        if (_isFacultyMode || _isPlannerOpen) return;

        var isEmpty = _filteredClasses.Count == 0;
        EmptyStatePanel.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;

        LedgerContainerGrid.Visibility = !isEmpty && _viewMode == "ledger" ? Visibility.Visible : Visibility.Collapsed;
        CardsContainerScroll.Visibility = !isEmpty && _viewMode == "cards" ? Visibility.Visible : Visibility.Collapsed;
        SectionStudioScroll.Visibility = !isEmpty && _viewMode == "studio" ? Visibility.Visible : Visibility.Collapsed;
        PaginationBar.Visibility = _viewMode != "studio" ? Visibility.Visible : Visibility.Collapsed;
        ExitSectionStudioBtn.Visibility = _viewMode == "studio" ? Visibility.Visible : Visibility.Collapsed;
        ViewModeSwitcherHost.Visibility = _viewMode != "studio" ? Visibility.Visible : Visibility.Collapsed;
        if (_snapshot is not null)
        {
            var anyIssueVisible = TriageNeedsFacultyBtn.Visibility == Visibility.Visible
                || TriageNoScheduleBtn.Visibility == Visibility.Visible
                || TriageOverCapBtn.Visibility == Visibility.Visible
                || TriageConflictsBtn.Visibility == Visibility.Visible;
            TriageStrip.Visibility = anyIssueVisible && _viewMode != "studio" ? Visibility.Visible : Visibility.Collapsed;
        }

        if (isEmpty) return;

        if (_viewMode == "ledger")
        {
            RenderLedgerRows();
        }
        else if (_viewMode == "cards")
        {
            RenderCardsGrid();
        }
        else
        {
            RenderSectionStudio();
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // VIEW 1: Expandable Class Ledger (ExpandableClassLedger Parity)
    // ───────────────────────────────────────────────────────────────────────

    private void RenderLedgerRows()
    {
        LedgerRowsPanel.Children.Clear();
        const int padY = 10;

        foreach (var cls in _pageClasses)
        {
            var isExpanded = _expandedClassIds.Contains(cls.NumericId);
            var isSelected = _selectedClassIds.Contains(cls.Id);
            var isActiveStudio = _activeStudioClassId == cls.NumericId;

            var rowContainer = new StackPanel { Spacing = 0 };

            var accentKey = cls.IsOverCapacity || cls.FillPercent >= 95
                ? "KoDangerBrush"
                : (cls.FillPercent >= 80 ? "KoWarningBrush" : "KoSuccessBrush");

            var rowBg = isActiveStudio
                ? BrushOf("KoBrandAccentSoftBrush")
                : (isSelected ? BrushOf("KoSurfaceSubtleBrush") : BrushOf("KoWorkspaceSurfaceBrush"));

            var rowBorder = new Border
            {
                Padding = new Thickness(20, padY, 20, padY),
                Background = rowBg,
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.75, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });

            // Col 0: Selection Checkbox
            var cb = new CheckBox
            {
                MinWidth = 0,
                Padding = new Thickness(0),
                IsChecked = isSelected,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(cb, $"Select {cls.RecordTitle}");
            var capturedCls = cls;
            cb.Click += (_, _) =>
            {
                if (cb.IsChecked == true) _selectedClassIds.Add(capturedCls.Id);
                else _selectedClassIds.Remove(capturedCls.Id);
                UpdateSelectAllCheckBoxState();
                UpdateBulkDockVisibility();
            };
            Grid.SetColumn(cb, 0);
            grid.Children.Add(cb);

            // Col 1: Expand Chevron Button
            var expandBtn = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FontIcon
                {
                    FontSize = 10,
                    Glyph = isExpanded ? "\uE70D" : "\uE76C",
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                },
            };
            ToolTipService.SetToolTip(expandBtn, isExpanded ? "Collapse inline roster & grades" : "Expand inline roster & grades");
            AutomationProperties.SetName(expandBtn, $"Toggle Roster for {cls.RecordTitle}");
            expandBtn.Click += (_, _) => ToggleRowExpanded(capturedCls);
            Grid.SetColumn(expandBtn, 1);
            grid.Children.Add(expandBtn);

            // Col 2: Class Section Identity (Subject Code badge + Clickable Title + Delivery + Type)
            var idGrid = new Grid { ColumnSpacing = 9 };
            idGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            idGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var strip = new Border
            {
                Width = 3,
                Height = 36,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(cls.HasAnyConflict ? "KoDangerBrush" : accentKey),
            };
            Grid.SetColumn(strip, 0);
            idGrid.Children.Add(strip);

            var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var topLine = new FlowWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 3 };
            topLine.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, cls.SubjectCode, _searchText));

            var titleLink = new HyperlinkButton
            {
                Padding = new Thickness(2, 0, 2, 0),
                MinHeight = 0,
                VerticalAlignment = VerticalAlignment.Center,
                Content = EnterpriseVisualHelper.BuildHighlightedText(this, $"Sec {cls.Section}", _searchText, fontSize: 13, baseWeight: FontWeights.SemiBold),
            };
            ToolTipService.SetToolTip(titleLink, $"Open full Class Dossier for {cls.RecordTitle}");
            titleLink.Click += (_, _) => OpenClassDossierTab(capturedCls);
            topLine.Children.Add(titleLink);

            if (cls.IsOnline || string.Equals(cls.DeliveryMode, "Hybrid", StringComparison.OrdinalIgnoreCase))
            {
                topLine.Children.Add(CreateTagPill(cls.DeliveryMode, "KoInfoSoftBrush", "KoInfoBrush"));
            }

            if (cls.Classification == "shs")
            {
                topLine.Children.Add(CreateTagPill("SHS", "KoWarningSoftBrush", "KoWarningBrush"));
            }

            titleStack.Children.Add(topLine);
            titleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(
                this,
                cls.SubjectTitle,
                _searchText,
                fontSize: 11.5,
                defaultFgKey: "TextFillColorSecondaryBrush"));

            Grid.SetColumn(titleStack, 1);
            idGrid.Children.Add(titleStack);
            Grid.SetColumn(idGrid, 2);
            grid.Children.Add(idGrid);

            // Col 3: Faculty & Room
            var facRoomStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            if (cls.NeedsFaculty)
            {
                facRoomStack.Children.Add(CreateTagPill("Unassigned Faculty", "KoWarningSoftBrush", "KoWarningBrush"));
            }
            else
            {
                facRoomStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, cls.FacultyName, _searchText, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
            }

            var roomLine = new FlowWrapPanel { HorizontalSpacing = 5, VerticalSpacing = 3 };
            var roomDisplay = cls.IsOnline
                ? "Online Classroom"
                : (ClassManagementService.IsMissingValue(cls.RoomName) ? "Room TBA" : cls.RoomName);
            if (cls.PrimaryRoomCapacity.HasValue && !cls.IsOnline)
            {
                roomDisplay += $" ({cls.PrimaryRoomCapacity} cap)";
            }
            roomLine.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(
                this,
                roomDisplay,
                _searchText,
                fontSize: 11.5,
                defaultFgKey: cls.IsRoomOvercrowded ? "KoDangerBrush" : "TextFillColorSecondaryBrush"));
            if (cls.IsRoomOvercrowded)
            {
                roomLine.Children.Add(CreateTagPill("Room Full", "KoDangerSoftBrush", "KoDangerBrush"));
            }
            facRoomStack.Children.Add(roomLine);

            Grid.SetColumn(facRoomStack, 3);
            grid.Children.Add(facRoomStack);

            // Col 4: Schedule Chips & Health Badges
            var schedStack = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var chipsFlow = new FlowWrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4 };
            if (cls.ScheduleChips.Count > 0)
            {
                foreach (var chip in cls.ScheduleChips.Take(3))
                {
                    var chipText = $"{chip.DaysLabel} {chip.TimeLabel}";
                    var chipBorder = new Border
                    {
                        Padding = new Thickness(6, 1, 6, 2),
                        CornerRadius = new CornerRadius(4),
                        Background = BrushOf(chip.HasConflict ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush"),
                        BorderBrush = BrushOf(chip.HasConflict ? "KoDangerBrush" : "KoHairlineBorderBrush"),
                        BorderThickness = new Thickness(1),
                        Child = new TextBlock
                        {
                            Text = chipText,
                            FontFamily = MonoFont,
                            FontSize = 10.5,
                            Foreground = BrushOf(chip.HasConflict ? "KoDangerBrush" : "TextFillColorPrimaryBrush"),
                        },
                    };
                    chipsFlow.Children.Add(chipBorder);
                }
            }
            else if (!cls.NeedsSchedule)
            {
                chipsFlow.Children.Add(new TextBlock
                {
                    Text = cls.Base.ScheduleSummary,
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            else
            {
                chipsFlow.Children.Add(CreateTagPill("Unscheduled", "KoInfoSoftBrush", "KoInfoBrush"));
            }
            schedStack.Children.Add(chipsFlow);

            if (cls.ScheduledHours > 0 || cls.HasAnyConflict)
            {
                var healthRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                if (cls.ScheduledHours > 0)
                {
                    healthRow.Children.Add(CreateTagPill($"{cls.ScheduledHours:0.#}h/wk", "KoSuccessSoftBrush", "KoSuccessBrush", isMono: true));
                }
                if (cls.HasAnyConflict)
                {
                    var clashPill = CreateTagPill("Clash", "KoDangerSoftBrush", "KoDangerBrush");
                    ToolTipService.SetToolTip(clashPill, cls.ConflictSummary ?? "Schedule conflict detected");
                    healthRow.Children.Add(clashPill);
                }
                schedStack.Children.Add(healthRow);
            }

            Grid.SetColumn(schedStack, 4);
            grid.Children.Add(schedStack);

            // Col 5: Enrollment Capacity + Proportional Bar
            var capStack = new StackPanel
            {
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var capLabelRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right };
            capLabelRow.Children.Add(new TextBlock
            {
                Text = cls.CapacityLabel,
                FontFamily = MonoFont,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(cls.IsOverCapacity ? "KoDangerBrush" : "TextFillColorPrimaryBrush"),
            });
            capLabelRow.Children.Add(new TextBlock
            {
                Text = $"{Math.Round(cls.FillPercent)}%",
                FontFamily = MonoFont,
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            capStack.Children.Add(capLabelRow);
            capStack.Children.Add(EnterpriseVisualHelper.CreateMiniBar(this, cls.FillPercent, accentKey, width: 112));

            Grid.SetColumn(capStack, 5);
            grid.Children.Add(capStack);

            // Col 6: Actions (Quick Edit + Overflow Menu)
            var actionsPanel = BuildRowActionsPanel(cls);
            Grid.SetColumn(actionsPanel, 6);
            grid.Children.Add(actionsPanel);

            rowBorder.Child = grid;
            rowContainer.Children.Add(rowBorder);

            // Inline Expanded Roster & Grades Sub-Drawer
            if (isExpanded)
            {
                rowContainer.Children.Add(BuildInlineExpandedDrawer(cls));
            }

            LedgerRowsPanel.Children.Add(rowContainer);
        }
    }

    private StackPanel BuildRowActionsPanel(EnrichedClassRow cls)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var isEditing = _activeStudioClassId == cls.NumericId;
        var editBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Content = SemanticIconHelper.CreateActionContent("Edit", "\uE70F", SemanticIconTone.Blue, 11, 11.5, spacing: 5),
        };
        if (isEditing && Application.Current.Resources.TryGetValue("KoPrimaryButtonStyle", out var primaryStyleObj) && primaryStyleObj is Style primaryStyle)
        {
            editBtn.Style = primaryStyle;
            editBtn.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { FontSize = 11, Glyph = "\uE70F", Foreground = BrushOf("KoPrimaryButtonFgBrush") },
                    new TextBlock { Text = "Editing", FontSize = 11.5, FontWeight = FontWeights.SemiBold },
                },
            };
        }
        ToolTipService.SetToolTip(editBtn, "Quick edit class details & schedule (E)");
        AutomationProperties.SetName(editBtn, $"Edit {cls.RecordTitle}");
        editBtn.Click += (_, _) => OpenStudio(cls.NumericId, "details");
        panel.Children.Add(editBtn);

        var moreBtn = new Button
        {
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Content = SemanticIconHelper.CreateIcon("\uE712", SemanticIconTone.Blue, 12),
            Flyout = BuildClassActionMenu(cls),
        };
        AutomationProperties.SetName(moreBtn, $"More actions for {cls.RecordTitle}");
        panel.Children.Add(moreBtn);

        return panel;
    }

    private MenuFlyout BuildClassActionMenu(EnrichedClassRow cls)
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };

        var editDetails = SemanticIconHelper.CreateMenuItem("Edit Class Details", "\uE70F", SemanticIconTone.Blue);
        editDetails.Click += (_, _) => OpenStudio(cls.NumericId, "details");
        menu.Items.Add(editDetails);

        var schedItem = SemanticIconHelper.CreateMenuItem("Edit Schedule & Rooms", "\uE787", SemanticIconTone.Cyan);
        schedItem.Click += (_, _) => OpenStudio(cls.NumericId, "schedule");
        menu.Items.Add(schedItem);

        var viewDossier = SemanticIconHelper.CreateMenuItem("Open Full Class Dossier", "\uE8A7", SemanticIconTone.Blue);
        viewDossier.Click += (_, _) => OpenClassDossierTab(cls);
        menu.Items.Add(viewDossier);

        menu.Items.Add(new MenuFlyoutSeparator());

        var sectionItem = SemanticIconHelper.CreateMenuItem("Open in Section Rebalancer", "\uE81E", SemanticIconTone.Purple);
        sectionItem.Click += (_, _) => OpenInSectionStudio(cls);
        menu.Items.Add(sectionItem);

        var compareItem = SemanticIconHelper.CreateMenuItem("Compare Roster...", "\uE8AB", SemanticIconTone.Orange);
        compareItem.Click += async (_, _) => await OpenCompareDialogAsync(cls.NumericId, null);
        menu.Items.Add(compareItem);

        menu.Items.Add(new MenuFlyoutSeparator());

        var publishItem = SemanticIconHelper.CreateMenuItem("Publish Class Grades", "\uE724", SemanticIconTone.Emerald);
        publishItem.Click += async (_, _) => await PublishGradesForClassAsync(cls);
        menu.Items.Add(publishItem);

        var exportItem = SemanticIconHelper.CreateMenuItem("Export Roster CSV", "\uEDE1", SemanticIconTone.Amber);
        exportItem.Click += async (_, _) => await ExportClassRosterCsvAsync(cls);
        menu.Items.Add(exportItem);

        var webUrl = _classService.GetWebPortalUrl($"/administrators/classes/{cls.Id}");
        if (!string.IsNullOrWhiteSpace(webUrl))
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var webItem = SemanticIconHelper.CreateMenuItem("Open in Web Portal", "\uE774", SemanticIconTone.Teal);
            webItem.Click += async (_, _) => await Launcher.LaunchUriAsync(new Uri(webUrl));
            menu.Items.Add(webItem);
        }

        return menu;
    }

    // ───────────────────────────────────────────────────────────────────────
    // Inline Expandable Roster & Quick Grade Sub-Drawer (Ledger Row Expansion)
    // ───────────────────────────────────────────────────────────────────────

    private async void ToggleRowExpanded(EnrichedClassRow cls)
    {
        if (!_expandedClassIds.Add(cls.NumericId))
        {
            _expandedClassIds.Remove(cls.NumericId);
            RenderLedgerRows();
            return;
        }

        if (!_inlineRosterCache.ContainsKey(cls.NumericId))
        {
            _inlineRosterLoading.Add(cls.NumericId);
            RenderLedgerRows();

            var res = await _classService.GetClassEnrollmentsAsync(cls.NumericId);
            _inlineRosterLoading.Remove(cls.NumericId);
            if (res.IsSuccess && res.Data is not null)
            {
                _inlineRosterCache[cls.NumericId] = res.Data;
            }
            else
            {
                _inlineRosterCache[cls.NumericId] = [];
                ShowBanner(res.ErrorMessage ?? "Could not load inline roster.", InfoBarSeverity.Warning);
            }
        }

        RenderLedgerRows();
    }

    private Border BuildInlineExpandedDrawer(EnrichedClassRow cls)
    {
        var drawer = new Border
        {
            Padding = new Thickness(54, 12, 22, 14),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };

        var root = new StackPanel { Spacing = 10 };

        // Top Action Bar inside Expanded Drawer
        var bar = new Grid { ColumnSpacing = 8 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var filterRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        var activeFilter = _inlineRosterStatusFilter.TryGetValue(cls.NumericId, out var sf) ? sf : "all";
        var allRows = _inlineRosterCache.TryGetValue(cls.NumericId, out var cachedRows) ? cachedRows : [];

        foreach (var (key, label) in new[] { ("all", "All"), ("enrolled", "Enrolled"), ("incomplete", "INC"), ("dropped", "Dropped") })
        {
            var cnt = key == "all"
                ? allRows.Count
                : allRows.Count(r => string.Equals(r.NormalizedStatus, key, StringComparison.OrdinalIgnoreCase));
            var btn = new Button
            {
                Height = 25,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11,
                Content = $"{label} ({cnt})",
                Background = activeFilter == key ? BrushOf("KoBrandAccentSoftBrush") : BrushOf("KoSurfaceCardBrush"),
                BorderBrush = activeFilter == key ? BrushOf("KoBrandAccentBrush") : BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var capturedKey = key;
            btn.Click += (_, _) =>
            {
                _inlineRosterStatusFilter[cls.NumericId] = capturedKey;
                RenderLedgerRows();
            };
            filterRow.Children.Add(btn);
        }

        var inlineSearch = new TextBox
        {
            Width = 190,
            Height = 28,
            FontSize = 11.5,
            PlaceholderText = "Filter students...",
            Text = _inlineRosterSearch.TryGetValue(cls.NumericId, out var sq) ? sq : string.Empty,
        };
        inlineSearch.TextChanged += (_, _) =>
        {
            _inlineRosterSearch[cls.NumericId] = inlineSearch.Text;
            RenderLedgerRows();
        };
        filterRow.Children.Add(inlineSearch);
        Grid.SetColumn(filterRow, 0);
        bar.Children.Add(filterRow);

        var quickBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var editClassBtn = new Button
        {
            Height = 27,
            Padding = new Thickness(9, 0, 9, 0),
            FontSize = 11,
            Content = SemanticIconHelper.CreateActionContent("Edit Class", "\uE70F", SemanticIconTone.Blue, 10.5, 11, spacing: 5),
        };
        editClassBtn.Click += (_, _) => OpenStudio(cls.NumericId, "details");
        quickBtns.Children.Add(editClassBtn);

        var openDossierBtn = new Button { Height = 27, Padding = new Thickness(9, 0, 9, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Full Dossier", "\uE8A7", SemanticIconTone.Blue, 10.5, 11, spacing: 5) };
        openDossierBtn.Click += (_, _) => OpenClassDossierTab(cls);
        quickBtns.Children.Add(openDossierBtn);

        var csvBtn = new Button { Height = 27, Padding = new Thickness(9, 0, 9, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Export CSV", "\uEDE1", SemanticIconTone.Amber, 10.5, 11, spacing: 5) };
        csvBtn.Click += async (_, _) => await ExportClassRosterCsvAsync(cls);
        quickBtns.Children.Add(csvBtn);

        Grid.SetColumn(quickBtns, 1);
        bar.Children.Add(quickBtns);
        root.Children.Add(bar);

        if (_inlineRosterLoading.Contains(cls.NumericId))
        {
            root.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Padding = new Thickness(4, 12, 4, 12),
                Children =
                {
                    new ProgressRing { Width = 18, Height = 18, IsActive = true },
                    new TextBlock { Text = "Loading enrolled roster & grades...", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center },
                },
            });
            drawer.Child = root;
            return drawer;
        }

        var searchNeedle = _inlineRosterSearch.TryGetValue(cls.NumericId, out var q) ? q.Trim() : string.Empty;
        var filteredRoster = allRows.Where(r =>
            (activeFilter == "all" || string.Equals(r.NormalizedStatus, activeFilter, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(searchNeedle)
                || r.StudentName.Contains(searchNeedle, StringComparison.OrdinalIgnoreCase)
                || r.StudentNumber.Contains(searchNeedle, StringComparison.OrdinalIgnoreCase))).ToList();

        if (filteredRoster.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = allRows.Count == 0 ? "No students enrolled in this section yet." : "No enrolled students match this filter.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(2, 6, 2, 4),
            });
            drawer.Child = root;
            return drawer;
        }

        // Inline Roster & Grade Table Card
        var tableBorder = new Border
        {
            Background = BrushOf("KoSurfaceCardBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
        };
        var tableStack = new StackPanel { Spacing = 0 };

        // Header
        var hdr = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var hdrGrid = CreateInlineRosterRowGrid();
        AddInlineHeaderText(hdrGrid, 0, "STUDENT");
        AddInlineHeaderText(hdrGrid, 1, "STATUS");
        AddInlineHeaderText(hdrGrid, 2, "PRELIM", HorizontalAlignment.Center);
        AddInlineHeaderText(hdrGrid, 3, "MIDTERM", HorizontalAlignment.Center);
        AddInlineHeaderText(hdrGrid, 4, "FINALS", HorizontalAlignment.Center);
        AddInlineHeaderText(hdrGrid, 5, "AVERAGE", HorizontalAlignment.Center);
        AddInlineHeaderText(hdrGrid, 6, "GOVERNANCE", HorizontalAlignment.Center);
        AddInlineHeaderText(hdrGrid, 7, "ACTIONS", HorizontalAlignment.Right);
        hdr.Child = hdrGrid;
        tableStack.Children.Add(hdr);

        var siblings = (_snapshot?.Classes ?? [])
            .Where(c => string.Equals(c.SubjectCode, cls.SubjectCode, StringComparison.OrdinalIgnoreCase) && c.NumericId != cls.NumericId)
            .ToList();

        foreach (var enr in filteredRoster.Take(35))
        {
            tableStack.Children.Add(BuildInlineEnrollmentRow(cls, enr, siblings));
        }

        if (filteredRoster.Count > 35)
        {
            var moreFooter = new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                Child = new TextBlock
                {
                    Text = $"Showing first 35 of {filteredRoster.Count} students. Open Full Dossier for complete pagination & bulk grading.",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                },
            };
            tableStack.Children.Add(moreFooter);
        }

        tableBorder.Child = tableStack;
        root.Children.Add(tableBorder);
        drawer.Child = root;
        return drawer;
    }

    private static Grid CreateInlineRosterRowGrid()
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(94) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(152) });
        return g;
    }

    private void AddInlineHeaderText(Grid grid, int col, string text, HorizontalAlignment align = HorizontalAlignment.Left)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    private Border BuildInlineEnrollmentRow(EnrichedClassRow cls, ClassEnrollmentResourceDto enr, List<EnrichedClassRow> siblings)
    {
        var border = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var g = CreateInlineRosterRowGrid();

        // Student Identity (click to jump to StudentDetailPage)
        var stuStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var stuLink = new HyperlinkButton
        {
            Padding = new Thickness(0),
            MinHeight = 0,
            Content = new TextBlock { Text = enr.StudentName, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
        };
        stuLink.Click += (_, _) => OpenStudentProfileTab(enr.StudentId.ToString(), enr.StudentName);
        stuStack.Children.Add(stuLink);
        stuStack.Children.Add(new TextBlock
        {
            Text = enr.StudentNumber,
            FontFamily = MonoFont,
            FontSize = 10.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });
        Grid.SetColumn(stuStack, 0);
        g.Children.Add(stuStack);

        // Status Pill
        var st = enr.NormalizedStatus;
        var (stBg, stFg) = st switch
        {
            "enrolled" or "completed" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
            "incomplete" => ("KoWarningSoftBrush", "KoWarningBrush"),
            "dropped" or "withdrawn" => ("KoDangerSoftBrush", "KoDangerBrush"),
            _ => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
        };
        var statusPill = CreateTagPill(CultureInfo.InvariantCulture.TextInfo.ToTitleCase(st), stBg, stFg);
        Grid.SetColumn(statusPill, 1);
        g.Children.Add(statusPill);

        var isLocked = enr.IsGradesVerified == true || enr.IsGradesFinalized == true || !enr.IsActive || enr.Id <= 0;
        var prelimBox = CreateInlineGradeBox(enr.PrelimGrade, !isLocked);
        var midtermBox = CreateInlineGradeBox(enr.MidtermGrade, !isLocked);
        var finalsBox = CreateInlineGradeBox(enr.FinalsGrade, !isLocked);
        Grid.SetColumn(prelimBox, 2);
        Grid.SetColumn(midtermBox, 3);
        Grid.SetColumn(finalsBox, 4);
        g.Children.Add(prelimBox);
        g.Children.Add(midtermBox);
        g.Children.Add(finalsBox);

        // Average + Symbol
        var avgText = enr.TotalAverage.HasValue
            ? (string.IsNullOrWhiteSpace(enr.GradeSymbol) ? $"{enr.TotalAverage:0.##}" : $"{enr.TotalAverage:0.##} ({enr.GradeSymbol})")
            : "—";
        var avgTb = new TextBlock
        {
            Text = avgText,
            FontFamily = MonoFont,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(avgTb, 5);
        g.Children.Add(avgTb);

        // Governance Badge
        var govPill = enr.IsGradesVerified == true
            ? CreateTagPill("Verified", "KoSuccessSoftBrush", "KoSuccessBrush")
            : enr.IsGradesFinalized == true
                ? CreateTagPill("Finalized", "KoInfoSoftBrush", "KoInfoBrush")
                : enr.HasAnyGrade
                    ? CreateTagPill("In Progress", "KoWarningSoftBrush", "KoWarningBrush")
                    : CreateTagPill("Pending", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush");
        govPill.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(govPill, 6);
        g.Children.Add(govPill);

        // Actions: Save Grade | Finalize/Verify | Move/Drop/Restore
        var actRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };

        if (!isLocked)
        {
            var saveBtn = new Button { Height = 26, Padding = new Thickness(7, 0, 7, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Save", "\uE74E", SemanticIconTone.Emerald, 10.5, 11, spacing: 4) };
            saveBtn.Click += async (_, _) =>
            {
                if (!TryParseOptionalGrade(prelimBox.Text, "Prelim", out var prelim)
                    || !TryParseOptionalGrade(midtermBox.Text, "Midterm", out var midterm)
                    || !TryParseOptionalGrade(finalsBox.Text, "Finals", out var finals))
                {
                    return;
                }

                await ActionModalHelper.RunButtonBusyAsync(saveBtn, "Saving...", async () =>
                {
                    using var progress = _feedback.BeginProgress("Saving Grades", $"Updating grades for {enr.StudentName}...");
                    var res = await _classService.UpdateGradesAsync(enr.Id, cls.NumericId, prelim, midterm, finals);
                    if (res.IsSuccess)
                    {
                        var ok = $"Saved grades for {enr.StudentName}.";
                        progress.CompleteSuccess("Grades Saved", ok);
                        SetLocalBannerOnly(ok, InfoBarSeverity.Success);
                        await ReloadInlineRosterAsync(cls.NumericId);
                    }
                    else
                    {
                        var err = res.ErrorMessage ?? "Could not save grades.";
                        progress.CompleteError("Grade Save Failed", err);
                        SetLocalBannerOnly(err, InfoBarSeverity.Error);
                    }
                });
            };
            actRow.Children.Add(saveBtn);
        }

        if (enr.Id > 0)
        {
            var rowMenuBtn = new Button
            {
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Content = SemanticIconHelper.CreateIcon("\uE712", SemanticIconTone.Blue, 11),
            };
            var mf = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };

            if (enr.IsActive && enr.IsGradesFinalized != true)
            {
                var finItem = SemanticIconHelper.CreateMenuItem("Finalize Grades", "\uE72E", SemanticIconTone.Amber);
                finItem.Click += async (_, _) =>
                {
                    var r = await _classService.FinalizeGradesAsync(enr.Id, cls.NumericId);
                    ShowBanner(r.IsSuccess ? $"Finalized grades for {enr.StudentName}." : (r.ErrorMessage ?? "Finalize failed."),
                        r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                    if (r.IsSuccess) await ReloadInlineRosterAsync(cls.NumericId);
                };
                mf.Items.Add(finItem);
            }

            if (enr.IsActive && enr.IsGradesFinalized == true && enr.IsGradesVerified != true)
            {
                var verItem = SemanticIconHelper.CreateMenuItem("Verify Grades", "\uE73E", SemanticIconTone.Emerald);
                verItem.Click += async (_, _) =>
                {
                    var r = await _classService.VerifyGradesAsync(enr.Id, cls.NumericId);
                    ShowBanner(r.IsSuccess ? $"Verified grades for {enr.StudentName}." : (r.ErrorMessage ?? "Verification failed."),
                        r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
                    if (r.IsSuccess) await ReloadInlineRosterAsync(cls.NumericId);
                };
                mf.Items.Add(verItem);
            }

            if (enr.IsActive && siblings.Count > 0)
            {
                var moveSub = new MenuFlyoutSubItem
                {
                    Text = "Move to Section",
                    Icon = SemanticIconHelper.CreateIcon("\uE8AB", SemanticIconTone.Orange, 13),
                };
                foreach (var sib in siblings)
                {
                    var sibItem = SemanticIconHelper.CreateMenuItem($"Sec {sib.Section} ({sib.CapacityLabel})", "\uE82D", SemanticIconTone.Purple);
                    var targetSib = sib;
                    sibItem.Click += async (_, _) =>
                    {
                        var r = await _classService.UpdateEnrollmentAsync(enr.Id, cls.NumericId, targetClassId: targetSib.NumericId);
                        ShowBanner(r.IsSuccess ? $"Moved {enr.StudentName} to Sec {targetSib.Section}." : (r.ErrorMessage ?? "Move failed."),
                            r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                        if (r.IsSuccess)
                        {
                            _inlineRosterCache.Remove(targetSib.NumericId);
                            await ReloadInlineRosterAsync(cls.NumericId);
                            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
                        }
                    };
                    moveSub.Items.Add(sibItem);
                }
                mf.Items.Add(moveSub);
            }

            if (enr.IsActive)
            {
                mf.Items.Add(new MenuFlyoutSeparator());
                var dropItem = SemanticIconHelper.CreateMenuItem("Drop from Class", "\uE74D", SemanticIconTone.Rose);
                dropItem.Click += async (_, _) =>
                {
                    if (!await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        "Drop Student from Class?",
                        $"Drop {enr.StudentName} from {cls.RecordTitle}?",
                        "Drop Student",
                        consequenceNote: "The student will be marked dropped on this class roster and can be restored later.",
                        isDanger: true))
                    {
                        return;
                    }

                    using var progress = _feedback.BeginProgress("Dropping Student", $"Removing {enr.StudentName} from {cls.RecordTitle}...");
                    var r = await _classService.DropEnrollmentAsync(enr.Id, cls.NumericId);
                    if (r.IsSuccess)
                    {
                        var ok = $"Dropped {enr.StudentName} from {cls.RecordTitle}.";
                        progress.CompleteSuccess("Student Dropped", ok);
                        SetLocalBannerOnly(ok, InfoBarSeverity.Success);
                        await ReloadInlineRosterAsync(cls.NumericId);
                        await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
                    }
                    else
                    {
                        var err = r.ErrorMessage ?? "Drop failed.";
                        progress.CompleteError("Drop Failed", err);
                        SetLocalBannerOnly(err, InfoBarSeverity.Error);
                    }
                };
                mf.Items.Add(dropItem);
            }
            else
            {
                var restoreItem = SemanticIconHelper.CreateMenuItem("Restore Enrollment", "\uE777", SemanticIconTone.Emerald);
                restoreItem.Click += async (_, _) =>
                {
                    var r = await _classService.RestoreEnrollmentAsync(enr.Id, cls.NumericId);
                    ShowBanner(r.IsSuccess ? $"Restored {enr.StudentName}." : (r.ErrorMessage ?? "Restore failed."),
                        r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                    if (r.IsSuccess)
                    {
                        await ReloadInlineRosterAsync(cls.NumericId);
                        await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
                    }
                };
                mf.Items.Add(restoreItem);
            }

            rowMenuBtn.Flyout = mf;
            actRow.Children.Add(rowMenuBtn);
        }

        Grid.SetColumn(actRow, 7);
        g.Children.Add(actRow);

        border.Child = g;
        return border;
    }

    private TextBox CreateInlineGradeBox(double? value, bool isEnabled) => new()
    {
        Height = 28,
        MinHeight = 28,
        Padding = new Thickness(6, 3, 6, 3),
        FontFamily = MonoFont,
        FontSize = 11.5,
        TextAlignment = TextAlignment.Center,
        IsEnabled = isEnabled,
        PlaceholderText = "—",
        Text = value.HasValue ? value.Value.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty,
    };

    private async Task ReloadInlineRosterAsync(int classId)
    {
        var res = await _classService.GetClassEnrollmentsAsync(classId, forceRefresh: true);
        if (res.IsSuccess && res.Data is not null)
        {
            _inlineRosterCache[classId] = res.Data;
        }
        RenderLedgerRows();
    }

    // ───────────────────────────────────────────────────────────────────────
    // VIEW 2: Visual Class Cards Grid (ClassCard Parity)
    // ───────────────────────────────────────────────────────────────────────

    private void RenderCardsGrid()
    {
        CardsWrapPanel.Children.Clear();
        var termText = string.IsNullOrWhiteSpace(_session.ActiveTermDisplay) ? "Current Term" : _session.ActiveTermDisplay;

        foreach (var cls in _pageClasses)
        {
            var isSelected = _selectedClassIds.Contains(cls.Id);
            var accentKey = cls.IsOverCapacity || cls.FillPercent >= 95
                ? "KoDangerBrush"
                : (cls.FillPercent >= 80 ? "KoWarningBrush" : "KoSuccessBrush");

            var card = new Border
            {
                Width = 358,
                Background = BrushOf("KoSurfaceCardBrush"),
                BorderBrush = BrushOf(isSelected ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                CornerRadius = new CornerRadius(10),
            };

            var stack = new StackPanel { Spacing = 0 };

            // Top Visual Accent Header Band
            var topBand = new Border
            {
                Padding = new Thickness(14, 12, 14, 12),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                CornerRadius = new CornerRadius(10, 10, 0, 0),
            };
            var topStack = new StackPanel { Spacing = 8 };

            var badgeRow = new Grid();
            var leftBadges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
            var cb = new CheckBox { MinWidth = 0, Padding = new Thickness(0), IsChecked = isSelected };
            var captured = cls;
            cb.Click += (_, _) =>
            {
                if (cb.IsChecked == true) _selectedClassIds.Add(captured.Id);
                else _selectedClassIds.Remove(captured.Id);
                UpdateBulkDockVisibility();
                RenderCardsGrid();
            };
            leftBadges.Children.Add(cb);
            leftBadges.Children.Add(CreateTagPill($"Sec {cls.Section}", "KoSurfaceCardBrush", "TextFillColorPrimaryBrush", isMono: true));
            badgeRow.Children.Add(leftBadges);

            var rightBadges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            rightBadges.Children.Add(CreateTagPill(cls.Classification == "shs" ? "SHS" : "College", "KoSurfaceCardBrush", "TextFillColorSecondaryBrush"));
            rightBadges.Children.Add(CreateTagPill(
                cls.DeliveryMode,
                cls.IsOnline ? "KoInfoSoftBrush" : "KoBrandAccentSoftBrush",
                cls.IsOnline ? "KoInfoBrush" : "KoBrandAccentTextBrush"));
            badgeRow.Children.Add(rightBadges);
            topStack.Children.Add(badgeRow);

            var cardTitleStack = new StackPanel { Spacing = 2 };
            var titleBtn = new HyperlinkButton
            {
                Padding = new Thickness(0),
                MinHeight = 0,
                Content = EnterpriseVisualHelper.BuildHighlightedText(this, cls.RecordTitle, _searchText, fontSize: 15.5, baseWeight: FontWeights.Bold),
            };
            titleBtn.Click += (_, _) => OpenClassDossierTab(captured);
            cardTitleStack.Children.Add(titleBtn);
            cardTitleStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, cls.SubjectTitle, _searchText, fontSize: 11.5, defaultFgKey: "TextFillColorSecondaryBrush"));
            topStack.Children.Add(cardTitleStack);
            topBand.Child = topStack;
            stack.Children.Add(topBand);

            // Body Info Grid (Faculty | Location / Term / Schedule & Health)
            var body = new StackPanel { Padding = new Thickness(14, 12, 14, 12), Spacing = 10 };

            var twoCol = new Grid { ColumnSpacing = 8 };
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            twoCol.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var facTile = CreateInfoTile("FACULTY", cls.NeedsFaculty ? "Unassigned" : cls.FacultyName, cls.NeedsFaculty ? "KoWarningBrush" : null);
            Grid.SetColumn(facTile, 0);
            twoCol.Children.Add(facTile);

            var locText = cls.IsOnline
                ? cls.DeliveryMode
                : (ClassManagementService.IsMissingValue(cls.RoomName) ? "Unassigned" : cls.RoomName + (cls.PrimaryRoomCapacity.HasValue ? $" ({cls.PrimaryRoomCapacity})" : ""));
            var locTile = CreateInfoTile("LOCATION", locText, cls.IsRoomOvercrowded ? "KoDangerBrush" : null, dangerBorder: cls.IsRoomOvercrowded);
            Grid.SetColumn(locTile, 1);
            twoCol.Children.Add(locTile);
            body.Children.Add(twoCol);

            // Schedule & Health Box
            var schedBox = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(cls.HasAnyConflict ? "KoDangerBrush" : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
            };
            var sbStack = new StackPanel { Spacing = 5 };
            var sbHdr = new Grid();
            sbHdr.Children.Add(new TextBlock { Text = "SCHEDULE & HEALTH", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            var sbRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right };
            if (cls.ScheduledHours > 0) sbRight.Children.Add(CreateTagPill($"{cls.ScheduledHours:0.#}h", "KoSuccessSoftBrush", "KoSuccessBrush", isMono: true));
            if (cls.HasAnyConflict) sbRight.Children.Add(CreateTagPill("Clash", "KoDangerSoftBrush", "KoDangerBrush"));
            sbHdr.Children.Add(sbRight);
            sbStack.Children.Add(sbHdr);

            if (cls.ScheduleChips.Count > 0)
            {
                var chips = new FlowWrapPanel { HorizontalSpacing = 4, VerticalSpacing = 4 };
                foreach (var c in cls.ScheduleChips)
                {
                    chips.Children.Add(CreateTagPill($"{c.DaysLabel} {c.TimeLabel}", c.HasConflict ? "KoDangerSoftBrush" : "KoSurfaceCardBrush", c.HasConflict ? "KoDangerBrush" : "TextFillColorPrimaryBrush", isMono: true));
                }
                sbStack.Children.Add(chips);
            }
            else
            {
                sbStack.Children.Add(new TextBlock { Text = cls.NeedsSchedule ? "Unscheduled" : cls.Base.ScheduleSummary, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            }
            schedBox.Child = sbStack;
            body.Children.Add(schedBox);

            // Enrollment Progress + Footer Actions
            var capRow = new Grid();
            capRow.Children.Add(new TextBlock { Text = $"Seats: {cls.CapacityLabel}", FontFamily = MonoFont, FontSize = 11.5, FontWeight = FontWeights.SemiBold });
            capRow.Children.Add(new TextBlock { Text = $"{Math.Round(cls.FillPercent)}%", FontFamily = MonoFont, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            body.Children.Add(capRow);
            body.Children.Add(EnterpriseVisualHelper.CreateMiniBar(this, cls.FillPercent, accentKey, width: 328));

            var footer = new Border
            {
                Padding = new Thickness(0, 8, 0, 0),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = BuildRowActionsPanel(cls),
            };
            body.Children.Add(footer);

            stack.Children.Add(body);
            card.Child = stack;
            CardsWrapPanel.Children.Add(card);
        }
    }

    private Border CreateInfoTile(string label, string value, string? valueFgKey = null, bool dangerBorder = false)
    {
        return new Border
        {
            Padding = new Thickness(10, 7, 10, 8),
            Background = BrushOf(dangerBorder ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf(dangerBorder ? "KoDangerBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Child = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 9.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                    new TextBlock
                    {
                        Text = value,
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf(valueFgKey ?? "TextFillColorPrimaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                },
            },
        };
    }

    // ───────────────────────────────────────────────────────────────────────
    // FACULTY DIRECTORY VIEW (Upgraded with Status Toggle & Jump to Classes)
    // ───────────────────────────────────────────────────────────────────────

    private void RenderFacultyList()
    {
        FacultyListPanel.Children.Clear();
        var all = _snapshot?.Faculty ?? [];
        var q = _facultySearchText.Trim();
        var list = all.Where(f =>
            string.IsNullOrEmpty(q)
            || f.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || f.Email.Contains(q, StringComparison.OrdinalIgnoreCase)
            || f.Department.Contains(q, StringComparison.OrdinalIgnoreCase)
            || f.Position.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        FacultyCountBadgeText.Text = $"{list.Count:N0} faculty";

        if (list.Count == 0)
        {
            FacultyListPanel.Children.Add(new TextBlock
            {
                Text = "No faculty records match your search.",
                Margin = new Thickness(24, 32, 24, 24),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        foreach (var fac in list)
        {
            var isActive = !string.Equals(fac.Status, "inactive", StringComparison.OrdinalIgnoreCase);
            var wrapper = new Border
            {
                Padding = new Thickness(24, 9, 24, 9),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });

            var identity = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            identity.Children.Add(new PersonPicture { Width = 32, Height = 32, DisplayName = fac.FullName });
            var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            nameRow.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, fac.FullName, q, fontSize: 13, baseWeight: FontWeights.SemiBold));
            nameRow.Children.Add(CreateTagPill(isActive ? "Active" : "Inactive", isActive ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush", isActive ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"));
            nameStack.Children.Add(nameRow);
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, fac.Email, q, fontSize: 11.5, defaultFgKey: "TextFillColorSecondaryBrush"));
            identity.Children.Add(nameStack);
            Grid.SetColumn(identity, 0);
            row.Children.Add(identity);

            var dept = EnterpriseVisualHelper.BuildHighlightedText(this, fac.Subtitle, q, fontSize: 12, defaultFgKey: "TextFillColorSecondaryBrush");
            dept.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(dept, 1);
            row.Children.Add(dept);

            var loadPill = CreateTagPill(fac.LoadLabel, "KoInfoSoftBrush", "KoInfoBrush", isMono: true);
            loadPill.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(loadPill, 2);
            row.Children.Add(loadPill);

            var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var viewClassesBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), FontSize = 11.5, Content = SemanticIconHelper.CreateActionContent("View Classes", "\uE82D", SemanticIconTone.Purple, 11, 11.5, spacing: 5) };
            var capturedFac = fac;
            viewClassesBtn.Click += (_, _) =>
            {
                _isFacultyMode = false;
                _isPlannerOpen = false;
                _filterFaculty = capturedFac.FullName;
                _suppressFilterEvents = true;
                SelectComboByTag(FacultyFilterCombo, capturedFac.FullName);
                _suppressFilterEvents = false;
                UpdateTopLevelVisibility();
                RecomputeFilteredAndRender();
            };
            acts.Children.Add(viewClassesBtn);

            var statusBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), FontSize = 11.5, Content = SemanticIconHelper.CreateActionContent(isActive ? "Set Inactive" : "Activate", isActive ? "\uE711" : "\uE73E", isActive ? SemanticIconTone.Rose : SemanticIconTone.Emerald, 11, 11.5, spacing: 5) };
            statusBtn.Click += async (_, _) =>
            {
                var nextStatus = isActive ? "inactive" : "active";
                var r = await _classService.UpdateFacultyStatusAsync(capturedFac.Id, nextStatus);
                ShowBanner(r.IsSuccess ? $"{capturedFac.FullName} marked {nextStatus}." : (r.ErrorMessage ?? "Could not update status."),
                    r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                if (r.IsSuccess) await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
            };
            acts.Children.Add(statusBtn);

            Grid.SetColumn(acts, 3);
            row.Children.Add(acts);

            wrapper.Child = row;
            FacultyListPanel.Children.Add(wrapper);
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // Navigation & Mode Switching Handlers
    // ───────────────────────────────────────────────────────────────────────

    private void OpenClassDossierTab(EnrichedClassRow cls, string? initialTab = null)
    {
        if (App.MainWindowInstance is null) return;
        App.MainWindowInstance.OpenPageInTab(
            "academics",
            typeof(ClassDetailPage),
            new ClassDetailNavArgs(cls.Id, cls.SubjectCode, cls.Section, initialTab),
            $"{cls.SubjectCode} · Sec {cls.Section}",
            "\uE82D");
    }

    private void OpenStudentProfileTab(string studentId, string studentName)
    {
        if (App.MainWindowInstance is null) return;
        App.MainWindowInstance.OpenPageInTab(
            "students",
            typeof(StudentDetailPage),
            new StudentDetailNavArgs(studentId, [studentId]),
            studentName,
            "\uE77B");
    }

    private void UpdateTopLevelVisibility()
    {
        ClassesWorkspaceGrid.Visibility = !_isFacultyMode && !_isPlannerOpen ? Visibility.Visible : Visibility.Collapsed;
        SchedulePlannerGrid.Visibility = !_isFacultyMode && _isPlannerOpen ? Visibility.Visible : Visibility.Collapsed;
        FacultyWorkspaceGrid.Visibility = _isFacultyMode ? Visibility.Visible : Visibility.Collapsed;
        NewClassButton.Visibility = !_isFacultyMode ? Visibility.Visible : Visibility.Collapsed;
        MoreToolsButton.Visibility = !_isFacultyMode && !_isPlannerOpen ? Visibility.Visible : Visibility.Collapsed;

        ApplySegmentedStyle(ClassesModeButton, !_isFacultyMode && !_isPlannerOpen);
        ApplySegmentedStyle(PlannerModeButton, !_isFacultyMode && _isPlannerOpen);
        ApplySegmentedStyle(FacultyModeButton, _isFacultyMode);
        PageTitleText.Text = _isFacultyMode
            ? "Teaching Faculty"
            : (_isPlannerOpen ? "Schedule Planner" : "Classes");
        UpdateHeaderContext();
    }

    private void SetViewMode(string mode)
    {
        _viewMode = mode;
        ApplySegmentedStyle(LedgerViewBtn, mode == "ledger");
        ApplySegmentedStyle(CardsViewBtn, mode == "cards");
        RenderCurrentView();
    }

    private void ApplySegmentedStyle(Button btn, bool active)
    {
        if (active)
        {
            btn.Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
            btn.ClearValue(Button.BackgroundProperty);
            btn.ClearValue(Button.ForegroundProperty);
        }
        else
        {
            btn.Style = null;
            btn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            btn.BorderThickness = new Thickness(0);
            btn.Foreground = BrushOf("TextFillColorPrimaryBrush");
        }
    }

    private void ClassesModeButton_Click(object sender, RoutedEventArgs e)
    {
        _isFacultyMode = false;
        _isPlannerOpen = false;
        UpdateTopLevelVisibility();
        RenderCurrentView();
    }

    private void FacultyModeButton_Click(object sender, RoutedEventArgs e)
    {
        _isFacultyMode = true;
        _isPlannerOpen = false;
        UpdateTopLevelVisibility();
        RenderFacultyList();
    }

    private void SchedulePlannerButton_Click(object sender, RoutedEventArgs e)
    {
        _isFacultyMode = false;
        _isPlannerOpen = !_isPlannerOpen;
        UpdateTopLevelVisibility();
        if (_isPlannerOpen) RenderSchedulePlanner();
        else RenderCurrentView();
    }

    private void CloseSchedulePlannerBtn_Click(object sender, RoutedEventArgs e)
    {
        _isPlannerOpen = false;
        UpdateTopLevelVisibility();
        RenderCurrentView();
    }

    private void LedgerViewBtn_Click(object sender, RoutedEventArgs e) => SetViewMode("ledger");
    private void CardsViewBtn_Click(object sender, RoutedEventArgs e) => SetViewMode("cards");
    private void SectionStudioViewBtn_Click(object sender, RoutedEventArgs e) => SetViewMode("studio");

    private async void ExportVisibleClassesCsv_Click(object sender, RoutedEventArgs e)
    {
        if (_filteredClasses.Count == 0)
        {
            ShowBanner("No classes to export.", InfoBarSeverity.Informational);
            return;
        }
        try
        {
            var csv = ClassManagementService.ExportClassesToCsv(_filteredClasses);
            var path = await SaveCsvWithPickerAsync("classes", csv);
            if (string.IsNullOrWhiteSpace(path)) return;
            var fileName = Path.GetFileName(path);
            SetLocalBannerOnly($"Exported {_filteredClasses.Count} class(es) to {path}", InfoBarSeverity.Success);
            _feedback.ShowSuccess("Classes Exported", $"Exported {_filteredClasses.Count} class(es) to {fileName}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(path));
        }
        catch (Exception ex)
        {
            ShowBanner($"CSV export failed: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => _ = LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);

    private void TriageNeedsFacultyBtn_Click(object sender, RoutedEventArgs e)
    {
        _filterNeedsFaculty = !_filterNeedsFaculty;
        _currentPage = 1;
        UpdateTriageButtonHighlights();
        RecomputeFilteredAndRender();
    }

    private void TriageNoScheduleBtn_Click(object sender, RoutedEventArgs e)
    {
        _filterNoSchedule = !_filterNoSchedule;
        _currentPage = 1;
        UpdateTriageButtonHighlights();
        RecomputeFilteredAndRender();
    }

    private void TriageOverCapBtn_Click(object sender, RoutedEventArgs e)
    {
        _filterOverCapacity = !_filterOverCapacity;
        _currentPage = 1;
        UpdateTriageButtonHighlights();
        RecomputeFilteredAndRender();
    }

    private void TriageConflictsBtn_Click(object sender, RoutedEventArgs e)
    {
        _filterConflicts = !_filterConflicts;
        _currentPage = 1;
        UpdateTriageButtonHighlights();
        RecomputeFilteredAndRender();
    }

    private async void ClassSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_suppressFilterEvents || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;
        try
        {
            await Task.Delay(140, ct);
            _searchText = sender.Text.Trim();
            _currentPage = 1;
            RecomputeFilteredAndRender();
        }
        catch (TaskCanceledException)
        {
        }
    }

    private void FacultySearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _facultySearchText = sender.Text.Trim();
        RenderFacultyList();
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || !IsLoaded) return;
        _filterClassification = (ClassificationFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        _filterDelivery = (DeliveryFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        _filterFaculty = (FacultyFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        _filterRoom = (RoomFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        _filterDay = (DayFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        _filterSeatStatus = (SeatStatusFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        _currentPage = 1;
        RecomputeFilteredAndRender();
    }

    private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || !IsLoaded) return;
        _sortKey = (SortComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "id:desc";
        _currentPage = 1;
        RecomputeFilteredAndRender();
    }

    private void ToggleFiltersBtn_Click(object sender, RoutedEventArgs e)
    {
        var open = AdvancedFiltersPanel.Visibility != Visibility.Visible;
        AdvancedFiltersPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ToggleFiltersChevron.Glyph = open ? "\uE70E" : "\uE70D";
    }

    private void ResetFiltersBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressFilterEvents = true;
        _searchText = string.Empty;
        ClassSearchBox.Text = string.Empty;
        _filterClassification = "all";
        _filterDelivery = "all";
        _filterFaculty = "all";
        _filterRoom = "all";
        _filterDay = "all";
        _filterSeatStatus = "all";
        _filterNeedsFaculty = false;
        _filterNoSchedule = false;
        _filterOverCapacity = false;
        _filterConflicts = false;
        _currentPage = 1;

        SelectComboByTag(ClassificationFilterCombo, "all");
        SelectComboByTag(DeliveryFilterCombo, "all");
        SelectComboByTag(FacultyFilterCombo, "all");
        SelectComboByTag(RoomFilterCombo, "all");
        SelectComboByTag(DayFilterCombo, "all");
        SelectComboByTag(SeatStatusFilterCombo, "all");
        _sortKey = "id:desc";
        SelectComboByTag(SortComboBox, "id:desc");
        _suppressFilterEvents = false;

        if (_snapshot is not null) UpdateKpiAndTriageRibbon(_snapshot);
        RecomputeFilteredAndRender();
    }

    private void PageSizeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (int.TryParse((PageSizeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var sz) && sz > 0)
        {
            _pageSize = sz;
            _currentPage = 1;
            RecomputeFilteredAndRender();
        }
    }

    private void PrevPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPage <= 1) return;
        _currentPage--;
        RecomputeFilteredAndRender();
    }

    private void NextPageBtn_Click(object sender, RoutedEventArgs e)
    {
        var totalPages = Math.Max(1, (int)Math.Ceiling(_filteredClasses.Count / (double)_pageSize));
        if (_currentPage >= totalPages) return;
        _currentPage++;
        RecomputeFilteredAndRender();
    }

    private void SelectAllPageCheckBox_Click(object sender, RoutedEventArgs e)
    {
        var check = SelectAllPageCheckBox.IsChecked == true;
        foreach (var cls in _pageClasses)
        {
            if (check) _selectedClassIds.Add(cls.Id);
            else _selectedClassIds.Remove(cls.Id);
        }
        UpdateBulkDockVisibility();
        RenderCurrentView();
    }

    private void UpdateSelectAllCheckBoxState()
    {
        if (_pageClasses.Count == 0)
        {
            SelectAllPageCheckBox.IsChecked = false;
            return;
        }
        var selectedOnPage = _pageClasses.Count(c => _selectedClassIds.Contains(c.Id));
        SelectAllPageCheckBox.IsChecked = selectedOnPage == 0
            ? false
            : (selectedOnPage == _pageClasses.Count ? true : null);
    }

    private void UpdateBulkDockVisibility()
    {
        var count = _selectedClassIds.Count;
        BulkActionDock.Visibility = count > 0 && !_isFacultyMode && !_isPlannerOpen ? Visibility.Visible : Visibility.Collapsed;
        BulkSelectedCountText.Text = $"{count} selected";
        BulkCompareBtn.IsEnabled = count == 2;
    }

    // ───────────────────────────────────────────────────────────────────────
    // Shared UI Helpers
    // ───────────────────────────────────────────────────────────────────────

    private Border CreateTagPill(string text, string bgKey, string fgKey, bool isMono = false) => new()
    {
        Padding = new Thickness(7, 1, 7, 2),
        CornerRadius = new CornerRadius(4),
        Background = BrushOf(bgKey),
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Left,
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            FontFamily = isMono ? MonoFont : FontFamily.XamlAutoFontFamily,
            Foreground = BrushOf(fgKey),
        },
    };

    private bool TryParseOptionalGrade(string? raw, string label, out double? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed)
            && !double.IsInfinity(parsed)
            && parsed >= 0
            && parsed <= 100)
        {
            value = parsed;
            return true;
        }

        ShowBanner($"{label} grade '{raw.Trim()}' is not a valid number (0–100).", InfoBarSeverity.Warning);
        return false;
    }

    private static double? ParseOptionalDouble(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) ? val : null;
    }

    private async Task ExportClassRosterCsvAsync(EnrichedClassRow cls)
    {
        using var progress = _feedback.BeginProgress("Exporting Roster CSV", $"Fetching roster for {cls.RecordTitle}...");
        var res = await _classService.GetClassEnrollmentsAsync(cls.NumericId);
        if (!res.IsSuccess || res.Data is null)
        {
            var err = res.ErrorMessage ?? "Could not load roster for export.";
            progress.CompleteError("Export Failed", err);
            SetLocalBannerOnly(err, InfoBarSeverity.Error);
            return;
        }

        try
        {
            var detail = new ClassDetailDto(cls.Id, cls.SubjectCode, cls.SubjectTitle, cls.Section);
            var csv = ClassManagementService.ExportRosterToCsv(detail, res.Data);
            var path = await SaveCsvWithPickerAsync($"roster_{cls.SubjectCode}_{cls.Section}".Replace(" ", "_"), csv);
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }
            var fileName = Path.GetFileName(path);
            SetLocalBannerOnly($"Exported {res.Data.Count} student(s) to {path}", InfoBarSeverity.Success);
            progress.CompleteSuccess("Roster Exported", $"Exported {res.Data.Count} student(s) to {fileName}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(path));
        }
        catch (Exception ex)
        {
            var err = $"Could not save CSV file: {ex.Message}";
            progress.CompleteError("Export Failed", err);
            SetLocalBannerOnly(err, InfoBarSeverity.Error);
        }
    }

    private Task<string?> SaveCsvWithPickerAsync(string baseFileName, string csv)
    {
        var safe = string.Concat(baseFileName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        return DesktopFilePickerService.SaveTextWithPickerAsync(
            csv,
            $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            xamlRoot: XamlRoot,
            ownerWindow: App.MainWindowInstance,
            fileTypeLabel: "CSV (Comma delimited)",
            extension: ".csv");
    }

    private async Task PublishGradesForClassAsync(EnrichedClassRow cls)
    {
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Publish Grades · {cls.RecordTitle}?",
            $"Release finalized grades for {cls.RecordTitle} to student portals now?",
            "Publish Grades",
            consequenceNote: "Students in this section will be able to view their published grades immediately."))
        {
            return;
        }

        using var progress = _feedback.BeginProgress("Publishing Grades", $"Releasing grades for {cls.RecordTitle}...");
        var res = await _classService.PublishClassGradesAsync(cls.NumericId);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? $"Published grades for {cls.RecordTitle}.";
            progress.CompleteSuccess("Grades Published", ok);
            SetLocalBannerOnly(ok, InfoBarSeverity.Success);
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not publish grades.";
            progress.CompleteError("Publish Failed", err);
            SetLocalBannerOnly(err, InfoBarSeverity.Error);
        }
    }

    private sealed record StagedSectionMove(
        int EnrollmentId,
        int StudentId,
        string StudentName,
        string StudentNumber,
        int FromClassId,
        string FromSection,
        int ToClassId,
        string ToSection);
}
