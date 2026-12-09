using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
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

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentEditPage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;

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
    private string _catalogFilter = "all";
    private IReadOnlyList<ScheduleConflictDto> _activeConflicts = [];

    private HashSet<int> _originalSubjectIds = [];
    private bool _suppressEvents;
    private bool _isDirty;
    private CancellationTokenSource? _catalogSearchCts;
    private CancellationTokenSource? _feeCalcCts;

    public EnrollmentEditPage()
    {
        _suppressEvents = true;
        InitializeComponent();
        _suppressEvents = false;
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();

        EditTimetable.SubjectClicked += OnEditTimetableClicked;

        Loaded += EnrollmentEditPage_Loaded;
        Unloaded += EnrollmentEditPage_Unloaded;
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

    private void EnrollmentEditPage_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (_detail is not null) RenderStudentIdentityBadges(_detail);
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
        DispatcherQueue.TryEnqueue(() =>
        {
            _isDirty = false;
            UpdateLiveDiffBadge();
        });
    }

    private void HydrateFromDetail(EnrollmentDetailDto d)
    {
        _suppressEvents = true;

        HeaderTitleText.Text = $"Edit Enrollment #{d.Id}";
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

        HeaderTermText.Text = $"SY {d.SchoolYear} · Sem {d.Semester}";
        StudentAvatar.DisplayName = d.StudentName;
        StudentNameText.Text = d.StudentName;
        RenderStudentIdentityBadges(d);
        StudentMetaText.Text = string.IsNullOrWhiteSpace(d.Email) ? d.ProgramTitle : $"{d.ProgramTitle} · {d.Email}";

        if (!string.IsNullOrWhiteSpace(d.ScholarshipLabel))
        {
            ScholarshipBadge.Visibility = Visibility.Visible;
            ScholarshipBadgeText.Text = d.ScholarshipLabel;
        }
        else
        {
            ScholarshipBadge.Visibility = Visibility.Collapsed;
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
        EditMiscFeeBox.Value = d.MiscellaneousFee > 0 ? d.MiscellaneousFee : 3500;
        EditDownpaymentBox.Value = d.Downpayment;
        EditManualOverallBox.Value = Math.Abs(d.AssessmentAdjustment) >= 0.01 ? d.OverallTuition : double.NaN;

        // Subjects
        _subjects.Clear();
        _removedSubjects.Clear();
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == d.CourseId);
        foreach (var sub in d.Subjects ?? [])
        {
            _subjects.Add(EnrollmentSubjectDraft.FromDetailSubject(sub, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0));
        }
        _originalSubjectIds = _subjects.Select(s => s.SubjectId).ToHashSet();

        // Additional Fees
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
                : $"₱{d.TotalPaid:N2} already paid on this enrollment. Reducing subjects or fees below paid amount will generate an overpayment credit.";
        }
        else
        {
            PaymentsRecordedBar.IsOpen = false;
        }

        var addDropClosed = d.EnrollmentPeriod is not null && !d.EnrollmentPeriod.AddDropOpen && d.EnrollmentPeriod.EnforceWindows;
        var blockingAddDropHolds = (d.ActiveHolds ?? []).Count(h => string.Equals(h.Status, "active", StringComparison.OrdinalIgnoreCase) && h.BlocksAddDrop && string.Equals(h.Severity, "blocking", StringComparison.OrdinalIgnoreCase));

        OverrideWindowCheck.Visibility = addDropClosed ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsCheck.Visibility = blockingAddDropHolds > 0 ? Visibility.Visible : Visibility.Collapsed;
        OverrideHoldsReasonBox.Visibility = blockingAddDropHolds > 0 && OverrideHoldsCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        GuardOverridesBanner.Visibility = (addDropClosed || blockingAddDropHolds > 0) ? Visibility.Visible : Visibility.Collapsed;

        // Lock controls
        var editable = !IsTerminalLocked;
        CourseComboBox.IsEnabled = editable;
        YearLevelComboBox.IsEnabled = editable;
        SemesterComboBox.IsEnabled = editable;
        IntakeCategoryComboBox.IsEnabled = editable;
        RemarksBox.IsEnabled = editable;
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
        EditDiscountCombo.Items.Add(new ComboBoxItem { Content = "No Discount Preset (0%)", Tag = "" });
        foreach (var d in discounts)
        {
            EditDiscountCombo.Items.Add(new ComboBoxItem { Content = d.DisplayLabel, Tag = d.Id });
        }
        SelectComboByTag(EditDiscountCombo, selectedId ?? "");
    }

    // ======================== SUBJECTS, CATALOG, UNITS & SECTIONS ========================

    private async void ToggleCatalogDrawerBtn_Click(object sender, RoutedEventArgs e)
    {
        var open = CatalogDrawerBorder.Visibility != Visibility.Visible;
        CatalogDrawerBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        ToggleCatalogBtnText.Text = open ? "Hide Catalog" : "Add Subjects";
        if (open && _catalogSubjects.Count == 0)
        {
            await LoadCatalogAsync();
        }
    }

    private async Task LoadCatalogAsync()
    {
        var courseId = GetSelectedCourseId() ?? _detail?.CourseId;
        if (string.IsNullOrWhiteSpace(courseId)) return;

        var res = await _service.GetIntakeSubjectsAsync(
            courseId,
            _detail?.StudentRecordId,
            GetSelectedYearLevel(),
            GetSelectedSemester(),
            EditCatalogSearchBox.Text.Trim(),
            _catalogFilter);
        _catalogSubjects = res.IsSuccess ? (res.Data ?? []) : [];
        await EnsureCourseRatesAsync(_catalogSubjects.Select(s => new RateProbeCandidate(
            int.TryParse(s.Id, out var probeId) ? probeId : 0, s.Code, (int)Math.Round(s.Lecture), (int)Math.Round(s.Laboratory))));
        RenderCatalogList();
    }

    private async Task EnsureCourseRatesAsync(IEnumerable<RateProbeCandidate> candidates)
    {
        var courseId = GetSelectedCourseId() ?? _detail?.CourseId;
        if (_options?.Courses is null || string.IsNullOrWhiteSpace(courseId) || !int.TryParse(_detail?.StudentRecordId, out var studentRecordId))
        {
            return;
        }

        var course = _options.Courses.FirstOrDefault(c => c.Id == courseId);
        if (course is null || course.LecPerUnit > 0)
        {
            return;
        }

        var (lec, lab) = await _service.ProbeCourseRatesAsync(
            studentRecordId, courseId, candidates.ToList(), _options.BillingDefaults, _options.SchoolYear, _options.Semester);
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

    private async void EditCatalogFilterBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded || _suppressEvents) return;
        if (sender.SelectedItem?.Tag is string tag)
        {
            _catalogFilter = tag;
            if (CatalogDrawerBorder.Visibility == Visibility.Visible) await LoadCatalogAsync();
        }
    }

    private void RenderCatalogList()
    {
        EditCatalogListPanel.Children.Clear();
        var mono = new FontFamily("Cascadia Mono, Consolas");
        var course = _options?.Courses?.FirstOrDefault(c => c.Id == (GetSelectedCourseId() ?? _detail?.CourseId));

        foreach (var sub in _catalogSubjects)
        {
            if (!int.TryParse(sub.Id, out var sid)) continue;
            var alreadyIn = _subjects.Any(s => s.SubjectId == sid);

            var border = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(alreadyIn ? "KoSuccessSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(alreadyIn ? "KoSuccessBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(new Border
            {
                Padding = new Thickness(6, 1, 6, 2),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf(alreadyIn ? "KoSuccessBrush" : "KoInfoSoftBrush"),
                Child = new TextBlock { Text = sub.Code, FontFamily = mono, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = BrushOf(alreadyIn ? "TextOnAccentFillColorPrimaryBrush" : "KoInfoBrush") },
            });
            head.Children.Add(new TextBlock { Text = sub.Title, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            left.Children.Add(head);
            left.Children.Add(new TextBlock { Text = $"Yr {sub.AcademicYear} · Sem {sub.Semester} · {(int)sub.Lecture}L + {(int)sub.Laboratory}Lab ({sub.Units:0.#}u)", FontFamily = mono, FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            var captured = sub;
            var btn = new Button
            {
                Content = alreadyIn ? "✓ In Load" : "+ Add",
                IsEnabled = !alreadyIn && !IsTerminalLocked,
                Padding = new Thickness(10, 4, 10, 4),
                CornerRadius = new CornerRadius(5),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Background = BrushOf(alreadyIn ? "KoSuccessSoftBrush" : "KoInfoSoftBrush"),
                BorderBrush = BrushOf(alreadyIn ? "KoSuccessBrush" : "KoInfoBrush"),
                Foreground = BrushOf(alreadyIn ? "KoSuccessBrush" : "KoInfoBrush"),
            };
            btn.Click += async (_, _) =>
            {
                var draft = EnrollmentSubjectDraft.FromIntakeSubject(captured, course?.LecPerUnit ?? 0, course?.LabPerUnit ?? 0);
                draft.IsNewlyAdded = !_originalSubjectIds.Contains(draft.SubjectId);
                _subjects.Add(draft);
                _removedSubjects.RemoveAll(r => r.SubjectId == draft.SubjectId);
                MarkDirty();
                await EnsureSectionsForSubjectAsync(draft.SubjectId);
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

    private void RenderSubjects()
    {
        EditSubjectsListPanel.Children.Clear();
        _sectionButtons.Clear();

        var totalUnits = _subjects.Sum(s => s.TotalEnrolledUnits);
        StudentUnitsQuickText.Text = $"{_subjects.Count} subj · {totalUnits}u";
        StudentUnitsQuickPill.Background = BrushOf(totalUnits > 24 ? "KoWarningSoftBrush" : "KoInfoSoftBrush");
        StudentUnitsQuickText.Foreground = BrushOf(totalUnits > 24 ? "KoWarningBrush" : "KoInfoBrush");

        if (_subjects.Count == 0)
        {
            EditSubjectsListPanel.Children.Add(new Border
            {
                Padding = new Thickness(14, 14, 14, 14),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoDangerSoftBrush"),
                BorderBrush = BrushOf("KoDangerBrush"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "No subjects in this enrollment. Click '+ Add Subjects' above to add at least one subject.",
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = BrushOf("KoDangerBrush"),
                },
            });
            return;
        }

        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var item in _subjects)
        {
            var key = item.SubjectId.ToString();
            var hasClash = _activeConflicts.Any(c => c.SubjectAKey == key || c.SubjectBKey == key);
            var (lf, labf, mf) = EnrollmentSubjectDraft.ComputeSubjectFee(
                item.Code, item.EnrolledLectureUnits, item.EnrolledLaboratoryUnits,
                item.IsModular, item.ExcludeFromTuition, item.LectureFeeOverride, item.LaboratoryFeeOverride,
                item.LecPerUnit, item.LabPerUnit, _options?.BillingDefaults);
            item.ComputedLectureFee = lf;
            item.ComputedLaboratoryFee = labf;
            item.ComputedModularFee = mf;

            var accentBarKey = hasClash
                ? "KoDangerBrush"
                : (item.IsNewlyAdded
                    ? "KoSuccessBrush"
                    : (item.ExcludeFromTuition
                        ? "KoDangerBrush"
                        : (item.IsModular ? "KoInfoBrush" : (item.HasCustomUnits ? "KoWarningBrush" : "KoSuccessBrush"))));
            var cardBgKey = hasClash
                ? "KoDangerSoftBrush"
                : (item.ExcludeFromTuition
                    ? "KoDangerSoftBrush"
                    : (item.IsModular ? "KoInfoSoftBrush" : (item.HasCustomUnits ? "KoWarningSoftBrush" : "CardBackgroundFillColorDefaultBrush")));

            var card = new Border
            {
                Padding = new Thickness(10, 10, 12, 10),
                CornerRadius = new CornerRadius(7),
                Background = BrushOf(cardBgKey),
                BorderBrush = BrushOf(hasClash || item.IsNewlyAdded || item.HasCustomUnits || item.IsModular || item.ExcludeFromTuition ? accentBarKey : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };

            var cardLayout = new Grid { ColumnSpacing = 10 };
            cardLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cardLayout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftBar = new Border
            {
                Width = 4,
                CornerRadius = new CornerRadius(2),
                Background = BrushOf(accentBarKey),
            };

            var outer = new StackPanel { Spacing = 7 };

            // Line 1: Full code pill + full readable subject title + bold price + remove
            var topRow = new Grid { ColumnSpacing = 10 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleGrid = new Grid { ColumnSpacing = 8 };
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var codePill = new Border
            {
                Padding = new Thickness(8, 2, 8, 3),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf(item.IsModular ? "KoInfoBrush" : "KoInfoSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.Code,
                    FontFamily = mono,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = BrushOf(item.IsModular ? "TextOnAccentFillColorPrimaryBrush" : "KoInfoBrush"),
                },
            };
            var titleTxt = new TextBlock
            {
                Text = item.Title,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(codePill, 0);
            Grid.SetColumn(titleTxt, 1);
            titleGrid.Children.Add(codePill);
            titleGrid.Children.Add(titleTxt);

            FrameworkElement feeElem = item.ExcludeFromTuition
                ? BuildIconBadge("\uE8EC", "Excluded · ₱0.00", "KoDangerSoftBrush", "KoDangerBrush")
                : new TextBlock
                {
                    Text = $"₱{item.ComputedTotalFee:N2}",
                    FontFamily = mono,
                    FontSize = 13.5,
                    FontWeight = FontWeights.Bold,
                    TextAlignment = TextAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = BrushOf(item.IsModular ? "KoInfoBrush" : "KoSuccessBrush"),
                };

            var captured = item;
            var removeBtn = new Button
            {
                Padding = new Thickness(7, 5, 7, 5),
                CornerRadius = new CornerRadius(5),
                IsEnabled = !IsTerminalLocked,
                Background = BrushOf("KoDangerSoftBrush"),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 11, Foreground = BrushOf("KoDangerBrush") },
            };
            ToolTipService.SetToolTip(removeBtn, "Remove subject from enrollment");
            removeBtn.Click += (_, _) =>
            {
                _subjects.Remove(captured);
                if (_originalSubjectIds.Contains(captured.SubjectId) && !_removedSubjects.Any(r => r.SubjectId == captured.SubjectId))
                    _removedSubjects.Add(captured);
                MarkDirty();
                RenderSubjects();
                RenderRemovedRestoreBar();
                RenderCatalogList();
                RebuildTimetable();
                ScheduleFeeRecalc();
            };

            Grid.SetColumn(titleGrid, 0);
            Grid.SetColumn(feeElem, 1);
            Grid.SetColumn(removeBtn, 2);
            topRow.Children.Add(titleGrid);
            topRow.Children.Add(feeElem);
            topRow.Children.Add(removeBtn);
            outer.Children.Add(topRow);

            // Line 2: Spacious color-coded action controls + status pills
            var controlsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };

            // Color-coded Section Picker button
            var secBgKey = hasClash ? "KoDangerSoftBrush" : (item.ClassId.HasValue ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
            var secFgKey = hasClash ? "KoDangerBrush" : (item.ClassId.HasValue ? "KoSuccessBrush" : "KoWarningBrush");
            var secBtn = new Button
            {
                Padding = new Thickness(9, 4, 9, 5),
                CornerRadius = new CornerRadius(5),
                FontSize = 11.5,
                IsEnabled = !IsTerminalLocked,
                Background = BrushOf(secBgKey),
                BorderBrush = BrushOf(secFgKey),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = hasClash ? "\uE7BA" : (item.ClassId.HasValue ? "\uE787" : "\uE710"), FontSize = 10.5, Foreground = BrushOf(secFgKey) },
                        new TextBlock { Text = item.ClassId.HasValue ? item.SectionLabel : "Pick Section", FontWeight = FontWeights.SemiBold, Foreground = BrushOf(secFgKey) },
                        new FontIcon { Glyph = "\uE70D", FontSize = 8.5, Foreground = BrushOf(secFgKey) },
                    },
                },
            };
            ToolTipService.SetToolTip(secBtn, "Click to assign or swap class section");
            secBtn.Click += async (_, _) => await OpenSectionFlyoutAsync(captured, secBtn);
            _sectionButtons[item.SubjectId] = secBtn;
            controlsRow.Children.Add(secBtn);

            // Color-coded Units / Mode button (warm amber when Lab Only / Lec Only / Custom!)
            var unitGlyph = item.UnitModeKey == "lab_only" ? "\uE945" : (item.UnitModeKey == "lecture_only" ? "\uE82D" : "\uE70F");
            var unitsBtn = new Button
            {
                Padding = new Thickness(9, 4, 9, 5),
                CornerRadius = new CornerRadius(5),
                FontSize = 11.5,
                IsEnabled = !IsTerminalLocked,
                Background = BrushOf(item.HasCustomUnits ? "KoWarningSoftBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(item.HasCustomUnits ? "KoWarningBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = unitGlyph, FontSize = 10.5, Foreground = BrushOf(item.HasCustomUnits ? "KoWarningBrush" : "TextFillColorSecondaryBrush") },
                        new TextBlock
                        {
                            Text = item.UnitModeBadgeText,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = BrushOf(item.HasCustomUnits ? "KoWarningBrush" : "TextFillColorPrimaryBrush"),
                        },
                    },
                },
            };
            ToolTipService.SetToolTip(unitsBtn, "Click to edit Lecture/Lab units (Full, Lec Only, Lab Only, Custom) or manual fee override");
            unitsBtn.Click += async (_, _) => await OpenUnitEditorAsync(captured);
            controlsRow.Children.Add(unitsBtn);

            // Clear Modular button (blue glow when ON)
            var modBtn = new Button
            {
                IsEnabled = !IsTerminalLocked,
                Padding = new Thickness(9, 4, 9, 5),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(item.IsModular ? "KoInfoBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(item.IsModular ? "KoInfoBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE736", FontSize = 10.5, Foreground = BrushOf(item.IsModular ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") },
                        new TextBlock
                        {
                            Text = item.IsModular ? "Modular (+₱2,400)" : "Modular",
                            FontSize = 11.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = BrushOf(item.IsModular ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                        },
                    },
                },
            };
            ToolTipService.SetToolTip(modBtn, "Toggle Modular Learning Mode (+₱2,400, non-discounted)");
            modBtn.Click += (_, _) =>
            {
                captured.IsModular = !captured.IsModular;
                MarkDirty();
                RenderSubjects();
                ScheduleFeeRecalc();
            };
            controlsRow.Children.Add(modBtn);

            // Clear Exclude button (crimson/warning glow when ON)
            var exclBtn = new Button
            {
                IsEnabled = AreFeesEditable,
                Padding = new Thickness(9, 4, 9, 5),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(item.ExcludeFromTuition ? "KoDangerBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(item.ExcludeFromTuition ? "KoDangerBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = item.ExcludeFromTuition ? "\uE73E" : "\uE8EC", FontSize = 10.5, Foreground = BrushOf(item.ExcludeFromTuition ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush") },
                        new TextBlock
                        {
                            Text = item.ExcludeFromTuition ? "Excluded" : "Exclude",
                            FontSize = 11.5,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = BrushOf(item.ExcludeFromTuition ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                        },
                    },
                },
            };
            ToolTipService.SetToolTip(exclBtn, "Exclude this subject from tuition billing (₱0.00)");
            exclBtn.Click += (_, _) =>
            {
                captured.ExcludeFromTuition = !captured.ExcludeFromTuition;
                MarkDirty();
                RenderSubjects();
                ScheduleFeeRecalc();
            };
            controlsRow.Children.Add(exclBtn);

            if (item.IsNewlyAdded) controlsRow.Children.Add(BuildIconBadge("\uE710", "Added", "KoSuccessSoftBrush", "KoSuccessBrush"));
            if (hasClash) controlsRow.Children.Add(BuildIconBadge("\uE7BA", "Time Clash", "KoDangerSoftBrush", "KoDangerBrush"));
            if (item.HasGrades) controlsRow.Children.Add(BuildIconBadge("\uE734", $"Graded: {item.GradeSummary}", "KoWarningSoftBrush", "KoWarningBrush"));
            if (item.HasFeeOverride) controlsRow.Children.Add(BuildIconBadge("\uE8C7", "Custom Price", "KoInfoSoftBrush", "KoInfoBrush"));

            outer.Children.Add(controlsRow);

            // Line 3: Schedule & instructor caption
            var schedRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            schedRow.Children.Add(new FontIcon
            {
                Glyph = item.ClassId.HasValue ? "\uE823" : "\uE7BA",
                FontSize = 10.5,
                Foreground = BrushOf(hasClash ? "KoDangerBrush" : (item.ClassId.HasValue ? "TextFillColorSecondaryBrush" : "KoWarningBrush")),
                VerticalAlignment = VerticalAlignment.Center,
            });
            schedRow.Children.Add(new TextBlock
            {
                Text = item.ClassId.HasValue ? $"{item.ScheduleSummary} · {item.Instructor}" : "No class section assigned — click 'Pick Section' to choose a schedule",
                FontSize = 11.5,
                Foreground = BrushOf(hasClash ? "KoDangerBrush" : (item.ClassId.HasValue ? "TextFillColorSecondaryBrush" : "KoWarningBrush")),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            outer.Children.Add(schedRow);

            Grid.SetColumn(leftBar, 0);
            Grid.SetColumn(outer, 1);
            cardLayout.Children.Add(leftBar);
            cardLayout.Children.Add(outer);
            card.Child = cardLayout;
            EditSubjectsListPanel.Children.Add(card);
        }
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
                Content = $"↺ Restore {rem.Code}{(rem.HasGrades ? " (Graded)" : "")}",
            };
            btn.Click += (_, _) =>
            {
                _removedSubjects.Remove(captured);
                _subjects.Add(captured);
                MarkDirty();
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
        var res = await _service.GetIntakeSubjectSectionsAsync(subjectId.ToString(), courseId);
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
        var blocks = counts.Where(kv => kv.Value >= 2).OrderByDescending(kv => kv.Value).Take(5).ToList();
        EditQuickBlocksContainer.Visibility = blocks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (name, cnt) in blocks)
        {
            var captured = name;
            var btn = new Button
            {
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoInfoSoftBrush"),
                BorderBrush = BrushOf("KoInfoBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5,
                    Children =
                    {
                        new FontIcon { Glyph = "\uE8FD", FontSize = 10, Foreground = BrushOf("KoInfoBrush") },
                        new TextBlock { Text = $"{name} ({cnt})", FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoInfoBrush") },
                    },
                },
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
    }

    private async Task OpenSectionFlyoutAsync(EnrollmentSubjectDraft sub, Button anchor)
    {
        await EnsureSectionsForSubjectAsync(sub.SubjectId);
        var secs = _loadedSectionsBySubject.TryGetValue(sub.SubjectId, out var list) ? list : [];
        var others = BuildTimetableInputs(excludeSubjectId: sub.SubjectId);

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var root = new StackPanel { Width = 330, Spacing = 6 };
        root.Children.Add(new TextBlock { Text = $"{sub.Code} — Assign Class Section", FontSize = 13, FontWeight = FontWeights.SemiBold });

        foreach (var sec in secs)
        {
            var clashes = ScheduleConflictEngine.FindCandidateSectionConflicts(sub.SubjectId.ToString(), sec, others);
            var isCur = sub.ClassId.HasValue && int.TryParse(sec.Id, out var cid) && cid == sub.ClassId.Value;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 8, 10, 8),
                Background = BrushOf(isCur ? "KoBrandAccentSoftBrush" : (clashes.Count > 0 ? "KoDangerSoftBrush" : "CardBackgroundFillColorDefaultBrush")),
                BorderBrush = BrushOf(isCur ? "KoBrandAccentBrush" : (clashes.Count > 0 ? "KoDangerBrush" : "CardStrokeColorDefaultBrush")),
            };
            var stack = new StackPanel { Spacing = 2 };
            var seats = sec.MaxSlots > 0 ? $"{sec.EnrolledCount}/{sec.MaxSlots} seats" : "Unlimited";
            stack.Children.Add(new TextBlock { Text = $"Section {sec.Section} · {seats}{(sec.IsFull ? " [FULL]" : "")}", FontSize = 12, FontWeight = FontWeights.SemiBold });
            stack.Children.Add(new TextBlock { Text = $"{sec.Schedule} · {sec.Faculty}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
            if (clashes.Count > 0)
                stack.Children.Add(new TextBlock { Text = $"⚠ Clash: {string.Join("; ", clashes)}", FontSize = 11, Foreground = BrushOf("KoDangerBrush"), TextWrapping = TextWrapping.Wrap });
            btn.Content = stack;
            var captured = sec;
            btn.Click += (_, _) =>
            {
                ApplySection(sub, captured);
                MarkDirty();
                flyout.Hide();
                RebuildTimetable();
                RenderSubjects();
            };
            root.Children.Add(btn);
        }

        var clearBtn = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Content = "Unassign Section" };
        clearBtn.Click += (_, _) =>
        {
            ApplySection(sub, null);
            MarkDirty();
            flyout.Hide();
            RebuildTimetable();
            RenderSubjects();
        };
        root.Children.Add(clearBtn);

        flyout.Content = new ScrollViewer { MaxHeight = 360, Content = root };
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
        DockFeesTab.Text = _additionalFees.Count > 0 ? $"Additional Fees ({_additionalFees.Count})" : "Additional Fees";
        EditAdditionalFeesPanel.Children.Clear();
        if (_additionalFees.Count == 0)
        {
            EditAdditionalFeesPanel.Children.Add(new TextBlock { Text = "No additional fees on this enrollment.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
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
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconTile = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(fee.IsReceiptedOrSeparateLocked ? "KoInfoSoftBrush" : "KoBrandAccentSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon
                {
                    Glyph = fee.IsReceiptedOrSeparateLocked ? "\uE72E" : "\uE825",
                    FontSize = 12,
                    Foreground = BrushOf(fee.IsReceiptedOrSeparateLocked ? "KoInfoBrush" : "KoBrandAccentTextBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };

            var nameStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock { Text = fee.FeeName, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrWhiteSpace(fee.TransactionNumber))
                nameStack.Children.Add(BuildIconBadge("\uE73E", $"Receipt #{fee.TransactionNumber}", "KoSuccessSoftBrush", "KoSuccessBrush"));

            var badge = fee.IsReceiptedOrSeparateLocked
                ? BuildIconBadge("\uE72E", "Protected", "KoInfoSoftBrush", "KoInfoBrush")
                : (fee.IsSeparateTransaction ? BuildIconBadge("\uE8A5", "Separate Receipt", "KoInfoSoftBrush", "KoInfoBrush") : new Border());
            var amt = new TextBlock { Text = $"₱{fee.Amount:N2}", FontFamily = mono, FontSize = 13, FontWeight = FontWeights.Bold, Foreground = BrushOf("KoBrandAccentTextBrush"), VerticalAlignment = VerticalAlignment.Center };

            var captured = fee;
            var delBtn = new Button
            {
                Padding = new Thickness(7, 4, 7, 4),
                CornerRadius = new CornerRadius(5),
                IsEnabled = AreFeesEditable && !fee.IsReceiptedOrSeparateLocked,
                Background = BrushOf(fee.IsReceiptedOrSeparateLocked ? "KoSurfaceSubtleBrush" : "KoDangerSoftBrush"),
                BorderThickness = new Thickness(0),
                Content = new FontIcon
                {
                    Glyph = fee.IsReceiptedOrSeparateLocked ? "\uE72E" : "\uE74D",
                    FontSize = 11,
                    Foreground = BrushOf(fee.IsReceiptedOrSeparateLocked ? "TextFillColorSecondaryBrush" : "KoDangerBrush"),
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

            Grid.SetColumn(iconTile, 0); Grid.SetColumn(nameStack, 1); Grid.SetColumn(badge, 2); Grid.SetColumn(amt, 3); Grid.SetColumn(delBtn, 4);
            g.Children.Add(iconTile); g.Children.Add(nameStack); g.Children.Add(badge); g.Children.Add(amt); g.Children.Add(delBtn);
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
        DockTransactionsTab.Text = txns.Count > 0 ? $"Transactions ({txns.Count})" : "Transactions";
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
                Padding = new Thickness(10, 9, 12, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var bar = new Border { Width = 3.5, CornerRadius = new CornerRadius(2), Background = BrushOf("KoSuccessBrush") };
            var iconTile = new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSuccessSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon { Glyph = "\uE8C7", FontSize = 12.5, Foreground = BrushOf("KoSuccessBrush"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };

            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(BuildMiniBadge(string.IsNullOrWhiteSpace(tx.InvoiceNumber) ? "NO-OR" : tx.InvoiceNumber, "KoSuccessSoftBrush", "KoSuccessBrush"));
            head.Children.Add(BuildMiniBadge(tx.PaymentMethod, "KoInfoSoftBrush", "KoInfoBrush"));
            left.Children.Add(head);
            left.Children.Add(new TextBlock { Text = $"{tx.Description} · {tx.DateLabel}", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            var amt = new TextBlock { Text = $"₱{tx.Amount:N2}", FontFamily = mono, FontSize = 13.5, FontWeight = FontWeights.Bold, Foreground = BrushOf("KoSuccessBrush"), VerticalAlignment = VerticalAlignment.Center };

            var capturedTx = tx;
            var editBtn = new Button { Content = "Edit", FontSize = 11.5, Padding = new Thickness(10, 4, 10, 4), IsEnabled = tx.CanEdit && CanManageTuitionFees };
            editBtn.Click += async (_, _) => await OpenEditTransactionDialogAsync(capturedTx);

            Grid.SetColumn(bar, 0); Grid.SetColumn(iconTile, 1); Grid.SetColumn(left, 2); Grid.SetColumn(amt, 3); Grid.SetColumn(editBtn, 4);
            g.Children.Add(bar); g.Children.Add(iconTile); g.Children.Add(left); g.Children.Add(amt); g.Children.Add(editBtn);
            row.Child = g;
            EditTransactionsListPanel.Children.Add(row);
        }
    }

    private async void RecordTransactionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var dlg = new TransactionEditorDialog(_options?.PaymentMethods ?? [], null, _detail.Balance) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var res = await _service.StoreTransactionAsync(_detail.Id, new StoreEnrollmentTransactionRequest(
            dlg.ResultInvoiceNumber, dlg.ResultPaymentMethod, dlg.ResultTotalAmount, dlg.ResultDescription, dlg.ResultSettlements));
        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not record payment.");
            return;
        }
        _detail = res.Data;
        RenderTransactions();
        RenderDiffRail();
        ApplyGuardsAndLocks(_detail);
        ShowFeedback(InfoBarSeverity.Success, $"Recorded payment {dlg.ResultInvoiceNumber} (₱{dlg.ResultTotalAmount:N2}).");
    }

    private async Task OpenEditTransactionDialogAsync(EnrollmentTransactionDto tx)
    {
        if (_detail is null) return;
        var dlg = new TransactionEditorDialog(_options?.PaymentMethods ?? [], tx) { XamlRoot = XamlRoot };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var res = await _service.UpdateTransactionAsync(_detail.Id, tx.Id, new UpdateEnrollmentTransactionRequest(
            dlg.ResultInvoiceNumber, dlg.ResultTotalAmount, dlg.ResultPaymentMethod, dlg.ResultDescription, dlg.ResultSettlements));
        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not update transaction.");
            return;
        }
        _detail = res.Data;
        RenderTransactions();
        RenderDiffRail();
        ApplyGuardsAndLocks(_detail);
        ShowFeedback(InfoBarSeverity.Success, $"Updated transaction {dlg.ResultInvoiceNumber} and synced balance.");
    }

    private async void RecalculateBalanceBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var res = await _service.RecalculateBalanceAsync(_detail.Id, recomputeAssessment: false);
        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not recalculate balance.");
            return;
        }
        _detail = res.Data;
        RenderTransactions();
        RenderDiffRail();
        ApplyGuardsAndLocks(_detail);
        ShowFeedback(InfoBarSeverity.Success, $"Tuition balance synced (Balance: ₱{_detail.Balance:N2}).");
    }

    private void RenderHistory()
    {
        var items = _detail?.EditHistory ?? [];
        DockHistoryTab.Text = items.Count > 0 ? $"Audit History ({items.Count})" : "Audit History";
        EditHistoryListPanel.Children.Clear();
        if (items.Count == 0)
        {
            EditHistoryListPanel.Children.Add(new TextBlock { Text = "No edit history recorded yet.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }
        foreach (var h in items)
        {
            var border = new Border
            {
                Padding = new Thickness(11, 9, 11, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Background = BrushOf("KoInfoSoftBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new FontIcon { Glyph = "\uE81C", FontSize = 11, Foreground = BrushOf("KoInfoBrush"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            };
            var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(h.Description) ? h.Event : h.Description, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock { Text = $"{h.CauserName} · {h.CreatedAt}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            Grid.SetColumn(dot, 0); Grid.SetColumn(stack, 1);
            g.Children.Add(dot); g.Children.Add(stack);
            border.Child = g;
            EditHistoryListPanel.Children.Add(border);
        }
    }

    // ======================== DIFF RAIL & LIVE FEE CALC ========================

    private void TermField_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressEvents) return;
        IntakeCategoryComboBox.Visibility = GetSelectedYearLevel() == 1 ? Visibility.Visible : Visibility.Collapsed;
        MarkDirty();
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
        var nameBox = new TextBox { Header = "Preset Name *", PlaceholderText = "e.g. Academic Grant" };
        var pctBox = new NumberBox { Header = "Percentage (%) *", Minimum = 0, Maximum = 100, Value = 20, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var dlg = new ContentDialog
        {
            Title = "Create Discount Preset",
            PrimaryButtonText = "Create",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            Content = new StackPanel { Spacing = 10, MinWidth = 320, Children = { nameBox, pctBox } },
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary || string.IsNullOrWhiteSpace(nameBox.Text)) return;

        var res = await _service.CreateDiscountPresetAsync(new CreateDiscountPresetRequest(nameBox.Text.Trim(), (int)Math.Round(SafeNum(pctBox))));
        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not create discount preset.");
            return;
        }
        var list = new List<EnrollmentDiscountOptionDto>(_options?.Discounts ?? []);
        list.Add(res.Data);
        if (_options is not null) _options = _options with { Discounts = list };
        _suppressEvents = true;
        PopulateDiscountCombo(list, res.Data.Id);
        EditDiscountPctBox.Value = res.Data.Percentage;
        _suppressEvents = false;
        MarkDirty();
        ScheduleFeeRecalc();
    }

    private void MarkDirty()
    {
        _isDirty = true;
        UpdateLiveDiffBadge();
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
        var totalUnits = _subjects.Sum(s => s.TotalEnrolledUnits);
        RailUnitsText.Text = $"{totalUnits} / 24 units";
        RailUnitsPill.Background = BrushOf(totalUnits > 24 ? "KoWarningSoftBrush" : "KoInfoSoftBrush");
        RailUnitsText.Foreground = BrushOf(totalUnits > 24 ? "KoWarningBrush" : "KoInfoBrush");
        RailUnitsBar.Value = Math.Min(totalUnits, 24);
        RailUnitsBar.Foreground = BrushOf(totalUnits > 24 ? "KoWarningBrush" : "KoInfoBrush");

        var lecU = _subjects.Sum(s => s.EnrolledLectureUnits);
        var labU = _subjects.Sum(s => s.EnrolledLaboratoryUnits);
        var modC = _subjects.Count(s => s.IsModular);
        var exclC = _subjects.Count(s => s.ExcludeFromTuition);
        RailUnitChipsPanel.Children.Clear();
        RailUnitChipsPanel.Children.Add(BuildMiniBadge($"{lecU} Lec", "KoInfoSoftBrush", "KoInfoBrush"));
        if (labU > 0) RailUnitChipsPanel.Children.Add(BuildMiniBadge($"{labU} Lab", "KoWarningSoftBrush", "KoWarningBrush"));
        if (modC > 0) RailUnitChipsPanel.Children.Add(BuildMiniBadge($"{modC} Modular", "KoInfoSoftBrush", "KoInfoBrush"));
        if (exclC > 0) RailUnitChipsPanel.Children.Add(BuildMiniBadge($"{exclC} Excl", "KoDangerSoftBrush", "KoDangerBrush"));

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

        EditFeeBreakdownGrid.Children.Clear();
        EditFeeBreakdownGrid.RowDefinitions.Clear();
        EditFeeBreakdownGrid.ColumnDefinitions.Clear();
        EditFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        EditFeeBreakdownGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var r = 0;
        AddFeeRow(EditFeeBreakdownGrid, r++, "Gross Lecture", $"₱{grossLec:N2}", glyph: "\uE82D", iconBrushKey: "KoInfoBrush");
        if (discAmt > 0) AddFeeRow(EditFeeBreakdownGrid, r++, $"Discount ({SafeNum(EditDiscountPctBox):0.#}%)", $"-₱{discAmt:N2}", "KoSuccessBrush", "\uE8EC", "KoSuccessBrush");
        AddFeeRow(EditFeeBreakdownGrid, r++, "Laboratory", $"₱{labFee:N2}", glyph: "\uE945", iconBrushKey: "KoWarningBrush");
        if (modFee > 0) AddFeeRow(EditFeeBreakdownGrid, r++, "Modular Surcharge", $"₱{modFee:N2}", "KoInfoBrush", "\uE736", "KoInfoBrush");
        AddFeeRow(EditFeeBreakdownGrid, r++, "Miscellaneous", $"₱{misc:N2}", glyph: "\uE71D", iconBrushKey: "TextFillColorSecondaryBrush");
        if (addTotal > 0) AddFeeRow(EditFeeBreakdownGrid, r++, "Additional Fees", $"₱{addTotal:N2}", "KoBrandAccentTextBrush", "\uE825", "KoBrandAccentTextBrush");

        var delta = Math.Round(newTotal - prevTotal, 2);
        var signedBal = Math.Round(newTotal - paid, 2);

        DiffPrevTotalText.Text = $"₱{prevTotal:N2}";
        DiffNewTotalText.Text = $"₱{newTotal:N2}";
        DiffDeltaText.Text = delta > 0 ? $"+₱{delta:N2}" : (delta < 0 ? $"-₱{Math.Abs(delta):N2}" : "No change");
        DiffDeltaPill.Background = BrushOf(delta > 0 ? "KoWarningSoftBrush" : (delta < 0 ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush"));
        DiffDeltaText.Foreground = BrushOf(delta > 0 ? "KoWarningBrush" : (delta < 0 ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"));
        DiffPaidText.Text = $"₱{paid:N2}";

        if (signedBal < -0.005)
        {
            DiffProjectedLabel.Text = "Overpayment Credit";
            DiffProjectedValue.Text = $"₱{Math.Abs(signedBal):N2}";
            DiffProjectedValue.Foreground = BrushOf("KoSuccessBrush");
        }
        else
        {
            DiffProjectedLabel.Text = "Projected Balance";
            DiffProjectedValue.Text = $"₱{Math.Max(0, signedBal):N2}";
            DiffProjectedValue.Foreground = BrushOf(signedBal <= 0.005 ? "KoSuccessBrush" : "TextFillColorPrimaryBrush");
        }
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
        LiveDiffBadgeText.Text = $"+{added} / -{removed} · Δ {sign}₱{Math.Abs(delta):N2}";
        LiveDiffBadge.Visibility = Visibility.Visible;
    }

    // ======================== SAVE & GRADE-LOSS CONFIRMATION ========================

    private async void SaveChangesButton_Click(object sender, RoutedEventArgs e) => await SaveAsync(confirmGradeLoss: false);

    private async Task SaveAsync(bool confirmGradeLoss)
    {
        if (_detail is null || IsTerminalLocked) return;
        if (_subjects.Count == 0)
        {
            ShowFeedback(InfoBarSeverity.Error, "An enrollment must contain at least one subject.");
            return;
        }

        // Pre-flight grade-loss prompt if dropping any graded subject
        var droppedGraded = _removedSubjects.Where(r => r.HasGrades).Select(r => $"{r.Code} ({r.GradeSummary})").ToList();
        if (droppedGraded.Count > 0 && !confirmGradeLoss)
        {
            var confirm = await PromptGradeLossAsync(droppedGraded);
            if (!confirm) return;
            confirmGradeLoss = true;
        }

        SaveChangesButton.IsEnabled = false;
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
                ForceOverload: EditForceOverloadCheck.IsChecked == true,
                OverrideWindow: OverrideWindowCheck.IsChecked == true,
                OverrideHolds: OverrideHoldsCheck.IsChecked == true,
                OverrideHoldsReason: OverrideHoldsCheck.IsChecked == true ? OverrideHoldsReasonBox.Text.Trim() : null,
                OverrideScheduleConflicts: EditOverrideConflictsCheck.IsChecked == true,
                ConfirmGradeLoss: confirmGradeLoss,
                NotifyStudent: NotifyStudentCheck.IsChecked == true,
                ChangeReason: string.IsNullOrWhiteSpace(ChangeReasonBox.Text) ? null : ChangeReasonBox.Text.Trim());

            var res = await _service.UpdateEnrollmentAsync(_detail.Id, req);
            if (!res.IsSuccess)
            {
                if (res.RequiresGradeLossConfirmation && !confirmGradeLoss)
                {
                    if (await PromptGradeLossAsync(res.GradedSubjects ?? ["Graded subject"]))
                    {
                        await SaveAsync(confirmGradeLoss: true);
                    }
                    return;
                }
                ShowFeedback(InfoBarSeverity.Error, res.Message);
                return;
            }

            _isDirty = false;
            EnrollmentPageFeedback.PendingResult = ApiResult<string>.Success(res.Message);
            Frame?.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(_detail.Id, _queueIds));
        }
        finally
        {
            SaveChangesButton.IsEnabled = !IsTerminalLocked;
        }
    }

    private async Task<bool> PromptGradeLossAsync(List<string> subjects)
    {
        var dlg = new ContentDialog
        {
            Title = "Confirm Dropping Graded Subject(s)",
            Content = $"You are removing subject(s) that already have recorded grades:\n\n• {string.Join("\n• ", subjects)}\n\nRemoving them will unlink their enrollment grades. Continue anyway?",
            PrimaryButtonText = "Confirm & Save Changes",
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
                Title = "Discard Unsaved Changes?",
                Content = "You have unsaved edits on this enrollment. Leave without saving?",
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

    private void RenderStudentIdentityBadges(EnrollmentDetailDto d)
    {
        StudentIdentityBadgesPanel.Children.Clear();
        StudentIdentityBadgesPanel.Children.Add(BuildMiniBadge($"ID {d.StudentId}", "KoSurfaceSubtleBrush", "TextFillColorPrimaryBrush"));
        if (!string.IsNullOrWhiteSpace(d.Program))
        {
            StudentIdentityBadgesPanel.Children.Add(EnterpriseVisualHelper.CreateProgramBadge(this, d.Program));
        }
        StudentIdentityBadgesPanel.Children.Add(BuildMiniBadge($"Year {d.YearLevel}", "KoBrandAccentSoftBrush", "KoBrandAccentTextBrush"));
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
}
