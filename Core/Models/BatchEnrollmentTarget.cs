namespace KoAkademyDesktop.Core.Models;

/// <summary>The cohort criteria and campus/term shown when the operator loads a batch preview.</summary>
internal sealed record BatchEnrollmentTarget(
    int? CampusId, int CourseId, int SourceYear, int TargetYear, string SchoolYear, int Semester)
{
    internal string PreviewPath =>
        FormattableString.Invariant($"/api/v1/admin/enrollments/batch/preview?course_id={CourseId}&source_year_level={SourceYear}&target_year_level={TargetYear}&target_semester={Semester}&school_year={Uri.EscapeDataString(SchoolYear)}");

    internal bool MatchesResponse(BatchPreviewDto preview) =>
        preview.Course?.Id == CourseId &&
        preview.Term is { } term &&
        term.Semester == Semester &&
        string.Equals(
            term.SchoolYear?.Replace(" ", "", StringComparison.Ordinal),
            SchoolYear.Replace(" ", "", StringComparison.Ordinal),
            StringComparison.Ordinal);

    internal BatchEnrollmentExecuteRequest BuildRequest(
        List<int> studentIds,
        List<int> subjectIds,
        string? blockSection,
        bool autoAssignClasses,
        bool promoteStudentYearLevel) =>
        new(CourseId, TargetYear, Semester, studentIds, subjectIds, blockSection,
            autoAssignClasses, promoteStudentYearLevel, SchoolYear);
}
