using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Academics;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Academics.Controls;

public sealed partial class ClassDetailsEditorControl : UserControl
{
    private ClassDetailsEditSnapshot? _original;
    private List<FacultyItemDto> _faculty = [];
    private List<ClassRoomDto> _rooms = [];
    private ClassFormOptionsDto _catalog = ClassFormOptionsDto.Empty;

    private string _classification = "college";
    private List<int> _selectedCourseIds = [];
    private List<int> _selectedSubjectIds = [];
    private int? _selectedShsTrackId;
    private int? _selectedShsStrandId;

    private bool _suppressEvents = true;
    private bool _isInitialized;
    private bool _isSaving;
    private bool _showCancelButton;

    public event Func<int, UpdateClassDetailsRequest, Task<ApiResult<string>>>? SaveRequested;
    public event Action<string>? SavedSuccessfully;
    public event Action? Cancelled;

    public bool ShowCancelButton
    {
        get => _showCancelButton;
        set
        {
            _showCancelButton = value;
            if (CancelButton is not null)
            {
                CancelButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    public bool HasUnsavedChanges =>
        _original is not null && ClassDetailsEditorHelper.HasChanges(CaptureDraft(), _original);

    public ClassDetailsEditorControl()
    {
        InitializeComponent();
        _isInitialized = true;
        _suppressEvents = false;
        CancelButton.Visibility = _showCancelButton ? Visibility.Visible : Visibility.Collapsed;
        ActualThemeChanged += (_, _) =>
        {
            if (_original is not null)
            {
                UpdateClassificationUi();
                RenderCourseChips();
                RenderSubjectChips();
                UpdateLiveHintsAndDirtyState();
            }
        };
    }

    public void Bind(
        ClassDetailsEditSnapshot snapshot,
        List<FacultyItemDto> availableFaculty,
        List<ClassRoomDto> availableRooms,
        ClassFormOptionsDto? formOptions = null)
    {
        _original = snapshot;
        _faculty = availableFaculty ?? [];
        _rooms = availableRooms ?? [];
        _catalog = formOptions ?? ClassFormOptionsDto.Empty;

        _classification = string.Equals(snapshot.Classification, "shs", StringComparison.OrdinalIgnoreCase)
            ? "shs"
            : "college";
        _selectedCourseIds = ClassDetailsEditorHelper.NormalizeIdList(snapshot.CourseCodes);
        _selectedSubjectIds = ClassDetailsEditorHelper.NormalizeIdList(snapshot.SubjectIds);
        _selectedShsTrackId = snapshot.ShsTrackId is > 0 ? snapshot.ShsTrackId : null;
        _selectedShsStrandId = snapshot.ShsStrandId is > 0 ? snapshot.ShsStrandId : null;

        _suppressEvents = true;
        try
        {
            EditorInfoBar.IsOpen = false;
            SubjectCodeBox.Text = snapshot.SubjectCode;
            SectionBox.Text = snapshot.Section;
            CapacityNumberBox.Value = Math.Clamp(snapshot.MaximumSlots, 1, 500);

            // Populate Faculty ComboBox
            FacultyCombo.Items.Clear();
            FacultyCombo.Items.Add(new ComboBoxItem { Content = "Unassigned (TBA)", Tag = string.Empty });
            var facultyIncluded = false;
            foreach (var fac in _faculty.OrderBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
            {
                var label = string.IsNullOrWhiteSpace(fac.Department)
                    ? fac.FullName
                    : $"{fac.FullName} · {fac.Department}";
                FacultyCombo.Items.Add(new ComboBoxItem { Content = label, Tag = fac.Id });
                if (!string.IsNullOrWhiteSpace(snapshot.FacultyId)
                    && string.Equals(fac.Id, snapshot.FacultyId, StringComparison.OrdinalIgnoreCase))
                {
                    facultyIncluded = true;
                }
            }
            if (!facultyIncluded && !string.IsNullOrWhiteSpace(snapshot.FacultyId))
            {
                FacultyCombo.Items.Add(new ComboBoxItem
                {
                    Content = string.IsNullOrWhiteSpace(snapshot.FacultyName) ? "Current Faculty" : snapshot.FacultyName,
                    Tag = snapshot.FacultyId,
                });
            }
            SelectComboByTag(FacultyCombo, snapshot.FacultyId ?? string.Empty);

            // Delivery Mode
            SelectComboByTag(DeliveryCombo, snapshot.DeliveryModeRaw);

            // Populate Rooms ComboBox
            RoomCombo.Items.Clear();
            RoomCombo.Items.Add(new ComboBoxItem { Content = "Unassigned / Online", Tag = string.Empty });
            var roomIncluded = false;
            foreach (var room in _rooms.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                var label = room.IsActive ? room.DisplayLabel : $"{room.DisplayLabel} (Inactive)";
                RoomCombo.Items.Add(new ComboBoxItem { Content = label, Tag = room.Id });
                if (snapshot.RoomId.HasValue
                    && string.Equals(room.Id, snapshot.RoomId.Value.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase))
                {
                    roomIncluded = true;
                }
            }
            if (!roomIncluded && snapshot.RoomId.HasValue)
            {
                RoomCombo.Items.Add(new ComboBoxItem
                {
                    Content = string.IsNullOrWhiteSpace(snapshot.RoomName) ? $"Room #{snapshot.RoomId}" : snapshot.RoomName,
                    Tag = snapshot.RoomId.Value.ToString(CultureInfo.InvariantCulture),
                });
            }
            SelectComboByTag(RoomCombo, snapshot.RoomId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);

            // College Year & SHS Grade
            SelectComboByTag(CollegeYearCombo, snapshot.AcademicYear ?? string.Empty);
            SelectComboByTag(ShsGradeCombo, snapshot.GradeLevel ?? string.Empty);

            // Populate SHS Track -> Strand -> Subject
            PopulateShsTracks(_selectedShsTrackId);
            PopulateShsStrands(_selectedShsTrackId, _selectedShsStrandId);
            PopulateShsSubjects(_selectedShsStrandId, snapshot.SubjectCode);

            UpdateClassificationUi();
            RenderCourseChips();
            RenderSubjectChips();
            SyncDeliveryRoomAvailability();
        }
        finally
        {
            _suppressEvents = false;
        }

        EditorScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        UpdateLiveHintsAndDirtyState();
    }

    public void FocusPrimaryField()
    {
        EditorScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
        if (_classification == "shs" && ShsTrackStrandRow.Visibility == Visibility.Visible)
        {
            ShsTrackCombo.Focus(FocusState.Programmatic);
        }
        else if (_classification == "college" && CollegeCurriculumPanel.Visibility == Visibility.Visible)
        {
            SelectCoursesBtn.Focus(FocusState.Programmatic);
        }
        else
        {
            SubjectCodeBox.Focus(FocusState.Programmatic);
        }
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void UpdateClassificationUi()
    {
        var isShs = _classification == "shs";
        var hasCollegeCatalog = (_catalog.Courses?.Count ?? 0) > 0;
        var hasShsCatalog = (_catalog.ShsTracks?.Count ?? 0) > 0;

        ApplySegmentStyle(ClassTypeCollegeBtn, !isShs);
        ApplySegmentStyle(ClassTypeShsBtn, isShs);

        CollegeCurriculumPanel.Visibility = !isShs && hasCollegeCatalog ? Visibility.Visible : Visibility.Collapsed;
        ShsCurriculumPanel.Visibility = isShs ? Visibility.Visible : Visibility.Collapsed;
        ShsTrackStrandRow.Visibility = isShs && hasShsCatalog ? Visibility.Visible : Visibility.Collapsed;
        ShsSubjectCombo.Visibility = isShs && hasShsCatalog ? Visibility.Visible : Visibility.Collapsed;
        AdvancedExpander.Visibility = !isShs ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplySegmentStyle(Button btn, bool active)
    {
        if (btn is null) return;
        btn.Background = active ? BrushOf("KoBrandAccentSoftBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.BorderBrush = active ? BrushOf("KoBrandAccentBrush") : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.BorderThickness = new Thickness(1);
        btn.Foreground = active ? BrushOf("KoBrandAccentTextBrush") : BrushOf("TextFillColorSecondaryBrush");
    }

    // ───────────────────────────────────────────────────────────────────────
    // College Programs / Courses & Subjects Multi-Select Chips + Flyout Pickers
    // ───────────────────────────────────────────────────────────────────────

    private void RenderCourseChips()
    {
        SelectedCoursesWrap.Children.Clear();
        var courses = _catalog.Courses ?? [];
        var byId = courses.ToDictionary(c => c.Id);

        foreach (var cid in _selectedCourseIds)
        {
            var label = byId.TryGetValue(cid, out var c) ? c.DisplayLabel : $"Program #{cid}";
            var capturedId = cid;
            SelectedCoursesWrap.Children.Add(CreateRemovableChip(label, () =>
            {
                _selectedCourseIds.Remove(capturedId);
                OnSelectedCoursesChanged();
            }));
        }

        var count = _selectedCourseIds.Count;
        SelectedCoursesCountText.Text = count > 0 ? $"({count})" : string.Empty;
        SelectedCoursesWrap.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CoursesEmptyHintText.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderSubjectChips()
    {
        SelectedSubjectsWrap.Children.Clear();
        var allSubjects = _catalog.Subjects ?? [];
        var byId = allSubjects.ToDictionary(s => s.Id);
        var availableForSelected = ClassDetailsEditorHelper.FilterSubjectsForCourses(allSubjects, _selectedCourseIds);

        SelectSubjectsBtn.IsEnabled = _selectedCourseIds.Count > 0 && availableForSelected.Count > 0;

        foreach (var sid in _selectedSubjectIds)
        {
            var label = byId.TryGetValue(sid, out var subj)
                ? $"{subj.Code} · {subj.Title}"
                : $"Subject #{sid}";
            var capturedId = sid;
            SelectedSubjectsWrap.Children.Add(CreateRemovableChip(label, () =>
            {
                _selectedSubjectIds.Remove(capturedId);
                OnSelectedSubjectsChanged(autoUpdateCode: true);
            }));
        }

        var count = _selectedSubjectIds.Count;
        SelectedSubjectsCountText.Text = count > 0
            ? $"({count})"
            : (_selectedCourseIds.Count > 0 ? $"({availableForSelected.Count} available)" : string.Empty);
        SelectedSubjectsWrap.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (count == 0)
        {
            SubjectsEmptyHintText.Text = _selectedCourseIds.Count == 0
                ? "Select at least one program above first to pick associated subjects."
                : (availableForSelected.Count == 0
                    ? "No subjects found under the selected program(s)."
                    : $"Click + Select to choose from {availableForSelected.Count} subject(s) in the selected program(s).");
            SubjectsEmptyHintText.Visibility = Visibility.Visible;
        }
        else
        {
            SubjectsEmptyHintText.Visibility = Visibility.Collapsed;
        }
    }

    private Border CreateRemovableChip(string text, Action onRemove)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("KoBrandAccentTextBrush"),
            MaxWidth = 240,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var closeBtn = new Button
        {
            Width = 18,
            Height = 18,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 0,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            VerticalAlignment = VerticalAlignment.Center,
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 8.5,
                Foreground = BrushOf("KoBrandAccentTextBrush"),
            },
        };
        ToolTipService.SetToolTip(closeBtn, $"Remove {text}");
        closeBtn.Click += (_, _) => onRemove();
        panel.Children.Add(closeBtn);

        return new Border
        {
            Padding = new Thickness(8, 2, 4, 2),
            CornerRadius = new CornerRadius(12),
            Background = BrushOf("KoBrandAccentSoftBrush"),
            BorderBrush = BrushOf("KoBrandAccentBrush"),
            BorderThickness = new Thickness(1),
            Child = panel,
        };
    }

    private void OnSelectedCoursesChanged()
    {
        var prevSubjectCount = _selectedSubjectIds.Count;
        _selectedSubjectIds = ClassDetailsEditorHelper.PruneInvalidSubjectIds(
            _selectedSubjectIds,
            _catalog.Subjects,
            _selectedCourseIds);

        RenderCourseChips();
        RenderSubjectChips();

        if (_selectedSubjectIds.Count != prevSubjectCount && _selectedSubjectIds.Count > 0)
        {
            ApplyAutoSubjectCodeAndYear();
        }

        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void OnSelectedSubjectsChanged(bool autoUpdateCode)
    {
        RenderSubjectChips();
        if (autoUpdateCode)
        {
            ApplyAutoSubjectCodeAndYear();
        }
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void ApplyAutoSubjectCodeAndYear()
    {
        var generated = ClassDetailsEditorHelper.BuildAutoSubjectCode(_selectedSubjectIds, _catalog.Subjects);
        _suppressEvents = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(generated))
            {
                SubjectCodeBox.Text = generated;
            }
            var unanimousYear = ClassDetailsEditorHelper.InferUnanimousAcademicYear(_selectedSubjectIds, _catalog.Subjects);
            if (!string.IsNullOrWhiteSpace(unanimousYear))
            {
                SelectComboByTag(CollegeYearCombo, unanimousYear);
            }
            else if (_selectedSubjectIds.Count > 1 && (_catalog.Subjects?.Count ?? 0) > 0)
            {
                // Shared class spanning multiple curriculum years: surface the fallback Year Level selector
                var distinctYears = _catalog.Subjects!
                    .Where(s => _selectedSubjectIds.Contains(s.Id) && s.AcademicYear is >= 1 and <= 4)
                    .Select(s => s.AcademicYear!.Value)
                    .Distinct()
                    .ToList();
                if (distinctYears.Count > 1)
                {
                    AdvancedExpander.IsExpanded = true;
                }
            }
        }
        finally
        {
            _suppressEvents = false;
        }
    }

    private void SelectCoursesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var allCourses = (_catalog.Courses ?? []).OrderBy(c => c.DisplayLabel, StringComparer.OrdinalIgnoreCase).ToList();
        if (allCourses.Count == 0) return;

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var root = new StackPanel { Width = 320, Spacing = 8, RequestedTheme = ActualTheme };

        root.Children.Add(new TextBlock
        {
            Text = "Assign Programs / Courses",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        });

        var searchBox = new TextBox { PlaceholderText = "Filter programs (e.g., BSCS, BSIT)..." };
        root.Children.Add(searchBox);

        var listPanel = new StackPanel { Spacing = 2 };
        var scroll = new ScrollViewer
        {
            MaxHeight = 240,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = listPanel,
        };
        root.Children.Add(scroll);

        void RenderList(string query)
        {
            listPanel.Children.Clear();
            var q = (query ?? string.Empty).Trim();
            var matches = string.IsNullOrEmpty(q)
                ? allCourses
                : allCourses.Where(c =>
                    c.DisplayLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (c.Title?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)).ToList();

            if (matches.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "No matching programs found.",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    Margin = new Thickness(4, 8, 4, 8),
                });
                return;
            }

            foreach (var course in matches)
            {
                var captured = course;
                var labelPanel = new StackPanel { Spacing = 1 };
                labelPanel.Children.Add(new TextBlock { Text = course.DisplayLabel, FontSize = 12, FontWeight = FontWeights.SemiBold });
                if (!string.IsNullOrWhiteSpace(course.Title))
                {
                    labelPanel.Children.Add(new TextBlock
                    {
                        Text = course.Title,
                        FontSize = 10.5,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxWidth = 250,
                    });
                }

                var cb = new CheckBox
                {
                    IsChecked = _selectedCourseIds.Contains(course.Id),
                    Content = labelPanel,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinWidth = 0,
                };
                cb.Click += (_, _) =>
                {
                    if (cb.IsChecked == true)
                    {
                        if (!_selectedCourseIds.Contains(captured.Id)) _selectedCourseIds.Add(captured.Id);
                    }
                    else
                    {
                        _selectedCourseIds.Remove(captured.Id);
                    }
                    OnSelectedCoursesChanged();
                };
                listPanel.Children.Add(cb);
            }
        }

        searchBox.TextChanged += (_, _) => RenderList(searchBox.Text);
        RenderList(string.Empty);

        var doneBtn = new Button
        {
            Content = "Done",
            HorizontalAlignment = HorizontalAlignment.Right,
            Height = 28,
            Padding = new Thickness(14, 0, 14, 0),
        };
        doneBtn.Click += (_, _) => flyout.Hide();
        root.Children.Add(doneBtn);

        flyout.Content = root;
        flyout.ShowAt(anchor);
    }

    private void SelectSubjectsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement anchor) return;
        var filteredSubjects = ClassDetailsEditorHelper.FilterSubjectsForCourses(_catalog.Subjects, _selectedCourseIds);
        if (filteredSubjects.Count == 0) return;

        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        var root = new StackPanel { Width = 340, Spacing = 8, RequestedTheme = ActualTheme };

        root.Children.Add(new TextBlock
        {
            Text = "Select Associated Subjects",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
        });

        var searchBox = new TextBox { PlaceholderText = "Search subject code or title..." };
        root.Children.Add(searchBox);

        var listPanel = new StackPanel { Spacing = 2 };
        var scroll = new ScrollViewer
        {
            MaxHeight = 260,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = listPanel,
        };
        root.Children.Add(scroll);

        void RenderList(string query)
        {
            listPanel.Children.Clear();
            var q = (query ?? string.Empty).Trim();
            var matches = string.IsNullOrEmpty(q)
                ? filteredSubjects
                : filteredSubjects.Where(s =>
                    s.Code.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || s.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (s.CourseCode?.Contains(q, StringComparison.OrdinalIgnoreCase) == true)).ToList();

            if (matches.Count == 0)
            {
                listPanel.Children.Add(new TextBlock
                {
                    Text = "No matching subjects found.",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    Margin = new Thickness(4, 8, 4, 8),
                });
                return;
            }

            foreach (var subj in matches)
            {
                var captured = subj;
                var metaParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(subj.CourseCode)) metaParts.Add(subj.CourseCode);
                if (subj.AcademicYear is >= 1 and <= 4) metaParts.Add($"Year {subj.AcademicYear}");
                if (subj.Units is > 0) metaParts.Add($"{subj.Units}u");

                var labelPanel = new StackPanel { Spacing = 1 };
                labelPanel.Children.Add(new TextBlock
                {
                    Text = $"{subj.Code} — {subj.Title}",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 270,
                });
                if (metaParts.Count > 0)
                {
                    labelPanel.Children.Add(new TextBlock
                    {
                        Text = string.Join(" · ", metaParts),
                        FontSize = 10.5,
                        Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    });
                }

                var cb = new CheckBox
                {
                    IsChecked = _selectedSubjectIds.Contains(subj.Id),
                    Content = labelPanel,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MinWidth = 0,
                };
                cb.Click += (_, _) =>
                {
                    if (cb.IsChecked == true)
                    {
                        if (!_selectedSubjectIds.Contains(captured.Id)) _selectedSubjectIds.Add(captured.Id);
                    }
                    else
                    {
                        _selectedSubjectIds.Remove(captured.Id);
                    }
                    OnSelectedSubjectsChanged(autoUpdateCode: true);
                };
                listPanel.Children.Add(cb);
            }
        }

        searchBox.TextChanged += (_, _) => RenderList(searchBox.Text);
        RenderList(string.Empty);

        var doneBtn = new Button
        {
            Content = "Done",
            HorizontalAlignment = HorizontalAlignment.Right,
            Height = 28,
            Padding = new Thickness(14, 0, 14, 0),
        };
        doneBtn.Click += (_, _) => flyout.Hide();
        root.Children.Add(doneBtn);

        flyout.Content = root;
        flyout.ShowAt(anchor);
    }

    // ───────────────────────────────────────────────────────────────────────
    // SHS Track -> Strand -> Subject Cascading Pickers
    // ───────────────────────────────────────────────────────────────────────

    private void PopulateShsTracks(int? selectedTrackId)
    {
        ShsTrackCombo.Items.Clear();
        ShsTrackCombo.Items.Add(new ComboBoxItem { Content = "Select track...", Tag = string.Empty });
        foreach (var track in (_catalog.ShsTracks ?? []).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            ShsTrackCombo.Items.Add(new ComboBoxItem { Content = track.Name, Tag = track.Id.ToString(CultureInfo.InvariantCulture) });
        }
        SelectComboByTag(ShsTrackCombo, selectedTrackId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private void PopulateShsStrands(int? trackId, int? selectedStrandId)
    {
        ShsStrandCombo.Items.Clear();
        ShsStrandCombo.Items.Add(new ComboBoxItem { Content = "Select strand...", Tag = string.Empty });
        var strands = ClassDetailsEditorHelper.FilterStrandsForTrack(_catalog.ShsStrands, trackId);
        foreach (var strand in strands)
        {
            ShsStrandCombo.Items.Add(new ComboBoxItem { Content = strand.Name, Tag = strand.Id.ToString(CultureInfo.InvariantCulture) });
        }
        ShsStrandCombo.IsEnabled = strands.Count > 0;
        SelectComboByTag(ShsStrandCombo, selectedStrandId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private void PopulateShsSubjects(int? strandId, string? selectedSubjectCode)
    {
        ShsSubjectCombo.Items.Clear();
        ShsSubjectCombo.Items.Add(new ComboBoxItem { Content = "Select SHS subject...", Tag = string.Empty });
        var subjects = ClassDetailsEditorHelper.FilterShsSubjectsForStrand(_catalog.ShsSubjects, strandId);
        foreach (var subj in subjects)
        {
            ShsSubjectCombo.Items.Add(new ComboBoxItem { Content = subj.DisplayLabel, Tag = subj.Code });
        }
        ShsSubjectCombo.IsEnabled = subjects.Count > 0;
        SelectComboByTag(ShsSubjectCombo, selectedSubjectCode ?? string.Empty);
    }

    private void ClassTypeCollegeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _classification == "college") return;
        _classification = "college";
        _selectedShsTrackId = null;
        _selectedShsStrandId = null;
        UpdateClassificationUi();
        RenderCourseChips();
        RenderSubjectChips();
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void ClassTypeShsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_isInitialized || _classification == "shs") return;
        _classification = "shs";
        _selectedCourseIds.Clear();
        _selectedSubjectIds.Clear();
        UpdateClassificationUi();
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void ShsTrackCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        var tag = (ShsTrackCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        _selectedShsTrackId = int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
        _selectedShsStrandId = null;

        _suppressEvents = true;
        try
        {
            PopulateShsStrands(_selectedShsTrackId, null);
            PopulateShsSubjects(null, null);
        }
        finally
        {
            _suppressEvents = false;
        }
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void ShsStrandCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        var tag = (ShsStrandCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        _selectedShsStrandId = int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

        _suppressEvents = true;
        try
        {
            PopulateShsSubjects(_selectedShsStrandId, null);
        }
        finally
        {
            _suppressEvents = false;
        }
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void ShsSubjectCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        var code = (ShsSubjectCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        if (!string.IsNullOrWhiteSpace(code))
        {
            _suppressEvents = true;
            try
            {
                SubjectCodeBox.Text = code;
                var match = (_catalog.ShsSubjects ?? []).FirstOrDefault(s =>
                    string.Equals(s.Code, code, StringComparison.OrdinalIgnoreCase)
                    && (!_selectedShsStrandId.HasValue || s.StrandId == _selectedShsStrandId.Value));
                if (match?.GradeYear is { Length: > 0 } gy)
                {
                    var normalizedGrade = gy.StartsWith("Grade", StringComparison.OrdinalIgnoreCase) ? gy : $"Grade {gy}";
                    SelectComboByTag(ShsGradeCombo, normalizedGrade);
                }
            }
            finally
            {
                _suppressEvents = false;
            }
        }
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    // ───────────────────────────────────────────────────────────────────────
    // Draft Capture, Hints, Dirty State & Save
    // ───────────────────────────────────────────────────────────────────────

    private ClassDetailsEditDraft CaptureDraft()
    {
        var delivery = (DeliveryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString()
            ?? ClassDetailsEditorHelper.DeliveryFaceToFace;
        var facTag = (FacultyCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var roomTag = (RoomCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        int? roomId = !ClassDetailsEditorHelper.IsOnlineDelivery(delivery)
            && int.TryParse(roomTag, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedRoom)
            && parsedRoom > 0
            ? parsedRoom
            : null;
        var cap = double.IsNaN(CapacityNumberBox.Value)
            ? (_original?.MaximumSlots ?? 40)
            : (int)Math.Round(CapacityNumberBox.Value);
        var acadYear = (CollegeYearCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var gradeLevel = (ShsGradeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();

        return new ClassDetailsEditDraft(
            SubjectCode: SubjectCodeBox.Text ?? string.Empty,
            Section: SectionBox.Text ?? string.Empty,
            FacultyId: string.IsNullOrWhiteSpace(facTag) ? null : facTag,
            RoomId: roomId,
            DeliveryModeRaw: delivery,
            MaximumSlots: cap,
            Classification: _classification,
            AcademicYear: string.IsNullOrWhiteSpace(acadYear) ? null : acadYear,
            GradeLevel: string.IsNullOrWhiteSpace(gradeLevel) ? null : gradeLevel,
            CourseCodes: _classification == "college" ? _selectedCourseIds.ToList() : null,
            SubjectIds: _classification == "college" ? _selectedSubjectIds.ToList() : null,
            ShsTrackId: _classification == "shs" ? _selectedShsTrackId : null,
            ShsStrandId: _classification == "shs" ? _selectedShsStrandId : null);
    }

    private void UpdateLiveHintsAndDirtyState()
    {
        if (_original is null) return;

        var draft = CaptureDraft();
        var dirty = ClassDetailsEditorHelper.HasChanges(draft, _original);

        // Capacity hint
        var enrolled = _original.EnrolledCount;
        var cap = Math.Max(1, draft.MaximumSlots);
        if (enrolled > cap)
        {
            CapacityHintText.Text = $"Warning: {enrolled} students currently enrolled (exceeds {cap} max seats by {enrolled - cap}).";
            CapacityHintText.Foreground = BrushOf("KoWarningBrush");
        }
        else
        {
            var open = cap - enrolled;
            CapacityHintText.Text = $"{enrolled} enrolled · {open} open {(open == 1 ? "seat" : "seats")} remaining";
            CapacityHintText.Foreground = BrushOf("TextFillColorSecondaryBrush");
        }

        // Room hint
        var isOnline = ClassDetailsEditorHelper.IsOnlineDelivery(draft.DeliveryModeRaw);
        if (isOnline)
        {
            RoomHintText.Text = "Online delivery does not reserve a physical room.";
            RoomHintText.Foreground = BrushOf("TextFillColorSecondaryBrush");
            RoomHintText.Visibility = Visibility.Visible;
        }
        else if (draft.RoomId.HasValue)
        {
            var room = _rooms.FirstOrDefault(r => string.Equals(r.Id, draft.RoomId.Value.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase));
            if (room is { Capacity: > 0 } && cap > room.Capacity)
            {
                RoomHintText.Text = $"Note: Max seats ({cap}) exceeds {room.Name} room capacity ({room.Capacity}).";
                RoomHintText.Foreground = BrushOf("KoWarningBrush");
                RoomHintText.Visibility = Visibility.Visible;
            }
            else if (room is not null && !string.IsNullOrWhiteSpace(room.Building))
            {
                RoomHintText.Text = $"{room.Building}{(room.Capacity > 0 ? $" · Room capacity {room.Capacity}" : "")}";
                RoomHintText.Foreground = BrushOf("TextFillColorSecondaryBrush");
                RoomHintText.Visibility = Visibility.Visible;
            }
            else
            {
                RoomHintText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            RoomHintText.Visibility = Visibility.Collapsed;
        }

        DirtyStatusDot.Visibility = dirty ? Visibility.Visible : Visibility.Collapsed;
        DirtyStatusText.Text = dirty ? "Unsaved changes" : "No unsaved changes";
        ResetButton.Visibility = dirty && !_isSaving ? Visibility.Visible : Visibility.Collapsed;
        var canSave = dirty && !_isSaving;
        SaveButton.IsEnabled = canSave;
        VisualStateManager.GoToState(SaveButton, canSave ? "Normal" : "Disabled", false);
    }

    private void SyncDeliveryRoomAvailability()
    {
        if (DeliveryCombo is null || RoomCombo is null) return;
        var delivery = (DeliveryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var isOnline = ClassDetailsEditorHelper.IsOnlineDelivery(delivery);
        RoomCombo.IsEnabled = !isOnline;
        if (isOnline)
        {
            SelectComboByTag(RoomCombo, string.Empty);
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag?.ToString() ?? string.Empty, tag ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0)
        {
            combo.SelectedIndex = 0;
        }
    }

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void Combo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void CapacityNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_isInitialized || _suppressEvents) return;
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void CapPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string raw }
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
        {
            CapacityNumberBox.Value = val;
            UpdateLiveHintsAndDirtyState();
        }
    }

    private void DeliveryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || _suppressEvents) return;
        _suppressEvents = true;
        try
        {
            SyncDeliveryRoomAvailability();
        }
        finally
        {
            _suppressEvents = false;
        }
        EditorInfoBar.IsOpen = false;
        UpdateLiveHintsAndDirtyState();
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        if (_original is null) return;
        Bind(_original, _faculty, _rooms, _catalog);
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => Cancelled?.Invoke();

    private void SaveAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (SaveButton.IsEnabled)
        {
            args.Handled = true;
            _ = SaveAsync();
        }
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e) => await SaveAsync();

    private async Task SaveAsync()
    {
        if (_isSaving || _original is null || SaveRequested is null) return;

        var draft = CaptureDraft();
        var (request, validationError) = ClassDetailsEditorHelper.ValidateAndBuildRequest(draft, _original, _catalog);
        if (request is null || !string.IsNullOrWhiteSpace(validationError))
        {
            EditorInfoBar.Message = validationError ?? "Check the class fields before saving.";
            EditorInfoBar.Severity = InfoBarSeverity.Warning;
            EditorInfoBar.IsOpen = true;
            return;
        }

        _isSaving = true;
        EditorInfoBar.IsOpen = false;
        SaveButton.IsEnabled = false;
        VisualStateManager.GoToState(SaveButton, "Disabled", false);
        ResetButton.Visibility = Visibility.Collapsed;
        SaveIcon.Visibility = Visibility.Collapsed;
        SaveProgressRing.Visibility = Visibility.Visible;
        SaveProgressRing.IsActive = true;
        SaveButtonText.Text = "Saving...";

        try
        {
            var result = await SaveRequested.Invoke(_original.ClassId, request);
            if (result.IsSuccess)
            {
                var okMessage = result.Data ?? "Class details updated.";
                SavedSuccessfully?.Invoke(okMessage);
            }
            else
            {
                EditorInfoBar.Message = result.ErrorMessage ?? "Could not update class details.";
                EditorInfoBar.Severity = InfoBarSeverity.Error;
                EditorInfoBar.IsOpen = true;
            }
        }
        catch (Exception ex)
        {
            EditorInfoBar.Message = $"Could not update class details: {ex.Message}";
            EditorInfoBar.Severity = InfoBarSeverity.Error;
            EditorInfoBar.IsOpen = true;
        }
        finally
        {
            _isSaving = false;
            SaveProgressRing.IsActive = false;
            SaveProgressRing.Visibility = Visibility.Collapsed;
            SaveIcon.Visibility = Visibility.Visible;
            SaveButtonText.Text = "Save Changes";
            UpdateLiveHintsAndDirtyState();
        }
    }
}
