using System.Globalization;
using System.Net;
using System.Text.Json;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentFormPage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly AppSessionContext _session;
    private readonly OfflineStudentSyncService _offlineSync;
    private readonly AppFeedbackService _feedback;
    private StudentOptionsDto? _options;
    private List<CourseOptionDto> _allCourses = [];
    private StudentDetailDto? _editingDetail;
    private OfflineAccountScope? _editScope;
    private JsonElement _initialEditRequest;
    private StudentDraftStorageModel? _loadedDraft;

    private bool _isReady;
    private bool _isEdit;
    private string? _editStudentId;
    private int _sectionIndex;
    private bool _isSubmitting;

    private string _selectedStudentType = "college";
    private string _selectedGender = "Male";
    private string? _duplicateCandidateId;

    private string? _pendingPhotoFileName;
    private byte[]? _pendingPhotoBytes;
    private string? _pendingPhotoContentType;

    private static readonly string[] SectionTitles =
    [
        "Basic Identity",
        "Program & Level",
        "Contact & Family",
        "Prior Schooling",
        "Grants & Equity",
        "Photo & Portal",
    ];

    public StudentFormPage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _offlineSync = App.Services.GetRequiredService<OfflineStudentSyncService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        _isReady = true;

        ActualThemeChanged += (_, _) =>
        {
            SyncSectionPanels();
            SyncGenderPills();
            SyncStudentTypePills();
            UpdateLiveSummaryAndReadiness();
        };
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _editScope = OfflineAccountScope.Capture(_session);
        _editingDetail = null;

        if (e.Parameter is StudentFormNavArgs args)
        {
            _isEdit = args.IsEdit && !string.IsNullOrWhiteSpace(args.StudentId);
            _editStudentId = args.StudentId;
        }
        else
        {
            _isEdit = false;
            _editStudentId = null;
        }

        ConfigureModeUi();
        await LoadInitialDataAsync();
    }

    private void ConfigureModeUi()
    {
        HeaderTitleText.Text = _isEdit ? "Edit Student" : "New Student";
        SubmitButton.Content = _isEdit ? "Save Changes" : "Create Student";
        FooterSubmitButton.Content = _isEdit ? "Save Changes" : "Create Student";

        SwitchBatchButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        EditDocsButton.Visibility = _isEdit ? Visibility.Visible : Visibility.Collapsed;
        EditProfileButton.Visibility = _isEdit ? Visibility.Visible : Visibility.Collapsed;
        SaveDraftButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        SaveAndAddAnotherButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        CreateAndEnrollButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;

        ProvisionPortalSwitch.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        SendActivationRow.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        AutoIdToggle.IsOn = !_isEdit;
        ManualIdPanel.Visibility = _isEdit ? Visibility.Visible : Visibility.Collapsed;

        SyncGenderPills();
        SyncSectionPanels();
        UpdateLiveSummaryAndReadiness();
    }

    private async Task LoadInitialDataAsync()
    {
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;
        try
        {
            var optRes = await _studentService.GetOptionsAsync();
            if (optRes.IsSuccess && optRes.Data is not null)
            {
                _options = optRes.Data;
                PopulateOptionControls(_options);
            }

            if (_isEdit && !string.IsNullOrWhiteSpace(_editStudentId))
            {
                var detRes = await _studentService.GetStudentDetailAsync(_editStudentId, bypassCache: true, hydrateChecklist: false);
                if (detRes.IsSuccess && detRes.Data is not null)
                {
                    _editingDetail = detRes.Data;
                    HeaderTitleText.Text = $"Edit · {_editingDetail.FullName}";
                    PopulateFromDetail(_editingDetail);
                    _initialEditRequest = JsonSerializer.SerializeToElement(BuildUpdateRequest(), StudentManagementJsonContext.Default.UpdateStudentRequest);
                    if (_editScope is { } scope && _offlineSync.HasEdit(scope, _editingDetail.Id))
                    {
                        ShowBanner(InfoBarSeverity.Informational, "This student has a queued edit. Review it in Settings → Notifications & Cache.");
                    }
                    else if (_editingDetail.CachedAtUtc is { } cachedAt)
                    {
                        ShowBanner(InfoBarSeverity.Warning,
                            $"Cached profile from {cachedAt.LocalDateTime:MMM d, h:mm tt}. Offline saves support name, email, gender and remarks.");
                    }
                }
                else
                {
                    ShowBanner(InfoBarSeverity.Error, detRes.ErrorMessage ?? "Could not load student for editing.");
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(_options?.SuggestedStudentId))
                {
                    StudentIdBox.PlaceholderText = $"e.g. {_options.SuggestedStudentId}";
                    AutoIdHelperText.Text = $"Next available ID is {_options.SuggestedStudentId}. Turn off to type a custom ID.";
                }

                _loadedDraft = _studentService.TryLoadIntakeDraft();
                if (_loadedDraft is not null)
                {
                    DraftRecoveryBar.Message = $"Saved {_loadedDraft.SavedAt.LocalDateTime:MMM dd, h:mm tt} for {_loadedDraft.Payload.FirstName} {_loadedDraft.Payload.LastName}.";
                    DraftRecoveryBar.IsOpen = true;
                }
            }

            UpdateLiveSummaryAndReadiness();
        }
        finally
        {
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    private void PopulateOptionControls(StudentOptionsDto opt)
    {
        BuildStudentTypePills(opt.StudentTypes ?? [new("college", "College"), new("shs", "SHS"), new("jhs", "JHS"), new("elem", "Elem")]);
        FillCombo(StatusCombo, opt.Statuses ?? [new("enrolled", "Enrolled"), new("applicant", "Applicant"), new("pending", "Pending"), new("graduated", "Graduated"), new("inactive", "Inactive"), new("dropped", "Dropped")], "applicant");
        FillCombo(YearLevelCombo, opt.YearLevels ?? [new("1", "1st Year"), new("2", "2nd Year"), new("3", "3rd Year"), new("4", "4th Year")], "1");

        _allCourses = opt.Courses ?? [];
        PopulateCourseCombo(_allCourses, preserveSelectedId: null);

        FillCombo(ScholarshipTypeCombo, [new("", "None"), .. (opt.ScholarshipTypes ?? [])], "");
        FillCombo(OriginRegionCombo, [new("", "Select region"), .. (opt.Regions ?? [])], "");
        FillCombo(IncomeBracketCombo, [new("", "Not specified"), .. (opt.IncomeBrackets ?? [])], "");
        FillCombo(EmploymentStatusCombo, [new("", "Not specified"), .. (opt.EmploymentStatuses ?? [])], "");

        ReligionCombo.Items.Clear();
        foreach (var r in opt.Religions ?? [new("Roman Catholic", "Roman Catholic"), new("Christian", "Christian"), new("Islam", "Islam"), new("Iglesia ni Cristo", "Iglesia ni Cristo"), new("Other", "Other")])
        {
            ReligionCombo.Items.Add(r.Label);
        }
    }

    private void BuildStudentTypePills(List<KeyLabelOptionDto> types)
    {
        StudentTypePillsPanel.Children.Clear();
        foreach (var t in types.Take(4))
        {
            var shortLabel = t.Value.ToLowerInvariant() switch
            {
                "college" => "College",
                "shs" or "senior_high" => "SHS",
                "jhs" or "junior_high" => "JHS",
                "elem" or "elementary" => "Elem",
                "tesda" or "tvet" or "tesda_qualification" => "TESDA",
                _ => t.Label.Length > 10 ? t.Label[..10] : t.Label,
            };
            var capturedVal = t.Value;
            var btn = new Button
            {
                Height = 26,
                Padding = new Thickness(10, 0, 10, 0),
                BorderThickness = new Thickness(0),
                Content = new TextBlock { Text = shortLabel, FontSize = 11.5 },
                Tag = capturedVal,
            };
            ToolTipService.SetToolTip(btn, t.Label);
            btn.Click += (_, _) =>
            {
                _selectedStudentType = capturedVal;
                SyncStudentTypePills();
                UpdateLiveSummaryAndReadiness();
            };
            StudentTypePillsPanel.Children.Add(btn);
        }

        if (types.Count > 0 && !types.Any(t => string.Equals(t.Value, _selectedStudentType, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedStudentType = types[0].Value;
        }
        SyncStudentTypePills();
    }

    private void SyncStudentTypePills()
    {
        if (!_isReady) return;
        var primaryStyle = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        foreach (var child in StudentTypePillsPanel.Children)
        {
            if (child is Button btn && btn.Tag is string tag)
            {
                var isActive = string.Equals(tag, _selectedStudentType, StringComparison.OrdinalIgnoreCase);
                if (isActive)
                {
                    btn.ClearValue(Button.BackgroundProperty);
                    btn.Style = primaryStyle;
                }
                else
                {
                    btn.Style = null;
                    btn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }
            }
        }

        StudentTypeHelperText.Text = _selectedStudentType.ToLowerInvariant() switch
        {
            "shs" or "senior_high" => "Senior High mode: shows SHS strands, Grade 11–12 levels, and DepEd LRN.",
            "jhs" or "junior_high" => "Junior High mode: adapts to Grade 7–10 levels and Basic Ed checklist.",
            "elem" or "elementary" => "Elementary mode: adapts to Grade 1–6 levels and Basic Ed guardian defaults.",
            _ => "College mode: adapts to degree programs, 1st–4th Year levels, and CHED reporting.",
        };
    }

    private void SyncGenderPills()
    {
        if (!_isReady) return;
        var primaryStyle = (Style)Application.Current.Resources["KoPrimaryButtonStyle"];
        Button[] genderBtns = [GenderMaleBtn, GenderFemaleBtn, GenderOtherBtn];
        foreach (var btn in genderBtns)
        {
            var isActive = string.Equals(btn.Tag?.ToString(), _selectedGender, StringComparison.OrdinalIgnoreCase);
            if (isActive)
            {
                btn.ClearValue(Button.BackgroundProperty);
                btn.Style = primaryStyle;
            }
            else
            {
                btn.Style = null;
                btn.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            }
        }
    }

    private void GenderPill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string g)
        {
            _selectedGender = g;
            SyncGenderPills();
            UpdateLiveSummaryAndReadiness();
        }
    }

    private void PopulateCourseCombo(List<CourseOptionDto> courses, string? preserveSelectedId)
    {
        var currentTag = preserveSelectedId ?? SelectedTag(CourseCombo);
        CourseCombo.Items.Clear();
        var selIdx = 0;
        for (var i = 0; i < courses.Count; i++)
        {
            var c = courses[i];
            CourseCombo.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
            if (!string.IsNullOrWhiteSpace(currentTag) && string.Equals(c.Id, currentTag, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = i;
            }
        }
        if (CourseCombo.Items.Count > 0)
        {
            CourseCombo.SelectedIndex = selIdx;
        }
    }

    private void CourseSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!_isReady) return;
        var q = (sender.Text ?? string.Empty).Trim();
        var filtered = string.IsNullOrWhiteSpace(q)
            ? _allCourses
            : _allCourses.Where(c =>
                c.DisplayLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                || c.Code.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        PopulateCourseCombo(filtered.Count > 0 ? filtered : _allCourses, preserveSelectedId: null);
        UpdateLiveSummaryAndReadiness();
    }

    private static void FillCombo(ComboBox combo, List<KeyLabelOptionDto> items, string defaultValue)
    {
        combo.Items.Clear();
        var selIdx = 0;
        var idx = 0;
        foreach (var item in items)
        {
            combo.Items.Add(new ComboBoxItem { Content = item.Label, Tag = item.Value });
            if (string.Equals(item.Value, defaultValue, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = idx;
            }
            idx++;
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = selIdx;
    }

    private static void SelectByTag(ComboBox combo, string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return;
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
    }

    private static string SelectedTag(ComboBox combo, string fallback = "") =>
        (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? fallback;

    private string? GetBirthDateIso() =>
        BirthDatePicker.Date?.DateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private void SetBirthDateFromString(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            BirthDatePicker.Date = parsed;
        }
        else
        {
            BirthDatePicker.Date = null;
        }
        UpdateAgePill();
    }

    // =========================================================================
    // Populate Form from Existing Detail / Saved Draft
    // =========================================================================

    private void PopulateFromDetail(StudentDetailDto d)
    {
        _selectedStudentType = string.IsNullOrWhiteSpace(d.StudentType) ? "college" : d.StudentType;
        SyncStudentTypePills();
        SelectByTag(StatusCombo, d.StatusKey);
        SelectByTag(YearLevelCombo, d.AcademicYear.ToString(CultureInfo.InvariantCulture));
        SelectByTag(CourseCombo, d.CourseId);

        AutoIdToggle.IsOn = string.IsNullOrWhiteSpace(d.StudentId);
        ManualIdPanel.Visibility = AutoIdToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
        StudentIdBox.Text = d.StudentId;
        LrnBox.Text = d.Lrn;
        FirstNameBox.Text = d.FirstName;
        MiddleNameBox.Text = d.MiddleName;
        LastNameBox.Text = d.LastName;
        SuffixBox.Text = d.Suffix;
        _selectedGender = string.IsNullOrWhiteSpace(d.Gender) ? "Male" : d.Gender;
        SyncGenderPills();
        SetBirthDateFromString(d.BirthDate);

        EmailBox.Text = d.Email;
        PhoneBox.Text = d.Phone;
        RemarksBox.Text = d.Remarks;

        GradSchoolYearBox.Text = d.GraduationSchoolYear ?? "";
        SelectByTag(GradSemesterCombo, (d.GraduationSemester ?? 2).ToString(CultureInfo.InvariantCulture));
        HonorsBox.Text = d.HonorsReceived ?? "";
        SelectByTag(EmploymentStatusCombo, d.EmploymentStatus);
        EmployerNameBox.Text = d.EmployerName ?? "";

        BirthplaceBox.Text = d.Birthplace ?? "";
        SelectByTag(CivilStatusCombo, d.CivilStatus);
        NationalityBox.Text = string.IsNullOrWhiteSpace(d.Nationality) ? "Filipino" : d.Nationality;
        CitizenshipBox.Text = string.IsNullOrWhiteSpace(d.Citizenship) ? "Filipino" : d.Citizenship;
        ReligionCombo.Text = d.Religion;
        FacebookBox.Text = d.Facebook ?? "";

        var curAddr = d.CurrentAddress ?? d.Address ?? "";
        var permAddr = d.PermanentAddress ?? "";
        CurrentAddressBox.Text = curAddr;
        PermanentAddressBox.Text = string.IsNullOrWhiteSpace(permAddr) ? curAddr : permAddr;
        SameAddressToggle.IsOn = string.IsNullOrWhiteSpace(permAddr) || string.Equals(curAddr, permAddr, StringComparison.OrdinalIgnoreCase);
        PermanentAddressBox.Visibility = SameAddressToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;

        EmergNameBox.Text = d.EmergencyContactName;
        EmergRelBox.Text = d.EmergencyContactRelationship;
        EmergPhoneBox.Text = d.EmergencyContactPhone;
        EmergAddressBox.Text = d.EmergencyContactAddress ?? "";

        FatherNameBox.Text = d.FatherName;
        FatherOccBox.Text = d.FatherOccupation ?? "";
        FatherPhoneBox.Text = d.FatherContact;
        FatherEmailBox.Text = d.FatherEmail ?? "";
        MotherNameBox.Text = d.MotherName;
        MotherOccBox.Text = d.MotherOccupation ?? "";
        MotherPhoneBox.Text = d.MotherContact;
        MotherEmailBox.Text = d.MotherEmail ?? "";
        GuardianNameBox.Text = d.GuardianName;
        GuardianRelBox.Text = d.GuardianRelationship;
        GuardianPhoneBox.Text = d.GuardianContact;
        GuardianEmailBox.Text = d.GuardianEmail ?? "";
        FamilyAddressBox.Text = d.FamilyAddress ?? "";

        ElemSchoolBox.Text = d.ElementarySchool ?? "";
        ElemYearBox.Text = d.ElementaryGraduateYear ?? "";
        JhsSchoolBox.Text = d.JuniorHighSchool ?? "";
        JhsYearBox.Text = d.JuniorHighGraduateYear ?? "";
        ShsSchoolBox.Text = d.SeniorHighSchool;
        ShsYearBox.Text = d.SeniorHighGraduateYear ?? "";
        CollegeSchoolBox.Text = d.CollegeSchool;
        CollegeCourseBox.Text = d.CollegeCourse ?? "";
        CollegeYearBox.Text = d.CollegeYearGraduated ?? "";
        VocSchoolBox.Text = d.VocationalSchool ?? "";
        VocCourseBox.Text = d.VocationalCourse ?? "";
        VocYearBox.Text = d.VocationalYearGraduated ?? "";

        SelectByTag(ScholarshipTypeCombo, d.ScholarshipType);
        ScholarshipDetailsBox.Text = d.ScholarshipDetails;
        SelectByTag(OriginRegionCombo, d.RegionOfOrigin);
        OriginProvinceBox.Text = d.ProvinceOfOrigin ?? "";
        OriginCityBox.Text = d.CityOfOrigin ?? "";
        EthnicityBox.Text = d.Ethnicity ?? "";
        SelectByTag(IncomeBracketCombo, d.FamilyIncomeBracket);
        IsIndigenousSwitch.IsOn = d.IsIndigenousPerson;
        IndigenousGroupBox.Text = d.IndigenousGroup ?? "";
        IsPwdSwitch.IsOn = d.IsPwd;
        PwdTypeBox.Text = d.PwdType ?? "";
        IsSoloParentSwitch.IsOn = d.IsSoloParent;
        IsSoloParentDepSwitch.IsOn = d.IsSoloParentDependent;

        PortalCardSubtitle.Text = d.LinkedUser is not null
            ? $"Linked Portal Account: {d.LinkedUser.Email} ({(d.LinkedUser.EmailVerified ? "Verified" : "Pending Verification")}). Manage password resets from the Profile Workspace."
            : "No linked student portal account yet. Provision one from the Profile Workspace after saving.";

        UpdateEquityVisibility();
        UpdateGraduationVisibility();
        UpdateLrnValidation();
        UpdateOptionalIdentitySummary();
        UpdateLiveSummaryAndReadiness();
    }

    private void PopulateFromDraft(CreateStudentRequest req)
    {
        _selectedStudentType = string.IsNullOrWhiteSpace(req.StudentType) ? "college" : req.StudentType;
        SyncStudentTypePills();
        SelectByTag(StatusCombo, req.Status);
        SelectByTag(YearLevelCombo, req.AcademicYear.ToString(CultureInfo.InvariantCulture));
        if (req.CourseId.HasValue) SelectByTag(CourseCombo, req.CourseId.Value.ToString(CultureInfo.InvariantCulture));

        AutoIdToggle.IsOn = string.IsNullOrWhiteSpace(req.StudentId);
        ManualIdPanel.Visibility = AutoIdToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
        StudentIdBox.Text = req.StudentId ?? "";
        LrnBox.Text = req.Lrn ?? "";
        FirstNameBox.Text = req.FirstName;
        MiddleNameBox.Text = req.MiddleName ?? "";
        LastNameBox.Text = req.LastName;
        SuffixBox.Text = req.Suffix ?? "";
        _selectedGender = string.IsNullOrWhiteSpace(req.Gender) ? "Male" : req.Gender;
        SyncGenderPills();
        SetBirthDateFromString(req.BirthDate);

        EmailBox.Text = req.Email ?? "";
        PhoneBox.Text = req.Phone ?? "";
        RemarksBox.Text = req.Remarks ?? "";

        BirthplaceBox.Text = req.Birthplace ?? "";
        SelectByTag(CivilStatusCombo, req.CivilStatus);
        NationalityBox.Text = req.Nationality ?? "Filipino";
        CitizenshipBox.Text = req.Citizenship ?? "Filipino";
        ReligionCombo.Text = req.Religion ?? "";
        FacebookBox.Text = req.Facebook ?? "";

        var curAddr = req.CurrentAddress ?? req.Address ?? "";
        var permAddr = req.PermanentAddress ?? "";
        CurrentAddressBox.Text = curAddr;
        PermanentAddressBox.Text = string.IsNullOrWhiteSpace(permAddr) ? curAddr : permAddr;
        SameAddressToggle.IsOn = string.IsNullOrWhiteSpace(permAddr) || string.Equals(curAddr, permAddr, StringComparison.OrdinalIgnoreCase);
        PermanentAddressBox.Visibility = SameAddressToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;

        EmergNameBox.Text = req.EmergencyContactName ?? "";
        EmergRelBox.Text = req.EmergencyContactRelationship ?? "";
        EmergPhoneBox.Text = req.EmergencyContactPhone ?? "";
        EmergAddressBox.Text = req.EmergencyContactAddress ?? "";

        FatherNameBox.Text = req.FatherName ?? "";
        FatherOccBox.Text = req.FatherOccupation ?? "";
        FatherPhoneBox.Text = req.FatherContact ?? "";
        FatherEmailBox.Text = req.FatherEmail ?? "";
        MotherNameBox.Text = req.MotherName ?? "";
        MotherOccBox.Text = req.MotherOccupation ?? "";
        MotherPhoneBox.Text = req.MotherContact ?? "";
        MotherEmailBox.Text = req.MotherEmail ?? "";
        GuardianNameBox.Text = req.GuardianName ?? "";
        GuardianRelBox.Text = req.GuardianRelationship ?? "";
        GuardianPhoneBox.Text = req.GuardianContact ?? "";
        GuardianEmailBox.Text = req.GuardianEmail ?? "";
        FamilyAddressBox.Text = req.FamilyAddress ?? "";

        ElemSchoolBox.Text = req.ElementarySchool ?? "";
        ElemYearBox.Text = req.ElementaryGraduateYear ?? "";
        JhsSchoolBox.Text = req.JuniorHighSchool ?? "";
        JhsYearBox.Text = req.JuniorHighGraduateYear ?? "";
        ShsSchoolBox.Text = req.SeniorHighSchool ?? "";
        ShsYearBox.Text = req.SeniorHighGraduateYear ?? "";
        CollegeSchoolBox.Text = req.CollegeSchool ?? "";
        CollegeCourseBox.Text = req.CollegeCourse ?? "";
        CollegeYearBox.Text = req.CollegeYearGraduated ?? "";
        VocSchoolBox.Text = req.VocationalSchool ?? "";
        VocCourseBox.Text = req.VocationalCourse ?? "";
        VocYearBox.Text = req.VocationalYearGraduated ?? "";

        SelectByTag(ScholarshipTypeCombo, req.ScholarshipType);
        ScholarshipDetailsBox.Text = req.ScholarshipDetails ?? "";
        SelectByTag(OriginRegionCombo, req.RegionOfOrigin);
        OriginProvinceBox.Text = req.ProvinceOfOrigin ?? "";
        OriginCityBox.Text = req.CityOfOrigin ?? "";
        EthnicityBox.Text = req.Ethnicity ?? "";
        SelectByTag(IncomeBracketCombo, req.FamilyIncomeBracket);
        IsIndigenousSwitch.IsOn = req.IsIndigenousPerson == true;
        IndigenousGroupBox.Text = req.IndigenousGroup ?? "";
        IsPwdSwitch.IsOn = req.IsPwd == true;
        PwdTypeBox.Text = req.PwdType ?? "";
        IsSoloParentSwitch.IsOn = req.IsSoloParent == true;
        IsSoloParentDepSwitch.IsOn = req.IsSoloParentDependent == true;
        ProvisionPortalSwitch.IsOn = req.ProvisionPortalAccount ?? true;
        SendActivationSwitch.IsOn = req.SendActivationLink ?? true;

        UpdateEquityVisibility();
        UpdateGraduationVisibility();
        UpdateLrnValidation();
        UpdateOptionalIdentitySummary();
        UpdateLiveSummaryAndReadiness();
    }

    private CreateStudentRequest BuildCreateRequest()
    {
        var courseTag = SelectedTag(CourseCombo);
        int? courseId = int.TryParse(courseTag, out var cid) ? cid : null;
        var year = int.TryParse(SelectedTag(YearLevelCombo, "1"), out var yr) ? yr : 1;
        var studentId = AutoIdToggle.IsOn ? null : Clean(StudentIdBox.Text);
        var currentAddr = Clean(CurrentAddressBox.Text);
        var permanentAddr = SameAddressToggle.IsOn ? currentAddr : Clean(PermanentAddressBox.Text);

        return new CreateStudentRequest(
            StudentId: studentId,
            Lrn: Clean(LrnBox.Text),
            FirstName: FirstNameBox.Text.Trim(),
            MiddleName: Clean(MiddleNameBox.Text),
            LastName: LastNameBox.Text.Trim(),
            Suffix: Clean(SuffixBox.Text),
            StudentType: _selectedStudentType,
            Status: SelectedTag(StatusCombo, "applicant"),
            CourseId: courseId,
            AcademicYear: year,
            Email: Clean(EmailBox.Text),
            Phone: Clean(PhoneBox.Text),
            Gender: Clean(_selectedGender),
            BirthDate: GetBirthDateIso(),
            Address: currentAddr,
            Remarks: Clean(RemarksBox.Text),
            CivilStatus: Clean(SelectedTag(CivilStatusCombo)),
            Nationality: Clean(NationalityBox.Text),
            Citizenship: Clean(CitizenshipBox.Text),
            Religion: Clean(ReligionCombo.Text),
            Birthplace: Clean(BirthplaceBox.Text),
            CurrentAddress: currentAddr,
            PermanentAddress: permanentAddr,
            Facebook: Clean(FacebookBox.Text),
            EmergencyContactName: Clean(EmergNameBox.Text),
            EmergencyContactPhone: Clean(EmergPhoneBox.Text),
            EmergencyContactRelationship: Clean(EmergRelBox.Text),
            EmergencyContactAddress: Clean(EmergAddressBox.Text),
            FatherName: Clean(FatherNameBox.Text),
            FatherOccupation: Clean(FatherOccBox.Text),
            FatherContact: Clean(FatherPhoneBox.Text),
            FatherEmail: Clean(FatherEmailBox.Text),
            MotherName: Clean(MotherNameBox.Text),
            MotherOccupation: Clean(MotherOccBox.Text),
            MotherContact: Clean(MotherPhoneBox.Text),
            MotherEmail: Clean(MotherEmailBox.Text),
            GuardianName: Clean(GuardianNameBox.Text),
            GuardianRelationship: Clean(GuardianRelBox.Text),
            GuardianContact: Clean(GuardianPhoneBox.Text),
            GuardianEmail: Clean(GuardianEmailBox.Text),
            FamilyAddress: Clean(FamilyAddressBox.Text),
            ElementarySchool: Clean(ElemSchoolBox.Text),
            ElementaryGraduateYear: Clean(ElemYearBox.Text),
            JuniorHighSchool: Clean(JhsSchoolBox.Text),
            JuniorHighGraduateYear: Clean(JhsYearBox.Text),
            SeniorHighSchool: Clean(ShsSchoolBox.Text),
            SeniorHighGraduateYear: Clean(ShsYearBox.Text),
            CollegeSchool: Clean(CollegeSchoolBox.Text),
            CollegeCourse: Clean(CollegeCourseBox.Text),
            CollegeYearGraduated: Clean(CollegeYearBox.Text),
            VocationalSchool: Clean(VocSchoolBox.Text),
            VocationalCourse: Clean(VocCourseBox.Text),
            VocationalYearGraduated: Clean(VocYearBox.Text),
            ScholarshipType: Clean(SelectedTag(ScholarshipTypeCombo)),
            ScholarshipDetails: Clean(ScholarshipDetailsBox.Text),
            RegionOfOrigin: Clean(SelectedTag(OriginRegionCombo)),
            ProvinceOfOrigin: Clean(OriginProvinceBox.Text),
            CityOfOrigin: Clean(OriginCityBox.Text),
            Ethnicity: Clean(EthnicityBox.Text),
            IsIndigenousPerson: IsIndigenousSwitch.IsOn,
            IndigenousGroup: Clean(IndigenousGroupBox.Text),
            IsPwd: IsPwdSwitch.IsOn,
            PwdType: Clean(PwdTypeBox.Text),
            IsSoloParent: IsSoloParentSwitch.IsOn,
            IsSoloParentDependent: IsSoloParentDepSwitch.IsOn,
            FamilyIncomeBracket: Clean(SelectedTag(IncomeBracketCombo)),
            ProvisionPortalAccount: ProvisionPortalSwitch.IsOn,
            SendActivationLink: ProvisionPortalSwitch.IsOn && SendActivationSwitch.IsOn);
    }

    private UpdateStudentRequest BuildUpdateRequest()
    {
        var c = BuildCreateRequest();
        var gradSem = int.TryParse(SelectedTag(GradSemesterCombo, "2"), out var gs) ? gs : 2;

        return new UpdateStudentRequest(
            StudentId: c.StudentId,
            Lrn: c.Lrn,
            FirstName: c.FirstName,
            MiddleName: c.MiddleName,
            LastName: c.LastName,
            Suffix: c.Suffix,
            StudentType: c.StudentType,
            Status: c.Status,
            CourseId: c.CourseId,
            AcademicYear: c.AcademicYear,
            Email: c.Email,
            Phone: c.Phone,
            Gender: c.Gender,
            BirthDate: c.BirthDate,
            CivilStatus: c.CivilStatus,
            Nationality: c.Nationality,
            Address: c.Address,
            EmergencyContactName: c.EmergencyContactName,
            EmergencyContactPhone: c.EmergencyContactPhone,
            EmergencyContactRelationship: c.EmergencyContactRelationship,
            FatherName: c.FatherName,
            FatherContact: c.FatherContact,
            MotherName: c.MotherName,
            MotherContact: c.MotherContact,
            GuardianName: c.GuardianName,
            GuardianRelationship: c.GuardianRelationship,
            GuardianContact: c.GuardianContact,
            SeniorHighSchool: c.SeniorHighSchool,
            CollegeSchool: c.CollegeSchool,
            Remarks: c.Remarks,
            Religion: c.Religion,
            Birthplace: c.Birthplace,
            Citizenship: c.Citizenship,
            CurrentAddress: c.CurrentAddress,
            PermanentAddress: c.PermanentAddress,
            Facebook: c.Facebook,
            EmergencyContactAddress: c.EmergencyContactAddress,
            FatherOccupation: c.FatherOccupation,
            FatherEmail: c.FatherEmail,
            MotherOccupation: c.MotherOccupation,
            MotherEmail: c.MotherEmail,
            GuardianEmail: c.GuardianEmail,
            FamilyAddress: c.FamilyAddress,
            ElementarySchool: c.ElementarySchool,
            ElementaryGraduateYear: c.ElementaryGraduateYear,
            JuniorHighSchool: c.JuniorHighSchool,
            JuniorHighGraduateYear: c.JuniorHighGraduateYear,
            SeniorHighGraduateYear: c.SeniorHighGraduateYear,
            CollegeCourse: c.CollegeCourse,
            CollegeYearGraduated: c.CollegeYearGraduated,
            VocationalSchool: c.VocationalSchool,
            VocationalCourse: c.VocationalCourse,
            VocationalYearGraduated: c.VocationalYearGraduated,
            ScholarshipType: c.ScholarshipType,
            ScholarshipDetails: c.ScholarshipDetails,
            RegionOfOrigin: c.RegionOfOrigin,
            ProvinceOfOrigin: c.ProvinceOfOrigin,
            CityOfOrigin: c.CityOfOrigin,
            Ethnicity: c.Ethnicity,
            IsIndigenousPerson: c.IsIndigenousPerson,
            IndigenousGroup: c.IndigenousGroup,
            IsPwd: c.IsPwd,
            PwdType: c.PwdType,
            IsSoloParent: c.IsSoloParent,
            IsSoloParentDependent: c.IsSoloParentDependent,
            FamilyIncomeBracket: c.FamilyIncomeBracket,
            GraduationSchoolYear: Clean(GradSchoolYearBox.Text),
            GraduationSemester: gradSem,
            HonorsReceived: Clean(HonorsBox.Text),
            EmploymentStatus: Clean(SelectedTag(EmploymentStatusCombo)),
            EmployerName: Clean(EmployerNameBox.Text));
    }

    // =========================================================================
    // Section Outline Rail Navigation & Live Readiness
    // =========================================================================

    private void SectionNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out var idx) && idx is >= 0 and <= 5)
        {
            _sectionIndex = idx;
            SyncSectionPanels();
            FormCanvasScroller.ChangeView(null, 0, null, disableAnimation: true);
        }
    }

    private void SyncSectionPanels()
    {
        if (!_isReady) return;
        StackPanel[] panels = [SectionPanel0, SectionPanel1, SectionPanel2, SectionPanel3, SectionPanel4, SectionPanel5];
        Button[] navBtns = [NavSec0, NavSec1, NavSec2, NavSec3, NavSec4, NavSec5];
        Border[] navBars = [NavBar0, NavBar1, NavBar2, NavBar3, NavBar4, NavBar5];

        for (var i = 0; i < panels.Length; i++)
        {
            var isActive = i == _sectionIndex;
            panels[i].Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            navBars[i].Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            navBtns[i].Background = isActive
                ? ThemeBrushHelper.GetBrush(this, "KoSurfaceCardBrush")
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }

        PrevStepButton.IsEnabled = _sectionIndex > 0;
        NextStepButton.Visibility = _sectionIndex < 5 ? Visibility.Visible : Visibility.Collapsed;
        if (_sectionIndex < 5)
        {
            NextStepButton.Content = $"Next: {SectionTitles[_sectionIndex + 1]} →";
        }

        if (_sectionIndex == 5)
        {
            RenderReviewSummary();
        }
    }

    private void PrevStep_Click(object sender, RoutedEventArgs e)
    {
        if (_sectionIndex <= 0) return;
        _sectionIndex--;
        SyncSectionPanels();
        FormCanvasScroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void NextStep_Click(object sender, RoutedEventArgs e)
    {
        if (_sectionIndex >= 5) return;
        _sectionIndex++;
        SyncSectionPanels();
        FormCanvasScroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void UpdateLiveSummaryAndReadiness()
    {
        if (!_isReady) return;

        var first = FirstNameBox.Text.Trim();
        var last = LastNameBox.Text.Trim();
        var fullName = string.Join(" ", new[] { first, MiddleNameBox.Text.Trim(), last, SuffixBox.Text.Trim() }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var hasName = !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(last);

        // Inline name validation checkmark
        NameValidBadge.Text = hasName ? "✓ Complete" : string.Empty;

        // Left Rail Section 0 & Section 1 live status markers
        NavStatus0.Text = hasName ? "✓" : "Req";
        NavStatus0.Foreground = ThemeBrushHelper.GetBrush(this, hasName ? "KoSuccessBrush" : "KoWarningBrush");

        var hasCourse = CourseCombo.SelectedItem is not null;
        NavStatus1.Text = hasCourse ? "✓" : "Req";
        NavStatus1.Foreground = ThemeBrushHelper.GetBrush(this, hasCourse ? "KoSuccessBrush" : "KoWarningBrush");

        // Pinned Live Student ID Card Preview
        var displayName = string.IsNullOrWhiteSpace(fullName) ? "New Student" : fullName;
        LiveCardNameText.Text = displayName;
        LiveCardAvatar.DisplayName = displayName;
        PhotoPreviewAvatar.DisplayName = displayName;

        LiveCardIdText.Text = AutoIdToggle.IsOn
            ? (string.IsNullOrWhiteSpace(_options?.SuggestedStudentId) ? "Auto ID on save" : $"Auto · {_options.SuggestedStudentId}")
            : (string.IsNullOrWhiteSpace(StudentIdBox.Text) ? "Custom ID needed" : StudentIdBox.Text.Trim());

        var typeLabel = StudentManagementService.FormatTypeLabel(_selectedStudentType);
        LiveCardCategoryText.Text = typeLabel;

        var courseLabel = (CourseCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Unassigned";
        var courseShort = courseLabel.Contains("—") ? courseLabel.Split('—')[0].Trim() : courseLabel;
        var levelLabel = (YearLevelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1st Year";
        LiveCardPlacementText.Text = $"{courseShort} · {levelLabel}";

        var statusLabel = (StatusCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Applicant";
        LiveCardStatusText.Text = statusLabel;

        if (_isEdit)
        {
            LiveCardPortalText.Text = _editingDetail?.LinkedUser is not null ? "Linked ✓" : "Unlinked";
            LiveCardPortalText.Foreground = ThemeBrushHelper.GetBrush(this, _editingDetail?.LinkedUser is not null ? "KoSuccessBrush" : "TextFillColorSecondaryBrush");
        }
        else if (ProvisionPortalSwitch.IsOn)
        {
            var hasEmail = !string.IsNullOrWhiteSpace(EmailBox.Text);
            LiveCardPortalText.Text = hasEmail ? "Auto-Create ✓" : "Needs Email";
            LiveCardPortalText.Foreground = ThemeBrushHelper.GetBrush(this, hasEmail ? "KoSuccessBrush" : "KoWarningBrush");
        }
        else
        {
            LiveCardPortalText.Text = "Skipped";
            LiveCardPortalText.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
        }

        // Bottom Readiness Pill
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(first)) missing.Add("First Name");
        if (string.IsNullOrWhiteSpace(last)) missing.Add("Last Name");
        if (!hasCourse) missing.Add("Program");

        if (missing.Count == 0)
        {
            ReadinessPill.Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
            ReadinessStatusText.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            ReadinessStatusText.Text = _isEdit ? "✓ Ready to save" : "✓ Ready to create";
        }
        else
        {
            ReadinessPill.Background = ThemeBrushHelper.GetBrush(this, "KoWarningSoftBrush");
            ReadinessStatusText.Foreground = ThemeBrushHelper.GetBrush(this, "KoWarningBrush");
            ReadinessStatusText.Text = $"Missing: {string.Join(", ", missing)}";
        }
    }

    private void RenderReviewSummary()
    {
        var fullName = string.Join(" ", new[] { FirstNameBox.Text.Trim(), MiddleNameBox.Text.Trim(), LastNameBox.Text.Trim(), SuffixBox.Text.Trim() }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var courseLabel = (CourseCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "—";
        var levelLabel = (YearLevelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "—";
        var statusLabel = (StatusCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "—";
        var typeLabel = StudentManagementService.FormatTypeLabel(_selectedStudentType);
        var dobDisplay = BirthDatePicker.Date.HasValue ? BirthDatePicker.Date.Value.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture) : "—";

        var items = new List<(string Label, string Value)>
        {
            ("Full Name", string.IsNullOrWhiteSpace(fullName) ? "(Missing required name)" : fullName),
            ("Student ID", AutoIdToggle.IsOn ? $"Auto-assigned ({_options?.SuggestedStudentId ?? "next available"})" : Fallback(StudentIdBox.Text)),
            ("Category & Status", $"{typeLabel} · {statusLabel}"),
            ("Program & Level", $"{courseLabel} · {levelLabel}"),
            ("Date of Birth & Gender", $"{dobDisplay} · {_selectedGender}"),
            ("Email & Mobile", $"{Fallback(EmailBox.Text)} · {Fallback(PhoneBox.Text)}"),
            ("Current Address", Fallback(CurrentAddressBox.Text)),
            ("Emergency Contact", string.IsNullOrWhiteSpace(EmergNameBox.Text) ? "—" : $"{EmergNameBox.Text.Trim()} ({Fallback(EmergPhoneBox.Text)})"),
            ("Prior School", Fallback(string.IsNullOrWhiteSpace(CollegeSchoolBox.Text) ? ShsSchoolBox.Text : CollegeSchoolBox.Text)),
            ("Scholarship", string.IsNullOrWhiteSpace(SelectedTag(ScholarshipTypeCombo)) ? "None" : $"{(ScholarshipTypeCombo.SelectedItem as ComboBoxItem)?.Content} {ScholarshipDetailsBox.Text}".Trim()),
            ("1×1 ID Photo", string.IsNullOrWhiteSpace(_pendingPhotoFileName) ? "None attached" : _pendingPhotoFileName),
            ("Student Portal", _isEdit ? "Managed on profile" : (ProvisionPortalSwitch.IsOn ? "Will create portal account" : "Skip portal creation")),
        };

        ReviewSummaryGrid.Children.Clear();
        ReviewSummaryGrid.ColumnDefinitions.Clear();
        ReviewSummaryGrid.RowDefinitions.Clear();
        ReviewSummaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ReviewSummaryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var rows = (int)Math.Ceiling(items.Count / 2.0);
        for (var r = 0; r < rows; r++) ReviewSummaryGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < items.Count; i++)
        {
            var sp = new StackPanel { Spacing = 2 };
            sp.Children.Add(new TextBlock { Text = items[i].Label.ToUpperInvariant(), Style = (Style)Application.Current.Resources["KoEyebrowStyle"] });
            sp.Children.Add(new TextBlock { Text = items[i].Value, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
            Grid.SetRow(sp, i / 2);
            Grid.SetColumn(sp, i % 2);
            ReviewSummaryGrid.Children.Add(sp);
        }
    }

    // =========================================================================
    // Guided Control Event Handlers (Calendar, Toggles, Drag-and-Drop, Validation)
    // =========================================================================

    private void IdentityInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateOptionalIdentitySummary();
        UpdateLiveSummaryAndReadiness();
    }

    private void SummaryField_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateLiveSummaryAndReadiness();
    }

    private void SummaryCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateLiveSummaryAndReadiness();
    }

    private void BirthDatePicker_DateChanged(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args)
    {
        if (!_isReady) return;
        UpdateAgePill();
        _ = CheckDuplicateCandidatesAsync();
    }

    private void UpdateAgePill()
    {
        if (!BirthDatePicker.Date.HasValue)
        {
            AgePillBorder.Visibility = Visibility.Collapsed;
            return;
        }
        var dob = DateOnly.FromDateTime(BirthDatePicker.Date.Value.DateTime);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var age = today.Year - dob.Year;
        if (dob > today.AddYears(-age)) age--;
        if (age is >= 3 and <= 100)
        {
            AgeHelperText.Text = $"{age} yrs old";
            AgePillBorder.Visibility = Visibility.Visible;
        }
        else
        {
            AgePillBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void AutoIdToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        ManualIdPanel.Visibility = AutoIdToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
        UpdateLiveSummaryAndReadiness();
    }

    private void LrnBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateLrnValidation();
        UpdateOptionalIdentitySummary();
    }

    private void UpdateLrnValidation()
    {
        var digits = new string((LrnBox.Text ?? "").Where(char.IsDigit).ToArray());
        if (string.IsNullOrWhiteSpace(LrnBox.Text))
        {
            LrnValidationText.Text = "Optional for College; recommended for Senior & Junior High students.";
            LrnValidationText.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
        }
        else if (digits.Length == 12)
        {
            LrnValidationText.Text = "✓ Valid 12-digit DepEd LRN";
            LrnValidationText.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
        }
        else
        {
            LrnValidationText.Text = $"DepEd LRNs are 12 digits ({digits.Length} / 12 entered).";
            LrnValidationText.Foreground = ThemeBrushHelper.GetBrush(this, "KoWarningBrush");
        }
    }

    private void UpdateOptionalIdentitySummary()
    {
        var filled = new List<string>();
        if (!string.IsNullOrWhiteSpace(MiddleNameBox.Text)) filled.Add($"Middle: {MiddleNameBox.Text.Trim()}");
        if (!string.IsNullOrWhiteSpace(SuffixBox.Text)) filled.Add($"Suffix: {SuffixBox.Text.Trim()}");
        if (!string.IsNullOrWhiteSpace(LrnBox.Text)) filled.Add($"LRN: {LrnBox.Text.Trim()}");

        OptionalIdentitySummaryText.Text = filled.Count > 0
            ? string.Join(" · ", filled)
            : "Click to add middle name, suffix (Jr., III), or 12-digit DepEd LRN";
    }

    private void StatusCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateGraduationVisibility();
        UpdateLiveSummaryAndReadiness();
    }

    private void UpdateGraduationVisibility()
    {
        GraduationPanel.Visibility = string.Equals(SelectedTag(StatusCombo), "graduated", StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SameAddressToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        PermanentAddressBox.Visibility = SameAddressToggle.IsOn ? Visibility.Collapsed : Visibility.Visible;
        if (SameAddressToggle.IsOn)
        {
            PermanentAddressBox.Text = CurrentAddressBox.Text;
        }
    }

    private void CurrentAddressBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        if (SameAddressToggle.IsOn)
        {
            PermanentAddressBox.Text = CurrentAddressBox.Text;
        }
    }

    private void CopyMotherToEmergency_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(MotherNameBox.Text) && string.IsNullOrWhiteSpace(MotherPhoneBox.Text))
        {
            ShowBanner(InfoBarSeverity.Informational, "Enter Mother's details in the Parents section below first.");
            return;
        }
        EmergNameBox.Text = MotherNameBox.Text;
        EmergRelBox.Text = "Mother";
        EmergPhoneBox.Text = MotherPhoneBox.Text;
        if (!string.IsNullOrWhiteSpace(FamilyAddressBox.Text)) EmergAddressBox.Text = FamilyAddressBox.Text;
    }

    private void CopyFatherToEmergency_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FatherNameBox.Text) && string.IsNullOrWhiteSpace(FatherPhoneBox.Text))
        {
            ShowBanner(InfoBarSeverity.Informational, "Enter Father's details in the Parents section below first.");
            return;
        }
        EmergNameBox.Text = FatherNameBox.Text;
        EmergRelBox.Text = "Father";
        EmergPhoneBox.Text = FatherPhoneBox.Text;
        if (!string.IsNullOrWhiteSpace(FamilyAddressBox.Text)) EmergAddressBox.Text = FamilyAddressBox.Text;
    }

    private void EquitySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        UpdateEquityVisibility();
    }

    private void UpdateEquityVisibility()
    {
        IndigenousGroupBox.Visibility = IsIndigenousSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        PwdTypeBox.Visibility = IsPwdSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;

        var active = new List<string>();
        if (IsIndigenousSwitch.IsOn) active.Add("Indigenous Person (IP)");
        if (IsPwdSwitch.IsOn) active.Add("PWD");
        if (IsSoloParentSwitch.IsOn) active.Add("Solo Parent");
        if (IsSoloParentDepSwitch.IsOn) active.Add("Child of Solo Parent");

        EquitySummaryText.Text = active.Count > 0
            ? $"Active flags: {string.Join(" · ", active)}"
            : "None enabled — toggle on any flag that applies to this student";
    }

    private void PortalSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        SendActivationRow.Visibility = !_isEdit && ProvisionPortalSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        UpdateLiveSummaryAndReadiness();
    }

    // =========================================================================
    // Native Windows File Explorer Drag-and-Drop 1x1 Photo
    // =========================================================================

    private void PhotoDropBorder_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Attach 1×1 Student Photo";
            e.DragUIOverride.IsCaptionVisible = true;
        }
    }

    private async void PhotoDropBorder_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        if (items.FirstOrDefault() is StorageFile file)
        {
            await AttachPhotoFileAsync(file);
        }
    }

    private async void BrowsePhoto_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".webp");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
        }

        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            await AttachPhotoFileAsync(file);
        }
    }

    private async Task AttachPhotoFileAsync(StorageFile file)
    {
        var ext = Path.GetExtension(file.Name).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".webp"))
        {
            ShowBanner(InfoBarSeverity.Warning, "Please choose a JPG, PNG, or WebP photo.");
            return;
        }

        try
        {
            _pendingPhotoBytes = await File.ReadAllBytesAsync(file.Path);
            _pendingPhotoFileName = file.Name;
            _pendingPhotoContentType = string.IsNullOrWhiteSpace(file.ContentType)
                ? (ext == ".png" ? "image/png" : "image/jpeg")
                : file.ContentType;
            PhotoStatusText.Text = $"Attached: {file.Name} ({_pendingPhotoBytes.Length / 1024.0:0.#} KB) — will upload on save.";
            _feedback.ShowInfo("Photo Attached", $"{file.Name} ready to upload on save.");
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read selected photo file: {ex.Message}");
            return;
        }

        try
        {
            using var stream = await file.OpenAsync(FileAccessMode.Read);
            var bmp = new BitmapImage();
            await bmp.SetSourceAsync(stream);
            PhotoPreviewAvatar.ProfilePicture = bmp;
            LiveCardAvatar.ProfilePicture = bmp;
        }
        catch
        {
            // Keep initials fallback if image decode fails
        }
    }

    // =========================================================================
    // Duplicate Checking, Drafts & Actions
    // =========================================================================

    private async void IdentityField_LostFocus(object sender, RoutedEventArgs e) => await CheckDuplicateCandidatesAsync();

    private async Task CheckDuplicateCandidatesAsync()
    {
        if (_isEdit || !_isReady) return;
        var fn = FirstNameBox.Text.Trim();
        var ln = LastNameBox.Text.Trim();
        var em = EmailBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(em) && (string.IsNullOrWhiteSpace(fn) || string.IsNullOrWhiteSpace(ln)))
        {
            DuplicateWarningBar.IsOpen = false;
            _duplicateCandidateId = null;
            return;
        }

        var matches = await _studentService.FindQuickDuplicateCandidatesAsync(
            fn, ln, GetBirthDateIso(), em, LrnBox.Text.Trim());
        if (matches.Count > 0)
        {
            var first = matches[0];
            _duplicateCandidateId = first.Id;
            DuplicateWarningBar.Message = $"Matches existing student {first.FullName} ({first.StudentId}, {first.Email}). Verify before creating a duplicate.";
            DuplicateWarningBar.IsOpen = true;
        }
        else
        {
            _duplicateCandidateId = null;
            DuplicateWarningBar.IsOpen = false;
        }
    }

    private void ViewDuplicateStudent_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_duplicateCandidateId))
        {
            Frame?.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(_duplicateCandidateId));
        }
    }

    private async void GenerateId_Click(object sender, RoutedEventArgs e)
    {
        StudentIdBox.Text = await _studentService.GenerateStudentIdAsync(_selectedStudentType);
        UpdateLiveSummaryAndReadiness();
    }

    private void SaveDraft_Click(object sender, RoutedEventArgs e)
    {
        _studentService.SaveIntakeDraft(BuildCreateRequest());
        DraftStatusText.Text = $"Saved {DateTime.Now:h:mm tt}";
        DraftSavedBadge.Visibility = Visibility.Visible;
        ShowBanner(InfoBarSeverity.Informational, "Intake draft saved locally.");
    }

    private void RestoreDraft_Click(object sender, RoutedEventArgs e)
    {
        if (_loadedDraft is not null)
        {
            PopulateFromDraft(_loadedDraft.Payload);
            DraftRecoveryBar.IsOpen = false;
            ShowBanner(InfoBarSeverity.Success, "Restored saved intake draft.");
        }
    }

    private void DiscardDraft_Click(object sender, RoutedEventArgs e)
    {
        _studentService.ClearIntakeDraft();
        _loadedDraft = null;
        DraftRecoveryBar.IsOpen = false;
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(StudentsPage));
    }

    private void SwitchToBatchIntake_Click(object sender, RoutedEventArgs e) =>
        Frame?.Navigate(typeof(StudentBatchIntakePage));

    private void OpenEditDocuments_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_editStudentId))
        {
            Frame?.Navigate(typeof(StudentDocumentsPage), new StudentDocumentsNavArgs(_editStudentId));
        }
    }

    private void OpenEditProfile_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_editStudentId))
        {
            Frame?.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(_editStudentId));
        }
    }

    private async void SaveAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        await SubmitInternalAsync(afterAction: "view");
    }

    private async void Submit_Click(object sender, RoutedEventArgs e) => await SubmitInternalAsync(afterAction: "view");

    private async void SubmitAndEnroll_Click(object sender, RoutedEventArgs e) => await SubmitInternalAsync(afterAction: "enroll");

    private async void SubmitAndAddAnother_Click(object sender, RoutedEventArgs e) => await SubmitInternalAsync(afterAction: "add_another");

    private async Task SubmitInternalAsync(string afterAction)
    {
        if (_isSubmitting) return;
        if (string.IsNullOrWhiteSpace(FirstNameBox.Text) || string.IsNullOrWhiteSpace(LastNameBox.Text))
        {
            ShowBanner(InfoBarSeverity.Warning, "Please enter both First Name and Last Name before saving.");
            _sectionIndex = 0;
            SyncSectionPanels();
            FirstNameBox.Focus(FocusState.Programmatic);
            return;
        }

        _isSubmitting = true;
        SubmitButton.IsEnabled = false;
        FooterSubmitButton.IsEnabled = false;
        CreateAndEnrollButton.IsEnabled = false;
        SaveAndAddAnotherButton.IsEnabled = false;
        var origSubmitContent = SubmitButton.Content;
        var origFooterContent = FooterSubmitButton.Content;
        SubmitButton.Content = ActionModalHelper.BuildBusyContent(_isEdit ? "Saving..." : "Creating...");
        FooterSubmitButton.Content = ActionModalHelper.BuildBusyContent(_isEdit ? "Saving..." : "Creating...");

        try
        {
            if (_isEdit && !string.IsNullOrWhiteSpace(_editStudentId))
            {
                await SaveStudentEditAsync(_editStudentId);
            }
            else
            {
                var fullName = $"{FirstNameBox.Text.Trim()} {LastNameBox.Text.Trim()}".Trim();
                using var progress = _feedback.BeginProgress("Creating Student", $"Registering {fullName}...");
                var res = await _studentService.CreateStudentWithIdAsync(BuildCreateRequest());
                if (res.IsSuccess)
                {
                    _studentService.ClearIntakeDraft();
                    string? photoWarn = null;
                    if (_pendingPhotoBytes is not null && !string.IsNullOrWhiteSpace(_pendingPhotoFileName) && !string.IsNullOrWhiteSpace(res.Data.CreatedId))
                    {
                        progress.Update("Uploading 1x1 student photo...");
                        var photoRes = await _studentService.UploadFixedDocumentAsync(res.Data.CreatedId, "picture_1x1", _pendingPhotoFileName, _pendingPhotoBytes, _pendingPhotoContentType ?? "image/jpeg");
                        if (!photoRes.IsSuccess)
                        {
                            photoWarn = photoRes.ErrorMessage ?? "Student was created, but the 1x1 photo upload failed.";
                        }
                    }

                    var finalMsg = photoWarn is null ? res.Data.Message : $"{res.Data.Message} (Note: {photoWarn})";
                    if (photoWarn is null)
                    {
                        progress.CompleteSuccess("Student Created", finalMsg);
                    }
                    else
                    {
                        progress.CompleteWarning("Student Created (Photo Warning)", finalMsg);
                    }

                    if (afterAction == "add_another")
                    {
                        ResetForNextStudent();
                        PageInfoBar.Severity = photoWarn is null ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
                        PageInfoBar.Message = $"{finalMsg} Ready for the next student.";
                        PageInfoBar.IsOpen = true;
                    }
                    else if (afterAction == "enroll")
                    {
                        Frame.Navigate(typeof(EnrollmentCreatePage), new EnrollmentCreateNavArgs(PreselectStudentId: res.Data.CreatedId));
                    }
                    else if (!string.IsNullOrWhiteSpace(res.Data.CreatedId))
                    {
                        StudentPageFeedback.PendingResult = ApiResult<string>.Success(finalMsg);
                        Frame.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(res.Data.CreatedId));
                    }
                    else
                    {
                        StudentPageFeedback.PendingResult = ApiResult<string>.Success(finalMsg);
                        Frame.Navigate(typeof(StudentsPage));
                    }
                }
                else
                {
                    var err = res.ErrorMessage ?? "Could not create student.";
                    progress.CompleteError("Registration Failed", err);
                    PageInfoBar.Severity = InfoBarSeverity.Error;
                    PageInfoBar.Message = err;
                    PageInfoBar.IsOpen = true;
                }
            }
        }
        finally
        {
            _isSubmitting = false;
            SubmitButton.Content = origSubmitContent;
            FooterSubmitButton.Content = origFooterContent;
            SubmitButton.IsEnabled = true;
            FooterSubmitButton.IsEnabled = true;
            CreateAndEnrollButton.IsEnabled = true;
            SaveAndAddAnotherButton.IsEnabled = true;
        }
    }

    private async Task SaveStudentEditAsync(string studentId)
    {
        if (_editingDetail is not { } student || (!_session.IsDemoPreview
            && (_editScope is null || _editScope != OfflineAccountScope.Capture(_session))))
        {
            ShowBanner(InfoBarSeverity.Warning, "Open the student again in the current account and campus before saving.");
            return;
        }
        if (_editScope is { } account && _offlineSync.HasEdit(account, studentId))
        {
            ShowBanner(InfoBarSeverity.Warning, "This student has a queued edit. Review it in Settings → Notifications & Cache.");
            return;
        }

        var request = BuildUpdateRequest();
        var hasPhoto = _pendingPhotoBytes is not null && !string.IsNullOrWhiteSpace(_pendingPhotoFileName);
        var offline = student.CachedAtUtc.HasValue || _session.ConnectionState == ConnectionState.Offline;
        ApiResult<string> result;
        if (_editScope is { } scope && student.OfflineProfile is { } profile)
        {
            var edited = JsonSerializer.SerializeToElement(request, StudentManagementJsonContext.Default.UpdateStudentRequest);
            var changedFields = GetChangedFields(_initialEditRequest, edited);
            if (changedFields.Count == 0 && !hasPhoto)
            {
                ShowBanner(InfoBarSeverity.Informational, "There are no profile changes to save.");
                return;
            }

            if (changedFields.Count > 0 && !hasPhoto && changedFields.All(pair =>
                profile.Values.ContainsKey(pair.Key) && pair.Value.ValueKind is JsonValueKind.String or JsonValueKind.Null))
            {
                var syncChanges = changedFields.ToDictionary(pair => pair.Key, pair =>
                    new StudentProfileFieldChange(profile.Values[pair.Key], pair.Value.GetString()));
                result = await _offlineSync.SubmitAsync(scope, student, syncChanges);
            }
            else if (offline)
            {
                ShowBanner(InfoBarSeverity.Warning, "Connect to KoAkademy and reopen this profile to save photos or changes outside name, email, gender and remarks.");
                return;
            }
            else
            {
                var liveFields = changedFields.Where(pair => pair.Value.ValueKind != JsonValueKind.Null || profile.Values.ContainsKey(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value);
                result = liveFields.Count == 0
                    ? ApiResult<string>.Success("Student profile is up to date.")
                    : await _studentService.UpdateChangedStudentFieldsAsync(studentId, liveFields);
            }
        }
        else if (offline)
        {
            ShowBanner(InfoBarSeverity.Warning, "Offline editing requires a student profile loaded from a KoAkademy server with offline sync enabled.");
            return;
        }
        else
        {
            result = await _studentService.UpdateStudentAsync(studentId, request);
        }

        if (_editScope is not null && _editScope != OfflineAccountScope.Capture(_session))
        {
            ShowBanner(InfoBarSeverity.Warning, "Active account or campus changed while saving. Reload the student profile to verify.");
            return;
        }
        if (result.StatusCode == HttpStatusCode.Accepted)
        {
            ShowBanner(InfoBarSeverity.Informational, result.Data ?? "Saved on this PC for sync.");
            return;
        }
        if (!result.IsSuccess)
        {
            ShowBanner(InfoBarSeverity.Error, result.ErrorMessage ?? "Could not save changes.");
            return;
        }
        if (hasPhoto)
        {
            var upload = await _studentService.UploadFixedDocumentAsync(studentId, "picture_1x1", _pendingPhotoFileName!,
                _pendingPhotoBytes!, _pendingPhotoContentType ?? "image/jpeg");
            if (!upload.IsSuccess)
            {
                ShowBanner(InfoBarSeverity.Warning, upload.ErrorMessage ?? "Profile changes saved, but the 1x1 photo upload failed.");
                return;
            }
        }
        var okMsg = result.Data ?? "Student profile updated.";
        _feedback.ShowSuccess("Student Saved", okMsg);
        StudentPageFeedback.PendingResult = result;
        Frame.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(studentId));
    }

    private static Dictionary<string, JsonElement> GetChangedFields(JsonElement initial, JsonElement edited)
    {
        var fields = initial.EnumerateObject().Select(p => p.Name)
            .Union(edited.EnumerateObject().Select(p => p.Name));
        var changes = new Dictionary<string, JsonElement>();
        foreach (var field in fields)
        {
            var before = initial.TryGetProperty(field, out var original) ? original : default;
            var after = edited.TryGetProperty(field, out var current) ? current : default;
            var beforeJson = before.ValueKind == JsonValueKind.Undefined ? "null" : before.GetRawText();
            var afterJson = after.ValueKind == JsonValueKind.Undefined ? "null" : after.GetRawText();
            if (!string.Equals(beforeJson, afterJson, StringComparison.Ordinal))
                changes[field] = after.ValueKind == JsonValueKind.Undefined
                    ? JsonElement.Parse("null")
                    : after;
        }
        return changes;
    }

    private void ResetForNextStudent()
    {
        FirstNameBox.Text = "";
        MiddleNameBox.Text = "";
        LastNameBox.Text = "";
        SuffixBox.Text = "";
        StudentIdBox.Text = "";
        LrnBox.Text = "";
        BirthDatePicker.Date = null;
        EmailBox.Text = "";
        PhoneBox.Text = "";
        RemarksBox.Text = "";
        CurrentAddressBox.Text = "";
        PermanentAddressBox.Text = "";
        EmergNameBox.Text = "";
        EmergRelBox.Text = "";
        EmergPhoneBox.Text = "";
        EmergAddressBox.Text = "";
        _pendingPhotoBytes = null;
        _pendingPhotoFileName = null;
        PhotoPreviewAvatar.ProfilePicture = null;
        LiveCardAvatar.ProfilePicture = null;
        PhotoStatusText.Text = "Drag a JPG or PNG straight from Windows File Explorer, or click Browse.";
        DuplicateWarningBar.IsOpen = false;
        _sectionIndex = 0;
        SyncSectionPanels();
        UpdateAgePill();
        UpdateLrnValidation();
        UpdateOptionalIdentitySummary();
        UpdateLiveSummaryAndReadiness();
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
        _feedback.Show(severity, message);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string Fallback(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value.Trim();
}
