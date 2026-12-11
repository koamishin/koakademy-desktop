namespace KoAkademyDesktop.Services.Documents;

internal static class DocumentRequestUri
{
    internal static Uri? Resolve(string baseUrl, string documentPath)
    {
        if (!Uri.TryCreate($"{baseUrl.TrimEnd('/')}/", UriKind.Absolute, out var server)
            || (server.Scheme != Uri.UriSchemeHttps && server.Scheme != Uri.UriSchemeHttp)
            || string.IsNullOrWhiteSpace(documentPath))
        {
            return null;
        }

        var path = documentPath.Trim();
        if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\'))
        {
            return null;
        }

        if (!Uri.TryCreate(server, path.TrimStart('/'), out var document)
            || Uri.Compare(server, document, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) != 0
            || document.UserInfo.Length != 0)
        {
            return null;
        }

        return document;
    }
}
