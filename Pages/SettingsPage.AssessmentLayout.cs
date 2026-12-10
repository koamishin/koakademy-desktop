using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Documents;
using KoAkademyDesktop.Views.Common;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Pages;

public sealed partial class SettingsPage
{
    private readonly DesktopDocumentService _assessmentDocuments;
    private string? _assessmentSettingsScope;

    private void RefreshAssessmentLayoutSettings()
    {
        var scope = _assessmentDocuments.AssessmentSettingsScope;
        var settings = _profileService.GetAssessmentSettings(scope);
        _assessmentSettingsScope = scope;
        AssessmentLayoutComboBox.SelectedIndex = settings.Layout == AssessmentPdfLayout.Institutional ? 1 : 0;
        AssessmentPaperComboBox.SelectedIndex = settings.Paper switch
        {
            AssessmentPdfPaper.Letter => 1,
            AssessmentPdfPaper.LongBond => 2,
            _ => 0,
        };
        AssessmentHeadingBox.Text = settings.InstitutionName ?? "";
        AssessmentHeadingBox.PlaceholderText = _assessmentDocuments.AssessmentInstitution;
        AssessmentShowLogoCheckBox.IsChecked = settings.ShowLogo;
        ToolTipService.SetToolTip(AssessmentShowLogoCheckBox, _assessmentDocuments.HasAssessmentLogo
            ? "Use the institution logo cached on this workstation."
            : "The logo appears when institution branding is cached on this workstation.");
        AssessmentShowSignaturesCheckBox.IsChecked = settings.ShowSignatures;
        AssessmentLayoutScopeText.Text = $"Applies to {_session.ActiveSchoolDisplay} on this workstation.";
        AssessmentLayoutStatus.IsOpen = false;
    }

    private AssessmentPdfSettings ReadAssessmentLayout() => new()
    {
        Layout = AssessmentLayoutComboBox.SelectedIndex == 1 ? AssessmentPdfLayout.Institutional : AssessmentPdfLayout.Standard,
        Paper = AssessmentPaperComboBox.SelectedIndex switch
        {
            1 => AssessmentPdfPaper.Letter,
            2 => AssessmentPdfPaper.LongBond,
            _ => AssessmentPdfPaper.A4,
        },
        InstitutionName = string.IsNullOrWhiteSpace(AssessmentHeadingBox.Text) ? null : AssessmentHeadingBox.Text.Trim(),
        ShowLogo = AssessmentShowLogoCheckBox.IsChecked == true,
        ShowSignatures = AssessmentShowSignaturesCheckBox.IsChecked == true,
    };

    private void SaveAssessmentLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        var scope = _assessmentDocuments.AssessmentSettingsScope;
        if (scope != _assessmentSettingsScope)
        {
            RefreshAssessmentLayoutSettings();
            return;
        }
        try
        {
            _profileService.SetAssessmentSettings(scope, ReadAssessmentLayout());
            SetAssessmentLayoutStatus("Assessment layout saved.", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            SetAssessmentLayoutStatus($"Could not save assessment layout. {ex.Message}", InfoBarSeverity.Error);
        }
    }

    private async void PreviewAssessmentLayoutButton_Click(object sender, RoutedEventArgs e)
    {
        PreviewAssessmentLayoutButton.IsEnabled = false;
        try
        {
            var document = await _assessmentDocuments.PreviewAssessmentLayoutAsync(ReadAssessmentLayout());
            if (IsLoaded && XamlRoot is { } root)
                await new DocumentPreviewDialog(document) { XamlRoot = root }.ShowAsync();
        }
        catch (Exception ex)
        {
            SetAssessmentLayoutStatus($"Could not preview assessment layout. {ex.Message}", InfoBarSeverity.Error);
        }
        finally
        {
            PreviewAssessmentLayoutButton.IsEnabled = true;
        }
    }

    private void SetAssessmentLayoutStatus(string message, InfoBarSeverity severity)
    {
        AssessmentLayoutStatus.Severity = severity;
        AssessmentLayoutStatus.Message = message;
        AssessmentLayoutStatus.IsOpen = true;
    }
}
