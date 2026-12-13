namespace KoAkademyDesktop.Services.Documents;

public sealed record FetchedDocumentResult(
    bool IsSuccess,
    string Title,
    string FileName,
    string ContentType,
    byte[] Bytes,
    string? DocumentNumber = null,
    string? ErrorMessage = null);
