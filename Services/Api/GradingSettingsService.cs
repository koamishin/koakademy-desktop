using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Api;

public sealed class GradingSettingsService
{
    private readonly HttpClient _httpClient;
    private readonly AppSessionContext _session;

    // Stateful demo preview backing store so Settings works offline/demo too.
    private static StudentGradeReleaseSettingsDto _previewReleaseSettings = new(
        RequireClearance: false,
        RequirePublish: true,
        AllowPartialPublish: true,
        EnforceGradeHolds: true);

    private static GradingPolicyConfigDto _previewGradingConfig = new(
        Name: "Default Grading Policy",
        InputType: "numeric",
        NumericMin: 0,
        NumericMax: 100,
        Direction: "higher_is_better",
        DecimalPlaces: 2,
        IncludeFailedInGwa: true,
        GwaFormula: "weighted_units",
        GwaSubjectDivisorBasis: "enrolled_subjects",
        GwaCalculationMetric: "numeric_grade",
        RetakeStrategy: "latest",
        IncludeCreditedInGwa: true,
        ZeroIsDropped: false,
        TreatIncompleteAs: "exclude",
        ExcludeZeroUnitSubjects: true,
        ExcludedKeywords: ["NSTP"],
        ExcludedSubjectIds: [],
        Bands:
        [
            new("pass", null, "Passing", 75, 100, "pass", null, "success", 0),
            new("fail", null, "Failing", 0, 74.99, "fail", null, "destructive", 1),
        ],
        Components:
        [
            new("prelim", "prelim", "Prelim", 30, true, 0),
            new("midterm", "midterm", "Midterm", 30, true, 1),
            new("final", "final", "Final", 40, true, 2),
        ],
        PolicyVersion: 1);

    public GradingSettingsService(HttpClient httpClient, AppSessionContext session)
    {
        _httpClient = httpClient;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
        _session = session;
    }

    public async Task<ApiResult<AdminGradingSettingsResponseDto>> GetSettingsAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<AdminGradingSettingsResponseDto>.Success(new AdminGradingSettingsResponseDto(
                GradingConfig: _previewGradingConfig,
                GradeReleaseSettings: _previewReleaseSettings,
                CoursesWithSubjects:
                [
                    new(1, "BSIT", "Bachelor of Science in Information Technology",
                    [
                        new(101, "GE-1", "Understanding the Self", 3, 1, 1),
                        new(102, "NSTP 1", "National Service Training Program 1", 3, 1, 1),
                        new(103, "PE 1", "Physical Fitness", 2, 1, 1),
                    ]),
                ],
                ActiveSchool: new GradingSettingsSchoolDto(1, _session.ActiveSchoolDisplay),
                CanUpdate: true));
        }

        return await SendAsync<object, AdminGradingSettingsResponseDto>(
            HttpMethod.Get,
            "/api/v1/admin/settings/grading",
            body: null,
            bodyTypeInfo: null,
            responseTypeInfo: GradingSettingsJsonContext.Default.AdminGradingSettingsResponseDto,
            ct);
    }

    public async Task<ApiResult<UpdateGradeReleaseSettingsResponseDto>> UpdateGradeReleaseSettingsAsync(
        UpdateGradeReleaseSettingsRequest payload,
        CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            _previewReleaseSettings = new StudentGradeReleaseSettingsDto(
                payload.RequireClearance,
                payload.RequirePublish,
                payload.AllowPartialPublish,
                payload.EnforceGradeHolds);
            StudentManagementService.InvalidateAllDetailCaches();
            return ApiResult<UpdateGradeReleaseSettingsResponseDto>.Success(
                new UpdateGradeReleaseSettingsResponseDto("Grade-release visibility settings updated.", _previewReleaseSettings));
        }

        var res = await SendAsync(
            HttpMethod.Put,
            "/api/v1/admin/settings/grading/grade-release",
            payload,
            GradingSettingsJsonContext.Default.UpdateGradeReleaseSettingsRequest,
            GradingSettingsJsonContext.Default.UpdateGradeReleaseSettingsResponseDto,
            ct);

        if (res.IsSuccess)
        {
            StudentManagementService.InvalidateAllDetailCaches();
        }

        return res;
    }

    public async Task<ApiResult<UpdateGradingPolicyResponseDto>> UpdateGradingPolicyAsync(
        GradingPolicyConfigDto policy,
        CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            _previewGradingConfig = policy with { PolicyVersion = (_previewGradingConfig.PolicyVersion ?? 0) + 1 };
            StudentManagementService.InvalidateAllDetailCaches();
            return ApiResult<UpdateGradingPolicyResponseDto>.Success(
                new UpdateGradingPolicyResponseDto("A new grading policy version has been published.", _previewGradingConfig));
        }

        var res = await SendAsync(
            HttpMethod.Put,
            "/api/v1/admin/settings/grading",
            policy,
            GradingSettingsJsonContext.Default.GradingPolicyConfigDto,
            GradingSettingsJsonContext.Default.UpdateGradingPolicyResponseDto,
            ct);

        if (res.IsSuccess)
        {
            StudentManagementService.InvalidateAllDetailCaches();
        }

        return res;
    }

    private async Task<ApiResult<TResponse>> SendAsync<TBody, TResponse>(
        HttpMethod method,
        string path,
        TBody? body,
        JsonTypeInfo<TBody>? bodyTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct)
    {
        if (!_session.IsAuthenticated || _session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<TResponse>.Failure("Sign in to configure grading and grade-release settings.", status: HttpStatusCode.Unauthorized);
        }

        var baseUrl = _session.ActiveServer.BaseUrl.TrimEnd('/');
        using var req = new HttpRequestMessage(method, $"{baseUrl}{path}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _session.AccessToken);
        if (_session.Context?.CurrentSchoolId is int schoolId && schoolId > 0)
        {
            req.Headers.TryAddWithoutValidation("X-School-Id", schoolId.ToString());
        }

        if (body is not null && bodyTypeInfo is not null)
        {
            var json = JsonSerializer.Serialize(body, bodyTypeInfo);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
            {
                var errorBody = await res.Content.ReadAsStringAsync(ct);
                var message = ApiErrorParser.ExtractErrorMessage(
                    errorBody,
                    res.StatusCode,
                    $"Grading settings request failed (HTTP {(int)res.StatusCode}).");
                if (res.StatusCode == HttpStatusCode.NotFound)
                {
                    message = "Your KoAkademy server needs to be updated to support desktop Grading & Grade Release configuration API (/api/v1/admin/settings/grading).";
                }
                return ApiResult<TResponse>.Failure(message, status: res.StatusCode);
            }

            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            var parsed = await JsonSerializer.DeserializeAsync(stream, responseTypeInfo, ct);
            if (parsed is null)
            {
                return ApiResult<TResponse>.Failure("Server returned an empty settings response.", status: res.StatusCode);
            }

            return ApiResult<TResponse>.Success(parsed, res.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return ApiResult<TResponse>.Failure("Request cancelled.");
        }
        catch (Exception ex)
        {
            return ApiResult<TResponse>.Failure($"Could not connect to server: {ex.Message}");
        }
    }
}
