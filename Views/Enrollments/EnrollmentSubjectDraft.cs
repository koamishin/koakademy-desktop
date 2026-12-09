using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Views.Enrollments;

/// <summary>
/// Shared mutable subject load state for the guided Create Wizard and unified Edit Workbench.
/// Supports Full, Lecture-Only, Lab-Only, and Custom unit configurations, modular mode,
/// tuition exclusions, manual fee overrides, and instant local fee estimation matching KoAkademy's EnrollmentFeeCalculator.
/// </summary>
public sealed class EnrollmentSubjectDraft
{
    public int SubjectId { get; init; }
    public string? SubjectEnrollmentId { get; set; }
    public string Code { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public int AcademicYear { get; init; } = 1;
    public int Semester { get; init; } = 1;

    public int DefaultLectureUnits { get; init; }
    public int DefaultLaboratoryUnits { get; init; }
    public int EnrolledLectureUnits { get; set; }
    public int EnrolledLaboratoryUnits { get; set; }

    public double LecPerUnit { get; set; }
    public double LabPerUnit { get; set; }
    public double? LectureFeeOverride { get; set; }
    public double? LaboratoryFeeOverride { get; set; }

    public bool IsModular { get; set; }
    public bool ExcludeFromTuition { get; set; }

    public int? ClassId { get; set; }
    public string SectionLabel { get; set; } = "Unassigned";
    public string Instructor { get; set; } = "TBA";
    public string ScheduleSummary { get; set; } = "TBA";
    public List<ScheduleSlotDto> Schedules { get; set; } = [];
    public string DeliveryMode { get; set; } = "face_to_face";

    public bool HasClasses { get; set; } = true;
    public bool AlreadyPassed { get; set; }
    public bool IsFailedRetake { get; set; }
    public bool PrerequisiteSatisfied { get; set; } = true;
    public string MissingPrerequisite { get; set; } = string.Empty;
    public bool Recommended { get; set; }
    public bool HasGrades { get; set; }
    public string GradeSummary { get; set; } = string.Empty;
    public bool IsNewlyAdded { get; set; }

    // Server-computed preview fees (updated from CalculateIntakeFeesAsync or ComputeLocalFees)
    public double ComputedLectureFee { get; set; }
    public double ComputedLaboratoryFee { get; set; }
    public double ComputedModularFee { get; set; }

    public int TotalEnrolledUnits => Math.Max(0, EnrolledLectureUnits) + Math.Max(0, EnrolledLaboratoryUnits);
    public double ComputedTotalFee => ExcludeFromTuition ? 0 : Math.Round(ComputedLectureFee + ComputedLaboratoryFee + ComputedModularFee, 2);

    public string UnitModeKey
    {
        get
        {
            if (EnrolledLectureUnits == 0 && EnrolledLaboratoryUnits > 0 && DefaultLectureUnits > 0)
                return "lab_only";
            if (EnrolledLaboratoryUnits == 0 && EnrolledLectureUnits > 0 && DefaultLaboratoryUnits > 0)
                return "lecture_only";
            if (EnrolledLectureUnits != DefaultLectureUnits || EnrolledLaboratoryUnits != DefaultLaboratoryUnits)
                return "custom";
            return "full";
        }
    }

    public bool HasCustomUnits => UnitModeKey != "full";
    public bool HasFeeOverride => LectureFeeOverride.HasValue || LaboratoryFeeOverride.HasValue;

    public string UnitModeBadgeText => UnitModeKey switch
    {
        "lab_only" => $"Lab Only · {EnrolledLaboratoryUnits}u",
        "lecture_only" => $"Lec Only · {EnrolledLectureUnits}u",
        "custom" => $"Custom · {EnrolledLectureUnits}L/{EnrolledLaboratoryUnits}Lab",
        _ => DefaultLaboratoryUnits > 0
            ? $"{TotalEnrolledUnits}u ({EnrolledLectureUnits}L+{EnrolledLaboratoryUnits}Lab)"
            : $"{TotalEnrolledUnits}u",
    };

    public IntakeSubjectInput ToApiInput() => new(
        SubjectId: SubjectId,
        ClassId: ClassId,
        IsModular: IsModular,
        ExcludeFromTuition: ExcludeFromTuition,
        EnrolledLectureUnits: EnrolledLectureUnits,
        EnrolledLaboratoryUnits: EnrolledLaboratoryUnits,
        LectureFee: LectureFeeOverride,
        LaboratoryFee: LaboratoryFeeOverride);

    public static EnrollmentSubjectDraft FromIntakeSubject(IntakeSubjectDto sub, double fallbackLecRate = 0, double fallbackLabRate = 0)
    {
        var lec = Math.Max(0, (int)Math.Round(sub.Lecture));
        var lab = Math.Max(0, (int)Math.Round(sub.Laboratory));
        if (lec == 0 && lab == 0 && sub.Units > 0)
        {
            lec = Math.Max(0, (int)Math.Round(sub.Units));
        }

        return new EnrollmentSubjectDraft
        {
            SubjectId = int.TryParse(sub.Id, out var sid) ? sid : 0,
            Code = sub.Code,
            Title = sub.Title,
            AcademicYear = sub.AcademicYear,
            Semester = sub.Semester,
            DefaultLectureUnits = lec,
            DefaultLaboratoryUnits = lab,
            EnrolledLectureUnits = lec,
            EnrolledLaboratoryUnits = lab,
            LecPerUnit = sub.LecPerUnit > 0 ? sub.LecPerUnit : fallbackLecRate,
            LabPerUnit = sub.LabPerUnit > 0 ? sub.LabPerUnit : fallbackLabRate,
            HasClasses = sub.HasClasses,
            AlreadyPassed = sub.AlreadyPassed,
            IsFailedRetake = sub.IsFailedRetake,
            PrerequisiteSatisfied = sub.PrerequisiteSatisfied,
            MissingPrerequisite = sub.MissingPrerequisite ?? string.Empty,
            Recommended = sub.Recommended,
        };
    }

    public static EnrollmentSubjectDraft FromDetailSubject(EnrollmentSubjectItemDto sub, double fallbackLecRate = 0, double fallbackLabRate = 0)
    {
        var subjLec = sub.SubjectLectureUnits ?? sub.EnrolledLectureUnits ?? Math.Max(0, (int)Math.Round(sub.Units));
        var subjLab = sub.SubjectLaboratoryUnits ?? sub.EnrolledLaboratoryUnits ?? 0;
        var enrLec = sub.EnrolledLectureUnits ?? subjLec;
        var enrLab = sub.EnrolledLaboratoryUnits ?? subjLab;

        return new EnrollmentSubjectDraft
        {
            SubjectId = int.TryParse(sub.SubjectId, out var sid) ? sid : 0,
            SubjectEnrollmentId = sub.Id,
            Code = sub.SubjectCode,
            Title = sub.SubjectTitle,
            DefaultLectureUnits = subjLec,
            DefaultLaboratoryUnits = subjLab,
            EnrolledLectureUnits = enrLec,
            EnrolledLaboratoryUnits = enrLab,
            LecPerUnit = fallbackLecRate,
            LabPerUnit = fallbackLabRate,
            IsModular = sub.IsModular,
            ExcludeFromTuition = sub.ExcludeFromTuition,
            ClassId = int.TryParse(sub.ClassId, out var cid) && cid > 0 ? cid : null,
            SectionLabel = string.IsNullOrWhiteSpace(sub.Section) ? "Unassigned" : sub.Section,
            Instructor = string.IsNullOrWhiteSpace(sub.Instructor) ? "TBA" : sub.Instructor,
            ScheduleSummary = string.IsNullOrWhiteSpace(sub.Schedule) ? "TBA" : sub.Schedule,
            Schedules = sub.Schedules is not null ? new List<ScheduleSlotDto>(sub.Schedules) : [],
            DeliveryMode = string.IsNullOrWhiteSpace(sub.DeliveryMode) ? "face_to_face" : sub.DeliveryMode,
            HasGrades = sub.HasGrades,
            GradeSummary = sub.GradeSummary ?? string.Empty,
            ComputedLectureFee = sub.LectureFee,
            ComputedLaboratoryFee = sub.LaboratoryFee,
            ComputedModularFee = sub.ModularFee,
        };
    }

    public static (double LectureFee, double LaboratoryFee, double ModularFee) ComputeSubjectFee(
        string code,
        int enrolledLecUnits,
        int enrolledLabUnits,
        bool isModular,
        bool excludeFromTuition,
        double? lectureOverride,
        double? labOverride,
        double lecRate,
        double labRate,
        EnrollmentBillingConfigDto? config = null)
    {
        if (excludeFromTuition)
        {
            return (0, 0, 0);
        }

        var cfg = config ?? new EnrollmentBillingConfigDto();
        var effectiveLecRate = lecRate > 0 ? lecRate : cfg.CourseLectureRatePerUnit;
        var effectiveLabRate = labRate > 0 ? labRate : cfg.CourseLaboratoryRatePerUnit;

        double lec = 0;
        if (enrolledLecUnits > 0)
        {
            var basisUnits = string.Equals(cfg.LectureFeeBasis, "lecture_units", StringComparison.OrdinalIgnoreCase)
                ? enrolledLecUnits
                : enrolledLecUnits + enrolledLabUnits;
            lec = basisUnits * effectiveLecRate;
            if (!string.IsNullOrWhiteSpace(code) && code.Contains("NSTP", StringComparison.OrdinalIgnoreCase))
            {
                lec *= cfg.NstpLectureMultiplier;
            }
        }

        double lab = 0;
        if (enrolledLabUnits > 0)
        {
            var labBasis = string.Equals(cfg.LaboratoryFeeBasis, "lab_units", StringComparison.OrdinalIgnoreCase)
                ? enrolledLabUnits
                : 1.0;
            lab = labBasis * effectiveLabRate;
        }

        var finalLec = Math.Round(lectureOverride ?? lec, 2);
        var finalLab = Math.Round(labOverride ?? lab, 2);
        var finalMod = isModular ? Math.Round(cfg.ModularFee, 2) : 0.0;
        return (finalLec, finalLab, finalMod);
    }
}

public sealed class EditableAdditionalFeeItem
{
    public int? Id { get; set; }
    public string FeeName { get; set; } = string.Empty;
    public double Amount { get; set; }
    public bool IsSeparateTransaction { get; set; }
    public string TransactionNumber { get; set; } = string.Empty;
    public bool IsProtected => IsSeparateTransaction && !string.IsNullOrWhiteSpace(TransactionNumber);
    public bool IsReceiptedOrSeparateLocked { get; set; }

    public AdditionalFeeInput ToApiInput() => new(Id, FeeName.Trim(), Math.Max(0, Math.Round(Amount, 2)), IsSeparateTransaction);
}
