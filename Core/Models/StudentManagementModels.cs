using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

public sealed record StudentOptionsEnvelope(
    [property: JsonPropertyName("data")] StudentOptionsDto? Data);

public sealed record StudentOptionsDto(
    [property: JsonPropertyName("suggested_student_id")] string? SuggestedStudentId,
    [property: JsonPropertyName("courses")] List<CourseOptionDto>? Courses,
    [property: JsonPropertyName("statuses")] List<KeyLabelOptionDto>? Statuses,
    [property: JsonPropertyName("student_types")] List<KeyLabelOptionDto>? StudentTypes,
    [property: JsonPropertyName("hold_offices")] List<HoldOfficeOptionDto>? HoldOffices);

public sealed record CourseOptionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Title) || Title == Code ? Code : $"{Code} — {Title}";
}

public sealed record KeyLabelOptionDto(
    [property: JsonPropertyName("value")] string Value,
    [property: JsonPropertyName("label")] string Label);

public sealed record HoldOfficeOptionDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label);

public sealed record StudentDetailEnvelope(
    [property: JsonPropertyName("data")] StudentDetailDto? Data);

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
    [property: JsonPropertyName("documents")] List<StudentDocumentItemDto>? Documents);

public sealed record StudentLinkedUserDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("role_label")] string RoleLabel,
    [property: JsonPropertyName("is_suspended")] bool IsSuspended,
    [property: JsonPropertyName("email_verified")] bool EmailVerified);

public sealed record StudentHoldDetailDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("office")] string Office,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record StudentEnrolledClassDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("subject_code")] string SubjectCode,
    [property: JsonPropertyName("subject_title")] string SubjectTitle,
    [property: JsonPropertyName("section")] string? Section,
    [property: JsonPropertyName("faculty_name")] string? FacultyName,
    [property: JsonPropertyName("schedule")] string? Schedule);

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

// --- Mutation Payloads ---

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
    [property: JsonPropertyName("remarks")] string? Remarks);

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
    [property: JsonPropertyName("remarks")] string? Remarks = null);

public sealed record ManageClearanceRequest(
    [property: JsonPropertyName("is_cleared")] bool IsCleared,
    [property: JsonPropertyName("remarks")] string? Remarks = null);

public sealed record UpdateStudentStatusRequest(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("remarks")] string? Remarks = null);

public sealed record PlaceHoldRequest(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("office")] string Office,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record ReleaseHoldRequest(
    [property: JsonPropertyName("note")] string? Note = null);

public sealed record DecideDocumentRequest(
    [property: JsonPropertyName("decision")] string Decision,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record ProvisionPortalAccountRequest(
    [property: JsonPropertyName("email")] string? Email = null);

public sealed record BulkStudentActionRequest(
    [property: JsonPropertyName("student_ids")] List<int> StudentIds,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("remarks")] string? Remarks = null);

public sealed record SimpleMessageResponse(
    [property: JsonPropertyName("message")] string? Message);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StudentOptionsEnvelope))]
[JsonSerializable(typeof(StudentDetailEnvelope))]
[JsonSerializable(typeof(CreateStudentRequest))]
[JsonSerializable(typeof(UpdateStudentRequest))]
[JsonSerializable(typeof(ManageClearanceRequest))]
[JsonSerializable(typeof(UpdateStudentStatusRequest))]
[JsonSerializable(typeof(PlaceHoldRequest))]
[JsonSerializable(typeof(ReleaseHoldRequest))]
[JsonSerializable(typeof(DecideDocumentRequest))]
[JsonSerializable(typeof(ProvisionPortalAccountRequest))]
[JsonSerializable(typeof(BulkStudentActionRequest))]
[JsonSerializable(typeof(SimpleMessageResponse))]
public sealed partial class StudentManagementJsonContext : JsonSerializerContext;
