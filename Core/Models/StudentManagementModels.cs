using System.Text.Json;
using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

// ============================================================================
// Options & Configuration
// ============================================================================

public sealed record StudentOptionsEnvelope(
    [property: JsonPropertyName("data")] StudentOptionsDto? Data);

public sealed record StudentOptionsDto(
    [property: JsonPropertyName("suggested_student_id")] string? SuggestedStudentId,
    [property: JsonPropertyName("courses")] List<CourseOptionDto>? Courses,
    [property: JsonPropertyName("statuses")] List<KeyLabelOptionDto>? Statuses,
    [property: JsonPropertyName("student_types")] List<KeyLabelOptionDto>? StudentTypes,
    [property: JsonPropertyName("hold_offices")] List<HoldOfficeOptionDto>? HoldOffices,
    [property: JsonPropertyName("departments")] List<KeyLabelOptionDto>? Departments = null,
    [property: JsonPropertyName("year_levels")] List<KeyLabelOptionDto>? YearLevels = null,
    [property: JsonPropertyName("shs_strands")] List<KeyLabelOptionDto>? ShsStrands = null,
    [property: JsonPropertyName("scholarship_types")] List<KeyLabelOptionDto>? ScholarshipTypes = null,
    [property: JsonPropertyName("employment_statuses")] List<KeyLabelOptionDto>? EmploymentStatuses = null,
    [property: JsonPropertyName("regions")] List<KeyLabelOptionDto>? Regions = null,
    [property: JsonPropertyName("religions")] List<KeyLabelOptionDto>? Religions = null,
    [property: JsonPropertyName("income_brackets")] List<KeyLabelOptionDto>? IncomeBrackets = null,
    [property: JsonPropertyName("school_years")] List<KeyLabelOptionDto>? SchoolYears = null,
    [property: JsonPropertyName("school_names")] List<string>? SchoolNames = null,
    [property: JsonPropertyName("school_level_label")] string? SchoolLevelLabel = null,
    [property: JsonPropertyName("identifier_label")] string? IdentifierLabel = null,
    [property: JsonPropertyName("identifier_mode")] string? IdentifierMode = null);

public sealed record CourseOptionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("department")] string? Department = null,
    [property: JsonPropertyName("curriculum_kind")] string? CurriculumKind = null,
    [property: JsonPropertyName("lec_per_unit"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double LecPerUnit = 0,
    [property: JsonPropertyName("lab_per_unit"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double LabPerUnit = 0,
    [property: JsonPropertyName("miscellaneous_fee"), JsonConverter(typeof(FlexibleDoubleJsonConverter))] double MiscellaneousFee = 0)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Title) || Title == Code ? Code : $"{Code} — {Title}";
}

public sealed record KeyLabelOptionDto(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] string Label);

public sealed record HoldOfficeOptionDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label);

// ============================================================================
// Directory Workspace, Triage Queues & Saved Views
// ============================================================================

public sealed record StudentTriageCountsDto(
    [property: JsonPropertyName("all")] int All,
    [property: JsonPropertyName("needs_doc_review")] int NeedsDocReview,
    [property: JsonPropertyName("missing_docs")] int MissingDocs,
    [property: JsonPropertyName("active_holds")] int ActiveHolds,
    [property: JsonPropertyName("no_portal")] int NoPortal,
    [property: JsonPropertyName("incomplete_profile")] int IncompleteProfile,
    [property: JsonPropertyName("trashed")] int Trashed);

public sealed record StudentDirectoryStatsDto(
    [property: JsonPropertyName("total_students")] int TotalStudents,
    [property: JsonPropertyName("total_enrolled")] int TotalEnrolled,
    [property: JsonPropertyName("total_applicants")] int TotalApplicants,
    [property: JsonPropertyName("total_graduated")] int TotalGraduated);

public sealed record StudentDirectoryItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("lrn")] string Lrn,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phone")] string Phone,
    [property: JsonPropertyName("student_type")] string StudentType,
    [property: JsonPropertyName("student_type_label")] string StudentTypeLabel,
    [property: JsonPropertyName("academic_year")] int AcademicYear,
    [property: JsonPropertyName("year_level")] string YearLevel,
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("program_title")] string ProgramTitle,
    [property: JsonPropertyName("status_key")] string StatusKey,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("overall_tuition")] double OverallTuition,
    [property: JsonPropertyName("balance")] double Balance,
    [property: JsonPropertyName("is_cleared")] bool IsCleared,
    [property: JsonPropertyName("active_holds_count")] int ActiveHoldsCount,
    [property: JsonPropertyName("active_holds")] List<StudentHoldItemDto>? ActiveHolds,
    [property: JsonPropertyName("docs_compliant_count")] int DocsCompliantCount,
    [property: JsonPropertyName("docs_required_total")] int DocsRequiredTotal,
    [property: JsonPropertyName("docs_pending_review_count")] int DocsPendingReviewCount,
    [property: JsonPropertyName("docs_rejected_count")] int DocsRejectedCount,
    [property: JsonPropertyName("has_portal_account")] bool HasPortalAccount,
    [property: JsonPropertyName("profile_completion_percent")] int ProfileCompletionPercent,
    [property: JsonPropertyName("is_current_term_enrolled")] bool IsCurrentTermEnrolled,
    [property: JsonPropertyName("scholarship_type")] string ScholarshipType,
    [property: JsonPropertyName("is_indigenous_person")] bool IsIndigenousPerson,
    [property: JsonPropertyName("employment_status")] string EmploymentStatus,
    [property: JsonPropertyName("created_at")] string CreatedAt,
    [property: JsonPropertyName("deleted_at")] string? DeletedAt,
    [property: JsonPropertyName("is_trashed")] bool IsTrashed)
{
    public double PaidAmount => Math.Max(0, OverallTuition - Balance);
    public double PaidPercent => OverallTuition > 0 ? Math.Clamp(PaidAmount / OverallTuition * 100.0, 0, 100) : 100.0;
    public string BalanceFormatted => $"₱{Balance:N2}";
    public string TuitionFormatted => $"₱{OverallTuition:N2}";
    public string PaidFormatted => $"₱{PaidAmount:N2}";
    public string DocsBadgeText => DocsRequiredTotal > 0 ? $"{DocsCompliantCount}/{DocsRequiredTotal}" : "—";
}

public sealed record StudentDirectoryWorkspaceDto(
    [property: JsonPropertyName("data")] List<StudentDirectoryItemDto>? Data,
    [property: JsonPropertyName("meta")] PaginationMetaDto? Meta,
    [property: JsonPropertyName("stats")] StudentDirectoryStatsDto? Stats,
    [property: JsonPropertyName("triage_counts")] StudentTriageCountsDto? TriageCounts);

public sealed record StudentSavedViewDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("triage")] string Triage,
    [property: JsonPropertyName("search")] string Search,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("course_id")] string? CourseId = null,
    [property: JsonPropertyName("student_type")] string? StudentType = null,
    [property: JsonPropertyName("year_level")] string? YearLevel = null,
    [property: JsonPropertyName("clearance")] string? Clearance = null,
    [property: JsonPropertyName("current_enrollment")] string? CurrentEnrollment = null,
    [property: JsonPropertyName("scholarship_type")] string? ScholarshipType = null);

// ============================================================================
// Full Student Profile Detail (show.tsx parity)
// ============================================================================

public sealed record StudentDetailEnvelope(
    [property: JsonPropertyName("data")] StudentDetailDto? Data);

public sealed record OfflineStudentProfileSnapshot(
    [property: JsonPropertyName("school_id")] int SchoolId,
    [property: JsonPropertyName("values")] Dictionary<string, string?> Values);

public sealed record StudentDetailDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("lrn")] string Lrn,
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("middle_name")] string MiddleName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("suffix")] string Suffix,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("student_type")] string StudentType,
    [property: JsonPropertyName("student_type_label")] string StudentTypeLabel,
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("program_title")] string ProgramTitle,
    [property: JsonPropertyName("academic_year")] int AcademicYear,
    [property: JsonPropertyName("year_level")] string YearLevel,
    [property: JsonPropertyName("status_key")] string StatusKey,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("scholarship_type")] string ScholarshipType,
    [property: JsonPropertyName("scholarship_details")] string ScholarshipDetails,
    [property: JsonPropertyName("remarks")] string Remarks,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phone")] string Phone,
    [property: JsonPropertyName("birth_date")] string BirthDate,
    [property: JsonPropertyName("birth_date_label")] string BirthDateLabel,
    [property: JsonPropertyName("gender")] string Gender,
    [property: JsonPropertyName("civil_status")] string CivilStatus,
    [property: JsonPropertyName("nationality")] string Nationality,
    [property: JsonPropertyName("religion")] string Religion,
    [property: JsonPropertyName("address")] string Address,
    [property: JsonPropertyName("emergency_contact_name")] string EmergencyContactName,
    [property: JsonPropertyName("emergency_contact_phone")] string EmergencyContactPhone,
    [property: JsonPropertyName("emergency_contact_relationship")] string EmergencyContactRelationship,
    [property: JsonPropertyName("father_name")] string FatherName,
    [property: JsonPropertyName("father_contact")] string FatherContact,
    [property: JsonPropertyName("mother_name")] string MotherName,
    [property: JsonPropertyName("mother_contact")] string MotherContact,
    [property: JsonPropertyName("guardian_name")] string GuardianName,
    [property: JsonPropertyName("guardian_relationship")] string GuardianRelationship,
    [property: JsonPropertyName("guardian_contact")] string GuardianContact,
    [property: JsonPropertyName("senior_high_school")] string SeniorHighSchool,
    [property: JsonPropertyName("college_school")] string CollegeSchool,
    [property: JsonPropertyName("linked_user")] StudentLinkedUserDto? LinkedUser,
    [property: JsonPropertyName("is_cleared")] bool IsCleared,
    [property: JsonPropertyName("overall_tuition")] double OverallTuition,
    [property: JsonPropertyName("total_paid")] double TotalPaid,
    [property: JsonPropertyName("balance")] double Balance,
    [property: JsonPropertyName("collection_percent")] int CollectionPercent,
    [property: JsonPropertyName("active_holds")] List<StudentHoldDetailDto>? ActiveHolds,
    [property: JsonPropertyName("enrolled_classes")] List<StudentEnrolledClassDto>? EnrolledClasses,
    [property: JsonPropertyName("recent_payments")] List<StudentRecentPaymentDto>? RecentPayments,
    [property: JsonPropertyName("documents")] List<StudentDocumentItemDto>? Documents,
    // Extended full Inertia profile fields (all defaultable for backward compat)
    [property: JsonPropertyName("birthplace")] string? Birthplace = null,
    [property: JsonPropertyName("citizenship")] string? Citizenship = null,
    [property: JsonPropertyName("current_address")] string? CurrentAddress = null,
    [property: JsonPropertyName("permanent_address")] string? PermanentAddress = null,
    [property: JsonPropertyName("facebook")] string? Facebook = null,
    [property: JsonPropertyName("emergency_contact_address")] string? EmergencyContactAddress = null,
    [property: JsonPropertyName("father_occupation")] string? FatherOccupation = null,
    [property: JsonPropertyName("father_email")] string? FatherEmail = null,
    [property: JsonPropertyName("mother_occupation")] string? MotherOccupation = null,
    [property: JsonPropertyName("mother_email")] string? MotherEmail = null,
    [property: JsonPropertyName("guardian_email")] string? GuardianEmail = null,
    [property: JsonPropertyName("family_address")] string? FamilyAddress = null,
    [property: JsonPropertyName("elementary_school")] string? ElementarySchool = null,
    [property: JsonPropertyName("elementary_graduate_year")] string? ElementaryGraduateYear = null,
    [property: JsonPropertyName("elementary_year_graduated")] string? ElementaryYearGraduated = null,
    [property: JsonPropertyName("elementary_school_address")] string? ElementarySchoolAddress = null,
    [property: JsonPropertyName("junior_high_school")] string? JuniorHighSchool = null,
    [property: JsonPropertyName("junior_high_graduate_year")] string? JuniorHighGraduateYear = null,
    [property: JsonPropertyName("junior_high_year_graduated")] string? JuniorHighYearGraduated = null,
    [property: JsonPropertyName("junior_high_address")] string? JuniorHighAddress = null,
    [property: JsonPropertyName("senior_high_graduate_year")] string? SeniorHighGraduateYear = null,
    [property: JsonPropertyName("senior_high_year_graduated")] string? SeniorHighYearGraduated = null,
    [property: JsonPropertyName("senior_high_address")] string? SeniorHighAddress = null,
    [property: JsonPropertyName("college_course")] string? CollegeCourse = null,
    [property: JsonPropertyName("college_year_graduated")] string? CollegeYearGraduated = null,
    [property: JsonPropertyName("vocational_school")] string? VocationalSchool = null,
    [property: JsonPropertyName("vocational_course")] string? VocationalCourse = null,
    [property: JsonPropertyName("vocational_year_graduated")] string? VocationalYearGraduated = null,
    [property: JsonPropertyName("region_of_origin")] string? RegionOfOrigin = null,
    [property: JsonPropertyName("province_of_origin")] string? ProvinceOfOrigin = null,
    [property: JsonPropertyName("city_of_origin")] string? CityOfOrigin = null,
    [property: JsonPropertyName("ethnicity")] string? Ethnicity = null,
    [property: JsonPropertyName("is_indigenous_person")] bool IsIndigenousPerson = false,
    [property: JsonPropertyName("indigenous_group")] string? IndigenousGroup = null,
    [property: JsonPropertyName("is_pwd")] bool IsPwd = false,
    [property: JsonPropertyName("pwd_type")] string? PwdType = null,
    [property: JsonPropertyName("is_solo_parent")] bool IsSoloParent = false,
    [property: JsonPropertyName("is_solo_parent_dependent")] bool IsSoloParentDependent = false,
    [property: JsonPropertyName("family_income_bracket")] string? FamilyIncomeBracket = null,
    [property: JsonPropertyName("graduation_school_year")] string? GraduationSchoolYear = null,
    [property: JsonPropertyName("graduation_semester")] int? GraduationSemester = null,
    [property: JsonPropertyName("year_graduated")] int? YearGraduated = null,
    [property: JsonPropertyName("graduation_date")] string? GraduationDate = null,
    [property: JsonPropertyName("honors_received")] string? HonorsReceived = null,
    [property: JsonPropertyName("employment_status")] string? EmploymentStatus = null,
    [property: JsonPropertyName("employment_status_label")] string? EmploymentStatusLabel = null,
    [property: JsonPropertyName("employer_name")] string? EmployerName = null,
    [property: JsonPropertyName("employment_date")] string? EmploymentDate = null,
    [property: JsonPropertyName("employed_by_institution")] bool EmployedByInstitution = false,
    [property: JsonPropertyName("current_enrollment_id")] string? CurrentEnrollmentId = null,
    [property: JsonPropertyName("current_enrollment_status")] string? CurrentEnrollmentStatus = null,
    [property: JsonPropertyName("current_school_year")] string? CurrentSchoolYear = null,
    [property: JsonPropertyName("current_semester")] int CurrentSemester = 1,
    [property: JsonPropertyName("lecture_fee")] double LectureFee = 0,
    [property: JsonPropertyName("laboratory_fee")] double LaboratoryFee = 0,
    [property: JsonPropertyName("miscellaneous_fee")] double MiscellaneousFee = 0,
    [property: JsonPropertyName("discount_label")] string? DiscountLabel = null,
    [property: JsonPropertyName("payment_status")] string? PaymentStatus = null,
    [property: JsonPropertyName("profile_completion")] StudentProfileCompletionDto? ProfileCompletion = null,
    [property: JsonPropertyName("dossier")] StudentDocumentDossierDto? Dossier = null,
    [property: JsonPropertyName("checklist")] List<StudentChecklistYearGroupDto>? Checklist = null,
    [property: JsonPropertyName("non_credited_subjects")] List<StudentNonCreditedSubjectDto>? NonCreditedSubjects = null,
    [property: JsonPropertyName("grading_config")] GradingPolicyConfigDto? GradingConfig = null,
    [property: JsonPropertyName("grade_release_settings")] StudentGradeReleaseSettingsDto? GradeReleaseSettings = null,
    [property: JsonPropertyName("grade_release_periods")] List<StudentGradeReleasePeriodDto>? GradeReleasePeriods = null,
    [property: JsonPropertyName("can_view_grade_release")] bool CanViewGradeRelease = true,
    [property: JsonPropertyName("can_publish_grades")] bool CanPublishGrades = true,
    [property: JsonPropertyName("can_manage_grade_clearance")] bool CanManageGradeClearance = true,
    [property: JsonPropertyName("id_changes")] List<StudentIdChangeLogDto>? IdChanges = null,
    [property: JsonPropertyName("audit_logs")] List<StudentAuditEntryDto>? AuditLogs = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt = null,
    [property: JsonPropertyName("deleted_at")] string? DeletedAt = null,
    [property: JsonPropertyName("is_trashed")] bool IsTrashed = false,
    [property: JsonPropertyName("offline_profile")] OfflineStudentProfileSnapshot? OfflineProfile = null,
    [property: JsonPropertyName("enrollment_terms")] List<StudentEnrollmentTermDto>? EnrollmentTerms = null)
{
    [JsonIgnore]
    public DateTimeOffset? CachedAtUtc { get; init; }
}

public sealed record StudentEnrollmentTermDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("academic_year")] int AcademicYear = 1,
    [property: JsonPropertyName("status")] string Status = "Enrolled",
    [property: JsonPropertyName("subjects_count")] int SubjectsCount = 0)
{
    public string TermLabel => string.IsNullOrWhiteSpace(SchoolYear)
        ? $"Semester {Semester}"
        : $"{SchoolYear} · Sem {Semester}";
}

public sealed record StudentProfileCompletionDto(
    [property: JsonPropertyName("percentage")] int Percentage,
    [property: JsonPropertyName("completed")] int Completed,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("missing_fields")] List<string>? MissingFields = null);

public sealed record StudentLinkedUserDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("role_label")] string RoleLabel,
    [property: JsonPropertyName("is_suspended")] bool IsSuspended,
    [property: JsonPropertyName("email_verified")] bool EmailVerified,
    [property: JsonPropertyName("is_linked")] bool IsLinked = true);

public sealed record StudentHoldDetailDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("office")] string Office,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("blocks_enrollment")] bool BlocksEnrollment = true,
    [property: JsonPropertyName("blocks_add_drop")] bool BlocksAddDrop = true,
    [property: JsonPropertyName("blocks_grade_release")] bool BlocksGradeRelease = true,
    [property: JsonPropertyName("placed_by")] string? PlacedBy = null,
    [property: JsonPropertyName("placed_at")] string? PlacedAt = null);

public sealed record StudentClassScheduleSlotDto(
    [property: JsonPropertyName("day")] string Day,
    [property: JsonPropertyName("start_time")] string StartTime,
    [property: JsonPropertyName("end_time")] string EndTime,
    [property: JsonPropertyName("room")] string? Room = null,
    [property: JsonPropertyName("time_range")] string? TimeRange = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("delivery_label")] string? DeliveryLabel = null,
    [property: JsonPropertyName("is_online")] bool IsOnline = false,
    [property: JsonPropertyName("checks_time_conflicts")] bool ChecksTimeConflicts = true);

public sealed record StudentEnrolledClassDto(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("subject_code")] string SubjectCode = "",
    [property: JsonPropertyName("subject_title")] string SubjectTitle = "",
    [property: JsonPropertyName("section")] string? Section = null,
    [property: JsonPropertyName("faculty_name")] string? FacultyName = null,
    [property: JsonPropertyName("schedule")] string? Schedule = null,
    [property: JsonPropertyName("units")] double Units = 3,
    [property: JsonPropertyName("schedules")] List<StudentClassScheduleSlotDto>? Schedules = null,
    [property: JsonPropertyName("class_id")] string? ClassId = null,
    [property: JsonPropertyName("room_name")] string? RoomName = null,
    [property: JsonPropertyName("schedule_summary")] string? ScheduleSummary = null,
    [property: JsonPropertyName("has_class_seat")] bool HasClassSeat = true,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("enrolled_lecture_units")] int? EnrolledLectureUnits = null,
    [property: JsonPropertyName("enrolled_laboratory_units")] int? EnrolledLaboratoryUnits = null,
    [property: JsonPropertyName("enrollment_id")] string? EnrollmentId = null,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int? Semester = null)
{
    public string EffectiveId => !string.IsNullOrWhiteSpace(ClassId) ? ClassId : (Id ?? string.Empty);
    public string EffectiveSchedule => !string.IsNullOrWhiteSpace(Schedule) ? Schedule : (ScheduleSummary ?? string.Empty);
}

public sealed record StudentRecentPaymentDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("receipt_number")] string ReceiptNumber,
    [property: JsonPropertyName("amount")] double Amount,
    [property: JsonPropertyName("payment_method")] string PaymentMethod,
    [property: JsonPropertyName("paid_at")] string PaidAt)
{
    public string AmountFormatted => $"₱{Amount:N2}";
}

public sealed record StudentDocumentItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("status")] string Status);

// ============================================================================
// Curriculum Checklist & Grade Release (show.tsx parity)
// ============================================================================

public sealed record GradingPolicyBandDto(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("symbol")] string? Symbol = null,
    [property: JsonPropertyName("label")] string? Label = null,
    [property: JsonPropertyName("min")] double? Min = null,
    [property: JsonPropertyName("max")] double? Max = null,
    [property: JsonPropertyName("outcome")] string Outcome = "incomplete",
    [property: JsonPropertyName("quality_points")] double? QualityPoints = null,
    [property: JsonPropertyName("color")] string? Color = null,
    [property: JsonPropertyName("sort_order")] int SortOrder = 0);

public sealed record GradingPolicyComponentDto(
    [property: JsonPropertyName("id")] string? Id = null,
    [property: JsonPropertyName("key")] string Key = "",
    [property: JsonPropertyName("label")] string Label = "",
    [property: JsonPropertyName("weight")] double Weight = 0,
    [property: JsonPropertyName("required")] bool Required = true,
    [property: JsonPropertyName("sort_order")] int SortOrder = 0);

public sealed record GradingPolicyConfigDto(
    [property: JsonPropertyName("name")] string? Name = null,
    [property: JsonPropertyName("input_type")] string InputType = "numeric",
    [property: JsonPropertyName("numeric_min")] double NumericMin = 0,
    [property: JsonPropertyName("numeric_max")] double NumericMax = 100,
    [property: JsonPropertyName("direction")] string Direction = "higher_is_better",
    [property: JsonPropertyName("decimal_places")] int DecimalPlaces = 2,
    [property: JsonPropertyName("include_failed_in_gwa")] bool IncludeFailedInGwa = true,
    [property: JsonPropertyName("gwa_formula")] string GwaFormula = "weighted_units",
    [property: JsonPropertyName("gwa_subject_divisor_basis")] string GwaSubjectDivisorBasis = "enrolled_subjects",
    [property: JsonPropertyName("gwa_calculation_metric")] string GwaCalculationMetric = "numeric_grade",
    [property: JsonPropertyName("retake_strategy")] string RetakeStrategy = "latest",
    [property: JsonPropertyName("include_credited_in_gwa")] bool IncludeCreditedInGwa = true,
    [property: JsonPropertyName("zero_is_dropped")] bool ZeroIsDropped = false,
    [property: JsonPropertyName("treat_incomplete_as")] string TreatIncompleteAs = "exclude",
    [property: JsonPropertyName("exclude_zero_unit_subjects")] bool ExcludeZeroUnitSubjects = true,
    [property: JsonPropertyName("transferee_scale_enabled")] bool TransfereeScaleEnabled = true,
    [property: JsonPropertyName("transferee_point_scale_min")] double TransfereePointScaleMin = 1.0,
    [property: JsonPropertyName("transferee_point_scale_max")] double TransfereePointScaleMax = 5.0,
    [property: JsonPropertyName("transferee_point_passing_grade")] double TransfereePointPassingGrade = 3.0,
    [property: JsonPropertyName("transferee_point_direction")] string TransfereePointDirection = "lower_is_better",
    [property: JsonPropertyName("transferee_conversion_method")] string TransfereeConversionMethod = "formula",
    [property: JsonPropertyName("excluded_keywords")] List<string>? ExcludedKeywords = null,
    [property: JsonPropertyName("excluded_subject_ids")] List<int>? ExcludedSubjectIds = null,
    [property: JsonPropertyName("bands")] List<GradingPolicyBandDto>? Bands = null,
    [property: JsonPropertyName("components")] List<GradingPolicyComponentDto>? Components = null,
    [property: JsonPropertyName("policy_version_id")] int? PolicyVersionId = null,
    [property: JsonPropertyName("policy_version")] int? PolicyVersion = null);

public sealed record StudentSubjectVisibilityDto(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("is_visible_to_student")] bool IsVisibleToStudent,
    [property: JsonPropertyName("student_grade"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? StudentGrade,
    [property: JsonPropertyName("student_remarks")] string? StudentRemarks,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("student_grade_symbol")] string? StudentGradeSymbol = null,
    [property: JsonPropertyName("student_grade_outcome")] string? StudentGradeOutcome = null);

public sealed record StudentChecklistHistoryDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("grade"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? Grade,
    [property: JsonPropertyName("remarks")] string? Remarks,
    [property: JsonPropertyName("classification")] string Classification,
    [property: JsonPropertyName("school_name")] string? SchoolName,
    [property: JsonPropertyName("external_subject_code")] string? ExternalSubjectCode,
    [property: JsonPropertyName("external_subject_title")] string? ExternalSubjectTitle,
    [property: JsonPropertyName("external_subject_units")] double? ExternalSubjectUnits,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int? Semester,
    [property: JsonPropertyName("academic_year")] int? AcademicYear,
    [property: JsonPropertyName("visibility")] StudentSubjectVisibilityDto? Visibility = null,
    [property: JsonPropertyName("grade_symbol")] string? GradeSymbol = null,
    [property: JsonPropertyName("grade_outcome")] string? GradeOutcome = null,
    [property: JsonPropertyName("grade_quality_points"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? GradeQualityPoints = null);

public sealed record StudentChecklistSubjectDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("enrollment_id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? EnrollmentId,
    [property: JsonPropertyName("is_enrolled")] bool IsEnrolled,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("units")] double Units,
    [property: JsonPropertyName("classification")] string? Classification,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("grade"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? Grade,
    [property: JsonPropertyName("remarks")] string? Remarks,
    [property: JsonPropertyName("visibility")] StudentSubjectVisibilityDto? Visibility,
    [property: JsonPropertyName("history")] List<StudentChecklistHistoryDto>? History,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int? Semester = null,
    [property: JsonPropertyName("academic_year")] int? AcademicYear = null,
    [property: JsonPropertyName("grade_symbol")] string? GradeSymbol = null,
    [property: JsonPropertyName("grade_outcome")] string? GradeOutcome = null,
    [property: JsonPropertyName("grade_quality_points"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? GradeQualityPoints = null);

public sealed record StudentChecklistSemesterGroupDto(
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("subjects")] List<StudentChecklistSubjectDto> Subjects);

public sealed record StudentChecklistYearGroupDto(
    [property: JsonPropertyName("year")] int Year,
    [property: JsonPropertyName("semesters")] List<StudentChecklistSemesterGroupDto> Semesters);

public sealed record StudentNonCreditedSubjectDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("external_subject_code")] string? ExternalSubjectCode,
    [property: JsonPropertyName("external_subject_title")] string? ExternalSubjectTitle,
    [property: JsonPropertyName("external_subject_units")] double? ExternalSubjectUnits,
    [property: JsonPropertyName("school_name")] string? SchoolName,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int? Semester,
    [property: JsonPropertyName("grade"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? Grade,
    [property: JsonPropertyName("remarks")] string? Remarks);

public sealed record StudentGradeReleaseSettingsDto(
    [property: JsonPropertyName("require_clearance")] bool RequireClearance,
    [property: JsonPropertyName("require_publish")] bool RequirePublish,
    [property: JsonPropertyName("allow_partial_publish")] bool AllowPartialPublish,
    [property: JsonPropertyName("enforce_grade_holds")] bool EnforceGradeHolds);

public sealed record StudentGradePendingChangeDto(
    [property: JsonPropertyName("subject_enrollment_id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string SubjectEnrollmentId,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("old_grade"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? OldGrade,
    [property: JsonPropertyName("new_grade"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? NewGrade,
    [property: JsonPropertyName("change_type")] string ChangeType);

public sealed record StudentGradeClearanceRecordDto(
    [property: JsonPropertyName("is_cleared")] bool IsCleared,
    [property: JsonPropertyName("remarks")] string? Remarks,
    [property: JsonPropertyName("cleared_by")] string? ClearedBy,
    [property: JsonPropertyName("cleared_at")] string? ClearedAt);

public sealed record StudentGradeReleaseEventDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("event")] string Event,
    [property: JsonPropertyName("actor")] string? Actor,
    [property: JsonPropertyName("at")] string? At,
    [property: JsonPropertyName("revision")] int? Revision,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("forced")] bool Forced = false);

public sealed record StudentGradeReleasePeriodDto(
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("is_current")] bool IsCurrent,
    [property: JsonPropertyName("clearance_required")] bool ClearanceRequired,
    [property: JsonPropertyName("blocked_by_hold")] bool BlockedByHold,
    [property: JsonPropertyName("clearance")] StudentGradeClearanceRecordDto? Clearance,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("graded")] int Graded,
    [property: JsonPropertyName("missing")] int Missing,
    [property: JsonPropertyName("missing_items")] List<string>? MissingItems,
    [property: JsonPropertyName("published_at")] string? PublishedAt,
    [property: JsonPropertyName("revision")] int? Revision,
    [property: JsonPropertyName("needs_correction_reason")] bool NeedsCorrectionReason,
    [property: JsonPropertyName("has_changes")] bool HasChanges,
    [property: JsonPropertyName("pending_changes")] List<StudentGradePendingChangeDto>? PendingChanges,
    [property: JsonPropertyName("is_partial_release")] bool IsPartialRelease,
    [property: JsonPropertyName("published_graded_count")] int PublishedGradedCount,
    [property: JsonPropertyName("notification_summary")] string? NotificationSummary,
    [property: JsonPropertyName("events")] List<StudentGradeReleaseEventDto>? Events,
    [property: JsonPropertyName("direct_visibility")] bool? DirectVisibility = null,
    [property: JsonPropertyName("allow_partial_publish")] bool? AllowPartialPublish = null,
    [property: JsonPropertyName("can_force_publish")] bool? CanForcePublish = null,
    [property: JsonPropertyName("student_can_view")] bool? StudentCanView = null);

public sealed record StudentIdChangeLogDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("old_student_id")] string OldStudentId,
    [property: JsonPropertyName("new_student_id")] string NewStudentId,
    [property: JsonPropertyName("changed_by")] string ChangedBy,
    [property: JsonPropertyName("changed_at")] string ChangedAt,
    [property: JsonPropertyName("is_undone")] bool IsUndone = false)
{
    public string Label => $"{OldStudentId} → {NewStudentId} ({ChangedAt})";
}

public sealed record StudentAuditEntryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("actor")] string Actor,
    [property: JsonPropertyName("at")] string At);

// ============================================================================
// Document Studio & Compliance Hub (documents/index.tsx & documents/list.tsx)
// ============================================================================

public sealed record StudentDocumentHistoryEntryDto(
    [property: JsonPropertyName("event")] string Event,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("reason")] string? Reason,
    [property: JsonPropertyName("actor")] string? Actor,
    [property: JsonPropertyName("at")] string? At,
    [property: JsonPropertyName("file_name")] string? FileName);

public sealed record StudentDocumentSlotDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("short_label")] string ShortLabel,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("accepted")] string Accepted,
    [property: JsonPropertyName("required")] bool Required,
    [property: JsonPropertyName("status")] string Status, // missing | pending_review | verified | rejected | waived | physical_on_file
    [property: JsonPropertyName("is_compliant")] bool IsCompliant,
    [property: JsonPropertyName("has_file")] bool HasFile,
    [property: JsonPropertyName("file_name")] string? FileName,
    [property: JsonPropertyName("mime_type")] string? MimeType,
    [property: JsonPropertyName("file_size")] long? FileSize,
    [property: JsonPropertyName("uploaded_at_label")] string? UploadedAtLabel,
    [property: JsonPropertyName("verified_at_label")] string? VerifiedAtLabel,
    [property: JsonPropertyName("verifier_name")] string? VerifierName,
    [property: JsonPropertyName("rejection_reason")] string? RejectionReason,
    [property: JsonPropertyName("waiver_reason")] string? WaiverReason,
    [property: JsonPropertyName("preview_url")] string? PreviewUrl,
    [property: JsonPropertyName("download_url")] string? DownloadUrl,
    [property: JsonPropertyName("history")] List<StudentDocumentHistoryEntryDto>? History = null,
    [property: JsonPropertyName("file_revision")] string? FileRevision = null);

public sealed record StudentDynamicDocumentDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("file_name")] string FileName,
    [property: JsonPropertyName("mime_type")] string? MimeType,
    [property: JsonPropertyName("file_size")] long? FileSize,
    [property: JsonPropertyName("created_at_label")] string? CreatedAtLabel,
    [property: JsonPropertyName("preview_url")] string? PreviewUrl,
    [property: JsonPropertyName("download_url")] string? DownloadUrl);

public sealed record StudentOfficialDocumentDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("url")] string Url);

public sealed record StudentDocumentSummaryDto(
    [property: JsonPropertyName("required_total")] int RequiredTotal,
    [property: JsonPropertyName("compliant_count")] int CompliantCount,
    [property: JsonPropertyName("verified_count")] int VerifiedCount,
    [property: JsonPropertyName("physical_count")] int PhysicalCount,
    [property: JsonPropertyName("waived_count")] int WaivedCount,
    [property: JsonPropertyName("pending_review_count")] int PendingReviewCount,
    [property: JsonPropertyName("rejected_count")] int RejectedCount,
    [property: JsonPropertyName("missing_count")] int MissingCount,
    [property: JsonPropertyName("dynamic_count")] int DynamicCount,
    [property: JsonPropertyName("compliance_percent")] int CompliancePercent,
    [property: JsonPropertyName("is_complete")] bool IsComplete);

public sealed record StudentDocumentDossierDto(
    [property: JsonPropertyName("slots")] List<StudentDocumentSlotDto> Slots,
    [property: JsonPropertyName("dynamic_documents")] List<StudentDynamicDocumentDto> DynamicDocuments,
    [property: JsonPropertyName("official_documents")] List<StudentOfficialDocumentDto> OfficialDocuments,
    [property: JsonPropertyName("summary")] StudentDocumentSummaryDto Summary);

public sealed record StudentDocumentDossierEnvelope(
    [property: JsonPropertyName("data")] StudentDocumentDossierDto? Data,
    [property: JsonPropertyName("dossier")] StudentDocumentDossierDto? Dossier = null,
    [property: JsonPropertyName("message")] string? Message = null);

public sealed record StudentMatrixColumnDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("short_label")] string ShortLabel,
    [property: JsonPropertyName("required")] bool Required);

public sealed record StudentMatrixColumnStatDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("short_label")] string ShortLabel,
    [property: JsonPropertyName("required")] bool Required,
    [property: JsonPropertyName("compliant")] int Compliant,
    [property: JsonPropertyName("pending_review")] int PendingReview,
    [property: JsonPropertyName("rejected")] int Rejected,
    [property: JsonPropertyName("missing")] int Missing,
    [property: JsonPropertyName("applicable")] int Applicable,
    [property: JsonPropertyName("compliance_percent")] int CompliancePercent);

public sealed record StudentDocumentsKpisDto(
    [property: JsonPropertyName("total_students")] int TotalStudents,
    [property: JsonPropertyName("fully_compliant")] int FullyCompliant,
    [property: JsonPropertyName("pending_review")] int PendingReview,
    [property: JsonPropertyName("missing_required")] int MissingRequired,
    [property: JsonPropertyName("rejected_count")] int RejectedCount);

public sealed record StudentDocumentMatrixRowDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("student_type")] string StudentType,
    [property: JsonPropertyName("academic_year")] string AcademicYear,
    [property: JsonPropertyName("course_code")] string CourseCode,
    [property: JsonPropertyName("dynamic_count")] int DynamicCount,
    [property: JsonPropertyName("summary")] StudentDocumentSummaryDto Summary,
    [property: JsonPropertyName("slots")] List<StudentDocumentSlotDto> Slots);

public sealed record StudentDocumentsHubDto(
    [property: JsonPropertyName("students")] List<StudentDocumentMatrixRowDto> Students,
    [property: JsonPropertyName("meta")] PaginationMetaDto Meta,
    [property: JsonPropertyName("matrix_columns")] List<StudentMatrixColumnDto> MatrixColumns,
    [property: JsonPropertyName("column_stats")] List<StudentMatrixColumnStatDto> ColumnStats,
    [property: JsonPropertyName("kpis")] StudentDocumentsKpisDto Kpis)
{
    // Local provenance: the legacy fallback cannot verify that a document is missing.
    [JsonIgnore]
    public bool UsesLegacyFallback { get; init; }
}

public sealed record StudentDocumentsHubEnvelope(
    [property: JsonPropertyName("data")] StudentDocumentsHubDto? Data);

public sealed record StudentRecordDocumentRowDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("document_key")] string DocumentKey,
    [property: JsonPropertyName("document_label")] string DocumentLabel,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("file_name")] string? FileName = null,
    [property: JsonPropertyName("mime_type")] string? MimeType = null,
    [property: JsonPropertyName("rejection_reason")] string? RejectionReason = null,
    [property: JsonPropertyName("uploaded_at")] string? UploadedAt = null);

public sealed record StudentRecordDocumentsEnvelope(
    [property: JsonPropertyName("data")] List<StudentRecordDocumentRowDto>? Data,
    [property: JsonPropertyName("meta")] PaginationMetaDto? Meta = null);

// ============================================================================
// Duplicate Student Scanner & Merge (duplicates.tsx parity)
// ============================================================================

public sealed record DuplicateStudentCardDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("birth_date")] string BirthDate,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("enrollments_count")] int EnrollmentsCount,
    [property: JsonPropertyName("class_enrollments_count")] int ClassEnrollmentsCount,
    [property: JsonPropertyName("portal_linked")] bool PortalLinked,
    [property: JsonPropertyName("created_at")] string CreatedAt);

public sealed record DuplicateClusterDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("match_type")] string MatchType, // email | name_dob | both
    [property: JsonPropertyName("match_label")] string MatchLabel,
    [property: JsonPropertyName("match_value")] string MatchValue,
    [property: JsonPropertyName("students")] List<DuplicateStudentCardDto> Students);

public sealed record DuplicateScannerStatsDto(
    [property: JsonPropertyName("total_clusters")] int TotalClusters,
    [property: JsonPropertyName("email_clusters")] int EmailClusters,
    [property: JsonPropertyName("identity_clusters")] int IdentityClusters,
    [property: JsonPropertyName("affected_students")] int AffectedStudents);

public sealed record StudentDuplicatesWorkspaceDto(
    [property: JsonPropertyName("clusters")] List<DuplicateClusterDto> Clusters,
    [property: JsonPropertyName("stats")] DuplicateScannerStatsDto Stats);

public sealed record StudentDuplicatesEnvelope(
    [property: JsonPropertyName("data")] StudentDuplicatesWorkspaceDto? Data);

public sealed record DuplicateTransferCountsDto(
    [property: JsonPropertyName("enrollments_count")] int EnrollmentsCount,
    [property: JsonPropertyName("subject_enrollments_count")] int SubjectEnrollmentsCount,
    [property: JsonPropertyName("class_enrollments_count")] int ClassEnrollmentsCount,
    [property: JsonPropertyName("tuition_ledgers_count")] int TuitionLedgersCount,
    [property: JsonPropertyName("transactions_count")] int TransactionsCount,
    [property: JsonPropertyName("clearances_count")] int ClearancesCount,
    [property: JsonPropertyName("attendance_records_count")] int AttendanceRecordsCount,
    [property: JsonPropertyName("documents_count")] int DocumentsCount = 0,
    [property: JsonPropertyName("holds_count")] int HoldsCount = 0,
    [property: JsonPropertyName("status_records_count")] int StatusRecordsCount = 0)
{
    public int Total => EnrollmentsCount + SubjectEnrollmentsCount + ClassEnrollmentsCount +
                        TuitionLedgersCount + TransactionsCount + ClearancesCount + AttendanceRecordsCount +
                        DocumentsCount + HoldsCount + StatusRecordsCount;
}

public sealed record DuplicateTransferPreviewDto(
    [property: JsonPropertyName("source_id")] string SourceId,
    [property: JsonPropertyName("source_name")] string SourceName,
    [property: JsonPropertyName("source_student_id")] string SourceStudentId,
    [property: JsonPropertyName("target_id")] string TargetId,
    [property: JsonPropertyName("target_name")] string TargetName,
    [property: JsonPropertyName("target_student_id")] string TargetStudentId,
    [property: JsonPropertyName("records_to_transfer")] DuplicateTransferCountsDto RecordsToTransfer,
    [property: JsonPropertyName("warnings")] List<string> Warnings,
    [property: JsonPropertyName("safe_to_proceed")] bool SafeToProceed);

public sealed record DuplicateTransferPreviewEnvelope(
    [property: JsonPropertyName("data")] DuplicateTransferPreviewDto? Data);

// ============================================================================
// Batch Intake Models (student-batch-intake.tsx parity)
// ============================================================================

public sealed record BatchInputRowDto(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("middle_name")] string? MiddleName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("gender")] string? Gender,
    [property: JsonPropertyName("birth_date")] string? BirthDate,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("program")] string? Program,
    [property: JsonPropertyName("year_level")] string? YearLevel,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("student_type")] string? StudentType,
    [property: JsonPropertyName("lrn")] string? Lrn,
    [property: JsonPropertyName("student_id")] string? StudentId);

public sealed record BatchValidatedRowDto(
    [property: JsonPropertyName("row_number")] int RowNumber,
    [property: JsonPropertyName("valid")] bool Valid,
    [property: JsonPropertyName("errors")] List<string> Errors,
    [property: JsonPropertyName("warnings")] List<string> Warnings,
    [property: JsonPropertyName("normalized")] BatchNormalizedRowDto Normalized,
    [property: JsonPropertyName("is_duplicate")] bool? Duplicate = null)
{
    public bool IsDuplicate => Duplicate ?? Warnings.Count > 0;
    public string FullName => string.Join(" ", new[] { Normalized.FirstName, Normalized.MiddleName, Normalized.LastName }
        .Where(part => !string.IsNullOrWhiteSpace(part)));
}

public sealed record BatchNormalizedRowDto(
    [property: JsonPropertyName("student_type")] string StudentType,
    [property: JsonPropertyName("student_id")] string? StudentId,
    [property: JsonPropertyName("lrn")] string? Lrn,
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("middle_name")] string? MiddleName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("gender")] string Gender,
    [property: JsonPropertyName("birth_date")] string? BirthDate,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("course_id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? CourseId,
    [property: JsonPropertyName("program_label")] string? ProgramLabel,
    [property: JsonPropertyName("academic_year")] int? AcademicYear,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("shs_strand_id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string? ShsStrandId = null);

public sealed record BatchValidateSummaryDto(
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("valid")] int Valid,
    [property: JsonPropertyName("errors")] int Errors,
    [property: JsonPropertyName("duplicates")] int Duplicates);

public sealed record BatchValidateResponseDto(
    [property: JsonPropertyName("summary")] BatchValidateSummaryDto Summary,
    [property: JsonPropertyName("rows")] List<BatchValidatedRowDto> Rows);

public sealed record BatchCreatedStudentDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("student_id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string StudentId,
    [property: JsonPropertyName("full_name")] string FullName);

public sealed record BatchFailedRowDto(
    [property: JsonPropertyName("row_number")] int RowNumber,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("error")] string Error);

public sealed record BatchCommitResultDto(
    [property: JsonPropertyName("created_count")] int CreatedCount,
    [property: JsonPropertyName("failed_count")] int FailedCount,
    [property: JsonPropertyName("created")] List<BatchCreatedStudentDto> Created,
    [property: JsonPropertyName("failed")] List<BatchFailedRowDto> Failed,
    [property: JsonPropertyName("activation_failed")] List<BatchActivationFailureDto>? ActivationFailed = null);

public sealed record BatchActivationFailureDto(
    [property: JsonPropertyName("row_number")] int RowNumber,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("error")] string Error);

// ============================================================================
// Course Shift Curriculum Models
// ============================================================================

public sealed record CourseCurriculumSubjectDto(
    [property: JsonPropertyName("id"), JsonConverter(typeof(FlexibleStringJsonConverter))] string Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("units"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] double Units);

public sealed record CourseCurriculumSemesterDto(
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("subjects")] List<CourseCurriculumSubjectDto> Subjects);

public sealed record CourseCurriculumYearDto(
    [property: JsonPropertyName("year")] int Year,
    [property: JsonPropertyName("semesters")] List<CourseCurriculumSemesterDto> Semesters);

public sealed record CourseCurriculumEnvelope(
    [property: JsonPropertyName("data")] List<CourseCurriculumYearDto>? Data);

// ============================================================================
// Mutation Request Payloads
// ============================================================================

public sealed record CreateStudentRequest(
    [property: JsonPropertyName("student_id")] string? StudentId,
    [property: JsonPropertyName("lrn")] string? Lrn,
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("middle_name")] string? MiddleName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("suffix")] string? Suffix,
    [property: JsonPropertyName("student_type")] string StudentType,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("course_id")] int? CourseId,
    [property: JsonPropertyName("academic_year")] int AcademicYear,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("gender")] string? Gender,
    [property: JsonPropertyName("birth_date")] string? BirthDate,
    [property: JsonPropertyName("address")] string? Address,
    [property: JsonPropertyName("remarks")] string? Remarks,
    // Extended full intake fields
    [property: JsonPropertyName("civil_status")] string? CivilStatus = null,
    [property: JsonPropertyName("nationality")] string? Nationality = null,
    [property: JsonPropertyName("citizenship")] string? Citizenship = null,
    [property: JsonPropertyName("religion")] string? Religion = null,
    [property: JsonPropertyName("birthplace")] string? Birthplace = null,
    [property: JsonPropertyName("current_address")] string? CurrentAddress = null,
    [property: JsonPropertyName("permanent_address")] string? PermanentAddress = null,
    [property: JsonPropertyName("facebook")] string? Facebook = null,
    [property: JsonPropertyName("emergency_contact_name")] string? EmergencyContactName = null,
    [property: JsonPropertyName("emergency_contact_phone")] string? EmergencyContactPhone = null,
    [property: JsonPropertyName("emergency_contact_relationship")] string? EmergencyContactRelationship = null,
    [property: JsonPropertyName("emergency_contact_address")] string? EmergencyContactAddress = null,
    [property: JsonPropertyName("father_name")] string? FatherName = null,
    [property: JsonPropertyName("father_occupation")] string? FatherOccupation = null,
    [property: JsonPropertyName("father_contact")] string? FatherContact = null,
    [property: JsonPropertyName("father_email")] string? FatherEmail = null,
    [property: JsonPropertyName("mother_name")] string? MotherName = null,
    [property: JsonPropertyName("mother_occupation")] string? MotherOccupation = null,
    [property: JsonPropertyName("mother_contact")] string? MotherContact = null,
    [property: JsonPropertyName("mother_email")] string? MotherEmail = null,
    [property: JsonPropertyName("guardian_name")] string? GuardianName = null,
    [property: JsonPropertyName("guardian_relationship")] string? GuardianRelationship = null,
    [property: JsonPropertyName("guardian_contact")] string? GuardianContact = null,
    [property: JsonPropertyName("guardian_email")] string? GuardianEmail = null,
    [property: JsonPropertyName("family_address")] string? FamilyAddress = null,
    [property: JsonPropertyName("elementary_school")] string? ElementarySchool = null,
    [property: JsonPropertyName("elementary_graduate_year")] string? ElementaryGraduateYear = null,
    [property: JsonPropertyName("junior_high_school")] string? JuniorHighSchool = null,
    [property: JsonPropertyName("junior_high_graduate_year")] string? JuniorHighGraduateYear = null,
    [property: JsonPropertyName("senior_high_school")] string? SeniorHighSchool = null,
    [property: JsonPropertyName("senior_high_graduate_year")] string? SeniorHighGraduateYear = null,
    [property: JsonPropertyName("college_school")] string? CollegeSchool = null,
    [property: JsonPropertyName("college_course")] string? CollegeCourse = null,
    [property: JsonPropertyName("college_year_graduated")] string? CollegeYearGraduated = null,
    [property: JsonPropertyName("vocational_school")] string? VocationalSchool = null,
    [property: JsonPropertyName("vocational_course")] string? VocationalCourse = null,
    [property: JsonPropertyName("vocational_year_graduated")] string? VocationalYearGraduated = null,
    [property: JsonPropertyName("scholarship_type")] string? ScholarshipType = null,
    [property: JsonPropertyName("scholarship_details")] string? ScholarshipDetails = null,
    [property: JsonPropertyName("region_of_origin")] string? RegionOfOrigin = null,
    [property: JsonPropertyName("province_of_origin")] string? ProvinceOfOrigin = null,
    [property: JsonPropertyName("city_of_origin")] string? CityOfOrigin = null,
    [property: JsonPropertyName("ethnicity")] string? Ethnicity = null,
    [property: JsonPropertyName("is_indigenous_person")] bool? IsIndigenousPerson = null,
    [property: JsonPropertyName("indigenous_group")] string? IndigenousGroup = null,
    [property: JsonPropertyName("is_pwd")] bool? IsPwd = null,
    [property: JsonPropertyName("pwd_type")] string? PwdType = null,
    [property: JsonPropertyName("is_solo_parent")] bool? IsSoloParent = null,
    [property: JsonPropertyName("is_solo_parent_dependent")] bool? IsSoloParentDependent = null,
    [property: JsonPropertyName("family_income_bracket")] string? FamilyIncomeBracket = null,
    [property: JsonPropertyName("provision_portal_account")] bool? ProvisionPortalAccount = null,
    [property: JsonPropertyName("send_activation_link")] bool? SendActivationLink = null);

public sealed record UpdateStudentRequest(
    [property: JsonPropertyName("student_id")] string? StudentId = null,
    [property: JsonPropertyName("lrn")] string? Lrn = null,
    [property: JsonPropertyName("first_name")] string? FirstName = null,
    [property: JsonPropertyName("middle_name")] string? MiddleName = null,
    [property: JsonPropertyName("last_name")] string? LastName = null,
    [property: JsonPropertyName("suffix")] string? Suffix = null,
    [property: JsonPropertyName("student_type")] string? StudentType = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("course_id")] int? CourseId = null,
    [property: JsonPropertyName("academic_year")] int? AcademicYear = null,
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("phone")] string? Phone = null,
    [property: JsonPropertyName("gender")] string? Gender = null,
    [property: JsonPropertyName("birth_date")] string? BirthDate = null,
    [property: JsonPropertyName("civil_status")] string? CivilStatus = null,
    [property: JsonPropertyName("nationality")] string? Nationality = null,
    [property: JsonPropertyName("address")] string? Address = null,
    [property: JsonPropertyName("emergency_contact_name")] string? EmergencyContactName = null,
    [property: JsonPropertyName("emergency_contact_phone")] string? EmergencyContactPhone = null,
    [property: JsonPropertyName("emergency_contact_relationship")] string? EmergencyContactRelationship = null,
    [property: JsonPropertyName("father_name")] string? FatherName = null,
    [property: JsonPropertyName("father_contact")] string? FatherContact = null,
    [property: JsonPropertyName("mother_name")] string? MotherName = null,
    [property: JsonPropertyName("mother_contact")] string? MotherContact = null,
    [property: JsonPropertyName("guardian_name")] string? GuardianName = null,
    [property: JsonPropertyName("guardian_relationship")] string? GuardianRelationship = null,
    [property: JsonPropertyName("guardian_contact")] string? GuardianContact = null,
    [property: JsonPropertyName("senior_high_school")] string? SeniorHighSchool = null,
    [property: JsonPropertyName("college_school")] string? CollegeSchool = null,
    [property: JsonPropertyName("remarks")] string? Remarks = null,
    // Extended edit fields
    [property: JsonPropertyName("religion")] string? Religion = null,
    [property: JsonPropertyName("birthplace")] string? Birthplace = null,
    [property: JsonPropertyName("citizenship")] string? Citizenship = null,
    [property: JsonPropertyName("current_address")] string? CurrentAddress = null,
    [property: JsonPropertyName("permanent_address")] string? PermanentAddress = null,
    [property: JsonPropertyName("facebook")] string? Facebook = null,
    [property: JsonPropertyName("emergency_contact_address")] string? EmergencyContactAddress = null,
    [property: JsonPropertyName("father_occupation")] string? FatherOccupation = null,
    [property: JsonPropertyName("father_email")] string? FatherEmail = null,
    [property: JsonPropertyName("mother_occupation")] string? MotherOccupation = null,
    [property: JsonPropertyName("mother_email")] string? MotherEmail = null,
    [property: JsonPropertyName("guardian_email")] string? GuardianEmail = null,
    [property: JsonPropertyName("family_address")] string? FamilyAddress = null,
    [property: JsonPropertyName("elementary_school")] string? ElementarySchool = null,
    [property: JsonPropertyName("elementary_graduate_year")] string? ElementaryGraduateYear = null,
    [property: JsonPropertyName("junior_high_school")] string? JuniorHighSchool = null,
    [property: JsonPropertyName("junior_high_graduate_year")] string? JuniorHighGraduateYear = null,
    [property: JsonPropertyName("senior_high_graduate_year")] string? SeniorHighGraduateYear = null,
    [property: JsonPropertyName("college_course")] string? CollegeCourse = null,
    [property: JsonPropertyName("college_year_graduated")] string? CollegeYearGraduated = null,
    [property: JsonPropertyName("vocational_school")] string? VocationalSchool = null,
    [property: JsonPropertyName("vocational_course")] string? VocationalCourse = null,
    [property: JsonPropertyName("vocational_year_graduated")] string? VocationalYearGraduated = null,
    [property: JsonPropertyName("scholarship_type")] string? ScholarshipType = null,
    [property: JsonPropertyName("scholarship_details")] string? ScholarshipDetails = null,
    [property: JsonPropertyName("region_of_origin")] string? RegionOfOrigin = null,
    [property: JsonPropertyName("province_of_origin")] string? ProvinceOfOrigin = null,
    [property: JsonPropertyName("city_of_origin")] string? CityOfOrigin = null,
    [property: JsonPropertyName("ethnicity")] string? Ethnicity = null,
    [property: JsonPropertyName("is_indigenous_person")] bool? IsIndigenousPerson = null,
    [property: JsonPropertyName("indigenous_group")] string? IndigenousGroup = null,
    [property: JsonPropertyName("is_pwd")] bool? IsPwd = null,
    [property: JsonPropertyName("pwd_type")] string? PwdType = null,
    [property: JsonPropertyName("is_solo_parent")] bool? IsSoloParent = null,
    [property: JsonPropertyName("is_solo_parent_dependent")] bool? IsSoloParentDependent = null,
    [property: JsonPropertyName("family_income_bracket")] string? FamilyIncomeBracket = null,
    [property: JsonPropertyName("graduation_school_year")] string? GraduationSchoolYear = null,
    [property: JsonPropertyName("graduation_semester")] int? GraduationSemester = null,
    [property: JsonPropertyName("honors_received")] string? HonorsReceived = null,
    [property: JsonPropertyName("employment_status")] string? EmploymentStatus = null,
    [property: JsonPropertyName("employer_name")] string? EmployerName = null);

public sealed record QuickUpdateStudentRequest(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("academic_year")] int AcademicYear);

public sealed record ManageClearanceRequest(
    [property: JsonPropertyName("is_cleared")] bool IsCleared,
    [property: JsonPropertyName("remarks")] string? Remarks = null,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int? Semester = null);

public sealed record UpdateStudentStatusRequest(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("remarks")] string? Remarks = null,
    [property: JsonPropertyName("graduation_school_year")] string? GraduationSchoolYear = null,
    [property: JsonPropertyName("graduation_semester")] int? GraduationSemester = null);

public sealed record UpdateStudentIdRequest(
    [property: JsonPropertyName("new_student_id")] string NewStudentId,
    [property: JsonPropertyName("confirm_operation")] bool ConfirmOperation = true);

public sealed record UndoStudentIdRequest(
    [property: JsonPropertyName("change_log_id")] string ChangeLogId,
    [property: JsonPropertyName("confirm_undo")] bool ConfirmUndo = true);

public sealed record CourseCreditMappingDto(
    [property: JsonPropertyName("target_subject_id")] string TargetSubjectId,
    [property: JsonPropertyName("source_subject_id")] string SourceSubjectId);

public sealed record ChangeStudentCourseRequest(
    [property: JsonPropertyName("course_id")] string CourseId,
    [property: JsonPropertyName("credits")] List<CourseCreditMappingDto> Credits);

public sealed record RetryEnrollmentRequest(
    [property: JsonPropertyName("enrollment_id")] string EnrollmentId = "all",
    [property: JsonPropertyName("force_enrollment")] bool ForceEnrollment = true);

public sealed record PlaceHoldRequest(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("office")] string Office,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("blocks_enrollment")] bool BlocksEnrollment = true,
    [property: JsonPropertyName("blocks_add_drop")] bool BlocksAddDrop = true,
    [property: JsonPropertyName("blocks_grade_release")] bool BlocksGradeRelease = true);

public sealed record ReleaseHoldRequest(
    [property: JsonPropertyName("note")] string? Note = null);

public sealed record ReviewDocumentSlotRequest(
    [property: JsonPropertyName("action")] string Action, // verify | reject | physical | waive | reset
    [property: JsonPropertyName("reason")] string? Reason = null,
    [property: JsonPropertyName("notify_student")] bool NotifyStudent = true,
    [property: JsonPropertyName("expected_file_revision")] string? ExpectedFileRevision = null);

public sealed record ProvisionPortalAccountRequest(
    [property: JsonPropertyName("email")] string? Email = null,
    [property: JsonPropertyName("mode")] string Mode = "auto",
    [property: JsonPropertyName("send_reset_link")] bool SendResetLink = true);

public sealed record SaveSubjectGradeRequest(
    [property: JsonPropertyName("enrollment_record_id")] string? EnrollmentRecordId,
    [property: JsonPropertyName("is_new_record")] bool IsNewRecord,
    [property: JsonPropertyName("grade")] string? Grade,
    [property: JsonPropertyName("remarks")] string? Remarks,
    [property: JsonPropertyName("classification")] string Classification,
    [property: JsonPropertyName("school_name")] string? SchoolName,
    [property: JsonPropertyName("external_subject_code")] string? ExternalSubjectCode,
    [property: JsonPropertyName("external_subject_title")] string? ExternalSubjectTitle,
    [property: JsonPropertyName("external_subject_units")] double? ExternalSubjectUnits,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int? Semester,
    [property: JsonPropertyName("academic_year")] int? AcademicYear);

public sealed record PublishGradesRequest(
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("force")] bool Force = false,
    [property: JsonPropertyName("correction_reason")] string? CorrectionReason = null);

public sealed record UnpublishGradesRequest(
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record RetryGradeNotificationsRequest(
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester);

public sealed record BulkStudentActionRequest(
    [property: JsonPropertyName("student_ids")] List<int> StudentIds,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("remarks")] string? Remarks = null,
    [property: JsonPropertyName("target_year_level")] int? TargetYearLevel = null,
    [property: JsonPropertyName("force")] bool? Force = null,
    [property: JsonPropertyName("confirm_text")] string? ConfirmText = null);

public sealed record BulkStudentEmailRequest(
    [property: JsonPropertyName("student_ids")] List<int> StudentIds,
    [property: JsonPropertyName("subject")] string Subject,
    [property: JsonPropertyName("message")] string Message);

public sealed record BulkRemindDocsRequest(
    [property: JsonPropertyName("student_ids")] List<int>? StudentIds = null,
    [property: JsonPropertyName("document_key")] string? DocumentKey = null);

public sealed record DuplicateMergePreviewRequest(
    [property: JsonPropertyName("source_student_id")] string SourceStudentId,
    [property: JsonPropertyName("target_student_id")] string TargetStudentId);

public sealed record DuplicateMergeRequest(
    [property: JsonPropertyName("source_student_id")] string SourceStudentId,
    [property: JsonPropertyName("target_student_id")] string TargetStudentId,
    [property: JsonPropertyName("archive_source")] bool ArchiveSource = true);

public sealed record BatchValidateRequest(
    [property: JsonPropertyName("rows")] List<BatchInputRowDto> Rows);

public sealed record BatchCommitRequest(
    [property: JsonPropertyName("rows")] List<BatchNormalizedRowDto> Rows,
    [property: JsonPropertyName("allow_duplicates")] bool AllowDuplicates,
    [property: JsonPropertyName("provision_portal_accounts")] bool ProvisionPortalAccounts);

public sealed record SimpleMessageResponse(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("id")] string? Id = null);

public sealed record StudentDraftStorageModel(
    [property: JsonPropertyName("saved_at")] DateTimeOffset SavedAt,
    [property: JsonPropertyName("payload")] CreateStudentRequest Payload);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StudentOptionsEnvelope))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(StudentOptionsDto))]
[JsonSerializable(typeof(StudentDirectoryWorkspaceDto))]
[JsonSerializable(typeof(StudentDirectoryItemDto))]
[JsonSerializable(typeof(List<StudentSavedViewDto>))]
[JsonSerializable(typeof(StudentDetailEnvelope))]
[JsonSerializable(typeof(StudentDetailDto))]
[JsonSerializable(typeof(GradingPolicyConfigDto))]
[JsonSerializable(typeof(GradingPolicyBandDto))]
[JsonSerializable(typeof(StudentDocumentDossierEnvelope))]
[JsonSerializable(typeof(StudentDocumentDossierDto))]
[JsonSerializable(typeof(StudentDocumentsHubEnvelope))]
[JsonSerializable(typeof(StudentDocumentsHubDto))]
[JsonSerializable(typeof(StudentRecordDocumentsEnvelope))]
[JsonSerializable(typeof(StudentRecordDocumentRowDto))]
[JsonSerializable(typeof(StudentDuplicatesEnvelope))]
[JsonSerializable(typeof(StudentDuplicatesWorkspaceDto))]
[JsonSerializable(typeof(DuplicateTransferPreviewEnvelope))]
[JsonSerializable(typeof(DuplicateTransferPreviewDto))]
[JsonSerializable(typeof(CourseCurriculumEnvelope))]
[JsonSerializable(typeof(BatchValidateRequest))]
[JsonSerializable(typeof(BatchValidateResponseDto))]
[JsonSerializable(typeof(BatchCommitRequest))]
[JsonSerializable(typeof(BatchCommitResultDto))]
[JsonSerializable(typeof(CreateStudentRequest))]
[JsonSerializable(typeof(UpdateStudentRequest))]
[JsonSerializable(typeof(QuickUpdateStudentRequest))]
[JsonSerializable(typeof(ManageClearanceRequest))]
[JsonSerializable(typeof(UpdateStudentStatusRequest))]
[JsonSerializable(typeof(UpdateStudentIdRequest))]
[JsonSerializable(typeof(UndoStudentIdRequest))]
[JsonSerializable(typeof(ChangeStudentCourseRequest))]
[JsonSerializable(typeof(RetryEnrollmentRequest))]
[JsonSerializable(typeof(PlaceHoldRequest))]
[JsonSerializable(typeof(ReleaseHoldRequest))]
[JsonSerializable(typeof(ReviewDocumentSlotRequest))]
[JsonSerializable(typeof(ProvisionPortalAccountRequest))]
[JsonSerializable(typeof(SaveSubjectGradeRequest))]
[JsonSerializable(typeof(PublishGradesRequest))]
[JsonSerializable(typeof(UnpublishGradesRequest))]
[JsonSerializable(typeof(RetryGradeNotificationsRequest))]
[JsonSerializable(typeof(BulkStudentActionRequest))]
[JsonSerializable(typeof(BulkStudentEmailRequest))]
[JsonSerializable(typeof(BulkRemindDocsRequest))]
[JsonSerializable(typeof(DuplicateMergePreviewRequest))]
[JsonSerializable(typeof(DuplicateMergeRequest))]
[JsonSerializable(typeof(SimpleMessageResponse))]
[JsonSerializable(typeof(StudentDraftStorageModel))]
public sealed partial class StudentManagementJsonContext : JsonSerializerContext;
