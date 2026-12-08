using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Enrollments.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentCreatePage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _resilienceStore;

    private EnrollmentDraftRecord? _pendingRecoveryDraft;
    private bool _draftAutoSaveArmed;
    private bool _isRestoringDraft;

    private EnrollmentOptionsDto? _options;
    private IntakeStudentContextDto? _studentContext;
    private IntakeFeeCalculationDto? _calculatedFees;
    private EnrollmentStudentOptionDto? _selectedStudent;
    private List<EnrollmentStudentOptionDto> _allStudents = [];
    private List<EnrollmentStudentOptionDto>? _serverSearchStudents;
    private List<IntakeSubjectDto> _loadedSubjects = [];

    private readonly Dictionary<int, int?> _selectedSubjects = [];
    private readonly Dictionary<int, List<IntakeSectionDto>> _loadedSectionsBySubject = [];
    private readonly Dictionary<int, Border> _subjectRowBorders = [];
    private readonly Dictionary<int, Button> _subjectSectionButtons = [];
    private IReadOnlyList<ScheduleConflictDto> _activeConflicts = [];

    private CancellationTokenSource? _studentSearchCts;
    private CancellationTokenSource? _subjectSearchCts;

    private bool _suppressSelectionEvents;

    public EnrollmentCreatePage()
    {
        InitializeComponent();
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _resilienceStore = App.Services.GetRequiredService<LocalResilienceStore>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(StudentCardsList, 160);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(SubjectsTableBody, 160);

        CreateTimetable.SubjectHovered += OnTimetableSubjectHovered;
        CreateTimetable.SubjectClicked += OnTimetableSubjectClicked;

        Loaded += EnrollmentCreatePage_Loaded;
        Unloaded += EnrollmentCreatePage_Unloaded;
        ActualThemeChanged += EnrollmentCreatePage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is EnrollmentOptionsDto opts)
        {
            _options = opts;
        }
    }

    private void EnrollmentCreatePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _studentSearchCts?.Cancel();
        _subjectSearchCts?.Cancel();
    }

    private void EnrollmentCreatePage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdatePeriodBadge();
        RenderStudentCards();
        RenderQuickBlocks();
        RenderSubjectsTable();
        RebuildTimetable();
        RenderFeeBreakdown();
        RenderReadinessDock();
    }

    private async void EnrollmentCreatePage_Loaded(object sender, RoutedEventArgs e)
    {
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";

        if (_options is null)
        {
            var res = await _service.GetOptionsAsync();
            if (res.IsSuccess) _options = res.Data;
        }

        PopulateInitialPickers();
        UpdatePeriodBadge();
        await LoadSelectedStudentContextAsync();
        CheckForSavedDraft();
    }

    private string DraftServerId => _session.ActiveServer?.Id ?? "default";
    private int? DraftSchoolId => _session.Context?.CurrentSchoolId;

    private void CheckForSavedDraft()
    {
        if (_session.IsDemoPreview)
        {
            _draftAutoSaveArmed = true;
            return;
        }

        var draft = _resilienceStore.LoadEnrollmentDraft(DraftServerId, DraftSchoolId);
        if (draft is not null && !string.IsNullOrWhiteSpace(draft.StudentRecordId))
        {
            _pendingRecoveryDraft = draft;
            var subjCount = draft.SelectedSubjects.Count;
            DraftRecoveryBar.Message = $"{draft.StudentDisplayName} ({draft.StudentIdNumber}) · {subjCount} {(subjCount == 1 ? "subject" : "subjects")} · Saved {draft.SavedAtUtc.LocalDateTime:MMM d, h:mm tt}";
            DraftRecoveryBar.IsOpen = true;
            _draftAutoSaveArmed = false;
        }
        else
        {
            _draftAutoSaveArmed = true;
        }
    }

    private void SaveCurrentDraft()
    {
        if (!_draftAutoSaveArmed || _isRestoringDraft || _suppressSelectionEvents || _session.IsDemoPreview || _selectedStudent is null)
        {
            return;
        }

        if (_selectedSubjects.Count == 0 && string.IsNullOrWhiteSpace(RemarksBox.Text))
        {
            return;
        }

        var draft = new EnrollmentDraftRecord(
            SavedAtUtc: DateTimeOffset.UtcNow,
            ServerProfileId: DraftServerId,
            SchoolId: DraftSchoolId,
            StudentRecordId: _selectedStudent.Id,
            StudentDisplayName: _selectedStudent.FullName,
            StudentIdNumber: _selectedStudent.StudentId,
            CourseId: GetSelectedCourseId(),
            AcademicYear: GetSelectedYearLevel(),
            DiscountId: GetSelectedDiscountId()?.ToString(),
            SelectedSubjects: _selectedSubjects.Select(kv => new DraftSubjectEntry(kv.Key, kv.Value)).ToList(),
            MiscFee: double.IsNaN(MiscFeeBox.Value) ? null : MiscFeeBox.Value,
            Downpayment: double.IsNaN(DownpaymentBox.Value) ? null : DownpaymentBox.Value,
            Remarks: string.IsNullOrWhiteSpace(RemarksBox.Text) ? null : RemarksBox.Text.Trim(),
            OverrideWindow: OverrideWindowCheck.IsChecked == true,
            OverrideHolds: OverrideHoldsCheck.IsChecked == true,
            OverrideHoldsReason: string.IsNullOrWhiteSpace(OverrideHoldsReasonBox.Text) ? null : OverrideHoldsReasonBox.Text.Trim(),
            ForceOverload: ForceOverloadCheck.IsChecked == true,
            OverrideConflicts: OverrideConflictsCheck.IsChecked == true);

        _resilienceStore.SaveEnrollmentDraft(draft);
    }

    private async void RestoreDraftButton_Click(object sender, RoutedEventArgs e)
    {
        var draft = _pendingRecoveryDraft;
        if (draft is null)
        {
            DraftRecoveryBar.IsOpen = false;
            _draftAutoSaveArmed = true;
            return;
        }

        _isRestoringDraft = true;
        DraftRecoveryBar.IsOpen = false;

        try
        {
            var matchedStudent = _allStudents.FirstOrDefault(s => string.Equals(s.Id, draft.StudentRecordId, StringComparison.Ordinal));
            if (matchedStudent is not null)
            {
                _selectedStudent = matchedStudent;
                UpdateStudentSwitcherHeader();
                RenderStudentCards();
                await LoadSelectedStudentContextAsync();
            }

            _suppressSelectionEvents = true;
            if (!string.IsNullOrWhiteSpace(draft.CourseId))
            {
                for (var i = 0; i < CourseComboBox.Items.Count; i++)
                {
                    if (CourseComboBox.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), draft.CourseId, StringComparison.Ordinal))
                    {
                        CourseComboBox.SelectedIndex = i;
                        break;
                    }
                }
            }

            for (var i = 0; i < YearLevelComboBox.Items.Count; i++)
            {
                if (YearLevelComboBox.Items[i] is ComboBoxItem ci && ci.Tag is int yr && yr == draft.AcademicYear)
                {
                    YearLevelComboBox.SelectedIndex = i;
                    break;
                }
            }

            if (draft.DiscountId is not null)
            {
                for (var i = 0; i < DiscountComboBox.Items.Count; i++)
                {
                    if (DiscountComboBox.Items[i] is ComboBoxItem ci && string.Equals(ci.Tag?.ToString(), draft.DiscountId, StringComparison.Ordinal))
                    {
                        DiscountComboBox.SelectedIndex = i;
                        break;
                    }
                }
            }

            _selectedSubjects.Clear();
            foreach (var entry in draft.SelectedSubjects)
            {
                _selectedSubjects[entry.SubjectId] = entry.ClassId;
            }

            if (draft.MiscFee.HasValue) MiscFeeBox.Value = draft.MiscFee.Value;
            if (draft.Downpayment.HasValue) DownpaymentBox.Value = draft.Downpayment.Value;
            RemarksBox.Text = draft.Remarks ?? string.Empty;
            OverrideWindowCheck.IsChecked = draft.OverrideWindow;
            OverrideHoldsCheck.IsChecked = draft.OverrideHolds;
            OverrideHoldsReasonBox.Text = draft.OverrideHoldsReason ?? string.Empty;
            ForceOverloadCheck.IsChecked = draft.ForceOverload;
            OverrideConflictsCheck.IsChecked = draft.OverrideConflicts;
            _suppressSelectionEvents = false;

            RenderSubjectsTable();
            RebuildTimetable();
            RenderReadinessDock();

            PageInfoBar.Severity = InfoBarSeverity.Success;
            PageInfoBar.Message = $"Restored unsaved enrollment draft for {draft.StudentDisplayName}.";
            PageInfoBar.IsOpen = true;
        }
        finally
        {
            _pendingRecoveryDraft = null;
            _isRestoringDraft = false;
            _draftAutoSaveArmed = true;
        }
    }

    private void DiscardDraftButton_Click(object sender, RoutedEventArgs e)
    {
        _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
        _pendingRecoveryDraft = null;
        DraftRecoveryBar.IsOpen = false;
        _draftAutoSaveArmed = true;
    }

    private void DraftField_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        SaveCurrentDraft();
    }

    private void DraftTextField_Changed(object sender, TextChangedEventArgs e)
    {
        SaveCurrentDraft();
    }

    private void PopulateInitialPickers()
    {
        _suppressSelectionEvents = true;

        _allStudents = _options?.Students ?? [];
        _selectedStudent = _allStudents.FirstOrDefault();
        RenderStudentCards();
        UpdateStudentSwitcherHeader();

        CourseComboBox.Items.Clear();
        foreach (var c in _options?.Courses ?? [])
        {
            var item = new ComboBoxItem { Content = c.Code, Tag = c.Id };
            ToolTipService.SetToolTip(item, $"{c.Code} — {c.Title}");
            CourseComboBox.Items.Add(item);
        }
        if (CourseComboBox.Items.Count > 0) CourseComboBox.SelectedIndex = 0;

        YearLevelComboBox.Items.Clear();
        for (var y = 1; y <= 5; y++)
        {
            var suffix = y switch { 1 => "1st", 2 => "2nd", 3 => "3rd", _ => $"{y}th" };
            YearLevelComboBox.Items.Add(new ComboBoxItem { Content = $"{suffix} Yr", Tag = y });
        }
        YearLevelComboBox.Items.Add(new ComboBoxItem { Content = "Grade 11", Tag = 11 });
        YearLevelComboBox.Items.Add(new ComboBoxItem { Content = "Grade 12", Tag = 12 });
        YearLevelComboBox.SelectedIndex = 0;

        DiscountComboBox.Items.Clear();
        DiscountComboBox.Items.Add(new ComboBoxItem { Content = "No Discount", Tag = "" });
        foreach (var d in _options?.Discounts ?? [])
        {
            DiscountComboBox.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Id });
        }
        DiscountComboBox.SelectedIndex = 0;

        _suppressSelectionEvents = false;
    }

    private void UpdateStudentSwitcherHeader()
    {
        if (_selectedStudent is null)
        {
            SelectedStudentAvatar.DisplayName = "Student";
            SelectedStudentNameText.Text = "Select a student...";
            SelectedStudentMetaText.Text = string.Empty;
            return;
        }

        SelectedStudentAvatar.DisplayName = _selectedStudent.FullName;
        SelectedStudentNameText.Text = _selectedStudent.FullName;
        SelectedStudentMetaText.Text = $"{_selectedStudent.StudentId} · {_selectedStudent.CourseCode} Yr {_selectedStudent.AcademicYear}";
    }

    private void StudentSwitcherButton_Click(object sender, RoutedEventArgs e)
    {
        var open = StudentPickerDrawer.Visibility != Visibility.Visible;
        StudentPickerDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        StudentSwitcherChevron.Glyph = open ? "\uE70E" : "\uE70D";
        if (open)
        {
            StudentFilterBox.Focus(FocusState.Programmatic);
        }
    }

    private void CloseStudentPicker_Click(object sender, RoutedEventArgs e)
    {
        StudentPickerDrawer.Visibility = Visibility.Collapsed;
        StudentSwitcherChevron.Glyph = "\uE70D";
    }

    private void RenderStudentCards()
    {
        StudentCardsList.Children.Clear();
        var q = StudentFilterBox.Text.Trim();
        var filtered = _serverSearchStudents is not null && q.Length >= 2
            ? _serverSearchStudents
            : (string.IsNullOrWhiteSpace(q)
                ? _allStudents
                : _allStudents.Where(s =>
                    s.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || s.StudentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || s.CourseCode.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList());

        StudentMatchCountText.Text = string.IsNullOrWhiteSpace(q)
            ? $"{filtered.Count} student{(filtered.Count == 1 ? "" : "s")}"
            : $"{filtered.Count} match{(filtered.Count == 1 ? "" : "es")}";

        if (filtered.Count == 0)
        {
            StudentCardsList.Children.Add(new TextBlock
            {
                Text = "No student records match your search.",
                FontSize = 11.5,
                Margin = new Thickness(4, 10, 4, 10),
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        foreach (var st in filtered.Take(40))
        {
            var isSelected = _selectedStudent is not null && _selectedStudent.Id == st.Id;

            var itemBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(8, 6, 8, 6),
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 0, 2),
                Background = isSelected ? BrushOf("KoBrandAccentSoftBrush") : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                BorderBrush = isSelected ? BrushOf("KoBrandAccentBrush") : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(1),
            };

            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var av = new PersonPicture { Width = 24, Height = 24, DisplayName = st.FullName, VerticalAlignment = VerticalAlignment.Center };

            var nameStack = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, st.FullName, q, fontSize: 12, baseWeight: FontWeights.SemiBold));
            nameStack.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, $"{st.StudentId} · Yr {st.AcademicYear}", q, fontSize: 10.5, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: monoFont));

            var badge = EnterpriseVisualHelper.CreateProgramBadge(this, st.CourseCode, q);
            badge.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetColumn(av, 0);
            Grid.SetColumn(nameStack, 1);
            Grid.SetColumn(badge, 2);
            row.Children.Add(av);
            row.Children.Add(nameStack);
            row.Children.Add(badge);

            itemBtn.Content = row;
            var captured = st;
            itemBtn.Click += async (_, _) =>
            {
                _selectedStudent = captured;
                UpdateStudentSwitcherHeader();
                RenderStudentCards();
                StudentPickerDrawer.Visibility = Visibility.Collapsed;
                StudentSwitcherChevron.Glyph = "\uE70D";
                await LoadSelectedStudentContextAsync();
            };

            StudentCardsList.Children.Add(itemBtn);
        }
    }

    private EnrollmentStudentOptionDto? GetSelectedStudent() => _selectedStudent;

    private string GetSelectedCourseId()
        => CourseComboBox.SelectedItem is ComboBoxItem ci ? (ci.Tag?.ToString() ?? "") : "";

    private int GetSelectedYearLevel()
        => YearLevelComboBox.SelectedItem is ComboBoxItem yi && yi.Tag is int y ? y : 1;

    private int? GetSelectedDiscountId()
        => DiscountComboBox.SelectedItem is ComboBoxItem di && int.TryParse(di.Tag?.ToString(), out var dId) ? dId : null;

    private void UpdatePeriodBadge()
    {
        var period = _studentContext?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;
        var label = period?.PhaseLabel ?? "Window Open";
        var (bgKey, fgKey) = (period?.Tone ?? "success").ToLowerInvariant() switch
        {
            "success" or "green" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
            "warning" or "amber" => ("KoWarningSoftBrush", "KoWarningBrush"),
            "danger" or "red" or "destructive" => ("KoDangerSoftBrush", "KoDangerBrush"),
            _ => ("KoInfoSoftBrush", "KoInfoBrush"),
        };
        PeriodBadge.Background = BrushOf(bgKey);
        PeriodBadgeText.Foreground = BrushOf(fgKey);
        PeriodBadgeText.Text = label;
    }

    private async void StudentFilterBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _studentSearchCts?.Cancel();
        _studentSearchCts = new CancellationTokenSource();
        var ct = _studentSearchCts.Token;

        StudentCardsList.Opacity = 0.65;
        try
        {
            await Task.Delay(220, ct);
            var q = StudentFilterBox.Text.Trim();
            if (q.Length >= 2)
            {
                var res = await _service.SearchIntakeStudentsAsync(q, ct);
                _serverSearchStudents = res.IsSuccess ? (res.Data ?? []) : null;
            }
            else
            {
                _serverSearchStudents = null;
            }
            RenderStudentCards();
            StudentCardsList.Opacity = 1.0;
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async Task LoadSelectedStudentContextAsync()
    {
        var chosen = GetSelectedStudent();
        if (chosen is null)
        {
            _studentContext = null;
            SelectedChecklistText.Text = string.Empty;
            RenderReadinessDock();
            return;
        }

        var res = await _service.GetIntakeStudentContextAsync(chosen.Id);
        if (!res.IsSuccess || res.Data is null)
        {
            return;
        }

        _studentContext = res.Data;
        _suppressSelectionEvents = true;

        for (var i = 0; i < CourseComboBox.Items.Count; i++)
        {
            if (CourseComboBox.Items[i] is ComboBoxItem ci && ci.Tag?.ToString() == _studentContext.CourseId)
            {
                CourseComboBox.SelectedIndex = i;
                break;
            }
        }
        for (var i = 0; i < YearLevelComboBox.Items.Count; i++)
        {
            if (YearLevelComboBox.Items[i] is ComboBoxItem yi && yi.Tag is int y && y == _studentContext.AcademicYear)
            {
                YearLevelComboBox.SelectedIndex = i;
                break;
            }
        }

        MiscFeeBox.Value = _studentContext.MiscellaneousFee;
        DownpaymentBox.Value = _studentContext.DefaultDownpayment;
        _suppressSelectionEvents = false;

        SelectedStudentAvatar.DisplayName = _studentContext.FullName;
        SelectedStudentNameText.Text = _studentContext.FullName;
        SelectedStudentMetaText.Text = $"{_studentContext.StudentId} · {_studentContext.CourseCode} Yr {_studentContext.AcademicYear}";
        SelectedChecklistText.Text = _studentContext.ChecklistSummary is not null
            ? $"{_studentContext.ChecklistSummary.ProgressPercentage:0.#}% passed"
            : string.Empty;

        var needsHoldsOverride = _studentContext.BlockingHoldsCount > 0;
        var needsWindowOverride = _studentContext.EnrollmentPeriod is { CanEnroll: false };
        OverrideHoldsCheck.Visibility = needsHoldsOverride ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsCheck.IsChecked = false;
        OverrideHoldsReasonBox.Visibility = Visibility.Collapsed;
        OverrideWindowCheck.Visibility = needsWindowOverride ? Visibility.Visible : Visibility.Collapsed;
        OverrideWindowCheck.IsChecked = false;
        PolicyOverrideCard.Visibility = (needsHoldsOverride || needsWindowOverride) ? Visibility.Visible : Visibility.Collapsed;

        UpdatePeriodBadge();
        await LoadSubjectsAsync();
        await RecalculateFeesAsync();
        RenderReadinessDock();
    }

    private async void ProgramOrDiscount_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressSelectionEvents) return;
        if (ReferenceEquals(sender, CourseComboBox) || ReferenceEquals(sender, YearLevelComboBox))
        {
            await LoadSubjectsAsync();
        }
        await RecalculateFeesAsync();
    }

    private async void MiscFeeBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!IsLoaded || _suppressSelectionEvents) return;
        await RecalculateFeesAsync();
    }

    private void OverrideWindowCheck_Changed(object sender, RoutedEventArgs e) => RenderReadinessDock();

    private void OverrideHoldsCheck_Changed(object sender, RoutedEventArgs e)
    {
        OverrideHoldsReasonBox.Visibility = OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RenderReadinessDock();
    }

    private async Task LoadSubjectsAsync()
    {
        var courseId = GetSelectedCourseId();
        if (string.IsNullOrWhiteSpace(courseId)) return;

        SubjectsLoadingRing.IsActive = true;
        SubjectsLoadingRing.Visibility = Visibility.Visible;
        SubjectsTableBody.Children.Clear();
        QuickBlocksPanel.Children.Clear();

        var studentId = GetSelectedStudent()?.Id;
        var res = await _service.GetIntakeSubjectsAsync(courseId, studentId, GetSelectedYearLevel(), _options?.Semester ?? 1);

        _loadedSubjects = res.IsSuccess && res.Data is not null ? res.Data : [];
        _selectedSubjects.Clear();
        _loadedSectionsBySubject.Clear();

        var recommendedIds = new List<(IntakeSubjectDto Subject, int SubId)>();
        foreach (var s in _loadedSubjects)
        {
            if (s.Recommended && int.TryParse(s.Id, out var sid))
            {
                _selectedSubjects[sid] = null;
                recommendedIds.Add((s, sid));
            }
        }

        // Preload sections for recommended subjects in parallel so Timetable & Quick Blocks light up immediately
        var sectionTasks = recommendedIds
            .Where(x => x.Subject.HasClasses)
            .Select(async x =>
            {
                var secRes = await _service.GetIntakeSubjectSectionsAsync(x.Subject.Id, courseId);
                return (x.SubId, Sections: secRes.IsSuccess && secRes.Data is not null ? secRes.Data : new List<IntakeSectionDto>());
            });

        var loadedPairs = await Task.WhenAll(sectionTasks);
        foreach (var (subId, sections) in loadedPairs)
        {
            _loadedSectionsBySubject[subId] = sections;
            var openSec = sections.FirstOrDefault(sec => !sec.IsFull) ?? sections.FirstOrDefault();
            if (openSec is not null && int.TryParse(openSec.Id, out var cId))
            {
                _selectedSubjects[subId] = cId;
            }
        }

        SubjectsLoadingRing.IsActive = false;
        SubjectsLoadingRing.Visibility = Visibility.Collapsed;

        RebuildTimetable();
        RenderQuickBlocks();
        RenderSubjectsTable();
        UpdateUnitsReadout();
    }

    // --- Quick Block Presets (1-Click Block Section Enrollment) ---

    private List<string> DiscoverBlockPresets()
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var secs in _loadedSectionsBySubject.Values)
        {
            foreach (var name in secs
                .Select(s => s.Section?.Trim() ?? "")
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }
        }

        var shared = counts
            .Where(kv => kv.Value >= 2)
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Key)
            .Take(6)
            .ToList();

        if (shared.Count > 0) return shared;

        return counts.Keys
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
    }

    private string? GetActiveBlockPreset(IReadOnlyList<string> blocks)
    {
        if (_selectedSubjects.Count == 0) return null;

        foreach (var block in blocks)
        {
            var eligibleCount = 0;
            var matchedCount = 0;

            foreach (var (subId, chosenClassId) in _selectedSubjects)
            {
                if (!_loadedSectionsBySubject.TryGetValue(subId, out var secs)) continue;
                var candidate = secs.FirstOrDefault(s => string.Equals(s.Section, block, StringComparison.OrdinalIgnoreCase));
                if (candidate is null) continue;

                eligibleCount++;
                if (chosenClassId.HasValue && candidate.Id == chosenClassId.Value.ToString())
                {
                    matchedCount++;
                }
            }

            if (eligibleCount >= 2 && matchedCount == eligibleCount)
            {
                return block;
            }
        }

        return null;
    }

    private void RenderQuickBlocks()
    {
        QuickBlocksPanel.Children.Clear();
        var blocks = DiscoverBlockPresets();

        if (blocks.Count == 0)
        {
            QuickBlocksPanel.Children.Add(new TextBlock
            {
                Text = "Select subjects below to assign sections",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            });
            return;
        }

        var activeBlock = GetActiveBlockPreset(blocks);
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        foreach (var block in blocks)
        {
            var isActive = string.Equals(activeBlock, block, StringComparison.OrdinalIgnoreCase);

            var pill = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(14),
                Background = BrushOf(isActive ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(isActive ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            AutomationProperties.SetName(pill, $"Block {block}");

            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new FontIcon
            {
                Glyph = isActive ? "\uE73E" : "\uE945",
                FontSize = 10,
                Foreground = BrushOf(isActive ? "KoBrandAccentTextBrush" : "TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            stack.Children.Add(new TextBlock
            {
                Text = block,
                FontSize = 11.5,
                FontFamily = monoFont,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(isActive ? "KoBrandAccentTextBrush" : "TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            pill.Content = stack;
            var capturedBlock = block;
            pill.Click += async (_, _) => await ApplyBlockPresetAsync(capturedBlock);
            QuickBlocksPanel.Children.Add(pill);
        }
    }

    private async Task ApplyBlockPresetAsync(string blockCode)
    {
        var courseId = GetSelectedCourseId();

        // Ensure all recommended subjects are selected
        foreach (var sub in _loadedSubjects.Where(s => s.Recommended))
        {
            if (!int.TryParse(sub.Id, out var subId)) continue;
            if (!_selectedSubjects.ContainsKey(subId))
            {
                _selectedSubjects[subId] = null;
            }
            if (sub.HasClasses && !_loadedSectionsBySubject.ContainsKey(subId) && !string.IsNullOrWhiteSpace(courseId))
            {
                var secRes = await _service.GetIntakeSubjectSectionsAsync(sub.Id, courseId);
                if (secRes.IsSuccess && secRes.Data is not null)
                {
                    _loadedSectionsBySubject[subId] = secRes.Data;
                }
            }
        }

        // First pass: snap every subject that has a section matching blockCode
        foreach (var subId in _selectedSubjects.Keys.ToList())
        {
            if (!_loadedSectionsBySubject.TryGetValue(subId, out var secs) || secs.Count == 0) continue;
            var match = secs.FirstOrDefault(s => string.Equals(s.Section, blockCode, StringComparison.OrdinalIgnoreCase));
            if (match is not null && int.TryParse(match.Id, out var cId))
            {
                _selectedSubjects[subId] = cId;
            }
            else if (!_selectedSubjects[subId].HasValue)
            {
                var openSec = secs.FirstOrDefault(s => !s.IsFull) ?? secs[0];
                if (int.TryParse(openSec.Id, out var fallbackId))
                {
                    _selectedSubjects[subId] = fallbackId;
                }
            }
        }

        RebuildTimetable();
        RenderQuickBlocks();
        RenderSubjectsTable();
        UpdateUnitsReadout();
        await RecalculateFeesAsync();
    }

    private List<TimetableSubjectInput> BuildTimetableInputs()
    {
        var list = new List<TimetableSubjectInput>();
        for (var idx = 0; idx < _loadedSubjects.Count; idx++)
        {
            var sub = _loadedSubjects[idx];
            if (!int.TryParse(sub.Id, out var subId) || !_selectedSubjects.ContainsKey(subId))
            {
                continue;
            }

            var chosenClassId = _selectedSubjects[subId];
            IntakeSectionDto? matchedSec = null;
            if (chosenClassId.HasValue && _loadedSectionsBySubject.TryGetValue(subId, out var sections))
            {
                matchedSec = sections.FirstOrDefault(s => s.Id == chosenClassId.Value.ToString());
            }

            list.Add(new TimetableSubjectInput(
                SubjectKey: sub.Id,
                SubjectCode: sub.Code,
                SubjectTitle: sub.Title,
                Section: matchedSec?.Section ?? "Unassigned",
                Instructor: matchedSec?.Faculty ?? "TBA",
                Schedules: matchedSec?.Schedules ?? [],
                PaletteIndex: idx,
                HasSeat: matchedSec is not null));
        }

        return list;
    }

    private void RebuildTimetable()
    {
        var inputs = BuildTimetableInputs();
        _activeConflicts = CreateTimetable.SetSubjects(inputs);
        RenderReadinessDock();
    }

    // --- Hairline-Divided Subject Rows + Interactive Section Flyout Picker ---

    private void RenderSubjectsTable()
    {
        SubjectsTableBody.Children.Clear();
        _subjectRowBorders.Clear();
        _subjectSectionButtons.Clear();

        var courseId = GetSelectedCourseId();
        var query = SubjectSearchBox.Text.Trim();
        var rows = string.IsNullOrWhiteSpace(query)
            ? _loadedSubjects
            : _loadedSubjects.Where(s =>
                s.Code.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        if (rows.Count == 0)
        {
            SubjectsTableBody.Children.Add(new TextBlock
            {
                Text = "No curriculum subjects match this program and filter.",
                FontSize = 12,
                Margin = new Thickness(16, 18, 16, 18),
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var conflictSubjectKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _activeConflicts)
        {
            conflictSubjectKeys.Add(c.SubjectAKey);
            conflictSubjectKeys.Add(c.SubjectBKey);
        }

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        var transparentBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

        for (var i = 0; i < rows.Count; i++)
        {
            var sub = rows[i];
            if (!int.TryParse(sub.Id, out var subId)) continue;
            var paletteIdx = _loadedSubjects.IndexOf(sub);
            if (paletteIdx < 0) paletteIdx = i;

            var isSelected = _selectedSubjects.ContainsKey(subId);
            var hasConflict = isSelected && conflictSubjectKeys.Contains(sub.Id);
            var (_, _, palAccent, _) = WeeklyTimetableControl.GetSubjectPalette(this, paletteIdx);

            // Clean hairline-divided flat row (ZERO nested grey card borders!)
            var rowBorder = new Border
            {
                Padding = new Thickness(14, 9, 14, 10),
                Background = hasConflict ? BrushOf("KoDangerSoftBrush") : transparentBrush,
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            _subjectRowBorders[subId] = rowBorder;

            var outerStack = new StackPanel { Spacing = 6 };

            // Top line: Synced Color Dot + CheckBox(Code + Title) + Units + Compact Status Pill
            var topGrid = new Grid { ColumnSpacing = 7 };
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var colorDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = isSelected ? (hasConflict ? BrushOf("KoDangerBrush") : palAccent) : BrushOf("CardStrokeColorDefaultBrush"),
            };

            var titlePanel = new StackPanel
            {
                Spacing = 0,
                Children =
                {
                    EnterpriseVisualHelper.BuildHighlightedText(this, sub.Code, query, fontSize: 12.5, baseWeight: FontWeights.SemiBold, fontFamily: monoFont),
                    EnterpriseVisualHelper.BuildHighlightedText(this, sub.Title, query, fontSize: 11.5, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush"),
                },
            };
            if (!sub.PrerequisiteSatisfied && !string.IsNullOrWhiteSpace(sub.MissingPrerequisite))
            {
                titlePanel.Children.Add(new TextBlock
                {
                    Text = $"Missing prereq: {sub.MissingPrerequisite}",
                    FontSize = 10.5,
                    Foreground = BrushOf("KoWarningBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            var cb = new CheckBox
            {
                IsChecked = isSelected,
                MinWidth = 0,
                Padding = new Thickness(5, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = titlePanel,
            };

            var unitsText = new TextBlock
            {
                Text = $"{sub.Units:0.#}u",
                FontFamily = monoFont,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };

            var tagLabel = hasConflict
                ? "Clash"
                : (sub.AlreadyPassed ? "Passed"
                : (!sub.PrerequisiteSatisfied ? "Prereq"
                : (sub.IsFailedRetake ? "Retake"
                : (sub.Recommended ? "Rec" : $"Yr {sub.AcademicYear}"))));
            var (bgKey, fgKey) = hasConflict
                ? ("KoDangerSoftBrush", "KoDangerBrush")
                : (sub.IsFailedRetake || !sub.PrerequisiteSatisfied
                    ? ("KoWarningSoftBrush", "KoWarningBrush")
                    : (sub.Recommended ? ("KoSuccessSoftBrush", "KoSuccessBrush") : ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush")));

            var tag = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(bgKey),
                Child = new TextBlock { Text = tagLabel, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey) },
            };

            Grid.SetColumn(colorDot, 0);
            Grid.SetColumn(cb, 1);
            Grid.SetColumn(unitsText, 2);
            Grid.SetColumn(tag, 3);
            topGrid.Children.Add(colorDot);
            topGrid.Children.Add(cb);
            topGrid.Children.Add(unitsText);
            topGrid.Children.Add(tag);
            outerStack.Children.Add(topGrid);

            // Second line: Compact Interactive Section Pill Button (opens native Flyout with live clash badges!)
            if (isSelected)
            {
                var chosenClassId = _selectedSubjects.GetValueOrDefault(subId);
                IntakeSectionDto? chosenSec = null;
                if (chosenClassId.HasValue && _loadedSectionsBySubject.TryGetValue(subId, out var secs))
                {
                    chosenSec = secs.FirstOrDefault(s => s.Id == chosenClassId.Value.ToString());
                }

                var secBtn = new Button
                {
                    Height = 27,
                    Margin = new Thickness(34, 0, 0, 0),
                    Padding = new Thickness(9, 0, 8, 0),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    CornerRadius = new CornerRadius(5),
                    IsEnabled = sub.HasClasses,
                    Background = BrushOf(hasConflict ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf(hasConflict ? "KoDangerBrush" : "KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                };
                AutomationProperties.SetName(secBtn, $"Section for {sub.Code}");

                var pillGrid = new Grid { ColumnSpacing = 6 };
                pillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                pillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                pillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var secCodeText = new TextBlock
                {
                    Text = chosenSec is not null
                        ? chosenSec.Section
                        : (sub.HasClasses ? "Unassigned" : "No open sections"),
                    FontFamily = monoFont,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(hasConflict ? "KoDangerBrush" : (chosenSec is not null ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush")),
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var secMetaText = new TextBlock
                {
                    Text = chosenSec is not null
                        ? $"{chosenSec.EnrolledCount}/{chosenSec.MaxSlots} · {ShortenScheduleSummary(chosenSec)}"
                        : (sub.HasClasses ? "Click to pick section" : ""),
                    FontSize = 10.5,
                    Foreground = BrushOf(hasConflict ? "KoDangerBrush" : "TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };

                var chevron = new FontIcon
                {
                    Glyph = "\uE70D",
                    FontSize = 8.5,
                    Foreground = BrushOf(hasConflict ? "KoDangerBrush" : "TextFillColorTertiaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                };

                Grid.SetColumn(secCodeText, 0);
                Grid.SetColumn(secMetaText, 1);
                Grid.SetColumn(chevron, 2);
                pillGrid.Children.Add(secCodeText);
                pillGrid.Children.Add(secMetaText);
                pillGrid.Children.Add(chevron);
                secBtn.Content = pillGrid;

                var capturedSubForFlyout = sub;
                var capturedSubIdForFlyout = subId;
                secBtn.Click += async (_, _) => await OpenSectionFlyoutAsync(capturedSubForFlyout, capturedSubIdForFlyout, secBtn);

                _subjectSectionButtons[subId] = secBtn;
                outerStack.Children.Add(secBtn);
            }

            var capturedKey = sub.Id;
            var capturedSub = sub;
            var capturedId = subId;
            var capturedHasConflict = hasConflict;

            rowBorder.PointerEntered += (_, _) =>
            {
                if (!capturedHasConflict)
                {
                    rowBorder.Background = BrushOf("KoSurfaceSubtleBrush");
                }
                CreateTimetable.SetHighlightedSubject(capturedKey);
            };
            rowBorder.PointerExited += (_, _) =>
            {
                rowBorder.Background = capturedHasConflict ? BrushOf("KoDangerSoftBrush") : transparentBrush;
                CreateTimetable.SetHighlightedSubject(null);
            };

            cb.Checked += async (_, _) =>
            {
                _selectedSubjects[capturedId] = null;
                if (capturedSub.HasClasses && !_loadedSectionsBySubject.ContainsKey(capturedId))
                {
                    var secRes = await _service.GetIntakeSubjectSectionsAsync(capturedSub.Id, courseId);
                    if (secRes.IsSuccess && secRes.Data is not null)
                    {
                        _loadedSectionsBySubject[capturedId] = secRes.Data;
                    }
                }

                if (_loadedSectionsBySubject.TryGetValue(capturedId, out var secs) && secs.Count > 0)
                {
                    var others = BuildTimetableInputs();
                    var clashFree = secs.FirstOrDefault(s => !s.IsFull && ScheduleConflictEngine.FindCandidateSectionConflicts(capturedSub.Id, s, others).Count == 0)
                        ?? secs.FirstOrDefault(s => !s.IsFull)
                        ?? secs[0];
                    if (int.TryParse(clashFree.Id, out var cId))
                    {
                        _selectedSubjects[capturedId] = cId;
                    }
                }

                RebuildTimetable();
                RenderQuickBlocks();
                RenderSubjectsTable();
                UpdateUnitsReadout();
                await RecalculateFeesAsync();
            };

            cb.Unchecked += async (_, _) =>
            {
                _selectedSubjects.Remove(capturedId);
                RebuildTimetable();
                RenderQuickBlocks();
                RenderSubjectsTable();
                UpdateUnitsReadout();
                await RecalculateFeesAsync();
            };

            rowBorder.Child = outerStack;
            SubjectsTableBody.Children.Add(rowBorder);
        }
    }

    private static string ShortenScheduleSummary(IntakeSectionDto sec)
    {
        if (sec.Schedules is { Count: > 0 })
        {
            var days = string.Join("/", sec.Schedules.Select(s => ScheduleConflictEngine.NormalizeDay(s.Day) switch
            {
                "Monday" => "M",
                "Tuesday" => "T",
                "Wednesday" => "W",
                "Thursday" => "Th",
                "Friday" => "F",
                "Saturday" => "Sat",
                "Sunday" => "Sun",
                _ => s.Day,
            }).Distinct());
            var first = sec.Schedules[0];
            var sMin = ScheduleConflictEngine.ParseTimeToMinutes(first.StartTime);
            var eMin = ScheduleConflictEngine.ParseTimeToMinutes(first.EndTime);
            if (sMin >= 0 && eMin > sMin)
            {
                return $"{days} {ScheduleConflictEngine.FormatCompactTime(sMin)}–{ScheduleConflictEngine.FormatCompactTime(eMin)}";
            }
        }
        return sec.Schedule;
    }

    private async Task OpenSectionFlyoutAsync(IntakeSubjectDto sub, int subId, Button anchor)
    {
        var courseId = GetSelectedCourseId();
        if (!_loadedSectionsBySubject.ContainsKey(subId) && !string.IsNullOrWhiteSpace(courseId))
        {
            var secRes = await _service.GetIntakeSubjectSectionsAsync(sub.Id, courseId);
            if (secRes.IsSuccess && secRes.Data is not null)
            {
                _loadedSectionsBySubject[subId] = secRes.Data;
            }
        }

        var secs = _loadedSectionsBySubject.GetValueOrDefault(subId) ?? [];
        var chosenClassId = _selectedSubjects.GetValueOrDefault(subId);
        var currentInputs = BuildTimetableInputs();
        var monoFont = new FontFamily("Cascadia Mono, Consolas");

        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedTop,
        };

        var root = new StackPanel { Width = 310, Spacing = 8 };
        root.Children.Add(new TextBlock
        {
            Text = $"CHOOSE SECTION · {sub.Code}",
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });

        var optionsList = new StackPanel { Spacing = 4 };
        foreach (var sec in secs)
        {
            var isCurrent = chosenClassId.HasValue && sec.Id == chosenClassId.Value.ToString();
            var clashWarnings = ScheduleConflictEngine.FindCandidateSectionConflicts(sub.Id, sec, currentInputs);
            var hasClash = clashWarnings.Count > 0;

            var optBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(isCurrent
                    ? "KoBrandAccentSoftBrush"
                    : (hasClash ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush")),
                BorderBrush = BrushOf(isCurrent
                    ? "KoBrandAccentBrush"
                    : (hasClash ? "KoDangerBrush" : "KoHairlineBorderBrush")),
                BorderThickness = new Thickness(1),
            };
            AutomationProperties.SetName(optBtn, $"Select section {sec.Section} for {sub.Code}");

            var stack = new StackPanel { Spacing = 3 };

            var headerGrid = new Grid { ColumnSpacing = 6 };
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            if (isCurrent)
            {
                titleRow.Children.Add(new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 10.5,
                    Foreground = BrushOf("KoBrandAccentTextBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            titleRow.Children.Add(new TextBlock
            {
                Text = sec.Section,
                FontFamily = monoFont,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(isCurrent ? "KoBrandAccentTextBrush" : "TextFillColorPrimaryBrush"),
            });

            var seatPill = new Border
            {
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 2),
                Background = BrushOf(sec.IsFull ? "KoDangerSoftBrush" : "KoWorkspaceSurfaceBrush"),
                Child = new TextBlock
                {
                    Text = sec.IsFull ? $"Full ({sec.EnrolledCount}/{sec.MaxSlots})" : $"{sec.EnrolledCount}/{sec.MaxSlots} seats",
                    FontFamily = monoFont,
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf(sec.IsFull ? "KoDangerBrush" : "TextFillColorSecondaryBrush"),
                },
            };

            Grid.SetColumn(titleRow, 0);
            Grid.SetColumn(seatPill, 1);
            headerGrid.Children.Add(titleRow);
            headerGrid.Children.Add(seatPill);
            stack.Children.Add(headerGrid);

            stack.Children.Add(new TextBlock
            {
                Text = $"{sec.Schedule} · {sec.Faculty}",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            if (hasClash)
            {
                stack.Children.Add(new TextBlock
                {
                    Text = $"⚠ Clash: {clashWarnings[0]}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoDangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            optBtn.Content = stack;
            var capturedSecId = sec.Id;
            optBtn.Click += (_, _) =>
            {
                if (int.TryParse(capturedSecId, out var cId))
                {
                    _selectedSubjects[subId] = cId;
                }
                flyout.Hide();
                RebuildTimetable();
                RenderQuickBlocks();
                RenderSubjectsTable();
            };

            optionsList.Children.Add(optBtn);
        }

        // Unassigned option
        var unassignBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(10, 6, 10, 6),
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Content = new TextBlock
            {
                Text = "Leave Unassigned (Assign later)",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            },
        };
        unassignBtn.Click += (_, _) =>
        {
            _selectedSubjects[subId] = null;
            flyout.Hide();
            RebuildTimetable();
            RenderQuickBlocks();
            RenderSubjectsTable();
        };

        root.Children.Add(optionsList);
        root.Children.Add(unassignBtn);
        flyout.Content = root;
        flyout.ShowAt(anchor);
    }

    private void OnTimetableSubjectHovered(string? subjectKey)
    {
        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        foreach (var (subId, border) in _subjectRowBorders)
        {
            var isMatch = !string.IsNullOrEmpty(subjectKey) && subId.ToString() == subjectKey;
            var hasClash = _activeConflicts.Any(c => c.SubjectAKey == subId.ToString() || c.SubjectBKey == subId.ToString());
            border.Background = isMatch
                ? BrushOf("KoBrandAccentSoftBrush")
                : (hasClash ? BrushOf("KoDangerSoftBrush") : transparent);
        }
    }

    private async void OnTimetableSubjectClicked(string subjectKey)
    {
        if (!int.TryParse(subjectKey, out var subId)) return;
        if (_subjectRowBorders.TryGetValue(subId, out var border))
        {
            border.StartBringIntoView();
        }
        var sub = _loadedSubjects.FirstOrDefault(s => s.Id == subjectKey);
        if (sub is not null && _subjectSectionButtons.TryGetValue(subId, out var secBtn) && secBtn.IsEnabled)
        {
            await OpenSectionFlyoutAsync(sub, subId, secBtn);
        }
    }

    private async void SubjectSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _subjectSearchCts?.Cancel();
        _subjectSearchCts = new CancellationTokenSource();
        var ct = _subjectSearchCts.Token;

        SubjectsTableBody.Opacity = 0.65;
        try
        {
            await Task.Delay(160, ct);
            RenderSubjectsTable();
            SubjectsTableBody.Opacity = 1.0;
        }
        catch (TaskCanceledException)
        {
        }
    }

    private async void AutoLoadRecommendedButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadSubjectsAsync();
        await RecalculateFeesAsync();
    }

    private void UpdateUnitsReadout()
    {
        var chosen = _loadedSubjects.Where(s => int.TryParse(s.Id, out var id) && _selectedSubjects.ContainsKey(id)).ToList();
        var units = chosen.Sum(s => s.Units);
        var cap = _studentContext?.RecommendedUnitCap ?? 24;
        SelectedUnitsReadout.Text = $"{chosen.Count} subj · {units:0.#}/{cap}u";
        SelectedUnitsReadout.Foreground = BrushOf(units > cap ? "KoWarningBrush" : "TextFillColorSecondaryBrush");
    }

    private async Task RecalculateFeesAsync()
    {
        var st = GetSelectedStudent();
        if (st is null || !int.TryParse(st.Id, out var studentPk))
        {
            _calculatedFees = null;
            RenderFeeBreakdown();
            return;
        }

        FeeCalcRing.IsActive = true;
        FeeCalcRing.Visibility = Visibility.Visible;

        var payload = _selectedSubjects.Select(kv => new IntakeSubjectInput(kv.Key, kv.Value)).ToList();
        var res = await _service.CalculateIntakeFeesAsync(new IntakeCalculateFeesRequest(
            StudentId: studentPk,
            Subjects: payload,
            DiscountId: GetSelectedDiscountId(),
            MiscellaneousFee: double.IsNaN(MiscFeeBox.Value) ? null : MiscFeeBox.Value,
            SchoolYear: _options?.SchoolYear,
            Semester: _options?.Semester));

        FeeCalcRing.IsActive = false;
        FeeCalcRing.Visibility = Visibility.Collapsed;

        _calculatedFees = res.IsSuccess ? res.Data : null;
        if (_calculatedFees is not null && (double.IsNaN(DownpaymentBox.Value) || DownpaymentBox.Value <= 0))
        {
            DownpaymentBox.Value = _calculatedFees.RecommendedDownpayment;
        }
        RenderFeeBreakdown();
    }

    private void RenderFeeBreakdown()
    {
        FeeBreakdownGrid.Children.Clear();
        FeeBreakdownGrid.RowDefinitions.Clear();

        if (_calculatedFees is null)
        {
            DockTotalTuitionText.Text = "₱0.00";
            FeeBreakdownGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            FeeBreakdownGrid.Children.Add(new TextBlock
            {
                Text = "Select subjects to calculate live tuition.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        DockTotalTuitionText.Text = $"₱{_calculatedFees.OverallTuition:N2}";

        void AddRow(string label, string val, bool bold = false, string? fgKey = null)
        {
            var r = FeeBreakdownGrid.RowDefinitions.Count;
            FeeBreakdownGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var l = new TextBlock
            {
                Text = label,
                FontSize = bold ? 12.5 : 11.5,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = BrushOf(bold ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
            };
            var v = new TextBlock
            {
                Text = val,
                HorizontalAlignment = HorizontalAlignment.Right,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = bold ? 13.5 : 11.5,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = BrushOf(fgKey ?? "TextFillColorPrimaryBrush"),
            };
            Grid.SetRow(l, r); Grid.SetColumn(l, 0);
            Grid.SetRow(v, r); Grid.SetColumn(v, 1);
            FeeBreakdownGrid.Children.Add(l);
            FeeBreakdownGrid.Children.Add(v);
        }

        FeeBreakdownGrid.ColumnDefinitions.Clear();
        FeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        FeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        AddRow($"Lecture ({_calculatedFees.LectureUnits:0.#}u)", $"₱{_calculatedFees.LectureFee:N2}");
        if (_calculatedFees.LaboratoryFee > 0)
            AddRow($"Laboratory ({_calculatedFees.LaboratoryUnits:0.#}u)", $"₱{_calculatedFees.LaboratoryFee:N2}");
        AddRow("Miscellaneous", $"₱{_calculatedFees.MiscellaneousFee:N2}");
        if (_calculatedFees.DiscountAmount > 0)
            AddRow($"Discount ({_calculatedFees.DiscountPercentage:0.#}%)", $"-₱{_calculatedFees.DiscountAmount:N2}", fgKey: "KoSuccessBrush");
        if (_calculatedFees.LateFee > 0)
            AddRow("Late Fee", $"₱{_calculatedFees.LateFee:N2}", fgKey: "KoWarningBrush");

        var sepRow = FeeBreakdownGrid.RowDefinitions.Count;
        FeeBreakdownGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var divider = new Border { Height = 1, Margin = new Thickness(0, 3, 0, 3), Background = BrushOf("KoHairlineBorderBrush") };
        Grid.SetRow(divider, sepRow);
        Grid.SetColumnSpan(divider, 2);
        FeeBreakdownGrid.Children.Add(divider);

        AddRow("Total Tuition", $"₱{_calculatedFees.OverallTuition:N2}", bold: true);
    }

    private void RenderReadinessDock()
    {
        DockReadinessPanel.Children.Clear();

        void AddPill(string glyph, string text, string bgKey, string fgKey)
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontSize = 10.5,
                Foreground = BrushOf(fgKey),
                VerticalAlignment = VerticalAlignment.Center,
            });
            stack.Children.Add(new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf(fgKey),
                VerticalAlignment = VerticalAlignment.Center,
            });

            DockReadinessPanel.Children.Add(new Border
            {
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(bgKey),
                Child = stack,
            });
        }

        var period = _studentContext?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;
        if (period is { CanEnroll: false })
        {
            var ov = OverrideWindowCheck.IsChecked == true;
            AddPill(ov ? "\uE7BA" : "\uE711", ov ? "Window Overridden" : period.PhaseLabel, ov ? "KoWarningSoftBrush" : "KoDangerSoftBrush", ov ? "KoWarningBrush" : "KoDangerBrush");
        }
        else if (period is { IsLate: true })
        {
            AddPill("\uE7BA", "Late Window", "KoWarningSoftBrush", "KoWarningBrush");
        }
        else
        {
            AddPill("\uE73E", period?.PhaseLabel ?? "Window Open", "KoSuccessSoftBrush", "KoSuccessBrush");
        }

        if (_studentContext?.ExistingEnrollment is not null)
        {
            AddPill("\uE711", $"Already {_studentContext.ExistingEnrollment.Status}", "KoDangerSoftBrush", "KoDangerBrush");
        }

        var holds = _studentContext?.BlockingHoldsCount ?? 0;
        if (holds > 0)
        {
            var ov = OverrideHoldsCheck.IsChecked == true;
            AddPill("\uE7BA", ov ? $"{holds} Holds (Override)" : $"{holds} Blocking Hold{(holds == 1 ? "" : "s")}", ov ? "KoWarningSoftBrush" : "KoDangerSoftBrush", ov ? "KoWarningBrush" : "KoDangerBrush");
        }
        else
        {
            AddPill("\uE73E", "Holds Clear", "KoSuccessSoftBrush", "KoSuccessBrush");
        }

        var chosen = _loadedSubjects.Where(s => int.TryParse(s.Id, out var id) && _selectedSubjects.ContainsKey(id)).ToList();
        var units = chosen.Sum(s => s.Units);
        var cap = _studentContext?.RecommendedUnitCap ?? 24;
        var overCap = units > cap;
        AddPill(
            overCap ? "\uE7BA" : "\uE736",
            $"{chosen.Count} subj · {units:0.#}/{cap}u",
            overCap ? "KoWarningSoftBrush" : "KoSurfaceSubtleBrush",
            overCap ? "KoWarningBrush" : "TextFillColorPrimaryBrush");

        if (_activeConflicts.Count > 0)
        {
            AddPill("\uE7BA", $"{_activeConflicts.Count} {(_activeConflicts.Count == 1 ? "Clash" : "Clashes")}", "KoDangerSoftBrush", "KoDangerBrush");
        }
        else if (chosen.Count > 0)
        {
            AddPill("\uE73E", "No Clashes", "KoSuccessSoftBrush", "KoSuccessBrush");
        }

        SaveCurrentDraft();
    }

    private async void SubmitEnrollment_Click(object sender, RoutedEventArgs e) => await SubmitAsync();

    private async Task SubmitAsync()
    {
        var chosenStudent = GetSelectedStudent();
        if (chosenStudent is null || !int.TryParse(chosenStudent.Id, out var studentPk))
        {
            ShowError("Please select a valid student record first.");
            return;
        }

        if (OverrideHoldsCheck.IsChecked == true && string.IsNullOrWhiteSpace(OverrideHoldsReasonBox.Text))
        {
            ShowError("An audit reason is required when overriding active student holds.");
            return;
        }

        SubmitEnrollmentButton.IsEnabled = false;

        int? courseId = int.TryParse(GetSelectedCourseId(), out var cId) ? cId : null;
        var req = new CreateEnrollmentRequest(
            StudentId: studentPk,
            CourseId: courseId,
            AcademicYear: GetSelectedYearLevel(),
            SchoolYear: _options?.SchoolYear,
            Semester: _options?.Semester,
            Status: null,
            Subjects: _selectedSubjects.Count > 0
                ? _selectedSubjects.Select(kv => new IntakeSubjectInput(kv.Key, kv.Value)).ToList()
                : null,
            DiscountId: GetSelectedDiscountId(),
            MiscellaneousFee: double.IsNaN(MiscFeeBox.Value) ? null : MiscFeeBox.Value,
            OverallTuition: _calculatedFees?.OverallTuition,
            Downpayment: double.IsNaN(DownpaymentBox.Value) ? 0 : DownpaymentBox.Value,
            Remarks: string.IsNullOrWhiteSpace(RemarksBox.Text) ? null : RemarksBox.Text.Trim(),
            OverrideWindow: OverrideWindowCheck.IsChecked == true,
            OverrideHolds: OverrideHoldsCheck.IsChecked == true,
            OverrideHoldsReason: string.IsNullOrWhiteSpace(OverrideHoldsReasonBox.Text) ? null : OverrideHoldsReasonBox.Text.Trim(),
            ForceOverload: ForceOverloadCheck.IsChecked == true,
            OverrideScheduleConflicts: OverrideConflictsCheck.IsChecked == true);

        var res = await _service.CreateEnrollmentAsync(req);

        SubmitEnrollmentButton.IsEnabled = true;

        if (res.IsSuccess)
        {
            _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                category: "enrollment",
                title: $"Enrolled {chosenStudent.FullName}",
                subtitle: $"{chosenStudent.StudentId} · {_selectedSubjects.Count} subjects",
                routeTag: "enrollments");
            EnrollmentPageFeedback.PendingResult = res;
            NavigateBack();
        }
        else
        {
            ShowError(res.ErrorMessage ?? "Could not submit enrollment.");
        }
    }

    private void ShowError(string message)
    {
        PageInfoBar.Severity = InfoBarSeverity.Error;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private void BackToEnrollments_Click(object sender, RoutedEventArgs e) => NavigateBack();

    private void NavigateBack()
    {
        if (Frame is not null && Frame.CanGoBack)
        {
            Frame.GoBack();
        }
        else
        {
            Frame?.Navigate(typeof(EnrollmentsPage));
        }
    }
}
