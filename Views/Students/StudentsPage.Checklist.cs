using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Pages;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentsPage
{

    private async Task EnsureMasterChecklistHydratedAsync(bool forceRefresh = false)
    {
        var studentId = _selectedDetail?.Id ?? _selectedStudentId;
        if (string.IsNullOrWhiteSpace(studentId))
        {
            return;
        }

        if (!forceRefresh && _selectedDetail is { Checklist.Count: > 0 } existing
            && string.Equals(existing.Id, studentId, StringComparison.OrdinalIgnoreCase))
        {
            RenderMasterChecklistTab(existing);
            return;
        }

        _checklistHydrateCts?.Cancel();
        _checklistHydrateCts = new CancellationTokenSource();
        var ct = _checklistHydrateCts.Token;

        _isHydratingMasterChecklist = true;
        MasterChecklistLoadingBar.Visibility = Visibility.Visible;
        if (_selectedDetail?.Checklist is null or { Count: 0 })
        {
            MasterChecklistGroupsPanel.Children.Clear();
            MasterChecklistGroupsPanel.Children.Add(new Border
            {
                Padding = new Thickness(16, 20, 16, 20),
                Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
                Child = CreateMutedLabel("Loading curriculum checklist and grades..."),
            });
        }

        try
        {
            var res = await _studentService.GetStudentDetailAsync(
                studentId,
                ct: ct,
                bypassCache: forceRefresh,
                hydrateChecklist: true,
                hydrateSchedule: false);
            if (ct.IsCancellationRequested || !string.Equals(_selectedStudentId, studentId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (res.IsSuccess && res.Data is not null)
            {
                _selectedDetail = res.Data;
                RenderMasterDossier(res.Data);
            }
            else if (_selectedDetail is not null)
            {
                RenderMasterChecklistTab(_selectedDetail);
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                _isHydratingMasterChecklist = false;
                MasterChecklistLoadingBar.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void MasterChecklistModeAdmin_Click(object sender, RoutedEventArgs e)
    {
        if (!_masterChecklistStudentPreview) return;
        _masterChecklistStudentPreview = false;
        if (_selectedDetail is not null) RenderMasterChecklistTab(_selectedDetail);
    }

    private void MasterChecklistModeStudent_Click(object sender, RoutedEventArgs e)
    {
        if (_masterChecklistStudentPreview) return;
        _masterChecklistStudentPreview = true;
        if (_selectedDetail is not null) RenderMasterChecklistTab(_selectedDetail);
    }

    private void MasterChecklistFilter_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string filter)
        {
            _masterChecklistFilter = filter;
            if (_selectedDetail is not null) RenderMasterChecklistTab(_selectedDetail);
        }
    }

    private void MasterChecklistSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _masterChecklistSearch = MasterChecklistSearchBox.Text.Trim();
        if (_selectedDetail is not null) RenderMasterChecklistTab(_selectedDetail);
    }

    private async void MasterAddNonCredited_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedDetail is null) return;
        await OpenMasterChecklistSubjectEditorAsync(
            subject: null,
            defaultYear: _selectedDetail.AcademicYear > 0 ? _selectedDetail.AcademicYear : 1,
            defaultSemester: _selectedDetail.CurrentSemester > 0 ? _selectedDetail.CurrentSemester : 1,
            forceNonCredited: true);
    }

    private async Task OpenMasterChecklistSubjectEditorAsync(
        StudentChecklistSubjectDto? subject,
        int defaultYear,
        int defaultSemester,
        bool forceNonCredited = false,
        string? initialAttemptId = null)
    {
        if (_selectedDetail is null || XamlRoot is null) return;
        var detail = _selectedDetail;
        if (detail.IsTrashed || _activeTriage == "trashed")
        {
            SetActionInfoBarOnly(InfoBarSeverity.Warning, "Restore this student before editing checklist grades.");
            return;
        }

        var result = await ChecklistSubjectEditorDialog.ShowAsync(
            xamlRoot: XamlRoot,
            theme: ActualTheme,
            studentService: _studentService,
            detail: detail,
            options: _options,
            subject: subject,
            defaultYear: defaultYear,
            defaultSemester: defaultSemester,
            forceNonCredited: forceNonCredited,
            initialAttemptId: initialAttemptId);

        if (!string.IsNullOrWhiteSpace(result.Message))
        {
            SetActionInfoBarOnly(
                result.IsError ? InfoBarSeverity.Error : InfoBarSeverity.Success,
                result.Message);
            _feedback.Show(
                result.IsError ? InfoBarSeverity.Error : InfoBarSeverity.Success,
                result.Message,
                result.IsError ? "Checklist Update Failed" : "Checklist Updated");
        }

        if (result.Changed)
        {
            var subjLabel = subject?.Code ?? (forceNonCredited ? "Non-Credited Subject" : "Checklist Subject");
            App.Services.GetRequiredService<Services.Resilience.WorkstationActivityService>().Record(
                "checklist_grade",
                $"Updated {subjLabel} — {detail.FullName}",
                result.Message ?? $"Checklist record updated for {detail.StudentId}.",
                routeTag: "students");
            await EnsureMasterChecklistHydratedAsync(forceRefresh: true);
        }
    }

    private void RenderMasterChecklistTab(StudentDetailDto d)
    {
        var isTrashed = d.IsTrashed || _activeTriage == "trashed";
        MasterAddNonCreditedBtn.IsEnabled = !isTrashed;

        // 1. Segmented Admin View / Student Preview toggle styling
        StyleMasterChecklistSegment(MasterChecklistModeAdminBtn, MasterChecklistModeAdminText, null, !_masterChecklistStudentPreview);
        StyleMasterChecklistSegment(MasterChecklistModeStudentBtn, MasterChecklistModeStudentText, MasterChecklistModeStudentIcon, _masterChecklistStudentPreview);

        MasterChecklistPreviewBanner.Visibility = _masterChecklistStudentPreview ? Visibility.Visible : Visibility.Collapsed;
        if (_masterChecklistStudentPreview)
        {
            MasterChecklistPreviewBannerText.Text = $"Previewing what {d.FullName} currently sees on the Student Portal.";
        }

        var liveChecklist = d.Checklist ?? [];
        var effectiveChecklist = _masterChecklistStudentPreview
            ? liveChecklist.Select(yg => new StudentChecklistYearGroupDto(
                yg.Year,
                yg.Semesters.Select(sg => new StudentChecklistSemesterGroupDto(
                    sg.Semester,
                    sg.Subjects.Select(ToMasterStudentPreviewSubject).ToList())).ToList())).ToList()
            : liveChecklist;

        // 2. Visibility counts
        var allLiveSubjects = liveChecklist.SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).ToList();
        int visibleCount = 0, draftCount = 0, modifiedCount = 0, awaitingClearanceCount = 0, missingGradeCount = 0;

        foreach (var subj in allLiveSubjects)
        {
            if (!subj.IsEnrolled || subj.Visibility is null) continue;
            switch ((subj.Visibility.State ?? string.Empty).ToLowerInvariant())
            {
                case "visible": visibleCount++; break;
                case "draft":
                case "unpublished": draftCount++; break;
                case "modified": modifiedCount++; break;
                case "blocked_by_hold":
                case "awaiting_clearance": awaitingClearanceCount++; break;
                case "no_grade":
                case "in_progress": missingGradeCount++; break;
            }
        }
        var needsPublishCount = draftCount + modifiedCount;

        // 3. Overall GWA Summary Bar (with transparent Breakdown button)
        var allEffective = effectiveChecklist.SelectMany(y => y.Semesters).SelectMany(s => s.Subjects).ToList();
        var overallGwa = StudentManagementService.ComputeChecklistSummary(allEffective, d.GradingConfig);
        MasterChecklistOverallGwaHost.Child = BuildMasterGwaSummaryBar(
            _masterChecklistStudentPreview ? "Student-Visible Overall GWA" : "Overall GWA",
            overallGwa,
            allEffective,
            d.GradingConfig);

        // 4. Filter chips with live counts
        MasterChkFilterAllBtn.Content = "All subjects";
        MasterChkFilterNeedsPublishBtn.Content = $"Needs publish ({needsPublishCount})";
        MasterChkFilterClearanceBtn.Content = $"Awaiting clearance ({awaitingClearanceCount})";
        MasterChkFilterMissingBtn.Content = $"Missing grade ({missingGradeCount})";
        MasterChkFilterVisibleBtn.Content = $"Visible ({visibleCount})";

        StyleMasterFilterChip(MasterChkFilterAllBtn, _masterChecklistFilter == "all");
        StyleMasterFilterChip(MasterChkFilterNeedsPublishBtn, _masterChecklistFilter == "needs_publish");
        StyleMasterFilterChip(MasterChkFilterClearanceBtn, _masterChecklistFilter == "awaiting_clearance");
        StyleMasterFilterChip(MasterChkFilterMissingBtn, _masterChecklistFilter == "missing_grade");
        StyleMasterFilterChip(MasterChkFilterVisibleBtn, _masterChecklistFilter == "visible");

        // 5. Year tabs & active year semesters
        MasterChecklistYearTabsPanel.Children.Clear();
        MasterChecklistGroupsPanel.Children.Clear();

        if (effectiveChecklist.Count == 0)
        {
            MasterChecklistYearTabsContainer.Visibility = Visibility.Collapsed;
            MasterChecklistGroupsPanel.Children.Add(new Border
            {
                Padding = new Thickness(18, 22, 18, 22),
                Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
                Child = CreateMutedLabel(_isHydratingMasterChecklist
                    ? "Loading curriculum checklist and grades..."
                    : "No curriculum subjects available for this student's program."),
            });
        }
        else
        {
            if (!_masterChecklistSelectedYear.HasValue || effectiveChecklist.All(y => y.Year != _masterChecklistSelectedYear.Value))
            {
                var preferred = effectiveChecklist.FirstOrDefault(y => y.Year == d.AcademicYear)?.Year ?? effectiveChecklist[0].Year;
                _masterChecklistSelectedYear = preferred;
            }

            MasterChecklistYearTabsContainer.Visibility = Visibility.Visible;
            for (var i = 0; i < effectiveChecklist.Count; i++)
            {
                var yg = effectiveChecklist[i];
                var liveYg = i < liveChecklist.Count ? liveChecklist[i] : yg;
                var isSelected = yg.Year == _masterChecklistSelectedYear.Value;

                var label = GetMasterChecklistYearLabel(yg.Year, d.StudentType);
                if (_masterChecklistFilter != "all" || !string.IsNullOrWhiteSpace(_masterChecklistSearch))
                {
                    var matchCount = liveYg.Semesters.SelectMany(s => s.Subjects).Count(MatchesMasterChecklistFilter);
                    label = $"{label} ({matchCount})";
                }

                var tabBtn = new Button
                {
                    Height = 29,
                    Padding = new Thickness(11, 0, 11, 0),
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Background = isSelected ? BrushOf("KoSurfaceCardBrush") : ChecklistTransparentBrush,
                    BorderBrush = isSelected ? BrushOf("KoHairlineBorderBrush") : ChecklistTransparentBrush,
                    Content = new TextBlock
                    {
                        Text = label,
                        FontSize = 12,
                        FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = isSelected ? BrushOf("TextFillColorPrimaryBrush") : BrushOf("TextFillColorSecondaryBrush"),
                    },
                };
                AutomationProperties.SetName(tabBtn, $"Checklist Year {GetMasterChecklistYearLabel(yg.Year, d.StudentType)}");
                var targetYear = yg.Year;
                tabBtn.Click += (_, _) =>
                {
                    _masterChecklistSelectedYear = targetYear;
                    if (_selectedDetail is not null) RenderMasterChecklistTab(_selectedDetail);
                };
                MasterChecklistYearTabsPanel.Children.Add(tabBtn);
            }

            var activeIdx = effectiveChecklist.FindIndex(y => y.Year == _masterChecklistSelectedYear.Value);
            if (activeIdx < 0) activeIdx = 0;

            var activeYearGroup = effectiveChecklist[activeIdx];
            var liveYearGroup = activeIdx < liveChecklist.Count ? liveChecklist[activeIdx] : activeYearGroup;

            // Active Year GWA Bar
            var yearSubjects = activeYearGroup.Semesters.SelectMany(s => s.Subjects).ToList();
            var yearGwa = StudentManagementService.ComputeChecklistSummary(yearSubjects, d.GradingConfig);

            // Workflow Guidance Banner when any grades are hidden / awaiting publish / clearance
            var enforceHolds = d.GradeReleaseSettings?.EnforceGradeHolds ?? true;
            var hasBlockingHold = enforceHolds && (d.ActiveHolds?.Any(h => h.BlocksGradeRelease) == true);
            if (needsPublishCount > 0 || awaitingClearanceCount > 0 || hasBlockingHold)
            {
                MasterChecklistGroupsPanel.Children.Add(BuildMasterVisibilityGuidanceCard(d, needsPublishCount, awaitingClearanceCount, hasBlockingHold));
            }

            MasterChecklistGroupsPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                Child = BuildMasterGwaSummaryBar(
                    $"{(_masterChecklistStudentPreview ? "Student-Visible " : string.Empty)}{GetMasterChecklistYearLabel(activeYearGroup.Year, d.StudentType)} GWA",
                    yearGwa,
                    yearSubjects,
                    d.GradingConfig),
            });

            // Semester Table Cards
            for (var semIdx = 0; semIdx < activeYearGroup.Semesters.Count; semIdx++)
            {
                var semGroup = activeYearGroup.Semesters[semIdx];
                var liveSemSubjects = semIdx < liveYearGroup.Semesters.Count
                    ? liveYearGroup.Semesters[semIdx].Subjects
                    : semGroup.Subjects;
                MasterChecklistGroupsPanel.Children.Add(
                    BuildMasterChecklistSemesterCard(d, activeYearGroup.Year, semGroup, liveSemSubjects));
            }
        }

        // 6. Non-Credited External Subjects
        RenderMasterNonCreditedSubjects(d, isTrashed);
    }

    private UIElement BuildMasterChecklistSemesterCard(
        StudentDetailDto d,
        int year,
        StudentChecklistSemesterGroupDto semGroup,
        List<StudentChecklistSubjectDto> liveSemSubjects)
    {
        var semGwa = StudentManagementService.ComputeChecklistSummary(semGroup.Subjects, d.GradingConfig);
        var showStudentViewCol = !_masterChecklistStudentPreview;

        var filteredPairs = new List<(StudentChecklistSubjectDto Display, StudentChecklistSubjectDto Live)>();
        for (var i = 0; i < semGroup.Subjects.Count; i++)
        {
            var disp = semGroup.Subjects[i];
            var live = i < liveSemSubjects.Count ? liveSemSubjects[i] : disp;
            if (MatchesMasterChecklistFilter(live))
            {
                filteredPairs.Add((disp, live));
            }
        }

        var card = new Border
        {
            Padding = new Thickness(0),
            Style = (Style)Application.Current.Resources["KoCardBorderStyle"],
        };
        var cardStack = new StackPanel { Spacing = 0 };

        // Semester Header
        var headerBorder = new Border
        {
            Padding = new Thickness(13, 9, 13, 9),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
        };
        var headerGrid = new Grid { ColumnSpacing = 10 };
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        headerGrid.Children.Add(new TextBlock
        {
            Text = GetMasterChecklistSemesterLabel(semGroup.Semester),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var statsFlow = new FlowWrapPanel { HorizontalSpacing = 9, VerticalSpacing = 3 };
        var semPolicy = StudentManagementService.ToChecklistPolicy(d.GradingConfig);
        var semBreakdownTitle = $"{(_masterChecklistStudentPreview ? "Student-Visible " : string.Empty)}{GetMasterChecklistYearLabel(year, d.StudentType)} · {GetMasterChecklistSemesterLabel(semGroup.Semester)} GWA";
        var capturedSemSubjects = semGroup.Subjects.ToList();
        var gwaCluster = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        gwaCluster.Children.Add(new TextBlock { Text = "GWA", FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        gwaCluster.Children.Add(new TextBlock
        {
            Text = FormatMasterChecklistGwa(semGwa.Gwa, semGwa.DecimalPlaces),
            FontSize = 12.5,
            FontWeight = FontWeights.Bold,
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
            Foreground = GetMasterGwaToneBrush(semGwa.Gwa, d.GradingConfig),
            VerticalAlignment = VerticalAlignment.Center,
        });
        ToolTipService.SetToolTip(gwaCluster, ChecklistGwa.BuildFormulaTooltip(semPolicy));
        statsFlow.Children.Add(gwaCluster);
        statsFlow.Children.Add(new TextBlock { Text = $"{semGwa.GradedCount}/{semGwa.TotalCount} graded", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        statsFlow.Children.Add(new TextBlock { Text = $"{semGwa.EarnedUnits:0.##}/{semGwa.TotalUnits:0.##}u", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        if (semGwa.ExcludedFromGwaCount > 0)
        {
            statsFlow.Children.Add(BuildMasterChecklistIconBadge(null, $"{semGwa.ExcludedFromGwaCount} excl.", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")));
        }
        statsFlow.Children.Add(BuildMasterGwaBreakdownButton(semBreakdownTitle, capturedSemSubjects, d.GradingConfig, compact: true));

        Grid.SetColumn(statsFlow, 1);
        headerGrid.Children.Add(statsFlow);
        headerBorder.Child = headerGrid;
        cardStack.Children.Add(headerBorder);

        var tableStack = new StackPanel
        {
            Spacing = 0,
            MinWidth = showStudentViewCol ? 610 : 500,
        };

        // Table Header Row (Col 0 is 4px rail spacer so columns line up cleanly with subject rows)
        var tableHdr = new Border
        {
            Padding = new Thickness(0, 7, 13, 7),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
        };
        var hg = CreateMasterChecklistTableGrid(showStudentViewCol);
        AddMasterChecklistHeaderCell(hg, 1, "Code");
        AddMasterChecklistHeaderCell(hg, 2, "Subject");
        AddMasterChecklistHeaderCell(hg, 3, "Units", HorizontalAlignment.Right);
        AddMasterChecklistHeaderCell(hg, 4, "Type");
        AddMasterChecklistHeaderCell(hg, 5, "Status");
        AddMasterChecklistHeaderCell(hg, 6, _masterChecklistStudentPreview ? "Student Grade" : "Grade");
        if (showStudentViewCol)
        {
            AddMasterChecklistHeaderCell(hg, 7, "Student Sees");
        }
        tableHdr.Child = hg;
        tableStack.Children.Add(tableHdr);

        if (filteredPairs.Count == 0)
        {
            tableStack.Children.Add(new Border
            {
                Padding = new Thickness(16, 18, 16, 18),
                Child = new TextBlock
                {
                    Text = "No subjects match the current filter in this semester.",
                    FontSize = 12,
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
                var historyRows = displaySub.History is { Count: > 1 }
                    ? displaySub.History
                        .Select((h, idx) => (Display: h, Live: (liveSub.History is not null && idx < liveSub.History.Count ? liveSub.History[idx] : h), Index: idx))
                        .Where(x => !string.Equals(x.Display.Id, displaySub.EnrollmentId, StringComparison.OrdinalIgnoreCase))
                        .ToList()
                    : [];

                var isLastMain = pIdx == filteredPairs.Count - 1 && historyRows.Count == 0;
                tableStack.Children.Add(BuildMasterChecklistSubjectRow(d, displaySub, liveSub, year, semGroup.Semester, showStudentViewCol, isLastMain));

                for (var hIdx = 0; hIdx < historyRows.Count; hIdx++)
                {
                    var (dispHist, liveHist, origIdx) = historyRows[hIdx];
                    var takeNo = (displaySub.History?.Count ?? 1) - origIdx;
                    var isLastHist = pIdx == filteredPairs.Count - 1 && hIdx == historyRows.Count - 1;
                    tableStack.Children.Add(BuildMasterChecklistHistoryRow(d, displaySub, liveSub, dispHist, liveHist, takeNo, year, semGroup.Semester, showStudentViewCol, isLastHist));
                }
            }
        }

        cardStack.Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
            Content = tableStack,
        });

        card.Child = cardStack;
        return card;
    }

    private Brush GetMasterSubjectRailBrush(StudentSubjectVisibilityDto? visibility, bool isEnrolled)
    {
        if (!isEnrolled || visibility is null) return BrushOf("KoHairlineBorderBrush");
        return (visibility.State ?? string.Empty).ToLowerInvariant() switch
        {
            "visible" => BrushOf("KoSuccessBrush"),
            "draft" or "unpublished" or "modified" => BrushOf("KoWarningBrush"),
            "blocked_by_hold" or "awaiting_clearance" => BrushOf("KoDangerBrush"),
            _ => BrushOf("KoHairlineBorderBrush"),
        };
    }

    private UIElement BuildMasterChecklistSubjectRow(
        StudentDetailDto d,
        StudentChecklistSubjectDto subj,
        StudentChecklistSubjectDto liveSubj,
        int year,
        int semester,
        bool showStudentViewCol,
        bool isLastRow)
    {
        var grid = CreateMasterChecklistTableGrid(showStudentViewCol);

        // Col 0: Fluent 2 Left Status Accent Rail
        var rail = new Border
        {
            Width = 3.5,
            Height = 26,
            CornerRadius = new CornerRadius(0, 3, 3, 0),
            Background = GetMasterSubjectRailBrush(liveSubj.Visibility, liveSubj.IsEnrolled),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Grid.SetColumn(rail, 0);
        grid.Children.Add(rail);

        // Col 1: Code
        var codeTb = new TextBlock
        {
            Text = subj.Code,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
        };
        Grid.SetColumn(codeTb, 1);
        grid.Children.Add(codeTb);

        // Col 2: Title + Policy Exclusion Badge + SY/Sem or Remarks
        var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var gwaExclusion = StudentManagementService.GetChecklistGwaExclusion(subj, d.GradingConfig);
        if (gwaExclusion is not null)
        {
            var titleFlow = new FlowWrapPanel { HorizontalSpacing = 5, VerticalSpacing = 2 };
            titleFlow.Children.Add(new TextBlock
            {
                Text = subj.Title,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            });
            var exclTag = BuildMasterChecklistIconBadge(null, gwaExclusion.ShortLabel, BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush"));
            ToolTipService.SetToolTip(exclTag, gwaExclusion.Reason);
            titleFlow.Children.Add(exclTag);
            titleStack.Children.Add(titleFlow);
        }
        else
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = subj.Title,
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                TextWrapping = TextWrapping.Wrap,
            });
        }
        if (subj.IsEnrolled && !string.IsNullOrWhiteSpace(subj.SchoolYear))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = $"SY {subj.SchoolYear} · Sem {subj.Semester ?? semester}",
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
        else if (!string.IsNullOrWhiteSpace(subj.Remarks))
        {
            titleStack.Children.Add(new TextBlock
            {
                Text = subj.Remarks,
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }
        Grid.SetColumn(titleStack, 2);
        grid.Children.Add(titleStack);

        // Col 3: Units
        var isCollege = ChecklistGwa.IsCollegeStudentType(d.StudentType);
        var policy = StudentManagementService.ToChecklistPolicy(d.GradingConfig);
        var displayedUnits = ChecklistGwa.DisplayUnits(subj.Units, subj.Grade, subj.GradeSymbol, subj.GradeOutcome, subj.Status, subj.Classification, isCollege, policy);
        var failedCollegeUnits = isCollege && ChecklistGwa.IsFailed(subj.Grade, subj.GradeSymbol, subj.GradeOutcome, subj.Status, subj.Classification, policy);
        var unitsTb = new TextBlock
        {
            Text = $"{displayedUnits:0.#}",
            FontSize = 12,
            FontWeight = failedCollegeUnits ? FontWeights.SemiBold : FontWeights.Normal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = failedCollegeUnits ? BrushOf("KoDangerBrush") : BrushOf("TextFillColorPrimaryBrush"),
        };
        if (failedCollegeUnits)
        {
            ToolTipService.SetToolTip(unitsTb, $"0 units earned ({subj.Units:0.#} curriculum units) — failed");
        }
        Grid.SetColumn(unitsTb, 3);
        grid.Children.Add(unitsTb);

        // Col 4: Classification
        var classBadge = BuildMasterClassificationBadge(subj.Classification, compact: true);
        Grid.SetColumn(classBadge, 4);
        grid.Children.Add(classBadge);

        // Col 5: Status (+ Retakes)
        var statusFlow = new FlowWrapPanel { HorizontalSpacing = 4, VerticalSpacing = 3, VerticalAlignment = VerticalAlignment.Center };
        statusFlow.Children.Add(BuildMasterGradeStatusBadge(subj, d.GradingConfig));
        var retakeCount = (subj.History?.Count ?? 0) - 1;
        if (retakeCount > 0)
        {
            statusFlow.Children.Add(BuildMasterOutlineTag(retakeCount == 1 ? "1 RETAKE" : $"{retakeCount} RETAKES", 9.5));
        }
        Grid.SetColumn(statusFlow, 5);
        grid.Children.Add(statusFlow);

        // Col 6: Grade
        var displayGrade = !string.IsNullOrWhiteSpace(subj.GradeSymbol) ? subj.GradeSymbol : subj.Grade;
        FrameworkElement gradeCell;
        if (HasMasterDisplayGrade(displayGrade))
        {
            var passes = MasterGradePasses(subj.Grade, subj.GradeSymbol, subj.GradeOutcome, subj.Classification, d.GradingConfig);
            gradeCell = new TextBlock
            {
                Text = displayGrade,
                FontSize = 12.5,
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
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            };
        }
        Grid.SetColumn(gradeCell, 6);
        grid.Children.Add(gradeCell);

        // Col 7: Student Sees
        if (showStudentViewCol)
        {
            var visBadge = BuildMasterVisibilityBadge(liveSubj.Visibility, liveSubj.IsEnrolled);
            Grid.SetColumn(visBadge, 7);
            grid.Children.Add(visBadge);
        }

        var rowBtn = new Button
        {
            Style = (Style)Resources["KoChecklistRowButtonStyle"],
            Padding = new Thickness(0, 8, 13, 8),
            BorderThickness = isLastRow ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Content = grid,
        };
        ToolTipService.SetToolTip(
            rowBtn,
            $"{liveSubj.Code} — {liveSubj.Title}\nClick to insert or update grade / enrollment record.");
        AutomationProperties.SetName(rowBtn, $"Checklist {subj.Code} {subj.Title}");
        var capturedSubj = liveSubj;
        rowBtn.Click += async (_, _) => await OpenMasterChecklistSubjectEditorAsync(
            capturedSubj,
            year,
            semester,
            initialAttemptId: capturedSubj.EnrollmentId);

        return rowBtn;
    }

    private UIElement BuildMasterChecklistHistoryRow(
        StudentDetailDto d,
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
        var grid = CreateMasterChecklistTableGrid(showStudentViewCol);

        var rail = new Border
        {
            Width = 3,
            Height = 18,
            CornerRadius = new CornerRadius(0, 2, 2, 0),
            Background = GetMasterSubjectRailBrush(liveHistory.Visibility, isEnrolled: true),
            Opacity = 0.55,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        Grid.SetColumn(rail, 0);
        grid.Children.Add(rail);

        var codeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Padding = new Thickness(10, 0, 0, 0),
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
            FontSize = 11,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(codeRow, 1);
        grid.Children.Add(codeRow);

        var titleFlow = new FlowWrapPanel { HorizontalSpacing = 5, VerticalSpacing = 2, VerticalAlignment = VerticalAlignment.Center };
        titleFlow.Children.Add(BuildMasterOutlineTag($"Take {takeNumber}", 10, semiBold: true));
        titleFlow.Children.Add(new TextBlock
        {
            Text = $"{subj.Title} · SY {history.SchoolYear ?? "—"} (Sem {history.Semester ?? semester})",
            FontSize = 11.5,
            FontStyle = Windows.UI.Text.FontStyle.Italic,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(titleFlow, 2);
        grid.Children.Add(titleFlow);

        var isCollege = ChecklistGwa.IsCollegeStudentType(d.StudentType);
        var policy = StudentManagementService.ToChecklistPolicy(d.GradingConfig);
        var histClass = string.IsNullOrWhiteSpace(history.Classification) ? subj.Classification : history.Classification;
        var displayedUnits = ChecklistGwa.DisplayUnits(subj.Units, history.Grade, history.GradeSymbol, history.GradeOutcome, null, histClass, isCollege, policy);
        var failedUnits = isCollege && ChecklistGwa.IsFailed(history.Grade, history.GradeSymbol, history.GradeOutcome, null, histClass, policy);
        var unitsTb = new TextBlock
        {
            Text = $"{displayedUnits:0.#}",
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = failedUnits ? BrushOf("KoDangerBrush") : BrushOf("TextFillColorSecondaryBrush"),
        };
        Grid.SetColumn(unitsTb, 3);
        grid.Children.Add(unitsTb);

        var classBadge = BuildMasterClassificationBadge(history.Classification, compact: true);
        Grid.SetColumn(classBadge, 4);
        grid.Children.Add(classBadge);

        var remTb = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(history.Remarks) ? "No remarks" : history.Remarks,
            FontSize = 11,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(remTb, 5);
        grid.Children.Add(remTb);

        var histGrade = !string.IsNullOrWhiteSpace(history.GradeSymbol) ? history.GradeSymbol : history.Grade;
        var gradeCell = HasMasterDisplayGrade(histGrade)
            ? new TextBlock
            {
                Text = histGrade,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
                Foreground = MasterGradePasses(history.Grade, history.GradeSymbol, history.GradeOutcome, histClass, d.GradingConfig)
                    ? BrushOf("KoSuccessBrush")
                    : BrushOf("KoDangerBrush"),
                Opacity = 0.85,
            }
            : new TextBlock
            {
                Text = "—",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
            };
        Grid.SetColumn(gradeCell, 6);
        grid.Children.Add(gradeCell);

        if (showStudentViewCol)
        {
            var visBadge = BuildMasterVisibilityBadge(liveHistory.Visibility, isEnrolled: true);
            Grid.SetColumn(visBadge, 7);
            grid.Children.Add(visBadge);
        }

        var rowBtn = new Button
        {
            Style = (Style)Resources["KoChecklistRowButtonStyle"],
            Background = BrushOf("KoSurfaceSubtleBrush"),
            Padding = new Thickness(0, 6, 13, 6),
            BorderThickness = isLastRow ? new Thickness(0) : new Thickness(0, 0, 0, 1),
            Content = grid,
        };
        AutomationProperties.SetName(rowBtn, $"Checklist {subj.Code} Take {takeNumber}");
        var capturedSubj = liveSubj;
        var capturedAttemptId = liveHistory.Id;
        rowBtn.Click += async (_, _) => await OpenMasterChecklistSubjectEditorAsync(
            capturedSubj,
            year,
            semester,
            initialAttemptId: capturedAttemptId);

        return rowBtn;
    }

    private void RenderMasterNonCreditedSubjects(StudentDetailDto d, bool isTrashed)
    {
        MasterChecklistNonCreditedPanel.Children.Clear();
        var items = d.NonCreditedSubjects ?? [];
        if (items.Count == 0)
        {
            MasterChecklistNonCreditedCard.Visibility = Visibility.Collapsed;
            return;
        }

        MasterChecklistNonCreditedCard.Visibility = Visibility.Visible;
        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var nc in items)
        {
            var row = new Grid
            {
                Padding = new Thickness(10, 7, 10, 7),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                CornerRadius = new CornerRadius(6),
                ColumnSpacing = 10,
            };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            var codeTitle = JoinNonEmpty(" · ", nc.ExternalSubjectCode, nc.ExternalSubjectTitle);
            left.Children.Add(new TextBlock { Text = codeTitle, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            left.Children.Add(new TextBlock
            {
                Text = JoinNonEmpty(" · ", nc.SchoolName, nc.SchoolYear, nc.ExternalSubjectUnits.HasValue ? $"{nc.ExternalSubjectUnits:0.#}u" : null, nc.Remarks),
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

            var gradeTb = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(nc.Grade) ? "—" : nc.Grade,
                FontFamily = mono,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var delBtn = new Button
            {
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11,
                Content = "Remove",
                Foreground = BrushOf("KoDangerBrush"),
                IsEnabled = !isTrashed,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var capturedId = nc.Id;
            var capturedName = codeTitle;
            delBtn.Click += async (_, _) =>
            {
                if (!await ActionModalHelper.ConfirmAsync(
                    XamlRoot,
                    "Remove Non-Credited Subject?",
                    $"Remove \"{capturedName}\" from {d.FullName}'s external subject records?",
                    "Remove",
                    isDanger: true))
                {
                    return;
                }

                var r = await _studentService.RemoveSubjectEnrollmentAsync(d.Id, capturedId);
                SetActionInfoBarOnly(
                    r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error,
                    r.IsSuccess ? (r.Data ?? "Removed non-credited subject.") : (r.ErrorMessage ?? "Could not remove subject."));
                if (r.IsSuccess)
                {
                    await EnsureMasterChecklistHydratedAsync(forceRefresh: true);
                }
            };

            Grid.SetColumn(left, 0);
            Grid.SetColumn(gradeTb, 1);
            Grid.SetColumn(delBtn, 2);
            row.Children.Add(left);
            row.Children.Add(gradeTb);
            row.Children.Add(delBtn);
            MasterChecklistNonCreditedPanel.Children.Add(row);
        }
    }

    private UIElement BuildMasterVisibilityGuidanceCard(StudentDetailDto d, int needsPublishCount, int awaitingClearanceCount, bool hasBlockingHold)
    {
        var isDanger = hasBlockingHold;
        var bg = BrushOf(isDanger ? "KoDangerSoftBrush" : "KoWarningSoftBrush");
        var fg = BrushOf(isDanger ? "KoDangerBrush" : "KoWarningBrush");
        var title = hasBlockingHold
            ? "Student grades are hidden by an active blocking hold"
            : needsPublishCount > 0
                ? $"{needsPublishCount} saved grade{(needsPublishCount == 1 ? " is" : "s are")} unpublished (hidden from student)"
                : $"{awaitingClearanceCount} grade{(awaitingClearanceCount == 1 ? " is" : "s are")} waiting on semester clearance";
        var body = hasBlockingHold
            ? "Open Full Profile to release the blocking hold in the Active Holds sidebar card."
            : needsPublishCount > 0
                ? "Click Open Full Profile to Publish / Force Publish in the unified Grade Visibility card — or disable Manual Publish in Settings → Grading & Release."
                : "Click Open Full Profile to Approve Clearance for this term — or disable Clearance Required in Settings → Grading & Release.";

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2 };
        left.Children.Add(new TextBlock { Text = title, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = fg, TextWrapping = TextWrapping.Wrap });
        left.Children.Add(new TextBlock { Text = body, FontSize = 11, Foreground = BrushOf("TextFillColorPrimaryBrush"), TextWrapping = TextWrapping.Wrap });
        grid.Children.Add(left);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        var openActionDeckBtn = new Button
        {
            Height = 26,
            Padding = new Thickness(9, 0, 9, 0),
            Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"],
            Content = new TextBlock { Text = "Review & Publish \u2192", FontSize = 11, FontWeight = FontWeights.SemiBold },
        };
        var capturedStudentId = d.Id;
        openActionDeckBtn.Click += (_, _) => NavigateToStudentDetail(capturedStudentId, "checklist");
        actions.Children.Add(openActionDeckBtn);

        var cfgBtn = new Button { Height = 26, Padding = new Thickness(9, 0, 9, 0), Content = new TextBlock { Text = "Policy", FontSize = 11 } };
        cfgBtn.Click += (_, _) => App.MainWindowInstance?.OpenPageInTab("settings", typeof(SettingsPage), "grading", "Grading & Release Policy", "\uE713", forceNewTab: false);
        actions.Children.Add(cfgBtn);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        return new Border
        {
            Padding = new Thickness(12, 9, 12, 9),
            CornerRadius = new CornerRadius(6),
            Background = bg,
            BorderBrush = fg,
            BorderThickness = new Thickness(1),
            Child = grid,
        };
    }

    private UIElement BuildMasterGwaSummaryBar(
        string label,
        ChecklistGwaSummary stats,
        IReadOnlyList<StudentChecklistSubjectDto> subjectsForBreakdown,
        GradingPolicyConfigDto? config)
    {
        var outer = new Grid { ColumnSpacing = 10 };
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var policy = StudentManagementService.ToChecklistPolicy(config);
        var flow = new FlowWrapPanel { HorizontalSpacing = 12, VerticalSpacing = 4, VerticalAlignment = VerticalAlignment.Center };
        flow.Children.Add(new TextBlock { Text = label, FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var gwaCluster = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        gwaCluster.Children.Add(new TextBlock { Text = "GWA", FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        gwaCluster.Children.Add(new TextBlock
        {
            Text = FormatMasterChecklistGwa(stats.Gwa, stats.DecimalPlaces),
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Style = (Style)Application.Current.Resources["KoMonoTextStyle"],
            Foreground = GetMasterGwaToneBrush(stats.Gwa, config),
            VerticalAlignment = VerticalAlignment.Center,
        });
        ToolTipService.SetToolTip(gwaCluster, ChecklistGwa.BuildFormulaTooltip(policy));
        flow.Children.Add(gwaCluster);

        flow.Children.Add(new TextBlock { Text = $"{stats.GradedCount}/{stats.TotalCount} subjects graded", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        flow.Children.Add(new TextBlock { Text = $"{stats.EarnedUnits:0.##}/{stats.TotalUnits:0.##} units earned", FontSize = 11.5, Foreground = BrushOf("TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center });
        if (stats.ExcludedFromGwaCount > 0)
        {
            var exclPill = BuildMasterChecklistIconBadge(null, $"{stats.ExcludedFromGwaCount} excl. from GWA", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush"));
            ToolTipService.SetToolTip(exclPill, "Click 'How it's calculated' to see which subjects are excluded by your school's Grading Policy.");
            flow.Children.Add(exclPill);
        }

        outer.Children.Add(flow);
        var breakdownBtn = BuildMasterGwaBreakdownButton(label, subjectsForBreakdown, config, compact: false);
        Grid.SetColumn(breakdownBtn, 1);
        outer.Children.Add(breakdownBtn);
        return outer;
    }

    private Button BuildMasterGwaBreakdownButton(
        string title,
        IReadOnlyList<StudentChecklistSubjectDto> subjects,
        GradingPolicyConfigDto? config,
        bool compact)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new FontIcon { Glyph = "\uE8EF", FontSize = compact ? 10 : 11, Foreground = BrushOf("KoBrandAccentTextBrush") });
        content.Children.Add(new TextBlock
        {
            Text = compact ? "Breakdown" : "How it's calculated",
            FontSize = compact ? 10.5 : 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("KoBrandAccentTextBrush"),
        });

        var btn = new Button
        {
            Height = compact ? 23 : 26,
            Padding = compact ? new Thickness(7, 0, 7, 0) : new Thickness(9, 0, 9, 0),
            Background = ChecklistTransparentBrush,
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            VerticalAlignment = VerticalAlignment.Center,
            Content = content,
        };
        AutomationProperties.SetName(btn, $"View GWA calculation breakdown for {title}");
        var capturedSubjects = subjects;
        btn.Click += async (_, _) =>
        {
            if (XamlRoot is null) return;
            await GwaBreakdownDialog.ShowAsync(
                xamlRoot: XamlRoot,
                theme: ActualTheme,
                brushSource: this,
                title: title,
                subjects: capturedSubjects,
                gradingConfig: config,
                canConfigurePolicy: true);
        };
        return btn;
    }

    private static Grid CreateMasterChecklistTableGrid(bool showStudentViewCol)
    {
        var grid = new Grid { ColumnSpacing = 9 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 155 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        if (showStudentViewCol)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
        }
        return grid;
    }

    private void AddMasterChecklistHeaderCell(Grid headerGrid, int col, string text, HorizontalAlignment alignment = HorizontalAlignment.Left)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = BrushOf("TextFillColorSecondaryBrush"),
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(tb, col);
        headerGrid.Children.Add(tb);
    }

    private bool MatchesMasterChecklistFilter(StudentChecklistSubjectDto subj)
    {
        if (!string.IsNullOrWhiteSpace(_masterChecklistSearch))
        {
            var q = _masterChecklistSearch;
            if (!(subj.Code?.Contains(q, StringComparison.OrdinalIgnoreCase) == true
                || subj.Title?.Contains(q, StringComparison.OrdinalIgnoreCase) == true))
            {
                return false;
            }
        }

        if (_masterChecklistFilter == "all") return true;
        if (!subj.IsEnrolled || subj.Visibility is null) return false;
        var state = (subj.Visibility.State ?? string.Empty).ToLowerInvariant();
        return _masterChecklistFilter switch
        {
            "needs_publish" => state is "draft" or "unpublished" or "modified",
            "awaiting_clearance" => state is "awaiting_clearance" or "blocked_by_hold",
            "missing_grade" => state is "no_grade" or "in_progress",
            "visible" => state == "visible",
            _ => true,
        };
    }

    private static StudentChecklistSubjectDto ToMasterStudentPreviewSubject(StudentChecklistSubjectDto subj)
    {
        var vis = subj.Visibility;
        var visible = vis?.IsVisibleToStudent == true;
        var (studentGrade, studentSymbol) = ChecklistGwa.PublishedGrade(visible, vis?.StudentGrade, vis?.StudentGradeSymbol);
        var studentOutcome = visible ? vis?.StudentGradeOutcome : null;
        var hasGrade = HasMasterDisplayGrade(studentSymbol ?? studentGrade);
        var previewStatus = !subj.IsEnrolled
            ? "Not Completed"
            : hasGrade ? "Completed" : "In Progress";

        var previewHistory = (subj.History ?? []).Select(h =>
        {
            var hVis = h.Visibility;
            var hVisible = hVis?.IsVisibleToStudent == true;
            var (hGrade, hSymbol) = ChecklistGwa.PublishedGrade(hVisible, hVis?.StudentGrade, hVis?.StudentGradeSymbol);
            return h with
            {
                Grade = hGrade,
                GradeSymbol = hSymbol,
                GradeOutcome = hVisible ? hVis?.StudentGradeOutcome : null,
                GradeQualityPoints = hVisible ? h.GradeQualityPoints : null,
            };
        }).ToList();

        return subj with
        {
            Status = previewStatus,
            Grade = studentGrade,
            GradeSymbol = studentSymbol,
            GradeOutcome = studentOutcome,
            GradeQualityPoints = visible ? subj.GradeQualityPoints : null,
            History = previewHistory,
        };
    }

    private static string GetMasterChecklistYearLabel(int year, string? studentType)
    {
        if (string.Equals(studentType, "shs", StringComparison.OrdinalIgnoreCase) || year >= 11)
        {
            return $"Grade {year}";
        }
        return year switch
        {
            1 => "1st Year",
            2 => "2nd Year",
            3 => "3rd Year",
            4 => "4th Year",
            5 => "5th Year",
            _ => $"Year {year}",
        };
    }

    private static string GetMasterChecklistSemesterLabel(int sem) => sem switch
    {
        1 => "1st Semester",
        2 => "2nd Semester",
        3 => "Summer",
        _ => $"Semester {sem}",
    };

    private static string FormatMasterChecklistGwa(double? gwa, int decimalPlaces = 2)
    {
        if (!gwa.HasValue) return "—";
        var places = Math.Clamp(decimalPlaces, 0, 6);
        var format = places == 0 ? "0" : $"0.{new string('0', places)}";
        return gwa.Value.ToString(format, CultureInfo.InvariantCulture);
    }

    private Brush GetMasterGwaToneBrush(double? gwa, GradingPolicyConfigDto? config)
    {
        if (!gwa.HasValue) return BrushOf("TextFillColorSecondaryBrush");
        return StudentManagementService.IsPassingGrade(gwa.Value.ToString(CultureInfo.InvariantCulture), config)
            ? BrushOf("KoSuccessBrush")
            : BrushOf("KoDangerBrush");
    }

    private static bool HasMasterDisplayGrade(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() != "-" && value.Trim() != "—";

    private static bool MasterGradePasses(string? grade, string? symbol, string? outcome, string? classification, GradingPolicyConfigDto? config) =>
        ChecklistGwa.IsPassing(grade, symbol, outcome, null, classification, StudentManagementService.ToChecklistPolicy(config));

    private FrameworkElement BuildMasterClassificationBadge(string? classification, bool compact)
    {
        var normalized = string.IsNullOrWhiteSpace(classification) ? "internal" : classification.Trim().ToLowerInvariant();
        if (normalized == "internal")
        {
            return new TextBlock
            {
                Text = "Internal",
                FontSize = compact ? 10.5 : 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var (label, bg, fg) = normalized switch
        {
            "credited" => ("Credited", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush")),
            "non_credited" => ("Non-credited", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush")),
            _ => (classification!.Trim(), BrushOf("KoInfoSoftBrush"), BrushOf("KoInfoBrush")),
        };

        return new Border
        {
            Background = bg,
            CornerRadius = new CornerRadius(10),
            Padding = compact ? new Thickness(7, 1, 7, 2) : new Thickness(8, 2, 8, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = label, FontSize = compact ? 10 : 10.5, FontWeight = FontWeights.SemiBold, Foreground = fg },
        };
    }

    private Border BuildMasterGradeStatusBadge(StudentChecklistSubjectDto subj, GradingPolicyConfigDto? config)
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
            bg = ChecklistTransparentBrush;
            fg = BrushOf("KoSuccessBrush");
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
        else if (HasMasterDisplayGrade(displayGrade))
        {
            var resolved = ChecklistGwa.ResolveOutcome(subj.Grade, subj.GradeSymbol, subj.GradeOutcome, subj.Status, subj.Classification, StudentManagementService.ToChecklistPolicy(config));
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
                bg = ChecklistTransparentBrush;
                fg = BrushOf("KoSuccessBrush");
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
                bg = ChecklistTransparentBrush;
                fg = BrushOf("KoSuccessBrush");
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
            Child = new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = fg },
        };
    }

    private FrameworkElement BuildMasterVisibilityBadge(StudentSubjectVisibilityDto? visibility, bool isEnrolled)
    {
        if (!isEnrolled || visibility is null)
        {
            return new TextBlock
            {
                Text = "—",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorTertiaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var state = (visibility.State ?? string.Empty).ToLowerInvariant();
        var badge = state switch
        {
            "visible" => BuildMasterChecklistIconBadge("\uE7B3", "Visible", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"), BrushOf("KoSuccessBrush")),
            "modified" => BuildMasterChecklistIconBadge("\uE7BA", $"Sees {visibility.StudentGradeSymbol ?? visibility.StudentGrade ?? "old"}", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")),
            "blocked_by_hold" => BuildMasterChecklistIconBadge("\uEA18", "Blocked", ChecklistDangerSolidBgBrush, ChecklistWhiteBrush, null),
            "awaiting_clearance" => BuildMasterChecklistIconBadge("\uE72E", "Clearance", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"), BrushOf("KoWarningBrush")),
            "draft" or "unpublished" => BuildMasterChecklistIconBadge("\uED1A", "Draft · Hidden", BrushOf("KoSurfaceSubtleBrush"), BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoHairlineBorderBrush")),
            _ => BuildMasterChecklistIconBadge(null, "Not graded", ChecklistTransparentBrush, BrushOf("TextFillColorSecondaryBrush"), BrushOf("KoHairlineBorderBrush")),
        };

        if (!string.IsNullOrWhiteSpace(visibility.Reason))
        {
            ToolTipService.SetToolTip(badge, visibility.Reason);
        }
        return badge;
    }

    private static Border BuildMasterChecklistIconBadge(string? glyph, string text, Brush bg, Brush fg, Brush? borderBrush)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(glyph))
        {
            content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 9.5, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
        }
        content.Children.Add(new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = fg, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });

        return new Border
        {
            Background = bg,
            BorderBrush = borderBrush ?? ChecklistTransparentBrush,
            BorderThickness = new Thickness(borderBrush is not null ? 1 : 0),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Child = content,
        };
    }

    private Border BuildMasterOutlineTag(string text, double fontSize = 10, bool semiBold = false) => new()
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

    private void StyleMasterChecklistSegment(Button btn, TextBlock text, FontIcon? icon, bool isActive)
    {
        btn.Background = isActive ? BrushOf("KoSurfaceCardBrush") : ChecklistTransparentBrush;
        btn.BorderBrush = isActive ? BrushOf("KoHairlineBorderBrush") : ChecklistTransparentBrush;
        text.FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal;
        var fg = isActive ? BrushOf("TextFillColorPrimaryBrush") : BrushOf("TextFillColorSecondaryBrush");
        text.Foreground = fg;
        if (icon is not null) icon.Foreground = fg;
    }

    private void StyleMasterFilterChip(Button btn, bool active)
    {
        btn.Background = active ? BrushOf("KoPrimaryButtonBgBrush") : BrushOf("KoSurfaceCardBrush");
        btn.Foreground = active ? BrushOf("KoPrimaryButtonFgBrush") : BrushOf("TextFillColorPrimaryBrush");
        btn.BorderBrush = active ? ChecklistTransparentBrush : BrushOf("KoHairlineBorderBrush");
        btn.BorderThickness = new Thickness(active ? 0 : 1);
        btn.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        btn.FontSize = 11.5;
    }
}
