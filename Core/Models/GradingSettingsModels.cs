using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

public sealed record GradingSettingsSchoolDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name);

public sealed record GradingSettingsSubjectDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("units")] int Units,
    [property: JsonPropertyName("year_level")] int YearLevel,
    [property: JsonPropertyName("semester")] int Semester);

public sealed record GradingSettingsCourseDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("subjects")] List<GradingSettingsSubjectDto> Subjects);

public sealed record AdminGradingSettingsResponseDto(
    [property: JsonPropertyName("grading_config")] GradingPolicyConfigDto GradingConfig,
    [property: JsonPropertyName("grade_release_settings")] StudentGradeReleaseSettingsDto GradeReleaseSettings,
    [property: JsonPropertyName("courses_with_subjects")] List<GradingSettingsCourseDto>? CoursesWithSubjects = null,
    [property: JsonPropertyName("active_school")] GradingSettingsSchoolDto? ActiveSchool = null,
    [property: JsonPropertyName("can_update")] bool CanUpdate = true);

public sealed record UpdateGradeReleaseSettingsRequest(
    [property: JsonPropertyName("require_clearance")] bool RequireClearance,
    [property: JsonPropertyName("require_publish")] bool RequirePublish,
    [property: JsonPropertyName("allow_partial_publish")] bool AllowPartialPublish,
    [property: JsonPropertyName("enforce_grade_holds")] bool EnforceGradeHolds);

public sealed record UpdateGradeReleaseSettingsResponseDto(
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("grade_release_settings")] StudentGradeReleaseSettingsDto? GradeReleaseSettings = null);

public sealed record UpdateGradingPolicyResponseDto(
    [property: JsonPropertyName("message")] string? Message = null,
    [property: JsonPropertyName("grading_config")] GradingPolicyConfigDto? GradingConfig = null);

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(AdminGradingSettingsResponseDto))]
[JsonSerializable(typeof(UpdateGradeReleaseSettingsRequest))]
[JsonSerializable(typeof(UpdateGradeReleaseSettingsResponseDto))]
[JsonSerializable(typeof(GradingPolicyConfigDto))]
[JsonSerializable(typeof(UpdateGradingPolicyResponseDto))]
internal partial class GradingSettingsJsonContext : JsonSerializerContext;
