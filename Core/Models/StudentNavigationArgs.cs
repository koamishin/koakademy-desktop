using KoAkademyDesktop.Services.Api;

namespace KoAkademyDesktop.Core.Models;

public sealed record StudentDetailNavArgs(
    string StudentId,
    List<string>? QueueIds = null,
    string? InitialTab = null);

public sealed record StudentFormNavArgs(
    string? StudentId = null,
    bool IsEdit = false);

public sealed record StudentDocumentsNavArgs(
    string StudentId);

public static class StudentPageFeedback
{
    public static ApiResult<string>? PendingResult { get; set; }
}
