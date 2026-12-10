using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentBatchPage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private EnrollmentOptionsDto? _options;
    private BatchPreviewDto? _preview;
    private int _previewCourseId;
    private int _previewTargetYear;
    private readonly HashSet<int> _selectedStudentIds = [];
    private readonly HashSet<int> _selectedSubjectIds = [];
    private CancellationTokenSource? _searchDebounceCts;

    public EnrollmentBatchPage()
    {
        InitializeComponent();
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        EnterpriseVisualHelper.AttachSmoothOpacityTransition(StudentsListPanel, 160);

        Loaded += EnrollmentBatchPage_Loaded;
        Unloaded += (_, _) => _searchDebounceCts?.Cancel();
        ActualThemeChanged += (_, _) =>
        {
            RenderStudents();
            RenderSubjects();
        };
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is EnrollmentOptionsDto opts) _options = opts;
    }

    private async void EnrollmentBatchPage_Loaded(object sender, RoutedEventArgs e)
    {
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";

        if (_options is null)
        {
            var res = await _service.GetOptionsAsync();
            if (res.IsSuccess)
            {
                _options = res.Data;
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not load academic programs.";
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
                _feedback.ShowError("Options Load Failed", err);
            }
        }

        CourseComboBox.Items.Clear();
        foreach (var c in _options?.Courses ?? [])
        {
            CourseComboBox.Items.Add(new ComboBoxItem { Content = c.DisplayLabel, Tag = c.Id });
        }
        if (CourseComboBox.Items.Count > 0)
        {
            CourseComboBox.SelectedIndex = 0;
            await LoadCohortPreviewAsync();
        }
    }

    private async void LoadCohortButton_Click(object sender, RoutedEventArgs e) => await LoadCohortPreviewAsync();

    private async Task LoadCohortPreviewAsync(bool preserveBannerOnError = false)
    {
        if (CourseComboBox.SelectedItem is not ComboBoxItem ci || !int.TryParse(ci.Tag?.ToString(), out var courseId))
        {
            _feedback.ShowWarning("Select Program", "Select a Program / Course before loading the cohort.");
            return;
        }

        CohortLoadingRing.IsActive = true;
        CohortLoadingRing.Visibility = Visibility.Visible;
        LoadCohortButton.IsEnabled = false;
        StudentsListPanel.Children.Clear();
        SubjectsListPanel.Children.Clear();
        _preview = null;
        _selectedStudentIds.Clear();
        _selectedSubjectIds.Clear();

        var srcYr = double.IsNaN(SourceYearBox.Value) ? 1 : (int)SourceYearBox.Value;
        var tgtYr = double.IsNaN(TargetYearBox.Value) ? 1 : (int)TargetYearBox.Value;
        var res = await _service.PreviewBatchEnrollmentAsync(courseId, srcYr, tgtYr, _options?.Semester ?? 1);

        CohortLoadingRing.IsActive = false;
        CohortLoadingRing.Visibility = Visibility.Collapsed;
        LoadCohortButton.IsEnabled = true;

        if (!res.IsSuccess || res.Data is null)
        {
            var err = res.ErrorMessage ?? "Failed to preview cohort.";
            if (!preserveBannerOnError)
            {
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
            _feedback.ShowError("Cohort Load Failed", err);
            UpdateSummary();
            return;
        }

        _preview = res.Data;
        _previewCourseId = courseId;
        _previewTargetYear = tgtYr;
        _selectedStudentIds.Clear();
        foreach (var s in (_preview.Students ?? []).Where(s => !s.AlreadyEnrolled && s.BlockingHoldsCount == 0))
        {
            _selectedStudentIds.Add(s.Id);
        }

        _selectedSubjectIds.Clear();
        foreach (var sub in _preview.Subjects ?? [])
        {
            _selectedSubjectIds.Add(sub.Id);
        }

        BlockSectionCombo.Items.Clear();
        BlockSectionCombo.Items.Add(new ComboBoxItem { Content = "Auto-assign open section", Tag = "" });
        foreach (var sec in _preview.AvailableSections ?? [])
        {
            BlockSectionCombo.Items.Add(new ComboBoxItem { Content = sec.DisplayLabel, Tag = sec.Section });
        }
        BlockSectionCombo.SelectedIndex = 0;

        RenderStudents();
        RenderSubjects();
        UpdateSummary();
    }

    private void RenderStudents()
    {
        StudentsListPanel.Children.Clear();
        var all = _preview?.Students ?? [];
        var q = StudentSearchBox.Text.Trim();
        var rows = string.IsNullOrWhiteSpace(q)
            ? all
            : all.Where(s =>
                (s.FullName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (s.StudentNumber ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        var eligibleCount = all.Count(s => !s.AlreadyEnrolled && s.BlockingHoldsCount == 0);
        StudentsHeaderText.Text = $"Cohort Students ({all.Count})";
        StudentsSubText.Text = $"{eligibleCount} eligible · {all.Count - eligibleCount} skipped (enrolled or hold)";

        if (rows.Count == 0)
        {
            StudentsListPanel.Children.Add(new TextBlock { Text = "No students found for the selected cohort.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }

        var monoFont = new FontFamily("Cascadia Mono, Consolas");
        foreach (var st in rows)
        {
            var isEligible = !st.AlreadyEnrolled && st.BlockingHoldsCount == 0;
            var (label, bgKey, fgKey) = st.AlreadyEnrolled
                ? ("Already Enrolled", "KoInfoSoftBrush", "KoInfoBrush")
                : (st.BlockingHoldsCount > 0
                    ? ($"{st.BlockingHoldsCount} Blocking Hold", "KoDangerSoftBrush", "KoDangerBrush")
                    : ("Eligible", "KoSuccessSoftBrush", "KoSuccessBrush"));

            var card = new Border
            {
                Padding = new Thickness(8, 7, 10, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };

            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftGrid = new Grid { ColumnSpacing = 8 };
            leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            leftGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var strip = new Border
            {
                Width = 3,
                Height = 24,
                CornerRadius = new CornerRadius(2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(fgKey),
            };

            var cb = new CheckBox
            {
                Content = EnterpriseVisualHelper.BuildHighlightedText(this, st.FullName ?? $"Student #{st.Id}", q, fontSize: 12.5, baseWeight: FontWeights.SemiBold),
                IsEnabled = isEligible,
                IsChecked = isEligible && _selectedStudentIds.Contains(st.Id),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var stId = st.Id;
            cb.Checked += (_, _) => { _selectedStudentIds.Add(stId); UpdateSummary(); };
            cb.Unchecked += (_, _) => { _selectedStudentIds.Remove(stId); UpdateSummary(); };

            Grid.SetColumn(strip, 0); Grid.SetColumn(cb, 1);
            leftGrid.Children.Add(strip); leftGrid.Children.Add(cb);

            var idTxt = EnterpriseVisualHelper.BuildHighlightedText(this, st.StudentNumber ?? "—", q, fontSize: 12, baseWeight: FontWeights.Normal, defaultFgKey: "TextFillColorSecondaryBrush", fontFamily: monoFont);
            idTxt.VerticalAlignment = VerticalAlignment.Center;

            var tag = new Border
            {
                Padding = new Thickness(8, 2, 8, 3),
                CornerRadius = new CornerRadius(4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf(bgKey),
                Child = new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey) },
            };

            Grid.SetColumn(leftGrid, 0); Grid.SetColumn(idTxt, 1); Grid.SetColumn(tag, 2);
            g.Children.Add(leftGrid); g.Children.Add(idTxt); g.Children.Add(tag);
            card.Child = g;
            StudentsListPanel.Children.Add(card);
        }
    }

    private void RenderSubjects()
    {
        SubjectsListPanel.Children.Clear();
        var subjects = _preview?.Subjects ?? [];
        SubjectsHeaderText.Text = $"Curriculum Subjects ({subjects.Count})";

        if (subjects.Count == 0)
        {
            SubjectsListPanel.Children.Add(new TextBlock { Text = "No curriculum subjects found for this target year.", FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            return;
        }

        foreach (var sub in subjects)
        {
            var card = new Border
            {
                Padding = new Thickness(8, 7, 8, 7),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.4, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.6, GridUnitType.Star) });

            var cb = new CheckBox
            {
                Content = $"{sub.Code} · {sub.Title}",
                IsChecked = _selectedSubjectIds.Contains(sub.Id),
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var subId = sub.Id;
            cb.Checked += (_, _) => { _selectedSubjectIds.Add(subId); UpdateSummary(); };
            cb.Unchecked += (_, _) => { _selectedSubjectIds.Remove(subId); UpdateSummary(); };

            var units = new TextBlock
            {
                Text = $"{sub.TotalUnits:0.#}u",
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };

            Grid.SetColumn(cb, 0); Grid.SetColumn(units, 1);
            g.Children.Add(cb); g.Children.Add(units);
            card.Child = g;
            SubjectsListPanel.Children.Add(card);
        }
    }

    private void UpdateSummary()
    {
        var totalUnits = (_preview?.Subjects ?? []).Where(s => _selectedSubjectIds.Contains(s.Id)).Sum(s => s.TotalUnits);
        SubjectsUnitsText.Text = $"{totalUnits:0.#} units";
        SummaryStudentsText.Text = _selectedStudentIds.Count.ToString("N0");
        SummarySubjectsText.Text = _selectedSubjectIds.Count.ToString("N0");
        SummaryUnitsText.Text = $"{totalUnits:0.#} units";
    }

    private async void StudentSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _searchDebounceCts?.Cancel();
        _searchDebounceCts = new CancellationTokenSource();
        var ct = _searchDebounceCts.Token;

        StudentsListPanel.Opacity = 0.62;
        try
        {
            await Task.Delay(160, ct);
            RenderStudents();
            StudentsListPanel.Opacity = 1.0;
        }
        catch (TaskCanceledException)
        {
        }
    }

    private void SelectAllEligibleButton_Click(object sender, RoutedEventArgs e)
    {
        _selectedStudentIds.Clear();
        foreach (var s in (_preview?.Students ?? []).Where(s => !s.AlreadyEnrolled && s.BlockingHoldsCount == 0))
        {
            _selectedStudentIds.Add(s.Id);
        }
        RenderStudents();
        UpdateSummary();
    }

    private async void RunBatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (CourseComboBox.SelectedItem is not ComboBoxItem ci || !int.TryParse(ci.Tag?.ToString(), out var courseId))
        {
            _feedback.ShowWarning("Program Required", "Select a Program / Course and load a cohort first.");
            return;
        }

        var tgtYr = double.IsNaN(TargetYearBox.Value) ? 1 : (int)TargetYearBox.Value;
        if (_preview is null || _previewCourseId != courseId || _previewTargetYear != tgtYr)
        {
            const string staleMsg = "Program or target year changed since the last preview. Click Load Cohort to refresh the eligible student list first.";
            PageInfoBar.Severity = InfoBarSeverity.Warning;
            PageInfoBar.Message = staleMsg;
            PageInfoBar.IsOpen = true;
            _feedback.ShowWarning("Reload Cohort First", staleMsg);
            return;
        }

        if (_selectedStudentIds.Count == 0 || _selectedSubjectIds.Count == 0)
        {
            const string msg = "Select at least one eligible student and one curriculum subject.";
            PageInfoBar.Severity = InfoBarSeverity.Warning;
            PageInfoBar.Message = msg;
            PageInfoBar.IsOpen = true;
            _feedback.ShowWarning("Selection Incomplete", msg);
            return;
        }

        var promoteNote = PromoteYearToggle.IsOn
            ? $"Student year levels will also be promoted to Year {tgtYr}."
            : null;
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Enroll {_selectedStudentIds.Count} Student(s)?",
            $"Create batch enrollments for {_selectedStudentIds.Count} student(s) across {_selectedSubjectIds.Count} subject(s)?",
            "Run Batch Enrollment",
            consequenceNote: promoteNote))
        {
            return;
        }

        HeaderRunButton.IsEnabled = false;
        RailRunButton.IsEnabled = false;
        var origHeader = HeaderRunButton.Content;
        var origRail = RailRunButton.Content;
        HeaderRunButton.Content = ActionModalHelper.BuildBusyContent("Enrolling...");
        RailRunButton.Content = ActionModalHelper.BuildBusyContent("Enrolling...");
        using var progress = _feedback.BeginProgress("Running Batch Enrollment", $"Enrolling {_selectedStudentIds.Count} student(s)...");

        try
        {
            var blockSec = BlockSectionCombo.SelectedItem is ComboBoxItem bi && !string.IsNullOrWhiteSpace(bi.Tag?.ToString())
                ? bi.Tag.ToString()
                : null;

            var res = await _service.ExecuteBatchEnrollmentAsync(new BatchEnrollmentExecuteRequest(
                CourseId: courseId,
                TargetYearLevel: tgtYr,
                TargetSemester: _options?.Semester ?? 1,
                StudentIds: _selectedStudentIds.ToList(),
                SubjectIds: _selectedSubjectIds.ToList(),
                BlockSection: blockSec,
                AutoAssignClasses: AutoAssignToggle.IsOn,
                PromoteStudentYearLevel: PromoteYearToggle.IsOn));

            if (res.IsSuccess)
            {
                var okMsg = res.Data ?? $"Batch enrollment completed for {_selectedStudentIds.Count} student(s).";
                progress.CompleteSuccess("Batch Enrollment Complete", okMsg, alsoWindowsToast: true, routeTag: "enrollments");
                PageInfoBar.Severity = InfoBarSeverity.Success;
                PageInfoBar.Message = okMsg;
                PageInfoBar.IsOpen = true;
                await LoadCohortPreviewAsync(preserveBannerOnError: true);
            }
            else
            {
                var err = res.ErrorMessage ?? "Batch enrollment failed.";
                progress.CompleteError("Batch Enrollment Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
        }
        finally
        {
            HeaderRunButton.Content = origHeader;
            RailRunButton.Content = origRail;
            HeaderRunButton.IsEnabled = true;
            RailRunButton.IsEnabled = true;
        }
    }

    private void BackToEnrollments_Click(object sender, RoutedEventArgs e)
    {
        if (Frame is not null && Frame.CanGoBack) Frame.GoBack();
        else Frame?.Navigate(typeof(EnrollmentsPage));
    }
}
