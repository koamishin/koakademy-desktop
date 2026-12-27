using System.Diagnostics;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Services.Updates;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class UpdateAvailableDialog : ContentDialog
{
    private readonly IAppUpdateService _updateService;
    private readonly UpdateReleaseInfo _release;
    private readonly List<Ellipse> _highlightBullets = [];
    private CancellationTokenSource? _downloadCts;
    private Stopwatch? _downloadTimer;
    private bool _isInstalling;
    private bool _isUnloaded;
    private int _currentStageIndex; // 0 = idle/download, 1 = verify, 2 = install, 3 = done

    public bool SkippedVersion { get; private set; }

    public UpdateAvailableDialog(IAppUpdateService updateService, UpdateReleaseInfo release)
    {
        InitializeComponent();

        _updateService = updateService;
        _release = release;

        var headline = string.IsNullOrWhiteSpace(release.Title)
            ? $"{BrandConfig.AppName} v{release.VersionString}"
            : release.Title.Trim();
        UpdateDialogHeadlineText.Text = headline;
        AutomationProperties.SetName(UpdateDialogHeadlineText, headline);

        // Friendly single-line metadata subtitle instead of developer monospace pills
        var metaParts = new List<string> { $"From v{updateService.CurrentVersionDisplay}" };
        if (release.PublishedAt is not null)
        {
            metaParts.Add(release.PublishedAt.Value.ToLocalTime().ToString("MMM d, yyyy"));
            ReleaseDateText.Text = release.PublishedAt.Value.ToLocalTime().ToString("MMM d, yyyy");
            ReleaseDateText.Visibility = Visibility.Collapsed;
        }
        if (release.InstallerSizeBytes > 0)
        {
            metaParts.Add(AppUpdateService.FormatBytes(release.InstallerSizeBytes));
        }
        var versionSubtitle = string.Join("  ·  ", metaParts);
        UpdateDialogVersionText.Text = versionSubtitle;
        AutomationProperties.SetName(UpdateDialogVersionText, versionSubtitle);

        RenderConciseHighlights(release.ReleaseNotes);

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) && !release.IsSimulated)
        {
            PrimaryButtonText = "Open download page";
        }

        if (string.IsNullOrWhiteSpace(release.HtmlUrl))
        {
            ViewReleaseNotesButton.Visibility = Visibility.Collapsed;
        }

        Loaded += UpdateAvailableDialog_Loaded;
        Unloaded += UpdateAvailableDialog_Unloaded;
        ActualThemeChanged += UpdateAvailableDialog_ActualThemeChanged;
        PrimaryButtonClick += UpdateAvailableDialog_PrimaryButtonClick;
        CloseButtonClick += UpdateAvailableDialog_CloseButtonClick;
    }

    private void UpdateAvailableDialog_Loaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = false;
        if (XamlRoot?.Content is FrameworkElement rootElement)
        {
            RequestedTheme = rootElement.ActualTheme;
        }

        RefreshHighlightBulletBrushes();
        ApplyStageVisuals(_currentStageIndex);
    }

    private void UpdateAvailableDialog_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RefreshHighlightBulletBrushes();
        ApplyStageVisuals(_currentStageIndex);
    }

    private void UpdateAvailableDialog_Unloaded(object sender, RoutedEventArgs e)
    {
        _isUnloaded = true;
        var cts = _downloadCts;
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void RefreshHighlightBulletBrushes()
    {
        if (_highlightBullets.Count == 0)
        {
            return;
        }

        var accentBrush = ThemeBrushHelper.GetBrush(this, "KoBrandAccentBrush");
        foreach (var bullet in _highlightBullets)
        {
            bullet.Fill = accentBrush;
        }
    }

    private void RenderConciseHighlights(string? rawReleaseNotes)
    {
        UpdateDialogSummaryList.Children.Clear();
        _highlightBullets.Clear();
        var summary = UpdateSummaryFormatter.Format(rawReleaseNotes);
        var items = summary.Highlights.Count > 0
            ? summary.Highlights
            : new[] { summary.Headline };

        var accentBrush = ThemeBrushHelper.GetBrush(this, "KoBrandAccentBrush");

        foreach (var highlight in items.Take(3))
        {
            var row = new Grid { ColumnSpacing = 9 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var dot = new Ellipse
            {
                Width = 6,
                Height = 6,
                Margin = new Thickness(0, 6.5, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Fill = accentBrush,
            };
            _highlightBullets.Add(dot);

            var text = new TextBlock
            {
                Text = highlight,
                FontSize = 12.5,
                LineHeight = 18,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
            };
            AutomationProperties.SetName(text, highlight);

            Grid.SetColumn(dot, 0);
            Grid.SetColumn(text, 1);
            row.Children.Add(dot);
            row.Children.Add(text);
            UpdateDialogSummaryList.Children.Add(row);
        }
    }

    private void ApplyStageVisuals(int stageIndex)
    {
        _currentStageIndex = stageIndex;
        ApplyStepNode(StepDownloadDot, StepDownloadIcon, StepDownloadLabel, "1", stageIndex, stepOrder: 0);
        ApplyStepNode(StepVerifyDot, StepVerifyIcon, StepVerifyLabel, "2", stageIndex, stepOrder: 1);
        ApplyStepNode(StepInstallDot, StepInstallIcon, StepInstallLabel, "3", stageIndex, stepOrder: 2);
    }

    private void ApplyStepNode(Border dot, TextBlock icon, TextBlock label, string number, int currentStage, int stepOrder)
    {
        if (currentStage > stepOrder)
        {
            dot.Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
            icon.Text = "✓";
            icon.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            label.FontWeight = FontWeights.Normal;
            label.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
        }
        else if (currentStage == stepOrder)
        {
            dot.Background = ThemeBrushHelper.GetBrush(this, "KoBrandAccentSoftBrush");
            icon.Text = number;
            icon.Foreground = ThemeBrushHelper.GetBrush(this, "KoBrandAccentBrush");
            label.FontWeight = FontWeights.SemiBold;
            label.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorPrimaryBrush");
        }
        else
        {
            dot.Background = ThemeBrushHelper.GetBrush(this, "KoSurfaceSubtleBrush");
            icon.Text = number;
            icon.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorTertiaryBrush");
            label.FontWeight = FontWeights.Normal;
            label.Foreground = ThemeBrushHelper.GetBrush(this, "TextFillColorTertiaryBrush");
        }
    }

    private async void UpdateAvailableDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_release.InstallerDownloadUrl) && !_release.IsSimulated)
        {
            OpenUrl(_release.HtmlUrl);
            return;
        }

        args.Cancel = true;
        if (_isInstalling)
        {
            return;
        }

        _isInstalling = true;
        _downloadTimer = Stopwatch.StartNew();
        IsPrimaryButtonEnabled = false;
        PrimaryButtonText = "Downloading…";
        SkipVersionButton.Visibility = Visibility.Collapsed;
        CloseButtonText = "Cancel download";
        UpdateProgressPanel.Visibility = Visibility.Visible;
        ProgressStageText.Text = "Connecting to update server…";
        ProgressPercentText.Text = "0%";
        ProgressBytesText.Text = _release.InstallerSizeBytes > 0
            ? $"0 MB of {AppUpdateService.FormatBytes(_release.InstallerSizeBytes)}"
            : "Preparing download…";
        ProgressEtaText.Text = string.Empty;
        DownloadProgressBar.IsIndeterminate = true;
        DownloadProgressBar.Value = 0;
        UpdateDialogStatusBar.IsOpen = false;
        StatusBadge.Background = ThemeBrushHelper.GetBrush(this, "KoInfoSoftBrush");
        StatusBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "KoInfoBrush");
        StatusBadgeText.Text = "UPDATING";
        ApplyStageVisuals(0);

        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        var progress = new Progress<UpdateDownloadProgress>(update =>
        {
            if (_isUnloaded || !_isInstalling)
            {
                return;
            }

            var stageLower = (update.Stage ?? string.Empty).ToLowerInvariant();
            if (stageLower.Contains("install") || stageLower.Contains("relaunch") || stageLower.Contains("restart"))
            {
                ApplyStageVisuals(2);
                PrimaryButtonText = "Installing…";
                ProgressStageText.Text = "Starting installer…";
                ProgressBytesText.Text = "Almost done";
                ProgressEtaText.Text = string.Empty;
            }
            else if (stageLower.Contains("verif") || stageLower.Contains("checksum") || stageLower.Contains("sha"))
            {
                ApplyStageVisuals(1);
                PrimaryButtonText = "Verifying…";
                ProgressStageText.Text = "Verifying update…";
                ProgressBytesText.Text = "Checking file integrity";
                ProgressEtaText.Text = string.Empty;
                DownloadProgressBar.IsIndeterminate = true;
                ProgressPercentText.Text = "100%";
                return;
            }
            else
            {
                ApplyStageVisuals(0);
                PrimaryButtonText = "Downloading…";
                ProgressStageText.Text = stageLower.Contains("connect") ? "Connecting to update server…" : "Downloading update…";

                if (update.TotalBytes is > 0)
                {
                    ProgressBytesText.Text = $"{AppUpdateService.FormatBytes(update.BytesReceived)} of {AppUpdateService.FormatBytes(update.TotalBytes.Value)}";
                }
                else if (update.BytesReceived > 0)
                {
                    ProgressBytesText.Text = $"{AppUpdateService.FormatBytes(update.BytesReceived)} downloaded";
                }

                // Friendly live speed & ETA readout once transfer starts
                var elapsedSec = _downloadTimer?.Elapsed.TotalSeconds ?? 0;
                if (elapsedSec > 0.6 && update.BytesReceived > 64 * 1024)
                {
                    var bytesPerSec = update.BytesReceived / elapsedSec;
                    var speedLabel = $"{AppUpdateService.FormatBytes((long)bytesPerSec)}/s";
                    if (update.TotalBytes is > 0 && update.TotalBytes.Value > update.BytesReceived && bytesPerSec > 1024)
                    {
                        var remainingSec = (update.TotalBytes.Value - update.BytesReceived) / bytesPerSec;
                        var etaLabel = FormatEta(remainingSec);
                        ProgressEtaText.Text = $"{speedLabel} · {etaLabel}";
                    }
                    else
                    {
                        ProgressEtaText.Text = speedLabel;
                    }
                }
            }

            if (update.Percentage is double pct)
            {
                DownloadProgressBar.IsIndeterminate = false;
                DownloadProgressBar.Value = pct;
                ProgressPercentText.Text = $"{pct:0}%";
            }
            else
            {
                DownloadProgressBar.IsIndeterminate = true;
                ProgressPercentText.Text = string.Empty;
            }
        });

        UpdateInstallResult result;
        try
        {
            result = await _updateService.DownloadAndInstallAsync(_release, progress, cts.Token);
        }
        catch (OperationCanceledException)
        {
            result = new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "Update download was cancelled.",
                IsCancelled: true);
        }
        finally
        {
            _isInstalling = false;
            _downloadTimer?.Stop();
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
            }
            cts.Dispose();
        }

        if (_isUnloaded)
        {
            return;
        }

        if (result.IsSuccess)
        {
            ApplyStageVisuals(3);
            HeroIconTile.Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
            HeroIconGlyph.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            HeroIconGlyph.Glyph = "\uE73E";
            StatusBadge.Background = ThemeBrushHelper.GetBrush(this, "KoSuccessSoftBrush");
            StatusBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "KoSuccessBrush");
            StatusBadgeText.Text = result.ShouldExitApp ? "RESTARTING" : "INSTALLED";

            UpdateDialogStatusBar.Severity = InfoBarSeverity.Success;
            UpdateDialogStatusBar.Title = result.ShouldExitApp
                ? "Ready to restart"
                : result.RequiresManualInstallerCompletion
                    ? "Installer launched"
                    : "Update installed";
            UpdateDialogStatusBar.Message = result.Message;
            UpdateDialogStatusBar.IsOpen = true;

            if (result.ShouldExitApp)
            {
                ProgressStageText.Text = "Restarting to finish update…";
                ProgressBytesText.Text = $"{BrandConfig.AppName} will reopen automatically";
                ProgressEtaText.Text = string.Empty;
                DownloadProgressBar.IsIndeterminate = true;
                ProgressPercentText.Text = string.Empty;
                IsPrimaryButtonEnabled = false;
                PrimaryButtonText = "Restarting…";
                SkipVersionButton.Visibility = Visibility.Collapsed;
                CloseButtonText = "Please wait";
                IsSecondaryButtonEnabled = false;
                await Task.Delay(400);
                if (App.MainWindowInstance is not null)
                {
                    App.MainWindowInstance.ExitApplicationExplicitly();
                }
                else
                {
                    Application.Current.Exit();
                }

                return;
            }

            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 100;
            ProgressPercentText.Text = "100%";
            ProgressStageText.Text = "Update complete";
            ProgressBytesText.Text = "You're all set";
            ProgressEtaText.Text = string.Empty;
            AutoRestartHint.Visibility = Visibility.Collapsed;
            PrimaryButtonText = string.Empty;
            IsPrimaryButtonEnabled = false;
            CloseButtonText = "Done";
        }
        else if (result.IsCancelled)
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            ProgressPercentText.Text = "0%";
            ProgressEtaText.Text = string.Empty;
            PrimaryButtonText = "Update now";
            IsPrimaryButtonEnabled = true;
            SkipVersionButton.Visibility = Visibility.Visible;
            CloseButtonText = "Later";
            StatusBadge.Background = ThemeBrushHelper.GetBrush(this, "KoInfoSoftBrush");
            StatusBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "KoInfoBrush");
            StatusBadgeText.Text = "UPDATE AVAILABLE";

            UpdateDialogStatusBar.Severity = InfoBarSeverity.Informational;
            UpdateDialogStatusBar.Title = "Download paused";
            UpdateDialogStatusBar.Message = "You can start the update again anytime.";
            UpdateDialogStatusBar.IsOpen = true;
        }
        else
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            ProgressPercentText.Text = "0%";
            ProgressEtaText.Text = string.Empty;
            PrimaryButtonText = "Try again";
            IsPrimaryButtonEnabled = true;
            SkipVersionButton.Visibility = Visibility.Visible;
            CloseButtonText = "Later";
            HeroIconTile.Background = ThemeBrushHelper.GetBrush(this, "KoDangerSoftBrush");
            HeroIconGlyph.Foreground = ThemeBrushHelper.GetBrush(this, "KoDangerBrush");
            HeroIconGlyph.Glyph = "\uE783";
            StatusBadge.Background = ThemeBrushHelper.GetBrush(this, "KoDangerSoftBrush");
            StatusBadgeText.Foreground = ThemeBrushHelper.GetBrush(this, "KoDangerBrush");
            StatusBadgeText.Text = "UPDATE FAILED";

            UpdateDialogStatusBar.Severity = InfoBarSeverity.Error;
            UpdateDialogStatusBar.Title = "Couldn't complete the update";
            UpdateDialogStatusBar.Message = result.Message;
            UpdateDialogStatusBar.IsOpen = true;
        }
    }

    private void UpdateAvailableDialog_CloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_isInstalling)
        {
            args.Cancel = true;
            try
            {
                _downloadCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private void SkipVersionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstalling)
        {
            return;
        }

        _updateService.SkipVersion(_release.VersionString);
        SkippedVersion = true;
        Hide();
    }

    private void ViewReleaseNotesButton_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl(_release.HtmlUrl);
    }

    private static string FormatEta(double seconds)
    {
        if (seconds < 2) return "a moment left";
        if (seconds < 60) return $"~{Math.Ceiling(seconds):0}s left";
        var mins = Math.Ceiling(seconds / 60.0);
        return mins <= 1 ? "~1 min left" : $"~{mins:0} mins left";
    }

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !UpdateReleaseEvaluator.IsTrustedHttpsDownloadUri(url, out var safeUri)
            || !string.IsNullOrEmpty(safeUri.UserInfo))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(safeUri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch error.
        }
    }
}
