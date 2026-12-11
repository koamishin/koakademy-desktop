using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Academics;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments;
using KoAkademyDesktop.Views.Enrollments.Controls;
using KoAkademyDesktop.Views.Finance;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentDetailPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly DesktopDocumentService _documentService;
    private readonly AppFeedbackService _feedback;

    private string _studentId = "1";
    private List<string> _queueIds = [];
    private int _queueIndex = -1;
    private StudentDetailDto? _detail;
    private StudentOptionsDto? _options;
    private bool _checklistStudentPreview;
    private string _checklistFilter = "all";
    private int? _selectedChecklistYear;
    private bool _checklistHeaderStacked;
    private bool _checklistQuickPublishStacked;
    private string _activeTab = "academic";
    private bool _isLoading;
    private bool _pendingReload;
    private bool _suppressInlineEdit;
    private bool _scheduleWideMode;
    private string? _signatureFileName;
    private string? _selectedScheduleEnrollmentId;
    private string? _selectedScheduleTermLabel;
    private List<StudentEnrolledClassDto> _displayedScheduleClasses = [];
    private bool _suppressScheduleTermChange;
    private CancellationTokenSource? _scheduleTermLoadCts;
    private readonly List<(string SubjectKey, Border CardBorder, SolidColorBrush NormalBorder, SolidColorBrush AccentBorder)> _scheduleClassCards = [];
    private readonly Dictionary<string, StudentEnrolledClassDto> _scheduleClassByKey = new(StringComparer.OrdinalIgnoreCase);

    public StudentDetailPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _documentService = App.Services.GetRequiredService<DesktopDocumentService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        StudentTimetable.SubjectHovered += HighlightScheduleClassCard;
        StudentTimetable.SubjectClicked += OnTimetableSubjectClicked;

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
            if (!string.Equals(_studentId, args.StudentId, StringComparison.OrdinalIgnoreCase))
            {
                _selectedChecklistYear = null;
                ResetScheduleTermSelection();
            }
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
            if (!string.Equals(_studentId, idStr, StringComparison.OrdinalIgnoreCase))
            {
                _selectedChecklistYear = null;
                ResetScheduleTermSelection();
            }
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

    private void ResetScheduleTermSelection()
    {
        _scheduleTermLoadCts?.Cancel();
        _selectedScheduleEnrollmentId = null;
        _selectedScheduleTermLabel = null;
        _displayedScheduleClasses = [];
    }

    private async Task LoadAllAsync(bool bypassCache = false)
    {
        if (_isLoading)
        {
            _pendingReload = true;
            return;
        }
        _isLoading = true;
        _pendingReload = false;
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;

        try
        {
            var optTask = _options is null ? _studentService.GetOptionsAsync() : Task.FromResult(ApiResult<StudentOptionsDto>.Success(_options));
            var detailTask = _studentService.GetStudentDetailAsync(_studentId, bypassCache: bypassCache);
            await Task.WhenAll(optTask, detailTask);

            if (optTask.Result.IsSuccess && optTask.Result.Data is not null)
            {
                _options = optTask.Result.Data;
            }

            if (detailTask.Result.IsSuccess && detailTask.Result.Data is not null)
            {
                _detail = detailTask.Result.Data;
                if (bypassCache
                    || string.IsNullOrWhiteSpace(_selectedScheduleEnrollmentId)
                    || string.Equals(_selectedScheduleEnrollmentId, _detail.CurrentEnrollmentId, StringComparison.OrdinalIgnoreCase))
                {
                    _selectedScheduleEnrollmentId = _detail.CurrentEnrollmentId;
                    _selectedScheduleTermLabel = FormatTermSubtitle(_detail.CurrentSchoolYear, _detail.CurrentSemester);
                    _displayedScheduleClasses = _detail.EnrolledClasses ?? [];
                }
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
            if (_pendingReload)
            {
                _pendingReload = false;
                _ = LoadAllAsync();
            }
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
        ActionUndoIdItem.Visibility = d.IdChanges?.Any(change => !change.IsUndone && change.NewStudentId == d.StudentId) == true
            ? Visibility.Visible : Visibility.Collapsed;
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
        var yearVal = int.TryParse(selYr, out var y) ? y : _detail.AcademicYear;

        var succeeded = false;
        await ActionModalHelper.RunButtonBusyAsync(InlineQuickSaveButton, "Saving...", async () =>
        {
            using var progress = _feedback.BeginProgress("Updating Student", $"Saving year level & status for {_detail.FullName}...");
            var res = await _studentService.QuickUpdateStudentAsync(_studentId, status: selSt ?? _detail.StatusKey, academicYear: yearVal);
            if (res.IsSuccess)
            {
                succeeded = true;
                var msg = res.Data ?? "Updated student level & status.";
                progress.CompleteSuccess("Student Updated", msg);
                SetLocalBanner(InfoBarSeverity.Success, msg);
                await LoadAllAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Quick update failed.";
                progress.CompleteError("Update Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }, restoreEnabled: true);

        if (succeeded)
        {
            InlineQuickSaveButton.IsEnabled = false;
        }
    }

    private async void UploadProfilePhoto_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var file = await PickFileAsync(imagesOnly: true);
            if (file is null) return;

            using var progress = _feedback.BeginProgress("Uploading Photo", $"Uploading 1×1 photo ({file.Name})...");
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var ct = string.IsNullOrWhiteSpace(file.ContentType)
                ? (file.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg")
                : file.ContentType;
            var res = await _studentService.UploadFixedDocumentAsync(_studentId, "picture_1x1", file.Name, bytes, ct);
            if (res.IsSuccess)
            {
                var msg = $"Updated 1×1 profile photo ({file.Name}).";
                progress.CompleteSuccess("Photo Updated", msg);
                SetLocalBanner(InfoBarSeverity.Success, msg);
                await LoadAllAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Photo upload failed.";
                progress.CompleteError("Photo Upload Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not upload photo: {ex.Message}");
        }
    }

    private async void OpenSignatureDialog_Click(object sender, RoutedEventArgs e)
    {
        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var sp = new StackPanel { Spacing = 10, MinWidth = 400 };
        sp.Children.Add(errBar);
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
            var f = await PickFileAsync(imagesOnly: true);
            if (f is not null)
            {
                pickedFile = f;
                chosenText.Text = $"Selected: {f.Name}";
                errBar.IsOpen = false;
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

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (pickedFile is null)
            {
                args.Cancel = true;
                errBar.Message = "Choose a PNG or JPG signature image before saving.";
                errBar.IsOpen = true;
            }
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary || pickedFile is null) return;

        try
        {
            using var progress = _feedback.BeginProgress("Uploading Signature", $"Saving {pickedFile.Name}...");
            var bytes = await File.ReadAllBytesAsync(pickedFile.Path);
            var ct = string.IsNullOrWhiteSpace(pickedFile.ContentType)
                ? (pickedFile.FileType.Equals(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg")
                : pickedFile.ContentType;
            var res = await _studentService.UploadDynamicDocumentAsync(_studentId, "Student Signature", pickedFile.Name, bytes, ct);
            if (res.IsSuccess)
            {
                _signatureFileName = pickedFile.Name;
                SignatureStatusText.Text = $"Signed ({pickedFile.Name})";
                var msg = $"Saved signature ({pickedFile.Name}).";
                progress.CompleteSuccess("Signature Saved", msg);
                SetLocalBanner(InfoBarSeverity.Success, msg);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not save signature.";
                progress.CompleteError("Signature Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read signature image: {ex.Message}");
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
        PopulateScheduleTermSelector(d);
        var activeEnrollmentId = !string.IsNullOrWhiteSpace(_selectedScheduleEnrollmentId)
            ? _selectedScheduleEnrollmentId
            : d.CurrentEnrollmentId;
        var activeTermLabel = !string.IsNullOrWhiteSpace(_selectedScheduleTermLabel)
            ? _selectedScheduleTermLabel
            : FormatTermSubtitle(d.CurrentSchoolYear, d.CurrentSemester);
        var classes = _displayedScheduleClasses.Count > 0 || !string.Equals(activeEnrollmentId, d.CurrentEnrollmentId, StringComparison.OrdinalIgnoreCase)
            ? _displayedScheduleClasses
            : (d.EnrolledClasses ?? []);
        _displayedScheduleClasses = classes;
        RenderScheduleSection(d, classes, activeTermLabel, activeEnrollmentId);
    }

    private static string FormatTermSubtitle(string? schoolYear, int semester) =>
        string.IsNullOrWhiteSpace(schoolYear)
            ? "Active class sections and weekly timetable"
            : $"{schoolYear} · Semester {(semester > 0 ? semester : 1)}";

    private void PopulateScheduleTermSelector(StudentDetailDto d)
    {
        var terms = d.EnrollmentTerms ?? [];
        _suppressScheduleTermChange = true;
        try
        {
            ScheduleTermComboBox.Items.Clear();
            if (terms.Count <= 1)
            {
                ScheduleTermComboBox.Visibility = Visibility.Collapsed;
                return;
            }

            var targetId = !string.IsNullOrWhiteSpace(_selectedScheduleEnrollmentId)
                ? _selectedScheduleEnrollmentId
                : d.CurrentEnrollmentId;
            var selectedIdx = 0;

            for (var i = 0; i < terms.Count; i++)
            {
                var term = terms[i];
                var isCurrent = string.Equals(term.Id, d.CurrentEnrollmentId, StringComparison.OrdinalIgnoreCase);
                var label = isCurrent ? $"{term.TermLabel} (Current)" : term.TermLabel;
                ScheduleTermComboBox.Items.Add(new ComboBoxItem { Content = label, Tag = term });
                if (!string.IsNullOrWhiteSpace(targetId) && string.Equals(term.Id, targetId, StringComparison.OrdinalIgnoreCase))
                {
                    selectedIdx = i;
                }
            }

            ScheduleTermComboBox.SelectedIndex = selectedIdx;
            ScheduleTermComboBox.Visibility = Visibility.Visible;
        }
        finally
        {
            _suppressScheduleTermChange = false;
        }
    }

    private async void ScheduleTermComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressScheduleTermChange || _detail is null) return;
        if (ScheduleTermComboBox.SelectedItem is not ComboBoxItem { Tag: StudentEnrollmentTermDto term }) return;

        _scheduleTermLoadCts?.Cancel();
        _scheduleTermLoadCts = new CancellationTokenSource();
        var ct = _scheduleTermLoadCts.Token;

        _selectedScheduleEnrollmentId = term.Id;
        _selectedScheduleTermLabel = FormatTermSubtitle(term.SchoolYear, term.Semester);

        if (string.Equals(term.Id, _detail.CurrentEnrollmentId, StringComparison.OrdinalIgnoreCase))
        {
            _displayedScheduleClasses = _detail.EnrolledClasses ?? [];
            RenderScheduleSection(_detail, _displayedScheduleClasses, _selectedScheduleTermLabel, term.Id);
            return;
        }

        ScheduleLoadingRing.IsActive = true;
        ScheduleLoadingRing.Visibility = Visibility.Visible;
        try
        {
            var res = await _studentService.GetTermScheduleClassesAsync(term.Id, term.SchoolYear, term.Semester, ct);
            if (ct.IsCancellationRequested || _detail is null) return;
            if (res.IsSuccess && res.Data is not null)
            {
                _displayedScheduleClasses = res.Data;
                RenderScheduleSection(_detail, _displayedScheduleClasses, _selectedScheduleTermLabel, term.Id);
            }
            else
            {
                ShowBanner(InfoBarSeverity.Warning, res.ErrorMessage ?? "Could not load classes for that term.");
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                ScheduleLoadingRing.IsActive = false;
                ScheduleLoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void RenderScheduleSection(
        StudentDetailDto d,
        IReadOnlyList<StudentEnrolledClassDto> classes,
        string termLabel,
        string? enrollmentId)
    {
        var totalUnits = classes.Sum(c => c.Units);
        ScheduleUnitsText.Text = $"{classes.Count} class{(classes.Count == 1 ? "" : "es")} · {totalUnits:0.##} units";
        ScheduleRailCountText.Text = classes.Count.ToString(CultureInfo.InvariantCulture);
        ScheduleRailUnitsText.Text = $"Total Units: {totalUnits:0.##}";
        ScheduleSubtitleText.Text = termLabel;
        ScheduleViewEnrollmentButton.Visibility = !string.IsNullOrWhiteSpace(enrollmentId)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ScheduleSyncButton.IsEnabled = !string.IsNullOrWhiteSpace(enrollmentId);
        ToolTipService.SetToolTip(
            ScheduleSyncButton,
            !string.IsNullOrWhiteSpace(enrollmentId)
                ? "Sync enrolled subjects to class sections"
                : "No term enrollment available to sync");

        EnrolledClassesListPanel.Children.Clear();
        EnrolledClassesListPanel.ColumnDefinitions.Clear();
        EnrolledClassesListPanel.RowDefinitions.Clear();
        _scheduleClassCards.Clear();
        _scheduleClassByKey.Clear();

        var timetableInputs = new List<TimetableSubjectInput>();

        if (classes.Count == 0)
        {
            EnrolledClassesListPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            EnrolledClassesListPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var emptyPanel = new StackPanel
            {
                Padding = new Thickness(8, 16, 8, 16),
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            emptyPanel.Children.Add(new FontIcon
            {
                Glyph = "\uE787",
                FontSize = 20,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            emptyPanel.Children.Add(new TextBlock
            {
                Text = "No enrolled class sections for this term.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            if (!string.IsNullOrWhiteSpace(enrollmentId))
            {
                var openEnrBtn = new Button
                {
                    Content = "Open Term Enrollment",
                    Height = 28,
                    Padding = new Thickness(10, 0, 10, 0),
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                var capturedEnrId = enrollmentId;
                openEnrBtn.Click += (_, _) => Frame.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(capturedEnrId, [capturedEnrId]));
                emptyPanel.Children.Add(openEnrBtn);
            }
            EnrolledClassesListPanel.Children.Add(emptyPanel);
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
                var key = !string.IsNullOrWhiteSpace(cls.EffectiveId) ? cls.EffectiveId : $"{cls.SubjectCode}-{i}";
                _scheduleClassByKey[key] = cls;

                var rawSlots = cls.Schedules is { Count: > 0 }
                    ? cls.Schedules
                    : StudentManagementService.ParseScheduleSummaryFallback(cls.EffectiveSchedule, cls.RoomName, cls.DeliveryMode);

                var slots = rawSlots.Select(s => new ScheduleSlotDto(
                    Day: s.Day,
                    StartTime: s.StartTime,
                    EndTime: s.EndTime,
                    TimeRange: string.IsNullOrWhiteSpace(s.TimeRange) ? $"{s.StartTime} - {s.EndTime}" : s.TimeRange,
                    Room: s.Room,
                    DeliveryMode: s.DeliveryMode ?? cls.DeliveryMode,
                    DeliveryLabel: s.DeliveryLabel,
                    IsOnline: s.IsOnline
                        || string.Equals(s.Room, "Online", StringComparison.OrdinalIgnoreCase)
                        || (s.DeliveryMode?.Contains("online", StringComparison.OrdinalIgnoreCase) == true),
                    ChecksTimeConflicts: s.ChecksTimeConflicts)).ToList();

                timetableInputs.Add(new TimetableSubjectInput(
                    SubjectKey: key,
                    SubjectCode: cls.SubjectCode,
                    SubjectTitle: cls.SubjectTitle,
                    Section: string.IsNullOrWhiteSpace(cls.Section) ? (cls.HasClassSeat ? "Section A" : "Unassigned") : cls.Section,
                    Instructor: string.IsNullOrWhiteSpace(cls.FacultyName) ? "TBA" : cls.FacultyName,
                    Schedules: slots,
                    PaletteIndex: i,
                    HasSeat: cls.HasClassSeat));

                var normalBorder = palette.Border;
                var card = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = normalBorder,
                    BorderThickness = new Thickness(3, 1, 1, 1),
                };
                EnterpriseVisualHelper.AttachSmoothOpacityTransition(card, 120);

                var sp = new StackPanel { Spacing = 3 };
                var top = new Grid { ColumnSpacing = 6 };
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var codeText = new TextBlock
                {
                    Text = cls.SubjectCode,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = palette.Accent,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(codeText, 0);
                top.Children.Add(codeText);

                var badgesStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var hasSeat = cls.HasClassSeat && !string.IsNullOrWhiteSpace(cls.ClassId);
                var sectionLabel = string.IsNullOrWhiteSpace(cls.Section) ? (hasSeat ? "Sec A" : "Unassigned") : cls.Section;
                badgesStack.Children.Add(new Border
                {
                    Padding = new Thickness(5, 1, 5, 1),
                    CornerRadius = new CornerRadius(4),
                    Background = hasSeat ? BrushOf("KoWorkspaceSurfaceBrush") : BrushOf("KoWarningSoftBrush"),
                    BorderBrush = hasSeat ? BrushOf("KoHairlineBorderBrush") : BrushOf("KoWarningBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = sectionLabel,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = hasSeat ? BrushOf("TextFillColorSecondaryBrush") : BrushOf("KoWarningBrush"),
                    },
                });
                badgesStack.Children.Add(new TextBlock
                {
                    Text = $"{cls.Units:0.##} u",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
                Grid.SetColumn(badgesStack, 1);
                top.Children.Add(badgesStack);
                sp.Children.Add(top);

                sp.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(cls.SubjectTitle) ? "Untitled Subject" : cls.SubjectTitle,
                    FontSize = 11.5,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                var metaParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(cls.FacultyName)) metaParts.Add(cls.FacultyName);
                if (!string.IsNullOrWhiteSpace(cls.RoomName) && !string.Equals(cls.RoomName, "TBA", StringComparison.OrdinalIgnoreCase))
                    metaParts.Add(cls.RoomName);
                var metaRow = new Grid { ColumnSpacing = 4 };
                metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                metaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var metaText = new TextBlock
                {
                    Text = metaParts.Count > 0 ? string.Join(" · ", metaParts) : "Instructor TBA",
                    FontSize = 10.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(metaText, 0);
                metaRow.Children.Add(metaText);
                var openIcon = new FontIcon
                {
                    Glyph = "\uE8A7",
                    FontSize = 10,
                    Foreground = BrushOf("TextFillColorTertiaryBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(openIcon, 1);
                metaRow.Children.Add(openIcon);
                sp.Children.Add(metaRow);

                if (!string.IsNullOrWhiteSpace(cls.EffectiveSchedule))
                {
                    sp.Children.Add(new TextBlock
                    {
                        Text = cls.EffectiveSchedule,
                        FontSize = 10.5,
                        Foreground = BrushOf("TextFillColorTertiaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                card.Child = sp;

                var capturedKey = key;
                var capturedCls = cls;
                var capturedEnrollmentId = enrollmentId;
                var canOpenClass = capturedCls.HasClassSeat
                    && !string.IsNullOrWhiteSpace(capturedCls.ClassId)
                    && long.TryParse(capturedCls.ClassId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

                var cardButton = new Button
                {
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                    Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch,
                    CornerRadius = new CornerRadius(6),
                    Content = card,
                };

                ToolTipService.SetToolTip(
                    cardButton,
                    $"{capturedCls.SubjectCode} — {capturedCls.SubjectTitle}\n"
                    + $"Section: {sectionLabel} · {capturedCls.Units:0.##} units\n"
                    + $"Faculty: {capturedCls.FacultyName ?? "TBA"}\n"
                    + $"{capturedCls.EffectiveSchedule}\n"
                    + (canOpenClass ? "Click to open Class Dossier · Right-click for more" : "Click to open Enrollment & assign a class section"));

                AutomationProperties.SetName(cardButton, $"{capturedCls.SubjectCode} {capturedCls.SubjectTitle} {sectionLabel}");

                cardButton.PointerEntered += (_, _) =>
                {
                    StudentTimetable.SetHighlightedSubject(capturedKey);
                    HighlightScheduleClassCard(capturedKey);
                };
                cardButton.PointerExited += (_, _) =>
                {
                    StudentTimetable.SetHighlightedSubject(null);
                    HighlightScheduleClassCard(null);
                };
                cardButton.Click += (_, _) => OpenEnrolledClass(capturedCls, inNewTab: false, fallbackEnrollmentId: capturedEnrollmentId);

                var flyout = new MenuFlyout();
                if (canOpenClass)
                {
                    var openItem = SemanticIconHelper.CreateMenuItem("Open Class Dossier", "\uE82D", SemanticIconTone.Blue);
                    openItem.Click += (_, _) => OpenEnrolledClass(capturedCls, inNewTab: false, fallbackEnrollmentId: capturedEnrollmentId);
                    flyout.Items.Add(openItem);

                    var openNewTabItem = SemanticIconHelper.CreateMenuItem("Open Class in New Tab", "\uE8A7", SemanticIconTone.Cyan);
                    openNewTabItem.Click += (_, _) => OpenEnrolledClass(capturedCls, inNewTab: true, fallbackEnrollmentId: capturedEnrollmentId);
                    flyout.Items.Add(openNewTabItem);
                }
                if (!string.IsNullOrWhiteSpace(capturedEnrollmentId))
                {
                    var openEnrItem = SemanticIconHelper.CreateMenuItem("Open Term Enrollment", "\uE8FD", SemanticIconTone.Indigo);
                    openEnrItem.Click += (_, _) => Frame.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(capturedEnrollmentId, [capturedEnrollmentId]));
                    flyout.Items.Add(openEnrItem);
                }
                var copyItem = SemanticIconHelper.CreateMenuItem("Copy Class & Schedule", "\uE8C8", SemanticIconTone.Teal);
                copyItem.Click += (_, _) =>
                {
                    var pkg = new DataPackage();
                    pkg.SetText($"{capturedCls.SubjectCode} ({sectionLabel}) — {capturedCls.SubjectTitle} | {capturedCls.FacultyName ?? "TBA"} | {capturedCls.EffectiveSchedule}");
                    Clipboard.SetContent(pkg);
                    _feedback.ShowInfo("Copied", $"Copied {capturedCls.SubjectCode} schedule to clipboard.");
                };
                flyout.Items.Add(copyItem);
                cardButton.ContextFlyout = flyout;

                _scheduleClassCards.Add((capturedKey, card, normalBorder, palette.Accent));
                Grid.SetRow(cardButton, i / cols);
                Grid.SetColumn(cardButton, i % cols);
                EnrolledClassesListPanel.Children.Add(cardButton);
            }
        }

        StudentTimetable.SetSubjects(timetableInputs);
    }

    private void HighlightScheduleClassCard(string? subjectKey)
    {
        foreach (var (key, border, normalBorder, accentBorder) in _scheduleClassCards)
        {
            if (string.IsNullOrWhiteSpace(subjectKey))
            {
                border.Opacity = 1.0;
                border.BorderBrush = normalBorder;
                border.BorderThickness = new Thickness(3, 1, 1, 1);
                continue;
            }

            var isMatch = string.Equals(key, subjectKey, StringComparison.OrdinalIgnoreCase);
            border.Opacity = isMatch ? 1.0 : 0.48;
            border.BorderBrush = isMatch ? accentBorder : normalBorder;
            border.BorderThickness = isMatch ? new Thickness(4, 1.5, 1.5, 1.5) : new Thickness(3, 1, 1, 1);
        }
    }

    private void OnTimetableSubjectClicked(string subjectKey)
    {
        if (_scheduleClassByKey.TryGetValue(subjectKey, out var cls))
        {
            OpenEnrolledClass(cls, inNewTab: false, fallbackEnrollmentId: _selectedScheduleEnrollmentId ?? _detail?.CurrentEnrollmentId);
        }
    }

    private void OpenEnrolledClass(StudentEnrolledClassDto cls, bool inNewTab, string? fallbackEnrollmentId)
    {
        if (cls.HasClassSeat
            && !string.IsNullOrWhiteSpace(cls.ClassId)
            && long.TryParse(cls.ClassId, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            var navArgs = new ClassDetailNavArgs(cls.ClassId, cls.SubjectCode, cls.Section);
            var tabTitle = string.IsNullOrWhiteSpace(cls.Section) ? cls.SubjectCode : $"{cls.SubjectCode} ({cls.Section})";
            if (inNewTab && App.MainWindowInstance is not null)
            {
                App.MainWindowInstance.OpenPageInTab("academics", typeof(ClassDetailPage), navArgs, tabTitle, "\uE82D", forceNewTab: true);
            }
            else
            {
                Frame.Navigate(typeof(ClassDetailPage), navArgs);
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(fallbackEnrollmentId))
        {
            Frame.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(fallbackEnrollmentId, [fallbackEnrollmentId]));
            return;
        }

        _feedback.ShowInfo("No Class Section Assigned", $"{cls.SubjectCode} is not linked to a scheduled class section yet.");
    }

    private void ScheduleViewEnrollment_Click(object sender, RoutedEventArgs e)
    {
        var enrollmentId = !string.IsNullOrWhiteSpace(_selectedScheduleEnrollmentId)
            ? _selectedScheduleEnrollmentId
            : _detail?.CurrentEnrollmentId;
        if (string.IsNullOrWhiteSpace(enrollmentId)) return;
        Frame.Navigate(typeof(EnrollmentDetailPage), new EnrollmentDetailNavArgs(enrollmentId, [enrollmentId]));
    }

    private void ScheduleSplitGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var shouldBeWide = e.NewSize.Width >= 840;
        if (shouldBeWide == _scheduleWideMode) return;
        _scheduleWideMode = shouldBeWide;
        if (_scheduleWideMode)
        {
            ScheduleLeftCol.Width = new GridLength(280);
            ScheduleRightCol.Width = new GridLength(1, GridUnitType.Star);
            EnrolledClassesScroller.MaxHeight = 580;
            Grid.SetRow(ScheduleClassesRailBorder, 0);
            Grid.SetColumn(ScheduleClassesRailBorder, 0);
            Grid.SetRow(ScheduleTimetableBorder, 0);
            Grid.SetColumn(ScheduleTimetableBorder, 1);
        }
        else
        {
            ScheduleLeftCol.Width = new GridLength(1, GridUnitType.Star);
            ScheduleRightCol.Width = new GridLength(0);
            EnrolledClassesScroller.MaxHeight = double.PositiveInfinity;
            Grid.SetRow(ScheduleClassesRailBorder, 0);
            Grid.SetColumn(ScheduleClassesRailBorder, 0);
            Grid.SetRow(ScheduleTimetableBorder, 1);
            Grid.SetColumn(ScheduleTimetableBorder, 0);
        }
        if (_detail is not null)
        {
            var activeEnrollmentId = !string.IsNullOrWhiteSpace(_selectedScheduleEnrollmentId)
                ? _selectedScheduleEnrollmentId
                : _detail.CurrentEnrollmentId;
            var activeTermLabel = !string.IsNullOrWhiteSpace(_selectedScheduleTermLabel)
                ? _selectedScheduleTermLabel
                : FormatTermSubtitle(_detail.CurrentSchoolYear, _detail.CurrentSemester);
            RenderScheduleSection(_detail, _displayedScheduleClasses, activeTermLabel, activeEnrollmentId);
        }
    }

    // =========================================================================
    // SECTION 4: CHECKLIST & GRADES (1:1 KoAkademy student-checklist-section.tsx)
    // =========================================================================

    private static readonly SolidColorBrush ChecklistPassedBgBrush = new(Color.FromArgb(255, 22, 163, 74));
    private static readonly SolidColorBrush ChecklistDangerSolidBgBrush = new(Color.FromArgb(255, 220, 38, 38));
    private static readonly SolidColorBrush ChecklistWhiteBrush = new(Microsoft.UI.Colors.White);
    private static readonly SolidColorBrush ChecklistTransparentBrush = new(Microsoft.UI.Colors.Transparent);

    private void ChecklistHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var shouldStack = e.NewSize.Width < 780;
        if (shouldStack == _checklistHeaderStacked) return;
        _checklistHeaderStacked = shouldStack;

        if (_checklistHeaderStacked)
        {
            ChecklistHeaderRightCol.Width = new GridLength(0);
            Grid.SetRow(ChecklistHeaderRightGroup, 1);
            Grid.SetColumn(ChecklistHeaderRightGroup, 0);
        }
        else
        {
            ChecklistHeaderRightCol.Width = GridLength.Auto;
            Grid.SetRow(ChecklistHeaderRightGroup, 0);
            Grid.SetColumn(ChecklistHeaderRightGroup, 1);
        }
    }

    private void ChecklistQuickPublishHeaderGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var shouldStack = e.NewSize.Width < 760;
        if (shouldStack == _checklistQuickPublishStacked) return;
        _checklistQuickPublishStacked = shouldStack;

        if (_checklistQuickPublishStacked)
        {
            ChecklistQuickPublishBadgesCol.Width = new GridLength(0);
            Grid.SetRow(ChecklistVisibilityStatBadgesPanel, 1);
            Grid.SetColumn(ChecklistVisibilityStatBadgesPanel, 0);
        }
        else
        {
            ChecklistQuickPublishBadgesCol.Width = GridLength.Auto;
            Grid.SetRow(ChecklistVisibilityStatBadgesPanel, 0);
            Grid.SetColumn(ChecklistVisibilityStatBadgesPanel, 1);
        }
    }

    private void RenderChecklistTab(StudentDetailDto d)
    {
        // 1. Segmented View Switcher (Admin View Live vs Student View Preview)
        StyleSegmentedToggleButton(ModeAdminButton, ModeAdminButtonText, null, isActive: !_checklistStudentPreview);
        StyleSegmentedToggleButton(ModeStudentButton, ModeStudentButtonText, ModeStudentButtonIcon, isActive: _checklistStudentPreview);

        // 2. Student View Preview Callout Banner
        ChecklistStudentPreviewBanner.Visibility = _checklistStudentPreview ? Visibility.Visible : Visibility.Collapsed;
        if (_checklistStudentPreview)
        {
            ChecklistStudentPreviewTitleText.Text = $"Previewing what {d.FullName} currently sees on the Student Portal";
        }

        var liveChecklist = d.Checklist ?? [];
        var effectiveChecklist = _checklistStudentPreview
            ? liveChecklist.Select(yg => new StudentChecklistYearGroupDto(
                yg.Year,
                yg.Semesters.Select(sg => new StudentChecklistSemesterGroupDto(
                    sg.Semester,
                    sg.Subjects.Select(ToStudentPreviewSubject).ToList())).ToList())).ToList()
            : liveChecklist;

        // 3. Visibility Stats (always computed from live admin records, matching web lines 291-331)
        var allLiveSubjects = liveChecklist.SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).ToList();
        var visibleCount = 0;
        var draftCount = 0;
        var modifiedCount = 0;
        var awaitingClearanceCount = 0;
        var missingGradeCount = 0;

        foreach (var subj in allLiveSubjects)
        {
            if (!subj.IsEnrolled || subj.Visibility is null) continue;
            var state = (subj.Visibility.State ?? string.Empty).ToLowerInvariant();
            switch (state)
            {
                case "visible":
                    visibleCount++;
                    break;
                case "draft":
                case "unpublished":
                    draftCount++;
                    break;
                case "modified":
                    modifiedCount++;
                    break;
                case "blocked_by_hold":
                case "awaiting_clearance":
                    awaitingClearanceCount++;
                    break;
                case "no_grade":
                case "in_progress":
                    missingGradeCount++;
                    break;
            }
        }
        var needsPublishCount = draftCount + modifiedCount;

        // 4. Quick Grade Release & Force Publish Bar (matching web lines 442-609)
        var releasePeriodsWithSubjects = (d.GradeReleasePeriods ?? []).Where(p => p.Total > 0).ToList();
        if (d.CanViewGradeRelease && releasePeriodsWithSubjects.Count > 0)
        {
            ChecklistQuickPublishCard.Visibility = Visibility.Visible;
            RenderChecklistQuickPublishCard(
                d,
                releasePeriodsWithSubjects,
                visibleCount,
                needsPublishCount,
                awaitingClearanceCount,
                missingGradeCount);
        }
        else
        {
            ChecklistQuickPublishCard.Visibility = Visibility.Collapsed;
        }

        // 5. Inline Overall GWA Summary Bar (matching web GwaSummary)
        var allEffectiveSubjects = effectiveChecklist.SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).ToList();
        var overallGwa = StudentManagementService.ComputeChecklistSummary(allEffectiveSubjects, d.GradingConfig);
        ChecklistOverallGwaHost.Child = BuildGwaSummaryBarContent(
            _checklistStudentPreview ? "Student-Visible Overall GWA" : "Overall GWA",
            overallGwa);

        // 6. Visibility Quick Filter Chips (rounded pills with live counts)
        FilterVisAllBtn.Content = "All subjects";
        FilterVisNeedsPublishBtn.Content = $"Needs publish ({needsPublishCount})";
        FilterVisAwaitingClearanceBtn.Content = $"Awaiting clearance ({awaitingClearanceCount})";
        FilterVisMissingGradeBtn.Content = $"Missing grade ({missingGradeCount})";
        FilterVisVisibleBtn.Content = $"Visible to student ({visibleCount})";

        UpdateFilterChipStyle(FilterVisAllBtn, _checklistFilter == "all");
        UpdateFilterChipStyle(FilterVisNeedsPublishBtn, _checklistFilter == "needs_publish");
        UpdateFilterChipStyle(FilterVisAwaitingClearanceBtn, _checklistFilter == "awaiting_clearance");
        UpdateFilterChipStyle(FilterVisMissingGradeBtn, _checklistFilter == "missing_grade");
        UpdateFilterChipStyle(FilterVisVisibleBtn, _checklistFilter == "visible");

        // 7. Year-Level Tabs Bar & Active Year Content
        ChecklistYearTabsPanel.Children.Clear();
        ChecklistGroupsPanel.Children.Clear();

        if (effectiveChecklist.Count == 0)
        {
            ChecklistYearTabsContainer.Visibility = Visibility.Collapsed;
            var emptyCard = new Border
            {
                Padding = new Thickness(18, 22, 18, 22),
                Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
                Child = BuildMutedNote("No curriculum subjects available for this student's program."),
            };
            ChecklistGroupsPanel.Children.Add(emptyCard);
            return;
        }

        if (!_selectedChecklistYear.HasValue || effectiveChecklist.All(y => y.Year != _selectedChecklistYear.Value))
        {
            _selectedChecklistYear = effectiveChecklist[0].Year;
        }

        ChecklistYearTabsContainer.Visibility = Visibility.Visible;
        for (var i = 0; i < effectiveChecklist.Count; i++)
        {
            var yg = effectiveChecklist[i];
            var liveYg = i < liveChecklist.Count ? liveChecklist[i] : yg;
            var isSelected = yg.Year == _selectedChecklistYear.Value;

            var label = GetChecklistYearLabel(yg.Year);
            if (_checklistFilter != "all")
            {
                var matchCount = liveYg.Semesters.SelectMany(s => s.Subjects).Count(MatchesChecklistFilter);
                if (matchCount > 0)
                {
                    label = $"{label} ({matchCount})";
                }
            }

            var tabBtn = new Button
            {
                Height = 30,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                Background = isSelected ? BrushOf("KoSurfaceCardBrush") : ChecklistTransparentBrush,
                BorderBrush = isSelected ? BrushOf("KoHairlineBorderBrush") : ChecklistTransparentBrush,
                Content = new TextBlock
                {
                    Text = label,
                    FontSize = 12.5,
                    FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = isSelected ? BrushOf("TextFillColorPrimaryBrush") : BrushOf("TextFillColorSecondaryBrush"),
                },
            };
            AutomationProperties.SetName(tabBtn, $"Checklist Year Tab {GetChecklistYearLabel(yg.Year)}");
            var targetYear = yg.Year;
            tabBtn.Click += (_, _) =>
            {
                _selectedChecklistYear = targetYear;
                if (_detail is not null) RenderChecklistTab(_detail);
            };
            ChecklistYearTabsPanel.Children.Add(tabBtn);
        }

        var activeIndex = effectiveChecklist.FindIndex(y => y.Year == _selectedChecklistYear.Value);
        if (activeIndex < 0) activeIndex = 0;

        var activeYearGroup = effectiveChecklist[activeIndex];
        var liveActiveYearGroup = activeIndex < liveChecklist.Count ? liveChecklist[activeIndex] : activeYearGroup;

        // 7a. Year GWA Summary Bar
        var yearSubjects = activeYearGroup.Semesters.SelectMany(s => s.Subjects).ToList();
        var yearGwa = StudentManagementService.ComputeChecklistSummary(yearSubjects, d.GradingConfig);
        var yearGwaBar = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(6),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = BuildGwaSummaryBarContent(
                $"{(_checklistStudentPreview ? "Student-Visible " : "")}{GetChecklistYearLabel(activeYearGroup.Year)} GWA",
                yearGwa),
        };
        ChecklistGroupsPanel.Children.Add(yearGwaBar);

        // 7b. Semester Table Cards
        for (var semIdx = 0; semIdx < activeYearGroup.Semesters.Count; semIdx++)
        {
            var semGroup = activeYearGroup.Semesters[semIdx];
            var liveSemSubjects = semIdx < liveActiveYearGroup.Semesters.Count
                ? liveActiveYearGroup.Semesters[semIdx].Subjects
                : semGroup.Subjects;

            ChecklistGroupsPanel.Children.Add(
                BuildChecklistSemesterCard(activeYearGroup.Year, semGroup, liveSemSubjects));
        }
    }

    private void RenderChecklistQuickPublishCard(
        StudentDetailDto d,
        List<StudentGradeReleasePeriodDto> periods,
        int visibleCount,
        int needsPublishCount,
        int awaitingClearanceCount,
        int missingGradeCount)
    {
        var requirePublish = d.GradeReleaseSettings?.RequirePublish ?? true;
        var allowPartial = d.GradeReleaseSettings?.AllowPartialPublish ?? true;

        ChecklistQuickPublishTitleText.Text = requirePublish
            ? "Student Grade Visibility & Quick Publish"
            : "Student Grade Visibility (Direct Mode)";

        ChecklistQuickPublishSubtitleText.Text = requirePublish
            ? (allowPartial
                ? "Publish completed semesters or force publish semesters that have at least one admin-entered grade."
                : "Publish completed semesters once every enrolled subject has an admin-entered grade.")
            : "Manual publishing is turned off in System Settings — admin-entered grades are visible to the student directly once clearance is approved.";

        ChecklistVisibilityStatBadgesPanel.Children.Clear();
        ChecklistVisibilityStatBadgesPanel.Children.Add(
            BuildIconBadge("\uE73E", $"{visibleCount} visible", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"), BrushOf("KoSuccessBrush")));

        if (needsPublishCount > 0)
        {
            ChecklistVisibilityStatBadgesPanel.Children.Add(
                BuildIconBadge("\uED1A", $"{needsPublishCount} unpublished", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")));
        }

        if (awaitingClearanceCount > 0)
        {
            ChecklistVisibilityStatBadgesPanel.Children.Add(
                BuildIconBadge("\uE72E", $"{awaitingClearanceCount} blocked / clearance", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")));
        }

        if (missingGradeCount > 0)
        {
            ChecklistVisibilityStatBadgesPanel.Children.Add(
                BuildIconBadge(null, $"{missingGradeCount} missing grade", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoHairlineBorderBrush")));
        }

        ChecklistQuickPublishPeriodsPanel.Children.Clear();
        foreach (var period in periods)
        {
            var isDirectMode = period.DirectVisibility ?? !requirePublish;
            var allowsPartialPublish = period.AllowPartialPublish ?? allowPartial;
            var graded = period.Graded > 0 ? period.Graded : Math.Max(0, period.Total - period.Missing);
            var blocked = period.ClearanceRequired && period.Clearance?.IsCleared != true;
            var isPublished = !string.IsNullOrWhiteSpace(period.PublishedAt);
            var canPublish = !isDirectMode && period.Total > 0 && period.Missing == 0 && (!isPublished || period.HasChanges);
            var canForcePublish = !isDirectMode
                && allowsPartialPublish
                && (period.CanForcePublish ?? (period.Total > 0 && period.Missing > 0 && graded > 0 && (!isPublished || period.HasChanges)));
            var publishedGraded = period.PublishedGradedCount > 0
                ? period.PublishedGradedCount
                : (isDirectMode || isPublished ? graded : 0);

            var rowBorder = new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };

            var rowGrid = new Grid { ColumnSpacing = 10 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftFlow = new FlowWrapPanel { HorizontalSpacing = 8, VerticalSpacing = 4 };
            leftFlow.Children.Add(new TextBlock
            {
                Text = $"{period.SchoolYear} · {GetChecklistSemesterLabel(period.Semester)}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            leftFlow.Children.Add(new TextBlock
            {
                Text = $"{graded}/{period.Total} admin grades",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });

            if (isDirectMode)
            {
                if (graded == 0)
                {
                    leftFlow.Children.Add(BuildIconBadge("\uED1A", "No grades yet", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoHairlineBorderBrush")));
                }
                else if (period.BlockedByHold)
                {
                    leftFlow.Children.Add(BuildIconBadge("\uEA18", "Blocked by hold", ChecklistDangerSolidBgBrush, ChecklistWhiteBrush, null));
                }
                else if (blocked)
                {
                    leftFlow.Children.Add(BuildIconBadge("\uE72E", $"Needs clearance ({graded}/{period.Total} ready)", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")));
                }
                else
                {
                    leftFlow.Children.Add(BuildIconBadge("\uE7B3", $"Student sees {graded}/{period.Total} directly", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"), BrushOf("KoSuccessBrush")));
                }
            }
            else if (isPublished)
            {
                if (period.BlockedByHold)
                {
                    leftFlow.Children.Add(BuildIconBadge("\uEA18", "Posted · Blocked by hold", ChecklistDangerSolidBgBrush, ChecklistWhiteBrush, null));
                }
                else if (blocked)
                {
                    leftFlow.Children.Add(BuildIconBadge("\uE72E", "Posted · Needs clearance", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")));
                }
                else
                {
                    leftFlow.Children.Add(BuildIconBadge("\uE7B3", $"Student sees {publishedGraded}/{period.Total}", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"), BrushOf("KoSuccessBrush")));
                }
            }
            else
            {
                leftFlow.Children.Add(BuildIconBadge("\uED1A", "Draft", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoHairlineBorderBrush")));
            }

            if (!isDirectMode && isPublished && period.HasChanges)
            {
                leftFlow.Children.Add(BuildIconBadge(null, "Unpublished changes", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")));
            }

            Grid.SetColumn(leftFlow, 0);
            rowGrid.Children.Add(leftFlow);

            var rightActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (d.CanPublishGrades && canPublish)
            {
                var capturedPeriod = period;
                var pubBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(10, 0, 10, 0),
                    Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"],
                    Content = new TextBlock { Text = isPublished ? "Publish changes" : "Publish grades", FontSize = 11.5 },
                };
                pubBtn.Click += async (_, _) => await OpenPublishGradesDialogAsync(capturedPeriod, force: false);
                rightActions.Children.Add(pubBtn);
            }

            if (d.CanPublishGrades && canForcePublish)
            {
                var capturedPeriod = period;
                var forceContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                forceContent.Children.Add(new FontIcon { Glyph = "\uE945", FontSize = 10.5, Foreground = BrushOf("KoWarningBrush") });
                forceContent.Children.Add(new TextBlock { Text = $"Force publish ({graded}/{period.Total})", FontSize = 11.5, Foreground = BrushOf("KoWarningBrush") });

                var forceBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(9, 0, 9, 0),
                    Background = BrushOf("KoWarningSoftBrush"),
                    BorderBrush = BrushOf("KoWarningBrush"),
                    BorderThickness = new Thickness(1),
                    Content = forceContent,
                };
                forceBtn.Click += async (_, _) => await OpenPublishGradesDialogAsync(capturedPeriod, force: true);
                rightActions.Children.Add(forceBtn);
            }

            if (blocked && d.CanManageGradeClearance)
            {
                var clearanceBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Background = ChecklistTransparentBrush,
                    BorderThickness = new Thickness(0),
                    Content = new TextBlock { Text = "Clearance →", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                };
                clearanceBtn.Click += JumpToClearanceTab_Click;
                rightActions.Children.Add(clearanceBtn);
            }

            Grid.SetColumn(rightActions, 1);
            rowGrid.Children.Add(rightActions);
            rowBorder.Child = rowGrid;
            ChecklistQuickPublishPeriodsPanel.Children.Add(rowBorder);
        }
    }

    private UIElement BuildChecklistSemesterCard(
        int year,
        StudentChecklistSemesterGroupDto semGroup,
        List<StudentChecklistSubjectDto> liveSemSubjects)
    {
        var semGwa = StudentManagementService.ComputeChecklistSummary(semGroup.Subjects, _detail?.GradingConfig);
        var showStudentViewCol = !_checklistStudentPreview;

        var filteredPairs = new List<(StudentChecklistSubjectDto DisplaySubject, StudentChecklistSubjectDto LiveSubject)>();
        for (var i = 0; i < semGroup.Subjects.Count; i++)
        {
            var displaySub = semGroup.Subjects[i];
            var liveSub = i < liveSemSubjects.Count ? liveSemSubjects[i] : displaySub;
            if (MatchesChecklistFilter(liveSub))
            {
                filteredPairs.Add((displaySub, liveSub));
            }
        }

        var card = new Border
        {
            Padding = new Thickness(0),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
        };

        var cardStack = new StackPanel { Spacing = 0 };

        // Card Header (bg-muted/50 py-3, Semester Title left + inline GWA stats right)
        var headerBorder = new Border
        {
            Padding = new Thickness(14, 10, 14, 10),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
        };

        var headerGrid = new Grid { ColumnSpacing = 12 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        headerGrid.Children.Add(new TextBlock
        {
            Text = GetChecklistSemesterLabel(semGroup.Semester),
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var semStatsFlow = new FlowWrapPanel { HorizontalSpacing = 12, VerticalSpacing = 4 };
        var gwaCluster = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        gwaCluster.Children.Add(new TextBlock
        {
            Text = "GWA",
            FontSize = 11,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        gwaCluster.Children.Add(new TextBlock
        {
            Text = FormatChecklistGwa(semGwa.Gwa, semGwa.DecimalPlaces),
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
            Foreground = GetGwaToneBrush(semGwa.Gwa),
            VerticalAlignment = VerticalAlignment.Center,
        });
        ToolTipService.SetToolTip(gwaCluster, ChecklistGwaExplanation);
        semStatsFlow.Children.Add(gwaCluster);
        semStatsFlow.Children.Add(new TextBlock
        {
            Text = $"{semGwa.GradedCount}/{semGwa.TotalCount} subjects",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        semStatsFlow.Children.Add(new TextBlock
        {
            Text = $"{semGwa.EarnedUnits:0.##}/{semGwa.TotalUnits:0.##} units earned",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (semGwa.ExcludedFromGwaCount > 0)
        {
            semStatsFlow.Children.Add(new TextBlock
            {
                Text = $"({semGwa.ExcludedFromGwaCount} excl. from GWA)",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        Grid.SetColumn(semStatsFlow, 1);
        headerGrid.Children.Add(semStatsFlow);
        headerBorder.Child = headerGrid;
        cardStack.Children.Add(headerBorder);

        // Table Body (inside horizontal ScrollViewer safety wrapper so narrow viewports never clip columns)
        var tableStack = new StackPanel
        {
            Spacing = 0,
            MinWidth = showStudentViewCol ? 650 : 540,
        };

        // Table Header Row
        var tableHeaderBorder = new Border
        {
            Padding = new Thickness(14, 8, 14, 8),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var tableHeaderGrid = CreateChecklistTableGrid(showStudentViewCol);
        AddTableHeaderCell(tableHeaderGrid, 0, "Code");
        AddTableHeaderCell(tableHeaderGrid, 1, "Title");
        AddTableHeaderCell(tableHeaderGrid, 2, "Units", HorizontalAlignment.Right);
        AddTableHeaderCell(tableHeaderGrid, 3, "Classification");
        AddTableHeaderCell(tableHeaderGrid, 4, "Status");
        AddTableHeaderCell(tableHeaderGrid, 5, _checklistStudentPreview ? "Student Grade" : "Admin Grade");
        if (showStudentViewCol)
        {
            AddTableHeaderCell(tableHeaderGrid, 6, "Student View");
        }
        tableHeaderBorder.Child = tableHeaderGrid;
        tableStack.Children.Add(tableHeaderBorder);

        // Table Rows
        if (filteredPairs.Count == 0)
        {
            tableStack.Children.Add(new Border
            {
                Padding = new Thickness(16, 22, 16, 22),
                Child = new TextBlock
                {
                    Text = "No subjects match the current filter in this semester.",
                    FontSize = 12.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextAlignment = TextAlignment.Center,
                },
            });
        }
        else
        {
            for (var pIdx = 0; pIdx < filteredPairs.Count; pIdx++)
            {
                var (displaySub, liveSub) = filteredPairs[pIdx];
                var historyRows = (displaySub.History is { Count: > 1 })
                    ? displaySub.History
                        .Select((h, idx) => (Display: h, Live: (liveSub.History is not null && idx < liveSub.History.Count ? liveSub.History[idx] : h), Index: idx))
                        .Where(x => !string.Equals(x.Display.Id, displaySub.EnrollmentId, StringComparison.OrdinalIgnoreCase))
                        .ToList()
                    : [];

                var isLastVisualRow = pIdx == filteredPairs.Count - 1 && historyRows.Count == 0;
                tableStack.Children.Add(BuildChecklistSubjectRow(
                    displaySub,
                    liveSub,
                    year,
                    semGroup.Semester,
                    showStudentViewCol,
                    isLastRow: isLastVisualRow));

                for (var hIdx = 0; hIdx < historyRows.Count; hIdx++)
                {
                    var (dispHist, liveHist, origIdx) = historyRows[hIdx];
                    var takeNumber = (displaySub.History?.Count ?? 1) - origIdx;
                    var isLastHistRow = pIdx == filteredPairs.Count - 1 && hIdx == historyRows.Count - 1;
                    tableStack.Children.Add(BuildChecklistHistoryRow(
                        displaySub,
                        liveSub,
                        dispHist,
                        liveHist,
                        takeNumber,
                        year,
                        semGroup.Semester,
                        showStudentViewCol,
                        isLastRow: isLastHistRow));
                }
            }
        }

        var tableScroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
            Content = tableStack,
        };
        cardStack.Children.Add(tableScroller);

        card.Child = cardStack;
        return card;
    }

    private UIElement BuildChecklistSubjectRow(
        StudentChecklistSubjectDto subj,
        StudentChecklistSubjectDto liveSubj,
        int year,
        int semester,
        bool showStudentViewCol,
        bool isLastRow)
    {
        var grid = CreateChecklistTableGrid(showStudentViewCol);

        // Col 0: Code
        var codeTb = new TextBlock
        {
            Text = subj.Code,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
        };
        Grid.SetColumn(codeTb, 0);
        grid.Children.Add(codeTb);

        // Col 1: Title + SY/Sem subtitle (matching web lines 732-741)
        var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = subj.Title,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            TextWrapping = TextWrapping.Wrap,
        });
        if (subj.IsEnrolled && !string.IsNullOrWhiteSpace(subj.SchoolYear))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = $"SY {subj.SchoolYear} · Sem {subj.Semester ?? semester}",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        else if (!string.IsNullOrWhiteSpace(subj.Remarks))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = subj.Remarks,
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        // Col 2: Units (right-aligned; failed college subjects show 0 earned units)
        var isCollege = ChecklistGwa.IsCollegeStudentType(_detail?.StudentType);
        var policy = StudentManagementService.ToChecklistPolicy(_detail?.GradingConfig);
        var displayedUnits = ChecklistGwa.DisplayUnits(
            subj.Units,
            subj.Grade,
            subj.GradeSymbol,
            subj.GradeOutcome,
            subj.Status,
            subj.Classification,
            isCollege,
            policy);
        var failedCollegeUnits = isCollege && ChecklistGwa.IsFailed(
            subj.Grade,
            subj.GradeSymbol,
            subj.GradeOutcome,
            subj.Status,
            subj.Classification,
            policy);
        var unitsTb = new TextBlock
        {
            Text = $"{displayedUnits:0.#}",
            FontSize = 12.5,
            FontWeight = failedCollegeUnits ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = failedCollegeUnits ? BrushOf("KoDangerBrush") : BrushOf("TextFillColorPrimaryBrush"),
        };
        if (failedCollegeUnits)
        {
            ToolTipService.SetToolTip(unitsTb, $"0 units earned ({subj.Units:0.#} curriculum units) — failed");
        }
        Grid.SetColumn(unitsTb, 2);
        grid.Children.Add(unitsTb);

        // Col 3: Classification pill
        var classBadge = BuildClassificationBadge(subj.Classification, compact: false);
        Grid.SetColumn(classBadge, 3);
        grid.Children.Add(classBadge);

        // Col 4: Status badge (+ Retakes badge if history > 1)
        var statusFlow = new FlowWrapPanel { HorizontalSpacing = 5, VerticalSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        statusFlow.Children.Add(BuildGradeStatusBadge(subj));
        var retakeCount = (subj.History?.Count ?? 0) - 1;
        if (retakeCount > 0)
        {
            statusFlow.Children.Add(BuildOutlineTag(
                retakeCount == 1 ? "1 RETAKE" : $"{retakeCount} RETAKES",
                fontSize: 9.5));
        }
        Grid.SetColumn(statusFlow, 4);
        grid.Children.Add(statusFlow);

        // Col 5: Admin Grade / Student Grade
        var displayGrade = !string.IsNullOrWhiteSpace(subj.GradeSymbol) ? subj.GradeSymbol : subj.Grade;
        FrameworkElement gradeCell;
        if (HasDisplayGrade(displayGrade))
        {
            var passes = GradePassesSubject(subj.Grade, subj.GradeSymbol, subj.GradeOutcome, subj.Classification);
            gradeCell = new TextBlock
            {
                Text = displayGrade,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
                Foreground = passes ? BrushOf("KoSuccessBrush") : BrushOf("KoDangerBrush"),
            };
        }
        else
        {
            gradeCell = new TextBlock
            {
                Text = "—",
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            };
        }
        Grid.SetColumn(gradeCell, 5);
        grid.Children.Add(gradeCell);

        // Col 6: Student View (Admin mode only)
        if (showStudentViewCol)
        {
            var visBadge = BuildVisibilityBadge(liveSubj.Visibility, liveSubj.IsEnrolled);
            Grid.SetColumn(visBadge, 6);
            grid.Children.Add(visBadge);
        }

        var rowBtn = new Button
        {
            Style = (Style)Resources["KoChecklistRowButtonStyle"],
            BorderThickness = isLastRow ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Content = grid,
        };
        var tooltipText = !string.IsNullOrWhiteSpace(liveSubj.Remarks)
            ? $"{liveSubj.Code} — {liveSubj.Title}\n{liveSubj.Remarks}\nClick to edit subject grade or enrollment record."
            : $"{liveSubj.Code} — {liveSubj.Title}\nClick to edit subject grade or enrollment record.";
        ToolTipService.SetToolTip(rowBtn, tooltipText);
        AutomationProperties.SetName(rowBtn, $"{subj.Code} {subj.Title}");
        rowBtn.Click += async (_, _) => await OpenSubjectGradeDialogAsync(liveSubj, year, semester);

        return rowBtn;
    }

    private UIElement BuildChecklistHistoryRow(
        StudentChecklistSubjectDto subj,
        StudentChecklistSubjectDto liveSubj,
        StudentChecklistHistoryDto history,
        StudentChecklistHistoryDto liveHistory,
        int takeNumber,
        int year,
        int semester,
        bool showStudentViewCol,
        bool isLastRow)
    {
        var grid = CreateChecklistTableGrid(showStudentViewCol);

        // Col 0: Indented dot + Code
        var codeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Padding = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        codeRow.Children.Add(new Border
        {
            Width = 5,
            Height = 5,
            CornerRadius = new CornerRadius(3),
            Background = BrushOf("TextFillColorTertiaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        codeRow.Children.Add(new TextBlock
        {
            Text = subj.Code,
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(codeRow, 0);
        grid.Children.Add(codeRow);

        // Col 1: Take badge + italic title & term
        var titleFlow = new FlowWrapPanel { HorizontalSpacing = 6, VerticalSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
        titleFlow.Children.Add(BuildOutlineTag($"Take {takeNumber}", fontSize: 10.5, semiBold: true));
        titleFlow.Children.Add(new TextBlock
        {
            Text = $"{subj.Title} - SY {history.SchoolYear ?? "—"} (Sem {history.Semester ?? semester})",
            FontSize = 12,
            FontStyle = Windows.UI.Text.FontStyle.Italic,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(titleFlow, 1);
        grid.Children.Add(titleFlow);

        // Col 2: Units (failed college attempts show 0 earned units)
        var isCollege = ChecklistGwa.IsCollegeStudentType(_detail?.StudentType);
        var policy = StudentManagementService.ToChecklistPolicy(_detail?.GradingConfig);
        var historyClassification = string.IsNullOrWhiteSpace(history.Classification) ? subj.Classification : history.Classification;
        var historyDisplayedUnits = ChecklistGwa.DisplayUnits(
            subj.Units,
            history.Grade,
            history.GradeSymbol,
            history.GradeOutcome,
            null,
            historyClassification,
            isCollege,
            policy);
        var historyFailedUnits = isCollege && ChecklistGwa.IsFailed(
            history.Grade,
            history.GradeSymbol,
            history.GradeOutcome,
            null,
            historyClassification,
            policy);
        var unitsTb = new TextBlock
        {
            Text = $"{historyDisplayedUnits:0.#}",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = historyFailedUnits ? BrushOf("KoDangerBrush") : BrushOf("TextFillColorSecondaryBrush"),
            Opacity = historyFailedUnits ? 0.85 : 1.0,
        };
        if (historyFailedUnits)
        {
            ToolTipService.SetToolTip(unitsTb, $"0 units earned ({subj.Units:0.#} curriculum units) — failed");
        }
        Grid.SetColumn(unitsTb, 2);
        grid.Children.Add(unitsTb);

        // Col 3: Classification
        var classBadge = BuildClassificationBadge(history.Classification, compact: true);
        Grid.SetColumn(classBadge, 3);
        grid.Children.Add(classBadge);

        // Col 4: Remarks
        var remTb = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(history.Remarks) ? "No remarks" : history.Remarks,
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(remTb, 4);
        grid.Children.Add(remTb);

        // Col 5: Grade
        var histGrade = !string.IsNullOrWhiteSpace(history.GradeSymbol) ? history.GradeSymbol : history.Grade;
        FrameworkElement gradeCell;
        if (HasDisplayGrade(histGrade))
        {
            var passes = GradePassesSubject(history.Grade, history.GradeSymbol, history.GradeOutcome, historyClassification);
            gradeCell = new TextBlock
            {
                Text = histGrade,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
                Foreground = passes ? BrushOf("KoSuccessBrush") : BrushOf("KoDangerBrush"),
                Opacity = 0.85,
            };
        }
        else
        {
            gradeCell = new TextBlock
            {
                Text = "-",
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            };
        }
        Grid.SetColumn(gradeCell, 5);
        grid.Children.Add(gradeCell);

        // Col 6: Visibility (Admin mode only)
        if (showStudentViewCol)
        {
            var visBadge = BuildVisibilityBadge(liveHistory.Visibility, isEnrolled: true);
            Grid.SetColumn(visBadge, 6);
            grid.Children.Add(visBadge);
        }

        var rowBtn = new Button
        {
            Style = (Style)Resources["KoChecklistRowButtonStyle"],
            Background = BrushOf("KoSurfaceSubtleBrush"),
            Padding = new Thickness(14, 7, 14, 7),
            BorderThickness = isLastRow ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Content = grid,
        };
        AutomationProperties.SetName(rowBtn, $"{subj.Code} Take {takeNumber}");
        rowBtn.Click += async (_, _) => await OpenSubjectGradeDialogAsync(liveSubj, year, semester);
        return rowBtn;
    }

    private static Grid CreateChecklistTableGrid(bool showStudentViewCol)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 170 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(116) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        if (showStudentViewCol)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
        }
        return grid;
    }

    private void AddTableHeaderCell(Grid headerGrid, int col, string text, HorizontalAlignment alignment = HorizontalAlignment.Left)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(tb, col);
        headerGrid.Children.Add(tb);
    }

    private UIElement BuildGwaSummaryBarContent(
        string label,
        ChecklistGwaSummary stats)
    {
        var flow = new FlowWrapPanel { HorizontalSpacing = 16, VerticalSpacing = 4 };
        flow.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var gwaCluster = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        gwaCluster.Children.Add(new TextBlock
        {
            Text = "GWA",
            FontSize = 11,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        gwaCluster.Children.Add(new TextBlock
        {
            Text = FormatChecklistGwa(stats.Gwa, stats.DecimalPlaces),
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
            Foreground = GetGwaToneBrush(stats.Gwa),
            VerticalAlignment = VerticalAlignment.Center,
        });
        ToolTipService.SetToolTip(gwaCluster, ChecklistGwaExplanation);
        flow.Children.Add(gwaCluster);

        flow.Children.Add(new TextBlock
        {
            Text = $"{stats.GradedCount}/{stats.TotalCount} subjects graded",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        flow.Children.Add(new TextBlock
        {
            Text = $"{stats.EarnedUnits:0.##}/{stats.TotalUnits:0.##} units earned",
            FontSize = 12,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (stats.ExcludedFromGwaCount > 0)
        {
            flow.Children.Add(new TextBlock
            {
                Text = $"({stats.ExcludedFromGwaCount} excl. from GWA)",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        return flow;
    }

    private const string ChecklistGwaExplanation =
        "GWA = sum of (grade \u00D7 units) divided by the total units of GWA-eligible subjects with recorded grades.";

    private static string FormatChecklistGwa(double? gwa, int decimalPlaces = 2)
    {
        if (!gwa.HasValue) return "Not available";
        var places = Math.Clamp(decimalPlaces, 0, 6);
        var format = places == 0 ? "0" : $"0.{new string('0', places)}";
        return gwa.Value.ToString(format, CultureInfo.InvariantCulture);
    }

    private Brush GetGwaToneBrush(double? gwa)
    {
        if (!gwa.HasValue) return BrushOf("TextFillColorSecondaryBrush");
        return StudentManagementService.IsPassingGrade(gwa.Value.ToString(CultureInfo.InvariantCulture), _detail?.GradingConfig)
            ? BrushOf("KoSuccessBrush")
            : BrushOf("KoDangerBrush");
    }

    private Border BuildClassificationBadge(string? classification, bool compact)
    {
        var normalized = string.IsNullOrWhiteSpace(classification) ? "internal" : classification.Trim().ToLowerInvariant();
        var (label, bg, fg) = normalized switch
        {
            "credited" => ("Credited", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
            "non_credited" => ("Non credited", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
            _ => ("Internal", BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
        };

        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(10),
            Padding = compact ? new Thickness(7, 1, 7, 2) : new Thickness(8, 2, 8, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = label,
                FontSize = compact ? 10 : 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fg,
            },
        };
    }

    private Border BuildGradeStatusBadge(StudentChecklistSubjectDto subj)
    {
        var outcome = (subj.GradeOutcome ?? string.Empty).Trim().ToLowerInvariant();
        var displayGrade = !string.IsNullOrWhiteSpace(subj.GradeSymbol) ? subj.GradeSymbol : subj.Grade;

        string label;
        Brush bg;
        Brush fg;
        Brush? border = null;

        if (outcome is "withdrawn" or "dropped")
        {
            label = outcome == "withdrawn" ? "Withdrawn" : "Dropped";
            bg = ChecklistDangerSolidBgBrush;
            fg = ChecklistWhiteBrush;
        }
        else if (outcome is "pass" or "passed")
        {
            label = "Passed";
            bg = ChecklistPassedBgBrush;
            fg = ChecklistWhiteBrush;
        }
        else if (outcome is "fail" or "failed")
        {
            label = "Failed";
            bg = ChecklistDangerSolidBgBrush;
            fg = ChecklistWhiteBrush;
        }
        else if (outcome == "incomplete")
        {
            label = "Incomplete";
            bg = BrushOf("KoSurfaceSubtleBrush");
            fg = BrushOf("TextFillColorPrimaryBrush");
            border = BrushOf("KoHairlineBorderBrush");
        }
        else if (HasDisplayGrade(displayGrade))
        {
            var resolved = ChecklistGwa.ResolveOutcome(
                subj.Grade,
                subj.GradeSymbol,
                subj.GradeOutcome,
                subj.Status,
                subj.Classification,
                StudentManagementService.ToChecklistPolicy(_detail?.GradingConfig));
            var gUpper = displayGrade!.Trim().ToUpperInvariant();
            if (resolved == "incomplete" || gUpper == "INC")
            {
                label = "Incomplete";
                bg = BrushOf("KoSurfaceSubtleBrush");
                fg = BrushOf("TextFillColorPrimaryBrush");
                border = BrushOf("KoHairlineBorderBrush");
            }
            else if (resolved == "dropped" || gUpper is "DRP" or "W")
            {
                label = gUpper == "W" ? "Withdrawn" : "Dropped";
                bg = ChecklistDangerSolidBgBrush;
                fg = ChecklistWhiteBrush;
            }
            else if (resolved == "pass")
            {
                label = "Passed";
                bg = ChecklistPassedBgBrush;
                fg = ChecklistWhiteBrush;
            }
            else
            {
                label = "Failed";
                bg = ChecklistDangerSolidBgBrush;
                fg = ChecklistWhiteBrush;
            }
        }
        else
        {
            var st = (subj.Status ?? "Not Completed").Trim();
            if (st.Equals("Completed", StringComparison.OrdinalIgnoreCase) || st.Equals("Passed", StringComparison.OrdinalIgnoreCase))
            {
                label = "Passed";
                bg = ChecklistPassedBgBrush;
                fg = ChecklistWhiteBrush;
            }
            else if (st.Equals("Failed", StringComparison.OrdinalIgnoreCase))
            {
                label = "Failed";
                bg = ChecklistDangerSolidBgBrush;
                fg = ChecklistWhiteBrush;
            }
            else if (st.Equals("In Progress", StringComparison.OrdinalIgnoreCase))
            {
                label = "In Progress";
                bg = BrushOf("KoSurfaceSubtleBrush");
                fg = BrushOf("TextFillColorPrimaryBrush");
                border = BrushOf("KoHairlineBorderBrush");
            }
            else
            {
                label = string.IsNullOrWhiteSpace(st) ? "Not Completed" : st;
                bg = ChecklistTransparentBrush;
                fg = BrushOf("TextFillColorSecondaryBrush");
                border = BrushOf("KoHairlineBorderBrush");
            }
        }

        return new Border
        {
            Background = bg,
            BorderBrush = border ?? ChecklistTransparentBrush,
            BorderThickness = new Thickness(border is not null ? 1 : 0),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = label,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fg,
            },
        };
    }

    private FrameworkElement BuildVisibilityBadge(StudentSubjectVisibilityDto? visibility, bool isEnrolled)
    {
        if (!isEnrolled || visibility is null)
        {
            return new TextBlock
            {
                Text = "—",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var state = (visibility.State ?? string.Empty).ToLowerInvariant();
        Border badge = state switch
        {
            "visible" => BuildIconBadge("\uE7B3", "Visible", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"), BrushOf("KoSuccessBrush")),
            "modified" => BuildIconBadge(
                "\uE7BA",
                $"Sees {visibility.StudentGradeSymbol ?? visibility.StudentGrade ?? "old"}",
                BrushOf("KoWarningSoftBrush"),
                BrushOf("KoWarningBrush"),
                BrushOf("KoWarningBrush")),
            "blocked_by_hold" => BuildIconBadge("\uEA18", "Blocked by hold", ChecklistDangerSolidBgBrush, ChecklistWhiteBrush, null),
            "awaiting_clearance" => BuildIconBadge("\uE72E", "Awaiting clearance", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")),
            "draft" or "unpublished" => BuildIconBadge("\uED1A", "Draft · Hidden", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoHairlineBorderBrush")),
            _ => BuildIconBadge(null, "Not graded", ChecklistTransparentBrush, BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoHairlineBorderBrush")),
        };

        if (!string.IsNullOrWhiteSpace(visibility.Reason))
        {
            ToolTipService.SetToolTip(badge, visibility.Reason);
        }

        return badge;
    }

    private static Border BuildIconBadge(string? glyph, string text, Brush bg, Brush fg, Brush? borderBrush)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            content.Children.Add(new FontIcon
            {
                Glyph = glyph,
                FontSize = 10,
                Foreground = fg,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        return new Border
        {
            Background = bg,
            BorderBrush = borderBrush ?? ChecklistTransparentBrush,
            BorderThickness = new Thickness(borderBrush is not null ? 1 : 0),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = content,
        };
    }

    private Border BuildOutlineTag(string text, double fontSize = 10, bool semiBold = false) => new()
    {
        Background = BrushOf("KoSurfaceCardBrush"),
        BorderBrush = BrushOf("KoHairlineBorderBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(5, 1, 5, 2),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            FontWeight = semiBold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        },
    };

    private void StyleSegmentedToggleButton(Button btn, TextBlock text, FontIcon? icon, bool isActive)
    {
        btn.Background = isActive ? BrushOf("KoSurfaceCardBrush") : ChecklistTransparentBrush;
        btn.BorderBrush = isActive ? BrushOf("KoHairlineBorderBrush") : ChecklistTransparentBrush;
        text.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
        var fg = isActive ? BrushOf("TextFillColorPrimaryBrush") : BrushOf("TextFillColorSecondaryBrush");
        text.Foreground = fg;
        if (icon is not null)
        {
            icon.Foreground = fg;
        }
    }

    private void UpdateFilterChipStyle(Button btn, bool active)
    {
        btn.Background = active ? BrushOf("KoPrimaryButtonBgBrush") : BrushOf("KoSurfaceCardBrush");
        btn.Foreground = active ? BrushOf("KoPrimaryButtonFgBrush") : BrushOf("TextFillColorPrimaryBrush");
        btn.BorderBrush = active ? ChecklistTransparentBrush : BrushOf("KoHairlineBorderBrush");
        btn.BorderThickness = new Thickness(active ? 0 : 1);
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        btn.FontSize = 12;
    }

    private static bool HasDisplayGrade(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() != "-" && value.Trim() != "—";

    private bool GradePassesSubject(string? grade, string? symbol, string? outcome, string? classification = null) =>
        ChecklistGwa.IsPassing(
            grade,
            symbol,
            outcome,
            classification: classification,
            policy: StudentManagementService.ToChecklistPolicy(_detail?.GradingConfig));

    private static StudentChecklistSubjectDto ToStudentPreviewSubject(StudentChecklistSubjectDto subject)
    {
        var vis = subject.Visibility;
        var visible = vis?.IsVisibleToStudent == true;
        var (studentGrade, studentSymbol) = ChecklistGwa.PublishedGrade(visible, vis?.StudentGrade, vis?.StudentGradeSymbol);
        var displayGrade = string.IsNullOrWhiteSpace(studentSymbol) ? studentGrade : studentSymbol;
        var studentOutcome = visible ? vis!.StudentGradeOutcome : null;
        var studentStatus = !subject.IsEnrolled
            ? "Not Completed"
            : HasDisplayGrade(displayGrade)
                ? subject.Status
                : "In Progress";

        var mappedHistory = (subject.History ?? []).Select(h =>
        {
            var hVis = h.Visibility;
            var hVisible = hVis?.IsVisibleToStudent == true;
            var (hGrade, hSymbol) = ChecklistGwa.PublishedGrade(hVisible, hVis?.StudentGrade, hVis?.StudentGradeSymbol);
            return h with
            {
                Grade = hGrade,
                GradeSymbol = hSymbol,
                GradeOutcome = hVisible ? hVis!.StudentGradeOutcome : null,
                Remarks = hVisible ? hVis!.StudentRemarks : null,
            };
        }).ToList();

        return subject with
        {
            Grade = studentGrade,
            GradeQualityPoints = null,
            GradeSymbol = studentSymbol,
            GradeOutcome = studentOutcome,
            Remarks = visible ? vis!.StudentRemarks : null,
            Status = studentStatus,
            History = mappedHistory,
        };
    }

    private bool MatchesChecklistFilter(StudentChecklistSubjectDto s)
    {
        if (_checklistFilter == "all") return true;
        if (!s.IsEnrolled || s.Visibility is null) return false;
        var state = (s.Visibility.State ?? string.Empty).ToLowerInvariant();
        return _checklistFilter switch
        {
            "needs_publish" => state is "draft" or "unpublished" or "modified",
            "awaiting_clearance" => state is "awaiting_clearance" or "blocked_by_hold",
            "missing_grade" => state is "no_grade" or "in_progress",
            "visible" => state == "visible",
            _ => true,
        };
    }

    private static string GetChecklistYearLabel(int year) => year switch
    {
        1 => "1st Year",
        2 => "2nd Year",
        3 => "3rd Year",
        4 => "4th Year",
        11 => "Grade 11",
        12 => "Grade 12",
        _ => $"{year}th Year",
    };

    private static string GetChecklistSemesterLabel(int semester) => semester switch
    {
        1 => "1st Semester",
        2 => "2nd Semester",
        3 => "Summer",
        _ => $"Semester {semester}",
    };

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
        var clearBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(9, 0, 9, 0),
            Content = SemanticIconHelper.CreateActionContent("Manage Clearance", "\uE73E", SemanticIconTone.Amber, 11, 11.5, spacing: 5),
        };
        clearBtn.Click += async (_, _) => await OpenManageClearanceDialogAsync(p);
        actions.Children.Add(clearBtn);

        var publishLabel = p.PublishedAt is not null
            ? (p.HasChanges ? "Republish Changes" : "Republish")
            : (p.Missing > 0 ? "Force Publish Available" : "Publish Grades");
        var pubBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Children =
                {
                    new FontIcon { Glyph = "\uE898", FontSize = 11 },
                    new TextBlock { Text = publishLabel, FontSize = 11.5 },
                },
            },
            Style = (Style)Application.Current.Resources["AccentButtonStyle"],
        };
        pubBtn.Click += async (_, _) => await OpenPublishGradesDialogAsync(p, force: p.Missing > 0);
        actions.Children.Add(pubBtn);

        if (p.PublishedAt is not null)
        {
            var unpubBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                Content = SemanticIconHelper.CreateActionContent("Unpublish", "\uE711", SemanticIconTone.Rose, 11, 11.5, spacing: 5),
            };
            unpubBtn.Click += async (_, _) => await OpenUnpublishGradesDialogAsync(p);
            actions.Children.Add(unpubBtn);

            var retryBtn = new Button
            {
                Height = 28,
                Padding = new Thickness(9, 0, 9, 0),
                Content = SemanticIconHelper.CreateActionContent("Retry Notify", "\uE72C", SemanticIconTone.Cyan, 11, 11.5, spacing: 5),
            };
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
                var prevBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Content = SemanticIconHelper.CreateActionContent("Preview", "\uE7B3", SemanticIconTone.Purple, 11, 11.5, spacing: 5),
                };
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

                var delBtn = new Button
                {
                    Height = 26,
                    Padding = new Thickness(8, 0, 8, 0),
                    Content = SemanticIconHelper.CreateActionContent("Delete", "\uE74D", SemanticIconTone.Rose, 11, 11.5, spacing: 5),
                };
                var capturedDyn = dyn;
                delBtn.Click += async (_, _) =>
                {
                    if (!await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        "Delete Supporting Document?",
                        $"Permanently delete \"{capturedDyn.Type}\" ({capturedDyn.FileName}) from this student's vault?",
                        "Delete Document",
                        isDanger: true))
                    {
                        return;
                    }

                    await ActionModalHelper.RunButtonBusyAsync(delBtn, "Deleting...", async () =>
                    {
                        using var progress = _feedback.BeginProgress("Deleting Document", $"Removing {capturedDyn.Type}...");
                        var res = await _studentService.DeleteDynamicDocumentAsync(_studentId, capturedDyn.Id);
                        if (res.IsSuccess)
                        {
                            var msg = $"Deleted {capturedDyn.Type}.";
                            progress.CompleteSuccess("Document Deleted", msg);
                            SetLocalBanner(InfoBarSeverity.Success, msg);
                            await LoadAllAsync();
                        }
                        else
                        {
                            var err = res.ErrorMessage ?? "Could not delete document.";
                            progress.CompleteError("Delete Failed", err);
                            SetLocalBanner(InfoBarSeverity.Error, err);
                        }
                    });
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
            var prevBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                Content = SemanticIconHelper.CreateActionContent("Preview", "\uE7B3", SemanticIconTone.Purple, 11, 11.5, spacing: 5),
            };
            prevBtn.Click += async (_, _) => await PreviewDocumentUrlAsync(
                slot.PreviewUrl ?? StudentManagementService.BuildFixedDocumentPreviewUrl(d.Id, slot.Key, preview: true),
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
            var verifyBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                Content = SemanticIconHelper.CreateActionContent("Verify", "\uE73E", SemanticIconTone.Emerald, 11, 11.5, spacing: 5),
            };
            verifyBtn.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "verify", null, true, slot.FileRevision);
            actions.Children.Add(verifyBtn);
        }

        if (slot.Status is "pending_review" or "verified" || slot.HasFile)
        {
            var rejBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                Content = SemanticIconHelper.CreateActionContent("Reject", "\uE711", SemanticIconTone.Rose, 11, 11.5, spacing: 5),
            };
            rejBtn.Click += async (_, _) => await OpenRejectDocumentDialogAsync(slot);
            actions.Children.Add(rejBtn);
        }

        var physBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            Content = SemanticIconHelper.CreateActionContent("Physical", "\uE8A5", SemanticIconTone.Indigo, 11, 11.5, spacing: 5),
        };
        physBtn.Click += async (_, _) => await ReviewSlotAsync(slot.Key, "physical", null, false);
        actions.Children.Add(physBtn);

        var uploadBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            Content = SemanticIconHelper.CreateActionContent(slot.HasFile ? "Replace" : "Upload", "\uE898", SemanticIconTone.Cyan, 11, 11.5, spacing: 5),
        };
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
                Text = $"{log.OldStudentId} → {log.NewStudentId} · by {log.ChangedBy} on {log.ChangedAt}{(log.IsUndone ? " · Reverted" : "")}",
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

                var relBtn = new Button
                {
                    Height = 24,
                    Padding = new Thickness(8, 0, 8, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Content = SemanticIconHelper.CreateActionContent("Release Hold", "\uE785", SemanticIconTone.Emerald, 10.5, 11, spacing: 5),
                };
                var capturedHold = h;
                relBtn.Click += async (_, _) =>
                {
                    if (!await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        "Release Student Hold?",
                        $"Release hold \"{capturedHold.Title}\" on this student record?",
                        "Release Hold"))
                    {
                        return;
                    }

                    await ActionModalHelper.RunButtonBusyAsync(relBtn, "Releasing...", async () =>
                    {
                        using var progress = _feedback.BeginProgress("Releasing Hold", $"Clearing \"{capturedHold.Title}\"...");
                        var res = await _studentService.ReleaseHoldAsync(_studentId, capturedHold.Id);
                        if (res.IsSuccess)
                        {
                            var msg = res.Data ?? $"Hold \"{capturedHold.Title}\" released.";
                            progress.CompleteSuccess("Hold Released", msg);
                            SetLocalBanner(InfoBarSeverity.Success, msg);
                            await LoadAllAsync();
                        }
                        else
                        {
                            var err = res.ErrorMessage ?? "Could not release hold.";
                            progress.CompleteError("Release Failed", err);
                            SetLocalBanner(InfoBarSeverity.Error, err);
                        }
                    });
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
        if (forceNonCredited)
        {
            classCombo.Items.Add(new ComboBoxItem { Content = "Non-Credited External Subject", Tag = "non_credited" });
        }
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
        var extUnitsBox = new NumberBox { Header = "Units", Minimum = 0, Maximum = 255, Value = history.FirstOrDefault()?.ExternalSubjectUnits ?? double.NaN };
        Grid.SetColumn(extCodeBox, 0);
        Grid.SetColumn(extTitleBox, 1);
        Grid.SetColumn(extUnitsBox, 2);
        extRow.Children.Add(extCodeBox);
        extRow.Children.Add(extTitleBox);
        extRow.Children.Add(extUnitsBox);
        extPanel.Children.Add(extSchoolBox);
        extPanel.Children.Add(extRow);
        root.Children.Add(extPanel);

        string? SelectedAttemptId()
        {
            if (takeCombo is null) return subject?.EnrollmentId;
            var id = (takeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            return id == "__NEW__" ? null : id;
        }

        var saveError = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false };
        root.Children.Add(saveError);

        void SyncExtVisibility()
        {
            var cls = (classCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "internal";
            extPanel.Visibility = cls is "credited" or "non_credited" ? Visibility.Visible : Visibility.Collapsed;
        }
        SyncExtVisibility();
        classCombo.SelectionChanged += (_, _) => SyncExtVisibility();

        void LoadAttempt()
        {
            var attemptId = SelectedAttemptId();
            var selected = history.FirstOrDefault(row => row.Id == attemptId);
            var isNew = string.IsNullOrWhiteSpace(attemptId);
            var useSymbol = string.Equals(d.GradingConfig?.InputType, "symbol", StringComparison.OrdinalIgnoreCase);

            var grade = selected is not null
                ? (useSymbol ? selected.GradeSymbol ?? selected.Grade : selected.Grade)
                : (useSymbol ? subject?.GradeSymbol ?? subject?.Grade : subject?.Grade);
            gradeBox.Text = isNew ? "" : grade ?? "";
            remarksBox.Text = isNew ? "" : selected is not null ? selected.Remarks ?? "" : subject?.Remarks ?? "";
            syBox.Text = isNew ? d.CurrentSchoolYear ?? "" : selected?.SchoolYear ?? subject?.SchoolYear ?? "";
            semCombo.SelectedIndex = Math.Clamp(((isNew ? defaultSemester : selected?.Semester ?? subject?.Semester ?? defaultSemester) - 1), 0, 2);
            yrNum.Value = isNew ? defaultYear : selected?.AcademicYear ?? subject?.AcademicYear ?? defaultYear;
            classCombo.SelectedIndex = forceNonCredited ? 2
                : !isNew && (selected?.Classification ?? subject?.Classification) == "credited" ? 1 : 0;
            extSchoolBox.Text = selected?.SchoolName ?? (isNew ? d.CollegeSchool : null) ?? "";
            extCodeBox.Text = selected?.ExternalSubjectCode ?? "";
            extTitleBox.Text = selected?.ExternalSubjectTitle ?? "";
            extUnitsBox.Value = selected?.ExternalSubjectUnits ?? double.NaN;
            // Existing attempts stay in their recorded term; create a new attempt for a different term.
            syBox.IsReadOnly = !isNew;
            semCombo.IsEnabled = isNew;
            saveError.IsOpen = false;
        }

        LoadAttempt();
        if (takeCombo is not null)
        {
            takeCombo.SelectionChanged += (_, _) => LoadAttempt();
        }

        var canDelete = !string.IsNullOrWhiteSpace(SelectedAttemptId());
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

        if (takeCombo is not null)
        {
            takeCombo.SelectionChanged += (_, _) => dialog.SecondaryButtonText =
                string.IsNullOrWhiteSpace(SelectedAttemptId()) ? "" : "Remove Enrollment";
        }

        ApiResult<string>? saved = null;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;
            saveError.IsOpen = false;
            try
            {
                var existingRecId = SelectedAttemptId();
                var classification = (classCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "internal";
                var isExternal = classification != "internal";
                var req = new SaveSubjectGradeRequest(
                    EnrollmentRecordId: existingRecId,
                    IsNewRecord: string.IsNullOrWhiteSpace(existingRecId),
                    Grade: AsOptional(gradeBox.Text),
                    Remarks: AsOptional(remarksBox.Text),
                    Classification: classification,
                    SchoolName: isExternal ? AsOptional(extSchoolBox.Text) : null,
                    ExternalSubjectCode: isExternal ? AsOptional(extCodeBox.Text) : null,
                    ExternalSubjectTitle: isExternal ? AsOptional(extTitleBox.Text) : null,
                    ExternalSubjectUnits: isExternal && double.IsFinite(extUnitsBox.Value) ? extUnitsBox.Value : null,
                    SchoolYear: AsOptional(syBox.Text),
                    Semester: (semCombo.SelectedItem as ComboBoxItem)?.Tag is int semester ? semester : defaultSemester,
                    AcademicYear: double.IsNaN(yrNum.Value) ? defaultYear : (int)yrNum.Value);
                saved = await _studentService.SaveSubjectGradeAsync(d.Id, subject?.Id ?? "non_credited", req);
                if (!saved.IsSuccess)
                {
                    args.Cancel = true;
                    saveError.Message = saved.ErrorMessage ?? "Could not save the subject record.";
                    saveError.IsOpen = true;
                }
            }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                dialog.IsSecondaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        static string? AsOptional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary && SelectedAttemptId() is { } recId)
        {
            var delRes = await _studentService.RemoveSubjectEnrollmentAsync(_studentId, recId);
            ShowBanner(delRes.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error, delRes.IsSuccess ? (delRes.Data ?? "Removed.") : (delRes.ErrorMessage ?? "Delete failed."));
            if (delRes.IsSuccess) await LoadAllAsync();
            return;
        }

        if (result == ContentDialogResult.Primary && saved?.IsSuccess == true)
        {
            await LoadAllAsync();
            ShowBanner(InfoBarSeverity.Success, saved.Data ?? "Subject record saved.");
        }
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

    private async Task ReviewSlotAsync(string slotKey, string action, string? reason, bool notify, string? fileRevision = null)
    {
        var res = await _studentService.ReviewDocumentSlotAsync(_studentId, slotKey, action, reason, notify, expectedFileRevision: fileRevision);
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
        try
        {
            var file = await PickFileAsync();
            if (file is null) return;
            using var progress = _feedback.BeginProgress("Uploading Document", $"Uploading {file.Name}...");
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var res = await _studentService.UploadFixedDocumentAsync(_studentId, slotKey, file.Name, bytes, file.ContentType);
            if (res.IsSuccess)
            {
                var msg = $"Uploaded & verified {file.Name}.";
                progress.CompleteSuccess("Document Uploaded", msg);
                SetLocalBanner(InfoBarSeverity.Success, msg);
                await LoadAllAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Upload failed.";
                progress.CompleteError("Upload Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read file for upload: {ex.Message}");
        }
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
        _selectedChecklistYear = null;
        ResetScheduleTermSelection();
        UpdateQueueNavigationUi();
        await LoadAllAsync();
    }

    private async void NextStudentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_queueIndex < 0 || _queueIndex >= _queueIds.Count - 1) return;
        _queueIndex++;
        _studentId = _queueIds[_queueIndex];
        _selectedChecklistYear = null;
        ResetScheduleTermSelection();
        UpdateQueueNavigationUi();
        await LoadAllAsync();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await LoadAllAsync(bypassCache: true);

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
        if (ActionModalHelper.TryCopyToClipboard(text))
        {
            ShowBanner(InfoBarSeverity.Informational, message);
        }
        else
        {
            ShowBanner(InfoBarSeverity.Warning, "Could not access the Windows clipboard right now.");
        }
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
        if (_detail is not { } detail) return;
        var changes = (detail.IdChanges ?? []).Where(change => !change.IsUndone && change.NewStudentId == detail.StudentId).ToList();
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
            .Where(s => s.IsEnrolled
                && (HasDisplayGrade(s.GradeSymbol ?? s.Grade) || !string.IsNullOrWhiteSpace(s.GradeOutcome))
                && GradePassesSubject(s.Grade, s.GradeSymbol, s.GradeOutcome, s.Classification))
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
        var enrollmentId = !string.IsNullOrWhiteSpace(_selectedScheduleEnrollmentId)
            ? _selectedScheduleEnrollmentId
            : _detail?.CurrentEnrollmentId;

        if (string.IsNullOrWhiteSpace(enrollmentId))
        {
            ShowBanner(InfoBarSeverity.Warning, "No term enrollment found for this student to sync class sections.");
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Syncing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Syncing Class Sections", $"Syncing class enrollment for {_detail?.FullName ?? "student"}...");
            var res = await _studentService.RetryClassEnrollmentAsync(_studentId, enrollmentId, force: true);
            if (res.IsSuccess)
            {
                var msg = res.Data ?? "Class enrollment synced.";
                progress.CompleteSuccess("Classes Synced", msg);
                SetLocalBanner(InfoBarSeverity.Success, msg);
                _studentService.InvalidateCaches();
                var preservedEnrollmentId = _selectedScheduleEnrollmentId;
                var preservedTermLabel = _selectedScheduleTermLabel;
                await LoadAllAsync(bypassCache: true);
                if (!string.IsNullOrWhiteSpace(preservedEnrollmentId)
                    && _detail is not null
                    && !string.Equals(preservedEnrollmentId, _detail.CurrentEnrollmentId, StringComparison.OrdinalIgnoreCase))
                {
                    var refreshed = await _studentService.GetTermScheduleClassesAsync(preservedEnrollmentId, bypassCache: true);
                    if (refreshed.IsSuccess && refreshed.Data is not null && _detail is not null)
                    {
                        _selectedScheduleEnrollmentId = preservedEnrollmentId;
                        _selectedScheduleTermLabel = preservedTermLabel;
                        _displayedScheduleClasses = refreshed.Data;
                        PopulateScheduleTermSelector(_detail);
                        RenderScheduleSection(_detail, _displayedScheduleClasses, preservedTermLabel ?? FormatTermSubtitle(_detail.CurrentSchoolYear, _detail.CurrentSemester), preservedEnrollmentId);
                    }
                }
            }
            else
            {
                var err = res.ErrorMessage ?? "Class enrollment sync failed.";
                progress.CompleteError("Sync Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        });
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
        try
        {
            var file = await PickFileAsync();
            if (file is null) return;

            using var progress = _feedback.BeginProgress("Uploading Document", $"Uploading {docType} ({file.Name})...");
            var bytes = await File.ReadAllBytesAsync(file.Path);
            var res = await _studentService.UploadDynamicDocumentAsync(_studentId, docType, file.Name, bytes, file.ContentType);
            if (res.IsSuccess)
            {
                var msg = $"Uploaded {docType} ({file.Name}).";
                progress.CompleteSuccess("Document Uploaded", msg);
                SetLocalBanner(InfoBarSeverity.Success, msg);
                await LoadAllAsync();
            }
            else
            {
                var err = res.ErrorMessage ?? "Upload failed.";
                progress.CompleteError("Upload Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read file for upload: {ex.Message}");
        }
    }

    private async void RemindMissingDocs_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(_studentId, out var numericId) || numericId <= 0)
        {
            ShowBanner(InfoBarSeverity.Error, "Cannot send reminder because this student record does not have a valid server ID.");
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Sending...", async () =>
        {
            using var progress = _feedback.BeginProgress("Sending Reminder", $"Notifying {_detail?.FullName ?? "student"} of missing documents...");
            var res = await _studentService.SendBulkDocumentRemindersAsync([numericId]);
            if (res.IsSuccess)
            {
                var msg = res.Data ?? "Missing-document reminder sent.";
                progress.CompleteSuccess("Reminder Sent", msg);
                SetLocalBanner(InfoBarSeverity.Success, msg);
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not send reminder.";
                progress.CompleteError("Reminder Failed", err);
                SetLocalBanner(InfoBarSeverity.Error, err);
            }
        });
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
        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var confirmBox = new TextBox { Header = "Type DELETE to permanently erase this student record", PlaceholderText = "DELETE", MinWidth = 360 };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(errBar);
        panel.Children.Add(confirmBox);
        var dlg = new ContentDialog
        {
            Title = "Permanently Delete Student",
            Content = panel,
            PrimaryButtonText = "Permanently Delete",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };
        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (!string.Equals(confirmBox.Text.Trim(), "DELETE", StringComparison.Ordinal))
            {
                args.Cancel = true;
                errBar.Message = "Type DELETE in uppercase to confirm permanent deletion.";
                errBar.IsOpen = true;
            }
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        using var progress = _feedback.BeginProgress("Deleting Student", $"Permanently deleting {_detail?.FullName ?? "student"}...");
        var res = await _studentService.ForceDeleteStudentAsync(_studentId);
        if (res.IsSuccess)
        {
            var msg = res.Data ?? "Student permanently deleted.";
            progress.CompleteSuccess("Student Deleted", msg);
            StudentPageFeedback.PendingResult = res;
            Frame.Navigate(typeof(StudentsPage));
        }
        else
        {
            var err = res.ErrorMessage ?? "Permanent deletion failed.";
            progress.CompleteError("Deletion Failed", err);
            SetLocalBanner(InfoBarSeverity.Error, err);
        }
    }

    // =========================================================================
    // OFFICIAL DOCUMENT PREVIEWS (TOR, SCHEDULE, SOA)
    // =========================================================================

    private async void PrintTor_Click(object sender, RoutedEventArgs e)
    {
        if (_detail is null) return;
        var allSubjects = (_detail.Checklist ?? []).SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).Where(s => s.IsEnrolled).ToList();
        var gwa = StudentManagementService.ComputeChecklistSummary(allSubjects, _detail.GradingConfig);
        var isCollege = ChecklistGwa.IsCollegeStudentType(_detail.StudentType);
        var policy = StudentManagementService.ToChecklistPolicy(_detail.GradingConfig);
        var lines = new List<string>
        {
            "OFFICIAL TRANSCRIPT OF RECORDS (TOR)",
            $"Student: {_detail.FullName} · ID: {_detail.StudentId} · LRN: {Fallback(_detail.Lrn)}",
            $"Program: {_detail.Program} — {_detail.ProgramTitle} · {_detail.YearLevel}",
            $"Cumulative GWA: {(gwa.Gwa.HasValue ? FormatChecklistGwa(gwa.Gwa, gwa.DecimalPlaces) : "—")} · Earned Units: {gwa.EarnedUnits:0.#}",
            "----------------------------------------------------------------------",
        };
        foreach (var s in allSubjects.Take(24))
        {
            var displayUnits = ChecklistGwa.DisplayUnits(s.Units, s.Grade, s.GradeSymbol, s.GradeOutcome, s.Status, s.Classification, isCollege, policy);
            lines.Add($"{s.Code,-10} {s.Title,-36} {displayUnits,4:0.#}u   Grade: {(string.IsNullOrWhiteSpace(s.GradeSymbol) ? s.Grade : s.GradeSymbol) ?? "IP",-6} {s.Remarks ?? ""}");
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
        var detail = _detail;
        var classes = _displayedScheduleClasses.Count > 0 || !string.Equals(_selectedScheduleEnrollmentId, detail.CurrentEnrollmentId, StringComparison.OrdinalIgnoreCase)
            ? _displayedScheduleClasses
            : (detail.EnrolledClasses ?? []);
        var termLabel = !string.IsNullOrWhiteSpace(_selectedScheduleTermLabel)
            ? _selectedScheduleTermLabel
            : FormatTermSubtitle(detail.CurrentSchoolYear, detail.CurrentSemester);

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Preparing...", async () =>
        {
            try
            {
                var doc = await _documentService.RenderStudentScheduleAsync(detail, classes, termLabel);
                var dlg = new DocumentPreviewDialog(doc) { XamlRoot = XamlRoot };
                await dlg.ShowAsync();
            }
            catch (Exception ex)
            {
                ShowBanner(InfoBarSeverity.Error, $"Could not generate study schedule PDF: {ex.Message}");
            }
        });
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

    private async Task<Windows.Storage.StorageFile?> PickFileAsync(bool imagesOnly = false)
    {
        var picker = new FileOpenPicker();
        if (!imagesOnly)
        {
            picker.FileTypeFilter.Add(".pdf");
        }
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

    private void SetLocalBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        SetLocalBanner(severity, message);
        _feedback.Show(severity, message);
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
