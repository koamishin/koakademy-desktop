using System.Text.Json.Serialization;
using KoAkademyDesktop.Core.Branding;

namespace KoAkademyDesktop.Core.Models;

public sealed record ServerProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "Local Development";
    public string BaseUrl { get; init; } = "http://127.0.0.1:8000";
    public string EnvironmentTag { get; init; } = string.Empty;
    public string? LastEmail { get; init; }
    public int? LastSchoolId { get; init; }
    public string? BrandingAppName { get; init; }
    public string? BrandingShortName { get; init; }
    public string? BrandingLogoUrl { get; init; }
    public string? BrandingThemeColor { get; init; }
    public string? CachedIconPngPath { get; init; }
    public string? CachedIconIcoPath { get; init; }
    public DateTimeOffset? BrandingFetchedAtUtc { get; init; }
    public string? PinnedSpkiSha256 { get; init; }
    public DateTimeOffset? CertificatePinnedAtUtc { get; init; }

    [JsonIgnore]
    public string EffectiveAppName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(BrandingAppName))
            {
                return BrandingAppName.Trim();
            }

            if (!string.IsNullOrWhiteSpace(Name)
                && !string.Equals(Name.Trim(), "Local Development", StringComparison.OrdinalIgnoreCase))
            {
                return Name.Trim();
            }

            return BrandConfig.AppName;
        }
    }
}

public enum AppThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2,
}

public enum AppDensityPreference
{
    Comfortable = 0,
    Compact = 1,
}

public enum ConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Syncing = 3,
    Offline = 4,
    DemoPreview = 5,
}

public sealed record AppPreferences
{
    public AppThemePreference Theme { get; init; } = AppThemePreference.System;
    public AppDensityPreference Density { get; init; } = AppDensityPreference.Comfortable;
    public string AccentPreset { get; init; } = "System";
    public string? ActiveServerProfileId { get; init; }
    public string? DefaultServerProfileId { get; init; }
    public bool IsDefaultServerLocked { get; init; }
    public bool KeepSessionSignedIn { get; init; } = true;
    public bool RequireWindowsHelloOnLaunch { get; init; }
    public int AutoLockIdleMinutes { get; init; }
    public bool MinimizeToTray { get; init; }
    public string? DefaultReceiptPrinter { get; init; }
    public string? DefaultDocumentPrinter { get; init; }
    public string? DefaultCardPrinter { get; init; }
    public string? DefaultCardForm { get; init; }
    public int ReceiptPaperWidthMm { get; init; } = 80;
    public bool OpenCashDrawerOnCashPayment { get; init; }
    public bool SilentPrintDocuments { get; init; } = true;
    public Dictionary<string, AssessmentPdfSettings>? EnrollmentAssessmentSettings { get; init; }
    public Dictionary<string, CashierDeskSettings>? CashierDeskSettingsByScope { get; init; }
    public bool AutoPrintReceiptOnPayment { get; init; } = true;
    public bool EnableGlobalBarcodeScanner { get; init; } = true;
    public bool EnableDesktopNotifications { get; init; } = true;
    public bool AutoCheckUpdates { get; init; } = true;
    public string? SkippedUpdateVersion { get; init; }
    public DateTimeOffset? LastUpdateCheckUtc { get; init; }
    public bool RequireHttpsForRemoteServers { get; init; } = true;
    public bool EnableCertificatePinning { get; init; } = true;
    public bool EncryptLocalCacheWithDpapi { get; init; } = true;
    public string? WorkstationDeviceId { get; init; }
    public string? CounterWindowLabel { get; init; }
    public string? ReceiptCashierDisplayName { get; init; }
    public bool MatchInstitutionAccentColor { get; init; } = BrandConfig.IsWhiteLabelBuild;
    public string BackdropMaterial { get; init; } = "Mica"; // "Mica" | "MicaAlt" | "Acrylic" | "Solid"
    public int TextScalePercent { get; init; } = 100; // 95 | 100 | 110 | 120
    public bool ReduceAnimations { get; init; }
    public string StartupLandingRoute { get; init; } = "overview"; // "overview" | "finance" | "enrollments" | "enrollments.create" | "students" | "restore_tabs"
    public bool RememberOpenTabs { get; init; } = true;
    public List<string>? SavedTabRoutes { get; init; }
    public string SidebarMode { get; init; } = "Auto"; // "Auto" | "Expanded" | "Compact"
    public string DefaultEnrollmentsView { get; init; } = "table"; // "table" | "board"
    public string DefaultFinanceTab { get; init; } = "pos"; // "pos" | "requests" | "payments"
    public bool Use24HourClock { get; init; }
    public bool EnableCounterSoundCues { get; init; } = true;
}

// --- Auth DTOs ---

public sealed record LoginRequest(
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("password")] string Password,
    [property: JsonPropertyName("device_name")] string DeviceName);

public sealed record SendEmailChallengeRequest(
    [property: JsonPropertyName("challenge_id")] string ChallengeId);

public sealed record VerifyChallengeRequest(
    [property: JsonPropertyName("challenge_id")] string ChallengeId,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("recovery_code")] string? RecoveryCode = null,
    [property: JsonPropertyName("device_name")] string? DeviceName = null);

public sealed record SocialExchangeRequest(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("code_verifier")] string CodeVerifier,
    [property: JsonPropertyName("device_name")] string DeviceName);

public sealed record AuthMethodsEnvelope(
    [property: JsonPropertyName("data")] AuthMethodsData? Data);

public sealed record AuthMethodsData(
    [property: JsonPropertyName("passkeys")] bool Passkeys,
    [property: JsonPropertyName("social")] SocialMethodsData? Social);

public sealed record SocialMethodsData(
    [property: JsonPropertyName("providers")] List<SocialProviderOptionDto>? Providers);

public sealed record SocialProviderOptionDto(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("redirect_url")] string? RedirectUrl);

public sealed record MfaStatusEnvelope(
    [property: JsonPropertyName("data")] MfaStatusData? Data);

public sealed record MfaStatusData(
    [property: JsonPropertyName("security_two_factor_enabled")] bool SecurityTwoFactorEnabled,
    [property: JsonPropertyName("requires_two_factor_challenge")] bool RequiresTwoFactorChallenge,
    [property: JsonPropertyName("authenticator_app")] MfaAppStatusDto? AuthenticatorApp,
    [property: JsonPropertyName("email_authentication")] MfaEmailStatusDto? EmailAuthentication,
    [property: JsonPropertyName("passkeys")] MfaPasskeysStatusDto? Passkeys,
    [property: JsonPropertyName("configured_methods_count")] int ConfiguredMethodsCount);

public sealed record MfaAppStatusDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("recovery_codes_count")] int RecoveryCodesCount);

public sealed record MfaEmailStatusDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("email")] string? Email);

public sealed record MfaPasskeysStatusDto(
    [property: JsonPropertyName("supported")] bool Supported,
    [property: JsonPropertyName("count")] int Count);

public sealed record ApiErrorResponse(
    [property: JsonPropertyName("error")] bool Error,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("code")] string? Code);

public sealed record AuthTokenEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] AuthTokenData? Data);

public sealed record AuthTokenData(
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("token_type")] string? TokenType,
    [property: JsonPropertyName("expires_at")] string? ExpiresAt);

public sealed record MfaChallengeEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] MfaChallengeData? Data);

public sealed record MfaChallengeData(
    [property: JsonPropertyName("challenge_id")] string ChallengeId,
    [property: JsonPropertyName("methods")] List<string> Methods,
    [property: JsonPropertyName("email_code_sent")] bool EmailCodeSent,
    [property: JsonPropertyName("expires_at")] string? ExpiresAt);

// --- Desktop Bootstrap & Context DTOs ---

public sealed record DesktopBootstrapEnvelope(
    [property: JsonPropertyName("data")] DesktopBootstrapData? Data);

public sealed record DesktopBootstrapData(
    [property: JsonPropertyName("user")] DesktopUserDto User,
    [property: JsonPropertyName("branding")] DesktopBrandingDto Branding,
    [property: JsonPropertyName("context")] DesktopContextDto Context,
    [property: JsonPropertyName("desks")] List<DeskOptionDto> Desks,
    [property: JsonPropertyName("default_desk_id")] string? DefaultDeskId,
    [property: JsonPropertyName("modules")] DesktopModulesDto Modules,
    [property: JsonPropertyName("sidebar_counts")] SidebarCountsDto SidebarCounts,
    [property: JsonPropertyName("server_time")] string? ServerTime);

public sealed record DesktopUserDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("role_label")] string RoleLabel,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    [property: JsonPropertyName("can_access_all_organizations")] bool CanAccessAllOrganizations,
    [property: JsonPropertyName("permissions")] List<string> Permissions,
    [property: JsonPropertyName("department_id")] int? DepartmentId = null);

public sealed record DesktopBrandingDto(
    [property: JsonPropertyName("app_name")] string AppName,
    [property: JsonPropertyName("app_short_name")] string AppShortName,
    [property: JsonPropertyName("organization_name")] string OrganizationName,
    [property: JsonPropertyName("organization_short_name")] string OrganizationShortName,
    [property: JsonPropertyName("logo_url")] string? LogoUrl,
    [property: JsonPropertyName("theme_color")] string ThemeColor,
    [property: JsonPropertyName("currency")] string Currency,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("environment")] string Environment);

public sealed record DesktopContextDto(
    [property: JsonPropertyName("current_school_id")] int? CurrentSchoolId,
    [property: JsonPropertyName("current_school")] SchoolSummaryDto? CurrentSchool,
    [property: JsonPropertyName("accessible_schools")] List<SchoolSummaryDto> AccessibleSchools,
    [property: JsonPropertyName("semester")] int Semester,
    [property: JsonPropertyName("semester_label")] string SemesterLabel,
    [property: JsonPropertyName("school_year_start")] int SchoolYearStart,
    [property: JsonPropertyName("school_year_string")] string SchoolYearString,
    [property: JsonPropertyName("institution_semester")] int InstitutionSemester,
    [property: JsonPropertyName("institution_school_year_start")] int InstitutionSchoolYearStart,
    [property: JsonPropertyName("is_historical_term")] bool IsHistoricalTerm,
    [property: JsonPropertyName("available_semesters")] List<SemesterOptionDto> AvailableSemesters,
    [property: JsonPropertyName("available_school_years")] List<SchoolYearOptionDto> AvailableSchoolYears);

public sealed record SchoolSummaryDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("is_active")] bool IsActive,
    [property: JsonPropertyName("departments_count")] int DepartmentsCount = 0,
    [property: JsonPropertyName("users_count")] int UsersCount = 0)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(Code) ? Name : $"{Name} ({Code})";
}

public sealed record SemesterOptionDto(
    [property: JsonPropertyName("value")] int Value,
    [property: JsonPropertyName("label")] string Label);

public sealed record SchoolYearOptionDto(
    [property: JsonPropertyName("start_year")] int StartYear,
    [property: JsonPropertyName("label")] string Label);

public sealed record DeskOptionDto(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("url")] string? Url);

public sealed record DesktopModulesDto(
    [property: JsonPropertyName("library")] bool Library,
    [property: JsonPropertyName("inventory")] bool Inventory,
    [property: JsonPropertyName("cashier")] bool Cashier,
    [property: JsonPropertyName("announcements")] bool Announcements,
    [property: JsonPropertyName("medical_records")] bool MedicalRecords,
    [property: JsonPropertyName("notification_center")] bool NotificationCenter,
    [property: JsonPropertyName("enterprise_reporting")] bool EnterpriseReporting,
    [property: JsonPropertyName("ai_assistant")] bool AiAssistant);

public sealed record SidebarCountsDto(
    [property: JsonPropertyName("students")] int Students,
    [property: JsonPropertyName("enrollments")] int Enrollments,
    [property: JsonPropertyName("faculties")] int Faculties,
    [property: JsonPropertyName("users")] int Users,
    [property: JsonPropertyName("classes")] int Classes,
    [property: JsonPropertyName("rooms")] int Rooms,
    [property: JsonPropertyName("departments")] int Departments,
    [property: JsonPropertyName("unread_notifications")] int UnreadNotifications);

public sealed record UpdateContextRequest(
    [property: JsonPropertyName("school_id")] int? SchoolId = null,
    [property: JsonPropertyName("semester")] int? Semester = null,
    [property: JsonPropertyName("school_year_start")] int? SchoolYearStart = null);

public sealed record UpdateContextEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] UpdateContextData? Data);

public sealed record UpdateContextData(
    [property: JsonPropertyName("context")] DesktopContextDto Context,
    [property: JsonPropertyName("sidebar_counts")] SidebarCountsDto SidebarCounts,
    [property: JsonPropertyName("server_time")] string? ServerTime);

public sealed record PublicSettingsEnvelope(
    [property: JsonPropertyName("data")] PublicSettingsData? Data);

public sealed record PublicSettingsData(
    [property: JsonPropertyName("site_name")] string? SiteName,
    [property: JsonPropertyName("site_description")] string? SiteDescription,
    [property: JsonPropertyName("school_portal_title")] string? SchoolPortalTitle,
    [property: JsonPropertyName("theme_color")] string? ThemeColor,
    [property: JsonPropertyName("school_portal_logo")] string? SchoolPortalLogo = null,
    [property: JsonPropertyName("site_logo")] string? SiteLogo = null,
    [property: JsonPropertyName("logo_url")] string? LogoUrl = null,
    [property: JsonPropertyName("favicon")] string? Favicon = null,
    [property: JsonPropertyName("favicon_url")] string? FaviconUrl = null);

public sealed record MobileConfigEnvelope(
    [property: JsonPropertyName("institution")] MobileConfigInstitutionDto? Institution,
    [property: JsonPropertyName("server_version")] string? ServerVersion = null);

public sealed record MobileConfigInstitutionDto(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("short_name")] string? ShortName = null,
    [property: JsonPropertyName("logo_url")] string? LogoUrl = null,
    [property: JsonPropertyName("primary_color")] string? PrimaryColor = null);

// --- GitHub Releases Auto-Updater DTOs ---

public sealed record GitHubReleaseDto(
    [property: JsonPropertyName("tag_name")] string TagName,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("body")] string? Body,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("draft")] bool Draft,
    [property: JsonPropertyName("prerelease")] bool Prerelease,
    [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
    [property: JsonPropertyName("assets")] List<GitHubReleaseAssetDto>? Assets);

public sealed record GitHubReleaseAssetDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("browser_download_url")] string BrowserDownloadUrl,
    [property: JsonPropertyName("size")] long Size,
    [property: JsonPropertyName("content_type")] string? ContentType,
    [property: JsonPropertyName("digest")] string? Digest);

// --- Encrypted Persistent Session Storage DTOs ---

public sealed record SavedVaultTokenEntry(
    [property: JsonPropertyName("server_id")] string ServerId,
    [property: JsonPropertyName("base_url")] string? BaseUrl,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("saved_at_utc")] DateTimeOffset SavedAtUtc);

public sealed record SavedVaultStore(
    [property: JsonPropertyName("entries")] List<SavedVaultTokenEntry> Entries);

public sealed record SavedSessionSnapshot(
    [property: JsonPropertyName("server_id")] string ServerId,
    [property: JsonPropertyName("base_url")] string? BaseUrl,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("saved_at_utc")] DateTimeOffset SavedAtUtc,
    [property: JsonPropertyName("bootstrap")] DesktopBootstrapData Bootstrap);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(List<ServerProfile>))]
[JsonSerializable(typeof(AppPreferences))]
[JsonSerializable(typeof(SavedVaultTokenEntry))]
[JsonSerializable(typeof(SavedVaultStore))]
[JsonSerializable(typeof(SavedSessionSnapshot))]
[JsonSerializable(typeof(LoginRequest))]
[JsonSerializable(typeof(SendEmailChallengeRequest))]
[JsonSerializable(typeof(VerifyChallengeRequest))]
[JsonSerializable(typeof(SocialExchangeRequest))]
[JsonSerializable(typeof(AuthMethodsEnvelope))]
[JsonSerializable(typeof(MfaStatusEnvelope))]
[JsonSerializable(typeof(ApiErrorResponse))]
[JsonSerializable(typeof(AuthTokenEnvelope))]
[JsonSerializable(typeof(MfaChallengeEnvelope))]
[JsonSerializable(typeof(DesktopBootstrapEnvelope))]
[JsonSerializable(typeof(UpdateContextRequest))]
[JsonSerializable(typeof(UpdateContextEnvelope))]
[JsonSerializable(typeof(PublicSettingsEnvelope))]
[JsonSerializable(typeof(MobileConfigEnvelope))]
[JsonSerializable(typeof(MobileConfigInstitutionDto))]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(GitHubReleaseAssetDto))]
public sealed partial class DesktopJsonContext : JsonSerializerContext;
