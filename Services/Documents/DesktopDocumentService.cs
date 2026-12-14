using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;

namespace KoAkademyDesktop.Services.Documents;

public sealed partial class DesktopDocumentService
{
    private readonly HttpClient _http;
    private readonly AppSessionContext _session;
    private readonly ServerProfileService _profiles;

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    public DesktopDocumentService(HttpClient http, AppSessionContext session, ServerProfileService profiles)
    {
        _http = http;
        _http.Timeout = TimeSpan.FromSeconds(45);
        _session = session;
        _profiles = profiles;
    }

    private bool IsOfflinePreview =>
        _session.IsDemoPreview
        || _session.ActiveServer is null
        || string.IsNullOrWhiteSpace(_session.AccessToken);

    private string BaseUrl => _session.ActiveServer!.BaseUrl.TrimEnd('/');

    internal bool CanRenderAssessment(EnrollmentDetailDto detail) =>
        !detail.IsTrashed && (_session.CanAccessDomain("academics") || _session.CanAccessDomain("finance"));

    internal string AssessmentSettingsScope =>
        FormattableString.Invariant($"{_session.ActiveServer?.Id ?? _profiles.GetActiveProfile().Id}:{_session.Context?.CurrentSchoolId}");

    internal string AssessmentInstitution =>
        _session.Branding?.OrganizationName ?? _session.Context?.CurrentSchool?.Name ?? _profiles.GetActiveProfile().EffectiveAppName;

    internal bool HasAssessmentLogo => File.Exists(AssessmentLogoPath);

    private string? AssessmentLogoPath =>
        _profiles.Profiles.FirstOrDefault(p => p.Id == _session.ActiveServer?.Id)?.CachedIconPngPath;

    internal Task<FetchedDocumentResult> RenderAssessmentAsync(EnrollmentDetailDto detail)
    {
        if (!CanRenderAssessment(detail))
        {
            throw new InvalidOperationException("This enrollment is unavailable for assessment printing.");
        }

        return RenderAssessmentAsync(detail, _profiles.GetAssessmentSettings(AssessmentSettingsScope), _session.IsDemoPreview);
    }

    internal Task<FetchedDocumentResult> PreviewAssessmentLayoutAsync(AssessmentPdfSettings settings) =>
        RenderAssessmentAsync(EnrollmentAssessmentPdf.CreateSample(), settings, demo: true);

    internal Task<FetchedDocumentResult> RenderStudentScheduleAsync(
        StudentDetailDto student,
        IReadOnlyList<StudentEnrolledClassDto> classes,
        string termLabel)
    {
        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        var demo = _session.IsDemoPreview;
        return Task.Run(() => StudentSchedulePdf.Render(student, classes, termLabel, school, logoPath, demo));
    }

    internal Task<FetchedDocumentResult> RenderCorAsync(EnrollmentDetailDto detail)
    {
        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        var demo = _session.IsDemoPreview;
        return Task.Run(() => EnrollmentCounterPdf.RenderCor(detail, school, logoPath, settings.ShowSignatures, demo));
    }

    internal Task<FetchedDocumentResult> RenderRegistrationFormAsync(EnrollmentDetailDto detail)
    {
        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        var demo = _session.IsDemoPreview;
        return Task.Run(() => EnrollmentCounterPdf.RenderRegistrationForm(detail, school, logoPath, settings.ShowSignatures, demo));
    }

    internal Task<FetchedDocumentResult> RenderGradeReportAsync(EnrollmentDetailDto detail)
    {
        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        var demo = _session.IsDemoPreview;
        return Task.Run(() => EnrollmentCounterPdf.RenderGradeReport(detail, school, logoPath, settings.ShowSignatures, demo));
    }

    internal Task<FetchedDocumentResult> RenderOfficialReceiptAsync(EnrollmentDetailDto detail, EnrollmentTransactionDto transaction)
    {
        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        var demo = _session.IsDemoPreview;
        return Task.Run(() => EnrollmentCounterPdf.RenderOfficialReceipt(detail, transaction, school, logoPath, settings.ShowSignatures, demo));
    }

    internal Task<FetchedDocumentResult> RenderCashierReceiptAsync(Hardware.ReceiptPrintPayload receipt)
    {
        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        var demo = _session.IsDemoPreview;
        return Task.Run(() => EnrollmentCounterPdf.RenderCashierReceipt(receipt, school, logoPath, settings.ShowSignatures, demo));
    }

    internal Task<FetchedDocumentResult> RenderDashboardSnapshotAsync(
        DeskPayloadDto desk,
        TransactionAnalyticsDataDto? financeAnalytics = null)
    {
        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var campus = desk.Scope?.DisplayLabel ?? _session.ActiveSchoolDisplay;
        var preparedBy = _session.User?.Name ?? "Administrator";
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        var demo = _session.IsDemoPreview;
        return Task.Run(() => DashboardReportPdf.RenderSnapshotDocument(
            desk,
            financeAnalytics,
            school,
            campus,
            preparedBy,
            logoPath,
            demo));
    }

    public Task<FetchedDocumentResult> RenderFinancialAuditPdfAsync(FinancialAuditReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var campus = _session.ActiveSchoolDisplay;
        var preparedBy = _session.User?.Name ?? "Administrator";
        var rangeToken = ReportingStudioHelper.SanitizeFileName(
            string.IsNullOrWhiteSpace(report.Range) ? "30d" : report.Range,
            "30d");
        var stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var fileName = ReportingStudioHelper.SanitizeFileName(
            $"KoAkademy_Financial_Audit_{rangeToken}_{stamp}.pdf",
            $"Financial_Audit_{stamp}.pdf");
        var docNumber = $"FIN-AUDIT-{stamp}";

        return Task.Run(() =>
        {
            var bytes = InstitutionalReportPackExporter.RenderFinancialAuditPdf(report, school, campus, preparedBy);
            return new FetchedDocumentResult(
                IsSuccess: true,
                Title: "Financial & Cashier Audit Pack",
                FileName: fileName,
                ContentType: "application/pdf",
                Bytes: bytes,
                DocumentNumber: docNumber);
        });
    }

    public Task<FetchedDocumentResult> RenderAcademicCensusPdfAsync(AcademicCensusReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var campus = _session.ActiveSchoolDisplay;
        var preparedBy = _session.User?.Name ?? "Administrator";
        var stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var fileName = ReportingStudioHelper.SanitizeFileName(
            $"KoAkademy_Academic_Census_{stamp}.pdf",
            $"Academic_Census_{stamp}.pdf");
        var docNumber = $"ACAD-CENSUS-{stamp}";

        return Task.Run(() =>
        {
            var bytes = InstitutionalReportPackExporter.RenderAcademicCensusPdf(report, school, campus, preparedBy);
            return new FetchedDocumentResult(
                IsSuccess: true,
                Title: "Academic & Registrar Census Pack",
                FileName: fileName,
                ContentType: "application/pdf",
                Bytes: bytes,
                DocumentNumber: docNumber);
        });
    }

    public Task<FetchedDocumentResult> RenderConsolidatedCampusPdfAsync(ConsolidatedReportDto report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var settings = _profiles.GetAssessmentSettings(AssessmentSettingsScope);
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var preparedBy = _session.User?.Name ?? "Administrator";
        var stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var fileName = ReportingStudioHelper.SanitizeFileName(
            $"KoAkademy_MultiCampus_Consolidated_{stamp}.pdf",
            $"MultiCampus_Consolidated_{stamp}.pdf");
        var docNumber = $"EXEC-CONSOLIDATED-{stamp}";

        return Task.Run(() =>
        {
            var bytes = InstitutionalReportPackExporter.RenderConsolidatedCampusPdf(report, school, preparedBy);
            return new FetchedDocumentResult(
                IsSuccess: true,
                Title: "Multi-Campus Consolidated Pack",
                FileName: fileName,
                ContentType: "application/pdf",
                Bytes: bytes,
                DocumentNumber: docNumber);
        });
    }

    private Task<FetchedDocumentResult> RenderAssessmentAsync(EnrollmentDetailDto detail, AssessmentPdfSettings settings, bool demo)
    {
        var school = string.IsNullOrWhiteSpace(settings.InstitutionName) ? AssessmentInstitution : settings.InstitutionName;
        var logoPath = settings.ShowLogo ? AssessmentLogoPath : null;
        return Task.Run(() => EnrollmentAssessmentPdf.Render(detail, school, demo, settings, logoPath));
    }

    public async Task<FetchedDocumentResult> FetchDocumentAsync(
        string relativeApiPath,
        string fallbackFileName,
        string title,
        string? previewSubtitle = null,
        List<string>? previewLines = null,
        CancellationToken ct = default)
    {
        if (IsOfflinePreview)
        {
            var docNum = $"KOA-{DateTime.Now:yyyyMMdd}-{Math.Abs(fallbackFileName.GetHashCode()) % 99999:D5}";
            var pdfBytes = BuildOfflinePreviewPdf(
                title: title,
                subtitle: previewSubtitle ?? $"{_session.ActiveSchoolDisplay} · {_session.ActiveTermDisplay}",
                documentNumber: docNum,
                lines: previewLines ??
                [
                    "Institutional Document Preview (Offline Demo Mode)",
                    $"File: {fallbackFileName}",
                    $"Issued: {DateTime.Now:MMMM dd, yyyy h:mm tt}",
                    "Connect to a live KoAkademy server to stream signed Gotenberg PDFs and private vault files.",
                ]);

            return new FetchedDocumentResult(
                IsSuccess: true,
                Title: title,
                FileName: fallbackFileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? fallbackFileName : $"{Path.GetFileNameWithoutExtension(fallbackFileName)}.pdf",
                ContentType: "application/pdf",
                Bytes: pdfBytes,
                DocumentNumber: docNum);
        }

        try
        {
            var url = DocumentRequestUri.Resolve(BaseUrl, relativeApiPath);
            if (url is null)
            {
                return new FetchedDocumentResult(false, title, fallbackFileName, "application/octet-stream", [], null, "The document link does not belong to the connected KoAkademy server.");
            }
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/pdf"));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            req.Headers.Add("X-KoAkademy-Client", "windows-desktop");
            if (_session.Context?.CurrentSchoolId is > 0)
            {
                req.Headers.TryAddWithoutValidation("X-KoAkademy-School", _session.Context.CurrentSchoolId.Value.ToString(CultureInfo.InvariantCulture));
            }

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                var message = ExtractJsonMessage(errBody) ?? $"Document request failed ({(int)resp.StatusCode} {resp.ReasonPhrase}).";
                return new FetchedDocumentResult(false, title, fallbackFileName, "application/octet-stream", [], null, message);
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "application/pdf";
            var fileName = resp.Content.Headers.ContentDisposition?.FileNameStar
                ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                ?? fallbackFileName;
            var docNumber = resp.Headers.TryGetValues("X-Document-Number", out var vals)
                ? vals.FirstOrDefault()
                : null;

            return new FetchedDocumentResult(true, title, SanitizeFileName(fileName, fallbackFileName), contentType, bytes, docNumber);
        }
        catch (Exception ex)
        {
            return new FetchedDocumentResult(false, title, fallbackFileName, "application/octet-stream", [], null, $"Could not load document: {ex.Message}");
        }
    }

    // Use only the existing fixed photo slot, never a URL supplied by a record.
    internal async Task<byte[]?> FetchIdPhotoAsync(string studentId, CancellationToken ct)
    {
        if (IsOfflinePreview || string.IsNullOrWhiteSpace(studentId)) return null;
        const int maxBytes = 5 * 1024 * 1024;
        var route = KoAkademyDesktop.Services.Api.StudentManagementService.BuildFixedDocumentPreviewUrl(studentId, "picture_1x1");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/{route.TrimStart('/')}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/png"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/jpeg"));
        if (_session.Context?.CurrentSchoolId is > 0)
            req.Headers.TryAddWithoutValidation("X-KoAkademy-School", _session.Context.CurrentSchoolId.Value.ToString(CultureInfo.InvariantCulture));

        using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode ||
            response.Content.Headers.ContentType?.MediaType is not ("image/png" or "image/jpeg" or "application/octet-stream") ||
            response.Content.Headers.ContentLength is <= 0 or > maxBytes)
            return null;
        using var source = await response.Content.ReadAsStreamAsync(ct);
        using var target = new MemoryStream();
        var block = new byte[8192];
        int count;
        while ((count = await source.ReadAsync(block, ct)) != 0)
        {
            if (target.Length + count > maxBytes) return null;
            target.Write(block, 0, count);
        }
        return target.Length == 0 ? null : target.ToArray();
    }


    public static string GetDownloadsDirectory()
    {
        try
        {
            var guid = FolderIdDownloads;
            if (SHGetKnownFolderPath(ref guid, 0, IntPtr.Zero, out var ptr) == 0 && ptr != IntPtr.Zero)
            {
                try
                {
                    var path = Marshal.PtrToStringUni(ptr);
                    if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
                    {
                        return path;
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
        }
        catch
        {
        }

        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    public static async Task<string> SaveToDownloadsAsync(byte[] bytes, string suggestedFileName)
    {
        var downloadsDir = GetDownloadsDirectory();
        Directory.CreateDirectory(downloadsDir);

        var safeName = SanitizeFileName(suggestedFileName, "KoAkademy_Document.pdf");
        var baseName = Path.GetFileNameWithoutExtension(safeName);
        var ext = Path.GetExtension(safeName);
        if (string.IsNullOrWhiteSpace(ext)) ext = ".pdf";

        var targetPath = Path.Combine(downloadsDir, baseName + ext);
        var suffix = 2;
        while (File.Exists(targetPath))
        {
            targetPath = Path.Combine(downloadsDir, $"{baseName} ({suffix}){ext}");
            suffix++;
        }

        await File.WriteAllBytesAsync(targetPath, bytes);
        return targetPath;
    }

    public static async Task<string> WriteTempCopyAsync(byte[] bytes, string suggestedFileName)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), BrandConfig.StorageFolder, "PreviewCache");
        Directory.CreateDirectory(tempDir);
        var safeName = SanitizeFileName(suggestedFileName, "preview.pdf");
        var path = Path.Combine(tempDir, $"{DateTime.Now:yyyyMMddHHmmss}_{safeName}");
        await File.WriteAllBytesAsync(path, bytes);
        return path;
    }

    public static void OpenFile(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public static void RevealInFolder(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{filePath}\"") { UseShellExecute = true });
        }
        catch
        {
        }
    }

    public static void ShellPrintFile(string filePath)
    {
        try
        {
            Process.Start(new ProcessStartInfo(filePath) { Verb = "print", UseShellExecute = true });
        }
        catch
        {
            OpenFile(filePath);
        }
    }

    private static string SanitizeFileName(string name, string fallback)
    {
        var cleaned = name.Trim().Trim('"');
        foreach (var c in Path.GetInvalidFileNameChars())
        {
            cleaned = cleaned.Replace(c, '_');
        }
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static byte[] CreateLocalPdf(string title, string subtitle, string documentNumber, List<string> lines) =>
        BuildOfflinePreviewPdf(title, subtitle, documentNumber, lines);

    private static string? ExtractJsonMessage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.TrimStart().StartsWith('{')) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("message", out var msg) && msg.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch
        {
        }
        return null;
    }

    /// <summary>
    /// Generates a real, standards-compliant PDF 1.4 single-page A4 document so Windows.Data.Pdf
    /// renders crisp vector pages, prints via Windows Print, and downloads real PDFs in Offline Preview.
    /// </summary>
    private static byte[] BuildOfflinePreviewPdf(string title, string subtitle, string documentNumber, List<string> lines)
    {
        static string Esc(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (var ch in text)
            {
                var safe = ch == '₱' ? "PHP " : (ch >= 32 && ch <= 126 ? ch.ToString() : (ch == '·' ? "-" : " "));
                foreach (var c in safe)
                {
                    if (c is '\\' or '(' or ')') sb.Append('\\');
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        var content = new StringBuilder();
        // Header bar accent
        content.AppendLine("0.07 0.09 0.14 rg 42 752 511 54 re f");
        content.AppendLine("0.96 0.62 0.04 rg 42 752 6 54 re f");
        content.AppendLine("BT /F2 16 Tf 1 1 1 rg 60 783 Td (KOAKADEMY REGISTRAR OFFICE) Tj ET");
        content.AppendLine($"BT /F1 10 Tf 0.84 0.87 0.92 rg 60 765 Td ({Esc(subtitle)}) Tj ET");

        // Document title & control number
        content.AppendLine($"BT /F2 15 Tf 0.08 0.10 0.15 rg 42 720 Td ({Esc(title)}) Tj ET");
        content.AppendLine($"BT /F1 9.5 Tf 0.38 0.42 0.48 rg 42 703 Td (Control No: {Esc(documentNumber)}   |   Issued: {Esc(DateTime.Now.ToString("MMMM dd, yyyy h:mm tt"))}) Tj ET");
        content.AppendLine("0.85 0.87 0.90 RG 0.8 w 42 693 m 553 693 l S");

        var y = 668;
        foreach (var rawLine in lines)
        {
            if (y < 110) break;
            var isSection = rawLine.StartsWith("##", StringComparison.Ordinal);
            var text = isSection ? rawLine[2..].Trim() : rawLine;
            if (isSection)
            {
                y -= 8;
                content.AppendLine($"BT /F2 11 Tf 0.12 0.15 0.22 rg 42 {y} Td ({Esc(text)}) Tj ET");
                y -= 6;
                content.AppendLine($"0.88 0.90 0.92 RG 0.5 w 42 {y} m 553 {y} l S");
                y -= 16;
            }
            else
            {
                content.AppendLine($"BT /F1 10.5 Tf 0.18 0.20 0.25 rg 46 {y} Td ({Esc(text)}) Tj ET");
                y -= 17;
            }
        }

        // Verification footer box
        content.AppendLine("0.96 0.97 0.98 rg 42 54 511 46 re f");
        content.AppendLine("0.84 0.87 0.90 RG 0.6 w 42 54 511 46 re S");
        content.AppendLine($"BT /F2 9 Tf 0.10 0.12 0.18 rg 54 83 Td (OFFICIAL VERIFICATION · {Esc(documentNumber)}) Tj ET");
        content.AppendLine($"BT /F1 8.5 Tf 0.38 0.42 0.48 rg 54 68 Td (Generated by {Esc(BrandConfig.AppName)} · Tamper-evident registrar issuance record) Tj ET");

        var streamBytes = Encoding.ASCII.GetBytes(content.ToString());

        using var ms = new MemoryStream();
        void WriteAscii(string s) => ms.Write(Encoding.ASCII.GetBytes(s));

        var offsets = new List<long> { 0 };
        WriteAscii("%PDF-1.4\n");

        offsets.Add(ms.Position);
        WriteAscii("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 4 0 R /F2 5 0 R >> >> /Contents 6 0 R >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii("4 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii("5 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>\nendobj\n");

        offsets.Add(ms.Position);
        WriteAscii($"6 0 obj\n<< /Length {streamBytes.Length} >>\nstream\n");
        ms.Write(streamBytes);
        WriteAscii("\nendstream\nendobj\n");

        var xrefStart = ms.Position;
        WriteAscii($"xref\n0 {offsets.Count}\n");
        WriteAscii("0000000000 65535 f \n");
        for (var i = 1; i < offsets.Count; i++)
        {
            WriteAscii($"{offsets[i]:D10} 00000 n \n");
        }
        WriteAscii($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xrefStart}\n%%EOF\n");

        return ms.ToArray();
    }
}
