using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Hardware;
using KoAkademyDesktop.Services.Resilience;
using KoAkademyDesktop.Services.Theming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class WalkUpScanDialog : ContentDialog
{
    private readonly AdminWorkspaceService _workspaceService;
    private readonly EnrollmentManagementService _enrollmentService;
    private readonly string? _initialScan;

    private string? _resolvedStudentId;
    private string? _resolvedEnrollmentId;
    private CancellationTokenSource? _lookupCts;

    public WalkUpScanDialog(string? initialScan = null)
    {
        InitializeComponent();
        Loaded += (_, _) => SemanticIconHelper.EnhanceVisualTree(this);
        _workspaceService = App.Services.GetRequiredService<AdminWorkspaceService>();
        _enrollmentService = App.Services.GetRequiredService<EnrollmentManagementService>();
        _initialScan = initialScan;

        Loaded += WalkUpScanDialog_Loaded;
        Unloaded += WalkUpScanDialog_Unloaded;
    }

    public string? RequestedAction { get; private set; }
    public string? RequestedStudentQuery => _resolvedStudentId ?? ScanInputBox.Text.Trim();
    public string? RequestedEnrollmentId => _resolvedEnrollmentId;

    private async void WalkUpScanDialog_Loaded(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_initialScan))
        {
            ScanInputBox.Text = _initialScan;
            await ExecuteLookupAsync(_initialScan);
        }
        else
        {
            ScanInputBox.Focus(FocusState.Programmatic);
        }
    }

    private void WalkUpScanDialog_Unloaded(object sender, RoutedEventArgs e)
    {
        _lookupCts?.Cancel();
        _lookupCts?.Dispose();
    }

    public async Task ApplyExternalScanAsync(string rawScan)
    {
        ScanInputBox.Text = rawScan;
        await ExecuteLookupAsync(rawScan);
    }

    private async void LookupButton_Click(object sender, RoutedEventArgs e)
    {
        await ExecuteLookupAsync(ScanInputBox.Text);
    }

    private async void ScanInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await ExecuteLookupAsync(ScanInputBox.Text);
        }
    }

    private async Task ExecuteLookupAsync(string rawInput)
    {
        var trimmed = rawInput.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        _lookupCts?.Cancel();
        _lookupCts = new CancellationTokenSource();
        var ct = _lookupCts.Token;

        var parsed = BarcodeScannerService.ParseScan(trimmed);
        ScanTypeCaptionText.Text = $"Detected {parsed.Kind}: {parsed.NormalizedToken}";

        LoadingRing.IsActive = true;
        LoadingPanel.Visibility = Visibility.Visible;
        StatusBannerBorder.Visibility = Visibility.Collapsed;
        StudentResultCard.Visibility = Visibility.Collapsed;
        LookupButton.IsEnabled = false;
        _resolvedStudentId = null;
        _resolvedEnrollmentId = null;

        try
        {
            var verifyTask = _workspaceService.VerifyStudentGateAsync(parsed.NormalizedToken, ct);
            var studentsTask = _workspaceService.GetStudentsAsync(parsed.NormalizedToken, ct);
            var enrollmentsTask = _enrollmentService.GetWorkspaceAsync(query: parsed.NormalizedToken, ct: ct);

            await Task.WhenAll(verifyTask, studentsTask, enrollmentsTask);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            var verify = verifyTask.Result;
            var studentMatch = studentsTask.Result.IsSuccess
                ? studentsTask.Result.Data?.FirstOrDefault(s =>
                    string.Equals(s.StudentId, parsed.NormalizedToken, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.Email, parsed.NormalizedToken, StringComparison.OrdinalIgnoreCase))
                  ?? studentsTask.Result.Data?.FirstOrDefault()
                : null;

            var enrollmentMatch = enrollmentsTask.Result.IsSuccess
                ? enrollmentsTask.Result.Data?.Data?.FirstOrDefault()
                : null;

            _resolvedEnrollmentId = enrollmentMatch?.Id;

            if (verify.IsSuccess && verify.Data is { Exists: true } gate)
            {
                _resolvedStudentId = !string.IsNullOrWhiteSpace(gate.StudentId) ? gate.StudentId : studentMatch?.StudentId;
                var isHold = string.Equals(gate.Status, "hold", StringComparison.OrdinalIgnoreCase)
                    || (studentMatch is not null && (studentMatch.ActiveHoldsCount > 0 || !studentMatch.IsCleared));

                ShowBanner(
                    isHold ? "BLOCKING HOLD DETECTED" : "VERIFIED · ACTIVE STUDENT",
                    gate.Note ?? (isHold ? "Review active holds before clearance." : "Account is verified and ready for counter service."),
                    isHold ? "KoDanger" : "KoSuccess",
                    isHold ? "\uE7BA" : "\uE73E");

                var sound = App.Services.GetRequiredService<CounterSoundService>();
                if (isHold) sound.PlayWarning();
                else sound.PlaySuccess();

                PopulateStudentCard(
                    fullName: gate.FullName ?? studentMatch?.FullName ?? "Student",
                    studentId: _resolvedStudentId ?? parsed.NormalizedToken,
                    program: studentMatch?.ProgramTitle ?? gate.Program ?? "Student",
                    yearOrEmail: studentMatch is not null ? $"{studentMatch.YearLevel} · {studentMatch.Email}" : (gate.Email ?? string.Empty),
                    isCleared: !isHold,
                    studentMatch: studentMatch);

                App.Services.GetRequiredService<WorkstationActivityService>().Record(
                    category: "scan",
                    title: $"Verified {gate.FullName ?? studentMatch?.FullName ?? parsed.NormalizedToken}",
                    subtitle: $"{_resolvedStudentId ?? parsed.NormalizedToken} · {(isHold ? "Blocking Hold" : "Cleared")}",
                    routeTag: "students");
            }
            else if (studentMatch is not null)
            {
                _resolvedStudentId = studentMatch.StudentId;
                var isHold = studentMatch.ActiveHoldsCount > 0 || !studentMatch.IsCleared;
                ShowBanner(
                    isHold ? "STUDENT FOUND · HOLD ACTIVE" : "STUDENT FOUND",
                    $"{studentMatch.FullName} ({studentMatch.StudentId}) · {studentMatch.Program}",
                    isHold ? "KoWarning" : "KoSuccess",
                    isHold ? "\uE7BA" : "\uE73E");

                PopulateStudentCard(
                    fullName: studentMatch.FullName,
                    studentId: studentMatch.StudentId,
                    program: studentMatch.ProgramTitle,
                    yearOrEmail: $"{studentMatch.YearLevel} · {studentMatch.Email}",
                    isCleared: !isHold,
                    studentMatch: studentMatch);
            }
            else if (enrollmentMatch is not null)
            {
                _resolvedStudentId = enrollmentMatch.StudentId;
                ShowBanner(
                    "ENROLLMENT RECORD LOCATED",
                    $"{enrollmentMatch.StudentName} ({enrollmentMatch.StudentId}) · {enrollmentMatch.Program} · {enrollmentMatch.Status}",
                    "KoInfo",
                    "\uE7BE");

                PopulateStudentCard(
                    fullName: enrollmentMatch.StudentName,
                    studentId: enrollmentMatch.StudentId,
                    program: enrollmentMatch.Program,
                    yearOrEmail: $"Year {enrollmentMatch.YearLevel} · {enrollmentMatch.Status}",
                    isCleared: true,
                    studentMatch: null);
            }
            else
            {
                ShowBanner(
                    "NO MATCHING RECORD",
                    verify.Data?.Note ?? $"No student, enrollment, or receipt matched '{parsed.NormalizedToken}'.",
                    "KoWarning",
                    "\uE7BA");
            }
        }
        catch (TaskCanceledException)
        {
        }
        finally
        {
            LoadingRing.IsActive = false;
            LoadingPanel.Visibility = Visibility.Collapsed;
            LookupButton.IsEnabled = true;
            ScanInputBox.SelectAll();
            ScanInputBox.Focus(FocusState.Programmatic);
        }
    }

    private void PopulateStudentCard(
        string fullName,
        string studentId,
        string program,
        string yearOrEmail,
        bool isCleared,
        StudentItemDto? studentMatch)
    {
        StudentAvatar.DisplayName = fullName;
        StudentNameText.Text = fullName;
        StudentSubText.Text = $"{studentId} · {program}" + (string.IsNullOrWhiteSpace(yearOrEmail) ? string.Empty : $" · {yearOrEmail}");

        ClearancePillText.Text = isCleared ? "Cleared" : "Hold Active";
        ClearancePillBorder.Background = ThemeBrushHelper.GetBrush(this, isCleared ? "KoSuccessSoftBrush" : "KoDangerSoftBrush");
        ClearancePillText.Foreground = ThemeBrushHelper.GetBrush(this, isCleared ? "KoSuccessBrush" : "KoDangerBrush");

        if (studentMatch is not null)
        {
            AssessedText.Text = studentMatch.TuitionFormatted;
            PaidText.Text = studentMatch.PaidFormatted;
            BalanceText.Text = studentMatch.BalanceFormatted;
            BalanceText.Foreground = ThemeBrushHelper.GetBrush(
                this,
                studentMatch.Balance > 0 ? "KoWarningBrush" : "KoSuccessBrush");
            FinanceSnapshotGrid.Visibility = Visibility.Visible;
        }
        else
        {
            FinanceSnapshotGrid.Visibility = Visibility.Collapsed;
        }

        HoldsPanel.Children.Clear();
        if (studentMatch?.ActiveHolds is { Count: > 0 } holds)
        {
            foreach (var h in holds)
            {
                HoldsPanel.Children.Add(new Border
                {
                    Padding = new Thickness(10, 6, 10, 6),
                    CornerRadius = new CornerRadius(6),
                    Background = ThemeBrushHelper.GetBrush(this, "KoDangerSoftBrush"),
                    Child = new TextBlock
                    {
                        Text = $"Hold ({h.Office}): {h.Title}",
                        FontSize = 11.5,
                        Foreground = ThemeBrushHelper.GetBrush(this, "KoDangerBrush"),
                        TextWrapping = TextWrapping.Wrap,
                    },
                });
            }

            HoldsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            HoldsPanel.Visibility = Visibility.Collapsed;
        }

        OpenEnrollmentButton.Content = _resolvedEnrollmentId is not null ? "Open Enrollment" : "Enrollments";
        StudentResultCard.Visibility = Visibility.Visible;
    }

    private void ShowBanner(string title, string detail, string tonePrefix, string glyph)
    {
        StatusBannerBorder.Background = ThemeBrushHelper.GetBrush(this, $"{tonePrefix}SoftBrush");
        StatusBannerBorder.BorderBrush = ThemeBrushHelper.GetBrush(this, $"{tonePrefix}Brush");
        StatusBannerIcon.Glyph = glyph;
        StatusBannerIcon.Foreground = ThemeBrushHelper.GetBrush(this, $"{tonePrefix}Brush");
        StatusBannerTitle.Text = title;
        StatusBannerTitle.Foreground = ThemeBrushHelper.GetBrush(this, $"{tonePrefix}Brush");
        StatusBannerDetail.Text = detail;
        StatusBannerBorder.Visibility = Visibility.Visible;
    }

    private void CollectPaymentButton_Click(object sender, RoutedEventArgs e)
    {
        RequestedAction = "pos";
        Hide();
    }

    private void OpenEnrollmentButton_Click(object sender, RoutedEventArgs e)
    {
        RequestedAction = "enrollment";
        Hide();
    }

    private void OpenStudentButton_Click(object sender, RoutedEventArgs e)
    {
        RequestedAction = "students";
        Hide();
    }
}
