using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

public sealed record DeltaSyncEnvelope(
    [property: JsonPropertyName("data")] DeltaSyncDataDto? Data,
    [property: JsonPropertyName("meta")] DeltaSyncMetaDto? Meta);

public sealed record DeltaSyncDataDto(
    [property: JsonPropertyName("students")] DeltaSyncStudentsSliceDto? Students = null,
    [property: JsonPropertyName("enrollments")] DeltaSyncEnrollmentsSliceDto? Enrollments = null,
    [property: JsonPropertyName("classes")] DeltaSyncClassesSliceDto? Classes = null,
    [property: JsonPropertyName("faculty")] DeltaSyncFacultySliceDto? Faculty = null,
    [property: JsonPropertyName("courses")] DeltaSyncCoursesSliceDto? Courses = null);

public sealed record DeltaSyncMetaDto(
    [property: JsonPropertyName("mode")] string? Mode,
    [property: JsonPropertyName("school_id")] int? SchoolId,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int? Semester,
    [property: JsonPropertyName("since")] string? Since,
    [property: JsonPropertyName("next_cursor")] string? NextCursor,
    [property: JsonPropertyName("has_more")] bool HasMore,
    [property: JsonPropertyName("counts")] DeltaSyncCountsDto? Counts);

public sealed record DeltaSyncCountsDto(
    [property: JsonPropertyName("upserts")] int Upserts,
    [property: JsonPropertyName("deleted")] int Deleted);

public sealed record DeltaSyncStudentsSliceDto(
    [property: JsonPropertyName("upserts")] List<DeltaStudentDto>? Upserts,
    [property: JsonPropertyName("deleted_ids")] List<string>? DeletedIds,
    [property: JsonPropertyName("has_more")] bool HasMore);

public sealed record DeltaSyncEnrollmentsSliceDto(
    [property: JsonPropertyName("upserts")] List<DeltaEnrollmentDto>? Upserts,
    [property: JsonPropertyName("deleted_ids")] List<string>? DeletedIds,
    [property: JsonPropertyName("has_more")] bool HasMore);

public sealed record DeltaSyncClassesSliceDto(
    [property: JsonPropertyName("upserts")] List<DeltaClassDto>? Upserts,
    [property: JsonPropertyName("deleted_ids")] List<string>? DeletedIds,
    [property: JsonPropertyName("has_more")] bool HasMore);

public sealed record DeltaSyncFacultySliceDto(
    [property: JsonPropertyName("upserts")] List<DeltaFacultyDto>? Upserts,
    [property: JsonPropertyName("deleted_ids")] List<string>? DeletedIds,
    [property: JsonPropertyName("has_more")] bool HasMore);

public sealed record DeltaSyncCoursesSliceDto(
    [property: JsonPropertyName("upserts")] List<DeltaCourseDto>? Upserts,
    [property: JsonPropertyName("deleted_ids")] List<string>? DeletedIds,
    [property: JsonPropertyName("has_more")] bool HasMore);

public sealed record DeltaStudentDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_id")] string? StudentId,
    [property: JsonPropertyName("full_name")] string? FullName,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("lrn")] string? Lrn,
    [property: JsonPropertyName("program")] string? Program,
    [property: JsonPropertyName("program_title")] string? ProgramTitle,
    [property: JsonPropertyName("year_level")] string? YearLevel,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt);

public sealed record DeltaEnrollmentDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("student_record_id")] string? StudentRecordId,
    [property: JsonPropertyName("student_id")] string? StudentId,
    [property: JsonPropertyName("student_name")] string? StudentName,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("program")] string? Program,
    [property: JsonPropertyName("year_level")] int YearLevel,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("overall_tuition")] double OverallTuition,
    [property: JsonPropertyName("total_paid")] double TotalPaid,
    [property: JsonPropertyName("balance")] double Balance,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt);

public sealed record DeltaClassDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("subject_code")] string? SubjectCode,
    [property: JsonPropertyName("subject_title")] string? SubjectTitle,
    [property: JsonPropertyName("section")] string? Section,
    [property: JsonPropertyName("school_year")] string? SchoolYear,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("faculty_name")] string? FacultyName,
    [property: JsonPropertyName("room_name")] string? RoomName,
    [property: JsonPropertyName("enrolled_count")] int EnrolledCount,
    [property: JsonPropertyName("capacity")] int Capacity,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt);

public sealed record DeltaFacultyDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("faculty_id")] string? FacultyId,
    [property: JsonPropertyName("full_name")] string? FullName,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("department")] string? Department,
    [property: JsonPropertyName("position")] string? Position,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt);

public sealed record DeltaCourseDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("department")] string? Department,
    [property: JsonPropertyName("updated_at")] string? UpdatedAt);

public sealed record MirrorRecordRow(
    string Kind,
    string Id,
    string PrimaryCode,
    string Title,
    string Subtitle,
    string Keywords,
    string NavigationHint,
    string Status,
    double Balance,
    DateTimeOffset UpdatedAtUtc);

public sealed record MirrorStatsSnapshot(
    int TotalRecords,
    int StudentsCount,
    int EnrollmentsCount,
    int ClassesCount,
    int FacultyCount,
    int CoursesCount,
    string? Cursor,
    DateTimeOffset? LastSyncedAtUtc);

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DeltaSyncEnvelope))]
public sealed partial class DeltaSyncJsonContext : JsonSerializerContext;
