using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;

namespace KoAkademyDesktop.Services.Api;

public sealed class AdminReportingService
{
    private readonly HttpClient _httpClient;
    private readonly AppSessionContext _session;
    private readonly LocalResilienceStore _cacheStore;

    // Shared across Transient HttpClient lifetimes so endpoint discovery persists across page switches.
    private static readonly ConcurrentDictionary<string, bool> SupportsReportingEndpointByHost = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> SupportsActiveJobsEndpointByHost = new(StringComparer.OrdinalIgnoreCase);

    // Stateful Demo Preview export queue so Queue / Cancel / Retry / Dismiss / Download work interactively.
    private static readonly object PreviewJobsLock = new();
    private static List<ActiveExportJobDto>? _previewJobs;
    private static int _previewJobSequence = 1004;

    private static readonly UTF8Encoding Utf8Bom = new(encoderShouldEmitUTF8Identifier: true);

    public AdminReportingService(
        HttpClient httpClient,
        AppSessionContext session,
        LocalResilienceStore cacheStore)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(45);
        _session = session;
        _cacheStore = cacheStore;
    }

    private string CacheScopeId => _session.ActiveServer?.Id ?? "default";
    private string HostKey => _session.ActiveServer?.BaseUrl.TrimEnd('/') ?? "preview";
    private string SchoolScopeSuffix =>
        $"{_session.Context?.CurrentSchoolId?.ToString(CultureInfo.InvariantCulture) ?? "0"}_{_session.Context?.SchoolYearStart.ToString(CultureInfo.InvariantCulture) ?? "0"}_{_session.Context?.Semester.ToString(CultureInfo.InvariantCulture) ?? "0"}";

    public async Task<ApiResult<ReportCatalogDto>> GetCatalogAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<ReportCatalogDto>.Success(BuildPreviewCatalog());
        }

        if (SupportsReportingEndpointByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            return ApiResult<ReportCatalogDto>.Success(BuildLocalFallbackCatalog());
        }

        var cacheKey = $"reports_catalog_{SchoolScopeSuffix}";
        var res = await SendGetAsync(
            "/api/v1/admin/reports/catalog",
            AdminReportingJsonContext.Default.ReportCatalogEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsReportingEndpointByHost[HostKey] = true;
            _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, res.Data.Data, AdminReportingJsonContext.Default.ReportCatalogDto);
            return ApiResult<ReportCatalogDto>.Success(res.Data.Data, res.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(res.StatusCode))
        {
            SupportsReportingEndpointByHost[HostKey] = false;
            return ApiResult<ReportCatalogDto>.Success(BuildLocalFallbackCatalog());
        }

        if (res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                CacheScopeId,
                cacheKey,
                AdminReportingJsonContext.Default.ReportCatalogDto,
                ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<ReportCatalogDto>.Success(cached);
            }
        }

        return ApiResult<ReportCatalogDto>.Failure(
            res.ErrorMessage ?? "Could not load the institutional reporting catalog.",
            status: res.StatusCode);
    }

    public async Task<ApiResult<List<ActiveExportJobDto>>> GetActiveJobsAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<List<ActiveExportJobDto>>.Success(GetPreviewJobsSnapshot());
        }

        if (SupportsActiveJobsEndpointByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            return await GetActiveJobsFromCatalogFallbackAsync(ct);
        }

        var res = await SendGetAsync(
            "/api/v1/active-jobs",
            AdminReportingJsonContext.Default.ActiveJobsListEnvelope,
            ct);

        if (res.IsSuccess && res.Data is not null)
        {
            SupportsActiveJobsEndpointByHost[HostKey] = true;
            return ApiResult<List<ActiveExportJobDto>>.Success(res.Data.ResolveJobs(), res.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(res.StatusCode))
        {
            SupportsActiveJobsEndpointByHost[HostKey] = false;
            return await GetActiveJobsFromCatalogFallbackAsync(ct);
        }

        return ApiResult<List<ActiveExportJobDto>>.Failure(
            res.ErrorMessage ?? "Could not load active background export jobs.",
            status: res.StatusCode);
    }

    private async Task<ApiResult<List<ActiveExportJobDto>>> GetActiveJobsFromCatalogFallbackAsync(CancellationToken ct)
    {
        if (SupportsReportingEndpointByHost.TryGetValue(HostKey, out var reportingSupported) && !reportingSupported)
        {
            return ApiResult<List<ActiveExportJobDto>>.Success([]);
        }

        var catalogRes = await SendGetAsync(
            "/api/v1/admin/reports/catalog",
            AdminReportingJsonContext.Default.ReportCatalogEnvelope,
            ct);

        if (catalogRes.IsSuccess && catalogRes.Data?.Data is not null)
        {
            SupportsReportingEndpointByHost[HostKey] = true;
            return ApiResult<List<ActiveExportJobDto>>.Success(
                catalogRes.Data.Data.ActiveJobs ?? [],
                catalogRes.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(catalogRes.StatusCode))
        {
            SupportsReportingEndpointByHost[HostKey] = false;
            return ApiResult<List<ActiveExportJobDto>>.Success([]);
        }

        return ApiResult<List<ActiveExportJobDto>>.Failure(
            catalogRes.ErrorMessage ?? "Could not load active background export jobs.",
            status: catalogRes.StatusCode);
    }

    public Task<ApiResult<ActiveExportJobDto>> QueueRegulatoryExportAsync(
        string reportKey,
        string? schoolYear = null,
        int? semester = null,
        CancellationToken ct = default) =>
        QueueRegulatoryExportAsync(reportKey, schoolYear, semester, departmentId: null, courseId: null, ct);

    public async Task<ApiResult<ActiveExportJobDto>> QueueRegulatoryExportAsync(
        string reportKey,
        string? schoolYear,
        int? semester,
        int? departmentId,
        int? courseId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(reportKey))
        {
            return ApiResult<ActiveExportJobDto>.Failure("A report key is required to queue an export.");
        }

        var normalizedKey = reportKey.Trim();
        var effectiveSchoolYear = string.IsNullOrWhiteSpace(schoolYear)
            ? _session.Context?.SchoolYearString
            : schoolYear.Trim();
        var effectiveSemester = semester ?? _session.Context?.Semester;

        if (_session.IsDemoPreview)
        {
            var created = QueuePreviewJob(normalizedKey, effectiveSchoolYear, effectiveSemester);
            return ApiResult<ActiveExportJobDto>.Success(created, HttpStatusCode.Accepted);
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<ActiveExportJobDto>.Failure("Not authenticated.");
        }

        var payload = new QueueRegulatoryExportRequest(
            ReportKey: normalizedKey,
            SchoolYear: effectiveSchoolYear,
            Semester: effectiveSemester,
            DepartmentId: departmentId,
            CourseId: courseId);

        try
        {
            using var request = CreateRequest(HttpMethod.Post, "/api/v1/admin/reports/regulatory/export");
            var json = JsonSerializer.Serialize(payload, AdminReportingJsonContext.Default.QueueRegulatoryExportRequest);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                if (IsUnsupportedEndpointStatus(response.StatusCode))
                {
                    return ApiResult<ActiveExportJobDto>.Failure(
                        "Server regulatory export queue is not available on this server version.",
                        status: response.StatusCode);
                }

                return ApiResult<ActiveExportJobDto>.Failure(
                    ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, "Could not queue regulatory export."),
                    status: response.StatusCode);
            }

            var env = string.IsNullOrWhiteSpace(body)
                ? null
                : JsonSerializer.Deserialize(body, AdminReportingJsonContext.Default.QueueRegulatoryExportEnvelope);
            var job = env?.ResolveJob();
            if (job is null)
            {
                return ApiResult<ActiveExportJobDto>.Failure(
                    "Export was accepted, but the server returned an empty job payload.",
                    status: response.StatusCode);
            }

            return ApiResult<ActiveExportJobDto>.Success(job, response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApiResult<ActiveExportJobDto>.Failure(
                ApiErrorParser.DescribeTransportException(ex, "queue regulatory export"));
        }
    }

    public async Task<ApiResult<ActiveExportJobDto>> RetryJobAsync(string jobId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return ApiResult<ActiveExportJobDto>.Failure("Job ID is required.");
        }

        if (_session.IsDemoPreview)
        {
            var updated = MutatePreviewJob(jobId, existing =>
            {
                var now = DateTimeOffset.Now.ToString("O");
                return existing with
                {
                    Status = "completed",
                    Stage = "Retried & ready for download",
                    Percentage = 100,
                    Message = "Export completed cleanly on retry (Offline Preview).",
                    ApiDownloadUrl = existing.ApiDownloadUrl ?? $"/api/v1/admin/reports/exports/{existing.Id}/download",
                    Actions = new ActiveExportJobActionsDto(CanCancel: false, CanRetry: false, CanDismiss: true, CanDownload: true),
                    Error = null,
                    CompletedAt = now,
                };
            });

            return updated is not null
                ? ApiResult<ActiveExportJobDto>.Success(updated)
                : ApiResult<ActiveExportJobDto>.Failure("Export job was not found.");
        }

        return await SendJobActionAsync(
            HttpMethod.Post,
            $"/api/v1/active-jobs/{Uri.EscapeDataString(jobId.Trim())}/retry",
            "retry export job",
            fallbackStatus: "queued",
            jobId.Trim(),
            ct);
    }

    public async Task<ApiResult<ActiveExportJobDto>> CancelJobAsync(string jobId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return ApiResult<ActiveExportJobDto>.Failure("Job ID is required.");
        }

        if (_session.IsDemoPreview)
        {
            var updated = MutatePreviewJob(jobId, existing =>
            {
                var now = DateTimeOffset.Now.ToString("O");
                return existing with
                {
                    Status = "cancelled",
                    Stage = "Cancelled by administrator",
                    Message = "Background export was cancelled before completion.",
                    Actions = new ActiveExportJobActionsDto(CanCancel: false, CanRetry: true, CanDismiss: true, CanDownload: false),
                    CompletedAt = now,
                };
            });

            return updated is not null
                ? ApiResult<ActiveExportJobDto>.Success(updated)
                : ApiResult<ActiveExportJobDto>.Failure("Export job was not found.");
        }

        return await SendJobActionAsync(
            HttpMethod.Post,
            $"/api/v1/active-jobs/{Uri.EscapeDataString(jobId.Trim())}/cancel",
            "cancel export job",
            fallbackStatus: "cancelled",
            jobId.Trim(),
            ct);
    }

    public async Task<ApiResult<bool>> DismissJobAsync(string jobId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(jobId))
        {
            return ApiResult<bool>.Failure("Job ID is required.");
        }

        if (_session.IsDemoPreview)
        {
            lock (PreviewJobsLock)
            {
                var list = EnsurePreviewJobsUnlocked();
                list.RemoveAll(j => string.Equals(j.Id, jobId.Trim(), StringComparison.OrdinalIgnoreCase));
            }
            return ApiResult<bool>.Success(true);
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<bool>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Delete, $"/api/v1/active-jobs/{Uri.EscapeDataString(jobId.Trim())}");
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                return ApiResult<bool>.Failure(
                    ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, "Could not dismiss export job."),
                    status: response.StatusCode);
            }

            return ApiResult<bool>.Success(true, response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApiResult<bool>.Failure(ApiErrorParser.DescribeTransportException(ex, "dismiss export job"));
        }
    }

    public async Task<ApiResult<(byte[] Bytes, string FileName, string ContentType)>> DownloadExportAsync(
        ActiveExportJobDto job,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);

        if (_session.IsDemoPreview)
        {
            var (bytes, fileName) = BuildPreviewDownloadPayload(job);
            return ApiResult<(byte[], string, string)>.Success((bytes, fileName, "text/csv; charset=utf-8"));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<(byte[], string, string)>.Failure("Not authenticated.");
        }

        var rawTarget = !string.IsNullOrWhiteSpace(job.ApiDownloadUrl)
            ? job.ApiDownloadUrl.Trim()
            : $"/api/v1/admin/reports/exports/{Uri.EscapeDataString(job.Id)}/download";

        try
        {
            var serverBaseUri = new Uri(_session.ActiveServer.BaseUrl.TrimEnd('/') + "/");
            Uri targetUri;
            bool attachAuth;

            if (Uri.TryCreate(rawTarget, UriKind.Absolute, out var absoluteUri))
            {
                targetUri = absoluteUri;
                attachAuth = string.Equals(absoluteUri.Host, serverBaseUri.Host, StringComparison.OrdinalIgnoreCase)
                    && absoluteUri.Port == serverBaseUri.Port;
            }
            else
            {
                targetUri = new Uri(serverBaseUri, rawTarget.TrimStart('/'));
                attachAuth = true;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
            if (attachAuth)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
                AttachContextHeaders(request);
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                return ApiResult<(byte[], string, string)>.Failure(
                    ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, "Could not download the generated export file."),
                    status: response.StatusCode);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            var dispositionName = response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"');

            var extension = InferFileExtension(contentType);
            var fallbackBase = ReportingStudioHelper.SanitizeFileName(
                string.IsNullOrWhiteSpace(job.Title) ? $"export_{job.Id}" : job.Title,
                $"export_{job.Id}");
            var fallbackName = fallbackBase.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                ? fallbackBase
                : $"{fallbackBase}{extension}";

            var finalFileName = ReportingStudioHelper.SanitizeFileName(dispositionName, fallbackName);
            return ApiResult<(byte[], string, string)>.Success((bytes, finalFileName, contentType), response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApiResult<(byte[], string, string)>.Failure(
                ApiErrorParser.DescribeTransportException(ex, "download report export"));
        }
    }

    public async Task<ApiResult<FinancialAuditReportDto>> GetFinancialAuditReportAsync(
        string range = "30d",
        CancellationToken ct = default)
    {
        var normalizedRange = NormalizeRange(range);

        if (_session.IsDemoPreview)
        {
            return ApiResult<FinancialAuditReportDto>.Success(BuildPreviewFinancialAuditReport(normalizedRange));
        }

        var cacheKey = $"reports_financial_{SchoolScopeSuffix}_{normalizedRange}";

        if (SupportsReportingEndpointByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            var synthesized = await SynthesizeFinancialAuditFallbackAsync(normalizedRange, ct);
            if (synthesized.IsSuccess && synthesized.Data is not null)
            {
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, synthesized.Data, AdminReportingJsonContext.Default.FinancialAuditReportDto);
            }
            return synthesized;
        }

        var qs = BuildQuery(("range", normalizedRange));
        var res = await SendGetAsync(
            $"/api/v1/admin/reports/financial-audit{qs}",
            AdminReportingJsonContext.Default.FinancialAuditReportEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsReportingEndpointByHost[HostKey] = true;
            _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, res.Data.Data, AdminReportingJsonContext.Default.FinancialAuditReportDto);
            return ApiResult<FinancialAuditReportDto>.Success(res.Data.Data, res.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(res.StatusCode))
        {
            SupportsReportingEndpointByHost[HostKey] = false;
            var synthesized = await SynthesizeFinancialAuditFallbackAsync(normalizedRange, ct);
            if (synthesized.IsSuccess && synthesized.Data is not null)
            {
                _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, synthesized.Data, AdminReportingJsonContext.Default.FinancialAuditReportDto);
            }
            return synthesized;
        }

        if (res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                CacheScopeId,
                cacheKey,
                AdminReportingJsonContext.Default.FinancialAuditReportDto,
                ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<FinancialAuditReportDto>.Success(cached);
            }
        }

        return ApiResult<FinancialAuditReportDto>.Failure(
            res.ErrorMessage ?? "Could not load the financial audit report.",
            status: res.StatusCode);
    }

    public async Task<ApiResult<AcademicCensusReportDto>> GetAcademicCensusReportAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<AcademicCensusReportDto>.Success(BuildPreviewAcademicCensusReport());
        }

        var cacheKey = $"reports_academic_{SchoolScopeSuffix}";

        if (SupportsReportingEndpointByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            return ApiResult<AcademicCensusReportDto>.Success(BuildFallbackAcademicCensus());
        }

        var res = await SendGetAsync(
            "/api/v1/admin/reports/academic-census",
            AdminReportingJsonContext.Default.AcademicCensusReportEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsReportingEndpointByHost[HostKey] = true;
            _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, res.Data.Data, AdminReportingJsonContext.Default.AcademicCensusReportDto);
            return ApiResult<AcademicCensusReportDto>.Success(res.Data.Data, res.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(res.StatusCode))
        {
            SupportsReportingEndpointByHost[HostKey] = false;
            return ApiResult<AcademicCensusReportDto>.Success(BuildFallbackAcademicCensus());
        }

        if (res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                CacheScopeId,
                cacheKey,
                AdminReportingJsonContext.Default.AcademicCensusReportDto,
                ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<AcademicCensusReportDto>.Success(cached);
            }
        }

        return ApiResult<AcademicCensusReportDto>.Failure(
            res.ErrorMessage ?? "Could not load the academic census report.",
            status: res.StatusCode);
    }

    public async Task<ApiResult<ConsolidatedReportDto>> GetConsolidatedReportAsync(
        List<int>? schoolIds = null,
        CancellationToken ct = default)
    {
        var normalizedIds = schoolIds?
            .Where(id => id > 0)
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        if (_session.IsDemoPreview)
        {
            return ApiResult<ConsolidatedReportDto>.Success(BuildPreviewConsolidatedReport(normalizedIds));
        }

        var filterSuffix = normalizedIds is { Count: > 0 }
            ? string.Join("_", normalizedIds.Select(id => id.ToString(CultureInfo.InvariantCulture)))
            : "all";
        var cacheKey = $"reports_consolidated_{SchoolScopeSuffix}_{filterSuffix}";

        if (SupportsReportingEndpointByHost.TryGetValue(HostKey, out var supported) && !supported)
        {
            return ApiResult<ConsolidatedReportDto>.Success(BuildFallbackConsolidatedReport(normalizedIds));
        }

        var qs = normalizedIds is { Count: > 0 }
            ? "?" + string.Join("&", normalizedIds.Select(id => $"school_ids[]={id.ToString(CultureInfo.InvariantCulture)}"))
            : string.Empty;

        var res = await SendGetAsync(
            $"/api/v1/admin/reports/consolidated{qs}",
            AdminReportingJsonContext.Default.ConsolidatedReportEnvelope,
            ct);

        if (res.IsSuccess && res.Data?.Data is not null)
        {
            SupportsReportingEndpointByHost[HostKey] = true;
            _ = _cacheStore.SaveCacheAsync(CacheScopeId, cacheKey, res.Data.Data, AdminReportingJsonContext.Default.ConsolidatedReportDto);
            return ApiResult<ConsolidatedReportDto>.Success(res.Data.Data, res.StatusCode ?? HttpStatusCode.OK);
        }

        if (IsUnsupportedEndpointStatus(res.StatusCode))
        {
            SupportsReportingEndpointByHost[HostKey] = false;
            return ApiResult<ConsolidatedReportDto>.Success(BuildFallbackConsolidatedReport(normalizedIds));
        }

        if (res.StatusCode is null)
        {
            var (cached, cachedAt) = await _cacheStore.TryLoadCacheAsync(
                CacheScopeId,
                cacheKey,
                AdminReportingJsonContext.Default.ConsolidatedReportDto,
                ct);
            if (cached is not null)
            {
                MarkOfflineCacheFallback(cachedAt);
                return ApiResult<ConsolidatedReportDto>.Success(cached);
            }
        }

        return ApiResult<ConsolidatedReportDto>.Failure(
            res.ErrorMessage ?? "Could not load the consolidated multi-campus report.",
            status: res.StatusCode);
    }

    // --- Older-Server Graceful Fallbacks ---

    private ReportCatalogDto BuildLocalFallbackCatalog()
    {
        var ctx = _session.Context;
        var accessibleCount = ctx?.AccessibleSchools?.Count ?? 0;

        return new ReportCatalogDto(
            Context: new ReportContextDto(
                SchoolId: ctx?.CurrentSchoolId,
                SchoolName: ctx?.CurrentSchool?.Name ?? _session.Branding?.OrganizationShortName ?? "All Campuses",
                SchoolYear: ctx?.SchoolYearString,
                Semester: ctx?.Semester,
                PeriodLabel: _session.ActiveTermDisplay,
                CanMultiCampus: accessibleCount > 1 || (_session.User?.CanAccessAllOrganizations ?? false)),
            Packs:
            [
                new ReportPackDto(
                    Key: "financial",
                    Title: "Financial & Cashier Audit",
                    Description: "Local PDF & CSV financial packs synthesized from active transaction analytics.",
                    Reports: BuildFinancialReportDefinitions()),
                new ReportPackDto(
                    Key: "academic",
                    Title: "Academic & Registrar Census",
                    Description: "Local enrollment counts, section metrics, and institutional academic summaries.",
                    Reports: BuildAcademicReportDefinitions()),
                new ReportPackDto(
                    Key: "executive",
                    Title: "Executive & Multi-Campus Rollup",
                    Description: "Cross-campus institutional comparison across accessible schools.",
                    Reports: BuildExecutiveReportDefinitions()),
                new ReportPackDto(
                    Key: "regulatory",
                    Title: "CHED & Regulatory Compliance",
                    Description: "Server-queued CHED spreadsheets and compliance exports.",
                    Reports: BuildRegulatoryReportDefinitions(
                        available: false,
                        unavailableReason: "Requires KoAkademy Server reporting API (/api/v1/admin/reports/*).")),
            ],
            DataQuality: null,
            ActiveJobs: []);
    }

    private async Task<ApiResult<FinancialAuditReportDto>> SynthesizeFinancialAuditFallbackAsync(
        string range,
        CancellationToken ct)
    {
        var qs = BuildQuery(("range", range), ("per_page", "10"));
        var txRes = await SendGetAsync(
            $"/api/v1/admin/transactions{qs}",
            AdminDashboardJsonContext.Default.TransactionAnalyticsEnvelope,
            ct);

        var tx = txRes.IsSuccess ? txRes.Data?.Resolve() : null;
        var volume = tx?.TotalVolume ?? 0;
        var count = tx?.TotalCount ?? 0;

        var report = new FinancialAuditReportDto(
            Range: range,
            PeriodLabel: _session.ActiveTermDisplay,
            GeneratedAt: DateTimeOffset.Now.ToString("O"),
            Summary: new FinancialAuditSummaryDto(
                TotalAssessed: volume,
                TotalCollected: volume,
                CurrentTermCollectibles: 0,
                PriorArrearsTotal: 0,
                PriorArrearsCount: 0,
                CollectionRate: volume > 0 ? 100.0 : 0.0,
                PeriodVolume: volume,
                PeriodTransactions: count,
                TodayVolume: tx?.TodayVolume ?? 0,
                TodayTransactions: tx?.TodayCount ?? 0),
            ArAgingRows: [],
            ByMethod: tx?.Methods ?? [],
            ByCategory: tx?.Categories ?? [],
            ByCashier: tx?.TopCashiers ?? []);

        return ApiResult<FinancialAuditReportDto>.Success(report);
    }

    private AcademicCensusReportDto BuildFallbackAcademicCensus()
    {
        var counts = _session.SidebarCounts;
        return new AcademicCensusReportDto(
            PeriodLabel: _session.ActiveTermDisplay,
            GeneratedAt: DateTimeOffset.Now.ToString("O"),
            Summary: new AcademicCensusSummaryDto(
                TotalEnrolled: counts?.Enrollments ?? 0,
                PreviousSemesterCount: 0,
                TotalPrograms: counts?.Departments ?? 0,
                TotalClasses: counts?.Classes ?? 0,
                PublishedClasses: 0,
                UnassignedClasses: 0,
                WaitlistedCount: 0,
                DataQualityScore: 0),
            ProgramMatrix: [],
            FacultyLoadRows: [],
            DataQuality: null);
    }

    private ConsolidatedReportDto BuildFallbackConsolidatedReport(List<int>? selectedSchoolIds)
    {
        var ctx = _session.Context;
        var schools = ctx?.AccessibleSchools ?? [];
        var available = schools
            .Select(s => new ConsolidatedSchoolOptionDto(s.Id, s.Name, s.Code))
            .ToList();

        if (available.Count == 0 && ctx?.CurrentSchool is not null)
        {
            available.Add(new ConsolidatedSchoolOptionDto(ctx.CurrentSchool.Id, ctx.CurrentSchool.Name, ctx.CurrentSchool.Code));
        }

        var filteredSchools = selectedSchoolIds is { Count: > 0 }
            ? available.Where(s => selectedSchoolIds.Contains(s.Id)).ToList()
            : available;

        var currentId = ctx?.CurrentSchoolId;
        var counts = _session.SidebarCounts;
        var rows = filteredSchools.Select(s => new DashboardCampusRowDto(
            SchoolId: s.Id,
            Name: s.Name,
            Code: s.Code,
            Enrollments: s.Id == currentId ? (counts?.Enrollments ?? 0) : 0,
            Students: s.Id == currentId ? (counts?.Students ?? 0) : 0,
            Courses: s.Id == currentId ? (counts?.Departments ?? 0) : 0)).ToList();

        return new ConsolidatedReportDto(
            SchoolYear: ctx?.SchoolYearString,
            Semester: ctx?.Semester,
            PeriodLabel: _session.ActiveTermDisplay,
            GeneratedAt: DateTimeOffset.Now.ToString("O"),
            Rows: rows,
            Totals: new ConsolidatedTotalsDto(
                Schools: rows.Count,
                Enrollments: rows.Sum(r => r.Enrollments),
                Students: rows.Sum(r => r.Students)),
            AvailableSchools: available);
    }

    // --- Rich Offline Demo Preview Generators ---

    private ReportCatalogDto BuildPreviewCatalog()
    {
        var ctx = _session.Context;
        return new ReportCatalogDto(
            Context: new ReportContextDto(
                SchoolId: ctx?.CurrentSchoolId ?? 1,
                SchoolName: ctx?.CurrentSchool?.Name ?? "School of Arts & Sciences",
                SchoolYear: ctx?.SchoolYearString ?? "2025 - 2026",
                Semester: ctx?.Semester ?? 1,
                PeriodLabel: _session.ActiveTermDisplay,
                CanMultiCampus: true),
            Packs:
            [
                new ReportPackDto(
                    Key: "regulatory",
                    Title: "CHED & Regulatory Compliance",
                    Description: "Official Commission on Higher Education (CHED) enrollment, promotional, faculty, and graduate submission exports.",
                    Reports: BuildRegulatoryReportDefinitions(available: true, unavailableReason: null)),
                new ReportPackDto(
                    Key: "financial",
                    Title: "Financial & Cashier Audit",
                    Description: "Tuition collection efficiency, accounts receivable aging, prior-term arrears, payment channels, and cashier audit trails.",
                    Reports: BuildFinancialReportDefinitions()),
                new ReportPackDto(
                    Key: "academic",
                    Title: "Academic & Registrar Census",
                    Description: "Program enrollment matrix by year level and gender, faculty load & grade release compliance, and CHED data quality.",
                    Reports: BuildAcademicReportDefinitions()),
                new ReportPackDto(
                    Key: "executive",
                    Title: "Executive & Multi-Campus Rollup",
                    Description: "Consolidated institutional enrollment, student headcount, and academic footprint across campuses.",
                    Reports: BuildExecutiveReportDefinitions()),
            ],
            DataQuality: BuildPreviewDataQuality(),
            ActiveJobs: GetPreviewJobsSnapshot());
    }

    private FinancialAuditReportDto BuildPreviewFinancialAuditReport(string range)
    {
        var scale = RangeMultiplier(range);
        var periodVolume = Math.Round(12_420_000 * scale);
        var periodTransactions = (int)Math.Round(954 * scale);

        const double totalAssessed = 15_660_000;
        const double totalCollected = 12_420_000;
        const double currentCollectibles = 2_827_200;
        const double priorArrearsTotal = 412_800;
        const int priorArrearsCount = 34;
        var collectionRate = Math.Round(totalCollected / totalAssessed * 100.0, 1);

        return new FinancialAuditReportDto(
            Range: range,
            PeriodLabel: _session.ActiveTermDisplay,
            GeneratedAt: DateTimeOffset.Now.ToString("O"),
            Summary: new FinancialAuditSummaryDto(
                TotalAssessed: totalAssessed,
                TotalCollected: totalCollected,
                CurrentTermCollectibles: currentCollectibles,
                PriorArrearsTotal: priorArrearsTotal,
                PriorArrearsCount: priorArrearsCount,
                CollectionRate: collectionRate,
                PeriodVolume: periodVolume,
                PeriodTransactions: periodTransactions,
                TodayVolume: 184_500,
                TodayTransactions: 29),
            ArAgingRows:
            [
                new("101", "2022-00148", "Alvarez, Miguel Antonio", "BSCS", 18_450.00, 24_600.00, 43_050.00, 3, "Prior Arrears"),
                new("102", "2023-00412", "Bautista, Clarisse Mae", "BSA", 21_200.00, 18_900.00, 40_100.00, 2, "Prior Arrears"),
                new("103", "2022-00309", "Castillo, Jericho Luis", "BSEE", 16_800.00, 19_450.00, 36_250.00, 3, "Delinquent"),
                new("104", "2023-00781", "De Leon, Patricia Anne", "BSIT", 15_600.00, 12_300.00, 27_900.00, 2, "Prior Arrears"),
                new("105", "2024-01025", "Evangelista, Rafael Jose", "BSBA", 14_250.00, 9_800.00, 24_050.00, 2, "Payment Plan"),
                new("106", "2024-01184", "Fernandez, Alyssa Joy", "BSCS", 19_100.00, 0.00, 19_100.00, 1, "Current Due"),
                new("107", "2025-00219", "Gonzales, Kevin Paolo", "BSIT", 16_400.00, 0.00, 16_400.00, 1, "Current Due"),
                new("108", "2024-00956", "Hernandez, Sofia Nicole", "BSED", 11_850.00, 4_250.00, 16_100.00, 2, "Payment Plan"),
            ],
            ByMethod:
            [
                new("cash", "Cash", (int)Math.Round(412 * scale), Math.Round(periodVolume * 0.432), 43.2),
                new("gcash", "GCash", (int)Math.Round(268 * scale), Math.Round(periodVolume * 0.268), 26.8),
                new("bank_transfer", "Bank Transfer", (int)Math.Round(164 * scale), Math.Round(periodVolume * 0.194), 19.4),
                new("maya", "Maya", (int)Math.Round(74 * scale), Math.Round(periodVolume * 0.068), 6.8),
                new("card", "Card / Check", (int)Math.Round(36 * scale), Math.Round(periodVolume * 0.038), 3.8),
            ],
            ByCategory:
            [
                new("tuition", "Tuition & Assessment", (int)Math.Round(688 * scale), Math.Round(periodVolume * 0.842), 84.2),
                new("tor", "Transcript of Records (TOR)", (int)Math.Round(96 * scale), Math.Round(periodVolume * 0.058), 5.8),
                new("certification", "Certifications & Good Moral", (int)Math.Round(78 * scale), Math.Round(periodVolume * 0.041), 4.1),
                new("id_replacement", "ID Replacement & Cards", (int)Math.Round(52 * scale), Math.Round(periodVolume * 0.031), 3.1),
                new("campus_store", "Campus Store & Uniforms", (int)Math.Round(40 * scale), Math.Round(periodVolume * 0.028), 2.8),
            ],
            ByCashier:
            [
                new("2", "Maria Cruz", (int)Math.Round(394 * scale), Math.Round(periodVolume * 0.428), 42.8),
                new("3", "Roberto Lim", (int)Math.Round(276 * scale), Math.Round(periodVolume * 0.304), 30.4),
                new("6", "Ana Santos", (int)Math.Round(168 * scale), Math.Round(periodVolume * 0.172), 17.2),
                new("8", "Carlo Reyes", (int)Math.Round(116 * scale), Math.Round(periodVolume * 0.096), 9.6),
            ]);
    }

    private AcademicCensusReportDto BuildPreviewAcademicCensusReport()
    {
        return new AcademicCensusReportDto(
            PeriodLabel: _session.ActiveTermDisplay,
            GeneratedAt: DateTimeOffset.Now.ToString("O"),
            Summary: new AcademicCensusSummaryDto(
                TotalEnrolled: 1248,
                PreviousSemesterCount: 1152,
                TotalPrograms: 6,
                TotalClasses: 158,
                PublishedClasses: 124,
                UnassignedClasses: 6,
                WaitlistedCount: 19,
                DataQualityScore: 94.6),
            ProgramMatrix:
            [
                new("BSCS", "BS Computer Science", Year1: 96, Year2: 84, Year3: 74, Year4: 66, Male: 198, Female: 122, Total: 320),
                new("BSIT", "BS Information Technology", Year1: 92, Year2: 78, Year3: 68, Year4: 62, Male: 184, Female: 116, Total: 300),
                new("BSA", "BS Accountancy", Year1: 62, Year2: 54, Year3: 48, Year4: 44, Male: 68, Female: 140, Total: 208),
                new("BSBA", "BS Business Administration", Year1: 50, Year2: 46, Year3: 42, Year4: 38, Male: 76, Female: 100, Total: 176),
                new("BSEE", "BS Electrical Engineering", Year1: 40, Year2: 36, Year3: 30, Year4: 26, Male: 102, Female: 30, Total: 132),
                new("BSED", "Bachelor of Secondary Education", Year1: 34, Year2: 30, Year3: 26, Year4: 22, Male: 34, Female: 78, Total: 112),
            ],
            FacultyLoadRows:
            [
                new("Prof. Rafael Navarro", "Computer Studies", ClassesCount: 6, PublishedCount: 6, PendingCount: 0, Status: "Complete"),
                new("Dr. Clarissa Mendoza", "Computer Studies", ClassesCount: 5, PublishedCount: 5, PendingCount: 0, Status: "Complete"),
                new("Engr. Victoriano Tan", "Electrical Engineering", ClassesCount: 6, PublishedCount: 5, PendingCount: 1, Status: "In Progress"),
                new("CPA Marisol Villanueva", "Accountancy & Finance", ClassesCount: 5, PublishedCount: 5, PendingCount: 0, Status: "Complete"),
                new("Prof. Gabriel Soriano", "Business Administration", ClassesCount: 6, PublishedCount: 4, PendingCount: 2, Status: "In Progress"),
                new("Dr. Teresita Bautista", "Teacher Education", ClassesCount: 5, PublishedCount: 4, PendingCount: 1, Status: "In Progress"),
                new("Prof. Leandro Aquino", "Information Technology", ClassesCount: 6, PublishedCount: 3, PendingCount: 3, Status: "Pending"),
                new("Engr. Noel Panganiban", "Electrical Engineering", ClassesCount: 4, PublishedCount: 1, PendingCount: 3, Status: "Overdue"),
            ],
            DataQuality: BuildPreviewDataQuality());
    }

    private ConsolidatedReportDto BuildPreviewConsolidatedReport(List<int>? selectedSchoolIds)
    {
        var allRows = new List<DashboardCampusRowDto>
        {
            new(1, "School of Arts & Sciences", "SAS", Enrollments: 564, Students: 590, Courses: 14),
            new(2, "College of Engineering", "COE", Enrollments: 412, Students: 428, Courses: 11),
            new(3, "School of Business", "SBA", Enrollments: 272, Students: 294, Courses: 8),
        };

        var available = allRows
            .Select(r => new ConsolidatedSchoolOptionDto(r.SchoolId, r.Name, r.Code))
            .ToList();

        var filtered = selectedSchoolIds is { Count: > 0 }
            ? allRows.Where(r => selectedSchoolIds.Contains(r.SchoolId)).ToList()
            : allRows;

        return new ConsolidatedReportDto(
            SchoolYear: _session.Context?.SchoolYearString ?? "2025 - 2026",
            Semester: _session.Context?.Semester ?? 1,
            PeriodLabel: _session.ActiveTermDisplay,
            GeneratedAt: DateTimeOffset.Now.ToString("O"),
            Rows: filtered,
            Totals: new ConsolidatedTotalsDto(
                Schools: filtered.Count,
                Enrollments: filtered.Sum(r => r.Enrollments),
                Students: filtered.Sum(r => r.Students)),
            AvailableSchools: available);
    }

    private static DashboardDataQualityDto BuildPreviewDataQuality() =>
        new(
            TotalRecords: 1248,
            ScorePercent: 94.6,
            MissingSexCount: 9,
            UnclassifiedIntakeCount: 15,
            PendingDocumentsCount: 27,
            PendingCredentialsCount: 16,
            Issues:
            [
                new("Pending Admission Documents (PSA / Form 138)", 27, "warning"),
                new("Unverified Transfer Credentials", 16, "info"),
                new("Unclassified Student Intake Type", 15, "info"),
                new("Missing Sex / Gender Field (CHED Required)", 9, "danger"),
            ]);

    private static List<ReportDefinitionDto> BuildRegulatoryReportDefinitions(bool available, string? unavailableReason) =>
    [
        new(
            Key: "ched_enrollment_list",
            Title: "CHED Enrollment List (Form B)",
            Description: "Official per-term enrolled student roster with program, year level, sex, units, and subjects enrolled.",
            Category: "regulatory",
            Agency: "CHED",
            Format: "XLSX / CSV",
            Delivery: "async",
            Available: available,
            UnavailableReason: unavailableReason),
        new(
            Key: "ched_promotional_report",
            Title: "CHED Promotional Report (Form 19)",
            Description: "End-of-term student academic standing, final grades, earned units, and GWA summary.",
            Category: "regulatory",
            Agency: "CHED",
            Format: "XLSX / CSV",
            Delivery: "async",
            Available: available,
            UnavailableReason: unavailableReason),
        new(
            Key: "ched_faculty_profile",
            Title: "CHED Faculty Profile & Load (Form E-5)",
            Description: "Active teaching personnel roster, highest degree earned, specialization, and teaching unit load.",
            Category: "regulatory",
            Agency: "CHED",
            Format: "XLSX / CSV",
            Delivery: "async",
            Available: available,
            UnavailableReason: unavailableReason),
        new(
            Key: "ched_graduates_list",
            Title: "CHED List of Graduates (Form IX)",
            Description: "Degree-conferred candidates with Special Order reference, major, honors, and graduation date.",
            Category: "regulatory",
            Agency: "CHED",
            Format: "XLSX / CSV",
            Delivery: "async",
            Available: available,
            UnavailableReason: unavailableReason),
    ];

    private static List<ReportDefinitionDto> BuildFinancialReportDefinitions() =>
    [
        new(
            Key: "financial_audit_pack",
            Title: "Financial & Cashier Audit Pack",
            Description: "Complete institutional financial standing, AR aging register, payment channels, and cashier leaderboard.",
            Category: "financial",
            Agency: "Internal Audit",
            Format: "PDF / CSV",
            Delivery: "instant",
            Available: true),
        new(
            Key: "ar_aging_register",
            Title: "Accounts Receivable & Arrears Aging",
            Description: "Student ledger balances split between current-term collectibles and prior-semester arrears.",
            Category: "financial",
            Agency: "Bursar / Accounting",
            Format: "PDF / CSV",
            Delivery: "instant",
            Available: true),
        new(
            Key: "cashier_collection_summary",
            Title: "Cashier & Channel Collection Mix",
            Description: "Reconciled receipts grouped by payment method, charge category, and cashier posting volume.",
            Category: "financial",
            Agency: "Treasury",
            Format: "PDF / CSV",
            Delivery: "instant",
            Available: true),
    ];

    private static List<ReportDefinitionDto> BuildAcademicReportDefinitions() =>
    [
        new(
            Key: "academic_census_pack",
            Title: "Academic & Registrar Census Pack",
            Description: "Program enrollment matrix across Years 1-4, sex disaggregation, faculty grade compliance, and CHED quality.",
            Category: "academic",
            Agency: "Registrar / VPAA",
            Format: "PDF / CSV",
            Delivery: "instant",
            Available: true),
        new(
            Key: "faculty_grade_compliance",
            Title: "Faculty Grade Publication Compliance",
            Description: "Instructor-level tracking of assigned sections, published grade sheets, and pending submissions.",
            Category: "academic",
            Agency: "Dean's Office",
            Format: "PDF / CSV",
            Delivery: "instant",
            Available: true),
    ];

    private static List<ReportDefinitionDto> BuildExecutiveReportDefinitions() =>
    [
        new(
            Key: "consolidated_campus_pack",
            Title: "Multi-Campus Consolidated Rollup",
            Description: "Cross-campus institutional comparison of enrollments, active students, and offered programs.",
            Category: "executive",
            Agency: "Executive Board",
            Format: "PDF / CSV",
            Delivery: "instant",
            Available: true),
    ];

    // --- Stateful Preview Export Queue Management ---

    private static List<ActiveExportJobDto> EnsurePreviewJobsUnlocked()
    {
        if (_previewJobs is not null)
        {
            return _previewJobs;
        }

        var now = DateTimeOffset.Now;
        _previewJobs =
        [
            new ActiveExportJobDto(
                Id: "demo-job-1001",
                Type: "ched_enrollment_list",
                Title: "CHED Enrollment List (Form B) — SY 2025-2026 1st Sem",
                Status: "completed",
                Stage: "Archive ready for download",
                Percentage: 100,
                Message: "1,248 student records validated and packaged.",
                DownloadUrl: "/administrators/reports/exports/demo-job-1001/download",
                ApiDownloadUrl: "/api/v1/admin/reports/exports/demo-job-1001/download",
                Actions: new ActiveExportJobActionsDto(CanCancel: false, CanRetry: false, CanDismiss: true, CanDownload: true),
                Error: null,
                CreatedAt: now.AddMinutes(-18).ToString("O"),
                CompletedAt: now.AddMinutes(-16).ToString("O")),
            new ActiveExportJobDto(
                Id: "demo-job-1002",
                Type: "ched_promotional_report",
                Title: "CHED Promotional Report (Form 19) — SY 2025-2026 1st Sem",
                Status: "processing",
                Stage: "Compiling student grade sheets (842 / 1,248)",
                Percentage: 68,
                Message: "Evaluating term GWA and unit credits.",
                DownloadUrl: null,
                ApiDownloadUrl: null,
                Actions: new ActiveExportJobActionsDto(CanCancel: true, CanRetry: false, CanDismiss: false, CanDownload: false),
                Error: null,
                CreatedAt: now.AddMinutes(-4).ToString("O"),
                CompletedAt: null),
            new ActiveExportJobDto(
                Id: "demo-job-1003",
                Type: "ched_faculty_profile",
                Title: "CHED Faculty Profile & Load (Form E-5)",
                Status: "failed",
                Stage: "Pre-export compliance check failed",
                Percentage: 42,
                Message: "Missing required CHED faculty credentials.",
                DownloadUrl: null,
                ApiDownloadUrl: null,
                Actions: new ActiveExportJobActionsDto(CanCancel: false, CanRetry: true, CanDismiss: true, CanDownload: false),
                Error: new ActiveExportJobErrorDto(
                    Code: "MISSING_FACULTY_DEGREE",
                    Summary: "3 faculty records are missing CHED highest degree classification."),
                CreatedAt: now.AddMinutes(-35).ToString("O"),
                CompletedAt: now.AddMinutes(-34).ToString("O")),
        ];

        return _previewJobs;
    }

    private static List<ActiveExportJobDto> GetPreviewJobsSnapshot()
    {
        lock (PreviewJobsLock)
        {
            return [.. EnsurePreviewJobsUnlocked()];
        }
    }

    private ActiveExportJobDto QueuePreviewJob(string reportKey, string? schoolYear, int? semester)
    {
        var id = $"demo-job-{Interlocked.Increment(ref _previewJobSequence)}";
        var baseTitle = reportKey.ToLowerInvariant() switch
        {
            "ched_enrollment_list" => "CHED Enrollment List (Form B)",
            "ched_promotional_report" => "CHED Promotional Report (Form 19)",
            "ched_faculty_profile" => "CHED Faculty Profile & Load (Form E-5)",
            "ched_graduates_list" => "CHED List of Graduates (Form IX)",
            _ => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(reportKey.Replace('_', ' ')),
        };

        var semLabel = semester switch
        {
            1 => "1st Sem",
            2 => "2nd Sem",
            3 => "Summer",
            _ => _session.Context?.SemesterLabel ?? "Current Term",
        };
        var syLabel = string.IsNullOrWhiteSpace(schoolYear) ? "2025 - 2026" : schoolYear;
        var now = DateTimeOffset.Now.ToString("O");

        var job = new ActiveExportJobDto(
            Id: id,
            Type: reportKey,
            Title: $"{baseTitle} — SY {syLabel} {semLabel}",
            Status: "completed",
            Stage: "Ready for download",
            Percentage: 100,
            Message: "Generated locally in Offline Preview mode.",
            DownloadUrl: $"/administrators/reports/exports/{id}/download",
            ApiDownloadUrl: $"/api/v1/admin/reports/exports/{id}/download",
            Actions: new ActiveExportJobActionsDto(CanCancel: false, CanRetry: false, CanDismiss: true, CanDownload: true),
            Error: null,
            CreatedAt: now,
            CompletedAt: now);

        lock (PreviewJobsLock)
        {
            var list = EnsurePreviewJobsUnlocked();
            list.Insert(0, job);
        }

        return job;
    }

    private static ActiveExportJobDto? MutatePreviewJob(string jobId, Func<ActiveExportJobDto, ActiveExportJobDto> transform)
    {
        lock (PreviewJobsLock)
        {
            var list = EnsurePreviewJobsUnlocked();
            var idx = list.FindIndex(j => string.Equals(j.Id, jobId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
            {
                return null;
            }

            var updated = transform(list[idx]);
            list[idx] = updated;
            return updated;
        }
    }

    private (byte[] Bytes, string FileName) BuildPreviewDownloadPayload(ActiveExportJobDto job)
    {
        var sb = new StringBuilder();
        var term = _session.ActiveTermDisplay;
        var school = _session.ActiveSchoolDisplay;
        var stamp = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        void AppendCsvLine(params string?[] cells)
        {
            for (var i = 0; i < cells.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(ReportingStudioHelper.SanitizeCsvCell(cells[i]));
            }
            sb.Append("\r\n");
        }

        var jobType = (job.Type ?? string.Empty).Trim().ToLowerInvariant();
        if (jobType.Contains("faculty", StringComparison.Ordinal))
        {
            AppendCsvLine("Institution", school, "Term", term, "Report", job.Title);
            AppendCsvLine();
            AppendCsvLine("Faculty Name", "Department", "Highest Degree", "Employment Status", "Assigned Classes", "Teaching Units");
            AppendCsvLine("Prof. Rafael Navarro", "Computer Studies", "MS Computer Science", "Full-Time", "6", "18");
            AppendCsvLine("Dr. Clarissa Mendoza", "Computer Studies", "PhD Information Technology", "Full-Time", "5", "15");
            AppendCsvLine("Engr. Victoriano Tan", "Electrical Engineering", "MEng Electrical Engineering", "Full-Time", "6", "18");
            AppendCsvLine("CPA Marisol Villanueva", "Accountancy & Finance", "MBA / CPA", "Full-Time", "5", "15");
        }
        else if (jobType.Contains("promotional", StringComparison.Ordinal))
        {
            AppendCsvLine("Institution", school, "Term", term, "Report", job.Title);
            AppendCsvLine();
            AppendCsvLine("Student Number", "Student Name", "Program", "Year Level", "Units Enrolled", "Units Earned", "GWA", "Remarks");
            AppendCsvLine("2022-00148", "Alvarez, Miguel Antonio", "BSCS", "4", "21", "21", "1.45", "Promoted");
            AppendCsvLine("2023-00412", "Bautista, Clarisse Mae", "BSA", "3", "24", "24", "1.62", "Promoted");
            AppendCsvLine("2023-00781", "De Leon, Patricia Anne", "BSIT", "3", "21", "21", "1.78", "Promoted");
            AppendCsvLine("2024-01025", "Evangelista, Rafael Jose", "BSBA", "2", "18", "18", "2.05", "Promoted");
        }
        else if (jobType.Contains("graduate", StringComparison.Ordinal))
        {
            AppendCsvLine("Institution", school, "Term", term, "Report", job.Title);
            AppendCsvLine();
            AppendCsvLine("Student Number", "Graduate Name", "Sex", "Degree Program", "Latin Honors", "Date Conferred");
            AppendCsvLine("2021-00019", "Del Rosario, Camille Andrea", "Female", "BS Computer Science", "Magna Cum Laude", "2026-05-22");
            AppendCsvLine("2021-00084", "Mendoza, Gabriel Lorenzo", "Male", "BS Accountancy", "Cum Laude", "2026-05-22");
            AppendCsvLine("2021-00112", "Ramos, Janine Patricia", "Female", "BS Information Technology", "None", "2026-05-22");
        }
        else
        {
            AppendCsvLine("Institution", school, "Term", term, "Report", job.Title);
            AppendCsvLine();
            AppendCsvLine("Student Number", "Last Name", "First Name", "Sex", "Program Code", "Year Level", "Units", "Status");
            AppendCsvLine("2022-00148", "Alvarez", "Miguel Antonio", "Male", "BSCS", "4", "21", "Enrolled");
            AppendCsvLine("2023-00412", "Bautista", "Clarisse Mae", "Female", "BSA", "3", "24", "Enrolled");
            AppendCsvLine("2022-00309", "Castillo", "Jericho Luis", "Male", "BSEE", "4", "18", "Enrolled");
            AppendCsvLine("2023-00781", "De Leon", "Patricia Anne", "Female", "BSIT", "3", "21", "Enrolled");
            AppendCsvLine("2024-01025", "Evangelista", "Rafael Jose", "Male", "BSBA", "2", "18", "Enrolled");
            AppendCsvLine("2024-01184", "Fernandez", "Alyssa Joy", "Female", "BSCS", "2", "21", "Enrolled");
        }

        var safeStem = ReportingStudioHelper.SanitizeFileName(
            string.IsNullOrWhiteSpace(job.Type) ? job.Title : job.Type,
            "ched_export");
        var fileName = ReportingStudioHelper.SanitizeFileName($"KoAkademy_{safeStem}_{stamp}.csv", $"export_{stamp}.csv");

        var preamble = Utf8Bom.GetPreamble();
        var body = Utf8Bom.GetBytes(sb.ToString());
        var payload = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, payload, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, payload, preamble.Length, body.Length);

        return (payload, fileName);
    }

    // --- Shared HTTP & Helper Utilities ---

    private async Task<ApiResult<T>> SendGetAsync<T>(string relativePath, JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<T>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(HttpMethod.Get, relativePath);
            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                return ApiResult<T>.Failure(
                    ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, $"Server returned HTTP {(int)response.StatusCode}."),
                    status: response.StatusCode);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var data = await JsonSerializer.DeserializeAsync(stream, typeInfo, ct);
            return data is not null
                ? ApiResult<T>.Success(data, response.StatusCode)
                : ApiResult<T>.Failure("Empty response from server.", status: response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApiResult<T>.Failure(ApiErrorParser.DescribeTransportException(ex, "load reporting data"));
        }
    }

    private async Task<ApiResult<ActiveExportJobDto>> SendJobActionAsync(
        HttpMethod method,
        string relativePath,
        string actionDescription,
        string fallbackStatus,
        string jobId,
        CancellationToken ct)
    {
        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<ActiveExportJobDto>.Failure("Not authenticated.");
        }

        try
        {
            using var request = CreateRequest(method, relativePath);
            using var response = await _httpClient.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                return ApiResult<ActiveExportJobDto>.Failure(
                    ApiErrorParser.ExtractErrorMessage(body, response.StatusCode, $"Could not {actionDescription}."),
                    status: response.StatusCode);
            }

            if (!string.IsNullOrWhiteSpace(body))
            {
                var env = JsonSerializer.Deserialize(body, AdminReportingJsonContext.Default.ActiveJobSingleEnvelope);
                var job = env?.ResolveJob();
                if (job is not null)
                {
                    return ApiResult<ActiveExportJobDto>.Success(job, response.StatusCode);
                }
            }

            return ApiResult<ActiveExportJobDto>.Success(
                new ActiveExportJobDto(
                    Id: jobId,
                    Title: "Export Job",
                    Status: fallbackStatus,
                    Message: $"Job {fallbackStatus}."),
                response.StatusCode);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ApiResult<ActiveExportJobDto>.Failure(
                ApiErrorParser.DescribeTransportException(ex, actionDescription));
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePath)
    {
        var uri = new Uri($"{_session.ActiveServer!.BaseUrl.TrimEnd('/')}{relativePath}");
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        AttachContextHeaders(request);
        return request;
    }

    private void AttachContextHeaders(HttpRequestMessage request)
    {
        request.Headers.Add("X-KoAkademy-Client", "windows-desktop");

        var ctx = _session.Context;
        if (ctx?.CurrentSchoolId is > 0)
        {
            request.Headers.Add("X-KoAkademy-School", ctx.CurrentSchoolId.Value.ToString(CultureInfo.InvariantCulture));
        }

        if (ctx?.SchoolYearStart is > 0)
        {
            request.Headers.Add("X-KoAkademy-School-Year", ctx.SchoolYearStart.ToString(CultureInfo.InvariantCulture));
        }

        if (ctx?.Semester is > 0)
        {
            request.Headers.Add("X-KoAkademy-Semester", ctx.Semester.ToString(CultureInfo.InvariantCulture));
        }
    }

    private void MarkOfflineCacheFallback(DateTimeOffset? cachedAtUtc)
    {
        _session.ConnectionState = ConnectionState.Offline;
        _session.StatusMessage = cachedAtUtc.HasValue
            ? $"Showing offline report cache from {cachedAtUtc.Value.LocalDateTime:h:mm tt} — server unreachable."
            : "Showing offline cached report snapshot — server unreachable.";
    }

    private static string NormalizeRange(string? range) =>
        (range ?? "30d").Trim().ToLowerInvariant() switch
        {
            "7d" => "7d",
            "30d" => "30d",
            "90d" => "90d",
            "term" => "term",
            _ => "30d",
        };

    private static double RangeMultiplier(string range) => range switch
    {
        "7d" => 0.28,
        "90d" => 2.45,
        "term" => 3.10,
        _ => 1.0,
    };

    private static bool IsUnsupportedEndpointStatus(HttpStatusCode? status) =>
        status is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed;

    private static string InferFileExtension(string contentType)
    {
        var lower = contentType.ToLowerInvariant();
        if (lower.Contains("spreadsheetml", StringComparison.Ordinal) || lower.Contains("excel", StringComparison.Ordinal))
        {
            return ".xlsx";
        }

        if (lower.Contains("csv", StringComparison.Ordinal))
        {
            return ".csv";
        }

        if (lower.Contains("pdf", StringComparison.Ordinal))
        {
            return ".pdf";
        }

        if (lower.Contains("zip", StringComparison.Ordinal))
        {
            return ".zip";
        }

        return ".bin";
    }

    private static string BuildQuery(params (string Key, string? Value)[] parameters)
    {
        var parts = parameters
            .Where(p => !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!.Trim())}")
            .ToList();

        return parts.Count == 0 ? string.Empty : "?" + string.Join("&", parts);
    }
}
