using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

/// <summary>
/// AOT-safe converter that accepts JSON strings, integers, floats, booleans, or null as string?.
/// Protects against PHP fallbacks where student_number may serialize as an integer primary key.
/// </summary>
public sealed class FlexibleStringJsonConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Null => null,
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.TryGetInt64(out var l)
                ? l.ToString(CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            _ => null,
        };
    }

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null) writer.WriteNullValue();
        else writer.WriteStringValue(value);
    }
}

/// <summary>
/// AOT-safe converter that accepts JSON numbers, numeric strings, or null (as 0.0).
/// Protects against PHP endpoints returning null for unconfigured monetary fee fields.
/// </summary>
public sealed class FlexibleDoubleJsonConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Null => 0,
            JsonTokenType.Number => reader.GetDouble(),
            JsonTokenType.String => double.TryParse(reader.GetString(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var d) ? d : 0,
            _ => 0,
        };
    }

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }
}

// --- Pipeline, Period & Transitions ---

public sealed record EnrollmentPipelineStepDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("color")] string Color,
    [property: JsonPropertyName("is_completion")] bool IsCompletion);

public sealed record EnrollmentPipelineConfigDto(
    [property: JsonPropertyName("steps")] List<EnrollmentPipelineStepDto>? Steps,
    [property: JsonPropertyName("pending_status")] string PendingStatus,
    [property: JsonPropertyName("verified_status")] string VerifiedStatus,
    [property: JsonPropertyName("completed_status")] string CompletedStatus);

public sealed record EnrollmentPeriodDto(
    [property: JsonPropertyName("configured")] bool Configured,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("phase_label")] string PhaseLabel,
    [property: JsonPropertyName("tone")] string Tone,
    [property: JsonPropertyName("can_enroll")] bool CanEnroll,
    [property: JsonPropertyName("is_late")] bool IsLate,
    [property: JsonPropertyName("add_drop_open")] bool AddDropOpen,
    [property: JsonPropertyName("enforce_windows")] bool EnforceWindows,
    [property: JsonPropertyName("is_manually_closed")] bool IsManuallyClosed,
    [property: JsonPropertyName("auto_apply_late_fee")] bool AutoApplyLateFee,
    [property: JsonPropertyName("late_fee_amount")] double LateFeeAmount,
    [property: JsonPropertyName("late_fee_label")] string? LateFeeLabel = null,
    [property: JsonPropertyName("regular_starts_at")] string? RegularStartsAt = null,
    [property: JsonPropertyName("regular_ends_at")] string? RegularEndsAt = null,
    [property: JsonPropertyName("late_starts_at")] string? LateStartsAt = null,
    [property: JsonPropertyName("late_ends_at")] string? LateEndsAt = null,
    [property: JsonPropertyName("add_drop_deadline_at")] string? AddDropDeadlineAt = null,
    [property: JsonPropertyName("notes")] string? Notes = null);

public sealed record EnrollmentPeriodEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] EnrollmentPeriodDto? Data);

public sealed record EnrollmentTransitionOptionDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("to_status")] string ToStatus,
    [property: JsonPropertyName("action_type")] string ActionType,
    [property: JsonPropertyName("requires_reason")] bool RequiresReason,
    [property: JsonPropertyName("needs_payment")] bool NeedsPayment);

public sealed record EnrollmentStatusCountDto(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("count")] int Count);

public sealed record EnrollmentAnalyticsDto(
    [property: JsonPropertyName("active_count")] int ActiveCount,
    [property: JsonPropertyName("completed_count")] int CompletedCount,
    [property: JsonPropertyName("in_pipeline_count")] int InPipelineCount,
    [property: JsonPropertyName("cancelled_count")] int CancelledCount,
    [property: JsonPropertyName("trashed_count")] int TrashedCount,
    [property: JsonPropertyName("unpaid_count")] int UnpaidCount,
    [property: JsonPropertyName("unpaid_balance_total")] double UnpaidBalanceTotal,
    [property: JsonPropertyName("by_status")] List<EnrollmentStatusCountDto>? ByStatus);

public sealed record EnrollmentListItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_record_id")] string StudentRecordId,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("program_title")] string ProgramTitle,
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("year_level")] int YearLevel,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("terminal_outcome")] string TerminalOutcome,
    [property: JsonPropertyName("is_cancelled")] bool IsCancelled,
    [property: JsonPropertyName("is_trashed")] bool IsTrashed,
    [property: JsonPropertyName("is_completed")] bool IsCompleted,
    [property: JsonPropertyName("overall_tuition")] double OverallTuition,
    [property: JsonPropertyName("total_paid")] double TotalPaid,
    [property: JsonPropertyName("balance")] double Balance,
    [property: JsonPropertyName("downpayment")] double Downpayment,
    [property: JsonPropertyName("subjects_count")] int SubjectsCount,
    [property: JsonPropertyName("active_holds_count")] int ActiveHoldsCount,
    [property: JsonPropertyName("next_stage_status")] string NextStageStatus,
    [property: JsonPropertyName("next_stage_label")] string NextStageLabel,
    [property: JsonPropertyName("remarks")] string Remarks,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("workflow_runtime")] string WorkflowRuntime = "legacy",
    [property: JsonPropertyName("allows_no_receipt_transition")] bool AllowsNoReceiptTransition = false,
    [property: JsonPropertyName("allowed_transitions")] List<EnrollmentTransitionOptionDto>? AllowedTransitions = null)
{
    public string TermLabel => $"SY {SchoolYear} · Sem {Semester}";
    public string BalanceFormatted => Balance > 0 ? $"₱{Balance:N2}" : "Settled";
    public double PaymentPercent => OverallTuition > 0 ? Math.Clamp(TotalPaid / OverallTuition * 100.0, 0, 100) : 100.0;
}

public sealed record EnrollmentWorkspaceEnvelope(
    [property: JsonPropertyName("data")] List<EnrollmentListItemDto>? Data,
    [property: JsonPropertyName("pipeline")] EnrollmentPipelineConfigDto? Pipeline,
    [property: JsonPropertyName("enrollment_period")] EnrollmentPeriodDto? EnrollmentPeriod,
    [property: JsonPropertyName("analytics")] EnrollmentAnalyticsDto? Analytics,
    [property: JsonPropertyName("meta")] PaginationMetaDto? Meta);

// --- Dossier Sub-Models ---

public sealed record ScheduleSlotDto(
    [property: JsonPropertyName("day")] string Day,
    [property: JsonPropertyName("start_time")] string StartTime,
    [property: JsonPropertyName("end_time")] string EndTime,
    [property: JsonPropertyName("time_range")] string? TimeRange = null,
    [property: JsonPropertyName("room")] string? Room = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("delivery_label")] string? DeliveryLabel = null,
    [property: JsonPropertyName("is_online")] bool IsOnline = false,
    [property: JsonPropertyName("checks_time_conflicts")] bool ChecksTimeConflicts = true);

public sealed record EnrollmentSubjectItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("subject_id")] string SubjectId,
    [property: JsonPropertyName("class_id")] string ClassId,
    [property: JsonPropertyName("subject_code")] string SubjectCode,
    [property: JsonPropertyName("subject_title")] string SubjectTitle,
    [property: JsonPropertyName("units")] double Units,
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("instructor")] string Instructor,
    [property: JsonPropertyName("has_class_seat")] bool HasClassSeat = true,
    [property: JsonPropertyName("schedule")] string? Schedule = null,
    [property: JsonPropertyName("schedules")] List<ScheduleSlotDto>? Schedules = null,
    [property: JsonPropertyName("enrolled_lecture_units")] int? EnrolledLectureUnits = null,
    [property: JsonPropertyName("enrolled_laboratory_units")] int? EnrolledLaboratoryUnits = null,
    [property: JsonPropertyName("subject_lecture_units")] int? SubjectLectureUnits = null,
    [property: JsonPropertyName("subject_laboratory_units")] int? SubjectLaboratoryUnits = null,
    [property: JsonPropertyName("unit_mode")] string? UnitMode = null,
    [property: JsonPropertyName("lecture_fee")] double LectureFee = 0,
    [property: JsonPropertyName("laboratory_fee")] double LaboratoryFee = 0,
    [property: JsonPropertyName("modular_fee")] double ModularFee = 0,
    [property: JsonPropertyName("is_modular")] bool IsModular = false,
    [property: JsonPropertyName("exclude_from_tuition")] bool ExcludeFromTuition = false,
    [property: JsonPropertyName("has_grades")] bool HasGrades = false,
    [property: JsonPropertyName("grade_summary")] string? GradeSummary = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null);

public sealed record EnrollmentAdditionalFeeDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("fee_name")] string FeeName,
    [property: JsonPropertyName("amount")] double Amount,
    [property: JsonPropertyName("is_separate_transaction")] bool IsSeparateTransaction,
    [property: JsonPropertyName("transaction_number")] string TransactionNumber);

public sealed record EnrollmentRequirementDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("required")] bool Required,
    [property: JsonPropertyName("verified_at")] string VerifiedAt,
    [property: JsonPropertyName("waived_at")] string WaivedAt,
    [property: JsonPropertyName("has_document")] bool HasDocument = false,
    [property: JsonPropertyName("file_name")] string FileName = "",
    [property: JsonPropertyName("waiver_reason")] string WaiverReason = "");

public sealed record EnrollmentHoldDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("office")] string Office,
    [property: JsonPropertyName("office_label")] string OfficeLabel,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("blocks_enrollment")] bool BlocksEnrollment,
    [property: JsonPropertyName("blocks_add_drop")] bool BlocksAddDrop,
    [property: JsonPropertyName("blocks_grade_release")] bool BlocksGradeRelease,
    [property: JsonPropertyName("placed_by")] string PlacedBy,
    [property: JsonPropertyName("override_reason")] string OverrideReason,
    [property: JsonPropertyName("release_notes")] string ReleaseNotes);

public sealed record EnrollmentTransactionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("invoicenumber")] string InvoiceNumber,
    [property: JsonPropertyName("payment_method")] string PaymentMethod,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("amount")] double Amount,
    [property: JsonPropertyName("date_label")] string DateLabel,
    [property: JsonPropertyName("has_receipt")] bool HasReceipt = true,
    [property: JsonPropertyName("transaction_type")] string? TransactionType = null,
    [property: JsonPropertyName("can_edit")] bool CanEdit = true,
    [property: JsonPropertyName("settlements")] CashierSettlementsInput? Settlements = null);

public sealed record EnrollmentEditHistoryItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("event")] string Event,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("causer_name")] string CauserName,
    [property: JsonPropertyName("created_at")] string CreatedAt);

public sealed record EnrollmentAssessmentResourceDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("created_at")] string CreatedAt);

public sealed record EnrollmentDocumentsMetaDto(
    [property: JsonPropertyName("assessment_resources")] List<EnrollmentAssessmentResourceDto>? AssessmentResources = null,
    [property: JsonPropertyName("can_download_cor")] bool CanDownloadCor = false,
    [property: JsonPropertyName("can_download_registration_form")] bool CanDownloadRegistrationForm = true,
    [property: JsonPropertyName("can_download_grade_report")] bool CanDownloadGradeReport = true);

public sealed record EnrollmentInstallmentDto(
    [property: JsonPropertyName("term")] string Term,
    [property: JsonPropertyName("sequence")] int Sequence,
    [property: JsonPropertyName("percentage")] double Percentage,
    [property: JsonPropertyName("amount")] double Amount);

public sealed record EnrollmentTimelineEventDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("date_label")] string DateLabel,
    [property: JsonPropertyName("tone")] string Tone);

public sealed record EnrollmentDetailDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_record_id")] string StudentRecordId,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phone")] string Phone,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("program_title")] string ProgramTitle,
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("year_level")] int YearLevel,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("terminal_outcome")] string TerminalOutcome,
    [property: JsonPropertyName("is_cancelled")] bool IsCancelled,
    [property: JsonPropertyName("is_trashed")] bool IsTrashed,
    [property: JsonPropertyName("is_completed")] bool IsCompleted,
    [property: JsonPropertyName("stage_index")] int StageIndex,
    [property: JsonPropertyName("stage_total")] int StageTotal,
    [property: JsonPropertyName("next_stage_status")] string NextStageStatus,
    [property: JsonPropertyName("next_stage_label")] string NextStageLabel,
    [property: JsonPropertyName("pipeline_steps")] List<EnrollmentPipelineStepDto>? PipelineSteps,
    [property: JsonPropertyName("overall_tuition")] double OverallTuition,
    [property: JsonPropertyName("total_paid")] double TotalPaid,
    [property: JsonPropertyName("balance")] double Balance,
    [property: JsonPropertyName("downpayment")] double Downpayment,
    [property: JsonPropertyName("discount")] double Discount,
    [property: JsonPropertyName("remarks")] string Remarks,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("subjects")] List<EnrollmentSubjectItemDto>? Subjects,
    [property: JsonPropertyName("active_holds")] List<EnrollmentHoldDto>? ActiveHolds,
    [property: JsonPropertyName("workflow_runtime")] string WorkflowRuntime = "legacy",
    [property: JsonPropertyName("allows_no_receipt_transition")] bool AllowsNoReceiptTransition = false,
    [property: JsonPropertyName("can_undo_academic")] bool CanUndoAcademic = false,
    [property: JsonPropertyName("can_undo_cashier")] bool CanUndoCashier = false,
    [property: JsonPropertyName("missing_classes_count")] int MissingClassesCount = 0,
    [property: JsonPropertyName("allowed_transitions")] List<EnrollmentTransitionOptionDto>? AllowedTransitions = null,
    [property: JsonPropertyName("additional_fees")] List<EnrollmentAdditionalFeeDto>? AdditionalFees = null,
    [property: JsonPropertyName("requirements")] List<EnrollmentRequirementDto>? Requirements = null,
    [property: JsonPropertyName("transactions")] List<EnrollmentTransactionDto>? Transactions = null,
    [property: JsonPropertyName("timeline")] List<EnrollmentTimelineEventDto>? Timeline = null,
    [property: JsonPropertyName("documents")] EnrollmentDocumentsMetaDto? Documents = null,
    [property: JsonPropertyName("installments")] List<EnrollmentInstallmentDto>? Installments = null,
    [property: JsonPropertyName("intake_category")] string? IntakeCategory = null,
    [property: JsonPropertyName("scholarship_label")] string? ScholarshipLabel = null,
    [property: JsonPropertyName("is_terminal_locked")] bool IsTerminalLocked = false,
    [property: JsonPropertyName("can_manage_tuition_fees")] bool CanManageTuitionFees = true,
    [property: JsonPropertyName("can_edit_enrollment")] bool CanEditEnrollment = true,
    [property: JsonPropertyName("gross_lecture_fee")] double GrossLectureFee = 0,
    [property: JsonPropertyName("total_lectures")] double TotalLectures = 0,
    [property: JsonPropertyName("total_laboratory")] double TotalLaboratory = 0,
    [property: JsonPropertyName("total_modular_fee")] double TotalModularFee = 0,
    [property: JsonPropertyName("total_tuition")] double TotalTuition = 0,
    [property: JsonPropertyName("miscellaneous_fee")] double MiscellaneousFee = 0,
    [property: JsonPropertyName("additional_fees_total")] double AdditionalFeesTotal = 0,
    [property: JsonPropertyName("discount_id")] string? DiscountId = null,
    [property: JsonPropertyName("discount_name")] string? DiscountName = null,
    [property: JsonPropertyName("discount_amount")] double DiscountAmount = 0,
    [property: JsonPropertyName("assessment_adjustment")] double AssessmentAdjustment = 0,
    [property: JsonPropertyName("overpayment_credit")] double OverpaymentCredit = 0,
    [property: JsonPropertyName("active_revision_id")] string? ActiveRevisionId = null,
    [property: JsonPropertyName("needs_finance_review")] bool NeedsFinanceReview = false,
    [property: JsonPropertyName("payment_status")] string? PaymentStatus = null,
    [property: JsonPropertyName("enrollment_period")] EnrollmentPeriodDto? EnrollmentPeriod = null,
    [property: JsonPropertyName("edit_history")] List<EnrollmentEditHistoryItemDto>? EditHistory = null)
{
    public string TermLabel => $"SY {SchoolYear} · Sem {Semester}";
    [JsonIgnore] public bool IsSummaryOnly { get; init; }
    public double PaymentPercent => OverallTuition > 0 ? Math.Clamp(TotalPaid / OverallTuition * 100.0, 0, 100) : 100.0;
}

public sealed record EnrollmentDetailEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] EnrollmentDetailDto? Data);

public sealed record EnrollmentCancelErrorResponse(
    [property: JsonPropertyName("error")] bool Error,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("requires_payment_acknowledgment")] bool RequiresPaymentAcknowledgment);

// --- Options & Intake Models ---

public sealed record EnrollmentStudentOptionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("course_code")] string CourseCode,
    [property: JsonPropertyName("academic_year")] int AcademicYear)
{
    public string DisplayLabel => $"{FullName} ({StudentId})";
}

public sealed record IntakeStudentsEnvelope(
    [property: JsonPropertyName("data")] List<EnrollmentStudentOptionDto>? Data);

public sealed record PaymentMethodOptionDto(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] string Label);

public sealed record EnrollmentDiscountOptionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("percentage")] int Percentage)
{
    public string DisplayLabel => $"{Name} ({Percentage}%)";
}

public sealed record EnrollmentBillingConfigDto(
    [property: JsonPropertyName("modular_fee"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double ModularFee = 2400,
    [property: JsonPropertyName("default_downpayment"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double DefaultDownpayment = 3500,
    [property: JsonPropertyName("miscellaneous_fee_fallback"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double MiscellaneousFeeFallback = 3500,
    [property: JsonPropertyName("course_lecture_rate_per_unit"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double CourseLectureRatePerUnit = 0,
    [property: JsonPropertyName("course_laboratory_rate_per_unit"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double CourseLaboratoryRatePerUnit = 0,
    [property: JsonPropertyName("discount_scope")] string DiscountScope = "lecture_only",
    [property: JsonPropertyName("nstp_lecture_multiplier"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double NstpLectureMultiplier = 0.5,
    [property: JsonPropertyName("lecture_fee_basis")] string LectureFeeBasis = "combined_units",
    [property: JsonPropertyName("laboratory_fee_basis")] string LaboratoryFeeBasis = "flat_subject");

public sealed record EnrollmentOptionsDto(
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("courses")] List<CourseOptionDto>? Courses,
    [property: JsonPropertyName("students")] List<EnrollmentStudentOptionDto>? Students,
    [property: JsonPropertyName("pipeline_steps")] List<EnrollmentPipelineStepDto>? PipelineSteps,
    [property: JsonPropertyName("payment_methods")] List<PaymentMethodOptionDto>? PaymentMethods,
    [property: JsonPropertyName("discounts")] List<EnrollmentDiscountOptionDto>? Discounts = null,
    [property: JsonPropertyName("hold_offices")] List<KeyLabelOptionDto>? HoldOffices = null,
    [property: JsonPropertyName("enrollment_period")] EnrollmentPeriodDto? EnrollmentPeriod = null,
    [property: JsonPropertyName("available_semesters")] List<KeyLabelOptionDto>? AvailableSemesters = null,
    [property: JsonPropertyName("can_manage_tuition_fees")] bool CanManageTuitionFees = true,
    [property: JsonPropertyName("billing_defaults")] EnrollmentBillingConfigDto? BillingDefaults = null);

public sealed record EnrollmentOptionsEnvelope(
    [property: JsonPropertyName("data")] EnrollmentOptionsDto? Data);

public sealed record IntakeExistingEnrollmentDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester);

public sealed record IntakeChecklistSummaryDto(
    [property: JsonPropertyName("progress_percentage")] double ProgressPercentage,
    [property: JsonPropertyName("failed_retakes_count")] int FailedRetakesCount,
    [property: JsonPropertyName("completed_subjects_count")] int CompletedSubjectsCount);

public sealed record IntakeStudentContextDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("course_code")] string CourseCode,
    [property: JsonPropertyName("course_name")] string CourseName,
    [property: JsonPropertyName("academic_year")] int AcademicYear,
    [property: JsonPropertyName("miscellaneous_fee")] double MiscellaneousFee,
    [property: JsonPropertyName("default_downpayment")] double DefaultDownpayment,
    [property: JsonPropertyName("recommended_unit_cap")] int RecommendedUnitCap,
    [property: JsonPropertyName("existing_enrollment")] IntakeExistingEnrollmentDto? ExistingEnrollment,
    [property: JsonPropertyName("checklist_summary")] IntakeChecklistSummaryDto? ChecklistSummary,
    [property: JsonPropertyName("blocking_holds_count")] int BlockingHoldsCount,
    [property: JsonPropertyName("enrollment_period")] EnrollmentPeriodDto? EnrollmentPeriod,
    [property: JsonPropertyName("discounts")] List<EnrollmentDiscountOptionDto>? Discounts,
    [property: JsonPropertyName("active_holds")] List<EnrollmentHoldDto>? ActiveHolds = null,
    [property: JsonPropertyName("scholarship_type")] string? ScholarshipType = null,
    [property: JsonPropertyName("scholarship_label")] string? ScholarshipLabel = null,
    [property: JsonPropertyName("can_manage_tuition_fees")] bool CanManageTuitionFees = true,
    [property: JsonPropertyName("billing_configuration")] EnrollmentBillingConfigDto? BillingConfiguration = null);

public sealed record IntakeStudentContextEnvelope(
    [property: JsonPropertyName("data")] IntakeStudentContextDto? Data);

public sealed record IntakeSubjectDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("academic_year")] int AcademicYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("lecture")] double Lecture,
    [property: JsonPropertyName("laboratory")] double Laboratory,
    [property: JsonPropertyName("units")] double Units,
    [property: JsonPropertyName("has_classes")] bool HasClasses,
    [property: JsonPropertyName("already_passed")] bool AlreadyPassed,
    [property: JsonPropertyName("is_failed_retake")] bool IsFailedRetake,
    [property: JsonPropertyName("prerequisite_satisfied")] bool PrerequisiteSatisfied,
    [property: JsonPropertyName("missing_prerequisite")] string MissingPrerequisite,
    [property: JsonPropertyName("recommended")] bool Recommended,
    [property: JsonPropertyName("lec_per_unit")] double LecPerUnit = 0,
    [property: JsonPropertyName("lab_per_unit")] double LabPerUnit = 0,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("grade"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? Grade = null,
    [property: JsonPropertyName("grade_symbol")] string? GradeSymbol = null,
    [property: JsonPropertyName("grade_outcome")] string? GradeOutcome = null,
    [property: JsonPropertyName("grade_quality_points"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? GradeQualityPoints = null);

public sealed record IntakeSubjectsEnvelope(
    [property: JsonPropertyName("data")] List<IntakeSubjectDto>? Data);

public sealed record IntakeSectionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("faculty")] string Faculty,
    [property: JsonPropertyName("enrolled_count")] int EnrolledCount,
    [property: JsonPropertyName("max_slots")] int MaxSlots,
    [property: JsonPropertyName("is_full")] bool IsFull,
    [property: JsonPropertyName("schedule")] string Schedule,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("schedules")] List<ScheduleSlotDto>? Schedules = null);

public sealed record IntakeSectionsEnvelope(
    [property: JsonPropertyName("data")] List<IntakeSectionDto>? Data);

public sealed record IntakeSubjectFeePreviewDto(
    [property: JsonPropertyName("subject_id")] string SubjectId,
    [property: JsonPropertyName("enrolled_lecture_units")] int EnrolledLectureUnits,
    [property: JsonPropertyName("enrolled_laboratory_units")] int EnrolledLaboratoryUnits,
    [property: JsonPropertyName("lecture_fee")] double LectureFee,
    [property: JsonPropertyName("laboratory_fee")] double LaboratoryFee,
    [property: JsonPropertyName("modular_fee")] double ModularFee,
    [property: JsonPropertyName("excluded")] bool Excluded);

public sealed record IntakeFeeCalculationDto(
    [property: JsonPropertyName("lecture_units")] double LectureUnits,
    [property: JsonPropertyName("laboratory_units")] double LaboratoryUnits,
    [property: JsonPropertyName("lecture_fee")] double LectureFee,
    [property: JsonPropertyName("laboratory_fee")] double LaboratoryFee,
    [property: JsonPropertyName("miscellaneous_fee")] double MiscellaneousFee,
    [property: JsonPropertyName("additional_fees_total")] double AdditionalFeesTotal,
    [property: JsonPropertyName("late_fee")] double LateFee,
    [property: JsonPropertyName("discount_percentage")] double DiscountPercentage,
    [property: JsonPropertyName("discount_amount")] double DiscountAmount,
    [property: JsonPropertyName("overall_tuition")] double OverallTuition,
    [property: JsonPropertyName("recommended_downpayment")] double RecommendedDownpayment,
    [property: JsonPropertyName("total_units")] double TotalUnits = 0,
    [property: JsonPropertyName("excluded_count")] int ExcludedCount = 0,
    [property: JsonPropertyName("modular_count")] int ModularCount = 0,
    [property: JsonPropertyName("gross_lecture_fee")] double GrossLectureFee = 0,
    [property: JsonPropertyName("modular_fee")] double ModularFee = 0,
    [property: JsonPropertyName("previous_total")] double? PreviousTotal = null,
    [property: JsonPropertyName("tuition_delta")] double? TuitionDelta = null,
    [property: JsonPropertyName("total_paid")] double? TotalPaid = null,
    [property: JsonPropertyName("projected_balance")] double? ProjectedBalance = null,
    [property: JsonPropertyName("projected_overpayment_credit")] double? ProjectedOverpaymentCredit = null,
    [property: JsonPropertyName("per_subject")] List<IntakeSubjectFeePreviewDto>? PerSubject = null);

public sealed record IntakeFeeCalculationEnvelope(
    [property: JsonPropertyName("data")] IntakeFeeCalculationDto? Data);

// --- Post-Enrollment Operations DTOs (Load Change, Transfers, Waitlists, Batch) ---

public sealed record LoadChangeSubjectOptionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("units")] double Units,
    [property: JsonPropertyName("section")] string? Section = null);

public sealed record LoadChangeHistoryItemDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("reference_number")] string? ReferenceNumber,
    [property: JsonPropertyName("change_type")] string ChangeType,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("tuition_delta")] double TuitionDelta,
    [property: JsonPropertyName("units_delta")] double UnitsDelta);

public sealed record LoadChangesIndexDto(
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("enrolled_subjects")] List<LoadChangeSubjectOptionDto>? EnrolledSubjects,
    [property: JsonPropertyName("available_subjects")] List<LoadChangeSubjectOptionDto>? AvailableSubjects,
    [property: JsonPropertyName("load_changes")] List<LoadChangeHistoryItemDto>? LoadChanges,
    [property: JsonPropertyName("add_drop_open")] bool AddDropOpen,
    [property: JsonPropertyName("blocking_holds_count")] int BlockingHoldsCount);

public sealed record LoadChangesIndexEnvelope(
    [property: JsonPropertyName("data")] LoadChangesIndexDto? Data);

public sealed record LoadChangePreviewDto(
    [property: JsonPropertyName("units_delta")] double UnitsDelta,
    [property: JsonPropertyName("tuition_delta")] double TuitionDelta,
    [property: JsonPropertyName("previous_tuition_total")] double PreviousTuitionTotal,
    [property: JsonPropertyName("new_tuition_total")] double NewTuitionTotal,
    [property: JsonPropertyName("warnings")] List<string>? Warnings = null);

public sealed record LoadChangePreviewEnvelope(
    [property: JsonPropertyName("data")] LoadChangePreviewDto? Data);

public sealed record TransferCourseOptionDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("is_current")] bool IsCurrent = false)
{
    public string DisplayLabel => $"{Code} — {Title}";
}

public sealed record TransferOptionsDto(
    [property: JsonPropertyName("current_section")] string? CurrentSection,
    [property: JsonPropertyName("current_course")] TransferCourseOptionDto? CurrentCourse,
    [property: JsonPropertyName("available_sections")] List<string>? AvailableSections,
    [property: JsonPropertyName("courses")] List<TransferCourseOptionDto>? Courses)
{
    public string? CurrentCourseCode => CurrentCourse?.Code;
}

public sealed record TransferOptionsEnvelope(
    [property: JsonPropertyName("data")] TransferOptionsDto? Data);

public sealed record TransferSubjectSummaryDto(
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("units")] double Units);

public sealed record TransferPreviewDto(
    [property: JsonPropertyName("transfer_type")] string? TransferType = null,
    [property: JsonPropertyName("movable_count")] int MovableCount = 0,
    [property: JsonPropertyName("full_count")] int FullCount = 0,
    [property: JsonPropertyName("unmatched_count")] int UnmatchedCount = 0,
    [property: JsonPropertyName("credited_subjects")] List<TransferSubjectSummaryDto>? CreditedSubjects = null,
    [property: JsonPropertyName("added_subjects")] List<TransferSubjectSummaryDto>? AddedSubjects = null,
    [property: JsonPropertyName("dropped_subjects")] List<TransferSubjectSummaryDto>? DroppedSubjects = null,
    [property: JsonPropertyName("fee_delta")] double FeeDelta = 0,
    [property: JsonPropertyName("new_tuition_total")] double NewTuitionTotal = 0,
    [property: JsonPropertyName("warnings")] List<string>? Warnings = null);

public sealed record TransferPreviewEnvelope(
    [property: JsonPropertyName("data")] TransferPreviewDto? Data);

public sealed record WaitlistStatsDto(
    [property: JsonPropertyName("unassigned_count")] int UnassignedCount,
    [property: JsonPropertyName("auto_assignable_count")] int AutoAssignableCount,
    [property: JsonPropertyName("all_sections_full_count")] int AllSectionsFullCount,
    [property: JsonPropertyName("waiting_count")] int WaitingCount,
    [property: JsonPropertyName("promoted_count")] int PromotedCount);

public sealed record WaitlistOpenClassDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("enrolled_count")] int EnrolledCount,
    [property: JsonPropertyName("max_slots")] int MaxSlots);

public sealed record WaitlistUnassignedItemDto(
    [property: JsonPropertyName("subject_enrollment_id")] int SubjectEnrollmentId,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_number"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? StudentNumber,
    [property: JsonPropertyName("course_code")] string? CourseCode,
    [property: JsonPropertyName("subject_code")] string? SubjectCode,
    [property: JsonPropertyName("subject_title")] string? SubjectTitle,
    [property: JsonPropertyName("open_classes")] List<WaitlistOpenClassDto>? OpenClasses,
    [property: JsonPropertyName("full_classes")] List<WaitlistOpenClassDto>? FullClasses = null,
    [property: JsonPropertyName("is_waitlisted")] bool IsWaitlisted = false,
    [property: JsonPropertyName("waitlist_id")] int? WaitlistId = null,
    [property: JsonPropertyName("waitlist_position")] int? WaitlistPosition = null);

public sealed record WaitlistEntryDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("subject_enrollment_id")] int SubjectEnrollmentId,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_number"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? StudentNumber,
    [property: JsonPropertyName("course_code")] string? CourseCode,
    [property: JsonPropertyName("subject_code")] string? SubjectCode,
    [property: JsonPropertyName("subject_title")] string? SubjectTitle,
    [property: JsonPropertyName("position")] int Position,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("preferred_class_id")] int? PreferredClassId = null,
    [property: JsonPropertyName("preferred_section")] string? PreferredSection = null,
    [property: JsonPropertyName("notes")] string? Notes = null,
    [property: JsonPropertyName("open_classes")] List<WaitlistOpenClassDto>? OpenClasses = null);

public sealed record WaitlistSnapshotDto(
    [property: JsonPropertyName("stats")] WaitlistStatsDto? Stats,
    [property: JsonPropertyName("unassigned")] List<WaitlistUnassignedItemDto>? Unassigned,
    [property: JsonPropertyName("waitlists")] List<WaitlistEntryDto>? Waitlists = null);

public sealed record WaitlistSnapshotEnvelope(
    [property: JsonPropertyName("data")] WaitlistSnapshotDto? Data);

public sealed record BatchPreviewStudentDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("student_number"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? StudentNumber,
    [property: JsonPropertyName("full_name")] string? FullName,
    [property: JsonPropertyName("already_enrolled")] bool AlreadyEnrolled = false,
    [property: JsonPropertyName("blocking_holds_count")] int BlockingHoldsCount = 0);

public sealed record BatchPreviewSubjectDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("total_units")] double TotalUnits);

public sealed record BatchPreviewSectionDto(
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("matched_subjects_count")] int MatchedSubjectsCount = 0,
    [property: JsonPropertyName("total_subjects_count")] int TotalSubjectsCount = 0,
    [property: JsonPropertyName("min_available_slots")] int? MinAvailableSlots = null,
    [property: JsonPropertyName("has_full_class")] bool HasFullClass = false)
{
    public string DisplayLabel => MinAvailableSlots.HasValue
        ? $"{Section} ({MatchedSubjectsCount}/{TotalSubjectsCount} subj · {MinAvailableSlots} slots left)"
        : $"{Section} ({MatchedSubjectsCount}/{TotalSubjectsCount} subj)";
}

public sealed record BatchPreviewDto(
    [property: JsonPropertyName("students")] List<BatchPreviewStudentDto>? Students,
    [property: JsonPropertyName("subjects")] List<BatchPreviewSubjectDto>? Subjects,
    [property: JsonPropertyName("available_sections")] List<BatchPreviewSectionDto>? AvailableSections,
    [property: JsonPropertyName("course")] BatchPreviewCourseDto? Course = null,
    [property: JsonPropertyName("term")] BatchPreviewTermDto? Term = null);

public sealed record BatchPreviewCourseDto([property: JsonPropertyName("id")] int Id);

public sealed record BatchPreviewTermDto(
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester);

public sealed record BatchPreviewEnvelope(
    [property: JsonPropertyName("data")] BatchPreviewDto? Data);

public sealed record BatchExecutionResultItemDto(
    [property: JsonPropertyName("student_id")] int StudentId,
    [property: JsonPropertyName("student_name")] string? StudentName,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("enrollment_id")] int? EnrollmentId = null,
    [property: JsonPropertyName("message")] string? Message = null);

public sealed record BatchExecutionResultDto(
    [property: JsonPropertyName("enrolled_count")] int EnrolledCount,
    [property: JsonPropertyName("skipped_count")] int SkippedCount,
    [property: JsonPropertyName("failed_count")] int FailedCount,
    [property: JsonPropertyName("results")] List<BatchExecutionResultItemDto>? Results = null);

public sealed record BatchExecutionEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] BatchExecutionResultDto? Data);

// --- Request Payloads ---

public sealed record IntakeSubjectInput(
    [property: JsonPropertyName("subject_id")] int SubjectId,
    [property: JsonPropertyName("class_id")] int? ClassId = null,
    [property: JsonPropertyName("is_modular")] bool IsModular = false,
    [property: JsonPropertyName("exclude_from_tuition")] bool ExcludeFromTuition = false,
    [property: JsonPropertyName("enrolled_lecture_units")] int? EnrolledLectureUnits = null,
    [property: JsonPropertyName("enrolled_laboratory_units")] int? EnrolledLaboratoryUnits = null,
    [property: JsonPropertyName("lecture_fee")] double? LectureFee = null,
    [property: JsonPropertyName("laboratory_fee")] double? LaboratoryFee = null);

public sealed record AdditionalFeeInput(
    [property: JsonPropertyName("id")] int? Id,
    [property: JsonPropertyName("fee_name")] string FeeName,
    [property: JsonPropertyName("amount")] double Amount,
    [property: JsonPropertyName("is_separate_transaction")] bool IsSeparateTransaction = false);

public sealed record IntakeCalculateFeesRequest(
    [property: JsonPropertyName("student_id")] int StudentId,
    [property: JsonPropertyName("subjects")] List<IntakeSubjectInput> Subjects,
    [property: JsonPropertyName("discount_id")] int? DiscountId,
    [property: JsonPropertyName("miscellaneous_fee")] double? MiscellaneousFee,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int? Semester,
    [property: JsonPropertyName("discount")] double? Discount = null,
    [property: JsonPropertyName("additional_fees")] List<AdditionalFeeInput>? AdditionalFees = null,
    [property: JsonPropertyName("overall_tuition")] double? OverallTuition = null,
    [property: JsonPropertyName("enrollment_id")] int? EnrollmentId = null);

public sealed record CreateEnrollmentRequest(
    [property: JsonPropertyName("student_id")] int StudentId,
    [property: JsonPropertyName("course_id")] int? CourseId,
    [property: JsonPropertyName("academic_year")] int AcademicYear,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int? Semester,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("subjects")] List<IntakeSubjectInput>? Subjects,
    [property: JsonPropertyName("discount_id")] int? DiscountId,
    [property: JsonPropertyName("miscellaneous_fee")] double? MiscellaneousFee,
    [property: JsonPropertyName("overall_tuition")] double? OverallTuition,
    [property: JsonPropertyName("downpayment")] double? Downpayment,
    [property: JsonPropertyName("remarks")] string? Remarks,
    [property: JsonPropertyName("override_window")] bool OverrideWindow = false,
    [property: JsonPropertyName("override_holds")] bool OverrideHolds = false,
    [property: JsonPropertyName("override_holds_reason")] string? OverrideHoldsReason = null,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false,
    [property: JsonPropertyName("override_schedule_conflicts")] bool OverrideScheduleConflicts = false,
    [property: JsonPropertyName("intake_category")] string? IntakeCategory = null,
    [property: JsonPropertyName("discount")] double? Discount = null,
    [property: JsonPropertyName("additional_fees")] List<AdditionalFeeInput>? AdditionalFees = null);

public sealed record UpdateEnrollmentRequest(
    [property: JsonPropertyName("course_id")] int? CourseId,
    [property: JsonPropertyName("academic_year")] int AcademicYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("subjects")] List<IntakeSubjectInput> Subjects,
    [property: JsonPropertyName("discount_id")] int? DiscountId,
    [property: JsonPropertyName("discount")] double? Discount,
    [property: JsonPropertyName("miscellaneous_fee")] double? MiscellaneousFee,
    [property: JsonPropertyName("downpayment")] double? Downpayment,
    [property: JsonPropertyName("overall_tuition")] double? OverallTuition,
    [property: JsonPropertyName("additional_fees")] List<AdditionalFeeInput>? AdditionalFees,
    [property: JsonPropertyName("remarks")] string? Remarks,
    [property: JsonPropertyName("intake_category")] string? IntakeCategory = null,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false,
    [property: JsonPropertyName("override_window")] bool OverrideWindow = false,
    [property: JsonPropertyName("override_holds")] bool OverrideHolds = false,
    [property: JsonPropertyName("override_holds_reason")] string? OverrideHoldsReason = null,
    [property: JsonPropertyName("override_schedule_conflicts")] bool OverrideScheduleConflicts = false,
    [property: JsonPropertyName("confirm_grade_loss")] bool ConfirmGradeLoss = false,
    [property: JsonPropertyName("notify_student")] bool NotifyStudent = false,
    [property: JsonPropertyName("change_reason")] string? ChangeReason = null);

public sealed record EnrollmentUpdateErrorResponse(
    [property: JsonPropertyName("error")] bool Error,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("requires_grade_loss_confirmation")] bool RequiresGradeLossConfirmation = false,
    [property: JsonPropertyName("graded_subjects")] List<string>? GradedSubjects = null);

public sealed record SwapSubjectSectionRequest(
    [property: JsonPropertyName("class_id")] int? ClassId,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false,
    [property: JsonPropertyName("override_schedule_conflicts")] bool OverrideScheduleConflicts = false);

public sealed record UpdateSubjectLoadRequest(
    [property: JsonPropertyName("enrolled_lecture_units")] int? EnrolledLectureUnits,
    [property: JsonPropertyName("enrolled_laboratory_units")] int? EnrolledLaboratoryUnits,
    [property: JsonPropertyName("is_modular")] bool IsModular,
    [property: JsonPropertyName("exclude_from_tuition")] bool ExcludeFromTuition,
    [property: JsonPropertyName("lecture_fee")] double? LectureFee = null,
    [property: JsonPropertyName("laboratory_fee")] double? LaboratoryFee = null);

public sealed record RetryClassEnrollmentRequest(
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false);

public sealed record StoreEnrollmentTransactionRequest(
    [property: JsonPropertyName("invoicenumber")] string InvoiceNumber,
    [property: JsonPropertyName("payment_method")] string PaymentMethod,
    [property: JsonPropertyName("amount")] double? Amount,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("settlements")] CashierSettlementsInput? Settlements);

public sealed record UpdateEnrollmentTransactionRequest(
    [property: JsonPropertyName("invoicenumber")] string InvoiceNumber,
    [property: JsonPropertyName("amount")] double? Amount,
    [property: JsonPropertyName("payment_method")] string? PaymentMethod,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("settlements")] CashierSettlementsInput? Settlements = null);

public sealed record RecalculateBalanceRequest(
    [property: JsonPropertyName("recompute_assessment")] bool RecomputeAssessment = false);

public sealed record QuickEnrollRequest(
    [property: JsonPropertyName("reason")] string Reason);

public sealed record CreateDiscountPresetRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("percentage")] int Percentage);

public sealed record DiscountPresetEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] EnrollmentDiscountOptionDto? Data);

public sealed record TransitionEnrollmentRequest(
    [property: JsonPropertyName("transition_key")] string? TransitionKey,
    [property: JsonPropertyName("reason")] string? Reason);

public sealed record CashierSettlementsInput(
    [property: JsonPropertyName("registration_fee")] double RegistrationFee,
    [property: JsonPropertyName("tuition_fee")] double TuitionFee,
    [property: JsonPropertyName("miscelanous_fee")] double MiscelanousFee,
    [property: JsonPropertyName("others")] double Others);

public sealed record VerifyEnrollmentPaymentRequest(
    [property: JsonPropertyName("without_receipt")] bool WithoutReceipt,
    [property: JsonPropertyName("invoicenumber")] string? InvoiceNumber,
    [property: JsonPropertyName("payment_method")] string PaymentMethod,
    [property: JsonPropertyName("settlements")] CashierSettlementsInput Settlements,
    [property: JsonPropertyName("separate_fee_transactions")] Dictionary<string, string>? SeparateFeeTransactions,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("transition_key")] string? TransitionKey);

public sealed record CancelEnrollmentRequest(
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("acknowledge_outstanding_payments")] bool AcknowledgeOutstandingPayments = false);

public sealed record EnrollmentReasonRequest(
    [property: JsonPropertyName("reason")] string Reason);

public sealed record ReviewRequirementRequest(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record EnrollmentPlaceHoldRequest(
    [property: JsonPropertyName("office")] string Office,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("blocks_enrollment")] bool BlocksEnrollment = true,
    [property: JsonPropertyName("blocks_add_drop")] bool BlocksAddDrop = false,
    [property: JsonPropertyName("blocks_grade_release")] bool BlocksGradeRelease = false);

public sealed record EnrollmentHoldNotesRequest(
    [property: JsonPropertyName("notes")] string Notes);

public sealed record BulkEnrollmentActionRequest(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("enrollment_ids")] List<int> EnrollmentIds,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record LoadChangeSubmitRequest(
    [property: JsonPropertyName("change_type")] string ChangeType,
    [property: JsonPropertyName("added_subject_id")] int? AddedSubjectId,
    [property: JsonPropertyName("added_class_id")] int? AddedClassId,
    [property: JsonPropertyName("dropped_subject_enrollment_id")] int? DroppedSubjectEnrollmentId,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("apply_immediately")] bool ApplyImmediately = true,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false);

public sealed record LoadChangeRejectRequest(
    [property: JsonPropertyName("rejection_reason")] string RejectionReason);

public sealed record TransferPreviewRequest(
    [property: JsonPropertyName("transfer_type")] string TransferType,
    [property: JsonPropertyName("target_section")] string? TargetSection,
    [property: JsonPropertyName("target_course_id")] int? TargetCourseId,
    [property: JsonPropertyName("target_year_level")] int? TargetYearLevel,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false);

public sealed record SectionTransferRequest(
    [property: JsonPropertyName("target_section")] string TargetSection,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false);

public sealed record ProgramShiftRequest(
    [property: JsonPropertyName("target_course_id")] int TargetCourseId,
    [property: JsonPropertyName("target_year_level")] int? TargetYearLevel,
    [property: JsonPropertyName("target_section")] string? TargetSection,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("reconcile_curriculum")] bool ReconcileCurriculum = true);

public sealed record WaitlistAssignRequest(
    [property: JsonPropertyName("class_id")] int ClassId,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false);

public sealed record AddToWaitlistRequest(
    [property: JsonPropertyName("subject_enrollment_id")] int SubjectEnrollmentId,
    [property: JsonPropertyName("preferred_class_id")] int? PreferredClassId = null,
    [property: JsonPropertyName("notes")] string? Notes = null);

public sealed record PromoteWaitlistRequest(
    [property: JsonPropertyName("target_class_id")] int? TargetClassId = null,
    [property: JsonPropertyName("force_overload")] bool ForceOverload = false);

public sealed record BatchEnrollmentExecuteRequest(
    [property: JsonPropertyName("course_id")] int CourseId,
    [property: JsonPropertyName("target_year_level")] int TargetYearLevel,
    [property: JsonPropertyName("target_semester")] int TargetSemester,
    [property: JsonPropertyName("student_ids")] List<int> StudentIds,
    [property: JsonPropertyName("subject_ids")] List<int> SubjectIds,
    [property: JsonPropertyName("block_section")] string? BlockSection,
    [property: JsonPropertyName("auto_assign_classes")] bool AutoAssignClasses = true,
    [property: JsonPropertyName("promote_student_year_level")] bool PromoteStudentYearLevel = false,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null);

public readonly record struct RateProbeCandidate(int SubjectId, string Code, int Lec, int Lab);

public sealed record UpsertEnrollmentPeriodRequest(
    [property: JsonPropertyName("regular_starts_at")] string? RegularStartsAt,
    [property: JsonPropertyName("regular_ends_at")] string? RegularEndsAt,
    [property: JsonPropertyName("late_starts_at")] string? LateStartsAt,
    [property: JsonPropertyName("late_ends_at")] string? LateEndsAt,
    [property: JsonPropertyName("add_drop_deadline_at")] string? AddDropDeadlineAt,
    [property: JsonPropertyName("late_fee_amount")] double LateFeeAmount,
    [property: JsonPropertyName("late_fee_label")] string LateFeeLabel,
    [property: JsonPropertyName("auto_apply_late_fee")] bool AutoApplyLateFee,
    [property: JsonPropertyName("enforce_windows")] bool EnforceWindows,
    [property: JsonPropertyName("is_manually_closed")] bool IsManuallyClosed,
    [property: JsonPropertyName("notes")] string? Notes);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ScheduleSlotDto))]
[JsonSerializable(typeof(EnrollmentWorkspaceEnvelope))]
[JsonSerializable(typeof(EnrollmentDetailEnvelope))]
[JsonSerializable(typeof(EnrollmentOptionsEnvelope))]
[JsonSerializable(typeof(EnrollmentPeriodEnvelope))]
[JsonSerializable(typeof(EnrollmentCancelErrorResponse))]
[JsonSerializable(typeof(EnrollmentUpdateErrorResponse))]
[JsonSerializable(typeof(IntakeStudentContextEnvelope))]
[JsonSerializable(typeof(IntakeStudentsEnvelope))]
[JsonSerializable(typeof(IntakeSubjectsEnvelope))]
[JsonSerializable(typeof(IntakeSectionsEnvelope))]
[JsonSerializable(typeof(IntakeFeeCalculationEnvelope))]
[JsonSerializable(typeof(DiscountPresetEnvelope))]
[JsonSerializable(typeof(LoadChangesIndexEnvelope))]
[JsonSerializable(typeof(LoadChangePreviewEnvelope))]
[JsonSerializable(typeof(TransferOptionsEnvelope))]
[JsonSerializable(typeof(TransferPreviewEnvelope))]
[JsonSerializable(typeof(WaitlistSnapshotEnvelope))]
[JsonSerializable(typeof(BatchPreviewEnvelope))]
[JsonSerializable(typeof(BatchExecutionEnvelope))]
[JsonSerializable(typeof(IntakeCalculateFeesRequest))]
[JsonSerializable(typeof(CreateEnrollmentRequest))]
[JsonSerializable(typeof(UpdateEnrollmentRequest))]
[JsonSerializable(typeof(SwapSubjectSectionRequest))]
[JsonSerializable(typeof(UpdateSubjectLoadRequest))]
[JsonSerializable(typeof(RetryClassEnrollmentRequest))]
[JsonSerializable(typeof(StoreEnrollmentTransactionRequest))]
[JsonSerializable(typeof(UpdateEnrollmentTransactionRequest))]
[JsonSerializable(typeof(RecalculateBalanceRequest))]
[JsonSerializable(typeof(QuickEnrollRequest))]
[JsonSerializable(typeof(CreateDiscountPresetRequest))]
[JsonSerializable(typeof(TransitionEnrollmentRequest))]
[JsonSerializable(typeof(VerifyEnrollmentPaymentRequest))]
[JsonSerializable(typeof(CancelEnrollmentRequest))]
[JsonSerializable(typeof(EnrollmentReasonRequest))]
[JsonSerializable(typeof(ReviewRequirementRequest))]
[JsonSerializable(typeof(EnrollmentPlaceHoldRequest))]
[JsonSerializable(typeof(EnrollmentHoldNotesRequest))]
[JsonSerializable(typeof(BulkEnrollmentActionRequest))]
[JsonSerializable(typeof(LoadChangeSubmitRequest))]
[JsonSerializable(typeof(LoadChangeRejectRequest))]
[JsonSerializable(typeof(TransferPreviewRequest))]
[JsonSerializable(typeof(SectionTransferRequest))]
[JsonSerializable(typeof(ProgramShiftRequest))]
[JsonSerializable(typeof(WaitlistAssignRequest))]
[JsonSerializable(typeof(AddToWaitlistRequest))]
[JsonSerializable(typeof(PromoteWaitlistRequest))]
[JsonSerializable(typeof(BatchEnrollmentExecuteRequest))]
[JsonSerializable(typeof(UpsertEnrollmentPeriodRequest))]
[JsonSerializable(typeof(ApiErrorResponse))]
[JsonSerializable(typeof(ListEnvelope<EnrollmentItemDto>))]
public sealed partial class EnrollmentManagementJsonContext : JsonSerializerContext;
