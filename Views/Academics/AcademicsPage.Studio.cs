using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Scheduling;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace KoAkademyDesktop.Views.Academics;

public sealed partial class AcademicsPage
{
    // ───────────────────────────────────────────────────────────────────────
    // DOCKED RIGHT DUAL-MODE CLASS STUDIO (Enroll & Cohort | Schedule & Rooms)
    // ───────────────────────────────────────────────────────────────────────

    private void ClassStudioToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeStudioClassId.HasValue)
        {
            CloseStudio();
            return;
        }

        if (_pageClasses.Count > 0)
        {
            OpenStudio(_pageClasses[0].NumericId, _studioMode);
        }
    }

    private void CloseStudioBtn_Click(object sender, RoutedEventArgs e) => CloseStudio();

    private void CloseStudio()
    {
        _activeStudioClassId = null;
        _editingScheduleId = null;
        ApplyStudioDockLayout(ActualWidth);
        ClassStudioToggleText.Text = "Class Studio";
        RenderLedgerRows();
    }

    private void OpenStudio(int classId, string mode)
    {
        if (!string.Equals(_viewMode, "ledger", StringComparison.OrdinalIgnoreCase))
        {
            SetViewMode("ledger");
        }

        _activeStudioClassId = classId;
        _studioMode = mode;
        _editingScheduleId = null;
        ApplyStudioDockLayout(ActualWidth);
        ClassStudioToggleText.Text = "Hide Studio";

        StudioInfoBar.IsOpen = false;
        StudioBatchResultText.Visibility = Visibility.Collapsed;
        ResetScheduleSlotForm();
        UpdateStudioModeButtons();
        RefreshStudioDisplay();
        RenderLedgerRows();

        if (mode == "enroll")
        {
            _ = EnsureRosterLoadedForStudioAsync(classId);
            if (_enrollSubMode == "search")
            {
                StudioStudentSearchBox.Focus(FocusState.Programmatic);
            }
        }
    }

    private async Task EnsureRosterLoadedForStudioAsync(int classId)
    {
        if (!_inlineRosterCache.ContainsKey(classId))
        {
            var res = await _classService.GetClassEnrollmentsAsync(classId);
            if (res.IsSuccess && res.Data is not null)
            {
                _inlineRosterCache[classId] = res.Data;
            }
        }
    }

    private void StudioEnrollTabBtn_Click(object sender, RoutedEventArgs e)
    {
        _studioMode = "enroll";
        UpdateStudioModeButtons();
        RefreshStudioDisplay();
    }

    private void StudioScheduleTabBtn_Click(object sender, RoutedEventArgs e)
    {
        _studioMode = "schedule";
        UpdateStudioModeButtons();
        RefreshStudioDisplay();
    }

    private void EnrollSearchSubBtn_Click(object sender, RoutedEventArgs e)
    {
        _enrollSubMode = "search";
        ApplySegmentedStyle(EnrollSearchSubBtn, true);
        ApplySegmentedStyle(EnrollBatchSubBtn, false);
        EnrollSearchSubPanel.Visibility = Visibility.Visible;
        EnrollBatchSubPanel.Visibility = Visibility.Collapsed;
    }

    private void EnrollBatchSubBtn_Click(object sender, RoutedEventArgs e)
    {
        _enrollSubMode = "batch";
        ApplySegmentedStyle(EnrollSearchSubBtn, false);
        ApplySegmentedStyle(EnrollBatchSubBtn, true);
        EnrollSearchSubPanel.Visibility = Visibility.Collapsed;
        EnrollBatchSubPanel.Visibility = Visibility.Visible;
    }

    private void UpdateStudioModeButtons()
    {
        var isEnroll = _studioMode == "enroll";
        ApplySegmentedStyle(StudioEnrollTabBtn, isEnroll);
        ApplySegmentedStyle(StudioScheduleTabBtn, !isEnroll);
        StudioEnrollPanel.Visibility = isEnroll ? Visibility.Visible : Visibility.Collapsed;
        StudioSchedulePanel.Visibility = !isEnroll ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StudioOpenDossierBtn_Click(object sender, RoutedEventArgs e)
    {
        var cls = GetActiveStudioClass();
        if (cls is not null) OpenClassDossierTab(cls);
    }

    private EnrichedClassRow? GetActiveStudioClass() =>
        _activeStudioClassId.HasValue
            ? _snapshot?.Classes.FirstOrDefault(c => c.NumericId == _activeStudioClassId.Value)
            : null;

    private void ShowStudioFeedback(string message, InfoBarSeverity severity)
    {
        StudioInfoBar.Message = message;
        StudioInfoBar.Severity = severity;
        StudioInfoBar.IsOpen = true;
        _feedback.Show(severity, message);
    }

    private void RefreshStudioDisplay()
    {
        var cls = GetActiveStudioClass();
        if (cls is null) return;

        StudioClassTitleText.Text = cls.RecordTitle;
        StudioClassMetaText.Text = $"{cls.SubjectTitle} · {cls.FacultyName}";
        StudioSeatsBadge.Text = cls.CapacityLabel;

        if (_studioMode == "schedule")
        {
            RenderStudioScheduleList(cls);
            RenderStudioMiniTimetable(cls);
        }
    }

    // ── Studio Mode 1a: Candidate Student Search & Quick Enroll ──

    private async void StudioStudentSearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;

        _candidateSearchCts?.Cancel();
        _candidateSearchCts = new CancellationTokenSource();
        var ct = _candidateSearchCts.Token;
        var q = sender.Text.Trim();

        if (q.Length < 2)
        {
            StudioCandidatesPanel.Children.Clear();
            StudioCandidatesHint.Text = "Type at least 2 characters to search students and enroll them into this section.";
            StudioCandidatesHint.Visibility = Visibility.Visible;
            return;
        }

        try
        {
            await Task.Delay(200, ct);
            StudioSearchProgress.Visibility = Visibility.Visible;
            var res = await _classService.SearchStudentsAsync(q, ct);
            if (ct.IsCancellationRequested) return;
            StudioSearchProgress.Visibility = Visibility.Collapsed;

            StudioCandidatesPanel.Children.Clear();
            if (!res.IsSuccess || res.Data is null || res.Data.Count == 0)
            {
                StudioCandidatesHint.Text = $"No students matching \"{q}\".";
                StudioCandidatesHint.Visibility = Visibility.Visible;
                return;
            }

            StudioCandidatesHint.Visibility = Visibility.Collapsed;
            var cls = GetActiveStudioClass();
            if (cls is null) return;

            var existingIds = _inlineRosterCache.TryGetValue(cls.NumericId, out var roster)
                ? new HashSet<int>(roster.Where(r => r.IsActive).Select(r => r.StudentId))
                : new HashSet<int>();

            foreach (var stu in res.Data.Take(12))
            {
                var sid = int.TryParse(stu.Id, out var parsed) ? parsed : 0;
                var alreadyHere = existingIds.Contains(sid);

                var card = new Border
                {
                    Padding = new Thickness(10, 8, 10, 8),
                    Background = BrushOf("KoSurfaceCardBrush"),
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                };

                var g = new Grid { ColumnSpacing = 8 };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, stu.FullName, q, fontSize: 12.5, baseWeight: FontWeights.SemiBold));
                info.Children.Add(new TextBlock
                {
                    Text = $"{stu.StudentId} · {stu.Program} · {stu.YearLevel}",
                    FontSize = 11,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                if (stu.ActiveHoldsCount > 0)
                {
                    info.Children.Add(CreateTagPill($"{stu.ActiveHoldsCount} Active Hold(s)", "KoWarningSoftBrush", "KoWarningBrush"));
                }
                Grid.SetColumn(info, 0);
                g.Children.Add(info);

                if (alreadyHere)
                {
                    var pill = CreateTagPill("Enrolled", "KoSuccessSoftBrush", "KoSuccessBrush");
                    Grid.SetColumn(pill, 1);
                    g.Children.Add(pill);
                }
                else if (sid > 0)
                {
                    var btn = new Button
                    {
                        Height = 28,
                        Padding = new Thickness(10, 0, 10, 0),
                        FontSize = 11.5,
                        Content = cls.IsFull ? "Overload" : "Enroll",
                        Style = (Style)Application.Current.Resources["KoPrimaryButtonStyle"],
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    var capturedStu = stu;
                    var capturedSid = sid;
                    btn.Click += async (_, _) =>
                    {
                        btn.IsEnabled = false;
                        var enrollRes = await _classService.EnrollStudentAsync(cls.NumericId, capturedSid);
                        btn.IsEnabled = true;
                        if (enrollRes.IsSuccess)
                        {
                            ShowStudioFeedback($"Enrolled {capturedStu.FullName} into {cls.RecordTitle}.", InfoBarSeverity.Success);
                            _inlineRosterCache.Remove(cls.NumericId);
                            await EnsureRosterLoadedForStudioAsync(cls.NumericId);
                            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
                            btn.Content = "Enrolled";
                            btn.IsEnabled = false;
                        }
                        else
                        {
                            ShowStudioFeedback(enrollRes.ErrorMessage ?? "Could not enroll student.", InfoBarSeverity.Error);
                        }
                    };
                    Grid.SetColumn(btn, 1);
                    g.Children.Add(btn);
                }

                card.Child = g;
                StudioCandidatesPanel.Children.Add(card);
            }
        }
        catch (TaskCanceledException)
        {
        }
    }

    // ── Studio Mode 1b: Batch IDs Cohort Intake ──

    private async void StudioBatchEnrollSubmitBtn_Click(object sender, RoutedEventArgs e)
    {
        var cls = GetActiveStudioClass();
        if (cls is null) return;

        var tokens = ParseIdentifiers(StudioBatchIdsBox.Text);
        if (tokens.Count == 0)
        {
            ShowStudioFeedback("Paste at least one Student ID or email address.", InfoBarSeverity.Warning);
            return;
        }

        StudioBatchEnrollSubmitBtn.IsEnabled = false;
        var remarks = StudioBatchRemarksBox.Text.Trim();
        var (enrolled, skipped, errors) = await EnrollTokensIntoClassesAsync(new[] { cls }, tokens, remarks);
        StudioBatchEnrollSubmitBtn.IsEnabled = true;

        StudioBatchResultText.Text = $"Batch complete: {enrolled} enrolled · {skipped} already enrolled/not found · {errors} failed.";
        StudioBatchResultText.Visibility = Visibility.Visible;
        ShowStudioFeedback(StudioBatchResultText.Text, errors > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);

        if (enrolled > 0)
        {
            StudioBatchIdsBox.Text = string.Empty;
            _inlineRosterCache.Remove(cls.NumericId);
            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
        }
    }

    private async Task<(int Enrolled, int Skipped, int Errors)> EnrollTokensIntoClassesAsync(
        IReadOnlyList<EnrichedClassRow> targets,
        IReadOnlyList<string> tokens,
        string? remarks)
    {
        int enrolled = 0, skipped = 0, errors = 0;

        foreach (var token in tokens)
        {
            var searchRes = await _classService.SearchStudentsAsync(token);
            if (!searchRes.IsSuccess || searchRes.Data is null || searchRes.Data.Count == 0)
            {
                skipped++;
                continue;
            }

            var match = searchRes.Data.FirstOrDefault(s =>
                string.Equals(s.StudentId, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Email, token, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Id, token, StringComparison.OrdinalIgnoreCase))
                ?? searchRes.Data[0];

            if (!int.TryParse(match.Id, out var sid) || sid <= 0)
            {
                skipped++;
                continue;
            }

            foreach (var cls in targets)
            {
                var r = await _classService.EnrollStudentAsync(cls.NumericId, sid, remarks);
                if (r.IsSuccess) enrolled++;
                else if ((r.ErrorMessage ?? string.Empty).Contains("already enrolled", StringComparison.OrdinalIgnoreCase)) skipped++;
                else errors++;
            }
        }

        return (enrolled, skipped, errors);
    }

    // ── Studio Mode 2: Schedule & Rooms Editor ──

    private void RenderStudioScheduleList(EnrichedClassRow cls)
    {
        StudioSlotsListPanel.Children.Clear();
        StudioScheduledHoursText.Text = $"{cls.ScheduledHours:0.#}h / wk";

        if (cls.Schedules.Count == 0)
        {
            StudioSlotsListPanel.Children.Add(new Border
            {
                Padding = new Thickness(12, 10, 12, 10),
                Background = BrushOf("KoSurfaceCardBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Child = new TextBlock
                {
                    Text = "No weekly meeting slots scheduled yet. Add a slot below.",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            });
            return;
        }

        foreach (var slot in cls.Schedules)
        {
            var card = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                Background = BrushOf("KoSurfaceCardBrush"),
                BorderBrush = BrushOf(_editingScheduleId.HasValue && slot.Id == _editingScheduleId.Value.ToString()
                    ? "KoBrandAccentBrush"
                    : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
            };
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2 };
            left.Children.Add(new TextBlock
            {
                Text = $"{slot.Day} · {slot.TimeRange ?? $"{slot.StartTime24}–{slot.EndTime24}"}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
            });
            left.Children.Add(new TextBlock
            {
                Text = slot.IsOnline ? (slot.DeliveryMode ?? "Online") : $"{slot.RoomName ?? "Room TBA"} · {slot.DeliveryMode ?? "Face to Face"}",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var capturedSlot = slot;
            if (int.TryParse(slot.Id, out var slotId) && slotId > 0)
            {
                var editBtn = new Button { Width = 26, Height = 26, Padding = new Thickness(0), Content = SemanticIconHelper.CreateIcon("\uE70F", SemanticIconTone.Amber, 11) };
                ToolTipService.SetToolTip(editBtn, "Edit slot");
                editBtn.Click += (_, _) => BeginEditScheduleSlot(capturedSlot, slotId);
                btns.Children.Add(editBtn);

                var delBtn = new Button { Width = 26, Height = 26, Padding = new Thickness(0), Content = new FontIcon { FontSize = 11, Glyph = "\uE74D", Foreground = BrushOf("KoDangerBrush") } };
                ToolTipService.SetToolTip(delBtn, "Delete slot");
                delBtn.Click += async (_, _) =>
                {
                    if (!await ActionModalHelper.ConfirmAsync(
                        XamlRoot,
                        "Delete Schedule Slot?",
                        $"Remove the {capturedSlot.Day} ({capturedSlot.TimeRange ?? $"{capturedSlot.StartTime24}–{capturedSlot.EndTime24}"}) meeting slot from {cls.RecordTitle}?",
                        "Delete Slot",
                        isDanger: true))
                    {
                        return;
                    }

                    await ActionModalHelper.RunButtonBusyAsync(delBtn, "", async () =>
                    {
                        using var progress = _feedback.BeginProgress("Removing Slot", $"Deleting {capturedSlot.Day} slot...");
                        var r = await _classService.DeleteScheduleSlotAsync(slotId, cls.NumericId);
                        if (r.IsSuccess)
                        {
                            const string ok = "Schedule slot removed.";
                            progress.CompleteSuccess("Slot Removed", ok);
                            StudioInfoBar.Message = ok;
                            StudioInfoBar.Severity = InfoBarSeverity.Success;
                            StudioInfoBar.IsOpen = true;
                            ResetScheduleSlotForm();
                            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
                        }
                        else
                        {
                            var err = r.ErrorMessage ?? "Could not remove slot.";
                            progress.CompleteError("Delete Failed", err);
                            StudioInfoBar.Message = err;
                            StudioInfoBar.Severity = InfoBarSeverity.Error;
                            StudioInfoBar.IsOpen = true;
                        }
                    });
                };
                btns.Children.Add(delBtn);
            }
            Grid.SetColumn(btns, 1);
            g.Children.Add(btns);

            card.Child = g;
            StudioSlotsListPanel.Children.Add(card);
        }
    }

    private void BeginEditScheduleSlot(CampusScheduleSlotDto slot, int slotId)
    {
        _editingScheduleId = slotId;
        StudioSlotFormTitle.Text = "Edit Schedule Slot";
        SlotSaveButton.Content = "Save Slot Changes";
        StudioSlotCancelEditBtn.Visibility = Visibility.Visible;

        SelectComboByTag(SlotDayCombo, ScheduleConflictEngine.NormalizeDay(slot.Day));
        SelectComboByTag(SlotDeliveryCombo, string.IsNullOrWhiteSpace(slot.DeliveryModeRaw) ? "face_to_face" : slot.DeliveryModeRaw);
        SlotStartBox.Text = string.IsNullOrWhiteSpace(slot.StartTime24) ? "09:00" : slot.StartTime24[..Math.Min(5, slot.StartTime24.Length)];
        SlotEndBox.Text = string.IsNullOrWhiteSpace(slot.EndTime24) ? "10:30" : slot.EndTime24[..Math.Min(5, slot.EndTime24.Length)];
        SelectComboByTag(SlotRoomCombo, slot.RoomId ?? string.Empty);
        SlotRoomCombo.IsEnabled = !slot.IsOnline;

        var cls = GetActiveStudioClass();
        if (cls is not null) RenderStudioScheduleList(cls);
    }

    private void StudioSlotCancelEditBtn_Click(object sender, RoutedEventArgs e)
    {
        ResetScheduleSlotForm();
        var cls = GetActiveStudioClass();
        if (cls is not null) RenderStudioScheduleList(cls);
    }

    private void ResetScheduleSlotForm()
    {
        _editingScheduleId = null;
        StudioSlotFormTitle.Text = "Add Schedule Slot";
        SlotSaveButton.Content = "Add Schedule Slot";
        StudioSlotCancelEditBtn.Visibility = Visibility.Collapsed;
        SlotForceCheckBox.IsChecked = false;
    }

    private void SlotDeliveryCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SlotRoomCombo is null) return;
        var raw = (SlotDeliveryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "face_to_face";
        SlotRoomCombo.IsEnabled = !raw.Contains("online", StringComparison.OrdinalIgnoreCase);
    }

    private async void SlotSaveButton_Click(object sender, RoutedEventArgs e)
    {
        var cls = GetActiveStudioClass();
        if (cls is null) return;

        var day = (SlotDayCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Monday";
        var delivery = (SlotDeliveryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "face_to_face";
        var start = SlotStartBox.Text.Trim();
        var end = SlotEndBox.Text.Trim();
        var isOnline = delivery.Contains("online", StringComparison.OrdinalIgnoreCase);
        var roomTag = (SlotRoomCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        int? roomId = (!isOnline && int.TryParse(roomTag, out var rid) && rid > 0) ? rid : null;
        var force = SlotForceCheckBox.IsChecked == true;

        var startMin = ScheduleConflictEngine.ParseTimeToMinutes(start);
        var endMin = ScheduleConflictEngine.ParseTimeToMinutes(end);
        if (startMin < 0 || endMin <= startMin)
        {
            ShowStudioFeedback("Enter valid 24-hour times (HH:mm) where End is after Start.", InfoBarSeverity.Warning);
            return;
        }

        // Normalize to HH:mm for Laravel date_format:H:i
        var start24 = $"{startMin / 60:00}:{startMin % 60:00}";
        var end24 = $"{endMin / 60:00}:{endMin % 60:00}";

        SlotSaveButton.IsEnabled = false;
        ApiResult<CampusScheduleSlotDto> res;
        if (_editingScheduleId.HasValue)
        {
            res = await _classService.UpdateScheduleSlotAsync(
                _editingScheduleId.Value,
                cls.NumericId,
                new UpdateClassScheduleRequest(day, start24, end24, roomId, delivery, "published", force));
        }
        else
        {
            res = await _classService.AddScheduleSlotAsync(
                new StoreClassScheduleRequest(cls.NumericId, day, start24, end24, roomId, delivery, "published", force));
        }
        SlotSaveButton.IsEnabled = true;

        if (res.IsSuccess)
        {
            ShowStudioFeedback(_editingScheduleId.HasValue ? "Schedule slot updated." : "Schedule slot added.", InfoBarSeverity.Success);
            ResetScheduleSlotForm();
            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
        }
        else
        {
            ShowStudioFeedback(res.ErrorMessage ?? "Could not save schedule slot.", InfoBarSeverity.Error);
        }
    }

    private void RenderStudioMiniTimetable(EnrichedClassRow cls)
    {
        var inputs = new List<TimetableSubjectInput>();

        // 1. Selected class's own slots (Palette 0)
        if (cls.Schedules.Count > 0)
        {
            inputs.Add(ToTimetableInput(cls.Id, cls.SubjectCode, cls.SubjectTitle, cls.Section, cls.FacultyName, cls.Schedules, 0));
        }

        // 2. Overlay busy slots in the same room or for the same faculty (Palette 4/5)
        var busyOther = (_snapshot?.CampusSchedules ?? [])
            .Where(s => !string.Equals(s.ClassId, cls.Id, StringComparison.OrdinalIgnoreCase) && s.IsActiveSlot)
            .Where(s =>
                (!cls.IsOnline && cls.PrimaryRoomId.HasValue && s.RoomId == cls.PrimaryRoomId.Value.ToString())
                || (!cls.NeedsFaculty && string.Equals(s.FacultyName, cls.FacultyName, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(s => s.ClassId, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .ToList();

        var palette = 2;
        foreach (var grp in busyOther)
        {
            var f = grp.First();
            inputs.Add(ToTimetableInput(grp.Key, f.SubjectCode ?? "BUSY", f.SubjectTitle ?? "Occupied", f.Section ?? "", f.FacultyName ?? "", grp.ToList(), palette++));
        }

        StudioTimetableControl.SetSubjects(inputs);
    }

    private static TimetableSubjectInput ToTimetableInput(
        string key,
        string code,
        string title,
        string section,
        string faculty,
        List<CampusScheduleSlotDto> slots,
        int paletteIndex)
    {
        var dtoSlots = slots.Select(s => new ScheduleSlotDto(
            Day: ScheduleConflictEngine.NormalizeDay(s.Day),
            StartTime: s.StartTime24 ?? s.StartTime ?? string.Empty,
            EndTime: s.EndTime24 ?? s.EndTime ?? string.Empty,
            TimeRange: s.TimeRange,
            Room: s.RoomName,
            DeliveryMode: s.DeliveryModeRaw,
            DeliveryLabel: s.DeliveryMode,
            IsOnline: s.IsOnline,
            ChecksTimeConflicts: s.IsActiveSlot && !s.IsOnline)).ToList();

        return new TimetableSubjectInput(key, code, title, section, faculty, dtoSlots, paletteIndex);
    }

    // ───────────────────────────────────────────────────────────────────────
    // VIEW 3: PARALLEL SECTION REBALANCER STUDIO (SectionRebalancerStudio Parity)
    // ───────────────────────────────────────────────────────────────────────

    private void OpenInSectionStudio(EnrichedClassRow cls)
    {
        _sectionStudioSubjectCode = cls.SubjectCode;
        _suppressFilterEvents = true;
        SelectComboByTag(SectionSubjectPicker, cls.SubjectCode);
        _suppressFilterEvents = false;
        SetViewMode("studio");
    }

    private void SectionSubjectPicker_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || !IsLoaded) return;
        _sectionStudioSubjectCode = (SectionSubjectPicker.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        _stagedMoves.Clear();
        RenderSectionStudio();
    }

    private async void RenderSectionStudio()
    {
        SectionColumnsPanel.Children.Clear();
        if (_snapshot is null || string.IsNullOrWhiteSpace(_sectionStudioSubjectCode)) return;

        var sections = _snapshot.Classes
            .Where(c => string.Equals(c.SubjectCode, _sectionStudioSubjectCode, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.EnrolledCount)
            .ThenBy(c => c.Section, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (sections.Count == 0) return;

        var visibleSections = sections.Take(8).ToList();
        var totalEnrolled = sections.Sum(s => s.EnrolledCount);
        var totalCap = sections.Sum(s => s.Capacity);
        SectionStudioSummaryTitle.Text = $"{sections[0].SubjectCode} — {sections[0].SubjectTitle} ({sections.Count} parallel {(sections.Count == 1 ? "section" : "sections")})";
        SectionStudioSummarySub.Text =
            (sections.Count > 8 ? $"Showing top 8 of {sections.Count} sections · " : string.Empty)
            + $"Total seats: {totalEnrolled:N0} / {totalCap:N0} ({(totalCap > 0 ? Math.Round((double)totalEnrolled / totalCap * 100) : 0)}%) · Stage moves across sibling sections and apply in one batch.";

        UpdateStagedMovesUi();

        // Ensure rosters for visible sibling sections are loaded (throttled to 4 concurrent calls)
        var missing = visibleSections.Where(s => !_inlineRosterCache.ContainsKey(s.NumericId)).ToList();
        if (missing.Count > 0)
        {
            SectionColumnsPanel.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                Padding = new Thickness(12, 24, 12, 24),
                Children = { new ProgressRing { Width = 20, Height = 20, IsActive = true }, new TextBlock { Text = $"Loading {missing.Count} parallel section roster(s)...", VerticalAlignment = VerticalAlignment.Center } },
            });

            using var gate = new SemaphoreSlim(4);
            var tasks = missing.Select(async s =>
            {
                await gate.WaitAsync();
                try
                {
                    var r = await _classService.GetClassEnrollmentsAsync(s.NumericId);
                    return (s.NumericId, Data: r.IsSuccess && r.Data is not null ? r.Data : new List<ClassEnrollmentResourceDto>());
                }
                finally
                {
                    gate.Release();
                }
            });
            var loaded = await Task.WhenAll(tasks);
            foreach (var (cid, data) in loaded)
            {
                _inlineRosterCache[cid] = data;
            }

            if (_viewMode != "studio") return;
            SectionColumnsPanel.Children.Clear();
        }

        string[] accentKeys = ["KoBrandAccentBrush", "KoSuccessBrush", "KoInfoBrush", "KoWarningBrush", "KoDangerBrush"];

        for (var i = 0; i < visibleSections.Count; i++)
        {
            var sec = visibleSections[i];
            var accentKey = accentKeys[i % accentKeys.Length];
            var baseRoster = _inlineRosterCache.TryGetValue(sec.NumericId, out var br)
                ? br.Where(r => r.IsActive).ToList()
                : [];

            var outgoingIds = new HashSet<int>(_stagedMoves.Where(m => m.FromClassId == sec.NumericId).Select(m => m.EnrollmentId));
            var incoming = _stagedMoves.Where(m => m.ToClassId == sec.NumericId).ToList();
            var projectedCount = Math.Max(0, baseRoster.Count - outgoingIds.Count + incoming.Count);
            var projectedPct = sec.Capacity > 0 ? Math.Clamp((double)projectedCount / sec.Capacity * 100.0, 0, 100) : 0;

            var colCard = new Border
            {
                Width = 340,
                Background = BrushOf("KoSurfaceCardBrush"),
                BorderBrush = BrushOf("KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
            };
            var colStack = new StackPanel { Spacing = 0 };

            // Color Top Accent Bar
            colStack.Children.Add(new Border
            {
                Height = 4,
                Background = BrushOf(accentKey),
                CornerRadius = new CornerRadius(10, 10, 0, 0),
            });

            // Header
            var hdr = new StackPanel { Padding = new Thickness(13, 11, 13, 10), Spacing = 6 };
            var hdrTop = new Grid();
            hdrTop.Children.Add(new TextBlock { Text = $"Section {sec.Section}", FontSize = 15, FontWeight = FontWeights.Bold });
            var countPill = CreateTagPill($"{projectedCount} / {sec.Capacity}", projectedCount > sec.Capacity ? "KoDangerSoftBrush" : "KoSurfaceSubtleBrush", projectedCount > sec.Capacity ? "KoDangerBrush" : "TextFillColorPrimaryBrush", isMono: true);
            countPill.HorizontalAlignment = HorizontalAlignment.Right;
            hdrTop.Children.Add(countPill);
            hdr.Children.Add(hdrTop);

            hdr.Children.Add(new TextBlock
            {
                Text = $"{sec.FacultyName} · {sec.RoomName}",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            hdr.Children.Add(new TextBlock
            {
                Text = sec.Base.ScheduleSummary,
                FontFamily = MonoFont,
                FontSize = 10.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            hdr.Children.Add(EnterpriseVisualHelper.CreateMiniBar(this, projectedPct, projectedCount > sec.Capacity ? "KoDangerBrush" : accentKey, width: 312));

            // Search box inside section column
            var secSearch = new TextBox
            {
                Height = 28,
                FontSize = 11.5,
                PlaceholderText = "Filter students in section...",
                Text = _sectionSearchTerms.TryGetValue(sec.NumericId, out var term) ? term : string.Empty,
            };
            var capturedSecId = sec.NumericId;
            secSearch.TextChanged += (_, _) =>
            {
                _sectionSearchTerms[capturedSecId] = secSearch.Text;
                RenderSectionStudio();
            };
            hdr.Children.Add(secSearch);
            colStack.Children.Add(hdr);

            colStack.Children.Add(new Border { Height = 1, Background = BrushOf("KoHairlineBorderBrush") });

            // Student list inside section
            var rosterPanel = new StackPanel { Padding = new Thickness(10, 8, 10, 10), Spacing = 5 };
            var needle = _sectionSearchTerms.TryGetValue(sec.NumericId, out var sq) ? sq.Trim() : string.Empty;

            // Incoming staged moves highlighted at top
            foreach (var inc in incoming)
            {
                var incBorder = new Border
                {
                    Padding = new Thickness(9, 6, 9, 6),
                    Background = BrushOf("KoSuccessSoftBrush"),
                    BorderBrush = BrushOf("KoSuccessBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                };
                var ig = new Grid();
                ig.Children.Add(new StackPanel
                {
                    Spacing = 1,
                    Children =
                    {
                        new TextBlock { Text = $"+ {inc.StudentName}", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = BrushOf("KoSuccessBrush") },
                        new TextBlock { Text = $"Moving from Sec {inc.FromSection}", FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") },
                    },
                });
                var undoBtn = new Button { Height = 24, Padding = new Thickness(6, 0, 6, 0), FontSize = 10.5, Content = SemanticIconHelper.CreateActionContent("Undo", "\uE7A7", SemanticIconTone.Orange, 10, 10.5, spacing: 4), HorizontalAlignment = HorizontalAlignment.Right };
                var capturedInc = inc;
                undoBtn.Click += (_, _) =>
                {
                    _stagedMoves.Remove(capturedInc);
                    RenderSectionStudio();
                };
                ig.Children.Add(undoBtn);
                incBorder.Child = ig;
                rosterPanel.Children.Add(incBorder);
            }

            var otherSections = sections.Where(o => o.NumericId != sec.NumericId).ToList();
            var visibleStu = baseRoster
                .Where(r => !outgoingIds.Contains(r.Id))
                .Where(r => string.IsNullOrEmpty(needle)
                    || r.StudentName.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || r.StudentNumber.Contains(needle, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (visibleStu.Count == 0 && incoming.Count == 0)
            {
                rosterPanel.Children.Add(new TextBlock
                {
                    Text = "No active students in this section.",
                    FontSize = 11.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    Margin = new Thickness(4, 12, 4, 12),
                });
            }
            else
            {
                foreach (var enr in visibleStu)
                {
                    var itemBorder = new Border
                    {
                        Padding = new Thickness(9, 6, 9, 6),
                        Background = BrushOf("KoSurfaceSubtleBrush"),
                        CornerRadius = new CornerRadius(6),
                    };
                    var rg = new Grid { ColumnSpacing = 6 };
                    rg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    rg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var leftStu = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                    leftStu.Children.Add(new TextBlock { Text = enr.StudentName, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                    leftStu.Children.Add(new TextBlock { Text = enr.StudentNumber, FontFamily = MonoFont, FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
                    Grid.SetColumn(leftStu, 0);
                    rg.Children.Add(leftStu);

                    if (otherSections.Count > 0 && enr.Id > 0)
                    {
                        var moveBtn = new Button { Height = 25, Padding = new Thickness(8, 0, 8, 0), FontSize = 11, Content = SemanticIconHelper.CreateActionContent("Move", "\uE8AB", SemanticIconTone.Orange, 10.5, 11, spacing: 4), VerticalAlignment = VerticalAlignment.Center };
                        var mf = new MenuFlyout();
                        foreach (var target in otherSections)
                        {
                            var mi = new MenuFlyoutItem { Text = $"To Sec {target.Section} ({target.CapacityLabel})" };
                            var capturedEnr = enr;
                            var capturedFrom = sec;
                            var capturedTo = target;
                            mi.Click += (_, _) =>
                            {
                                _stagedMoves.RemoveAll(m => m.EnrollmentId == capturedEnr.Id);
                                _stagedMoves.Add(new StagedSectionMove(
                                    capturedEnr.Id,
                                    capturedEnr.StudentId,
                                    capturedEnr.StudentName,
                                    capturedEnr.StudentNumber,
                                    capturedFrom.NumericId,
                                    capturedFrom.Section,
                                    capturedTo.NumericId,
                                    capturedTo.Section));
                                RenderSectionStudio();
                            };
                            mf.Items.Add(mi);
                        }
                        moveBtn.Flyout = mf;
                        Grid.SetColumn(moveBtn, 1);
                        rg.Children.Add(moveBtn);
                    }

                    itemBorder.Child = rg;
                    rosterPanel.Children.Add(itemBorder);
                }
            }

            colStack.Children.Add(new ScrollViewer { MaxHeight = 460, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = rosterPanel });
            colCard.Child = colStack;
            SectionColumnsPanel.Children.Add(colCard);
        }
    }

    private void UpdateStagedMovesUi()
    {
        var has = _stagedMoves.Count > 0;
        SectionClearMovesBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SectionApplyMovesBtn.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        SectionApplyMovesText.Text = $"Apply Moves ({_stagedMoves.Count})";
        StagedMovesBanner.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        StagedMovesHeader.Text = $"{_stagedMoves.Count} staged section transfer(s) ready to commit:";
        StagedMovesListPanel.Children.Clear();
        foreach (var m in _stagedMoves.Take(6))
        {
            StagedMovesListPanel.Children.Add(new TextBlock
            {
                Text = $"• {m.StudentName} ({m.StudentNumber}): Sec {m.FromSection} → Sec {m.ToSection}",
                FontSize = 11.5,
            });
        }
    }

    private void SectionClearMovesBtn_Click(object sender, RoutedEventArgs e)
    {
        _stagedMoves.Clear();
        RenderSectionStudio();
    }

    private async void SectionApplyMovesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_stagedMoves.Count == 0) return;

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Apply {_stagedMoves.Count} Section Transfer(s)?",
            $"Transfer {_stagedMoves.Count} staged student(s) between sections now?",
            "Apply Transfers"))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(SectionApplyMovesBtn, "Applying...", async () =>
        {
            var moves = _stagedMoves.ToList();
            using var progress = _feedback.BeginProgress("Rebalancing Sections", $"Transferring 0 of {moves.Count} student(s)...");
            var moved = 0;
            var failedMoves = new List<StagedSectionMove>();
            var failDetails = new List<string>();

            for (var i = 0; i < moves.Count; i++)
            {
                var m = moves[i];
                progress.Update($"Moving {m.StudentName} ({i + 1} of {moves.Count})...");
                var r = await _classService.UpdateEnrollmentAsync(m.EnrollmentId, m.FromClassId, targetClassId: m.ToClassId);
                if (r.IsSuccess)
                {
                    moved++;
                    _inlineRosterCache.Remove(m.FromClassId);
                    _inlineRosterCache.Remove(m.ToClassId);
                }
                else
                {
                    failedMoves.Add(m);
                    failDetails.Add($"{m.StudentName} ({m.FromSection} → {m.ToSection}): {r.ErrorMessage ?? "Failed"}");
                }
            }

            _stagedMoves.Clear();
            _stagedMoves.AddRange(failedMoves);

            if (failedMoves.Count == 0)
            {
                var ok = $"Applied section rebalancing: {moved} student(s) moved cleanly.";
                progress.CompleteSuccess("Rebalancing Complete", ok);
                SetLocalBannerOnly(ok, InfoBarSeverity.Success);
            }
            else if (moved > 0)
            {
                var warn = $"Moved {moved} student(s); {failedMoves.Count} transfer(s) failed and remain staged.";
                progress.CompleteWarning("Partial Rebalancing", warn, "View Failures", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Section Transfer Failures", warn, failDetails, isWarning: true));
                SetLocalBannerOnly(warn, InfoBarSeverity.Warning);
            }
            else
            {
                var err = $"Could not apply section transfers ({failedMoves.Count} failed).";
                progress.CompleteError("Rebalancing Failed", failDetails.FirstOrDefault() ?? err, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Section Transfer Errors", err, failDetails, isError: true));
                SetLocalBannerOnly(err, InfoBarSeverity.Error);
            }

            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
        });
    }

    // ───────────────────────────────────────────────────────────────────────
    // FLOATING MULTI-CLASS BULK ACTION DOCK HANDLERS
    // ───────────────────────────────────────────────────────────────────────

    private List<EnrichedClassRow> GetSelectedClasses() =>
        (_snapshot?.Classes ?? []).Where(c => _selectedClassIds.Contains(c.Id)).ToList();

    private void BulkClearSelectionBtn_Click(object sender, RoutedEventArgs e)
    {
        _selectedClassIds.Clear();
        UpdateSelectAllCheckBoxState();
        UpdateBulkDockVisibility();
        RenderCurrentView();
    }

    private async void BulkCompareBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedClasses();
        if (sel.Count == 2)
        {
            await OpenCompareDialogAsync(sel[0].NumericId, sel[1].NumericId);
        }
    }

    private void BulkExportCsvBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedClasses();
        if (sel.Count == 0) return;
        try
        {
            var csv = ClassManagementService.ExportClassesToCsv(sel);
            var path = SaveCsvToDownloads("selected_classes", csv);
            var fileName = Path.GetFileName(path);
            SetLocalBannerOnly($"Exported {sel.Count} class(es) to {path}", InfoBarSeverity.Success);
            _feedback.ShowSuccess("Classes Exported", $"Exported {sel.Count} class(es) to {fileName}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(path));
        }
        catch (Exception ex)
        {
            ShowBanner($"CSV export failed: {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private async void BulkPublishGradesBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedClasses();
        if (sel.Count == 0) return;

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Publish Grades for {sel.Count} Class(es)?",
            $"Release finalized grades for {sel.Count} selected class(es) to student portals now?",
            "Publish Grades",
            consequenceNote: "Students across these sections will immediately see their published grades."))
        {
            return;
        }

        await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Publishing...", async () =>
        {
            using var progress = _feedback.BeginProgress("Publishing Grades", $"0 of {sel.Count} class(es) published...");
            int ok = 0;
            var failDetails = new List<string>();
            for (var i = 0; i < sel.Count; i++)
            {
                var cls = sel[i];
                progress.Update($"Publishing {cls.RecordTitle} ({i + 1} of {sel.Count})...");
                var r = await _classService.PublishClassGradesAsync(cls.NumericId);
                if (r.IsSuccess) ok++;
                else failDetails.Add($"{cls.RecordTitle}: {r.ErrorMessage ?? "Failed"}");
            }

            if (failDetails.Count == 0)
            {
                var msg = $"Published grades for all {ok} selected class(es).";
                progress.CompleteSuccess("Grades Published", msg);
                SetLocalBannerOnly(msg, InfoBarSeverity.Success);
            }
            else if (ok > 0)
            {
                var msg = $"Published {ok} of {sel.Count} class(es); {failDetails.Count} failed.";
                progress.CompleteWarning("Partial Grade Publish", msg, "View Failures", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Grade Publish Failures", msg, failDetails, isWarning: true));
                SetLocalBannerOnly(msg, InfoBarSeverity.Warning);
            }
            else
            {
                var msg = $"Could not publish grades ({failDetails.Count} failed).";
                progress.CompleteError("Publish Failed", failDetails.FirstOrDefault() ?? msg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Grade Publish Errors", msg, failDetails, isError: true));
                SetLocalBannerOnly(msg, InfoBarSeverity.Error);
            }
        });
    }

    private async void BulkEnrollCohortBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedClasses();
        if (sel.Count == 0 || XamlRoot is null) return;

        var errBar = new InfoBar { Severity = InfoBarSeverity.Error, IsClosable = false, IsOpen = false };
        var idsBox = new TextBox
        {
            Height = 110,
            AcceptsReturn = true,
            FontFamily = MonoFont,
            FontSize = 12,
            PlaceholderText = "2024-0192\n2024-0411, 2023-0884",
            TextWrapping = TextWrapping.Wrap,
        };
        var remarksBox = new TextBox { Header = "Remarks (optional)", PlaceholderText = "Block section enrollment" };

        var body = new StackPanel
        {
            Spacing = 10,
            MinWidth = 420,
            Children =
            {
                errBar,
                new TextBlock
                {
                    Text = $"Paste student IDs or emails to batch-enroll across {sel.Count} selected class(es).",
                    FontSize = 12,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
                idsBox,
                remarksBox,
            },
        };

        var dlg = new ContentDialog
        {
            Title = $"Enroll Cohort ({sel.Count} classes)",
            Content = body,
            PrimaryButtonText = "Enroll Cohort",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        dlg.PrimaryButtonClick += (_, args) =>
        {
            if (ParseIdentifiers(idsBox.Text).Count == 0)
            {
                args.Cancel = true;
                errBar.Message = "Enter at least one Student ID or email address before continuing.";
                errBar.IsOpen = true;
                idsBox.Focus(FocusState.Programmatic);
            }
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var tokens = ParseIdentifiers(idsBox.Text);
            await ActionModalHelper.RunButtonBusyAsync(sender as Button, "Enrolling...", async () =>
            {
                using var progress = _feedback.BeginProgress("Enrolling Cohort", $"Processing {tokens.Count} student(s) across {sel.Count} class(es)...");
                var (enrolled, skipped, errors) = await EnrollTokensIntoClassesAsync(sel, tokens, remarksBox.Text.Trim());
                foreach (var c in sel) _inlineRosterCache.Remove(c.NumericId);
                var msg = $"Cohort batch complete: {enrolled} enrolled · {skipped} skipped · {errors} failed.";
                if (errors > 0 || enrolled == 0)
                {
                    progress.CompleteWarning("Cohort Batch Result", msg);
                    SetLocalBannerOnly(msg, InfoBarSeverity.Warning);
                }
                else
                {
                    progress.CompleteSuccess("Cohort Enrolled", msg);
                    SetLocalBannerOnly(msg, InfoBarSeverity.Success);
                }
                _selectedClassIds.Clear();
                await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
            });
        }
    }

    private async void BulkBatchPatternBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedClasses();
        if (sel.Count == 0 || XamlRoot is null) return;

        var presetCombo = new ComboBox { Header = "Schedule Preset", HorizontalAlignment = HorizontalAlignment.Stretch };
        presetCombo.Items.Add(new ComboBoxItem { Content = "MWF (Mon / Wed / Fri)", IsSelected = true, Tag = "mwf" });
        presetCombo.Items.Add(new ComboBoxItem { Content = "TTh (Tue / Thu)", Tag = "tth" });
        presetCombo.Items.Add(new ComboBoxItem { Content = "MW (Mon / Wed)", Tag = "mw" });
        presetCombo.Items.Add(new ComboBoxItem { Content = "Sat (Saturday)", Tag = "sat" });

        var startBox = new TextBox { Header = "Start (HH:mm)", Text = "08:00" };
        var endBox = new TextBox { Header = "End (HH:mm)", Text = "09:00" };
        var deliveryCombo = new ComboBox { Header = "Delivery", HorizontalAlignment = HorizontalAlignment.Stretch };
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Face to Face", IsSelected = true, Tag = "face_to_face" });
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Online Synchronous", Tag = "online_synchronous" });

        var timeGrid = new Grid { ColumnSpacing = 8 };
        timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(startBox, 0);
        Grid.SetColumn(endBox, 1);
        timeGrid.Children.Add(startBox);
        timeGrid.Children.Add(endBox);

        var body = new StackPanel
        {
            Spacing = 10,
            MinWidth = 400,
            Children =
            {
                new TextBlock
                {
                    Text = $"Apply a repeating weekly time pattern to {sel.Count} selected class(es).",
                    FontSize = 12,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
                presetCombo,
                timeGrid,
                deliveryCombo,
            },
        };

        var dlg = new ContentDialog
        {
            Title = "Apply Batch Schedule Pattern",
            Content = body,
            PrimaryButtonText = "Apply Pattern",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var preset = (presetCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "mwf";
            string[] days = preset switch
            {
                "tth" => ["Tuesday", "Thursday"],
                "mw" => ["Monday", "Wednesday"],
                "sat" => ["Saturday"],
                _ => ["Monday", "Wednesday", "Friday"],
            };
            var delivery = (deliveryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "face_to_face";
            var start = startBox.Text.Trim();
            var end = endBox.Text.Trim();

            int added = 0, failed = 0;
            foreach (var cls in sel)
            {
                foreach (var day in days)
                {
                    var r = await _classService.AddScheduleSlotAsync(
                        new StoreClassScheduleRequest(cls.NumericId, day, start, end, delivery.Contains("online") ? null : cls.PrimaryRoomId, delivery, "published", Force: false));
                    if (r.IsSuccess) added++; else failed++;
                }
            }

            ShowBanner($"Batch pattern applied: {added} schedule slot(s) added" + (failed > 0 ? $", {failed} skipped/conflicted." : "."),
                failed > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
            _selectedClassIds.Clear();
            await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // SIDE-BY-SIDE CLASS ROSTER COMPARE DIALOG (ClassCompareDialog Parity)
    // ───────────────────────────────────────────────────────────────────────

    private async void CompareClassesButton_Click(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedClasses();
        int? first = sel.Count >= 1 ? sel[0].NumericId : null;
        int? second = sel.Count >= 2 ? sel[1].NumericId : null;
        await OpenCompareDialogAsync(first, second);
    }

    private async Task OpenCompareDialogAsync(int? initialA, int? initialB)
    {
        if (XamlRoot is null || _snapshot is null || _snapshot.Classes.Count < 2)
        {
            ShowBanner("At least two classes are needed to compare rosters.", InfoBarSeverity.Informational);
            return;
        }

        var classes = _snapshot.Classes;
        var comboA = new ComboBox { Header = "Class A", HorizontalAlignment = HorizontalAlignment.Stretch };
        var comboB = new ComboBox { Header = "Class B", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var c in classes)
        {
            var label = $"{c.SubjectCode} · Sec {c.Section} ({c.CapacityLabel})";
            comboA.Items.Add(new ComboBoxItem { Content = label, Tag = c.NumericId });
            comboB.Items.Add(new ComboBoxItem { Content = label, Tag = c.NumericId });
        }

        var idxA = initialA.HasValue ? classes.FindIndex(c => c.NumericId == initialA.Value) : 0;
        var idxB = initialB.HasValue ? classes.FindIndex(c => c.NumericId == initialB.Value) : (idxA == 0 ? 1 : 0);
        comboA.SelectedIndex = Math.Max(0, idxA);
        comboB.SelectedIndex = Math.Max(0, idxB);

        var statsBar = new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            Background = BrushOf("KoSurfaceSubtleBrush"),
            BorderBrush = BrushOf("KoHairlineBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
        };
        var sharedNum = new TextBlock { Text = "—", FontFamily = MonoFont, FontSize = 18, FontWeight = FontWeights.Bold, Foreground = BrushOf("KoSuccessBrush"), HorizontalAlignment = HorizontalAlignment.Center };
        var onlyANum = new TextBlock { Text = "—", FontFamily = MonoFont, FontSize = 18, FontWeight = FontWeights.Bold, Foreground = BrushOf("KoWarningBrush"), HorizontalAlignment = HorizontalAlignment.Center };
        var onlyBNum = new TextBlock { Text = "—", FontFamily = MonoFont, FontSize = 18, FontWeight = FontWeights.Bold, Foreground = BrushOf("KoInfoBrush"), HorizontalAlignment = HorizontalAlignment.Center };

        var statsGrid = new Grid { ColumnSpacing = 12 };
        for (var i = 0; i < 3; i++) statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.Children.Add(WrapCompareStat(sharedNum, "Shared students", 0));
        statsGrid.Children.Add(WrapCompareStat(onlyANum, "Only in Class A", 1));
        statsGrid.Children.Add(WrapCompareStat(onlyBNum, "Only in Class B", 2));
        statsBar.Child = statsGrid;

        var searchA = new TextBox { PlaceholderText = "Search Class A students...", Height = 30, FontSize = 12 };
        var searchB = new TextBox { PlaceholderText = "Search Class B students...", Height = 30, FontSize = 12 };
        var listA = new StackPanel { Spacing = 4 };
        var listB = new StackPanel { Spacing = 4 };
        var statusText = new TextBlock { FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") };

        ClassComparisonResult? currentResult = null;
        string? jumpStudentId = null;
        string? jumpStudentName = null;
        ContentDialog? dlg = null;

        void RenderCompareColumns()
        {
            listA.Children.Clear();
            listB.Children.Clear();
            if (currentResult is null) return;

            var sharedSet = new HashSet<int>(currentResult.InBoth.Select(s => s.StudentId));
            PopulateCompareList(listA, currentResult.AllA, sharedSet, searchA.Text.Trim(), (sid, sname) =>
            {
                jumpStudentId = sid;
                jumpStudentName = sname;
                dlg?.Hide();
            });
            PopulateCompareList(listB, currentResult.AllB, sharedSet, searchB.Text.Trim(), (sid, sname) =>
            {
                jumpStudentId = sid;
                jumpStudentName = sname;
                dlg?.Hide();
            });
        }

        async Task RunCompareAsync()
        {
            var idA = (comboA.SelectedItem as ComboBoxItem)?.Tag as int?;
            var idB = (comboB.SelectedItem as ComboBoxItem)?.Tag as int?;
            if (!idA.HasValue || !idB.HasValue || idA == idB)
            {
                statusText.Text = "Select two different class sections to compare.";
                currentResult = null;
                sharedNum.Text = onlyANum.Text = onlyBNum.Text = "—";
                listA.Children.Clear();
                listB.Children.Clear();
                return;
            }

            var classA = classes.First(c => c.NumericId == idA.Value);
            var classB = classes.First(c => c.NumericId == idB.Value);
            statusText.Text = "Loading rosters...";
            var res = await _classService.CompareClassesAsync(classA, classB);
            if (!res.IsSuccess || res.Data is null)
            {
                statusText.Text = res.ErrorMessage ?? "Comparison failed.";
                return;
            }

            currentResult = res.Data;
            statusText.Text = $"Comparing {classA.RecordTitle} vs {classB.RecordTitle}";
            sharedNum.Text = currentResult.InBoth.Count.ToString();
            onlyANum.Text = currentResult.OnlyInA.Count.ToString();
            onlyBNum.Text = currentResult.OnlyInB.Count.ToString();
            RenderCompareColumns();
        }

        comboA.SelectionChanged += async (_, _) => await RunCompareAsync();
        comboB.SelectionChanged += async (_, _) => await RunCompareAsync();
        searchA.TextChanged += (_, _) => RenderCompareColumns();
        searchB.TextChanged += (_, _) => RenderCompareColumns();

        var pickers = new Grid { ColumnSpacing = 12 };
        pickers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pickers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(comboA, 0);
        Grid.SetColumn(comboB, 1);
        pickers.Children.Add(comboA);
        pickers.Children.Add(comboB);

        var cols = new Grid { ColumnSpacing = 12 };
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cols.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var leftCol = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                searchA,
                new Border
                {
                    Height = 290,
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Child = new ScrollViewer { Padding = new Thickness(8), Content = listA },
                },
            },
        };
        var rightCol = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                searchB,
                new Border
                {
                    Height = 290,
                    BorderBrush = BrushOf("KoHairlineBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7),
                    Child = new ScrollViewer { Padding = new Thickness(8), Content = listB },
                },
            },
        };
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(rightCol, 1);
        cols.Children.Add(leftCol);
        cols.Children.Add(rightCol);

        var root = new StackPanel
        {
            Spacing = 12,
            MinWidth = 680,
            Children = { pickers, statusText, statsBar, cols },
        };

        dlg = new ContentDialog
        {
            Title = "Compare Class Rosters",
            Content = root,
            CloseButtonText = "Done",
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };
        dlg.Resources["ContentDialogMaxWidth"] = 820.0;

        _ = RunCompareAsync();
        await dlg.ShowAsync();

        if (!string.IsNullOrWhiteSpace(jumpStudentId))
        {
            OpenStudentProfileTab(jumpStudentId, jumpStudentName ?? "Student Profile");
        }
    }

    private StackPanel WrapCompareStat(TextBlock num, string label, int col)
    {
        var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Spacing = 2 };
        sp.Children.Add(num);
        sp.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), HorizontalAlignment = HorizontalAlignment.Center });
        Grid.SetColumn(sp, col);
        return sp;
    }

    private void PopulateCompareList(
        StackPanel target,
        IReadOnlyList<ClassEnrollmentResourceDto> items,
        HashSet<int> sharedIds,
        string query,
        Action<string, string> onClickStudent)
    {
        var filtered = items.Where(s =>
            string.IsNullOrEmpty(query)
            || s.StudentName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || s.StudentNumber.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

        if (filtered.Count == 0)
        {
            target.Children.Add(new TextBlock
            {
                Text = string.IsNullOrEmpty(query) ? "No enrolled students." : "No matching students.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                Margin = new Thickness(6, 16, 6, 16),
                HorizontalAlignment = HorizontalAlignment.Center,
            });
            return;
        }

        foreach (var s in filtered)
        {
            var isShared = sharedIds.Contains(s.StudentId);
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(9, 6, 9, 6),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf(isShared ? "KoSuccessSoftBrush" : "KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(isShared ? "KoSuccessBrush" : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
            };
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 1 };
            left.Children.Add(EnterpriseVisualHelper.BuildHighlightedText(this, isShared ? $"◆ {s.StudentName}" : s.StudentName, query, fontSize: 12, baseWeight: FontWeights.SemiBold));
            left.Children.Add(new TextBlock { Text = s.StudentNumber, FontFamily = MonoFont, FontSize = 10.5, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            Grid.SetColumn(left, 0);
            row.Children.Add(left);

            var hint = new TextBlock { Text = isShared ? "Shared ›" : "View ›", FontSize = 10.5, Foreground = BrushOf(isShared ? "KoSuccessBrush" : "TextFillColorSecondaryBrush"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(hint, 1);
            row.Children.Add(hint);

            btn.Content = row;
            var capturedId = s.StudentId.ToString();
            var capturedName = s.StudentName;
            btn.Click += (_, _) => onClickStudent(capturedId, capturedName);
            target.Children.Add(btn);
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // CAMPUS WEEKLY SCHEDULE PLANNER VIEW
    // ───────────────────────────────────────────────────────────────────────

    private void PlannerFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressFilterEvents || !IsLoaded || !_isPlannerOpen) return;
        RenderSchedulePlanner();
    }

    private void RenderSchedulePlanner()
    {
        if (_snapshot is null) return;

        var selectedRoomId = (PlannerRoomFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        if (selectedRoomId == "all" && _snapshot.Rooms.Count > 0)
        {
            // Default to the first active room with schedule blocks so the timetable is immediately readable
            var preferred = _snapshot.Rooms
                .Where(r => r.SlotsCount is > 0 and <= 20)
                .OrderByDescending(r => r.SlotsCount)
                .FirstOrDefault()
                ?? _snapshot.Rooms.OrderByDescending(r => r.SlotsCount).FirstOrDefault();
            if (preferred is not null)
            {
                selectedRoomId = preferred.Id;
                _suppressFilterEvents = true;
                SelectComboByTag(PlannerRoomFilterCombo, selectedRoomId);
                _suppressFilterEvents = false;
            }
        }

        var selectedDay = (PlannerDayFilterCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";

        var filteredSlots = _snapshot.CampusSchedules.Where(s =>
            (selectedRoomId == "all" || string.Equals(s.RoomId, selectedRoomId, StringComparison.OrdinalIgnoreCase))
            && (selectedDay == "all" || string.Equals(ScheduleConflictEngine.NormalizeDay(s.Day), selectedDay, StringComparison.OrdinalIgnoreCase))).ToList();

        var groups = filteredSlots
            .GroupBy(s => s.ClassId, StringComparer.OrdinalIgnoreCase)
            .Take(25)
            .ToList();

        var isSingleRoom = selectedRoomId != "all";
        var inputs = new List<TimetableSubjectInput>(groups.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            var g = groups[i];
            var f = g.First();
            var dtoSlots = g.Select(s => new ScheduleSlotDto(
                Day: ScheduleConflictEngine.NormalizeDay(s.Day),
                StartTime: s.StartTime24 ?? s.StartTime ?? string.Empty,
                EndTime: s.EndTime24 ?? s.EndTime ?? string.Empty,
                TimeRange: s.TimeRange,
                Room: s.RoomName,
                DeliveryMode: s.DeliveryModeRaw,
                DeliveryLabel: s.DeliveryMode,
                IsOnline: s.IsOnline,
                ChecksTimeConflicts: isSingleRoom && s.IsActiveSlot && !s.IsOnline)).ToList();
            inputs.Add(new TimetableSubjectInput(g.Key, f.SubjectCode ?? "CLASS", f.SubjectTitle ?? "Class", f.Section ?? "", f.FacultyName ?? "TBA", dtoSlots, i));
        }

        var conflicts = CampusTimetableControl.SetSubjects(inputs);
        var roomTitle = isSingleRoom
            ? (_snapshot.Rooms.FirstOrDefault(r => r.Id == selectedRoomId)?.Name ?? "Room")
            : "All Campus Rooms";
        PlannerStatsText.Text = $"{roomTitle} · {filteredSlots.Count} meeting block(s) across {groups.Count} class(es)" + (conflicts.Count > 0 ? $" · {conflicts.Count} overlap(s)" : " · All clear");

        // Rooms Utilization Rail
        PlannerRoomsListPanel.Children.Clear();
        foreach (var room in _snapshot.Rooms.OrderByDescending(r => r.SlotsCount).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
        {
            var card = new Border
            {
                Padding = new Thickness(10, 8, 10, 8),
                Background = BrushOf(string.Equals(selectedRoomId, room.Id, StringComparison.OrdinalIgnoreCase) ? "KoBrandAccentSoftBrush" : "KoSurfaceCardBrush"),
                BorderBrush = BrushOf(string.Equals(selectedRoomId, room.Id, StringComparison.OrdinalIgnoreCase) ? "KoBrandAccentBrush" : "KoHairlineBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
            };
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2 };
            var top = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            top.Children.Add(new TextBlock { Text = room.Name, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            top.Children.Add(CreateTagPill(room.IsActive ? "Active" : "Unavailable", room.IsActive ? "KoSuccessSoftBrush" : "KoDangerSoftBrush", room.IsActive ? "KoSuccessBrush" : "KoDangerBrush"));
            left.Children.Add(top);
            left.Children.Add(new TextBlock
            {
                Text = $"{room.Building ?? "Campus"} · Cap {room.Capacity} · {room.SlotsCount} slot(s)",
                FontSize = 11,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
            Grid.SetColumn(left, 0);
            g.Children.Add(left);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            var capturedRoom = room;
            var filterBtn = new Button { Height = 26, Padding = new Thickness(7, 0, 7, 0), FontSize = 10.5, Content = SemanticIconHelper.CreateActionContent("View", "\uE7B3", SemanticIconTone.Blue, 10, 10.5, spacing: 4) };
            filterBtn.Click += (_, _) =>
            {
                SelectComboByTag(PlannerRoomFilterCombo, capturedRoom.Id);
                RenderSchedulePlanner();
            };
            btns.Children.Add(filterBtn);

            var toggleBtn = new Button { Height = 26, Padding = new Thickness(7, 0, 7, 0), FontSize = 10.5, Content = SemanticIconHelper.CreateActionContent(room.IsActive ? "Pause" : "Enable", room.IsActive ? "\uE769" : "\uE73E", room.IsActive ? SemanticIconTone.Amber : SemanticIconTone.Emerald, 10, 10.5, spacing: 4) };
            toggleBtn.Click += async (_, _) =>
            {
                if (capturedRoom.IsActive && !await ActionModalHelper.ConfirmAsync(
                    XamlRoot,
                    $"Pause Room {capturedRoom.Name}?",
                    $"Mark {capturedRoom.Name} as temporarily unavailable for new class scheduling?",
                    "Pause Room"))
                {
                    return;
                }

                await ActionModalHelper.RunButtonBusyAsync(toggleBtn, "...", async () =>
                {
                    var r = await _classService.ToggleRoomActiveAsync(capturedRoom.Id);
                    ShowBanner(r.IsSuccess ? (r.Data ?? "Room updated.") : (r.ErrorMessage ?? "Could not toggle room."),
                        r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                    if (r.IsSuccess) await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
                });
            };
            btns.Children.Add(toggleBtn);
            Grid.SetColumn(btns, 1);
            g.Children.Add(btns);

            card.Child = g;
            PlannerRoomsListPanel.Children.Add(card);
        }
    }

    private void CampusTimetableControl_SubjectClicked(string classId)
    {
        var cls = _snapshot?.Classes.FirstOrDefault(c => string.Equals(c.Id, classId, StringComparison.OrdinalIgnoreCase));
        if (cls is not null)
        {
            OpenClassDossierTab(cls, initialTab: "schedule");
        }
    }

    private async void PlannerAddSlotBtn_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || _snapshot is null || _snapshot.Classes.Count == 0) return;

        var classCombo = new ComboBox { Header = "Class Section", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var c in _snapshot.Classes)
        {
            classCombo.Items.Add(new ComboBoxItem { Content = $"{c.SubjectCode} · Sec {c.Section} — {c.SubjectTitle}", Tag = c.NumericId });
        }
        classCombo.SelectedIndex = 0;

        var dayCombo = new ComboBox { Header = "Day of Week", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var d in new[] { "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday" })
        {
            dayCombo.Items.Add(new ComboBoxItem { Content = d, Tag = d });
        }
        dayCombo.SelectedIndex = 0;

        var roomCombo = new ComboBox { Header = "Room", HorizontalAlignment = HorizontalAlignment.Stretch };
        roomCombo.Items.Add(new ComboBoxItem { Content = "Online / No Room", Tag = "" });
        foreach (var rm in _snapshot.Rooms)
        {
            roomCombo.Items.Add(new ComboBoxItem { Content = rm.DisplayLabel, Tag = rm.Id });
        }
        roomCombo.SelectedIndex = roomCombo.Items.Count > 1 ? 1 : 0;

        var startBox = new TextBox { Header = "Start (HH:mm)", Text = "09:00" };
        var endBox = new TextBox { Header = "End (HH:mm)", Text = "10:30" };
        var deliveryCombo = new ComboBox { Header = "Delivery Mode", HorizontalAlignment = HorizontalAlignment.Stretch };
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Face to Face", IsSelected = true, Tag = "face_to_face" });
        deliveryCombo.Items.Add(new ComboBoxItem { Content = "Online Synchronous", Tag = "online_synchronous" });

        var timeGrid = new Grid { ColumnSpacing = 8 };
        timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        timeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(startBox, 0);
        Grid.SetColumn(endBox, 1);
        timeGrid.Children.Add(startBox);
        timeGrid.Children.Add(endBox);

        var forceCheck = new CheckBox { Content = "Force save even if a conflict exists" };

        var dlg = new ContentDialog
        {
            Title = "Add Campus Schedule Slot",
            Content = new StackPanel { Spacing = 10, MinWidth = 420, Children = { classCombo, dayCombo, timeGrid, deliveryCombo, roomCombo, forceCheck } },
            PrimaryButtonText = "Add Slot",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            var cid = (classCombo.SelectedItem as ComboBoxItem)?.Tag as int? ?? 0;
            var day = (dayCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Monday";
            var delivery = (deliveryCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "face_to_face";
            var rTag = (roomCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            int? rid = (!delivery.Contains("online") && int.TryParse(rTag, out var parsedRid) && parsedRid > 0) ? parsedRid : null;

            var r = await _classService.AddScheduleSlotAsync(new StoreClassScheduleRequest(cid, day, startBox.Text.Trim(), endBox.Text.Trim(), rid, delivery, "published", forceCheck.IsChecked == true));
            ShowBanner(r.IsSuccess ? "Added schedule slot." : (r.ErrorMessage ?? "Could not add schedule slot."),
                r.IsSuccess ? InfoBarSeverity.Success : InfoBarSeverity.Error);
            if (r.IsSuccess) await LoadWorkspaceAsync(forceRefresh: true, isSoftRefresh: true);
        }
    }

    // ───────────────────────────────────────────────────────────────────────
    // NEW CLASS HANDLER (Web Composer Bridge + Batch Info)
    // ───────────────────────────────────────────────────────────────────────

    private async void NewClassButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;

        var createUrl = _classService.GetWebPortalUrl("/administrators/classes/create");
        var batchUrl = _classService.GetWebPortalUrl("/administrators/classes/create?mode=batch");

        var content = new StackPanel
        {
            Spacing = 12,
            MinWidth = 420,
            Children =
            {
                new TextBlock
                {
                    Text = "Create a new single class offering or launch the Parallel Sections Blueprint Matrix in KoAkademy Web Portal. Once created, press F5 here to manage its roster, grades, and schedules natively.",
                    FontSize = 12.5,
                    Foreground = BrushOf("TextFillColorSecondaryBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };

        var dlg = new ContentDialog
        {
            Title = "Create New Class Offering",
            Content = content,
            PrimaryButtonText = createUrl is not null ? "Open Single Class Composer" : "Close",
            SecondaryButtonText = batchUrl is not null ? "Parallel Sections (Batch)" : null,
            CloseButtonText = createUrl is not null ? "Cancel" : null,
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
        };

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(createUrl))
        {
            await Launcher.LaunchUriAsync(new Uri(createUrl));
        }
        else if (result == ContentDialogResult.Secondary && !string.IsNullOrWhiteSpace(batchUrl))
        {
            await Launcher.LaunchUriAsync(new Uri(batchUrl));
        }
    }
}
