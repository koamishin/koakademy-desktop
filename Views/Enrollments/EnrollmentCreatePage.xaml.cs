using System.Globalization;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentCreatePage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _resilienceStore;
    private readonly AppFeedbackService _feedback;

    private int _currentStep = 1;
    private bool _suppressEvents;
    private bool _isDirty;
    private bool _userEditedDownpayment;
    private string _activeCatalogFilter = "recommended";
    private int? _highlightedSubjectId;

    private EnrollmentCreateNavArgs? _navArgs;
    private EnrollmentOptionsDto? _options;
    private IntakeStudentContextDto? _studentContext;
    private EnrollmentStudentOptionDto? _selectedStudent;
    private EnrollmentDraftRecord? _pendingDraftToRestore;

    private List<EnrollmentStudentOptionDto> _studentResults = [];
    private List<IntakeSubjectDto> _catalogSubjects = [];
    private readonly List<EnrollmentSubjectDraft> _selectedSubjects = [];
    private readonly Dictionary<int, List<IntakeSectionDto>> _loadedSectionsBySubject = new();
    private readonly Dictionary<int, Button> _sectionButtons = new();
    private readonly List<EditableAdditionalFeeItem> _additionalFees = [];
    private IReadOnlyList<ScheduleConflictDto> _activeConflicts = [];
    private IntakeFeeCalculationDto? _calculatedFees;

    private CancellationTokenSource? _studentSearchCts;
    private CancellationTokenSource? _catalogSearchCts;
    private CancellationTokenSource? _feeCalcCts;

    private static readonly CultureInfo PhpCulture = CultureInfo.GetCultureInfo("en-PH");

    public EnrollmentCreatePage()
    {
        _suppressEvents = true;
        InitializeComponent();
        _suppressEvents = false;

        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _resilienceStore = App.Services.GetRequiredService<LocalResilienceStore>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(Step1Panel, 150);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(Step2Panel, 150);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(Step3Panel, 150);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(Step4Panel, 150);

        Step3Timetable.SubjectClicked += OnTimetableSubjectClicked;
        Step3Timetable.SubjectHovered += OnTimetableSubjectHovered;
        Loaded += OnPageLoaded;
        Unloaded += OnPageUnloaded;
        KeyDown += OnPageKeyDown;
        ActualThemeChanged += OnActualThemeChanged;
    }

    private Brush BrushOf(string resourceKey) => ThemeBrushHelper.GetBrush(this, resourceKey);

    private string DraftServerId => _session.ActiveServer?.Id ?? "default";
    private int? DraftSchoolId => _session.Context?.CurrentSchoolId;

    private EnrollmentBillingConfigDto ActiveBillingConfig =>
        _studentContext?.BillingConfiguration
        ?? _options?.BillingDefaults
        ?? new EnrollmentBillingConfigDto();

    private EnrollmentPeriodDto? ActivePeriod =>
        _studentContext?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;

    private bool CanManageTuitionFees =>
        _studentContext?.CanManageTuitionFees ?? _options?.CanManageTuitionFees ?? true;

    private bool HasDuplicateEnrollment => _studentContext?.ExistingEnrollment is not null;
    private bool CanProceedStep1 => _selectedStudent is not null && !HasDuplicateEnrollment;
    private bool CanProceedStep2 => CanProceedStep1 && _selectedSubjects.Count > 0;

    private bool WindowRequiresOverride =>
        ActivePeriod is { EnforceWindows: true, CanEnroll: false };

    private List<EnrollmentHoldDto> BlockingHolds =>
        (_studentContext?.ActiveHolds ?? [])
            .Where(h => string.Equals(h.Status, "active", StringComparison.OrdinalIgnoreCase) && h.BlocksEnrollment)
            .ToList();

    private bool HoldsRequireOverride =>
        BlockingHolds.Count > 0 || (_studentContext?.BlockingHoldsCount ?? 0) > 0;

    private bool WindowBlockerActive =>
        WindowRequiresOverride && OverrideWindowCheck.IsChecked != true;

    private bool HoldsBlockerActive =>
        HoldsRequireOverride &&
        (OverrideHoldsCheck.IsChecked != true || (OverrideHoldsReasonBox.Text?.Trim().Length ?? 0) < 5);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is EnrollmentCreateNavArgs nav)
        {
            _navArgs = nav;
        }
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnPageLoaded;
        await InitializeWorkbenchAsync();
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _studentSearchCts?.Cancel();
        _catalogSearchCts?.Cancel();
        _feeCalcCts?.Cancel();
    }

    private void OnActualThemeChanged(FrameworkElement sender, object args)
    {
        UpdateStepChrome();
        RenderStudentResultsList();
        RenderCatalogFilterPills();
        RenderCatalogSubjects();
        RenderSelectedSubjectsViews();
        if (_currentStep == 3) RenderStep3SectionRowsAndTimetable();
        if (_currentStep == 4) RenderPreSubmissionChecklist();
        RenderAssessmentRail();
    }

    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Match KoAkademy SubjectPickerPanel: press "/" in Step 2 to focus subject search
        if (_currentStep != 2 || e.Key != (VirtualKey)191) return;
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or NumberBox or PasswordBox or RichEditBox) return;

        e.Handled = true;
        CatalogSearchBox.Focus(FocusState.Programmatic);
    }

    // ======================== INITIALIZATION ========================

    private async Task InitializeWorkbenchAsync()
    {
        _suppressEvents = true;
        SelectComboByTag(YearLevelComboBox, "1");
        SelectComboByTag(SemesterComboBox, "1");
        SelectComboByTag(IntakeCategoryComboBox, "");
        _suppressEvents = false;

        var optRes = await _service.GetOptionsAsync();
        if (optRes.IsSuccess && optRes.Data is not null)
        {
            _options = optRes.Data;
            PopulateCoursesAndDiscounts();
            _suppressEvents = true;
            SelectComboByTag(SemesterComboBox, Math.Max(1, _options.Semester).ToString());
            MiscFeeBox.Value = ActiveBillingConfig.MiscellaneousFeeFallback;
            DownpaymentBox.Value = ActiveBillingConfig.DefaultDownpayment;
            _suppressEvents = false;
            UpdateHeaderTermAndPeriod();
            RenderGuardBanners();
            ApplyTuitionPermissions();
        }
        else if (!string.IsNullOrWhiteSpace(optRes.ErrorMessage))
        {
            ShowFeedback(InfoBarSeverity.Warning, optRes.ErrorMessage);
        }

        UpdateStepChrome();
        RenderStudentDetailsCard();
        RenderCatalogFilterPills();
        RenderSelectedSubjectsViews();
        RenderAdditionalFees();
        RenderAssessmentRail();

        CheckForSavedDraft();

        if (_navArgs is not null && (!string.IsNullOrWhiteSpace(_navArgs.PreselectStudentId) || !string.IsNullOrWhiteSpace(_navArgs.FromEnrollmentId)))
        {
            await ApplyNavArgsPrefillAsync(_navArgs);
        }
        else
        {
            await SearchStudentsAsync(string.Empty);
        }
    }

    private void PopulateCoursesAndDiscounts()
    {
        _suppressEvents = true;
        CourseComboBox.Items.Clear();
        if (_options?.Courses is not null)
        {
            foreach (var c in _options.Courses)
            {
                CourseComboBox.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
            }
            if (CourseComboBox.Items.Count > 0)
            {
                CourseComboBox.SelectedIndex = 0;
            }
        }

        PopulateDiscountPicker(_options?.Discounts ?? [], null);
        _suppressEvents = false;
    }

    private void PopulateDiscountPicker(IReadOnlyList<EnrollmentDiscountOptionDto> discounts, string? keepSelectedId)
    {
        var prev = _suppressEvents;
        _suppressEvents = true;
        DiscountComboBox.Items.Clear();
        DiscountComboBox.Items.Add(new ComboBoxItem { Content = "No Discount", Tag = "" });
        foreach (var d in discounts)
        {
            DiscountComboBox.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Id });
        }

        if (!string.IsNullOrWhiteSpace(keepSelectedId))
        {
            SelectComboByTag(DiscountComboBox, keepSelectedId);
        }
        if (DiscountComboBox.SelectedIndex < 0)
        {
            DiscountComboBox.SelectedIndex = 0;
        }
        _suppressEvents = prev;
    }

    private void ApplyTuitionPermissions()
    {
        var editable = CanManageTuitionFees;
        DiscountComboBox.IsEnabled = editable;
        CreateDiscountPresetBtn.IsEnabled = editable;
        MiscFeeBox.IsEnabled = editable;
        CustomDiscountPercentBox.IsEnabled = editable;
        ManualOverallTuitionBox.IsEnabled = editable;
        DownpaymentBox.IsEnabled = editable;
        AddFeeRowBtn.IsEnabled = editable;
    }

    private async Task ApplyNavArgsPrefillAsync(EnrollmentCreateNavArgs nav)
    {
        if (!string.IsNullOrWhiteSpace(nav.FromEnrollmentId))
        {
            var detailRes = await _service.GetDetailAsync(nav.FromEnrollmentId);
            if (detailRes.IsSuccess && detailRes.Data is { } src)
            {
                var nextSem = src.Semester == 1 ? 2 : 1;
                var nextYear = src.Semester == 1 ? src.YearLevel : Math.Min(4, src.YearLevel + 1);
                _suppressEvents = true;
                SelectComboByTag(SemesterComboBox, nextSem.ToString());
                SelectComboByTag(YearLevelComboBox, nextYear.ToString());
                _suppressEvents = false;
                UpdateHeaderTermAndPeriod();

                var studentRecordId = !string.IsNullOrWhiteSpace(src.StudentRecordId) ? src.StudentRecordId : nav.PreselectStudentId;
                if (!string.IsNullOrWhiteSpace(studentRecordId))
                {
                    await SearchStudentsAsync(src.StudentName);
                    await SelectStudentByIdAsync(studentRecordId, src.StudentName, src.StudentId, src.CourseId, src.Program, nextYear);
                    ShowFeedback(InfoBarSeverity.Informational, $"Pre-filled re-enrollment for {src.StudentName} into {GetYearLevelLabel(nextYear)} · {GetSemesterLabel(nextSem)}.");
                    return;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(nav.PreselectStudentId))
        {
            await SearchStudentsAsync(string.Empty);
            await SelectStudentByIdAsync(nav.PreselectStudentId, null, null, null, null, null);
        }
    }

    private void UpdateHeaderTermAndPeriod()
    {
        var sy = _options?.SchoolYear ?? "2025 - 2026";
        var semLabel = GetSemesterLabel(GetSelectedSemester());
        TermHeaderBadgeText.Text = $"{sy} · {semLabel}";
        SemesterComboBox.Header = $"Semester ({sy})";

        var period = ActivePeriod;
        if (period is null)
        {
            PeriodBadge.Visibility = Visibility.Collapsed;
            return;
        }

        PeriodBadge.Visibility = Visibility.Visible;
        PeriodBadgeText.Text = string.IsNullOrWhiteSpace(period.PhaseLabel) ? "Enrollment Open" : period.PhaseLabel;
        var (bg, fg) = (period.Tone ?? "success").ToLowerInvariant() switch
        {
            "danger" or "destructive" or "error" => (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
            "warning" or "amber" => (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
            "info" => (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
            _ => (BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
        };
        PeriodBadge.Background = bg;
        PeriodBadgeText.Foreground = fg;
        PeriodBadgeIcon.Foreground = fg;
        ToolTipService.SetToolTip(PeriodBadge, period.Notes ?? period.PhaseLabel);
    }

    // ======================== 4-STEP NAVIGATION (matches create.tsx Stepper) ========================

    private async void StepNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out var step))
        {
            await GoToStepAsync(step);
        }
    }

    private async void PreviousStepButton_Click(object sender, RoutedEventArgs e) => await GoToStepAsync(_currentStep - 1);

    private async void NextStepButton_Click(object sender, RoutedEventArgs e) => await GoToStepAsync(_currentStep + 1);

    private async Task GoToStepAsync(int targetStep)
    {
        targetStep = Math.Clamp(targetStep, 1, 4);
        if (targetStep >= 2 && !CanProceedStep1)
        {
            ShowFeedback(InfoBarSeverity.Warning, HasDuplicateEnrollment
                ? "This student already has an enrollment for the selected term."
                : "Select a student first before picking subjects.");
            return;
        }
        if (targetStep >= 3 && !CanProceedStep2)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Add at least one subject to continue to sections and schedule.");
            return;
        }

        _currentStep = targetStep;

        Step1Panel.Visibility = _currentStep == 1 ? Visibility.Visible : Visibility.Collapsed;
        Step2Panel.Visibility = _currentStep == 2 ? Visibility.Visible : Visibility.Collapsed;
        Step3Panel.Visibility = _currentStep == 3 ? Visibility.Visible : Visibility.Collapsed;
        Step4Panel.Visibility = _currentStep == 4 ? Visibility.Visible : Visibility.Collapsed;

        StepContentScroller.ChangeView(null, 0, null, disableAnimation: true);

        UpdateStepChrome();

        if (_currentStep == 2 && _catalogSubjects.Count == 0 && _selectedStudent is not null)
        {
            await LoadCatalogSubjectsAsync();
        }
        else if (_currentStep == 3)
        {
            await EnsureAllSelectedSectionsLoadedAsync();
            RenderStep3SectionRowsAndTimetable();
        }
        else if (_currentStep == 4)
        {
            RenderAdditionalFees();
            RenderPreSubmissionChecklist();
            ScheduleFeeRecalc();
        }

        PersistDraftIfArmed();
    }

    private void UpdateStepChrome()
    {
        if (_currentStep > 1 && !CanProceedStep1)
        {
            _currentStep = 1;
            Step1Panel.Visibility = Visibility.Visible;
            Step2Panel.Visibility = Visibility.Collapsed;
            Step3Panel.Visibility = Visibility.Collapsed;
            Step4Panel.Visibility = Visibility.Collapsed;
        }
        else if (_currentStep > 2 && !CanProceedStep2)
        {
            _currentStep = 2;
            Step1Panel.Visibility = Visibility.Collapsed;
            Step2Panel.Visibility = Visibility.Visible;
            Step3Panel.Visibility = Visibility.Collapsed;
            Step4Panel.Visibility = Visibility.Collapsed;
        }

        var infoBg = BrushOf("KoInfoBrush");
        var infoSoft = BrushOf("KoInfoSoftBrush");
        var successBg = BrushOf("KoSuccessBrush");
        var neutralDot = BrushOf("SubtleFillColorSecondaryBrush");
        var onAccent = BrushOf("TextOnAccentFillColorPrimaryBrush");
        var primaryText = BrushOf("TextFillColorPrimaryBrush");
        var secondaryText = BrushOf("TextFillColorSecondaryBrush");
        var hairline = BrushOf("KoHairlineBorderBrush");

        var steps = new[]
        {
            (Num: 1, Btn: Step1Btn, Dot: Step1Dot, NumText: Step1Num, Title: Step1Title, Completed: CanProceedStep1, Enabled: true),
            (Num: 2, Btn: Step2Btn, Dot: Step2Dot, NumText: Step2Num, Title: Step2Title, Completed: CanProceedStep2, Enabled: CanProceedStep1),
            (Num: 3, Btn: Step3Btn, Dot: Step3Dot, NumText: Step3Num, Title: Step3Title, Completed: CanProceedStep2 && _currentStep > 3, Enabled: CanProceedStep2),
            (Num: 4, Btn: Step4Btn, Dot: Step4Dot, NumText: Step4Num, Title: Step4Title, Completed: false, Enabled: CanProceedStep2),
        };

        foreach (var s in steps)
        {
            var isActive = _currentStep == s.Num;
            s.Btn.IsEnabled = s.Enabled;
            s.Btn.Opacity = s.Enabled ? 1.0 : 0.48;
            s.Btn.Background = isActive ? infoSoft : new SolidColorBrush(Colors.Transparent);

            if (isActive)
            {
                s.Dot.Background = infoBg;
                s.NumText.Foreground = onAccent;
                s.NumText.Text = s.Num.ToString();
                s.Title.Foreground = infoBg;
            }
            else if (s.Completed)
            {
                s.Dot.Background = successBg;
                s.NumText.Foreground = onAccent;
                s.NumText.Text = "✓";
                s.Title.Foreground = primaryText;
            }
            else
            {
                s.Dot.Background = neutralDot;
                s.NumText.Foreground = secondaryText;
                s.NumText.Text = s.Num.ToString();
                s.Title.Foreground = secondaryText;
            }
        }

        StepSep12.Background = CanProceedStep1 ? successBg : hairline;
        StepSep23.Background = CanProceedStep2 ? successBg : hairline;
        StepSep34.Background = (CanProceedStep2 && _currentStep >= 4) ? successBg : hairline;

        PreviousStepButton.Visibility = _currentStep > 1 ? Visibility.Visible : Visibility.Collapsed;
        NextStepButton.Visibility = _currentStep < 4 ? Visibility.Visible : Visibility.Collapsed;
        DockSubmitButton.Visibility = _currentStep == 4 ? Visibility.Visible : Visibility.Collapsed;

        NextStepButton.IsEnabled = _currentStep switch
        {
            1 => CanProceedStep1,
            2 => CanProceedStep2,
            3 => CanProceedStep2,
            _ => false,
        };

        RailSubmitButton.Visibility = _currentStep == 4 ? Visibility.Visible : Visibility.Collapsed;
        var canSubmit = CanProceedStep2 && !WindowBlockerActive && !HoldsBlockerActive;
        DockSubmitButton.IsEnabled = canSubmit;
        RailSubmitButton.IsEnabled = canSubmit;
    }

    // ======================== GUARD BANNERS (matches GuardBanners) ========================

    private void RenderGuardBanners()
    {
        if (_studentContext?.ExistingEnrollment is { } dup)
        {
            DuplicateEnrollmentBar.Message =
                $"{_selectedStudent?.FullName ?? "This student"} already has an active enrollment (#{dup.Id} · {dup.Status}) for {dup.SchoolYear} Sem {dup.Semester}. Edit the existing record instead of creating a duplicate.";
            DuplicateEnrollmentBar.IsOpen = true;
            OpenDuplicateHeaderBtn.Content = $"Open Enrollment #{dup.Id}";
            OpenDuplicateHeaderBtn.Visibility = Visibility.Visible;
        }
        else
        {
            DuplicateEnrollmentBar.IsOpen = false;
            OpenDuplicateHeaderBtn.Visibility = Visibility.Collapsed;
        }

        var period = ActivePeriod;
        if (period is not null && (WindowRequiresOverride || period.IsLate))
        {
            var isBlocking = WindowRequiresOverride;
            var accent = isBlocking ? BrushOf("KoDangerBrush") : BrushOf("KoWarningBrush");
            var soft = isBlocking ? BrushOf("KoDangerSoftBrush") : BrushOf("KoWarningSoftBrush");

            WindowGuardBanner.Background = soft;
            WindowGuardBanner.BorderBrush = accent;
            WindowGuardIcon.Foreground = accent;
            WindowGuardTitle.Foreground = accent;
            WindowGuardTitle.Text = isBlocking
                ? $"Registration window: {period.PhaseLabel}"
                : $"Late registration active ({period.PhaseLabel})";
            WindowGuardBadge.Background = soft;
            WindowGuardBadgeText.Foreground = accent;
            WindowGuardBadgeText.Text = period.PhaseLabel;

            WindowGuardMessage.Text = isBlocking
                ? (string.IsNullOrWhiteSpace(period.Notes) ? "The active enrollment window is closed. Enable administrator window override to continue." : period.Notes)
                : (period.AutoApplyLateFee && period.LateFeeAmount > 0
                    ? $"A late fee ({period.LateFeeLabel ?? "Late Registration Fee"}: {FormatPhp(period.LateFeeAmount)}) will be appended automatically on submit."
                    : (period.Notes ?? "Late enrollment period is active."));

            OverrideWindowCheck.Visibility = isBlocking ? Visibility.Visible : Visibility.Collapsed;
            WindowGuardBanner.Visibility = Visibility.Visible;
        }
        else
        {
            WindowGuardBanner.Visibility = Visibility.Collapsed;
        }

        var holds = BlockingHolds;
        var count = Math.Max(holds.Count, _studentContext?.BlockingHoldsCount ?? 0);
        HoldsListPanel.Children.Clear();
        if (count > 0)
        {
            HoldsGuardTitle.Text = $"{count} active blocking hold{(count == 1 ? "" : "s")}";
            if (holds.Count > 0)
            {
                foreach (var h in holds)
                {
                    var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
                    row.Children.Add(MakePill(
                        string.IsNullOrWhiteSpace(h.OfficeLabel) ? "Registrar" : h.OfficeLabel,
                        BrushOf("CardBackgroundFillColorDefaultBrush"),
                        BrushOf("TextFillColorPrimaryBrush"),
                        fontSize: 10.5,
                        borderBrush: BrushOf("CardStrokeColorDefaultBrush")));
                    row.Children.Add(new TextBlock
                    {
                        Text = string.IsNullOrWhiteSpace(h.Reason) ? h.Title : $"{h.Title} — {h.Reason}",
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                    });
                    HoldsListPanel.Children.Add(row);
                }
            }
            else
            {
                HoldsListPanel.Children.Add(new TextBlock
                {
                    Text = "One or more office clearance holds are currently blocking enrollment.",
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            HoldsOverrideContainer.Visibility = Visibility.Visible;
            OverrideHoldsReasonBox.Visibility = OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            HoldsGuardBanner.Visibility = Visibility.Visible;
        }
        else
        {
            HoldsGuardBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void OverrideToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        OverrideHoldsReasonBox.Visibility = OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _isDirty = true;
        UpdateStepChrome();
        if (_currentStep == 4) RenderPreSubmissionChecklist();
        PersistDraftIfArmed();
    }

    private void OverrideReasonBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        _isDirty = true;
        UpdateStepChrome();
        if (_currentStep == 4) RenderPreSubmissionChecklist();
        PersistDraftIfArmed();
    }

    // ======================== STEP 1: FIND STUDENT & SELECTED STUDENT/TERM ========================

    private void StudentSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        var q = StudentSearchBox.Text?.Trim() ?? string.Empty;
        ClearStudentSearchBtn.Visibility = string.IsNullOrEmpty(q) ? Visibility.Collapsed : Visibility.Visible;

        _studentSearchCts?.Cancel();
        _studentSearchCts = new CancellationTokenSource();
        var token = _studentSearchCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(220, token);
                if (!token.IsCancellationRequested)
                {
                    DispatcherQueue.TryEnqueue(() => _ = SearchStudentsAsync(q));
                }
            }
            catch (TaskCanceledException) { }
        });
    }

    private void ClearStudentSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        StudentSearchBox.Text = string.Empty;
        ClearStudentSearchBtn.Visibility = Visibility.Collapsed;
        _ = SearchStudentsAsync(string.Empty);
    }

    private async void StudentSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || _studentResults.Count == 0) return;

        e.Handled = true;
        var first = _studentResults[0];
        if (_selectedStudent is not null && string.Equals(_selectedStudent.Id, first.Id, StringComparison.OrdinalIgnoreCase) && CanProceedStep1)
        {
            await GoToStepAsync(2);
        }
        else
        {
            await SelectStudentAsync(first);
        }
    }

    private async Task SearchStudentsAsync(string query)
    {
        StudentSearchRing.IsActive = true;
        StudentSearchRing.Visibility = Visibility.Visible;
        try
        {
            var res = await _service.SearchIntakeStudentsAsync(query);
            if (res.IsSuccess && res.Data is { Count: > 0 })
            {
                _studentResults = res.Data;
            }
            else if (string.IsNullOrWhiteSpace(query) && _options?.Students is { Count: > 0 })
            {
                _studentResults = _options.Students;
            }
            else
            {
                _studentResults = res.IsSuccess && res.Data is not null ? res.Data : [];
            }
            RenderStudentResultsList();
        }
        finally
        {
            StudentSearchRing.IsActive = false;
            StudentSearchRing.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderStudentResultsList()
    {
        StudentResultsPanel.Children.Clear();
        StudentShownCountText.Text = $"{_studentResults.Count} shown";

        if (_studentResults.Count == 0)
        {
            var empty = new StackPanel
            {
                Padding = new Thickness(18, 26, 18, 26),
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            empty.Children.Add(new TextBlock { Text = "No matching students found", FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            empty.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(StudentSearchBox.Text)
                    ? "Type a student name or ID number to search."
                    : $"No student records matched \"{StudentSearchBox.Text.Trim()}\".",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            var quickBtn = new Button { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 0) };
            var qSp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            qSp.Children.Add(SemanticIconHelper.CreateIcon("\uE710", SemanticIconTone.Emerald, 11));
            qSp.Children.Add(new TextBlock { Text = "Quick-Create Walk-In Student", FontSize = 12, FontWeight = FontWeights.SemiBold });
            quickBtn.Content = qSp;
            quickBtn.Click += QuickCreateStudent_Click;
            empty.Children.Add(quickBtn);
            StudentResultsPanel.Children.Add(empty);
            return;
        }

        var hairline = BrushOf("KoHairlineBorderBrush");
        var infoBrush = BrushOf("KoInfoBrush");
        var infoSoft = BrushOf("KoInfoSoftBrush");
        var onAccent = BrushOf("TextOnAccentFillColorPrimaryBrush");
        var mutedBg = BrushOf("KoSurfaceSubtleBrush");

        for (int i = 0; i < _studentResults.Count; i++)
        {
            var student = _studentResults[i];
            var isSelected = _selectedStudent is not null &&
                string.Equals(_selectedStudent.Id, student.Id, StringComparison.OrdinalIgnoreCase);

            var rowBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(14, 10, 14, 10),
                CornerRadius = new CornerRadius(0),
                BorderThickness = i < _studentResults.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                BorderBrush = hairline,
                Background = isSelected ? infoSoft : new SolidColorBrush(Colors.Transparent),
            };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var initialsBorder = new Border
            {
                Width = 34,
                Height = 34,
                CornerRadius = new CornerRadius(17),
                Background = isSelected ? infoBrush : mutedBg,
                BorderBrush = isSelected ? infoBrush : BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            initialsBorder.Child = new TextBlock
            {
                Text = GetInitials(student.FullName),
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = isSelected ? onAccent : BrushOf("TextFillColorPrimaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(initialsBorder, 0);
            grid.Children.Add(initialsBorder);

            var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock
            {
                Text = student.FullName,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            if (!string.IsNullOrWhiteSpace(student.StudentId))
            {
                metaRow.Children.Add(new TextBlock
                {
                    Text = student.StudentId,
                    FontSize = 11.5,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            if (!string.IsNullOrWhiteSpace(student.CourseCode))
            {
                metaRow.Children.Add(new TextBlock { Text = "·", FontSize = 11.5, Foreground = BrushOf("TextFillColorTertiaryBrush"), VerticalAlignment = VerticalAlignment.Center });
                metaRow.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, student.CourseCode));
            }
            if (student.AcademicYear > 0)
            {
                metaRow.Children.Add(new TextBlock { Text = "·", FontSize = 11.5, Foreground = BrushOf("TextFillColorTertiaryBrush"), VerticalAlignment = VerticalAlignment.Center });
                metaRow.Children.Add(new TextBlock
                {
                    Text = GetYearLevelLabel(student.AcademicYear),
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            info.Children.Add(metaRow);
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            if (isSelected)
            {
                var selBadge = MakePill("✓ Selected", infoBrush, onAccent, fontSize: 11);
                selBadge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(selBadge, 2);
                grid.Children.Add(selBadge);
            }
            else
            {
                var selText = new TextBlock
                {
                    Text = "Select",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(selText, 2);
                grid.Children.Add(selText);
            }

            rowBtn.Content = grid;
            rowBtn.Click += async (_, _) => await SelectStudentAsync(student);
            rowBtn.DoubleTapped += async (_, _) =>
            {
                await SelectStudentAsync(student);
                if (CanProceedStep1) await GoToStepAsync(2);
            };
            StudentResultsPanel.Children.Add(rowBtn);
        }
    }

    private async Task SelectStudentByIdAsync(string id, string? name, string? studentIdNumber, string? courseId, string? courseCode, int? yearLevel)
    {
        var existing = _studentResults.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        var target = existing ?? new EnrollmentStudentOptionDto(
            Id: id,
            StudentId: studentIdNumber ?? string.Empty,
            FullName: name ?? "Selected Student",
            CourseId: courseId ?? string.Empty,
            CourseCode: courseCode ?? string.Empty,
            AcademicYear: yearLevel ?? 1);
        await SelectStudentAsync(target, overrideYearLevel: yearLevel);
    }

    private async Task SelectStudentAsync(EnrollmentStudentOptionDto student, int? overrideYearLevel = null)
    {
        var changingStudent = _selectedStudent is null || !string.Equals(_selectedStudent.Id, student.Id, StringComparison.OrdinalIgnoreCase);
        _selectedStudent = student;
        DraftRecoveryBar.IsOpen = false;

        if (changingStudent)
        {
            _studentContext = null;
            _selectedSubjects.Clear();
            _loadedSectionsBySubject.Clear();
            _activeConflicts = [];
            _calculatedFees = null;
            _userEditedDownpayment = false;
            _suppressEvents = true;
            OverrideHoldsCheck.IsChecked = false;
            OverrideHoldsReasonBox.Text = string.Empty;
            _suppressEvents = false;
        }

        _suppressEvents = true;
        if (!string.IsNullOrWhiteSpace(student.CourseId))
        {
            SelectComboByTag(CourseComboBox, student.CourseId);
        }
        var year = overrideYearLevel ?? Math.Max(1, student.AcademicYear);
        SelectComboByTag(YearLevelComboBox, year.ToString());
        UpdateIntakeCategoryVisibility();
        _suppressEvents = false;

        RenderStudentResultsList();
        RenderStudentDetailsCard();
        UpdateHeaderTermAndPeriod();

        var ctxTask = LoadStudentContextAsync();
        var catTask = LoadCatalogSubjectsAsync();
        await Task.WhenAll(ctxTask, catTask);

        UpdateHeaderTermAndPeriod();
        ApplyTuitionPermissions();
        RenderStudentDetailsCard();
        RenderGuardBanners();
        UpdateStepChrome();
        RenderSelectedSubjectsViews();
        RenderAssessmentRail();
        PersistDraftIfArmed();
    }

    private async Task LoadStudentContextAsync(bool preserveSelectedCourse = false)
    {
        if (_selectedStudent is null) return;
        var activeSchoolYear = _options?.SchoolYear ?? _session.Context?.SchoolYearString;
        var res = await _service.GetIntakeStudentContextAsync(_selectedStudent.Id, activeSchoolYear, GetSelectedSemester());
        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, res.ErrorMessage ?? "Could not load full student context (holds, scholarship, and prior enrollment checks may be incomplete).");
            return;
        }

        _studentContext = res.Data;
        _suppressEvents = true;
        if (!string.IsNullOrWhiteSpace(_studentContext.FullName))
        {
            _selectedStudent = _selectedStudent with
            {
                FullName = _studentContext.FullName,
                StudentId = string.IsNullOrWhiteSpace(_studentContext.StudentId) ? _selectedStudent.StudentId : _studentContext.StudentId,
                CourseId = string.IsNullOrWhiteSpace(_studentContext.CourseId) ? _selectedStudent.CourseId : _studentContext.CourseId,
                CourseCode = string.IsNullOrWhiteSpace(_studentContext.CourseCode) ? _selectedStudent.CourseCode : _studentContext.CourseCode,
            };
        }
        if (!preserveSelectedCourse && !string.IsNullOrWhiteSpace(_studentContext.CourseId))
        {
            SelectComboByTag(CourseComboBox, _studentContext.CourseId);
        }
        if (_studentContext.Discounts is { Count: > 0 })
        {
            PopulateDiscountPicker(_studentContext.Discounts, GetSelectedDiscountId());
        }
        if (!_isDirty)
        {
            MiscFeeBox.Value = _studentContext.MiscellaneousFee > 0
                ? _studentContext.MiscellaneousFee
                : ActiveBillingConfig.MiscellaneousFeeFallback;
        }
        if (!_userEditedDownpayment)
        {
            DownpaymentBox.Value = _studentContext.DefaultDownpayment > 0
                ? _studentContext.DefaultDownpayment
                : ActiveBillingConfig.DefaultDownpayment;
        }
        _suppressEvents = false;
    }

    private void RenderStudentDetailsCard()
    {
        if (_selectedStudent is null)
        {
            NoStudentEmptyState.Visibility = Visibility.Visible;
            SelectedStudentDetailsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        NoStudentEmptyState.Visibility = Visibility.Collapsed;
        SelectedStudentDetailsPanel.Visibility = Visibility.Visible;

        SelectedStudentAvatar.DisplayName = _selectedStudent.FullName;
        SelectedStudentNameText.Text = _selectedStudent.FullName;

        var idNum = !string.IsNullOrWhiteSpace(_studentContext?.StudentId)
            ? _studentContext.StudentId
            : _selectedStudent.StudentId;
        SelectedStudentIdBadge.Visibility = string.IsNullOrWhiteSpace(idNum) ? Visibility.Collapsed : Visibility.Visible;
        SelectedStudentIdText.Text = idNum;

        var scholarship = _studentContext?.ScholarshipLabel ?? _studentContext?.ScholarshipType;
        var hasScholar = !string.IsNullOrWhiteSpace(scholarship) && !string.Equals(scholarship, "none", StringComparison.OrdinalIgnoreCase);
        SelectedScholarshipBadge.Visibility = hasScholar ? Visibility.Visible : Visibility.Collapsed;
        if (hasScholar) SelectedScholarshipText.Text = scholarship!;

        var courseCode = !string.IsNullOrWhiteSpace(_studentContext?.CourseCode) ? _studentContext.CourseCode : (_selectedStudent.CourseCode ?? GetSelectedCourseCode());
        var courseName = _studentContext?.CourseName ?? _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId())?.Title;
        SelectedStudentProgramText.Text = string.IsNullOrWhiteSpace(courseCode)
            ? "No Program Assigned"
            : (string.IsNullOrWhiteSpace(courseName) ? courseCode : $"{courseCode} · {courseName}");

        if (_studentContext?.ChecklistSummary is { } chk)
        {
            ChecklistProgressPanel.Visibility = Visibility.Visible;
            var pct = Math.Clamp(chk.ProgressPercentage, 0, 100);
            ChecklistPercentText.Text = $"{pct:0}%";
            ChecklistProgressBar.Value = pct;
            ChecklistPassedText.Text = $"{chk.CompletedSubjectsCount} passed";
            if (chk.FailedRetakesCount > 0)
            {
                ChecklistRetakesText.Text = $"{chk.FailedRetakesCount} retake(s)";
                ChecklistRetakesText.Visibility = Visibility.Visible;
            }
            else
            {
                ChecklistRetakesText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            ChecklistProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private async void QuickCreateStudent_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new QuickCreateStudentDialog(_options?.Courses ?? []) { XamlRoot = XamlRoot };
        await dlg.ShowAsync();
        if (dlg.CreatedStudent is { } created)
        {
            ShowFeedback(InfoBarSeverity.Success, $"Registered walk-in student {created.FullName} ({created.StudentId}).");
            await SearchStudentsAsync(created.FullName);
            await SelectStudentAsync(created);
        }
    }

    private async void CourseOrTerm_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        _isDirty = true;
        if (ReferenceEquals(sender, CourseComboBox))
        {
            _selectedSubjects.Clear();
            _loadedSectionsBySubject.Clear();
        }
        else if (ReferenceEquals(sender, SemesterComboBox))
        {
            _loadedSectionsBySubject.Clear();
        }
        UpdateIntakeCategoryVisibility();
        UpdateHeaderTermAndPeriod();
        RenderStudentDetailsCard();

        if (_selectedStudent is not null)
        {
            await LoadCatalogSubjectsAsync();
            await LoadStudentContextAsync(preserveSelectedCourse: ReferenceEquals(sender, CourseComboBox));
            RenderGuardBanners();
            UpdateStepChrome();
        }
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void IntakeCategory_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        _isDirty = true;
        PersistDraftIfArmed();
    }

    private void UpdateIntakeCategoryVisibility()
    {
        IntakeCategoryComboBox.Visibility = GetSelectedYearLevel() == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenDuplicateEnrollmentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_studentContext?.ExistingEnrollment is { } dup)
        {
            Frame?.Navigate(typeof(EnrollmentDetailPage), dup.Id);
        }
    }

    // ======================== STEP 2: SUBJECT CATALOG & DRAFT SUBJECT LOAD ========================

    private async Task LoadCatalogSubjectsAsync()
    {
        var courseId = GetSelectedCourseId();
        var year = GetSelectedYearLevel();
        var sem = GetSelectedSemester();
        CatalogSubtitleText.Text = $"Year {year} · Sem {sem} Curriculum";

        if (string.IsNullOrWhiteSpace(courseId))
        {
            _catalogSubjects = [];
            RenderCatalogFilterPills();
            RenderCatalogSubjects();
            return;
        }

        CatalogLoadingRing.IsActive = true;
        CatalogLoadingRing.Visibility = Visibility.Visible;
        CatalogLoadingSkeleton.Visibility = Visibility.Visible;
        CatalogSubjectsPanel.Visibility = Visibility.Collapsed;
        try
        {
            var res = await _service.GetIntakeSubjectsAsync(
                courseId,
                _selectedStudent?.Id,
                year,
                sem,
                CatalogSearchBox.Text?.Trim(),
                "all");

            _catalogSubjects = res.IsSuccess && res.Data is not null ? res.Data : [];
            await EnsureCourseRatesAsync();

            if (_activeCatalogFilter == "recommended" && !_catalogSubjects.Any(s => s.Recommended) && _catalogSubjects.Count > 0)
            {
                _activeCatalogFilter = "all";
            }

            RenderCatalogFilterPills();
            RenderCatalogSubjects();
        }
        finally
        {
            CatalogLoadingRing.IsActive = false;
            CatalogLoadingRing.Visibility = Visibility.Collapsed;
            CatalogLoadingSkeleton.Visibility = Visibility.Collapsed;
            CatalogSubjectsPanel.Visibility = Visibility.Visible;
        }
    }

    private async Task EnsureCourseRatesAsync()
    {
        var courseId = GetSelectedCourseId();
        if (_options?.Courses is null || string.IsNullOrWhiteSpace(courseId) || !int.TryParse(_selectedStudent?.Id, out var studentRecordId))
            return;

        var course = _options.Courses.FirstOrDefault(c => c.Id == courseId);
        if (course is null || course.LecPerUnit > 0) return;

        var candidates = _catalogSubjects.Select(s => new RateProbeCandidate(
            int.TryParse(s.Id, out var id) ? id : 0,
            s.Code,
            (int)Math.Round(s.Lecture),
            (int)Math.Round(s.Laboratory))).ToList();
        if (candidates.Count == 0) return;

        var (lec, lab) = await _service.ProbeCourseRatesAsync(
            studentRecordId, courseId, candidates, ActiveBillingConfig, _options.SchoolYear, GetSelectedSemester());
        if (lec <= 0 && lab <= 0) return;

        var updatedCourses = _options.Courses
            .Select(c => c.Id == courseId
                ? c with { LecPerUnit = lec > 0 ? lec : c.LecPerUnit, LabPerUnit = lab > 0 ? lab : c.LabPerUnit }
                : c)
            .ToList();
        _options = _options with { Courses = updatedCourses };

        foreach (var item in _selectedSubjects)
        {
            if (item.LecPerUnit <= 0 && lec > 0) item.LecPerUnit = lec;
            if (item.LabPerUnit <= 0 && lab > 0) item.LabPerUnit = lab;
        }
    }

    private void CatalogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        var q = CatalogSearchBox.Text?.Trim() ?? string.Empty;
        ClearCatalogSearchBtn.Visibility = string.IsNullOrEmpty(q) ? Visibility.Collapsed : Visibility.Visible;

        _catalogSearchCts?.Cancel();
        _catalogSearchCts = new CancellationTokenSource();
        var token = _catalogSearchCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(200, token);
                if (!token.IsCancellationRequested)
                {
                    DispatcherQueue.TryEnqueue(() => _ = LoadCatalogSubjectsAsync());
                }
            }
            catch (TaskCanceledException) { }
        });
    }

    private void ClearCatalogSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        CatalogSearchBox.Text = string.Empty;
        ClearCatalogSearchBtn.Visibility = Visibility.Collapsed;
        _ = LoadCatalogSubjectsAsync();
    }

    private void RenderCatalogFilterPills()
    {
        CatalogFilterPillsPanel.Children.Clear();
        var enrolledIds = _selectedSubjects.Select(s => s.SubjectId).ToHashSet();

        int recCount = 0, recPending = 0, hasClassesCount = 0, retakesCount = 0;
        foreach (var s in _catalogSubjects)
        {
            var parsedId = int.TryParse(s.Id, out var sid) ? sid : 0;
            if (s.Recommended)
            {
                recCount++;
                if (parsedId > 0 && !enrolledIds.Contains(parsedId)) recPending++;
            }
            if (s.HasClasses) hasClassesCount++;
            if (s.IsFailedRetake) retakesCount++;
        }

        LoadRecommendedBtnText.Text = $"Load Recommended ({recPending})";
        LoadRecommendedButton.IsEnabled = recPending > 0;

        var tabs = new[]
        {
            ("recommended", "Recommended", recCount),
            ("all", "All", _catalogSubjects.Count),
            ("has_classes", "Has Classes", hasClassesCount),
            ("retakes", "Retakes", retakesCount),
        };

        var infoBg = BrushOf("KoInfoBrush");
        var infoSoft = BrushOf("KoInfoSoftBrush");
        var secondary = BrushOf("TextFillColorSecondaryBrush");
        var mutedBg = BrushOf("KoSurfaceSubtleBrush");

        foreach (var (id, label, count) in tabs)
        {
            var isActive = string.Equals(_activeCatalogFilter, id, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Height = 28,
                Padding = new Thickness(9, 0, 8, 0),
                CornerRadius = new CornerRadius(6),
                Background = isActive ? infoSoft : new SolidColorBrush(Colors.Transparent),
                BorderBrush = isActive ? infoBg : new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(1),
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 11.5,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isActive ? infoBg : secondary,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var countBadge = new Border
            {
                Padding = new Thickness(5, 0, 5, 1),
                CornerRadius = new CornerRadius(4),
                Background = isActive ? infoBg : mutedBg,
                VerticalAlignment = VerticalAlignment.Center,
            };
            countBadge.Child = new TextBlock
            {
                Text = count.ToString(),
                FontSize = 10,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontWeight = FontWeights.SemiBold,
                Foreground = isActive ? BrushOf("TextOnAccentFillColorPrimaryBrush") : secondary,
            };
            sp.Children.Add(countBadge);
            btn.Content = sp;
            var tabId = id;
            btn.Click += (_, _) =>
            {
                _activeCatalogFilter = tabId;
                RenderCatalogFilterPills();
                RenderCatalogSubjects();
            };
            CatalogFilterPillsPanel.Children.Add(btn);
        }
    }

    private void RenderCatalogSubjects()
    {
        CatalogSubjectsPanel.Children.Clear();
        var filtered = _activeCatalogFilter switch
        {
            "recommended" => _catalogSubjects.Where(s => s.Recommended).ToList(),
            "has_classes" => _catalogSubjects.Where(s => s.HasClasses).ToList(),
            "retakes" => _catalogSubjects.Where(s => s.IsFailedRetake).ToList(),
            _ => _catalogSubjects.ToList(),
        };

        if (filtered.Count == 0)
        {
            var empty = new StackPanel
            {
                Padding = new Thickness(18, 26, 18, 26),
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            var tabLabel = _activeCatalogFilter switch
            {
                "recommended" => "Recommended",
                "has_classes" => "Has Classes",
                "retakes" => "Retakes",
                _ => "All",
            };
            empty.Children.Add(new TextBlock
            {
                Text = $"No matching subjects in {tabLabel}",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            empty.Children.Add(new TextBlock
            {
                Text = !string.IsNullOrWhiteSpace(CatalogSearchBox.Text)
                    ? $"No subjects matched \"{CatalogSearchBox.Text.Trim()}\"."
                    : _activeCatalogFilter == "recommended"
                        ? "No recommended subjects for the selected term."
                        : "Try another filter or broaden your search.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            if (_activeCatalogFilter != "all" && _catalogSubjects.Count > 0)
            {
                var viewAll = new Button
                {
                    Content = $"View all ({_catalogSubjects.Count})",
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 4, 0, 0),
                };
                viewAll.Click += (_, _) =>
                {
                    _activeCatalogFilter = "all";
                    RenderCatalogFilterPills();
                    RenderCatalogSubjects();
                };
                empty.Children.Add(viewAll);
            }
            CatalogSubjectsPanel.Children.Add(empty);
            return;
        }

        var enrolledIds = _selectedSubjects.Select(s => s.SubjectId).ToHashSet();
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        var mono = new FontFamily("Cascadia Mono, Consolas");
        var hairline = BrushOf("KoHairlineBorderBrush");
        var successBg = BrushOf("KoSuccessBrush");
        var successSoft = BrushOf("KoSuccessSoftBrush");
        var infoBg = BrushOf("KoInfoBrush");
        var infoSoft = BrushOf("KoInfoSoftBrush");
        var dangerBg = BrushOf("KoDangerBrush");
        var dangerSoft = BrushOf("KoDangerSoftBrush");
        var warnBg = BrushOf("KoWarningBrush");
        var warnSoft = BrushOf("KoWarningSoftBrush");
        var mutedBg = BrushOf("KoSurfaceSubtleBrush");

        for (int i = 0; i < filtered.Count; i++)
        {
            var sub = filtered[i];
            var subId = int.TryParse(sub.Id, out var parsed) ? parsed : 0;
            var isAdded = enrolledIds.Contains(subId);

            var rowBorder = new Border
            {
                Padding = new Thickness(14, 10, 14, 10),
                Background = isAdded ? BrushOf("KoToolbarSurfaceBrush") : new SolidColorBrush(Colors.Transparent),
                BorderBrush = hairline,
                BorderThickness = i < filtered.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
            };

            var grid = new Grid { ColumnSpacing = 12 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };

            var line1 = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            line1.Children.Add(new TextBlock
            {
                Text = sub.Code,
                FontFamily = mono,
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (sub.AcademicYear > 0 || sub.Semester > 0)
            {
                line1.Children.Add(MakePill($"Y{sub.AcademicYear} · S{sub.Semester}", mutedBg, BrushOf("TextFillColorSecondaryBrush"), fontSize: 10, borderBrush: BrushOf("CardStrokeColorDefaultBrush")));
            }
            var lecU = (int)Math.Round(sub.Lecture);
            var labU = (int)Math.Round(sub.Laboratory);
            var totU = lecU + labU > 0 ? lecU + labU : (int)Math.Round(sub.Units);
            line1.Children.Add(new TextBlock
            {
                Text = $"{totU}u ({lecU}L/{labU}Lab)",
                FontSize = 11,
                FontFamily = mono,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            line1.Children.Add(sub.HasClasses
                ? MakePill("Has classes", successSoft, successBg, fontSize: 10)
                : MakePill("No classes", mutedBg, BrushOf("TextFillColorSecondaryBrush"), fontSize: 10));

            var lecRate = sub.LecPerUnit > 0 ? sub.LecPerUnit : (course?.LecPerUnit ?? 0);
            var labRate = sub.LabPerUnit > 0 ? sub.LabPerUnit : (course?.LabPerUnit ?? 0);
            var (estLec, estLab, _) = EnrollmentSubjectDraft.ComputeSubjectFee(sub.Code, lecU, labU, false, false, null, null, lecRate, labRate, ActiveBillingConfig);
            var estPrice = estLec + estLab;
            if (estPrice > 0)
            {
                line1.Children.Add(new TextBlock
                {
                    Text = $"· {FormatPhp(estPrice)}",
                    FontSize = 11,
                    FontFamily = mono,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            left.Children.Add(line1);

            left.Children.Add(new TextBlock
            {
                Text = sub.Title,
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            if (sub.Recommended || sub.AlreadyPassed || sub.IsFailedRetake || !sub.PrerequisiteSatisfied)
            {
                var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 2, 0, 0) };
                if (sub.Recommended) badges.Children.Add(MakePill("Recommended", infoSoft, infoBg, fontSize: 10));
                if (sub.AlreadyPassed) badges.Children.Add(MakePill("Already passed", mutedBg, BrushOf("TextFillColorSecondaryBrush"), fontSize: 10));
                if (sub.IsFailedRetake) badges.Children.Add(MakePill("Retake", dangerSoft, dangerBg, fontSize: 10));
                if (!sub.PrerequisiteSatisfied)
                {
                    var prereqText = string.IsNullOrWhiteSpace(sub.MissingPrerequisite) ? "Missing prereq: Required" : $"Missing prereq: {sub.MissingPrerequisite}";
                    badges.Children.Add(MakePill(prereqText, warnSoft, warnBg, fontSize: 10, borderBrush: warnBg));
                }
                left.Children.Add(badges);
            }

            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var captured = sub;
            var actionBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(6),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !isAdded,
            };
            if (isAdded)
            {
                actionBtn.Background = successSoft;
                actionBtn.BorderBrush = successBg;
                actionBtn.BorderThickness = new Thickness(1);
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                sp.Children.Add(new FontIcon { Glyph = "\uE73E", FontSize = 10.5, Foreground = successBg });
                sp.Children.Add(new TextBlock { Text = "Added", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = successBg });
                actionBtn.Content = sp;
            }
            else
            {
                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                sp.Children.Add(SemanticIconHelper.CreateIcon("\uE710", SemanticIconTone.Emerald, 10.5));
                sp.Children.Add(new TextBlock { Text = "Add", FontSize = 11.5, FontWeight = FontWeights.SemiBold });
                actionBtn.Content = sp;
                actionBtn.Click += async (_, _) => await AddSubjectToLoadAsync(captured);
            }
            Grid.SetColumn(actionBtn, 1);
            grid.Children.Add(actionBtn);

            rowBorder.Child = grid;
            CatalogSubjectsPanel.Children.Add(rowBorder);
        }
    }

    private async void LoadRecommendedButton_Click(object sender, RoutedEventArgs e)
    {
        var enrolledIds = _selectedSubjects.Select(s => s.SubjectId).ToHashSet();
        var pending = _catalogSubjects.Where(s => s.Recommended && int.TryParse(s.Id, out var id) && !enrolledIds.Contains(id)).ToList();
        if (pending.Count == 0)
        {
            ShowFeedback(InfoBarSeverity.Informational, "All recommended curriculum subjects for this term are already loaded.");
            return;
        }

        foreach (var sub in pending)
        {
            await AddSubjectToLoadAsync(sub, batchMode: true);
        }

        _isDirty = true;
        RenderCatalogFilterPills();
        RenderCatalogSubjects();
        RenderSelectedSubjectsViews();
        UpdateStepChrome();
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
        ShowFeedback(InfoBarSeverity.Success, $"Added {pending.Count} recommended curriculum subject(s).");
    }

    private async Task AddSubjectToLoadAsync(IntakeSubjectDto sub, bool batchMode = false)
    {
        if (!int.TryParse(sub.Id, out var sid) || sid <= 0) return;
        if (_selectedSubjects.Any(s => s.SubjectId == sid)) return;

        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        var draft = EnrollmentSubjectDraft.FromIntakeSubject(sub, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0);
        RefreshSubjectLocalFee(draft);
        _selectedSubjects.Add(draft);
        _isDirty = true;

        if (!batchMode)
        {
            RenderCatalogFilterPills();
            RenderCatalogSubjects();
            RenderSelectedSubjectsViews();
            UpdateStepChrome();
            ScheduleFeeRecalc();
            PersistDraftIfArmed();
        }

        _ = LoadSectionsForSubjectAsync(draft);
    }

    private void RemoveSubjectFromLoad(int subjectId)
    {
        var existing = _selectedSubjects.FirstOrDefault(s => s.SubjectId == subjectId);
        if (existing is null) return;

        _selectedSubjects.Remove(existing);
        _isDirty = true;
        RenderCatalogFilterPills();
        RenderCatalogSubjects();
        RenderSelectedSubjectsViews();
        if (_currentStep == 3) RenderStep3SectionRowsAndTimetable();
        if (_currentStep == 4) RenderPreSubmissionChecklist();
        UpdateStepChrome();
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void RefreshSubjectLocalFee(EnrollmentSubjectDraft item)
    {
        var (lf, labf, mf) = EnrollmentSubjectDraft.ComputeSubjectFee(
            item.Code,
            item.EnrolledLectureUnits,
            item.EnrolledLaboratoryUnits,
            item.IsModular,
            item.ExcludeFromTuition,
            item.LectureFeeOverride,
            item.LaboratoryFeeOverride,
            item.LecPerUnit,
            item.LabPerUnit,
            ActiveBillingConfig);
        item.ComputedLectureFee = lf;
        item.ComputedLaboratoryFee = labf;
        item.ComputedModularFee = mf;
    }

    private void RenderSelectedSubjectsViews()
    {
        foreach (var s in _selectedSubjects) RefreshSubjectLocalFee(s);

        var unitCap = _studentContext?.RecommendedUnitCap ?? 24;
        var totalLec = _selectedSubjects.Sum(s => s.EnrolledLectureUnits);
        var totalLab = _selectedSubjects.Sum(s => s.EnrolledLaboratoryUnits);
        var totalUnits = totalLec + totalLab;
        var isOverload = totalUnits > unitCap;
        var tuitionSum = _selectedSubjects.Sum(s => s.ComputedTotalFee);

        DraftLoadTitleText.Text = $"Draft Subject Load ({_selectedSubjects.Count})";
        DraftLoadSubtitleText.Text = $"{totalUnits} / {unitCap} units · {totalLec}L / {totalLab}Lab";
        DraftOverloadBadge.Visibility = isOverload ? Visibility.Visible : Visibility.Collapsed;
        DraftLoadTuitionBadge.Text = $"{FormatPhp(tuitionSum)} tuition";

        Step2SelectedSubjectsPanel.Children.Clear();
        if (_selectedSubjects.Count == 0)
        {
            var empty = new StackPanel
            {
                Padding = new Thickness(18, 28, 18, 28),
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            empty.Children.Add(new FontIcon { Glyph = "\uE82D", FontSize = 20, Foreground = BrushOf("TextFillColorTertiaryBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            empty.Children.Add(new TextBlock { Text = "No subjects added yet", FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            empty.Children.Add(new TextBlock
            {
                Text = "Click Load Recommended above or add individual subjects from the catalog.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            Step2SelectedSubjectsPanel.Children.Add(empty);
            RenderAssessmentRail();
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var hairline = BrushOf("KoHairlineBorderBrush");
        var warnBg = BrushOf("KoWarningBrush");
        var warnSoft = BrushOf("KoWarningSoftBrush");
        var dangerBg = BrushOf("KoDangerBrush");
        var dangerSoft = BrushOf("KoDangerSoftBrush");
        var mutedBg = BrushOf("KoSurfaceSubtleBrush");

        for (int i = 0; i < _selectedSubjects.Count; i++)
        {
            var item = _selectedSubjects[i];
            var row = new Border
            {
                Padding = new Thickness(14, 10, 14, 10),
                BorderBrush = hairline,
                BorderThickness = i < _selectedSubjects.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
            };

            var grid = new Grid { ColumnSpacing = 10 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var topLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            topLine.Children.Add(new TextBlock
            {
                Text = item.Code,
                FontFamily = mono,
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            topLine.Children.Add(new TextBlock
            {
                Text = $"{item.TotalEnrolledUnits}u ({item.EnrolledLectureUnits}L/{item.EnrolledLaboratoryUnits}Lab)",
                FontFamily = mono,
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (item.IsFailedRetake) topLine.Children.Add(MakePill("Retake", dangerSoft, dangerBg, fontSize: 10));
            if (item.AlreadyPassed) topLine.Children.Add(MakePill("Passed", mutedBg, BrushOf("TextFillColorSecondaryBrush"), fontSize: 10));
            if (!item.PrerequisiteSatisfied) topLine.Children.Add(MakePill("Missing prereq", warnSoft, warnBg, fontSize: 10, borderBrush: warnBg));
            left.Children.Add(topLine);

            left.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(BuildUnitsChipButton(item));
            right.Children.Add(BuildModularChipButton(item));
            right.Children.Add(BuildExcludeChipButton(item));

            var feeText = new TextBlock
            {
                Text = item.ExcludeFromTuition ? "Excluded" : FormatPhp(item.ComputedTotalFee),
                FontFamily = mono,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.ExcludeFromTuition ? BrushOf("TextFillColorSecondaryBrush") : BrushOf("TextFillColorPrimaryBrush"),
                MinWidth = 76,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            right.Children.Add(feeText);

            var capturedId = item.SubjectId;
            var delBtn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = SemanticIconHelper.CreateIcon("\uE74D", SemanticIconTone.Rose, 12.5),
            };
            ToolTipService.SetToolTip(delBtn, $"Remove {item.Code}");
            delBtn.Click += (_, _) => RemoveSubjectFromLoad(capturedId);
            right.Children.Add(delBtn);

            Grid.SetColumn(right, 1);
            grid.Children.Add(right);

            row.Child = grid;
            Step2SelectedSubjectsPanel.Children.Add(row);
        }

        RenderAssessmentRail();
    }

    // ======================== STEP 3: SECTIONS & WEEKLY SCHEDULE MATRIX ========================

    private async Task EnsureAllSelectedSectionsLoadedAsync()
    {
        var tasks = _selectedSubjects
            .Where(s => !_loadedSectionsBySubject.ContainsKey(s.SubjectId))
            .Select(LoadSectionsForSubjectAsync)
            .ToList();
        if (tasks.Count > 0) await Task.WhenAll(tasks);
    }

    private async Task LoadSectionsForSubjectAsync(EnrollmentSubjectDraft draft)
    {
        var courseId = GetSelectedCourseId();
        if (string.IsNullOrWhiteSpace(courseId)) return;

        var activeSchoolYear = _options?.SchoolYear ?? _session.Context?.SchoolYearString;
        var res = await _service.GetIntakeSubjectSectionsAsync(draft.SubjectId.ToString(), courseId, activeSchoolYear, GetSelectedSemester());
        if (!res.IsSuccess || res.Data is null)
        {
            _feedback.ShowWarning("Sections Unavailable", res.ErrorMessage ?? $"Could not load class sections for {draft.Code}.");
            return;
        }

        _loadedSectionsBySubject[draft.SubjectId] = res.Data;

        // Re-hydrate section metadata and schedule slots (critical after DPAPI draft restore)
        if (draft.ClassId.HasValue)
        {
            var matched = res.Data.FirstOrDefault(sec => int.TryParse(sec.Id, out var sid) && sid == draft.ClassId.Value);
            if (matched is not null)
            {
                draft.SectionLabel = matched.Section;
                draft.Instructor = matched.Faculty;
                draft.ScheduleSummary = matched.Schedule;
                draft.Schedules = matched.Schedules ?? [];
            }
        }

        if (_currentStep == 3)
        {
            RenderStep3SectionRowsAndTimetable();
        }
    }

    private List<TimetableSubjectInput> BuildTimetableInputs(int? excludeSubjectId = null)
    {
        var list = new List<TimetableSubjectInput>();
        for (int i = 0; i < _selectedSubjects.Count; i++)
        {
            var s = _selectedSubjects[i];
            if (excludeSubjectId.HasValue && s.SubjectId == excludeSubjectId.Value) continue;
            list.Add(new TimetableSubjectInput(s.SubjectId.ToString(), s.Code, s.Title, s.SectionLabel, s.Instructor, s.Schedules, i, s.ClassId.HasValue));
        }
        return list;
    }

    private void RenderStep3SectionRowsAndTimetable()
    {
        foreach (var s in _selectedSubjects) RefreshSubjectLocalFee(s);

        var ttInputs = BuildTimetableInputs();
        _activeConflicts = Step3Timetable.SetSubjects(ttInputs);
        Step3Timetable.SetHighlightedSubject(_highlightedSubjectId?.ToString());

        var conflictMap = new Dictionary<int, List<string>>();
        foreach (var c in _activeConflicts)
        {
            if (int.TryParse(c.SubjectAKey, out var aId))
            {
                if (!conflictMap.TryGetValue(aId, out var listA)) conflictMap[aId] = listA = [];
                listA.Add($"Clashes with {c.SubjectBCode} ({c.OverlapWindow})");
            }
            if (int.TryParse(c.SubjectBKey, out var bId))
            {
                if (!conflictMap.TryGetValue(bId, out var listB)) conflictMap[bId] = listB = [];
                listB.Add($"Clashes with {c.SubjectACode} ({c.OverlapWindow})");
            }
        }

        var assignedCount = _selectedSubjects.Count(s => s.ClassId.HasValue);
        var fullCount = _selectedSubjects.Count(s =>
            s.ClassId.HasValue &&
            _loadedSectionsBySubject.TryGetValue(s.SubjectId, out var list) &&
            list.FirstOrDefault(x => int.TryParse(x.Id, out var cid) && cid == s.ClassId.Value)?.IsFull == true);

        SectionAssignSubtitleText.Text = $"{assignedCount} of {_selectedSubjects.Count} subject(s) assigned · hover a row to highlight on timetable";
        TimetableSubtitleText.Text = $"{assignedCount} of {_selectedSubjects.Count} subject(s) plotted · Mon–Sat, 7 AM–9 PM";

        Step3FullSectionsBadge.Visibility = fullCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (fullCount > 0) Step3FullSectionsText.Text = $"{fullCount} full section{(fullCount == 1 ? "" : "s")}";

        UpdateClashBadge(Step3ClashBadge, Step3ClashText, _activeConflicts.Count);
        UpdateClashBadge(TimetableClashBadge, TimetableClashText, _activeConflicts.Count);
        UpdateClashBadge(DockClashBadge, DockClashText, _activeConflicts.Count);

        RenderQuickBlocksStrip();

        Step3SectionRowsPanel.Children.Clear();
        _sectionButtons.Clear();

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var hairline = BrushOf("KoHairlineBorderBrush");
        var dangerBg = BrushOf("KoDangerBrush");
        var dangerSoft = BrushOf("KoDangerSoftBrush");
        var warnBg = BrushOf("KoWarningBrush");
        var warnSoft = BrushOf("KoWarningSoftBrush");
        var infoSoft = BrushOf("KoInfoSoftBrush");
        var mutedBg = BrushOf("KoSurfaceSubtleBrush");

        for (int i = 0; i < _selectedSubjects.Count; i++)
        {
            var item = _selectedSubjects[i];
            var hasConflict = conflictMap.TryGetValue(item.SubjectId, out var conflictDetails);
            var isHighlighted = _highlightedSubjectId == item.SubjectId;

            var rowBorder = new Border
            {
                Padding = new Thickness(14, 11, 14, 11),
                BorderBrush = hairline,
                BorderThickness = i < _selectedSubjects.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                Background = hasConflict
                    ? dangerSoft
                    : isHighlighted
                        ? infoSoft
                        : new SolidColorBrush(Colors.Transparent),
            };

            var capturedId = item.SubjectId;
            rowBorder.PointerEntered += (_, _) =>
            {
                _highlightedSubjectId = capturedId;
                Step3Timetable.SetHighlightedSubject(capturedId.ToString());
            };
            rowBorder.PointerExited += (_, _) =>
            {
                if (_highlightedSubjectId == capturedId)
                {
                    _highlightedSubjectId = null;
                    Step3Timetable.SetHighlightedSubject(null);
                }
            };

            var stack = new StackPanel { Spacing = 8 };

            var topGrid = new Grid { ColumnSpacing = 10 };
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var idStack = new StackPanel { Spacing = 2 };
            var codeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            codeRow.Children.Add(new TextBlock
            {
                Text = item.Code,
                FontFamily = mono,
                FontSize = 12.5,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (hasConflict) codeRow.Children.Add(MakePill("⚠ Time clash", dangerSoft, dangerBg, fontSize: 10, borderBrush: dangerBg));
            if (item.IsFailedRetake) codeRow.Children.Add(MakePill("Retake", dangerSoft, dangerBg, fontSize: 10));
            if (item.AlreadyPassed) codeRow.Children.Add(MakePill("Passed", mutedBg, BrushOf("TextFillColorSecondaryBrush"), fontSize: 10));
            if (!item.PrerequisiteSatisfied) codeRow.Children.Add(MakePill($"Prereq: {item.MissingPrerequisite}", warnSoft, warnBg, fontSize: 10, borderBrush: warnBg));
            codeRow.Children.Add(new TextBlock
            {
                Text = $"{item.EnrolledLectureUnits}L / {item.EnrolledLaboratoryUnits}Lab · {item.TotalEnrolledUnits}u",
                FontFamily = mono,
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            idStack.Children.Add(codeRow);

            idStack.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            if (hasConflict && conflictDetails is { Count: > 0 })
            {
                idStack.Children.Add(new TextBlock
                {
                    Text = $"⏱ {string.Join(" · ", conflictDetails)}",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = dangerBg,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            Grid.SetColumn(idStack, 0);
            topGrid.Children.Add(idStack);

            var feeAndDel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
            feeAndDel.Children.Add(new TextBlock
            {
                Text = item.ExcludeFromTuition ? "Excluded" : FormatPhp(item.ComputedTotalFee),
                FontFamily = mono,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.ExcludeFromTuition ? BrushOf("TextFillColorSecondaryBrush") : BrushOf("TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            var delBtn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = SemanticIconHelper.CreateIcon("\uE74D", SemanticIconTone.Rose, 12.5),
            };
            ToolTipService.SetToolTip(delBtn, $"Remove {item.Code}");
            delBtn.Click += (_, _) => RemoveSubjectFromLoad(capturedId);
            feeAndDel.Children.Add(delBtn);
            Grid.SetColumn(feeAndDel, 1);
            topGrid.Children.Add(feeAndDel);

            stack.Children.Add(topGrid);

            var ctrlGrid = new Grid { ColumnSpacing = 8 };
            ctrlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ctrlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var secPicker = BuildInlineSectionPickerButton(item, hasConflict);
            _sectionButtons[item.SubjectId] = secPicker;
            Grid.SetColumn(secPicker, 0);
            ctrlGrid.Children.Add(secPicker);

            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            chips.Children.Add(BuildUnitsChipButton(item));
            chips.Children.Add(BuildModularChipButton(item));
            chips.Children.Add(BuildExcludeChipButton(item));
            Grid.SetColumn(chips, 1);
            ctrlGrid.Children.Add(chips);

            stack.Children.Add(ctrlGrid);
            rowBorder.Child = stack;
            Step3SectionRowsPanel.Children.Add(rowBorder);
        }

        RenderAssessmentRail();
    }

    private Button BuildInlineSectionPickerButton(EnrollmentSubjectDraft item, bool hasConflict)
    {
        var sectionsLoaded = _loadedSectionsBySubject.TryGetValue(item.SubjectId, out var sections);
        sections ??= [];
        var selectedSec = item.ClassId.HasValue
            ? sections.FirstOrDefault(s => int.TryParse(s.Id, out var cid) && cid == item.ClassId.Value)
            : null;

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = hasConflict
                ? BrushOf("KoDangerBrush")
                : selectedSec is not null
                    ? (selectedSec.IsFull ? BrushOf("KoWarningBrush") : BrushOf("CardStrokeColorDefaultBrush"))
                    : BrushOf("CardStrokeColorDefaultBrush"),
        };

        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var contentStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        if (!sectionsLoaded)
        {
            contentStack.Children.Add(new TextBlock { Text = "Loading sections...", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
        }
        else if (sections.Count == 0)
        {
            contentStack.Children.Add(new TextBlock { Text = "No sections for term", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            btn.IsEnabled = false;
        }
        else if (selectedSec is not null)
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = selectedSec.Section,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            contentStack.Children.Add(MakePill(
                selectedSec.IsFull ? "FULL" : $"{selectedSec.EnrolledCount}/{selectedSec.MaxSlots}",
                selectedSec.IsFull ? BrushOf("KoDangerSoftBrush") : BrushOf("KoSurfaceSubtleBrush"),
                selectedSec.IsFull ? BrushOf("KoDangerBrush") : BrushOf("TextFillColorSecondaryBrush"),
                fontSize: 10));
            if (!string.IsNullOrWhiteSpace(selectedSec.Schedule))
            {
                contentStack.Children.Add(new TextBlock
                {
                    Text = selectedSec.Schedule,
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
        }
        else
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = "Unassigned — click to pick section",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        Grid.SetColumn(contentStack, 0);
        g.Children.Add(contentStack);

        var chevron = new FontIcon
        {
            Glyph = "\uE70D",
            FontSize = 10,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(chevron, 1);
        g.Children.Add(chevron);

        btn.Content = g;
        btn.Click += (_, _) => OpenSectionPickerFlyout(btn, item);
        return btn;
    }

    private void OpenSectionPickerFlyout(FrameworkElement anchor, EnrollmentSubjectDraft item)
    {
        if (!_loadedSectionsBySubject.TryGetValue(item.SubjectId, out var sections) || sections.Count == 0) return;

        var others = BuildTimetableInputs(excludeSubjectId: item.SubjectId);
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var panel = new StackPanel { Spacing = 4, MinWidth = 340, MaxWidth = 420 };

        panel.Children.Add(new TextBlock
        {
            Text = $"Select Section — {item.Code}",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(4, 0, 4, 4),
        });

        var unassignBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = "Unassigned",
            FontSize = 12,
            Background = !item.ClassId.HasValue ? BrushOf("KoInfoSoftBrush") : new SolidColorBrush(Colors.Transparent),
        };
        unassignBtn.Click += (_, _) =>
        {
            ApplySection(item, null);
            _isDirty = true;
            flyout.Hide();
            RenderStep3SectionRowsAndTimetable();
            PersistDraftIfArmed();
        };
        panel.Children.Add(unassignBtn);

        var scroll = new ScrollViewer { MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var list = new StackPanel { Spacing = 4 };

        foreach (var sec in sections)
        {
            var isCurrent = item.ClassId.HasValue && int.TryParse(sec.Id, out var cid) && cid == item.ClassId.Value;
            var clashReasons = ScheduleConflictEngine.FindCandidateSectionConflicts(item.SubjectId.ToString(), sec, others);
            var hasClash = clashReasons.Count > 0;

            var optBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = isCurrent ? BrushOf("KoInfoSoftBrush") : BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = isCurrent ? BrushOf("KoInfoBrush") : (hasClash ? BrushOf("KoDangerBrush") : BrushOf("CardStrokeColorDefaultBrush")),
                BorderThickness = new Thickness(1),
            };

            var optStack = new StackPanel { Spacing = 3 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(new TextBlock { Text = sec.Section, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(MakePill(
                sec.IsFull ? "FULL" : $"{sec.EnrolledCount}/{sec.MaxSlots}",
                sec.IsFull ? BrushOf("KoDangerSoftBrush") : BrushOf("KoSurfaceSubtleBrush"),
                sec.IsFull ? BrushOf("KoDangerBrush") : BrushOf("TextFillColorSecondaryBrush"),
                fontSize: 10));
            if (hasClash)
            {
                head.Children.Add(MakePill("⚠ Clash", BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush"), fontSize: 10));
            }
            optStack.Children.Add(head);

            var schedLine = string.IsNullOrWhiteSpace(sec.Schedule) ? "TBA" : sec.Schedule;
            if (!string.IsNullOrWhiteSpace(sec.Faculty)) schedLine += $" · {sec.Faculty}";
            optStack.Children.Add(new TextBlock
            {
                Text = schedLine,
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });

            if (hasClash)
            {
                optStack.Children.Add(new TextBlock
                {
                    Text = $"Overlaps {string.Join(", ", clashReasons)}",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoDangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            var captured = sec;
            optBtn.Content = optStack;
            optBtn.Click += (_, _) =>
            {
                ApplySection(item, captured);
                _isDirty = true;
                flyout.Hide();
                RenderStep3SectionRowsAndTimetable();
                PersistDraftIfArmed();
            };
            list.Children.Add(optBtn);
        }

        scroll.Content = list;
        panel.Children.Add(scroll);
        flyout.Content = panel;
        flyout.ShowAt(anchor);
    }

    private static void ApplySection(EnrollmentSubjectDraft sub, IntakeSectionDto? sec)
    {
        if (sec is null)
        {
            sub.ClassId = null;
            sub.SectionLabel = "Unassigned";
            sub.Instructor = "TBA";
            sub.ScheduleSummary = "TBA";
            sub.Schedules = [];
            return;
        }
        sub.ClassId = int.TryParse(sec.Id, out var cid) ? cid : null;
        sub.SectionLabel = sec.Section;
        sub.Instructor = string.IsNullOrWhiteSpace(sec.Faculty) ? "TBA" : sec.Faculty;
        sub.ScheduleSummary = string.IsNullOrWhiteSpace(sec.Schedule) ? "TBA" : sec.Schedule;
        sub.Schedules = sec.Schedules is not null ? new List<ScheduleSlotDto>(sec.Schedules) : [];
    }

    private void RenderQuickBlocksStrip()
    {
        QuickBlocksPanel.Children.Clear();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in _selectedSubjects)
        {
            if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs)) continue;
            foreach (var name in secs.Select(s => s.Section).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                counts[name] = counts.GetValueOrDefault(name) + 1;
            }
        }

        var blocks = counts.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).Take(8).ToList();
        QuickBlocksStrip.Visibility = blocks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (blockName, matchCount) in blocks)
        {
            var captured = blockName;
            var btn = new Button
            {
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoInfoSoftBrush"),
                BorderBrush = BrushOf("KoInfoBrush"),
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = $"{blockName} ({matchCount})",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoInfoBrush"),
                },
            };
            btn.Click += (_, _) => ApplyQuickBlock(captured);
            QuickBlocksPanel.Children.Add(btn);
        }
    }

    private void ApplyQuickBlock(string blockName)
    {
        int applied = 0;
        foreach (var sub in _selectedSubjects)
        {
            if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs)) continue;
            var match = secs.FirstOrDefault(s => string.Equals(s.Section, blockName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                ApplySection(sub, match);
                applied++;
            }
        }
        _isDirty = true;
        RenderStep3SectionRowsAndTimetable();
        PersistDraftIfArmed();
        ShowFeedback(InfoBarSeverity.Success, $"Applied block section {blockName} to {applied} subject(s).");
    }

    private async void AutoAssignSectionsButton_Click(object sender, RoutedEventArgs e)
    {
        await EnsureAllSelectedSectionsLoadedAsync();
        int assigned = 0;
        foreach (var sub in _selectedSubjects)
        {
            if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs) || secs.Count == 0) continue;
            var others = BuildTimetableInputs(excludeSubjectId: sub.SubjectId);
            var best = secs.Where(s => !s.IsFull).FirstOrDefault(s => ScheduleConflictEngine.FindCandidateSectionConflicts(sub.SubjectId.ToString(), s, others).Count == 0)
                ?? secs.FirstOrDefault(s => !s.IsFull)
                ?? secs.First();
            ApplySection(sub, best);
            assigned++;
        }
        _isDirty = true;
        RenderStep3SectionRowsAndTimetable();
        PersistDraftIfArmed();
        ShowFeedback(InfoBarSeverity.Success, $"Auto-assigned conflict-free sections for {assigned} subject(s).");
    }

    private void OnTimetableSubjectClicked(string subjectKey)
    {
        if (!int.TryParse(subjectKey, out var sid)) return;
        var item = _selectedSubjects.FirstOrDefault(s => s.SubjectId == sid);
        if (item is not null && _sectionButtons.TryGetValue(sid, out var anchor))
        {
            OpenSectionPickerFlyout(anchor, item);
        }
    }

    private void OnTimetableSubjectHovered(string? subjectKey)
    {
        _highlightedSubjectId = int.TryParse(subjectKey, out var sid) ? sid : null;
    }

    // ======================== SHARED SUBJECT CHIPS (Units / Mod / Excl) ========================

    private Button BuildUnitsChipButton(EnrollmentSubjectDraft item)
    {
        var isCustom = item.HasCustomUnits || item.HasFeeOverride;
        var warnBg = BrushOf("KoWarningBrush");
        var warnSoft = BrushOf("KoWarningSoftBrush");

        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(5),
            Background = isCustom ? warnSoft : BrushOf("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = isCustom ? warnBg : BrushOf("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Content = new TextBlock
            {
                Text = item.HasCustomUnits ? item.UnitModeBadgeText : $"{item.TotalEnrolledUnits}u",
                FontSize = 11,
                FontWeight = isCustom ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isCustom ? warnBg : BrushOf("TextFillColorSecondaryBrush"),
            },
        };
        ToolTipService.SetToolTip(btn, "Configure Lecture/Laboratory units (Full, Lec Only, Lab Only, or Custom)");
        btn.Click += async (_, _) => await OpenUnitEditorAsync(item);
        return btn;
    }

    private Button BuildModularChipButton(EnrollmentSubjectDraft item)
    {
        var infoBg = BrushOf("KoInfoBrush");
        var infoSoft = BrushOf("KoInfoSoftBrush");
        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(5),
            Background = item.IsModular ? infoSoft : BrushOf("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = item.IsModular ? infoBg : BrushOf("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Content = new TextBlock
            {
                Text = "Mod",
                FontSize = 11,
                FontWeight = item.IsModular ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = item.IsModular ? infoBg : BrushOf("TextFillColorSecondaryBrush"),
            },
        };
        ToolTipService.SetToolTip(btn, item.IsModular
            ? "Modular delivery enabled — click to disable"
            : $"Enable modular delivery (+{FormatPhp(ActiveBillingConfig.ModularFee)}, not discounted)");
        btn.Click += (_, _) =>
        {
            item.IsModular = !item.IsModular;
            _isDirty = true;
            RenderSelectedSubjectsViews();
            if (_currentStep == 3) RenderStep3SectionRowsAndTimetable();
            ScheduleFeeRecalc();
            PersistDraftIfArmed();
        };
        return btn;
    }

    private Button BuildExcludeChipButton(EnrollmentSubjectDraft item)
    {
        var warnBg = BrushOf("KoWarningBrush");
        var warnSoft = BrushOf("KoWarningSoftBrush");
        var btn = new Button
        {
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            CornerRadius = new CornerRadius(5),
            IsEnabled = CanManageTuitionFees,
            Background = item.ExcludeFromTuition ? warnSoft : BrushOf("CardBackgroundFillColorDefaultBrush"),
            BorderBrush = item.ExcludeFromTuition ? warnBg : BrushOf("CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(1),
            Content = new TextBlock
            {
                Text = "Excl",
                FontSize = 11,
                FontWeight = item.ExcludeFromTuition ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = item.ExcludeFromTuition ? warnBg : BrushOf("TextFillColorSecondaryBrush"),
            },
        };
        ToolTipService.SetToolTip(btn, item.ExcludeFromTuition
            ? "Excluded from tuition — click to include"
            : "Exclude this subject from tuition calculation");
        btn.Click += (_, _) =>
        {
            item.ExcludeFromTuition = !item.ExcludeFromTuition;
            _isDirty = true;
            RenderSelectedSubjectsViews();
            if (_currentStep == 3) RenderStep3SectionRowsAndTimetable();
            ScheduleFeeRecalc();
            PersistDraftIfArmed();
        };
        return btn;
    }

    private async Task OpenUnitEditorAsync(EnrollmentSubjectDraft item)
    {
        await EnsureCourseRatesAsync();
        var dlg = new SubjectUnitEditorDialog(item, ActiveBillingConfig, CanManageTuitionFees) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            item.EnrolledLectureUnits = dlg.ResultLectureUnits;
            item.EnrolledLaboratoryUnits = dlg.ResultLaboratoryUnits;
            item.IsModular = dlg.ResultIsModular;
            item.ExcludeFromTuition = dlg.ResultExcludeFromTuition;
            item.LectureFeeOverride = dlg.ResultLectureFeeOverride;
            item.LaboratoryFeeOverride = dlg.ResultLaboratoryFeeOverride;
            _isDirty = true;
            RenderSelectedSubjectsViews();
            if (_currentStep == 3) RenderStep3SectionRowsAndTimetable();
            ScheduleFeeRecalc();
            PersistDraftIfArmed();
        }
    }

    // ======================== STEP 4: ADDITIONAL FEES & PRE-SUBMISSION CHECKLIST ========================

    private void AddFeeRowBtn_Click(object sender, RoutedEventArgs e)
    {
        _additionalFees.Add(new EditableAdditionalFeeItem { FeeName = string.Empty, Amount = 0 });
        _isDirty = true;
        RenderAdditionalFees();
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void RenderAdditionalFees()
    {
        AdditionalFeesListPanel.Children.Clear();
        AdditionalFeesEmptyState.Visibility = _additionalFees.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < _additionalFees.Count; i++)
        {
            var fee = _additionalFees[i];
            var idx = i;

            var grid = new Grid { ColumnSpacing = 8 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameBox = new TextBox
            {
                Text = fee.FeeName,
                PlaceholderText = "Fee description (e.g. Laboratory Kit)",
                FontSize = 12,
                IsEnabled = CanManageTuitionFees,
            };
            nameBox.TextChanged += (_, _) =>
            {
                fee.FeeName = nameBox.Text;
                _isDirty = true;
                PersistDraftIfArmed();
            };
            Grid.SetColumn(nameBox, 0);
            grid.Children.Add(nameBox);

            var amtBox = new NumberBox
            {
                Value = fee.Amount,
                Minimum = 0,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
                PlaceholderText = "0.00",
                FontSize = 12,
                IsEnabled = CanManageTuitionFees,
            };
            amtBox.ValueChanged += (_, _) =>
            {
                fee.Amount = double.IsNaN(amtBox.Value) ? 0 : Math.Max(0, amtBox.Value);
                _isDirty = true;
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };
            Grid.SetColumn(amtBox, 1);
            grid.Children.Add(amtBox);

            var sepCheck = new CheckBox
            {
                Content = "Separate",
                IsChecked = fee.IsSeparateTransaction,
                FontSize = 11.5,
                MinWidth = 0,
                IsEnabled = CanManageTuitionFees,
                VerticalAlignment = VerticalAlignment.Center,
            };
            sepCheck.Checked += (_, _) => { fee.IsSeparateTransaction = true; _isDirty = true; PersistDraftIfArmed(); };
            sepCheck.Unchecked += (_, _) => { fee.IsSeparateTransaction = false; _isDirty = true; PersistDraftIfArmed(); };
            Grid.SetColumn(sepCheck, 2);
            grid.Children.Add(sepCheck);

            var delBtn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                IsEnabled = CanManageTuitionFees,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = SemanticIconHelper.CreateIcon("\uE74D", SemanticIconTone.Rose, 12.5),
            };
            delBtn.Click += (_, _) =>
            {
                _additionalFees.RemoveAt(idx);
                _isDirty = true;
                RenderAdditionalFees();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };
            Grid.SetColumn(delBtn, 3);
            grid.Children.Add(delBtn);

            AdditionalFeesListPanel.Children.Add(grid);
        }
    }

    private void RenderPreSubmissionChecklist()
    {
        var needsOverride = WindowBlockerActive || HoldsBlockerActive;
        ReviewStatusBadge.Background = needsOverride ? BrushOf("KoDangerSoftBrush") : BrushOf("KoSuccessSoftBrush");
        ReviewStatusBadgeText.Foreground = needsOverride ? BrushOf("KoDangerBrush") : BrushOf("KoSuccessBrush");
        ReviewStatusBadgeText.Text = needsOverride ? "⚠ Override needed" : "✓ Ready to submit";

        var unitCap = _studentContext?.RecommendedUnitCap ?? 24;
        var totalUnits = _selectedSubjects.Sum(s => s.TotalEnrolledUnits);
        var isOverload = totalUnits > unitCap;
        var assignedCount = _selectedSubjects.Count(s => s.ClassId.HasValue);
        var fullCount = _selectedSubjects.Count(s =>
            s.ClassId.HasValue &&
            _loadedSectionsBySubject.TryGetValue(s.SubjectId, out var secs) &&
            secs.FirstOrDefault(x => int.TryParse(x.Id, out var cid) && cid == s.ClassId.Value)?.IsFull == true);

        ReviewChecklistPanel.Children.Clear();
        var mono = new FontFamily("Cascadia Mono, Consolas");
        var successBg = BrushOf("KoSuccessBrush");
        var successSoft = BrushOf("KoSuccessSoftBrush");
        var warnBg = BrushOf("KoWarningBrush");
        var warnSoft = BrushOf("KoWarningSoftBrush");
        var dangerBg = BrushOf("KoDangerBrush");
        var dangerSoft = BrushOf("KoDangerSoftBrush");
        var mutedBg = BrushOf("KoSurfaceSubtleBrush");

        var studentVal = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        studentVal.Children.Add(new TextBlock { Text = _selectedStudent?.FullName ?? "—", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        if (!string.IsNullOrWhiteSpace(_selectedStudent?.StudentId))
        {
            studentVal.Children.Add(MakePill(_selectedStudent.StudentId, mutedBg, BrushOf("TextFillColorSecondaryBrush"), fontSize: 10.5));
        }
        var courseCode = GetSelectedCourseCode();
        if (!string.IsNullOrWhiteSpace(courseCode))
        {
            studentVal.Children.Add(MakePill(courseCode, mutedBg, BrushOf("TextFillColorPrimaryBrush"), fontSize: 10.5, borderBrush: BrushOf("CardStrokeColorDefaultBrush")));
        }
        AddChecklistRow("Student", studentVal, showDivider: true);

        var sy = _options?.SchoolYear ?? "2025 - 2026";
        var termVal = new TextBlock
        {
            Text = $"{sy} · {GetSemesterLabel(GetSelectedSemester())} · {GetYearLevelLabel(GetSelectedYearLevel())}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        AddChecklistRow("Term & Level", termVal, showDivider: true);

        var subjVal = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        subjVal.Children.Add(new TextBlock
        {
            Text = $"{_selectedSubjects.Count} subject{(_selectedSubjects.Count == 1 ? "" : "s")} · {totalUnits}/{unitCap} u",
            FontFamily = mono,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        subjVal.Children.Add(isOverload
            ? MakePill($"Overload (+{totalUnits - unitCap}u)", warnSoft, warnBg, fontSize: 10.5)
            : MakePill("Within cap", successSoft, successBg, fontSize: 10.5));
        AddChecklistRow("Subjects & Unit Cap", subjVal, showDivider: true);

        var secVal = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        secVal.Children.Add(new TextBlock
        {
            Text = $"{assignedCount}/{_selectedSubjects.Count} assigned",
            FontFamily = mono,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        secVal.Children.Add(_activeConflicts.Count > 0
            ? MakePill($"⚠ {_activeConflicts.Count} clash{(_activeConflicts.Count == 1 ? "" : "es")}", dangerSoft, dangerBg, fontSize: 10.5)
            : MakePill("0 clashes", successSoft, successBg, fontSize: 10.5));
        if (fullCount > 0)
        {
            secVal.Children.Add(MakePill($"{fullCount} capacity overload", warnSoft, warnBg, fontSize: 10.5));
        }
        AddChecklistRow("Assigned Sections & Clashes", secVal, showDivider: true);

        var clearVal = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        if (WindowBlockerActive)
            clearVal.Children.Add(MakePill("Window override required", dangerSoft, dangerBg, fontSize: 10.5));
        else if (WindowRequiresOverride && OverrideWindowCheck.IsChecked == true)
            clearVal.Children.Add(MakePill("Window overridden", warnSoft, warnBg, fontSize: 10.5));
        else
            clearVal.Children.Add(MakePill("Window clear", successSoft, successBg, fontSize: 10.5));

        if (HoldsBlockerActive)
        {
            var cnt = Math.Max(BlockingHolds.Count, _studentContext?.BlockingHoldsCount ?? 0);
            clearVal.Children.Add(MakePill($"{cnt} blocking hold{(cnt == 1 ? "" : "s")}", dangerSoft, dangerBg, fontSize: 10.5));
        }
        else if (HoldsRequireOverride && OverrideHoldsCheck.IsChecked == true)
            clearVal.Children.Add(MakePill("Holds overridden", warnSoft, warnBg, fontSize: 10.5));
        else
            clearVal.Children.Add(MakePill("No blocking holds", successSoft, successBg, fontSize: 10.5));
        AddChecklistRow("Window & Hold Clearance", clearVal, showDivider: false);

        ForceOverloadCheck.Visibility = fullCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverrideConflictsCheck.Visibility = _activeConflicts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Step4ExtraOverridesPanel.Visibility = (fullCount > 0 || _activeConflicts.Count > 0) ? Visibility.Visible : Visibility.Collapsed;

        var (overall, dp, balance) = ComputeCurrentFinancialSummary();
        ReviewEstimatedTotalText.Text = FormatPhp(overall);
        ReviewDownpaymentText.Text = FormatPhp(dp);
        ReviewBalanceText.Text = FormatPhp(balance);
    }

    private void AddChecklistRow(string label, FrameworkElement valueElement, bool showDivider)
    {
        var border = new Border
        {
            Padding = new Thickness(0, 9, 0, 9),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = showDivider ? new Thickness(0, 0, 0, 1) : new Thickness(0),
        };
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lbl = new TextBlock
        {
            Text = label,
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(lbl, 0);
        g.Children.Add(lbl);

        valueElement.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(valueElement, 1);
        g.Children.Add(valueElement);

        border.Child = g;
        ReviewChecklistPanel.Children.Add(border);
    }

    // ======================== STICKY RIGHT ASSESSMENT & LOAD RAIL ========================

    private void DiscountComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        _isDirty = true;
        var selectedId = GetSelectedDiscountId();
        var match = (_studentContext?.Discounts ?? _options?.Discounts ?? []).FirstOrDefault(d => d.Id == selectedId);
        _suppressEvents = true;
        CustomDiscountPercentBox.Value = match?.Percentage ?? 0;
        _suppressEvents = false;
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void BillingField_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents) return;
        if (sender == CustomDiscountPercentBox && !string.IsNullOrEmpty(GetSelectedDiscountId()))
        {
            _suppressEvents = true;
            SelectComboByTag(DiscountComboBox, "");
            _suppressEvents = false;
        }
        _isDirty = true;
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void DownpaymentBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents) return;
        _userEditedDownpayment = true;
        _isDirty = true;
        RenderAssessmentRail();
        if (_currentStep == 4) RenderPreSubmissionChecklist();
        PersistDraftIfArmed();
    }

    private void RemarksBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        _isDirty = true;
        PersistDraftIfArmed();
    }

    private async void CreateDiscountPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var nameBox = new TextBox { Header = "Discount name *", PlaceholderText = "e.g., Athletic Scholarship" };
        var pctBox = new NumberBox { Header = "Discount percentage (%) *", Minimum = 1, Maximum = 100, Value = 25, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var sp = new StackPanel { Spacing = 10, MinWidth = 340 };
        sp.Children.Add(errBar);
        sp.Children.Add(nameBox);
        sp.Children.Add(pctBox);

        var dlg = new ContentDialog
        {
            Title = "Create Discount Preset",
            Content = sp,
            PrimaryButtonText = "Create Discount",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        EnrollmentDiscountOptionDto? created = null;
        dlg.PrimaryButtonClick += async (_, args) =>
        {
            errBar.IsOpen = false;
            var name = nameBox.Text?.Trim();
            var pct = (int)Math.Round(SafeNum(pctBox));
            if (string.IsNullOrWhiteSpace(name) || pct <= 0 || pct > 100)
            {
                args.Cancel = true;
                errBar.Message = "Enter a discount name and percentage between 1 and 100.";
                errBar.IsOpen = true;
                return;
            }

            var deferral = args.GetDeferral();
            dlg.IsPrimaryButtonEnabled = false;
            try
            {
                var res = await _service.CreateDiscountPresetAsync(new CreateDiscountPresetRequest(name, pct));
                if (!res.IsSuccess || res.Data is null)
                {
                    args.Cancel = true;
                    errBar.Message = res.ErrorMessage ?? "Could not create discount preset.";
                    errBar.IsOpen = true;
                    return;
                }

                created = res.Data;
            }
            catch (Exception ex)
            {
                args.Cancel = true;
                errBar.Message = ex.Message;
                errBar.IsOpen = true;
            }
            finally
            {
                dlg.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && created is not null)
        {
            var current = (_studentContext?.Discounts ?? _options?.Discounts ?? []).ToList();
            current.Add(created);
            if (_options is not null) _options = _options with { Discounts = current };
            if (_studentContext is not null) _studentContext = _studentContext with { Discounts = current };
            PopulateDiscountPicker(current, created.Id);
            _suppressEvents = true;
            CustomDiscountPercentBox.Value = created.Percentage;
            _suppressEvents = false;
            ScheduleFeeRecalc();
            ShowFeedback(InfoBarSeverity.Success, $"Created discount preset '{created.Name} ({created.Percentage}%)' and applied it.");
        }
    }

    private void ScheduleFeeRecalc()
    {
        RenderAssessmentRail();
        if (_currentStep == 4) RenderPreSubmissionChecklist();

        _feeCalcCts?.Cancel();
        _feeCalcCts = new CancellationTokenSource();
        var token = _feeCalcCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(220, token);
                if (!token.IsCancellationRequested)
                {
                    DispatcherQueue.TryEnqueue(() => _ = RecalculateFeesFromServerAsync(token));
                }
            }
            catch (TaskCanceledException) { }
        });
    }

    private async Task RecalculateFeesFromServerAsync(CancellationToken token)
    {
        if (_selectedSubjects.Count == 0 || !int.TryParse(_selectedStudent?.Id, out var sid))
        {
            _calculatedFees = null;
            RenderAssessmentRail();
            return;
        }

        FeeCalcRing.IsActive = true;
        FeeCalcRing.Visibility = Visibility.Visible;
        try
        {
            int? discountId = int.TryParse(GetSelectedDiscountId(), out var did) ? did : null;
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
                Discount: discountId.HasValue ? null : SafeNum(CustomDiscountPercentBox),
                AdditionalFees: _additionalFees
                    .Where(f => !string.IsNullOrWhiteSpace(f.FeeName) && f.Amount > 0)
                    .Select(f => f.ToApiInput())
                    .ToList(),
                OverallTuition: manualOverall);

            var res = await _service.CalculateIntakeFeesAsync(req, token);
            if (token.IsCancellationRequested) return;

            if (res.IsSuccess && res.Data is not null)
            {
                _calculatedFees = res.Data;
                if (res.Data.PerSubject is { Count: > 0 })
                {
                    foreach (var ps in res.Data.PerSubject)
                    {
                        if (!int.TryParse(ps.SubjectId, out var psId)) continue;
                        var local = _selectedSubjects.FirstOrDefault(s => s.SubjectId == psId);
                        if (local is not null)
                        {
                            local.ComputedLectureFee = ps.LectureFee;
                            local.ComputedLaboratoryFee = ps.LaboratoryFee;
                            local.ComputedModularFee = ps.ModularFee;
                        }
                    }
                }
                RenderAssessmentRail();
                if (_currentStep == 4) RenderPreSubmissionChecklist();
            }
        }
        finally
        {
            FeeCalcRing.IsActive = false;
            FeeCalcRing.Visibility = Visibility.Collapsed;
        }
    }

    private (double OverallTotal, double Downpayment, double ProjectedBalance) ComputeCurrentFinancialSummary()
    {
        var dp = SafeNum(DownpaymentBox);
        if (_calculatedFees is not null)
        {
            var overall = !double.IsNaN(ManualOverallTuitionBox.Value) && ManualOverallTuitionBox.Value >= 0
                ? ManualOverallTuitionBox.Value
                : _calculatedFees.OverallTuition;
            return (overall, dp, Math.Max(0, overall - dp));
        }

        foreach (var s in _selectedSubjects) RefreshSubjectLocalFee(s);
        var grossLec = _selectedSubjects.Sum(s => s.ComputedLectureFee);
        var labFees = _selectedSubjects.Sum(s => s.ComputedLaboratoryFee);
        var modFees = _selectedSubjects.Sum(s => s.ComputedModularFee);
        var discPct = Math.Clamp(SafeNum(CustomDiscountPercentBox), 0, 100);
        var discAmt = Math.Round(grossLec * (discPct / 100.0), 2);
        var misc = _selectedSubjects.Count > 0 ? SafeNum(MiscFeeBox) : 0;
        var addFees = _additionalFees.Where(f => f.Amount > 0 && !f.IsSeparateTransaction).Sum(f => f.Amount);
        var computed = Math.Max(0, Math.Round((grossLec - discAmt) + labFees + modFees + misc + addFees, 2));
        var finalTotal = !double.IsNaN(ManualOverallTuitionBox.Value) && ManualOverallTuitionBox.Value >= 0
            ? ManualOverallTuitionBox.Value
            : computed;

        return (finalTotal, dp, Math.Max(0, finalTotal - dp));
    }

    private void RenderAssessmentRail()
    {
        foreach (var s in _selectedSubjects) RefreshSubjectLocalFee(s);

        var totalLecUnits = _selectedSubjects.Sum(s => s.EnrolledLectureUnits);
        var totalLabUnits = _selectedSubjects.Sum(s => s.EnrolledLaboratoryUnits);
        var totalUnits = totalLecUnits + totalLabUnits;
        var unitCap = _studentContext?.RecommendedUnitCap ?? 24;
        var isOverload = totalUnits > unitCap;

        RailSubjectsKpiText.Text = _selectedSubjects.Count.ToString();
        RailLecKpiText.Text = totalLecUnits.ToString();
        RailLabKpiText.Text = totalLabUnits.ToString();

        RailUnitCapText.Text = $"{totalUnits} / {unitCap} units";
        RailUnitCapText.Foreground = isOverload ? BrushOf("KoWarningBrush") : BrushOf("TextFillColorPrimaryBrush");
        RailOverloadPill.Visibility = isOverload ? Visibility.Visible : Visibility.Collapsed;
        RailUnitsProgressBar.Maximum = Math.Max(1, unitCap);
        RailUnitsProgressBar.Value = Math.Min(totalUnits, unitCap);
        RailUnitsProgressBar.Foreground = isOverload ? BrushOf("KoWarningBrush") : BrushOf("KoInfoBrush");

        var scholarship = _studentContext?.ScholarshipLabel ?? _studentContext?.ScholarshipType;
        var hasScholar = !string.IsNullOrWhiteSpace(scholarship) && !string.Equals(scholarship, "none", StringComparison.OrdinalIgnoreCase);
        RailScholarBox.Visibility = hasScholar ? Visibility.Visible : Visibility.Collapsed;
        if (hasScholar)
        {
            RailScholarText.Text = $"Scholar: {scholarship}";
            RailScholarHintText.Visibility = SafeNum(CustomDiscountPercentBox) <= 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        double grossLec, discPct, discAmt, labFees, modFees, misc, addFees;
        if (_calculatedFees is not null)
        {
            grossLec = _calculatedFees.GrossLectureFee > 0 ? _calculatedFees.GrossLectureFee : _calculatedFees.LectureFee + _calculatedFees.DiscountAmount;
            discPct = _calculatedFees.DiscountPercentage;
            discAmt = _calculatedFees.DiscountAmount;
            labFees = _calculatedFees.LaboratoryFee;
            modFees = _calculatedFees.ModularFee;
            misc = _calculatedFees.MiscellaneousFee;
            addFees = _calculatedFees.AdditionalFeesTotal;
        }
        else
        {
            grossLec = _selectedSubjects.Sum(s => s.ComputedLectureFee);
            discPct = Math.Clamp(SafeNum(CustomDiscountPercentBox), 0, 100);
            discAmt = Math.Round(grossLec * (discPct / 100.0), 2);
            labFees = _selectedSubjects.Sum(s => s.ComputedLaboratoryFee);
            modFees = _selectedSubjects.Sum(s => s.ComputedModularFee);
            misc = _selectedSubjects.Count > 0 ? SafeNum(MiscFeeBox) : 0;
            addFees = _additionalFees.Where(f => f.Amount > 0 && !f.IsSeparateTransaction).Sum(f => f.Amount);
        }
        var excludedCount = _selectedSubjects.Count(s => s.ExcludeFromTuition);

        RailFeeBreakdownGrid.Children.Clear();
        RailFeeBreakdownGrid.RowDefinitions.Clear();
        RailFeeBreakdownGrid.ColumnDefinitions.Clear();
        RailFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        RailFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        AddLedgerRow("Lecture Fees", FormatPhp(grossLec), BrushOf("TextFillColorSecondaryBrush"), BrushOf("TextFillColorPrimaryBrush"));
        if (discAmt > 0)
        {
            AddLedgerRow($"Discount (-{discPct:0.##}%)", $"-{FormatPhp(discAmt)}", BrushOf("KoSuccessBrush"), BrushOf("KoSuccessBrush"));
        }
        AddLedgerRow("Lab Fees", FormatPhp(labFees), BrushOf("TextFillColorSecondaryBrush"), BrushOf("TextFillColorPrimaryBrush"));
        if (modFees > 0)
        {
            AddLedgerRow("Modular Fees", FormatPhp(modFees), BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoInfoBrush"));
        }
        AddLedgerRow("Misc Fee", FormatPhp(misc), BrushOf("TextFillColorSecondaryBrush"), BrushOf("TextFillColorPrimaryBrush"));
        if (addFees > 0)
        {
            AddLedgerRow("Additional Fees", FormatPhp(addFees), BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoWarningBrush"));
        }
        if (excludedCount > 0)
        {
            AddLedgerRow("Excluded from tuition", $"{excludedCount} {(excludedCount == 1 ? "subject" : "subjects")}", BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush"));
        }

        var (overall, _, balance) = ComputeCurrentFinancialSummary();
        RailTotalAssessmentText.Text = FormatPhp(overall);
        RailProjectedBalanceValue.Text = FormatPhp(balance);

        var hasBal = balance > 0.009;
        var balFg = hasBal ? BrushOf("KoWarningBrush") : BrushOf("KoSuccessBrush");
        var balBg = hasBal ? BrushOf("KoWarningSoftBrush") : BrushOf("KoSuccessSoftBrush");
        RailProjectedBalanceBanner.Background = balBg;
        RailProjectedBalanceBanner.BorderBrush = balFg;
        RailProjectedBalanceLabel.Foreground = balFg;
        RailProjectedBalanceValue.Foreground = balFg;

        DockTallyText.Text = $"{_selectedSubjects.Count} {(_selectedSubjects.Count == 1 ? "subject" : "subjects")} · {totalUnits}/{unitCap} u";
        DockTotalText.Text = FormatPhp(overall);
    }

    private void AddLedgerRow(string label, string value, Brush labelBrush, Brush valueBrush)
    {
        var rowIdx = RailFeeBreakdownGrid.RowDefinitions.Count;
        RailFeeBreakdownGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lbl = new TextBlock { Text = label, FontSize = 12, Foreground = labelBrush };
        var val = new TextBlock
        {
            Text = value,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = valueBrush,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetRow(lbl, rowIdx);
        Grid.SetColumn(lbl, 0);
        Grid.SetRow(val, rowIdx);
        Grid.SetColumn(val, 1);
        RailFeeBreakdownGrid.Children.Add(lbl);
        RailFeeBreakdownGrid.Children.Add(val);
    }

    // ======================== SUBMIT WITH OVERLOAD CONFIRMATION DIALOG ========================

    private async void SubmitEnrollmentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedStudent is null || !int.TryParse(_selectedStudent.Id, out var studentId) || _selectedSubjects.Count == 0)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Select a student and at least one subject before submitting.");
            return;
        }
        if (WindowBlockerActive)
        {
            ShowFeedback(InfoBarSeverity.Error, "Enable the administrator registration window override above before submitting.");
            return;
        }
        if (HoldsBlockerActive)
        {
            ShowFeedback(InfoBarSeverity.Error, "Override blocking student holds with a justification (min 5 characters) before submitting.");
            return;
        }

        var fullSections = _selectedSubjects
            .Select(s =>
            {
                var sec = s.ClassId.HasValue && _loadedSectionsBySubject.TryGetValue(s.SubjectId, out var list)
                    ? list.FirstOrDefault(x => int.TryParse(x.Id, out var cid) && cid == s.ClassId.Value)
                    : null;
                return (Subject: s, Section: sec);
            })
            .Where(x => x.Section is { IsFull: true })
            .ToList();

        var forceOverload = ForceOverloadCheck.IsChecked == true;
        if (fullSections.Count > 0 && !forceOverload)
        {
            var body = new StackPanel { Spacing = 8, MaxWidth = 420 };
            body.Children.Add(new TextBlock
            {
                Text = "One or more selected sections have reached maximum capacity. Confirming will record an audited overload approval and create this enrollment.",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
            });
            foreach (var f in fullSections)
            {
                var itemBorder = new Border
                {
                    Padding = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoWarningSoftBrush"),
                    BorderBrush = BrushOf("KoWarningBrush"),
                    BorderThickness = new Thickness(1),
                };
                itemBorder.Child = new TextBlock
                {
                    Text = $"{f.Subject.Code} · Section {f.Section!.Section} ({f.Section.EnrolledCount}/{f.Section.MaxSlots})",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoWarningBrush"),
                };
                body.Children.Add(itemBorder);
            }

            var overloadDlg = new ContentDialog
            {
                Title = "Confirm Class Capacity Overload",
                Content = body,
                PrimaryButtonText = "Confirm Overload & Create",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await overloadDlg.ShowAsync() != ContentDialogResult.Primary) return;
            forceOverload = true;
        }

        var overrideConflicts = OverrideConflictsCheck.IsChecked == true;
        if (_activeConflicts.Count > 0 && !overrideConflicts)
        {
            if (!await ActionModalHelper.ConfirmAsync(
                XamlRoot,
                $"Schedule Conflict Detected ({_activeConflicts.Count})",
                $"There are {_activeConflicts.Count} overlapping class schedule conflict(s) in this load. Submit with schedule conflict override?",
                "Override & Create Enrollment",
                consequenceNote: "If you prefer to fix the clash first, click Cancel and adjust sections in Step 3.",
                isDanger: false))
            {
                return;
            }
            overrideConflicts = true;
        }

        DockSubmitButton.IsEnabled = false;
        RailSubmitButton.IsEnabled = false;
        DockSubmitButtonText.Text = "Creating Enrollment...";
        RailSubmitButtonText.Text = "Creating Enrollment...";
        using var progress = _feedback.BeginProgress("Creating Enrollment", $"Enrolling {_selectedStudent.FullName} in {_selectedSubjects.Count} subject(s)...");

        try
        {
            int? courseId = int.TryParse(GetSelectedCourseId(), out var cid) ? cid : null;
            int? discountId = int.TryParse(GetSelectedDiscountId(), out var did) ? did : null;
            var intakeCat = (IntakeCategoryComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            double? manualOverall = !double.IsNaN(ManualOverallTuitionBox.Value) && ManualOverallTuitionBox.Value >= 0
                ? Math.Round(ManualOverallTuitionBox.Value, 2)
                : null;

            var payload = new CreateEnrollmentRequest(
                StudentId: studentId,
                CourseId: courseId,
                AcademicYear: GetSelectedYearLevel(),
                SchoolYear: _options?.SchoolYear,
                Semester: GetSelectedSemester(),
                Status: null,
                Subjects: _selectedSubjects.Select(s => s.ToApiInput()).ToList(),
                DiscountId: CanManageTuitionFees ? discountId : null,
                MiscellaneousFee: CanManageTuitionFees ? SafeNum(MiscFeeBox) : null,
                OverallTuition: CanManageTuitionFees ? manualOverall : null,
                Downpayment: CanManageTuitionFees ? SafeNum(DownpaymentBox) : null,
                Remarks: string.IsNullOrWhiteSpace(RemarksBox.Text) ? null : RemarksBox.Text.Trim(),
                OverrideWindow: OverrideWindowCheck.IsChecked == true,
                OverrideHolds: OverrideHoldsCheck.IsChecked == true,
                OverrideHoldsReason: OverrideHoldsCheck.IsChecked == true ? OverrideHoldsReasonBox.Text?.Trim() : null,
                ForceOverload: forceOverload,
                OverrideScheduleConflicts: overrideConflicts,
                IntakeCategory: GetSelectedYearLevel() == 1 && !string.IsNullOrWhiteSpace(intakeCat) ? intakeCat : null,
                Discount: CanManageTuitionFees && !discountId.HasValue ? SafeNum(CustomDiscountPercentBox) : null,
                AdditionalFees: CanManageTuitionFees
                    ? _additionalFees.Where(f => !string.IsNullOrWhiteSpace(f.FeeName) && f.Amount > 0).Select(f => f.ToApiInput()).ToList()
                    : null);

            var res = await _service.CreateEnrollmentAsync(payload);
            if (res.IsSuccess && res.Data is not null)
            {
                _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
                _isDirty = false;
                var okMsg = $"Enrolled {_selectedStudent.FullName} successfully (Assessment {FormatPhp(res.Data.OverallTuition)}).";
                progress.CompleteSuccess("Enrollment Created", okMsg, alsoWindowsToast: true, routeTag: "enrollments");
                EnrollmentPageFeedback.PendingResult = ApiResult<string>.Success(okMsg);
                Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(res.Data.Id, [res.Data.Id]));
            }
            else
            {
                var err = res.ErrorMessage ?? "Failed to create enrollment.";
                progress.CompleteError("Enrollment Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
        }
        catch (Exception ex)
        {
            progress.CompleteError("Enrollment Failed", ex.Message);
            PageInfoBar.Severity = InfoBarSeverity.Error;
            PageInfoBar.Message = ex.Message;
            PageInfoBar.IsOpen = true;
        }
        finally
        {
            DockSubmitButtonText.Text = "Create Enrollment";
            RailSubmitButtonText.Text = "Create Enrollment";
            UpdateStepChrome();
        }
    }

    // ======================== DPAPI DRAFT AUTO-SAVE & RECOVERY ========================

    private void CheckForSavedDraft()
    {
        if (_session.IsDemoPreview) return;
        var saved = _resilienceStore.LoadEnrollmentDraft(DraftServerId, DraftSchoolId);
        if (saved is null || (string.IsNullOrWhiteSpace(saved.StudentRecordId) && saved.SelectedSubjects.Count == 0)) return;

        _pendingDraftToRestore = saved;
        DraftRecoveryBar.Message = $"Saved {saved.SavedAtUtc.ToLocalTime():MMM d, h:mm tt} · {saved.StudentDisplayName} ({saved.SelectedSubjects.Count} subject(s)).";
        DraftRecoveryBar.IsOpen = true;
    }

    private async void RestoreDraftButton_Click(object sender, RoutedEventArgs e)
    {
        var draft = _pendingDraftToRestore;
        DraftRecoveryBar.IsOpen = false;
        _pendingDraftToRestore = null;
        if (draft is null) return;

        if (!string.IsNullOrWhiteSpace(draft.StudentRecordId))
        {
            await SelectStudentByIdAsync(draft.StudentRecordId, draft.StudentDisplayName, draft.StudentIdNumber, draft.CourseId, null, draft.AcademicYear);
        }

        _suppressEvents = true;
        if (!string.IsNullOrWhiteSpace(draft.CourseId)) SelectComboByTag(CourseComboBox, draft.CourseId);
        SelectComboByTag(YearLevelComboBox, draft.AcademicYear.ToString());
        if (draft.Semester > 0) SelectComboByTag(SemesterComboBox, draft.Semester.ToString());
        if (!string.IsNullOrWhiteSpace(draft.IntakeCategory)) SelectComboByTag(IntakeCategoryComboBox, draft.IntakeCategory);
        SelectComboByTag(DiscountComboBox, draft.DiscountId ?? "");
        CustomDiscountPercentBox.Value = draft.CustomDiscountPercent;
        MiscFeeBox.Value = draft.MiscFee ?? ActiveBillingConfig.MiscellaneousFeeFallback;
        DownpaymentBox.Value = draft.Downpayment ?? ActiveBillingConfig.DefaultDownpayment;
        ManualOverallTuitionBox.Value = draft.ManualOverallTuition ?? double.NaN;
        RemarksBox.Text = draft.Remarks ?? string.Empty;
        OverrideWindowCheck.IsChecked = draft.OverrideWindow;
        OverrideHoldsCheck.IsChecked = draft.OverrideHolds;
        OverrideHoldsReasonBox.Text = draft.OverrideHoldsReason ?? string.Empty;
        ForceOverloadCheck.IsChecked = draft.ForceOverload;
        OverrideConflictsCheck.IsChecked = draft.OverrideConflicts;
        _suppressEvents = false;

        await LoadCatalogSubjectsAsync();
        _selectedSubjects.Clear();
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        foreach (var entry in draft.SelectedSubjects)
        {
            var cat = _catalogSubjects.FirstOrDefault(s => int.TryParse(s.Id, out var id) && id == entry.SubjectId);
            var item = cat is not null
                ? EnrollmentSubjectDraft.FromIntakeSubject(cat, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0)
                : new EnrollmentSubjectDraft { SubjectId = entry.SubjectId, Code = $"SUBJ-{entry.SubjectId}", Title = "Restored Subject", DefaultLectureUnits = entry.EnrolledLectureUnits ?? 3, LecPerUnit = course?.LecPerUnit ?? 0, LabPerUnit = course?.LabPerUnit ?? 0 };
            item.ClassId = entry.ClassId;
            item.IsModular = entry.IsModular;
            item.ExcludeFromTuition = entry.ExcludeFromTuition;
            if (entry.EnrolledLectureUnits.HasValue) item.EnrolledLectureUnits = entry.EnrolledLectureUnits.Value;
            if (entry.EnrolledLaboratoryUnits.HasValue) item.EnrolledLaboratoryUnits = entry.EnrolledLaboratoryUnits.Value;
            item.LectureFeeOverride = entry.LectureFeeOverride;
            item.LaboratoryFeeOverride = entry.LaboratoryFeeOverride;
            _selectedSubjects.Add(item);
        }

        _additionalFees.Clear();
        foreach (var af in draft.AdditionalFees ?? [])
        {
            _additionalFees.Add(new EditableAdditionalFeeItem { FeeName = af.FeeName, Amount = af.Amount, IsSeparateTransaction = af.IsSeparateTransaction });
        }

        RenderCatalogFilterPills();
        RenderCatalogSubjects();
        RenderSelectedSubjectsViews();
        RenderAdditionalFees();
        await GoToStepAsync(Math.Clamp(draft.CurrentStep, 1, 4));
        ScheduleFeeRecalc();
        ShowFeedback(InfoBarSeverity.Success, "Restored unsaved enrollment draft.");
    }

    private void DiscardDraftButton_Click(object sender, RoutedEventArgs e)
    {
        _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
        _pendingDraftToRestore = null;
        DraftRecoveryBar.IsOpen = false;
    }

    private void PersistDraftIfArmed()
    {
        if (!_isDirty || _session.IsDemoPreview || _selectedStudent is null) return;
        var record = new EnrollmentDraftRecord(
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
                s.EnrolledLectureUnits, s.EnrolledLaboratoryUnits, s.LectureFeeOverride, s.LaboratoryFeeOverride)).ToList(),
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
            ManualOverallTuition: double.IsNaN(ManualOverallTuitionBox.Value) ? null : ManualOverallTuitionBox.Value,
            CurrentStep: _currentStep);
        _resilienceStore.SaveEnrollmentDraft(record);
    }

    private async void BackToEnrollments_Click(object sender, RoutedEventArgs e)
    {
        if (_isDirty && _selectedSubjects.Count > 0 && !_session.IsDemoPreview)
        {
            var dlg = new ContentDialog
            {
                Title = "Discard unsaved changes?",
                Content = "Your progress is saved as a local draft. You can leave and keep the draft for later, or discard it.",
                PrimaryButtonText = "Leave & Keep Draft",
                SecondaryButtonText = "Discard & Leave",
                CloseButtonText = "Stay",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };
            var res = await dlg.ShowAsync();
            if (res == ContentDialogResult.None) return;
            if (res == ContentDialogResult.Secondary)
            {
                _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
            }
        }
        Frame?.Navigate(typeof(EnrollmentsPage));
    }

    // ======================== DEBUG PREVIEW HELPER ========================

#if DEBUG
    public async Task NavigateToStepForPreviewAsync(int step)
    {
        if (_selectedStudent is null && _studentResults.Count > 0)
        {
            var demoStudent = _studentResults.FirstOrDefault(s => s.FullName.Contains("Lukas", StringComparison.OrdinalIgnoreCase))
                ?? _studentResults[^1];
            await SelectStudentAsync(demoStudent);
            await Task.Delay(200);
        }

        if (step == 1)
        {
            await GoToStepAsync(1);
            await Task.Delay(200);
            return;
        }

        if (step >= 2 && _selectedSubjects.Count == 0 && _catalogSubjects.Count > 0)
        {
            foreach (var sub in _catalogSubjects.Where(s => s.Recommended).Take(6))
            {
                await AddSubjectToLoadAsync(sub, batchMode: true);
            }
            if (_selectedSubjects.Count >= 2)
            {
                _selectedSubjects[0].IsModular = true;
                _selectedSubjects[1].EnrolledLectureUnits = 0;
                _selectedSubjects[1].EnrolledLaboratoryUnits = Math.Max(1, _selectedSubjects[1].DefaultLaboratoryUnits);
            }
            RenderCatalogFilterPills();
            RenderCatalogSubjects();
            RenderSelectedSubjectsViews();
            UpdateStepChrome();
        }

        if (step >= 3)
        {
            await EnsureAllSelectedSectionsLoadedAsync();
            AutoAssignSectionsButton_Click(this, new RoutedEventArgs());
            await Task.Delay(200);
        }

        if (step == 4 && _additionalFees.Count == 0)
        {
            _additionalFees.Add(new EditableAdditionalFeeItem { FeeName = "Computer Lab Manual & ID Kit", Amount = 650 });
        }

        await GoToStepAsync(step);
        await Task.Delay(260);
    }
#endif

    // ======================== UTILITY HELPERS ========================

    private void ShowFeedback(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
        _feedback.Show(severity, message);
    }

    private string? GetSelectedCourseId() => (CourseComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();

    private string GetSelectedCourseCode()
    {
        var id = GetSelectedCourseId();
        return _options?.Courses?.FirstOrDefault(c => c.Id == id)?.Code ?? string.Empty;
    }

    private int GetSelectedYearLevel() =>
        int.TryParse((YearLevelComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var yr) ? yr : 1;

    private int GetSelectedSemester() =>
        int.TryParse((SemesterComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var sem) ? sem : 1;

    private string? GetSelectedDiscountId()
    {
        var tag = (DiscountComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return string.IsNullOrWhiteSpace(tag) ? null : tag;
    }

    private static string GetYearLevelLabel(int y) => y switch
    {
        1 => "1st Year",
        2 => "2nd Year",
        3 => "3rd Year",
        4 => "4th Year",
        5 => "5th Year",
        11 => "Grade 11",
        12 => "Grade 12",
        _ => $"Year {y}",
    };

    private static string GetSemesterLabel(int s) => s switch
    {
        2 => "2nd Semester",
        3 => "Summer",
        _ => "1st Semester",
    };

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private static double SafeNum(NumberBox box) => double.IsNaN(box.Value) ? 0 : Math.Max(0, box.Value);

    private static string FormatPhp(double amount) => amount.ToString("C2", PhpCulture);

    private static string GetInitials(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return "?";
        var parts = fullName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) return parts[0].Length >= 2 ? parts[0][..2].ToUpperInvariant() : parts[0].ToUpperInvariant();
        return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[^1][0])}";
    }

    private void UpdateClashBadge(Border badge, TextBlock text, int clashCount)
    {
        var hasClash = clashCount > 0;
        badge.Background = hasClash ? BrushOf("KoDangerSoftBrush") : BrushOf("KoSuccessSoftBrush");
        text.Foreground = hasClash ? BrushOf("KoDangerBrush") : BrushOf("KoSuccessBrush");
        text.Text = hasClash ? $"⚠ {clashCount} {(clashCount == 1 ? "clash" : "clashes")}" : "0 clashes";
    }

    private Border MakePill(string text, Brush bg, Brush fg, double fontSize = 11, Brush? borderBrush = null)
    {
        return new Border
        {
            Padding = new Thickness(7, 2, 7, 3),
            CornerRadius = new CornerRadius(5),
            Background = bg,
            BorderBrush = borderBrush,
            BorderThickness = borderBrush is not null ? new Thickness(1) : new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = fontSize,
                FontWeight = FontWeights.SemiBold,
                Foreground = fg,
            },
        };
    }
}
