using System.Globalization;
using System.IO;
using System.Text;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Academics;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using KoAkademyDesktop.Views.Enrollments.Controls;
using KoAkademyDesktop.Views.Students;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace KoAkademyDesktop.Views.Academics;

public sealed partial class ClassDetailPage : Page
{
    private readonly ClassManagementService _classService;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private int _classId;
    private string _initialTab = "roster";
    private string _activeTab = "roster";
    private readonly HashSet<string> _renderedTabs = new(StringComparer.OrdinalIgnoreCase);
    private ClassDossierBundle? _bundle;
    private readonly ClassDossierLoad _dossierLoad = new();

    private string _rosterStatusFilter = "all";
    private string _rosterSearchText = string.Empty;
    private bool _exportingRosterExcel;
    private readonly HashSet<int> _selectedGradeEnrollmentIds = [];
    private readonly Dictionary<int, (TextBox Prelim, TextBox Midterm, TextBox Finals)> _gradeInputs = [];
    private List<ClassRoomTimetableTab> _roomTimetableTabs = [];
    private string? _selectedRoomTabKey;
    private bool _showOtherRoomSchedules = true;
    private bool _suppressRoomTabChange;
    private bool _isDialogOpen;
    private Dictionary<(string SubjectKey, int SlotIndex), ClassTimetableSlotMeta> _timetableSlotLookup = [];

    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    public ClassDetailPage()
    {
        InitializeComponent();
        _classService = App.Services.GetRequiredService<ClassManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        DossierTimetableControl.BlockClicked += DossierTimetableControl_BlockClicked;
        DossierDetailsEditor.SaveRequested += DossierDetailsEditor_SaveRequested;
        DossierDetailsEditor.SavedSuccessfully += DossierDetailsEditor_SavedSuccessfully;
        DossierDetailsEditor.Cancelled += CloseEditClassDrawer;

        Loaded += ClassDetailPage_Loaded;
        ActualThemeChanged += (_, _) =>
        {
            if (!App.Services.GetRequiredService<ThemeService>().IsRefreshingTheme)
            {
                RenderAll();
            }
        };
    }

    private bool IsShowingClass(int classId) =>
        IsLoaded && ReferenceEquals(Frame?.Content, this) && !_dossierLoad.IsPending
        && _classId == classId && _bundle is not null;

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ClassDetailNavArgs args)
        {
            int.TryParse(args.ClassId, out var classId);
            if (_classId != classId)
            {
                CloseEditClassDrawer();
                _bundle = null;
                _selectedRoomTabKey = null;
                _roomTimetableTabs = [];
                _timetableSlotLookup = [];
                _selectedGradeEnrollmentIds.Clear();
                SetDossierLoading(false);
            }
            _classId = classId;
            if (!string.IsNullOrWhiteSpace(args.InitialTab))
            {
                _initialTab = args.InitialTab.Trim().ToLowerInvariant();
            }
            if (!string.IsNullOrWhiteSpace(args.SubjectCode))
            {
                BreadcrumbCodeText.Text = $"{args.SubjectCode} · Sec {args.Section ?? "A"}";
                ClassTitleText.Text = $"{args.SubjectCode} — Section {args.Section ?? "A"}";
            }
        }
    }

    private async void ClassDetailPage_Loaded(object sender, RoutedEventArgs e)
    {
        SelectTabByTag(_initialTab);
        await LoadDossierAsync(forceRefresh: false);
    }

    private void SelectTabByTag(string tag)
    {
        DossierTabs.SelectedItem = tag switch
        {
            "schedule" => TabSchedule,
            "grades" => TabGrades,
            "posts" => TabPosts,
            "analytics" => TabAnalytics,
            _ => TabRoster,
        };
        UpdateVisibleTabPanel(tag);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        CloseEditClassDrawer();
        _dossierLoad.Invalidate();
        base.OnNavigatedFrom(e);
    }

    private async Task LoadDossierAsync(bool forceRefresh, int? targetClassId = null, bool forceRefreshWorkspace = false)
    {
        var requestedClassId = targetClassId ?? _classId;
        if (requestedClassId <= 0 || _dossierLoad.IsPending) return;

        var request = _dossierLoad.Begin(requestedClassId);
        SetDossierLoading(true);
        try
        {
            var res = await _classService.GetClassDossierAsync(
                requestedClassId,
                forceRefresh,
                forceRefreshWorkspace: forceRefreshWorkspace);
            if (!_dossierLoad.IsCurrent(request)) return;

            if (!res.IsSuccess || res.Data is null)
            {
                ShowFeedback(res.ErrorMessage ?? "Could not load class dossier.", InfoBarSeverity.Error);
                return;
            }

            if (!request.MatchesClassId(res.Data.Detail.Id))
            {
                ShowFeedback("The server returned a different class section. Please refresh and try again.", InfoBarSeverity.Error);
                return;
            }

            // Keep the displayed section and its action target together. A failed switch
            // leaves the previous section intact, including its roster and action target.
            if (_classId != requestedClassId)
            {
                CloseEditClassDrawer();
                _selectedRoomTabKey = null;
            }
            _classId = requestedClassId;
            _bundle = res.Data;
            _selectedGradeEnrollmentIds.Clear();
            RenderAll();
        }
        catch (Exception)
        {
            if (_dossierLoad.IsCurrent(request))
                ShowFeedback("Could not load class dossier. Please refresh and try again.", InfoBarSeverity.Error);
        }
        finally
        {
            if (_dossierLoad.Finish(request))
                SetDossierLoading(false);
        }
    }

    private void SetDossierLoading(bool loading)
    {
        TopProgressBar.Visibility = loading && _bundle is not null ? Visibility.Visible : Visibility.Collapsed;
        DossierLoadingSkeleton.Visibility = loading && _bundle is null ? Visibility.Visible : Visibility.Collapsed;
        DossierBody.Visibility = !loading && _bundle is not null ? Visibility.Visible : Visibility.Collapsed;
        SiblingSwitcherPanel.Visibility = !loading && _bundle is not null ? Visibility.Visible : Visibility.Collapsed;
        var hasData = !loading && _bundle is not null;
        EditClassHeaderBtn.IsEnabled = hasData;
        VisualStateManager.GoToState(EditClassHeaderBtn, hasData ? "Normal" : "Disabled", false);
        PublishGradesHeaderBtn.IsEnabled = hasData;
        MoreActionsHeaderBtn.IsEnabled = hasData;
        HeaderFacultyChipBtn.IsEnabled = hasData;
        HeaderCapacityChipBtn.IsEnabled = hasData;
        RefreshDossierBtn.IsEnabled = !loading;
    }

    private void RenderAll()
    {
        if (_bundle is null) return;

        var d = _bundle.Detail;
        var activeEnrollments = _bundle.Enrollments.Where(e => e.IsActive).ToList();
        var activeCount = Math.Max(activeEnrollments.Count, _bundle.Enrollments.Count == 0 ? d.EnrolledCount : 0);
        var cap = d.Capacity;
        var fillPct = cap > 0 ? Math.Clamp((double)activeCount / cap * 100.0, 0, 100) : 0;

        // Header
        BreadcrumbCodeText.Text = $"{d.SubjectCode} · Sec {d.Section}";
        ClassTitleText.Text = $"{d.SubjectCode} — Section {d.Section}";
        DeliveryBadgeText.Text = string.IsNullOrWhiteSpace(d.DeliveryMode) ? "Face to Face" : d.DeliveryMode;
        var term = !string.IsNullOrWhiteSpace(d.SchoolYear)
            ? $"SY {d.SchoolYear} · Sem {d.Semester}"
            : _session.ActiveTermDisplay;
        var programsPart = !string.IsNullOrWhiteSpace(d.AssociatedCourses) ? $" · {d.AssociatedCourses}" : string.Empty;
        ClassSubtitleText.Text = $"{d.SubjectTitle}{programsPart} · {term}";
        HeaderFacultyText.Text = string.IsNullOrWhiteSpace(d.FacultyName) ? "Unassigned" : d.FacultyName;
        HeaderCapacityText.Text = $"{activeCount} / {(cap > 0 ? cap.ToString() : "∞")}";

        OpenWebPortalMenuItem.Visibility = _classService.GetWebPortalUrl($"/administrators/classes/{d.Id}") is not null
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Sibling Section Switcher
        SiblingSwitcherPanel.Children.Clear();
        if (_bundle.SiblingSections.Count > 1)
        {
            foreach (var sib in _bundle.SiblingSections)
            {
                var isCurrent = sib.NumericId == _classId;
                var pillBtn = new Button
                {
                    Height = 25,
                    Padding = new Thickness(9, 0, 9, 0),
                    CornerRadius = new CornerRadius(12),
                    FontSize = 11,
                    Content = $"Sec {sib.Section} ({sib.CapacityLabel})",
                    Background = BrushOf(isCurrent ? "KoBrandAccentSoftBrush" : "KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf(isCurrent ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    Foreground = BrushOf(isCurrent ? "KoBrandAccentTextBrush" : "TextFillColorSecondaryBrush"),
                };
                var capturedSib = sib;
                pillBtn.Click += async (_, _) =>
                {
                    if (capturedSib.NumericId == _classId) return;
                    await LoadDossierAsync(forceRefresh: false, targetClassId: capturedSib.NumericId);
                };
                SiblingSwitcherPanel.Children.Add(pillBtn);
            }
        }

        // 4-Card Operational Health Strip
        HealthSeatsValueText.Text = $"{activeCount} / {(cap > 0 ? cap.ToString() : "∞")} seats";
        HealthSeatsPctText.Text = $"{Math.Round(fillPct)}%";
        HealthSeatsBar.Value = fillPct;
        HealthSeatsBar.Foreground = BrushOf(cap > 0 && activeCount > cap ? "KoDangerBrush" : "KoBrandAccentBrush");
        HealthSeatsSubText.Text = cap > 0
            ? (activeCount > cap ? $"+{activeCount - cap} over capacity" : $"{Math.Max(0, cap - activeCount)} open seat(s) remaining")
            : "Unlimited section capacity";

        var distinctPhysicalRooms = _bundle.Schedules
            .Where(s => !s.IsOnline && !ClassManagementService.IsMissingValue(s.RoomName))
            .Select(s => s.RoomName!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        HealthSchedHoursText.Text = $"{_bundle.ScheduledHours:0.#}h / wk";
        HealthSchedSubText.Text = distinctPhysicalRooms.Count > 1
            ? $"{distinctPhysicalRooms[0]} +{distinctPhysicalRooms.Count - 1} more ({string.Join(", ", distinctPhysicalRooms)})"
            : $"{(string.IsNullOrWhiteSpace(d.RoomName) ? "Room TBA" : d.RoomName)}" +
              (string.IsNullOrWhiteSpace(d.Building) ? string.Empty : $" · {d.Building}");
        HealthSchedBadge.Background = BrushOf(_bundle.HasConflict ? "KoDangerSoftBrush" : (_bundle.Schedules.Count == 0 ? "KoWarningSoftBrush" : "KoSuccessSoftBrush"));
        HealthSchedBadgeText.Foreground = BrushOf(_bundle.HasConflict ? "KoDangerBrush" : (_bundle.Schedules.Count == 0 ? "KoWarningBrush" : "KoSuccessBrush"));
        HealthSchedBadgeText.Text = _bundle.HasConflict ? "Conflict" : (_bundle.Schedules.Count == 0 ? "Unscheduled" : "All Clear");
        if (!string.IsNullOrWhiteSpace(_bundle.ConflictSummary))
        {
            ToolTipService.SetToolTip(HealthSchedBadge, _bundle.ConflictSummary);
        }

        var verified = activeEnrollments.Count(e => e.IsGradesVerified == true);
        var finalized = activeEnrollments.Count(e => e.IsGradesFinalized == true);
        var inProgress = activeEnrollments.Count(e => e.IsGradesVerified != true && e.HasAnyGrade);
        var pending = Math.Max(0, activeEnrollments.Count - verified - inProgress);
        var verPct = activeEnrollments.Count > 0 ? Math.Round((double)verified / activeEnrollments.Count * 100.0) : 0;

        HealthGradesValueText.Text = $"{verified} / {activeEnrollments.Count} Verified";
        HealthGradesPctText.Text = $"{verPct}%";
        HealthGradesBar.Value = verPct;
        HealthGradesSubText.Text = $"{finalized} Finalized · {inProgress} In Progress · {pending} Pending";

        HealthPostsCountText.Text = $"{_bundle.Posts.Count} {(_bundle.Posts.Count == 1 ? "post" : "posts")}";
        if (_bundle.GradeStats is { AverageGrade: not null } st)
        {
            HealthAvgGradeText.Text = $"{st.AverageGrade:0.00} avg";
            HealthPassRateText.Text = $"{st.PassingRate:0.#}% passing · {st.TotalStudents} graded";
        }
        else
        {
            HealthAvgGradeText.Text = "—";
            HealthPassRateText.Text = "No graded enrollments yet";
        }

        // Dynamic Tab Badges
        TabRoster.Text = $"Roster ({activeEnrollments.Count})";
        TabGrades.Text = $"Grades ({verified}/{activeEnrollments.Count})";
        TabPosts.Text = _bundle.Posts.Count > 0 ? $"Posts ({_bundle.Posts.Count})" : "Posts";

        // Right Operational Rail
        RailFacultyNameText.Text = string.IsNullOrWhiteSpace(d.FacultyName) ? "Unassigned" : d.FacultyName;
        RailFacultyEmailText.Text = string.IsNullOrWhiteSpace(d.FacultyEmail) ? "No email on file" : d.FacultyEmail;
        if (distinctPhysicalRooms.Count > 1)
        {
            RailRoomNameText.Text = $"{distinctPhysicalRooms[0]} (+{distinctPhysicalRooms.Count - 1} more)";
            RailBuildingText.Text = string.Join(" · ", distinctPhysicalRooms);
        }
        else
        {
            RailRoomNameText.Text = string.IsNullOrWhiteSpace(d.RoomName) ? "Room TBA" : d.RoomName;
            RailBuildingText.Text = string.IsNullOrWhiteSpace(d.Building) ? (d.DeliveryMode ?? "Main Campus") : d.Building;
        }

        if (!string.IsNullOrWhiteSpace(d.AssociatedCourses))
        {
            RailProgramsLabel.Text = string.Equals(d.Classification, "shs", StringComparison.OrdinalIgnoreCase)
                ? "SHS Track & Strand"
                : "Associated Programs";
            RailProgramsText.Text = d.AssociatedCourses;
            RailProgramsDivider.Visibility = Visibility.Visible;
            RailProgramsSection.Visibility = Visibility.Visible;
        }
        else
        {
            RailProgramsDivider.Visibility = Visibility.Collapsed;
            RailProgramsSection.Visibility = Visibility.Collapsed;
        }

        RenderRailSchedules();
        _renderedTabs.Clear();
        EnsureActiveTabRendered(_activeTab);
    }

    private void EnsureActiveTabRendered(string tag)
    {
        if (_bundle is null || !_renderedTabs.Add(tag)) return;

        switch (tag)
        {
            case "schedule":
                RenderScheduleTab();
                break;
            case "grades":
                RenderGradesTab();
                break;
            case "posts":
                RenderPostsTab();
                break;
            case "analytics":
                RenderAnalyticsTab();
                break;
            default:
                RenderRosterTab();
                break;
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // TAB 1: ROSTER
    // ───────────────────────────────────────────────────────────────────────

    private void RenderRosterTab()
    {
        if (_bundle is null) return;

        RosterFilterPillsPanel.Children.Clear();
        foreach (var (key, label) in new[] { ("all", "All"), ("enrolled", "Enrolled"), ("incomplete", "INC"), ("dropped", "Dropped") })
        {
            var cnt = key == "all"
                ? _bundle.Enrollments.Count
                : _bundle.Enrollments.Count(e => string.Equals(e.NormalizedStatus, key, StringComparison.OrdinalIgnoreCase));
            var btn = new Button
            {
                Height = 26,
                Padding = new Thickness(7, 0, 7, 0),
                FontSize = 11.5,
                Content = $"{label} ({cnt})",
                Background = BrushOf(_rosterStatusFilter == key ? "KoBrandAccentSoftBrush" : "KoSurfaceCardBrush"),
                BorderBrush = BrushOf(_rosterStatusFilter == key ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var k = key;
            btn.Click += (_, _) =>
            {
                _rosterStatusFilter = k;
                RenderRosterTab();
            };
            RosterFilterPillsPanel.Children.Add(btn);
        }

        RosterRowsPanel.Children.Clear();
        var q = _rosterSearchText.Trim();
        var filtered = _bundle.Enrollments.Where(e => MatchesRosterFilter(e, _rosterStatusFilter, q)).ToList();
        ExportRosterExcelButton.IsEnabled = filtered.Count > 0 && !_exportingRosterExcel;

        if (filtered.Count == 0)
        {
            RosterRowsPanel.Children.Add(new TextBlock
            {
                Text = _bundle.Enrollments.Count == 0
                    ? "No students enrolled in this class yet."
                    : "No enrolled students match your filter.",
                Margin = new Thickness(16, 28, 16, 28),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        var siblings = _bundle.SiblingSections.Where(s => s.NumericId != _classId).ToList();

        foreach (var enr in filtered)
        {
            var row = new Border
            {
                Padding = new Thickness(14, 9, 14, 9),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.6, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new PersonPicture { Width = 30, Height = 30, DisplayName = enr.StudentName });
            var info = new StackPanel { Spacing = 1 };
            var link = new HyperlinkButton
            {
                Padding = new Thickness(0),
                MinHeight = 0,
                Content = EnterpriseVisualHelper.BuildHighlightedText(this, enr.StudentName, q, fontSize: 13, baseWeight: FontWeights.SemiBold),
            };
            var capturedEnr = enr;
            link.Click += (_, _) => OpenStudentTab(capturedEnr.StudentId.ToString(), capturedEnr.StudentName);
            info.Children.Add(link);
            info.Children.Add(new TextBlock { Text = enr.StudentNumber, FontFamily = MonoFont, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            left.Children.Add(info);
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            var st = enr.NormalizedStatus;
            var (bg, fg) = st switch
            {
                "enrolled" or "completed" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
                "incomplete" => ("KoWarningSoftBrush", "KoWarningBrush"),
                "dropped" or "withdrawn" => ("KoDangerSoftBrush", "KoDangerBrush"),
                _ => ("KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"),
            };
            var pill = CreatePill(CultureInfo.InvariantCulture.TextInfo.ToTitleCase(st), bg, fg);
            Grid.SetColumn(pill, 1);
            g.Children.Add(pill);

            var avgTb = new TextBlock
            {
                Text = enr.TotalAverage.HasValue ? $"{enr.TotalAverage:0.##}" : "—",
                FontFamily = MonoFont,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(avgTb, 2);
            g.Children.Add(avgTb);

            var acts = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            if (enr.Id > 0)
            {
                if (enr.IsActive && siblings.Count > 0)
                {
                    var moveBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Move", "\uE8AB", SemanticIconTone.Orange, 10.5, 11, spacing: 4) };
                    var mf = new MenuFlyout();
                    foreach (var sib in siblings)
                    {
                        var mi = new MenuFlyoutItem { Text = $"To Sec {sib.Section} ({sib.CapacityLabel})" };
                        var target = sib;
                        mi.Click += async (_, _) =>
                        {
                            var r = await _classService.UpdateEnrollmentAsync(capturedEnr.Id, _classId, targetClassId: target.NumericId);
                            ShowFeedback(r.IsSuccess ? $"Moved {capturedEnr.StudentName} to Sec {target.Section}." : (r.ErrorMessage ?? "Move failed."),
                                r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                            if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
                        };
                        mf.Items.Add(mi);
                    }
                    moveBtn.Flyout = mf;
                    acts.Children.Add(moveBtn);
                }

                if (enr.IsActive)
                {
                    var dropBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Drop", "\uE74D", SemanticIconTone.Rose, 10.5, 11, spacing: 4), Foreground = BrushOf("KoDangerBrush") };
                    dropBtn.Click += async (_, _) =>
                    {
                        if (!await ActionModalHelper.ConfirmAsync(
                            XamlRoot,
                            "Drop Student from Class?",
                            $"Drop {capturedEnr.StudentName} from this class roster?",
                            "Drop Student",
                            consequenceNote: "Dropped enrollments remain on record and can be restored anytime.",
                            isDanger: true))
                        {
                            return;
                        }

                        await ActionModalHelper.RunButtonBusyAsync(dropBtn, "Dropping...", async () =>
                        {
                            using var progress = _feedback.BeginProgress("Dropping Student", $"Removing {capturedEnr.StudentName}...");
                            var r = await _classService.DropEnrollmentAsync(capturedEnr.Id, _classId);
                            if (r.IsSuccess)
                            {
                                var ok = $"Dropped {capturedEnr.StudentName}.";
                                progress.CompleteSuccess("Student Dropped", ok);
                                SetLocalFeedback(ok, InfoBarSeverity.Success);
                                await LoadDossierAsync(forceRefresh: true);
                            }
                            else
                            {
                                var err = r.ErrorMessage ?? "Drop failed.";
                                progress.CompleteError("Drop Failed", err);
                                SetLocalFeedback(err, InfoBarSeverity.Error);
                            }
                        });
                    };
                    acts.Children.Add(dropBtn);
                }
                else
                {
                    var resBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Restore", "\uE777", SemanticIconTone.Emerald, 10.5, 11, spacing: 4) };
                    resBtn.Click += async (_, _) =>
                    {
                        await ActionModalHelper.RunButtonBusyAsync(resBtn, "Restoring...", async () =>
                        {
                            using var progress = _feedback.BeginProgress("Restoring Enrollment", $"Restoring {capturedEnr.StudentName}...");
                            var r = await _classService.RestoreEnrollmentAsync(capturedEnr.Id, _classId);
                            if (r.IsSuccess)
                            {
                                var ok = $"Restored {capturedEnr.StudentName}.";
                                progress.CompleteSuccess("Student Restored", ok);
                                SetLocalFeedback(ok, InfoBarSeverity.Success);
                                await LoadDossierAsync(forceRefresh: true);
                            }
                            else
                            {
                                var err = r.ErrorMessage ?? "Restore failed.";
                                progress.CompleteError("Restore Failed", err);
                                SetLocalFeedback(err, InfoBarSeverity.Error);
                            }
                        });
                    };
                    acts.Children.Add(resBtn);
                }
            }
            Grid.SetColumn(acts, 3);
            g.Children.Add(acts);

            row.Child = g;
            RosterRowsPanel.Children.Add(row);
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // TAB 2: SCHEDULE & TIMETABLE + RIGHT RAIL
    // ───────────────────────────────────────────────────────────────────────

    private void RenderRailSchedules()
    {
        RailScheduleListPanel.Children.Clear();
        if (_bundle is null || _bundle.Schedules.Count == 0)
        {
            RailScheduleListPanel.Children.Add(new TextBlock
            {
                Text = "No schedule meetings yet.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        foreach (var s in _bundle.Schedules)
        {
            RailScheduleListPanel.Children.Add(new Border
            {
                Padding = new Thickness(10, 7, 10, 7),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Child = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = $"{s.Day} · {s.TimeRange ?? $"{s.StartTime24}–{s.EndTime24}"}", FontSize = 12, FontWeight = FontWeights.SemiBold },
                        new TextBlock { Text = s.IsOnline ? (s.DeliveryMode ?? "Online") : $"{s.RoomName ?? "Room TBA"} · {s.DeliveryMode ?? "Face to Face"}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                    },
                },
            });
        }
    }

    private void RenderScheduleTab()
    {
        if (_bundle is null) return;

        DossierScheduleListPanel.Children.Clear();
        if (_bundle.Schedules.Count == 0)
        {
            DossierScheduleListPanel.Children.Add(new TextBlock
            {
                Text = "No schedule slots configured. Click 'Add Slot' to assign meeting days, times, and rooms.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        else
        {
            foreach (var slot in _bundle.Schedules)
            {
                var card = new Border
                {
                    Padding = new Thickness(12, 9, 12, 9),
                    Background = BrushOf("KoSurfaceSubtleBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                };
                var g = new Grid { ColumnSpacing = 10 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { Spacing = 2 };
                left.Children.Add(new TextBlock { Text = $"{slot.Day} · {slot.TimeRange ?? $"{slot.StartTime24}–{slot.EndTime24}"}", FontSize = 13, FontWeight = FontWeights.SemiBold });
                left.Children.Add(new TextBlock
                {
                    Text = slot.IsOnline ? (slot.DeliveryMode ?? "Online") : $"Room: {slot.RoomName ?? "TBA"} ({slot.DeliveryMode ?? "Face to Face"})",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
                Grid.SetColumn(left, 0);
                g.Children.Add(left);

                if (int.TryParse(slot.Id, out var sid) && sid > 0)
                {
                    var delBtn = new Button { Height = 27, Padding = new Thickness(9, 0, 9, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Remove", "\uE74D", SemanticIconTone.Rose, 10.5, 11, spacing: 4), Foreground = BrushOf("KoDangerBrush") };
                    var capturedSid = sid;
                    var capturedSlotLabel = $"{slot.Day} ({slot.TimeRange ?? $"{slot.StartTime24}–{slot.EndTime24}"})";
                    delBtn.Click += async (_, _) =>
                    {
                        if (!await ActionModalHelper.ConfirmAsync(
                            XamlRoot,
                            "Remove Schedule Slot?",
                            $"Delete the {capturedSlotLabel} meeting slot from this class?",
                            "Remove Slot",
                            isDanger: true))
                        {
                            return;
                        }

                        await ActionModalHelper.RunButtonBusyAsync(delBtn, "Removing...", async () =>
                        {
                            using var progress = _feedback.BeginProgress("Removing Slot", $"Deleting {capturedSlotLabel}...");
                            var r = await _classService.DeleteScheduleSlotAsync(capturedSid, _classId);
                            if (r.IsSuccess)
                            {
                                const string ok = "Schedule slot removed.";
                                progress.CompleteSuccess("Slot Removed", ok);
                                SetLocalFeedback(ok, InfoBarSeverity.Success);
                                await LoadDossierAsync(forceRefresh: true, forceRefreshWorkspace: true);
                            }
                            else
                            {
                                var err = r.ErrorMessage ?? "Could not delete slot.";
                                progress.CompleteError("Remove Failed", err);
                                SetLocalFeedback(err, InfoBarSeverity.Error);
                            }
                        });
                    };
                    var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    if (slot.StartTime24 is not null && slot.EndTime24 is not null && slot.DeliveryModeRaw is not null)
                    {
                        var editBtn = new Button
                        {
                            Height = 27,
                            Padding = new Thickness(9, 0, 9, 0),
                            FontSize = 11,
                            Content = SemanticIconHelper.CreateActionContent("Edit Slot", "\uE70F", SemanticIconTone.Blue, 10.5, 11, spacing: 4),
                        };
                        editBtn.Click += async (_, _) => await OpenScheduleSlotEditorAsync(capturedSid, slot);
                        actions.Children.Add(editBtn);
                    }
                    actions.Children.Add(delBtn);
                    Grid.SetColumn(actions, 1);
                    g.Children.Add(actions);
                }

                card.Child = g;
                DossierScheduleListPanel.Children.Add(card);
            }
        }

        // Visual Weekly Timetable with Current Room Occupancy & Multi-Room Tabs
        _roomTimetableTabs = ClassDossierRoomTimetable.BuildTabs(
            _bundle.Detail,
            _bundle.Schedules,
            _bundle.AllCampusSchedules,
            _bundle.AvailableRooms);

        if (_roomTimetableTabs.Count == 0)
        {
            _selectedRoomTabKey = null;
            TimetableRoomTabsHost.Visibility = Visibility.Collapsed;
            TimetableRoomTabs.Items.Clear();
            TimetableRoomContextStrip.Visibility = Visibility.Collapsed;
            TimetableLegendPanel.Visibility = Visibility.Collapsed;
            ShowOtherRoomSchedulesCheck.Visibility = Visibility.Collapsed;
            _timetableSlotLookup = [];
            DossierTimetableControl.RoomContextLabel = null;
            DossierTimetableControl.SetSubjects(Array.Empty<TimetableSubjectInput>());
            RenderScheduleAuditHistory();
            return;
        }

        if (string.IsNullOrWhiteSpace(_selectedRoomTabKey)
            || !_roomTimetableTabs.Any(t => string.Equals(t.Key, _selectedRoomTabKey, StringComparison.OrdinalIgnoreCase)))
        {
            _selectedRoomTabKey = _roomTimetableTabs[0].Key;
        }

        _suppressRoomTabChange = true;
        try
        {
            TimetableRoomTabs.Items.Clear();
            if (_roomTimetableTabs.Count > 1)
            {
                SelectorBarItem? activeSelectorItem = null;
                foreach (var tab in _roomTimetableTabs)
                {
                    var label = tab.IsPhysicalRoom
                        ? $"{tab.Title} ({tab.TotalPlotSlots})"
                        : $"{tab.Title} ({tab.CurrentClassSlots.Count})";

                    var glyph = tab.IsAllClassSlotsTab
                        ? "\uE787"
                        : (tab.IsPhysicalRoom ? "\uE80F" : "\uE774");

                    var item = new SelectorBarItem
                    {
                        Tag = tab.Key,
                        Text = label,
                        Icon = new FontIcon
                        {
                            Glyph = glyph,
                            Foreground = BrushOf("KoIconNeutralBrush"),
                        },
                        IsSelected = string.Equals(tab.Key, _selectedRoomTabKey, StringComparison.OrdinalIgnoreCase),
                    };

                    var tip = tab.IsPhysicalRoom
                        ? $"{tab.Title}{(string.IsNullOrWhiteSpace(tab.Building) ? "" : $" · {tab.Building}")}\n"
                          + $"{tab.CurrentClassSlots.Count} slot(s) for this class · {tab.OtherRoomSlots.Count} other room schedule(s)"
                        : tab.IsAllClassSlotsTab
                            ? $"Combined view of all {tab.CurrentClassSlots.Count} slot(s) for this class across rooms"
                            : $"{tab.Title} · {tab.CurrentClassSlots.Count} slot(s) for this class";
                    ToolTipService.SetToolTip(item, tip);

                    TimetableRoomTabs.Items.Add(item);
                    if (item.IsSelected) activeSelectorItem = item;
                }

                TimetableRoomTabs.SelectedItem = activeSelectorItem ?? TimetableRoomTabs.Items.FirstOrDefault();
                TimetableRoomTabsHost.Visibility = Visibility.Visible;
            }
            else
            {
                TimetableRoomTabsHost.Visibility = Visibility.Collapsed;
            }
        }
        finally
        {
            _suppressRoomTabChange = false;
        }

        RenderActiveRoomTimetable();
        RenderScheduleAuditHistory();
    }

    private void RenderScheduleAuditHistory()
    {
        ScheduleAuditListPanel.Children.Clear();
        var entries = _bundle?.Detail.ScheduleAuditHistory ?? [];
        ScheduleAuditCountText.Text = entries.Count == 1 ? "1 entry" : $"{entries.Count} entries";

        if (entries.Count == 0)
        {
            ScheduleAuditListPanel.Children.Add(new TextBlock
            {
                Text = "All class and schedule edits are automatically recorded in the institution audit trail.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var entry in entries)
        {
            var evt = (entry.Event ?? "updated").Trim().ToLowerInvariant();
            var (bgKey, fgKey) = evt switch
            {
                "created" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
                "deleted" => ("KoDangerSoftBrush", "KoDangerBrush"),
                _ => ("KoInfoSoftBrush", "KoInfoBrush"),
            };

            var topRow = new Grid { ColumnSpacing = 8 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var pill = CreatePill(CultureInfo.InvariantCulture.TextInfo.ToTitleCase(evt), bgKey, fgKey);
            Grid.SetColumn(pill, 0);
            topRow.Children.Add(pill);

            var actorText = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.Actor) ? "System" : entry.Actor,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(actorText, 1);
            topRow.Children.Add(actorText);

            var timeText = new TextBlock
            {
                Text = !string.IsNullOrWhiteSpace(entry.CreatedAtDisplay) ? entry.CreatedAtDisplay : (entry.CreatedAt ?? string.Empty),
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(timeText, 2);
            topRow.Children.Add(timeText);

            var itemCard = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Child = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        topRow,
                        new TextBlock
                        {
                            Text = entry.Description,
                            FontSize = 11.5,
                            Foreground = BrushOf("TextFillColorSecondaryBrush"),
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            };

            ScheduleAuditListPanel.Children.Add(itemCard);
        }
    }

    private ClassRoomTimetableTab? GetActiveRoomTimetableTab() =>
        _roomTimetableTabs.FirstOrDefault(t => string.Equals(t.Key, _selectedRoomTabKey, StringComparison.OrdinalIgnoreCase))
        ?? _roomTimetableTabs.FirstOrDefault();

    private void RenderActiveRoomTimetable()
    {
        if (_bundle is null) return;

        var activeTab = GetActiveRoomTimetableTab();
        if (activeTab is null)
        {
            _timetableSlotLookup = [];
            DossierTimetableControl.RoomContextLabel = null;
            DossierTimetableControl.SetSubjects(Array.Empty<TimetableSubjectInput>());
            return;
        }

        var (_, _, currentAccent, _) = WeeklyTimetableControl.GetSubjectPalette(this, 0);
        var (_, _, mutedAccent, _, _) = WeeklyTimetableControl.GetMutedPalette(this);
        LegendCurrentDot.Background = currentAccent;
        LegendOtherDot.Background = mutedAccent;

        if (activeTab.IsPhysicalRoom)
        {
            ShowOtherRoomSchedulesCheck.Visibility = Visibility.Visible;
            if (ShowOtherRoomSchedulesCheck.IsChecked != _showOtherRoomSchedules)
            {
                _suppressRoomTabChange = true;
                try
                {
                    ShowOtherRoomSchedulesCheck.IsChecked = _showOtherRoomSchedules;
                }
                finally
                {
                    _suppressRoomTabChange = false;
                }
            }

            TimetableLegendPanel.Visibility = _showOtherRoomSchedules ? Visibility.Visible : Visibility.Collapsed;
            LegendOtherLabel.Text = $"Other classes in {activeTab.RoomName}";

            var contextParts = new List<string> { activeTab.RoomName ?? activeTab.Title };
            if (!string.IsNullOrWhiteSpace(activeTab.Building))
            {
                contextParts.Add(activeTab.Building);
            }
            if (activeTab.RoomCapacity is > 0)
            {
                contextParts.Add($"Cap {activeTab.RoomCapacity}");
            }
            contextParts.Add($"{activeTab.CurrentClassSlots.Count} {(activeTab.CurrentClassSlots.Count == 1 ? "slot" : "slots")} for this class");
            contextParts.Add(activeTab.OtherRoomSlots.Count > 0
                ? $"{activeTab.OtherRoomSlots.Count} other room {(activeTab.OtherRoomSlots.Count == 1 ? "schedule" : "schedules")}"
                : "No other classes scheduled");

            TimetableRoomContextText.Text = string.Join(" · ", contextParts);
            TimetableRoomContextStrip.Visibility = Visibility.Visible;

            AddSlotInActiveRoomBtn.Visibility = !string.IsNullOrWhiteSpace(activeTab.RoomId)
                ? Visibility.Visible
                : Visibility.Collapsed;
            AddSlotInActiveRoomBtnText.Text = $"Add Slot in {activeTab.RoomName}";

            DossierTimetableControl.RoomContextLabel = _showOtherRoomSchedules ? activeTab.RoomName : null;
        }
        else
        {
            ShowOtherRoomSchedulesCheck.Visibility = Visibility.Collapsed;
            TimetableLegendPanel.Visibility = Visibility.Collapsed;
            TimetableRoomContextStrip.Visibility = Visibility.Collapsed;
            DossierTimetableControl.RoomContextLabel = null;
        }

        var built = ClassDossierRoomTimetable.BuildTabTimetableInputs(
            _bundle.Detail,
            activeTab,
            includeOtherRoomSchedules: _showOtherRoomSchedules);
        _timetableSlotLookup = built.SlotLookup;
        DossierTimetableControl.SetSubjects(built.Inputs);
    }

    private void TimetableRoomTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_suppressRoomTabChange || !IsLoaded) return;
        var tag = sender.SelectedItem?.Tag?.ToString();
        if (string.IsNullOrWhiteSpace(tag) || string.Equals(tag, _selectedRoomTabKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _selectedRoomTabKey = tag;
        RenderActiveRoomTimetable();
    }

    private void ShowOtherRoomSchedulesCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressRoomTabChange || !IsLoaded) return;
        _showOtherRoomSchedules = ShowOtherRoomSchedulesCheck.IsChecked == true;
        RenderActiveRoomTimetable();
    }

    private async void AddSlotInActiveRoomBtn_Click(object sender, RoutedEventArgs e)
    {
        var activeTab = GetActiveRoomTimetableTab();
        await OpenScheduleSlotEditorAsync(preselectedRoomId: activeTab?.RoomId);
    }

    private void DossierTimetableControl_BlockClicked(TimetableBlockClickArgs args)
    {
        if (_bundle is null || !IsLoaded) return;
        if (!_timetableSlotLookup.TryGetValue((args.SubjectKey, args.SlotIndex), out var meta)) return;

        ShowTimetableBlockQuickActionsFlyout(args, meta);
    }

    private void ShowTimetableBlockQuickActionsFlyout(TimetableBlockClickArgs args, ClassTimetableSlotMeta meta)
    {
        if (!args.AnchorElement.IsLoaded || args.AnchorElement.XamlRoot is null) return;

        var slot = meta.Slot;
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedTop,
        };

        var root = new StackPanel
        {
            Width = 304,
            Spacing = 10,
            RequestedTheme = ActualTheme,
        };

        // 1. Header: Code, Section, Role/Conflict Badge, Subject Title
        var headerStack = new StackPanel { Spacing = 3 };
        var topRow = new Grid { ColumnSpacing = 6 };
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var codeWrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var codeText = string.IsNullOrWhiteSpace(slot.SubjectCode) ? args.Block.SubjectCode : slot.SubjectCode;
        var sectionText = string.IsNullOrWhiteSpace(slot.Section) ? args.Block.Section : slot.Section;
        codeWrap.Children.Add(new TextBlock
        {
            Text = codeText,
            FontFamily = MonoFont,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (!string.IsNullOrWhiteSpace(sectionText))
        {
            codeWrap.Children.Add(CreatePill($"Sec {sectionText}", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush"));
        }
        Grid.SetColumn(codeWrap, 0);
        topRow.Children.Add(codeWrap);

        var statusPill = args.HasConflict
            ? CreatePill("Room Clash", "KoDangerSoftBrush", "KoDangerBrush")
            : meta.IsCurrentClass
                ? CreatePill("This Class", "KoInfoSoftBrush", "KoInfoBrush")
                : CreatePill("Other Class", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush");
        Grid.SetColumn(statusPill, 1);
        topRow.Children.Add(statusPill);
        headerStack.Children.Add(topRow);

        var titleText = string.IsNullOrWhiteSpace(slot.SubjectTitle) ? args.Block.SubjectTitle : slot.SubjectTitle;
        if (!string.IsNullOrWhiteSpace(titleText))
        {
            headerStack.Children.Add(new TextBlock
            {
                Text = titleText,
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        root.Children.Add(headerStack);

        // 2. Schedule Details Card
        var dayDisplay = ScheduleConflictEngine.NormalizeDay(slot.Day);
        if (string.IsNullOrWhiteSpace(dayDisplay)) dayDisplay = slot.Day;
        var timeDisplay = !string.IsNullOrWhiteSpace(slot.TimeRange)
            ? slot.TimeRange
            : (!string.IsNullOrWhiteSpace(slot.StartTime24) && !string.IsNullOrWhiteSpace(slot.EndTime24)
                ? $"{slot.StartTime24}–{slot.EndTime24}"
                : args.Block.TimeLabel);
        var roomDisplay = slot.IsOnline
            ? (string.IsNullOrWhiteSpace(slot.DeliveryMode) ? "Online" : slot.DeliveryMode)
            : $"{(string.IsNullOrWhiteSpace(slot.RoomName) ? "Room TBA" : slot.RoomName)}"
              + (string.IsNullOrWhiteSpace(slot.Building) ? "" : $" · {slot.Building}")
              + (string.IsNullOrWhiteSpace(slot.DeliveryMode) ? "" : $" ({slot.DeliveryMode})");
        var instructorDisplay = string.IsNullOrWhiteSpace(slot.FacultyName) ? "Unassigned (TBA)" : slot.FacultyName;

        var detailsPanel = new StackPanel { Spacing = 6 };
        detailsPanel.Children.Add(CreateFlyoutDetailRow("\uE823", $"{dayDisplay} · {timeDisplay}"));
        detailsPanel.Children.Add(CreateFlyoutDetailRow(slot.IsOnline ? "\uE774" : "\uE80F", roomDisplay));
        detailsPanel.Children.Add(CreateFlyoutDetailRow("\uE77B", instructorDisplay));
        if (slot.Capacity > 0 || slot.EnrolledCount > 0)
        {
            var seatText = slot.Capacity > 0
                ? $"{slot.EnrolledCount} / {slot.Capacity} students enrolled"
                : $"{slot.EnrolledCount} students enrolled";
            detailsPanel.Children.Add(CreateFlyoutDetailRow("\uE716", seatText));
        }

        root.Children.Add(new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = detailsPanel,
        });

        // 3. Quick Actions
        root.Children.Add(new TextBlock
        {
            Text = "QUICK ACTIONS",
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 60,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
        });

        var actionsStack = new StackPanel { Spacing = 5 };
        var hasValidSlotId = int.TryParse(slot.Id, out var slotId) && slotId > 0;
        var hasValidTargetClassId = int.TryParse(slot.ClassId, out var slotClassId) && slotClassId > 0;
        var hasEditableTimes = slot.StartTime24 is not null && slot.EndTime24 is not null && slot.DeliveryModeRaw is not null;

        if (!meta.IsCurrentClass)
        {
            if (hasValidTargetClassId)
            {
                var openDossierBtn = CreateFlyoutActionButton("Open Class Dossier", "\uE82D", isPrimary: true);
                openDossierBtn.Click += (_, _) =>
                {
                    flyout.Hide();
                    OpenClassDossierTab(slot, "schedule");
                };
                actionsStack.Children.Add(openDossierBtn);

                var openRosterBtn = CreateFlyoutActionButton("View Class Roster", "\uE716");
                openRosterBtn.Click += (_, _) =>
                {
                    flyout.Hide();
                    OpenClassDossierTab(slot, "roster");
                };
                actionsStack.Children.Add(openRosterBtn);
            }

            if (hasValidSlotId && hasValidTargetClassId && hasEditableTimes)
            {
                var editOtherBtn = CreateFlyoutActionButton(
                    args.HasConflict ? "Reschedule Slot (Resolve Clash)" : "Edit This Schedule Slot",
                    "\uE70F");
                editOtherBtn.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await OpenScheduleSlotEditorAsync(
                        scheduleId: slotId,
                        slot: slot,
                        targetClassId: slotClassId,
                        targetClassLabel: $"{codeText} · Sec {sectionText}");
                };
                actionsStack.Children.Add(editOtherBtn);
            }

            var copyBtn = CreateFlyoutActionButton("Copy Schedule Details", "\uE8C8");
            copyBtn.Click += (_, _) =>
            {
                flyout.Hide();
                CopySlotDetailsToClipboard(slot);
            };
            actionsStack.Children.Add(copyBtn);

            if (hasValidSlotId && hasValidTargetClassId)
            {
                var removeOtherBtn = CreateFlyoutActionButton("Remove Slot from Room", "\uE74D", isDanger: true);
                removeOtherBtn.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await ConfirmAndDeleteScheduleSlotAsync(
                        slotId,
                        slotClassId,
                        $"{codeText} (Sec {sectionText})",
                        $"{dayDisplay} ({timeDisplay})");
                };
                actionsStack.Children.Add(removeOtherBtn);
            }
        }
        else
        {
            if (hasValidSlotId && hasEditableTimes)
            {
                var editSelfBtn = CreateFlyoutActionButton("Edit This Schedule Slot", "\uE70F", isPrimary: true);
                editSelfBtn.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await OpenScheduleSlotEditorAsync(scheduleId: slotId, slot: slot);
                };
                actionsStack.Children.Add(editSelfBtn);
            }

            if (!slot.IsOnline && !string.IsNullOrWhiteSpace(slot.RoomId))
            {
                var addInRoomBtn = CreateFlyoutActionButton($"Add Another Slot in {slot.RoomName ?? "Room"}", "\uE710");
                addInRoomBtn.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await OpenScheduleSlotEditorAsync(preselectedRoomId: slot.RoomId);
                };
                actionsStack.Children.Add(addInRoomBtn);
            }

            var copySelfBtn = CreateFlyoutActionButton("Copy Schedule Details", "\uE8C8");
            copySelfBtn.Click += (_, _) =>
            {
                flyout.Hide();
                CopySlotDetailsToClipboard(slot);
            };
            actionsStack.Children.Add(copySelfBtn);

            if (hasValidSlotId)
            {
                var removeSelfBtn = CreateFlyoutActionButton("Remove This Slot", "\uE74D", isDanger: true);
                removeSelfBtn.Click += async (_, _) =>
                {
                    flyout.Hide();
                    await ConfirmAndDeleteScheduleSlotAsync(
                        slotId,
                        _classId,
                        $"{codeText} (Sec {sectionText})",
                        $"{dayDisplay} ({timeDisplay})");
                };
                actionsStack.Children.Add(removeSelfBtn);
            }
        }

        root.Children.Add(actionsStack);
        flyout.Content = root;
        flyout.ShowAt(args.AnchorElement);
    }

    private Grid CreateFlyoutDetailRow(string glyph, string text)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 11.5,
            Foreground = BrushOf("KoIconNeutralBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
        };
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(tb, 1);
        row.Children.Add(tb);
        return row;
    }

    private Button CreateFlyoutActionButton(string label, string glyph, bool isPrimary = false, bool isDanger = false)
    {
        var btn = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Height = 30,
            Padding = new Thickness(10, 0, 10, 0),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Children =
                {
                    new FontIcon
                    {
                        Glyph = glyph,
                        FontSize = 11.5,
                        Foreground = isPrimary
                            ? BrushOf("KoPrimaryButtonFgBrush")
                            : (isDanger ? BrushOf("KoDangerBrush") : BrushOf("KoIconNeutralBrush")),
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                    new TextBlock
                    {
                        Text = label,
                        FontSize = 11.5,
                        FontWeight = isPrimary ? FontWeights.SemiBold : FontWeights.Normal,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                },
            },
        };

        if (isPrimary && Application.Current.Resources.TryGetValue("KoPrimaryButtonStyle", out var styleObj) && styleObj is Style primaryStyle)
        {
            btn.Style = primaryStyle;
        }
        else if (isDanger)
        {
            btn.Foreground = BrushOf("KoDangerBrush");
        }

        return btn;
    }

    private void CopySlotDetailsToClipboard(CampusScheduleSlotDto slot)
    {
        try
        {
            var summary = ClassDossierRoomTimetable.FormatScheduleClipboardText(slot);
            var pkg = new DataPackage();
            pkg.SetText(summary);
            Clipboard.SetContent(pkg);
            SetLocalFeedback($"Copied to clipboard: {summary}", InfoBarSeverity.Informational);
        }
        catch
        {
            ShowFeedback("Could not copy schedule details to clipboard.", InfoBarSeverity.Warning);
        }
    }

    private async Task ConfirmAndDeleteScheduleSlotAsync(
        int scheduleId,
        int targetClassId,
        string classLabel,
        string slotLabel)
    {
        if (XamlRoot is null || _isDialogOpen) return;

        _isDialogOpen = true;
        bool confirmed;
        try
        {
            confirmed = await ActionModalHelper.ConfirmAsync(
                XamlRoot,
                "Remove Schedule Slot?",
                $"Delete the {slotLabel} meeting slot from {classLabel}?",
                "Remove Slot",
                isDanger: true);
        }
        finally
        {
            _isDialogOpen = false;
        }

        if (!confirmed) return;

        using var progress = _feedback.BeginProgress("Removing Slot", $"Deleting {slotLabel} from {classLabel}...");
        var r = await _classService.DeleteScheduleSlotAsync(scheduleId, targetClassId);
        if (r.IsSuccess)
        {
            var ok = $"Removed {slotLabel} from {classLabel}.";
            progress.CompleteSuccess("Slot Removed", ok);
            SetLocalFeedback(ok, InfoBarSeverity.Success);
            await LoadDossierAsync(forceRefresh: true, forceRefreshWorkspace: true);
        }
        else
        {
            var err = r.ErrorMessage ?? "Could not delete slot.";
            progress.CompleteError("Remove Failed", err);
            SetLocalFeedback(err, InfoBarSeverity.Error);
        }
    }

    private void OpenClassDossierTab(CampusScheduleSlotDto slot, string initialTab)
    {
        var code = string.IsNullOrWhiteSpace(slot.SubjectCode) ? "CLASS" : slot.SubjectCode;
        var sec = string.IsNullOrWhiteSpace(slot.Section) ? "A" : slot.Section;
        var navArgs = new ClassDetailNavArgs(slot.ClassId, code, sec, initialTab);
        if (App.MainWindowInstance is not null)
        {
            App.MainWindowInstance.OpenPageInTab(
                "academics",
                typeof(ClassDetailPage),
                navArgs,
                $"{code} · Sec {sec}",
                "\uE82D",
                forceNewTab: true);
        }
        else
        {
            Frame.Navigate(typeof(ClassDetailPage), navArgs);
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // TAB 3: GRADES & VERIFY (DossierGradesTab Parity)
    // ───────────────────────────────────────────────────────────────────────

    private void RenderGradesTab()
    {
        if (_bundle is null) return;

        GradesRowsPanel.Children.Clear();
        _gradeInputs.Clear();

        var active = _bundle.Enrollments.Where(e => e.IsActive).ToList();
        var verified = active.Count(e => e.IsGradesVerified == true);
        var finalized = active.Count(e => e.IsGradesFinalized == true);
        var pending = active.Count(e => !e.HasAnyGrade);
        GradesSummaryLine.Text = $"{verified}/{active.Count} Verified · {finalized} Finalized · {pending} Pending";
        GradePublicationLine.Text = ClassGradePublication.Label(_bundle.ReleaseStatus);

        if (active.Count == 0)
        {
            GradesRowsPanel.Children.Add(new TextBlock
            {
                Text = "No active enrollments to grade.",
                Margin = new Thickness(16, 28, 16, 28),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        // Table Header
        var hdr = new Border
        {
            Padding = new Thickness(14, 7, 14, 7),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var hg = CreateGradesGrid();
        AddGradeColText(hg, 1, "STUDENT");
        AddGradeColText(hg, 2, "PRELIM", HorizontalAlignment.Center);
        AddGradeColText(hg, 3, "MIDTERM", HorizontalAlignment.Center);
        AddGradeColText(hg, 4, "FINALS", HorizontalAlignment.Center);
        AddGradeColText(hg, 5, "AVERAGE", HorizontalAlignment.Center);
        AddGradeColText(hg, 6, "STATUS", HorizontalAlignment.Center);
        AddGradeColText(hg, 7, "ACTION", HorizontalAlignment.Right);
        hdr.Child = hg;
        GradesRowsPanel.Children.Add(hdr);

        foreach (var enr in active)
        {
            var row = new Border
            {
                Padding = new Thickness(14, 7, 14, 7),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
            };
            var g = CreateGradesGrid();

            var cb = new CheckBox { MinWidth = 0, Padding = new Thickness(0), IsChecked = _selectedGradeEnrollmentIds.Contains(enr.Id), VerticalAlignment = VerticalAlignment.Center };
            var captured = enr;
            cb.Click += (_, _) =>
            {
                if (cb.IsChecked == true) _selectedGradeEnrollmentIds.Add(captured.Id);
                else _selectedGradeEnrollmentIds.Remove(captured.Id);
            };
            Grid.SetColumn(cb, 0);
            g.Children.Add(cb);

            var stu = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            stu.Children.Add(new TextBlock { Text = enr.StudentName, FontSize = 12.5, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            stu.Children.Add(new TextBlock { Text = enr.StudentNumber, FontFamily = MonoFont, FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            Grid.SetColumn(stu, 1);
            g.Children.Add(stu);

            var editable = enr.Id > 0 && enr.IsGradesVerified != true && enr.IsGradesFinalized != true;
            var pBox = MakeGradeBox(enr.PrelimGrade, editable);
            var mBox = MakeGradeBox(enr.MidtermGrade, editable);
            var fBox = MakeGradeBox(enr.FinalsGrade, editable);
            if (editable) _gradeInputs[enr.Id] = (pBox, mBox, fBox);

            Grid.SetColumn(pBox, 2);
            Grid.SetColumn(mBox, 3);
            Grid.SetColumn(fBox, 4);
            g.Children.Add(pBox);
            g.Children.Add(mBox);
            g.Children.Add(fBox);

            var avgTb = new TextBlock
            {
                Text = enr.TotalAverage.HasValue ? $"{enr.TotalAverage:0.##}" + (string.IsNullOrWhiteSpace(enr.GradeSymbol) ? "" : $" ({enr.GradeSymbol})") : "—",
                FontFamily = MonoFont,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(avgTb, 5);
            g.Children.Add(avgTb);

            var gov = enr.IsGradesVerified == true
                ? CreatePill("Verified", "KoSuccessSoftBrush", "KoSuccessBrush")
                : enr.IsGradesFinalized == true
                    ? CreatePill("Finalized", "KoInfoSoftBrush", "KoInfoBrush")
                    : enr.HasAnyGrade
                        ? CreatePill("In Progress", "KoWarningSoftBrush", "KoWarningBrush")
                        : CreatePill("Pending", "KoSurfaceSubtleBrush", "TextFillColorSecondaryBrush");
            gov.HorizontalAlignment = HorizontalAlignment.Center;
            Grid.SetColumn(gov, 6);
            g.Children.Add(gov);

            var saveBtn = new Button { Height = 26, Padding = new Thickness(9, 0, 9, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Save", "\uE74E", SemanticIconTone.Emerald, 10.5, 11, spacing: 4), IsEnabled = editable, HorizontalAlignment = HorizontalAlignment.Right };
            saveBtn.Click += async (_, _) =>
            {
                if (!TryParseGrade(pBox.Text, "Prelim", out var pVal)
                    || !TryParseGrade(mBox.Text, "Midterm", out var mVal)
                    || !TryParseGrade(fBox.Text, "Finals", out var fVal))
                {
                    return;
                }

                await ActionModalHelper.RunButtonBusyAsync(saveBtn, "Saving...", async () =>
                {
                    using var progress = _feedback.BeginProgress("Saving Grades", $"Updating grades for {captured.StudentName}...");
                    var r = await _classService.UpdateGradesAsync(captured.Id, _classId, pVal, mVal, fVal);
                    if (r.IsSuccess)
                    {
                        var ok = $"Saved grades for {captured.StudentName}.";
                        progress.CompleteSuccess("Grades Saved", ok);
                        SetLocalFeedback(ok, InfoBarSeverity.Success);
                        await LoadDossierAsync(forceRefresh: true);
                    }
                    else
                    {
                        var err = r.ErrorMessage ?? "Could not save grade.";
                        progress.CompleteError("Grade Save Failed", err);
                        SetLocalFeedback(err, InfoBarSeverity.Error);
                    }
                }, restoreEnabled: editable);
            };
            Grid.SetColumn(saveBtn, 7);
            g.Children.Add(saveBtn);

            row.Child = g;
            GradesRowsPanel.Children.Add(row);
        }
    }

    private static Grid CreateGradesGrid()
    {
        var g = new Grid { ColumnSpacing = 6 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 135 });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
        return g;
    }

    private void AddGradeColText(Grid g, int col, string text, HorizontalAlignment align = HorizontalAlignment.Left)
    {
        var tb = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = align };
        Grid.SetColumn(tb, col);
        g.Children.Add(tb);
    }

    private TextBox MakeGradeBox(double? val, bool enabled) => new()
    {
        Height = 28,
        MinHeight = 28,
        Padding = new Thickness(5, 3, 5, 3),
        FontFamily = MonoFont,
        FontSize = 11.5,
        TextAlignment = TextAlignment.Center,
        IsEnabled = enabled,
        PlaceholderText = "—",
        Text = val.HasValue ? val.Value.ToString("0.##", CultureInfo.InvariantCulture) : string.Empty,
    };

    // ───────────────────────────────────────────────────────────────────────
    // TAB 4: CLASS POSTS
    // ───────────────────────────────────────────────────────────────────────

    private void RenderPostsTab()
    {
        PostsListPanel.Children.Clear();
        if (_bundle is null || _bundle.Posts.Count == 0)
        {
            PostsListPanel.Children.Add(new TextBlock
            {
                Text = "No announcements or coursework posted to this class yet.",
                Margin = new Thickness(0, 16, 0, 16),
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            return;
        }

        foreach (var post in _bundle.Posts)
        {
            var card = new Border
            {
                Padding = new Thickness(13, 10, 13, 10),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
            };
            var g = new Grid { ColumnSpacing = 10 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 4 };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
            top.Children.Add(new TextBlock { Text = post.Title, FontSize = 13.5, FontWeight = FontWeights.SemiBold });
            top.Children.Add(CreatePill(post.TypeName ?? post.Type ?? "Post", "KoInfoSoftBrush", "KoInfoBrush"));
            left.Children.Add(top);

            if (!string.IsNullOrWhiteSpace(post.Content))
            {
                left.Children.Add(new TextBlock { Text = post.Content, FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextWrapping = TextWrapping.Wrap });
            }
            left.Children.Add(new TextBlock { Text = post.CreatedAtFormatted ?? post.CreatedAt ?? "", FontFamily = MonoFont, FontSize = 10.5, Foreground = BrushOf("TextFillColorTertiaryBrush") });
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            var delBtn = new Button { Height = 27, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Delete", "\uE74D", SemanticIconTone.Rose, 10.5, 11, spacing: 4), Foreground = BrushOf("KoDangerBrush"), VerticalAlignment = VerticalAlignment.Top };
            var capturedPost = post;
            delBtn.Click += async (_, _) =>
            {
                if (!await ActionModalHelper.ConfirmAsync(
                    XamlRoot,
                    "Delete Class Post?",
                    $"Permanently delete \"{capturedPost.Title}\" from this class feed?",
                    "Delete Post",
                    isDanger: true))
                {
                    return;
                }

                await ActionModalHelper.RunButtonBusyAsync(delBtn, "Deleting...", async () =>
                {
                    using var progress = _feedback.BeginProgress("Deleting Post", $"Removing \"{capturedPost.Title}\"...");
                    var r = await _classService.DeleteClassPostAsync(capturedPost.Id, _classId);
                    if (r.IsSuccess)
                    {
                        const string ok = "Post deleted.";
                        progress.CompleteSuccess("Post Deleted", ok);
                        SetLocalFeedback(ok, InfoBarSeverity.Success);
                        await LoadDossierAsync(forceRefresh: true);
                    }
                    else
                    {
                        var err = r.ErrorMessage ?? "Could not delete post.";
                        progress.CompleteError("Delete Failed", err);
                        SetLocalFeedback(err, InfoBarSeverity.Error);
                    }
                });
            };
            Grid.SetColumn(delBtn, 1);
            g.Children.Add(delBtn);

            card.Child = g;
            PostsListPanel.Children.Add(card);
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // TAB 5: GRADE ANALYTICS
    // ───────────────────────────────────────────────────────────────────────

    private void RenderAnalyticsTab()
    {
        AnalyticsContentPanel.Children.Clear();
        var stats = _bundle?.GradeStats;
        if (stats is null || stats.TotalStudents == 0)
        {
            AnalyticsContentPanel.Children.Add(new TextBlock
            {
                Text = "No graded students yet. Enter grades in the 'Grades & Verify' tab to see class performance analytics and distribution.",
                FontSize = 12.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        var kpiGrid = new Grid { ColumnSpacing = 10 };
        for (var i = 0; i < 4; i++) kpiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        kpiGrid.Children.Add(MakeStatTile("AVERAGE GRADE", stats.AverageGrade?.ToString("0.00") ?? "—", 0));
        kpiGrid.Children.Add(MakeStatTile("MEDIAN", stats.MedianGrade?.ToString("0.00") ?? "—", 1));
        kpiGrid.Children.Add(MakeStatTile("HIGHEST / LOWEST", $"{stats.HighestGrade:0.##} / {stats.LowestGrade:0.##}", 2));
        kpiGrid.Children.Add(MakeStatTile("PASSING RATE", $"{stats.PassingRate:0.#}%", 3));
        AnalyticsContentPanel.Children.Add(kpiGrid);

        if (stats.GradeDistribution is { Count: > 0 } dist)
        {
            AnalyticsContentPanel.Children.Add(new TextBlock { Text = "GRADE DISTRIBUTION", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextFillColorSecondaryBrush"), Margin = new Thickness(0, 6, 0, 0) });
            var maxCount = Math.Max(1, dist.Values.Max());
            foreach (var kvp in dist)
            {
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });

                var lbl = new TextBlock { Text = kvp.Key, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(lbl, 0);
                row.Children.Add(lbl);

                var bar = new ProgressBar { Maximum = maxCount, Value = kvp.Value, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(bar, 1);
                row.Children.Add(bar);

                var cnt = new TextBlock { Text = kvp.Value.ToString(), FontFamily = MonoFont, FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(cnt, 2);
                row.Children.Add(cnt);

                AnalyticsContentPanel.Children.Add(row);
            }
        }
    }

    private Border MakeStatTile(string label, string value, int col)
    {
        var b = new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Child = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                    new TextBlock { Text = value, FontFamily = MonoFont, FontSize = 17, FontWeight = FontWeights.Bold },
                },
            },
        };
        Grid.SetColumn(b, col);
        return b;
    }

    // ───────────────────────────────────────────────────────────────────────
    // Event Handlers & Dialogs
    // ───────────────────────────────────────────────────────────────────────

    private void DossierTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (!IsLoaded) return;
        UpdateVisibleTabPanel(sender.SelectedItem?.Tag?.ToString() ?? "roster");
    }

    private void UpdateVisibleTabPanel(string tag)
    {
        _activeTab = string.IsNullOrWhiteSpace(tag) ? "roster" : tag;
        RosterTabPanel.Visibility = _activeTab == "roster" ? Visibility.Visible : Visibility.Collapsed;
        ScheduleTabPanel.Visibility = _activeTab == "schedule" ? Visibility.Visible : Visibility.Collapsed;
        GradesTabPanel.Visibility = _activeTab == "grades" ? Visibility.Visible : Visibility.Collapsed;
        PostsTabPanel.Visibility = _activeTab == "posts" ? Visibility.Visible : Visibility.Collapsed;
        AnalyticsTabPanel.Visibility = _activeTab == "analytics" ? Visibility.Visible : Visibility.Collapsed;
        EnsureActiveTabRendered(_activeTab);
    }

    private void RosterSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        _rosterSearchText = sender.Text.Trim();
        RenderRosterTab();
    }

    private void RailEditScheduleBtn_Click(object sender, RoutedEventArgs e) => SelectTabByTag("schedule");

    private void BackToClassesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else App.MainWindowInstance?.NavigateToTag("academics");
    }

    private void AccelRefresh_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        _ = LoadDossierAsync(forceRefresh: true, forceRefreshWorkspace: true);
    }

    private void AccelEscape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (EditClassDrawer.Visibility == Visibility.Visible)
        {
            CloseEditClassDrawer();
            args.Handled = true;
        }
    }

    private void EditClassDetailsBtn_Click(object sender, RoutedEventArgs e) => OpenEditClassDrawer();

    private void CloseEditDrawerBtn_Click(object sender, RoutedEventArgs e) => CloseEditClassDrawer();

    private void EditDrawerBackdrop_Tapped(object sender, TappedRoutedEventArgs e) => CloseEditClassDrawer();

    private void OpenEditClassDrawer()
    {
        if (_bundle is null || _dossierLoad.IsPending) return;

        var d = _bundle.Detail;
        EditDrawerTitleText.Text = $"{d.SubjectCode} — Section {d.Section}";
        var snapshot = ClassDetailsEditorHelper.FromDossierBundle(_bundle);
        DossierDetailsEditor.Bind(snapshot, _bundle.AvailableFaculty ?? [], _bundle.AvailableRooms, _bundle.FormOptions);
        EditDrawerBackdrop.Visibility = Visibility.Visible;
        EditClassDrawer.Visibility = Visibility.Visible;
        DossierDetailsEditor.FocusPrimaryField();
    }

    private void CloseEditClassDrawer()
    {
        EditDrawerBackdrop.Visibility = Visibility.Collapsed;
        EditClassDrawer.Visibility = Visibility.Collapsed;
    }

    private Task<ApiResult<string>> DossierDetailsEditor_SaveRequested(int classId, UpdateClassDetailsRequest request) =>
        _classService.UpdateClassDetailsAsync(classId, request);

    private void DossierDetailsEditor_SavedSuccessfully(string message)
    {
        CloseEditClassDrawer();
        ShowFeedback(message, InfoBarSeverity.Success);
        _ = LoadDossierAsync(forceRefresh: true, forceRefreshWorkspace: true);
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) => await LoadDossierAsync(forceRefresh: true, forceRefreshWorkspace: true);

    private async void OpenWebPortalBtn_Click(object sender, RoutedEventArgs e)
    {
        var url = _classService.GetWebPortalUrl($"/administrators/classes/{_classId}");
        if (!string.IsNullOrWhiteSpace(url))
        {
            await Launcher.LaunchUriAsync(new Uri(url));
        }
    }

    private static bool MatchesRosterFilter(ClassEnrollmentResourceDto enrollment, string status, string query) =>
        (status == "all" || string.Equals(enrollment.NormalizedStatus, status, StringComparison.OrdinalIgnoreCase))
        && (string.IsNullOrEmpty(query)
            || enrollment.StudentName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || enrollment.StudentNumber.Contains(query, StringComparison.OrdinalIgnoreCase));

    private async void ExportRosterExcelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exportingRosterExcel || _bundle is not { } bundle || XamlRoot is not { } root) return;

        var accountId = _session.User?.Id;
        var schoolId = _session.Context?.CurrentSchoolId;
        var serverId = _session.ActiveServer?.Id;
        var classId = _classId;
        var filter = _rosterStatusFilter;
        var query = _rosterSearchText.Trim();
        bool CanContinue() => IsLoaded && ReferenceEquals(XamlRoot, root) && _session.IsAuthenticated
            && App.MainWindowInstance?.IsWorkstationLocked != true && _classId == classId
            && string.Equals(_session.ActiveServer?.Id, serverId, StringComparison.Ordinal)
            && _session.User?.Id == accountId
            && _session.Context?.CurrentSchoolId == schoolId;

        if (!CanContinue()) return;
        _exportingRosterExcel = true;
        ExportRosterExcelButton.IsEnabled = false;
        try
        {
            // The detail endpoint has a capped preview roster; never use it for a workbook.
            var result = await _classService.GetClassEnrollmentsAsync(classId, forceRefresh: true, requireCompleteRoster: true);
            if (!CanContinue()) return;
            if (!result.IsSuccess || result.Data is null)
            {
                var detailError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "Could not load the complete class roster. No Excel file was saved."
                    : $"Could not load the complete class roster: {result.ErrorMessage}";
                ShowFeedback(detailError, InfoBarSeverity.Error);
                return;
            }

            var rows = result.Data.Where(row => MatchesRosterFilter(row, filter, query)).ToList();
            if (rows.Count == 0)
            {
                ShowFeedback("No students match the current roster filters.", InfoBarSeverity.Informational);
                return;
            }

            var options = new FlowWrapPanel { HorizontalSpacing = 14, VerticalSpacing = 3 };
            var checks = ClassRosterExcel.Columns.Select(column =>
                (Column: column, Box: new CheckBox { Content = column.Label, IsChecked = column.IncludeByDefault, MinWidth = 138 })).ToArray();
            var content = new StackPanel { Spacing = 12 };
            content.Children.Add(new TextBlock
            {
                Text = $"Export {rows.Count} roster row(s) matching the current status and search filters. Choose the columns to include.",
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(options);
            var dialog = new ContentDialog
            {
                Title = "Export roster to Excel",
                XamlRoot = root,
                Content = content,
                PrimaryButtonText = "Choose save location",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
            };
            void UpdateSelection(object sender, RoutedEventArgs args) =>
                dialog.IsPrimaryButtonEnabled = checks.Any(choice => choice.Box.IsChecked == true);
            foreach (var (_, box) in checks)
            {
                options.Children.Add(box);
                box.Checked += UpdateSelection;
                box.Unchecked += UpdateSelection;
            }

            if (await dialog.ShowAsync() != ContentDialogResult.Primary || !CanContinue()) return;
            var selected = checks.Where(choice => choice.Box.IsChecked == true).Select(choice => choice.Column.Key);
            using var workbook = new MemoryStream();
            ClassRosterExcel.Write(workbook, selected, rows);

            var invalid = Path.GetInvalidFileNameChars();
            var fileName = string.Concat($"Roster_{bundle.Detail.SubjectCode}_{bundle.Detail.Section}"
                .Select(ch => char.IsWhiteSpace(ch) || invalid.Contains(ch) ? '_' : ch));
            var savedPath = await DesktopFilePickerService.SaveBytesWithPickerAsync(
                workbook.ToArray(),
                $"{fileName.TrimEnd('.')}.xlsx",
                xamlRoot: root,
                ownerWindow: App.MainWindowInstance,
                fileTypeLabel: "Excel Workbook",
                extension: ".xlsx");
            if (string.IsNullOrWhiteSpace(savedPath) || !CanContinue()) return;

            var savedName = Path.GetFileName(savedPath);
            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                category: "download",
                title: $"Exported {bundle.Detail.SubjectCode} {bundle.Detail.Section} Roster (Excel)",
                subtitle: savedName,
                filePath: savedPath,
                routeTag: "classes");
            SetLocalFeedback($"Exported {rows.Count} roster row(s) to {savedName}.", InfoBarSeverity.Success);
            _feedback.ShowSuccess("Roster Exported", $"Saved {savedName}.", "Show in Folder",
                () => ActionModalHelper.OpenFolderAndSelectFile(savedPath));
        }
        catch (Exception ex)
        {
            if (CanContinue())
                ShowFeedback($"Could not save the roster workbook: {ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            _exportingRosterExcel = false;
            ExportRosterExcelButton.IsEnabled = _bundle?.Enrollments.Any(
                row => MatchesRosterFilter(row, _rosterStatusFilter, _rosterSearchText.Trim())) == true;
        }
    }

    private async void ExportCsvBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_bundle is null) return;
        try
        {
            var csv = ClassManagementService.ExportRosterToCsv(_bundle.Detail, _bundle.Enrollments);
            var rawName = $"roster_{_bundle.Detail.SubjectCode}_{_bundle.Detail.Section}".Replace(" ", "_");
            var safe = string.Concat(rawName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            var savedPath = await DesktopFilePickerService.SaveTextWithPickerAsync(
                csv,
                $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
                xamlRoot: XamlRoot,
                ownerWindow: App.MainWindowInstance,
                fileTypeLabel: "CSV (Comma delimited)",
                extension: ".csv");
            if (string.IsNullOrWhiteSpace(savedPath)) return;

            var savedName = Path.GetFileName(savedPath);
            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                category: "download",
                title: $"Exported {_bundle.Detail.SubjectCode} {_bundle.Detail.Section} Roster (CSV)",
                subtitle: savedName,
                filePath: savedPath,
                routeTag: "classes");
            SetLocalFeedback($"Exported {_bundle.Enrollments.Count} row(s) to {savedPath}", InfoBarSeverity.Success);
            _feedback.ShowSuccess("Roster Exported", $"Saved {_bundle.Enrollments.Count} row(s) to {savedName}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(savedPath));
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not export roster CSV: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private async void PublishGradesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_dossierLoad.IsPending || _bundle is not { } bundle) return;
        var classId = _classId;
        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            "Publish Class Grades?",
            $"Release finalized grades for {bundle.Detail.SubjectCode} ({bundle.Detail.Section}) to student portals?",
            "Publish Grades",
            consequenceNote: "Enrolled students will immediately see their published grades."))
        {
            return;
        }

        if (!IsLoaded || !ReferenceEquals(Frame?.Content, this) || _dossierLoad.IsPending || _classId != classId
            || !ReferenceEquals(_bundle, bundle)) return;

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Publishing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Publishing Grades", "Releasing grades to student portals...");
            var r = await _classService.PublishClassGradesAsync(classId);
            if (r.IsSuccess)
            {
                var ok = r.Data ?? "Grades published.";
                progress.CompleteSuccess("Grades Published", ok);
                SetLocalFeedback(ok, InfoBarSeverity.Success);
                await LoadDossierAsync(forceRefresh: true);
            }
            else
            {
                var err = r.ErrorMessage ?? "Publish failed.";
                progress.CompleteError("Publish Failed", err);
                SetLocalFeedback(err, InfoBarSeverity.Error);
            }
        });
    }

    private void GradesSelectAllCheckBox_Click(object sender, RoutedEventArgs e)
    {
        _selectedGradeEnrollmentIds.Clear();
        if (GradesSelectAllCheckBox.IsChecked == true && _bundle is not null)
        {
            foreach (var row in _bundle.Enrollments.Where(x => x.IsActive && x.Id > 0))
            {
                _selectedGradeEnrollmentIds.Add(row.Id);
            }
        }
        RenderGradesTab();
    }

    private async void SaveAllGradesBtn_Click(object sender, RoutedEventArgs e)
    {
        await SaveCurrentGradeInputsAsync(sender as Button);
    }

    private async Task SaveCurrentGradeInputsAsync(Button? busyButton)
    {
        if (_gradeInputs.Count == 0)
        {
            ShowFeedback("No editable grade rows are currently unlocked to save.", InfoBarSeverity.Informational);
            return;
        }

        var rows = new List<BulkGradeRowRequest>();
        foreach (var kvp in _gradeInputs)
        {
            if (!TryParseGrade(kvp.Value.Prelim.Text, "Prelim", out var pVal)
                || !TryParseGrade(kvp.Value.Midterm.Text, "Midterm", out var mVal)
                || !TryParseGrade(kvp.Value.Finals.Text, "Finals", out var fVal))
            {
                return;
            }
            rows.Add(new BulkGradeRowRequest(kvp.Key, pVal, mVal, fVal));
        }

        await ActionModalHelper.RunButtonBusyAsync(busyButton, "Saving...", async () =>
        {
            using var progress = _feedback.BeginProgress("Saving Grades", $"Saving grades for {rows.Count} student(s)...");
            var r = await _classService.BulkUpdateGradesAsync(_classId, rows);
            if (r.IsSuccess)
            {
                var ok = r.Data ?? $"Saved grades for {rows.Count} student(s).";
                progress.CompleteSuccess("Grades Saved", ok);
                SetLocalFeedback(ok, InfoBarSeverity.Success);
                await LoadDossierAsync(forceRefresh: true);
            }
            else
            {
                var err = r.ErrorMessage ?? "Bulk save failed.";
                progress.CompleteError("Bulk Save Failed", err);
                SetLocalFeedback(err, InfoBarSeverity.Error);
            }
        });
    }

    private async void PasteExcelGradesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_bundle is null || XamlRoot is null)
        {
            return;
        }

        var active = _bundle.Enrollments.Where(x => x.IsActive).ToList();
        if (active.Count == 0)
        {
            ShowFeedback("No active students in this class to paste grades for.", InfoBarSeverity.Informational);
            return;
        }

        var roster = new List<GradePasteRosterEntry>(active.Count);
        foreach (var enr in active)
        {
            var isEditable = _gradeInputs.TryGetValue(enr.Id, out var boxes);
            double? curP = isEditable ? ParseDouble(boxes.Prelim.Text) : enr.PrelimGrade;
            double? curM = isEditable ? ParseDouble(boxes.Midterm.Text) : enr.MidtermGrade;
            double? curF = isEditable ? ParseDouble(boxes.Finals.Text) : enr.FinalsGrade;
            roster.Add(new GradePasteRosterEntry(
                enr.Id,
                enr.StudentNumber,
                enr.StudentName,
                isEditable,
                curP,
                curM,
                curF));
        }

        // Auto-read clipboard text if available so faculty can Ctrl+C in Excel and click Paste Excel in 1 click
        var initialText = string.Empty;
        try
        {
            var clip = Windows.ApplicationModel.DataTransfer.Clipboard.GetContent();
            if (clip.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
            {
                var text = await clip.GetTextAsync();
                if (!string.IsNullOrWhiteSpace(text) && (text.Contains('\t') || text.Contains('\n') || text.Contains(',')))
                {
                    initialText = text;
                }
            }
        }
        catch
        {
            // Clipboard unavailable; user can paste manually into the box
        }

        var hintText = new TextBlock
        {
            Text = "Paste rows copied directly from Excel or Google Sheets. Supports Student ID + Prelim/Midterm/Finals (keyed) or 3 grade columns in roster order (positional). Blank cells keep existing grades.",
            FontSize = 11.5,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
        };

        var pasteBox = new TextBox
        {
            Header = "Spreadsheet Data (Tab or CSV)",
            AcceptsReturn = true,
            Height = 165,
            FontFamily = MonoFont,
            FontSize = 11.5,
            TextWrapping = TextWrapping.NoWrap,
            PlaceholderText = "2026-0001\t88.5\t90\t92\n2026-0002\t84\t86.5\t89",
            Text = initialText,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(pasteBox, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(pasteBox, ScrollBarVisibility.Auto);

        var summaryBar = new InfoBar
        {
            IsClosable = false,
            IsOpen = false,
        };

        var previewPanel = new StackPanel { Spacing = 3 };
        var previewScroll = new ScrollViewer
        {
            MaxHeight = 150,
            Content = previewPanel,
            Visibility = Visibility.Collapsed,
        };

        GradePasteResult latestResult = new("empty", false, Array.Empty<GradePasteMatch>(), Array.Empty<GradePasteIssue>());

        var dialog = new ContentDialog
        {
            Title = "Paste Grades from Excel",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            PrimaryButtonText = "Apply & Save All",
            SecondaryButtonText = "Apply to Grid",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            IsSecondaryButtonEnabled = false,
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 520,
                Children = { hintText, pasteBox, summaryBar, previewScroll },
            },
        };

        void RefreshPreview()
        {
            latestResult = GradePasteParser.Parse(pasteBox.Text, roster);
            previewPanel.Children.Clear();

            var canApply = latestResult.MatchedCount > 0;
            dialog.IsPrimaryButtonEnabled = canApply;
            dialog.IsSecondaryButtonEnabled = canApply;

            if (string.IsNullOrWhiteSpace(pasteBox.Text))
            {
                summaryBar.IsOpen = false;
                previewScroll.Visibility = Visibility.Collapsed;
                return;
            }

            var modeLabel = latestResult.DetectedMode == "keyed" ? "Keyed by Student ID/Name" : "Positional (Roster Order)";
            var parts = new List<string> { $"{latestResult.MatchedCount} matched ({modeLabel})" };
            if (latestResult.SkippedHeaderRow) parts.Add("header skipped");
            if (latestResult.LockedSkipCount > 0) parts.Add($"{latestResult.LockedSkipCount} locked skipped");
            if (latestResult.ErrorCount > 0) parts.Add($"{latestResult.ErrorCount} issue(s)");

            summaryBar.Message = string.Join(" · ", parts);
            summaryBar.Severity = latestResult.MatchedCount == 0
                ? InfoBarSeverity.Warning
                : latestResult.ErrorCount > 0 || latestResult.LockedSkipCount > 0
                    ? InfoBarSeverity.Informational
                    : InfoBarSeverity.Success;
            summaryBar.IsOpen = true;

            foreach (var match in latestResult.Matches.Take(8))
            {
                var pText = match.Prelim.HasValue ? match.Prelim.Value.ToString("0.##", CultureInfo.InvariantCulture) : "—";
                var mText = match.Midterm.HasValue ? match.Midterm.Value.ToString("0.##", CultureInfo.InvariantCulture) : "—";
                var fText = match.Finals.HasValue ? match.Finals.Value.ToString("0.##", CultureInfo.InvariantCulture) : "—";
                previewPanel.Children.Add(new TextBlock
                {
                    Text = $"✓ {match.StudentNumber} · {match.StudentName}  →  P: {pText} | M: {mText} | F: {fText}",
                    FontFamily = MonoFont,
                    FontSize = 11,
                    Foreground = BrushOf("KoSuccessBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            if (latestResult.Matches.Count > 8)
            {
                previewPanel.Children.Add(new TextBlock
                {
                    Text = $"… and {latestResult.Matches.Count - 8} more matched student(s).",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                });
            }

            foreach (var issue in latestResult.Issues.Take(6))
            {
                previewPanel.Children.Add(new TextBlock
                {
                    Text = $"Line {issue.LineNumber}: {issue.Reason}",
                    FontSize = 11,
                    Foreground = BrushOf(issue.IsLockedSkip ? "KoWarningBrush" : "KoDangerBrush"),
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            previewScroll.Visibility = previewPanel.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        pasteBox.TextChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        var choice = await dialog.ShowAsync();
        if (choice is not (ContentDialogResult.Primary or ContentDialogResult.Secondary) || latestResult.MatchedCount == 0)
        {
            return;
        }

        var applied = 0;
        foreach (var match in latestResult.Matches)
        {
            if (!_gradeInputs.TryGetValue(match.EnrollmentId, out var boxes))
            {
                continue;
            }

            if (match.HasPrelimUpdate)
            {
                boxes.Prelim.Text = match.Prelim?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty;
            }
            if (match.HasMidtermUpdate)
            {
                boxes.Midterm.Text = match.Midterm?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty;
            }
            if (match.HasFinalsUpdate)
            {
                boxes.Finals.Text = match.Finals?.ToString("0.##", CultureInfo.InvariantCulture) ?? string.Empty;
            }
            applied++;
        }

        if (choice == ContentDialogResult.Primary)
        {
            await SaveCurrentGradeInputsAsync(SaveAllGradesBtn);
        }
        else
        {
            var note = latestResult.Issues.Count > 0
                ? $"Applied Excel grades to {applied} student(s) ({latestResult.Issues.Count} skipped). Review and click Save Changes."
                : $"Applied Excel grades to {applied} student(s). Review and click Save Changes.";
            ShowFeedback(note, InfoBarSeverity.Success);
        }
    }

    private async void FinalizeSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        var target = ClassDossierLoad.CaptureGradeBatch(_classId, _selectedGradeEnrollmentIds);
        if (!IsShowingClass(target.ClassId)) return;
        if (target.EnrollmentIds.Count == 0)
        {
            ShowFeedback("Select at least one student row first.", InfoBarSeverity.Warning);
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Finalizing...", async () =>
        {
            var ids = target.EnrollmentIds;
            using var progress = _feedback.BeginProgress("Finalizing Grades", $"Finalizing 0 of {ids.Count} record(s)...");
            int ok = 0;
            var failDetails = new List<string>();
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                progress.Update($"Finalizing {i + 1} of {ids.Count}...");
                var r = await _classService.FinalizeGradesAsync(id, target.ClassId);
                if (r.IsSuccess) ok++;
                else failDetails.Add($"Enrollment #{id}: {r.ErrorMessage ?? "Could not finalize"}");
            }

            if (failDetails.Count == 0)
            {
                var msg = $"Finalized {ok} grade record(s).";
                progress.CompleteSuccess("Grades Finalized", msg);
                if (IsShowingClass(target.ClassId)) SetLocalFeedback(msg, InfoBarSeverity.Success);
            }
            else if (ok > 0)
            {
                var msg = $"Finalized {ok} record(s); {failDetails.Count} skipped.";
                progress.CompleteWarning("Partial Finalization", msg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Grade Finalization Results", msg, failDetails, isWarning: true));
                if (IsShowingClass(target.ClassId)) SetLocalFeedback(msg, InfoBarSeverity.Warning);
            }
            else
            {
                var msg = failDetails.FirstOrDefault() ?? "Could not finalize selected grades.";
                progress.CompleteError("Finalize Failed", msg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Grade Finalization Errors", "None of the selected grades could be finalized.", failDetails, isError: true));
                if (IsShowingClass(target.ClassId)) SetLocalFeedback(msg, InfoBarSeverity.Error);
            }

            if (ok > 0 && IsShowingClass(target.ClassId))
            {
                GradesSelectAllCheckBox.IsChecked = false;
                await LoadDossierAsync(forceRefresh: true);
            }
        });
    }

    private async void VerifySelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        var target = ClassDossierLoad.CaptureGradeBatch(_classId, _selectedGradeEnrollmentIds);
        if (!IsShowingClass(target.ClassId)) return;
        if (target.EnrollmentIds.Count == 0)
        {
            ShowFeedback("Select at least one finalized student row first.", InfoBarSeverity.Warning);
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Verifying...", async () =>
        {
            var notes = VerificationNotesBox.Text.Trim();
            var ids = target.EnrollmentIds;
            using var progress = _feedback.BeginProgress("Verifying Grades", $"Verifying 0 of {ids.Count} record(s)...");
            int ok = 0;
            var failDetails = new List<string>();
            for (var i = 0; i < ids.Count; i++)
            {
                var id = ids[i];
                progress.Update($"Verifying {i + 1} of {ids.Count}...");
                var r = await _classService.VerifyGradesAsync(id, target.ClassId, notes);
                if (r.IsSuccess) ok++;
                else failDetails.Add($"Enrollment #{id}: {r.ErrorMessage ?? "Could not verify"}");
            }

            if (failDetails.Count == 0)
            {
                var msg = $"Verified {ok} grade record(s).";
                progress.CompleteSuccess("Grades Verified", msg);
                if (IsShowingClass(target.ClassId)) SetLocalFeedback(msg, InfoBarSeverity.Success);
            }
            else if (ok > 0)
            {
                var msg = $"Verified {ok} record(s); {failDetails.Count} skipped.";
                progress.CompleteWarning("Partial Verification", msg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Grade Verification Results", msg, failDetails, isWarning: true));
                if (IsShowingClass(target.ClassId)) SetLocalFeedback(msg, InfoBarSeverity.Warning);
            }
            else
            {
                var msg = failDetails.FirstOrDefault() ?? "Could not verify selected grades.";
                progress.CompleteError("Verification Failed", msg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Grade Verification Errors", "None of the selected grades could be verified.", failDetails, isError: true));
                if (IsShowingClass(target.ClassId)) SetLocalFeedback(msg, InfoBarSeverity.Error);
            }

            if (ok > 0 && IsShowingClass(target.ClassId))
            {
                GradesSelectAllCheckBox.IsChecked = false;
                await LoadDossierAsync(forceRefresh: true);
            }
        });
    }

    private async void AddScheduleSlotBtn_Click(object sender, RoutedEventArgs e) =>
        await OpenScheduleSlotEditorAsync();

    private async Task OpenScheduleSlotEditorAsync(
        int? scheduleId = null,
        CampusScheduleSlotDto? slot = null,
        int? targetClassId = null,
        string? targetClassLabel = null,
        string? preselectedRoomId = null)
    {
        var currentDossierClassId = _classId;
        var effectiveClassId = targetClassId ?? currentDossierClassId;
        if (_isDialogOpen || XamlRoot is null || _bundle is not { } bundle || !IsShowingClass(currentDossierClassId)) return;

        var editing = scheduleId.HasValue;
        var editingOtherClass = editing && effectiveClassId != currentDossierClassId;
        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var dayCombo = new ComboBox { Header = "Day", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var d in new[] { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" })
        {
            dayCombo.Items.Add(new ComboBoxItem { Content = d, Tag = d });
        }
        dayCombo.SelectedItem = dayCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag as string, ScheduleConflictEngine.NormalizeDay(slot?.Day), StringComparison.OrdinalIgnoreCase));
        if (!editing) dayCombo.SelectedIndex = 0;

        var deliveryCombo = new ComboBox { Header = "Delivery Mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Face to Face", Tag = "face_to_face" });
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Online Synchronous", Tag = "online_synchronous" });
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Online Asynchronous", Tag = "online_asynchronous" });
        var currentMode = slot?.DeliveryModeRaw switch { "online" => "online_synchronous", null => "face_to_face", var mode => mode };
        deliveryCombo.SelectedItem = deliveryCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, currentMode));

        var roomCombo = new ComboBox { Header = "Room", HorizontalAlignment = HorizontalAlignment.Stretch };
        roomCombo.Items.Add(new ComboBoxItem { Content = "Unassigned / Online", Tag = "" });
        foreach (var rm in bundle.AvailableRooms)
        {
            roomCombo.Items.Add(new ComboBoxItem { Content = rm.DisplayLabel, Tag = rm.Id });
        }
        if (editing)
        {
            var roomId = slot?.RoomId ?? "";
            var roomItem = roomCombo.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, roomId));
            if (roomItem is null)
            {
                roomItem = new ComboBoxItem { Content = slot?.RoomName ?? "Current room", Tag = roomId };
                roomCombo.Items.Add(roomItem);
            }
            roomCombo.SelectedItem = roomItem;
        }
        else if (!string.IsNullOrWhiteSpace(preselectedRoomId))
        {
            var preselected = roomCombo.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag as string, preselectedRoomId, StringComparison.OrdinalIgnoreCase));
            roomCombo.SelectedItem = preselected ?? (roomCombo.Items.Count > 1 ? roomCombo.Items[1] : roomCombo.Items[0]);
        }
        else
        {
            roomCombo.SelectedIndex = roomCombo.Items.Count > 1 ? 1 : 0;
        }

        void SyncRoomAvailability() => roomCombo.IsEnabled = !((deliveryCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "").StartsWith("online", StringComparison.Ordinal);
        deliveryCombo.SelectionChanged += (_, _) => SyncRoomAvailability();
        SyncRoomAvailability();

        var startBox = new TextBox { Header = "Start (HH:mm) *", Text = slot?.StartTime24 ?? "09:00" };
        var endBox = new TextBox { Header = "End (HH:mm) *", Text = slot?.EndTime24 ?? "10:30" };
        var forceCheck = new CheckBox { Content = "Force save even if conflict detected", Visibility = editing ? Visibility.Collapsed : Visibility.Visible };

        var dialogTitle = editingOtherClass && !string.IsNullOrWhiteSpace(targetClassLabel)
            ? $"Edit Slot — {targetClassLabel}"
            : (editing ? "Edit Weekly Schedule Slot" : "Add Weekly Schedule Slot");

        var dlg = new ContentDialog
        {
            Title = dialogTitle,
            Content = new StackPanel { Spacing = 10, MinWidth = 400, Children = { errBar, dayCombo, startBox, endBox, deliveryCombo, roomCombo, forceCheck } },
            PrimaryButtonText = editing ? "Save Changes" : "Add Slot",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        var saved = false;
        dlg.PrimaryButtonClick += async (_, args) =>
        {
            if (!IsShowingClass(currentDossierClassId)) { args.Cancel = true; return; }
            errBar.IsOpen = false;
            var startMin = ScheduleConflictEngine.ParseTimeToMinutes(startBox.Text.Trim());
            var endMin = ScheduleConflictEngine.ParseTimeToMinutes(endBox.Text.Trim());
            if (startMin < 0 || endMin <= startMin)
            {
                args.Cancel = true;
                errBar.Message = "Enter valid 24-hour Start and End times (HH:mm) where End is after Start.";
                errBar.IsOpen = true;
                return;
            }

            if ((dayCombo.SelectedItem as ComboBoxItem)?.Tag is not string day
                || (deliveryCombo.SelectedItem as ComboBoxItem)?.Tag is not string delivery)
            {
                args.Cancel = true;
                errBar.Message = "Choose a day and delivery mode.";
                errBar.IsOpen = true;
                return;
            }

            var deferral = args.GetDeferral();
            dlg.IsPrimaryButtonEnabled = false;
            try
            {
                var rTag = (roomCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                int? rid = (!delivery.Contains("online") && int.TryParse(rTag, out var parsed) && parsed > 0) ? parsed : null;
                var startIso = $"{startMin / 60:00}:{startMin % 60:00}";
                var endIso = $"{endMin / 60:00}:{endMin % 60:00}";

                var r = scheduleId is int id
                    ? await _classService.UpdateScheduleSlotAsync(id, effectiveClassId, new UpdateClassScheduleRequest(day, startIso, endIso, rid, delivery, slot?.Status))
                    : await _classService.AddScheduleSlotAsync(new StoreClassScheduleRequest(effectiveClassId, day, startIso, endIso, rid, delivery, "published", forceCheck.IsChecked == true));
                if (!r.IsSuccess)
                {
                    args.Cancel = true;
                    errBar.Message = r.ErrorMessage ?? "Could not save schedule slot.";
                    errBar.IsOpen = true;
                    return;
                }
                saved = true;
            }
            finally
            {
                dlg.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        _isDialogOpen = true;
        ContentDialogResult dlgResult;
        try
        {
            dlgResult = await dlg.ShowAsync();
        }
        finally
        {
            _isDialogOpen = false;
        }

        if (dlgResult == ContentDialogResult.Primary && saved)
        {
            var msg = editingOtherClass && !string.IsNullOrWhiteSpace(targetClassLabel)
                ? $"Updated schedule slot for {targetClassLabel}."
                : (editing ? "Schedule slot updated." : "Added weekly schedule slot.");
            ShowFeedback(msg, InfoBarSeverity.Success);
            await LoadDossierAsync(forceRefresh: true, forceRefreshWorkspace: true);
        }
    }

    private async void NewPostBtn_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;

        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var titleBox = new TextBox { Header = "Post Title *", PlaceholderText = "e.g., Midterm Review Schedule" };
        var typeCombo = new ComboBox { Header = "Type", HorizontalAlignment = HorizontalAlignment.Stretch };
        typeCombo.Items.Add(new ComboBoxItem { Content = "Announcement", IsSelected = true, Tag = "announcement" });
        typeCombo.Items.Add(new ComboBoxItem { Content = "Assignment", Tag = "assignment" });
        typeCombo.Items.Add(new ComboBoxItem { Content = "Activity", Tag = "activity" });
        typeCombo.Items.Add(new ComboBoxItem { Content = "Quiz", Tag = "quiz" });
        var contentBox = new TextBox { Header = "Content", AcceptsReturn = true, Height = 100, TextWrapping = TextWrapping.Wrap, PlaceholderText = "Write instructions or notice for enrolled students..." };

        var dlg = new ContentDialog
        {
            Title = "New Class Post",
            Content = new StackPanel { Spacing = 10, MinWidth = 420, Children = { errBar, titleBox, typeCombo, contentBox } },
            PrimaryButtonText = "Publish Post",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        var published = false;
        dlg.PrimaryButtonClick += async (_, args) =>
        {
            errBar.IsOpen = false;
            if (string.IsNullOrWhiteSpace(titleBox.Text))
            {
                args.Cancel = true;
                errBar.Message = "Enter a post title before publishing.";
                errBar.IsOpen = true;
                titleBox.Focus(FocusState.Programmatic);
                return;
            }

            var deferral = args.GetDeferral();
            dlg.IsPrimaryButtonEnabled = false;
            try
            {
                var type = (typeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "announcement";
                var r = await _classService.CreateClassPostAsync(_classId, titleBox.Text.Trim(), contentBox.Text, type);
                if (!r.IsSuccess)
                {
                    args.Cancel = true;
                    errBar.Message = r.ErrorMessage ?? "Could not publish post.";
                    errBar.IsOpen = true;
                    return;
                }
                published = true;
            }
            finally
            {
                dlg.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && published)
        {
            ShowFeedback("Class post published.", InfoBarSeverity.Success);
            await LoadDossierAsync(forceRefresh: true);
        }
    }

    private void OpenStudentTab(string studentId, string studentName)
    {
        App.MainWindowInstance?.OpenPageInTab(
            "students",
            typeof(StudentDetailPage),
            new StudentDetailNavArgs(studentId, [studentId]),
            studentName,
            "\uE77B");
    }

    private void SetLocalFeedback(string message, InfoBarSeverity severity)
    {
        DossierInfoBar.Message = message;
        DossierInfoBar.Severity = severity;
        DossierInfoBar.IsOpen = true;
    }

    private void ShowFeedback(string message, InfoBarSeverity severity)
    {
        SetLocalFeedback(message, severity);
        _feedback.Show(severity, message);
    }

    private bool TryParseGrade(string? raw, string label, out double? val)
    {
        val = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed)
            && !double.IsInfinity(parsed)
            && parsed >= 0
            && parsed <= 100)
        {
            val = parsed;
            return true;
        }
        ShowFeedback($"{label} grade '{raw.Trim()}' is not a valid number (0–100).", InfoBarSeverity.Warning);
        return false;
    }

    private Border CreatePill(string text, string bgKey, string fgKey) => new()
    {
        Padding = new Thickness(7, 1, 7, 2),
        CornerRadius = new CornerRadius(4),
        Background = BrushOf(bgKey),
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Left,
        Child = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(fgKey) },
    };

    private static double? ParseDouble(string? s) =>
        double.TryParse((s ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

#if DEBUG
    internal void ScrollToTimetableForPreview()
    {
        SelectTabByTag("schedule");
        DossierBody.UpdateLayout();
        if (DossierBody.Content is UIElement bodyContent)
        {
            var pt = TimetableCardBorder.TransformToVisual(bodyContent).TransformPoint(new Windows.Foundation.Point(0, 0));
            DossierBody.ChangeView(null, Math.Max(0, pt.Y - 8), null, disableAnimation: true);
        }
        else
        {
            DossierBody.ChangeView(null, DossierBody.ScrollableHeight, null, disableAnimation: true);
        }
    }

    internal bool SelectRoomTabByIndexForPreview(int index)
    {
        if (index < 0 || index >= _roomTimetableTabs.Count) return false;
        _selectedRoomTabKey = _roomTimetableTabs[index].Key;
        if (index < TimetableRoomTabs.Items.Count)
        {
            _suppressRoomTabChange = true;
            try
            {
                TimetableRoomTabs.SelectedItem = TimetableRoomTabs.Items[index];
            }
            finally
            {
                _suppressRoomTabChange = false;
            }
        }
        RenderActiveRoomTimetable();
        ScrollToTimetableForPreview();
        return true;
    }

    internal bool OpenFirstMutedBlockQuickActionsForPreview() =>
        DossierTimetableControl.TriggerFirstMutedBlockClickForPreview();

    internal void OpenEditDrawerForPreview() => OpenEditClassDrawer();

    internal void CloseEditDrawerForPreview() => CloseEditClassDrawer();

    internal void ShowExpandedScheduleAuditForPreview()
    {
        CloseEditClassDrawer();
        SelectTabByTag("schedule");
        ScheduleAuditExpander.IsExpanded = true;
        DossierBody.UpdateLayout();
        DossierBody.ChangeView(null, DossierBody.ScrollableHeight, null, disableAnimation: true);
    }
#endif
}
