using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Resilience;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace KoAkademyDesktop.Pages;

public sealed partial class SettingsPage
{
    private readonly GradingSettingsService _gradingSettingsService;
    private bool _gradingSettingsLoaded;
    private bool _isBindingGradingUi;
    private bool _canUpdateGrading = true;
    private GradingPolicyConfigDto? _loadedGradingConfig;
    private List<GradingSettingsCourseDto> _gradingCourses = [];
    private List<string> _draftExcludedKeywords = [];
    private HashSet<int> _draftExcludedSubjectIds = [];

    private async Task LoadGradingSettingsAsync(bool forceReload = false)
    {
        if (_gradingSettingsLoaded && !forceReload)
        {
            return;
        }

        var showSkeleton = !_gradingSettingsLoaded;
        GradingSettingsLoadingRing.IsActive = true;
        GradingSettingsLoadingRing.Visibility = Visibility.Visible;
        if (showSkeleton)
        {
            GradingSettingsLoadingSkeleton.Visibility = Visibility.Visible;
            GradingContentSections.Visibility = Visibility.Collapsed;
        }
        RefreshGradingSettingsButton.IsEnabled = false;
        GradingSettingsInfoBar.IsOpen = false;

        try
        {
            var res = await _gradingSettingsService.GetSettingsAsync();
            if (!res.IsSuccess || res.Data is null)
            {
                GradingSettingsInfoBar.Severity = InfoBarSeverity.Warning;
                GradingSettingsInfoBar.Title = "Could not load grading settings";
                GradingSettingsInfoBar.Message = res.ErrorMessage ?? "Check your server connection and grading permissions.";
                GradingSettingsInfoBar.IsOpen = true;
                GradingPolicyVersionBadgeText.Text = "Unavailable";
                GradingVisibilityRulePreviewText.Text = "Live grading & release settings could not be loaded from this server yet. Deploy the latest KoAkademy API update or click Reload from Server to configure visibility and GWA rules.";
                SetGradingControlsEnabled(false);
                return;
            }

            _gradingSettingsLoaded = true;
            ApplyGradingSettingsPayload(res.Data);
        }
        finally
        {
            GradingSettingsLoadingRing.IsActive = false;
            GradingSettingsLoadingRing.Visibility = Visibility.Collapsed;
            GradingSettingsLoadingSkeleton.Visibility = Visibility.Collapsed;
            GradingContentSections.Visibility = Visibility.Visible;
            RefreshGradingSettingsButton.IsEnabled = true;
        }
    }

    private void SetGradingControlsEnabled(bool enabled)
    {
        GradeRequirePublishToggle.IsEnabled = enabled;
        GradeRequireClearanceToggle.IsEnabled = enabled;
        GradeAllowPartialPublishToggle.IsEnabled = enabled && GradeRequirePublishToggle.IsOn;
        GradeEnforceHoldsToggle.IsEnabled = enabled;
        SaveGradeReleaseSettingsButton.IsEnabled = enabled;

        GradingPolicyNameBox.IsEnabled = enabled;
        GradingDecimalsBox.IsEnabled = enabled;
        GradingFormulaComboBox.IsEnabled = enabled;
        GradingMetricComboBox.IsEnabled = enabled;
        GradingRetakeComboBox.IsEnabled = enabled;
        GradingIncompleteComboBox.IsEnabled = enabled;
        GradingDivisorBasisComboBox.IsEnabled = enabled;
        GradingIncludeFailedToggle.IsEnabled = enabled;
        GradingIncludeCreditedToggle.IsEnabled = enabled;
        GradingZeroDroppedToggle.IsEnabled = enabled;
        GradingExcludeZeroUnitToggle.IsEnabled = enabled;
        GradingKeywordInputBox.IsEnabled = enabled;
        AddGradingKeywordButton.IsEnabled = enabled;
        GradingSubjectSearchBox.IsEnabled = enabled;
        SaveGradingPolicyButton.IsEnabled = enabled;
    }

    private void ApplyGradingSettingsPayload(AdminGradingSettingsResponseDto payload)
    {
        _isBindingGradingUi = true;
        try
        {
            _loadedGradingConfig = payload.GradingConfig;
            _canUpdateGrading = payload.CanUpdate;
            _gradingCourses = payload.CoursesWithSubjects ?? [];
            _draftExcludedKeywords = (payload.GradingConfig.ExcludedKeywords ?? [])
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _draftExcludedSubjectIds = new HashSet<int>(payload.GradingConfig.ExcludedSubjectIds ?? []);

            GradingPolicyScopeText.Text = payload.ActiveSchool is not null
                ? $"Grading Policy · {payload.ActiveSchool.Name}"
                : "Grading Policy · System Default";
            GradingPolicyVersionBadgeText.Text = payload.GradingConfig.PolicyVersion.HasValue
                ? $"Version {payload.GradingConfig.PolicyVersion.Value}"
                : "Default";

            // 1. Grade Release & Visibility Toggles
            var rel = payload.GradeReleaseSettings;
            GradeRequirePublishToggle.IsOn = rel.RequirePublish;
            GradeRequireClearanceToggle.IsOn = rel.RequireClearance;
            GradeAllowPartialPublishToggle.IsOn = rel.AllowPartialPublish;
            GradeEnforceHoldsToggle.IsOn = rel.EnforceGradeHolds;

            GradeRequirePublishToggle.IsEnabled = _canUpdateGrading;
            GradeRequireClearanceToggle.IsEnabled = _canUpdateGrading;
            GradeAllowPartialPublishToggle.IsEnabled = _canUpdateGrading && rel.RequirePublish;
            GradeEnforceHoldsToggle.IsEnabled = _canUpdateGrading;
            SaveGradeReleaseSettingsButton.IsEnabled = _canUpdateGrading;

            UpdateVisibilityRulePreviewText();

            // 2. GWA Calculation Rules & Exemptions
            var cfg = payload.GradingConfig;
            GradingPolicyNameBox.Text = cfg.Name ?? "Default grading policy";
            GradingDecimalsBox.Value = Math.Clamp(cfg.DecimalPlaces, 0, 2);
            SelectComboByTag(GradingFormulaComboBox, cfg.GwaFormula);
            SelectComboByTag(GradingMetricComboBox, cfg.GwaCalculationMetric);
            SelectComboByTag(GradingRetakeComboBox, cfg.RetakeStrategy);
            SelectComboByTag(GradingIncompleteComboBox, cfg.TreatIncompleteAs);
            SelectComboByTag(GradingDivisorBasisComboBox, cfg.GwaSubjectDivisorBasis);

            GradingIncludeFailedToggle.IsOn = cfg.IncludeFailedInGwa;
            GradingIncludeCreditedToggle.IsOn = cfg.IncludeCreditedInGwa;
            GradingZeroDroppedToggle.IsOn = cfg.ZeroIsDropped;
            GradingExcludeZeroUnitToggle.IsOn = cfg.ExcludeZeroUnitSubjects;

            SyncDivisorBasisVisibility();
            RenderGradingKeywordsChips();
            RenderGradingSubjectChecklist();

            GradingPolicyNameBox.IsEnabled = _canUpdateGrading;
            GradingDecimalsBox.IsEnabled = _canUpdateGrading;
            GradingFormulaComboBox.IsEnabled = _canUpdateGrading;
            GradingMetricComboBox.IsEnabled = _canUpdateGrading;
            GradingRetakeComboBox.IsEnabled = _canUpdateGrading;
            GradingIncompleteComboBox.IsEnabled = _canUpdateGrading;
            GradingDivisorBasisComboBox.IsEnabled = _canUpdateGrading;
            GradingIncludeFailedToggle.IsEnabled = _canUpdateGrading;
            GradingIncludeCreditedToggle.IsEnabled = _canUpdateGrading;
            GradingZeroDroppedToggle.IsEnabled = _canUpdateGrading;
            GradingExcludeZeroUnitToggle.IsEnabled = _canUpdateGrading;
            GradingKeywordInputBox.IsEnabled = _canUpdateGrading;
            AddGradingKeywordButton.IsEnabled = _canUpdateGrading;
            GradingSubjectSearchBox.IsEnabled = true;
            SaveGradingPolicyButton.IsEnabled = _canUpdateGrading;

            if (!_canUpdateGrading)
            {
                GradingSettingsInfoBar.Severity = InfoBarSeverity.Informational;
                GradingSettingsInfoBar.Title = "Read-only access";
                GradingSettingsInfoBar.Message = "Your role can view these grading rules, but updating them requires Grading Policy update permission.";
                GradingSettingsInfoBar.IsOpen = true;
            }
        }
        finally
        {
            _isBindingGradingUi = false;
        }
    }

    private void UpdateVisibilityRulePreviewText()
    {
        var reqPub = GradeRequirePublishToggle.IsOn;
        var reqClear = GradeRequireClearanceToggle.IsOn;
        var enforceHolds = GradeEnforceHoldsToggle.IsOn;

        string summary;
        if (!reqPub)
        {
            summary = reqClear
                ? "Direct + Clearance mode: Students immediately see any admin-entered checklist grade once semester clearance is approved — no manual publishing or force-publishing required."
                : "Direct mode: Students immediately see any admin-entered checklist grade as soon as you save it — no manual publishing or clearance required.";
        }
        else
        {
            summary = reqClear
                ? "Publish + Clearance mode: Saving a checklist grade creates a hidden Draft until published, and students must also be cleared for current/future semesters."
                : "Publish mode: Saving a checklist grade creates a hidden Draft until an administrator clicks Publish (or Force Publish); clearance is not required.";
        }

        if (enforceHolds)
        {
            summary += " Active blocking holds flagged for grade release will also hide grades until released.";
        }

        GradingVisibilityRulePreviewText.Text = summary;
        GradeAllowPartialPublishToggle.IsEnabled = _canUpdateGrading && reqPub;
    }

    private void SyncDivisorBasisVisibility()
    {
        var formula = (GradingFormulaComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "weighted_units";
        GradingDivisorBasisComboBox.Visibility = formula is "weighted_subjects" or "unweighted"
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void RenderGradingKeywordsChips()
    {
        GradingKeywordsPanel.Children.Clear();
        if (_draftExcludedKeywords.Count == 0)
        {
            GradingKeywordsPanel.Children.Add(new TextBlock
            {
                Text = "No excluded keywords configured — all credited subjects with units count toward GWA.",
                FontSize = 11.5,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            return;
        }

        foreach (var kw in _draftExcludedKeywords)
        {
            var captured = kw;
            var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            chipContent.Children.Add(new TextBlock
            {
                Text = captured,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = BrushOf("KoWarningBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            if (_canUpdateGrading)
            {
                var removeBtn = new Button
                {
                    Padding = new Thickness(3, 1, 3, 1),
                    MinWidth = 0,
                    MinHeight = 0,
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 9, Foreground = BrushOf("KoWarningBrush") },
                };
                ToolTipService.SetToolTip(removeBtn, $"Remove \"{captured}\" exclusion");
                removeBtn.Click += (_, _) =>
                {
                    _draftExcludedKeywords.RemoveAll(x => string.Equals(x, captured, StringComparison.OrdinalIgnoreCase));
                    RenderGradingKeywordsChips();
                };
                chipContent.Children.Add(removeBtn);
            }

            GradingKeywordsPanel.Children.Add(new Border
            {
                Padding = new Thickness(9, 3, _canUpdateGrading ? 5 : 9, 4),
                CornerRadius = new CornerRadius(12),
                Background = BrushOf("KoWarningSoftBrush"),
                BorderBrush = BrushOf("KoWarningBrush"),
                BorderThickness = new Thickness(1),
                Child = chipContent,
            });
        }
    }

    private void RenderGradingSubjectChecklist()
    {
        GradingExcludedSubjectsCountText.Text = $"{_draftExcludedSubjectIds.Count} selected";
        GradingCoursesListPanel.Children.Clear();

        var query = GradingSubjectSearchBox.Text?.Trim() ?? string.Empty;
        var renderedAny = false;

        foreach (var course in _gradingCourses)
        {
            var courseMatches = string.IsNullOrWhiteSpace(query)
                || course.Code.Contains(query, StringComparison.OrdinalIgnoreCase)
                || course.Title.Contains(query, StringComparison.OrdinalIgnoreCase);

            var subjects = courseMatches
                ? course.Subjects
                : course.Subjects.Where(s =>
                    s.Code.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.Title.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();

            if (subjects.Count == 0)
            {
                continue;
            }

            renderedAny = true;
            var courseHeader = new TextBlock
            {
                Text = $"{course.Code} — {course.Title}",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 2),
            };
            GradingCoursesListPanel.Children.Add(courseHeader);

            foreach (var subj in subjects)
            {
                var capturedId = subj.Id;
                var check = new CheckBox
                {
                    IsChecked = _draftExcludedSubjectIds.Contains(capturedId),
                    IsEnabled = _canUpdateGrading,
                    Content = $"{subj.Code} — {subj.Title} ({subj.Units}u)",
                    FontSize = 12,
                };
                check.Checked += (_, _) =>
                {
                    _draftExcludedSubjectIds.Add(capturedId);
                    GradingExcludedSubjectsCountText.Text = $"{_draftExcludedSubjectIds.Count} selected";
                };
                check.Unchecked += (_, _) =>
                {
                    _draftExcludedSubjectIds.Remove(capturedId);
                    GradingExcludedSubjectsCountText.Text = $"{_draftExcludedSubjectIds.Count} selected";
                };
                GradingCoursesListPanel.Children.Add(check);
            }
        }

        if (!renderedAny)
        {
            GradingCoursesListPanel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(query)
                    ? "No curriculum subjects loaded for the active campus."
                    : "No courses or subjects match your search.",
                FontSize = 12,
                Foreground = BrushOf("TextFillColorSecondaryBrush"),
            });
        }
    }

    private void GradeReleaseToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isBindingGradingUi) return;
        UpdateVisibilityRulePreviewText();
    }

    private void GradingFormulaComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isBindingGradingUi) return;
        SyncDivisorBasisVisibility();
    }

    private void AddGradingKeywordFromInput()
    {
        var raw = GradingKeywordInputBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (!_draftExcludedKeywords.Any(k => string.Equals(k, raw, StringComparison.OrdinalIgnoreCase)))
        {
            _draftExcludedKeywords.Add(raw);
            RenderGradingKeywordsChips();
        }
        GradingKeywordInputBox.Text = string.Empty;
    }

    private void AddGradingKeywordButton_Click(object sender, RoutedEventArgs e) => AddGradingKeywordFromInput();

    private void GradingKeywordInputBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            AddGradingKeywordFromInput();
        }
    }

    private void GradingSubjectSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RenderGradingSubjectChecklist();

    private async void RefreshGradingSettingsButton_Click(object sender, RoutedEventArgs e) => await LoadGradingSettingsAsync(forceReload: true);

    private async void SaveGradeReleaseSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_canUpdateGrading) return;

        SaveGradeReleaseSettingsButton.IsEnabled = false;
        GradingSettingsInfoBar.IsOpen = false;
        try
        {
            var req = new UpdateGradeReleaseSettingsRequest(
                RequireClearance: GradeRequireClearanceToggle.IsOn,
                RequirePublish: GradeRequirePublishToggle.IsOn,
                AllowPartialPublish: GradeAllowPartialPublishToggle.IsOn,
                EnforceGradeHolds: GradeEnforceHoldsToggle.IsOn);

            var res = await _gradingSettingsService.UpdateGradeReleaseSettingsAsync(req);
            if (!res.IsSuccess)
            {
                GradingSettingsInfoBar.Severity = InfoBarSeverity.Error;
                GradingSettingsInfoBar.Title = "Could not save release settings";
                GradingSettingsInfoBar.Message = res.ErrorMessage ?? "Update failed.";
                GradingSettingsInfoBar.IsOpen = true;
                _feedback.Show(InfoBarSeverity.Error, GradingSettingsInfoBar.Message, "Save Failed");
                return;
            }

            var msg = res.Data?.Message ?? "Grade-release visibility settings updated.";
            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                "grading_policy",
                "Updated Grade Release Settings",
                $"Manual Publish: {(req.RequirePublish ? "ON" : "Direct")} · Clearance: {(req.RequireClearance ? "Required" : "Optional")} · Force Publish: {(req.AllowPartialPublish ? "ON" : "OFF")} · Holds: {(req.EnforceGradeHolds ? "Enforced" : "Advisory")}",
                routeTag: "settings");
            GradingSettingsInfoBar.Severity = InfoBarSeverity.Success;
            GradingSettingsInfoBar.Title = "Release settings saved";
            GradingSettingsInfoBar.Message = msg;
            GradingSettingsInfoBar.IsOpen = true;
            _feedback.Show(InfoBarSeverity.Success, msg, "Grade Release Updated");
        }
        finally
        {
            SaveGradeReleaseSettingsButton.IsEnabled = _canUpdateGrading;
        }
    }

    private async void SaveGradingPolicyButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_canUpdateGrading || _loadedGradingConfig is null) return;

        SaveGradingPolicyButton.IsEnabled = false;
        GradingSettingsInfoBar.IsOpen = false;
        try
        {
            var baseCfg = _loadedGradingConfig;
            var bands = baseCfg.Bands is { Count: > 0 }
                ? baseCfg.Bands
                :
                [
                    new GradingPolicyBandDto("pass", null, "Passing", 75, 100, "pass", null, "success", 0),
                    new GradingPolicyBandDto("fail", null, "Failing", 0, 74.99, "fail", null, "destructive", 1),
                ];
            var components = baseCfg.Components is { Count: > 0 }
                ? baseCfg.Components
                :
                [
                    new GradingPolicyComponentDto("prelim", "prelim", "Prelim", 30, true, 0),
                    new GradingPolicyComponentDto("midterm", "midterm", "Midterm", 30, true, 1),
                    new GradingPolicyComponentDto("final", "final", "Final", 40, true, 2),
                ];

            var decimals = double.IsFinite(GradingDecimalsBox.Value) ? Math.Clamp((int)Math.Round(GradingDecimalsBox.Value), 0, 2) : baseCfg.DecimalPlaces;
            var payload = baseCfg with
            {
                Name = string.IsNullOrWhiteSpace(GradingPolicyNameBox.Text) ? (baseCfg.Name ?? "Default grading policy") : GradingPolicyNameBox.Text.Trim(),
                DecimalPlaces = decimals,
                GwaFormula = (GradingFormulaComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? baseCfg.GwaFormula,
                GwaSubjectDivisorBasis = (GradingDivisorBasisComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? baseCfg.GwaSubjectDivisorBasis,
                GwaCalculationMetric = (GradingMetricComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? baseCfg.GwaCalculationMetric,
                RetakeStrategy = (GradingRetakeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? baseCfg.RetakeStrategy,
                TreatIncompleteAs = (GradingIncompleteComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? baseCfg.TreatIncompleteAs,
                IncludeFailedInGwa = GradingIncludeFailedToggle.IsOn,
                IncludeCreditedInGwa = GradingIncludeCreditedToggle.IsOn,
                ZeroIsDropped = GradingZeroDroppedToggle.IsOn,
                ExcludeZeroUnitSubjects = GradingExcludeZeroUnitToggle.IsOn,
                ExcludedKeywords = [.. _draftExcludedKeywords],
                ExcludedSubjectIds = _draftExcludedSubjectIds.OrderBy(id => id).ToList(),
                Bands = bands,
                Components = components,
            };

            var res = await _gradingSettingsService.UpdateGradingPolicyAsync(payload);
            if (!res.IsSuccess)
            {
                GradingSettingsInfoBar.Severity = InfoBarSeverity.Error;
                GradingSettingsInfoBar.Title = "Could not publish grading policy";
                GradingSettingsInfoBar.Message = res.ErrorMessage ?? "Validation or save failed.";
                GradingSettingsInfoBar.IsOpen = true;
                _feedback.Show(InfoBarSeverity.Error, GradingSettingsInfoBar.Message, "Publish Failed");
                return;
            }

            if (res.Data?.GradingConfig is not null)
            {
                _loadedGradingConfig = res.Data.GradingConfig;
                GradingPolicyVersionBadgeText.Text = _loadedGradingConfig.PolicyVersion.HasValue
                    ? $"Version {_loadedGradingConfig.PolicyVersion.Value}"
                    : "Published";
            }

            var msg = res.Data?.Message ?? "A new grading policy version has been published.";
            var kwDesc = payload.ExcludedKeywords is { Count: > 0 } ? string.Join(", ", payload.ExcludedKeywords) : "none";
            App.Services.GetRequiredService<WorkstationActivityService>().Record(
                "grading_policy",
                $"Published Grading Policy ({payload.Name})",
                $"Formula: {payload.GwaFormula} · Excluded keywords: {kwDesc}",
                routeTag: "settings");
            GradingSettingsInfoBar.Severity = InfoBarSeverity.Success;
            GradingSettingsInfoBar.Title = "Grading policy published";
            GradingSettingsInfoBar.Message = msg;
            GradingSettingsInfoBar.IsOpen = true;
            _feedback.Show(InfoBarSeverity.Success, msg, "Grading Policy Published");
        }
        finally
        {
            SaveGradingPolicyButton.IsEnabled = _canUpdateGrading;
        }
    }
}
