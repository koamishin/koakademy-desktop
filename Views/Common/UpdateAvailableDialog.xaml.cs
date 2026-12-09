using System.Diagnostics;
using KoAkademyDesktop.Services.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Views.Common;

public sealed partial class UpdateAvailableDialog : ContentDialog
{
    private readonly AppUpdateService _updateService;
    private readonly UpdateReleaseInfo _release;
    private CancellationTokenSource? _downloadCts;
    private bool _isInstalling;

    public UpdateAvailableDialog(AppUpdateService updateService, UpdateReleaseInfo release)
    {
        InitializeComponent();

        _updateService = updateService;
        _release = release;

        Title = $"Update Available · v{release.VersionString}";
        ReleaseTitleText.Text = release.Title;

        var publishedPart = release.PublishedAt is not null
            ? $" · Released {release.PublishedAt.Value.ToLocalTime():MMM d, yyyy}"
            : string.Empty;
        VersionSummaryText.Text = $"v{updateService.CurrentVersionDisplay} → v{release.VersionString}{publishedPart}";

        var installerKind = release.InstallerAssetName?.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) == true
            ? "MSI"
            : release.InstallerAssetName?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true
                ? "EXE"
                : "Installer";

        AssetSizeBadgeText.Text = release.InstallerSizeBytes > 0
            ? $"{installerKind} · {AppUpdateService.FormatBytes(release.InstallerSizeBytes)}"
            : $"Windows {installerKind}";

        ReleaseNotesText.Text = release.ReleaseNotes;

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl))
        {
            PrimaryButtonText = "Open Download Page";
        }

        PrimaryButtonClick += UpdateAvailableDialog_PrimaryButtonClick;
        SecondaryButtonClick += UpdateAvailableDialog_SecondaryButtonClick;
        CloseButtonClick += UpdateAvailableDialog_CloseButtonClick;
    }

    private async void UpdateAvailableDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(_release.InstallerDownloadUrl))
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
        IsSecondaryButtonEnabled = false;
        CloseButtonText = "Cancel";
        ProgressPanel.Visibility = Visibility.Visible;
        DialogStatusBar.IsOpen = false;

        _downloadCts = new CancellationTokenSource();
        var progress = new Progress<UpdateDownloadProgress>(update =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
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
        });

        var result = await _updateService.DownloadAndInstallAsync(_release, progress, _downloadCts.Token);

        _isInstalling = false;
        _downloadCts.Dispose();
        _downloadCts = null;

        if (result.IsSuccess)
        {
            DialogStatusBar.Severity = InfoBarSeverity.Success;
            DialogStatusBar.Title = result.ShouldExitApp
                ? "Restarting to Apply Update"
                : result.RequiresManualInstallerCompletion
                    ? "Installer Launched"
                    : "Update Installed";
            DialogStatusBar.Message = result.Message;
            DialogStatusBar.IsOpen = true;

            if (result.ShouldExitApp)
            {
                ProgressStageText.Text = "Closing app for silent update...";
                DownloadProgressBar.IsIndeterminate = true;
                ProgressPercentText.Text = string.Empty;
                IsPrimaryButtonEnabled = false;
                IsSecondaryButtonEnabled = false;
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

            CloseButtonText = "Close";
        }
        else
        {
            DialogStatusBar.Severity = InfoBarSeverity.Error;
            DialogStatusBar.Title = "Update Failed";
            DialogStatusBar.Message = result.Message;
            DialogStatusBar.IsOpen = true;
            IsPrimaryButtonEnabled = true;
            IsSecondaryButtonEnabled = true;
            CloseButtonText = "Later";
        }
    }

    private void UpdateAvailableDialog_SecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        _updateService.SkipVersion(_release.VersionString);
    }

    private void UpdateAvailableDialog_CloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_isInstalling)
        {
            _downloadCts?.Cancel();
            args.Cancel = true;
        }
    }

    private void OpenGitHubLink_Click(object sender, RoutedEventArgs e)
    {
        OpenUrl(_release.HtmlUrl);
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch error.
        }
    }
}
