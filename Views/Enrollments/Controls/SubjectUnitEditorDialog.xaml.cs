using KoAkademyDesktop.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KoAkademyDesktop.Views.Enrollments.Controls;

public sealed partial class SubjectUnitEditorDialog : ContentDialog
{
    private readonly EnrollmentSubjectDraft _draft;
    private readonly EnrollmentBillingConfigDto _billingConfig;
    private readonly bool _canManageTuitionFees;
    private bool _suppressEvents;

    public int ResultLectureUnits { get; private set; }
    public int ResultLaboratoryUnits { get; private set; }
    public bool ResultIsModular { get; private set; }
    public bool ResultExcludeFromTuition { get; private set; }
    public double? ResultLectureFeeOverride { get; private set; }
    public double? ResultLaboratoryFeeOverride { get; private set; }

    public SubjectUnitEditorDialog(
        EnrollmentSubjectDraft draft,
        EnrollmentBillingConfigDto? billingConfig,
        bool canManageTuitionFees)
    {
        _suppressEvents = true;
        InitializeComponent();
        _draft = draft;
        _billingConfig = billingConfig ?? new EnrollmentBillingConfigDto();
        _canManageTuitionFees = canManageTuitionFees;
        SubjectHeaderText.Text = $"{draft.Code} — {draft.Title}";
        CurriculumDefaultText.Text = $"Curriculum default: {draft.DefaultLectureUnits} Lecture + {draft.DefaultLaboratoryUnits} Laboratory ({draft.DefaultLectureUnits + draft.DefaultLaboratoryUnits} total units)";
        ModularHintText.Text = $"Adds flat modular surcharge (₱{_billingConfig.ModularFee:N2}, not discounted).";

        LectureUnitsBox.Value = draft.EnrolledLectureUnits;
        LabUnitsBox.Value = draft.EnrolledLaboratoryUnits;
        ModularToggle.IsOn = draft.IsModular;
        ExcludeToggle.IsOn = draft.ExcludeFromTuition;
        ExcludeToggle.IsEnabled = canManageTuitionFees;
        if (!canManageTuitionFees)
        {
            ExcludeHintText.Text = "Requires tuition management permission to exclude a subject from billing.";
        }

        FeeOverridesExpander.IsEnabled = canManageTuitionFees;
        if (draft.LectureFeeOverride.HasValue)
        {
            LectureFeeOverrideBox.Value = draft.LectureFeeOverride.Value;
            FeeOverridesExpander.IsExpanded = true;
        }
        else
        {
            LectureFeeOverrideBox.Value = double.NaN;
        }

        if (draft.LaboratoryFeeOverride.HasValue)
        {
            LabFeeOverrideBox.Value = draft.LaboratoryFeeOverride.Value;
            FeeOverridesExpander.IsExpanded = true;
        }
        else
        {
            LabFeeOverrideBox.Value = double.NaN;
        }

        _suppressEvents = false;

        SyncModeButtons();
        UpdatePreview();

        PrimaryButtonClick += (_, _) => CaptureResults();
    }

    private void ModePreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string mode }) return;
        _suppressEvents = true;
        switch (mode)
        {
            case "full":
                LectureUnitsBox.Value = _draft.DefaultLectureUnits;
                LabUnitsBox.Value = _draft.DefaultLaboratoryUnits;
                break;
            case "lecture_only":
                LectureUnitsBox.Value = Math.Max(1, _draft.DefaultLectureUnits);
                LabUnitsBox.Value = 0;
                break;
            case "lab_only":
                LectureUnitsBox.Value = 0;
                LabUnitsBox.Value = Math.Max(1, _draft.DefaultLaboratoryUnits > 0 ? _draft.DefaultLaboratoryUnits : 1);
                break;
            case "custom":
                break;
        }
        _suppressEvents = false;
        SyncModeButtons(mode == "custom" ? "custom" : null);
        UpdatePreview();
    }

    private void UnitInput_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressEvents) return;
        SyncModeButtons();
        UpdatePreview();
    }

    private void ModifierToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressEvents) return;
        UpdatePreview();
    }

    private void FeeOverride_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_suppressEvents) return;
        UpdatePreview();
    }

    private void ResetOverrides_Click(object sender, RoutedEventArgs e)
    {
        _suppressEvents = true;
        LectureFeeOverrideBox.Value = double.NaN;
        LabFeeOverrideBox.Value = double.NaN;
        _suppressEvents = false;
        UpdatePreview();
    }

    private int CurrentLec => double.IsNaN(LectureUnitsBox.Value) ? 0 : Math.Max(0, (int)Math.Round(LectureUnitsBox.Value));
    private int CurrentLab => double.IsNaN(LabUnitsBox.Value) ? 0 : Math.Max(0, (int)Math.Round(LabUnitsBox.Value));
    private double? CurrentLecOverride => _canManageTuitionFees && !double.IsNaN(LectureFeeOverrideBox.Value) && LectureFeeOverrideBox.Value >= 0
        ? Math.Round(LectureFeeOverrideBox.Value, 2)
        : null;
    private double? CurrentLabOverride => _canManageTuitionFees && !double.IsNaN(LabFeeOverrideBox.Value) && LabFeeOverrideBox.Value >= 0
        ? Math.Round(LabFeeOverrideBox.Value, 2)
        : null;

    private void SyncModeButtons(string? forced = null)
    {
        var lec = CurrentLec;
        var lab = CurrentLab;
        var detected = forced ?? (
            lec == _draft.DefaultLectureUnits && lab == _draft.DefaultLaboratoryUnits ? "full"
            : (lec == 0 && lab > 0 ? "lab_only"
            : (lab == 0 && lec > 0 ? "lecture_only" : "custom")));

        ModeFullBtn.IsChecked = detected == "full";
        ModeLecOnlyBtn.IsChecked = detected == "lecture_only";
        ModeLabOnlyBtn.IsChecked = detected == "lab_only";
        ModeCustomBtn.IsChecked = detected == "custom";
    }

    private void UpdatePreview()
    {
        var lec = CurrentLec;
        var lab = CurrentLab;
        var isMod = ModularToggle.IsOn;
        var isExcl = ExcludeToggle.IsOn;

        ZeroUnitWarningBar.IsOpen = lec + lab == 0 && !isExcl;

        var (lecFee, labFee, modFee) = EnrollmentSubjectDraft.ComputeSubjectFee(
            _draft.Code,
            lec,
            lab,
            isMod,
            isExcl,
            CurrentLecOverride,
            CurrentLabOverride,
            _draft.LecPerUnit,
            _draft.LabPerUnit,
            _billingConfig);

        if (isExcl)
        {
            FeeBreakdownPreviewText.Text = $"{lec}L + {lab}Lab · Excluded from tuition billing";
            FeeTotalPreviewText.Text = "₱0.00";
        }
        else
        {
            var parts = new List<string> { $"Lec ₱{lecFee:N2}", $"Lab ₱{labFee:N2}" };
            if (modFee > 0) parts.Add($"Modular ₱{modFee:N2}");
            FeeBreakdownPreviewText.Text = $"{lec}L + {lab}Lab · {string.Join(" · ", parts)}";
            FeeTotalPreviewText.Text = $"₱{lecFee + labFee + modFee:N2}";
        }
    }

    private void CaptureResults()
    {
        ResultLectureUnits = CurrentLec;
        ResultLaboratoryUnits = CurrentLab;
        ResultIsModular = ModularToggle.IsOn;
        ResultExcludeFromTuition = _canManageTuitionFees && ExcludeToggle.IsOn;
        ResultLectureFeeOverride = CurrentLecOverride;
        ResultLaboratoryFeeOverride = CurrentLabOverride;
    }
}
