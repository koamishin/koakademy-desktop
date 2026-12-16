using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

public sealed record ListEnvelope<T>(
    [property: JsonPropertyName("data")] List<T>? Data,
    [property: JsonPropertyName("meta")] PaginationMetaDto? Meta = null);

public sealed record PaginationMetaDto(
    [property: JsonPropertyName("current_page")] int CurrentPage,
    [property: JsonPropertyName("per_page")] int PerPage,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("last_page")] int LastPage,
    [property: JsonPropertyName("has_more")] bool HasMore = false,
    [property: JsonPropertyName("term_scope")] string? TermScope = null);

public sealed record EnrollmentItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("year_level")] int YearLevel,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("created_at")] string CreatedAt)
{
    public string Subtitle => $"{StudentId} · {Program} · Year {YearLevel}";
    public string TermLabel => $"SY {SchoolYear} · Sem {Semester}";
}

public sealed record StudentHoldItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("office")] string Office,
    [property: JsonPropertyName("severity")] string Severity);

public sealed record StudentItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phone")] string Phone,
    [property: JsonPropertyName("year_level")] string YearLevel,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("program_title")] string ProgramTitle,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("overall_tuition")] double OverallTuition,
    [property: JsonPropertyName("balance")] double Balance,
    [property: JsonPropertyName("is_cleared")] bool IsCleared,
    [property: JsonPropertyName("active_holds_count")] int ActiveHoldsCount,
    [property: JsonPropertyName("active_holds")] List<StudentHoldItemDto>? ActiveHolds = null,
    [property: JsonPropertyName("lrn")] string? Lrn = null,
    [property: JsonPropertyName("gender")] string? Gender = null,
    [property: JsonPropertyName("student_type")] string? StudentType = null,
    [property: JsonPropertyName("academic_year")] int AcademicYear = 0,
    [property: JsonPropertyName("course_id")] string? CourseId = null)
{
    public string Subtitle => $"{StudentId ?? "—"} · {Program ?? "—"} · {YearLevel ?? "—"}";
    public double PaidAmount => Math.Max(0, OverallTuition - Balance);
    public double PaidPercent => OverallTuition > 0 ? Math.Clamp(PaidAmount / OverallTuition * 100.0, 0, 100) : 100.0;
    public string BalanceFormatted => $"₱{Balance:N2}";
    public string TuitionFormatted => $"₱{OverallTuition:N2}";
    public string PaidFormatted => $"₱{PaidAmount:N2}";
}

public sealed record PaymentItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("receipt_number")] string ReceiptNumber,
    [property: JsonPropertyName("payment_method")] string PaymentMethod,
    [property: JsonPropertyName("amount")] double Amount,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("paid_at")] string PaidAt,
    [property: JsonPropertyName("cashier_name")] string CashierName,
    [property: JsonPropertyName("primary_category_label")] string PrimaryCategoryLabel,
    [property: JsonPropertyName("description")] string Description)
{
    public string AmountFormatted => $"₱{Amount:N2}";
    public string Subtitle => $"{ReceiptNumber} · {PaymentMethod} · {PaidAt}";
}

public sealed record TuitionRequestsEnvelope(
    [property: JsonPropertyName("data")] TuitionRequestsPayloadDto? Data);

public sealed record TuitionRequestsPayloadDto(
    [property: JsonPropertyName("currency")] string Currency,
    [property: JsonPropertyName("summary")] TuitionRequestsSummaryDto? Summary,
    [property: JsonPropertyName("requests")] List<TuitionRequestItemDto>? Requests);

public sealed record TuitionRequestsSummaryDto(
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("open")] int Open,
    [property: JsonPropertyName("pending")] int Pending,
    [property: JsonPropertyName("in_review")] int InReview,
    [property: JsonPropertyName("resolved")] int Resolved,
    [property: JsonPropertyName("rejected")] int Rejected);

public sealed record TuitionRequestItemDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("concern_type")] string ConcernType,
    [property: JsonPropertyName("amount")] double? Amount,
    [property: JsonPropertyName("receipt_number")] string? ReceiptNumber,
    [property: JsonPropertyName("details")] string Details,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("submitted_at")] string SubmittedAt,
    [property: JsonPropertyName("balance_before")] double? BalanceBefore)
{
    public string AmountFormatted => Amount is not null ? $"₱{Amount.Value:N2}" : "—";
    public string Subtitle => $"{StudentId} · {ConcernType} · {SubmittedAt}";
}

public sealed record ClassItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("subject_code")] string SubjectCode,
    [property: JsonPropertyName("subject_title")] string SubjectTitle,
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("faculty_name")] string FacultyName,
    [property: JsonPropertyName("room_name")] string RoomName,
    [property: JsonPropertyName("schedule_summary")] string ScheduleSummary,
    [property: JsonPropertyName("enrolled_count")] int EnrolledCount,
    [property: JsonPropertyName("capacity")] int Capacity,
    [property: JsonPropertyName("faculty_id")] string? FacultyId = null,
    [property: JsonPropertyName("room_id")] string? RoomId = null,
    [property: JsonPropertyName("delivery_mode_raw")] string? DeliveryModeRaw = null,
    [property: JsonPropertyName("classification")] string? Classification = null,
    [property: JsonPropertyName("academic_year")] string? AcademicYear = null,
    [property: JsonPropertyName("grade_level")] string? GradeLevel = null,
    [property: JsonPropertyName("course_codes")] List<int>? CourseCodes = null,
    [property: JsonPropertyName("subject_id")] int? SubjectId = null,
    [property: JsonPropertyName("subject_ids")] List<int>? SubjectIds = null,
    [property: JsonPropertyName("shs_track_id")] int? ShsTrackId = null,
    [property: JsonPropertyName("shs_strand_id")] int? ShsStrandId = null,
    [property: JsonPropertyName("associated_courses")] string? AssociatedCourses = null)
{
    public double FillPercent => Capacity > 0 ? Math.Clamp((double)EnrolledCount / Capacity * 100.0, 0, 100) : 0;
    public string CapacityLabel => $"{EnrolledCount} / {Capacity}";
    public string Subtitle => $"{Section} · {FacultyName} · {RoomName}";
}

public sealed record ClassScheduleAuditEntryDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("event")] string Event,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("actor")] string Actor,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("created_at_display")] string? CreatedAtDisplay = null);

public sealed record ClassDetailEnvelope(
    [property: JsonPropertyName("data")] ClassDetailDto? Data);

public sealed record ClassDetailDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("subject_code")] string SubjectCode,
    [property: JsonPropertyName("subject_title")] string SubjectTitle,
    [property: JsonPropertyName("section")] string Section,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] int Semester = 1,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("faculty_name")] string? FacultyName = null,
    [property: JsonPropertyName("faculty_email")] string? FacultyEmail = null,
    [property: JsonPropertyName("room_name")] string? RoomName = null,
    [property: JsonPropertyName("building")] string? Building = null,
    [property: JsonPropertyName("enrolled_count")] int EnrolledCount = 0,
    [property: JsonPropertyName("capacity")] int Capacity = 40,
    [property: JsonPropertyName("fill_percent")] int FillPercent = 0,
    [property: JsonPropertyName("schedule_summary")] string? ScheduleSummary = null,
    [property: JsonPropertyName("schedules")] List<ClassScheduleSlotItemDto>? Schedules = null,
    [property: JsonPropertyName("roster")] List<ClassRosterStudentDto>? Roster = null,
    [property: JsonPropertyName("faculty_id")] string? FacultyId = null,
    [property: JsonPropertyName("room_id")] string? RoomId = null,
    [property: JsonPropertyName("delivery_mode_raw")] string? DeliveryModeRaw = null,
    [property: JsonPropertyName("classification")] string? Classification = null,
    [property: JsonPropertyName("academic_year")] string? AcademicYear = null,
    [property: JsonPropertyName("grade_level")] string? GradeLevel = null,
    [property: JsonPropertyName("course_codes")] List<int>? CourseCodes = null,
    [property: JsonPropertyName("subject_id")] int? SubjectId = null,
    [property: JsonPropertyName("subject_ids")] List<int>? SubjectIds = null,
    [property: JsonPropertyName("shs_track_id")] int? ShsTrackId = null,
    [property: JsonPropertyName("shs_strand_id")] int? ShsStrandId = null,
    [property: JsonPropertyName("associated_courses")] string? AssociatedCourses = null,
    [property: JsonPropertyName("schedule_audit_history")] List<ClassScheduleAuditEntryDto>? ScheduleAuditHistory = null);

public sealed record ClassScheduleSlotItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("day")] string Day,
    [property: JsonPropertyName("time_range")] string TimeRange,
    [property: JsonPropertyName("room_name")] string? RoomName = null,
    [property: JsonPropertyName("building")] string? Building = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("room_id")] string? RoomId = null,
    [property: JsonPropertyName("start_time_24")] string? StartTime24 = null,
    [property: JsonPropertyName("end_time_24")] string? EndTime24 = null,
    [property: JsonPropertyName("delivery_mode_raw")] string? DeliveryModeRaw = null,
    [property: JsonPropertyName("status")] string? Status = null);

public sealed record ClassRosterStudentDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("program")] string? Program = null,
    [property: JsonPropertyName("status")] string? Status = null);

public sealed record FacultyItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("faculty_id")] string FacultyId,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("department")] string Department,
    [property: JsonPropertyName("position")] string Position,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("classes_count")] int ClassesCount)
{
    public string Subtitle => $"{Position} · {Department}";
    public string LoadLabel => $"{ClassesCount} {(ClassesCount == 1 ? "class" : "classes")}";
}

public sealed record ManagedUserItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("role_label")] string RoleLabel,
    [property: JsonPropertyName("department")] string Department,
    [property: JsonPropertyName("is_online")] bool IsOnline,
    [property: JsonPropertyName("is_suspended")] bool IsSuspended,
    [property: JsonPropertyName("email_verified")] bool EmailVerified,
    [property: JsonPropertyName("two_factor_enabled")] bool TwoFactorEnabled,
    [property: JsonPropertyName("last_active_at")] string LastActiveAt,
    [property: JsonPropertyName("active_tokens")] int ActiveTokens,
    [property: JsonPropertyName("can_edit")] bool CanEdit)
{
    public string Subtitle => $"{RoleLabel} · {Email}";
    public string StatusText => IsSuspended ? "Suspended" : (IsOnline ? "Online" : "Active");
}

public sealed record ApproveTuitionRequestBody(
    [property: JsonPropertyName("note")] string? Note = null);

public sealed record RejectTuitionRequestBody(
    [property: JsonPropertyName("reason")] string Reason);

public sealed record VerifyStudentGateRequest(
    [property: JsonPropertyName("student_id")] string? StudentId = null,
    [property: JsonPropertyName("email")] string? Email = null);

public sealed record VerifyStudentGateEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] VerifyStudentGateData? Data);

public sealed record VerifyStudentGateData(
    [property: JsonPropertyName("exists")] bool Exists,
    [property: JsonPropertyName("student_id")] string? StudentId,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("full_name")] string? FullName,
    [property: JsonPropertyName("program")] string? Program,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("student_type")] string? StudentType,
    [property: JsonPropertyName("note")] string? Note);

public sealed record CashierUnpaidTuitionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("enrollment_id")] string? EnrollmentId,
    [property: JsonPropertyName("school_year")] string SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("term_label")] string TermLabel,
    [property: JsonPropertyName("total_amount")] double TotalAmount,
    [property: JsonPropertyName("paid")] double Paid,
    [property: JsonPropertyName("balance")] double Balance,
    [property: JsonPropertyName("is_current_term")] bool IsCurrentTerm);

public sealed record CashierFeeOptionDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label);

public sealed record CashierInventoryItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("price")] double Price,
    [property: JsonPropertyName("sku")] string? Sku = null,
    [property: JsonPropertyName("category")] string? Category = null,
    [property: JsonPropertyName("track_stock")] bool TrackStock = false,
    [property: JsonPropertyName("stock_quantity")] int StockQuantity = 0);

public sealed record StudentCashierContextDto(
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("student_number")] string StudentNumber,
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("program")] string Program,
    [property: JsonPropertyName("outstanding_balance")] double OutstandingBalance,
    [property: JsonPropertyName("current_term_balance")] double CurrentTermBalance,
    [property: JsonPropertyName("previous_terms_balance")] double PreviousTermsBalance,
    [property: JsonPropertyName("unpaid_tuitions")] List<CashierUnpaidTuitionDto>? UnpaidTuitions,
    [property: JsonPropertyName("fee_catalog")] List<CashierFeeOptionDto>? FeeCatalog,
    [property: JsonPropertyName("inventory_items")] List<CashierInventoryItemDto>? InventoryItems);

public sealed record StudentCashierContextEnvelope(
    [property: JsonPropertyName("data")] StudentCashierContextDto? Data);

public sealed record RecordPaymentItemRequest(
    [property: JsonPropertyName("type")] string Type, // "tuition" | "fee" | "item"
    [property: JsonPropertyName("tuition_id")] long? TuitionId = null,
    [property: JsonPropertyName("fee_key")] string? FeeKey = null,
    [property: JsonPropertyName("id")] long? Id = null,
    [property: JsonPropertyName("quantity")] int? Quantity = null,
    [property: JsonPropertyName("amount")] double? Amount = null);

public sealed record RecordedPaymentLineItemDto(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("amount")] double Amount);

public sealed record RecordPaymentRequest(
    [property: JsonPropertyName("student_query")] string StudentQuery,
    [property: JsonPropertyName("amount")] double Amount,
    [property: JsonPropertyName("payment_method")] string PaymentMethod,
    [property: JsonPropertyName("reference_number")] string? ReferenceNumber = null,
    [property: JsonPropertyName("remarks")] string? Remarks = null,
    [property: JsonPropertyName("items")] List<RecordPaymentItemRequest>? Items = null);

public sealed record RecordPaymentEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] RecordedPaymentDto? Data);

public sealed record RecordedPaymentDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("receipt_number")] string ReceiptNumber,
    [property: JsonPropertyName("student_name")] string StudentName,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("amount")] double Amount,
    [property: JsonPropertyName("payment_method")] string PaymentMethod,
    [property: JsonPropertyName("balance_after")] double BalanceAfter,
    [property: JsonPropertyName("line_items")] List<RecordedPaymentLineItemDto>? LineItems = null);

public sealed record NotificationItemDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("icon")] string? Icon,
    [property: JsonPropertyName("notificationType")] string? NotificationType,
    [property: JsonPropertyName("actionUrl")] string? ActionUrl,
    [property: JsonPropertyName("readAt")] string? ReadAt,
    [property: JsonPropertyName("createdAt")] string? CreatedAt);

public sealed record NotificationMetaDto(
    [property: JsonPropertyName("current_page")] int CurrentPage,
    [property: JsonPropertyName("last_page")] int LastPage,
    [property: JsonPropertyName("per_page")] int PerPage,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("unread_count")] int UnreadCount);

public sealed record NotificationRealtimeConfigDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("driver")] string? Driver,
    [property: JsonPropertyName("key")] string? Key,
    [property: JsonPropertyName("cluster")] string? Cluster,
    [property: JsonPropertyName("ws_host")] string? WsHost,
    [property: JsonPropertyName("ws_port")] int? WsPort,
    [property: JsonPropertyName("use_tls")] bool? UseTls,
    [property: JsonPropertyName("channel")] string? Channel,
    [property: JsonPropertyName("auth_endpoint")] string? AuthEndpoint)
{
    public bool IsUsable =>
        Enabled
        && !string.IsNullOrWhiteSpace(Key)
        && !string.IsNullOrWhiteSpace(WsHost)
        && !string.IsNullOrWhiteSpace(Channel);
}

public sealed record NotificationListEnvelope(
    [property: JsonPropertyName("data")] List<NotificationItemDto>? Data,
    [property: JsonPropertyName("meta")] NotificationMetaDto? Meta,
    [property: JsonPropertyName("realtime")] NotificationRealtimeConfigDto? Realtime = null);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(ListEnvelope<EnrollmentItemDto>))]
[JsonSerializable(typeof(ListEnvelope<StudentItemDto>))]
[JsonSerializable(typeof(ListEnvelope<PaymentItemDto>))]
[JsonSerializable(typeof(ListEnvelope<ClassItemDto>))]
[JsonSerializable(typeof(ClassDetailEnvelope))]
[JsonSerializable(typeof(ClassDetailDto))]
[JsonSerializable(typeof(ClassScheduleSlotItemDto))]
[JsonSerializable(typeof(ClassRosterStudentDto))]
[JsonSerializable(typeof(ClassScheduleAuditEntryDto))]
[JsonSerializable(typeof(ListEnvelope<FacultyItemDto>))]
[JsonSerializable(typeof(ListEnvelope<ManagedUserItemDto>))]
[JsonSerializable(typeof(List<StudentItemDto>))]
[JsonSerializable(typeof(List<PaymentItemDto>))]
[JsonSerializable(typeof(List<ClassItemDto>))]
[JsonSerializable(typeof(TuitionRequestsPayloadDto))]
[JsonSerializable(typeof(TuitionRequestsEnvelope))]
[JsonSerializable(typeof(ApproveTuitionRequestBody))]
[JsonSerializable(typeof(RejectTuitionRequestBody))]
[JsonSerializable(typeof(VerifyStudentGateRequest))]
[JsonSerializable(typeof(VerifyStudentGateEnvelope))]
[JsonSerializable(typeof(VerifyStudentGateData))]
[JsonSerializable(typeof(CashierUnpaidTuitionDto))]
[JsonSerializable(typeof(CashierFeeOptionDto))]
[JsonSerializable(typeof(CashierInventoryItemDto))]
[JsonSerializable(typeof(StudentCashierContextDto))]
[JsonSerializable(typeof(StudentCashierContextEnvelope))]
[JsonSerializable(typeof(RecordPaymentItemRequest))]
[JsonSerializable(typeof(RecordedPaymentLineItemDto))]
[JsonSerializable(typeof(RecordPaymentRequest))]
[JsonSerializable(typeof(RecordPaymentEnvelope))]
[JsonSerializable(typeof(RecordedPaymentDto))]
[JsonSerializable(typeof(NotificationItemDto))]
[JsonSerializable(typeof(NotificationMetaDto))]
[JsonSerializable(typeof(NotificationRealtimeConfigDto))]
[JsonSerializable(typeof(NotificationListEnvelope))]
public sealed partial class AdminWorkspaceJsonContext : JsonSerializerContext;
