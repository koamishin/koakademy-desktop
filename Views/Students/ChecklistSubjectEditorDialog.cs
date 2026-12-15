using System.Globalization;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Views.Common;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace KoAkademyDesktop.Views.Students;

internal sealed record ChecklistSubjectEditResult(bool Changed, string? Message = null, bool IsError = false);

/// <summary>
/// Shared ContentDialog for inserting, updating, or removing a curriculum checklist subject
/// record (including retakes, credited transfer subjects, and non-credited external subjects).
/// Matches the web portal's StudentChecklistSection click-row workflow 1:1.
/// </summary>
internal static class ChecklistSubjectEditorDialog
{
    public static async Task<ChecklistSubjectEditResult> ShowAsync(
        XamlRoot xamlRoot,
        ElementTheme theme,
        StudentManagementService studentService,
        StudentDetailDto detail,
        StudentOptionsDto? options,
        StudentChecklistSubjectDto? subject,
        int defaultYear,
        int defaultSemester,
        bool forceNonCredited = false,
        string? initialAttemptId = null)
    {
        var history = subject?.History ?? [];
        var root = new StackPanel { Spacing = 10, MinWidth = 460 };

        // Current student visibility status banner (updates live when switching attempts)
        var visibilityBar = new InfoBar { IsClosable = false, IsOpen = false };
        root.Children.Add(visibilityBar);

        // Plain-English "What happens when you save" workflow guidance
        if (!forceNonCredited)
        {
            var policy = detail.GradeReleaseSettings;
            var requirePublish = policy?.RequirePublish ?? true;
            var requireClearance = policy?.RequireClearance ?? false;
            var enforceHolds = policy?.EnforceGradeHolds ?? true;
            var hasBlockingHold = enforceHolds && (detail.ActiveHolds?.Any(h => h.BlocksGradeRelease) == true);

            var saveHintText = hasBlockingHold
                ? "What happens when you save: The grade is saved, but stays hidden from the student while an active blocking hold is on their account."
                : requirePublish
                    ? "What happens when you save: Saving records an admin draft (hidden from the student). Click Publish or Force publish in the Checklist's Grade Visibility card to show it to the student — or turn OFF Manual Publish in Settings → Grading & Release."
                    : requireClearance
                        ? "What happens when you save: Direct visibility mode is ON — saving makes this grade visible as soon as the student's semester clearance is approved."
                        : "What happens when you save: Direct visibility mode is ON — saving makes this grade visible to the student immediately.";

            root.Children.Add(new Border
            {
                Padding = new Thickness(11, 8, 11, 8),
                CornerRadius = new CornerRadius(6),
                Background = Application.Current.Resources["KoSurfaceSubtleBrush"] as Brush,
                BorderBrush = Application.Current.Resources["KoHairlineBorderBrush"] as Brush,
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = saveHintText,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush,
                },
            });
        }

        ComboBox? takeCombo = null;
        if (!forceNonCredited && subject is not null && history.Count > 0)
        {
            takeCombo = new ComboBox
            {
                Header = "Enrollment Record / Attempt",
                HorizontalAlignment = HorizontalAlignment.Stretch,
            };
            var preselectIdx = 0;
            for (var i = 0; i < history.Count; i++)
            {
                var h = history[i];
                var takeNo = history.Count - i;
                var displayGrade = !string.IsNullOrWhiteSpace(h.GradeSymbol) ? h.GradeSymbol : (h.Grade ?? "None");
                takeCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"Take #{takeNo} · {h.SchoolYear ?? "—"} Sem {h.Semester ?? defaultSemester} · Grade: {displayGrade} ({h.Classification})",
                    Tag = h.Id,
                });
                if (!string.IsNullOrWhiteSpace(initialAttemptId)
                    && string.Equals(h.Id, initialAttemptId, StringComparison.OrdinalIgnoreCase))
                {
                    preselectIdx = i;
                }
            }
            takeCombo.Items.Add(new ComboBoxItem
            {
                Content = "+ Add New Historical Record / Retake",
                Tag = "__NEW__",
            });
            takeCombo.SelectedIndex = preselectIdx;
            root.Children.Add(takeCombo);
        }

        var classCombo = new ComboBox
        {
            Header = "Classification",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        classCombo.Items.Add(new ComboBoxItem { Content = "Internal (Taken at Institution)", Tag = "internal" });
        classCombo.Items.Add(new ComboBoxItem { Content = "Credited (Transferred from Another School)", Tag = "credited" });
        if (forceNonCredited)
        {
            classCombo.Items.Add(new ComboBoxItem { Content = "Non-Credited External Subject", Tag = "non_credited" });
        }
        classCombo.SelectedIndex = forceNonCredited
            ? 2
            : (string.Equals(subject?.Classification, "credited", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
        if (forceNonCredited)
        {
            classCombo.IsEnabled = false;
        }
        root.Children.Add(classCombo);

        var gradeRow = new Grid { ColumnSpacing = 10 };
        gradeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        gradeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var gradePlaceholder = string.Equals(detail.GradingConfig?.InputType, "symbol", StringComparison.OrdinalIgnoreCase)
            ? "e.g., A, B+, P, INC"
            : "e.g., 1.25, 92, P, INC";
        var gradeBox = new TextBox
        {
            Header = "Grade",
            PlaceholderText = gradePlaceholder,
            Text = forceNonCredited ? string.Empty : (subject?.Grade ?? string.Empty),
        };
        var remarksBox = new TextBox
        {
            Header = "Remarks",
            PlaceholderText = "Passed, Failed, Credited, etc.",
            Text = forceNonCredited ? string.Empty : (subject?.Remarks ?? string.Empty),
        };
        Grid.SetColumn(gradeBox, 0);
        Grid.SetColumn(remarksBox, 1);
        gradeRow.Children.Add(gradeBox);
        gradeRow.Children.Add(remarksBox);
        root.Children.Add(gradeRow);

        var termRow = new Grid { ColumnSpacing = 10 };
        termRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        termRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        termRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });

        var syBox = new TextBox
        {
            Header = "School Year",
            PlaceholderText = "e.g., 2025 - 2026",
            Text = subject?.SchoolYear ?? detail.CurrentSchoolYear ?? "2025 - 2026",
        };
        var semCombo = new ComboBox
        {
            Header = "Semester",
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        semCombo.Items.Add(new ComboBoxItem { Content = "1st", Tag = 1 });
        semCombo.Items.Add(new ComboBoxItem { Content = "2nd", Tag = 2 });
        semCombo.Items.Add(new ComboBoxItem { Content = "Summer", Tag = 3 });
        semCombo.SelectedIndex = Math.Clamp((subject?.Semester ?? defaultSemester) - 1, 0, 2);

        var yrNum = new NumberBox
        {
            Header = "Year Level",
            Minimum = 1,
            Maximum = 12,
            Value = subject?.AcademicYear ?? defaultYear,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
        };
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
            Text = history.FirstOrDefault()?.SchoolName ?? detail.CollegeSchool ?? string.Empty,
            ItemsSource = options?.SchoolNames ?? [],
        };
        var extRow = new Grid { ColumnSpacing = 8 };
        extRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        extRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        extRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        var extCodeBox = new TextBox
        {
            Header = "Ext. Code",
            Text = history.FirstOrDefault()?.ExternalSubjectCode ?? string.Empty,
        };
        var extTitleBox = new TextBox
        {
            Header = "Ext. Subject Title",
            Text = history.FirstOrDefault()?.ExternalSubjectTitle ?? string.Empty,
        };
        var extUnitsBox = new NumberBox
        {
            Header = "Units",
            Minimum = 0,
            Maximum = 255,
            Value = history.FirstOrDefault()?.ExternalSubjectUnits ?? double.NaN,
        };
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
            var selected = history.FirstOrDefault(row => string.Equals(row.Id, attemptId, StringComparison.OrdinalIgnoreCase));
            var isNew = string.IsNullOrWhiteSpace(attemptId);
            var useSymbol = string.Equals(detail.GradingConfig?.InputType, "symbol", StringComparison.OrdinalIgnoreCase);

            var grade = selected is not null
                ? (useSymbol ? selected.GradeSymbol ?? selected.Grade : selected.Grade)
                : (useSymbol ? subject?.GradeSymbol ?? subject?.Grade : subject?.Grade);
            gradeBox.Text = isNew ? string.Empty : grade ?? string.Empty;
            remarksBox.Text = isNew ? string.Empty : (selected is not null ? selected.Remarks ?? string.Empty : subject?.Remarks ?? string.Empty);
            syBox.Text = isNew ? (detail.CurrentSchoolYear ?? string.Empty) : (selected?.SchoolYear ?? subject?.SchoolYear ?? string.Empty);
            semCombo.SelectedIndex = Math.Clamp((isNew ? defaultSemester : (selected?.Semester ?? subject?.Semester ?? defaultSemester)) - 1, 0, 2);
            yrNum.Value = isNew ? defaultYear : (selected?.AcademicYear ?? subject?.AcademicYear ?? defaultYear);
            classCombo.SelectedIndex = forceNonCredited
                ? 2
                : (!isNew && string.Equals(selected?.Classification ?? subject?.Classification, "credited", StringComparison.OrdinalIgnoreCase) ? 1 : 0);
            extSchoolBox.Text = selected?.SchoolName ?? (isNew ? detail.CollegeSchool : null) ?? string.Empty;
            extCodeBox.Text = selected?.ExternalSubjectCode ?? string.Empty;
            extTitleBox.Text = selected?.ExternalSubjectTitle ?? string.Empty;
            extUnitsBox.Value = selected?.ExternalSubjectUnits ?? double.NaN;

            // Existing attempts preserve their recorded term; create a new attempt for a different term.
            syBox.IsReadOnly = !isNew;
            semCombo.IsEnabled = isNew;
            saveError.IsOpen = false;
            SyncExtVisibility();

            // Update live Student Visibility status banner for the selected attempt
            var vis = !forceNonCredited && !isNew ? (selected?.Visibility ?? subject?.Visibility) : null;
            if (vis is not null)
            {
                var st = (vis.State ?? string.Empty).ToLowerInvariant();
                visibilityBar.Title = st switch
                {
                    "visible" => $"Student currently sees: {vis.StudentGradeSymbol ?? vis.StudentGrade ?? "Posted"}",
                    "modified" => $"Outdated — student still sees: {vis.StudentGradeSymbol ?? vis.StudentGrade ?? "previous grade"}",
                    "blocked_by_hold" => "Posted — blocked by active student hold",
                    "awaiting_clearance" => "Posted — waiting on semester clearance",
                    "draft" or "unpublished" => "Draft — hidden from student",
                    _ => "No admin grade recorded yet",
                };
                visibilityBar.Message = vis.Reason;
                visibilityBar.Severity = st switch
                {
                    "visible" => InfoBarSeverity.Success,
                    "blocked_by_hold" => InfoBarSeverity.Error,
                    "modified" or "awaiting_clearance" => InfoBarSeverity.Warning,
                    _ => InfoBarSeverity.Informational,
                };
                visibilityBar.IsOpen = true;
            }
            else
            {
                visibilityBar.IsOpen = false;
            }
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
            SecondaryButtonText = canDelete ? "Remove Enrollment" : string.Empty,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot,
            RequestedTheme = theme,
        };

        if (takeCombo is not null)
        {
            takeCombo.SelectionChanged += (_, _) =>
                dialog.SecondaryButtonText = string.IsNullOrWhiteSpace(SelectedAttemptId()) ? string.Empty : "Remove Enrollment";
        }

        static string? AsOptional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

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
                    Semester: (semCombo.SelectedItem as ComboBoxItem)?.Tag is int sem ? sem : defaultSemester,
                    AcademicYear: double.IsNaN(yrNum.Value) ? defaultYear : (int)yrNum.Value);

                saved = await studentService.SaveSubjectGradeAsync(detail.Id, subject?.Id ?? "non_credited", req);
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

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Secondary && SelectedAttemptId() is { } recId)
        {
            var confirmed = await ActionModalHelper.ConfirmAsync(
                xamlRoot,
                "Remove Subject Enrollment?",
                $"Remove this checklist record for {subject?.Code ?? "this subject"} from {detail.FullName}?",
                "Remove Record",
                isDanger: true);
            if (!confirmed)
            {
                return new ChecklistSubjectEditResult(false);
            }

            var delRes = await studentService.RemoveSubjectEnrollmentAsync(detail.Id, recId);
            return new ChecklistSubjectEditResult(
                Changed: delRes.IsSuccess,
                Message: delRes.IsSuccess ? (delRes.Data ?? "Subject record removed.") : (delRes.ErrorMessage ?? "Could not remove subject record."),
                IsError: !delRes.IsSuccess);
        }

        if (result == ContentDialogResult.Primary && saved?.IsSuccess == true)
        {
            var serverMsg = saved.Data;
            var hasGradeInput = !string.IsNullOrWhiteSpace(gradeBox.Text);
            if (!forceNonCredited && hasGradeInput
                && (string.IsNullOrWhiteSpace(serverMsg) || string.Equals(serverMsg.Trim(), "Subject record saved.", StringComparison.OrdinalIgnoreCase)))
            {
                var rel = detail.GradeReleaseSettings;
                var reqPub = rel?.RequirePublish ?? true;
                var reqClear = rel?.RequireClearance ?? false;
                var enforceHolds = rel?.EnforceGradeHolds ?? true;
                var hasHold = enforceHolds && (detail.ActiveHolds?.Any(h => h.BlocksGradeRelease) == true);
                serverMsg = hasHold
                    ? "Grade saved, but hidden while an active grade-release hold is on this student."
                    : reqPub
                        ? "Grade saved as draft (hidden from student). Click Publish or Force publish in the Checklist Grade Visibility panel to release it."
                        : reqClear
                            ? "Grade saved. It will be visible to the student as soon as semester clearance is approved."
                            : "Grade saved and visible to the student immediately.";
            }

            return new ChecklistSubjectEditResult(
                Changed: true,
                Message: serverMsg ?? "Subject record saved.",
                IsError: false);
        }

        return new ChecklistSubjectEditResult(false);
    }
}
