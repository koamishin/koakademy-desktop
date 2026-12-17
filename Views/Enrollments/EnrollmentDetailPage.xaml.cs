using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments.Controls;
using KoAkademyDesktop.Views.Students;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentDetailPage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;
    private readonly DesktopDocumentService _documents;
    private readonly AppFeedbackService _feedback;

    private string _enrollmentId = string.Empty;
    private List<string> _queueIds = [];
    private string _activeTab = "load";
    private bool _suppressTabChange;
    private bool _suppressLoadSubjectChange;
    private bool _loadChangeExpanded;

    private EnrollmentOptionsDto? _options;
    private EnrollmentDetailDto? _detail;
    private LoadChangesIndexDto? _loadChanges;
    private TransferOptionsDto? _transferOptions;
    private string? _activeCashierTransitionKey;
    private IReadOnlyList<ScheduleConflictDto> _activeConflicts = [];
    private readonly Dictionary<string, TextBox> _separateFeeBoxes = new();
    private readonly Dictionary<string, Border> _subjectRowBorders = new();

    public EnrollmentDetailPage()
    {
        InitializeComponent();
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _documents = App.Services.GetRequiredService<DesktopDocumentService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        DetailTimetable.SubjectHovered += OnDetailTimetableHovered;
        DetailTimetable.SubjectClicked += OnDetailTimetableClicked;

        Loaded += EnrollmentDetailPage_Loaded;
        ActualThemeChanged += (_, _) =>
        {
            if (_detail is not null)
            {
                var savedNoReceipt = CashierNoReceiptToggle.IsOn;
                var savedInvoice = CashierInvoiceBox.Text;
                var savedReason = CashierReasonBox.Text;
                var savedReg = CashierRegFeeBox.Value;
                var savedTuition = CashierTuitionFeeBox.Value;
                var savedMisc = CashierMiscFeeBox.Value;
                var savedOthers = CashierOthersFeeBox.Value;
                var savedSep = _separateFeeBoxes.ToDictionary(kv => kv.Key, kv => kv.Value.Text);

                RenderDetail(_detail);

                CashierNoReceiptToggle.IsOn = savedNoReceipt;
                CashierInvoiceBox.Text = savedInvoice;
                CashierReasonBox.Text = savedReason;
                CashierRegFeeBox.Value = savedReg;
                CashierTuitionFeeBox.Value = savedTuition;
                CashierMiscFeeBox.Value = savedMisc;
                CashierOthersFeeBox.Value = savedOthers;
                foreach (var (k, v) in savedSep)
                {
                    if (_separateFeeBoxes.TryGetValue(k, out var box))
                    {
                        box.Text = v;
                    }
                }
                UpdateCashierTotal();
            }
        };
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is EnrollmentDetailNavArgs args)
        {
            _enrollmentId = args.EnrollmentId;
            _queueIds = args.QueueIds ?? [];
            if (!string.IsNullOrWhiteSpace(args.InitialTab))
            {
                _activeTab = args.InitialTab;
            }
        }
        else if (e.Parameter is string id)
        {
            _enrollmentId = id;
            _queueIds = [id];
        }
    }

    private async void EnrollmentDetailPage_Loaded(object sender, RoutedEventArgs e)
    {
        SelectTab(_activeTab);
        if (EnrollmentPageFeedback.PendingResult is { } pending)
        {
            EnrollmentPageFeedback.PendingResult = null;
            ShowFeedback(pending);
        }

        var optRes = await _service.GetOptionsAsync();
        if (optRes.IsSuccess) _options = optRes.Data;

        PopulateStaticPickers();
        await LoadEnrollmentAsync();
    }

#if DEBUG
    public void SwitchToBillingTabForPreview() => SelectTab("billing");
#endif

    private void PopulateStaticPickers()
    {
        CashierMethodCombo.Items.Clear();
        var methods = _options?.PaymentMethods is { Count: > 0 }
            ? _options.PaymentMethods
            : [new("cash", "Cash"), new("gcash", "GCash"), new("bank_transfer", "Bank Transfer"), new("maya", "Maya"), new("check", "Check")];
        foreach (var m in methods)
        {
            CashierMethodCombo.Items.Add(new ComboBoxItem { Content = m.Label, Tag = m.Value });
        }
        CashierMethodCombo.SelectedIndex = 0;

        HoldOfficeCombo.Items.Clear();
        var offices = _options?.HoldOffices is { Count: > 0 }
            ? _options.HoldOffices
            : [new("registrar", "Registrar"), new("accounting", "Accounting / Finance"), new("library", "Library"), new("student_affairs", "Student Affairs")];
        foreach (var o in offices)
        {
            HoldOfficeCombo.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o.Value });
        }
        HoldOfficeCombo.SelectedIndex = 0;
    }

    private async Task LoadEnrollmentAsync()
    {
        if (string.IsNullOrWhiteSpace(_enrollmentId)) return;

        UpdateQueueChrome();
        var showSkeleton = _detail is null;
        if (showSkeleton)
        {
            DetailLoadingSkeleton.Visibility = Visibility.Visible;
        }
        else
        {
            DetailLoadingRing.IsActive = true;
            DetailLoadingRing.Visibility = Visibility.Visible;
        }

        var res = await _service.GetDetailAsync(_enrollmentId);

        DetailLoadingSkeleton.Visibility = Visibility.Collapsed;
        DetailLoadingRing.IsActive = false;
        DetailLoadingRing.Visibility = Visibility.Collapsed;

        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(ApiResult<string>.Failure(res.ErrorMessage ?? "Could not load enrollment record."));
            return;
        }

        _detail = res.Data;
        _loadChanges = null;
        _transferOptions = null;

        await EnsureCourseRatesAsync(_detail);
        RenderDetail(_detail);

        if (_activeTab == "load" && _loadChangeExpanded) await EnsureLoadChangesLoadedAsync();
        if (_activeTab == "transfer") await EnsureTransferOptionsLoadedAsync();
    }

    private async Task EnsureCourseRatesAsync(EnrollmentDetailDto d)
    {
        if (_options?.Courses is null
            || string.IsNullOrWhiteSpace(d.CourseId)
            || !int.TryParse(d.StudentRecordId, out var studentRecordId))
        {
            return;
        }

        var course = _options.Courses.FirstOrDefault(c => string.Equals(c.Id, d.CourseId, StringComparison.OrdinalIgnoreCase));
        if (course is null || course.LecPerUnit > 0)
        {
            return;
        }

        var candidates = (d.Subjects ?? []).Select(s => new RateProbeCandidate(
            int.TryParse(s.SubjectId, out var probeId) ? probeId : 0,
            s.SubjectCode,
            s.SubjectLectureUnits ?? s.EnrolledLectureUnits ?? (int)Math.Round(s.Units),
            s.SubjectLaboratoryUnits ?? s.EnrolledLaboratoryUnits ?? 0)).ToList();

        var (lec, lab) = await _service.ProbeCourseRatesAsync(
            studentRecordId, d.CourseId, candidates, _options.BillingDefaults, _options.SchoolYear, _options.Semester);
        if (lec <= 0 && lab <= 0)
        {
            return;
        }

        var updated = _options.Courses
            .Select(c => string.Equals(c.Id, d.CourseId, StringComparison.OrdinalIgnoreCase)
                ? c with { LecPerUnit = lec > 0 ? lec : c.LecPerUnit, LabPerUnit = lab > 0 ? lab : c.LabPerUnit }
                : c)
            .ToList();
        _options = _options with { Courses = updated };
    }

    private void UpdateQueueChrome()
    {
        var idx = _queueIds.IndexOf(_enrollmentId);
        if (idx >= 0 && _queueIds.Count > 1)
        {
            QueuePositionText.Text = $"{idx + 1} of {_queueIds.Count}";
            PrevButton.IsEnabled = idx > 0;
            NextButton.IsEnabled = idx < _queueIds.Count - 1;
        }
        else
        {
            QueuePositionText.Text = string.Empty;
            PrevButton.IsEnabled = false;
            NextButton.IsEnabled = false;
        }
    }

    private void RenderDetail(EnrollmentDetailDto d)
    {
        BreadcrumbStudentText.Text = d.StudentName;
        HeroAvatar.DisplayName = d.StudentName;
        HeroNameText.Text = d.StudentName;
        HeroSubtitleText.Text = $"{d.StudentId} · {d.ProgramTitle} · Year {d.YearLevel} · {d.TermLabel}";
        var contactParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(d.Email)) contactParts.Add(d.Email);
        if (!string.IsNullOrWhiteSpace(d.Phone)) contactParts.Add(d.Phone);
        HeroContactText.Text = string.Join(" · ", contactParts);
        HeroContactText.Visibility = contactParts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var statusLabel = d.IsTrashed ? "Trashed" : (d.IsCancelled ? "Cancelled" : d.Status);
        var (bg, fg) = GetStatusBrushes(statusLabel);
        HeroStatusBadge.Background = bg;
        HeroStatusText.Foreground = fg;
        HeroStatusText.Text = statusLabel;

        // Pipeline Stepper
        var steps = d.PipelineSteps is { Count: > 0 }
            ? d.PipelineSteps
            : [new("pending", "Pending", "Applied", "amber", false), new("verified", "Verified", "Verified", "blue", false), new("enrolled", "Enrolled", "Enrolled", "green", true)];
        var totalSteps = Math.Max(1, d.StageTotal > 0 ? d.StageTotal : steps.Count);
        var pct = d.IsCompleted ? 100 : Math.Clamp((d.StageIndex + 1) * 100.0 / totalSteps, 25, 100);
        HeroStageBar.Value = pct;
        HeroStageText.Text = d.IsCancelled ? "Cancelled" : (d.IsCompleted ? "Completed" : $"Step {d.StageIndex + 1} of {totalSteps}");
        HeroStageBar.Foreground = BrushOf(d.IsCancelled ? "KoDangerBrush" : (d.IsCompleted ? "KoSuccessBrush" : (d.StageIndex > 0 ? "KoInfoBrush" : "KoWarningBrush")));

        HeroStageLabelsGrid.Children.Clear();
        HeroStageLabelsGrid.ColumnDefinitions.Clear();
        for (var i = 0; i < steps.Count; i++)
        {
            HeroStageLabelsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var align = i == 0 ? HorizontalAlignment.Left : (i == steps.Count - 1 ? HorizontalAlignment.Right : HorizontalAlignment.Center);
            var isCurrent = !d.IsCancelled && i == d.StageIndex;
            var lbl = new TextBlock
            {
                Text = steps[i].Label,
                FontSize = 11.5,
                FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalAlignment = align,
                Foreground = BrushOf(isCurrent ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
            };
            Grid.SetColumn(lbl, i);
            HeroStageLabelsGrid.Children.Add(lbl);
        }

        // Actions & Documents menu visibility
        var canOperate = !d.IsCancelled && !d.IsTrashed;
        EditEnrollmentButton.IsEnabled = canOperate && d.CanEditEnrollment;
        EditEnrollmentButton.Visibility = d.IsTrashed ? Visibility.Collapsed : Visibility.Visible;
        MenuReenrollNextTermItem.Visibility = !d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;
        var isSuperAdmin = string.Equals(_session.User?.Role, "super_admin", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_session.User?.Role, "developer", StringComparison.OrdinalIgnoreCase);
        MenuQuickEnrollItem.Visibility = canOperate && !d.IsCompleted && isSuperAdmin ? Visibility.Visible : Visibility.Collapsed;
        MenuResendAssessmentItem.Visibility = canOperate ? Visibility.Visible : Visibility.Collapsed;
        DocPreviewAssessmentItem.IsEnabled = DocDirectDownloadAssessmentItem.IsEnabled = _documents.CanRenderAssessment(d);
        DocPreviewCorItem.IsEnabled = d.Documents?.CanDownloadCor ?? (d.IsCompleted && canOperate);
        DocPreviewRegFormItem.IsEnabled = d.Documents?.CanDownloadRegistrationForm ?? !d.IsTrashed;
        DocPreviewGradeReportItem.IsEnabled = d.Documents?.CanDownloadGradeReport ?? !d.IsTrashed;
        DocRegenerateAssessmentItem.IsEnabled = canOperate;
        MenuUndoAcademicItem.Visibility = d.CanUndoAcademic ? Visibility.Visible : Visibility.Collapsed;
        MenuUndoCashierItem.Visibility = d.CanUndoCashier ? Visibility.Visible : Visibility.Collapsed;
        MenuUndoSeparator.Visibility = (d.CanUndoAcademic || d.CanUndoCashier) ? Visibility.Visible : Visibility.Collapsed;
        MenuCancelItem.Visibility = canOperate ? Visibility.Visible : Visibility.Collapsed;
        MenuReopenItem.Visibility = d.IsCancelled && !d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;
        MenuArchiveItem.Visibility = !d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;
        MenuRestoreItem.Visibility = d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;

        // Metadata & Remarks (inside Transfers & Audit tab)
        FactStudentIdText.Text = d.StudentId;
        FactTermText.Text = d.TermLabel;
        FactProgramText.Text = $"{d.ProgramTitle} ({d.Program}) · Year {d.YearLevel}";
        FactSubmittedText.Text = d.CreatedAt;
        FactEmailText.Text = string.IsNullOrWhiteSpace(d.Email) ? "—" : d.Email;
        FactPhoneText.Text = string.IsNullOrWhiteSpace(d.Phone) ? "—" : d.Phone;
        FactRemarksText.Text = string.IsNullOrWhiteSpace(d.Remarks) ? "No remarks recorded." : d.Remarks;

        // Governance dynamic tab counter
        var pendingReqs = (d.Requirements ?? []).Count(r =>
            !string.Equals(r.Status, "verified", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(r.Status, "waived", StringComparison.OrdinalIgnoreCase));
        var activeHoldsCount = (d.ActiveHolds ?? []).Count(h => string.Equals(h.Status, "active", StringComparison.OrdinalIgnoreCase));
        var govIssues = pendingReqs + activeHoldsCount;
        TabGovernanceItem.Text = govIssues > 0 ? $"Governance ({govIssues})" : "Governance";

        RenderSubjectsTab(d, canOperate);
        RenderBillingTab(d, canOperate);
        RenderGovernanceTab(d);
        RenderTimelineInto(TimelineListPanel, d.Timeline ?? []);
        RenderHeroWorkflowAndDock(d);
    }

    private void RenderSubjectsTab(EnrollmentDetailDto d, bool canOperate)
    {
        var subjects = d.Subjects ?? [];
        var units = subjects.Sum(s => s.Units);
        SubjectsHeaderText.Text = $"{subjects.Count} subject{(subjects.Count == 1 ? "" : "s")}";
        SubjectsUnitsText.Text = $"{units:0.#} units";

        if (d.MissingClassesCount > 0)
        {
            MissingSeatsBannerText.Text = $"{d.MissingClassesCount} subject{(d.MissingClassesCount == 1 ? "" : "s")} ha{(d.MissingClassesCount == 1 ? "s" : "ve")} no assigned class section yet.";
            MissingSeatsBanner.Visibility = Visibility.Visible;
        }
        else
        {
            MissingSeatsBanner.Visibility = Visibility.Collapsed;
        }

        ToggleLoadChangeButton.Visibility = canOperate ? Visibility.Visible : Visibility.Collapsed;
        if (!canOperate)
        {
            _loadChangeExpanded = false;
            LoadChangeCard.Visibility = Visibility.Collapsed;
        }

        // Build Timetable inputs & detect live schedule conflicts
        var timetableInputs = new List<TimetableSubjectInput>();
        for (var i = 0; i < subjects.Count; i++)
        {
            var sub = subjects[i];
            timetableInputs.Add(new TimetableSubjectInput(
                SubjectKey: sub.Id,
                SubjectCode: sub.SubjectCode,
                SubjectTitle: sub.SubjectTitle,
                Section: sub.HasClassSeat ? sub.Section : "Unassigned",
                Instructor: sub.HasClassSeat ? sub.Instructor : "TBA",
                Schedules: sub.Schedules ?? [],
                PaletteIndex: i,
                HasSeat: sub.HasClassSeat));
        }

        _activeConflicts = DetailTimetable.SetSubjects(timetableInputs);

        var conflictKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _activeConflicts)
        {
            conflictKeys.Add(c.SubjectAKey);
            conflictKeys.Add(c.SubjectBKey);
        }

        SubjectsTableRows.Children.Clear();
        _subjectRowBorders.Clear();

        if (subjects.Count == 0)
        {
            var emptyText = CreateMuted("No subjects enrolled in this term yet.");
            emptyText.Margin = new Thickness(16, 18, 16, 18);
            SubjectsTableRows.Children.Add(emptyText);
            return;
        }

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        var transparentBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        var courseOpt = _options?.Courses?.FirstOrDefault(c => string.Equals(c.Id, d.CourseId, StringComparison.OrdinalIgnoreCase));
        var fallbackLecRate = courseOpt?.LecPerUnit ?? 0;
        var fallbackLabRate = courseOpt?.LabPerUnit ?? 0;

        for (var i = 0; i < subjects.Count; i++)
        {
            var sub = subjects[i];
            var hasConflict = conflictKeys.Contains(sub.Id);
            var (_, _, palAccent, _) = WeeklyTimetableControl.GetSubjectPalette(this, i);
            var draftView = EnrollmentSubjectDraft.FromDetailSubject(sub, fallbackLecRate, fallbackLabRate);

            // Clean hairline-divided flat row (matching Create Studio!)
            var border = new Border
            {
                Padding = new Thickness(14, 10, 14, 10),
                Background = hasConflict ? BrushOf("KoDangerSoftBrush") : transparentBrush,
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            _subjectRowBorders[sub.Id] = border;

            var outer = new StackPanel { Spacing = 4 };

            var top = new Grid { ColumnSpacing = 6 };
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = hasConflict ? BrushOf("KoDangerBrush") : (sub.HasClassSeat ? palAccent : BrushOf("KoWarningBrush")),
            };

            var titleStack = new StackPanel { Spacing = 0 };
            titleStack.Children.Add(new TextBlock { Text = sub.SubjectCode, FontSize = 12.5, FontFamily = monoFont, FontWeight = FontWeights.SemiBold });
            titleStack.Children.Add(new TextBlock { Text = sub.SubjectTitle, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });

            var seatLabel = hasConflict ? "Clash" : (sub.HasClassSeat ? sub.Section : "Unassigned");
            var seatBgKey = hasConflict ? "KoDangerSoftBrush" : (sub.HasClassSeat ? "KoSuccessSoftBrush" : "KoWarningSoftBrush");
            var seatFgKey = hasConflict ? "KoDangerBrush" : (sub.HasClassSeat ? "KoSuccessBrush" : "KoWarningBrush");

            FrameworkElement seatElement;
            if (canOperate)
            {
                var capturedSub = sub;
                var secBtn = new Button
                {
                    Height = 22,
                    Padding = new Thickness(7, 0, 7, 0),
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(0),
                    Background = BrushOf(seatBgKey),
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new TextBlock
                    {
                        Text = $"{seatLabel} ▾",
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf(seatFgKey),
                    },
                };
                ToolTipService.SetToolTip(secBtn, "Click to swap class section");
                secBtn.Click += async (_, _) => await OpenSectionSwapFlyoutAsync(secBtn, d, capturedSub);
                seatElement = secBtn;
            }
            else
            {
                seatElement = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Background = BrushOf(seatBgKey),
                    Child = new TextBlock
                    {
                        Text = seatLabel,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BrushOf(seatFgKey),
                    },
                };
            }

            var rightControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            rightControls.Children.Add(new TextBlock
            {
                Text = $"{sub.Units:0.#}u",
                FontFamily = monoFont,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            if (canOperate)
            {
                var capturedSub = sub;
                var capturedDraft = draftView;
                var editUnitsBtn = new Button
                {
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(0),
                    Background = transparentBrush,
                    BorderThickness = new Thickness(0),
                    Content = SemanticIconHelper.CreateIcon("\uE70F", SemanticIconTone.Amber, 10.5),
                };
                ToolTipService.SetToolTip(editUnitsBtn, "Edit Units (Lab-Only / Lec-Only / Custom), Modular & Exclusion");
                AutomationProperties.SetName(editUnitsBtn, $"Edit units for {sub.SubjectCode}");
                editUnitsBtn.Click += async (_, _) => await OpenQuickUnitEditorAsync(d, capturedSub, capturedDraft);
                rightControls.Children.Add(editUnitsBtn);
            }

            Grid.SetColumn(dot, 0);
            Grid.SetColumn(titleStack, 1);
            Grid.SetColumn(seatElement, 2);
            Grid.SetColumn(rightControls, 3);
            top.Children.Add(dot);
            top.Children.Add(titleStack);
            top.Children.Add(seatElement);
            top.Children.Add(rightControls);
            outer.Children.Add(top);

            var schedText = !string.IsNullOrWhiteSpace(sub.Schedule) && !string.Equals(sub.Schedule, "TBA", StringComparison.OrdinalIgnoreCase)
                ? $"{sub.Schedule} · {sub.Instructor}"
                : (sub.HasClassSeat ? $"{sub.Instructor} · Schedule TBA" : "No class section assigned yet");
            outer.Children.Add(new TextBlock
            {
                Text = schedText,
                FontSize = 11,
                Margin = new Thickness(14, 0, 0, 0),
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            // Badges & Subject Fee Strip (Unit Mode, Modular, Excluded, Graded, Fee)
            var badgesRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(14, 2, 0, 0),
            };

            if (draftView.HasCustomUnits || draftView.DefaultLaboratoryUnits > 0)
            {
                var isSpecialMode = draftView.HasCustomUnits;
                badgesRow.Children.Add(CreateInlineBadge(
                    draftView.UnitModeBadgeText,
                    isSpecialMode ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush",
                    isSpecialMode ? "KoBrandAccentBrush" : "TextFillColorSecondaryBrush"));
            }
            if (sub.IsModular)
            {
                badgesRow.Children.Add(CreateInlineBadge("Modular", "KoInfoSoftBrush", "KoInfoBrush"));
            }
            if (sub.ExcludeFromTuition)
            {
                badgesRow.Children.Add(CreateInlineBadge("Excluded", "KoWarningSoftBrush", "KoWarningBrush"));
            }
            if (sub.HasGrades)
            {
                var gBadge = CreateInlineBadge("Graded", "KoSuccessSoftBrush", "KoSuccessBrush");
                if (!string.IsNullOrWhiteSpace(sub.GradeSummary))
                {
                    ToolTipService.SetToolTip(gBadge, sub.GradeSummary);
                }
                badgesRow.Children.Add(gBadge);
            }

            var subTotalFee = sub.ExcludeFromTuition ? 0 : (sub.LectureFee + sub.LaboratoryFee + sub.ModularFee);
            if (subTotalFee <= 0 && !sub.ExcludeFromTuition && draftView.LecPerUnit > 0)
            {
                var (estLec, estLab, estMod) = EnrollmentSubjectDraft.ComputeSubjectFee(
                    draftView.Code, draftView.EnrolledLectureUnits, draftView.EnrolledLaboratoryUnits,
                    draftView.IsModular, false, null, null, draftView.LecPerUnit, draftView.LabPerUnit, _options?.BillingDefaults);
                subTotalFee = estLec + estLab + estMod;
            }
            if (subTotalFee > 0 || sub.ExcludeFromTuition)
            {
                badgesRow.Children.Add(new TextBlock
                {
                    Text = sub.ExcludeFromTuition ? "₱0.00" : $"₱{subTotalFee:N0}",
                    FontFamily = monoFont,
                    FontSize = 10.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = BrushOf("TextFillColorTertiaryBrush"),
                });
            }

            if (badgesRow.Children.Count > 0)
            {
                outer.Children.Add(badgesRow);
            }

            var capturedKey = sub.Id;
            var capturedHasConflict = hasConflict;
            border.PointerEntered += (_, _) =>
            {
                if (!capturedHasConflict) border.Background = BrushOf("KoSurfaceSubtleBrush");
                DetailTimetable.SetHighlightedSubject(capturedKey);
            };
            border.PointerExited += (_, _) =>
            {
                border.Background = capturedHasConflict ? BrushOf("KoDangerSoftBrush") : transparentBrush;
                DetailTimetable.SetHighlightedSubject(null);
            };

            border.Child = outer;
            SubjectsTableRows.Children.Add(border);
        }
    }

    private void OnDetailTimetableHovered(string? subjectKey)
    {
        var transparent = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        foreach (var (key, border) in _subjectRowBorders)
        {
            var isMatch = !string.IsNullOrEmpty(subjectKey) && string.Equals(key, subjectKey, StringComparison.OrdinalIgnoreCase);
            var hasClash = _activeConflicts.Any(c => c.SubjectAKey == key || c.SubjectBKey == key);
            border.Background = isMatch
                ? BrushOf("KoBrandAccentSoftBrush")
                : (hasClash ? BrushOf("KoDangerSoftBrush") : transparent);
        }
    }

    private void OnDetailTimetableClicked(string subjectKey)
    {
        if (_subjectRowBorders.TryGetValue(subjectKey, out var border))
        {
            border.StartBringIntoView();
        }
    }

    private void OpenWaitlists_Click(object sender, RoutedEventArgs e) =>
        App.MainWindowInstance?.NavigateToTag("enrollments.waitlists");

    private void EditEnrollmentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        Frame?.Navigate(typeof(EnrollmentEditPage), new EnrollmentEditNavArgs(_detail.Id, _queueIds, _detail));
    }

    private void OpenStudentProfile_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null || string.IsNullOrWhiteSpace(_detail.StudentRecordId)) return;
        Frame?.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(_detail.StudentRecordId, [_detail.StudentRecordId]));
    }

    private void MenuReenrollNextTerm_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        Frame?.Navigate(typeof(EnrollmentCreatePage), new EnrollmentCreateNavArgs(FromEnrollmentId: _detail.Id, Options: _options));
    }

    private async void MenuQuickEnroll_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var reason = await PromptReasonAsync(
            $"Quick Enroll (No Receipt) · {_detail.StudentName}",
            "Audit Reason *",
            "e.g. Institutional scholar / approved deferred payment",
            "Confirm Quick Enroll");
        if (reason is null) return;

        using var progress = _feedback.BeginProgress("Quick Enrolling", $"Enrolling {_detail.StudentName} without receipt...");
        var res = await _service.QuickEnrollAsync(_detail.Id, reason);
        if (res.IsSuccess)
        {
            const string ok = "Student enrolled without receipt.";
            progress.CompleteSuccess("Student Enrolled", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
            await LoadEnrollmentAsync();
        }
        else
        {
            var err = res.ErrorMessage ?? "Quick enroll failed.";
            progress.CompleteError("Quick Enroll Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void RetryAutoEnrollButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        await ActionModalHelper.RunButtonBusyAsync(RetryAutoEnrollButton, "Retrying...", async () =>
        {
            using var progress = _feedback.BeginProgress("Assigning Class Seats", $"Retrying seat auto-assignment for {_detail.StudentName}...");
            var res = await _service.RetryClassEnrollmentAsync(_detail.Id, forceOverload: false);
            if (res.IsSuccess)
            {
                const string ok = "Class seat auto-assignment retried.";
                progress.CompleteSuccess("Seats Synced", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not assign remaining class seats.";
                progress.CompleteError("Seat Assignment Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    private async Task OpenSectionSwapFlyoutAsync(Button anchor, EnrollmentDetailDto detail, EnrollmentSubjectItemDto subject)
    {
        var flyout = new MenuFlyout();
        var loadingItem = new MenuFlyoutItem { Text = "Loading sections...", IsEnabled = false };
        flyout.Items.Add(loadingItem);
        flyout.ShowAt(anchor);

        var secRes = await _service.GetIntakeSubjectSectionsAsync(subject.SubjectId, detail.CourseId);
        flyout.Items.Clear();

        if (!secRes.IsSuccess || secRes.Data is null || secRes.Data.Count == 0)
        {
            flyout.Items.Add(new MenuFlyoutItem { Text = "No open sections available", IsEnabled = false });
            return;
        }

        var otherInputs = (detail.Subjects ?? [])
            .Where(s => !string.Equals(s.Id, subject.Id, StringComparison.OrdinalIgnoreCase))
            .Select((s, idx) => new TimetableSubjectInput(s.Id, s.SubjectCode, s.SubjectTitle, s.Section, s.Instructor, s.Schedules ?? [], idx, s.HasClassSeat))
            .ToList();

        foreach (var sec in secRes.Data)
        {
            var clashes = ScheduleConflictEngine.FindCandidateSectionConflicts(subject.Id, sec, otherInputs);
            var isCurrent = string.Equals(sec.Id, subject.ClassId, StringComparison.OrdinalIgnoreCase);
            var clashSuffix = clashes.Count > 0 ? $" · ⚠ Clash" : string.Empty;
            var fullSuffix = sec.IsFull ? " · FULL" : string.Empty;
            var item = new MenuFlyoutItem
            {
                Text = $"{(isCurrent ? "✓ " : "")}{sec.Section} ({sec.EnrolledCount}/{sec.MaxSlots}) · {sec.Schedule}{fullSuffix}{clashSuffix}",
            };
            var capturedSec = sec;
            item.Click += async (_, _) =>
            {
                if (!int.TryParse(capturedSec.Id, out var classId)) return;

                if (capturedSec.IsFull || clashes.Count > 0)
                {
                    var warnings = new List<string>();
                    if (capturedSec.IsFull) warnings.Add($"Section {capturedSec.Section} is full ({capturedSec.EnrolledCount}/{capturedSec.MaxSlots}).");
                    if (clashes.Count > 0) warnings.Add($"Conflicts with {clashes.Count} existing scheduled subject(s).");

                    if (!await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        $"Confirm Section Swap ({capturedSec.Section})?",
                        $"Swap {subject.SubjectCode} into {capturedSec.Section} with override?",
                        "Swap with Override",
                        consequenceNote: string.Join(" ", warnings),
                        isDanger: capturedSec.IsFull))
                    {
                        return;
                    }
                }

                await ActionModalHelper.RunButtonBusyAsync(anchor, "Swapping...", async () =>
                {
                    using var progress = _feedback.BeginProgress("Swapping Section", $"Moving {subject.SubjectCode} to {capturedSec.Section}...");
                    var res = await _service.SwapSubjectSectionAsync(detail.Id, subject.Id, new SwapSubjectSectionRequest(
                        ClassId: classId,
                        ForceOverload: capturedSec.IsFull,
                        OverrideScheduleConflicts: clashes.Count > 0));
                    if (res.IsSuccess)
                    {
                        var ok = $"Swapped {subject.SubjectCode} to section {capturedSec.Section}.";
                        progress.CompleteSuccess("Section Swapped", ok);
                        SetLocalInfoBar(InfoBarSeverity.Success, ok);
                        await LoadEnrollmentAsync();
                    }
                    else
                    {
                        var err = res.ErrorMessage ?? "Section swap failed.";
                        progress.CompleteError("Section Swap Failed", err);
                        SetLocalInfoBar(InfoBarSeverity.Error, err);
                    }
                });
            };
            flyout.Items.Add(item);
        }

        if (subject.HasClassSeat)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var unassign = SemanticIconHelper.CreateMenuItem("Unassign Section (Leave Open)", "\uE711", SemanticIconTone.Rose);
            unassign.Click += async (_, _) =>
            {
                await ActionModalHelper.RunButtonBusyAsync(anchor, "Updating...", async () =>
                {
                    using var progress = _feedback.BeginProgress("Unassigning Section", $"Removing section seat for {subject.SubjectCode}...");
                    var res = await _service.SwapSubjectSectionAsync(detail.Id, subject.Id, new SwapSubjectSectionRequest(ClassId: null));
                    if (res.IsSuccess)
                    {
                        var ok = $"Unassigned class section for {subject.SubjectCode}.";
                        progress.CompleteSuccess("Section Unassigned", ok);
                        SetLocalInfoBar(InfoBarSeverity.Success, ok);
                        await LoadEnrollmentAsync();
                    }
                    else
                    {
                        var err = res.ErrorMessage ?? "Could not unassign section.";
                        progress.CompleteError("Unassign Failed", err);
                        SetLocalInfoBar(InfoBarSeverity.Error, err);
                    }
                });
            };
            flyout.Items.Add(unassign);
        }
    }

    private async Task OpenQuickUnitEditorAsync(EnrollmentDetailDto detail, EnrollmentSubjectItemDto subject, EnrollmentSubjectDraft draft)
    {
        var dlg = new SubjectUnitEditorDialog(draft, _options?.BillingDefaults, detail.CanManageTuitionFees)
        {
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        using var progress = _feedback.BeginProgress("Updating Subject Load", $"Saving units and billing for {subject.SubjectCode}...");
        var res = await _service.UpdateSubjectLoadAsync(detail.Id, subject.Id, new UpdateSubjectLoadRequest(
            EnrolledLectureUnits: dlg.ResultLectureUnits,
            EnrolledLaboratoryUnits: dlg.ResultLaboratoryUnits,
            IsModular: dlg.ResultIsModular,
            ExcludeFromTuition: dlg.ResultExcludeFromTuition,
            LectureFee: dlg.ResultLectureFeeOverride,
            LaboratoryFee: dlg.ResultLaboratoryFeeOverride));
        if (res.IsSuccess)
        {
            var ok = $"Updated {subject.SubjectCode} load & billing assessment.";
            progress.CompleteSuccess("Subject Load Updated", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
            await LoadEnrollmentAsync();
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not update subject load.";
            progress.CompleteError("Update Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void RecalculateBalanceButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        await ActionModalHelper.RunButtonBusyAsync(RecalculateBalanceButton, "Syncing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Syncing Balance", "Recalculating tuition balance from ledger transactions...");
            var res = await _service.RecalculateBalanceAsync(_detail.Id, recomputeAssessment: false);
            if (res.IsSuccess)
            {
                const string ok = "Tuition balance re-synced from ledger transactions.";
                progress.CompleteSuccess("Balance Synced", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Balance recalculation failed.";
                progress.CompleteError("Recalculation Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    private async void RecordPaymentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        await OpenTransactionEditorAsync(_detail, existing: null, triggerButton: sender as Button);
    }

    private async Task OpenTransactionEditorAsync(EnrollmentDetailDto detail, EnrollmentTransactionDto? existing, Button? triggerButton = null)
    {
        var dlg = new TransactionEditorDialog(
            _options?.PaymentMethods ?? [],
            existing: existing,
            suggestedAmount: existing is null ? Math.Max(0, detail.Balance) : existing.Amount)
        {
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        await ActionModalHelper.RunButtonBusyAsync(triggerButton, existing is null ? "Recording..." : "Saving...", async () =>
        {
            using var progress = _feedback.BeginProgress(
                existing is null ? "Recording Payment" : "Updating Payment",
                $"Saving OR {dlg.ResultInvoiceNumber} (₱{dlg.ResultTotalAmount:N2})...");

            ApiResult<EnrollmentDetailDto> res;
            if (existing is null)
            {
                res = await _service.StoreTransactionAsync(detail.Id, new StoreEnrollmentTransactionRequest(
                    InvoiceNumber: dlg.ResultInvoiceNumber,
                    PaymentMethod: dlg.ResultPaymentMethod,
                    Description: string.IsNullOrWhiteSpace(dlg.ResultDescription) ? null : dlg.ResultDescription,
                    Settlements: dlg.ResultSettlements,
                    Amount: dlg.ResultTotalAmount));
            }
            else
            {
                res = await _service.UpdateTransactionAsync(detail.Id, existing.Id, new UpdateEnrollmentTransactionRequest(
                    InvoiceNumber: dlg.ResultInvoiceNumber,
                    PaymentMethod: dlg.ResultPaymentMethod,
                    Description: string.IsNullOrWhiteSpace(dlg.ResultDescription) ? null : dlg.ResultDescription,
                    Settlements: dlg.ResultSettlements,
                    Amount: dlg.ResultTotalAmount));
            }

            if (res.IsSuccess)
            {
                var ok = existing is null
                    ? $"Payment OR {dlg.ResultInvoiceNumber} recorded (₱{dlg.ResultTotalAmount:N2})."
                    : $"Transaction {dlg.ResultInvoiceNumber} updated.";
                progress.CompleteSuccess(existing is null ? "Payment Recorded" : "Payment Updated", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not save transaction.";
                progress.CompleteError("Transaction Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    private Border CreateInlineBadge(string text, string bgKey, string fgKey) => new()
    {
        Padding = new Thickness(6, 1, 6, 2),
        CornerRadius = new CornerRadius(4),
        VerticalAlignment = VerticalAlignment.Center,
        Background = BrushOf(bgKey),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf(fgKey),
        },
    };

    private void AddBreakdownLine(string label, string value, string? valueBrushKey = null, bool bold = false, string? tagText = null)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        leftPanel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = bold ? 12.5 : 12,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = BrushOf(bold ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
        });
        if (!string.IsNullOrWhiteSpace(tagText))
        {
            leftPanel.Children.Add(CreateInlineBadge(tagText, "KoInfoSoftBrush", "KoInfoBrush"));
        }

        var valTxt = new TextBlock
        {
            Text = value,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = bold ? 12.5 : 12,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = BrushOf(valueBrushKey ?? "TextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        Grid.SetColumn(leftPanel, 0);
        Grid.SetColumn(valTxt, 1);
        row.Children.Add(leftPanel);
        row.Children.Add(valTxt);
        AssessmentBreakdownPanel.Children.Add(row);
    }

    private async void ToggleLoadChangeButton_Click(object sender, RoutedEventArgs e)
    {
        _loadChangeExpanded = !_loadChangeExpanded;
        LoadChangeCard.Visibility = _loadChangeExpanded ? Visibility.Visible : Visibility.Collapsed;
        LoadChangeChevron.Glyph = _loadChangeExpanded ? "\uE70E" : "\uE70D";
        if (_loadChangeExpanded)
        {
            await EnsureLoadChangesLoadedAsync();
        }
    }

    private void RenderBillingTab(EnrollmentDetailDto d, bool canOperate)
    {
        var hasFinanceLock = !string.IsNullOrWhiteSpace(d.ActiveRevisionId) || d.NeedsFinanceReview;
        FinanceRevisionInfoBar.IsOpen = hasFinanceLock;
        if (hasFinanceLock)
        {
            FinanceRevisionInfoBar.Title = !string.IsNullOrWhiteSpace(d.ActiveRevisionId)
                ? $"Finance Revision Lock Active (#{d.ActiveRevisionId})"
                : "Needs Finance Review";
            FinanceRevisionInfoBar.Message = !string.IsNullOrWhiteSpace(d.ActiveRevisionId)
                ? "Academic edits are permitted, but assessed tuition totals remain frozen until Finance reviews and approves a tuition revision."
                : "Recent academic load or billing updates require Finance review before finalizing adjustments.";
        }

        RecalculateBalanceButton.IsEnabled = canOperate;
        RecordPaymentButton.IsEnabled = canOperate;

        if (d.OverpaymentCredit > 0.009)
        {
            BillingBalanceTag.Text = $"Overpayment Credit: ₱{d.OverpaymentCredit:N2}";
            BillingBalanceTag.Foreground = BrushOf("KoInfoBrush");
        }
        else
        {
            BillingBalanceTag.Text = d.OverallTuition > 0 ? (d.Balance > 0 ? $"₱{d.Balance:N2} due" : "Fully Settled") : "No Assessment";
            BillingBalanceTag.Foreground = BrushOf(d.OverallTuition > 0 && d.Balance <= 0 ? "KoSuccessBrush" : "TextFillColorPrimaryBrush");
        }

        BillingProgressBar.Value = d.PaymentPercent;
        BillingTotalText.Text = $"₱{d.OverallTuition:N2}";
        BillingDiscountText.Text = d.Discount > 0
            ? $"{d.Discount:0.#}% (-₱{d.DiscountAmount:N2})"
            : "0%";
        if (!string.IsNullOrWhiteSpace(d.DiscountName))
        {
            BillingDiscountSubText.Text = d.DiscountName;
            BillingDiscountSubText.Visibility = Visibility.Visible;
        }
        else
        {
            BillingDiscountSubText.Visibility = Visibility.Collapsed;
        }
        BillingPaidText.Text = $"₱{d.TotalPaid:N2}";
        BillingDownpaymentText.Text = $"₱{d.Downpayment:N2}";

        // Itemized Assessment Breakdown
        AssessmentBreakdownPanel.Children.Clear();
        AddBreakdownLine("Gross Lecture Fee", $"₱{d.GrossLectureFee:N2}");
        if (d.Discount > 0 || d.DiscountAmount > 0)
        {
            var label = string.IsNullOrWhiteSpace(d.DiscountName)
                ? $"Discount ({d.Discount:0.#}%)"
                : $"Discount ({d.DiscountName} · {d.Discount:0.#}%)";
            AddBreakdownLine(label, $"-₱{d.DiscountAmount:N2}", "KoSuccessBrush");
        }
        AddBreakdownLine("Laboratory Fee", $"₱{d.TotalLaboratory:N2}");
        if (d.TotalModularFee > 0)
        {
            AddBreakdownLine("Modular Surcharge (non-discounted)", $"₱{d.TotalModularFee:N2}", "KoInfoBrush");
        }
        AddBreakdownLine("Miscellaneous Fee", $"₱{d.MiscellaneousFee:N2}");

        var addFees = d.AdditionalFees ?? [];
        foreach (var af in addFees)
        {
            var tagText = af.IsSeparateTransaction
                ? (string.IsNullOrWhiteSpace(af.TransactionNumber) ? "Separate Receipt" : $"Separate · OR #{af.TransactionNumber}")
                : (string.IsNullOrWhiteSpace(af.TransactionNumber) ? null : $"OR #{af.TransactionNumber}");
            AddBreakdownLine(af.FeeName, $"₱{af.Amount:N2}", tagText: tagText);
        }

        if (Math.Abs(d.AssessmentAdjustment) > 0.009)
        {
            var sign = d.AssessmentAdjustment >= 0 ? "+" : "-";
            AddBreakdownLine("Assessment Adjustment", $"{sign}₱{Math.Abs(d.AssessmentAdjustment):N2}", "KoWarningBrush");
        }

        AssessmentBreakdownPanel.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 3, 0, 3),
            Background = BrushOf("KoHairlineBorderBrush"),
        });
        AddBreakdownLine("Overall Assessed Tuition", $"₱{d.OverallTuition:N2}", bold: true);
        AddBreakdownLine("Total Paid", $"-₱{d.TotalPaid:N2}", "KoSuccessBrush");
        if (d.OverpaymentCredit > 0.009)
        {
            AddBreakdownLine("Overpayment Credit", $"₱{d.OverpaymentCredit:N2}", "KoInfoBrush", bold: true);
        }
        else
        {
            AddBreakdownLine("Remaining Balance", $"₱{d.Balance:N2}", d.Balance <= 0 ? "KoSuccessBrush" : "TextFillColorPrimaryBrush", bold: true);
        }

        // Installment schedule strip
        InstallmentsGrid.Children.Clear();
        InstallmentsGrid.ColumnDefinitions.Clear();
        var installments = d.Installments ?? [];
        InstallmentsSection.Visibility = installments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        for (var idx = 0; idx < installments.Count; idx++)
        {
            var inst = installments[idx];
            InstallmentsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var cell = new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(5),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                Child = new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock { Text = $"{inst.Term} ({inst.Percentage:0.#}%)", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                        new TextBlock { Text = $"₱{inst.Amount:N2}", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12.5, FontWeight = FontWeights.SemiBold },
                    },
                },
            };
            Grid.SetColumn(cell, idx);
            InstallmentsGrid.Children.Add(cell);
        }

        TransactionsLedgerPanel.Children.Clear();
        var txns = d.Transactions ?? [];
        if (txns.Count == 0)
        {
            TransactionsLedgerPanel.Children.Add(CreateMuted("No payment transactions recorded for this enrollment yet."));
        }
        else
        {
            foreach (var tx in txns)
            {
                var row = new Border
                {
                    Padding = new Thickness(12, 9, 12, 9),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                };
                var g = new Grid { ColumnSpacing = 10 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { Spacing = 1 };
                left.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(tx.InvoiceNumber) ? tx.PaymentMethod : $"{tx.InvoiceNumber} · {tx.PaymentMethod}", FontSize = 12.5, FontWeight = FontWeights.SemiBold });
                left.Children.Add(new TextBlock { Text = tx.Description, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });

                var date = new TextBlock { Text = tx.DateLabel, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Foreground = BrushOf("TextFillColorSecondaryBrush") };
                var amt = new TextBlock { Text = $"₱{tx.Amount:N2}", FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = BrushOf("KoSuccessBrush") };

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var capturedTx = tx;
                if (canOperate && tx.CanEdit)
                {
                    var editBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Edit", "\uE70F", SemanticIconTone.Amber, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3) };
                    AutomationProperties.SetName(editBtn, $"Edit Transaction {tx.InvoiceNumber}");
                    editBtn.Click += async (_, _) => await OpenTransactionEditorAsync(d, capturedTx);
                    actions.Children.Add(editBtn);
                }
                if (tx.HasReceipt)
                {
                    var previewBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Receipt", "\uE8A5", SemanticIconTone.Purple, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3) };
                    AutomationProperties.SetName(previewBtn, $"Preview Receipt {tx.InvoiceNumber}");
                    previewBtn.Click += async (_, _) => await OpenLocalReceiptAsync(d, capturedTx, saveToDownloads: false);
                    var dlBtn = new Button { Padding = new Thickness(7, 3, 7, 3), Content = SemanticIconHelper.CreateIcon("\uE896", SemanticIconTone.Cyan, 11) };
                    ToolTipService.SetToolTip(dlBtn, "Save Official Receipt PDF to Downloads");
                    dlBtn.Click += async (_, _) => await OpenLocalReceiptAsync(d, capturedTx, saveToDownloads: true);
                    actions.Children.Add(previewBtn);
                    actions.Children.Add(dlBtn);
                }

                Grid.SetColumn(left, 0);
                Grid.SetColumn(date, 1);
                Grid.SetColumn(amt, 2);
                Grid.SetColumn(actions, 3);
                g.Children.Add(left);
                g.Children.Add(date);
                g.Children.Add(amt);
                g.Children.Add(actions);
                row.Child = g;
                TransactionsLedgerPanel.Children.Add(row);
            }
        }

        // Inline Cashier Verification setup (initial verification when not yet enrolled/completed)
        CashierVerificationCard.Visibility = !d.IsCompleted && canOperate ? Visibility.Visible : Visibility.Collapsed;
        CashierNoReceiptToggle.Visibility = d.AllowsNoReceiptTransition ? Visibility.Visible : Visibility.Collapsed;
        CashierNoReceiptToggle.IsOn = false;
        CashierReceiptFieldsPanel.Visibility = Visibility.Visible;

        var suggestedTuition = d.Downpayment > 0 && d.TotalPaid == 0
            ? d.Downpayment
            : (d.Balance > 0 ? d.Balance : 0);
        CashierRegFeeBox.Value = 0;
        CashierTuitionFeeBox.Value = suggestedTuition;
        CashierMiscFeeBox.Value = 0;
        CashierOthersFeeBox.Value = 0;
        UpdateCashierTotal();

        _separateFeeBoxes.Clear();
        CashierSeparateFeesPanel.Children.Clear();
        var sepFees = (d.AdditionalFees ?? []).Where(f => f.IsSeparateTransaction).ToList();
        if (sepFees.Count > 0)
        {
            CashierSeparateFeesPanel.Visibility = Visibility.Visible;
            foreach (var fee in sepFees)
            {
                var box = new TextBox
                {
                    Header = $"{fee.FeeName} (₱{fee.Amount:N2}) Receipt # *",
                    PlaceholderText = "Separate receipt / reference #",
                    Text = fee.TransactionNumber,
                };
                _separateFeeBoxes[fee.Id] = box;
                CashierSeparateFeesPanel.Children.Add(box);
            }
        }
        else
        {
            CashierSeparateFeesPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void RenderGovernanceTab(EnrollmentDetailDto d)
    {
        var reqs = d.Requirements ?? [];
        var cleared = reqs.Count(r => string.Equals(r.Status, "verified", StringComparison.OrdinalIgnoreCase) || string.Equals(r.Status, "waived", StringComparison.OrdinalIgnoreCase));
        RequirementsCountText.Text = reqs.Count > 0 ? $"{cleared} of {reqs.Count} cleared" : string.Empty;

        RequirementsListPanel.Children.Clear();
        if (reqs.Count == 0)
        {
            RequirementsListPanel.Children.Add(CreateMuted("No document or admission requirements tracked for this enrollment."));
        }
        else
        {
            foreach (var req in reqs)
            {
                var status = (req.Status ?? "pending").ToLowerInvariant();
                var (bgKey, fgKey, label) = status switch
                {
                    "verified" => ("KoSuccessSoftBrush", "KoSuccessBrush", "Verified"),
                    "waived" => ("KoInfoSoftBrush", "KoInfoBrush", "Waived"),
                    _ => ("KoWarningSoftBrush", "KoWarningBrush", "Pending"),
                };

                var card = new Border
                {
                    Padding = new Thickness(12, 10, 12, 10),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                };
                var g = new Grid { ColumnSpacing = 12 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new TextBlock { Text = req.Required ? $"{req.Label} *" : req.Label, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
                var stamp = !string.IsNullOrWhiteSpace(req.VerifiedAt)
                    ? $"Verified {req.VerifiedAt}"
                    : (!string.IsNullOrWhiteSpace(req.WaivedAt) ? $"Waived {req.WaivedAt}" : (req.Required ? "Required before completion" : "Optional"));
                left.Children.Add(new TextBlock { Text = stamp, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });

                var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                right.Children.Add(new Border
                {
                    Padding = new Thickness(8, 2, 8, 3),
                    CornerRadius = new CornerRadius(4),
                    Background = BrushOf(bgKey),
                    Child = new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey) },
                });

                if (req.HasDocument)
                {
                    var capturedDocReq = req;
                    var fileName = string.IsNullOrWhiteSpace(capturedDocReq.FileName) ? $"{capturedDocReq.Key}.pdf" : capturedDocReq.FileName;
                    var pBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Preview", "\uE7B3", SemanticIconTone.Purple, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(8, 3, 8, 3) };
                    AutomationProperties.SetName(pBtn, $"Preview {capturedDocReq.Label}");
                    pBtn.Click += async (_, _) => await PreviewDocumentAsync(
                        $"api/v1/admin/enrollments/{Uri.EscapeDataString(d.Id)}/requirements/{Uri.EscapeDataString(capturedDocReq.Id)}/document?preview=1",
                        fileName,
                        $"{capturedDocReq.Label} · {d.StudentName}",
                        [
                            "## REQUIREMENT EVIDENCE",
                            $"Student: {d.StudentName} ({d.StudentId})",
                            $"Requirement: {capturedDocReq.Label}",
                            $"Status: {label}",
                            $"Uploaded File: {fileName}",
                        ]);
                    var dBtn = new Button { Padding = new Thickness(7, 3, 7, 3), Content = SemanticIconHelper.CreateIcon("\uE896", SemanticIconTone.Cyan, 11) };
                    ToolTipService.SetToolTip(dBtn, $"Save {fileName} to Downloads");
                    dBtn.Click += async (_, _) => await DirectDownloadDocumentAsync(
                        $"api/v1/admin/enrollments/{Uri.EscapeDataString(d.Id)}/requirements/{Uri.EscapeDataString(capturedDocReq.Id)}/document",
                        fileName,
                        capturedDocReq.Label,
                        [$"Requirement: {capturedDocReq.Label}", $"Student: {d.StudentName} ({d.StudentId})"]);
                    right.Children.Add(pBtn);
                    right.Children.Add(dBtn);
                }

                if (!d.IsTrashed)
                {
                    var capturedReq = req;
                    if (status != "verified")
                    {
                        var vBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Verify", "\uE73E", SemanticIconTone.Emerald, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3) };
                        vBtn.Click += async (_, _) => await ReviewRequirementAsync(d.Id, capturedReq, "verify");
                        right.Children.Add(vBtn);
                    }
                    if (status != "waived")
                    {
                        var wBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Waive...", "\uE730", SemanticIconTone.Amber, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3) };
                        wBtn.Click += async (_, _) => await ReviewRequirementAsync(d.Id, capturedReq, "waive");
                        right.Children.Add(wBtn);
                    }
                    if (status != "pending")
                    {
                        var rBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Reset", "\uE7A7", SemanticIconTone.Orange, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3) };
                        rBtn.Click += async (_, _) => await ReviewRequirementAsync(d.Id, capturedReq, "reset");
                        right.Children.Add(rBtn);
                    }
                }

                Grid.SetColumn(left, 0); Grid.SetColumn(right, 1);
                g.Children.Add(left); g.Children.Add(right);
                card.Child = g;
                RequirementsListPanel.Children.Add(card);
            }
        }

        // Student Holds
        var holds = d.ActiveHolds ?? [];
        HoldsListPanel.Children.Clear();
        if (holds.Count == 0)
        {
            HoldsListPanel.Children.Add(CreateMuted("No student holds on record."));
            return;
        }

        foreach (var h in holds)
        {
            var status = (h.Status ?? "active").ToLowerInvariant();
            var isActive = status == "active";
            var (cardBgKey, tagBgKey, tagFgKey, statusText) = status switch
            {
                "released" => ("KoSurfaceSubtleBrush", "KoSuccessSoftBrush", "KoSuccessBrush", "Released"),
                "overridden" => ("KoSurfaceSubtleBrush", "KoWarningSoftBrush", "KoWarningBrush", "Overridden"),
                _ => ("KoDangerSoftBrush", "KoDangerSoftBrush", "KoDangerBrush", "Active"),
            };

            var card = new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(cardBgKey),
                BorderBrush = BrushOf(isActive ? "KoDangerBrush" : "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
            };
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 3 };
            left.Children.Add(new TextBlock { Text = h.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(isActive ? "KoDangerBrush" : "TextFillColorPrimaryBrush") });
            var officeLabel = string.IsNullOrWhiteSpace(h.OfficeLabel) ? h.Office : h.OfficeLabel;
            left.Children.Add(new TextBlock { Text = $"{officeLabel} · {h.Reason}", FontSize = 11.5, TextWrapping = TextWrapping.Wrap });

            var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(new Border
            {
                Padding = new Thickness(8, 2, 8, 3),
                CornerRadius = new CornerRadius(4),
                Background = BrushOf(tagBgKey),
                Child = new TextBlock { Text = statusText, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(tagFgKey) },
            });

            if (isActive && !d.IsTrashed)
            {
                var capturedHold = h;
                var relBtn = new Button { Content = "Release...", FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3) };
                relBtn.Click += async (_, _) =>
                {
                    var notes = await PromptReasonAsync($"Release Hold · {capturedHold.Title}", "Release Notes *", "e.g. Cleared by issuing office", "Release Hold");
                    if (notes is null) return;
                    var res = await _service.ReleaseHoldAsync(d.Id, capturedHold.Id, notes);
                    ShowFeedback(res);
                    if (res.IsSuccess) await LoadEnrollmentAsync();
                };

                var ovrBtn = new Button { Content = "Override...", FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3) };
                ovrBtn.Click += async (_, _) =>
                {
                    var reason = await PromptReasonAsync($"Override Hold · {capturedHold.Title}", "Audit Override Reason *", "e.g. Approved promissory note", "Override Hold");
                    if (reason is null) return;
                    var res = await _service.OverrideHoldAsync(d.Id, capturedHold.Id, reason);
                    ShowFeedback(res);
                    if (res.IsSuccess) await LoadEnrollmentAsync();
                };
                right.Children.Add(relBtn);
                right.Children.Add(ovrBtn);
            }

            Grid.SetColumn(left, 0); Grid.SetColumn(right, 1);
            g.Children.Add(left); g.Children.Add(right);
            card.Child = g;
            HoldsListPanel.Children.Add(card);
        }
    }

    private void RenderHeroWorkflowAndDock(EnrollmentDetailDto d)
    {
        // 1. Dynamic Primary Workflow CTA(s) inside Hero Band
        HeroWorkflowButtonsPanel.Children.Clear();
        var primaryStyle = Application.Current.Resources["KoPrimaryButtonStyle"] as Style;

        if (d.IsTrashed)
        {
            var btn = new Button { Height = 34, Padding = new Thickness(14, 0, 14, 0), Content = "Restore Enrollment", Style = primaryStyle };
            btn.Click += MenuRestore_Click;
            HeroWorkflowButtonsPanel.Children.Add(btn);
        }
        else if (d.IsCancelled)
        {
            var btn = new Button { Height = 34, Padding = new Thickness(14, 0, 14, 0), Content = "Undo Cancellation", Style = primaryStyle };
            btn.Click += MenuReopen_Click;
            HeroWorkflowButtonsPanel.Children.Add(btn);
        }
        else
        {
            var transitions = d.AllowedTransitions ?? [];
            for (var i = 0; i < transitions.Count; i++)
            {
                var tr = transitions[i];
                var isCashier = tr.NeedsPayment || string.Equals(tr.ActionType, "cashier_verification", StringComparison.OrdinalIgnoreCase);
                var btn = new Button { Height = 34, Padding = new Thickness(14, 0, 14, 0) };
                if (i == 0 && primaryStyle is not null) btn.Style = primaryStyle;

                var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
                if (isCashier)
                {
                    sp.Children.Add(new FontIcon { FontSize = 12, Glyph = "\uE8C7" });
                    sp.Children.Add(new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Text = tr.Label });
                }
                else
                {
                    sp.Children.Add(new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Text = tr.Label });
                    sp.Children.Add(new FontIcon { FontSize = 11, Glyph = "\uE72A" });
                }
                btn.Content = sp;

                var captured = tr;
                btn.Click += async (_, _) => await RunTransitionAsync(d, captured, btn);
                HeroWorkflowButtonsPanel.Children.Add(btn);
            }
        }

        // 2. Bottom Dock Financial Snapshot
        RailBalanceText.Text = d.OverallTuition > 0 ? (d.Balance > 0 ? $"₱{d.Balance:N2} due" : "Settled") : "No Assessment";
        RailBalanceText.Foreground = BrushOf(d.OverallTuition > 0 && d.Balance <= 0 ? "KoSuccessBrush" : "TextFillColorPrimaryBrush");
        RailTuitionBar.Value = d.PaymentPercent;
        RailPaidText.Text = $"Paid ₱{d.TotalPaid:N2}";
        RailTotalText.Text = $"Total ₱{d.OverallTuition:N2}";

        // 3. Bottom Dock Clickable Readiness Pills
        DockReadinessPanel.Children.Clear();
        var reqs = d.Requirements ?? [];
        var clearedReqs = reqs.Count(r => string.Equals(r.Status, "verified", StringComparison.OrdinalIgnoreCase) || string.Equals(r.Status, "waived", StringComparison.OrdinalIgnoreCase));
        var activeHolds = (d.ActiveHolds ?? []).Count(h => string.Equals(h.Status, "active", StringComparison.OrdinalIgnoreCase));

        AddDockReadinessPill(
            clearedReqs == reqs.Count ? "\uE73E" : "\uE7BA",
            reqs.Count == 0 ? "Reqs Clear" : $"Reqs {clearedReqs}/{reqs.Count}",
            clearedReqs == reqs.Count ? "KoSuccessSoftBrush" : "KoWarningSoftBrush",
            clearedReqs == reqs.Count ? "KoSuccessBrush" : "KoWarningBrush",
            "governance");

        AddDockReadinessPill(
            activeHolds == 0 ? "\uE73E" : "\uE7BA",
            activeHolds == 0 ? "Holds Clear" : $"{activeHolds} Active Hold{(activeHolds == 1 ? "" : "s")}",
            activeHolds == 0 ? "KoSuccessSoftBrush" : "KoDangerSoftBrush",
            activeHolds == 0 ? "KoSuccessBrush" : "KoDangerBrush",
            "governance");

        AddDockReadinessPill(
            d.MissingClassesCount == 0 ? "\uE73E" : "\uE7BA",
            d.MissingClassesCount == 0 ? "All Seats Assigned" : $"{d.MissingClassesCount} Unassigned",
            d.MissingClassesCount == 0 ? "KoSuccessSoftBrush" : "KoWarningSoftBrush",
            d.MissingClassesCount == 0 ? "KoSuccessBrush" : "KoWarningBrush",
            "load");

        AddDockReadinessPill(
            _activeConflicts.Count == 0 ? "\uE73E" : "\uE7BA",
            _activeConflicts.Count == 0 ? "No Clashes" : $"{_activeConflicts.Count} {(_activeConflicts.Count == 1 ? "Clash" : "Clashes")}",
            _activeConflicts.Count == 0 ? "KoSuccessSoftBrush" : "KoDangerSoftBrush",
            _activeConflicts.Count == 0 ? "KoSuccessBrush" : "KoDangerBrush",
            "load");
    }

    private void AddDockReadinessPill(string glyph, string label, string bgKey, string fgKey, string targetTab)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new FontIcon { Glyph = glyph, FontSize = 10, Foreground = BrushOf(fgKey), VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(new TextBlock { Text = label, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey), VerticalAlignment = VerticalAlignment.Center });

        var btn = new Button
        {
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            Background = BrushOf(bgKey),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(5),
            Content = stack,
        };
        btn.Click += (_, _) => SelectTab(targetTab);
        DockReadinessPanel.Children.Add(btn);
    }

    private void RenderTimelineInto(StackPanel container, List<EnrollmentTimelineEventDto> events)
    {
        container.Children.Clear();
        if (events.Count == 0)
        {
            container.Children.Add(CreateMuted("No timeline events recorded yet."));
            return;
        }

        foreach (var ev in events)
        {
            var dotBrushKey = (ev.Tone ?? "info").ToLowerInvariant() switch
            {
                "success" or "green" => "KoSuccessBrush",
                "danger" or "red" => "KoDangerBrush",
                "warning" or "amber" => "KoWarningBrush",
                _ => "KoInfoBrush",
            };

            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(2, 5, 0, 0), VerticalAlignment = VerticalAlignment.Top, Fill = BrushOf(dotBrushKey) };
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(new TextBlock { Text = ev.Title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(ev.Description))
            {
                stack.Children.Add(new TextBlock { Text = ev.Description, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
            }
            var date = new TextBlock { Text = ev.DateLabel, FontSize = 11, VerticalAlignment = VerticalAlignment.Top, Foreground = BrushOf("TextFillColorSecondaryBrush") };

            Grid.SetColumn(dot, 0); Grid.SetColumn(stack, 1); Grid.SetColumn(date, 2);
            row.Children.Add(dot); row.Children.Add(stack); row.Children.Add(date);
            container.Children.Add(row);
        }
    }

    // --- Tab Switching ---

    private static string NormalizeTabKey(string? tab) => (tab ?? "load").ToLowerInvariant() switch
    {
        "billing" => "billing",
        "governance" => "governance",
        "transfer" or "timeline" or "audit" => "transfer",
        _ => "load",
    };

    private async void WorkspaceSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded || _suppressTabChange) return;
        if (sender.SelectedItem?.Tag is string tab)
        {
            _activeTab = NormalizeTabKey(tab);
            ApplyActiveTabVisibility();
            if (_activeTab == "load" && _loadChangeExpanded) await EnsureLoadChangesLoadedAsync();
            if (_activeTab == "transfer") await EnsureTransferOptionsLoadedAsync();
        }
    }

    private void SelectTab(string tab)
    {
        _activeTab = NormalizeTabKey(tab);
        _suppressTabChange = true;
        WorkspaceSelectorBar.SelectedItem = _activeTab switch
        {
            "billing" => TabBillingItem,
            "governance" => TabGovernanceItem,
            "transfer" => TabTransferAuditItem,
            _ => TabLoadItem,
        };
        _suppressTabChange = false;
        ApplyActiveTabVisibility();
        if (_activeTab == "load" && _loadChangeExpanded) _ = EnsureLoadChangesLoadedAsync();
        if (_activeTab == "transfer") _ = EnsureTransferOptionsLoadedAsync();
    }

    private void ApplyActiveTabVisibility()
    {
        var isLoad = _activeTab == "load";
        LoadPanel.Visibility = isLoad ? Visibility.Visible : Visibility.Collapsed;
        SecondaryTabsScrollViewer.Visibility = isLoad ? Visibility.Collapsed : Visibility.Visible;

        BillingPanel.Visibility = _activeTab == "billing" ? Visibility.Visible : Visibility.Collapsed;
        GovernancePanel.Visibility = _activeTab == "governance" ? Visibility.Visible : Visibility.Collapsed;
        TransferAuditPanel.Visibility = _activeTab == "transfer" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void JumpToBilling_Click(object sender, RoutedEventArgs e) => SelectTab("billing");

    // --- Workflow Transitions & Inline Cashier Verification ---

    private async Task RunTransitionAsync(EnrollmentDetailDto detail, EnrollmentTransitionOptionDto tr, Button btn)
    {
        var isCashier = tr.NeedsPayment || string.Equals(tr.ActionType, "cashier_verification", StringComparison.OrdinalIgnoreCase);
        if (isCashier)
        {
            _activeCashierTransitionKey = tr.Key;
            SelectTab("billing");
            CashierInvoiceBox.Focus(FocusState.Programmatic);
            return;
        }

        string? reason = null;
        if (tr.RequiresReason)
        {
            reason = await PromptReasonAsync($"{tr.Label} · {detail.StudentName}", "Audit Reason *", "Required transition reason", tr.Label);
            if (reason is null) return;
        }

        await ActionModalHelper.RunButtonBusyAsync(btn, "Processing...", async () =>
        {
            using var progress = _feedback.BeginProgress(tr.Label, $"Updating {detail.StudentName}'s enrollment stage...");
            var res = await _service.ExecuteTransitionAsync(detail.Id, tr.Key, reason);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"{tr.Label} completed.";
                progress.CompleteSuccess(tr.Label, ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? $"{tr.Label} failed.";
                progress.CompleteError("Transition Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    private void CashierNoReceiptToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || CashierReceiptFieldsPanel is null || CashierReasonBox is null) return;
        var isNoReceipt = CashierNoReceiptToggle.IsOn;
        CashierReceiptFieldsPanel.Visibility = isNoReceipt ? Visibility.Collapsed : Visibility.Visible;
        CashierReasonBox.Header = isNoReceipt ? "Audit Reason (No-Receipt Verification) *" : "Cashier Remarks / Audit Reason";
    }

    private void CashierFeeBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!IsLoaded) return;
        UpdateCashierTotal();
    }

    private void UpdateCashierTotal()
    {
        if (CashierRegFeeBox is null || CashierTuitionFeeBox is null || CashierMiscFeeBox is null || CashierOthersFeeBox is null || CashierTotalSettlementText is null)
        {
            return;
        }
        var sum = Safe(CashierRegFeeBox.Value) + Safe(CashierTuitionFeeBox.Value) + Safe(CashierMiscFeeBox.Value) + Safe(CashierOthersFeeBox.Value);
        CashierTotalSettlementText.Text = $"Total Settlement: ₱{sum:N2}";
    }

    private async void SubmitCashierVerifyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;

        var isNoReceipt = CashierNoReceiptToggle.IsOn;
        var totalSettlement = Safe(CashierRegFeeBox.Value) + Safe(CashierTuitionFeeBox.Value) + Safe(CashierMiscFeeBox.Value) + Safe(CashierOthersFeeBox.Value);
        if (!isNoReceipt && string.IsNullOrWhiteSpace(CashierInvoiceBox.Text))
        {
            ShowFeedback(ApiResult<string>.Failure("Enter an Official Receipt / Invoice number, or enable Verify Without Receipt."));
            return;
        }
        if (!isNoReceipt && totalSettlement <= 0)
        {
            ShowFeedback(ApiResult<string>.Failure("Enter a positive payment settlement amount before verifying payment."));
            return;
        }
        if (!isNoReceipt && _separateFeeBoxes.Values.Any(b => string.IsNullOrWhiteSpace(b.Text)))
        {
            ShowFeedback(ApiResult<string>.Failure("Enter a receipt / reference number for every required separate-transaction fee."));
            return;
        }
        if (isNoReceipt && string.IsNullOrWhiteSpace(CashierReasonBox.Text))
        {
            ShowFeedback(ApiResult<string>.Failure("An audit reason is required when verifying without an Official Receipt."));
            return;
        }

        var methodVal = CashierMethodCombo.SelectedItem is ComboBoxItem mi ? (mi.Tag?.ToString() ?? "cash") : "cash";
        var sepMap = _separateFeeBoxes.Count > 0
            ? _separateFeeBoxes.ToDictionary(kv => kv.Key, kv => kv.Value.Text.Trim())
            : null;

        await ActionModalHelper.RunButtonBusyAsync(SubmitCashierVerifyButton, "Verifying...", async () =>
        {
            using var progress = _feedback.BeginProgress("Cashier Verification", $"Verifying payment for {_detail.StudentName}...");
            var res = await _service.VerifyPaymentAsync(_detail.Id, new VerifyEnrollmentPaymentRequest(
                WithoutReceipt: isNoReceipt,
                InvoiceNumber: isNoReceipt ? null : CashierInvoiceBox.Text.Trim(),
                PaymentMethod: methodVal,
                Settlements: new CashierSettlementsInput(
                    RegistrationFee: Safe(CashierRegFeeBox.Value),
                    TuitionFee: Safe(CashierTuitionFeeBox.Value),
                    MiscelanousFee: Safe(CashierMiscFeeBox.Value),
                    Others: Safe(CashierOthersFeeBox.Value)),
                SeparateFeeTransactions: sepMap,
                Reason: string.IsNullOrWhiteSpace(CashierReasonBox.Text) ? null : CashierReasonBox.Text.Trim(),
                TransitionKey: _activeCashierTransitionKey));

            if (res.IsSuccess)
            {
                var ok = res.Data ?? $"Cashier verification completed for {_detail.StudentName}.";
                progress.CompleteSuccess("Payment Verified", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                CashierInvoiceBox.Text = string.Empty;
                CashierReasonBox.Text = string.Empty;
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Cashier verification failed.";
                progress.CompleteError("Verification Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    // --- Inline Change of Load ---

    private async Task EnsureLoadChangesLoadedAsync()
    {
        if (_detail is null || _loadChanges is not null) return;
        var res = await _service.GetLoadChangesAsync(_detail.Id);
        if (!res.IsSuccess || res.Data is null) return;
        _loadChanges = res.Data;

        LoadChangeGuardBar.IsOpen = !_loadChanges.AddDropOpen || _loadChanges.BlockingHoldsCount > 0;
        if (LoadChangeGuardBar.IsOpen)
        {
            LoadChangeGuardBar.Message = !_loadChanges.AddDropOpen
                ? "The Add/Drop deadline has passed for this term."
                : $"{_loadChanges.BlockingHoldsCount} active hold(s) block add/drop changes.";
        }

        _suppressLoadSubjectChange = true;
        LoadAddSubjectCombo.Items.Clear();
        foreach (var s in _loadChanges.AvailableSubjects ?? [])
        {
            LoadAddSubjectCombo.Items.Add(new ComboBoxItem { Content = $"{s.Code} · {s.Title} ({s.Units:0.#}u)", Tag = s.Id });
        }
        if (LoadAddSubjectCombo.Items.Count > 0) LoadAddSubjectCombo.SelectedIndex = 0;
        _suppressLoadSubjectChange = false;

        await LoadSectionsForSelectedAddSubjectAsync();

        LoadDropSubjectCombo.Items.Clear();
        foreach (var s in _loadChanges.EnrolledSubjects ?? [])
        {
            LoadDropSubjectCombo.Items.Add(new ComboBoxItem { Content = $"{s.Code} · {s.Title} ({s.Units:0.#}u)", Tag = s.Id });
        }
        if (LoadDropSubjectCombo.Items.Count > 0) LoadDropSubjectCombo.SelectedIndex = 0;

        PendingLoadChangesPanel.Children.Clear();
        var pending = (_loadChanges.LoadChanges ?? []).Where(h => string.Equals(h.Status, "pending", StringComparison.OrdinalIgnoreCase)).ToList();
        PendingLoadChangesPanel.Visibility = pending.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (pending.Count > 0)
        {
            PendingLoadChangesPanel.Children.Add(new TextBlock { Text = "Pending Change-of-Load Requests", FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            foreach (var req in pending)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var lbl = new TextBlock { Text = $"{req.ReferenceNumber} · {req.ChangeType.ToUpperInvariant()} · {req.Reason}", FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                var appBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Approve", "\uE73E", SemanticIconTone.Emerald, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3) };
                var rejBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Reject", "\uE711", SemanticIconTone.Rose, 11, 11.5, spacing: 5), FontSize = 11.5, Padding = new Thickness(9, 3, 9, 3) };
                var reqId = req.Id;
                appBtn.Click += async (_, _) =>
                {
                    var r = await _service.ApproveLoadChangeAsync(_detail.Id, reqId);
                    ShowFeedback(r);
                    if (r.IsSuccess) await LoadEnrollmentAsync();
                };
                rejBtn.Click += async (_, _) =>
                {
                    var reason = await PromptReasonAsync("Reject Load Change", "Rejection Reason *", "Reason for rejecting request", "Reject");
                    if (reason is null) return;
                    var r = await _service.RejectLoadChangeAsync(_detail.Id, reqId, reason);
                    ShowFeedback(r);
                    if (r.IsSuccess) await LoadEnrollmentAsync();
                };

                Grid.SetColumn(lbl, 0); Grid.SetColumn(appBtn, 1); Grid.SetColumn(rejBtn, 2);
                row.Children.Add(lbl); row.Children.Add(appBtn); row.Children.Add(rejBtn);
                PendingLoadChangesPanel.Children.Add(row);
            }
        }
    }

    private void LoadChangeTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LoadAddSubjectCombo is null || LoadDropSubjectCombo is null || LoadAddSectionCombo is null) return;
        var mode = LoadChangeTypeCombo.SelectedItem is ComboBoxItem ci ? ci.Tag?.ToString() : "add";
        var needsAdd = mode is "add" or "swap";
        LoadAddSubjectCombo.Visibility = needsAdd ? Visibility.Visible : Visibility.Collapsed;
        LoadAddSectionCombo.Visibility = needsAdd ? Visibility.Visible : Visibility.Collapsed;
        LoadDropSubjectCombo.Visibility = mode is "drop" or "swap" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void LoadAddSubjectCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressLoadSubjectChange) return;
        await LoadSectionsForSelectedAddSubjectAsync();
    }

    private async Task LoadSectionsForSelectedAddSubjectAsync()
    {
        if (LoadAddSectionCombo is null) return;
        LoadAddSectionCombo.Items.Clear();
        LoadAddSectionCombo.Items.Add(new ComboBoxItem { Content = "Auto / Assign later", Tag = "" });

        if (_detail is null || LoadAddSubjectCombo.SelectedItem is not ComboBoxItem si || si.Tag is not string subId || string.IsNullOrWhiteSpace(subId))
        {
            LoadAddSectionCombo.SelectedIndex = 0;
            return;
        }

        var secRes = await _service.GetIntakeSubjectSectionsAsync(subId, _detail.CourseId);
        if (secRes.IsSuccess && secRes.Data is not null)
        {
            var currentInputs = (_detail.Subjects ?? []).Select((s, i) => new TimetableSubjectInput(
                s.Id, s.SubjectCode, s.SubjectTitle, s.Section, s.Instructor, s.Schedules ?? [], i, s.HasClassSeat)).ToList();

            foreach (var sec in secRes.Data)
            {
                var clashes = ScheduleConflictEngine.FindCandidateSectionConflicts($"new-{subId}", sec, currentInputs);
                var clashNote = clashes.Count > 0 ? $"  ⚠ Clash: {clashes[0]}" : string.Empty;
                LoadAddSectionCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{sec.Section} · {sec.EnrolledCount}/{sec.MaxSlots} · {sec.Schedule}{clashNote}",
                    Tag = sec.Id,
                });
            }
        }
        LoadAddSectionCombo.SelectedIndex = LoadAddSectionCombo.Items.Count > 1 ? 1 : 0;
    }

    private LoadChangeSubmitRequest BuildLoadChangeRequest()
    {
        var mode = LoadChangeTypeCombo.SelectedItem is ComboBoxItem ci ? (ci.Tag?.ToString() ?? "add") : "add";
        int? addId = mode is "add" or "swap" && LoadAddSubjectCombo.SelectedItem is ComboBoxItem ai && int.TryParse(ai.Tag?.ToString(), out var a) ? a : null;
        int? addClassId = mode is "add" or "swap" && LoadAddSectionCombo.SelectedItem is ComboBoxItem sci && int.TryParse(sci.Tag?.ToString(), out var c) ? c : null;
        int? dropId = mode is "drop" or "swap" && LoadDropSubjectCombo.SelectedItem is ComboBoxItem di && int.TryParse(di.Tag?.ToString(), out var d) ? d : null;
        return new LoadChangeSubmitRequest(
            mode,
            addId,
            addClassId,
            dropId,
            LoadReasonBox.Text.Trim(),
            LoadApplyImmediatelyCheck.IsChecked == true,
            LoadForceOverloadCheck.IsChecked == true);
    }

    // --- Direct Document Preview, Print & Save to Downloads ---

    private async void DocPreviewAssessment_Click(object sender, RoutedEventArgs e) =>
        await OpenAssessmentAsync(saveToDownloads: false);

    private async void DocDirectDownloadAssessment_Click(object sender, RoutedEventArgs e) =>
        await OpenAssessmentAsync(saveToDownloads: true);

    private async Task OpenAssessmentAsync(bool saveToDownloads)
    {
        var detail = _detail;
        if (detail is null || detail.Id != _enrollmentId || !DocumentsMenuButton.IsEnabled) return;
        DocumentsMenuButton.IsEnabled = false;
        try
        {
            var document = await _documents.RenderAssessmentAsync(detail);
            if (!IsLoaded || detail.Id != _enrollmentId || !ReferenceEquals(detail, _detail)
                || !_documents.CanRenderAssessment(detail)) return;
            if (saveToDownloads)
                await SaveDocumentAsync(document);
            else
                await new DocumentPreviewDialog(document) { XamlRoot = XamlRoot }.ShowAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback(ApiResult<string>.Failure($"Could not open assessment. {ex.Message}"));
        }
        finally
        {
            DocumentsMenuButton.IsEnabled = true;
        }
    }

    private async void DocPreviewCor_Click(object sender, RoutedEventArgs e)
    {
        var detail = _detail;
        if (detail is null) return;
        if (detail.IsSummaryOnly)
        {
            await PreviewDocumentAsync(
                $"api/v1/admin/enrollments/{Uri.EscapeDataString(detail.Id)}/documents/cor?variant=full_certificate&disposition=inline",
                $"COR_{detail.StudentId}.pdf",
                $"Certificate of Enrollment (COR) · {detail.StudentName}",
                BuildEnrollmentDocumentLines(detail, "CERTIFICATE OF ENROLLMENT"));
            return;
        }

        await OpenLocalEnrollmentDocumentAsync(() => _documents.RenderCorAsync(detail), "Certificate of Enrollment (COR)");
    }

    private async void DocPreviewRegForm_Click(object sender, RoutedEventArgs e)
    {
        var detail = _detail;
        if (detail is null) return;
        if (detail.IsSummaryOnly)
        {
            await PreviewDocumentAsync(
                $"api/v1/admin/enrollments/{Uri.EscapeDataString(detail.Id)}/documents/registration-form?variant=student_copy&disposition=inline",
                $"RegistrationForm_{detail.StudentId}.pdf",
                $"Registration Form · {detail.StudentName}",
                BuildEnrollmentDocumentLines(detail, "OFFICIAL REGISTRATION / STUDY LOAD"));
            return;
        }

        await OpenLocalEnrollmentDocumentAsync(() => _documents.RenderRegistrationFormAsync(detail), "Registration Form");
    }

    private async void DocPreviewGradeReport_Click(object sender, RoutedEventArgs e)
    {
        var detail = _detail;
        if (detail is null) return;
        if (detail.IsSummaryOnly)
        {
            await PreviewDocumentAsync(
                $"api/v1/admin/enrollments/{Uri.EscapeDataString(detail.Id)}/documents/grade-report?variant=official_record&disposition=inline",
                $"GradeReport_{detail.StudentId}.pdf",
                $"Grade Report · {detail.StudentName}",
                BuildEnrollmentDocumentLines(detail, "TERM GRADE REPORT"));
            return;
        }

        await OpenLocalEnrollmentDocumentAsync(() => _documents.RenderGradeReportAsync(detail), "Grade Report");
    }

    private async void DocServerCor_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        await PreviewDocumentAsync(
            $"api/v1/admin/enrollments/{Uri.EscapeDataString(_detail.Id)}/documents/cor?variant=full_certificate&disposition=inline",
            $"COR_{_detail.StudentId}.pdf",
            $"Certificate of Enrollment (COR) · {_detail.StudentName}",
            BuildEnrollmentDocumentLines(_detail, "CERTIFICATE OF ENROLLMENT"));
    }

    private async void DocServerRegForm_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        await PreviewDocumentAsync(
            $"api/v1/admin/enrollments/{Uri.EscapeDataString(_detail.Id)}/documents/registration-form?variant=student_copy&disposition=inline",
            $"RegistrationForm_{_detail.StudentId}.pdf",
            $"Registration Form · {_detail.StudentName}",
            BuildEnrollmentDocumentLines(_detail, "OFFICIAL REGISTRATION / STUDY LOAD"));
    }

    private async void DocServerGradeReport_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        await PreviewDocumentAsync(
            $"api/v1/admin/enrollments/{Uri.EscapeDataString(_detail.Id)}/documents/grade-report?variant=official_record&disposition=inline",
            $"GradeReport_{_detail.StudentId}.pdf",
            $"Grade Report · {_detail.StudentName}",
            BuildEnrollmentDocumentLines(_detail, "TERM GRADE REPORT"));
    }

    private async Task OpenLocalEnrollmentDocumentAsync(Func<Task<FetchedDocumentResult>> renderAsync, string label)
    {
        var detail = _detail;
        if (detail is null || detail.Id != _enrollmentId || !DocumentsMenuButton.IsEnabled) return;
        DocumentsMenuButton.IsEnabled = false;
        try
        {
            var document = await renderAsync();
            if (!IsLoaded || detail.Id != _enrollmentId || !ReferenceEquals(detail, _detail)) return;
            await new DocumentPreviewDialog(document) { XamlRoot = XamlRoot }.ShowAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback(ApiResult<string>.Failure($"Could not render {label}. {ex.Message}"));
        }
        finally
        {
            DocumentsMenuButton.IsEnabled = true;
        }
    }

    private async Task OpenLocalReceiptAsync(EnrollmentDetailDto detail, EnrollmentTransactionDto tx, bool saveToDownloads)
    {
        try
        {
            var document = await _documents.RenderOfficialReceiptAsync(detail, tx);
            if (!IsLoaded || detail.Id != _enrollmentId) return;
            if (saveToDownloads)
                await SaveDocumentAsync(document);
            else
                await new DocumentPreviewDialog(document) { XamlRoot = XamlRoot }.ShowAsync();
        }
        catch (Exception ex)
        {
            ShowFeedback(ApiResult<string>.Failure($"Could not render official receipt. {ex.Message}"));
        }
    }

    private async void DocRegenerateAssessment_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Regenerating...", async () =>
        {
            using var progress = _feedback.BeginProgress("Regenerating Assessment", "Refreshing assessment PDF on server...");
            var res = await _service.RegenerateAssessmentPdfAsync(_detail.Id);
            if (res.IsSuccess)
            {
                var ok = res.Data ?? "Assessment PDF regenerated.";
                progress.CompleteSuccess("Assessment Regenerated", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not regenerate assessment PDF.";
                progress.CompleteError("Regeneration Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    private async Task PreviewDocumentAsync(string relativeApiPath, string fileName, string title, List<string>? previewLines = null)
    {
        DetailLoadingRing.IsActive = true;
        DetailLoadingRing.Visibility = Visibility.Visible;
        var fetched = await _documents.FetchDocumentAsync(relativeApiPath, fileName, title, _detail?.TermLabel, previewLines);
        DetailLoadingRing.IsActive = false;
        DetailLoadingRing.Visibility = Visibility.Collapsed;

        if (!fetched.IsSuccess)
        {
            ShowFeedback(ApiResult<string>.Failure(fetched.ErrorMessage ?? "Unable to load document."));
            return;
        }

        var dlg = new DocumentPreviewDialog(fetched) { XamlRoot = XamlRoot };
        await dlg.ShowAsync();
    }

    private async Task DirectDownloadDocumentAsync(string relativeApiPath, string fileName, string title, List<string>? previewLines = null)
    {
        DetailLoadingRing.IsActive = true;
        DetailLoadingRing.Visibility = Visibility.Visible;
        var fetched = await _documents.FetchDocumentAsync(relativeApiPath, fileName, title, _detail?.TermLabel, previewLines);
        DetailLoadingRing.IsActive = false;
        DetailLoadingRing.Visibility = Visibility.Collapsed;

        if (!fetched.IsSuccess)
        {
            ShowFeedback(ApiResult<string>.Failure(fetched.ErrorMessage ?? "Unable to download document."));
            return;
        }

        await SaveDocumentAsync(fetched);
    }

    private async Task SaveDocumentAsync(FetchedDocumentResult document)
    {
        try
        {
            var savedPath = await DesktopFilePickerService.SaveBytesWithPickerAsync(
                document.Bytes,
                document.FileName,
                xamlRoot: XamlRoot,
                ownerWindow: App.MainWindowInstance);
            if (string.IsNullOrWhiteSpace(savedPath)) return;

            var savedFile = System.IO.Path.GetFileName(savedPath);
            PageInfoBar.Severity = InfoBarSeverity.Success;
            PageInfoBar.Message = $"Saved {savedFile}";
            var openBtn = new Button { Content = SemanticIconHelper.CreateActionContent("Show in Folder", "\uE8B7", SemanticIconTone.Blue, 11.5, 12, spacing: 5), Padding = new Thickness(10, 4, 10, 4) };
            openBtn.Click += (_, _) => DesktopDocumentService.RevealInFolder(savedPath);
            PageInfoBar.ActionButton = openBtn;
            PageInfoBar.IsOpen = true;
            _feedback.ShowSuccess("Document Saved", $"Saved {savedFile}.", "Show in Folder", () => DesktopDocumentService.RevealInFolder(savedPath));
        }
        catch (Exception ex)
        {
            ShowFeedback(ApiResult<string>.Failure($"Could not save file: {ex.Message}"));
        }
    }

    private static List<string> BuildEnrollmentDocumentLines(EnrollmentDetailDto d, string heading)
    {
        var lines = new List<string>
        {
            $"## {heading}",
            $"Student: {d.StudentName} ({d.StudentId})",
            $"Program: {d.ProgramTitle} ({d.Program}) - Year {d.YearLevel}",
            $"Term: {d.TermLabel}   |   Status: {d.Status}",
            "## ENROLLED SUBJECTS & SCHEDULE",
        };
        foreach (var s in d.Subjects ?? [])
        {
            lines.Add($"{s.SubjectCode} ({s.Units:0.#}u) - {s.SubjectTitle} [{s.Section}] {s.Schedule}");
        }
        lines.Add("## TUITION SUMMARY");
        lines.Add($"Assessed Tuition: PHP {d.OverallTuition:N2}   |   Paid: PHP {d.TotalPaid:N2}   |   Balance: PHP {d.Balance:N2}");
        return lines;
    }

    private static List<string> BuildReceiptPreviewLines(EnrollmentDetailDto d, EnrollmentTransactionDto tx) =>
    [
        "## OFFICIAL ELECTRONIC RECEIPT",
        $"OR / Invoice #: {tx.InvoiceNumber}",
        $"Date: {tx.DateLabel}   |   Method: {tx.PaymentMethod}",
        $"Student: {d.StudentName} ({d.StudentId}) - {d.Program} Year {d.YearLevel}",
        $"Description: {tx.Description}",
        $"Amount Settled: PHP {tx.Amount:N2}",
        $"Remaining Term Balance: PHP {d.Balance:N2}",
    ];

    private async void PreviewLoadChangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        PreviewLoadChangeButton.IsEnabled = false;
        var res = await _service.PreviewLoadChangeAsync(_detail.Id, BuildLoadChangeRequest());
        PreviewLoadChangeButton.IsEnabled = true;

        LoadPreviewSummaryText.Visibility = Visibility.Visible;
        if (res.IsSuccess && res.Data is not null)
        {
            var tSign = res.Data.TuitionDelta >= 0 ? "+" : "";
            var uSign = res.Data.UnitsDelta >= 0 ? "+" : "";
            LoadPreviewSummaryText.Text = $"Preview Impact: {uSign}{res.Data.UnitsDelta:0.#} units · Tuition delta {tSign}₱{res.Data.TuitionDelta:N2} · New Assessed Tuition ₱{res.Data.NewTuitionTotal:N2}";
        }
        else
        {
            LoadPreviewSummaryText.Text = res.ErrorMessage ?? "Preview unavailable.";
        }
    }

    private async void SubmitLoadChangeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        if (string.IsNullOrWhiteSpace(LoadReasonBox.Text))
        {
            ShowFeedback(ApiResult<string>.Failure("An audit reason is required for Change of Load."));
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(SubmitLoadChangeButton, "Submitting...", async () =>
        {
            using var progress = _feedback.BeginProgress("Submitting Load Change", "Updating student subject load...");
            var res = await _service.SubmitLoadChangeAsync(_detail.Id, BuildLoadChangeRequest());
            if (res.IsSuccess)
            {
                var ok = res.Data ?? "Change of load submitted.";
                progress.CompleteSuccess("Load Change Applied", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                LoadReasonBox.Text = string.Empty;
                LoadPreviewSummaryText.Visibility = Visibility.Collapsed;
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Change of load failed.";
                progress.CompleteError("Load Change Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    // --- Inline Place Hold ---

    private void TogglePlaceHoldFormButton_Click(object sender, RoutedEventArgs e)
    {
        InlinePlaceHoldCard.Visibility = InlinePlaceHoldCard.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void CancelPlaceHold_Click(object sender, RoutedEventArgs e) => InlinePlaceHoldCard.Visibility = Visibility.Collapsed;

    private async void SaveHoldButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        if (string.IsNullOrWhiteSpace(HoldTitleBox.Text) || string.IsNullOrWhiteSpace(HoldReasonBox.Text))
        {
            ShowFeedback(ApiResult<string>.Failure("Both hold title and reason are required."));
            return;
        }

        var officeVal = HoldOfficeCombo.SelectedItem is ComboBoxItem oi ? (oi.Tag?.ToString() ?? "registrar") : "registrar";
        var severityVal = HoldSeverityCombo.SelectedItem is ComboBoxItem si ? (si.Tag?.ToString() ?? "blocking") : "blocking";

        await ActionModalHelper.RunButtonBusyAsync(SaveHoldButton, "Placing Hold...", async () =>
        {
            using var progress = _feedback.BeginProgress("Placing Hold", $"Recording hold on {_detail.StudentName}...");
            var res = await _service.PlaceHoldAsync(_detail.Id, new EnrollmentPlaceHoldRequest(
                Office: officeVal,
                Severity: severityVal,
                Title: HoldTitleBox.Text.Trim(),
                Reason: HoldReasonBox.Text.Trim(),
                BlocksEnrollment: HoldBlocksEnrollCheck.IsChecked == true,
                BlocksAddDrop: HoldBlocksAddDropCheck.IsChecked == true,
                BlocksGradeRelease: HoldBlocksGradesCheck.IsChecked == true));

            if (res.IsSuccess)
            {
                var ok = res.Data ?? "Hold placed on student record.";
                progress.CompleteSuccess("Hold Placed", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                HoldTitleBox.Text = string.Empty;
                HoldReasonBox.Text = string.Empty;
                InlinePlaceHoldCard.Visibility = Visibility.Collapsed;
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not place hold.";
                progress.CompleteError("Hold Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    // --- Inline Transfer & Program Shift ---

    private async Task EnsureTransferOptionsLoadedAsync()
    {
        if (_detail is null || _transferOptions is not null) return;
        var res = await _service.GetTransferOptionsAsync(_detail.Id);
        if (!res.IsSuccess || res.Data is null) return;
        _transferOptions = res.Data;

        TransferCurrentText.Text = $"Current assignment: {_transferOptions.CurrentCourseCode ?? _detail.Program} · Section {_transferOptions.CurrentSection ?? "Unassigned"}";

        TransferSectionCombo.Items.Clear();
        foreach (var sec in _transferOptions.AvailableSections ?? [])
        {
            TransferSectionCombo.Items.Add(new ComboBoxItem { Content = sec, Tag = sec });
        }
        if (TransferSectionCombo.Items.Count > 0) TransferSectionCombo.SelectedIndex = 0;

        TransferCourseCombo.Items.Clear();
        foreach (var c in (_transferOptions.Courses ?? []).Where(c => !c.IsCurrent && !string.Equals(c.Id.ToString(), _detail.CourseId, StringComparison.OrdinalIgnoreCase)))
        {
            TransferCourseCombo.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        if (TransferCourseCombo.Items.Count > 0) TransferCourseCombo.SelectedIndex = 0;
        TransferYearBox.Value = Math.Max(1, _detail.YearLevel);
    }

    private void TransferTypeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TransferSectionCombo is null || TransferProgramGrid is null || TransferReconcileCheck is null) return;
        var isShift = TransferTypeCombo.SelectedItem is ComboBoxItem ci && ci.Tag?.ToString() == "program_shift";
        TransferSectionCombo.Visibility = isShift ? Visibility.Collapsed : Visibility.Visible;
        TransferProgramGrid.Visibility = isShift ? Visibility.Visible : Visibility.Collapsed;
        TransferReconcileCheck.Visibility = isShift ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void PreviewTransferButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var isShift = TransferTypeCombo.SelectedItem is ComboBoxItem ci && ci.Tag?.ToString() == "program_shift";

        PreviewTransferButton.IsEnabled = false;
        var res = await _service.PreviewTransferAsync(_detail.Id, new TransferPreviewRequest(
            TransferType: isShift ? "program_shift" : "section_transfer",
            TargetSection: !isShift && TransferSectionCombo.SelectedItem is ComboBoxItem si ? si.Tag?.ToString() : null,
            TargetCourseId: isShift && TransferCourseCombo.SelectedItem is ComboBoxItem coi && coi.Tag is int cid ? cid : null,
            TargetYearLevel: isShift && !double.IsNaN(TransferYearBox.Value) ? (int)TransferYearBox.Value : null));
        PreviewTransferButton.IsEnabled = true;

        TransferPreviewText.Visibility = Visibility.Visible;
        if (res.IsSuccess && res.Data is not null)
        {
            if (isShift)
            {
                var credited = res.Data.CreditedSubjects?.Count ?? 0;
                var added = res.Data.AddedSubjects?.Count ?? 0;
                var dropped = res.Data.DroppedSubjects?.Count ?? 0;
                var sign = res.Data.FeeDelta >= 0 ? "+" : "";
                TransferPreviewText.Text = $"Preview: {credited} credited · {added} added · {dropped} dropped · Fee delta {sign}₱{res.Data.FeeDelta:N2} (New Tuition ₱{res.Data.NewTuitionTotal:N2})";
            }
            else
            {
                TransferPreviewText.Text = $"Preview: {res.Data.MovableCount} class(es) movable · {res.Data.FullCount} full · {res.Data.UnmatchedCount} unmatched.";
            }
        }
        else
        {
            TransferPreviewText.Text = res.ErrorMessage ?? "Transfer preview unavailable.";
        }
    }

    private async void ExecuteTransferButton_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        if (string.IsNullOrWhiteSpace(TransferReasonBox.Text))
        {
            ShowFeedback(ApiResult<string>.Failure("An audit reason is required to execute a transfer or program shift."));
            return;
        }

        var isShift = TransferTypeCombo.SelectedItem is ComboBoxItem ci && ci.Tag?.ToString() == "program_shift";
        int targetCourseId = 0;
        var sec = string.Empty;
        if (isShift)
        {
            if (TransferCourseCombo.SelectedItem is not ComboBoxItem coi || coi.Tag is not int cid)
            {
                ShowFeedback(ApiResult<string>.Failure("Select a target program first."));
                return;
            }
            targetCourseId = cid;
        }
        else
        {
            sec = TransferSectionCombo.SelectedItem is ComboBoxItem si ? (si.Tag?.ToString() ?? "") : "";
            if (string.IsNullOrWhiteSpace(sec))
            {
                ShowFeedback(ApiResult<string>.Failure("Select a target section first."));
                return;
            }
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            isShift ? "Confirm Program Shift?" : "Confirm Section Transfer?",
            isShift
                ? $"Shift {_detail.StudentName} to the selected academic program?"
                : $"Transfer {_detail.StudentName} to section {sec}?",
            isShift ? "Execute Program Shift" : "Execute Transfer",
            consequenceNote: "Class section assignments and tuition billing may be recalculated."))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(ExecuteTransferButton, "Transferring...", async () =>
        {
            using var progress = _feedback.BeginProgress(
                isShift ? "Executing Program Shift" : "Transferring Section",
                $"Updating {_detail.StudentName}...");

            var res = isShift
                ? await _service.ExecuteProgramShiftAsync(_detail.Id, new ProgramShiftRequest(
                    targetCourseId,
                    double.IsNaN(TransferYearBox.Value) ? null : (int)TransferYearBox.Value,
                    null,
                    TransferReasonBox.Text.Trim(),
                    TransferReconcileCheck.IsChecked == true))
                : await _service.ExecuteSectionTransferAsync(_detail.Id, new SectionTransferRequest(sec, TransferReasonBox.Text.Trim()));

            if (res.IsSuccess)
            {
                var ok = res.Data ?? (isShift ? "Program shift completed." : $"Transferred to section {sec}.");
                progress.CompleteSuccess(isShift ? "Program Shifted" : "Section Transferred", ok);
                SetLocalInfoBar(InfoBarSeverity.Success, ok);
                TransferReasonBox.Text = string.Empty;
                TransferPreviewText.Visibility = Visibility.Collapsed;
                await LoadEnrollmentAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Transfer failed.";
                progress.CompleteError("Transfer Failed", err);
                SetLocalInfoBar(InfoBarSeverity.Error, err);
            }
        });
    }

    // --- Requirements Review & Administrative Menu Actions ---

    private async Task ReviewRequirementAsync(string enrollmentId, EnrollmentRequirementDto requirement, string action)
    {
        string? reason = null;
        if (action == "waive")
        {
            reason = await PromptReasonAsync($"Waive Requirement · {requirement.Label}", "Waiver Reason *", "e.g. Provisional admission pending transfer credentials", "Waive Requirement");
            if (reason is null) return;
        }

        using var progress = _feedback.BeginProgress("Updating Requirement", $"Updating {requirement.Label}...");
        var res = await _service.ReviewRequirementAsync(enrollmentId, requirement.Id, action, reason);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? $"Requirement '{requirement.Label}' updated.";
            progress.CompleteSuccess("Requirement Updated", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
            await LoadEnrollmentAsync();
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not update requirement.";
            progress.CompleteError("Update Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void MenuResendAssessment_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        using var progress = _feedback.BeginProgress("Sending Assessment", $"Queuing assessment email for {_detail.StudentName}...");
        var res = await _service.ResendAssessmentAsync(_detail.Id);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? "Assessment email queued.";
            progress.CompleteSuccess("Assessment Sent", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not resend assessment email.";
            progress.CompleteError("Send Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void MenuUndoAcademic_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var reason = await PromptReasonAsync($"Undo Academic Verification · {_detail.StudentName}", "Audit Reason *", "Reason for reverting academic verification", "Undo Verification", isDanger: true);
        if (reason is null) return;
        using var progress = _feedback.BeginProgress("Reverting Verification", $"Undoing academic verification for {_detail.StudentName}...");
        var res = await _service.UndoAcademicAsync(_detail.Id, reason);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? "Academic verification undone.";
            progress.CompleteSuccess("Verification Undone", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
            await LoadEnrollmentAsync();
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not undo academic verification.";
            progress.CompleteError("Action Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void MenuUndoCashier_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var reason = await PromptReasonAsync($"Undo Cashier Verification · {_detail.StudentName}", "Audit Reason *", "Reason for reverting cashier verification", "Undo Cashier Verification", isDanger: true);
        if (reason is null) return;
        using var progress = _feedback.BeginProgress("Reverting Cashier Verification", $"Undoing cashier verification for {_detail.StudentName}...");
        var res = await _service.UndoCashierAsync(_detail.Id, reason);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? "Cashier verification undone.";
            progress.CompleteSuccess("Cashier Verification Undone", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
            await LoadEnrollmentAsync();
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not undo cashier verification.";
            progress.CompleteError("Action Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void MenuCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var reason = await PromptReasonAsync($"Cancel Enrollment · {_detail.StudentName}", "Cancellation Reason *", "e.g. Student withdrew or deferred enrollment", "Cancel Enrollment", isDanger: true);
        if (reason is null) return;

        using var progress = _feedback.BeginProgress("Cancelling Enrollment", $"Cancelling {_detail.StudentName}'s enrollment...");
        var res = await _service.CancelEnrollmentAsync(_detail.Id, reason, acknowledgeOutstandingPayments: false);
        if (!res.IsSuccess && res.RequiresPaymentAcknowledgment)
        {
            progress.Dispose();
            if (!await ActionModalHelper.ConfirmAsync(
                XamlRoot,
                "Outstanding Recorded Payments",
                $"{res.Message}\n\nProceed with cancelling {_detail.StudentName}'s enrollment?",
                "Confirm & Cancel",
                cancelText: "Keep Active",
                isDanger: true))
            {
                return;
            }

            using var progress2 = _feedback.BeginProgress("Cancelling Enrollment", $"Finalizing cancellation for {_detail.StudentName}...");
            res = await _service.CancelEnrollmentAsync(_detail.Id, reason, acknowledgeOutstandingPayments: true);
            if (res.IsSuccess)
            {
                progress2.CompleteSuccess("Enrollment Cancelled", res.Message);
                SetLocalInfoBar(InfoBarSeverity.Success, res.Message);
                await LoadEnrollmentAsync();
            }
            else
            {
                progress2.CompleteError("Cancel Failed", res.Message);
                SetLocalInfoBar(InfoBarSeverity.Error, res.Message);
            }
            return;
        }

        if (res.IsSuccess)
        {
            progress.CompleteSuccess("Enrollment Cancelled", res.Message);
            SetLocalInfoBar(InfoBarSeverity.Success, res.Message);
            await LoadEnrollmentAsync();
        }
        else
        {
            progress.CompleteError("Cancel Failed", res.Message);
            SetLocalInfoBar(InfoBarSeverity.Error, res.Message);
        }
    }

    private async void MenuReopen_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var reason = await PromptReasonAsync($"Undo Cancellation / Reopen · {_detail.StudentName}", "Reopen Audit Reason *", "e.g. Student resumed term enrollment", "Reopen Enrollment");
        if (reason is null) return;
        using var progress = _feedback.BeginProgress("Reopening Enrollment", $"Restoring {_detail.StudentName} to active status...");
        var res = await _service.ReopenEnrollmentAsync(_detail.Id, reason);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? "Enrollment reopened.";
            progress.CompleteSuccess("Enrollment Reopened", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
            await LoadEnrollmentAsync();
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not reopen enrollment.";
            progress.CompleteError("Reopen Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void MenuArchive_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Move Enrollment to Trash",
            $"Move {_detail.StudentName}'s enrollment to Trash? You can restore it anytime from the Trashed view.",
            "Move to Trash",
            isDanger: true))
        {
            return;
        }

        using var progress = _feedback.BeginProgress("Archiving Enrollment", $"Moving {_detail.StudentName}'s enrollment to Trash...");
        var res = await _service.ArchiveEnrollmentAsync(_detail.Id);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? $"Moved {_detail.StudentName}'s enrollment to Trash.";
            progress.CompleteSuccess("Moved to Trash", ok);
            EnrollmentPageFeedback.PendingResult = res;
            Frame?.Navigate(typeof(EnrollmentsPage));
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not archive enrollment.";
            progress.CompleteError("Archive Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    private async void MenuRestore_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        using var progress = _feedback.BeginProgress("Restoring Enrollment", $"Restoring {_detail.StudentName} from Trash...");
        var res = await _service.RestoreEnrollmentAsync(_detail.Id);
        if (res.IsSuccess)
        {
            var ok = res.Data ?? "Enrollment restored.";
            progress.CompleteSuccess("Enrollment Restored", ok);
            SetLocalInfoBar(InfoBarSeverity.Success, ok);
            await LoadEnrollmentAsync();
        }
        else
        {
            var err = res.ErrorMessage ?? "Could not restore enrollment.";
            progress.CompleteError("Restore Failed", err);
            SetLocalInfoBar(InfoBarSeverity.Error, err);
        }
    }

    // --- Queue Stepping & Navigation ---

    private async void PrevButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = _queueIds.IndexOf(_enrollmentId);
        if (idx > 0)
        {
            _enrollmentId = _queueIds[idx - 1];
            PageInfoBar.IsOpen = false;
            await LoadEnrollmentAsync();
        }
    }

    private async void NextButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = _queueIds.IndexOf(_enrollmentId);
        if (idx >= 0 && idx < _queueIds.Count - 1)
        {
            _enrollmentId = _queueIds[idx + 1];
            PageInfoBar.IsOpen = false;
            await LoadEnrollmentAsync();
        }
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadEnrollmentAsync();

    private void BackToEnrollments_Click(object sender, RoutedEventArgs e) => NavigateBack();

    private void NavigateBack()
    {
        if (Frame is not null && Frame.CanGoBack) Frame.GoBack();
        else Frame?.Navigate(typeof(EnrollmentsPage));
    }

    // --- Helpers ---

    private Task<string?> PromptReasonAsync(string title, string header, string placeholder, string primaryButtonText, bool isDanger = false)
        => ActionModalHelper.PromptReasonAsync(XamlRoot, title, header, primaryButtonText, placeholder, minLength: 3, isDanger: isDanger);

    private void SetLocalInfoBar(InfoBarSeverity severity, string message)
    {
        PageInfoBar.ActionButton = null;
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private void ShowFeedback(ApiResult<string> res)
    {
        var severity = res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error;
        var msg = res.IsSuccess ? (res.Data ?? "Saved.") : (res.ErrorMessage ?? "Action failed.");
        SetLocalInfoBar(severity, msg);
        _feedback.Show(severity, msg, res.IsSuccess ? "Enrollment Updated" : "Enrollment Action Failed");
    }

    private TextBlock CreateMuted(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = BrushOf("TextFillColorSecondaryBrush"),
    };

    private static double Safe(double v) => double.IsNaN(v) || v < 0 ? 0 : v;

    private (Brush Background, Brush Foreground) GetStatusBrushes(string status)
    {
        var lower = status.ToLowerInvariant();
        if (lower.Contains("enroll") || lower.Contains("approv") || lower.Contains("complet"))
            return (BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"));
        if (lower.Contains("verif"))
            return (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush"));
        if (lower.Contains("cancel") || lower.Contains("reject") || lower.Contains("trash"))
            return (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush"));
        return (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"));
    }
}
