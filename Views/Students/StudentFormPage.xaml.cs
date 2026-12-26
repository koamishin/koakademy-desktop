using System.Globalization;
using System.Net;
using System.Text.Json;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Helpers;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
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
    private List<CourseOptionDto> _typeFilteredCourses = [];
    private IReadOnlyList<ParsedCourseOption> _allParsedCourses = [];
    private string? _selectedCourseId;
    private string _programCategoryFilter = "all";
    private bool _showAllCatalogTypes;
    private readonly HashSet<string> _expandedLegacyGroups = new(StringComparer.OrdinalIgnoreCase);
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
        "Essentials",
        "Family & Demographics",
        "Education & Grants",
        "Review & Notes",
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
            SyncSectionPanels(animate: false);
            SyncGenderPills();
            SyncStudentTypePills(adaptOptions: false);
            RenderSelectedCourseCard();
            if (ProgramPickerFlyout.IsOpen)
            {
                RenderProgramCatalogFlyout();
            }
            UpdateLiveSummaryAndReadiness();
        };
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _editScope = OfflineAccountScope.Capture(_session);
        _editingDetail = null;
        _sectionIndex = 0;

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
        ModePillText.Text = _isEdit ? "Edit Record" : "Single Intake";
        FooterSubmitButton.Content = _isEdit ? "Save Changes" : "Create Student";

        SwitchBatchButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        EditDocsButton.Visibility = _isEdit ? Visibility.Visible : Visibility.Collapsed;
        EditProfileButton.Visibility = _isEdit ? Visibility.Visible : Visibility.Collapsed;
        SaveDraftButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        SaveAndAddAnotherButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        CreateAndEnrollButton.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;

        ProvisionPortalSwitch.Visibility = _isEdit ? Visibility.Collapsed : Visibility.Visible;
        SendActivationRow.Visibility = !_isEdit && ProvisionPortalSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        AutoIdToggle.IsOn = !_isEdit;
        ManualIdPanel.Visibility = _isEdit ? Visibility.Visible : Visibility.Collapsed;

        SyncGenderPills();
        SyncSectionPanels(animate: false);
        UpdateLiveSummaryAndReadiness();
    }

    private async Task LoadInitialDataAsync()
    {
        LoadingSkeleton.Visibility = Visibility.Visible;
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
                    AutoIdHelperText.Text = $"Next available ID is {_options.SuggestedStudentId}. Turn off to enter a custom ID.";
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
            LoadingSkeleton.Visibility = Visibility.Collapsed;
        }
    }

    private void PopulateOptionControls(StudentOptionsDto opt)
    {
        _allCourses = opt.Courses ?? [];
        _allParsedCourses = CourseOptionCatalogParser.ParseAll(_allCourses);
        BuildStudentTypePills(opt.StudentTypes ?? [new("college", "College"), new("shs", "SHS"), new("jhs", "JHS"), new("elem", "Elem")]);
        FillCombo(StatusCombo, opt.Statuses ?? [new("enrolled", "Enrolled"), new("applicant", "Applicant"), new("pending", "Pending"), new("graduated", "Graduated"), new("inactive", "Inactive"), new("dropped", "Dropped")], "applicant");
        AdaptAcademicOptionsForStudentType(preserveSelection: false);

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
        foreach (var t in types.Take(5))
        {
            var cleanedLabel = t.Label.Trim();
            if (cleanedLabel.EndsWith(" Students", StringComparison.OrdinalIgnoreCase))
            {
                cleanedLabel = cleanedLabel[..^" Students".Length].Trim();
            }
            else if (cleanedLabel.EndsWith(" Student", StringComparison.OrdinalIgnoreCase))
            {
                cleanedLabel = cleanedLabel[..^" Student".Length].Trim();
            }

            var shortLabel = t.Value.ToLowerInvariant() switch
            {
                "college" => "College",
                "shs" or "senior_high" => "SHS",
                "jhs" or "junior_high" => "JHS",
                "elem" or "elementary" => "Elem",
                "tesda" or "tvet" or "tesda_qualification" => "TESDA",
                _ => cleanedLabel.Length > 14 ? $"{cleanedLabel[..13].TrimEnd()}…" : cleanedLabel,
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
                if (string.Equals(_selectedStudentType, capturedVal, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _selectedStudentType = capturedVal;
                SyncStudentTypePills(adaptOptions: true);
                UpdateLrnValidation();
                UpdateLiveSummaryAndReadiness();
            };
            StudentTypePillsPanel.Children.Add(btn);
        }

        if (types.Count > 0 && !types.Any(t => string.Equals(t.Value, _selectedStudentType, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedStudentType = types[0].Value;
        }
        SyncStudentTypePills(adaptOptions: false);
    }

    private void SyncStudentTypePills(bool adaptOptions)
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

        var normalized = _selectedStudentType.ToLowerInvariant();
        StudentTypeHelperText.Text = normalized switch
        {
            "shs" or "senior_high" => "Senior High mode: adapts to Grade 11–12 levels, SHS strands, and DepEd LRN.",
            "jhs" or "junior_high" => "Junior High mode: adapts to Grade 7–10 levels and Basic Ed defaults.",
            "elem" or "elementary" => "Elementary mode: adapts to Grade 1–6 levels and Basic Ed defaults.",
            "tesda" or "tvet" or "tesda_qualification" => "TESDA mode: filters technical-vocational qualifications and competencies.",
            _ => "College mode: adapts to degree programs, 1st–4th Year levels, and CHED reporting.",
        };

        CourseFieldLabel.Text = normalized switch
        {
            "shs" or "senior_high" => "Program / SHS Track & Strand *",
            "tesda" or "tvet" or "tesda_qualification" => "TESDA Qualification / Program *",
            _ => "Program / Course *",
        };

        if (adaptOptions)
        {
            AdaptAcademicOptionsForStudentType(preserveSelection: true);
        }
    }

    private void AdaptAcademicOptionsForStudentType(bool preserveSelection)
    {
        var normalized = _selectedStudentType.ToLowerInvariant();
        var prevCourseId = preserveSelection ? _selectedCourseId : null;
        var prevYear = preserveSelection ? SelectedTag(YearLevelCombo) : null;

        // 1. Dynamically adapt Year / Grade Levels by Student Type
        List<KeyLabelOptionDto> yearLevels = normalized switch
        {
            "shs" or "senior_high" => [new("11", "Grade 11"), new("12", "Grade 12")],
            "jhs" or "junior_high" => [new("7", "Grade 7"), new("8", "Grade 8"), new("9", "Grade 9"), new("10", "Grade 10")],
            "elem" or "elementary" => [new("1", "Grade 1"), new("2", "Grade 2"), new("3", "Grade 3"), new("4", "Grade 4"), new("5", "Grade 5"), new("6", "Grade 6")],
            _ => _options?.YearLevels is { Count: > 0 } serverLevels
                ? serverLevels
                : [new("1", "1st Year"), new("2", "2nd Year"), new("3", "3rd Year"), new("4", "4th Year")],
        };

        var targetYear = !string.IsNullOrWhiteSpace(prevYear) && yearLevels.Any(y => string.Equals(y.Value, prevYear, StringComparison.OrdinalIgnoreCase))
            ? prevYear
            : yearLevels[0].Value;
        FillCombo(YearLevelCombo, yearLevels, targetYear);

        // 2. Smartly filter courses by Student Type (works with or without explicit curriculum_kind)
        _typeFilteredCourses = CourseOptionCatalogParser.FilterForStudentType(_allCourses, _selectedStudentType);
        var groups = CourseOptionCatalogParser.BuildGroups(_typeFilteredCourses);
        CourseCountHint.Text = _typeFilteredCourses.Count switch
        {
            0 => string.Empty,
            1 => "1 program available",
            _ when groups.Count < _typeFilteredCourses.Count => $"{groups.Count} programs · {_typeFilteredCourses.Count} curricula",
            _ => $"{_typeFilteredCourses.Count} programs available",
        };

        // 3. Preserve current course if valid for type, otherwise default to the newest curriculum
        if (!string.IsNullOrWhiteSpace(prevCourseId)
            && _typeFilteredCourses.Any(c => string.Equals(c.Id, prevCourseId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedCourseId = prevCourseId;
        }
        else
        {
            _selectedCourseId = CourseOptionCatalogParser.PickBestDefaultCourse(_typeFilteredCourses)?.Id;
        }

        RenderSelectedCourseCard();
        if (ProgramPickerFlyout.IsOpen)
        {
            SyncLatestCurriculaToggleForCurrentSource();
            RenderProgramCatalogFlyout();
        }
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

    private ParsedCourseOption? GetSelectedParsedCourse() =>
        string.IsNullOrWhiteSpace(_selectedCourseId)
            ? null
            : _allParsedCourses.FirstOrDefault(p => string.Equals(p.Course.Id, _selectedCourseId, StringComparison.OrdinalIgnoreCase));

    private void SelectCourseById(string? courseId, bool closeFlyout = false)
    {
        if (string.IsNullOrWhiteSpace(courseId))
        {
            return;
        }

        if (_allCourses.Any(c => string.Equals(c.Id, courseId, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedCourseId = courseId;
        }

        RenderSelectedCourseCard();
        UpdateLiveSummaryAndReadiness();

        if (closeFlyout)
        {
            ProgramPickerFlyout.Hide();
        }
    }

    private void RenderSelectedCourseCard()
    {
        if (!_isReady) return;
        var selected = GetSelectedParsedCourse();
        SelectedCourseMetaPills.Children.Clear();
        QuickTrackButtonsPanel.Children.Clear();

        if (selected is null)
        {
            SelectedCourseCodeText.Text = "—";
            SelectedCourseTitleText.Text = "Select a program or curriculum...";
            SelectedCourseTitleText.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
            QuickTrackSwitchRow.Visibility = Visibility.Collapsed;
            return;
        }

        SelectedCourseCodeText.Text = selected.ShortBadgeCode;
        SelectedCourseTitleText.Text = selected.DisplayTitle;
        SelectedCourseTitleText.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush");

        if (!string.IsNullOrWhiteSpace(selected.CurriculumYear))
        {
            var yearText = selected.IsLatestInGroup
                ? $"{selected.CurriculumYear} · Latest"
                : $"{selected.CurriculumYear} · Older";
            SelectedCourseMetaPills.Children.Add(CreateCourseMetaPill(
                yearText,
                selected.IsLatestInGroup ? "KoSuccessSoftBrush" : "KoWarningSoftBrush",
                selected.IsLatestInGroup ? "KoSuccessBrush" : "KoWarningBrush"));
        }

        if (!string.IsNullOrWhiteSpace(selected.Track))
        {
            SelectedCourseMetaPills.Children.Add(CreateCourseMetaPill(
                selected.Track,
                "KoInfoSoftBrush",
                "KoInfoBrush"));
        }

        SelectedCourseMetaPills.Children.Add(CreateCourseMetaPill(
            selected.CategoryLabel,
            "KoSurfaceSubtleBrush",
            "TextFillColorSecondaryBrush",
            borderKey: "KoHairlineBorderBrush"));

        if (!string.IsNullOrWhiteSpace(selected.Specialization))
        {
            SelectedCourseMetaPills.Children.Add(new TextBlock
            {
                Text = selected.Specialization,
                FontSize = 11,
                Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 260,
            });
        }

        // Inline 1-click sibling track switcher when same program + year has 2–4 tracks (e.g., ABM / NON-ABM)
        var siblings = _allParsedCourses
            .Where(p => string.Equals(p.GroupKey, selected.GroupKey, StringComparison.OrdinalIgnoreCase)
                && p.YearSortKey == selected.YearSortKey)
            .OrderBy(p => p.Track, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (siblings.Count is >= 2 and <= 4)
        {
            QuickTrackSwitchRow.Visibility = Visibility.Visible;
            QuickTrackLabel.Text = string.IsNullOrWhiteSpace(selected.CurriculumYear)
                ? "Track:"
                : $"{selected.CurriculumYear} track:";

            foreach (var sibling in siblings)
            {
                var capturedId = sibling.Course.Id;
                var isActive = string.Equals(capturedId, _selectedCourseId, StringComparison.OrdinalIgnoreCase);
                var label = string.IsNullOrWhiteSpace(sibling.Track) ? "Standard" : sibling.Track;
                var trackBtn = BuildTrackPillButton(label, isActive, () => SelectCourseById(capturedId, closeFlyout: false));
                QuickTrackButtonsPanel.Children.Add(trackBtn);
            }
        }
        else
        {
            QuickTrackSwitchRow.Visibility = Visibility.Collapsed;
        }
    }

    private Border CreateCourseMetaPill(string text, string bgKey, string fgKey, string? borderKey = null)
    {
        var border = new Border
        {
            Padding = new Thickness(7, 2, 7, 2),
            CornerRadius = new CornerRadius(10),
            Background = ThemeBrushHelper.GetBrush(this, bgKey),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeBrushHelper.GetBrush(this, fgKey),
            },
        };

        if (!string.IsNullOrWhiteSpace(borderKey))
        {
            border.BorderBrush = ThemeBrushHelper.GetBrush(this, borderKey);
            border.BorderThickness = new Thickness(1);
        }

        return border;
    }

    private Button BuildTrackPillButton(string label, bool isActive, Action onClick)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (isActive)
        {
            panel.Children.Add(new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 10,
                Foreground = ThemeBrushHelper.GetBrush(this, "TextOnAccentFillColorPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = ThemeBrushHelper.GetBrush(this, isActive ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var btn = new Button
        {
            Height = 23,
            Padding = new Thickness(9, 0, 9, 0),
            CornerRadius = new CornerRadius(11),
            Content = panel,
        };

        if (isActive)
        {
            if (Application.Current?.Resources.TryGetValue("KoPrimaryButtonStyle", out var primaryObj) == true
                && primaryObj is Style primaryStyle)
            {
                btn.Style = primaryStyle;
            }
            btn.CornerRadius = new CornerRadius(11);
        }
        else
        {
            btn.Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");
            btn.BorderBrush = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush");
            btn.BorderThickness = new Thickness(1);
        }

        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void SyncLatestCurriculaToggleForCurrentSource()
    {
        var activeGroups = CourseOptionCatalogParser.BuildGroups(_typeFilteredCourses.Count > 0 ? _typeFilteredCourses : _allCourses);
        var hasMultiYear = activeGroups.Any(g => g.HasOlderCurricula);
        LatestCurriculaToggle.Visibility = hasMultiYear ? Visibility.Visible : Visibility.Collapsed;
        LatestCurriculaToggle.IsChecked = hasMultiYear;
    }

    private void ProgramPickerFlyout_Opening(object? sender, object e)
    {
        _programCategoryFilter = "all";
        _showAllCatalogTypes = false;
        _expandedLegacyGroups.Clear();
        ProgramCatalogSearchBox.Text = string.Empty;

        // Size flyout cleanly to fit inside the visible window (never clipping the footer)
        if (XamlRoot is not null)
        {
            var winHeight = XamlRoot.Size.Height;
            var btnBottom = 420.0;
            try
            {
                var pt = ProgramPickerButton.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
                btnBottom = pt.Y + ProgramPickerButton.ActualHeight;
            }
            catch
            {
            }

            var spaceBelow = winHeight - btnBottom - 20;
            var spaceAbove = btnBottom - ProgramPickerButton.ActualHeight - 64;
            if (spaceBelow >= 280 || spaceBelow >= spaceAbove)
            {
                ProgramPickerFlyout.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
                ProgramCatalogGrid.MaxHeight = Math.Clamp(spaceBelow, 260, 480);
            }
            else
            {
                ProgramPickerFlyout.Placement = FlyoutPlacementMode.TopEdgeAlignedLeft;
                ProgramCatalogGrid.MaxHeight = Math.Clamp(spaceAbove, 260, 480);
            }
        }

        SyncLatestCurriculaToggleForCurrentSource();
        RenderProgramCatalogFlyout();
    }

    private void ProgramPickerFlyout_Opened(object? sender, object e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            ProgramCatalogSearchBox.Focus(FocusState.Programmatic);
        });
    }

    private void LatestCurriculaToggle_Click(object sender, RoutedEventArgs e)
    {
        RenderProgramCatalogFlyout();
    }

    private void ProgramCatalogSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        RenderProgramCatalogFlyout();
    }

    private void ShowAllCatalogTypesBtn_Click(object sender, RoutedEventArgs e)
    {
        _showAllCatalogTypes = !_showAllCatalogTypes;
        _programCategoryFilter = "all";
        RenderProgramCatalogFlyout();
    }

    private void RenderProgramCatalogFlyout()
    {
        var query = (ProgramCatalogSearchBox.Text ?? string.Empty).Trim();
        var hasQuery = !string.IsNullOrWhiteSpace(query);
        var hasTypeFilter = _typeFilteredCourses.Count > 0 && _typeFilteredCourses.Count < _allCourses.Count;

        // When user searches explicitly, search across all courses so nothing is hidden
        var rawSource = (_showAllCatalogTypes || hasQuery || !hasTypeFilter) ? _allCourses : _typeFilteredCourses;
        var parsedSource = CourseOptionCatalogParser.ParseAll(rawSource);

        // Rebuild dynamic category filter pills using ToggleButton (never dismisses flyout!)
        RebuildProgramCategoryFilterPills(parsedSource);

        var filteredParsed = parsedSource.Where(p =>
            (_programCategoryFilter == "all" || string.Equals(p.CategoryKey, _programCategoryFilter, StringComparison.OrdinalIgnoreCase))
            && CourseOptionCatalogParser.MatchesQuery(p, query)).ToList();

        var groups = CourseOptionCatalogParser.BuildGroupsFromParsed(filteredParsed);
        var latestOnly = LatestCurriculaToggle.Visibility == Visibility.Visible && LatestCurriculaToggle.IsChecked == true && !hasQuery;

        ProgramCatalogCountBadge.Text = groups.Count == 1
            ? "1 program"
            : $"{groups.Count} programs · {filteredParsed.Count} curricula";

        ShowAllCatalogTypesBtn.Visibility = hasTypeFilter && !hasQuery ? Visibility.Visible : Visibility.Collapsed;
        ShowAllCatalogTypesBtn.Content = _showAllCatalogTypes
            ? $"Filter to {StudentManagementService.FormatTypeLabel(_selectedStudentType)}"
            : $"Show all ({_allCourses.Count})";

        var selected = GetSelectedParsedCourse();
        ProgramFlyoutFooterText.Text = selected is not null
            ? $"Current: {selected.CompactSummary}"
            : "Click any program or track to select";

        ProgramCatalogListPanel.Children.Clear();

        if (groups.Count == 0)
        {
            var emptyCard = new Border
            {
                Padding = new Thickness(20, 26, 20, 26),
                CornerRadius = new CornerRadius(10),
                Background = ThemeBrushHelper.GetBrush(this, "CardBackgroundFillColorDefaultBrush"),
                BorderBrush = ThemeBrushHelper.GetBrush(this, "CardStrokeColorDefaultBrush"),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    Spacing = 6,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new FontIcon
                        {
                            Glyph = "\uE721",
                            FontSize = 20,
                            Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorTertiaryBrush"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = "No matching programs found",
                            FontSize = 13,
                            FontWeight = FontWeights.SemiBold,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = "Try searching by acronym (BSBA, BSHM, ACT), track (ABM), or qualification (NC II).",
                            FontSize = 11.5,
                            Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush"),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            };
            ProgramCatalogListPanel.Children.Add(emptyCard);
            return;
        }

        foreach (var group in groups)
        {
            ProgramCatalogListPanel.Children.Add(
                group.IsSingleOption
                    ? BuildSingleProgramCard(group.PrimaryOption)
                    : BuildGroupedProgramCard(group, latestOnly));
        }
    }

    private void RebuildProgramCategoryFilterPills(IReadOnlyList<ParsedCourseOption> parsedSource)
    {
        ProgramCategoryFilterPanel.Children.Clear();
        var counts = parsedSource
            .GroupBy(p => p.CategoryKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.GroupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count(), StringComparer.OrdinalIgnoreCase);

        if (counts.Count <= 1)
        {
            ProgramCategoryFilterPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ProgramCategoryFilterPanel.Visibility = Visibility.Visible;
        var totalFamilies = parsedSource.Select(x => x.GroupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count();

        (string Key, string Label, int Count)[] tabs =
        [
            ("all", "All", totalFamilies),
            ("degree", "Degree", counts.GetValueOrDefault("degree", 0)),
            ("associate", "Associate", counts.GetValueOrDefault("associate", 0)),
            ("shs", "SHS", counts.GetValueOrDefault("shs", 0)),
            ("tesda", "TESDA", counts.GetValueOrDefault("tesda", 0)),
            ("other", "Other", counts.GetValueOrDefault("other", 0)),
        ];

        foreach (var (key, label, count) in tabs)
        {
            if (key != "all" && count == 0 && !string.Equals(_programCategoryFilter, key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var capturedKey = key;
            var isActive = string.Equals(_programCategoryFilter, key, StringComparison.OrdinalIgnoreCase);
            var toggle = new ToggleButton
            {
                Height = 25,
                Padding = new Thickness(10, 0, 10, 0),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                IsChecked = isActive,
                Content = key == "all" ? $"All ({count})" : $"{label} ({count})",
            };
            toggle.Click += (_, _) =>
            {
                _programCategoryFilter = capturedKey;
                RenderProgramCatalogFlyout();
            };
            ProgramCategoryFilterPanel.Children.Add(toggle);
        }
    }

    private Border BuildSingleProgramCard(ParsedCourseOption opt)
    {
        var isSelected = string.Equals(opt.Course.Id, _selectedCourseId, StringComparison.OrdinalIgnoreCase);
        var subtleStyle = Application.Current?.Resources.TryGetValue("KoSubtleButtonStyle", out var sObj) == true
            ? sObj as Style
            : null;

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrushHelper.GetBrush(this, "CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, isSelected ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(isSelected ? 1.5 : 1),
            Padding = new Thickness(2),
        };

        var row = new Grid { ColumnSpacing = 9 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var codeTile = new Border
        {
            MinWidth = 60,
            Height = 28,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ThemeBrushHelper.GetBrush(this, isSelected ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, isSelected ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = opt.ShortBadgeCode,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = ThemeBrushHelper.GetBrush(this, isSelected ? "KoBrandAccentTextBrush" : "TextFillColorPrimaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var infoStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = opt.DisplayTitle,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        if (!string.IsNullOrWhiteSpace(opt.Specialization))
        {
            infoStack.Children.Add(new TextBlock
            {
                Text = opt.Specialization,
                FontSize = 10.5,
                Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorTertiaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var rightBadges = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (!string.IsNullOrWhiteSpace(opt.CurriculumYear))
        {
            rightBadges.Children.Add(CreateCourseMetaPill(opt.CurriculumYear, "KoSuccessSoftBrush", "KoSuccessBrush"));
        }
        if (!string.IsNullOrWhiteSpace(opt.Track))
        {
            rightBadges.Children.Add(CreateCourseMetaPill(opt.Track, "KoInfoSoftBrush", "KoInfoBrush"));
        }
        rightBadges.Children.Add(CreateCourseMetaPill(opt.CategoryLabel, "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush", borderKey: "KoHairlineBorderBrush"));

        if (isSelected)
        {
            rightBadges.Children.Add(new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 0),
                Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush"),
                Child = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 10,
                    Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }

        Grid.SetColumn(codeTile, 0);
        Grid.SetColumn(infoStack, 1);
        Grid.SetColumn(rightBadges, 2);
        row.Children.Add(codeTile);
        row.Children.Add(infoStack);
        row.Children.Add(rightBadges);

        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(7, 5, 7, 5),
            CornerRadius = new CornerRadius(6),
            Style = subtleStyle,
            Content = row,
        };
        var capturedId = opt.Course.Id;
        btn.Click += (_, _) => SelectCourseById(capturedId, closeFlyout: true);

        card.PointerEntered += (_, _) =>
        {
            if (!isSelected) card.BorderBrush = ThemeBrushHelper.GetBrush(this, "ControlStrongStrokeColorDefaultBrush");
        };
        card.PointerExited += (_, _) =>
        {
            if (!isSelected) card.BorderBrush = ThemeBrushHelper.GetBrush(this, "CardStrokeColorDefaultBrush");
        };

        card.Child = btn;
        return card;
    }

    private Border BuildGroupedProgramCard(CourseProgramGroup group, bool latestOnly)
    {
        var groupContainsSelected = group.YearBuckets
            .SelectMany(b => b.Options)
            .Any(o => string.Equals(o.Course.Id, _selectedCourseId, StringComparison.OrdinalIgnoreCase));

        var subtleStyle = Application.Current?.Resources.TryGetValue("KoSubtleButtonStyle", out var sObj) == true
            ? sObj as Style
            : null;

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrushHelper.GetBrush(this, "CardBackgroundFillColorDefaultBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, groupContainsSelected ? "KoBrandAccentBrush" : "CardStrokeColorDefaultBrush"),
            BorderThickness = new Thickness(groupContainsSelected ? 1.5 : 1),
            Padding = new Thickness(9, 7, 9, 7),
        };

        var rootStack = new StackPanel { Spacing = 5 };

        var isExpanded = _expandedLegacyGroups.Contains(group.GroupKey);
        var visibleBuckets = new List<CourseYearBucket>();
        var hiddenBuckets = new List<CourseYearBucket>();

        for (var i = 0; i < group.YearBuckets.Count; i++)
        {
            var bucket = group.YearBuckets[i];
            var bucketHasSelected = bucket.Options.Any(o => string.Equals(o.Course.Id, _selectedCourseId, StringComparison.OrdinalIgnoreCase));

            if (!latestOnly || isExpanded || i == 0 || bucketHasSelected)
            {
                visibleBuckets.Add(bucket);
            }
            else
            {
                hiddenBuckets.Add(bucket);
            }
        }

        // Compact single-line family header with inline "+N older" toggle
        var headerGrid = new Grid { ColumnSpacing = 9 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var codeTile = new Border
        {
            MinWidth = 54,
            Height = 24,
            Padding = new Thickness(7, 0, 7, 0),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Background = ThemeBrushHelper.GetBrush(this, groupContainsSelected ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, groupContainsSelected ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = group.BaseCode.Length > 10 ? group.BaseCode[..10] : group.BaseCode,
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = ThemeBrushHelper.GetBrush(this, groupContainsSelected ? "KoBrandAccentTextBrush" : "TextFillColorPrimaryBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var titleText = new TextBlock
        {
            Text = group.DisplayTitle,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };

        Grid.SetColumn(codeTile, 0);
        Grid.SetColumn(titleText, 1);
        headerGrid.Children.Add(codeTile);
        headerGrid.Children.Add(titleText);

        if (hiddenBuckets.Count > 0)
        {
            var hiddenCount = hiddenBuckets.Sum(b => b.Options.Count);
            var hiddenYears = string.Join(", ", hiddenBuckets.Select(b => b.YearLabel));
            var expandBtn = new Button
            {
                Height = 22,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(11),
                Style = subtleStyle,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = $"+{hiddenCount} older",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush"),
                },
            };
            ToolTipService.SetToolTip(expandBtn, $"Show older curricula: {hiddenYears}");
            var capturedGroupKey = group.GroupKey;
            expandBtn.Click += (_, _) =>
            {
                _expandedLegacyGroups.Add(capturedGroupKey);
                RenderProgramCatalogFlyout();
            };
            Grid.SetColumn(expandBtn, 2);
            headerGrid.Children.Add(expandBtn);
        }
        else if (isExpanded && group.HasOlderCurricula && latestOnly)
        {
            var collapseBtn = new Button
            {
                Height = 22,
                Padding = new Thickness(7, 0, 7, 0),
                CornerRadius = new CornerRadius(11),
                Style = subtleStyle,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = "Hide older",
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush"),
                },
            };
            var capturedGroupKey = group.GroupKey;
            collapseBtn.Click += (_, _) =>
            {
                _expandedLegacyGroups.Remove(capturedGroupKey);
                RenderProgramCatalogFlyout();
            };
            Grid.SetColumn(collapseBtn, 2);
            headerGrid.Children.Add(collapseBtn);
        }
        else
        {
            var catPill = CreateCourseMetaPill(group.CategoryLabel, "KoSurfaceSubtleBrush", "TextFillColorTertiaryBrush", borderKey: "KoHairlineBorderBrush");
            Grid.SetColumn(catPill, 2);
            headerGrid.Children.Add(catPill);
        }

        rootStack.Children.Add(headerGrid);

        // Compact curriculum year + track rows indented neatly to align with the title
        var bucketsStack = new StackPanel { Spacing = 4, Margin = new Thickness(63, 0, 0, 0) };
        foreach (var bucket in visibleBuckets)
        {
            var bucketGrid = new Grid { ColumnSpacing = 8 };
            bucketGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(122) });
            bucketGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var yearCol = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            yearCol.Children.Add(new TextBlock
            {
                Text = bucket.YearLabel,
                FontSize = 11.5,
                FontWeight = bucket.IsLatest ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = ThemeBrushHelper.GetBrush(this, bucket.IsLatest ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (bucket.IsLatest)
            {
                yearCol.Children.Add(CreateCourseMetaPill("Latest", "KoSuccessSoftBrush", "KoSuccessBrush"));
            }

            // Wrap-safe compact track pill rows (up to 4 pills per horizontal row)
            var tracksContainer = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            StackPanel? currentRow = null;
            for (var idx = 0; idx < bucket.Options.Count; idx++)
            {
                if (idx % 4 == 0)
                {
                    currentRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                    tracksContainer.Children.Add(currentRow);
                }

                var opt = bucket.Options[idx];
                var capturedId = opt.Course.Id;
                var isActive = string.Equals(capturedId, _selectedCourseId, StringComparison.OrdinalIgnoreCase);
                var pillLabel = !string.IsNullOrWhiteSpace(opt.Track)
                    ? opt.Track
                    : (bucket.Options.Count == 1 ? "Standard curriculum" : opt.Course.Code);

                var pillBtn = BuildTrackPillButton(pillLabel, isActive, () => SelectCourseById(capturedId, closeFlyout: true));
                ToolTipService.SetToolTip(pillBtn, opt.Course.DisplayLabel);
                currentRow!.Children.Add(pillBtn);
            }

            Grid.SetColumn(yearCol, 0);
            Grid.SetColumn(tracksContainer, 1);
            bucketGrid.Children.Add(yearCol);
            bucketGrid.Children.Add(tracksContainer);
            bucketsStack.Children.Add(bucketGrid);
        }

        rootStack.Children.Add(bucketsStack);
        card.Child = rootStack;
        return card;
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
        SyncStudentTypePills(adaptOptions: true);
        SelectByTag(StatusCombo, d.StatusKey);
        SelectByTag(YearLevelCombo, d.AcademicYear.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrWhiteSpace(d.CourseId))
        {
            SelectCourseById(d.CourseId, closeFlyout: false);
        }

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
        UpdateEmailValidation();
        UpdateLiveSummaryAndReadiness();
    }

    private void PopulateFromDraft(CreateStudentRequest req)
    {
        _selectedStudentType = string.IsNullOrWhiteSpace(req.StudentType) ? "college" : req.StudentType;
        SyncStudentTypePills(adaptOptions: true);
        SelectByTag(StatusCombo, req.Status);
        SelectByTag(YearLevelCombo, req.AcademicYear.ToString(CultureInfo.InvariantCulture));
        if (req.CourseId.HasValue)
        {
            var cidStr = req.CourseId.Value.ToString(CultureInfo.InvariantCulture);
            SelectCourseById(cidStr, closeFlyout: false);
        }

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
        UpdateEmailValidation();
        UpdateLiveSummaryAndReadiness();
    }

    private CreateStudentRequest BuildCreateRequest()
    {
        int? courseId = int.TryParse(_selectedCourseId, out var cid) ? cid : null;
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
    // Horizontal 4-Step Navigation & Smooth Section Transition
    // =========================================================================

    private void SectionNav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out var idx) && idx is >= 0 and <= 3)
        {
            NavigateToSection(idx);
        }
    }

    private void NavigateToSection(int targetIndex)
    {
        if (targetIndex < 0 || targetIndex > 3) return;
        var changed = _sectionIndex != targetIndex;
        _sectionIndex = targetIndex;
        SyncSectionPanels(animate: changed);
        FormCanvasScroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    private void SyncSectionPanels(bool animate)
    {
        if (!_isReady) return;
        StackPanel[] panels = [SectionPanel0, SectionPanel1, SectionPanel2, SectionPanel3];
        Border[] navBars = [NavBar0, NavBar1, NavBar2, NavBar3];
        TextBlock[] navTitles = [NavTitle0, NavTitle1, NavTitle2, NavTitle3];
        Border[] navBadges = [NavStepBadge0, NavStepBadge1, NavStepBadge2, NavStepBadge3];
        TextBlock[] navStatuses = [NavStatus0, NavStatus1, NavStatus2, NavStatus3];

        var hasEssentials = !string.IsNullOrWhiteSpace(FirstNameBox.Text)
            && !string.IsNullOrWhiteSpace(LastNameBox.Text)
            && GetSelectedParsedCourse() is not null;

        for (var i = 0; i < panels.Length; i++)
        {
            var isActive = i == _sectionIndex;
            panels[i].Visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
            navBars[i].Background = isActive
                ? ThemeBrushHelper.GetBrush(this, "KoBrandAccentBrush")
                : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            navTitles[i].FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
            navTitles[i].Foreground = ThemeBrushHelper.GetBrush(this, isActive ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");

            if (i == 0 && hasEssentials)
            {
                navStatuses[i].Text = "✓";
                navBadges[i].Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
                navStatuses[i].Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            }
            else if (isActive)
            {
                navStatuses[i].Text = (i + 1).ToString(CultureInfo.InvariantCulture);
                navBadges[i].Background = ThemeBrushHelper.GetBrush(this, "KoBrandAccentSoftBrush");
                navStatuses[i].Foreground = ThemeBrushHelper.GetBrush(this, "KoBrandAccentTextBrush");
            }
            else
            {
                navStatuses[i].Text = (i + 1).ToString(CultureInfo.InvariantCulture);
                navBadges[i].Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");
                navStatuses[i].Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
            }
        }

        StepCounterText.Text = _sectionIndex == 0
            ? "Step 1 of 4 · All required fields are on this page"
            : $"Step {_sectionIndex + 1} of 4 · {SectionTitles[_sectionIndex]}";

        PrevStepButton.IsEnabled = _sectionIndex > 0;
        NextStepButton.Visibility = _sectionIndex < 3 ? Visibility.Visible : Visibility.Collapsed;
        if (_sectionIndex < 3)
        {
            NextStepButton.Content = $"Next: {SectionTitles[_sectionIndex + 1]} →";
        }

        if (_sectionIndex == 3)
        {
            RenderReviewSummary();
        }

        if (animate && !EnterpriseVisualHelper.ReduceAnimations)
        {
            AnimateSectionEntrance();
        }
    }

    private void AnimateSectionEntrance()
    {
        SectionHost.Opacity = 0.0;
        SectionTransitionTransform.Y = 8;

        var sb = new Storyboard();
        var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 4 };

        var fade = new DoubleAnimation
        {
            From = 0.0,
            To = 1.0,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(fade, SectionHost);
        Storyboard.SetTargetProperty(fade, "Opacity");

        var slide = new DoubleAnimation
        {
            From = 8,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(180)),
            EasingFunction = ease,
        };
        Storyboard.SetTarget(slide, SectionHost);
        Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(TranslateTransform.Y)");

        sb.Children.Add(fade);
        sb.Children.Add(slide);
        sb.Begin();
    }

    private void PrevStep_Click(object sender, RoutedEventArgs e)
    {
        if (_sectionIndex <= 0) return;
        NavigateToSection(_sectionIndex - 1);
    }

    private void NextStep_Click(object sender, RoutedEventArgs e)
    {
        if (_sectionIndex >= 3) return;
        NavigateToSection(_sectionIndex + 1);
    }

    // =========================================================================
    // Quick-Jump Checklist Handlers
    // =========================================================================

    private void JumpToName_Click(object sender, RoutedEventArgs e)
    {
        NavigateToSection(0);
        FirstNameBox.Focus(FocusState.Programmatic);
    }

    private void JumpToProgram_Click(object sender, RoutedEventArgs e)
    {
        NavigateToSection(0);
        ProgramPickerFlyout.ShowAt(ProgramPickerButton);
    }

    private void JumpToEmail_Click(object sender, RoutedEventArgs e)
    {
        NavigateToSection(0);
        EmailBox.Focus(FocusState.Programmatic);
    }

    private void JumpToEmergency_Click(object sender, RoutedEventArgs e)
    {
        NavigateToSection(1);
        EmergNameBox.Focus(FocusState.Programmatic);
    }

    // =========================================================================
    // Live Student Card, Readiness & Review Summary
    // =========================================================================

    private void UpdateLiveSummaryAndReadiness()
    {
        if (!_isReady) return;

        var first = FirstNameBox.Text.Trim();
        var last = LastNameBox.Text.Trim();
        var fullName = string.Join(" ", new[] { first, MiddleNameBox.Text.Trim(), last, SuffixBox.Text.Trim() }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var hasName = !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(last);
        var selectedCourse = GetSelectedParsedCourse();
        var hasCourse = selectedCourse is not null;
        var emailTrim = EmailBox.Text.Trim();
        var hasValidEmail = !string.IsNullOrWhiteSpace(emailTrim) && IsValidEmailFormat(emailTrim);
        var hasPhoto = _pendingPhotoBytes is not null;
        var hasEmergency = !string.IsNullOrWhiteSpace(EmergNameBox.Text) && !string.IsNullOrWhiteSpace(EmergPhoneBox.Text);

        NameValidBadge.Text = hasName ? "✓ Complete" : string.Empty;

        // Update Step 1 badge checkmark dynamically
        if (hasName && hasCourse)
        {
            NavStatus0.Text = "✓";
            NavStepBadge0.Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
            NavStatus0.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
        }
        else
        {
            NavStatus0.Text = "1";
            NavStepBadge0.Background = ThemeBrushHelper.GetBrush(this, _sectionIndex == 0 ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush");
            NavStatus0.Foreground = ThemeBrushHelper.GetBrush(this, _sectionIndex == 0 ? "KoBrandAccentTextBrush" : "TextFillColorSecondaryBrush");
        }

        // Right-Rail Live Student Card
        var displayName = string.IsNullOrWhiteSpace(fullName) ? "New Student" : fullName;
        LiveCardNameText.Text = displayName;
        LiveCardAvatar.DisplayName = displayName;

        LiveCardIdText.Text = AutoIdToggle.IsOn
            ? (string.IsNullOrWhiteSpace(_options?.SuggestedStudentId) ? "Auto ID on save" : $"Auto · {_options.SuggestedStudentId}")
            : (string.IsNullOrWhiteSpace(StudentIdBox.Text) ? "Custom ID needed" : StudentIdBox.Text.Trim());

        LiveCardCategoryText.Text = StudentManagementService.FormatTypeLabel(_selectedStudentType);

        var courseShort = selectedCourse?.CompactSummary ?? "Unassigned";
        var levelLabel = (YearLevelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "1st Year";
        LiveCardPlacementText.Text = $"{courseShort} · {levelLabel}";

        LiveCardEmailText.Text = string.IsNullOrWhiteSpace(emailTrim) ? "Not set" : emailTrim;
        LiveCardEmailText.Foreground = ThemeBrushHelper.GetBrush(this, string.IsNullOrWhiteSpace(emailTrim) ? "TextFillColorTertiaryBrush" : "TextFillColorPrimaryBrush");

        var statusTag = SelectedTag(StatusCombo, "applicant").ToLowerInvariant();
        var statusLabel = (StatusCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Applicant";
        LiveCardStatusText.Text = statusLabel;
        var (statusBg, statusFg) = statusTag switch
        {
            "enrolled" or "active" or "graduated" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
            "pending" => ("KoWarningSoftBrush", "KoWarningBrush"),
            "dropped" or "inactive" => ("KoDangerSoftBrush", "KoDangerBrush"),
            _ => ("KoInfoSoftBrush", "KoInfoBrush"),
        };
        LiveCardStatusPill.Background = ThemeBrushHelper.GetBrush(this, statusBg);
        LiveCardStatusText.Foreground = ThemeBrushHelper.GetBrush(this, statusFg);

        if (_isEdit)
        {
            LiveCardPortalText.Text = _editingDetail?.LinkedUser is not null ? "Linked ✓" : "Unlinked";
            LiveCardPortalText.Foreground = ThemeBrushHelper.GetBrush(this, _editingDetail?.LinkedUser is not null ? "KoSuccessBrush" : "TextFillColorSecondaryBrush");
        }
        else if (ProvisionPortalSwitch.IsOn)
        {
            LiveCardPortalText.Text = hasValidEmail ? "Auto-Create ✓" : "Needs Email";
            LiveCardPortalText.Foreground = ThemeBrushHelper.GetBrush(this, hasValidEmail ? "KoSuccessBrush" : "KoWarningBrush");
            PortalCardSubtitle.Text = hasValidEmail
                ? $"Will provision student portal login for {emailTrim}."
                : "Add a valid student Email above to automatically create a portal login.";
        }
        else
        {
            LiveCardPortalText.Text = "Skipped";
            LiveCardPortalText.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush");
            PortalCardSubtitle.Text = "Portal creation skipped. You can provision access later from Student Profile.";
        }

        // Interactive Readiness Checklist & Completeness Meter
        ApplyChecklistRow(ChkNameIcon, ChkNameState, hasName, "Done", "Required", isRequired: true);
        ApplyChecklistRow(ChkProgramIcon, ChkProgramState, hasCourse, "Done", "Required", isRequired: true);
        ApplyChecklistRow(ChkEmailIcon, ChkEmailState, hasValidEmail, "Ready", ProvisionPortalSwitch.IsOn && !_isEdit ? "For portal" : "Optional", isRequired: false);
        ApplyChecklistRow(ChkPhotoIcon, ChkPhotoState, hasPhoto, "Attached", "Optional", isRequired: false);
        ApplyChecklistRow(ChkEmergencyIcon, ChkEmergencyState, hasEmergency, "Added", "Optional", isRequired: false);

        var score = 0;
        if (hasName) score += 30;
        if (hasCourse) score += 25;
        if (hasValidEmail) score += 20;
        if (BirthDatePicker.Date.HasValue) score += 10;
        if (hasEmergency) score += 10;
        if (hasPhoto) score += 5;
        CompletenessProgressBar.Value = score;
        CompletenessPercentText.Text = $"{score}%";

        // Sticky Footer Readiness Pill
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(first)) missing.Add("First Name");
        if (string.IsNullOrWhiteSpace(last)) missing.Add("Last Name");
        if (!hasCourse) missing.Add("Program");

        if (missing.Count == 0)
        {
            ReadinessPill.Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
            ReadinessStatusText.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            ReadinessStatusText.Text = _isEdit ? "✓ Ready to save changes" : "✓ Ready to create student";

            if (PageInfoBar.IsOpen && PageInfoBar.Severity == InfoBarSeverity.Warning)
            {
                PageInfoBar.IsOpen = false;
            }
        }
        else
        {
            ReadinessPill.Background = ThemeBrushHelper.GetBrush(this, "KoWarningSoftBrush");
            ReadinessStatusText.Foreground = ThemeBrushHelper.GetBrush(this, "KoWarningBrush");
            ReadinessStatusText.Text = $"Missing: {string.Join(", ", missing)}";
        }
    }

    private void ApplyChecklistRow(FontIcon icon, TextBlock stateText, bool complete, string doneLabel, string todoLabel, bool isRequired)
    {
        if (complete)
        {
            icon.Glyph = "\uE73E";
            icon.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            stateText.Text = doneLabel;
            stateText.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
        }
        else
        {
            icon.Glyph = isRequired ? "\uE91F" : "\uE91F";
            icon.Foreground = ThemeBrushHelper.GetBrush(this, isRequired ? "KoWarningBrush" : "TextFillColorTertiaryBrush");
            stateText.Text = todoLabel;
            stateText.Foreground = ThemeBrushHelper.GetBrush(this, isRequired ? "KoWarningBrush" : "TextFillColorTertiaryBrush");
        }
    }

    private void RenderReviewSummary()
    {
        var fullName = string.Join(" ", new[] { FirstNameBox.Text.Trim(), MiddleNameBox.Text.Trim(), LastNameBox.Text.Trim(), SuffixBox.Text.Trim() }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var selectedCourse = GetSelectedParsedCourse();
        var courseLabel = selectedCourse is not null
            ? $"{selectedCourse.DisplayTitle} ({selectedCourse.CompactSummary})"
            : "—";
        var levelLabel = (YearLevelCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "—";
        var statusLabel = (StatusCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "—";
        var typeLabel = StudentManagementService.FormatTypeLabel(_selectedStudentType);
        var dobDisplay = BirthDatePicker.Date.HasValue ? BirthDatePicker.Date.Value.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture) : "—";

        ReviewSummaryContainer.Children.Clear();

        ReviewSummaryContainer.Children.Add(BuildReviewGroupCard(
            "Identity & Placement",
            editSectionIndex: 0,
            [
                ("Full Name", string.IsNullOrWhiteSpace(fullName) ? "(Missing required name)" : fullName),
                ("Student ID", AutoIdToggle.IsOn ? $"Auto-assigned ({_options?.SuggestedStudentId ?? "next available"})" : Fallback(StudentIdBox.Text)),
                ("Classification & Status", $"{typeLabel} · {statusLabel}"),
                ("Program & Level", $"{courseLabel} · {levelLabel}"),
                ("Date of Birth & Gender", $"{dobDisplay} · {_selectedGender}"),
                ("DepEd LRN", Fallback(LrnBox.Text)),
            ]));

        ReviewSummaryContainer.Children.Add(BuildReviewGroupCard(
            "Contact & Portal",
            editSectionIndex: 0,
            [
                ("Email & Mobile", $"{Fallback(EmailBox.Text)} · {Fallback(PhoneBox.Text)}"),
                ("Current Address", Fallback(CurrentAddressBox.Text)),
                ("1×1 ID Photo", string.IsNullOrWhiteSpace(_pendingPhotoFileName) ? "None attached" : _pendingPhotoFileName),
                ("Student Portal", _isEdit ? "Managed on profile" : (ProvisionPortalSwitch.IsOn ? "Will create portal account" : "Skip portal creation")),
            ]));

        ReviewSummaryContainer.Children.Add(BuildReviewGroupCard(
            "Family, Schooling & Grants",
            editSectionIndex: 1,
            [
                ("Emergency Contact", string.IsNullOrWhiteSpace(EmergNameBox.Text) ? "—" : $"{EmergNameBox.Text.Trim()} ({Fallback(EmergPhoneBox.Text)})"),
                ("Prior School", Fallback(string.IsNullOrWhiteSpace(CollegeSchoolBox.Text) ? ShsSchoolBox.Text : CollegeSchoolBox.Text)),
                ("Scholarship", string.IsNullOrWhiteSpace(SelectedTag(ScholarshipTypeCombo)) ? "None" : $"{(ScholarshipTypeCombo.SelectedItem as ComboBoxItem)?.Content} {ScholarshipDetailsBox.Text}".Trim()),
                ("Registrar Notes", Fallback(RemarksBox.Text)),
            ]));
    }

    private Border BuildReviewGroupCard(string title, int editSectionIndex, (string Label, string Value)[] items)
    {
        var subtleStyle = Application.Current?.Resources.TryGetValue("KoSubtleButtonStyle", out var styleObj) == true
            ? styleObj as Style
            : null;

        var eyebrowStyle = Application.Current?.Resources.TryGetValue("KoEyebrowStyle", out var eyebrowObj) == true
            ? eyebrowObj as Style
            : null;

        var header = new Grid();
        header.Children.Add(new TextBlock
        {
            Text = title.ToUpperInvariant(),
            Style = eyebrowStyle,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var editBtn = new Button
        {
            Height = 24,
            Padding = new Thickness(8, 0, 8, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            Style = subtleStyle,
            Content = new TextBlock
            {
                Text = "Edit",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = ThemeBrushHelper.GetBrush(this, "KoBrandAccentTextBrush"),
            },
        };
        editBtn.Click += (_, _) => NavigateToSection(editSectionIndex);
        header.Children.Add(editBtn);

        var grid = new Grid { ColumnSpacing = 20, RowSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rows = (int)Math.Ceiling(items.Length / 2.0);
        for (var r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var i = 0; i < items.Length; i++)
        {
            var cell = new StackPanel { Spacing = 1 };
            cell.Children.Add(new TextBlock
            {
                Text = items[i].Label,
                FontSize = 11,
                Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorSecondaryBrush"),
            });
            cell.Children.Add(new TextBlock
            {
                Text = items[i].Value,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetRow(cell, i / 2);
            Grid.SetColumn(cell, i % 2);
            grid.Children.Add(cell);
        }

        return new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush"),
            BorderBrush = ThemeBrushHelper.GetBrush(this, "KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = new StackPanel
            {
                Spacing = 10,
                Children = { header, grid },
            },
        };
    }

    // =========================================================================
    // Guided Control Event Handlers (Calendar, Toggles, Drag-and-Drop, Validation)
    // =========================================================================

    private void IdentityInput_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateLiveSummaryAndReadiness();
    }

    private void EmailBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isReady) return;
        UpdateEmailValidation();
        UpdateLiveSummaryAndReadiness();
    }

    private void UpdateEmailValidation()
    {
        var raw = EmailBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            EmailValidationText.Visibility = Visibility.Collapsed;
            return;
        }

        if (IsValidEmailFormat(raw))
        {
            EmailValidationText.Text = "✓ Valid email format";
            EmailValidationText.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            EmailValidationText.Visibility = Visibility.Visible;
        }
        else
        {
            EmailValidationText.Text = "Enter a complete email address (e.g. name@school.edu).";
            EmailValidationText.Foreground = ThemeBrushHelper.GetBrush(this, "KoWarningBrush");
            EmailValidationText.Visibility = Visibility.Visible;
        }
    }

    private static bool IsValidEmailFormat(string value)
    {
        var at = value.IndexOf('@');
        return at > 0 && at < value.Length - 3 && value.IndexOf('.', at + 1) > at + 1 && !value.Contains(' ');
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
        UpdateLiveSummaryAndReadiness();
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
            AgeHelperText.Text = $"{age} yrs";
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
    }

    private void UpdateLrnValidation()
    {
        var digits = new string((LrnBox.Text ?? "").Where(char.IsDigit).ToArray());
        var isBasicEd = _selectedStudentType.ToLowerInvariant() is "shs" or "senior_high" or "jhs" or "junior_high" or "elem" or "elementary";

        if (string.IsNullOrWhiteSpace(LrnBox.Text))
        {
            LrnValidationText.Text = isBasicEd
                ? "Recommended for Senior High, Junior High & Elementary students."
                : "Optional for College; 12 digits from Form 138 / SF9.";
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
            ShowBanner(InfoBarSeverity.Informational, "Enter Mother's details in the Parents card below first.");
            return;
        }
        EmergNameBox.Text = MotherNameBox.Text;
        EmergRelBox.Text = "Mother";
        EmergPhoneBox.Text = MotherPhoneBox.Text;
        if (!string.IsNullOrWhiteSpace(FamilyAddressBox.Text)) EmergAddressBox.Text = FamilyAddressBox.Text;
        UpdateLiveSummaryAndReadiness();
    }

    private void CopyFatherToEmergency_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FatherNameBox.Text) && string.IsNullOrWhiteSpace(FatherPhoneBox.Text))
        {
            ShowBanner(InfoBarSeverity.Informational, "Enter Father's details in the Parents card below first.");
            return;
        }
        EmergNameBox.Text = FatherNameBox.Text;
        EmergRelBox.Text = "Father";
        EmergPhoneBox.Text = FatherPhoneBox.Text;
        if (!string.IsNullOrWhiteSpace(FamilyAddressBox.Text)) EmergAddressBox.Text = FamilyAddressBox.Text;
        UpdateLiveSummaryAndReadiness();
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
            : "None enabled — toggle on any flag that applies to this student.";
    }

    private void PortalSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_isReady) return;
        SendActivationRow.Visibility = !_isEdit && ProvisionPortalSwitch.IsOn ? Visibility.Visible : Visibility.Collapsed;
        UpdateLiveSummaryAndReadiness();
    }

    // =========================================================================
    // Native Windows File Explorer Drag-and-Drop 1x1 Photo (on Live Card)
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

    private void RemovePhoto_Click(object sender, RoutedEventArgs e)
    {
        _pendingPhotoBytes = null;
        _pendingPhotoFileName = null;
        _pendingPhotoContentType = null;
        LiveCardAvatar.ProfilePicture = null;
        BrowsePhotoButtonText.Text = "Add 1×1 photo";
        RemovePhotoButton.Visibility = Visibility.Collapsed;
        PhotoStatusText.Text = "Tip: drag a JPG or PNG straight from File Explorer onto this card.";
        UpdateLiveSummaryAndReadiness();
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
            PhotoStatusText.Text = $"Attached: {file.Name} ({_pendingPhotoBytes.Length / 1024.0:0.#} KB) — uploads on save.";
            BrowsePhotoButtonText.Text = "Change photo";
            RemovePhotoButton.Visibility = Visibility.Visible;
            _feedback.ShowInfo("Photo Attached", $"{file.Name} is ready to upload when you save.");
            UpdateLiveSummaryAndReadiness();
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
        _feedback.ShowInfo("Draft Saved", "You can resume this student intake anytime on this PC.");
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
            NavigateToSection(0);
            FirstNameBox.Focus(FocusState.Programmatic);
            return;
        }

        var emailTrim = EmailBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(emailTrim) && !IsValidEmailFormat(emailTrim))
        {
            ShowBanner(InfoBarSeverity.Warning, "Please fix the student's Email Address format before saving.");
            NavigateToSection(0);
            EmailBox.Focus(FocusState.Programmatic);
            return;
        }

        _isSubmitting = true;
        FooterSubmitButton.IsEnabled = false;
        CreateAndEnrollButton.IsEnabled = false;
        SaveAndAddAnotherButton.IsEnabled = false;
        var origFooterContent = FooterSubmitButton.Content;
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
                        progress.Update("Uploading 1×1 student photo...");
                        var photoRes = await _studentService.UploadFixedDocumentAsync(res.Data.CreatedId, "picture_1x1", _pendingPhotoFileName, _pendingPhotoBytes, _pendingPhotoContentType ?? "image/jpeg");
                        if (!photoRes.IsSuccess)
                        {
                            photoWarn = photoRes.ErrorMessage ?? "Student was created, but the 1×1 photo upload failed.";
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
            FooterSubmitButton.Content = origFooterContent;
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
                ShowBanner(InfoBarSeverity.Warning, upload.ErrorMessage ?? "Profile changes saved, but the 1×1 photo upload failed.");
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
        _pendingPhotoContentType = null;
        LiveCardAvatar.ProfilePicture = null;
        BrowsePhotoButtonText.Text = "Add 1×1 photo";
        RemovePhotoButton.Visibility = Visibility.Collapsed;
        PhotoStatusText.Text = "Tip: drag a JPG or PNG straight from File Explorer onto this card.";
        DuplicateWarningBar.IsOpen = false;
        DraftSavedBadge.Visibility = Visibility.Collapsed;
        _sectionIndex = 0;
        SyncSectionPanels(animate: false);
        UpdateAgePill();
        UpdateLrnValidation();
        UpdateEmailValidation();
        UpdateLiveSummaryAndReadiness();
        FirstNameBox.Focus(FocusState.Programmatic);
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
