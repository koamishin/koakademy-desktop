using System.Diagnostics;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Services.Theming;
using KoAkademyDesktop.Services.Updates;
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
    private bool _isInstalling;
    private bool _isUnloaded;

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

        var versionTransition = $"v{updateService.CurrentVersionDisplay}  →  v{release.VersionString}";
        UpdateDialogVersionText.Text = versionTransition;
        AutomationProperties.SetName(UpdateDialogVersionText, versionTransition);

        if (release.PublishedAt is not null)
        {
            ReleaseDateText.Text = release.PublishedAt.Value.ToLocalTime().ToString("MMM d, yyyy");
            ReleaseDateText.Visibility = Visibility.Visible;
        }

        var installerKind = ResolveInstallerKind(release.InstallerAssetName);
        AssetSizeBadgeText.Text = release.InstallerSizeBytes > 0
            ? $"{installerKind} · {AppUpdateService.FormatBytes(release.InstallerSizeBytes)}"
            : installerKind;

        RenderConciseHighlights(release.ReleaseNotes);

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) && !release.IsSimulated)
        {
            PrimaryButtonText = "Open Download Page";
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
    }

    private void UpdateAvailableDialog_ActualThemeChanged(FrameworkElement sender, object args)
    {
        RefreshHighlightBulletBrushes();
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
                Width = 5,
                Height = 5,
                Margin = new Thickness(0, 6.5, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
                Fill = accentBrush,
            };
            _highlightBullets.Add(dot);

            var text = new TextBlock
            {
                Text = highlight,
                FontSize = 12.5,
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

    private static string ResolveInstallerKind(string? assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName))
        {
            return "Installer";
        }

        if (assetName.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)
            || assetName.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase))
        {
            return "MSIX";
        }

        if (assetName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
        {
            return "MSI";
        }

        if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return "EXE";
        }

        return "Installer";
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
        IsPrimaryButtonEnabled = false;
        SkipVersionButton.Visibility = Visibility.Collapsed;
        CloseButtonText = "Cancel";
        UpdateProgressPanel.Visibility = Visibility.Visible;
        ProgressStageText.Text = "Preparing download...";
        ProgressPercentText.Text = "0%";
        DownloadProgressBar.IsIndeterminate = false;
        DownloadProgressBar.Value = 0;
        UpdateDialogStatusBar.IsOpen = false;

        var cts = new CancellationTokenSource();
        _downloadCts = cts;
        var progress = new Progress<UpdateDownloadProgress>(update =>
        {
            if (_isUnloaded || !_isInstalling)
            {
                return;
            }

            ProgressStageText.Text = update.Stage;
            if (update.Percentage is double pct)
            {
                DownloadProgressBar.IsIndeterminate = false;
                DownloadProgressBar.Value = pct;
                ProgressPercentText.Text = $"{pct:0}%";
            }
            else
            {
                DownloadProgressBar.IsIndeterminate = true;
                ProgressPercentText.Text = AppUpdateService.FormatBytes(update.BytesReceived);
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
            UpdateDialogStatusBar.Severity = InfoBarSeverity.Success;
            UpdateDialogStatusBar.Title = result.ShouldExitApp
                ? "Restarting to Apply Update"
                : result.RequiresManualInstallerCompletion
                    ? "Installer Launched"
                    : "Update Installed";
            UpdateDialogStatusBar.Message = result.Message;
            UpdateDialogStatusBar.IsOpen = true;

            if (result.ShouldExitApp)
            {
                ProgressStageText.Text = "Closing app for silent update...";
                DownloadProgressBar.IsIndeterminate = true;
                ProgressPercentText.Text = string.Empty;
                IsPrimaryButtonEnabled = false;
                SkipVersionButton.Visibility = Visibility.Collapsed;
                CloseButtonText = "Restarting...";
                await Task.Delay(350);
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
            ProgressStageText.Text = "Complete";
            CloseButtonText = "Done";
        }
        else if (result.IsCancelled)
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            ProgressPercentText.Text = "0%";
            IsPrimaryButtonEnabled = true;
            SkipVersionButton.Visibility = Visibility.Visible;
            CloseButtonText = "Later";

            UpdateDialogStatusBar.Severity = InfoBarSeverity.Informational;
            UpdateDialogStatusBar.Title = "Update Cancelled";
            UpdateDialogStatusBar.Message = "Update download cancelled.";
            UpdateDialogStatusBar.IsOpen = true;
        }
        else
        {
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 0;
            ProgressPercentText.Text = "0%";
            IsPrimaryButtonEnabled = true;
            SkipVersionButton.Visibility = Visibility.Visible;
            CloseButtonText = "Later";

            UpdateDialogStatusBar.Severity = InfoBarSeverity.Error;
            UpdateDialogStatusBar.Title = "Update Failed";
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
