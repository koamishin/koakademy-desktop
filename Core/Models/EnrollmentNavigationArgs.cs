using KoAkademyDesktop.Services.Api;

namespace KoAkademyDesktop.Core.Models;

public sealed record EnrollmentDetailNavArgs(
    string EnrollmentId,
    List<string> QueueIds,
    string? InitialTab = null);

public static class EnrollmentPageFeedback
{
    public static ApiResult<string>? PendingResult { get; set; }
}
