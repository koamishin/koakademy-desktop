namespace KoAkademyDesktop.Core.Models;

public enum AssessmentPdfLayout
{
    Standard,
    Institutional,
}

public enum AssessmentPdfPaper
{
    A4,
    Letter,
    LongBond,
}

public sealed record AssessmentPdfSettings
{
    public AssessmentPdfLayout Layout { get; init; }
    public AssessmentPdfPaper Paper { get; init; }
    public string? InstitutionName { get; init; }
    public bool ShowLogo { get; init; } = true;
    public bool ShowSignatures { get; init; } = true;
}
