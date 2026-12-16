using System.Text;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Services.Notifications;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Views.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace KoAkademyDesktop.Views.Students;

public sealed partial class StudentBatchIntakePage : Page
{
    private readonly StudentManagementService _studentService;
    private readonly AppFeedbackService _feedback;
    private BatchValidateResponseDto? _lastValidation;
    private int _inputRevision;
    private bool _isBusy;

    public StudentBatchIntakePage()
    {
        InitializeComponent();
        _studentService = App.Services.GetRequiredService<StudentManagementService>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();
        BatchInputBox.TextChanged += (_, _) =>
        {
            _inputRevision++;
            _lastValidation = null;
            ValidateButton.IsEnabled = !_isBusy;
            CommitButton.IsEnabled = false;
            ValidationSection.Visibility = Visibility.Collapsed;
            CommitResultCard.Visibility = Visibility.Collapsed;
            ParseErrorsBar.IsOpen = false;
            InputStatsText.Text = "Click Validate Rows to check the current input.";
        };
        ActualThemeChanged += (_, _) =>
        {
            if (_lastValidation is not null) RenderValidation(_lastValidation);
        };
    }

    private void BackToStudents_Click(object sender, RoutedEventArgs e)
    {
        if (Frame.CanGoBack) Frame.GoBack();
        else Frame.Navigate(typeof(StudentsPage));
    }

    private void SwitchToSingleIntake_Click(object sender, RoutedEventArgs e)
    {
        Frame?.Navigate(typeof(StudentFormPage), new StudentFormNavArgs(null, IsEdit: false));
    }

    private async void DownloadTemplate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var csv = StudentManagementService.BuildBatchTemplateCsv("BSCS");
            var path = await DesktopFilePickerService.SaveTextWithPickerAsync(
                csv,
                "koakademy_student_batch_template.csv",
                xamlRoot: XamlRoot,
                ownerWindow: App.MainWindowInstance,
                fileTypeLabel: "CSV (Comma delimited)",
                extension: ".csv");
            if (string.IsNullOrWhiteSpace(path)) return;
            var fileName = Path.GetFileName(path);
            PageInfoBar.Severity = InfoBarSeverity.Success;
            PageInfoBar.Message = $"Saved CSV template to {path}";
            PageInfoBar.IsOpen = true;
            _feedback.ShowSuccess("Template Saved", $"Saved {fileName}.", "Show in Folder", () => ActionModalHelper.OpenFolderAndSelectFile(path));
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not save CSV template: {ex.Message}");
        }
    }

    private void LoadSample_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;

        BatchInputBox.Text = string.Join(Environment.NewLine,
        [
            "first_name,middle_name,last_name,gender,birth_date,email,phone,program,year_level,status,student_type,lrn,student_id",
            "Gabriel,Cruz,Navarro,Male,2006-02-19,gabriel.navarro@koakademy.edu,09171239001,BSCS,1,enrolled,college,109876543201,",
            "Clarisse,Anne,Bautista,Female,2005-11-04,clarisse.bautista@koakademy.edu,09171239002,BSIT,1,applicant,college,109876543202,",
            "Miguel,Luis,Soriano,Male,2006-08-22,miguel.soriano@koakademy.edu,09171239003,BSBA,2,enrolled,college,,",
            "Marco,D.,Villanueva,Male,2005-03-10,marco.villanueva@koakademy.edu,09171239004,BSCS,2,enrolled,college,,",
        ]);
        InputStatsText.Text = "Loaded 4 sample rows (including 1 intentional duplicate check). Click Validate Rows.";
    }

    private async void ImportFile_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var inputRevision = _inputRevision;
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".csv");
        picker.FileTypeFilter.Add(".tsv");
        picker.FileTypeFilter.Add(".txt");
        if (App.MainWindowInstance is not null)
        {
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));
        }

        try
        {
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;

            var text = await File.ReadAllTextAsync(file.Path);
            if (_isBusy || inputRevision != _inputRevision) return;
            BatchInputBox.Text = text;
            InputStatsText.Text = $"Loaded {file.Name}. Click Validate Rows to inspect.";
            await RunValidationAsync();
        }
        catch (Exception ex)
        {
            ShowBanner(InfoBarSeverity.Error, $"Could not read CSV file (make sure it is not locked by Excel): {ex.Message}");
        }
    }

    private void ClearInput_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        BatchInputBox.Text = "";
        _lastValidation = null;
        ValidationSection.Visibility = Visibility.Collapsed;
        CommitResultCard.Visibility = Visibility.Collapsed;
        ParseErrorsBar.IsOpen = false;
        InputStatsText.Text = "Cleared. Paste CSV/TSV rows or import a file.";
    }

    private async void Validate_Click(object sender, RoutedEventArgs e) => await RunValidationAsync();

    private async Task RunValidationAsync()
    {
        if (_isBusy) return;
        var raw = BatchInputBox.Text ?? "";
        if (string.IsNullOrWhiteSpace(raw))
        {
            ShowBanner(InfoBarSeverity.Warning, "Paste CSV/TSV rows or import a file first.");
            return;
        }

        _isBusy = true;
        ValidateButton.IsEnabled = false;
        CommitButton.IsEnabled = false;
        _lastValidation = null;
        ValidationSection.Visibility = Visibility.Collapsed;
        CommitResultCard.Visibility = Visibility.Collapsed;
        var inputRevision = _inputRevision;

        try
        {
            var (rows, parseErrors) = StudentManagementService.ParseDelimitedStudents(raw);
            if (parseErrors.Count > 0)
            {
                ParseErrorsBar.Message = string.Join(" · ", parseErrors.Take(4).Select(x => $"Row {x.RowNumber}: {x.Message}"));
                ParseErrorsBar.IsOpen = true;
            }
            else
            {
                ParseErrorsBar.IsOpen = false;
            }

            if (rows.Count == 0)
            {
                ValidationSection.Visibility = Visibility.Collapsed;
                ShowBanner(InfoBarSeverity.Warning, "No data rows found. Make sure your input has a header row and at least one student row.");
                return;
            }

            InputStatsText.Text = $"Parsed {rows.Count} student row(s). Running validation...";
            var res = await _studentService.ValidateBatchImportAsync(rows);
            if (inputRevision != _inputRevision) return;
            if (!res.IsSuccess || res.Data is null)
            {
                ShowBanner(InfoBarSeverity.Error, res.ErrorMessage ?? "Validation failed.");
                return;
            }

            _lastValidation = res.Data;
            RenderValidation(_lastValidation);
            ValidationSection.Visibility = Visibility.Visible;
            InputStatsText.Text = $"Validated {res.Data.Summary.Total} row(s): {res.Data.Summary.Valid} valid, {res.Data.Summary.Errors} with errors, {res.Data.Summary.Duplicates} potential duplicate(s).";
        }
        finally
        {
            _isBusy = false;
            ValidateButton.IsEnabled = true;
            if (_lastValidation is not null) UpdateCommitButton(_lastValidation);
        }
    }

    private void RenderValidation(BatchValidateResponseDto val)
    {
        KpiTotalText.Text = val.Summary.Total.ToString();
        KpiValidText.Text = val.Summary.Valid.ToString();
        KpiErrorsText.Text = val.Summary.Errors.ToString();
        KpiDuplicatesText.Text = val.Summary.Duplicates.ToString();

        UpdateCommitButton(val);

        PreviewRowsPanel.Children.Clear();
        foreach (var row in val.Rows)
        {
            var student = row.Normalized;
            var card = new Border
            {
                Padding = new Thickness(12, 8, 12, 8),
                CornerRadius = new CornerRadius(6),
                Background = BrushOf("KoSurfaceSubtleBrush"),
                BorderBrush = BrushOf(!row.Valid ? "KoDangerBrush" : (row.IsDuplicate ? "KoWarningBrush" : "KoHairlineBorderBrush")),
                BorderThickness = new Thickness(1),
            };

            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });

            var rowNum = new TextBlock { Text = $"#{row.RowNumber}", VerticalAlignment = VerticalAlignment.Center, Style = (Style)Application.Current.Resources["KoMonoTextStyle"], Foreground = BrushOf("TextFillColorSecondaryBrush") };
            Grid.SetColumn(rowNum, 0);
            g.Children.Add(rowNum);

            var (stLabel, stBg, stFg) = !row.Valid
                ? ("Error", BrushOf("KoDangerSoftBrush"), BrushOf("KoDangerBrush"))
                : row.IsDuplicate
                    ? ("Duplicate", BrushOf("KoWarningSoftBrush"), BrushOf("KoWarningBrush"))
                    : ("Ready", BrushOf("KoSuccessSoftBrush"), BrushOf("KoSuccessBrush"));
            var pill = new Border
            {
                Background = stBg,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Style = (Style)Application.Current.Resources["KoPillBadgeStyle"],
                Child = new TextBlock { Text = stLabel, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = stFg },
            };
            Grid.SetColumn(pill, 1);
            g.Children.Add(pill);

            var nameStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock { Text = row.FullName, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
            nameStack.Children.Add(new TextBlock { Text = $"{student.Email ?? "No email"} · {student.Phone ?? "No phone"}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(nameStack, 2);
            g.Children.Add(nameStack);

            var progStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            progStack.Children.Add(new TextBlock { Text = student.ProgramLabel ?? "—", FontSize = 12, FontWeight = FontWeights.Medium });
            progStack.Children.Add(new TextBlock { Text = $"{StudentManagementService.FormatYearLabel(student.AcademicYear ?? 0)} · {StudentManagementService.FormatStatusLabel(student.Status)}", FontSize = 11, Foreground = BrushOf("TextFillColorSecondaryBrush") });
            Grid.SetColumn(progStack, 3);
            g.Children.Add(progStack);

            var notesStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            foreach (var err in row.Errors)
            {
                notesStack.Children.Add(new TextBlock { Text = $"Error: {err}", FontSize = 11.5, Foreground = BrushOf("KoDangerBrush"), TextWrapping = TextWrapping.Wrap });
            }
            foreach (var warn in row.Warnings)
            {
                notesStack.Children.Add(new TextBlock { Text = $"Warning: {warn}", FontSize = 11.5, Foreground = BrushOf("KoWarningBrush"), TextWrapping = TextWrapping.Wrap });
            }
            if (row.Errors.Count == 0 && row.Warnings.Count == 0)
            {
                notesStack.Children.Add(new TextBlock { Text = "Validated and ready to import", FontSize = 11.5, Foreground = BrushOf("KoSuccessBrush") });
            }
            Grid.SetColumn(notesStack, 4);
            g.Children.Add(notesStack);

            card.Child = g;
            PreviewRowsPanel.Children.Add(card);
        }
    }

    private void SkipDuplicatesCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_lastValidation is not null) UpdateCommitButton(_lastValidation);
    }

    private void UpdateCommitButton(BatchValidateResponseDto preview)
    {
        var skipDuplicates = SkipDuplicatesCheck.IsChecked == true;
        var committable = preview.Rows.Count(row => row.Valid && (!skipDuplicates || !row.IsDuplicate));
        CommitButton.IsEnabled = committable > 0 && !_isBusy;
        if (!_isBusy)
        {
            CommitButtonText.Text = $"Commit {committable} Valid Row{(committable == 1 ? "" : "s")}";
        }
    }

    private async void Commit_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _lastValidation is not { } preview) return;

        var skipDuplicates = SkipDuplicatesCheck.IsChecked == true;
        var provisionPortals = ProvisionPortalsCheck.IsChecked == true;
        var rows = preview.Rows.Where(row => row.Valid && (!skipDuplicates || !row.IsDuplicate)).ToList();
        var committable = rows.Count;
        if (committable <= 0)
        {
            ShowBanner(InfoBarSeverity.Warning, "No valid rows are eligible to import with the current duplicate setting.");
            return;
        }

        if (!await ActionModalHelper.ConfirmAsync(
            XamlRoot,
            $"Import {committable} Student{(committable == 1 ? "" : "s")}?",
            $"Create {committable} validated student record(s) in KoAkademy?{(provisionPortals ? " Portal accounts will also be provisioned." : "")}",
            "Commit Import"))
        {
            return;
        }

        if (_isBusy || !ReferenceEquals(preview, _lastValidation)) return;

        _isBusy = true;
        CommitButton.IsEnabled = false;
        ValidateButton.IsEnabled = false;
        BatchInputBox.IsReadOnly = true;
        CommitButtonText.Text = "Importing...";
        using var progress = _feedback.BeginProgress("Importing Students", $"Creating {committable} student record(s)...");
        try
        {
            var res = await _studentService.CommitBatchImportAsync(rows, skipDuplicates, provisionPortals);

            if (!res.IsSuccess || res.Data is null)
            {
                var err = res.ErrorMessage ?? "Batch commit failed.";
                progress.CompleteError("Batch Import Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
                return;
            }

            var result = res.Data;
            var activationFailures = result.ActivationFailed ?? [];
            CommitResultCard.Visibility = Visibility.Visible;
            CommitResultTitle.Text = $"Imported {result.CreatedCount} Student{(result.CreatedCount == 1 ? "" : "s")}";
            var summary = $"{result.CreatedCount} created · {result.FailedCount} skipped or failed";
            if (activationFailures.Count > 0)
            {
                summary += $" · {activationFailures.Count} portal activation failures";
            }
            CommitResultSubtitle.Text = summary;

            CommitCreatedPanel.Children.Clear();
            foreach (var c in result.Created)
            {
                var row = new Grid { ColumnSpacing = 10, Padding = new Thickness(10, 6, 10, 6) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(new TextBlock { Text = $"{c.FullName} ({c.StudentId})", VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
                var openBtn = new Button { Height = 26, Padding = new Thickness(10, 0, 10, 0), Content = new TextBlock { Text = "Open Profile →", FontSize = 11.5 } };
                openBtn.Click += (_, _) => Frame.Navigate(typeof(StudentDetailPage), new StudentDetailNavArgs(c.Id));
                Grid.SetColumn(openBtn, 1);
                row.Children.Add(openBtn);

                CommitCreatedPanel.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = BrushOf("KoSuccessSoftBrush"),
                    Child = row,
                });
            }

            CommitFailedPanel.Children.Clear();
            var failLines = result.Failed.Select(failure => $"Row #{failure.RowNumber} ({failure.Name}): {failure.Error}")
                .Concat(activationFailures.Select(failure => $"Row #{failure.RowNumber} ({failure.FullName}), portal activation: {failure.Error}"))
                .ToList();
            foreach (var line in failLines)
            {
                CommitFailedPanel.Children.Add(new TextBlock
                {
                    Text = line,
                    FontSize = 12,
                    Foreground = BrushOf("KoWarningBrush"),
                });
            }

            if (result.CreatedCount > 0 && failLines.Count == 0)
            {
                var ok = $"Batch import completed: {result.CreatedCount} student(s) created.";
                progress.CompleteSuccess("Batch Import Complete", ok, alsoWindowsToast: true, routeTag: "students");
                PageInfoBar.Severity = InfoBarSeverity.Success;
                PageInfoBar.Message = ok;
                PageInfoBar.IsOpen = true;
                _lastValidation = null;
            }
            else if (result.CreatedCount > 0)
            {
                var warn = summary;
                progress.CompleteWarning("Partial Batch Import", warn, "View Failures", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Batch Import Failures", warn, failLines, isWarning: true));
                PageInfoBar.Severity = InfoBarSeverity.Warning;
                PageInfoBar.Message = warn;
                PageInfoBar.IsOpen = true;
                _lastValidation = null;
            }
            else
            {
                var errMsg = $"No students were imported ({result.FailedCount} skipped or failed).";
                progress.CompleteError("Batch Import Failed", failLines.FirstOrDefault() ?? errMsg, "View Details", () => _ = ActionModalHelper.ShowOutcomeModalAsync(XamlRoot, "Batch Import Errors", errMsg, failLines, isError: true));
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = errMsg;
                PageInfoBar.IsOpen = true;
            }
        }
        finally
        {
            _isBusy = false;
            BatchInputBox.IsReadOnly = false;
            ValidateButton.IsEnabled = true;
            if (_lastValidation is null)
            {
                CommitButtonText.Text = "Import Completed";
            }
            else
            {
                UpdateCommitButton(_lastValidation);
            }
        }
    }

    private void ShowBanner(InfoBarSeverity severity, string message)
    {
        PageInfoBar.Severity = severity;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
        _feedback.Show(severity, message);
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);
}
