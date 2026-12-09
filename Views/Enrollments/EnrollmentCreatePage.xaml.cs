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

    private int _currentStep = 1;
    private string? _preselectStudentId;
    private string? _fromEnrollmentId;

    private EnrollmentDraftRecord? _pendingRecoveryDraft;
    private bool _draftAutoSaveArmed;
    private bool _isRestoringDraft;
    private bool _userEditedDownpayment;
    private bool _suppressEvents;
    private bool _isDirty;

    private EnrollmentOptionsDto? _options;
    private IntakeStudentContextDto? _studentContext;
    private IntakeFeeCalculationDto? _calculatedFees;
    private EnrollmentStudentOptionDto? _selectedStudent;

    private List<EnrollmentStudentOptionDto> _allStudents = [];
    private List<EnrollmentStudentOptionDto>? _serverSearchStudents;
    private List<IntakeSubjectDto> _catalogSubjects = [];
    private string _catalogFilter = "recommended";

    private readonly List<EnrollmentSubjectDraft> _selectedSubjects = [];
    private readonly List<EditableAdditionalFeeItem> _additionalFees = [];
    private readonly Dictionary<int, List<IntakeSectionDto>> _loadedSectionsBySubject = [];
    private readonly Dictionary<int, Border> _step3RowBorders = [];
    private readonly Dictionary<int, Button> _step3SectionButtons = [];
    private IReadOnlyList<ScheduleConflictDto> _activeConflicts = [];

    private CancellationTokenSource? _studentSearchCts;
    private CancellationTokenSource? _catalogSearchCts;
    private CancellationTokenSource? _feeCalcCts;

    public EnrollmentCreatePage()
    {
        _suppressEvents = true;
        InitializeComponent();
        _suppressEvents = false;
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _resilienceStore = App.Services.GetRequiredService<LocalResilienceStore>();

        CreateTimetable.SubjectHovered += OnTimetableSubjectHovered;
        CreateTimetable.SubjectClicked += OnTimetableSubjectClicked;

        Loaded += EnrollmentCreatePage_Loaded;
        Unloaded += EnrollmentCreatePage_Unloaded;
        ActualThemeChanged += EnrollmentCreatePage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private bool CanManageTuitionFees => _studentContext?.CanManageTuitionFees ?? _options?.CanManageTuitionFees ?? true;

    private EnrollmentBillingConfigDto ActiveBillingConfig =>
        _studentContext?.BillingConfiguration
        ?? _options?.BillingDefaults
        ?? new EnrollmentBillingConfigDto();

    private string DraftServerId => _session.ActiveServer?.Id ?? "default";
    private int? DraftSchoolId => _session.Context?.CurrentSchoolId;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is EnrollmentCreateNavArgs nav)
        {
            _preselectStudentId = nav.PreselectStudentId;
            _fromEnrollmentId = nav.FromEnrollmentId;
            if (nav.Options is not null) _options = nav.Options;
        }
        else if (e.Parameter is EnrollmentOptionsDto opts)
        {
            _options = opts;
        }
    }

    private void EnrollmentCreatePage_Unloaded(object sender, RoutedEventArgs e)
    {
        _studentSearchCts?.Cancel();
        _catalogSearchCts?.Cancel();
        _feeCalcCts?.Cancel();
    }

    private void EnrollmentCreatePage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdatePeriodBadge();
        UpdateStepperVisuals();
        RenderStudentSearchResults();
        RenderSelectedSubjects();
        RenderCatalogSubjects();
        RenderQuickBlocks();
        RenderStep3Sections();
        RebuildTimetable();
        RenderAdditionalFees();
        RenderStep4ChecklistAndOverrides();
        RenderRailAndReadiness();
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
        RenderStudentSearchResults();
        UpdateStepperVisuals();
        RenderRailAndReadiness();

        // Preselect student only when explicitly requested (e.g. from StudentsPage or Re-enroll Next Term)
        if (!string.IsNullOrWhiteSpace(_fromEnrollmentId))
        {
            var prevRes = await _service.GetDetailAsync(_fromEnrollmentId);
            if (prevRes.IsSuccess && prevRes.Data is { } prev)
            {
                var nextSem = prev.Semester == 1 ? 2 : 1;
                var nextYr = prev.Semester >= 2 ? Math.Min(5, prev.YearLevel + 1) : prev.YearLevel;
                SelectComboByTag(SemesterComboBox, nextSem.ToString());
                SelectComboByTag(YearLevelComboBox, nextYr.ToString());
                await SelectStudentByIdAsync(prev.StudentRecordId, prev.StudentName, prev.StudentId, prev.CourseId, prev.Program, nextYr);
            }
        }
        else if (!string.IsNullOrWhiteSpace(_preselectStudentId))
        {
            await SelectStudentByIdAsync(_preselectStudentId);
        }

        CheckForSavedDraft();
    }

    // ======================== PICKERS & INITIALIZATION ========================

    private void PopulateInitialPickers()
    {
        _suppressEvents = true;

        _allStudents = _options?.Students ?? [];

        CourseComboBox.Items.Clear();
        foreach (var c in _options?.Courses ?? [])
        {
            CourseComboBox.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        if (CourseComboBox.Items.Count > 0) CourseComboBox.SelectedIndex = 0;

        SemesterComboBox.Items.Clear();
        var sems = _options?.AvailableSemesters is { Count: > 0 } avail
            ? avail
            : [new KeyLabelOptionDto("1", "1st Semester"), new KeyLabelOptionDto("2", "2nd Semester"), new KeyLabelOptionDto("3", "Summer")];
        foreach (var s in sems)
        {
            SemesterComboBox.Items.Add(new ComboBoxItem { Content = s.Label, Tag = s.Value });
        }
        SelectComboByTag(SemesterComboBox, (_options?.Semester ?? 1).ToString());
        SelectComboByTag(YearLevelComboBox, "1");
        IntakeCategoryComboBox.SelectedIndex = 0;

        PopulateDiscountCombos(_options?.Discounts ?? [], selectId: null);
        ManualOverallTuitionBox.Value = double.NaN;

        _suppressEvents = false;
        UpdateTermHeaderBadge();
    }

    private void PopulateDiscountCombos(List<EnrollmentDiscountOptionDto> discounts, string? selectId)
    {
        var wasSuppressed = _suppressEvents;
        _suppressEvents = true;

        RailDiscountCombo.Items.Clear();
        Step4DiscountCombo.Items.Clear();

        RailDiscountCombo.Items.Add(new ComboBoxItem { Content = "No Discount Preset (0%)", Tag = "" });
        Step4DiscountCombo.Items.Add(new ComboBoxItem { Content = "No Discount Preset (0%)", Tag = "" });

        foreach (var d in discounts)
        {
            RailDiscountCombo.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Id });
            Step4DiscountCombo.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Id });
        }

        SelectComboByTag(RailDiscountCombo, selectId ?? "");
        SelectComboByTag(Step4DiscountCombo, selectId ?? "");

        _suppressEvents = wasSuppressed;
    }

    private void UpdateTermHeaderBadge()
    {
        var sy = _options?.SchoolYear ?? "2025 - 2026";
        var semLabel = (SemesterComboBox.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1st Semester";
        TermHeaderBadgeText.Text = $"SY {sy} · {semLabel}";
    }

    private void UpdatePeriodBadge()
    {
        var period = _studentContext?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;
        if (period is null)
        {
            PeriodBadge.Visibility = Visibility.Collapsed;
            return;
        }

        PeriodBadge.Visibility = Visibility.Visible;
        PeriodBadgeText.Text = string.IsNullOrWhiteSpace(period.PhaseLabel) ? "Open" : period.PhaseLabel;
        var (bg, fg) = (period.Tone ?? "success").ToLowerInvariant() switch
        {
            "warning" => ("KoWarningSoftBrush", "KoWarningBrush"),
            "danger" or "destructive" => ("KoDangerSoftBrush", "KoDangerBrush"),
            "info" => ("KoInfoSoftBrush", "KoInfoBrush"),
            _ => ("KoSuccessSoftBrush", "KoSuccessBrush"),
        };
        PeriodBadge.Background = BrushOf(bg);
        PeriodBadgeText.Foreground = BrushOf(fg);
    }

    // ======================== WIZARD STEP NAVIGATION ========================

    private bool HasDuplicateEnrollment => _studentContext?.ExistingEnrollment is not null;
    private bool CanProceedStep1 => _selectedStudent is not null && !HasDuplicateEnrollment && !string.IsNullOrWhiteSpace(GetSelectedCourseId());
    private bool CanProceedStep2 => CanProceedStep1 && _selectedSubjects.Count > 0;

    private async void StepIndicator_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string raw } || !int.TryParse(raw, out var target)) return;
        await GoToStepAsync(target);
    }

    private async void PrevStepButton_Click(object sender, RoutedEventArgs e) => await GoToStepAsync(_currentStep - 1);

    private async void NextStepButton_Click(object sender, RoutedEventArgs e) => await GoToStepAsync(_currentStep + 1);

    private async Task GoToStepAsync(int targetStep)
    {
        targetStep = Math.Clamp(targetStep, 1, 4);
        if (targetStep >= 2 && !CanProceedStep1)
        {
            ShowFeedback(InfoBarSeverity.Warning, HasDuplicateEnrollment
                ? "This student already has an active enrollment for the selected term. Open it or choose another student/semester."
                : "Please select a student and academic program in Step 1 first.");
            return;
        }
        if (targetStep >= 3 && !CanProceedStep2)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Add at least one subject to the study load in Step 2 before assigning class sections.");
            return;
        }

        _currentStep = targetStep;
        Step1Panel.Visibility = _currentStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = _currentStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = _currentStep == 3 ? Visibility.Visible : Visibility.Collapsed;
        Step4Panel.Visibility = _currentStep == 4 ? Visibility.Visible : Visibility.Collapsed;

        UpdateStepperVisuals();

        if (_currentStep == 2 && _catalogSubjects.Count == 0 && !string.IsNullOrWhiteSpace(GetSelectedCourseId()))
        {
            await LoadCatalogSubjectsAsync();
        }
        else if (_currentStep == 3)
        {
            await EnsureSelectedSectionsLoadedAsync();
            RenderQuickBlocks();
            RenderStep3Sections();
            RebuildTimetable();
        }
        else if (_currentStep == 4)
        {
            RenderAdditionalFees();
            RenderStep4ChecklistAndOverrides();
            await RecalculateFeesAsync();
        }

        PersistDraftIfArmed();
    }

    private void UpdateStepperVisuals()
    {
        var steps = new[]
        {
            (1, Step1Btn, Step1Circle, Step1Num, Step1Sub, _selectedStudent is not null ? _selectedStudent.FullName : "Pick or register student", CanProceedStep1),
            (2, Step2Btn, Step2Circle, Step2Num, Step2Sub, _selectedSubjects.Count > 0 ? $"{_selectedSubjects.Count} subj · {TotalSelectedUnits}u" : "Load, Lab/Lec, Modular", CanProceedStep2),
            (3, Step3Btn, Step3Circle, Step3Num, Step3Sub, _selectedSubjects.Count > 0 ? $"{_selectedSubjects.Count(s => s.ClassId.HasValue)}/{_selectedSubjects.Count} assigned" : "Assign sections & check clashes", CanProceedStep2 && _selectedSubjects.Any(s => s.ClassId.HasValue)),
            (4, Step4Btn, Step4Circle, Step4Num, Step4Sub, _calculatedFees is not null ? $"₱{_calculatedFees.OverallTuition:N2}" : "Fees, discounts & review", false),
        };

        var accentBg = BrushOf("AccentFillColorDefaultBrush");
        var onAccentFg = BrushOf("TextOnAccentFillColorPrimaryBrush");
        var successBg = BrushOf("KoSuccessBrush");
        var subtleBg = BrushOf("SubtleFillColorSecondaryBrush");
        var mutedFg = BrushOf("TextFillColorSecondaryBrush");
        var cardBg = BrushOf("CardBackgroundFillColorDefaultBrush");
        var transparentBg = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

        foreach (var (num, btn, circle, numTxt, subTxt, subLabel, completed) in steps)
        {
            subTxt.Text = subLabel;
            var isCurrent = _currentStep == num;
            var isDone = completed && num < _currentStep;

            btn.Background = isCurrent ? cardBg : transparentBg;
            btn.BorderBrush = isCurrent ? accentBg : BrushOf("CardStrokeColorDefaultBrush");
            btn.BorderThickness = new Thickness(isCurrent ? 1.5 : 1);

            if (isCurrent)
            {
                circle.Background = accentBg;
                numTxt.Foreground = onAccentFg;
                numTxt.Text = num.ToString();
            }
            else if (isDone)
            {
                circle.Background = successBg;
                numTxt.Foreground = onAccentFg;
                numTxt.Text = "✓";
            }
            else
            {
                circle.Background = subtleBg;
                numTxt.Foreground = mutedFg;
                numTxt.Text = num.ToString();
            }
        }

        PrevStepButton.Visibility = _currentStep > 1 ? Visibility.Visible : Visibility.Collapsed;
        NextStepButton.Visibility = _currentStep < 4 ? Visibility.Visible : Visibility.Collapsed;
        SubmitEnrollmentButton.Visibility = _currentStep == 4 ? Visibility.Visible : Visibility.Collapsed;

        NextStepButtonText.Text = _currentStep switch
        {
            1 => "Next: Subjects & Units",
            2 => "Next: Classes & Schedule",
            3 => "Next: Billing & Review",
            _ => "Next",
        };

        NextStepButton.IsEnabled = _currentStep switch
        {
            1 => CanProceedStep1,
            2 => CanProceedStep2,
            3 => CanProceedStep2,
            _ => false,
        };

        FooterHintText.Text = _currentStep switch
        {
            1 => _selectedStudent is null
                ? "Step 1 of 4 · Search and click a student above (or quick-register a walk-in) to continue."
                : (HasDuplicateEnrollment
                    ? "Duplicate enrollment detected for this term — choose a different student or semester."
                    : $"Ready for Step 2 · {_selectedStudent.FullName} selected."),
            2 => _selectedSubjects.Count == 0
                ? "Step 2 of 4 · Click 'Load Recommended' or pick subjects from the catalog below."
                : $"Step 2 of 4 · {_selectedSubjects.Count} subjects ({TotalSelectedUnits} units) in load.",
            3 => _activeConflicts.Count > 0
                ? $"Step 3 of 4 · {_activeConflicts.Count} schedule clash(es) detected — pick alternate sections or override in Step 4."
                : $"Step 3 of 4 · {_selectedSubjects.Count(s => s.ClassId.HasValue)} of {_selectedSubjects.Count} subjects assigned to class sections.",
            4 => "Step 4 of 4 · Review the readiness checklist and click 'Enroll Student' to finalize.",
            _ => string.Empty,
        };
    }

    // ======================== STEP 1: STUDENT SELECTION & CONTEXT ========================

    private async void StudentSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = StudentSearchBox.Text.Trim();
        _studentSearchCts?.Cancel();

        if (q.Length < 2)
        {
            _serverSearchStudents = null;
            StudentSearchRing.IsActive = false;
            StudentSearchRing.Visibility = Visibility.Collapsed;
            RenderStudentSearchResults();
            return;
        }

        var cts = new CancellationTokenSource();
        _studentSearchCts = cts;
        StudentSearchRing.IsActive = true;
        StudentSearchRing.Visibility = Visibility.Visible;

        try
        {
            await Task.Delay(220, cts.Token);
            var res = await _service.SearchIntakeStudentsAsync(q, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (res.IsSuccess) _serverSearchStudents = res.Data ?? [];
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (!cts.IsCancellationRequested)
            {
                StudentSearchRing.IsActive = false;
                StudentSearchRing.Visibility = Visibility.Collapsed;
            }
        }

        RenderStudentSearchResults();
    }

    private void RenderStudentSearchResults()
    {
        StudentSearchResultsPanel.Children.Clear();
        var q = StudentSearchBox.Text.Trim();
        var source = _serverSearchStudents ?? _allStudents;
        var matches = string.IsNullOrWhiteSpace(q)
            ? source.Take(12).ToList()
            : source.Where(s =>
                    s.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || s.StudentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || s.CourseCode.Contains(q, StringComparison.OrdinalIgnoreCase))
                .Take(20)
                .ToList();

        if (matches.Count == 0)
        {
            StudentSearchResultsPanel.Children.Add(new TextBlock
            {
                Text = "No matching students found. Try a different search or click 'Quick Register Student'.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(4, 6, 4, 6),
            });
            return;
        }

        foreach (var student in matches)
        {
            var isSelected = _selectedStudent is not null && string.Equals(_selectedStudent.Id, student.Id, StringComparison.OrdinalIgnoreCase);
            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(isSelected ? "KoBrandAccentSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(isSelected ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            };

            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var pic = new PersonPicture { Width = 30, Height = 30, DisplayName = student.FullName };
            var info = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = student.FullName, FontSize = 13, FontWeight = FontWeights.SemiBold });
            info.Children.Add(new TextBlock
            {
                Text = $"{student.StudentId} · {(string.IsNullOrWhiteSpace(student.CourseCode) ? "No program" : student.CourseCode)} · Year {student.AcademicYear}",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });

            var badge = new TextBlock
            {
                Text = isSelected ? "Selected ✓" : "Select →",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf(isSelected ? "KoBrandAccentTextBrush" : "TextFillColorSecondaryBrush"),
            };

            Grid.SetColumn(pic, 0);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(badge, 2);
            grid.Children.Add(pic);
            grid.Children.Add(info);
            grid.Children.Add(badge);
            rowBtn.Content = grid;

            var captured = student;
            rowBtn.Click += async (_, _) => await SelectStudentAsync(captured);
            StudentSearchResultsPanel.Children.Add(rowBtn);
        }
    }

    private async Task SelectStudentByIdAsync(
        string studentRecordId,
        string? fallbackName = null,
        string? fallbackStudentNo = null,
        string? fallbackCourseId = null,
        string? fallbackCourseCode = null,
        int? fallbackYear = null)
    {
        var existing = _allStudents.FirstOrDefault(s => string.Equals(s.Id, studentRecordId, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            await SelectStudentAsync(existing);
            return;
        }

        var synthetic = new EnrollmentStudentOptionDto(
            Id: studentRecordId,
            StudentId: fallbackStudentNo ?? studentRecordId,
            FullName: fallbackName ?? $"Student #{studentRecordId}",
            CourseId: fallbackCourseId ?? string.Empty,
            CourseCode: fallbackCourseCode ?? string.Empty,
            AcademicYear: fallbackYear ?? 1);
        await SelectStudentAsync(synthetic);
    }

    private async Task SelectStudentAsync(EnrollmentStudentOptionDto student)
    {
        _selectedStudent = student;
        _isDirty = true;
        _selectedSubjects.Clear();
        _loadedSectionsBySubject.Clear();
        _activeConflicts = [];

        RenderStudentSearchResults();
        await LoadStudentContextAsync();
        await LoadCatalogSubjectsAsync();
        UpdateStepperVisuals();
        RenderRailAndReadiness();
        PersistDraftIfArmed();
    }

    private void ClearSelectedStudent_Click(object sender, RoutedEventArgs e)
    {
        _selectedStudent = null;
        _studentContext = null;
        _calculatedFees = null;
        _selectedSubjects.Clear();
        _catalogSubjects.Clear();
        _loadedSectionsBySubject.Clear();
        _activeConflicts = [];
        SelectedStudentCard.Visibility = Visibility.Collapsed;
        TermConfigCard.Visibility = Visibility.Collapsed;
        RenderStudentSearchResults();
        UpdateStepperVisuals();
        RenderRailAndReadiness();
        StudentSearchBox.Focus(FocusState.Programmatic);
    }

    private async void QuickRegisterStudentButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new QuickCreateStudentDialog(_options?.Courses ?? []) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && dlg.CreatedStudent is { } created)
        {
            _allStudents.Insert(0, created);
            ShowFeedback(InfoBarSeverity.Success, $"Registered {created.FullName} ({created.StudentId}).");
            await SelectStudentAsync(created);
        }
    }

    private async Task LoadStudentContextAsync()
    {
        if (_selectedStudent is null) return;

        var res = await _service.GetIntakeStudentContextAsync(_selectedStudent.Id);
        _studentContext = res.IsSuccess ? res.Data : null;

        _suppressEvents = true;
        if (_studentContext is not null)
        {
            _selectedStudent = _selectedStudent with
            {
                FullName = string.IsNullOrWhiteSpace(_studentContext.FullName) ? _selectedStudent.FullName : _studentContext.FullName,
                StudentId = string.IsNullOrWhiteSpace(_studentContext.StudentId) ? _selectedStudent.StudentId : _studentContext.StudentId,
                CourseId = string.IsNullOrWhiteSpace(_studentContext.CourseId) ? _selectedStudent.CourseId : _studentContext.CourseId,
                CourseCode = string.IsNullOrWhiteSpace(_studentContext.CourseCode) ? _selectedStudent.CourseCode : _studentContext.CourseCode,
                AcademicYear = _studentContext.AcademicYear > 0 ? _studentContext.AcademicYear : _selectedStudent.AcademicYear,
            };

            if (!string.IsNullOrWhiteSpace(_studentContext.CourseId))
                SelectComboByTag(CourseComboBox, _studentContext.CourseId);
            if (_studentContext.AcademicYear > 0)
                SelectComboByTag(YearLevelComboBox, _studentContext.AcademicYear.ToString());

            MiscFeeBox.Value = _studentContext.MiscellaneousFee;
            if (!_userEditedDownpayment)
                DownpaymentBox.Value = _studentContext.DefaultDownpayment;

            if (_studentContext.Discounts is { Count: > 0 } ctxDiscounts)
                PopulateDiscountCombos(ctxDiscounts, GetSelectedDiscountId());
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(_selectedStudent.CourseId))
                SelectComboByTag(CourseComboBox, _selectedStudent.CourseId);
            if (_selectedStudent.AcademicYear > 0)
                SelectComboByTag(YearLevelComboBox, _selectedStudent.AcademicYear.ToString());
        }
        _suppressEvents = false;

        UpdateIntakeCategoryVisibility();
        UpdateTuitionPermissionControls();
        UpdatePeriodBadge();
        RenderSelectedStudentCard();
    }

    private void RenderSelectedStudentCard()
    {
        if (_selectedStudent is null)
        {
            SelectedStudentCard.Visibility = Visibility.Collapsed;
            TermConfigCard.Visibility = Visibility.Collapsed;
            return;
        }

        SelectedStudentCard.Visibility = Visibility.Visible;
        TermConfigCard.Visibility = Visibility.Visible;

        SelectedStudentAvatar.DisplayName = _selectedStudent.FullName;
        SelectedStudentNameText.Text = _selectedStudent.FullName;
        var emailPart = string.IsNullOrWhiteSpace(_studentContext?.Email) ? "" : $" · {_studentContext.Email}";
        var programPart = string.IsNullOrWhiteSpace(_studentContext?.CourseName) ? _selectedStudent.CourseCode : $"{_studentContext.CourseCode} — {_studentContext.CourseName}";
        SelectedStudentMetaText.Text = $"ID {_selectedStudent.StudentId} · {programPart} · Year {GetSelectedYearLevel()}{emailPart}";

        if (!string.IsNullOrWhiteSpace(_studentContext?.ScholarshipLabel))
        {
            SelectedScholarshipBadge.Visibility = Visibility.Visible;
            SelectedScholarshipText.Text = _studentContext.ScholarshipLabel;
        }
        else
        {
            SelectedScholarshipBadge.Visibility = Visibility.Collapsed;
        }

        if (_studentContext?.ChecklistSummary is { } chk)
        {
            ChecklistProgressPanel.Visibility = Visibility.Visible;
            ChecklistProgressBar.Value = Math.Clamp(chk.ProgressPercentage, 0, 100);
            ChecklistSummaryText.Text = $"{chk.ProgressPercentage:0.#}% · {chk.CompletedSubjectsCount} passed · {chk.FailedRetakesCount} retake(s)";
        }
        else
        {
            ChecklistProgressPanel.Visibility = Visibility.Collapsed;
        }

        if (_studentContext?.ExistingEnrollment is { } dup)
        {
            DuplicateEnrollmentBar.IsOpen = true;
            DuplicateEnrollmentBar.Message = $"{_selectedStudent.FullName} already has an active enrollment (#{dup.Id}, Status: {dup.Status}) for SY {dup.SchoolYear} (Sem {dup.Semester}).";
        }
        else
        {
            DuplicateEnrollmentBar.IsOpen = false;
        }

        var blockingHolds = _studentContext?.BlockingHoldsCount ?? 0;
        var activeHolds = _studentContext?.ActiveHolds ?? [];
        if (blockingHolds > 0 || activeHolds.Count > 0)
        {
            StudentHoldsBar.IsOpen = true;
            StudentHoldsBar.Severity = blockingHolds > 0 ? InfoBarSeverity.Error : InfoBarSeverity.Warning;
            var titles = activeHolds.Take(3).Select(h => $"{h.OfficeLabel}: {h.Title}");
            StudentHoldsBar.Message = blockingHolds > 0
                ? $"{blockingHolds} blocking hold(s) require an audited override in Step 4 ({string.Join("; ", titles)})."
                : $"{activeHolds.Count} advisory hold(s) on record ({string.Join("; ", titles)}).";
        }
        else
        {
            StudentHoldsBar.IsOpen = false;
        }
    }

    private void OpenDuplicateEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_studentContext?.ExistingEnrollment is { } dup)
        {
            Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(dup.Id, [dup.Id]));
        }
    }

    private async void CourseOrTerm_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _isDirty = true;
        UpdateTermHeaderBadge();
        UpdateIntakeCategoryVisibility();

        // Update misc fee from selected course if available
        var cid = GetSelectedCourseId();
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == cid);
        if (course is not null && course.MiscellaneousFee > 0)
        {
            _suppressEvents = true;
            MiscFeeBox.Value = course.MiscellaneousFee;
            _suppressEvents = false;
        }

        RenderSelectedStudentCard();
        await LoadCatalogSubjectsAsync();
        ScheduleFeeRecalc();
        UpdateStepperVisuals();
        PersistDraftIfArmed();
    }

    private void IntakeCategory_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _isDirty = true;
        PersistDraftIfArmed();
    }

    private void UpdateIntakeCategoryVisibility()
    {
        IntakeCategoryComboBox.Visibility = GetSelectedYearLevel() == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateTuitionPermissionControls()
    {
        var canManage = CanManageTuitionFees;
        RailDiscountCombo.IsEnabled = canManage;
        Step4DiscountCombo.IsEnabled = canManage;
        CustomDiscountPercentBox.IsEnabled = canManage;
        MiscFeeBox.IsEnabled = canManage;
        ManualOverallTuitionBox.IsEnabled = canManage;
        NewDiscountPresetButton.IsEnabled = canManage;
        AddAdditionalFeeButton.IsEnabled = canManage;
        TuitionPermissionHintText.Text = canManage
            ? "Apply scholarship/discount presets, adjust miscellaneous or downpayment, or set a manual overall assessment."
            : "Your role has read-only tuition access. Standard course rates apply automatically.";
    }

    // ======================== STEP 2: SUBJECTS, UNITS, MODULAR & EXCLUSIONS ========================

    private async Task LoadCatalogSubjectsAsync()
    {
        var courseId = GetSelectedCourseId();
        if (string.IsNullOrWhiteSpace(courseId)) return;

        CatalogLoadingRing.IsActive = true;
        CatalogLoadingRing.Visibility = Visibility.Visible;

        var res = await _service.GetIntakeSubjectsAsync(
            courseId,
            _selectedStudent?.Id,
            GetSelectedYearLevel(),
            GetSelectedSemester(),
            CatalogSearchBox.Text.Trim(),
            _catalogFilter);

        CatalogLoadingRing.IsActive = false;
        CatalogLoadingRing.Visibility = Visibility.Collapsed;

        _catalogSubjects = res.IsSuccess ? (res.Data ?? []) : [];
        RenderCatalogSubjects();
        RenderSelectedSubjects();
    }

    private async void CatalogFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents) return;
        if (sender.SelectedItem?.Tag is string tag)
        {
            _catalogFilter = tag;
            if (_selectedStudent is not null) await LoadCatalogSubjectsAsync();
        }
    }

    private async void CatalogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _catalogSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _catalogSearchCts = cts;
        try
        {
            await Task.Delay(220, cts.Token);
            if (!cts.IsCancellationRequested && _selectedStudent is not null)
            {
                await LoadCatalogSubjectsAsync();
            }
        }
        catch (OperationCanceledException) { }
    }

    private async void LoadRecommendedButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(GetSelectedCourseId())) return;
        var res = await _service.GetIntakeSubjectsAsync(
            GetSelectedCourseId()!,
            _selectedStudent?.Id,
            GetSelectedYearLevel(),
            GetSelectedSemester(),
            null,
            "recommended");
        var recommended = res.IsSuccess ? (res.Data ?? []) : _catalogSubjects.Where(s => s.Recommended).ToList();
        var added = 0;
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        foreach (var sub in recommended)
        {
            if (!int.TryParse(sub.Id, out var sid) || _selectedSubjects.Any(x => x.SubjectId == sid)) continue;
            _selectedSubjects.Add(EnrollmentSubjectDraft.FromIntakeSubject(sub, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0));
            added++;
        }

        _isDirty = true;
        RenderSelectedSubjects();
        RenderCatalogSubjects();
        UpdateStepperVisuals();
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
        ShowFeedback(InfoBarSeverity.Success, added > 0
            ? $"Added {added} recommended curriculum subject(s) to the study load."
            : "All recommended subjects are already in the study load.");
    }

    private void ClearLoadButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedSubjects.Clear();
        _activeConflicts = [];
        _isDirty = true;
        RenderSelectedSubjects();
        RenderCatalogSubjects();
        UpdateStepperVisuals();
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void RenderSelectedSubjects()
    {
        SelectedSubjectsListPanel.Children.Clear();
        var totalUnits = TotalSelectedUnits;
        var unitCap = _studentContext?.RecommendedUnitCap ?? 24;
        SelectedLoadSummaryText.Text = _selectedSubjects.Count == 0
            ? "No subjects added yet. Click 'Load Recommended' above or add subjects from the catalog below."
            : $"{_selectedSubjects.Count} subject(s) · {_selectedSubjects.Sum(s => s.EnrolledLectureUnits)}L + {_selectedSubjects.Sum(s => s.EnrolledLaboratoryUnits)}Lab";
        SelectedLoadUnitsBadge.Text = $"{totalUnits} / {unitCap} units";
        SelectedLoadUnitsBadge.Foreground = BrushOf(totalUnits > unitCap ? "KoWarningBrush" : "TextFillColorPrimaryBrush");

        if (_selectedSubjects.Count == 0)
        {
            SelectedSubjectsListPanel.Children.Add(new Border
            {
                Padding = new Thickness(16, 18, 16, 18),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                Child = new TextBlock
                {
                    Text = "Start by clicking 'Load Recommended' for a regular term load, or pick individual subjects below for irregular/retake enrollment.",
                    FontSize = 12,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            });
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var item in _selectedSubjects)
        {
            var (lecF, labF, modF) = EnrollmentSubjectDraft.ComputeSubjectFee(
                item.Code, item.EnrolledLectureUnits, item.EnrolledLaboratoryUnits,
                item.IsModular, item.ExcludeFromTuition,
                item.LectureFeeOverride, item.LaboratoryFeeOverride,
                item.LecPerUnit, item.LabPerUnit, ActiveBillingConfig);
            item.ComputedLectureFee = lecF;
            item.ComputedLaboratoryFee = labF;
            item.ComputedModularFee = modF;

            var card = new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(item.HasCustomUnits || item.IsModular || item.ExcludeFromTuition ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Left: code + title + badges
            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(new TextBlock { Text = item.Code, FontFamily = mono, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            head.Children.Add(new TextBlock { Text = item.Title, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
            left.Children.Add(head);

            var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            if (item.Code.Contains("NSTP", StringComparison.OrdinalIgnoreCase))
                badges.Children.Add(BuildMiniBadge("NSTP 0.5×", "KoInfoSoftBrush", "KoInfoBrush"));
            if (item.IsFailedRetake)
                badges.Children.Add(BuildMiniBadge("Retake", "KoWarningSoftBrush", "KoWarningBrush"));
            if (!item.PrerequisiteSatisfied)
                badges.Children.Add(BuildMiniBadge($"Prereq: {item.MissingPrerequisite}", "KoDangerSoftBrush", "KoDangerBrush"));
            if (!item.HasClasses)
                badges.Children.Add(BuildMiniBadge("No Classes", "KoWarningSoftBrush", "KoWarningBrush"));
            if (item.HasFeeOverride)
                badges.Children.Add(BuildMiniBadge("Fee Override", "KoInfoSoftBrush", "KoInfoBrush"));
            if (badges.Children.Count > 0) left.Children.Add(badges);

            // Units / Mode editor button (Lab-Only, Lec-Only, Custom)
            var captured = item;
            var unitsBtn = new Button
            {
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(item.HasCustomUnits ? "KoBrandAccentSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(item.HasCustomUnits ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new TextBlock { Text = item.UnitModeBadgeText, FontSize = 11.5, FontWeight = FontWeights.SemiBold },
                        new FontIcon { Glyph = "\uE70F", FontSize = 10 },
                    },
                },
            };
            ToolTipService.SetToolTip(unitsBtn, "Configure Lecture/Lab units (Full, Lec Only, Lab Only, Custom) & fee overrides");
            unitsBtn.Click += async (_, _) => await OpenUnitEditorAsync(captured);

            // Quick Modular toggle pill
            var modBtn = new ToggleButton
            {
                Content = "Mod",
                IsChecked = item.IsModular,
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(modBtn, $"Toggle Modular Learning Mode (+₱{ActiveBillingConfig.ModularFee:N0}, non-discounted)");
            modBtn.Click += (_, _) =>
            {
                captured.IsModular = modBtn.IsChecked == true;
                _isDirty = true;
                RenderSelectedSubjects();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            // Quick Exclude-from-tuition toggle pill
            var exclBtn = new ToggleButton
            {
                Content = "Excl",
                IsChecked = item.ExcludeFromTuition,
                IsEnabled = CanManageTuitionFees,
                Padding = new Thickness(8, 4, 8, 4),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(exclBtn, CanManageTuitionFees
                ? "Exclude this subject from tuition billing (₱0.00)"
                : "Requires tuition fee management permission");
            exclBtn.Click += (_, _) =>
            {
                captured.ExcludeFromTuition = exclBtn.IsChecked == true;
                _isDirty = true;
                RenderSelectedSubjects();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            // Computed row fee
            var feeText = new TextBlock
            {
                Text = item.ExcludeFromTuition ? "Excluded" : $"₱{item.ComputedTotalFee:N2}",
                FontFamily = mono,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                MinWidth = 78,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf(item.ExcludeFromTuition ? "TextFillColorTertiaryBrush" : "TextFillColorPrimaryBrush"),
            };

            // Remove button
            var removeBtn = new Button
            {
                Padding = new Thickness(7, 4, 7, 4),
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FontIcon { Glyph = "\uE711", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") },
            };
            ToolTipService.SetToolTip(removeBtn, "Remove subject from load");
            removeBtn.Click += (_, _) =>
            {
                _selectedSubjects.Remove(captured);
                _isDirty = true;
                RenderSelectedSubjects();
                RenderCatalogSubjects();
                UpdateStepperVisuals();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(unitsBtn, 1);
            Grid.SetColumn(modBtn, 2);
            Grid.SetColumn(exclBtn, 3);
            Grid.SetColumn(feeText, 4);
            Grid.SetColumn(removeBtn, 5);
            row.Children.Add(left);
            row.Children.Add(unitsBtn);
            row.Children.Add(modBtn);
            row.Children.Add(exclBtn);
            row.Children.Add(feeText);
            row.Children.Add(removeBtn);

            card.Child = row;
            SelectedSubjectsListPanel.Children.Add(card);
        }
    }

    private async Task OpenUnitEditorAsync(EnrollmentSubjectDraft draft)
    {
        var dlg = new SubjectUnitEditorDialog(draft, ActiveBillingConfig, CanManageTuitionFees) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            draft.EnrolledLectureUnits = dlg.ResultLectureUnits;
            draft.EnrolledLaboratoryUnits = dlg.ResultLaboratoryUnits;
            draft.IsModular = dlg.ResultIsModular;
            draft.ExcludeFromTuition = dlg.ResultExcludeFromTuition;
            draft.LectureFeeOverride = dlg.ResultLectureFeeOverride;
            draft.LaboratoryFeeOverride = dlg.ResultLaboratoryFeeOverride;
            _isDirty = true;
            RenderSelectedSubjects();
            UpdateStepperVisuals();
            ScheduleFeeRecalc();
            PersistDraftIfArmed();
        }
    }

    private void RenderCatalogSubjects()
    {
        CatalogSubjectsPanel.Children.Clear();
        if (_catalogSubjects.Count == 0)
        {
            CatalogSubjectsPanel.Children.Add(new TextBlock
            {
                Text = "No subjects match the current filter or search term.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(4, 6, 4, 6),
            });
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        foreach (var sub in _catalogSubjects)
        {
            if (!int.TryParse(sub.Id, out var sid)) continue;
            var isAdded = _selectedSubjects.Any(x => x.SubjectId == sid);

            var border = new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(isAdded ? "KoBrandAccentSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(isAdded ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };

            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            top.Children.Add(new TextBlock { Text = sub.Code, FontFamily = mono, FontSize = 12, FontWeight = FontWeights.SemiBold });
            top.Children.Add(new TextBlock { Text = sub.Title, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
            left.Children.Add(top);

            var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            meta.Children.Add(new TextBlock
            {
                Text = $"Yr {sub.AcademicYear} · Sem {sub.Semester} · {(int)sub.Lecture}L + {(int)sub.Laboratory}Lab ({sub.Units:0.#}u)",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            if (sub.Recommended) meta.Children.Add(BuildMiniBadge("Recommended", "KoSuccessSoftBrush", "KoSuccessBrush"));
            if (sub.AlreadyPassed) meta.Children.Add(BuildMiniBadge("Passed", "KoInfoSoftBrush", "KoInfoBrush"));
            if (sub.IsFailedRetake) meta.Children.Add(BuildMiniBadge("Retake", "KoWarningSoftBrush", "KoWarningBrush"));
            if (!sub.PrerequisiteSatisfied) meta.Children.Add(BuildMiniBadge($"Prereq: {sub.MissingPrerequisite}", "KoDangerSoftBrush", "KoDangerBrush"));
            if (!sub.HasClasses) meta.Children.Add(BuildMiniBadge("No Classes", "KoWarningSoftBrush", "KoWarningBrush"));
            left.Children.Add(meta);

            var captured = sub;
            var toggleBtn = new Button
            {
                Content = isAdded ? "Added ✓" : "+ Add",
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            toggleBtn.Click += (_, _) =>
            {
                var existing = _selectedSubjects.FirstOrDefault(x => x.SubjectId == sid);
                if (existing is not null)
                {
                    _selectedSubjects.Remove(existing);
                }
                else
                {
                    _selectedSubjects.Add(EnrollmentSubjectDraft.FromIntakeSubject(captured, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0));
                }
                _isDirty = true;
                RenderSelectedSubjects();
                RenderCatalogSubjects();
                UpdateStepperVisuals();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(toggleBtn, 2);
            g.Children.Add(left);
            g.Children.Add(toggleBtn);
            border.Child = g;
            CatalogSubjectsPanel.Children.Add(border);
        }
    }

    // ======================== STEP 3: CLASSES & WEEKLY TIMETABLE ========================

    private async Task EnsureSelectedSectionsLoadedAsync()
    {
        var courseId = GetSelectedCourseId();
        if (string.IsNullOrWhiteSpace(courseId)) return;

        var tasks = new List<Task>();
        foreach (var sub in _selectedSubjects)
        {
            if (_loadedSectionsBySubject.ContainsKey(sub.SubjectId)) continue;
            var capturedId = sub.SubjectId;
            tasks.Add(Task.Run(async () =>
            {
                var res = await _service.GetIntakeSubjectSectionsAsync(capturedId.ToString(), courseId);
                if (res.IsSuccess)
                {
                    lock (_loadedSectionsBySubject)
                    {
                        _loadedSectionsBySubject[capturedId] = res.Data ?? [];
                    }
                }
            }));
        }
        if (tasks.Count > 0) await Task.WhenAll(tasks);

        // Sync section metadata on drafts that already have a ClassId
        foreach (var sub in _selectedSubjects)
        {
            if (sub.ClassId.HasValue && _loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs))
            {
                var match = secs.FirstOrDefault(s => int.TryParse(s.Id, out var cid) && cid == sub.ClassId.Value);
                if (match is not null)
                {
                    ApplySectionToDraft(sub, match);
                }
            }
        }
    }

    private static void ApplySectionToDraft(EnrollmentSubjectDraft draft, IntakeSectionDto? sec)
    {
        if (sec is null)
        {
            draft.ClassId = null;
            draft.SectionLabel = "Unassigned";
            draft.Instructor = "TBA";
            draft.ScheduleSummary = "TBA";
            draft.Schedules = [];
            return;
        }

        draft.ClassId = int.TryParse(sec.Id, out var cid) ? cid : null;
        draft.SectionLabel = sec.Section;
        draft.Instructor = string.IsNullOrWhiteSpace(sec.Faculty) ? "TBA" : sec.Faculty;
        draft.ScheduleSummary = string.IsNullOrWhiteSpace(sec.Schedule) ? "TBA" : sec.Schedule;
        draft.Schedules = sec.Schedules is not null ? new List<ScheduleSlotDto>(sec.Schedules) : [];
        draft.DeliveryMode = string.IsNullOrWhiteSpace(sec.DeliveryMode) ? "face_to_face" : sec.DeliveryMode;
    }

    private void RenderQuickBlocks()
    {
        QuickBlocksPanel.Children.Clear();
        var blockCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in _selectedSubjects)
        {
            if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs)) continue;
            foreach (var name in secs.Select(s => s.Section).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                blockCounts[name] = blockCounts.GetValueOrDefault(name) + 1;
            }
        }

        var blocks = blockCounts.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(6).ToList();
        if (blocks.Count == 0)
        {
            QuickBlocksPanel.Children.Add(new TextBlock
            {
                Text = "Pick individual sections per subject below",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            return;
        }

        foreach (var (blockName, matchCount) in blocks)
        {
            var btn = new Button
            {
                Content = $"{blockName} ({matchCount})",
                Padding = new Thickness(10, 4, 10, 4),
                FontSize = 11.5,
                CornerRadius = new CornerRadius(4),
            };
            var capturedBlock = blockName;
            btn.Click += (_, _) =>
            {
                foreach (var sub in _selectedSubjects)
                {
                    if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs)) continue;
                    var match = secs.FirstOrDefault(s => string.Equals(s.Section, capturedBlock, StringComparison.OrdinalIgnoreCase));
                    if (match is not null) ApplySectionToDraft(sub, match);
                }
                _isDirty = true;
                RenderStep3Sections();
                RebuildTimetable();
                UpdateStepperVisuals();
                RenderRailAndReadiness();
                PersistDraftIfArmed();
            };
            QuickBlocksPanel.Children.Add(btn);
        }
    }

    private async void AutoAssignSectionsButton_Click(object sender, RoutedEventArgs e)
    {
        await EnsureSelectedSectionsLoadedAsync();
        var assigned = 0;
        foreach (var sub in _selectedSubjects)
        {
            if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs) || secs.Count == 0) continue;
            var otherInputs = BuildTimetableInputs(excludeSubjectId: sub.SubjectId);
            var candidate = secs
                .Where(s => !s.IsFull)
                .FirstOrDefault(s => ScheduleConflictEngine.FindCandidateSectionConflicts(sub.SubjectId.ToString(), s, otherInputs).Count == 0)
                ?? secs.FirstOrDefault(s => !s.IsFull)
                ?? secs.First();
            ApplySectionToDraft(sub, candidate);
            assigned++;
        }

        _isDirty = true;
        RenderStep3Sections();
        RebuildTimetable();
        UpdateStepperVisuals();
        RenderRailAndReadiness();
        PersistDraftIfArmed();
        ShowFeedback(InfoBarSeverity.Success, $"Auto-assigned conflict-free class sections for {assigned} subject(s).");
    }

    private void RenderStep3Sections()
    {
        Step3SectionsListPanel.Children.Clear();
        _step3RowBorders.Clear();
        _step3SectionButtons.Clear();

        var assignedCount = _selectedSubjects.Count(s => s.ClassId.HasValue);
        SectionAssignProgressText.Text = $"{assignedCount} of {_selectedSubjects.Count} subjects assigned to sections";

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

        for (var i = 0; i < _selectedSubjects.Count; i++)
        {
            var sub = _selectedSubjects[i];
            var key = sub.SubjectId.ToString();
            var hasClash = _activeConflicts.Any(c => c.SubjectAKey == key || c.SubjectBKey == key);
            var (_, _, palAccent, _) = WeeklyTimetableControl.GetSubjectPalette(this, i);

            var border = new Border
            {
                Padding = new Thickness(14, 10, 14, 10),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Background = hasClash ? BrushOf("KoDangerSoftBrush") : transparent,
            };
            _step3RowBorders[sub.SubjectId] = border;

            var stack = new StackPanel { Spacing = 5 };
            var top = new Grid { ColumnSpacing = 8 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse { Width = 8, Height = 8, Fill = hasClash ? BrushOf("KoDangerBrush") : palAccent, VerticalAlignment = VerticalAlignment.Center };
            var titleStack = new StackPanel { Spacing = 1 };
            titleStack.Children.Add(new TextBlock { Text = $"{sub.Code} · {sub.UnitModeBadgeText}", FontFamily = mono, FontSize = 11.5, FontWeight = FontWeights.SemiBold });
            titleStack.Children.Add(new TextBlock { Text = sub.Title, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });

            var captured = sub;
            var secBtn = new Button
            {
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(4),
                FontSize = 11.5,
                Background = BrushOf(hasClash ? "KoDangerSoftBrush" : (sub.ClassId.HasValue ? "KoBrandAccentSoftBrush" : "CardBackgroundFillColorDefaultBrush")),
                BorderBrush = BrushOf(hasClash ? "KoDangerBrush" : (sub.ClassId.HasValue ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush")),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = sub.ClassId.HasValue ? sub.SectionLabel : "Pick Section", FontWeight = FontWeights.SemiBold },
                        new FontIcon { Glyph = "\uE70D", FontSize = 8.5 },
                    },
                },
            };
            secBtn.Click += async (_, _) => await OpenSectionFlyoutAsync(captured, secBtn);
            _step3SectionButtons[sub.SubjectId] = secBtn;

            Grid.SetColumn(dot, 0);
            Grid.SetColumn(titleStack, 1);
            Grid.SetColumn(secBtn, 2);
            top.Children.Add(dot);
            top.Children.Add(titleStack);
            top.Children.Add(secBtn);
            stack.Children.Add(top);

            stack.Children.Add(new TextBlock
            {
                Text = sub.ClassId.HasValue ? $"{sub.ScheduleSummary} · {sub.Instructor}" : "Unassigned — click 'Pick Section' to assign a class",
                FontSize = 11,
                Margin = new Thickness(16, 0, 0, 0),
                Foreground = BrushOf(hasClash ? "KoDangerBrush" : "TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            border.PointerEntered += (_, _) => CreateTimetable.SetHighlightedSubject(key);
            border.PointerExited += (_, _) => CreateTimetable.SetHighlightedSubject(null);

            border.Child = stack;
            Step3SectionsListPanel.Children.Add(border);
        }
    }

    private async Task OpenSectionFlyoutAsync(EnrollmentSubjectDraft sub, Button anchor)
    {
        await EnsureSelectedSectionsLoadedAsync();
        var secs = _loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var list) ? list : [];
        var otherInputs = BuildTimetableInputs(excludeSubjectId: sub.SubjectId);

        var flyout = new Flyout { Placement = FlyoutPlacementMode.RightEdgeAlignedTop };
        var root = new StackPanel { Width = 330, Spacing = 6 };
        root.Children.Add(new TextBlock { Text = $"{sub.Code} — Select Class Section", FontSize = 13, FontWeight = FontWeights.SemiBold });

        if (secs.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "No open class offerings found for this subject in the selected term. You can leave it unassigned and assign seats later in Waitlists.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        else
        {
            foreach (var sec in secs)
            {
                var clashes = ScheduleConflictEngine.FindCandidateSectionConflicts(sub.SubjectId.ToString(), sec, otherInputs);
                var isCurrent = sub.ClassId.HasValue && int.TryParse(sec.Id, out var cid) && cid == sub.ClassId.Value;

                var btn = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(5),
                    Background = BrushOf(isCurrent ? "KoBrandAccentSoftBrush" : (clashes.Count > 0 ? "KoDangerSoftBrush" : "CardBackgroundFillColorDefaultBrush")),
                    BorderBrush = BrushOf(isCurrent ? "KoBrandAccentBrush" : (clashes.Count > 0 ? "KoDangerBrush" : "CardStrokeColorDefaultBrush")),
                };

                var content = new StackPanel { Spacing = 2 };
                var slots = sec.MaxSlots > 0 ? $"{sec.EnrolledCount}/{sec.MaxSlots} seats" : "Unlimited";
                content.Children.Add(new TextBlock
                {
                    Text = $"Section {sec.Section} · {slots}{(sec.IsFull ? " [FULL]" : "")}",
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                });
                content.Children.Add(new TextBlock
                {
                    Text = $"{sec.Schedule} · {sec.Faculty}",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
                if (clashes.Count > 0)
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = $"⚠ Clash: {string.Join("; ", clashes)}",
                        FontSize = 11,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf("KoDangerBrush"),
                        TextWrapping = TextWrapping.Wrap,
                    });
                }

                btn.Content = content;
                var capturedSec = sec;
                btn.Click += (_, _) =>
                {
                    ApplySectionToDraft(sub, capturedSec);
                    _isDirty = true;
                    flyout.Hide();
                    RebuildTimetable();
                    RenderStep3Sections();
                    UpdateStepperVisuals();
                    RenderRailAndReadiness();
                    PersistDraftIfArmed();
                };
                root.Children.Add(btn);
            }
        }

        var unassignBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = "Leave Unassigned",
            Margin = new Thickness(0, 4, 0, 0),
        };
        unassignBtn.Click += (_, _) =>
        {
            ApplySectionToDraft(sub, null);
            _isDirty = true;
            flyout.Hide();
            RebuildTimetable();
            RenderStep3Sections();
            UpdateStepperVisuals();
            RenderRailAndReadiness();
            PersistDraftIfArmed();
        };
        root.Children.Add(unassignBtn);

        flyout.Content = new ScrollViewer { MaxHeight = 380, Content = root };
        flyout.ShowAt(anchor);
    }

    private List<TimetableSubjectInput> BuildTimetableInputs(int? excludeSubjectId = null)
    {
        var list = new List<TimetableSubjectInput>();
        for (var i = 0; i < _selectedSubjects.Count; i++)
        {
            var s = _selectedSubjects[i];
            if (excludeSubjectId.HasValue && s.SubjectId == excludeSubjectId.Value) continue;
            list.Add(new TimetableSubjectInput(
                SubjectKey: s.SubjectId.ToString(),
                SubjectCode: s.Code,
                SubjectTitle: s.Title,
                Section: s.SectionLabel,
                Instructor: s.Instructor,
                Schedules: s.Schedules,
                PaletteIndex: i,
                HasSeat: s.ClassId.HasValue));
        }
        return list;
    }

    private void RebuildTimetable()
    {
        var inputs = BuildTimetableInputs();
        _activeConflicts = ScheduleConflictEngine.DetectConflicts(inputs);
        CreateTimetable.SetSubjects(inputs);
    }

    private void OnTimetableSubjectHovered(string? subjectKey)
    {
        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        foreach (var (sid, border) in _step3RowBorders)
        {
            var k = sid.ToString();
            var isMatch = !string.IsNullOrEmpty(subjectKey) && string.Equals(k, subjectKey, StringComparison.OrdinalIgnoreCase);
            var hasClash = _activeConflicts.Any(c => c.SubjectAKey == k || c.SubjectBKey == k);
            border.Background = isMatch
                ? BrushOf("KoBrandAccentSoftBrush")
                : (hasClash ? BrushOf("KoDangerSoftBrush") : transparent);
        }
    }

    private async void OnTimetableSubjectClicked(string subjectKey)
    {
        if (int.TryParse(subjectKey, out var sid)
            && _step3SectionButtons.TryGetValue(sid, out var btn)
            && _selectedSubjects.FirstOrDefault(s => s.SubjectId == sid) is { } draft)
        {
            if (_step3RowBorders.TryGetValue(sid, out var border)) border.StartBringIntoView();
            await OpenSectionFlyoutAsync(draft, btn);
        }
    }

    // ======================== STEP 4: BILLING, ADDITIONAL FEES & READINESS ========================

    private void RenderAdditionalFees()
    {
        AdditionalFeesListPanel.Children.Clear();
        if (_additionalFees.Count == 0)
        {
            AdditionalFeesListPanel.Children.Add(new TextBlock
            {
                Text = "No custom additional fees added. Use the row below to add lab manuals, ID fees, or separate-receipt charges.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var fee in _additionalFees)
        {
            var row = new Border
            {
                Padding = new Thickness(11, 8, 11, 8),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameTxt = new TextBlock { Text = fee.FeeName, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            var sepBadge = fee.IsSeparateTransaction ? BuildMiniBadge("Separate Receipt", "KoInfoSoftBrush", "KoInfoBrush") : new Border();
            var amtTxt = new TextBlock { Text = $"₱{fee.Amount:N2}", FontFamily = mono, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

            var captured = fee;
            var delBtn = new Button
            {
                Padding = new Thickness(7, 4, 7, 4),
                IsEnabled = CanManageTuitionFees,
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 11 },
            };
            delBtn.Click += (_, _) =>
            {
                _additionalFees.Remove(captured);
                _isDirty = true;
                RenderAdditionalFees();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            Grid.SetColumn(nameTxt, 0);
            Grid.SetColumn(sepBadge, 1);
            Grid.SetColumn(amtTxt, 2);
            Grid.SetColumn(delBtn, 3);
            g.Children.Add(nameTxt);
            g.Children.Add(sepBadge);
            g.Children.Add(amtTxt);
            g.Children.Add(delBtn);
            row.Child = g;
            AdditionalFeesListPanel.Children.Add(row);
        }
    }

    private void AddAdditionalFeeButton_Click(object sender, RoutedEventArgs e)
    {
        var name = NewFeeNameBox.Text.Trim();
        var amt = SafeNum(NewFeeAmountBox);
        if (string.IsNullOrWhiteSpace(name) || amt <= 0)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Enter both a fee name and an amount greater than ₱0.00.");
            return;
        }

        _additionalFees.Add(new EditableAdditionalFeeItem
        {
            FeeName = name,
            Amount = amt,
            IsSeparateTransaction = NewFeeSeparateCheck.IsChecked == true,
        });
        NewFeeNameBox.Text = string.Empty;
        NewFeeAmountBox.Value = 0;
        NewFeeSeparateCheck.IsChecked = false;
        _isDirty = true;
        RenderAdditionalFees();
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private async void NewDiscountPresetButton_Click(object sender, RoutedEventArgs e)
    {
        var nameBox = new TextBox { Header = "Preset Name *", PlaceholderText = "e.g. Varsity Scholar" };
        var pctBox = new NumberBox { Header = "Discount Percentage (%) *", Minimum = 0, Maximum = 100, Value = 25, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var dlg = new ContentDialog
        {
            Title = "Create Reusable Discount Preset",
            PrimaryButtonText = "Create Preset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = new StackPanel { Spacing = 10, MinWidth = 340, Children = { nameBox, pctBox } },
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var name = nameBox.Text.Trim();
        var pct = (int)Math.Round(SafeNum(pctBox));
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowFeedback(InfoBarSeverity.Warning, "Discount preset name is required.");
            return;
        }

        var res = await _service.CreateDiscountPresetAsync(new CreateDiscountPresetRequest(name, pct));
        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not create discount preset.");
            return;
        }

        var list = new List<EnrollmentDiscountOptionDto>(_studentContext?.Discounts ?? _options?.Discounts ?? []);
        list.Add(res.Data);
        if (_options is not null) _options = _options with { Discounts = list };
        if (_studentContext is not null) _studentContext = _studentContext with { Discounts = list };
        PopulateDiscountCombos(list, res.Data.Id);
        _suppressEvents = true;
        CustomDiscountPercentBox.Value = res.Data.Percentage;
        _suppressEvents = false;
        ScheduleFeeRecalc();
        ShowFeedback(InfoBarSeverity.Success, $"Created and applied discount preset '{res.Data.DisplayLabel}'.");
    }

    private void RailDiscountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        SyncDiscountFromCombo(RailDiscountCombo, Step4DiscountCombo);
    }

    private void Step4DiscountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        SyncDiscountFromCombo(Step4DiscountCombo, RailDiscountCombo);
    }

    private void SyncDiscountFromCombo(ComboBox source, ComboBox mirror)
    {
        _suppressEvents = true;
        var tag = (source.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        SelectComboByTag(mirror, tag);
        var list = _studentContext?.Discounts ?? _options?.Discounts ?? [];
        var match = list.FirstOrDefault(d => d.Id == tag);
        CustomDiscountPercentBox.Value = match?.Percentage ?? 0;
        _suppressEvents = false;
        _isDirty = true;
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void BillingField_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressEvents) return;
        if (sender == CustomDiscountPercentBox && !string.IsNullOrEmpty(GetSelectedDiscountId()))
        {
            _suppressEvents = true;
            SelectComboByTag(RailDiscountCombo, "");
            SelectComboByTag(Step4DiscountCombo, "");
            _suppressEvents = false;
        }
        _isDirty = true;
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void DownpaymentBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressEvents) return;
        _userEditedDownpayment = true;
        _isDirty = true;
        RenderRailAndReadiness();
        PersistDraftIfArmed();
    }

    private void ResetManualOverall_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        ManualOverallTuitionBox.Value = double.NaN;
        _suppressEvents = false;
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void OverrideCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        OverrideHoldsReasonBox.Visibility = OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RenderStep4ChecklistAndOverrides();
        RenderRailAndReadiness();
        PersistDraftIfArmed();
    }

    private void DraftTextField_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _isDirty = true;
        RenderStep4ChecklistAndOverrides();
        PersistDraftIfArmed();
    }

    private int CountFullSelectedSections()
    {
        var count = 0;
        foreach (var sub in _selectedSubjects)
        {
            if (!sub.ClassId.HasValue || !_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs)) continue;
            if (secs.Any(s => int.TryParse(s.Id, out var cid) && cid == sub.ClassId.Value && s.IsFull)) count++;
        }
        return count;
    }

    private void RenderStep4ChecklistAndOverrides()
    {
        ReadinessChecklistPanel.Children.Clear();
        var period = _studentContext?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;
        var windowClosed = period is not null && !period.CanEnroll;
        var blockingHolds = _studentContext?.BlockingHoldsCount ?? 0;
        var fullCount = CountFullSelectedSections();
        var clashes = _activeConflicts.Count;
        var unitCap = _studentContext?.RecommendedUnitCap ?? 24;
        var totalUnits = TotalSelectedUnits;

        AddChecklistRow(ReadinessChecklistPanel,
            CanProceedStep1 ? "ok" : "err",
            "Student & Term",
            _selectedStudent is not null
                ? $"{_selectedStudent.FullName} ({_selectedStudent.StudentId}) · {TermHeaderBadgeText.Text}"
                : "No student selected");

        AddChecklistRow(ReadinessChecklistPanel,
            _selectedSubjects.Count == 0 ? "err" : (totalUnits > unitCap ? "warn" : "ok"),
            "Study Load & Units",
            $"{_selectedSubjects.Count} subject(s) · {totalUnits} / {unitCap} units ({_selectedSubjects.Count(s => s.HasCustomUnits)} modified · {_selectedSubjects.Count(s => s.IsModular)} modular · {_selectedSubjects.Count(s => s.ExcludeFromTuition)} excluded)");

        AddChecklistRow(ReadinessChecklistPanel,
            clashes > 0 && OverrideConflictsCheck.IsChecked != true ? "err" : (fullCount > 0 && ForceOverloadCheck.IsChecked != true ? "warn" : "ok"),
            "Class Sections & Schedule",
            $"{_selectedSubjects.Count(s => s.ClassId.HasValue)}/{_selectedSubjects.Count} assigned · {clashes} clash(es) · {fullCount} full section(s)");

        AddChecklistRow(ReadinessChecklistPanel,
            windowClosed && OverrideWindowCheck.IsChecked != true ? "err" : "ok",
            "Enrollment Window",
            windowClosed ? $"Window closed ({period?.PhaseLabel}) — requires override below" : (period?.PhaseLabel ?? "Open"));

        AddChecklistRow(ReadinessChecklistPanel,
            blockingHolds > 0 && (OverrideHoldsCheck.IsChecked != true || OverrideHoldsReasonBox.Text.Trim().Length < 5) ? "err" : "ok",
            "Student Holds Clearance",
            blockingHolds > 0 ? $"{blockingHolds} blocking hold(s) — requires audited override reason" : "Cleared (0 blocking holds)");

        OverrideWindowCheck.Visibility = windowClosed ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsCheck.Visibility = blockingHolds > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsReasonBox.Visibility = blockingHolds > 0 && OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ForceOverloadCheck.Visibility = fullCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverrideConflictsCheck.Visibility = clashes > 0 ? Visibility.Visible : Visibility.Collapsed;
        Step4OverridesPanel.Visibility = (windowClosed || blockingHolds > 0 || fullCount > 0 || clashes > 0) ? Visibility.Visible : Visibility.Collapsed;
    }

    // ======================== LIVE FEE CALCULATION & STICKY RAIL ========================

    private void ScheduleFeeRecalc()
    {
        RenderRailAndReadiness(); // Instant 0ms local update
        _feeCalcCts?.Cancel();
        var cts = new CancellationTokenSource();
        _feeCalcCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, cts.Token);
                if (!cts.IsCancellationRequested)
                {
                    DispatcherQueue.TryEnqueue(async () => await RecalculateFeesAsync(cts.Token));
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task RecalculateFeesAsync(CancellationToken ct = default)
    {
        if (_selectedStudent is null || !int.TryParse(_selectedStudent.Id, out var sid) || _selectedSubjects.Count == 0)
        {
            _calculatedFees = null;
            RenderRailAndReadiness();
            return;
        }

        FeeCalcRing.IsActive = true;
        FeeCalcRing.Visibility = Visibility.Visible;

        var discountIdStr = GetSelectedDiscountId();
        int? discountId = int.TryParse(discountIdStr, out var did) ? did : null;
        var customDisc = SafeNum(CustomDiscountPercentBox);
        double? manualOverall = !double.IsNaN(ManualOverallTuitionBox.Value) && ManualOverallTuitionBox.Value >= 0
            ? Math.Round(ManualOverallTuitionBox.Value, 2)
            : null;

        var req = new IntakeCalculateFeesRequest(
            StudentId: sid,
            Subjects: _selectedSubjects.Select(s => s.ToApiInput()).ToList(),
            DiscountId: discountId,
            MiscellaneousFee: SafeNum(MiscFeeBox),
            SchoolYear: _options?.SchoolYear,
            Semester: GetSelectedSemester(),
            Discount: discountId.HasValue ? null : customDisc,
            AdditionalFees: _additionalFees.Select(f => f.ToApiInput()).ToList(),
            OverallTuition: manualOverall);

        var res = await _service.CalculateIntakeFeesAsync(req, ct);
        FeeCalcRing.IsActive = false;
        FeeCalcRing.Visibility = Visibility.Collapsed;

        if (ct.IsCancellationRequested) return;
        if (res.IsSuccess && res.Data is not null)
        {
            _calculatedFees = res.Data;
            if (!_userEditedDownpayment && !_isRestoringDraft)
            {
                _suppressEvents = true;
                DownpaymentBox.Value = _calculatedFees.RecommendedDownpayment;
                _suppressEvents = false;
            }
            if (_calculatedFees.PerSubject is { Count: > 0 })
            {
                var bySub = _calculatedFees.PerSubject.ToDictionary(p => p.SubjectId, StringComparer.OrdinalIgnoreCase);
                foreach (var item in _selectedSubjects)
                {
                    if (bySub.TryGetValue(item.SubjectId.ToString(), out var pf))
                    {
                        item.ComputedLectureFee = pf.LectureFee;
                        item.ComputedLaboratoryFee = pf.LaboratoryFee;
                        item.ComputedModularFee = pf.ModularFee;
                    }
                }
            }
        }

        RenderRailAndReadiness();
        if (_currentStep == 2) RenderSelectedSubjects();
        if (_currentStep == 4) RenderStep4ChecklistAndOverrides();
        UpdateStepperVisuals();
    }

    private int TotalSelectedUnits => _selectedSubjects.Sum(s => s.TotalEnrolledUnits);

    private void RenderRailAndReadiness()
    {
        if (_selectedStudent is not null)
        {
            RailStudentNameText.Text = _selectedStudent.FullName;
            RailStudentSubText.Text = $"{_selectedStudent.StudentId} · {GetSelectedCourseCode()} · Year {GetSelectedYearLevel()}";
        }
        else
        {
            RailStudentNameText.Text = "No student selected yet";
            RailStudentSubText.Text = "Choose a student in Step 1";
        }

        var totalUnits = TotalSelectedUnits;
        var cap = _studentContext?.RecommendedUnitCap ?? 24;
        RailUnitsText.Text = $"{totalUnits} / {cap} units";
        RailUnitsBar.Maximum = cap;
        RailUnitsBar.Value = Math.Min(totalUnits, cap);
        RailUnitsBar.Foreground = BrushOf(totalUnits > cap ? "KoWarningBrush" : "AccentFillColorDefaultBrush");

        var lecU = _selectedSubjects.Sum(s => s.EnrolledLectureUnits);
        var labU = _selectedSubjects.Sum(s => s.EnrolledLaboratoryUnits);
        var modC = _selectedSubjects.Count(s => s.IsModular);
        var exclC = _selectedSubjects.Count(s => s.ExcludeFromTuition);
        var unitParts = new List<string> { $"{_selectedSubjects.Count} subj", $"{lecU}L + {labU}Lab" };
        if (modC > 0) unitParts.Add($"{modC} modular");
        if (exclC > 0) unitParts.Add($"{exclC} excluded");
        RailUnitsBreakdownText.Text = string.Join(" · ", unitParts);

        // Compute display values (prefer server calculation; fall back to instant local math)
        double grossLec, discAmt, labFee, modFee, misc, addTotal, lateFee, overall;
        if (_calculatedFees is not null)
        {
            grossLec = _calculatedFees.GrossLectureFee > 0 ? _calculatedFees.GrossLectureFee : _calculatedFees.LectureFee + _calculatedFees.DiscountAmount;
            discAmt = _calculatedFees.DiscountAmount;
            labFee = _calculatedFees.LaboratoryFee;
            modFee = _calculatedFees.ModularFee;
            misc = _calculatedFees.MiscellaneousFee;
            addTotal = _calculatedFees.AdditionalFeesTotal;
            lateFee = _calculatedFees.LateFee;
            overall = _calculatedFees.OverallTuition;
        }
        else
        {
            grossLec = 0; labFee = 0; modFee = 0;
            foreach (var s in _selectedSubjects)
            {
                var (lf, labf, mf) = EnrollmentSubjectDraft.ComputeSubjectFee(
                    s.Code, s.EnrolledLectureUnits, s.EnrolledLaboratoryUnits,
                    s.IsModular, s.ExcludeFromTuition, s.LectureFeeOverride, s.LaboratoryFeeOverride,
                    s.LecPerUnit, s.LabPerUnit, ActiveBillingConfig);
                grossLec += lf; labFee += labf; modFee += mf;
            }
            var discPct = SafeNum(CustomDiscountPercentBox);
            discAmt = Math.Round(grossLec * (discPct / 100.0), 2);
            misc = _selectedSubjects.Count > 0 ? SafeNum(MiscFeeBox) : 0;
            addTotal = _additionalFees.Sum(f => f.Amount);
            lateFee = 0;
            var autoTotal = Math.Max(0, Math.Round((grossLec - discAmt) + labFee + modFee + misc + addTotal, 2));
            overall = !double.IsNaN(ManualOverallTuitionBox.Value) && ManualOverallTuitionBox.Value >= 0
                ? Math.Round(ManualOverallTuitionBox.Value, 2)
                : autoTotal;
        }

        RailFeeBreakdownGrid.Children.Clear();
        RailFeeBreakdownGrid.RowDefinitions.Clear();
        RailFeeBreakdownGrid.ColumnDefinitions.Clear();
        RailFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RailFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var rowIdx = 0;
        AddFeeRow(RailFeeBreakdownGrid, rowIdx++, "Gross Lecture", $"₱{grossLec:N2}");
        if (discAmt > 0) AddFeeRow(RailFeeBreakdownGrid, rowIdx++, $"Discount ({SafeNum(CustomDiscountPercentBox):0.#}%)", $"-₱{discAmt:N2}", "KoSuccessBrush");
        AddFeeRow(RailFeeBreakdownGrid, rowIdx++, "Laboratory", $"₱{labFee:N2}");
        if (modFee > 0) AddFeeRow(RailFeeBreakdownGrid, rowIdx++, "Modular Surcharge", $"₱{modFee:N2}", "KoInfoBrush");
        AddFeeRow(RailFeeBreakdownGrid, rowIdx++, "Miscellaneous", $"₱{misc:N2}");
        if (addTotal > 0) AddFeeRow(RailFeeBreakdownGrid, rowIdx++, "Additional Fees", $"₱{addTotal:N2}");
        if (lateFee > 0) AddFeeRow(RailFeeBreakdownGrid, rowIdx++, "Late Registration", $"₱{lateFee:N2}", "KoWarningBrush");

        RailTotalTuitionText.Text = $"₱{overall:N2}";
        RailDownpaymentText.Text = $"₱{SafeNum(DownpaymentBox):N2}";

        // Readiness Pills
        RailReadinessPanel.Children.Clear();
        if (_selectedStudent is null)
            RailReadinessPanel.Children.Add(BuildMiniBadge("1. Select a student", "KoInfoSoftBrush", "KoInfoBrush"));
        else if (HasDuplicateEnrollment)
            RailReadinessPanel.Children.Add(BuildMiniBadge("Duplicate enrollment in term", "KoDangerSoftBrush", "KoDangerBrush"));
        else
            RailReadinessPanel.Children.Add(BuildMiniBadge("Student verified", "KoSuccessSoftBrush", "KoSuccessBrush"));

        if (_selectedSubjects.Count == 0)
            RailReadinessPanel.Children.Add(BuildMiniBadge("2. Add subjects to load", "KoWarningSoftBrush", "KoWarningBrush"));
        else
            RailReadinessPanel.Children.Add(BuildMiniBadge($"{_selectedSubjects.Count} subjects ({totalUnits}u)", "KoSuccessSoftBrush", "KoSuccessBrush"));

        if (_activeConflicts.Count > 0)
            RailReadinessPanel.Children.Add(BuildMiniBadge($"{_activeConflicts.Count} Schedule Clash(es)", "KoDangerSoftBrush", "KoDangerBrush"));
        if ((_studentContext?.BlockingHoldsCount ?? 0) > 0)
            RailReadinessPanel.Children.Add(BuildMiniBadge($"{_studentContext!.BlockingHoldsCount} Blocking Hold(s)", "KoDangerSoftBrush", "KoDangerBrush"));
    }

    // ======================== SUBMISSION ========================

    private async void SubmitEnrollment_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStudent is null || !int.TryParse(_selectedStudent.Id, out var sid))
        {
            ShowFeedback(InfoBarSeverity.Error, "Select a student first.");
            return;
        }
        if (HasDuplicateEnrollment)
        {
            ShowFeedback(InfoBarSeverity.Error, "This student already has an active enrollment for the selected term.");
            return;
        }
        if (_selectedSubjects.Count == 0)
        {
            ShowFeedback(InfoBarSeverity.Error, "Add at least one subject to enroll.");
            return;
        }

        var period = _studentContext?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;
        if (period is not null && !period.CanEnroll && OverrideWindowCheck.IsChecked != true)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Enrollment window is closed. Check 'Override closed enrollment window' below to proceed.");
            return;
        }

        var blockingHolds = _studentContext?.BlockingHoldsCount ?? 0;
        if (blockingHolds > 0)
        {
            if (OverrideHoldsCheck.IsChecked != true || OverrideHoldsReasonBox.Text.Trim().Length < 5)
            {
                ShowFeedback(InfoBarSeverity.Warning, "Check 'Override blocking student holds' and enter an audit reason (at least 5 characters).");
                return;
            }
        }

        if (_activeConflicts.Count > 0 && OverrideConflictsCheck.IsChecked != true)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Resolve schedule conflicts in Step 3 or check 'Override detected schedule time clashes' below.");
            return;
        }

        SubmitEnrollmentButton.IsEnabled = false;
        try
        {
            int? courseId = int.TryParse(GetSelectedCourseId(), out var cid) ? cid : null;
            int? discountId = int.TryParse(GetSelectedDiscountId(), out var did) ? did : null;
            var intakeCat = (IntakeCategoryComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            double? manualOverall = CanManageTuitionFees && !double.IsNaN(ManualOverallTuitionBox.Value) && ManualOverallTuitionBox.Value >= 0
                ? Math.Round(ManualOverallTuitionBox.Value, 2)
                : null;

            var req = new CreateEnrollmentRequest(
                StudentId: sid,
                CourseId: courseId,
                AcademicYear: GetSelectedYearLevel(),
                SchoolYear: _options?.SchoolYear,
                Semester: GetSelectedSemester(),
                Status: null,
                Subjects: _selectedSubjects.Select(s => s.ToApiInput()).ToList(),
                DiscountId: discountId,
                MiscellaneousFee: SafeNum(MiscFeeBox),
                OverallTuition: manualOverall,
                Downpayment: SafeNum(DownpaymentBox),
                Remarks: string.IsNullOrWhiteSpace(RemarksBox.Text) ? null : RemarksBox.Text.Trim(),
                OverrideWindow: OverrideWindowCheck.IsChecked == true,
                OverrideHolds: OverrideHoldsCheck.IsChecked == true,
                OverrideHoldsReason: OverrideHoldsCheck.IsChecked == true ? OverrideHoldsReasonBox.Text.Trim() : null,
                ForceOverload: ForceOverloadCheck.IsChecked == true,
                OverrideScheduleConflicts: OverrideConflictsCheck.IsChecked == true,
                IntakeCategory: GetSelectedYearLevel() == 1 && !string.IsNullOrWhiteSpace(intakeCat) ? intakeCat : null,
                Discount: discountId.HasValue ? null : SafeNum(CustomDiscountPercentBox),
                AdditionalFees: _additionalFees.Select(f => f.ToApiInput()).ToList());

            var res = await _service.CreateEnrollmentAsync(req);
            if (!res.IsSuccess || res.Data is null)
            {
                ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not create enrollment.");
                return;
            }

            _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
            _isDirty = false;
            EnrollmentPageFeedback.PendingResult = ApiResult<string>.Success($"Enrollment created for {_selectedStudent.FullName}.");
            Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(res.Data.Id, [res.Data.Id]));
        }
        finally
        {
            SubmitEnrollmentButton.IsEnabled = true;
        }
    }

    private async void BackToEnrollments_Click(object sender, RoutedEventArgs e)
    {
        if (_isDirty && _selectedStudent is not null && !_session.IsDemoPreview)
        {
            var confirm = new ContentDialog
            {
                Title = "Leave New Enrollment?",
                Content = "Your progress is automatically saved as a draft so you can resume later, or you can discard it now.",
                PrimaryButtonText = "Save Draft & Leave",
                SecondaryButtonText = "Discard Draft & Leave",
                CloseButtonText = "Stay",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            var result = await confirm.ShowAsync();
            if (result == ContentDialogResult.None) return;
            if (result == ContentDialogResult.Secondary)
            {
                _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
            }
            else
            {
                PersistDraftIfArmed();
            }
        }

        if (Frame?.CanGoBack == true) Frame.GoBack();
        else Frame?.Navigate(typeof(EnrollmentsPage));
    }

    // ======================== DPAPI AUTO-DRAFT SAVE & RECOVERY ========================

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
            DraftRecoveryBar.Message = $"Saved draft for {draft.StudentDisplayName} ({draft.StudentIdNumber}) · {draft.SelectedSubjects.Count} subject(s) · {draft.SavedAtUtc.LocalDateTime:MMM d, h:mm tt}.";
            DraftRecoveryBar.IsOpen = true;
        }
        _draftAutoSaveArmed = true;
    }

    private void PersistDraftIfArmed()
    {
        if (!_draftAutoSaveArmed || _isRestoringDraft || _session.IsDemoPreview || _selectedStudent is null) return;
        var draft = new EnrollmentDraftRecord(
            SavedAtUtc: DateTimeOffset.UtcNow,
            ServerProfileId: DraftServerId,
            SchoolId: DraftSchoolId,
            StudentRecordId: _selectedStudent.Id,
            StudentDisplayName: _selectedStudent.FullName,
            StudentIdNumber: _selectedStudent.StudentId,
            CourseId: GetSelectedCourseId(),
            AcademicYear: GetSelectedYearLevel(),
            DiscountId: GetSelectedDiscountId(),
            SelectedSubjects: _selectedSubjects.Select(s => new DraftSubjectEntry(
                s.SubjectId, s.ClassId, s.IsModular, s.ExcludeFromTuition,
                s.EnrolledLectureUnits, s.EnrolledLaboratoryUnits,
                s.LectureFeeOverride, s.LaboratoryFeeOverride)).ToList(),
            MiscFee: SafeNum(MiscFeeBox),
            Downpayment: SafeNum(DownpaymentBox),
            Remarks: RemarksBox.Text,
            OverrideWindow: OverrideWindowCheck.IsChecked == true,
            OverrideHolds: OverrideHoldsCheck.IsChecked == true,
            OverrideHoldsReason: OverrideHoldsReasonBox.Text,
            ForceOverload: ForceOverloadCheck.IsChecked == true,
            OverrideConflicts: OverrideConflictsCheck.IsChecked == true,
            Semester: GetSelectedSemester(),
            IntakeCategory: (IntakeCategoryComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
            CustomDiscountPercent: SafeNum(CustomDiscountPercentBox),
            AdditionalFees: _additionalFees.Select(f => new DraftAdditionalFeeEntry(f.FeeName, f.Amount, f.IsSeparateTransaction)).ToList(),
            ManualOverallTuition: !double.IsNaN(ManualOverallTuitionBox.Value) ? ManualOverallTuitionBox.Value : null,
            CurrentStep: _currentStep);
        _resilienceStore.SaveEnrollmentDraft(draft);
    }

    private async void RestoreDraftButton_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingRecoveryDraft is not { } draft) return;
        DraftRecoveryBar.IsOpen = false;
        _isRestoringDraft = true;
        try
        {
            await SelectStudentByIdAsync(draft.StudentRecordId, draft.StudentDisplayName, draft.StudentIdNumber, draft.CourseId, null, draft.AcademicYear);
            _suppressEvents = true;
            if (!string.IsNullOrWhiteSpace(draft.CourseId)) SelectComboByTag(CourseComboBox, draft.CourseId);
            SelectComboByTag(YearLevelComboBox, draft.AcademicYear.ToString());
            SelectComboByTag(SemesterComboBox, draft.Semester.ToString());
            if (!string.IsNullOrWhiteSpace(draft.IntakeCategory)) SelectComboByTag(IntakeCategoryComboBox, draft.IntakeCategory);
            if (!string.IsNullOrWhiteSpace(draft.DiscountId))
            {
                SelectComboByTag(RailDiscountCombo, draft.DiscountId);
                SelectComboByTag(Step4DiscountCombo, draft.DiscountId);
            }
            CustomDiscountPercentBox.Value = draft.CustomDiscountPercent;
            if (draft.MiscFee.HasValue) MiscFeeBox.Value = draft.MiscFee.Value;
            if (draft.Downpayment.HasValue) { DownpaymentBox.Value = draft.Downpayment.Value; _userEditedDownpayment = true; }
            ManualOverallTuitionBox.Value = draft.ManualOverallTuition ?? double.NaN;
            RemarksBox.Text = draft.Remarks ?? string.Empty;
            OverrideWindowCheck.IsChecked = draft.OverrideWindow;
            OverrideHoldsCheck.IsChecked = draft.OverrideHolds;
            OverrideHoldsReasonBox.Text = draft.OverrideHoldsReason ?? string.Empty;
            ForceOverloadCheck.IsChecked = draft.ForceOverload;
            OverrideConflictsCheck.IsChecked = draft.OverrideConflicts;
            _suppressEvents = false;

            _additionalFees.Clear();
            foreach (var f in draft.AdditionalFees ?? [])
                _additionalFees.Add(new EditableAdditionalFeeItem { FeeName = f.FeeName, Amount = f.Amount, IsSeparateTransaction = f.IsSeparateTransaction });

            // Load full catalog to match draft subjects
            _catalogFilter = "all";
            await LoadCatalogSubjectsAsync();
            _selectedSubjects.Clear();
            var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
            foreach (var entry in draft.SelectedSubjects)
            {
                var cat = _catalogSubjects.FirstOrDefault(c => int.TryParse(c.Id, out var cid) && cid == entry.SubjectId);
                var item = cat is not null
                    ? EnrollmentSubjectDraft.FromIntakeSubject(cat, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0)
                    : new EnrollmentSubjectDraft { SubjectId = entry.SubjectId, Code = $"SUBJ #{entry.SubjectId}", Title = "Restored Subject", DefaultLectureUnits = 3, EnrolledLectureUnits = 3 };
                item.ClassId = entry.ClassId;
                item.IsModular = entry.IsModular;
                item.ExcludeFromTuition = entry.ExcludeFromTuition;
                if (entry.EnrolledLectureUnits.HasValue) item.EnrolledLectureUnits = entry.EnrolledLectureUnits.Value;
                if (entry.EnrolledLaboratoryUnits.HasValue) item.EnrolledLaboratoryUnits = entry.EnrolledLaboratoryUnits.Value;
                item.LectureFeeOverride = entry.LectureFeeOverride;
                item.LaboratoryFeeOverride = entry.LaboratoryFeeOverride;
                _selectedSubjects.Add(item);
            }

            await EnsureSelectedSectionsLoadedAsync();
            RenderSelectedSubjects();
            RenderCatalogSubjects();
            RenderAdditionalFees();
            await RecalculateFeesAsync();
            await GoToStepAsync(Math.Clamp(draft.CurrentStep, 1, 4));
            ShowFeedback(InfoBarSeverity.Success, $"Restored draft for {draft.StudentDisplayName}.");
        }
        finally
        {
            _isRestoringDraft = false;
        }
    }

    private void DiscardDraftButton_Click(object sender, RoutedEventArgs e)
    {
        DraftRecoveryBar.IsOpen = false;
        _pendingRecoveryDraft = null;
        _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
    }

    // ======================== HELPERS ========================

    private string? GetSelectedCourseId() => (CourseComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
    private string GetSelectedCourseCode() => _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId())?.Code ?? _selectedStudent?.CourseCode ?? "";
    private int GetSelectedYearLevel() => int.TryParse((YearLevelComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var y) ? y : 1;
    private int GetSelectedSemester() => int.TryParse((SemesterComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var s) ? s : 1;
    private string GetSelectedDiscountId() => (RailDiscountCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
    private static double SafeNum(NumberBox box) => double.IsNaN(box.Value) ? 0 : Math.Max(0, box.Value);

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
    }

    private void ShowFeedback(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private Border BuildMiniBadge(string text, string bgKey, string fgKey) => new()
    {
        Padding = new Thickness(7, 2, 7, 2),
        CornerRadius = new CornerRadius(4),
        Background = BrushOf(bgKey),
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey) },
    };

    private void AddFeeRow(Grid grid, int row, string label, string value, string? valueBrushKey = null)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var l = new TextBlock { Text = label, FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") };
        var v = new TextBlock
        {
            Text = value,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = valueBrushKey is not null ? BrushOf(valueBrushKey) : BrushOf("TextFillColorPrimaryBrush"),
        };
        Grid.SetRow(l, row); Grid.SetColumn(l, 0);
        Grid.SetRow(v, row); Grid.SetColumn(v, 1);
        grid.Children.Add(l);
        grid.Children.Add(v);
    }

    private void AddChecklistRow(StackPanel panel, string status, string title, string detail)
    {
        var (glyph, bgKey, fgKey) = status switch
        {
            "ok" => ("\uE73E", "KoSuccessSoftBrush", "KoSuccessBrush"),
            "warn" => ("\uE7BA", "KoWarningSoftBrush", "KoWarningBrush"),
            _ => ("\uEA39", "KoDangerSoftBrush", "KoDangerBrush"),
        };
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconBox = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = BrushOf(bgKey),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon { Glyph = glyph, FontSize = 11, Foreground = BrushOf(fgKey), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var textStack = new StackPanel { Spacing = 1 };
        textStack.Children.Add(new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
        textStack.Children.Add(new TextBlock { Text = detail, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

        Grid.SetColumn(iconBox, 0);
        Grid.SetColumn(textStack, 1);
        row.Children.Add(iconBox);
        row.Children.Add(textStack);
        panel.Children.Add(row);
    }

    private static Windows.UI.Color ParseHexColor(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return Windows.UI.Color.FromArgb(255, r, g, b);
        }
        return Windows.UI.Color.FromArgb(255, 217, 119, 6);
    }

#if DEBUG
    public async Task NavigateToStepForPreviewAsync(int step)
    {
        if (step >= 1 && _selectedStudent is null && _allStudents.Count > 0 && step > 1)
        {
            await SelectStudentAsync(_allStudents[^1]);
        }
        if (step >= 2 && _selectedSubjects.Count == 0)
        {
            LoadRecommendedButton_Click(this, new RoutedEventArgs());
            await Task.Delay(250);
            if (_selectedSubjects.Count >= 2)
            {
                // Showcase Lab-Only & Modular in preview capture
                _selectedSubjects[1].EnrolledLectureUnits = 0;
                _selectedSubjects[1].EnrolledLaboratoryUnits = 1;
                _selectedSubjects[0].IsModular = true;
            }
            RenderRailAndReadiness();
            await RecalculateFeesAsync();
        }
        if (step >= 3)
        {
            await EnsureSelectedSectionsLoadedAsync();
            AutoAssignSectionsButton_Click(this, new RoutedEventArgs());
            await Task.Delay(250);
        }
        if (step >= 4 && _additionalFees.Count == 0)
        {
            _additionalFees.Add(new EditableAdditionalFeeItem { FeeName = "Laboratory Kit & ID", Amount = 650, IsSeparateTransaction = true });
        }
        await GoToStepAsync(step);
        await Task.Delay(250);
    }
#endif
}
