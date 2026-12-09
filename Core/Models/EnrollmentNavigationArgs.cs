using KoAkademyDesktop.Services.Api;

namespace KoAkademyDesktop.Core.Models;

public sealed record EnrollmentDetailNavArgs(
    string EnrollmentId,
    List<string> QueueIds,
    string? InitialTab = null);

public sealed record EnrollmentCreateNavArgs(
    string? PreselectStudentId = null,
    string? FromEnrollmentId = null,
    EnrollmentOptionsDto? Options = null);

public sealed record EnrollmentEditNavArgs(
    string EnrollmentId,
    List<string>? QueueIds = null,
    EnrollmentDetailDto? InitialDetail = null);

public static class EnrollmentPageFeedback
{
    public static ApiResult<string>? PendingResult { get; set; }
}
