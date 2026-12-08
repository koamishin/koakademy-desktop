using System.Text.Json.Serialization;

namespace KoAkademyDesktop.Core.Models;

public sealed record ProfileEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    [property: JsonPropertyName("data")] ProfilePayloadDto? Data);

public sealed record ProfilePayloadDto(
    [property: JsonPropertyName("user")] ProfileUserDto? User,
    [property: JsonPropertyName("faculty")] ProfileFacultyDto? Faculty,
    [property: JsonPropertyName("mfa")] MfaSummaryDto? Mfa);

public sealed record ProfileUserDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    [property: JsonPropertyName("phone")] string? Phone,
    [property: JsonPropertyName("address")] string? Address,
    [property: JsonPropertyName("city")] string? City,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("country")] string? Country,
    [property: JsonPropertyName("postal_code")] string? PostalCode,
    [property: JsonPropertyName("bio")] string? Bio,
    [property: JsonPropertyName("website")] string? Website,
    [property: JsonPropertyName("department")] string? Department,
    [property: JsonPropertyName("position")] string? Position);

public sealed record ProfileFacultyDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("faculty_id_number")] string? FacultyIdNumber,
    [property: JsonPropertyName("department")] string? Department,
    [property: JsonPropertyName("office_hours")] string? OfficeHours,
    [property: JsonPropertyName("biography")] string? Biography);

public sealed record MfaSummaryDto(
    [property: JsonPropertyName("security_two_factor_enabled")] bool SecurityTwoFactorEnabled,
    [property: JsonPropertyName("requires_two_factor_challenge")] bool RequiresTwoFactorChallenge,
    [property: JsonPropertyName("has_password")] bool HasPassword,
    [property: JsonPropertyName("authenticator_app")] MfaAppStateDto? AuthenticatorApp,
    [property: JsonPropertyName("email_authentication")] MfaEmailStateDto? EmailAuthentication,
    [property: JsonPropertyName("passkeys")] MfaPasskeysStateDto? Passkeys,
    [property: JsonPropertyName("configured_methods_count")] int ConfiguredMethodsCount);

public sealed record MfaAppStateDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("recovery_codes_count")] int RecoveryCodesCount);

public sealed record MfaEmailStateDto(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("email")] string? Email);

public sealed record MfaPasskeysStateDto(
    [property: JsonPropertyName("supported")] bool Supported,
    [property: JsonPropertyName("count")] int Count);

public sealed record UpdateProfileRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("phone")] string? Phone = null,
    [property: JsonPropertyName("address")] string? Address = null,
    [property: JsonPropertyName("city")] string? City = null,
    [property: JsonPropertyName("state")] string? State = null,
    [property: JsonPropertyName("country")] string? Country = null,
    [property: JsonPropertyName("postal_code")] string? PostalCode = null,
    [property: JsonPropertyName("bio")] string? Bio = null,
    [property: JsonPropertyName("website")] string? Website = null);

public sealed record ChangePasswordRequest(
    [property: JsonPropertyName("current_password")] string CurrentPassword,
    [property: JsonPropertyName("password")] string Password,
    [property: JsonPropertyName("password_confirmation")] string PasswordConfirmation);

public sealed record MfaToggleRequest(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("password")] string? Password = null);

public sealed record MfaAppSetupEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("data")] MfaAppSetupData? Data);

public sealed record MfaAppSetupData(
    [property: JsonPropertyName("setup_id")] string SetupId,
    [property: JsonPropertyName("secret")] string Secret,
    [property: JsonPropertyName("otpauth_uri")] string OtpauthUri,
    [property: JsonPropertyName("qr_code")] string? QrCode,
    [property: JsonPropertyName("expires_at")] string? ExpiresAt);

public sealed record MfaAppConfirmRequest(
    [property: JsonPropertyName("setup_id")] string SetupId,
    [property: JsonPropertyName("code")] string Code);

public sealed record MfaPasswordOnlyRequest(
    [property: JsonPropertyName("password")] string? Password = null);

public sealed record MfaActionEnvelope(
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("recovery_codes")] List<string>? RecoveryCodes,
    [property: JsonPropertyName("data")] MfaSummaryDto? Data);

public sealed record ActiveTokenDto(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("abilities")] List<string>? Abilities,
    [property: JsonPropertyName("last_used_at")] string? LastUsedAt,
    [property: JsonPropertyName("expires_at")] string? ExpiresAt,
    [property: JsonPropertyName("created_at")] string? CreatedAt);

public sealed record ActiveTokenListEnvelope(
    [property: JsonPropertyName("data")] List<ActiveTokenDto>? Data);

public sealed record SimpleApiMessageEnvelope(
    [property: JsonPropertyName("message")] string? Message);

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProfileEnvelope))]
[JsonSerializable(typeof(ProfilePayloadDto))]
[JsonSerializable(typeof(ProfileUserDto))]
[JsonSerializable(typeof(ProfileFacultyDto))]
[JsonSerializable(typeof(MfaSummaryDto))]
[JsonSerializable(typeof(MfaAppStateDto))]
[JsonSerializable(typeof(MfaEmailStateDto))]
[JsonSerializable(typeof(MfaPasskeysStateDto))]
[JsonSerializable(typeof(UpdateProfileRequest))]
[JsonSerializable(typeof(ChangePasswordRequest))]
[JsonSerializable(typeof(MfaToggleRequest))]
[JsonSerializable(typeof(MfaAppSetupEnvelope))]
[JsonSerializable(typeof(MfaAppSetupData))]
[JsonSerializable(typeof(MfaAppConfirmRequest))]
[JsonSerializable(typeof(MfaPasswordOnlyRequest))]
[JsonSerializable(typeof(MfaActionEnvelope))]
[JsonSerializable(typeof(ActiveTokenDto))]
[JsonSerializable(typeof(ActiveTokenListEnvelope))]
[JsonSerializable(typeof(SimpleApiMessageEnvelope))]
public sealed partial class ProfileAccountJsonContext : JsonSerializerContext;
