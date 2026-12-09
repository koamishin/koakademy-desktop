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

    private string? _preselectStudentId;
    private string? _fromEnrollmentId;
    private EnrollmentOptionsDto? _options;
    private IntakeStudentContextDto? _studentContext;
    private EnrollmentStudentOptionDto? _selectedStudent;
    private List<EnrollmentStudentOptionDto> _allStudents = [];
    private List<EnrollmentStudentOptionDto>? _serverSearchStudents;
    private List<IntakeSubjectDto> _catalogSubjects = [];
    private IntakeFeeCalculationDto? _calculatedFees;
    private EnrollmentDraftRecord? _pendingDraftToRestore;

    private int _currentStage = 1;
    private string _studentProgramFilter = "all";
    private string _catalogFilter = "recommended";
    private bool _suppressEvents;
    private bool _isDirty;
    private bool _userEditedDownpayment;
    private bool _draftCheckDone;

    private readonly List<EnrollmentSubjectDraft> _selectedSubjects = [];
    private readonly List<EditableAdditionalFeeItem> _additionalFees = [];
    private readonly Dictionary<int, List<IntakeSectionDto>> _loadedSectionsBySubject = [];
    private readonly Dictionary<int, Button> _stage3SectionChipButtons = [];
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

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(Stage1View, 160);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(Stage2View, 160);
        EnterpriseVisualHelper.AttachSmoothOpacityTransition(Stage3View, 160);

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
    private int TotalSelectedUnits => _selectedSubjects.Sum(s => s.TotalEnrolledUnits);
    private bool HasDuplicateEnrollment => _studentContext?.ExistingEnrollment is not null;
    private bool CanEnterStage2 => _selectedStudent is not null;
    private bool CanEnterStage3 => _selectedStudent is not null && !HasDuplicateEnrollment && !string.IsNullOrWhiteSpace(GetSelectedCourseId()) && _selectedSubjects.Count > 0;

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
        UpdateStageChrome();
        RenderStudentProgramChips();
        RenderStudentCards();
        RenderStudentRibbon();
        RenderCatalogSubjects();
        RenderSelectedSubjects();
        RenderQuickBlocks();
        RenderStage3SectionChips();
        RebuildTimetable();
        RenderAdditionalFees();
        RenderStage3ChecklistAndOverrides();
        RenderAssessmentViews();
    }

    private async void EnrollmentCreatePage_Loaded(object sender, RoutedEventArgs e)
    {
        SpotlightSubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay} — Search by student name or ID, filter by program, or register a walk-in student.";

        if (_options is null)
        {
            var res = await _service.GetOptionsAsync();
            if (res.IsSuccess) _options = res.Data;
        }

        PopulateInitialPickers();
        UpdatePeriodBadge();
        RenderStudentProgramChips();
        RenderStudentCards();
        UpdateStageChrome();
        RenderAssessmentViews();

        if (!string.IsNullOrWhiteSpace(_fromEnrollmentId))
        {
            var prevRes = await _service.GetDetailAsync(_fromEnrollmentId);
            if (prevRes.IsSuccess && prevRes.Data is { } prev)
            {
                var nextYear = prev.Semester >= 2 ? Math.Min(5, prev.YearLevel + 1) : prev.YearLevel;
                await SelectStudentByIdAsync(prev.StudentRecordId, prev.StudentName, prev.StudentId, prev.CourseId, prev.Program, nextYear, advanceToStage2: true);
            }
        }
        else if (!string.IsNullOrWhiteSpace(_preselectStudentId))
        {
            await SelectStudentByIdAsync(_preselectStudentId, advanceToStage2: true);
        }
        else if (!_draftCheckDone)
        {
            _draftCheckDone = true;
            CheckForSavedDraft();
        }
    }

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
        var sems = _options?.AvailableSemesters is { Count: > 0 }
            ? _options.AvailableSemesters
            : [new("1", "1st Semester"), new("2", "2nd Semester"), new("3", "Summer")];
        foreach (var s in sems)
        {
            SemesterComboBox.Items.Add(new ComboBoxItem { Content = s.Label, Tag = s.Value });
        }
        SelectComboByTag(SemesterComboBox, (_options?.Semester ?? 1).ToString());
        SelectComboByTag(YearLevelComboBox, "1");
        SelectComboByTag(IntakeCategoryComboBox, "");

        PopulateDiscountPicker(_options?.Discounts ?? [], selectedId: null);

        var cfg = ActiveBillingConfig;
        MiscFeeBox.Value = cfg.MiscellaneousFeeFallback;
        DownpaymentBox.Value = cfg.DefaultDownpayment;
        ManualOverallTuitionBox.Value = double.NaN;
        CustomDiscountPercentBox.Value = 0;

        UpdateTermHeaderBadge();
        UpdateTuitionPermissionControls();
        _suppressEvents = false;
    }

    private void PopulateDiscountPicker(List<EnrollmentDiscountOptionDto> discounts, string? selectedId)
    {
        Step4DiscountCombo.Items.Clear();
        Step4DiscountCombo.Items.Add(new ComboBoxItem { Content = "No Discount Preset (0%)", Tag = "" });
        foreach (var d in discounts)
        {
            Step4DiscountCombo.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Id });
        }
        SelectComboByTag(Step4DiscountCombo, selectedId ?? "");
    }

    private void UpdateTermHeaderBadge()
    {
        var sy = (_options?.SchoolYear ?? "2025 - 2026").Replace(" - ", "–");
        var semLabel = GetSelectedSemester() switch { 2 => "2nd Sem", 3 => "Summer", _ => "1st Sem" };
        TermHeaderBadgeText.Text = $"{sy} · {semLabel}";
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

    // ======================== FLUID 3-STAGE NAVIGATION ========================

    private async void StagePill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string raw } || !int.TryParse(raw, out var target)) return;
        await GoToStageAsync(target);
    }

    private async void ChangeStudent_Click(object sender, RoutedEventArgs e) => await GoToStageAsync(1);
    private async void BackToStage2_Click(object sender, RoutedEventArgs e) => await GoToStageAsync(2);
    private async void GoToStage3Button_Click(object sender, RoutedEventArgs e) => await GoToStageAsync(3);

    private async Task GoToStageAsync(int targetStage)
    {
        targetStage = Math.Clamp(targetStage, 1, 3);
        if (targetStage >= 2 && !CanEnterStage2)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Select or register a student first.");
            return;
        }
        if (targetStage >= 3 && !CanEnterStage3)
        {
            ShowFeedback(InfoBarSeverity.Warning, HasDuplicateEnrollment
                ? "This student already has an active enrollment for the selected term. Open it or switch semester/student."
                : "Add at least one subject to the study load before continuing to Schedule & Billing.");
            return;
        }

        _currentStage = targetStage;

        // Smooth visual cross-fade via WinUI OpacityTransition
        SetStageVisible(Stage1View, _currentStage == 1);
        SetStageVisible(Stage2View, _currentStage == 2);
        SetStageVisible(Stage3View, _currentStage == 3);

        UpdateStageChrome();

        if (_currentStage == 1)
        {
            RenderStudentProgramChips();
            RenderStudentCards();
            StudentSearchBox.Focus(FocusState.Programmatic);
        }
        else if (_currentStage == 2)
        {
            RenderStudentRibbon();
            if (_catalogSubjects.Count == 0 && !string.IsNullOrWhiteSpace(GetSelectedCourseId()))
            {
                await LoadCatalogSubjectsAsync();
            }
            else
            {
                RenderCatalogSubjects();
                RenderSelectedSubjects();
            }
            RenderAssessmentViews();
        }
        else if (_currentStage == 3)
        {
            await EnsureSelectedSectionsLoadedAsync();
            RenderQuickBlocks();
            RenderStage3SectionChips();
            RebuildTimetable();
            RenderAdditionalFees();
            RenderStage3ChecklistAndOverrides();
            await RecalculateFeesAsync();
        }

        PersistDraftIfArmed();
    }

    private static void SetStageVisible(UIElement view, bool visible)
    {
        if (visible)
        {
            view.Opacity = 0.01;
            view.Visibility = Visibility.Visible;
            view.Opacity = 1.0;
        }
        else
        {
            view.Visibility = Visibility.Collapsed;
            view.Opacity = 0;
        }
    }

    private void UpdateStageChrome()
    {
        var stages = new[]
        {
            (1, Stage1PillBtn, Stage1Dot, Stage1Num, Stage1Label, _selectedStudent is not null ? _selectedStudent.FullName : "Student", CanEnterStage2 && !HasDuplicateEnrollment),
            (2, Stage2PillBtn, Stage2Dot, Stage2Num, Stage2Label, _selectedSubjects.Count > 0 ? $"Subjects ({_selectedSubjects.Count})" : "Subjects & Load", CanEnterStage3),
            (3, Stage3PillBtn, Stage3Dot, Stage3Num, Stage3Label, "Schedule & Billing", false),
        };

        var infoBg = BrushOf("KoInfoBrush");
        var infoSoft = BrushOf("KoInfoSoftBrush");
        var successBg = BrushOf("KoSuccessBrush");
        var successSoft = BrushOf("KoSuccessSoftBrush");
        var onAccentFg = BrushOf("TextOnAccentFillColorPrimaryBrush");
        var subtleBg = BrushOf("SubtleFillColorSecondaryBrush");
        var mutedFg = BrushOf("TextFillColorSecondaryBrush");
        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));

        foreach (var (num, btn, dot, numTxt, labelTxt, label, done) in stages)
        {
            labelTxt.Text = label.Length > 20 ? label[..19] + "…" : label;
            var isCurrent = _currentStage == num;
            var isCompleted = done && num < _currentStage;

            btn.Background = isCurrent ? infoSoft : (isCompleted ? successSoft : transparent);
            btn.BorderBrush = isCurrent ? infoBg : (isCompleted ? successBg : BrushOf("CardStrokeColorDefaultBrush"));
            btn.BorderThickness = new Thickness(isCurrent ? 1.5 : 1);

            if (isCurrent)
            {
                dot.Background = infoBg;
                numTxt.Foreground = onAccentFg;
                numTxt.Text = num.ToString();
                labelTxt.Foreground = infoBg;
            }
            else if (isCompleted)
            {
                dot.Background = successBg;
                numTxt.Foreground = onAccentFg;
                numTxt.Text = "✓";
                labelTxt.Foreground = successBg;
            }
            else
            {
                dot.Background = subtleBg;
                numTxt.Foreground = mutedFg;
                numTxt.Text = num.ToString();
                labelTxt.Foreground = mutedFg;
            }
        }

        GoToStage3Button.IsEnabled = CanEnterStage3;
    }

    // ======================== STAGE 1: FULL-CANVAS STUDENT SPOTLIGHT ========================

    private void RenderStudentProgramChips()
    {
        StudentProgramChipsPanel.Children.Clear();
        var codes = new List<string> { "all" };
        foreach (var c in _options?.Courses ?? [])
        {
            if (!string.IsNullOrWhiteSpace(c.Code) && !codes.Contains(c.Code, StringComparer.OrdinalIgnoreCase))
            {
                codes.Add(c.Code);
            }
        }
        foreach (var s in _allStudents)
        {
            if (!string.IsNullOrWhiteSpace(s.CourseCode) && !codes.Contains(s.CourseCode, StringComparer.OrdinalIgnoreCase))
            {
                codes.Add(s.CourseCode);
            }
        }

        foreach (var code in codes.Take(10))
        {
            var isActive = string.Equals(_studentProgramFilter, code, StringComparison.OrdinalIgnoreCase);
            var captured = code;
            var btn = new Button
            {
                Height = 28,
                Padding = new Thickness(11, 0, 11, 0),
                CornerRadius = new CornerRadius(14),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Content = code == "all" ? "All Programs" : code,
                Background = BrushOf(isActive ? "KoInfoBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(isActive ? "KoInfoBrush" : "CardStrokeColorDefaultBrush"),
                Foreground = BrushOf(isActive ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"),
            };
            btn.Click += (_, _) =>
            {
                _studentProgramFilter = captured;
                RenderStudentProgramChips();
                RenderStudentCards();
            };
            StudentProgramChipsPanel.Children.Add(btn);
        }
    }

    private async void StudentSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var q = StudentSearchBox.Text.Trim();
        ClearStudentSearchBtn.Visibility = string.IsNullOrEmpty(q) ? Visibility.Collapsed : Visibility.Visible;
        _studentSearchCts?.Cancel();

        if (q.Length < 2)
        {
            _serverSearchStudents = null;
            StudentSearchRing.IsActive = false;
            StudentSearchRing.Visibility = Visibility.Collapsed;
            RenderStudentCards();
            return;
        }

        var cts = new CancellationTokenSource();
        _studentSearchCts = cts;
        StudentSearchRing.IsActive = true;
        StudentSearchRing.Visibility = Visibility.Visible;

        try
        {
            await Task.Delay(200, cts.Token);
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

        RenderStudentCards();
    }

    private async void StudentSearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        var top = GetFilteredStudents().FirstOrDefault();
        if (top is not null)
        {
            e.Handled = true;
            await SelectStudentAsync(top, advanceToStage2: true);
        }
    }

    private void ClearStudentSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        StudentSearchBox.Text = string.Empty;
        StudentSearchBox.Focus(FocusState.Programmatic);
    }

    private List<EnrollmentStudentOptionDto> GetFilteredStudents()
    {
        var q = StudentSearchBox.Text.Trim();
        var source = _serverSearchStudents ?? _allStudents;
        IEnumerable<EnrollmentStudentOptionDto> filtered = source;

        if (!string.Equals(_studentProgramFilter, "all", StringComparison.OrdinalIgnoreCase))
        {
            filtered = filtered.Where(s => string.Equals(s.CourseCode, _studentProgramFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(q))
        {
            filtered = filtered.Where(s =>
                s.FullName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || s.StudentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                || s.CourseCode.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        return filtered.Take(24).ToList();
    }

    private void RenderStudentCards()
    {
        StudentCardsGrid.Children.Clear();
        StudentCardsGrid.RowDefinitions.Clear();
        StudentCardsGrid.ColumnDefinitions.Clear();
        StudentCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        StudentCardsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var q = StudentSearchBox.Text.Trim();
        var matches = GetFilteredStudents();
        StudentResultsCountText.Text = matches.Count == 0
            ? "No matches"
            : $"{matches.Count} student{(matches.Count == 1 ? "" : "s")} · Press Enter or click to enroll";

        if (matches.Count == 0)
        {
            StudentCardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var empty = new Border
            {
                Padding = new Thickness(24, 24, 24, 24),
                CornerRadius = new CornerRadius(10),
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE721", FontSize = 24, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                        new TextBlock { Text = "No matching students found", FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = "Try clearing the filter or click 'Register Walk-In Student' above to add a new student.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center },
                    },
                },
            };
            Grid.SetRow(empty, 0);
            Grid.SetColumnSpan(empty, 2);
            StudentCardsGrid.Children.Add(empty);
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var totalRows = (matches.Count + 1) / 2;
        for (var r = 0; r < totalRows; r++)
        {
            StudentCardsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var i = 0; i < matches.Count; i++)
        {
            var student = matches[i];
            var isSelected = _selectedStudent is not null && string.Equals(_selectedStudent.Id, student.Id, StringComparison.OrdinalIgnoreCase);

            var cardBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(14, 12, 14, 12),
                CornerRadius = new CornerRadius(10),
                Background = BrushOf(isSelected ? "KoSuccessSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(isSelected ? "KoSuccessBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            };

            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var avatar = new PersonPicture { Width = 40, Height = 40, DisplayName = student.FullName, VerticalAlignment = VerticalAlignment.Center };

            var info = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, student.FullName, q, fontSize: 14, baseWeight: FontWeights.Bold));

            var pills = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            pills.Children.Add(new Border
            {
                Padding = new Thickness(6, 1, 6, 2),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                Child = EnterpriseVisualHelper.BuildHighlightedText(this, student.StudentId, q, fontSize: 11, baseWeight: FontWeights.SemiBold, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: mono),
            });
            if (!string.IsNullOrWhiteSpace(student.CourseCode))
            {
                pills.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, student.CourseCode, q));
            }
            pills.Children.Add(BuildMiniBadge($"Year {student.AcademicYear}", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"));
            info.Children.Add(pills);

            var ctaBadge = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(isSelected ? "KoSuccessBrush" : "KoInfoSoftBrush"),
                Child = new FontIcon
                {
                    Glyph = isSelected ? "\uE73E" : "\uE72A",
                    FontSize = 12,
                    Foreground = BrushOf(isSelected ? "TextOnAccentFillColorPrimaryBrush" : "KoInfoBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };

            Grid.SetColumn(avatar, 0);
            Grid.SetColumn(info, 1);
            Grid.SetColumn(ctaBadge, 2);
            g.Children.Add(avatar);
            g.Children.Add(info);
            g.Children.Add(ctaBadge);
            cardBtn.Content = g;

            var captured = student;
            cardBtn.Click += async (_, _) => await SelectStudentAsync(captured, advanceToStage2: true);

            Grid.SetRow(cardBtn, i / 2);
            Grid.SetColumn(cardBtn, i % 2);
            StudentCardsGrid.Children.Add(cardBtn);
        }
    }

    private async Task SelectStudentByIdAsync(
        string studentRecordId,
        string? fallbackName = null,
        string? fallbackStudentNo = null,
        string? fallbackCourseId = null,
        string? fallbackCourseCode = null,
        int? overrideYearLevel = null,
        bool advanceToStage2 = true)
    {
        var existing = _allStudents.FirstOrDefault(s =>
            string.Equals(s.Id, studentRecordId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.StudentId, studentRecordId, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            var ctxRes = await _service.GetIntakeStudentContextAsync(studentRecordId);
            if (ctxRes.IsSuccess && ctxRes.Data is { } ctx)
            {
                existing = new EnrollmentStudentOptionDto(ctx.Id, ctx.StudentId, ctx.FullName, ctx.CourseId, ctx.CourseCode, overrideYearLevel ?? ctx.AcademicYear);
                _allStudents.Insert(0, existing);
            }
            else if (!string.IsNullOrWhiteSpace(fallbackName))
            {
                existing = new EnrollmentStudentOptionDto(
                    studentRecordId,
                    fallbackStudentNo ?? studentRecordId,
                    fallbackName,
                    fallbackCourseId ?? "",
                    fallbackCourseCode ?? "",
                    overrideYearLevel ?? 1);
            }
        }

        if (existing is not null)
        {
            await SelectStudentAsync(existing, overrideYearLevel, advanceToStage2);
        }
    }

    private async Task SelectStudentAsync(EnrollmentStudentOptionDto student, int? overrideYearLevel = null, bool advanceToStage2 = true)
    {
        var changingStudent = _selectedStudent is null || !string.Equals(_selectedStudent.Id, student.Id, StringComparison.OrdinalIgnoreCase);
        _selectedStudent = student;
        DraftRecoveryBar.IsOpen = false;

        if (changingStudent)
        {
            _selectedSubjects.Clear();
            _loadedSectionsBySubject.Clear();
            _activeConflicts = [];
            _calculatedFees = null;
            _userEditedDownpayment = false;
        }

        _suppressEvents = true;
        if (!string.IsNullOrWhiteSpace(student.CourseId))
        {
            SelectComboByTag(CourseComboBox, student.CourseId);
        }
        var year = overrideYearLevel ?? Math.Max(1, student.AcademicYear);
        SelectComboByTag(YearLevelComboBox, year.ToString());
        UpdateIntakeCategoryVisibility();
        UpdateTermHeaderBadge();
        _suppressEvents = false;

        RenderStudentRibbon();

        // Seamlessly enter Stage 2 right away while context & catalog hydrate in parallel!
        if (advanceToStage2)
        {
            await GoToStageAsync(2);
        }

        var ctxTask = LoadStudentContextAsync();
        var catTask = LoadCatalogSubjectsAsync();
        await Task.WhenAll(ctxTask, catTask);

        UpdateStageChrome();
        RenderStudentRibbon();
        RenderAssessmentViews();
        PersistDraftIfArmed();
    }

    private async Task LoadStudentContextAsync()
    {
        if (_selectedStudent is null) return;
        var res = await _service.GetIntakeStudentContextAsync(_selectedStudent.Id);
        if (!res.IsSuccess || res.Data is null) return;

        _studentContext = res.Data;
        _suppressEvents = true;
        if (!string.IsNullOrWhiteSpace(_studentContext.CourseId))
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

        UpdateTuitionPermissionControls();
        UpdatePeriodBadge();
        RenderStudentRibbon();
        RenderStage3ChecklistAndOverrides();
    }

    private async void QuickRegisterStudentButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new QuickCreateStudentDialog(_options?.Courses ?? []) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary && dlg.CreatedStudent is { } created)
        {
            _allStudents.Insert(0, created);
            _serverSearchStudents = null;
            StudentSearchBox.Text = string.Empty;
            ShowFeedback(InfoBarSeverity.Success, $"Registered {created.FullName} ({created.StudentId}) — ready to pick subjects.");
            await SelectStudentAsync(created, advanceToStage2: true);
        }
    }

    // ======================== STAGE 2: STUDENT RIBBON & DUAL-PANE SUBJECT STUDIO ========================

    private void RenderStudentRibbon()
    {
        if (_selectedStudent is null) return;

        SelectedStudentAvatar.DisplayName = _selectedStudent.FullName;
        SelectedStudentNameText.Text = _selectedStudent.FullName;
        RibbonAccentBar.Background = BrushOf(HasDuplicateEnrollment ? "KoDangerBrush" : "KoSuccessBrush");

        SelectedStudentBadgesPanel.Children.Clear();
        SelectedStudentBadgesPanel.Children.Add(BuildMiniBadge($"ID {_selectedStudent.StudentId}", "KoSurfaceSubtleBrush", "TextFillColorPrimaryBrush"));
        var progCode = GetSelectedCourseCode();
        if (!string.IsNullOrWhiteSpace(progCode))
        {
            SelectedStudentBadgesPanel.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, progCode));
        }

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
            ChecklistProgressBar.Foreground = BrushOf(chk.ProgressPercentage >= 75 ? "KoSuccessBrush" : (chk.ProgressPercentage >= 40 ? "KoInfoBrush" : "KoWarningBrush"));
            ChecklistSummaryText.Text = $"{chk.ProgressPercentage:0.#}% · {chk.CompletedSubjectsCount} passed";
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
                ? $"{blockingHolds} blocking hold(s) require an audited override in Schedule & Billing ({string.Join("; ", titles)})."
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
        if (!IsLoaded || _suppressEvents) return;
        _isDirty = true;
        UpdateTermHeaderBadge();
        UpdateIntakeCategoryVisibility();

        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        if (course is not null && course.MiscellaneousFee > 0)
        {
            _suppressEvents = true;
            MiscFeeBox.Value = course.MiscellaneousFee;
            _suppressEvents = false;
        }

        if (_selectedStudent is not null)
        {
            _loadedSectionsBySubject.Clear();
            await LoadStudentContextAsync();
            await LoadCatalogSubjectsAsync();
            RenderStudentRibbon();
            ScheduleFeeRecalc();
        }
        UpdateStageChrome();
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

    private void UpdateTuitionPermissionControls()
    {
        var canManage = CanManageTuitionFees;
        Step4DiscountCombo.IsEnabled = canManage;
        CustomDiscountPercentBox.IsEnabled = canManage;
        MiscFeeBox.IsEnabled = canManage;
        ManualOverallTuitionBox.IsEnabled = canManage;
        NewDiscountPresetButton.IsEnabled = canManage;
        AddAdditionalFeeButton.IsEnabled = canManage;
        TuitionPermissionHintText.Visibility = canManage ? Visibility.Collapsed : Visibility.Visible;
        TuitionPermissionHintText.Text = "Read-only tuition permissions: standard course rates apply automatically.";
    }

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
        await EnsureCourseRatesAsync(_catalogSubjects);
        RenderCatalogSubjects();
        RenderSelectedSubjects();
    }

    private async Task EnsureCourseRatesAsync(IEnumerable<IntakeSubjectDto> subjects)
    {
        var courseId = GetSelectedCourseId();
        if (_options?.Courses is null || string.IsNullOrWhiteSpace(courseId) || !int.TryParse(_selectedStudent?.Id, out var studentRecordId))
        {
            return;
        }

        var course = _options.Courses.FirstOrDefault(c => c.Id == courseId);
        if (course is null || course.LecPerUnit > 0)
        {
            return;
        }

        var candidates = subjects
            .Select(s => new RateProbeCandidate(
                int.TryParse(s.Id, out var probeId) ? probeId : 0, s.Code, (int)Math.Round(s.Lecture), (int)Math.Round(s.Laboratory)))
            .ToList();
        var (lec, lab) = await _service.ProbeCourseRatesAsync(
            studentRecordId, courseId, candidates, ActiveBillingConfig, _options.SchoolYear, _options.Semester);
        if (lec <= 0 && lab <= 0)
        {
            return;
        }

        var updated = _options.Courses
            .Select(c => c.Id == courseId
                ? c with { LecPerUnit = lec > 0 ? lec : c.LecPerUnit, LabPerUnit = lab > 0 ? lab : c.LabPerUnit }
                : c)
            .ToList();
        _options = _options with { Courses = updated };

        foreach (var draft in _selectedSubjects)
        {
            if (draft.LecPerUnit <= 0) draft.LecPerUnit = lec;
            if (draft.LabPerUnit <= 0) draft.LabPerUnit = lab;
        }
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
            await Task.Delay(200, cts.Token);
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
        await EnsureCourseRatesAsync(recommended);

        var added = 0;
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        foreach (var sub in recommended)
        {
            if (!int.TryParse(sub.Id, out var sid) || _selectedSubjects.Any(x => x.SubjectId == sid)) continue;
            _selectedSubjects.Add(EnrollmentSubjectDraft.FromIntakeSubject(sub, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0));
            added++;
        }

        _isDirty = true;
        RenderCatalogSubjects();
        RenderSelectedSubjects();
        UpdateStageChrome();
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
        ShowFeedback(InfoBarSeverity.Success, added > 0
            ? $"Added {added} recommended subject(s) to the study load."
            : "All recommended subjects are already in the study load.");
    }

    private void ClearLoadButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedSubjects.Clear();
        _activeConflicts = [];
        _calculatedFees = null;
        _isDirty = true;
        RenderCatalogSubjects();
        RenderSelectedSubjects();
        UpdateStageChrome();
        RenderAssessmentViews();
        PersistDraftIfArmed();
    }

    private void RenderCatalogSubjects()
    {
        CatalogSubjectsPanel.Children.Clear();
        CatalogCountText.Text = $"{_catalogSubjects.Count} available";

        var recUnadded = _catalogSubjects.Count(s => s.Recommended && int.TryParse(s.Id, out var id) && _selectedSubjects.All(x => x.SubjectId != id));
        LoadRecommendedBtnText.Text = recUnadded > 0 ? $"Add All Recommended ({recUnadded})" : "Add All Recommended";

        if (_catalogSubjects.Count == 0)
        {
            CatalogSubjectsPanel.Children.Add(new Border
            {
                Padding = new Thickness(16, 20, 16, 20),
                CornerRadius = new CornerRadius(8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                Child = new TextBlock
                {
                    Text = "No subjects match the current filter or search term. Try switching to 'All Subjects'.",
                    FontSize = 12.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            });
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == GetSelectedCourseId());
        var lecRate = course?.LecPerUnit ?? 0;
        var labRate = course?.LabPerUnit ?? 0;

        foreach (var sub in _catalogSubjects)
        {
            if (!int.TryParse(sub.Id, out var sid)) continue;
            var isAdded = _selectedSubjects.Any(x => x.SubjectId == sid);

            var (estLec, estLab, _) = EnrollmentSubjectDraft.ComputeSubjectFee(
                sub.Code, (int)Math.Round(sub.Lecture), (int)Math.Round(sub.Laboratory),
                false, false, null, null,
                sub.LecPerUnit > 0 ? sub.LecPerUnit : lecRate,
                sub.LabPerUnit > 0 ? sub.LabPerUnit : labRate,
                ActiveBillingConfig);
            var estFee = estLec + estLab;

            // Entire catalog card is a 1-click toggle button!
            var cardBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Background = BrushOf(isAdded ? "KoSuccessSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(isAdded ? "KoSuccessBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(isAdded ? 1.5 : 1),
            };

            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };

            // Top: Code pill + full title
            var head = new Grid { ColumnSpacing = 8 };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var codePill = new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf(isAdded ? "KoSuccessBrush" : "KoInfoSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = sub.Code,
                    FontFamily = mono,
                    FontSize = 11.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = BrushOf(isAdded ? "TextOnAccentFillColorPrimaryBrush" : "KoInfoBrush"),
                },
            };
            var titleTxt = new TextBlock
            {
                Text = sub.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(codePill, 0);
            Grid.SetColumn(titleTxt, 1);
            head.Children.Add(codePill);
            head.Children.Add(titleTxt);
            left.Children.Add(head);

            // Bottom meta pills (units, year/sem, price, smart badges)
            var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            meta.Children.Add(BuildMiniBadge($"{(int)sub.Lecture}L + {(int)sub.Laboratory}Lab ({sub.Units:0.#}u)", "KoSurfaceSubtleBrush", "TextFillColorPrimaryBrush"));
            if (estFee > 0)
            {
                meta.Children.Add(BuildMiniBadge($"₱{estFee:N0}", "KoSurfaceSubtleBrush", "KoSuccessBrush"));
            }
            if (sub.Recommended) meta.Children.Add(BuildIconBadge("\uE734", "Recommended", "KoSuccessSoftBrush", "KoSuccessBrush"));
            if (sub.IsFailedRetake) meta.Children.Add(BuildIconBadge("\uE72C", "Retake", "KoWarningSoftBrush", "KoWarningBrush"));
            if (sub.AlreadyPassed) meta.Children.Add(BuildIconBadge("\uE73E", "Passed", "KoInfoSoftBrush", "KoInfoBrush"));
            if (!sub.PrerequisiteSatisfied) meta.Children.Add(BuildIconBadge("\uE7BA", $"Prereq: {sub.MissingPrerequisite}", "KoDangerSoftBrush", "KoDangerBrush"));
            if (!sub.HasClasses) meta.Children.Add(BuildIconBadge("\uE787", "No Classes", "KoWarningSoftBrush", "KoWarningBrush"));
            left.Children.Add(meta);

            var togglePill = new Border
            {
                Padding = new Thickness(10, 5, 10, 5),
                CornerRadius = new CornerRadius(14),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(isAdded ? "KoSuccessBrush" : "KoInfoSoftBrush"),
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = isAdded ? "\uE73E" : "\uE710", FontSize = 11, Foreground = BrushOf(isAdded ? "TextOnAccentFillColorPrimaryBrush" : "KoInfoBrush") },
                        new TextBlock { Text = isAdded ? "In Load" : "Add", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(isAdded ? "TextOnAccentFillColorPrimaryBrush" : "KoInfoBrush") },
                    },
                },
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(togglePill, 1);
            g.Children.Add(left);
            g.Children.Add(togglePill);
            cardBtn.Content = g;

            var captured = sub;
            cardBtn.Click += (_, _) =>
            {
                var existing = _selectedSubjects.FirstOrDefault(x => x.SubjectId == sid);
                if (existing is not null)
                {
                    _selectedSubjects.Remove(existing);
                }
                else
                {
                    _selectedSubjects.Add(EnrollmentSubjectDraft.FromIntakeSubject(captured, lecRate, labRate));
                }
                _isDirty = true;
                RenderCatalogSubjects();
                RenderSelectedSubjects();
                UpdateStageChrome();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            CatalogSubjectsPanel.Children.Add(cardBtn);
        }
    }

    private void RenderSelectedSubjects()
    {
        SelectedSubjectsListPanel.Children.Clear();
        var totalUnits = TotalSelectedUnits;
        var unitCap = _studentContext?.RecommendedUnitCap ?? 24;

        SelectedLoadSummaryText.Text = _selectedSubjects.Count == 0
            ? "Pick subjects on the left to build the load"
            : $"{_selectedSubjects.Count} subject{(_selectedSubjects.Count == 1 ? "" : "s")} · Adjust units, modular, or billing";

        SelectedLoadUnitsBadge.Text = $"{totalUnits} / {unitCap} units";
        SelectedLoadUnitsPill.Background = BrushOf(totalUnits > unitCap ? "KoWarningSoftBrush" : (totalUnits > 0 ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush"));
        SelectedLoadUnitsBadge.Foreground = BrushOf(totalUnits > unitCap ? "KoWarningBrush" : (totalUnits > 0 ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"));

        LoadUnitsProgressBar.Maximum = unitCap;
        LoadUnitsProgressBar.Value = Math.Min(totalUnits, unitCap);
        LoadUnitsProgressBar.Foreground = BrushOf(totalUnits > unitCap ? "KoWarningBrush" : "KoSuccessBrush");

        var lecU = _selectedSubjects.Sum(s => s.EnrolledLectureUnits);
        var labU = _selectedSubjects.Sum(s => s.EnrolledLaboratoryUnits);
        var modC = _selectedSubjects.Count(s => s.IsModular);
        var exclC = _selectedSubjects.Count(s => s.ExcludeFromTuition);
        LoadUnitChipsPanel.Children.Clear();
        LoadUnitChipsPanel.Children.Add(BuildMiniBadge($"{lecU} Lec", "KoInfoSoftBrush", "KoInfoBrush"));
        if (labU > 0) LoadUnitChipsPanel.Children.Add(BuildMiniBadge($"{labU} Lab", "KoWarningSoftBrush", "KoWarningBrush"));
        if (modC > 0) LoadUnitChipsPanel.Children.Add(BuildMiniBadge($"{modC} Modular", "KoInfoSoftBrush", "KoInfoBrush"));
        if (exclC > 0) LoadUnitChipsPanel.Children.Add(BuildMiniBadge($"{exclC} Excluded", "KoDangerSoftBrush", "KoDangerBrush"));

        if (_selectedSubjects.Count == 0)
        {
            SelectedSubjectsListPanel.Children.Add(new Border
            {
                Padding = new Thickness(18, 26, 18, 26),
                CornerRadius = new CornerRadius(10),
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE82D", FontSize = 26, Foreground = BrushOf("KoInfoBrush") },
                        new TextBlock { Text = "Study load is empty", FontSize = 14, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock
                        {
                            Text = "Click 'Add All Recommended' on the left for a regular load, or tap individual subjects to build a custom or retake schedule.",
                            FontSize = 12,
                            Foreground = BrushOf("TextFillColorSecondaryBrush"),
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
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

            var accentBarKey = item.ExcludeFromTuition
                ? "KoDangerBrush"
                : (item.IsModular ? "KoInfoBrush" : (item.HasCustomUnits ? "KoWarningBrush" : "KoSuccessBrush"));
            var cardBgKey = item.ExcludeFromTuition
                ? "KoDangerSoftBrush"
                : (item.IsModular ? "KoInfoSoftBrush" : (item.HasCustomUnits ? "KoWarningSoftBrush" : "CardBackgroundFillColorDefaultBrush"));

            var card = new Border
            {
                Padding = new Thickness(10, 10, 12, 10),
                CornerRadius = new CornerRadius(8),
                Background = BrushOf(cardBgKey),
                BorderBrush = BrushOf(item.HasCustomUnits || item.IsModular || item.ExcludeFromTuition ? accentBarKey : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };

            var layout = new Grid { ColumnSpacing = 10 };
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftBar = new Border { Width = 4, CornerRadius = new CornerRadius(2), Background = BrushOf(accentBarKey) };
            var stack = new StackPanel { Spacing = 8 };

            // Line 1: Code pill + full title + bold price + remove
            var topRow = new Grid { ColumnSpacing = 8 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleGrid = new Grid { ColumnSpacing = 7 };
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var codePill = new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf(item.IsModular ? "KoInfoBrush" : "KoInfoSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.Code,
                    FontFamily = mono,
                    FontSize = 11.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = BrushOf(item.IsModular ? "TextOnAccentFillColorPrimaryBrush" : "KoInfoBrush"),
                },
            };
            var titleTxt = new TextBlock
            {
                Text = item.Title,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(codePill, 0);
            Grid.SetColumn(titleTxt, 1);
            titleGrid.Children.Add(codePill);
            titleGrid.Children.Add(titleTxt);

            FrameworkElement feeElem = item.ExcludeFromTuition
                ? BuildIconBadge("\uE8EC", "Free · ₱0", "KoDangerSoftBrush", "KoDangerBrush")
                : new TextBlock
                {
                    Text = $"₱{item.ComputedTotalFee:N2}",
                    FontFamily = mono,
                    FontSize = 13.5,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = BrushOf(item.IsModular ? "KoInfoBrush" : "KoSuccessBrush"),
                };

            var captured = item;
            var removeBtn = new Button
            {
                Padding = new Thickness(6, 4, 6, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoDangerSoftBrush"),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                Content = new FontIcon { Glyph = "\uE711", FontSize = 10.5, Foreground = BrushOf("KoDangerBrush") },
            };
            ToolTipService.SetToolTip(removeBtn, "Remove subject");
            removeBtn.Click += (_, _) =>
            {
                _selectedSubjects.Remove(captured);
                _isDirty = true;
                RenderCatalogSubjects();
                RenderSelectedSubjects();
                UpdateStageChrome();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            Grid.SetColumn(titleGrid, 0);
            Grid.SetColumn(feeElem, 1);
            Grid.SetColumn(removeBtn, 2);
            topRow.Children.Add(titleGrid);
            topRow.Children.Add(feeElem);
            topRow.Children.Add(removeBtn);
            stack.Children.Add(topRow);

            // Line 2: Clear inline actions (Section, Units/Lab-Only/Lec-Only, Modular, Exclude)
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

            // Inline Section Quick-Picker right on the card!
            var secBg = item.ClassId.HasValue ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush";
            var secFg = item.ClassId.HasValue ? "KoSuccessBrush" : "TextFillColorSecondaryBrush";
            var secBtn = new Button
            {
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(secBg),
                BorderBrush = BrushOf(item.ClassId.HasValue ? "KoSuccessBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE787", FontSize = 10, Foreground = BrushOf(secFg) },
                        new TextBlock { Text = item.ClassId.HasValue ? item.SectionLabel : "Section", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(secFg) },
                        new FontIcon { Glyph = "\uE70D", FontSize = 8, Foreground = BrushOf(secFg) },
                    },
                },
            };
            ToolTipService.SetToolTip(secBtn, "Optional: pick a class section now or auto-assign in the next step");
            secBtn.Click += async (_, _) => await OpenSectionFlyoutAsync(captured, secBtn);
            controls.Children.Add(secBtn);

            // Units / Mode button (Lab Only / Lec Only / Custom)
            var unitGlyph = item.UnitModeKey == "lab_only" ? "\uE945" : (item.UnitModeKey == "lecture_only" ? "\uE82D" : "\uE70F");
            var unitsBtn = new Button
            {
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(item.HasCustomUnits ? "KoWarningSoftBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(item.HasCustomUnits ? "KoWarningBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new FontIcon { Glyph = unitGlyph, FontSize = 10.5, Foreground = BrushOf(item.HasCustomUnits ? "KoWarningBrush" : "TextFillColorSecondaryBrush") },
                        new TextBlock { Text = item.UnitModeBadgeText, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(item.HasCustomUnits ? "KoWarningBrush" : "TextFillColorPrimaryBrush") },
                    },
                },
            };
            ToolTipService.SetToolTip(unitsBtn, "Configure Full, Lab Only, Lec Only, or Custom units & fee overrides");
            unitsBtn.Click += async (_, _) => await OpenUnitEditorAsync(captured);
            controls.Children.Add(unitsBtn);

            // Modular toggle button
            var modBtn = new Button
            {
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(item.IsModular ? "KoInfoBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(item.IsModular ? "KoInfoBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE736", FontSize = 10.5, Foreground = BrushOf(item.IsModular ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") },
                        new TextBlock { Text = item.IsModular ? "Modular +" : "Modular", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(item.IsModular ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") },
                    },
                },
            };
            ToolTipService.SetToolTip(modBtn, $"Toggle Modular Learning Mode (+₱{ActiveBillingConfig.ModularFee:N0}, non-discounted)");
            modBtn.Click += (_, _) =>
            {
                captured.IsModular = !captured.IsModular;
                _isDirty = true;
                RenderSelectedSubjects();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };
            controls.Children.Add(modBtn);

            // Exclude toggle button
            var exclBtn = new Button
            {
                IsEnabled = CanManageTuitionFees,
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(item.ExcludeFromTuition ? "KoDangerBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(item.ExcludeFromTuition ? "KoDangerBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new FontIcon { Glyph = item.ExcludeFromTuition ? "\uE73E" : "\uE8EC", FontSize = 10.5, Foreground = BrushOf(item.ExcludeFromTuition ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") },
                        new TextBlock { Text = item.ExcludeFromTuition ? "Excluded" : "Exclude", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(item.ExcludeFromTuition ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") },
                    },
                },
            };
            ToolTipService.SetToolTip(exclBtn, "Exclude this subject from tuition billing (₱0.00)");
            exclBtn.Click += (_, _) =>
            {
                captured.ExcludeFromTuition = !captured.ExcludeFromTuition;
                _isDirty = true;
                RenderSelectedSubjects();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };
            controls.Children.Add(exclBtn);

            stack.Children.Add(controls);

            Grid.SetColumn(leftBar, 0);
            Grid.SetColumn(stack, 1);
            layout.Children.Add(leftBar);
            layout.Children.Add(stack);
            card.Child = layout;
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
            UpdateStageChrome();
            ScheduleFeeRecalc();
            PersistDraftIfArmed();
        }
    }

    // ======================== STAGE 3: SCHEDULE, SECTIONS & BILLING STUDIO ========================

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

        foreach (var sub in _selectedSubjects)
        {
            if (sub.ClassId.HasValue && _loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs))
            {
                var match = secs.FirstOrDefault(s => int.TryParse(s.Id, out var cid) && cid == sub.ClassId.Value);
                if (match is not null) ApplySectionToDraft(sub, match);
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
                Text = "Click any subject chip below to assign a class section",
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
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoInfoSoftBrush"),
                BorderBrush = BrushOf("KoInfoBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE8FD", FontSize = 10.5, Foreground = BrushOf("KoInfoBrush") },
                        new TextBlock { Text = $"{blockName} ({matchCount})", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoInfoBrush") },
                    },
                },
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
                RebuildTimetable();
                RenderStage3SectionChips();
                RenderStage3ChecklistAndOverrides();
                RenderSelectedSubjects();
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
        RebuildTimetable();
        RenderStage3SectionChips();
        RenderStage3ChecklistAndOverrides();
        RenderSelectedSubjects();
        PersistDraftIfArmed();
        ShowFeedback(InfoBarSeverity.Success, $"Auto-assigned conflict-free class sections for {assigned} subject(s).");
    }

    private void RenderStage3SectionChips()
    {
        Stage3SectionChipsPanel.Children.Clear();
        _stage3SectionChipButtons.Clear();

        var assignedCount = _selectedSubjects.Count(s => s.ClassId.HasValue);
        SectionAssignProgressText.Text = $"· {assignedCount} of {_selectedSubjects.Count} assigned · Click any chip or timetable block to swap";

        var mono = new FontFamily("Cascadia Mono, Consolas");
        for (var i = 0; i < _selectedSubjects.Count; i++)
        {
            var sub = _selectedSubjects[i];
            var key = sub.SubjectId.ToString();
            var hasClash = _activeConflicts.Any(c => c.SubjectAKey == key || c.SubjectBKey == key);
            var bgKey = hasClash ? "KoDangerSoftBrush" : (sub.ClassId.HasValue ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
            var fgKey = hasClash ? "KoDangerBrush" : (sub.ClassId.HasValue ? "KoSuccessBrush" : "KoWarningBrush");

            var captured = sub;
            var btn = new Button
            {
                Padding = new Thickness(10, 5, 10, 5),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(bgKey),
                BorderBrush = BrushOf(fgKey),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock { Text = sub.Code, FontFamily = mono, FontSize = 11.5, FontWeight = FontWeights.Bold, Foreground = BrushOf(fgKey) },
                        new TextBlock { Text = sub.ClassId.HasValue ? sub.SectionLabel : "Pick", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey) },
                        new FontIcon { Glyph = "\uE70D", FontSize = 8.5, Foreground = BrushOf(fgKey) },
                    },
                },
            };
            ToolTipService.SetToolTip(btn, $"{sub.Code} — {sub.Title}\n{(sub.ClassId.HasValue ? $"{sub.ScheduleSummary} · {sub.Instructor}" : "No section assigned")}");
            btn.PointerEntered += (_, _) => CreateTimetable.SetHighlightedSubject(key);
            btn.PointerExited += (_, _) => CreateTimetable.SetHighlightedSubject(null);
            btn.Click += async (_, _) => await OpenSectionFlyoutAsync(captured, btn);
            _stage3SectionChipButtons[sub.SubjectId] = btn;
            Stage3SectionChipsPanel.Children.Add(btn);
        }
    }

    private async Task OpenSectionFlyoutAsync(EnrollmentSubjectDraft sub, Button anchor)
    {
        await EnsureSelectedSectionsLoadedAsync();
        var secs = _loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var list) ? list : [];
        var otherInputs = BuildTimetableInputs(excludeSubjectId: sub.SubjectId);

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var root = new StackPanel { Width = 330, Spacing = 6 };
        root.Children.Add(new TextBlock
        {
            Text = $"{sub.Code} — Choose Class Section",
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 4),
        });

        if (secs.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "No active class sections found for this subject in the current term.",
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
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf(isCurrent ? "KoSuccessSoftBrush" : (clashes.Count > 0 ? "KoDangerSoftBrush" : "CardBackgroundFillColorDefaultBrush")),
                    BorderBrush = BrushOf(isCurrent ? "KoSuccessBrush" : (clashes.Count > 0 ? "KoDangerBrush" : "CardStrokeColorDefaultBrush")),
                };

                var content = new StackPanel { Spacing = 2 };
                var slots = sec.MaxSlots > 0 ? $"{sec.EnrolledCount}/{sec.MaxSlots} seats" : "Unlimited";
                content.Children.Add(new TextBlock
                {
                    Text = $"{(isCurrent ? "✓ " : "")}Section {sec.Section} · {slots}{(sec.IsFull ? " [FULL]" : "")}",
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
                    RenderStage3SectionChips();
                    RenderStage3ChecklistAndOverrides();
                    RenderSelectedSubjects();
                    PersistDraftIfArmed();
                };
                root.Children.Add(btn);
            }
        }

        var unassignBtn = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Content = "Leave Unassigned", Margin = new Thickness(0, 4, 0, 0) };
        unassignBtn.Click += (_, _) =>
        {
            ApplySectionToDraft(sub, null);
            _isDirty = true;
            flyout.Hide();
            RebuildTimetable();
            RenderStage3SectionChips();
            RenderStage3ChecklistAndOverrides();
            RenderSelectedSubjects();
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
        foreach (var (sid, btn) in _stage3SectionChipButtons)
        {
            var match = !string.IsNullOrEmpty(subjectKey) && string.Equals(sid.ToString(), subjectKey, StringComparison.OrdinalIgnoreCase);
            btn.Opacity = string.IsNullOrEmpty(subjectKey) || match ? 1.0 : 0.55;
        }
    }

    private async void OnTimetableSubjectClicked(string subjectKey)
    {
        if (int.TryParse(subjectKey, out var sid)
            && _selectedSubjects.FirstOrDefault(s => s.SubjectId == sid) is { } draft
            && _stage3SectionChipButtons.TryGetValue(sid, out var btn))
        {
            await OpenSectionFlyoutAsync(draft, btn);
        }
    }

    // ======================== BILLING, DISCOUNTS, FEES & READINESS ========================

    private void RenderAdditionalFees()
    {
        AdditionalFeesListPanel.Children.Clear();
        if (_additionalFees.Count == 0)
        {
            AdditionalFeesListPanel.Children.Add(new TextBlock
            {
                Text = "No custom additional fees added yet.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var fee in _additionalFees)
        {
            var row = new Border
            {
                Padding = new Thickness(9, 7, 9, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock { Text = fee.FeeName, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (fee.IsSeparateTransaction)
                left.Children.Add(BuildMiniBadge("Separate Receipt", "KoInfoSoftBrush", "KoInfoBrush"));

            var amtTxt = new TextBlock { Text = $"₱{fee.Amount:N2}", FontFamily = mono, FontSize = 12.5, FontWeight = FontWeights.Bold, Foreground = BrushOf("KoWarningBrush"), VerticalAlignment = VerticalAlignment.Center };

            var captured = fee;
            var delBtn = new Button
            {
                Padding = new Thickness(6, 4, 6, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoDangerSoftBrush"),
                BorderThickness = new Thickness(0),
                IsEnabled = CanManageTuitionFees,
                Content = new FontIcon { Glyph = "\uE74D", FontSize = 10.5, Foreground = BrushOf("KoDangerBrush") },
            };
            delBtn.Click += (_, _) =>
            {
                _additionalFees.Remove(captured);
                _isDirty = true;
                RenderAdditionalFees();
                ScheduleFeeRecalc();
                PersistDraftIfArmed();
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(amtTxt, 1);
            Grid.SetColumn(delBtn, 2);
            g.Children.Add(left);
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

    private void Step4DiscountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        var selectedTag = (Step4DiscountCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        var allDiscounts = _studentContext?.Discounts ?? _options?.Discounts ?? [];
        var match = allDiscounts.FirstOrDefault(d => string.Equals(d.Id, selectedTag, StringComparison.OrdinalIgnoreCase));
        _suppressEvents = true;
        CustomDiscountPercentBox.Value = match?.Percentage ?? 0;
        _suppressEvents = false;
        _isDirty = true;
        ScheduleFeeRecalc();
        PersistDraftIfArmed();
    }

    private void BillingField_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents) return;
        if (sender == CustomDiscountPercentBox && !string.IsNullOrEmpty(GetSelectedDiscountId()))
        {
            _suppressEvents = true;
            SelectComboByTag(Step4DiscountCombo, "");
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
        RenderAssessmentViews();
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
        RenderStage3ChecklistAndOverrides();
        PersistDraftIfArmed();
    }

    private void DraftTextField_Changed(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        _isDirty = true;
        RenderStage3ChecklistAndOverrides();
        PersistDraftIfArmed();
    }

    private async void NewDiscountPresetButton_Click(object sender, RoutedEventArgs e)
    {
        var nameBox = new TextBox { Header = "Discount / Scholarship Name *", PlaceholderText = "e.g. Academic Excellence 30%" };
        var pctBox = new NumberBox { Header = "Percentage (0–100%) *", Minimum = 0, Maximum = 100, Value = 25, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };

        var dlg = new ContentDialog
        {
            Title = "Create Discount Preset",
            PrimaryButtonText = "Create Preset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = new StackPanel { Spacing = 12, MinWidth = 340, Children = { nameBox, pctBox } },
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        var name = nameBox.Text.Trim();
        var pct = (int)Math.Round(SafeNum(pctBox));
        if (string.IsNullOrWhiteSpace(name))
        {
            ShowFeedback(InfoBarSeverity.Warning, "Discount name is required.");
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

        _suppressEvents = true;
        PopulateDiscountPicker(list, res.Data.Id);
        CustomDiscountPercentBox.Value = res.Data.Percentage;
        _suppressEvents = false;

        ScheduleFeeRecalc();
        ShowFeedback(InfoBarSeverity.Success, $"Created discount preset \"{res.Data.DisplayLabel}\".");
    }

    private void RenderStage3ChecklistAndOverrides()
    {
        ReadinessChecklistPanel.Children.Clear();
        var period = _studentContext?.EnrollmentPeriod ?? _options?.EnrollmentPeriod;
        var windowClosed = period is not null && !period.CanEnroll;
        var blockingHolds = _studentContext?.BlockingHoldsCount ?? 0;
        var fullSections = _selectedSubjects.Count(s => s.ClassId.HasValue
            && _loadedSectionsBySubject.TryGetValue(s.SubjectId, out var secs)
            && secs.Any(sec => int.TryParse(sec.Id, out var cid) && cid == s.ClassId.Value && sec.IsFull));
        var assigned = _selectedSubjects.Count(s => s.ClassId.HasValue);

        AddChecklistRow(ReadinessChecklistPanel,
            _selectedStudent is not null && !HasDuplicateEnrollment ? "ok" : "err",
            "Student & Term",
            _selectedStudent is null ? "No student selected" : $"{_selectedStudent.FullName} · {GetSelectedCourseCode()} Yr {GetSelectedYearLevel()}");

        AddChecklistRow(ReadinessChecklistPanel,
            _selectedSubjects.Count > 0 ? "ok" : "err",
            "Study Load",
            $"{_selectedSubjects.Count} subj · {TotalSelectedUnits}u ({_selectedSubjects.Count(s => s.HasCustomUnits)} custom, {_selectedSubjects.Count(s => s.IsModular)} modular)");

        AddChecklistRow(ReadinessChecklistPanel,
            _activeConflicts.Count == 0 && fullSections == 0 ? "ok" : (_activeConflicts.Count > 0 ? "err" : "warn"),
            "Schedule & Sections",
            $"{assigned}/{_selectedSubjects.Count} assigned · {_activeConflicts.Count} clash(es) · {fullSections} full");

        AddChecklistRow(ReadinessChecklistPanel,
            !windowClosed || OverrideWindowCheck.IsChecked == true ? "ok" : "err",
            "Enrollment Window",
            windowClosed ? "Window closed — override required" : (period?.PhaseLabel ?? "Open"));

        AddChecklistRow(ReadinessChecklistPanel,
            blockingHolds == 0 || (OverrideHoldsCheck.IsChecked == true && OverrideHoldsReasonBox.Text.Trim().Length >= 5) ? "ok" : "err",
            "Student Holds",
            blockingHolds == 0 ? "Cleared (0 blocking holds)" : $"{blockingHolds} blocking hold(s)");

        var needsAnyOverride = windowClosed || blockingHolds > 0 || fullSections > 0 || _activeConflicts.Count > 0;
        Step4OverridesPanel.Visibility = needsAnyOverride ? Visibility.Visible : Visibility.Collapsed;
        OverrideWindowCheck.Visibility = windowClosed ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsCheck.Visibility = blockingHolds > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsReasonBox.Visibility = blockingHolds > 0 && OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ForceOverloadCheck.Visibility = fullSections > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverrideConflictsCheck.Visibility = _activeConflicts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ======================== LIVE FEE RECALCULATION & SUMMARY VIEWS ========================

    private void ScheduleFeeRecalc()
    {
        RenderAssessmentViews();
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
            RenderAssessmentViews();
            return;
        }

        SetFeeCalcRings(true);

        int? discountId = int.TryParse(GetSelectedDiscountId(), out var did) ? did : null;
        double? customDisc = discountId.HasValue ? null : SafeNum(CustomDiscountPercentBox);
        double? manualOverall = CanManageTuitionFees && !double.IsNaN(ManualOverallTuitionBox.Value) && ManualOverallTuitionBox.Value >= 0
            ? Math.Round(ManualOverallTuitionBox.Value, 2)
            : null;

        var req = new IntakeCalculateFeesRequest(
            StudentId: sid,
            Subjects: _selectedSubjects.Select(s => s.ToApiInput()).ToList(),
            DiscountId: discountId,
            MiscellaneousFee: SafeNum(MiscFeeBox),
            SchoolYear: _options?.SchoolYear,
            Semester: GetSelectedSemester(),
            Discount: customDisc,
            AdditionalFees: _additionalFees.Select(f => f.ToApiInput()).ToList(),
            OverallTuition: manualOverall);

        var res = await _service.CalculateIntakeFeesAsync(req, ct);

        SetFeeCalcRings(false);

        if (ct.IsCancellationRequested) return;
        if (res.IsSuccess && res.Data is not null)
        {
            _calculatedFees = res.Data;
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
            if (!_userEditedDownpayment && _calculatedFees.RecommendedDownpayment > 0)
            {
                _suppressEvents = true;
                DownpaymentBox.Value = _calculatedFees.RecommendedDownpayment;
                _suppressEvents = false;
            }
        }

        RenderAssessmentViews();
        RenderSelectedSubjects();
        UpdateStageChrome();
    }

    private void SetFeeCalcRings(bool active)
    {
        Stage2FeeCalcRing.IsActive = active;
        Stage2FeeCalcRing.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        Stage3FeeCalcRing.IsActive = active;
        Stage3FeeCalcRing.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderAssessmentViews()
    {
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

        // Stage 2 Sticky Footer
        Stage2TotalTuitionText.Text = $"₱{overall:N2}";
        var miniParts = new List<string> { $"Lec ₱{grossLec:N0}", $"Lab ₱{labFee:N0}" };
        if (modFee > 0) miniParts.Add($"Mod ₱{modFee:N0}");
        miniParts.Add($"Misc ₱{misc:N0}");
        if (discAmt > 0) miniParts.Add($"Disc -₱{discAmt:N0}");
        if (addTotal > 0) miniParts.Add($"Add-ons ₱{addTotal:N0}");
        Stage2FeeMiniBreakdownText.Text = string.Join(" · ", miniParts);

        // Stage 3 Highlighted Assessment Card
        Stage3StudentBriefText.Text = _selectedStudent is null
            ? ""
            : $"{_selectedStudent.FullName} · {GetSelectedCourseCode()} Yr {GetSelectedYearLevel()} · {TotalSelectedUnits}u";
        Stage3TotalTuitionText.Text = $"₱{overall:N2}";
        Stage3DownpaymentText.Text = $"₱{SafeNum(DownpaymentBox):N2}";

        Stage3FeeBreakdownGrid.Children.Clear();
        Stage3FeeBreakdownGrid.RowDefinitions.Clear();
        Stage3FeeBreakdownGrid.ColumnDefinitions.Clear();
        Stage3FeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Stage3FeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var r = 0;
        AddFeeRow(Stage3FeeBreakdownGrid, r++, "Gross Lecture", $"₱{grossLec:N2}", glyph: "\uE82D", iconBrushKey: "KoInfoBrush");
        if (discAmt > 0) AddFeeRow(Stage3FeeBreakdownGrid, r++, $"Discount ({SafeNum(CustomDiscountPercentBox):0.#}%)", $"-₱{discAmt:N2}", "KoSuccessBrush", "\uE8EC", "KoSuccessBrush");
        AddFeeRow(Stage3FeeBreakdownGrid, r++, "Laboratory", $"₱{labFee:N2}", glyph: "\uE945", iconBrushKey: "KoWarningBrush");
        if (modFee > 0) AddFeeRow(Stage3FeeBreakdownGrid, r++, "Modular Surcharge", $"₱{modFee:N2}", "KoInfoBrush", "\uE736", "KoInfoBrush");
        AddFeeRow(Stage3FeeBreakdownGrid, r++, "Miscellaneous", $"₱{misc:N2}", glyph: "\uE71D", iconBrushKey: "TextFillColorSecondaryBrush");
        if (addTotal > 0) AddFeeRow(Stage3FeeBreakdownGrid, r++, "Additional Fees", $"₱{addTotal:N2}", "KoWarningBrush", "\uE825", "KoWarningBrush");
        if (lateFee > 0) AddFeeRow(Stage3FeeBreakdownGrid, r++, "Late Registration", $"₱{lateFee:N2}", "KoWarningBrush", "\uE7BA", "KoWarningBrush");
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
            ShowFeedback(InfoBarSeverity.Warning, "Enrollment window is closed. Check 'Override closed enrollment window' to proceed.");
            return;
        }

        var blockingHolds = _studentContext?.BlockingHoldsCount ?? 0;
        if (blockingHolds > 0 && (OverrideHoldsCheck.IsChecked != true || OverrideHoldsReasonBox.Text.Trim().Length < 5))
        {
            ShowFeedback(InfoBarSeverity.Warning, "Check 'Override blocking student holds' and enter an audit reason (at least 5 characters).");
            return;
        }

        if (_activeConflicts.Count > 0 && OverrideConflictsCheck.IsChecked != true)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Resolve schedule conflicts or check 'Override schedule time clashes' to proceed.");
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
                IntakeCategory: string.IsNullOrWhiteSpace(intakeCat) ? null : intakeCat,
                Discount: discountId.HasValue ? null : SafeNum(CustomDiscountPercentBox),
                AdditionalFees: _additionalFees.Count > 0 ? _additionalFees.Select(f => f.ToApiInput()).ToList() : null);

            var res = await _service.CreateEnrollmentAsync(req);
            if (!res.IsSuccess || res.Data is null)
            {
                ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Enrollment creation failed.");
                return;
            }

            _resilienceStore.ClearEnrollmentDraft(DraftServerId, DraftSchoolId);
            EnrollmentPageFeedback.PendingResult = ApiResult<string>.Success($"Enrolled {_selectedStudent.FullName} successfully (Assessment ₱{res.Data.OverallTuition:N2}).");
            Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(res.Data.Id, [res.Data.Id]));
        }
        finally
        {
            SubmitEnrollmentButton.IsEnabled = true;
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
            await SelectStudentByIdAsync(draft.StudentRecordId, draft.StudentDisplayName, draft.StudentIdNumber, draft.CourseId, null, draft.AcademicYear, advanceToStage2: true);
        }

        _suppressEvents = true;
        if (!string.IsNullOrWhiteSpace(draft.CourseId)) SelectComboByTag(CourseComboBox, draft.CourseId);
        SelectComboByTag(YearLevelComboBox, draft.AcademicYear.ToString());
        if (draft.Semester > 0) SelectComboByTag(SemesterComboBox, draft.Semester.ToString());
        if (!string.IsNullOrWhiteSpace(draft.IntakeCategory)) SelectComboByTag(IntakeCategoryComboBox, draft.IntakeCategory);
        SelectComboByTag(Step4DiscountCombo, draft.DiscountId ?? "");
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

        RenderCatalogSubjects();
        RenderSelectedSubjects();
        RenderAdditionalFees();
        await GoToStageAsync(Math.Clamp(draft.CurrentStep, 1, 3));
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
            CurrentStep: _currentStage);
        _resilienceStore.SaveEnrollmentDraft(record);
    }

    private async void BackToEnrollments_Click(object sender, RoutedEventArgs e)
    {
        if (_isDirty && _selectedSubjects.Count > 0)
        {
            var dlg = new ContentDialog
            {
                Title = "Leave Enrollment Studio?",
                Content = "Your progress has been saved as a local draft. You can restore it anytime when you reopen New Enrollment.",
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
            else
            {
                PersistDraftIfArmed();
            }
        }

        if (Frame is not null && Frame.CanGoBack) Frame.GoBack();
        else Frame?.Navigate(typeof(EnrollmentsPage));
    }

    // ======================== HELPERS ========================

    private string? GetSelectedCourseId() => (CourseComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();

    private string GetSelectedCourseCode()
    {
        var cid = GetSelectedCourseId();
        return _options?.Courses?.FirstOrDefault(c => c.Id == cid)?.Code ?? _selectedStudent?.CourseCode ?? "";
    }

    private int GetSelectedYearLevel() => int.TryParse((YearLevelComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var y) ? y : 1;
    private int GetSelectedSemester() => int.TryParse((SemesterComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var s) ? s : (_options?.Semester ?? 1);
    private string GetSelectedDiscountId() => (Step4DiscountCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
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

    private Border BuildIconBadge(string glyph, string text, string bgKey, string fgKey) => new()
    {
        Padding = new Thickness(7, 2, 8, 3),
        CornerRadius = new CornerRadius(4),
        Background = BrushOf(bgKey),
        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children =
            {
                new FontIcon { Glyph = glyph, FontSize = 10.5, Foreground = BrushOf(fgKey), VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey), VerticalAlignment = VerticalAlignment.Center },
            },
        },
    };

    private void AddFeeRow(Grid grid, int row, string label, string value, string? valueBrushKey = null, string? glyph = null, string? iconBrushKey = null)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        FrameworkElement leftElem;
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(new FontIcon { Glyph = glyph, FontSize = 11, Foreground = BrushOf(iconBrushKey ?? "TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = BrushOf("TextFillColorPrimaryBrush"), VerticalAlignment = VerticalAlignment.Center });
            leftElem = sp;
        }
        else
        {
            leftElem = new TextBlock { Text = label, FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        }
        var v = new TextBlock
        {
            Text = value,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = valueBrushKey is not null ? BrushOf(valueBrushKey) : BrushOf("TextFillColorPrimaryBrush"),
        };
        Grid.SetRow(leftElem, row); Grid.SetColumn(leftElem, 0);
        Grid.SetRow(v, row); Grid.SetColumn(v, 1);
        grid.Children.Add(leftElem);
        grid.Children.Add(v);
    }

    private void AddChecklistRow(StackPanel panel, string status, string title, string detail)
    {
        var (glyph, bgKey, fgKey, statusPill) = status switch
        {
            "ok" => ("\uE73E", "KoSuccessSoftBrush", "KoSuccessBrush", "Ready"),
            "warn" => ("\uE7BA", "KoWarningSoftBrush", "KoWarningBrush", "Review"),
            _ => ("\uEA39", "KoDangerSoftBrush", "KoDangerBrush", "Action"),
        };
        var card = new Border
        {
            Padding = new Thickness(9, 7, 9, 7),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf(status == "ok" ? "KoSurfaceSubtleBrush" : bgKey),
            BorderBrush = BrushOf(status == "ok" ? "CardStrokeColorDefaultBrush" : fgKey),
            BorderThickness = new Thickness(1),
        };
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = BrushOf(fgKey),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new FontIcon { Glyph = glyph, FontSize = 10, Foreground = BrushOf("TextOnAccentFillColorPrimaryBrush"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold });
        textStack.Children.Add(new TextBlock { Text = detail, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

        var pill = BuildMiniBadge(statusPill, bgKey, fgKey);
        pill.VerticalAlignment = VerticalAlignment.Center;

        Grid.SetColumn(iconBox, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(pill, 2);
        row.Children.Add(iconBox);
        row.Children.Add(textStack);
        row.Children.Add(pill);
        card.Child = row;
        panel.Children.Add(card);
    }

#if DEBUG
    public async Task NavigateToStepForPreviewAsync(int step)
    {
        if (step <= 1)
        {
            await GoToStageAsync(1);
            await Task.Delay(250);
            return;
        }

        if (_selectedStudent is null && _allStudents.Count > 0)
        {
            await SelectStudentAsync(_allStudents[^1], advanceToStage2: true);
            await Task.Delay(250);
        }

        if (step >= 2 && _selectedSubjects.Count == 0)
        {
            LoadRecommendedButton_Click(this, new RoutedEventArgs());
            await Task.Delay(300);
            if (_selectedSubjects.Count >= 2)
            {
                _selectedSubjects[1].EnrolledLectureUnits = 0;
                _selectedSubjects[1].EnrolledLaboratoryUnits = 1;
                _selectedSubjects[0].IsModular = true;
            }
            RenderCatalogSubjects();
            RenderSelectedSubjects();
            await RecalculateFeesAsync();
        }

        if (step >= 3)
        {
            await EnsureSelectedSectionsLoadedAsync();
            AutoAssignSectionsButton_Click(this, new RoutedEventArgs());
            await Task.Delay(250);
            if (_additionalFees.Count == 0)
            {
                _additionalFees.Add(new EditableAdditionalFeeItem { FeeName = "Laboratory Kit & ID", Amount = 650, IsSeparateTransaction = true });
            }
            await GoToStageAsync(3);
            await Task.Delay(300);
            return;
        }

        await GoToStageAsync(2);
        await Task.Delay(250);
    }
#endif
}
