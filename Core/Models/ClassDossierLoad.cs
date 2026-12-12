using System.Globalization;

namespace KoAkademyDesktop.Core.Models;

/// <summary>Tracks the only dossier request allowed to change the current page.</summary>
internal sealed class ClassDossierLoad
{
    private Request? _pending;

    public bool IsPending => _pending is not null;

    public Request Begin(int classId)
    {
        var request = new Request(classId);
        _pending = request;
        return request;
    }

    public bool IsCurrent(Request request) => ReferenceEquals(_pending, request);

    public bool Finish(Request request)
    {
        if (!IsCurrent(request)) return false;
        _pending = null;
        return true;
    }

    public void Invalidate() => _pending = null;

    public static GradeBatchTarget CaptureGradeBatch(int classId, IEnumerable<int> selectedEnrollments) =>
        new(classId, selectedEnrollments.ToArray());

    internal sealed record GradeBatchTarget(int ClassId, IReadOnlyList<int> EnrollmentIds);

    internal sealed record Request(int ClassId)
    {
        public bool MatchesClassId(string? responseId) =>
            int.TryParse(responseId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id == ClassId;
    }
}
