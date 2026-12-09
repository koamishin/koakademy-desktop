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
        HeaderTermText.Text = $"SY {d.SchoolYear} · Sem {d.Semester}";
        StudentAvatar.DisplayName = d.StudentName;
        StudentNameText.Text = d.StudentName;
        StudentMetaText.Text = $"ID {d.StudentId} · {d.Program} — {d.ProgramTitle} · {d.Email}";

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
        RenderCatalogList();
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
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf(alreadyIn ? "KoBrandAccentSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf("CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1 };
            left.Children.Add(new TextBlock { Text = $"{sub.Code} — {sub.Title}", FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            left.Children.Add(new TextBlock { Text = $"Yr {sub.AcademicYear} · Sem {sub.Semester} · {(int)sub.Lecture}L + {(int)sub.Laboratory}Lab ({sub.Units:0.#}u)", FontFamily = mono, FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            var captured = sub;
            var btn = new Button { Content = alreadyIn ? "In Load ✓" : "+ Add", IsEnabled = !alreadyIn && !IsTerminalLocked, Padding = new Thickness(10, 4, 10, 4), FontSize = 11.5 };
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

        if (_subjects.Count == 0)
        {
            EditSubjectsListPanel.Children.Add(new TextBlock
            {
                Text = "No subjects in this enrollment. Click '+ Add Subjects' above to add at least one subject.",
                FontSize = 12,
                Foreground = BrushOf("KoDangerBrush"),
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

            var card = new Border
            {
                Padding = new Thickness(12, 9, 12, 9),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(hasClash ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(hasClash ? "KoDangerBrush" : (item.IsNewlyAdded ? "KoSuccessBrush" : (item.HasCustomUnits ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"))),
                BorderThickness = new Thickness(1),
            };

            var outer = new StackPanel { Spacing = 6 };
            var top = new Grid { ColumnSpacing = 8 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            head.Children.Add(new TextBlock { Text = item.Code, FontFamily = mono, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            head.Children.Add(new TextBlock { Text = item.Title, FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis });
            left.Children.Add(head);

            var badges = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            if (item.IsNewlyAdded) badges.Children.Add(BuildMiniBadge("Added", "KoSuccessSoftBrush", "KoSuccessBrush"));
            if (hasClash) badges.Children.Add(BuildMiniBadge("Time Clash", "KoDangerSoftBrush", "KoDangerBrush"));
            if (item.HasGrades) badges.Children.Add(BuildMiniBadge($"Graded: {item.GradeSummary}", "KoWarningSoftBrush", "KoWarningBrush"));
            if (item.HasFeeOverride) badges.Children.Add(BuildMiniBadge("Fee Override", "KoInfoSoftBrush", "KoInfoBrush"));
            if (!item.ClassId.HasValue) badges.Children.Add(BuildMiniBadge("Unassigned", "KoWarningSoftBrush", "KoWarningBrush"));
            if (badges.Children.Count > 0) left.Children.Add(badges);

            var captured = item;
            // Section Picker button
            var secBtn = new Button
            {
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(4),
                FontSize = 11.5,
                IsEnabled = !IsTerminalLocked,
                Background = BrushOf(item.ClassId.HasValue ? "CardBackgroundFillColorDefaultBrush" : "KoWarningSoftBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = item.ClassId.HasValue ? item.SectionLabel : "Pick Section", FontWeight = FontWeights.SemiBold },
                        new FontIcon { Glyph = "\uE70D", FontSize = 8.5 },
                    },
                },
            };
            secBtn.Click += async (_, _) => await OpenSectionFlyoutAsync(captured, secBtn);
            _sectionButtons[item.SubjectId] = secBtn;

            // Units / Mode button (Lab Only / Lec Only / Custom / Fee Override)
            var unitsBtn = new Button
            {
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(4),
                FontSize = 11.5,
                IsEnabled = !IsTerminalLocked,
                Background = BrushOf(item.HasCustomUnits ? "KoBrandAccentSoftBrush" : "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = BrushOf(item.HasCustomUnits ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = item.UnitModeBadgeText, FontWeight = FontWeights.SemiBold },
                        new FontIcon { Glyph = "\uE70F", FontSize = 9.5 },
                    },
                },
            };
            unitsBtn.Click += async (_, _) => await OpenUnitEditorAsync(captured);

            var modBtn = new ToggleButton { Content = "Mod", IsChecked = item.IsModular, IsEnabled = !IsTerminalLocked, Padding = new Thickness(7, 4, 7, 4), FontSize = 11 };
            modBtn.Click += (_, _) =>
            {
                captured.IsModular = modBtn.IsChecked == true;
                MarkDirty();
                RenderSubjects();
                ScheduleFeeRecalc();
            };

            var exclBtn = new ToggleButton { Content = "Excl", IsChecked = item.ExcludeFromTuition, IsEnabled = AreFeesEditable, Padding = new Thickness(7, 4, 7, 4), FontSize = 11 };
            exclBtn.Click += (_, _) =>
            {
                captured.ExcludeFromTuition = exclBtn.IsChecked == true;
                MarkDirty();
                RenderSubjects();
                ScheduleFeeRecalc();
            };

            var feeTxt = new TextBlock
            {
                Text = item.ExcludeFromTuition ? "Excluded" : $"₱{item.ComputedTotalFee:N2}",
                FontFamily = mono,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                MinWidth = 72,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var removeBtn = new Button
            {
                Padding = new Thickness(6, 4, 6, 4),
                IsEnabled = !IsTerminalLocked,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Content = new FontIcon { Glyph = "\uE711", FontSize = 11, Foreground = BrushOf("KoDangerBrush") },
            };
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

            Grid.SetColumn(left, 0);
            Grid.SetColumn(secBtn, 1);
            Grid.SetColumn(unitsBtn, 2);
            Grid.SetColumn(modBtn, 3);
            Grid.SetColumn(exclBtn, 4);
            Grid.SetColumn(feeTxt, 5);
            Grid.SetColumn(removeBtn, 6);
            top.Children.Add(left);
            top.Children.Add(secBtn);
            top.Children.Add(unitsBtn);
            top.Children.Add(modBtn);
            top.Children.Add(exclBtn);
            top.Children.Add(feeTxt);
            top.Children.Add(removeBtn);

            outer.Children.Add(top);
            outer.Children.Add(new TextBlock
            {
                Text = item.ClassId.HasValue ? $"{item.ScheduleSummary} · {item.Instructor}" : "No class section assigned",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            card.Child = outer;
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
            var btn = new Button { Content = $"{name} ({cnt})", Padding = new Thickness(9, 3, 9, 3), FontSize = 11 };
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
        EditAdditionalFeesPanel.Children.Clear();
        if (_additionalFees.Count == 0)
        {
            EditAdditionalFeesPanel.Children.Add(new TextBlock { Text = "No additional fees on this enrollment.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }
        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var fee in _additionalFees)
        {
            var row = new Border { Padding = new Thickness(11, 8, 11, 8), CornerRadius = new CornerRadius(5), Background = BrushOf("KoSurfaceSubtleBrush") };
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameStack = new StackPanel { Spacing = 1 };
            nameStack.Children.Add(new TextBlock { Text = fee.FeeName, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrWhiteSpace(fee.TransactionNumber))
                nameStack.Children.Add(new TextBlock { Text = $"Receipt: {fee.TransactionNumber}", FontSize = 11, Foreground = BrushOf("KoSuccessBrush") });

            var badge = fee.IsReceiptedOrSeparateLocked
                ? BuildMiniBadge("Protected", "KoInfoSoftBrush", "KoInfoBrush")
                : (fee.IsSeparateTransaction ? BuildMiniBadge("Separate Receipt", "KoInfoSoftBrush", "KoInfoBrush") : new Border());
            var amt = new TextBlock { Text = $"₱{fee.Amount:N2}", FontFamily = mono, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };

            var captured = fee;
            var delBtn = new Button
            {
                Padding = new Thickness(7, 4, 7, 4),
                IsEnabled = AreFeesEditable && !fee.IsReceiptedOrSeparateLocked,
                Content = new FontIcon { Glyph = fee.IsReceiptedOrSeparateLocked ? "\uE72E" : "\uE74D", FontSize = 11 },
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
        EditTransactionsListPanel.Children.Clear();
        var txns = _detail?.Transactions ?? [];
        if (txns.Count == 0)
        {
            EditTransactionsListPanel.Children.Add(new TextBlock { Text = "No payment transactions recorded yet.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }
        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var tx in txns)
        {
            var row = new Border { Padding = new Thickness(11, 8, 11, 8), CornerRadius = new CornerRadius(5), Background = BrushOf("KoSurfaceSubtleBrush") };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1 };
            left.Children.Add(new TextBlock { Text = $"{tx.InvoiceNumber} · {tx.PaymentMethod}", FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            left.Children.Add(new TextBlock { Text = $"{tx.Description} · {tx.DateLabel}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            var amt = new TextBlock { Text = $"₱{tx.Amount:N2}", FontFamily = mono, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoSuccessBrush"), VerticalAlignment = VerticalAlignment.Center };

            var capturedTx = tx;
            var editBtn = new Button { Content = "Edit", FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3), IsEnabled = tx.CanEdit && CanManageTuitionFees };
            editBtn.Click += async (_, _) => await OpenEditTransactionDialogAsync(capturedTx);

            Grid.SetColumn(left, 0); Grid.SetColumn(amt, 1); Grid.SetColumn(editBtn, 2);
            g.Children.Add(left); g.Children.Add(amt); g.Children.Add(editBtn);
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
        EditHistoryListPanel.Children.Clear();
        var items = _detail?.EditHistory ?? [];
        if (items.Count == 0)
        {
            EditHistoryListPanel.Children.Add(new TextBlock { Text = "No edit history recorded yet.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }
        foreach (var h in items)
        {
            var border = new Border { Padding = new Thickness(11, 8, 11, 8), CornerRadius = new CornerRadius(5), Background = BrushOf("KoSurfaceSubtleBrush") };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(h.Description) ? h.Event : h.Description, FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(new TextBlock { Text = $"{h.CauserName} · {h.CreatedAt}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            border.Child = stack;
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
        RailUnitsBar.Value = Math.Min(totalUnits, 24);
        RailUnitsBar.Foreground = BrushOf(totalUnits > 24 ? "KoWarningBrush" : "AccentFillColorDefaultBrush");
        RailUnitsSubText.Text = $"{_subjects.Count} subj · {_subjects.Sum(s => s.EnrolledLectureUnits)}L + {_subjects.Sum(s => s.EnrolledLaboratoryUnits)}Lab · {_subjects.Count(s => s.IsModular)} mod · {_subjects.Count(s => s.ExcludeFromTuition)} excl";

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
        AddFeeRow(EditFeeBreakdownGrid, r++, "Gross Lecture", $"₱{grossLec:N2}");
        if (discAmt > 0) AddFeeRow(EditFeeBreakdownGrid, r++, $"Discount ({SafeNum(EditDiscountPctBox):0.#}%)", $"-₱{discAmt:N2}", "KoSuccessBrush");
        AddFeeRow(EditFeeBreakdownGrid, r++, "Laboratory", $"₱{labFee:N2}");
        if (modFee > 0) AddFeeRow(EditFeeBreakdownGrid, r++, "Modular Surcharge", $"₱{modFee:N2}", "KoInfoBrush");
        AddFeeRow(EditFeeBreakdownGrid, r++, "Miscellaneous", $"₱{misc:N2}");
        if (addTotal > 0) AddFeeRow(EditFeeBreakdownGrid, r++, "Additional Fees", $"₱{addTotal:N2}");

        var delta = Math.Round(newTotal - prevTotal, 2);
        var signedBal = Math.Round(newTotal - paid, 2);

        DiffPrevTotalText.Text = $"₱{prevTotal:N2}";
        DiffNewTotalText.Text = $"₱{newTotal:N2}";
        DiffDeltaText.Text = delta > 0 ? $"+₱{delta:N2}" : (delta < 0 ? $"-₱{Math.Abs(delta):N2}" : "₱0.00");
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

    private Border BuildMiniBadge(string text, string bgKey, string fgKey) => new()
    {
        Padding = new Thickness(6, 2, 6, 2),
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
}
