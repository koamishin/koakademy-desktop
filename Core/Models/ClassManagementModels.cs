using System.Text.Json;
using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

// ───────────────────────────────────────────────────────────────────────────
// Navigation Arguments & Cross-Page Banner Feedback
// ───────────────────────────────────────────────────────────────────────────

public sealed record ClassDetailNavArgs(
    string ClassId,
    string? SubjectCode = null,
    string? Section = null,
    string? InitialTab = null);

public static class ClassPageFeedback
{
    public static string? PendingMessage { get; set; }
}

// ───────────────────────────────────────────────────────────────────────────
// Room & Schedule API DTOs (/api/v1/admin/records/room-schedules & /schedules)
// ───────────────────────────────────────────────────────────────────────────

public sealed record RoomSchedulesEnvelope(
    [property: JsonPropertyName("data")] RoomSchedulesPayloadDto? Data);

public sealed record RoomSchedulesPayloadDto(
    [property: JsonPropertyName("rooms")] List<ClassRoomDto>? Rooms,
    [property: JsonPropertyName("schedules")] List<CampusScheduleSlotDto>? Schedules,
    [property: JsonPropertyName("term_scope")] string? TermScope = null);

public sealed record SchedulesListEnvelope(
    [property: JsonPropertyName("data")] List<CampusScheduleSlotDto>? Data);

public sealed record ClassRoomDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("building")] string? Building = null,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("capacity")] int Capacity = 0,
    [property: JsonPropertyName("is_active")] bool IsActive = true,
    [property: JsonPropertyName("slots_count")] int SlotsCount = 0)
{
    public string DisplayLabel => Capacity > 0
        ? $"{Name} ({Capacity} cap)"
        : Name;
}

public sealed record CampusScheduleSlotDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("class_id")] string ClassId,
    [property: JsonPropertyName("room_id")] string? RoomId = null,
    [property: JsonPropertyName("faculty_id")] string? FacultyId = null,
    [property: JsonPropertyName("day")] string Day = "TBA",
    [property: JsonPropertyName("day_short")] string? DayShort = null,
    [property: JsonPropertyName("start_time")] string? StartTime = null,
    [property: JsonPropertyName("end_time")] string? EndTime = null,
    [property: JsonPropertyName("start_time_24")] string? StartTime24 = null,
    [property: JsonPropertyName("end_time_24")] string? EndTime24 = null,
    [property: JsonPropertyName("time_range")] string? TimeRange = null,
    [property: JsonPropertyName("subject_code")] string? SubjectCode = null,
    [property: JsonPropertyName("subject_title")] string? SubjectTitle = null,
    [property: JsonPropertyName("section")] string? Section = null,
    [property: JsonPropertyName("faculty_name")] string? FacultyName = null,
    [property: JsonPropertyName("room_name")] string? RoomName = null,
    [property: JsonPropertyName("building")] string? Building = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("delivery_mode_raw")] string? DeliveryModeRaw = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("enrolled_count")] int EnrolledCount = 0,
    [property: JsonPropertyName("capacity")] int Capacity = 0)
{
    [JsonIgnore]
    public bool IsOnline
    {
        get
        {
            var raw = (DeliveryModeRaw ?? DeliveryMode ?? string.Empty).Trim().ToLowerInvariant();
            return raw.Contains("online", StringComparison.Ordinal);
        }
    }

    [JsonIgnore]
    public bool IsActiveSlot
    {
        get
        {
            var s = (Status ?? string.Empty).Trim().ToLowerInvariant();
            return s is not ("cancelled" or "draft");
        }
    }
}

public sealed record StoreClassScheduleRequest(
    [property: JsonPropertyName("class_id")] int ClassId,
    [property: JsonPropertyName("day_of_week")] string DayOfWeek,
    [property: JsonPropertyName("start_time")] string StartTime,
    [property: JsonPropertyName("end_time")] string EndTime,
    [property: JsonPropertyName("room_id")] int? RoomId = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = "face_to_face",
    [property: JsonPropertyName("status")] string? Status = "published",
    [property: JsonPropertyName("force")] bool Force = false);

public sealed record UpdateClassScheduleRequest(
    [property: JsonPropertyName("day_of_week")] string DayOfWeek,
    [property: JsonPropertyName("start_time")] string StartTime,
    [property: JsonPropertyName("end_time")] string EndTime,
    [property: JsonPropertyName("room_id")] int? RoomId = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = "face_to_face",
    [property: JsonPropertyName("status")] string? Status = "published",
    [property: JsonPropertyName("force")] bool Force = false);

public sealed record SingleScheduleEnvelope(
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("data")] CampusScheduleSlotDto? Data = null);

// ───────────────────────────────────────────────────────────────────────────
// Class Enrollment & Grade API DTOs (/api/class-enrollments/*)
// ───────────────────────────────────────────────────────────────────────────

public sealed record ClassEnrollmentResourceStudentDto(
    [property: JsonPropertyName("id")] JsonElement? Id = null,
    [property: JsonPropertyName("student_id")] JsonElement? StudentId = null,
    [property: JsonPropertyName("full_name")] string? FullName = null,
    [property: JsonPropertyName("first_name")] string? FirstName = null,
    [property: JsonPropertyName("last_name")] string? LastName = null,
    [property: JsonPropertyName("email")] string? Email = null)
{
    [JsonIgnore]
    public string IdString => JsonElementToString(Id);

    [JsonIgnore]
    public string StudentNumberString => JsonElementToString(StudentId);

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(FullName)) return FullName.Trim();
            var joined = $"{FirstName} {LastName}".Trim();
            return string.IsNullOrWhiteSpace(joined) ? "Unknown Student" : joined;
        }
    }

    internal static string JsonElementToString(JsonElement? el)
    {
        if (el is null) return string.Empty;
        return el.Value.ValueKind switch
        {
            JsonValueKind.String => el.Value.GetString() ?? string.Empty,
            JsonValueKind.Number => el.Value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty,
        };
    }
}

public sealed record ClassEnrollmentResourceClassDto(
    [property: JsonPropertyName("id")] JsonElement? Id = null,
    [property: JsonPropertyName("section")] string? Section = null,
    [property: JsonPropertyName("subject_code")] string? SubjectCode = null,
    [property: JsonPropertyName("subject_title")] string? SubjectTitle = null,
    [property: JsonPropertyName("faculty")] string? Faculty = null);

public sealed record ClassEnrollmentResourceDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("class_id")] int ClassId,
    [property: JsonPropertyName("student_id")] int StudentId,
    [property: JsonPropertyName("status")] JsonElement? Status = null,
    [property: JsonPropertyName("remarks")] string? Remarks = null,
    [property: JsonPropertyName("prelim_grade")] double? PrelimGrade = null,
    [property: JsonPropertyName("midterm_grade")] double? MidtermGrade = null,
    [property: JsonPropertyName("finals_grade")] double? FinalsGrade = null,
    [property: JsonPropertyName("total_average")] double? TotalAverage = null,
    [property: JsonPropertyName("is_grades_finalized")] bool? IsGradesFinalized = null,
    [property: JsonPropertyName("is_grades_verified")] bool? IsGradesVerified = null,
    [property: JsonPropertyName("verified_at")] string? VerifiedAt = null,
    [property: JsonPropertyName("verification_notes")] string? VerificationNotes = null,
    [property: JsonPropertyName("grade_symbol")] string? GradeSymbol = null,
    [property: JsonPropertyName("grade_outcome")] string? GradeOutcome = null,
    [property: JsonPropertyName("grade_quality_points")] double? GradeQualityPoints = null,
    [property: JsonPropertyName("is_passing")] bool? IsPassing = null,
    [property: JsonPropertyName("deleted_at")] string? DeletedAt = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("student")] ClassEnrollmentResourceStudentDto? Student = null,
    [property: JsonPropertyName("class")] ClassEnrollmentResourceClassDto? Class = null)
{
    [JsonIgnore]
    public string NormalizedStatus
    {
        get
        {
            if (Status is null) return "enrolled";
            return Status.Value.ValueKind switch
            {
                JsonValueKind.True => "enrolled",
                JsonValueKind.False => "dropped",
                JsonValueKind.Number => Status.Value.GetInt32() == 0 ? "dropped" : "enrolled",
                JsonValueKind.String => string.IsNullOrWhiteSpace(Status.Value.GetString())
                    ? "enrolled"
                    : Status.Value.GetString()!.Trim().ToLowerInvariant(),
                _ => "enrolled",
            };
        }
    }

    [JsonIgnore]
    public bool IsActive =>
        string.IsNullOrWhiteSpace(DeletedAt)
        && NormalizedStatus is not ("dropped" or "withdrawn");

    [JsonIgnore]
    public bool HasAnyGrade =>
        PrelimGrade.HasValue || MidtermGrade.HasValue || FinalsGrade.HasValue || TotalAverage.HasValue || !string.IsNullOrWhiteSpace(GradeSymbol);

    [JsonIgnore]
    public string StudentName => Student?.DisplayName ?? $"Student #{StudentId}";

    [JsonIgnore]
    public string StudentNumber => string.IsNullOrWhiteSpace(Student?.StudentNumberString)
        ? StudentId.ToString()
        : Student.StudentNumberString;
}

public sealed record ClassEnrollmentCollectionEnvelope(
    [property: JsonPropertyName("data")] List<ClassEnrollmentResourceDto>? Data,
    [property: JsonPropertyName("meta")] PaginationMetaDto? Meta = null);

public sealed record SingleClassEnrollmentEnvelope(
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("data")] ClassEnrollmentResourceDto? Data = null);

public sealed record CreateClassEnrollmentRequest(
    [property: JsonPropertyName("class_id")] int ClassId,
    [property: JsonPropertyName("student_id")] int StudentId,
    [property: JsonPropertyName("status")] string Status = "enrolled",
    [property: JsonPropertyName("remarks")] string? Remarks = null);

public sealed record UpdateClassEnrollmentRequest(
    [property: JsonPropertyName("class_id")] int? ClassId = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("remarks")] string? Remarks = null);

public sealed record UpdateClassEnrollmentGradesRequest(
    [property: JsonPropertyName("prelim_grade")] double? PrelimGrade = null,
    [property: JsonPropertyName("midterm_grade")] double? MidtermGrade = null,
    [property: JsonPropertyName("finals_grade")] double? FinalsGrade = null);

public sealed record BulkGradeRowRequest(
    [property: JsonPropertyName("enrollment_id")] int EnrollmentId,
    [property: JsonPropertyName("prelim_grade")] double? PrelimGrade = null,
    [property: JsonPropertyName("midterm_grade")] double? MidtermGrade = null,
    [property: JsonPropertyName("finals_grade")] double? FinalsGrade = null);

public sealed record BulkUpdateGradesRequest(
    [property: JsonPropertyName("grades")] List<BulkGradeRowRequest> Grades);

public sealed record VerifyClassGradesRequest(
    [property: JsonPropertyName("verification_notes")] string? VerificationNotes = null);

public sealed record PublishClassGradesRequest(
    [property: JsonPropertyName("force")] bool Force = true,
    [property: JsonPropertyName("correction_reason")] string? CorrectionReason = null);

public sealed record ClassGradeStatisticsEnvelope(
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("data")] ClassGradeStatisticsDto? Data = null);

public sealed record ClassGradeStatisticsDto(
    [property: JsonPropertyName("class_id")] int ClassId,
    [property: JsonPropertyName("class_section")] string? ClassSection = null,
    [property: JsonPropertyName("total_students")] int TotalStudents = 0,
    [property: JsonPropertyName("highest_grade")] double? HighestGrade = null,
    [property: JsonPropertyName("lowest_grade")] double? LowestGrade = null,
    [property: JsonPropertyName("average_grade")] double? AverageGrade = null,
    [property: JsonPropertyName("median_grade")] double? MedianGrade = null,
    [property: JsonPropertyName("passing_rate")] double? PassingRate = null,
    [property: JsonPropertyName("grade_distribution")] Dictionary<string, int>? GradeDistribution = null);

public sealed record ClassGradeReleaseStatusDto(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int? Semester,
    [property: JsonPropertyName("enrolled_count")] int? EnrolledCount,
    [property: JsonPropertyName("linked_subject_count")] int? LinkedSubjectCount,
    [property: JsonPropertyName("graded_count")] int? GradedCount,
    [property: JsonPropertyName("finalized_count")] int? FinalizedCount,
    [property: JsonPropertyName("verified_count")] int? VerifiedCount,
    [property: JsonPropertyName("published_count")] int? PublishedCount,
    [property: JsonPropertyName("is_published")] bool? IsPublished,
    [property: JsonPropertyName("requires_publish")] bool? RequiresPublish);

public sealed record ClassGradeReleaseStatusEnvelope(
    [property: JsonPropertyName("data")] ClassGradeReleaseStatusDto? Data);

// ───────────────────────────────────────────────────────────────────────────
// Class Posts API DTOs (/api/class-posts/*)
// ───────────────────────────────────────────────────────────────────────────

public sealed record ClassPostItemDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("class_id")] int ClassId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("content")] string? Content = null,
    [property: JsonPropertyName("type")] string? Type = null,
    [property: JsonPropertyName("type_name")] string? TypeName = null,
    [property: JsonPropertyName("created_at")] string? CreatedAt = null,
    [property: JsonPropertyName("created_at_formatted")] string? CreatedAtFormatted = null);

public sealed record ClassPostCollectionEnvelope(
    [property: JsonPropertyName("data")] List<ClassPostItemDto>? Data);

public sealed record SingleClassPostEnvelope(
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("data")] ClassPostItemDto? Data = null);

public sealed record CreateClassPostRequest(
    [property: JsonPropertyName("class_id")] int ClassId,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("type")] string Type);

public sealed record ToggleFacultyStatusRequest(
    [property: JsonPropertyName("status")] string Status);

public sealed record ClassFormCourseDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string? Title = null,
    [property: JsonPropertyName("curriculum_year")] string? CurriculumYear = null,
    [property: JsonPropertyName("label")] string? Label = null)
{
    [JsonIgnore]
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Label)
        ? Label!
        : (!string.IsNullOrWhiteSpace(CurriculumYear) ? $"{Code} ({CurriculumYear})" : Code);
}

public sealed record ClassFormSubjectDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("course_id")] int CourseId,
    [property: JsonPropertyName("course_code")] string? CourseCode = null,
    [property: JsonPropertyName("academic_year")] int? AcademicYear = null,
    [property: JsonPropertyName("semester")] string? Semester = null,
    [property: JsonPropertyName("units")] int? Units = null,
    [property: JsonPropertyName("label")] string? Label = null)
{
    [JsonIgnore]
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Label)
        ? Label!
        : (string.IsNullOrWhiteSpace(CourseCode) ? $"{Code} - {Title}" : $"{Code} - {Title} ({CourseCode})");
}

public sealed record ClassFormShsTrackDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name);

public sealed record ClassFormShsStrandDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("track_id")] int TrackId,
    [property: JsonPropertyName("name")] string Name);

public sealed record ClassFormShsSubjectDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("strand_id")] int StrandId,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("grade_year")] string? GradeYear = null,
    [property: JsonPropertyName("label")] string? Label = null)
{
    [JsonIgnore]
    public string DisplayLabel => !string.IsNullOrWhiteSpace(Label)
        ? Label!
        : $"{Code} - {Title}";
}

public sealed record ClassFormOptionsDto(
    [property: JsonPropertyName("courses")] List<ClassFormCourseDto>? Courses = null,
    [property: JsonPropertyName("subjects")] List<ClassFormSubjectDto>? Subjects = null,
    [property: JsonPropertyName("shs_tracks")] List<ClassFormShsTrackDto>? ShsTracks = null,
    [property: JsonPropertyName("shs_strands")] List<ClassFormShsStrandDto>? ShsStrands = null,
    [property: JsonPropertyName("shs_subjects")] List<ClassFormShsSubjectDto>? ShsSubjects = null)
{
    public static ClassFormOptionsDto Empty { get; } = new([], [], [], [], []);
}

public sealed record ClassFormOptionsEnvelope(
    [property: JsonPropertyName("data")] ClassFormOptionsDto? Data);

public sealed record UpdateClassDetailsRequest(
    [property: JsonPropertyName("subject_code")] string? SubjectCode = null,
    [property: JsonPropertyName("section")] string? Section = null,
    [property: JsonPropertyName("faculty_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    string? FacultyId = null,
    [property: JsonPropertyName("room_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    int? RoomId = null,
    [property: JsonPropertyName("delivery_mode")] string? DeliveryMode = null,
    [property: JsonPropertyName("maximum_slots")] int? MaximumSlots = null,
    [property: JsonPropertyName("classification")] string? Classification = null,
    [property: JsonPropertyName("academic_year")] string? AcademicYear = null,
    [property: JsonPropertyName("grade_level")] string? GradeLevel = null,
    [property: JsonPropertyName("school_year")] string? SchoolYear = null,
    [property: JsonPropertyName("semester")] string? Semester = null,
    [property: JsonPropertyName("course_codes")] List<int>? CourseCodes = null,
    [property: JsonPropertyName("subject_id")] int? SubjectId = null,
    [property: JsonPropertyName("subject_ids")] List<int>? SubjectIds = null,
    [property: JsonPropertyName("shs_track_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    int? ShsTrackId = null,
    [property: JsonPropertyName("shs_strand_id")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    int? ShsStrandId = null);

// ───────────────────────────────────────────────────────────────────────────
// Enriched Workspace View Models (Parity with KoAkademy classes/index + show)
// ───────────────────────────────────────────────────────────────────────────

public sealed record ClassScheduleChip(
    string Key,
    string DaysLabel,
    string TimeLabel,
    string? RoomLabel,
    bool IsOnline,
    bool HasConflict,
    bool IsOvercrowded);

public sealed record EnrichedClassRow(
    ClassItemDto Base,
    string RecordTitle,
    string Classification,         // "college" | "shs"
    string DeliveryMode,           // "Face to Face" | "Online" | "Hybrid"
    bool IsOnline,
    bool NeedsFaculty,
    bool NeedsSchedule,
    bool IsOverCapacity,
    bool IsFull,
    bool HasRoomConflict,
    bool HasFacultyConflict,
    bool IsRoomOvercrowded,
    int? PrimaryRoomId,
    int? PrimaryRoomCapacity,
    string? PrimaryBuilding,
    double ScheduledHours,
    string? ConflictSummary,
    int WaitlistCount,
    List<CampusScheduleSlotDto> Schedules,
    List<ClassScheduleChip> ScheduleChips)
{
    public string Id => Base.Id;
    public int NumericId => int.TryParse(Base.Id, out var id) ? id : 0;
    public string SubjectCode => Base.SubjectCode;
    public string SubjectTitle => Base.SubjectTitle;
    public string Section => Base.Section;
    public string FacultyName => Base.FacultyName;
    public string RoomName => Base.RoomName;
    public int EnrolledCount => Base.EnrolledCount;
    public int Capacity => Base.Capacity;
    public double FillPercent => Base.FillPercent;
    public string CapacityLabel => Base.CapacityLabel;
    public bool HasAnyConflict => HasRoomConflict || HasFacultyConflict || IsRoomOvercrowded;
}

public sealed record ClassesWorkspaceSnapshot(
    List<EnrichedClassRow> Classes,
    List<ClassRoomDto> Rooms,
    List<CampusScheduleSlotDto> CampusSchedules,
    List<FacultyItemDto> Faculty,
    int TotalClasses,
    int CollegeCount,
    int ShsCount,
    int TotalEnrolled,
    int TotalCapacity,
    int NeedsFacultyCount,
    int NoScheduleCount,
    int OverCapacityCount,
    int ConflictCount,
    int WaitlistedTotal,
    ClassFormOptionsDto? FormOptions = null);

public sealed record ClassComparisonResult(
    EnrichedClassRow ClassA,
    EnrichedClassRow ClassB,
    List<ClassEnrollmentResourceDto> InBoth,
    List<ClassEnrollmentResourceDto> OnlyInA,
    List<ClassEnrollmentResourceDto> OnlyInB,
    List<ClassEnrollmentResourceDto> AllA,
    List<ClassEnrollmentResourceDto> AllB);

public sealed record ClassDossierBundle(
    ClassDetailDto Detail,
    List<ClassEnrollmentResourceDto> Enrollments,
    List<CampusScheduleSlotDto> Schedules,
    List<ClassPostItemDto> Posts,
    ClassGradeStatisticsDto? GradeStats,
    ClassGradeReleaseStatusDto? ReleaseStatus,
    List<EnrichedClassRow> SiblingSections,
    List<ClassRoomDto> AvailableRooms,
    List<CampusScheduleSlotDto> AllCampusSchedules,
    bool HasConflict,
    string? ConflictSummary,
    double ScheduledHours,
    List<FacultyItemDto>? AvailableFaculty = null,
    ClassFormOptionsDto? FormOptions = null);

// ───────────────────────────────────────────────────────────────────────────
// Source-Generated JSON Context (Required for PublishTrimmed=True)
// ───────────────────────────────────────────────────────────────────────────

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowReadingFromString)]
[JsonSerializable(typeof(RoomSchedulesEnvelope))]
[JsonSerializable(typeof(RoomSchedulesPayloadDto))]
[JsonSerializable(typeof(SchedulesListEnvelope))]
[JsonSerializable(typeof(ClassRoomDto))]
[JsonSerializable(typeof(CampusScheduleSlotDto))]
[JsonSerializable(typeof(StoreClassScheduleRequest))]
[JsonSerializable(typeof(UpdateClassScheduleRequest))]
[JsonSerializable(typeof(SingleScheduleEnvelope))]
[JsonSerializable(typeof(ClassEnrollmentCollectionEnvelope))]
[JsonSerializable(typeof(SingleClassEnrollmentEnvelope))]
[JsonSerializable(typeof(ClassEnrollmentResourceDto))]
[JsonSerializable(typeof(ClassEnrollmentResourceStudentDto))]
[JsonSerializable(typeof(ClassEnrollmentResourceClassDto))]
[JsonSerializable(typeof(CreateClassEnrollmentRequest))]
[JsonSerializable(typeof(UpdateClassEnrollmentRequest))]
[JsonSerializable(typeof(UpdateClassEnrollmentGradesRequest))]
[JsonSerializable(typeof(BulkGradeRowRequest))]
[JsonSerializable(typeof(BulkUpdateGradesRequest))]
[JsonSerializable(typeof(VerifyClassGradesRequest))]
[JsonSerializable(typeof(PublishClassGradesRequest))]
[JsonSerializable(typeof(ClassGradeStatisticsEnvelope))]
[JsonSerializable(typeof(ClassGradeStatisticsDto))]
[JsonSerializable(typeof(ClassGradeReleaseStatusEnvelope))]
[JsonSerializable(typeof(ClassPostCollectionEnvelope))]
[JsonSerializable(typeof(SingleClassPostEnvelope))]
[JsonSerializable(typeof(ClassPostItemDto))]
[JsonSerializable(typeof(CreateClassPostRequest))]
[JsonSerializable(typeof(ToggleFacultyStatusRequest))]
[JsonSerializable(typeof(ClassFormOptionsEnvelope))]
[JsonSerializable(typeof(ClassFormOptionsDto))]
[JsonSerializable(typeof(ClassFormCourseDto))]
[JsonSerializable(typeof(ClassFormSubjectDto))]
[JsonSerializable(typeof(ClassFormShsTrackDto))]
[JsonSerializable(typeof(ClassFormShsStrandDto))]
[JsonSerializable(typeof(ClassFormShsSubjectDto))]
[JsonSerializable(typeof(UpdateClassDetailsRequest))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(List<ClassRoomDto>))]
[JsonSerializable(typeof(List<CampusScheduleSlotDto>))]
[JsonSerializable(typeof(List<ClassEnrollmentResourceDto>))]
[JsonSerializable(typeof(List<ClassPostItemDto>))]
public sealed partial class ClassManagementJsonContext : JsonSerializerContext;
