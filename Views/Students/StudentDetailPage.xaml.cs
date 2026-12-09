using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments;
using KoAkademyDesktop.Views.Enrollments.Controls;
using KoAkademyDesktop.Views.Finance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentDetailPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly DesktopDocumentService _documentService;

    private string _studentId = "1";
    private List<string> _queueIds = [];
    private int _queueIndex = -1;
    private StudentDetailDto? _detail;
    private StudentOptionsDto? _options;
    private bool _checklistStudentPreview;
    private string _checklistFilter = "all";
    private string _activeTab = "academic";
    private bool _isLoading;
    private bool _suppressInlineEdit;
    private bool _scheduleWideMode;
    private string? _signatureFileName;

    public StudentDetailPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();

        ActualThemeChanged += (_, _) =>
        {
            if (_detail is not null)
            {
                RenderDetail(_detail);
            }
        };
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is StudentDetailNavArgs args)
        {
            _studentId = args.StudentId;
            _queueIds = args.QueueIds ?? [];
            _queueIndex = _queueIds.IndexOf(_studentId);
            if (!string.IsNullOrWhiteSpace(args.InitialTab))
            {
                SelectTabByTag(args.InitialTab);
            }
        }
        else if (e.Parameter is string idStr && !string.IsNullOrWhiteSpace(idStr))
        {
            _studentId = idStr;
            _queueIds = [];
            _queueIndex = -1;
        }

        if (StudentPageFeedback.PendingResult is { } pending)
        {
            StudentPageFeedback.PendingResult = null;
            ShowBanner(pending.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                pending.IsSuccess ? (pending.Data ?? "Updated.") : (pending.ErrorMessage ?? "Action failed."));
        }

        UpdateQueueNavigationUi();
        await LoadAllAsync();
    }

    public void ScrollToScheduleForPreview()
    {
        MainWorkspaceScroller.ChangeView(null, 520, null, disableAnimation: true);
    }

    private void SelectTabByTag(string tag)
    {
        var normalized = (tag ?? "academic").ToLowerInvariant();
        if (normalized == "checklist")
        {
            normalized = "academic";
        }
        _activeTab = normalized;
        SwitchTabVisibility();
    }

    private void UpdateQueueNavigationUi()
    {
        var hasQueue = _queueIds.Count > 1 && _queueIndex >= 0;
        PrevStudentButton.Visibility = hasQueue ? Visibility.Visible : Visibility.Collapsed;
        NextStudentButton.Visibility = hasQueue ? Visibility.Visible : Visibility.Collapsed;
        if (hasQueue)
        {
            QueuePositionText.Text = $"{_queueIndex + 1} / {_queueIds.Count}";
            PrevStudentButton.IsEnabled = _queueIndex > 0;
            NextStudentButton.IsEnabled = _queueIndex < _queueIds.Count - 1;
        }
        else
        {
            QueuePositionText.Text = string.Empty;
        }
    }

    private async Task LoadAllAsync()
    {
        if (_isLoading) return;
        _isLoading = true;
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;

        try
        {
            var optTask = _options is null ? _studentService.GetOptionsAsync() : Task.FromResult(ApiResult<StudentOptionsDto>.Success(_options));
            var detailTask = _studentService.GetStudentDetailAsync(_studentId);
            await Task.WhenAll(optTask, detailTask);

            if (optTask.Result.IsSuccess && optTask.Result.Data is not null)
            {
                _options = optTask.Result.Data;
            }

            if (detailTask.Result.IsSuccess && detailTask.Result.Data is not null)
            {
                _detail = detailTask.Result.Data;
                RenderDetail(_detail);
            }
            else
            {
                ShowBanner(InfoBarSeverity.Error, detailTask.Result.ErrorMessage ?? "Could not load student profile.");
            }
        }
        finally
        {
            _isLoading = false;
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    // =========================================================================
    // Main Render Pipeline
    // =========================================================================

    private void RenderDetail(StudentDetailDto d)
    {
        // Header & Hero
        BreadcrumbNameText.Text = d.FullName;
        HeroAvatar.DisplayName = d.FullName;
        HeroNameText.Text = d.FullName;
        HeroStudentIdText.Text = string.IsNullOrWhiteSpace(d.StudentId) ? "NO-ID" : d.StudentId;

        var subParts = new List<string>();
        subParts.Add($"Student ID: {(string.IsNullOrWhiteSpace(d.StudentId) ? "—" : d.StudentId)}");
        if (!string.IsNullOrWhiteSpace(d.Lrn)) subParts.Add($"LRN {d.Lrn}");
        subParts.Add(!string.IsNullOrWhiteSpace(d.ProgramTitle) ? $"{d.Program} ({d.ProgramTitle})" : d.Program);
        subParts.Add(string.IsNullOrWhiteSpace(d.YearLevel) ? StudentManagementService.FormatYearLabel(d.AcademicYear) : d.YearLevel);
        HeroSubtitleText.Text = string.Join(" · ", subParts.Where(p => !string.IsNullOrWhiteSpace(p)));

        // StudentDetailsCard fields & inline quick-edit dropdowns
        DetailCardEmailText.Text = Fallback(d.Email);
        DetailCardPhoneText.Text = Fallback(d.Phone);
        DetailCardBirthDateText.Text = Fallback(d.BirthDate);
        PopulateInlineQuickEdit(d);
        SignatureStatusText.Text = string.IsNullOrWhiteSpace(_signatureFileName)
            ? "No signature — click to add"
            : $"Signed ({_signatureFileName})";

        var (stBg, stFg) = GetStatusBadgeBrushes(d.StatusKey);
        HeroStatusBadge.Background = stBg;
        HeroStatusText.Foreground = stFg;
        HeroStatusText.Text = string.IsNullOrWhiteSpace(d.Status) ? StudentManagementService.FormatStatusLabel(d.StatusKey) : d.Status;

        HeroTrashedBadge.Visibility = d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;
        if (d.IsTrashed)
        {
            HeroTrashedBadge.Background = BrushOf("KoDangerSoftBrush");
            HeroTrashedText.Foreground = BrushOf("KoDangerBrush");
        }

        var holdsCount = d.ActiveHolds?.Count ?? 0;
        HeroHoldBadge.Visibility = holdsCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (holdsCount > 0)
        {
            HeroHoldBadge.Background = BrushOf("KoWarningSoftBrush");
            HeroHoldText.Foreground = BrushOf("KoWarningBrush");
            HeroHoldText.Text = holdsCount == 1 ? "1 Active Hold" : $"{holdsCount} Active Holds";
        }

        // Actions Menu & Header Buttons
        var hasEnrollment = !string.IsNullOrWhiteSpace(d.CurrentEnrollmentId);
        ActionViewEnrollmentItem.Visibility = hasEnrollment ? Visibility.Visible : Visibility.Collapsed;
        HeroEnrollmentButton.Visibility = hasEnrollment ? Visibility.Visible : Visibility.Collapsed;
        ActionUndoIdItem.Visibility = (d.IdChanges?.Count ?? 0) > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActionTrashItem.Visibility = !d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;
        ActionRestoreItem.Visibility = d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;
        ActionForceDeleteItem.Visibility = d.IsTrashed ? Visibility.Visible : Visibility.Collapsed;

        // Tab labels with live counters (compact so all 8 tabs stay unclipped on one row)
        var pendingDocs = d.Dossier?.Summary.PendingReviewCount ?? 0;
        TabDocumentsLabel.Text = pendingDocs > 0 ? $"Docs ({pendingDocs})" : "Documents";
        var unreleasedPeriods = (d.GradeReleasePeriods ?? []).Count(p => p.PublishedAt is null || p.HasChanges);
        TabClearanceLabel.Text = unreleasedPeriods > 0 ? $"Clearance ({unreleasedPeriods})" : "Clearance";

        // Render Tabs, Schedule, Checklist & Sidebar
        SwitchTabVisibility();
        RenderAcademicTab(d);
        RenderChecklistTab(d);
        RenderClearanceTab(d);
        RenderParentsTab(d);
        RenderEducationTab(d);
        RenderContactEquityTab(d);
        RenderDocumentsTab(d);
        RenderTuitionAuditTab(d);
        RenderSidebar(d);
    }

    private void PopulateInlineQuickEdit(StudentDetailDto d)
    {
        _suppressInlineEdit = true;
        InlineYearCombo.Items.Clear();
        var years = _options?.YearLevels ?? [new("1", "1st Year"), new("2", "2nd Year"), new("3", "3rd Year"), new("4", "4th Year")];
        var yrIdx = 0;
        for (var i = 0; i < years.Count; i++)
        {
            InlineYearCombo.Items.Add(new ComboBoxItem { Content = years[i].Label, Tag = years[i].Value });
            if (string.Equals(years[i].Value, d.AcademicYear.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase))
            {
                yrIdx = i;
            }
        }
        if (InlineYearCombo.Items.Count > 0) InlineYearCombo.SelectedIndex = yrIdx;

        InlineStatusCombo.Items.Clear();
        var statuses = _options?.Statuses ?? [new("enrolled", "Enrolled"), new("applicant", "Applicant"), new("on_leave", "On Leave"), new("graduated", "Graduated"), new("dropped", "Dropped"), new("inactive", "Inactive")];
        var stIdx = 0;
        for (var i = 0; i < statuses.Count; i++)
        {
            InlineStatusCombo.Items.Add(new ComboBoxItem { Content = statuses[i].Label, Tag = statuses[i].Value });
            if (string.Equals(statuses[i].Value, d.StatusKey, StringComparison.OrdinalIgnoreCase))
            {
                stIdx = i;
            }
        }
        if (InlineStatusCombo.Items.Count > 0) InlineStatusCombo.SelectedIndex = stIdx;

        InlineQuickSaveButton.IsEnabled = false;
        _suppressInlineEdit = false;
    }

    private void InlineQuickEdit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressInlineEdit || _detail is null) return;
        var selYr = (InlineYearCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var selSt = (InlineStatusCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var dirty = !string.Equals(selYr, _detail.AcademicYear.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(selSt, _detail.StatusKey, StringComparison.OrdinalIgnoreCase);
        InlineQuickSaveButton.IsEnabled = dirty;
    }

    private async void InlineQuickSave_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var selYr = (InlineYearCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var selSt = (InlineStatusCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        InlineQuickSaveButton.IsEnabled = false;
        var yearVal = int.TryParse(selYr, out var y) ? y : _detail.AcademicYear;
        var res = await _studentService.QuickUpdateStudentAsync(_studentId, status: selSt ?? _detail.StatusKey, academicYear: yearVal);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            res.IsSuccess ? (res.Data ?? "Updated student level & status.") : (res.ErrorMessage ?? "Quick update failed."));
        await LoadAllAsync();
    }

    private async void UploadProfilePhoto_Click(object sender, RoutedEventArgs e)
    {
        var file = await PickFileAsync();
        if (file is null) return;
        var bytes = await File.ReadAllBytesAsync(file.Path);
        var res = await _studentService.UploadFixedDocumentAsync(_studentId, "picture_1x1", file.Name, bytes, file.ContentType);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            res.IsSuccess ? $"Updated 1×1 profile photo ({file.Name})." : (res.ErrorMessage ?? "Photo upload failed."));
        await LoadAllAsync();
    }

    private async void OpenSignatureDialog_Click(object sender, RoutedEventArgs e)
    {
        var sp = new StackPanel { Spacing = 10, MinWidth = 400 };
        sp.Children.Add(new TextBlock
        {
            Text = "Upload a transparent PNG/JPG signature image for official school forms, ID cards, and registrar documents (max 5 MB).",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        var chosenText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_signatureFileName) ? "No signature file selected yet." : $"Current: {_signatureFileName}",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
        };
        Windows.Storage.StorageFile? pickedFile = null;
        var pickBtn = new Button { Content = "Browse Signature Image (PNG / JPG)..." };
        pickBtn.Click += async (_, _) =>
        {
            var f = await PickFileAsync();
            if (f is not null)
            {
                pickedFile = f;
                chosenText.Text = $"Selected: {f.Name}";
            }
        };
        sp.Children.Add(pickBtn);
        sp.Children.Add(chosenText);

        var dlg = new ContentDialog
        {
            Title = "Student Signature",
            Content = sp,
            PrimaryButtonText = "Save Signature",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary || pickedFile is null) return;
        var bytes = await File.ReadAllBytesAsync(pickedFile.Path);
        var res = await _studentService.UploadDynamicDocumentAsync(_studentId, "Student Signature", pickedFile.Name, bytes, pickedFile.ContentType);
        if (res.IsSuccess)
        {
            _signatureFileName = pickedFile.Name;
            SignatureStatusText.Text = $"Signed ({pickedFile.Name})";
            ShowBanner(InfoBarSeverity.Success, $"Saved signature ({pickedFile.Name}).");
        }
        else
        {
            ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not save signature.");
        }
    }

    // =========================================================================
    // TAB 1: ACADEMIC & SCHEDULE
    // =========================================================================

    private void RenderAcademicTab(StudentDetailDto d)
    {
        var isGraduated = string.Equals(d.StatusKey, "graduated", StringComparison.OrdinalIgnoreCase);
        AlumniHighlightCard.Visibility = isGraduated ? Visibility.Visible : Visibility.Collapsed;
        if (isGraduated)
        {
            PopulateFactGrid(AlumniFactsGrid, 3,
            [
                ("Graduation Term", string.IsNullOrWhiteSpace(d.GraduationSchoolYear) ? "—" : $"{d.GraduationSchoolYear} · Sem {d.GraduationSemester ?? 2}"),
                ("Year Graduated", d.YearGraduated?.ToString(CultureInfo.InvariantCulture) ?? "—"),
                ("Honors Received", Fallback(d.HonorsReceived)),
                ("Employment Status", Fallback(d.EmploymentStatusLabel ?? d.EmploymentStatus)),
                ("Employer / Organization", Fallback(d.EmployerName)),
                ("Institutional Hire", d.EmployedByInstitution ? "Yes (Employed by school)" : "No"),
            ]);
        }

        PopulateFactGrid(AcademicProfileGrid, 3,
        [
            ("Program / Course", string.IsNullOrWhiteSpace(d.ProgramTitle) ? d.Program : $"{d.Program} — {d.ProgramTitle}"),
            ("Academic Level", string.IsNullOrWhiteSpace(d.YearLevel) ? StudentManagementService.FormatYearLabel(d.AcademicYear) : d.YearLevel),
            ("Student Category", string.IsNullOrWhiteSpace(d.StudentTypeLabel) ? StudentManagementService.FormatTypeLabel(d.StudentType) : d.StudentTypeLabel),
            ("Active Term", string.IsNullOrWhiteSpace(d.CurrentSchoolYear) ? "—" : $"{d.CurrentSchoolYear} · Semester {d.CurrentSemester}"),
            ("Term Clearance", d.IsCleared ? "Cleared" : "Pending Clearance"),
            ("Scholarship", string.IsNullOrWhiteSpace(d.ScholarshipType) ? "None" : $"{d.ScholarshipType}{(string.IsNullOrWhiteSpace(d.ScholarshipDetails) ? "" : $" ({d.ScholarshipDetails})")}"),
            ("Enrollment Status", string.IsNullOrWhiteSpace(d.CurrentEnrollmentStatus) ? d.Status : d.CurrentEnrollmentStatus),
            ("Remarks / Notes", Fallback(d.Remarks)),
        ]);

        // Enrolled Classes & Weekly Timetable
        var classes = d.EnrolledClasses ?? [];
        var totalUnits = classes.Sum(c => c.Units);
        ScheduleUnitsText.Text = $"{classes.Count} class{(classes.Count == 1 ? "" : "es")} · {totalUnits:0.#} units";
        ScheduleSubtitleText.Text = string.IsNullOrWhiteSpace(d.CurrentSchoolYear)
            ? "Active class sections and weekly timetable"
            : $"{d.CurrentSchoolYear} · Semester {d.CurrentSemester}";

        EnrolledClassesListPanel.Children.Clear();
        EnrolledClassesListPanel.ColumnDefinitions.Clear();
        EnrolledClassesListPanel.RowDefinitions.Clear();
        var timetableInputs = new List<TimetableSubjectInput>();

        if (classes.Count == 0)
        {
            EnrolledClassesListPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            EnrolledClassesListPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            EnrolledClassesListPanel.Children.Add(BuildMutedNote("No enrolled class sections for the current term."));
        }
        else
        {
            var cols = _scheduleWideMode ? 1 : Math.Min(3, Math.Max(1, classes.Count));
            for (var c = 0; c < cols; c++)
            {
                EnrolledClassesListPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            var rows = (int)Math.Ceiling(classes.Count / (double)cols);
            for (var r = 0; r < rows; r++)
            {
                EnrolledClassesListPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            for (var i = 0; i < classes.Count; i++)
            {
                var cls = classes[i];
                var palette = WeeklyTimetableControl.GetSubjectPalette(this, i);
                var key = cls.EffectiveId;

                var slots = (cls.Schedules ?? []).Select(s => new ScheduleSlotDto(
                    Day: s.Day,
                    StartTime: s.StartTime,
                    EndTime: s.EndTime,
                    TimeRange: $"{s.StartTime} - {s.EndTime}",
                    Room: s.Room,
                    IsOnline: string.Equals(s.Room, "Online", StringComparison.OrdinalIgnoreCase))).ToList();

                timetableInputs.Add(new TimetableSubjectInput(
                    SubjectKey: key,
                    SubjectCode: cls.SubjectCode,
                    SubjectTitle: cls.SubjectTitle,
                    Section: cls.Section ?? "Section A",
                    Instructor: cls.FacultyName ?? "TBA",
                    Schedules: slots,
                    PaletteIndex: i));

                var card = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = palette.Border,
                    BorderThickness = new Thickness(3, 1, 1, 1),
                };

                var sp = new StackPanel { Spacing = 2 };
                var top = new Grid();
                top.Children.Add(new TextBlock
                {
                    Text = cls.SubjectCode,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = palette.Accent,
                });
                top.Children.Add(new TextBlock
                {
                    Text = $"{cls.Units:0.#} u",
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
                sp.Children.Add(top);
                sp.Children.Add(new TextBlock
                {
                    Text = cls.SubjectTitle,
                    FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                sp.Children.Add(new TextBlock
                {
                    Text = $"{cls.Section ?? "TBA"} · {cls.FacultyName ?? "TBA"}",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                if (!string.IsNullOrWhiteSpace(cls.Schedule))
                {
                    sp.Children.Add(new TextBlock
                    {
                        Text = cls.Schedule,
                        FontSize = 10.5,
                        Foreground = BrushOf("TextFillColorTertiaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                card.Child = sp;
                card.PointerEntered += (_, _) => StudentTimetable.SetHighlightedSubject(key);
                card.PointerExited += (_, _) => StudentTimetable.SetHighlightedSubject(null);
                Grid.SetRow(card, i / cols);
                Grid.SetColumn(card, i % cols);
                EnrolledClassesListPanel.Children.Add(card);
            }
        }

        StudentTimetable.SetSubjects(timetableInputs);
    }

    private void ScheduleSplitGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var shouldBeWide = e.NewSize.Width >= 860;
        if (shouldBeWide == _scheduleWideMode) return;
        _scheduleWideMode = shouldBeWide;
        if (_scheduleWideMode)
        {
            ScheduleLeftCol.Width = new GridLength(240);
            ScheduleRightCol.Width = new GridLength(1, GridUnitType.Star);
            Grid.SetRow(EnrolledClassesListPanel, 0);
            Grid.SetColumn(EnrolledClassesListPanel, 0);
            Grid.SetRow(StudentTimetable, 0);
            Grid.SetColumn(StudentTimetable, 1);
        }
        else
        {
            ScheduleLeftCol.Width = new GridLength(1, GridUnitType.Star);
            ScheduleRightCol.Width = new GridLength(0);
            Grid.SetRow(EnrolledClassesListPanel, 0);
            Grid.SetColumn(EnrolledClassesListPanel, 0);
            Grid.SetRow(StudentTimetable, 1);
            Grid.SetColumn(StudentTimetable, 0);
        }
        if (_detail is not null)
        {
            RenderAcademicTab(_detail);
        }
    }

    // =========================================================================
    // TAB 2: CHECKLIST & GRADES (Admin Live vs Student Preview + GWA + Editor)
    // =========================================================================

    private void RenderChecklistTab(StudentDetailDto d)
    {
        ModeAdminButton.Style = _checklistStudentPreview ? null : (Style)Application.Current.Resources["AccentButtonStyle"];
        ModeStudentButton.Style = _checklistStudentPreview ? (Style)Application.Current.Resources["AccentButtonStyle"] : null;
        ChecklistModeHintText.Text = _checklistStudentPreview
            ? "Previewing exact grades & visibility as seen on the Student Portal"
            : "Click any subject row to add/edit grades, retakes, or external credit";

        UpdateFilterButtonHighlight(FilterVisAllBtn, _checklistFilter == "all");
        UpdateFilterButtonHighlight(FilterVisNeedsPublishBtn, _checklistFilter == "needs_publish");
        UpdateFilterButtonHighlight(FilterVisAwaitingClearanceBtn, _checklistFilter == "awaiting_clearance");
        UpdateFilterButtonHighlight(FilterVisMissingGradeBtn, _checklistFilter == "missing_grade");
        UpdateFilterButtonHighlight(FilterVisVisibleBtn, _checklistFilter == "visible");

        var checklist = d.Checklist ?? [];
        var allSubjects = checklist.SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).ToList();

        var overallSubjectsForGwa = _checklistStudentPreview
            ? allSubjects.Select(s => s with
            {
                Grade = s.Visibility?.IsVisibleToStudent == true ? s.Visibility.StudentGrade : null,
            }).ToList()
            : allSubjects;

        var gwaStats = StudentManagementService.ComputeGwa(overallSubjectsForGwa);
        ChecklistOverallGwaText.Text = gwaStats.Gwa.HasValue ? gwaStats.Gwa.Value.ToString("0.00", CultureInfo.InvariantCulture) : "—";
        ChecklistGradedCountText.Text = $"{gwaStats.GradedCount} / {gwaStats.TotalCount}";
        ChecklistUnitsText.Text = $"{gwaStats.GradedUnits:0.#} / {gwaStats.TotalUnits:0.#}";

        var visibleCount = allSubjects.Count(s => s.Visibility?.IsVisibleToStudent == true);
        var draftCount = allSubjects.Count(s => s.Visibility?.State is "draft" or "unpublished");
        var holdOrClearCount = allSubjects.Count(s => s.Visibility?.State is "awaiting_clearance" or "blocked_by_hold");
        ChecklistVisibilitySummaryText.Text = $"{visibleCount} visible · {draftCount} draft · {holdOrClearCount} gated";

        ChecklistGroupsPanel.Children.Clear();
        if (checklist.Count == 0)
        {
            ChecklistGroupsPanel.Children.Add(BuildMutedNote("No curriculum subjects available for this student's program."));
            return;
        }

        foreach (var yearGroup in checklist)
        {
            var yearSubjects = yearGroup.Semesters.SelectMany(s => s.Subjects).ToList();
            var yearFilteredSemesters = new List<(int Semester, List<StudentChecklistSubjectDto> Subjects)>();

            foreach (var sem in yearGroup.Semesters)
            {
                var filtered = sem.Subjects.Where(MatchesChecklistFilter).ToList();
                if (filtered.Count > 0)
                {
                    yearFilteredSemesters.Add((sem.Semester, filtered));
                }
            }

            if (yearFilteredSemesters.Count == 0) continue;

            var yearGwa = StudentManagementService.ComputeGwa(
                _checklistStudentPreview
                    ? yearSubjects.Select(s => s with { Grade = s.Visibility?.IsVisibleToStudent == true ? s.Visibility.StudentGrade : null })
                    : yearSubjects);

            var yearCard = new Border
            {
                Padding = new Thickness(16),
                Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
            };

            var yearStack = new StackPanel { Spacing = 12 };
            var yearHeader = new Grid();
            yearHeader.Children.Add(new TextBlock
            {
                Text = StudentManagementService.FormatYearLabel(yearGroup.Year),
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
            });
            yearHeader.Children.Add(new TextBlock
            {
                Text = yearGwa.Gwa.HasValue
                    ? $"Year GWA: {yearGwa.Gwa.Value:0.00} · {yearGwa.GradedUnits:0.#}/{yearGwa.TotalUnits:0.#} units"
                    : $"{yearGwa.GradedCount}/{yearGwa.TotalCount} graded",
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            yearStack.Children.Add(yearHeader);

            foreach (var (semNumber, subjects) in yearFilteredSemesters)
            {
                var semGwa = StudentManagementService.ComputeGwa(
                    _checklistStudentPreview
                        ? subjects.Select(s => s with { Grade = s.Visibility?.IsVisibleToStudent == true ? s.Visibility.StudentGrade : null })
                        : subjects);

                var semLabel = semNumber switch
                {
                    1 => "1st Semester",
                    2 => "2nd Semester",
                    3 => "Summer Term",
                    _ => $"Semester {semNumber}",
                };

                var semHeader = new Border
                {
                    Padding = new Thickness(10, 6, 10, 6),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                };
                var semHeaderGrid = new Grid();
                semHeaderGrid.Children.Add(new TextBlock
                {
                    Text = semLabel,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                });
                semHeaderGrid.Children.Add(new TextBlock
                {
                    Text = semGwa.Gwa.HasValue
                        ? $"Term GWA: {semGwa.Gwa.Value:0.00} · {semGwa.TotalUnits:0.#} units"
                        : $"{semGwa.TotalUnits:0.#} units",
                    FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
                semHeader.Child = semHeaderGrid;
                yearStack.Children.Add(semHeader);

                var rowsStack = new StackPanel { Spacing = 4 };
                foreach (var subj in subjects)
                {
                    rowsStack.Children.Add(BuildChecklistSubjectRow(subj, yearGroup.Year, semNumber));
                }
                yearStack.Children.Add(rowsStack);
            }

            yearCard.Child = yearStack;
            ChecklistGroupsPanel.Children.Add(yearCard);
        }

        if (ChecklistGroupsPanel.Children.Count == 0)
        {
            ChecklistGroupsPanel.Children.Add(BuildMutedNote("No subjects match the selected visibility filter."));
        }
    }

    private bool MatchesChecklistFilter(StudentChecklistSubjectDto s) => _checklistFilter switch
    {
        "needs_publish" => s.Visibility?.State is "draft" or "unpublished",
        "awaiting_clearance" => s.Visibility?.State is "awaiting_clearance" or "blocked_by_hold",
        "missing_grade" => s.IsEnrolled && string.IsNullOrWhiteSpace(s.Grade),
        "visible" => s.Visibility?.IsVisibleToStudent == true,
        _ => true,
    };

    private UIElement BuildChecklistSubjectRow(StudentChecklistSubjectDto subj, int year, int semester)
    {
        var rowBorder = new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Background = BrushOf("KoWorkspaceSurfaceBrush"),
        };

        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Code + takes badge
        var codeStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        codeStack.Children.Add(new TextBlock
        {
            Text = subj.Code,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
        });
        var takes = subj.History?.Count ?? 0;
        if (takes > 1)
        {
            codeStack.Children.Add(new TextBlock
            {
                Text = $"{takes} takes",
                FontSize = 10.5,
                Foreground = BrushOf("KoWarningBrush"),
            });
        }
        Grid.SetColumn(codeStack, 0);
        grid.Children.Add(codeStack);

        // Title + classification/remarks
        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        titleLine.Children.Add(new TextBlock
        {
            Text = subj.Title,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (string.Equals(subj.Classification, "credited", StringComparison.OrdinalIgnoreCase))
        {
            titleLine.Children.Add(BuildPill("Credited", BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")));
        }
        titleStack.Children.Add(titleLine);

        var shownRemarks = _checklistStudentPreview
            ? (subj.Visibility?.IsVisibleToStudent == true ? subj.Visibility.StudentRemarks : subj.Visibility?.Reason)
            : subj.Remarks;
        if (!string.IsNullOrWhiteSpace(shownRemarks))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = shownRemarks,
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        // Units
        var unitsTb = new TextBlock
        {
            Text = $"{subj.Units:0.#} u",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        };
        Grid.SetColumn(unitsTb, 2);
        grid.Children.Add(unitsTb);

        // Grade
        var displayedGrade = _checklistStudentPreview
            ? (subj.Visibility?.IsVisibleToStudent == true ? subj.Visibility.StudentGrade : null)
            : subj.Grade;

        var gradeText = string.IsNullOrWhiteSpace(displayedGrade)
            ? (_checklistStudentPreview && !string.IsNullOrWhiteSpace(subj.Grade) ? "Hidden" : "—")
            : displayedGrade;
        var gradeColor = string.IsNullOrWhiteSpace(displayedGrade)
            ? BrushOf("TextFillColorTertiaryBrush")
            : (StudentManagementService.IsPassingGrade(displayedGrade) ? BrushOf("KoSuccessBrush") : BrushOf("KoDangerBrush"));

        var gradeTb = new TextBlock
        {
            Text = gradeText,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = gradeColor,
        };
        Grid.SetColumn(gradeTb, 3);
        grid.Children.Add(gradeTb);

        // Visibility Badge
        var visState = subj.Visibility?.State ?? (subj.IsEnrolled ? "draft" : "not_enrolled");
        var (visLabel, visBg, visFg) = visState switch
        {
            "visible" => ("Visible", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
            "draft" or "unpublished" => ("Draft / Unpub", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
            "awaiting_clearance" => ("Awaiting Clear.", BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
            "blocked_by_hold" => ("Hold Blocked", BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
            "in_progress" => ("In Progress", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush")),
            _ => ("Not Taken", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorTertiaryBrush")),
        };
        var visPill = BuildPill(visLabel, visBg, visFg);
        visPill.VerticalAlignment = VerticalAlignment.Center;
        if (!string.IsNullOrWhiteSpace(subj.Visibility?.Reason))
        {
            ToolTipService.SetToolTip(visPill, subj.Visibility.Reason);
        }
        Grid.SetColumn(visPill, 4);
        grid.Children.Add(visPill);

        // Edit Grade Button
        var editBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            Content = new TextBlock { Text = subj.IsEnrolled ? "Edit" : "Record", FontSize = 11.5 },
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = !_checklistStudentPreview,
        };
        editBtn.Click += async (_, _) => await OpenSubjectGradeDialogAsync(subj, year, semester);
        Grid.SetColumn(editBtn, 5);
        grid.Children.Add(editBtn);

        rowBorder.Child = grid;
        return rowBorder;
    }

    // =========================================================================
    // TAB 3: CLEARANCE & GRADE RELEASES
    // =========================================================================

    private void RenderClearanceTab(StudentDetailDto d)
    {
        var policy = d.GradeReleaseSettings ?? new StudentGradeReleaseSettingsDto(true, true, true, true);
        GradePolicyBadgesPanel.Children.Clear();
        GradePolicyBadgesPanel.Children.Add(BuildPill(
            policy.RequireClearance ? "Clearance Required" : "Clearance Optional",
            BrushOf(policy.RequireClearance ? "KoInfoSoftBrush" : "KoSurfaceSubtleBrush"),
            BrushOf(policy.RequireClearance ? "KoInfoBrush" : "TextFillColorSecondaryBrush")));
        GradePolicyBadgesPanel.Children.Add(BuildPill(
            policy.RequirePublish ? "Explicit Publish Required" : "Auto-Visible",
            BrushOf(policy.RequirePublish ? "KoInfoSoftBrush" : "KoSurfaceSubtleBrush"),
            BrushOf(policy.RequirePublish ? "KoInfoBrush" : "TextFillColorSecondaryBrush")));
        GradePolicyBadgesPanel.Children.Add(BuildPill(
            policy.AllowPartialPublish ? "Partial Force-Publish Allowed" : "Full Term Only",
            BrushOf("KoSurfaceSubtleBrush"),
            BrushOf("TextFillColorSecondaryBrush")));
        GradePolicyBadgesPanel.Children.Add(BuildPill(
            policy.EnforceGradeHolds ? "Enforces Grade Holds" : "Holds Advisory Only",
            BrushOf(policy.EnforceGradeHolds ? "KoWarningSoftBrush" : "KoSurfaceSubtleBrush"),
            BrushOf(policy.EnforceGradeHolds ? "KoWarningBrush" : "TextFillColorSecondaryBrush")));

        var blockingHolds = (d.ActiveHolds ?? []).Where(h => h.BlocksGradeRelease).ToList();
        if (blockingHolds.Count > 0 && policy.EnforceGradeHolds)
        {
            GradeBlockingHoldsBar.IsOpen = true;
            GradeBlockingHoldsBar.Message = string.Join("; ", blockingHolds.Select(h => $"{h.Title} ({h.Office})")) +
                ". Release blocking hold(s) in the sidebar before grades become visible to the student.";
        }
        else
        {
            GradeBlockingHoldsBar.IsOpen = false;
        }

        GradeReleasePeriodsPanel.Children.Clear();
        var periods = d.GradeReleasePeriods ?? [];
        if (periods.Count == 0)
        {
            GradeReleasePeriodsPanel.Children.Add(BuildMutedNote("No graded terms recorded for this student yet."));
            return;
        }

        foreach (var p in periods)
        {
            GradeReleasePeriodsPanel.Children.Add(BuildGradeReleasePeriodCard(p));
        }
    }

    private UIElement BuildGradeReleasePeriodCard(StudentGradeReleasePeriodDto p)
    {
        var card = new Border
        {
            Padding = new Thickness(16),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
        };
        var root = new StackPanel { Spacing = 10 };

        // Header Row
        var header = new Grid { ColumnSpacing = 10 };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleRow.Children.Add(new TextBlock
        {
            Text = $"{p.SchoolYear} · Semester {p.Semester}",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
        });
        if (p.IsCurrent)
        {
            titleRow.Children.Add(BuildPill("Current Term", BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")));
        }
        if (p.PublishedAt is not null)
        {
            var pubText = p.IsPartialRelease
                ? $"Partial Release (Rev {p.Revision ?? 1})"
                : (p.HasChanges ? $"Published Rev {p.Revision ?? 1} · Needs Republish" : $"Published (Rev {p.Revision ?? 1})");
            titleRow.Children.Add(BuildPill(
                pubText,
                BrushOf(p.HasChanges || p.IsPartialRelease ? "KoWarningSoftBrush" : "KoSuccessSoftBrush"),
                BrushOf(p.HasChanges || p.IsPartialRelease ? "KoWarningBrush" : "KoSuccessBrush")));
        }
        else
        {
            titleRow.Children.Add(BuildPill("Draft / Unpublished", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush")));
        }

        var isCleared = p.Clearance?.IsCleared == true;
        titleRow.Children.Add(BuildPill(
            isCleared ? "Cleared" : "Not Cleared",
            BrushOf(isCleared ? "KoSuccessSoftBrush" : "KoDangerSoftBrush"),
            BrushOf(isCleared ? "KoSuccessBrush" : "KoDangerBrush")));

        header.Children.Add(titleRow);

        // Action Buttons
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var clearBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), Content = new TextBlock { Text = "Manage Clearance", FontSize = 11.5 } };
        clearBtn.Click += async (_, _) => await OpenManageClearanceDialogAsync(p);
        actions.Children.Add(clearBtn);

        var publishLabel = p.PublishedAt is not null
            ? (p.HasChanges ? "Republish Changes" : "Republish")
            : (p.Missing > 0 ? "Force Publish Available" : "Publish Grades");
        var pubBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Content = new TextBlock { Text = publishLabel, FontSize = 11.5 },
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        pubBtn.Click += async (_, _) => await OpenPublishGradesDialogAsync(p, force: p.Missing > 0);
        actions.Children.Add(pubBtn);

        if (p.PublishedAt is not null)
        {
            var unpubBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), Content = new TextBlock { Text = "Unpublish", FontSize = 11.5 } };
            unpubBtn.Click += async (_, _) => await OpenUnpublishGradesDialogAsync(p);
            actions.Children.Add(unpubBtn);

            var retryBtn = new Button { Height = 28, Padding = new Thickness(9, 0, 9, 0), Content = new TextBlock { Text = "Retry Notify", FontSize = 11.5 } };
            retryBtn.Click += async (_, _) =>
            {
                var res = await _studentService.RetryGradeNotificationsAsync(_studentId, p.SchoolYear, p.Semester);
                ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Retried.") : (res.ErrorMessage ?? "Retry failed."));
            };
            actions.Children.Add(retryBtn);
        }

        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        root.Children.Add(header);

        // Metrics summary
        var metricsText = $"Graded: {p.Graded} / {p.Total} subjects";
        if (p.Missing > 0) metricsText += $" · Missing: {p.Missing}";
        if (p.PublishedAt is not null) metricsText += $" · Published {p.PublishedAt}";
        if (p.Clearance is not null) metricsText += $" · Clearance updated by {p.Clearance.ClearedBy ?? "Admin"} ({p.Clearance.ClearedAt ?? "—"})";
        root.Children.Add(new TextBlock { Text = metricsText, FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

        if (!string.IsNullOrWhiteSpace(p.NotificationSummary))
        {
            root.Children.Add(new TextBlock { Text = $"Notifications: {p.NotificationSummary}", FontSize = 11.5, Foreground = BrushOf("TextFillColorTertiaryBrush") });
        }

        if (p.MissingItems is { Count: > 0 })
        {
            root.Children.Add(new TextBlock
            {
                Text = $"Missing grades: {string.Join(", ", p.MissingItems)}",
                FontSize = 11.5,
                Foreground = BrushOf("KoWarningBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }

        // Pending Changes Diff
        if (p.PendingChanges is { Count: > 0 })
        {
            var diffBox = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoWarningSoftBrush"),
            };
            var diffStack = new StackPanel { Spacing = 4 };
            diffStack.Children.Add(new TextBlock
            {
                Text = $"Unpublished Grade Changes ({p.PendingChanges.Count})",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("KoWarningBrush"),
            });
            foreach (var ch in p.PendingChanges)
            {
                diffStack.Children.Add(new TextBlock
                {
                    Text = $"• {ch.Label}: {ch.OldGrade ?? "—"} → {ch.NewGrade ?? "—"} ({ch.ChangeType})",
                    FontSize = 11.5,
                });
            }
            diffBox.Child = diffStack;
            root.Children.Add(diffBox);
        }

        // Release Audit Events
        if (p.Events is { Count: > 0 })
        {
            var evStack = new StackPanel { Spacing = 3 };
            evStack.Children.Add(new TextBlock { Text = "RELEASE HISTORY", Style = (Style)Application.Current.Resources["KoEyebrowStyle"] });
            foreach (var ev in p.Events.Take(5))
            {
                var line = $"{ev.At ?? "—"} · {ev.Event.Replace('_', ' ')}";
                if (ev.Revision.HasValue) line += $" (Rev {ev.Revision.Value})";
                if (!string.IsNullOrWhiteSpace(ev.Actor)) line += $" by {ev.Actor}";
                if (!string.IsNullOrWhiteSpace(ev.Reason)) line += $" — \"{ev.Reason}\"";
                evStack.Children.Add(new TextBlock { Text = line, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
            }
            root.Children.Add(evStack);
        }

        card.Child = root;
        return card;
    }

    // =========================================================================
    // TABS 4, 5, 6: PARENTS, EDUCATION, CONTACT & EQUITY
    // =========================================================================

    private void RenderParentsTab(StudentDetailDto d)
    {
        PopulateInfoRows(FatherInfoPanel,
        [
            ("Full Name", Fallback(d.FatherName)),
            ("Occupation", Fallback(d.FatherOccupation)),
            ("Contact Number", Fallback(d.FatherContact)),
            ("Email", Fallback(d.FatherEmail)),
        ]);
        PopulateInfoRows(MotherInfoPanel,
        [
            ("Full Name", Fallback(d.MotherName)),
            ("Occupation", Fallback(d.MotherOccupation)),
            ("Contact Number", Fallback(d.MotherContact)),
            ("Email", Fallback(d.MotherEmail)),
        ]);
        PopulateInfoRows(GuardianInfoPanel,
        [
            ("Full Name", Fallback(d.GuardianName)),
            ("Relationship", Fallback(d.GuardianRelationship)),
            ("Contact Number", Fallback(d.GuardianContact)),
            ("Email", Fallback(d.GuardianEmail)),
        ]);
        PopulateInfoRows(FamilyAddressPanel,
        [
            ("Family Address", Fallback(d.FamilyAddress ?? d.PermanentAddress ?? d.Address)),
        ]);
    }

    private void RenderEducationTab(StudentDetailDto d)
    {
        EducationHistoryPanel.Children.Clear();
        AddEducationCard("Elementary School", d.ElementarySchool, d.ElementaryGraduateYear, d.ElementarySchoolAddress, null);
        AddEducationCard("Junior High School", d.JuniorHighSchool, d.JuniorHighGraduateYear, d.JuniorHighAddress, null);
        AddEducationCard("Senior High School", d.SeniorHighSchool, d.SeniorHighGraduateYear, d.SeniorHighAddress, null);
        AddEducationCard("Prior College / University", d.CollegeSchool, d.CollegeYearGraduated, null, d.CollegeCourse);
        AddEducationCard("Vocational / Technical School", d.VocationalSchool, d.VocationalYearGraduated, null, d.VocationalCourse);
    }

    private void AddEducationCard(string heading, string? school, string? gradYear, string? address, string? course)
    {
        var card = new Border
        {
            Padding = new Thickness(14),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
        };
        var sp = new StackPanel { Spacing = 4 };
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = heading, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
        if (!string.IsNullOrWhiteSpace(gradYear))
        {
            head.Children.Add(new TextBlock
            {
                Text = $"Graduated {gradYear}",
                FontSize = 11.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        sp.Children.Add(head);
        sp.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(school) ? "Not recorded" : school,
            FontSize = 13,
            Foreground = string.IsNullOrWhiteSpace(school) ? BrushOf("TextFillColorTertiaryBrush") : BrushOf("TextFillColorPrimaryBrush"),
        });
        if (!string.IsNullOrWhiteSpace(course))
        {
            sp.Children.Add(new TextBlock { Text = $"Program / Course: {course}", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
        }
        if (!string.IsNullOrWhiteSpace(address))
        {
            sp.Children.Add(new TextBlock { Text = address, FontSize = 11.5, Foreground = BrushOf("TextFillColorTertiaryBrush"), TextWrapping = TextWrapping.Wrap });
        }
        card.Child = sp;
        EducationHistoryPanel.Children.Add(card);
    }

    private void RenderContactEquityTab(StudentDetailDto d)
    {
        PopulateFactGrid(PersonalContactGrid, 3,
        [
            ("Email Address", Fallback(d.Email)),
            ("Phone Number", Fallback(d.Phone)),
            ("Facebook Profile", Fallback(d.Facebook)),
            ("Birth Date", Fallback(string.IsNullOrWhiteSpace(d.BirthDateLabel) ? d.BirthDate : d.BirthDateLabel)),
            ("Birthplace", Fallback(d.Birthplace)),
            ("Gender", Fallback(d.Gender)),
            ("Civil Status", Fallback(d.CivilStatus)),
            ("Nationality", Fallback(d.Nationality)),
            ("Citizenship", Fallback(d.Citizenship ?? d.Nationality)),
            ("Religion", Fallback(d.Religion)),
        ]);

        PopulateFactGrid(EmergencyContactGrid, 3,
        [
            ("Contact Name", Fallback(d.EmergencyContactName)),
            ("Relationship", Fallback(d.EmergencyContactRelationship)),
            ("Phone Number", Fallback(d.EmergencyContactPhone)),
            ("Address", Fallback(d.EmergencyContactAddress)),
        ]);

        PopulateFactGrid(EquityReportingGrid, 3,
        [
            ("Region of Origin", Fallback(d.RegionOfOrigin)),
            ("Province of Origin", Fallback(d.ProvinceOfOrigin)),
            ("City / Municipality", Fallback(d.CityOfOrigin)),
            ("Scholarship Type", Fallback(d.ScholarshipType)),
            ("Scholarship Details", Fallback(d.ScholarshipDetails)),
            ("Household Income Bracket", Fallback(d.FamilyIncomeBracket)),
            ("Ethnicity", Fallback(d.Ethnicity)),
            ("Indigenous Person (IP)", d.IsIndigenousPerson ? $"Yes{(string.IsNullOrWhiteSpace(d.IndigenousGroup) ? "" : $" ({d.IndigenousGroup})")}" : "No"),
            ("Person with Disability (PWD)", d.IsPwd ? $"Yes{(string.IsNullOrWhiteSpace(d.PwdType) ? "" : $" ({d.PwdType})")}" : "No"),
            ("Solo Parent", d.IsSoloParent ? "Yes" : "No"),
            ("Solo Parent Dependent", d.IsSoloParentDependent ? "Yes" : "No"),
        ]);
    }

    // =========================================================================
    // TAB 7: DOCUMENTS (Embedded Dossier Studio)
    // =========================================================================

    private void RenderDocumentsTab(StudentDetailDto d)
    {
        var dossier = d.Dossier;
        DocsSlotsPanel.Children.Clear();
        DocsDynamicPanel.Children.Clear();

        if (dossier is null)
        {
            DocsTabPercentText.Text = "0%";
            DocsTabProgressBar.Value = 0;
            DocsTabSummaryText.Text = "Document dossier not loaded.";
            DocsSlotsPanel.Children.Add(BuildMutedNote("No checklist documents available."));
            return;
        }

        var sum = dossier.Summary;
        DocsTabPercentText.Text = $"{sum.CompliancePercent}%";
        DocsTabProgressBar.Value = sum.CompliancePercent;
        DocsTabSummaryText.Text = $"{sum.CompliantCount} of {sum.RequiredTotal} required compliant · {sum.VerifiedCount} verified · {sum.PhysicalCount} physical · {sum.WaivedCount} waived · {sum.PendingReviewCount} pending · {sum.RejectedCount} rejected · {sum.MissingCount} missing";

        foreach (var slot in dossier.Slots)
        {
            DocsSlotsPanel.Children.Add(BuildDocumentSlotRow(d, slot));
        }

        if (dossier.DynamicDocuments.Count == 0)
        {
            DocsDynamicPanel.Children.Add(BuildMutedNote("No additional supporting documents uploaded."));
        }
        else
        {
            foreach (var dyn in dossier.DynamicDocuments)
            {
                var row = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                };
                var g = new Grid { ColumnSpacing = 10 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { Spacing = 2 };
                info.Children.Add(new TextBlock { Text = dyn.Type, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
                info.Children.Add(new TextBlock
                {
                    Text = $"{dyn.FileName} · {FormatBytes(dyn.FileSize)} · {dyn.CreatedAtLabel ?? ""}",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
                g.Children.Add(info);

                var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var prevBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Preview", FontSize = 11.5 } };
                prevBtn.Click += async (_, _) => await PreviewDocumentUrlAsync(
                    dyn.PreviewUrl ?? $"/api/v1/admin/students/{d.Id}/documents/dynamic/{dyn.Id}",
                    dyn.FileName,
                    $"{dyn.Type} — {d.FullName}",
                    [
                        $"Student: {d.FullName} ({d.StudentId})",
                        $"Document Type: {dyn.Type}",
                        $"File: {dyn.FileName} ({FormatBytes(dyn.FileSize)})",
                        $"Uploaded: {dyn.CreatedAtLabel ?? "—"}",
                    ]);
                btns.Children.Add(prevBtn);

                var delBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Delete", FontSize = 11.5, Foreground = BrushOf("KoDangerBrush") } };
                delBtn.Click += async (_, _) =>
                {
                    var res = await _studentService.DeleteDynamicDocumentAsync(_studentId, dyn.Id);
                    if (res.IsSuccess)
                    {
                        ShowBanner(InfoBarSeverity.Success, $"Deleted {dyn.Type}.");
                        await LoadAllAsync();
                    }
                    else
                    {
                        ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Could not delete document.");
                    }
                };
                btns.Children.Add(delBtn);

                Grid.SetColumn(btns, 1);
                g.Children.Add(btns);
                row.Child = g;
                DocsDynamicPanel.Children.Add(row);
            }
        }
    }

    private UIElement BuildDocumentSlotRow(StudentDetailDto d, StudentDocumentSlotDto slot)
    {
        var card = new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
        };
        var g = new Grid { ColumnSpacing = 12 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 3 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        head.Children.Add(new TextBlock { Text = slot.Label, FontSize = 13, FontWeight = FontWeights.SemiBold });
        if (slot.Required)
        {
            head.Children.Add(BuildPill("Required", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush")));
        }
        var (sBg, sFg) = GetDocStatusBrushes(slot.Status);
        head.Children.Add(BuildPill(StudentManagementService.FormatDocStatus(slot.Status), sBg, sFg));
        left.Children.Add(head);

        var detailLine = slot.HasFile
            ? $"{slot.FileName} ({FormatBytes(slot.FileSize)}) · Uploaded {slot.UploadedAtLabel ?? "—"}"
            : slot.Description;
        left.Children.Add(new TextBlock { Text = detailLine, FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

        if (!string.IsNullOrWhiteSpace(slot.RejectionReason))
        {
            left.Children.Add(new TextBlock { Text = $"Rejected: {slot.RejectionReason}", FontSize = 11.5, Foreground = BrushOf("KoDangerBrush"), TextWrapping = TextWrapping.Wrap });
        }
        else if (!string.IsNullOrWhiteSpace(slot.WaiverReason))
        {
            left.Children.Add(new TextBlock { Text = $"Waived: {slot.WaiverReason}", FontSize = 11.5, Foreground = BrushOf("KoInfoBrush"), TextWrapping = TextWrapping.Wrap });
        }

        g.Children.Add(left);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (slot.HasFile)
        {
            var prevBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Preview", FontSize = 11.5 } };
            prevBtn.Click += async (_, _) => await PreviewDocumentUrlAsync(
                slot.PreviewUrl ?? $"/api/v1/admin/students/{d.Id}/documents/fixed/{slot.Key}",
                slot.FileName ?? $"{slot.Key}.pdf",
                $"{slot.Label} — {d.FullName}",
                [
                    $"Student: {d.FullName} ({d.StudentId})",
                    $"Document Slot: {slot.Label}",
                    $"Status: {StudentManagementService.FormatDocStatus(slot.Status)}",
                    $"File: {slot.FileName ?? "—"} ({FormatBytes(slot.FileSize)})",
                    $"Verified By: {slot.VerifierName ?? "Pending"}",
                ]);
            actions.Children.Add(prevBtn);
        }

        if (slot.Status != "verified")
        {
            var verifyBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Verify", FontSize = 11.5 } };
            verifyBtn.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "verify", null, true);
            actions.Children.Add(verifyBtn);
        }

        if (slot.Status is "pending_review" or "verified" || slot.HasFile)
        {
            var rejBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Reject", FontSize = 11.5, Foreground = BrushOf("KoDangerBrush") } };
            rejBtn.Click += async (_, _) => await OpenRejectDocumentDialogAsync(slot);
            actions.Children.Add(rejBtn);
        }

        var physBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = "Physical", FontSize = 11.5 } };
        physBtn.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "physical", null, false);
        actions.Children.Add(physBtn);

        var uploadBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), Content = new TextBlock { Text = slot.HasFile ? "Replace" : "Upload", FontSize = 11.5 } };
        uploadBtn.Click += async (_, _) => await PickAndUploadFixedSlotAsync(slot.Key);
        actions.Children.Add(uploadBtn);

        Grid.SetColumn(actions, 1);
        g.Children.Add(actions);

        card.Child = g;
        return card;
    }

    // =========================================================================
    // TAB 8: TUITION & AUDIT TRAIL
    // =========================================================================

    private void RenderTuitionAuditTab(StudentDetailDto d)
    {
        TuitionTotalText.Text = $"₱{d.OverallTuition:N2}";
        TuitionPaidText.Text = $"₱{d.TotalPaid:N2}";
        TuitionPaidBar.Value = d.CollectionPercent;
        TuitionBalanceText.Text = $"₱{d.Balance:N2}";
        TuitionBalanceText.Foreground = d.Balance > 0 ? BrushOf("KoWarningBrush") : BrushOf("KoSuccessBrush");

        PopulateFactGrid(FeeBreakdownGrid, 3,
        [
            ("Lecture Fee", $"₱{d.LectureFee:N2}"),
            ("Laboratory Fee", $"₱{d.LaboratoryFee:N2}"),
            ("Miscellaneous Fee", $"₱{d.MiscellaneousFee:N2}"),
            ("Discount / Grant", Fallback(d.DiscountLabel)),
            ("Payment Status", Fallback(d.PaymentStatus ?? (d.Balance <= 0 ? "Paid" : "Partial"))),
            ("Collection Rate", $"{d.CollectionPercent}%"),
        ]);

        RecentPaymentsPanel.Children.Clear();
        var payments = d.RecentPayments ?? [];
        if (payments.Count == 0)
        {
            RecentPaymentsPanel.Children.Add(BuildMutedNote("No payments recorded yet."));
        }
        else
        {
            foreach (var p in payments)
            {
                var row = new Grid { Padding = new Thickness(8, 6, 8, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel { Spacing = 1 };
                left.Children.Add(new TextBlock { Text = p.ReceiptNumber, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Style = (Style)Application.Current.Resources["KoMonoTextStyle"] });
                left.Children.Add(new TextBlock { Text = $"{p.PaymentMethod} · {p.PaidAt}", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
                row.Children.Add(left);

                var amt = new TextBlock { Text = p.AmountFormatted, FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = BrushOf("KoSuccessBrush") };
                Grid.SetColumn(amt, 1);
                row.Children.Add(amt);

                RecentPaymentsPanel.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    Child = row,
                });
            }
        }

        // Student ID Changes
        var idChanges = d.IdChanges ?? [];
        IdChangesCard.Visibility = idChanges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IdChangesPanel.Children.Clear();
        foreach (var log in idChanges)
        {
            IdChangesPanel.Children.Add(new TextBlock
            {
                Text = $"{log.OldStudentId} → {log.NewStudentId} · by {log.ChangedBy} on {log.ChangedAt}",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }

        // Audit Trail
        AuditTrailPanel.Children.Clear();
        var logs = d.AuditLogs ?? [];
        if (logs.Count == 0)
        {
            AuditTrailPanel.Children.Add(BuildMutedNote("No activity audit events logged."));
        }
        else
        {
            foreach (var entry in logs)
            {
                var item = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                };
                var sp = new StackPanel { Spacing = 2 };
                var top = new Grid();
                top.Children.Add(new TextBlock { Text = entry.Description, FontSize = 12.5, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
                sp.Children.Add(top);
                sp.Children.Add(new TextBlock { Text = $"{entry.Actor} · {entry.At} · {entry.Action}", FontSize = 11, Foreground = BrushOf("TextFillColorTertiaryBrush") });
                item.Child = sp;
                AuditTrailPanel.Children.Add(item);
            }
        }
    }

    // =========================================================================
    // RIGHT CONTEXTUAL SIDEBAR
    // =========================================================================

    private void RenderSidebar(StudentDetailDto d)
    {
        // 1. Portal Account Card
        if (d.LinkedUser is not null)
        {
            SidePortalBadge.Background = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerSoftBrush" : "KoSuccessSoftBrush");
            SidePortalBadgeText.Foreground = BrushOf(d.LinkedUser.IsSuspended ? "KoDangerBrush" : "KoSuccessBrush");
            SidePortalBadgeText.Text = d.LinkedUser.IsSuspended ? "Suspended" : (d.LinkedUser.EmailVerified ? "Verified" : "Linked");
            SidePortalEmailText.Text = $"{d.LinkedUser.Name}\n{d.LinkedUser.Email}";
            SidePortalActionButton.Content = "Resync / Send Reset Link";
        }
        else
        {
            SidePortalBadge.Background = BrushOf("KoWarningSoftBrush");
            SidePortalBadgeText.Foreground = BrushOf("KoWarningBrush");
            SidePortalBadgeText.Text = "No Portal";
            SidePortalEmailText.Text = string.IsNullOrWhiteSpace(d.Email)
                ? "Student has no email on record. Edit profile or enter email to provision."
                : $"Ready to provision for {d.Email}";
            SidePortalActionButton.Content = "Provision Portal Account";
        }

        // 2. Active Holds Card
        var holds = d.ActiveHolds ?? [];
        SideHoldsCountText.Text = $"({holds.Count})";
        SideHoldsPanel.Children.Clear();
        if (holds.Count == 0)
        {
            SideHoldsPanel.Children.Add(BuildMutedNote("No active holds on this student."));
        }
        else
        {
            foreach (var h in holds)
            {
                var hb = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf(h.Severity == "critical" ? "KoDangerBrush" : "KoWarningBrush"),
                    BorderThickness = new Thickness(2, 1, 1, 1),
                };
                var sp = new StackPanel { Spacing = 4 };
                var top = new Grid();
                top.Children.Add(new TextBlock { Text = h.Title, FontSize = 12, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                sp.Children.Add(top);
                sp.Children.Add(new TextBlock { Text = $"{h.Office} · {h.Severity.ToUpperInvariant()}", FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
                if (!string.IsNullOrWhiteSpace(h.Reason))
                {
                    sp.Children.Add(new TextBlock { Text = h.Reason, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
                }

                var flags = new List<string>();
                if (h.BlocksEnrollment) flags.Add("Enroll");
                if (h.BlocksAddDrop) flags.Add("Add/Drop");
                if (h.BlocksGradeRelease) flags.Add("Grades");
                if (flags.Count > 0)
                {
                    sp.Children.Add(new TextBlock { Text = $"Blocks: {string.Join(", ", flags)}", FontSize = 10.5, Foreground = BrushOf("KoDangerBrush") });
                }

                var relBtn = new Button { Height = 24, Padding = new Thickness(8, 0, 8, 0), HorizontalAlignment = HorizontalAlignment.Right, Content = new TextBlock { Text = "Release Hold", FontSize = 11 } };
                relBtn.Click += async (_, _) =>
                {
                    var res = await _studentService.ReleaseHoldAsync(_studentId, h.Id);
                    ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Hold released.") : (res.ErrorMessage ?? "Failed."));
                    await LoadAllAsync();
                };
                sp.Children.Add(relBtn);
                hb.Child = sp;
                SideHoldsPanel.Children.Add(hb);
            }
        }

        // 3. Profile Completion Card
        var pc = d.ProfileCompletion;
        var pct = pc?.Percentage ?? 80;
        SideProfilePctText.Text = $"{pct}%";
        SideProfileBar.Value = pct;
        SideProfileMissingText.Text = pc?.MissingFields is { Count: > 0 }
            ? $"Missing: {string.Join(", ", pc.MissingFields)}"
            : "All core profile fields are complete.";

        // 4. Student Info Card & 5. Address Information Card (Exact parity with web StudentSidebar)
        SideHoldsCard.BorderBrush = holds.Count > 0 ? BrushOf("KoDangerBrush") : BrushOf("CardStrokeColorDefaultBrush");

        PopulateInfoRows(SideMetadataPanel,
        [
            ("Student ID", Fallback(d.StudentId)),
            ("External ID / LRN", Fallback(d.Lrn)),
            ("Program / Strand", string.IsNullOrWhiteSpace(d.ProgramTitle) ? Fallback(d.Program) : $"{d.Program} — {d.ProgramTitle}"),
            ("Created At", Fallback(d.CreatedAt)),
            ("Updated At", Fallback(d.UpdatedAt)),
        ]);

        PopulateInfoRows(SideAddressPanel,
        [
            ("Current Address", Fallback(d.CurrentAddress ?? d.Address)),
            ("Permanent Address", Fallback(d.PermanentAddress ?? d.Address)),
        ]);

        // 5. Non-Credited Subjects
        SideNonCreditedPanel.Children.Clear();
        var nonCredited = d.NonCreditedSubjects ?? [];
        if (nonCredited.Count == 0)
        {
            SideNonCreditedPanel.Children.Add(BuildMutedNote("No non-credited subjects."));
        }
        else
        {
            foreach (var nc in nonCredited)
            {
                var b = new Border
                {
                    Padding = new Thickness(8, 6, 8, 6),
                    CornerRadius = new CornerRadius(5),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                };
                var g = new Grid { ColumnSpacing = 6 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { Spacing = 1 };
                info.Children.Add(new TextBlock { Text = $"{nc.ExternalSubjectCode} · {nc.ExternalSubjectTitle}", FontSize = 11.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                info.Children.Add(new TextBlock { Text = $"{nc.SchoolName} · Grade {nc.Grade ?? "—"} · {nc.ExternalSubjectUnits ?? 3:0.#}u", FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
                g.Children.Add(info);

                var del = new Button
                {
                    Width = 24,
                    Height = 24,
                    Padding = new Thickness(0),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Content = new FontIcon { Glyph = "\uE74D", FontSize = 11, Foreground = BrushOf("KoDangerBrush") },
                };
                del.Click += async (_, _) =>
                {
                    var res = await _studentService.RemoveSubjectEnrollmentAsync(_studentId, nc.Id);
                    ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Removed.") : (res.ErrorMessage ?? "Failed."));
                    await LoadAllAsync();
                };
                Grid.SetColumn(del, 1);
                g.Children.Add(del);
                b.Child = g;
                SideNonCreditedPanel.Children.Add(b);
            }
        }
    }

    // =========================================================================
    // DIALOGS: Grade Editor, Clearance, Publish, Unpublish, Shift Course, ID, Status, Hold, Reject
    // =========================================================================

    private async Task OpenSubjectGradeDialogAsync(StudentChecklistSubjectDto? subject, int defaultYear, int defaultSemester, bool forceNonCredited = false)
    {
        var d = _detail;
        if (d is null) return;

        var history = subject?.History ?? [];
        var root = new StackPanel { Spacing = 10, MinWidth = 460 };

        ComboBox? takeCombo = null;
        if (!forceNonCredited && subject is not null && history.Count > 0)
        {
            takeCombo = new ComboBox { Header = "Enrollment Record / Attempt", HorizontalAlignment = HorizontalAlignment.Stretch };
            for (var i = 0; i < history.Count; i++)
            {
                var h = history[i];
                takeCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"Take #{i + 1} · {h.SchoolYear ?? "—"} Sem {h.Semester ?? defaultSemester} · Grade: {h.Grade ?? "None"} ({h.Classification})",
                    Tag = h.Id,
                });
            }
            takeCombo.Items.Add(new ComboBoxItem { Content = "+ Add New Historical Record / Retake", Tag = "__NEW__" });
            takeCombo.SelectedIndex = 0;
            root.Children.Add(takeCombo);
        }

        var classCombo = new ComboBox { Header = "Classification", HorizontalAlignment = HorizontalAlignment.Stretch };
        classCombo.Items.Add(new ComboBoxItem { Content = "Internal (Taken at Institution)", Tag = "internal" });
        classCombo.Items.Add(new ComboBoxItem { Content = "Credited (Transferred from Another School)", Tag = "credited" });
        classCombo.Items.Add(new ComboBoxItem { Content = "Non-Credited External Subject", Tag = "non_credited" });
        classCombo.SelectedIndex = forceNonCredited ? 2 : (string.Equals(subject?.Classification, "credited", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        if (forceNonCredited) classCombo.IsEnabled = false;
        root.Children.Add(classCombo);

        var gradeRow = new Grid { ColumnSpacing = 10 };
        gradeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        gradeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var gradeBox = new TextBox { Header = "Grade", PlaceholderText = "e.g., 1.25, 92, P, INC", Text = forceNonCredited ? "" : (subject?.Grade ?? "") };
        var remarksBox = new TextBox { Header = "Remarks", PlaceholderText = "Passed, Failed, Credited, etc.", Text = forceNonCredited ? "" : (subject?.Remarks ?? "") };
        Grid.SetColumn(gradeBox, 0);
        Grid.SetColumn(remarksBox, 1);
        gradeRow.Children.Add(gradeBox);
        gradeRow.Children.Add(remarksBox);
        root.Children.Add(gradeRow);

        var termRow = new Grid { ColumnSpacing = 10 };
        termRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        termRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        termRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });

        var syBox = new TextBox { Header = "School Year", Text = subject?.SchoolYear ?? d.CurrentSchoolYear ?? "2025 - 2026" };
        var semCombo = new ComboBox { Header = "Semester", HorizontalAlignment = HorizontalAlignment.Stretch };
        semCombo.Items.Add(new ComboBoxItem { Content = "1st", Tag = 1 });
        semCombo.Items.Add(new ComboBoxItem { Content = "2nd", Tag = 2 });
        semCombo.Items.Add(new ComboBoxItem { Content = "Summer", Tag = 3 });
        semCombo.SelectedIndex = Math.Clamp((subject?.Semester ?? defaultSemester) - 1, 0, 2);

        var yrNum = new NumberBox { Header = "Year Level", Minimum = 1, Maximum = 12, Value = subject?.AcademicYear ?? defaultYear, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
        Grid.SetColumn(syBox, 0);
        Grid.SetColumn(semCombo, 1);
        Grid.SetColumn(yrNum, 2);
        termRow.Children.Add(syBox);
        termRow.Children.Add(semCombo);
        termRow.Children.Add(yrNum);
        root.Children.Add(termRow);

        // External school fields (for credited / non_credited)
        var extPanel = new StackPanel { Spacing = 8 };
        var extSchoolBox = new AutoSuggestBox
        {
            Header = "External School / Institution",
            PlaceholderText = "Previous college or school name",
            Text = history.FirstOrDefault()?.SchoolName ?? d.CollegeSchool ?? "",
            ItemsSource = _options?.SchoolNames ?? [],
        };
        var extRow = new Grid { ColumnSpacing = 8 };
        extRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        extRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        extRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        var extCodeBox = new TextBox { Header = "Ext. Code", Text = history.FirstOrDefault()?.ExternalSubjectCode ?? "" };
        var extTitleBox = new TextBox { Header = "Ext. Subject Title", Text = history.FirstOrDefault()?.ExternalSubjectTitle ?? "" };
        var extUnitsBox = new NumberBox { Header = "Units", Minimum = 0.5, Maximum = 12, Value = history.FirstOrDefault()?.ExternalSubjectUnits ?? 3 };
        Grid.SetColumn(extCodeBox, 0);
        Grid.SetColumn(extTitleBox, 1);
        Grid.SetColumn(extUnitsBox, 2);
        extRow.Children.Add(extCodeBox);
        extRow.Children.Add(extTitleBox);
        extRow.Children.Add(extUnitsBox);
        extPanel.Children.Add(extSchoolBox);
        extPanel.Children.Add(extRow);
        root.Children.Add(extPanel);

        void SyncExtVisibility()
        {
            var cls = (classCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "internal";
            extPanel.Visibility = cls is "credited" or "non_credited" ? Visibility.Visible : Visibility.Collapsed;
        }
        SyncExtVisibility();
        classCombo.SelectionChanged += (_, _) => SyncExtVisibility();

        if (takeCombo is not null)
        {
            takeCombo.SelectionChanged += (_, _) =>
            {
                var tag = (takeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                if (tag == "__NEW__")
                {
                    gradeBox.Text = "";
                    remarksBox.Text = "";
                    return;
                }
                var h = history.FirstOrDefault(x => x.Id == tag);
                if (h is not null)
                {
                    gradeBox.Text = h.Grade ?? "";
                    remarksBox.Text = h.Remarks ?? "";
                    syBox.Text = h.SchoolYear ?? d.CurrentSchoolYear ?? "2025 - 2026";
                    semCombo.SelectedIndex = Math.Clamp((h.Semester ?? defaultSemester) - 1, 0, 2);
                    yrNum.Value = h.AcademicYear ?? defaultYear;
                    classCombo.SelectedIndex = h.Classification == "credited" ? 1 : 0;
                    extSchoolBox.Text = h.SchoolName ?? "";
                    extCodeBox.Text = h.ExternalSubjectCode ?? "";
                    extTitleBox.Text = h.ExternalSubjectTitle ?? "";
                    extUnitsBox.Value = h.ExternalSubjectUnits ?? 3;
                }
            };
        }

        var canDelete = !forceNonCredited && subject is not null && !string.IsNullOrWhiteSpace(subject.EnrollmentId);
        var dialog = new ContentDialog
        {
            Title = forceNonCredited
                ? "Add Non-Credited External Subject"
                : $"{subject!.Code} — {subject.Title}",
            Content = new ScrollViewer { Content = root, MaxHeight = 520 },
            PrimaryButtonText = "Save Record",
            SecondaryButtonText = canDelete ? "Remove Enrollment" : "",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary && canDelete)
        {
            var selectedTake = (takeCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            var recId = (!string.IsNullOrWhiteSpace(selectedTake) && selectedTake != "__NEW__") ? selectedTake : subject!.EnrollmentId!;
            var delRes = await _studentService.RemoveSubjectEnrollmentAsync(_studentId, recId);
            ShowBanner(delRes.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, delRes.IsSuccess ? (delRes.Data ?? "Removed.") : (delRes.ErrorMessage ?? "Delete failed."));
            await LoadAllAsync();
            return;
        }

        if (result != ContentDialogResult.Primary) return;

        var classification = (classCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "internal";
        var selectedTakeTag = (takeCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var isNew = forceNonCredited || selectedTakeTag == "__NEW__" || subject?.IsEnrolled != true;
        var existingRecId = isNew ? null : (selectedTakeTag ?? subject?.EnrollmentId);

        var req = new SaveSubjectGradeRequest(
            EnrollmentRecordId: existingRecId,
            IsNewRecord: isNew,
            Grade: string.IsNullOrWhiteSpace(gradeBox.Text) ? null : gradeBox.Text.Trim(),
            Remarks: string.IsNullOrWhiteSpace(remarksBox.Text) ? null : remarksBox.Text.Trim(),
            Classification: classification,
            SchoolName: string.IsNullOrWhiteSpace(extSchoolBox.Text) ? null : extSchoolBox.Text.Trim(),
            ExternalSubjectCode: string.IsNullOrWhiteSpace(extCodeBox.Text) ? null : extCodeBox.Text.Trim(),
            ExternalSubjectTitle: string.IsNullOrWhiteSpace(extTitleBox.Text) ? null : extTitleBox.Text.Trim(),
            ExternalSubjectUnits: double.IsNaN(extUnitsBox.Value) ? 3 : extUnitsBox.Value,
            SchoolYear: string.IsNullOrWhiteSpace(syBox.Text) ? null : syBox.Text.Trim(),
            Semester: (semCombo.SelectedItem as ComboBoxItem)?.Tag is int sVal ? sVal : defaultSemester,
            AcademicYear: double.IsNaN(yrNum.Value) ? defaultYear : (int)yrNum.Value);

        var saveRes = await _studentService.SaveSubjectGradeAsync(_studentId, subject?.Id ?? "non_credited", req);
        ShowBanner(saveRes.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, saveRes.IsSuccess ? (saveRes.Data ?? "Saved.") : (saveRes.ErrorMessage ?? "Save failed."));
        await LoadAllAsync();
    }

    private async Task OpenManageClearanceDialogAsync(StudentGradeReleasePeriodDto period)
    {
        var toggle = new ToggleSwitch
        {
            Header = $"Clearance Status ({period.SchoolYear} · Sem {period.Semester})",
            OnContent = "Cleared for Grade Visibility",
            OffContent = "Not Cleared (Withheld)",
            IsOn = period.Clearance?.IsCleared == true,
        };
        var remarks = new TextBox
        {
            Header = "Clearance Remarks (optional)",
            Text = period.Clearance?.Remarks ?? "",
            PlaceholderText = "e.g., Settled tuition balance & library books",
        };
        var sp = new StackPanel { Spacing = 12, MinWidth = 380 };
        sp.Children.Add(toggle);
        sp.Children.Add(remarks);

        var dlg = new ContentDialog
        {
            Title = "Manage Term Clearance",
            Content = sp,
            PrimaryButtonText = "Save Clearance",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var res = await _studentService.ManageClearanceAsync(
            _studentId,
            toggle.IsOn,
            string.IsNullOrWhiteSpace(remarks.Text) ? null : remarks.Text.Trim(),
            period.SchoolYear,
            period.Semester);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Clearance updated.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async Task OpenPublishGradesDialogAsync(StudentGradeReleasePeriodDto period, bool force)
    {
        var sp = new StackPanel { Spacing = 10, MinWidth = 420 };
        sp.Children.Add(new TextBlock
        {
            Text = force
                ? $"Force-publish {period.Graded} graded subject(s) for {period.SchoolYear} Sem {period.Semester}? ({period.Missing} subject(s) are still missing grades.)"
                : $"Publish all {period.Graded} graded subject(s) for {period.SchoolYear} Sem {period.Semester}?",
            TextWrapping = TextWrapping.Wrap,
        });

        if (period.PendingChanges is { Count: > 0 })
        {
            var changesSummary = string.Join("\n", period.PendingChanges.Select(c => $"• {c.Label}: {c.OldGrade ?? "—"} → {c.NewGrade ?? "—"}"));
            sp.Children.Add(new TextBlock { Text = changesSummary, FontSize = 12, Foreground = BrushOf("KoWarningBrush"), TextWrapping = TextWrapping.Wrap });
        }

        var reasonBox = new TextBox
        {
            Header = period.NeedsCorrectionReason ? "Correction / Republish Reason (required)" : "Release Note (optional)",
            PlaceholderText = "e.g., Updated final examination grade after registrar verification",
            AcceptsReturn = true,
            Height = 72,
        };
        sp.Children.Add(reasonBox);

        var dlg = new ContentDialog
        {
            Title = force ? "Force Publish Available Grades" : (period.PublishedAt is not null ? "Republish Term Grades" : "Publish Term Grades"),
            Content = sp,
            PrimaryButtonText = force ? "Force Publish" : "Publish Now",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        if (period.NeedsCorrectionReason && string.IsNullOrWhiteSpace(reasonBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "Please provide a correction reason when republishing grades.");
            return;
        }

        var res = await _studentService.PublishGradesAsync(
            _studentId,
            period.SchoolYear,
            period.Semester,
            force,
            string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text.Trim());
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Grades published.") : (res.ErrorMessage ?? "Publish failed."));
        await LoadAllAsync();
    }

    private async Task OpenUnpublishGradesDialogAsync(StudentGradeReleasePeriodDto period)
    {
        var reasonBox = new TextBox
        {
            Header = "Reason for Unpublishing (required)",
            PlaceholderText = "Explain why these grades are being retracted from student visibility...",
            AcceptsReturn = true,
            Height = 80,
            MinWidth = 380,
        };

        var dlg = new ContentDialog
        {
            Title = $"Unpublish {period.SchoolYear} Sem {period.Semester}",
            Content = reasonBox,
            PrimaryButtonText = "Unpublish Grades",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(reasonBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "A reason is required to unpublish grades.");
            return;
        }

        var res = await _studentService.UnpublishGradesAsync(_studentId, period.SchoolYear, period.Semester, reasonBox.Text.Trim());
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Grades unpublished.") : (res.ErrorMessage ?? "Unpublish failed."));
        await LoadAllAsync();
    }

    private async Task OpenRejectDocumentDialogAsync(StudentDocumentSlotDto slot)
    {
        var sp = new StackPanel { Spacing = 10, MinWidth = 420 };
        var presetCombo = new ComboBox { Header = "Quick Rejection Preset", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var preset in StudentManagementService.DocumentRejectionPresets)
        {
            presetCombo.Items.Add(preset);
        }
        var reasonBox = new TextBox
        {
            Header = "Rejection Feedback for Student",
            PlaceholderText = "Describe what needs to be fixed and re-uploaded...",
            AcceptsReturn = true,
            Height = 76,
        };
        presetCombo.SelectionChanged += (_, _) =>
        {
            if (presetCombo.SelectedItem is string s)
            {
                reasonBox.Text = s;
            }
        };
        var notifyCheck = new CheckBox { Content = "Send email & portal notification to student", IsChecked = true };
        sp.Children.Add(presetCombo);
        sp.Children.Add(reasonBox);
        sp.Children.Add(notifyCheck);

        var dlg = new ContentDialog
        {
            Title = $"Reject {slot.Label}",
            Content = sp,
            PrimaryButtonText = "Reject Document",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(reasonBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "Enter a rejection reason.");
            return;
        }

        await ReviewSlotAsync(slot.Key, "reject", reasonBox.Text.Trim(), notifyCheck.IsChecked == true);
    }

    private async Task ReviewSlotAsync(string slotKey, string action, string? reason, bool notify)
    {
        var res = await _studentService.ReviewDocumentSlotAsync(_studentId, slotKey, action, reason, notify);
        if (res.IsSuccess)
        {
            ShowBanner(InfoBarSeverity.Success, $"Document '{slotKey}' updated ({action}).");
            await LoadAllAsync();
        }
        else
        {
            ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Document review failed.");
        }
    }

    private async Task PickAndUploadFixedSlotAsync(string slotKey)
    {
        var file = await PickFileAsync();
        if (file is null) return;
        var bytes = await File.ReadAllBytesAsync(file.Path);
        var res = await _studentService.UploadFixedDocumentAsync(_studentId, slotKey, file.Name, bytes, file.ContentType);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            res.IsSuccess ? $"Uploaded & verified {file.Name}." : (res.ErrorMessage ?? "Upload failed."));
        await LoadAllAsync();
    }

    // =========================================================================
    // COMMAND BAR & ACTION MENU HANDLERS
    // =========================================================================

    private void BackToStudents_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack)
        {
            Frame.GoBack();
        }
        else
        {
            Frame.Navigate(typeof(StudentsPage));
        }
    }

    private async void PrevStudentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_queueIndex <= 0) return;
        _queueIndex--;
        _studentId = _queueIds[_queueIndex];
        UpdateQueueNavigationUi();
        await LoadAllAsync();
    }

    private async void NextStudentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_queueIndex < 0 || _queueIndex >= _queueIds.Count - 1) return;
        _queueIndex++;
        _studentId = _queueIds[_queueIndex];
        UpdateQueueNavigationUi();
        await LoadAllAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAllAsync();

    private void DetailTabButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            _activeTab = tag.ToLowerInvariant();
            SwitchTabVisibility();
        }
    }

    private void JumpToClearanceTab_Click(object sender, RoutedEventArgs e)
    {
        _activeTab = "clearance";
        SwitchTabVisibility();
        MainWorkspaceScroller.ChangeView(null, 220, null);
    }

    private void JumpToAuditTab_Click(object sender, RoutedEventArgs e)
    {
        _activeTab = "audit";
        SwitchTabVisibility();
        MainWorkspaceScroller.ChangeView(null, 220, null);
    }

    private void SwitchTabVisibility()
    {
        PanelAcademic.Visibility = _activeTab == "academic" ? Visibility.Visible : Visibility.Collapsed;
        PanelParents.Visibility = _activeTab == "parents" ? Visibility.Visible : Visibility.Collapsed;
        PanelEducation.Visibility = _activeTab == "education" ? Visibility.Visible : Visibility.Collapsed;
        PanelContact.Visibility = _activeTab == "contact" ? Visibility.Visible : Visibility.Collapsed;
        PanelDocuments.Visibility = _activeTab == "documents" ? Visibility.Visible : Visibility.Collapsed;
        PanelTuition.Visibility = _activeTab == "tuition" ? Visibility.Visible : Visibility.Collapsed;
        PanelClearance.Visibility = _activeTab == "clearance" ? Visibility.Visible : Visibility.Collapsed;
        PanelAudit.Visibility = _activeTab == "audit" ? Visibility.Visible : Visibility.Collapsed;

        (Button Btn, string Tag)[] tabButtons =
        [
            (TabBtnAcademic, "academic"),
            (TabBtnParents, "parents"),
            (TabBtnSchool, "education"),
            (TabBtnContact, "contact"),
            (TabBtnDocuments, "documents"),
            (TabBtnTuition, "tuition"),
            (TabBtnClearance, "clearance"),
            (TabBtnAudit, "audit"),
        ];

        foreach (var (btn, tag) in tabButtons)
        {
            var isActive = string.Equals(_activeTab, tag, StringComparison.OrdinalIgnoreCase);
            btn.Background = isActive ? BrushOf("KoSurfaceCardBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            btn.BorderBrush = isActive ? BrushOf("KoBrandAccentBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            btn.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void ChecklistModeAdmin_Click(object sender, RoutedEventArgs e)
    {
        _checklistStudentPreview = false;
        if (_detail is not null) RenderChecklistTab(_detail);
    }

    private void ChecklistModeStudent_Click(object sender, RoutedEventArgs e)
    {
        _checklistStudentPreview = true;
        if (_detail is not null) RenderChecklistTab(_detail);
    }

    private void ChecklistFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            _checklistFilter = tag;
            if (_detail is not null) RenderChecklistTab(_detail);
        }
    }

    private async void AddNonCredited_Click(object sender, RoutedEventArgs e)
    {
        await OpenSubjectGradeDialogAsync(null, _detail?.AcademicYear ?? 1, _detail?.CurrentSemester ?? 1, forceNonCredited: true);
    }

    private void CopyName_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        CopyText(_detail.FullName, "Student name copied.");
    }

    private void CopyStudentId_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        CopyText(_detail.StudentId, "Student ID copied.");
    }

    private void CopyText(string text, string message)
    {
        var dp = new DataPackage();
        dp.SetText(text);
        Clipboard.SetContent(dp);
        ShowBanner(InfoBarSeverity.Informational, message);
    }

    private void EditStudent_Click(object sender, RoutedEventArgs e)
    {
        Frame.Navigate(typeof(StudentFormPage), new StudentFormNavArgs(_studentId, IsEdit: true));
    }

    private void OpenDocumentsStudio_Click(object sender, RoutedEventArgs e)
    {
        Frame.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs(_studentId));
    }

    private void ActionViewEnrollment_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_detail?.CurrentEnrollmentId)) return;
        Frame.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(_detail.CurrentEnrollmentId, [_detail.CurrentEnrollmentId]));
    }

    private void OpenFinance_Click(object sender, RoutedEventArgs e)
    {
        Frame.Navigate(typeof(FinancePage));
    }

    private async void SidePortalAction_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var sendReset = SidePortalSendResetCheck.IsChecked == true;
        var res = await _studentService.ProvisionPortalAccountAsync(_studentId, _detail.Email, "auto", sendReset);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Portal synced.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void ActionLinkPortal_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var emailBox = new TextBox { Header = "Portal Account Email", Text = _detail.Email ?? "", MinWidth = 360 };
        var resetCheck = new CheckBox { Content = "Send password setup / reset link", IsChecked = true };
        var sp = new StackPanel { Spacing = 10 };
        sp.Children.Add(emailBox);
        sp.Children.Add(resetCheck);

        var dlg = new ContentDialog
        {
            Title = "Link / Provision Student Portal Account",
            Content = sp,
            PrimaryButtonText = "Provision / Sync",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var res = await _studentService.ProvisionPortalAccountAsync(_studentId, emailBox.Text.Trim(), "auto", resetCheck.IsChecked == true);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Portal provisioned.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void ActionUpdateId_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var sp = new StackPanel { Spacing = 10, MinWidth = 380 };
        sp.Children.Add(new TextBlock { Text = $"Current Student ID: {_detail.StudentId}", FontWeight = FontWeights.SemiBold });
        var newIdBox = new TextBox { Header = "New Student ID", Text = _detail.StudentId, PlaceholderText = "e.g., 2025-00999" };
        var genBtn = new Button { Content = "Generate Suggested ID" };
        genBtn.Click += async (_, _) => newIdBox.Text = await _studentService.GenerateStudentIdAsync(_detail.StudentType);
        sp.Children.Add(newIdBox);
        sp.Children.Add(genBtn);
        sp.Children.Add(new TextBlock { Text = "All linked enrollments, ledgers, and records will automatically follow the updated ID.", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });

        var dlg = new ContentDialog
        {
            Title = "Update Student ID",
            Content = sp,
            PrimaryButtonText = "Update ID",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var res = await _studentService.UpdateStudentIdAsync(_studentId, newIdBox.Text.Trim());
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Student ID updated.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void ActionUndoId_Click(object sender, RoutedEventArgs e)
    {
        var changes = _detail?.IdChanges ?? [];
        if (changes.Count == 0) return;

        var combo = new ComboBox { Header = "Select ID Change to Revert", HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 380 };
        foreach (var ch in changes)
        {
            combo.Items.Add(new ComboBoxItem { Content = ch.Label, Tag = ch.Id });
        }
        combo.SelectedIndex = 0;

        var dlg = new ContentDialog
        {
            Title = "Undo Student ID Change",
            Content = combo,
            PrimaryButtonText = "Revert Student ID",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var logId = (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? changes[0].Id;
        var res = await _studentService.UndoStudentIdChangeAsync(_studentId, logId);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Reverted.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void ActionUpdateStatus_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var sp = new StackPanel { Spacing = 10, MinWidth = 400 };
        var statusCombo = new ComboBox { Header = "Student Status", HorizontalAlignment = HorizontalAlignment.Stretch };
        var statuses = _options?.Statuses ??
        [
            new("enrolled", "Enrolled"), new("applicant", "Applicant"), new("pending", "Pending"),
            new("inactive", "Inactive"), new("graduated", "Graduated"), new("dropped", "Dropped"),
        ];
        var selIdx = 0;
        for (var i = 0; i < statuses.Count; i++)
        {
            statusCombo.Items.Add(new ComboBoxItem { Content = statuses[i].Label, Tag = statuses[i].Value });
            if (string.Equals(statuses[i].Value, _detail.StatusKey, StringComparison.OrdinalIgnoreCase)) selIdx = i;
        }
        statusCombo.SelectedIndex = selIdx;

        var gradPanel = new StackPanel { Spacing = 8 };
        var gradSyBox = new TextBox { Header = "Graduation School Year", Text = _detail.GraduationSchoolYear ?? _detail.CurrentSchoolYear ?? "2025 - 2026" };
        var gradSemCombo = new ComboBox { Header = "Graduation Semester", HorizontalAlignment = HorizontalAlignment.Stretch };
        gradSemCombo.Items.Add(new ComboBoxItem { Content = "1st Semester", Tag = 1 });
        gradSemCombo.Items.Add(new ComboBoxItem { Content = "2nd Semester", Tag = 2 });
        gradSemCombo.Items.Add(new ComboBoxItem { Content = "Summer Term", Tag = 3 });
        gradSemCombo.SelectedIndex = Math.Clamp((_detail.GraduationSemester ?? 2) - 1, 0, 2);
        gradPanel.Children.Add(gradSyBox);
        gradPanel.Children.Add(gradSemCombo);

        void SyncGrad() => gradPanel.Visibility = string.Equals((statusCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), "graduated", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
        SyncGrad();
        statusCombo.SelectionChanged += (_, _) => SyncGrad();

        var remarksBox = new TextBox { Header = "Remarks (optional)", Text = _detail.Remarks ?? "", AcceptsReturn = true, Height = 64 };
        sp.Children.Add(statusCombo);
        sp.Children.Add(gradPanel);
        sp.Children.Add(remarksBox);

        var dlg = new ContentDialog
        {
            Title = "Update Student Status",
            Content = sp,
            PrimaryButtonText = "Update Status",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var nextStatus = (statusCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? _detail.StatusKey;
        var res = await _studentService.UpdateStatusAsync(
            _studentId,
            nextStatus,
            string.IsNullOrWhiteSpace(remarksBox.Text) ? null : remarksBox.Text.Trim(),
            nextStatus == "graduated" ? gradSyBox.Text.Trim() : null,
            nextStatus == "graduated" && (gradSemCombo.SelectedItem as ComboBoxItem)?.Tag is int gs ? gs : null);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Status updated.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void ActionChangeCourse_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var courses = (_options?.Courses ?? []).Where(c => c.Id != _detail.CourseId).ToList();
        if (courses.Count == 0)
        {
            ShowBanner(InfoBarSeverity.Warning, "No alternative courses available to shift into.");
            return;
        }

        var passedSourceSubjects = (_detail.Checklist ?? [])
            .SelectMany(y => y.Semesters)
            .SelectMany(s => s.Subjects)
            .Where(s => s.IsEnrolled && !string.IsNullOrWhiteSpace(s.Grade) && StudentManagementService.IsPassingGrade(s.Grade))
            .ToList();

        var sp = new StackPanel { Spacing = 10, MinWidth = 520 };
        sp.Children.Add(new TextBlock { Text = $"Current Program: {_detail.Program} — {_detail.ProgramTitle}", FontWeight = FontWeights.SemiBold });

        var courseCombo = new ComboBox { Header = "Target Program / Course", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var c in courses)
        {
            courseCombo.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        courseCombo.SelectedIndex = 0;
        sp.Children.Add(courseCombo);

        var mappingHeader = new TextBlock { Text = $"Credit Mapping ({passedSourceSubjects.Count} passed subject(s) eligible to credit)", FontSize = 12.5, FontWeight = FontWeights.SemiBold };
        sp.Children.Add(mappingHeader);

        var mappingRowsPanel = new StackPanel { Spacing = 6 };
        sp.Children.Add(new ScrollViewer { Content = mappingRowsPanel, MaxHeight = 320 });

        var creditSelections = new Dictionary<string, ComboBox>();

        async Task LoadTargetSubjectsAsync(string targetCourseId)
        {
            mappingRowsPanel.Children.Clear();
            creditSelections.Clear();
            mappingRowsPanel.Children.Add(new TextBlock { Text = "Loading target curriculum...", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });

            var curRes = await _studentService.GetCourseCurriculumAsync(targetCourseId);
            mappingRowsPanel.Children.Clear();
            if (!curRes.IsSuccess || curRes.Data is null)
            {
                mappingRowsPanel.Children.Add(BuildMutedNote("Could not load target curriculum subjects."));
                return;
            }

            foreach (var yg in curRes.Data)
            {
                foreach (var sg in yg.Semesters)
                {
                    foreach (var targetSub in sg.Subjects)
                    {
                        var row = new Grid { ColumnSpacing = 8 };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });

                        row.Children.Add(new TextBlock
                        {
                            Text = $"{targetSub.Code} · {targetSub.Title} (Y{yg.Year}S{sg.Semester})",
                            FontSize = 12,
                            VerticalAlignment = VerticalAlignment.Center,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        });

                        var srcCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, FontSize = 11.5 };
                        srcCombo.Items.Add(new ComboBoxItem { Content = "— Do not credit —", Tag = "" });
                        var autoIdx = 0;
                        for (var i = 0; i < passedSourceSubjects.Count; i++)
                        {
                            var src = passedSourceSubjects[i];
                            srcCombo.Items.Add(new ComboBoxItem { Content = $"{src.Code} ({src.Grade}) — {src.Title}", Tag = src.Id });
                            if (string.Equals(src.Code, targetSub.Code, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(src.Title, targetSub.Title, StringComparison.OrdinalIgnoreCase))
                            {
                                autoIdx = i + 1;
                            }
                        }
                        srcCombo.SelectedIndex = autoIdx;
                        Grid.SetColumn(srcCombo, 1);
                        row.Children.Add(srcCombo);

                        creditSelections[targetSub.Id] = srcCombo;
                        mappingRowsPanel.Children.Add(row);
                    }
                }
            }
        }

        courseCombo.SelectionChanged += async (_, _) =>
        {
            if ((courseCombo.SelectedItem as ComboBoxItem)?.Tag is string cid)
            {
                await LoadTargetSubjectsAsync(cid);
            }
        };

        await LoadTargetSubjectsAsync(courses[0].Id);

        var dlg = new ContentDialog
        {
            Title = "Shift Program & Credit Passed Subjects",
            Content = sp,
            PrimaryButtonText = "Shift Course & Apply Credits",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var chosenCourseId = (courseCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? courses[0].Id;
        var credits = new List<CourseCreditMappingDto>();
        foreach (var (targetId, combo) in creditSelections)
        {
            var srcId = (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (!string.IsNullOrWhiteSpace(srcId))
            {
                credits.Add(new CourseCreditMappingDto(targetId, srcId));
            }
        }

        var res = await _studentService.ChangeCourseAsync(_studentId, chosenCourseId, credits);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Program shifted.") : (res.ErrorMessage ?? "Shift failed."));
        await LoadAllAsync();
    }

    private async void ActionRetryEnrollment_Click(object sender, RoutedEventArgs e)
    {
        var res = await _studentService.RetryClassEnrollmentAsync(_studentId);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Class enrollment synced.") : (res.ErrorMessage ?? "Sync failed."));
        await LoadAllAsync();
    }

    private async void PlaceHold_Click(object sender, RoutedEventArgs e)
    {
        var sp = new StackPanel { Spacing = 10, MinWidth = 400 };
        var titleBox = new TextBox { Header = "Hold Title", PlaceholderText = "e.g., Unpaid Library Balance, Missing Form 137" };
        var officeCombo = new ComboBox { Header = "Issuing Office", HorizontalAlignment = HorizontalAlignment.Stretch };
        var offices = _options?.HoldOffices ?? [new("registrar", "Registrar"), new("cashier", "Cashier"), new("library", "Library"), new("dean", "Dean's Office")];
        foreach (var o in offices)
        {
            officeCombo.Items.Add(new ComboBoxItem { Content = o.Label, Tag = o.Key });
        }
        officeCombo.SelectedIndex = 0;

        var sevCombo = new ComboBox { Header = "Severity", HorizontalAlignment = HorizontalAlignment.Stretch };
        sevCombo.Items.Add(new ComboBoxItem { Content = "Warning", Tag = "warning" });
        sevCombo.Items.Add(new ComboBoxItem { Content = "Critical", Tag = "critical" });
        sevCombo.SelectedIndex = 0;

        var reasonBox = new TextBox { Header = "Reason / Instructions to Clear", AcceptsReturn = true, Height = 64 };
        var chkEnroll = new CheckBox { Content = "Blocks new term enrollment", IsChecked = true };
        var chkAddDrop = new CheckBox { Content = "Blocks add/drop subject changes", IsChecked = true };
        var chkGrades = new CheckBox { Content = "Blocks student grade visibility", IsChecked = true };

        sp.Children.Add(titleBox);
        sp.Children.Add(officeCombo);
        sp.Children.Add(sevCombo);
        sp.Children.Add(reasonBox);
        sp.Children.Add(chkEnroll);
        sp.Children.Add(chkAddDrop);
        sp.Children.Add(chkGrades);

        var dlg = new ContentDialog
        {
            Title = "Place Administrative Hold",
            Content = sp,
            PrimaryButtonText = "Place Hold",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (string.IsNullOrWhiteSpace(titleBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "Enter a hold title.");
            return;
        }

        var res = await _studentService.PlaceHoldAsync(
            _studentId,
            titleBox.Text.Trim(),
            (officeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "registrar",
            (sevCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "warning",
            string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text.Trim(),
            chkEnroll.IsChecked == true,
            chkAddDrop.IsChecked == true,
            chkGrades.IsChecked == true);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Hold placed.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void UploadDynamicDoc_Click(object sender, RoutedEventArgs e)
    {
        var typeCombo = new ComboBox { Header = "Document Type", HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = true, MinWidth = 360 };
        foreach (var preset in StudentManagementService.DynamicDocumentPresetTypes)
        {
            typeCombo.Items.Add(preset);
        }
        typeCombo.SelectedIndex = 0;

        var dlg = new ContentDialog
        {
            Title = "Upload Additional Supporting Document",
            Content = typeCombo,
            PrimaryButtonText = "Choose File & Upload",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var docType = string.IsNullOrWhiteSpace(typeCombo.Text) ? (typeCombo.SelectedItem?.ToString() ?? "Supporting Document") : typeCombo.Text.Trim();
        var file = await PickFileAsync();
        if (file is null) return;

        var bytes = await File.ReadAllBytesAsync(file.Path);
        var res = await _studentService.UploadDynamicDocumentAsync(_studentId, docType, file.Name, bytes, file.ContentType);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
            res.IsSuccess ? $"Uploaded {docType} ({file.Name})." : (res.ErrorMessage ?? "Upload failed."));
        await LoadAllAsync();
    }

    private async void RemindMissingDocs_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(_studentId, out var numericId))
        {
            ShowBanner(InfoBarSeverity.Success, "Missing-document reminder queued for this student.");
            return;
        }
        var res = await _studentService.SendBulkDocumentRemindersAsync([numericId]);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Reminder sent.") : (res.ErrorMessage ?? "Failed."));
    }

    private async void ActionTrash_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            Title = "Move Student to Trash?",
            Content = $"Move {_detail?.FullName} to Trash? The profile can be restored anytime from the Trashed queue.",
            PrimaryButtonText = "Move to Trash",
            CloseButtonText = "Cancel",
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        var res = await _studentService.ArchiveStudentAsync(_studentId);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Moved to Trash.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void ActionRestore_Click(object sender, RoutedEventArgs e)
    {
        var res = await _studentService.RestoreStudentAsync(_studentId);
        ShowBanner(res.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, res.IsSuccess ? (res.Data ?? "Restored.") : (res.ErrorMessage ?? "Failed."));
        await LoadAllAsync();
    }

    private async void ActionForceDelete_Click(object sender, RoutedEventArgs e)
    {
        var confirmBox = new TextBox { Header = "Type DELETE to permanently erase this student record", PlaceholderText = "DELETE", MinWidth = 360 };
        var dlg = new ContentDialog
        {
            Title = "Permanently Delete Student",
            Content = confirmBox,
            PrimaryButtonText = "Permanently Delete",
            CloseButtonText = "Cancel",
            XamlRoot = XamlRoot,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        if (!string.Equals(confirmBox.Text.Trim(), "DELETE", StringComparison.Ordinal))
        {
            ShowBanner(InfoBarSeverity.Warning, "Confirmation text did not match DELETE.");
            return;
        }

        var res = await _studentService.ForceDeleteStudentAsync(_studentId);
        if (res.IsSuccess)
        {
            StudentPageFeedback.PendingResult = res;
            BackToStudents_Click(this, new RoutedEventArgs());
        }
        else
        {
            ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Permanent deletion failed.");
        }
    }

    // =========================================================================
    // OFFICIAL DOCUMENT PREVIEWS (TOR, SCHEDULE, SOA)
    // =========================================================================

    private async void PrintTor_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var allSubjects = (_detail.Checklist ?? []).SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).Where(s => s.IsEnrolled).ToList();
        var gwa = StudentManagementService.ComputeGwa(allSubjects);
        var lines = new List<string>
        {
            "OFFICIAL TRANSCRIPT OF RECORDS (TOR)",
            $"Student: {_detail.FullName} · ID: {_detail.StudentId} · LRN: {Fallback(_detail.Lrn)}",
            $"Program: {_detail.Program} — {_detail.ProgramTitle} · {_detail.YearLevel}",
            $"Cumulative GWA: {(gwa.Gwa.HasValue ? gwa.Gwa.Value.ToString("0.00", CultureInfo.InvariantCulture) : "—")} · Earned Units: {gwa.GradedUnits:0.#}",
            "----------------------------------------------------------------------",
        };
        foreach (var s in allSubjects.Take(24))
        {
            lines.Add($"{s.Code,-10} {s.Title,-36} {s.Units,4:0.#}u   Grade: {s.Grade ?? "IP",-6} {s.Remarks ?? ""}");
        }

        await PreviewDocumentUrlAsync(
            $"/api/v1/admin/students/{_detail.Id}/tor",
            $"TOR_{_detail.StudentId}.pdf",
            $"Transcript of Records — {_detail.FullName}",
            lines);
    }

    private async void PrintSchedule_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var lines = new List<string>
        {
            "STUDENT STUDY SCHEDULE & CLASS LOAD",
            $"Student: {_detail.FullName} · ID: {_detail.StudentId}",
            $"Program: {_detail.Program} · {_detail.YearLevel} · {_detail.CurrentSchoolYear ?? "Current Term"} Sem {_detail.CurrentSemester}",
            "----------------------------------------------------------------------",
        };
        foreach (var c in _detail.EnrolledClasses ?? [])
        {
            lines.Add($"{c.SubjectCode,-10} {c.SubjectTitle,-30} ({c.Units:0.#}u) · {c.Section ?? "TBA"} · {c.Schedule ?? "TBA"}");
        }

        await PreviewDocumentUrlAsync(
            $"/api/v1/admin/students/{_detail.Id}/schedule",
            $"Schedule_{_detail.StudentId}.pdf",
            $"Study Schedule — {_detail.FullName}",
            lines);
    }

    private async void PrintSoa_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var lines = new List<string>
        {
            "STATEMENT OF ACCOUNT (SOA)",
            $"Student: {_detail.FullName} · ID: {_detail.StudentId}",
            $"Program: {_detail.Program} · {_detail.YearLevel}",
            "----------------------------------------------------------------------",
            $"Lecture Fee:         PHP {_detail.LectureFee:N2}",
            $"Laboratory Fee:      PHP {_detail.LaboratoryFee:N2}",
            $"Miscellaneous Fee:   PHP {_detail.MiscellaneousFee:N2}",
            $"Discount / Grant:    {Fallback(_detail.DiscountLabel)}",
            "----------------------------------------------------------------------",
            $"Overall Assessment:  PHP {_detail.OverallTuition:N2}",
            $"Total Paid:          PHP {_detail.TotalPaid:N2}",
            $"Balance Due:         PHP {_detail.Balance:N2}",
        };

        await PreviewDocumentUrlAsync(
            $"/api/v1/admin/students/{_detail.Id}/soa",
            $"SOA_{_detail.StudentId}.pdf",
            $"Statement of Account — {_detail.FullName}",
            lines);
    }

    private async Task PreviewDocumentUrlAsync(string apiPath, string fileName, string title, List<string> previewLines)
    {
        var fetched = await _documentService.FetchDocumentAsync(apiPath, fileName, title, previewLines: previewLines);
        if (!fetched.IsSuccess)
        {
            ShowBanner(InfoBarSeverity.Error, fetched.ErrorMessage ?? "Could not fetch document.");
            return;
        }
        var dlg = new DocumentPreviewDialog(fetched) { XamlRoot = XamlRoot };
        await dlg.ShowAsync();
    }

    private async Task<Windows.Storage.StorageFile?> PickFileAsync()
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".pdf");
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".webp");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
        }
        return await picker.PickSingleFileAsync();
    }

    // =========================================================================
    // UI HELPERS
    // =========================================================================

    private void PopulateFactGrid(Grid grid, int columns, List<(string Label, string Value)> items)
    {
        grid.Children.Clear();
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();

        for (var c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        var rowCount = (int)Math.Ceiling(items.Count / (double)columns);
        for (var r = 0; r < rowCount; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var i = 0; i < items.Count; i++)
        {
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock
            {
                Text = items[i].Label.ToUpperInvariant(),
                Style = (Style)Application.Current.Resources["KoEyebrowStyle"],
            });
            sp.Children.Add(new TextBlock
            {
                Text = items[i].Value,
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetRow(sp, i / columns);
            Grid.SetColumn(sp, i % columns);
            grid.Children.Add(sp);
        }
    }

    private void PopulateInfoRows(StackPanel panel, List<(string Label, string Value)> rows)
    {
        panel.Children.Clear();
        foreach (var (label, value) in rows)
        {
            var sp = new StackPanel { Spacing = 1 };
            sp.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = BrushOf("TextFillColorTertiaryBrush") });
            sp.Children.Add(new TextBlock { Text = value, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(sp);
        }
    }

    private Border BuildPill(string text, Brush bg, Brush fg) => new()
    {
        Background = bg,
        Style = (Style)Application.Current.Resources["KoPillBadgeStyle"],
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
    };

    private TextBlock BuildMutedNote(string text) => new()
    {
        Text = text,
        FontSize = 12,
        Foreground = BrushOf("TextFillColorSecondaryBrush"),
        TextWrapping = TextWrapping.Wrap,
    };

    private void UpdateFilterButtonHighlight(Button btn, bool active)
    {
        btn.Style = active ? (Style)Application.Current.Resources["AccentButtonStyle"] : null;
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private (Brush Bg, Brush Fg) GetStatusBadgeBrushes(string statusKey) => (statusKey ?? "").ToLowerInvariant() switch
    {
        "enrolled" or "active" or "graduated" => (BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
        "applicant" or "pending" or "on_leave" => (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
        "dropped" or "inactive" or "withdrawn" => (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
        _ => (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
    };

    private (Brush Bg, Brush Fg) GetDocStatusBrushes(string status) => (status ?? "").ToLowerInvariant() switch
    {
        "verified" or "physical_on_file" => (BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
        "waived" => (BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
        "pending_review" => (BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
        "rejected" => (BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush")),
        _ => (BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush")),
    };

    private static string Fallback(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue || bytes <= 0) return "—";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.00} MB";
    }
}
