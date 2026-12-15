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

namespace KoAkademyDesktop.Views.Enrollments;

public sealed partial class EnrollmentPeriodPage : Page
{
    private readonly EnrollmentManagementService _service;
    private readonly AppSessionContext _session;
    private readonly AppFeedbackService _feedback;

    private EnrollmentPeriodDto? _period;
    private bool _suppressUpdates;
    private bool _isLoadedFromServer;

    public EnrollmentPeriodPage()
    {
        InitializeComponent();
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();
        _feedback = App.Services.GetRequiredService<AppFeedbackService>();

        Loaded += EnrollmentPeriodPage_Loaded;
        Unloaded += EnrollmentPeriodPage_Unloaded;
        ActualThemeChanged += (_, _) => UpdateLiveSummary();
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private void EnrollmentPeriodPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged -= Session_ContextChanged;
    }

    private void Session_ContextChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () => await LoadPeriodAsync());
    }

    private async void EnrollmentPeriodPage_Loaded(object sender, RoutedEventArgs e)
    {
        _session.ContextChanged -= Session_ContextChanged;
        _session.ContextChanged += Session_ContextChanged;
        await LoadPeriodAsync();
    }

    private async Task LoadPeriodAsync()
    {
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";
        _isLoadedFromServer = false;
        SaveButton.IsEnabled = false;
        using var loading = _feedback.BeginProgress("Loading Term Window", "Fetching enrollment period policy...");

        var res = await _service.GetEnrollmentPeriodAsync();
        if (!res.IsSuccess || res.Data is null)
        {
            var err = res.ErrorMessage ?? "Could not load enrollment window policy.";
            loading.CompleteError("Could Not Load Policy", err);
            PageInfoBar.Severity = InfoBarSeverity.Error;
            PageInfoBar.Message = err;
            PageInfoBar.IsOpen = true;
            return;
        }

        loading.Dispose();
        _period = res.Data;
        _isLoadedFromServer = true;
        SaveButton.IsEnabled = true;
        _suppressUpdates = true;
        RegStartBox.Text = TrimDate(_period.RegularStartsAt);
        RegEndBox.Text = TrimDate(_period.RegularEndsAt);
        LateStartBox.Text = TrimDate(_period.LateStartsAt);
        LateEndBox.Text = TrimDate(_period.LateEndsAt);
        AddDropBox.Text = TrimDate(_period.AddDropDeadlineAt);
        AutoLateFeeToggle.IsOn = _period.AutoApplyLateFee;
        LateFeeAmountBox.Value = _period.LateFeeAmount;
        LateFeeLabelBox.Text = string.IsNullOrWhiteSpace(_period.LateFeeLabel) ? "Late Registration Fee" : _period.LateFeeLabel;
        EnforceWindowsToggle.IsOn = _period.EnforceWindows;
        ManualCloseToggle.IsOn = _period.IsManuallyClosed;
        NotesBox.Text = _period.Notes ?? string.Empty;
        _suppressUpdates = false;

        UpdateLiveSummary();
    }

    private void PolicyControl_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded && !_suppressUpdates) UpdateLiveSummary();
    }

    private void LateFeeAmountBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (IsLoaded && !_suppressUpdates) UpdateLiveSummary();
    }

    private void UpdateLiveSummary()
    {
        var manuallyClosed = ManualCloseToggle.IsOn;
        var phaseLabel = manuallyClosed ? "Manually Closed" : (_period?.PhaseLabel ?? "Regular Window");
        var (bgKey, fgKey) = manuallyClosed
            ? ("KoDangerSoftBrush", "KoDangerBrush")
            : (_period?.Tone?.ToLowerInvariant() switch
            {
                "success" or "green" => ("KoSuccessSoftBrush", "KoSuccessBrush"),
                "warning" or "amber" => ("KoWarningSoftBrush", "KoWarningBrush"),
                "danger" or "red" or "destructive" => ("KoDangerSoftBrush", "KoDangerBrush"),
                _ => ("KoInfoSoftBrush", "KoInfoBrush"),
            });

        PhaseBadge.Background = BrushOf(bgKey);
        PhaseBadgeText.Foreground = BrushOf(fgKey);
        PhaseBadgeText.Text = phaseLabel;

        LiveStatusPanel.Children.Clear();

        void AddRow(string label, string val, string brushKey)
        {
            var g = new Grid { ColumnSpacing = 8 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var l = new TextBlock { Text = label, FontSize = 12, Foreground = BrushOf("TextFillColorSecondaryBrush") };
            var v = new TextBlock { Text = val, FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = BrushOf(brushKey) };
            Grid.SetColumn(l, 0); Grid.SetColumn(v, 1);
            g.Children.Add(l); g.Children.Add(v);
            LiveStatusPanel.Children.Add(g);
        }

        AddRow("Active Phase", phaseLabel, fgKey);
        AddRow("New Admissions", manuallyClosed ? "Blocked" : "Allowed", manuallyClosed ? "KoDangerBrush" : "KoSuccessBrush");
        AddRow("Window Enforcement", EnforceWindowsToggle.IsOn ? "Strict" : "Advisory", EnforceWindowsToggle.IsOn ? "KoInfoBrush" : "TextFillColorSecondaryBrush");

        var lateAmt = double.IsNaN(LateFeeAmountBox.Value) ? 0 : LateFeeAmountBox.Value;
        AddRow("Late Fee Policy", AutoLateFeeToggle.IsOn ? $"₱{lateAmt:N2} auto" : "Disabled", AutoLateFeeToggle.IsOn ? "KoWarningBrush" : "TextFillColorSecondaryBrush");
        AddRow("Add / Drop", _period?.AddDropOpen == true ? "Open" : "Closed", _period?.AddDropOpen == true ? "KoSuccessBrush" : "KoWarningBrush");
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_isLoadedFromServer)
        {
            _feedback.ShowWarning("Policy Not Loaded", "Reload this page before saving to avoid overwriting the term schedule.");
            return;
        }

        if (!TryValidateIsoDate("Regular Start", RegStartBox.Text, out var regStart)
            || !TryValidateIsoDate("Regular End", RegEndBox.Text, out var regEnd)
            || !TryValidateIsoDate("Late Start", LateStartBox.Text, out var lateStart)
            || !TryValidateIsoDate("Late End", LateEndBox.Text, out var lateEnd)
            || !TryValidateIsoDate("Add/Drop Deadline", AddDropBox.Text, out var addDrop))
        {
            return;
        }

        if (regStart.HasValue && regEnd.HasValue && regEnd < regStart)
        {
            ShowValidationError("Regular End date cannot be earlier than Regular Start date.");
            return;
        }

        if (lateStart.HasValue && lateEnd.HasValue && lateEnd < lateStart)
        {
            ShowValidationError("Late End date cannot be earlier than Late Start date.");
            return;
        }

        if (ManualCloseToggle.IsOn && _period?.IsManuallyClosed != true)
        {
            if (!await ActionModalHelper.ConfirmAsync(
                XamlRoot,
                "Manually Close Enrollment Window?",
                "Enabling Manual Close will immediately block all new admissions across both the Web Portal and Desktop workstations.",
                "Close Admissions",
                consequenceNote: "Registrars will need to turn Manual Close off before accepting new enrollments.",
                isDanger: true))
            {
                return;
            }
        }

        await ActionModalHelper.RunButtonBusyAsync(SaveButton, "Saving...", async () =>
        {
            using var progress = _feedback.BeginProgress("Saving Term Window", "Updating enrollment window policy...");
            var res = await _service.SaveEnrollmentPeriodAsync(new UpsertEnrollmentPeriodRequest(
                RegularStartsAt: NullIfEmpty(RegStartBox.Text),
                RegularEndsAt: NullIfEmpty(RegEndBox.Text),
                LateStartsAt: NullIfEmpty(LateStartBox.Text),
                LateEndsAt: NullIfEmpty(LateEndBox.Text),
                AddDropDeadlineAt: NullIfEmpty(AddDropBox.Text),
                LateFeeAmount: double.IsNaN(LateFeeAmountBox.Value) ? 0 : LateFeeAmountBox.Value,
                LateFeeLabel: string.IsNullOrWhiteSpace(LateFeeLabelBox.Text) ? "Late Registration Fee" : LateFeeLabelBox.Text.Trim(),
                AutoApplyLateFee: AutoLateFeeToggle.IsOn,
                EnforceWindows: EnforceWindowsToggle.IsOn,
                IsManuallyClosed: ManualCloseToggle.IsOn,
                Notes: NullIfEmpty(NotesBox.Text)));

            if (res.IsSuccess && res.Data is not null)
            {
                _period = res.Data;
                UpdateLiveSummary();
                var okMsg = $"Enrollment window saved ({_period.PhaseLabel}).";
                progress.CompleteSuccess("Term Window Saved", okMsg);
                EnrollmentPageFeedback.PendingResult = ApiResult<string>.Success(okMsg);
                NavigateBack();
            }
            else
            {
                var err = res.ErrorMessage ?? "Could not save enrollment window configuration.";
                progress.CompleteError("Save Failed", err);
                PageInfoBar.Severity = InfoBarSeverity.Error;
                PageInfoBar.Message = err;
                PageInfoBar.IsOpen = true;
            }
        });
    }

    private bool TryValidateIsoDate(string fieldLabel, string? raw, out DateOnly? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d))
        {
            parsed = d;
            return true;
        }

        ShowValidationError($"{fieldLabel} must use YYYY-MM-DD format (e.g. 2026-08-15).");
        return false;
    }

    private void ShowValidationError(string message)
    {
        PageInfoBar.Severity = InfoBarSeverity.Warning;
        PageInfoBar.Message = message;
        PageInfoBar.IsOpen = true;
        _feedback.ShowWarning("Check Dates", message);
    }

    private void BackToEnrollments_Click(object sender, RoutedEventArgs e) => NavigateBack();

    private void NavigateBack()
    {
        if (Frame is not null && Frame.CanGoBack) Frame.GoBack();
        else Frame?.Navigate(typeof(EnrollmentsPage));
    }

    private static string TrimDate(string? iso) => string.IsNullOrWhiteSpace(iso) ? "" : (iso.Length >= 10 ? iso[..10] : iso);
    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
