using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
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

    private EnrollmentPeriodDto? _period;
    private bool _suppressUpdates;

    public EnrollmentPeriodPage()
    {
        InitializeComponent();
        _service = App.Services.GetRequiredService<EnrollmentManagementService>();
        _session = App.Services.GetRequiredService<AppSessionContext>();

        Loaded += EnrollmentPeriodPage_Loaded;
        ActualThemeChanged += (_, _) => UpdateLiveSummary();
    }

    private Brush BrushOf(string key) => ThemeBrushHelper.GetBrush(this, key);

    private async void EnrollmentPeriodPage_Loaded(object sender, RoutedEventArgs e)
    {
        SubtitleText.Text = $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}";

        var res = await _service.GetEnrollmentPeriodAsync();
        if (!res.IsSuccess || res.Data is null)
        {
            PageInfoBar.Severity = InfoBarSeverity.Error;
            PageInfoBar.Message = res.ErrorMessage ?? "Could not load enrollment window policy.";
            PageInfoBar.IsOpen = true;
            return;
        }

        _period = res.Data;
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
        SaveButton.IsEnabled = false;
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
        SaveButton.IsEnabled = true;

        if (res.IsSuccess && res.Data is not null)
        {
            _period = res.Data;
            UpdateLiveSummary();
            EnrollmentPageFeedback.PendingResult = ApiResult<string>.Success($"Enrollment window saved ({_period.PhaseLabel}).");
            NavigateBack();
        }
        else
        {
            PageInfoBar.Severity = InfoBarSeverity.Error;
            PageInfoBar.Message = res.ErrorMessage ?? "Could not save enrollment window configuration.";
            PageInfoBar.IsOpen = true;
        }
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
