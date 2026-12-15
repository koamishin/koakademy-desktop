using System.Globalization;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Notifications;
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

public sealed partial class EnrollmentEditPage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private string _enrollmentId = string.Empty;
    private List<string> _queueIds = [];
    private EnrollmentDetailDto? _detail;
    private EnrollmentOptionsDto? _options;
    private IntakeFeeCalculationDto? _calculatedFees;

    private readonly List<EnrollmentSubjectDraft> _subjects = [];
    private readonly List<EnrollmentSubjectDraft> _removedSubjects = [];
    private readonly List<EditableAdditionalFeeItem> _additionalFees = [];
    private readonly Dictionary<int, List<IntakeSectionDto>> _loadedSectionsBySubject = [];
    private readonly Dictionary<int, Button> _sectionButtons = [];
    private List<IntakeSubjectDto> _catalogSubjects = [];
    private string _catalogFilter = "recommended";
    private IReadOnlyList<ScheduleConflictDto> _activeConflicts = [];

    private HashSet<int> _originalSubjectIds = [];
    private readonly Dictionary<int, int?> _originalSectionBySubject = [];
    private bool _suppressEvents;
    private bool _isDirty;
    private int? _highlightedSubjectId;
    private CancellationTokenSource? _catalogSearchCts;
    private CancellationTokenSource? _feeCalcCts;

    private static readonly CultureInfo PhpCulture = CultureInfo.GetCultureInfo("en-PH");

    public EnrollmentEditPage()
    {
        _suppressEvents = true;
        InitializeComponent();
        _suppressEvents = false;

        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        EditTimetable.SubjectClicked += OnEditTimetableClicked;
        EditTimetable.SubjectHovered += OnEditTimetableHovered;

        Loaded += EnrollmentEditPage_Loaded;
        Unloaded += EnrollmentEditPage_Unloaded;
        KeyDown += EnrollmentEditPage_KeyDown;
        ActualThemeChanged += EnrollmentEditPage_ActualThemeChanged;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);
    private bool IsRevisionLocked => !string.IsNullOrWhiteSpace(_detail?.ActiveRevisionId);
    private bool IsTerminalLocked => _detail is not null && (_detail.IsTerminalLocked || _detail.IsCancelled || _detail.IsTrashed);
    private bool CanManageTuitionFees => _detail?.CanManageTuitionFees ?? _options?.CanManageTuitionFees ?? true;
    private bool AreFeesEditable => CanManageTuitionFees && !IsRevisionLocked && !IsTerminalLocked;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is EnrollmentEditNavArgs args)
        {
            _enrollmentId = args.EnrollmentId;
            _queueIds = args.QueueIds ?? [_enrollmentId];
            _detail = args.InitialDetail;
        }
        else if (e.Parameter is string id)
        {
            _enrollmentId = id;
            _queueIds = [id];
        }
    }

    private void EnrollmentEditPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _catalogSearchCts?.Cancel();
        _feeCalcCts?.Cancel();
    }

    private void EnrollmentEditPage_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Match KoAkademy edit.tsx: press "/" outside inputs to open & focus Subject Catalog
        if (e.Key != (VirtualKey)191 || IsTerminalLocked) return;
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox or NumberBox or PasswordBox or RichEditBox) return;

        e.Handled = true;
        if (CatalogDrawerBorder.Visibility != Visibility.Visible)
        {
            ToggleCatalogDrawerBtn_Click(this, new RoutedEventArgs());
        }
        EditCatalogSearchBox.Focus(FocusState.Programmatic);
    }

    private void EnrollmentEditPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_detail is not null) RenderStudentIdentityBadges(_detail);
        RenderCatalogFilterPills();
        RenderCatalogList();
        RenderSubjects();
        RenderRemovedRestoreBar();
        RenderAdditionalFees();
        RenderTransactions();
        RenderHistory();
        RenderDiffRail();
    }

    private async void EnrollmentEditPage_Loaded(object sender, RoutedEventArgs e)
    {
        EditLoadingRing.IsActive = true;
        EditLoadingRing.Visibility = Visibility.Visible;

        var optTask = _service.GetOptionsAsync();
        var detTask = _service.GetDetailAsync(_enrollmentId);
        await Task.WhenAll(optTask, detTask);

        if (optTask.Result.IsSuccess) _options = optTask.Result.Data;
        if (detTask.Result.IsSuccess && detTask.Result.Data is not null) _detail = detTask.Result.Data;

        EditLoadingRing.IsActive = false;
        EditLoadingRing.Visibility = Visibility.Collapsed;

        if (_detail is null)
        {
            ShowFeedback(InfoBarSeverity.Error, "Unable to load enrollment record for editing.");
            SaveChangesButton.IsEnabled = false;
            return;
        }

        await EnsureCourseRatesAsync((_detail.Subjects ?? []).Select(s => new RateProbeCandidate(
            int.TryParse(s.SubjectId, out var probeId) ? probeId : 0,
            s.SubjectCode,
            s.SubjectLectureUnits ?? s.EnrolledLectureUnits ?? (int)Math.Round(s.Units),
            s.SubjectLaboratoryUnits ?? s.EnrolledLaboratoryUnits ?? 0)));

        HydrateFromDetail(_detail);
        await EnsureAllSectionsLoadedAsync();
        RenderQuickBlocks();
        RenderSubjects();
        RebuildTimetable();
        await RecalculateFeesAsync();
        await Task.Delay(80);
        _isDirty = false;
        UpdateLiveDiffBadge();
        RenderDiffRail();
    }

    private void HydrateFromDetail(EnrollmentDetailDto d)
    {
        _suppressEvents = true;

        HeaderIdBadgeText.Text = $"#{d.Id}";
        HeaderStatusText.Text = d.Status;
        var stLower = (d.Status ?? string.Empty).ToLowerInvariant();
        var (stBg, stFg) = stLower.Contains("enroll") || stLower.Contains("complet")
            ? ("KoSuccessSoftBrush", "KoSuccessBrush")
            : (stLower.Contains("verif")
                ? ("KoInfoSoftBrush", "KoInfoBrush")
                : (stLower.Contains("cancel") || stLower.Contains("trash")
                    ? ("KoDangerSoftBrush", "KoDangerBrush")
                    : ("KoWarningSoftBrush", "KoWarningBrush")));
        HeaderStatusBadge.Background = BrushOf(stBg);
        HeaderStatusText.Foreground = BrushOf(stFg);

        HeaderTermText.Text = $"{d.SchoolYear.Replace(" - ", "–")} · {(d.Semester == 2 ? "2nd Sem" : d.Semester == 3 ? "Summer" : "1st Sem")}";
        StudentAvatar.DisplayName = d.StudentName;
        StudentNameText.Text = d.StudentName;
        RenderStudentIdentityBadges(d);
        StudentMetaText.Text = string.IsNullOrWhiteSpace(d.Email) ? d.ProgramTitle : $"{d.ProgramTitle} · {d.Email}";

        if (!string.IsNullOrWhiteSpace(d.Email))
        {
            NotifyStudentHintText.Text = $"Email will be sent to {d.Email}";
        }

        if (!string.IsNullOrWhiteSpace(d.ScholarshipLabel))
        {
            ScholarshipBadge.Visibility = Visibility.Visible;
            ScholarshipBadgeText.Text = d.ScholarshipLabel;
        }
        else
        {
            ScholarshipBadge.Visibility = Visibility.Collapsed;
        }

        var activeHoldsCount = (d.ActiveHolds ?? []).Count(h => string.Equals(h.Status, "active", StringComparison.OrdinalIgnoreCase));
        if (activeHoldsCount == 0)
        {
            ActiveHoldsBadge.Background = BrushOf("KoSuccessSoftBrush");
            ActiveHoldsBadgeText.Foreground = BrushOf("KoSuccessBrush");
            ActiveHoldsBadgeText.Text = "✓ No active holds";
        }
        else
        {
            ActiveHoldsBadge.Background = BrushOf("KoDangerSoftBrush");
            ActiveHoldsBadgeText.Foreground = BrushOf("KoDangerBrush");
            ActiveHoldsBadgeText.Text = $"⚠ {activeHoldsCount} active {(activeHoldsCount == 1 ? "hold" : "holds")}";
        }

        CourseComboBox.Items.Clear();
        foreach (var c in _options?.Courses ?? [])
        {
            CourseComboBox.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        SelectComboByTag(CourseComboBox, d.CourseId);
        SelectComboByTag(YearLevelComboBox, d.YearLevel.ToString());
        SelectComboByTag(SemesterComboBox, d.Semester.ToString());
        SelectComboByTag(IntakeCategoryComboBox, d.IntakeCategory ?? "");
        IntakeCategoryComboBox.Visibility = d.YearLevel == 1 ? Visibility.Visible : Visibility.Collapsed;
        RemarksBox.Text = d.Remarks ?? string.Empty;

        PopulateDiscountCombo(_options?.Discounts ?? [], d.DiscountId);
        EditDiscountPctBox.Value = d.Discount;
        EditMiscFeeBox.Value = d.MiscellaneousFee >= 0 ? d.MiscellaneousFee : 3500;
        EditDownpaymentBox.Value = d.Downpayment;
        EditManualOverallBox.Value = Math.Abs(d.AssessmentAdjustment) >= 0.01 ? d.OverallTuition : double.NaN;

        _subjects.Clear();
        _removedSubjects.Clear();
        _originalSectionBySubject.Clear();
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == d.CourseId);
        foreach (var sub in d.Subjects ?? [])
        {
            var item = EnrollmentSubjectDraft.FromDetailSubject(sub, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0);
            _subjects.Add(item);
            _originalSectionBySubject[item.SubjectId] = item.ClassId;
        }
        _originalSubjectIds = _subjects.Select(s => s.SubjectId).ToHashSet();

        _additionalFees.Clear();
        foreach (var fee in d.AdditionalFees ?? [])
        {
            _additionalFees.Add(new EditableAdditionalFeeItem
            {
                Id = int.TryParse(fee.Id, out var fid) ? fid : null,
                FeeName = fee.FeeName,
                Amount = fee.Amount,
                IsSeparateTransaction = fee.IsSeparateTransaction,
                TransactionNumber = fee.TransactionNumber,
                IsReceiptedOrSeparateLocked = fee.IsSeparateTransaction || !string.IsNullOrWhiteSpace(fee.TransactionNumber),
            });
        }

        _suppressEvents = false;
        _isDirty = false;

        ApplyGuardsAndLocks(d);
        RenderCatalogFilterPills();
        RenderSubjects();
        RenderRemovedRestoreBar();
        RenderAdditionalFees();
        RenderTransactions();
        RenderHistory();
        RenderDiffRail();
    }

    private void ApplyGuardsAndLocks(EnrollmentDetailDto d)
    {
        TerminalLockedBar.IsOpen = IsTerminalLocked;
        FinanceRevisionLockBar.IsOpen = IsRevisionLocked;

        if (d.TotalPaid > 0)
        {
            PaymentsRecordedBar.IsOpen = true;
            PaymentsRecordedBar.Severity = d.OverpaymentCredit > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Informational;
            PaymentsRecordedBar.Message = d.OverpaymentCredit > 0
                ? $"₱{d.TotalPaid:N2} already paid · Overpayment credit of ₱{d.OverpaymentCredit:N2} on record."
                : $"₱{d.TotalPaid:N2} already paid on this enrollment. Updating subjects or fees recalculates the remaining balance; reducing total below ₱{d.TotalPaid:N2} creates an overpayment credit.";
        }
        else
        {
            PaymentsRecordedBar.IsOpen = false;
        }

        var addDropClosed = d.EnrollmentPeriod is not null && !d.EnrollmentPeriod.AddDropOpen && d.EnrollmentPeriod.EnforceWindows;
        var blockingAddDropHolds = (d.ActiveHolds ?? []).Count(h =>
            string.Equals(h.Status, "active", StringComparison.OrdinalIgnoreCase)
            && h.BlocksAddDrop
            && string.Equals(h.Severity, "blocking", StringComparison.OrdinalIgnoreCase));

        OverrideWindowCheck.Visibility = addDropClosed ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsCheck.Visibility = blockingAddDropHolds > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsReasonBox.Visibility = blockingAddDropHolds > 0 && OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        GuardOverridesBanner.Visibility = (addDropClosed || blockingAddDropHolds > 0) ? Visibility.Visible : Visibility.Collapsed;

        var editable = !IsTerminalLocked;
        CourseComboBox.IsEnabled = editable;
        YearLevelComboBox.IsEnabled = editable;
        SemesterComboBox.IsEnabled = editable;
        IntakeCategoryComboBox.IsEnabled = editable;
        RemarksBox.IsEnabled = editable;
        ChangeReasonBox.IsEnabled = editable;
        NotifyStudentCheck.IsEnabled = editable;
        ToggleCatalogDrawerBtn.IsEnabled = editable;
        AutoAssignEditSectionsBtn.IsEnabled = editable;
        SaveChangesButton.IsEnabled = editable;

        var feesEditable = AreFeesEditable;
        EditDiscountCombo.IsEnabled = feesEditable;
        EditNewDiscountBtn.IsEnabled = feesEditable;
        EditDiscountPctBox.IsEnabled = feesEditable;
        EditMiscFeeBox.IsEnabled = feesEditable;
        EditDownpaymentBox.IsEnabled = feesEditable;
        EditManualOverallBox.IsEnabled = feesEditable;
        EditAddFeeButton.IsEnabled = feesEditable;
    }

    private void PopulateDiscountCombo(List<EnrollmentDiscountOptionDto> discounts, string? selectedId)
    {
        EditDiscountCombo.Items.Clear();
        EditDiscountCombo.Items.Add(new ComboBoxItem { Content = "No Discount", Tag = "" });
        foreach (var d in discounts)
        {
            EditDiscountCombo.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Id });
        }
        SelectComboByTag(EditDiscountCombo, selectedId ?? "");
    }

    // ======================== SUBJECT CATALOG DRAWER (matches SubjectPickerPanel) ========================

    private async void ToggleCatalogDrawerBtn_Click(object sender, RoutedEventArgs e)
    {
        var open = CatalogDrawerBorder.Visibility != Visibility.Visible;
        CatalogDrawerBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ToggleCatalogBtnText.Text = open ? "Hide Catalog" : "Add Subject";
        ToggleCatalogBtnIcon.Glyph = open ? "\uE70E" : "\uE710";
        if (open && _catalogSubjects.Count == 0)
        {
            await LoadCatalogAsync();
        }
    }

    private async Task LoadCatalogAsync()
    {
        var courseId = GetSelectedCourseId() ?? _detail?.CourseId;
        if (string.IsNullOrWhiteSpace(courseId)) return;

        var yr = GetSelectedYearLevel();
        var sem = GetSelectedSemester();
        EditCatalogSubtitleText.Text = $"Year {yr} · Sem {sem} Curriculum";

        var res = await _service.GetIntakeSubjectsAsync(
            courseId,
            _detail?.StudentRecordId,
            yr,
            sem,
            EditCatalogSearchBox.Text.Trim(),
            "all");
        _catalogSubjects = res.IsSuccess ? (res.Data ?? []) : [];
        await EnsureCourseRatesAsync(_catalogSubjects.Select(s => new RateProbeCandidate(
            int.TryParse(s.Id, out var probeId) ? probeId : 0, s.Code, (int)Math.Round(s.Lecture), (int)Math.Round(s.Laboratory))));

        if (_catalogFilter == "recommended" && !_catalogSubjects.Any(s => s.Recommended) && _catalogSubjects.Count > 0)
        {
            _catalogFilter = "all";
        }
        RenderCatalogFilterPills();
        RenderCatalogList();
    }

    private async Task EnsureCourseRatesAsync(IEnumerable<RateProbeCandidate> candidates)
    {
        var courseId = GetSelectedCourseId() ?? _detail?.CourseId;
        if (_options?.Courses is null || string.IsNullOrWhiteSpace(courseId) || !int.TryParse(_detail?.StudentRecordId, out var studentRecordId))
            return;

        var course = _options.Courses.FirstOrDefault(c => c.Id == courseId);
        if (course is null || course.LecPerUnit > 0) return;

        var (lec, lab) = await _service.ProbeCourseRatesAsync(
            studentRecordId, courseId, candidates.ToList(), _options.BillingDefaults, _options.SchoolYear, _options.Semester);
        if (lec <= 0 && lab <= 0) return;

        var updated = _options.Courses
            .Select(c => c.Id == courseId
                ? c with { LecPerUnit = lec > 0 ? lec : c.LecPerUnit, LabPerUnit = lab > 0 ? lab : c.LabPerUnit }
                : c)
            .ToList();
        _options = _options with { Courses = updated };
    }

    private async void EditCatalogSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _catalogSearchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _catalogSearchCts = cts;
        try
        {
            await Task.Delay(220, cts.Token);
            if (!cts.IsCancellationRequested) await LoadCatalogAsync();
        }
        catch (OperationCanceledException) { }
    }

    private async void EditLoadRecommendedBtn_Click(object sender, RoutedEventArgs e)
    {
        var enrolledIds = _subjects.Select(s => s.SubjectId).ToHashSet();
        var pending = _catalogSubjects.Where(s => s.Recommended && int.TryParse(s.Id, out var sid) && !enrolledIds.Contains(sid)).ToList();
        if (pending.Count == 0)
        {
            ShowFeedback(InfoBarSeverity.Informational, "All recommended curriculum subjects for this term are already loaded.");
            return;
        }
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == (GetSelectedCourseId() ?? _detail?.CourseId));
        foreach (var sub in pending)
        {
            var draft = EnrollmentSubjectDraft.FromIntakeSubject(sub, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0);
            draft.IsNewlyAdded = !_originalSubjectIds.Contains(draft.SubjectId);
            _subjects.Add(draft);
            _removedSubjects.RemoveAll(r => r.SubjectId == draft.SubjectId);
            await EnsureSectionsForSubjectAsync(draft.SubjectId);
        }
        MarkDirty();
        RenderCatalogFilterPills();
        RenderCatalogList();
        RenderQuickBlocks();
        RenderSubjects();
        RenderRemovedRestoreBar();
        RebuildTimetable();
        ScheduleFeeRecalc();
        ShowFeedback(InfoBarSeverity.Success, $"Added {pending.Count} recommended curriculum subject(s).");
    }

    private void RenderCatalogFilterPills()
    {
        EditCatalogFilterPillsPanel.Children.Clear();
        var enrolledIds = _subjects.Select(s => s.SubjectId).ToHashSet();

        int recCount = 0, recPending = 0, hasClassesCount = 0, retakesCount = 0;
        foreach (var s in _catalogSubjects)
        {
            var sid = int.TryParse(s.Id, out var id) ? id : 0;
            if (s.Recommended)
            {
                recCount++;
                if (sid > 0 && !enrolledIds.Contains(sid)) recPending++;
            }
            if (s.HasClasses) hasClassesCount++;
            if (s.IsFailedRetake) retakesCount++;
        }

        EditLoadRecommendedText.Text = $"Load Recommended ({recPending})";
        EditLoadRecommendedBtn.IsEnabled = recPending > 0 && !IsTerminalLocked;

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
            var isActive = string.Equals(_catalogFilter, id, StringComparison.OrdinalIgnoreCase);
            var btn = new Button
            {
                Height = 26,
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
            sp.Children.Add(new Border
            {
                Padding = new Thickness(5, 0, 5, 1),
                CornerRadius = new CornerRadius(4),
                Background = isActive ? infoBg : mutedBg,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = count.ToString(),
                    FontSize = 10,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isActive ? BrushOf("TextOnAccentFillColorPrimaryBrush") : secondary,
                },
            });
            btn.Content = sp;
            var tabId = id;
            btn.Click += (_, _) =>
            {
                _catalogFilter = tabId;
                RenderCatalogFilterPills();
                RenderCatalogList();
            };
            EditCatalogFilterPillsPanel.Children.Add(btn);
        }
    }

    private void RenderCatalogList()
    {
        EditCatalogListPanel.Children.Clear();
        var filtered = _catalogFilter switch
        {
            "recommended" => _catalogSubjects.Where(s => s.Recommended).ToList(),
            "has_classes" => _catalogSubjects.Where(s => s.HasClasses).ToList(),
            "retakes" => _catalogSubjects.Where(s => s.IsFailedRetake).ToList(),
            _ => _catalogSubjects.ToList(),
        };

        if (filtered.Count == 0)
        {
            EditCatalogListPanel.Children.Add(new TextBlock
            {
                Text = "No matching curriculum subjects in this filter.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(14, 16, 14, 16),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var hairline = BrushOf("KoHairlineBorderBrush");
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == (GetSelectedCourseId() ?? _detail?.CourseId));

        for (int i = 0; i < filtered.Count; i++)
        {
            var sub = filtered[i];
            if (!int.TryParse(sub.Id, out var sid)) continue;
            var alreadyIn = _subjects.Any(s => s.SubjectId == sid);

            var border = new Border
            {
                Padding = new Thickness(14, 9, 14, 9),
                Background = alreadyIn ? BrushOf("KoToolbarSurfaceBrush") : new SolidColorBrush(Colors.Transparent),
                BorderBrush = hairline,
                BorderThickness = i < filtered.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(new TextBlock { Text = sub.Code, FontFamily = mono, FontSize = 12, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(BuildMiniBadge($"Y{sub.AcademicYear} · S{sub.Semester}", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"));
            head.Children.Add(new TextBlock { Text = $"{sub.Units:0.#}u ({(int)sub.Lecture}L/{(int)sub.Laboratory}Lab)", FontFamily = mono, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(sub.HasClasses
                ? BuildMiniBadge("Has classes", "KoSuccessSoftBrush", "KoSuccessBrush")
                : BuildMiniBadge("No classes", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"));
            if (sub.Recommended) head.Children.Add(BuildMiniBadge("Recommended", "KoInfoSoftBrush", "KoInfoBrush"));
            if (sub.IsFailedRetake) head.Children.Add(BuildMiniBadge("Retake", "KoDangerSoftBrush", "KoDangerBrush"));
            left.Children.Add(head);
            left.Children.Add(new TextBlock { Text = sub.Title, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });

            var captured = sub;
            var btn = new Button
            {
                Height = 28,
                Padding = new Thickness(10, 0, 10, 0),
                CornerRadius = new CornerRadius(6),
                IsEnabled = !alreadyIn && !IsTerminalLocked,
                Content = alreadyIn ? "✓ Added" : "+ Add",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Background = alreadyIn ? BrushOf("KoSuccessSoftBrush") : BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = alreadyIn ? BrushOf("KoSuccessBrush") : BrushOf("CardStrokeColorDefaultBrush"),
                Foreground = alreadyIn ? BrushOf("KoSuccessBrush") : BrushOf("TextFillColorPrimaryBrush"),
            };
            btn.Click += async (_, _) =>
            {
                var draft = EnrollmentSubjectDraft.FromIntakeSubject(captured, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0);
                draft.IsNewlyAdded = !_originalSubjectIds.Contains(draft.SubjectId);
                _subjects.Add(draft);
                _removedSubjects.RemoveAll(r => r.SubjectId == draft.SubjectId);
                MarkDirty();
                await EnsureSectionsForSubjectAsync(draft.SubjectId);
                RenderCatalogFilterPills();
                RenderCatalogList();
                RenderQuickBlocks();
                RenderSubjects();
                RenderRemovedRestoreBar();
                RebuildTimetable();
                ScheduleFeeRecalc();
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(btn, 1);
            g.Children.Add(left);
            g.Children.Add(btn);
            border.Child = g;
            EditCatalogListPanel.Children.Add(border);
        }
    }

    // ======================== SUBJECT LOAD ROWS (matches SubjectLoadRow) ========================

    private void RenderSubjects()
    {
        EditSubjectsListPanel.Children.Clear();
        _sectionButtons.Clear();

        var totalUnits = _subjects.Sum(s => s.TotalEnrolledUnits);
        LoadWorkbenchTitleText.Text = $"Enrolled Load ({_subjects.Count} subj · {totalUnits} / 24 u)";

        if (_subjects.Count == 0)
        {
            var empty = new StackPanel
            {
                Padding = new Thickness(20, 28, 20, 28),
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            empty.Children.Add(new FontIcon { Glyph = "\uE82D", FontSize = 20, Foreground = BrushOf("TextFillColorTertiaryBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            empty.Children.Add(new TextBlock { Text = "No subjects in this draft", FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            empty.Children.Add(new TextBlock { Text = "Open the subject catalog above to add curriculum subjects or load the recommended term block.", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center });
            EditSubjectsListPanel.Children.Add(empty);
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        var hairline = BrushOf("KoHairlineBorderBrush");
        var conflictMap = BuildConflictDetailMap();

        for (int i = 0; i < _subjects.Count; i++)
        {
            var item = _subjects[i];
            var hasClash = conflictMap.TryGetValue(item.SubjectId, out var clashDetails);
            var isHighlighted = _highlightedSubjectId == item.SubjectId;

            var (lf, labf, mf) = EnrollmentSubjectDraft.ComputeSubjectFee(
                item.Code, item.EnrolledLectureUnits, item.EnrolledLaboratoryUnits,
                item.IsModular, item.ExcludeFromTuition, item.LectureFeeOverride, item.LaboratoryFeeOverride,
                item.LecPerUnit, item.LabPerUnit, _options?.BillingDefaults);
            item.ComputedLectureFee = lf;
            item.ComputedLaboratoryFee = labf;
            item.ComputedModularFee = mf;

            var rowBorder = new Border
            {
                Padding = new Thickness(14, 11, 14, 11),
                BorderBrush = hairline,
                BorderThickness = i < _subjects.Count - 1 ? new Thickness(0, 0, 0, 1) : new Thickness(0),
                Background = hasClash
                    ? BrushOf("KoDangerSoftBrush")
                    : isHighlighted
                        ? BrushOf("KoInfoSoftBrush")
                        : new SolidColorBrush(Colors.Transparent),
            };

            var capturedId = item.SubjectId;
            rowBorder.PointerEntered += (_, _) =>
            {
                _highlightedSubjectId = capturedId;
                EditTimetable.SetHighlightedSubject(capturedId.ToString());
            };
            rowBorder.PointerExited += (_, _) =>
            {
                if (_highlightedSubjectId == capturedId)
                {
                    _highlightedSubjectId = null;
                    EditTimetable.SetHighlightedSubject(null);
                }
            };

            var outer = new StackPanel { Spacing = 8 };

            // Row 1: Identity + status badges | Right: Line Fee + Trash Remove
            var topRow = new Grid { ColumnSpacing = 10 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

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
            if (item.IsNewlyAdded) codeRow.Children.Add(BuildMiniBadge("Added", "KoSuccessSoftBrush", "KoSuccessBrush"));
            if (hasClash) codeRow.Children.Add(BuildMiniBadge("⚠ Time clash", "KoDangerSoftBrush", "KoDangerBrush"));
            if (item.HasGrades) codeRow.Children.Add(BuildMiniBadge($"Graded: {item.GradeSummary}", "KoWarningSoftBrush", "KoWarningBrush"));
            if (item.HasFeeOverride) codeRow.Children.Add(BuildMiniBadge("Custom Price", "KoInfoSoftBrush", "KoInfoBrush"));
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
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            if (hasClash && clashDetails is { Count: > 0 })
            {
                idStack.Children.Add(new TextBlock
                {
                    Text = $"⏱ {string.Join(" · ", clashDetails)}",
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoDangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            Grid.SetColumn(idStack, 0);
            topRow.Children.Add(idStack);

            var captured = item;
            var rightStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
            rightStack.Children.Add(new TextBlock
            {
                Text = item.ExcludeFromTuition ? "Excluded" : FormatPhp(item.ComputedTotalFee),
                FontFamily = mono,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = item.ExcludeFromTuition ? BrushOf("TextFillColorSecondaryBrush") : BrushOf("TextFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            var removeBtn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                IsEnabled = !IsTerminalLocked,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = SemanticIconHelper.CreateIcon("\uE74D", item.HasGrades ? SemanticIconTone.Amber : SemanticIconTone.Rose, 12.5),
            };
            ToolTipService.SetToolTip(removeBtn, item.HasGrades
                ? "Warning: This subject has recorded grades. Removing it requires grade-loss confirmation."
                : $"Remove {item.Code}");
            removeBtn.Click += (_, _) =>
            {
                _subjects.Remove(captured);
                if (_originalSubjectIds.Contains(captured.SubjectId) && !_removedSubjects.Any(r => r.SubjectId == captured.SubjectId))
                    _removedSubjects.Add(captured);
                MarkDirty();
                RenderCatalogFilterPills();
                RenderSubjects();
                RenderRemovedRestoreBar();
                RenderCatalogList();
                RebuildTimetable();
                ScheduleFeeRecalc();
            };
            rightStack.Children.Add(removeBtn);
            Grid.SetColumn(rightStack, 1);
            topRow.Children.Add(rightStack);
            outer.Children.Add(topRow);

            // Row 2: Full-width inline Section Picker | Right: Units + Mod + Excl chips
            var ctrlGrid = new Grid { ColumnSpacing = 8 };
            ctrlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ctrlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var secBtn = BuildInlineSectionButton(item, hasClash);
            _sectionButtons[item.SubjectId] = secBtn;
            Grid.SetColumn(secBtn, 0);
            ctrlGrid.Children.Add(secBtn);

            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };

            // Units chip (desktop superpower: Full / Lab Only / Lec Only / Custom)
            var isCustom = item.HasCustomUnits || item.HasFeeOverride;
            var unitsBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(5),
                IsEnabled = !IsTerminalLocked,
                Background = BrushOf(isCustom ? "KoWarningSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(isCustom ? "KoWarningBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = item.HasCustomUnits ? item.UnitModeBadgeText : $"{item.TotalEnrolledUnits}u",
                    FontSize = 11,
                    FontWeight = isCustom ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = BrushOf(isCustom ? "KoWarningBrush" : "TextFillColorSecondaryBrush"),
                },
            };
            ToolTipService.SetToolTip(unitsBtn, "Configure Lecture/Laboratory units (Full, Lec Only, Lab Only, or Custom)");
            unitsBtn.Click += async (_, _) => await OpenUnitEditorAsync(captured);
            chips.Children.Add(unitsBtn);

            // Mod chip
            var modBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(5),
                IsEnabled = !IsTerminalLocked,
                Background = BrushOf(item.IsModular ? "KoInfoSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(item.IsModular ? "KoInfoBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = "Mod",
                    FontSize = 11,
                    FontWeight = item.IsModular ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = BrushOf(item.IsModular ? "KoInfoBrush" : "TextFillColorSecondaryBrush"),
                },
            };
            ToolTipService.SetToolTip(modBtn, item.IsModular ? "Modular delivery enabled — click to disable" : "Enable modular delivery (+₱2,400, non-discounted)");
            modBtn.Click += (_, _) =>
            {
                captured.IsModular = !captured.IsModular;
                MarkDirty();
                RenderSubjects();
                ScheduleFeeRecalc();
            };
            chips.Children.Add(modBtn);

            // Excl chip
            var exclBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                CornerRadius = new CornerRadius(5),
                IsEnabled = AreFeesEditable,
                Background = BrushOf(item.ExcludeFromTuition ? "KoWarningSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(item.ExcludeFromTuition ? "KoWarningBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Content = new TextBlock
                {
                    Text = "Excl",
                    FontSize = 11,
                    FontWeight = item.ExcludeFromTuition ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = BrushOf(item.ExcludeFromTuition ? "KoWarningBrush" : "TextFillColorSecondaryBrush"),
                },
            };
            ToolTipService.SetToolTip(exclBtn, item.ExcludeFromTuition ? "Excluded from tuition — click to include" : "Exclude this subject from tuition calculation");
            exclBtn.Click += (_, _) =>
            {
                captured.ExcludeFromTuition = !captured.ExcludeFromTuition;
                MarkDirty();
                RenderSubjects();
                ScheduleFeeRecalc();
            };
            chips.Children.Add(exclBtn);

            Grid.SetColumn(chips, 1);
            ctrlGrid.Children.Add(chips);

            outer.Children.Add(ctrlGrid);
            rowBorder.Child = outer;
            EditSubjectsListPanel.Children.Add(rowBorder);
        }
    }

    private Button BuildInlineSectionButton(EnrollmentSubjectDraft item, bool hasClash)
    {
        var loaded = _loadedSectionsBySubject.TryGetValue(item.SubjectId, out var secs);
        secs ??= [];
        var selectedSec = item.ClassId.HasValue
            ? secs.FirstOrDefault(s => int.TryParse(s.Id, out var cid) && cid == item.ClassId.Value)
            : null;

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 32,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            IsEnabled = !IsTerminalLocked,
            BorderThickness = new Thickness(1),
            BorderBrush = BrushOf(hasClash ? "KoDangerBrush" : (selectedSec?.IsFull == true ? "KoWarningBrush" : "CardStrokeColorDefaultBrush")),
        };

        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, VerticalAlignment = VerticalAlignment.Center };
        if (selectedSec is not null)
        {
            content.Children.Add(new TextBlock { Text = selectedSec.Section, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(BuildMiniBadge(
                selectedSec.IsFull ? "FULL" : $"{selectedSec.EnrolledCount}/{selectedSec.MaxSlots}",
                selectedSec.IsFull ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush",
                selectedSec.IsFull ? "KoDangerBrush" : "TextFillColorSecondaryBrush"));
            if (!string.IsNullOrWhiteSpace(selectedSec.Schedule))
            {
                content.Children.Add(new TextBlock { Text = selectedSec.Schedule, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            }
        }
        else if (item.ClassId.HasValue)
        {
            content.Children.Add(new TextBlock { Text = item.SectionLabel, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            if (!string.IsNullOrWhiteSpace(item.ScheduleSummary))
            {
                content.Children.Add(new TextBlock { Text = item.ScheduleSummary, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
            }
        }
        else if (loaded && secs.Count == 0)
        {
            content.Children.Add(new TextBlock { Text = "No sections for term", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        }
        else
        {
            content.Children.Add(new TextBlock { Text = "Unassigned — click to pick section", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        }

        Grid.SetColumn(content, 0);
        g.Children.Add(content);

        var chevron = new FontIcon { Glyph = "\uE70D", FontSize = 10, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(chevron, 1);
        g.Children.Add(chevron);

        btn.Content = g;
        var captured = item;
        btn.Click += async (_, _) => await OpenSectionFlyoutAsync(captured, btn);
        return btn;
    }

    private Dictionary<int, List<string>> BuildConflictDetailMap()
    {
        var map = new Dictionary<int, List<string>>();
        foreach (var c in _activeConflicts)
        {
            if (int.TryParse(c.SubjectAKey, out var aId))
            {
                if (!map.TryGetValue(aId, out var listA)) map[aId] = listA = [];
                listA.Add($"{c.SubjectBCode} ({c.OverlapWindow})");
            }
            if (int.TryParse(c.SubjectBKey, out var bId))
            {
                if (!map.TryGetValue(bId, out var listB)) map[bId] = listB = [];
                listB.Add($"{c.SubjectACode} ({c.OverlapWindow})");
            }
        }
        return map;
    }

    private void RenderRemovedRestoreBar()
    {
        RemovedSubjectsChipsPanel.Children.Clear();
        RemovedSubjectsRestoreBar.Visibility = _removedSubjects.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var rem in _removedSubjects)
        {
            var captured = rem;
            var btn = new Button
            {
                Padding = new Thickness(9, 4, 9, 4),
                FontSize = 11.5,
                Content = $"↺ -{rem.Code}{(rem.HasGrades ? " · graded" : "")}",
            };
            btn.Click += (_, _) =>
            {
                _removedSubjects.Remove(captured);
                _subjects.Add(captured);
                MarkDirty();
                RenderCatalogFilterPills();
                RenderSubjects();
                RenderRemovedRestoreBar();
                RenderCatalogList();
                RebuildTimetable();
                ScheduleFeeRecalc();
            };
            RemovedSubjectsChipsPanel.Children.Add(btn);
        }
    }

    private async Task OpenUnitEditorAsync(EnrollmentSubjectDraft draft)
    {
        var dlg = new SubjectUnitEditorDialog(draft, _options?.BillingDefaults, AreFeesEditable) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            draft.EnrolledLectureUnits = dlg.ResultLectureUnits;
            draft.EnrolledLaboratoryUnits = dlg.ResultLaboratoryUnits;
            draft.IsModular = dlg.ResultIsModular;
            draft.ExcludeFromTuition = dlg.ResultExcludeFromTuition;
            draft.LectureFeeOverride = dlg.ResultLectureFeeOverride;
            draft.LaboratoryFeeOverride = dlg.ResultLaboratoryFeeOverride;
            MarkDirty();
            RenderSubjects();
            ScheduleFeeRecalc();
        }
    }

    private async Task EnsureAllSectionsLoadedAsync()
    {
        var tasks = _subjects.Select(s => EnsureSectionsForSubjectAsync(s.SubjectId)).ToList();
        if (tasks.Count > 0) await Task.WhenAll(tasks);
    }

    private async Task EnsureSectionsForSubjectAsync(int subjectId)
    {
        if (_loadedSectionsBySubject.ContainsKey(subjectId)) return;
        var courseId = GetSelectedCourseId() ?? _detail?.CourseId;
        if (string.IsNullOrWhiteSpace(courseId)) return;
        var res = await _service.GetIntakeSubjectSectionsAsync(subjectId.ToString(), courseId, _detail?.SchoolYear, GetSelectedSemester());
        if (res.IsSuccess)
        {
            lock (_loadedSectionsBySubject)
            {
                _loadedSectionsBySubject[subjectId] = res.Data ?? [];
            }
        }
    }

    private void RenderQuickBlocks()
    {
        EditQuickBlocksPanel.Children.Clear();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var sub in _subjects)
        {
            if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs)) continue;
            foreach (var sec in secs.Select(s => s.Section).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                counts[sec] = counts.GetValueOrDefault(sec) + 1;
            }
        }
        var blocks = counts.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).Take(6).ToList();
        EditQuickBlocksContainer.Visibility = blocks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (name, cnt) in blocks)
        {
            var captured = name;
            var btn = new Button
            {
                Height = 26,
                Padding = new Thickness(9, 0, 9, 0),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoInfoSoftBrush"),
                BorderBrush = BrushOf("KoInfoBrush"),
                BorderThickness = new Thickness(1),
                Content = new TextBlock { Text = $"{name} ({cnt})", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoInfoBrush") },
            };
            btn.Click += (_, _) =>
            {
                foreach (var sub in _subjects)
                {
                    if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs)) continue;
                    var match = secs.FirstOrDefault(s => string.Equals(s.Section, captured, StringComparison.OrdinalIgnoreCase));
                    if (match is not null) ApplySection(sub, match);
                }
                MarkDirty();
                RebuildTimetable();
                RenderSubjects();
                RenderDiffRail();
            };
            EditQuickBlocksPanel.Children.Add(btn);
        }
    }

    private async void AutoAssignEditSectionsBtn_Click(object sender, RoutedEventArgs e)
    {
        await EnsureAllSectionsLoadedAsync();
        foreach (var sub in _subjects)
        {
            if (!_loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var secs) || secs.Count == 0) continue;
            var others = BuildTimetableInputs(excludeSubjectId: sub.SubjectId);
            var pick = secs.Where(s => !s.IsFull).FirstOrDefault(s => ScheduleConflictEngine.FindCandidateSectionConflicts(sub.SubjectId.ToString(), s, others).Count == 0)
                ?? secs.FirstOrDefault(s => !s.IsFull)
                ?? secs.First();
            ApplySection(sub, pick);
        }
        MarkDirty();
        RebuildTimetable();
        RenderSubjects();
        RenderDiffRail();
    }

    private async Task OpenSectionFlyoutAsync(EnrollmentSubjectDraft sub, Button anchor)
    {
        await EnsureSectionsForSubjectAsync(sub.SubjectId);
        var secs = _loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var list) ? list : [];
        var others = BuildTimetableInputs(excludeSubjectId: sub.SubjectId);

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var root = new StackPanel { Width = 340, Spacing = 5 };
        root.Children.Add(new TextBlock { Text = $"Select Section — {sub.Code}", FontSize = 12.5, FontWeight = FontWeights.SemiBold });

        var clearBtn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = "Unassigned",
            FontSize = 12,
            Background = !sub.ClassId.HasValue ? BrushOf("KoInfoSoftBrush") : new SolidColorBrush(Colors.Transparent),
        };
        clearBtn.Click += (_, _) =>
        {
            ApplySection(sub, null);
            MarkDirty();
            flyout.Hide();
            RebuildTimetable();
            RenderSubjects();
            RenderDiffRail();
        };
        root.Children.Add(clearBtn);

        foreach (var sec in secs)
        {
            var clashes = ScheduleConflictEngine.FindCandidateSectionConflicts(sub.SubjectId.ToString(), sec, others);
            var isCur = sub.ClassId.HasValue && int.TryParse(sec.Id, out var cid) && cid == sub.ClassId.Value;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(isCur ? "KoInfoSoftBrush" : (clashes.Count > 0 ? "KoDangerSoftBrush" : "CardBackgroundFillColorDefaultBrush")),
                BorderBrush = BrushOf(isCur ? "KoInfoBrush" : (clashes.Count > 0 ? "KoDangerBrush" : "CardStrokeColorDefaultBrush")),
                BorderThickness = new Thickness(1),
            };
            var stack = new StackPanel { Spacing = 3 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(new TextBlock { Text = sec.Section, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(BuildMiniBadge(
                sec.IsFull ? "FULL" : $"{sec.EnrolledCount}/{sec.MaxSlots}",
                sec.IsFull ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush",
                sec.IsFull ? "KoDangerBrush" : "TextFillColorSecondaryBrush"));
            if (clashes.Count > 0) head.Children.Add(BuildMiniBadge("⚠ Clash", "KoDangerSoftBrush", "KoDangerBrush"));
            stack.Children.Add(head);
            stack.Children.Add(new TextBlock { Text = $"{(string.IsNullOrWhiteSpace(sec.Schedule) ? "TBA" : sec.Schedule)}{(string.IsNullOrWhiteSpace(sec.Faculty) ? "" : $" · {sec.Faculty}")}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
            if (clashes.Count > 0)
                stack.Children.Add(new TextBlock { Text = $"Overlaps {string.Join(", ", clashes)}", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoDangerBrush"), TextWrapping = TextWrapping.Wrap });
            btn.Content = stack;
            var captured = sec;
            btn.Click += (_, _) =>
            {
                ApplySection(sub, captured);
                MarkDirty();
                flyout.Hide();
                RebuildTimetable();
                RenderSubjects();
                RenderDiffRail();
            };
            root.Children.Add(btn);
        }

        flyout.Content = new ScrollViewer { MaxHeight = 320, Content = root };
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

    private List<TimetableSubjectInput> BuildTimetableInputs(int? excludeSubjectId = null)
    {
        var list = new List<TimetableSubjectInput>();
        for (var i = 0; i < _subjects.Count; i++)
        {
            var s = _subjects[i];
            if (excludeSubjectId.HasValue && s.SubjectId == excludeSubjectId.Value) continue;
            list.Add(new TimetableSubjectInput(s.SubjectId.ToString(), s.Code, s.Title, s.SectionLabel, s.Instructor, s.Schedules, i, s.ClassId.HasValue));
        }
        return list;
    }

    private void RebuildTimetable()
    {
        var inputs = BuildTimetableInputs();
        _activeConflicts = ScheduleConflictEngine.DetectConflicts(inputs);
        EditTimetable.SetSubjects(inputs);
        EditTimetable.SetHighlightedSubject(_highlightedSubjectId?.ToString());

        EditClashHeaderBadge.Visibility = _activeConflicts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_activeConflicts.Count > 0)
        {
            EditClashHeaderText.Text = $"⚠ {_activeConflicts.Count} {(_activeConflicts.Count == 1 ? "clash" : "clashes")}";
        }
        DockScheduleTab.Text = _activeConflicts.Count > 0 ? $"Schedule Preview ({_activeConflicts.Count} clash)" : "Schedule Preview";
    }

    private async void OnEditTimetableClicked(string subjectKey)
    {
        if (int.TryParse(subjectKey, out var sid)
            && _sectionButtons.TryGetValue(sid, out var btn)
            && _subjects.FirstOrDefault(s => s.SubjectId == sid) is { } draft)
        {
            await OpenSectionFlyoutAsync(draft, btn);
        }
    }

    private void OnEditTimetableHovered(string? subjectKey)
    {
        _highlightedSubjectId = int.TryParse(subjectKey, out var sid) ? sid : null;
    }

    // ======================== SECONDARY DOCK: FEES, TRANSACTIONS, AUDIT ========================

    private void SecondaryDockBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents || DockSchedulePanel is null) return;
        var tag = sender.SelectedItem?.Tag?.ToString() ?? "schedule";
        DockSchedulePanel.Visibility = tag == "schedule" ? Visibility.Visible : Visibility.Collapsed;
        DockFeesPanel.Visibility = tag == "fees" ? Visibility.Visible : Visibility.Collapsed;
        DockTransactionsPanel.Visibility = tag == "transactions" ? Visibility.Visible : Visibility.Collapsed;
        DockHistoryPanel.Visibility = tag == "history" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderAdditionalFees()
    {
        DockFeesTab.Text = $"Additional Fees ({_additionalFees.Count})";
        EditAdditionalFeesPanel.Children.Clear();
        if (_additionalFees.Count == 0)
        {
            EditAdditionalFeesPanel.Children.Add(new TextBlock { Text = "No additional fees attached to this enrollment.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }
        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var fee in _additionalFees)
        {
            var row = new Border
            {
                Padding = new Thickness(10, 8, 11, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(fee.IsReceiptedOrSeparateLocked ? "KoInfoBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var g = new Grid { ColumnSpacing = 9 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock { Text = fee.FeeName, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrWhiteSpace(fee.TransactionNumber))
                nameStack.Children.Add(BuildMiniBadge($"🔒 Receipt #{fee.TransactionNumber} · Protected", "KoSuccessSoftBrush", "KoSuccessBrush"));

            var badge = fee.IsReceiptedOrSeparateLocked
                ? BuildMiniBadge("Protected", "KoInfoSoftBrush", "KoInfoBrush")
                : (fee.IsSeparateTransaction ? BuildMiniBadge("Separate Receipt", "KoInfoSoftBrush", "KoInfoBrush") : new Border());
            var amt = new TextBlock { Text = FormatPhp(fee.Amount), FontFamily = mono, FontSize = 12.5, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };

            var captured = fee;
            var delBtn = new Button
            {
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                IsEnabled = AreFeesEditable && !fee.IsReceiptedOrSeparateLocked,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Content = new FontIcon
                {
                    Glyph = fee.IsReceiptedOrSeparateLocked ? "\uE72E" : "\uE74D",
                    FontSize = 12,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                },
            };
            ToolTipService.SetToolTip(delBtn, fee.IsReceiptedOrSeparateLocked ? "Receipted/separate-transaction fees are protected" : "Remove fee");
            delBtn.Click += (_, _) =>
            {
                _additionalFees.Remove(captured);
                MarkDirty();
                RenderAdditionalFees();
                ScheduleFeeRecalc();
            };

            Grid.SetColumn(nameStack, 0); Grid.SetColumn(badge, 1); Grid.SetColumn(amt, 2); Grid.SetColumn(delBtn, 3);
            g.Children.Add(nameStack); g.Children.Add(badge); g.Children.Add(amt); g.Children.Add(delBtn);
            row.Child = g;
            EditAdditionalFeesPanel.Children.Add(row);
        }
    }

    private void EditAddFeeButton_Click(object sender, RoutedEventArgs e)
    {
        var name = EditNewFeeNameBox.Text.Trim();
        var amt = SafeNum(EditNewFeeAmountBox);
        if (string.IsNullOrWhiteSpace(name) || amt <= 0)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Enter a fee name and positive amount.");
            return;
        }
        _additionalFees.Add(new EditableAdditionalFeeItem
        {
            FeeName = name,
            Amount = amt,
            IsSeparateTransaction = EditNewFeeSeparateCheck.IsChecked == true,
        });
        EditNewFeeNameBox.Text = string.Empty;
        EditNewFeeAmountBox.Value = 0;
        EditNewFeeSeparateCheck.IsChecked = false;
        MarkDirty();
        RenderAdditionalFees();
        ScheduleFeeRecalc();
    }

    private void RenderTransactions()
    {
        var txns = _detail?.Transactions ?? [];
        DockTransactionsTab.Text = $"Transactions ({txns.Count})";
        EditTransactionsListPanel.Children.Clear();
        if (txns.Count == 0)
        {
            EditTransactionsListPanel.Children.Add(new TextBlock { Text = "No payment transactions recorded yet.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }
        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var tx in txns)
        {
            var row = new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(BuildMiniBadge(string.IsNullOrWhiteSpace(tx.InvoiceNumber) ? "NO-OR" : tx.InvoiceNumber, "KoSuccessSoftBrush", "KoSuccessBrush"));
            head.Children.Add(BuildMiniBadge(tx.PaymentMethod, "KoInfoSoftBrush", "KoInfoBrush"));
            left.Children.Add(head);
            left.Children.Add(new TextBlock { Text = $"{tx.Description} · {tx.DateLabel}", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            var amt = new TextBlock { Text = FormatPhp(tx.Amount), FontFamily = mono, FontSize = 13, FontWeight = FontWeights.Bold, Foreground = BrushOf("KoSuccessBrush"), VerticalAlignment = VerticalAlignment.Center };

            var capturedTx = tx;
            var editBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Edit", "\uE70F", SemanticIconTone.Amber, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4), IsEnabled = tx.CanEdit && CanManageTuitionFees };
            editBtn.Click += async (_, _) => await OpenEditTransactionDialogAsync(capturedTx);

            Grid.SetColumn(left, 0); Grid.SetColumn(amt, 1); Grid.SetColumn(editBtn, 2);
            g.Children.Add(left); g.Children.Add(amt); g.Children.Add(editBtn);
            row.Child = g;
            EditTransactionsListPanel.Children.Add(row);
        }
    }

    private async void RecordTransactionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null || IsTerminalLocked) return;
        var dlg = new TransactionEditorDialog(_options?.PaymentMethods ?? [], null, _detail.Balance) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Recording...", async () =>
        {
            using var progress = _feedback.BeginProgress("Recording Payment", $"Posting OR {dlg.ResultInvoiceNumber} ({FormatPhp(dlg.ResultTotalAmount)})...");
            var res = await _service.StoreTransactionAsync(_detail.Id, new StoreEnrollmentTransactionRequest(
                dlg.ResultInvoiceNumber, dlg.ResultPaymentMethod, dlg.ResultTotalAmount, dlg.ResultDescription, dlg.ResultSettlements));
            if (!res.IsSuccess || res.Data is null)
            {
                var err = res.ErrorMessage ?? "Could not record payment.";
                progress.CompleteError("Payment Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
                return;
            }
            _detail = res.Data;
            RenderTransactions();
            RenderDiffRail();
            ApplyGuardsAndLocks(_detail);
            var ok = $"Recorded payment {dlg.ResultInvoiceNumber} ({FormatPhp(dlg.ResultTotalAmount)}).";
            progress.CompleteSuccess("Payment Recorded", ok);
            PageInfoBar.Severity = InfoBarSeverity.Success;
            PageInfoBar.Message = ok;
            PageInfoBar.IsOpen = true;
        });
    }

    private async Task OpenEditTransactionDialogAsync(EnrollmentTransactionDto tx)
    {
        if (_detail is null || IsTerminalLocked) return;
        var dlg = new TransactionEditorDialog(_options?.PaymentMethods ?? [], tx) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        using var progress = _feedback.BeginProgress("Updating Payment", $"Saving changes to OR {dlg.ResultInvoiceNumber}...");
        var res = await _service.UpdateTransactionAsync(_detail.Id, tx.Id, new UpdateEnrollmentTransactionRequest(
            dlg.ResultInvoiceNumber, dlg.ResultTotalAmount, dlg.ResultPaymentMethod, dlg.ResultDescription, dlg.ResultSettlements));
        if (!res.IsSuccess || res.Data is null)
        {
            var err = res.ErrorMessage ?? "Could not update transaction.";
            progress.CompleteError("Update Failed", err);
            PageInfoBar.Severity = InfoBarSeverity.Error;
            PageInfoBar.Message = err;
            PageInfoBar.IsOpen = true;
            return;
        }
        _detail = res.Data;
        RenderTransactions();
        RenderDiffRail();
        ApplyGuardsAndLocks(_detail);
        var ok = $"Updated transaction {dlg.ResultInvoiceNumber} and synced balance.";
        progress.CompleteSuccess("Payment Updated", ok);
        PageInfoBar.Severity = InfoBarSeverity.Success;
        PageInfoBar.Message = ok;
        PageInfoBar.IsOpen = true;
    }

    private async void RecalculateBalanceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null || IsTerminalLocked) return;
        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Syncing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Recalculating Balance", "Syncing tuition ledger from server...");
            var res = await _service.RecalculateBalanceAsync(_detail.Id, recomputeAssessment: false);
            if (!res.IsSuccess || res.Data is null)
            {
                var err = res.ErrorMessage ?? "Could not recalculate balance.";
                progress.CompleteError("Recalculation Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
                return;
            }
            _detail = res.Data;
            RenderTransactions();
            RenderDiffRail();
            ApplyGuardsAndLocks(_detail);
            var ok = $"Tuition balance synced (Balance: {FormatPhp(_detail.Balance)}).";
            progress.CompleteSuccess("Balance Synced", ok);
            PageInfoBar.Severity = InfoBarSeverity.Success;
            PageInfoBar.Message = ok;
            PageInfoBar.IsOpen = true;
        });
    }

    private void RenderHistory()
    {
        var items = _detail?.EditHistory ?? [];
        DockHistoryTab.Text = $"Audit History ({items.Count})";
        EditHistoryListPanel.Children.Clear();
        if (items.Count == 0)
        {
            EditHistoryListPanel.Children.Add(new TextBlock { Text = "No edit history recorded yet. Saved subject changes, section swaps, and approved overrides appear here.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
            return;
        }
        foreach (var h in items)
        {
            var border = new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var stack = new StackPanel { Spacing = 4 };
            var head = new Grid();
            var leftHead = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            var (evBg, evFg) = h.Event.Contains("overload", StringComparison.OrdinalIgnoreCase)
                ? ("KoWarningSoftBrush", "KoWarningBrush")
                : h.Event.Contains("creat", StringComparison.OrdinalIgnoreCase)
                    ? ("KoSuccessSoftBrush", "KoSuccessBrush")
                    : ("KoInfoSoftBrush", "KoInfoBrush");
            leftHead.Children.Add(BuildMiniBadge(FormatEventLabel(h.Event), evBg, evFg));
            leftHead.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(h.CauserName) ? "System" : h.CauserName, FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(leftHead);
            head.Children.Add(new TextBlock { Text = h.CreatedAt, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
            stack.Children.Add(head);

            if (!string.IsNullOrWhiteSpace(h.Description))
            {
                stack.Children.Add(new TextBlock { Text = h.Description, FontSize = 12, Foreground = BrushOf("TextFillColorPrimaryBrush"), TextWrapping = TextWrapping.Wrap });
            }
            border.Child = stack;
            EditHistoryListPanel.Children.Add(border);
        }
    }

    // ======================== DIFF RAIL & LIVE FEE CALC (matches AssessmentDiffRail) ========================

    private async void TermField_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        IntakeCategoryComboBox.Visibility = GetSelectedYearLevel() == 1 ? Visibility.Visible : Visibility.Collapsed;
        MarkDirty();
        if (ReferenceEquals(sender, CourseComboBox) || ReferenceEquals(sender, SemesterComboBox))
        {
            lock (_loadedSectionsBySubject)
            {
                _loadedSectionsBySubject.Clear();
            }
            await EnsureAllSectionsLoadedAsync();
            RenderSubjects();
            RebuildTimetable();
        }
        ScheduleFeeRecalc();
    }

    private void RemarksOrReason_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        MarkDirty();
    }

    private void OverrideHoldsCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressEvents) return;
        OverrideHoldsReasonBox.Visibility = OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void EditDiscountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        var tag = (EditDiscountCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
        var match = (_options?.Discounts ?? []).FirstOrDefault(d => d.Id == tag);
        _suppressEvents = true;
        EditDiscountPctBox.Value = match?.Percentage ?? 0;
        _suppressEvents = false;
        MarkDirty();
        ScheduleFeeRecalc();
    }

    private void EditBillingField_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressEvents) return;
        if (sender == EditDiscountPctBox && !string.IsNullOrEmpty(GetSelectedDiscountId()))
        {
            _suppressEvents = true;
            SelectComboByTag(EditDiscountCombo, "");
            _suppressEvents = false;
        }
        MarkDirty();
        ScheduleFeeRecalc();
    }

    private async void EditNewDiscountBtn_Click(object sender, RoutedEventArgs e)
    {
        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var nameBox = new TextBox { Header = "Discount name *", PlaceholderText = "e.g., Athletic Scholarship" };
        var pctBox = new NumberBox { Header = "Discount percentage (%) *", Minimum = 1, Maximum = 100, Value = 20, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var dlg = new ContentDialog
        {
            Title = "Create Discount Preset",
            PrimaryButtonText = "Create Discount",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = new StackPanel { Spacing = 10, MinWidth = 340, Children = { errBar, nameBox, pctBox } },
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
                errBar.Message = "Enter a discount name and a percentage between 1 and 100.";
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
            var list = new List<EnrollmentDiscountOptionDto>(_options?.Discounts ?? []);
            list.Add(created);
            if (_options is not null) _options = _options with { Discounts = list };
            _suppressEvents = true;
            PopulateDiscountCombo(list, created.Id);
            EditDiscountPctBox.Value = created.Percentage;
            _suppressEvents = false;
            MarkDirty();
            ScheduleFeeRecalc();
            ShowFeedback(InfoBarSeverity.Success, $"Created discount preset '{created.Name} ({created.Percentage}%)' and applied it.");
        }
    }

    private void MarkDirty()
    {
        _isDirty = true;
        UpdateLiveDiffBadge();
        RenderDiffRail();
    }

    private void ScheduleFeeRecalc()
    {
        RenderDiffRail();
        _feeCalcCts?.Cancel();
        var cts = new CancellationTokenSource();
        _feeCalcCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, cts.Token);
                if (!cts.IsCancellationRequested) DispatcherQueue.TryEnqueue(async () => await RecalculateFeesAsync(cts.Token));
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task RecalculateFeesAsync(CancellationToken ct = default)
    {
        if (_detail is null || !int.TryParse(_detail.StudentRecordId, out var sid) || _subjects.Count == 0)
        {
            _calculatedFees = null;
            RenderDiffRail();
            return;
        }

        EditFeeCalcRing.IsActive = true;
        EditFeeCalcRing.Visibility = Visibility.Visible;

        int? discountId = int.TryParse(GetSelectedDiscountId(), out var did) ? did : null;
        int? enrollmentId = int.TryParse(_detail.Id, out var eid) ? eid : null;
        double? manualOverall = AreFeesEditable && !double.IsNaN(EditManualOverallBox.Value) && EditManualOverallBox.Value >= 0
            ? Math.Round(EditManualOverallBox.Value, 2)
            : null;

        var req = new IntakeCalculateFeesRequest(
            StudentId: sid,
            Subjects: _subjects.Select(s => s.ToApiInput()).ToList(),
            DiscountId: discountId,
            MiscellaneousFee: SafeNum(EditMiscFeeBox),
            SchoolYear: _detail.SchoolYear,
            Semester: GetSelectedSemester(),
            Discount: discountId.HasValue ? null : SafeNum(EditDiscountPctBox),
            AdditionalFees: _additionalFees.Select(f => f.ToApiInput()).ToList(),
            OverallTuition: manualOverall,
            EnrollmentId: enrollmentId);

        var res = await _service.CalculateIntakeFeesAsync(req, ct);
        EditFeeCalcRing.IsActive = false;
        EditFeeCalcRing.Visibility = Visibility.Collapsed;

        if (ct.IsCancellationRequested) return;
        if (res.IsSuccess && res.Data is not null) _calculatedFees = res.Data;
        RenderDiffRail();
        UpdateLiveDiffBadge();
    }

    private void RenderDiffRail()
    {
        var lecU = _subjects.Sum(s => s.EnrolledLectureUnits);
        var labU = _subjects.Sum(s => s.EnrolledLaboratoryUnits);
        var totalUnits = lecU + labU;
        var isOverload = totalUnits > 24;

        // Panel 1: 3 KPI Tiles + Unit Load Cap
        RailUnsavedPill.Visibility = _isDirty ? Visibility.Visible : Visibility.Collapsed;
        RailSubjectsKpiText.Text = _subjects.Count.ToString();
        RailLecKpiText.Text = lecU.ToString();
        RailLabKpiText.Text = labU.ToString();

        RailUnitsText.Text = $"{totalUnits} / 24 units";
        RailUnitsText.Foreground = BrushOf(isOverload ? "KoWarningBrush" : "TextFillColorPrimaryBrush");
        RailOverloadPill.Visibility = isOverload ? Visibility.Visible : Visibility.Collapsed;
        RailUnitsBar.Value = Math.Min(totalUnits, 24);
        RailUnitsBar.Foreground = BrushOf(isOverload ? "KoWarningBrush" : "KoInfoBrush");

        var prevTotal = _detail?.OverallTuition ?? 0;
        var paid = _detail?.TotalPaid ?? 0;

        double grossLec, discAmt, labFee, modFee, misc, addTotal, newTotal;
        if (_calculatedFees is not null && !IsRevisionLocked)
        {
            grossLec = _calculatedFees.GrossLectureFee > 0 ? _calculatedFees.GrossLectureFee : _calculatedFees.LectureFee + _calculatedFees.DiscountAmount;
            discAmt = _calculatedFees.DiscountAmount;
            labFee = _calculatedFees.LaboratoryFee;
            modFee = _calculatedFees.ModularFee;
            misc = _calculatedFees.MiscellaneousFee;
            addTotal = _calculatedFees.AdditionalFeesTotal;
            newTotal = _calculatedFees.OverallTuition;
        }
        else if (IsRevisionLocked && _detail is not null)
        {
            grossLec = _detail.GrossLectureFee;
            discAmt = _detail.DiscountAmount;
            labFee = _detail.TotalLaboratory;
            modFee = _detail.TotalModularFee;
            misc = _detail.MiscellaneousFee;
            addTotal = _detail.AdditionalFeesTotal;
            newTotal = _detail.OverallTuition;
        }
        else
        {
            grossLec = _subjects.Sum(s => s.ComputedLectureFee);
            labFee = _subjects.Sum(s => s.ComputedLaboratoryFee);
            modFee = _subjects.Sum(s => s.ComputedModularFee);
            discAmt = Math.Round(grossLec * (SafeNum(EditDiscountPctBox) / 100.0), 2);
            misc = SafeNum(EditMiscFeeBox);
            addTotal = _additionalFees.Sum(f => f.Amount);
            newTotal = !double.IsNaN(EditManualOverallBox.Value) && EditManualOverallBox.Value >= 0
                ? Math.Round(EditManualOverallBox.Value, 2)
                : Math.Max(0, Math.Round((grossLec - discAmt) + labFee + modFee + misc + addTotal, 2));
        }

        // Panel 2: Pending Changes & Paid/Projected Summary
        var showDiffPanel = _isDirty || IsRevisionLocked || paid > 0;
        RailDiffPanel.Visibility = showDiffPanel ? Visibility.Visible : Visibility.Collapsed;
        RailPendingChangesBox.Visibility = _isDirty ? Visibility.Visible : Visibility.Collapsed;

        var addedCount = _subjects.Count(s => !_originalSubjectIds.Contains(s.SubjectId));
        var removedCount = _originalSubjectIds.Count(id => _subjects.All(s => s.SubjectId != id));
        var swapCount = _subjects.Count(s => _originalSectionBySubject.TryGetValue(s.SubjectId, out var origSec) && origSec != s.ClassId);

        RailDiffChipsPanel.Children.Clear();
        if (addedCount > 0) RailDiffChipsPanel.Children.Add(BuildMiniBadge($"+{addedCount} added", "KoSuccessSoftBrush", "KoSuccessBrush"));
        if (removedCount > 0) RailDiffChipsPanel.Children.Add(BuildMiniBadge($"-{removedCount} removed", "KoDangerSoftBrush", "KoDangerBrush"));
        if (swapCount > 0) RailDiffChipsPanel.Children.Add(BuildMiniBadge($"{swapCount} swap{(swapCount == 1 ? "" : "s")}", "KoInfoSoftBrush", "KoInfoBrush"));

        var delta = Math.Round(newTotal - prevTotal, 2);
        DiffPrevTotalText.Text = FormatPhp(prevTotal);
        DiffNewTotalText.Text = FormatPhp(newTotal);
        DiffDeltaText.Text = delta > 0 ? $"Δ +{FormatPhp(delta)}" : (delta < 0 ? $"Δ -{FormatPhp(Math.Abs(delta))}" : "Δ ₱0.00");
        DiffDeltaPill.Background = BrushOf(delta > 0 ? "KoWarningSoftBrush" : (delta < 0 ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush"));
        DiffDeltaText.Foreground = BrushOf(delta > 0 ? "KoWarningBrush" : (delta < 0 ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"));

        var signedBal = Math.Round(newTotal - paid, 2);
        RailPaidSummaryGrid.Visibility = paid > 0 ? Visibility.Visible : Visibility.Collapsed;
        DiffPaidText.Text = FormatPhp(paid);
        DiffProjectedLabel.Text = signedBal < -0.005 ? "Overpayment Credit" : "Projected Balance";
        DiffProjectedValue.Text = FormatPhp(Math.Max(0, Math.Abs(signedBal)));
        DiffProjectedValue.Foreground = BrushOf(signedBal <= 0.005 ? "KoSuccessBrush" : "TextFillColorPrimaryBrush");

        if (paid > 0 && signedBal < -0.005)
        {
            OverpaymentAlertBorder.Visibility = Visibility.Visible;
            OverpaymentAlertText.Text = $"Overpayment credit: Reducing total tuition below paid receipts creates a credit of {FormatPhp(Math.Abs(signedBal))}.";
        }
        else
        {
            OverpaymentAlertBorder.Visibility = Visibility.Collapsed;
        }

        // Panel 3: Itemized Ledger & Total Assessment
        EditFeeBreakdownGrid.Children.Clear();
        EditFeeBreakdownGrid.RowDefinitions.Clear();
        EditFeeBreakdownGrid.ColumnDefinitions.Clear();
        EditFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        EditFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var r = 0;
        AddFeeRow(EditFeeBreakdownGrid, r++, "Lecture Fees", FormatPhp(grossLec));
        if (discAmt > 0) AddFeeRow(EditFeeBreakdownGrid, r++, $"Discount (-{SafeNum(EditDiscountPctBox):0.#}%)", $"-{FormatPhp(discAmt)}", "KoSuccessBrush");
        AddFeeRow(EditFeeBreakdownGrid, r++, "Lab Fees", FormatPhp(labFee));
        if (modFee > 0) AddFeeRow(EditFeeBreakdownGrid, r++, "Modular Fees", FormatPhp(modFee), "KoInfoBrush");
        AddFeeRow(EditFeeBreakdownGrid, r++, "Misc Fee", FormatPhp(misc));
        if (addTotal > 0) AddFeeRow(EditFeeBreakdownGrid, r++, "Additional Fees", FormatPhp(addTotal), "KoWarningBrush");
        var exclCount = _subjects.Count(s => s.ExcludeFromTuition);
        if (exclCount > 0) AddFeeRow(EditFeeBreakdownGrid, r++, "Excluded from tuition", $"{exclCount} {(exclCount == 1 ? "subject" : "subjects")}", "KoWarningBrush");

        RailTotalAssessmentText.Text = FormatPhp(newTotal);
        var dp = SafeNum(EditDownpaymentBox);
        var projectedAfterDp = Math.Max(0, Math.Round(newTotal - Math.Max(paid, dp), 2));
        RailProjectedBalanceValue.Text = FormatPhp(projectedAfterDp);
        var hasBal = projectedAfterDp > 0.009;
        var balFg = BrushOf(hasBal ? "KoWarningBrush" : "KoSuccessBrush");
        var balBg = BrushOf(hasBal ? "KoWarningSoftBrush" : "KoSuccessSoftBrush");
        RailProjectedBalanceBanner.Background = balBg;
        RailProjectedBalanceBanner.BorderBrush = balFg;
        RailProjectedBalanceLabel.Foreground = balFg;
        RailProjectedBalanceValue.Foreground = balFg;
    }

    private void UpdateLiveDiffBadge()
    {
        if (!_isDirty || _detail is null)
        {
            LiveDiffBadge.Visibility = Visibility.Collapsed;
            return;
        }
        var added = _subjects.Count(s => !_originalSubjectIds.Contains(s.SubjectId));
        var removed = _originalSubjectIds.Count(id => _subjects.All(s => s.SubjectId != id));
        var newTotal = _calculatedFees?.OverallTuition ?? _detail.OverallTuition;
        var delta = Math.Round(newTotal - _detail.OverallTuition, 2);
        var sign = delta > 0 ? "+" : (delta < 0 ? "-" : "");
        LiveDiffBadgeText.Text = $"+{added} / -{removed} · Δ {sign}{FormatPhp(Math.Abs(delta))}";
        LiveDiffBadge.Visibility = Visibility.Visible;
    }

    // ======================== SAVE, GRADE-LOSS & OVERLOAD CONFIRMATION ========================

    private async void SaveChangesButton_Click(object sender, RoutedEventArgs e) => await SaveAsync(confirmGradeLoss: false);

    private async Task SaveAsync(bool confirmGradeLoss)
    {
        if (_detail is null || IsTerminalLocked) return;
        if (_subjects.Count == 0)
        {
            ShowFeedback(InfoBarSeverity.Error, "An enrollment must contain at least one subject.");
            return;
        }

        // 1. Graded subject removal confirmation (matches WorkbenchDialogs)
        var droppedGraded = _removedSubjects.Where(r => r.HasGrades).Select(r => $"{r.Code} ({r.GradeSummary})").ToList();
        if (droppedGraded.Count > 0 && !confirmGradeLoss)
        {
            var confirm = await PromptGradeLossAsync(droppedGraded);
            if (!confirm) return;
            confirmGradeLoss = true;
        }

        // 2. Class capacity overload confirmation for newly assigned full sections (matches WorkbenchDialogs)
        var forceOverload = EditForceOverloadCheck.IsChecked == true;
        var newlyFull = _subjects
            .Where(s => s.ClassId.HasValue && (!_originalSectionBySubject.TryGetValue(s.SubjectId, out var orig) || orig != s.ClassId))
            .Select(s =>
            {
                var sec = _loadedSectionsBySubject.TryGetValue(s.SubjectId, out var list)
                    ? list.FirstOrDefault(x => int.TryParse(x.Id, out var cid) && cid == s.ClassId!.Value)
                    : null;
                return (Subject: s, Section: sec);
            })
            .Where(x => x.Section is { IsFull: true })
            .ToList();

        if (newlyFull.Count > 0 && !forceOverload)
        {
            var body = new StackPanel { Spacing = 8, MaxWidth = 420 };
            body.Children.Add(new TextBlock
            {
                Text = "One or more selected sections have reached maximum capacity. Confirming will record an audited overload approval and save this enrollment.",
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
            });
            foreach (var f in newlyFull)
            {
                body.Children.Add(new Border
                {
                    Padding = new Thickness(10, 7, 10, 7),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoWarningSoftBrush"),
                    BorderBrush = BrushOf("KoWarningBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = $"{f.Subject.Code} · Section {f.Section!.Section} ({f.Section.EnrolledCount}/{f.Section.MaxSlots})",
                        FontSize = 12,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf("KoWarningBrush"),
                    },
                });
            }
            var ovDlg = new ContentDialog
            {
                Title = "Confirm Class Capacity Overload",
                Content = body,
                PrimaryButtonText = "Confirm Overload & Save",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = XamlRoot,
            };
            if (await ovDlg.ShowAsync() != ContentDialogResult.Primary) return;
            forceOverload = true;
        }

        SaveChangesButton.IsEnabled = false;
        SaveChangesButtonText.Text = "Saving Changes...";
        using var progress = _feedback.BeginProgress("Saving Enrollment", $"Updating {_detail.StudentName}'s enrollment...");
        try
        {
            int? courseId = int.TryParse(GetSelectedCourseId(), out var cid) ? cid : null;
            int? discountId = int.TryParse(GetSelectedDiscountId(), out var did) ? did : null;
            var intakeCat = (IntakeCategoryComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            double? manualOverall = AreFeesEditable && !double.IsNaN(EditManualOverallBox.Value) && EditManualOverallBox.Value >= 0
                ? Math.Round(EditManualOverallBox.Value, 2)
                : null;

            var req = new UpdateEnrollmentRequest(
                CourseId: courseId,
                AcademicYear: GetSelectedYearLevel(),
                Semester: GetSelectedSemester(),
                Subjects: _subjects.Select(s => s.ToApiInput()).ToList(),
                DiscountId: AreFeesEditable ? discountId : null,
                Discount: AreFeesEditable && !discountId.HasValue ? SafeNum(EditDiscountPctBox) : null,
                MiscellaneousFee: AreFeesEditable ? SafeNum(EditMiscFeeBox) : null,
                Downpayment: AreFeesEditable ? SafeNum(EditDownpaymentBox) : null,
                OverallTuition: manualOverall,
                AdditionalFees: AreFeesEditable ? _additionalFees.Select(f => f.ToApiInput()).ToList() : null,
                Remarks: RemarksBox.Text.Trim(),
                IntakeCategory: GetSelectedYearLevel() == 1 && !string.IsNullOrWhiteSpace(intakeCat) ? intakeCat : null,
                ForceOverload: forceOverload,
                OverrideWindow: OverrideWindowCheck.IsChecked == true,
                OverrideHolds: OverrideHoldsCheck.IsChecked == true,
                OverrideHoldsReason: OverrideHoldsCheck.IsChecked == true ? OverrideHoldsReasonBox.Text.Trim() : null,
                OverrideScheduleConflicts: EditOverrideConflictsCheck.IsChecked == true,
                ConfirmGradeLoss: confirmGradeLoss,
                NotifyStudent: NotifyStudentCheck.IsOn,
                ChangeReason: string.IsNullOrWhiteSpace(ChangeReasonBox.Text) ? null : ChangeReasonBox.Text.Trim());

            var res = await _service.UpdateEnrollmentAsync(_detail.Id, req);
            if (!res.IsSuccess)
            {
                if (res.RequiresGradeLossConfirmation && !confirmGradeLoss)
                {
                    progress.Dispose();
                    if (await PromptGradeLossAsync(res.GradedSubjects ?? ["Graded subject"]))
                    {
                        await SaveAsync(confirmGradeLoss: true);
                    }
                    return;
                }
                progress.CompleteError("Save Failed", res.Message);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = res.Message;
                PageInfoBar.IsOpen = true;
                return;
            }

            _isDirty = false;
            progress.CompleteSuccess("Enrollment Saved", res.Message);
            EnrollmentPageFeedback.PendingResult = ApiResult<string>.Success(res.Message);
            if (Frame?.CanGoBack == true)
            {
                Frame.GoBack();
            }
            else
            {
                Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(_detail.Id, _queueIds));
            }
        }
        finally
        {
            SaveChangesButtonText.Text = "Save Changes";
            SaveChangesButton.IsEnabled = !IsTerminalLocked;
        }
    }

    private async Task<bool> PromptGradeLossAsync(List<string> subjects)
    {
        var dlg = new ContentDialog
        {
            Title = "Remove Graded Subject(s)?",
            Content = $"Dropping subjects with existing grades will permanently delete their recorded grade data:\n\n• {string.Join("\n• ", subjects)}\n\nReview the affected subjects before confirming.",
            PrimaryButtonText = "Confirm Grade Removal & Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void BackToDossier_Click(object sender, RoutedEventArgs e)
    {
        if (_isDirty && !_session.IsDemoPreview)
        {
            var dlg = new ContentDialog
            {
                Title = "Discard unsaved changes?",
                Content = "You have unsaved edits to this enrollment draft. Leaving now will discard all pending subject, section, and tuition changes.",
                PrimaryButtonText = "Discard & Leave",
                CloseButtonText = "Stay",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot,
            };
            if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        }

        if (Frame?.CanGoBack == true) Frame.GoBack();
        else Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(_enrollmentId, _queueIds));
    }

    private void JumpToLoadChange_Click(object sender, RoutedEventArgs e) =>
        Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(_enrollmentId, _queueIds, "load"));

    private void JumpToTransfer_Click(object sender, RoutedEventArgs e) =>
        Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(_enrollmentId, _queueIds, "transfer"));

    // ======================== HELPERS ========================

    private string? GetSelectedCourseId() => (CourseComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
    private int GetSelectedYearLevel() => int.TryParse((YearLevelComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var y) ? y : 1;
    private int GetSelectedSemester() => int.TryParse((SemesterComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var s) ? s : 1;
    private string GetSelectedDiscountId() => (EditDiscountCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
    private static double SafeNum(NumberBox box) => double.IsNaN(box.Value) ? 0 : Math.Max(0, box.Value);
    private static string FormatPhp(double amount) => amount.ToString("C2", PhpCulture);

    private static string GetSemesterLabel(int s) => s switch { 2 => "2nd Semester", 3 => "Summer", _ => "1st Semester" };

    private static string FormatEventLabel(string ev) => ev switch
    {
        "enrollment_edited" => "Enrollment Edited",
        "class_overload_approved" => "Class Overload Approved",
        "enrollment_created" or "created" => "Enrollment Created",
        "updated" => "Updated",
        _ => string.IsNullOrWhiteSpace(ev) ? "Activity" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(ev.Replace('_', ' ').Replace('-', ' ')),
    };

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
        _feedback.Show(severity, message);
    }

    private void RenderStudentIdentityBadges(EnrollmentDetailDto d)
    {
        StudentIdentityBadgesPanel.Children.Clear();
        StudentIdentityBadgesPanel.Children.Add(BuildMiniBadge(d.StudentId, "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"));
        if (!string.IsNullOrWhiteSpace(d.Program))
        {
            StudentIdentityBadgesPanel.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, d.Program));
        }
        StudentIdentityBadgesPanel.Children.Add(BuildMiniBadge("College", "KoInfoSoftBrush", "KoInfoBrush"));
    }

    private Border BuildMiniBadge(string text, string bgKey, string fgKey) => new()
    {
        Padding = new Thickness(7, 2, 7, 3),
        CornerRadius = new CornerRadius(5),
        Background = BrushOf(bgKey),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey) },
    };

    private void AddFeeRow(Grid grid, int row, string label, string value, string? valueBrushKey = null)
    {
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var lbl = new TextBlock { Text = label, FontSize = 12, Foreground = BrushOf(valueBrushKey ?? "TextFillColorSecondaryBrush") };
        var val = new TextBlock
        {
            Text = value,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = BrushOf(valueBrushKey ?? "TextFillColorPrimaryBrush"),
        };
        Grid.SetRow(lbl, row); Grid.SetColumn(lbl, 0);
        Grid.SetRow(val, row); Grid.SetColumn(val, 1);
        grid.Children.Add(lbl);
        grid.Children.Add(val);
    }
}
