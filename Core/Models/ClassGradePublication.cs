using System.Globalization;

namespace KoAkademyDesktop.Core.Models;

internal static class ClassGradePublication
{
    internal static string StatusPath(int classId) =>
        $"/api/v1/admin/grade-releases/{classId.ToString(CultureInfo.InvariantCulture)}";

    // Only the exact response is authoritative. The old recent-classes summary could
    // omit this class or attribute another section's subject attempt to it.
    internal static ClassGradeReleaseStatusDto? Validate(int classId, ClassGradeReleaseStatusDto? status)
    {
        if (status is null ||
            !string.Equals(status.Id, classId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
            status.EnrolledCount is not int enrolled ||
            status.PublishedCount is not int published ||
            status.IsPublished is not bool isPublished ||
            status.RequiresPublish is null ||
            (status.RequiresPublish == true && (string.IsNullOrWhiteSpace(status.SchoolYear) || status.Semester is not (>= 1 and <= 3))) ||
            enrolled < 0 || published < 0 || published > enrolled ||
            isPublished != (enrolled > 0 && published == enrolled))
        {
            return null;
        }

        return status;
    }

    internal static string Label(ClassGradeReleaseStatusDto? status) => status switch
    {
        { RequiresPublish: false } => "Publication: not required by server policy",
        { RequiresPublish: true, EnrolledCount: 0 } => "Publication: no enrolled students",
        { RequiresPublish: true, IsPublished: true, EnrolledCount: int total } =>
            $"Publication: {total}/{total} students published",
        { RequiresPublish: true, PublishedCount: int published, EnrolledCount: int total } =>
            $"Publication: {published}/{total} students published",
        _ => "Publication status unavailable",
    };
}
