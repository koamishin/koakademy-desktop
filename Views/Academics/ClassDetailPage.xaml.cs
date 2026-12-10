using System.Globalization;
using System.IO;
using System.Text;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Students;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;

namespace KoAkademyDesktop.Views.Academics;

public sealed partial class ClassDetailPage : Page
{
    private readonly ClassManagementService _classService;
    private readonly AppSessionContext _session;

    private int _classId;
    private string _initialTab = "roster";
    private ClassDossierBundle? _bundle;

    private string _rosterStatusFilter = "all";
    private string _rosterSearchText = string.Empty;
    private readonly HashSet<int> _selectedGradeEnrollmentIds = [];
    private readonly Dictionary<int, (TextBox Prelim, TextBox Midterm, TextBox Finals)> _gradeInputs = [];

    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");

    public ClassDetailPage()
    {
        InitializeComponent();
        _classService = App.Services.GetRequiredService<ClassManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();

        Loaded += ClassDetailPage_Loaded;
        ActualThemeChanged += (_, _) => RenderAll();
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is ClassDetailNavArgs args)
        {
            int.TryParse(args.ClassId, out _classId);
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

    private async Task LoadDossierAsync(bool forceRefresh)
    {
        if (_classId <= 0) return;

        TopProgressBar.Visibility = Visibility.Visible;
        var res = await _classService.GetClassDossierAsync(_classId, forceRefresh);
        TopProgressBar.Visibility = Visibility.Collapsed;

        if (!res.IsSuccess || res.Data is null)
        {
            ShowFeedback(res.ErrorMessage ?? "Could not load class dossier.", InfoBarSeverity.Error);
            return;
        }

        _bundle = res.Data;
        _selectedGradeEnrollmentIds.Clear();
        RenderAll();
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
        ClassSubtitleText.Text = $"{d.SubjectTitle} · {term}";
        HeaderFacultyText.Text = string.IsNullOrWhiteSpace(d.FacultyName) ? "Unassigned" : d.FacultyName;
        HeaderCapacityText.Text = $"{activeCount} / {(cap > 0 ? cap.ToString() : "∞")}";

        OpenWebPortalBtn.Visibility = _classService.GetWebPortalUrl($"/administrators/classes/{d.Id}") is not null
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
                    _classId = capturedSib.NumericId;
                    await LoadDossierAsync(forceRefresh: false);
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

        HealthSchedHoursText.Text = $"{_bundle.ScheduledHours:0.#}h / wk";
        HealthSchedSubText.Text = $"{(string.IsNullOrWhiteSpace(d.RoomName) ? "Room TBA" : d.RoomName)}" +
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
        TabGrades.Text = $"Grades & Verify ({verified}/{activeEnrollments.Count})";
        TabPosts.Text = _bundle.Posts.Count > 0 ? $"Class Posts ({_bundle.Posts.Count})" : "Class Posts";

        // Right Operational Rail
        RailFacultyNameText.Text = string.IsNullOrWhiteSpace(d.FacultyName) ? "Unassigned" : d.FacultyName;
        RailFacultyEmailText.Text = string.IsNullOrWhiteSpace(d.FacultyEmail) ? "No email on file" : d.FacultyEmail;
        RailRoomNameText.Text = string.IsNullOrWhiteSpace(d.RoomName) ? "Room TBA" : d.RoomName;
        RailBuildingText.Text = string.IsNullOrWhiteSpace(d.Building) ? (d.DeliveryMode ?? "Main Campus") : d.Building;

        RenderRailSchedules();
        RenderRosterTab();
        RenderScheduleTab();
        RenderGradesTab();
        RenderPostsTab();
        RenderAnalyticsTab();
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
                Padding = new Thickness(9, 0, 9, 0),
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
        var filtered = _bundle.Enrollments.Where(e =>
            (_rosterStatusFilter == "all" || string.Equals(e.NormalizedStatus, _rosterStatusFilter, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(q)
                || e.StudentName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || e.StudentNumber.Contains(q, StringComparison.OrdinalIgnoreCase))).ToList();

        if (filtered.Count == 0)
        {
            RosterRowsPanel.Children.Add(new TextBlock
            {
                Text = _bundle.Enrollments.Count == 0
                    ? "No students enrolled in this class yet. Click 'Enroll Student' to add students."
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
                    var moveBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = "Move" };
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
                    var dropBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = "Drop", Foreground = BrushOf("KoDangerBrush") };
                    dropBtn.Click += async (_, _) =>
                    {
                        var r = await _classService.DropEnrollmentAsync(capturedEnr.Id, _classId);
                        ShowFeedback(r.IsSuccess ? $"Dropped {capturedEnr.StudentName}." : (r.ErrorMessage ?? "Drop failed."),
                            r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                        if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
                    };
                    acts.Children.Add(dropBtn);
                }
                else
                {
                    var resBtn = new Button { Height = 26, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = "Restore" };
                    resBtn.Click += async (_, _) =>
                    {
                        var r = await _classService.RestoreEnrollmentAsync(capturedEnr.Id, _classId);
                        ShowFeedback(r.IsSuccess ? $"Restored {capturedEnr.StudentName}." : (r.ErrorMessage ?? "Restore failed."),
                            r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                        if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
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
                    var delBtn = new Button { Height = 27, Padding = new Thickness(9, 0, 9, 0), FontSize = 11, Content = "Remove", Foreground = BrushOf("KoDangerBrush") };
                    var capturedSid = sid;
                    delBtn.Click += async (_, _) =>
                    {
                        var r = await _classService.DeleteScheduleSlotAsync(capturedSid, _classId);
                        ShowFeedback(r.IsSuccess ? "Schedule slot removed." : (r.ErrorMessage ?? "Could not delete slot."),
                            r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                        if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
                    };
                    Grid.SetColumn(delBtn, 1);
                    g.Children.Add(delBtn);
                }

                card.Child = g;
                DossierScheduleListPanel.Children.Add(card);
            }
        }

        // Visual Weekly Timetable
        var dtoSlots = _bundle.Schedules.Select(s => new ScheduleSlotDto(
            Day: ScheduleConflictEngine.NormalizeDay(s.Day),
            StartTime: s.StartTime24 ?? s.StartTime ?? string.Empty,
            EndTime: s.EndTime24 ?? s.EndTime ?? string.Empty,
            TimeRange: s.TimeRange,
            Room: s.RoomName,
            DeliveryMode: s.DeliveryModeRaw,
            DeliveryLabel: s.DeliveryMode,
            IsOnline: s.IsOnline,
            ChecksTimeConflicts: s.IsActiveSlot && !s.IsOnline)).ToList();

        var input = new TimetableSubjectInput(
            _bundle.Detail.Id,
            _bundle.Detail.SubjectCode,
            _bundle.Detail.SubjectTitle,
            _bundle.Detail.Section,
            _bundle.Detail.FacultyName ?? "TBA",
            dtoSlots,
            0);
        DossierTimetableControl.SetSubjects(dtoSlots.Count > 0 ? new TimetableSubjectInput[] { input } : Array.Empty<TimetableSubjectInput>());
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

            var saveBtn = new Button { Height = 26, Padding = new Thickness(9, 0, 9, 0), FontSize = 11, Content = "Save", IsEnabled = editable, HorizontalAlignment = HorizontalAlignment.Right };
            saveBtn.Click += async (_, _) =>
            {
                saveBtn.IsEnabled = false;
                var r = await _classService.UpdateGradesAsync(captured.Id, _classId, ParseDouble(pBox.Text), ParseDouble(mBox.Text), ParseDouble(fBox.Text));
                saveBtn.IsEnabled = editable;
                ShowFeedback(r.IsSuccess ? $"Saved grades for {captured.StudentName}." : (r.ErrorMessage ?? "Could not save grade."),
                    r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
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

            var delBtn = new Button { Height = 27, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = "Delete", Foreground = BrushOf("KoDangerBrush"), VerticalAlignment = VerticalAlignment.Top };
            var capturedPost = post;
            delBtn.Click += async (_, _) =>
            {
                var r = await _classService.DeleteClassPostAsync(capturedPost.Id, _classId);
                ShowFeedback(r.IsSuccess ? "Post deleted." : (r.ErrorMessage ?? "Could not delete post."),
                    r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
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
        RosterTabPanel.Visibility = tag == "roster" ? Visibility.Visible : Visibility.Collapsed;
        ScheduleTabPanel.Visibility = tag == "schedule" ? Visibility.Visible : Visibility.Collapsed;
        GradesTabPanel.Visibility = tag == "grades" ? Visibility.Visible : Visibility.Collapsed;
        PostsTabPanel.Visibility = tag == "posts" ? Visibility.Visible : Visibility.Collapsed;
        AnalyticsTabPanel.Visibility = tag == "analytics" ? Visibility.Visible : Visibility.Collapsed;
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
        _ = LoadDossierAsync(forceRefresh: true);
    }

    private async void RefreshBtn_Click(object sender, RoutedEventArgs e) => await LoadDossierAsync(forceRefresh: true);

    private async void OpenWebPortalBtn_Click(object sender, RoutedEventArgs e)
    {
        var url = _classService.GetWebPortalUrl($"/administrators/classes/{_classId}");
        if (!string.IsNullOrWhiteSpace(url))
        {
            await Launcher.LaunchUriAsync(new Uri(url));
        }
    }

    private void ExportCsvBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_bundle is null) return;
        var csv = ClassManagementService.ExportRosterToCsv(_bundle.Detail, _bundle.Enrollments);
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(dir);
        var safe = $"roster_{_bundle.Detail.SubjectCode}_{_bundle.Detail.Section}".Replace(" ", "_");
        var file = Path.Combine(dir, $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        File.WriteAllText(file, csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        ShowFeedback($"Exported {_bundle.Enrollments.Count} row(s) to {file}", InfoBarSeverity.Success);
    }

    private async void PublishGradesBtn_Click(object sender, RoutedEventArgs e)
    {
        var r = await _classService.PublishClassGradesAsync(_classId);
        ShowFeedback(r.IsSuccess ? (r.Data ?? "Grades published.") : (r.ErrorMessage ?? "Publish failed."),
            r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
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
        var rows = _gradeInputs.Select(kvp => new BulkGradeRowRequest(
            kvp.Key,
            ParseDouble(kvp.Value.Prelim.Text),
            ParseDouble(kvp.Value.Midterm.Text),
            ParseDouble(kvp.Value.Finals.Text))).ToList();
        if (rows.Count == 0) return;

        var r = await _classService.BulkUpdateGradesAsync(_classId, rows);
        ShowFeedback(r.IsSuccess ? (r.Data ?? "Saved grades.") : (r.ErrorMessage ?? "Bulk save failed."),
            r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
    }

    private async void FinalizeSelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedGradeEnrollmentIds.Count == 0)
        {
            ShowFeedback("Select at least one student row first.", InfoBarSeverity.Warning);
            return;
        }
        int ok = 0, fail = 0;
        foreach (var id in _selectedGradeEnrollmentIds.ToList())
        {
            var r = await _classService.FinalizeGradesAsync(id, _classId);
            if (r.IsSuccess) ok++; else fail++;
        }
        ShowFeedback($"Finalized {ok} record(s)" + (fail > 0 ? $" ({fail} skipped — ensure prelim/midterm/finals are entered)." : "."),
            fail > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        await LoadDossierAsync(forceRefresh: true);
    }

    private async void VerifySelectedBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedGradeEnrollmentIds.Count == 0)
        {
            ShowFeedback("Select at least one finalized student row first.", InfoBarSeverity.Warning);
            return;
        }
        var notes = VerificationNotesBox.Text.Trim();
        int ok = 0, fail = 0;
        foreach (var id in _selectedGradeEnrollmentIds.ToList())
        {
            var r = await _classService.VerifyGradesAsync(id, _classId, notes);
            if (r.IsSuccess) ok++; else fail++;
        }
        ShowFeedback($"Verified {ok} record(s)" + (fail > 0 ? $" ({fail} skipped — finalize grades first)." : "."),
            fail > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        await LoadDossierAsync(forceRefresh: true);
    }

    private async void EnrollStudentBtn_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;

        var searchBox = new AutoSuggestBox { PlaceholderText = "Search student name or ID...", QueryIcon = new SymbolIcon(Symbol.Find) };
        var resultsPanel = new StackPanel { Spacing = 6 };
        var status = new TextBlock { FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), Text = "Type at least 2 characters to search." };
        ContentDialog? dlg = null;

        searchBox.TextChanged += async (s, a) =>
        {
            if (a.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            var q = s.Text.Trim();
            if (q.Length < 2) return;
            var res = await _classService.SearchStudentsAsync(q);
            resultsPanel.Children.Clear();
            if (!res.IsSuccess || res.Data is null || res.Data.Count == 0)
            {
                status.Text = "No matching students found.";
                return;
            }
            status.Text = $"{res.Data.Count} student(s) found:";
            foreach (var stu in res.Data.Take(10))
            {
                var btn = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Content = $"{stu.FullName} ({stu.StudentId}) · {stu.Program}" };
                var captured = stu;
                btn.Click += async (_, _) =>
                {
                    if (!int.TryParse(captured.Id, out var sid)) return;
                    var r = await _classService.EnrollStudentAsync(_classId, sid);
                    ShowFeedback(r.IsSuccess ? $"Enrolled {captured.FullName}." : (r.ErrorMessage ?? "Enrollment failed."),
                        r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                    if (r.IsSuccess)
                    {
                        dlg?.Hide();
                        await LoadDossierAsync(forceRefresh: true);
                    }
                };
                resultsPanel.Children.Add(btn);
            }
        };

        dlg = new ContentDialog
        {
            Title = "Enroll Student into Class",
            Content = new StackPanel
            {
                Spacing = 10,
                MinWidth = 420,
                Children = { searchBox, status, new ScrollViewer { MaxHeight = 280, Content = resultsPanel } },
            },
            CloseButtonText = "Close",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };
        await dlg.ShowAsync();
    }

    private async void AddScheduleSlotBtn_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || _bundle is null) return;

        var dayCombo = new ComboBox { Header = "Day", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var d in new[] { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" })
        {
            dayCombo.Items.Add(new ComboBoxItem { Content = d, Tag = d });
        }
        dayCombo.SelectedIndex = 0;

        var deliveryCombo = new ComboBox { Header = "Delivery Mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Face to Face", IsSelected = true, Tag = "face_to_face" });
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Online Synchronous", Tag = "online_synchronous" });

        var roomCombo = new ComboBox { Header = "Room", HorizontalAlignment = HorizontalAlignment.Stretch };
        roomCombo.Items.Add(new ComboBoxItem { Content = "Unassigned / Online", Tag = "" });
        foreach (var rm in _bundle.AvailableRooms)
        {
            roomCombo.Items.Add(new ComboBoxItem { Content = rm.DisplayLabel, Tag = rm.Id });
        }
        roomCombo.SelectedIndex = roomCombo.Items.Count > 1 ? 1 : 0;

        var startBox = new TextBox { Header = "Start (HH:mm)", Text = "09:00" };
        var endBox = new TextBox { Header = "End (HH:mm)", Text = "10:30" };
        var forceCheck = new CheckBox { Content = "Force save even if conflict detected" };

        var dlg = new ContentDialog
        {
            Title = "Add Weekly Schedule Slot",
            Content = new StackPanel { Spacing = 10, MinWidth = 400, Children = { dayCombo, startBox, endBox, deliveryCombo, roomCombo, forceCheck } },
            PrimaryButtonText = "Add Slot",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var day = (dayCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Monday";
            var delivery = (deliveryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "face_to_face";
            var rTag = (roomCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            int? rid = (!delivery.Contains("online") && int.TryParse(rTag, out var parsed) && parsed > 0) ? parsed : null;

            var r = await _classService.AddScheduleSlotAsync(new StoreClassScheduleRequest(_classId, day, startBox.Text.Trim(), endBox.Text.Trim(), rid, delivery, "published", forceCheck.IsChecked == true));
            ShowFeedback(r.IsSuccess ? "Added schedule slot." : (r.ErrorMessage ?? "Could not add schedule slot."),
                r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
        }
    }

    private async void NewPostBtn_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;

        var titleBox = new TextBox { Header = "Post Title", PlaceholderText = "e.g., Midterm Review Schedule" };
        var typeCombo = new ComboBox { Header = "Type", HorizontalAlignment = HorizontalAlignment.Stretch };
        typeCombo.Items.Add(new ComboBoxItem { Content = "Announcement", IsSelected = true, Tag = "announcement" });
        typeCombo.Items.Add(new ComboBoxItem { Content = "Assignment", Tag = "assignment" });
        typeCombo.Items.Add(new ComboBoxItem { Content = "Activity", Tag = "activity" });
        typeCombo.Items.Add(new ComboBoxItem { Content = "Quiz", Tag = "quiz" });
        var contentBox = new TextBox { Header = "Content", AcceptsReturn = true, Height = 100, TextWrapping = TextWrapping.Wrap, PlaceholderText = "Write instructions or notice for enrolled students..." };

        var dlg = new ContentDialog
        {
            Title = "New Class Post",
            Content = new StackPanel { Spacing = 10, MinWidth = 420, Children = { titleBox, typeCombo, contentBox } },
            PrimaryButtonText = "Publish Post",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(titleBox.Text))
        {
            var type = (typeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "announcement";
            var r = await _classService.CreateClassPostAsync(_classId, titleBox.Text, contentBox.Text, type);
            ShowFeedback(r.IsSuccess ? "Class post published." : (r.ErrorMessage ?? "Could not publish post."),
                r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            if (r.IsSuccess) await LoadDossierAsync(forceRefresh: true);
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

    private void ShowFeedback(string message, InfoBarSeverity severity)
    {
        DossierInfoBar.Message = message;
        DossierInfoBar.Severity = severity;
        DossierInfoBar.IsOpen = true;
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
}
