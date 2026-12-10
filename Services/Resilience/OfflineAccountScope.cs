using System.Security.Cryptography;
using System.Text;
using KoAkademyDesktop.Core.Context;

namespace KoAkademyDesktop.Services.Resilience;

public sealed record OfflineAccountScope(string ProfileId, string BaseUrl, int UserId, int? SchoolId)
{
    public string Key => Hash(FormattableString.Invariant($"{ProfileId}\n{BaseUrl}\n{UserId}\n{SchoolId}"));

    public static OfflineAccountScope? Capture(AppSessionContext session) =>
        session is { IsAuthenticated: true, IsDemoPreview: false, ActiveServer: { } server, User: { } user, Context: { } context }
            && !string.IsNullOrWhiteSpace(session.AccessToken)
            ? new OfflineAccountScope(server.Id, server.BaseUrl.TrimEnd('/'), user.Id, context.CurrentSchoolId)
            : null;

    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
