using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Theming;
using Windows.Security.Credentials.UI;

namespace KoAkademyDesktop.Services.Auth;

public sealed class AuthSessionService
{
    private readonly KoAkademyApiClient _apiClient;
    private readonly CredentialVaultService _vault;
    private readonly ServerProfileService _profiles;
    private readonly DesktopSocialOAuthService _socialOAuth;
    private readonly AppBrandingService _brandingService;
    private readonly AppSessionContext _session;

    public AuthSessionService(
        KoAkademyApiClient apiClient,
        CredentialVaultService vault,
        ServerProfileService profiles,
        DesktopSocialOAuthService socialOAuth,
        AppBrandingService brandingService,
        AppSessionContext session)
    {
        _apiClient = apiClient;
        _vault = vault;
        _profiles = profiles;
        _socialOAuth = socialOAuth;
        _brandingService = brandingService;
        _session = session;
    }

    public async Task<bool> TryRestoreSavedSessionAsync(CancellationToken ct = default)
    {
        var server = _profiles.GetActiveProfile();
        var saved = _vault.RetrieveToken(server.Id);
        if (saved is null)
        {
            return false;
        }

        if (_profiles.Preferences.RequireWindowsHelloOnLaunch)
        {
            var verified = await VerifyWindowsHelloAsync($"Verify your identity to unlock {_brandingService.CurrentAppName}");
            if (!verified)
            {
                return false;
            }
        }

        _session.ConnectionState = ConnectionState.Connecting;
        _session.StatusMessage = $"Restoring session on {server.Name}...";

        var bootstrap = await _apiClient.GetBootstrapAsync(server.BaseUrl, saved.Value.Token, server.LastSchoolId, ct);
        if (!bootstrap.IsSuccess || bootstrap.Data is null)
        {
            if (bootstrap.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                _vault.ClearToken(server.Id);
            }

            _session.ConnectionState = ConnectionState.Disconnected;
            _session.StatusMessage = bootstrap.ErrorMessage ?? "Saved session expired";
            return false;
        }

        _session.ApplyBootstrap(bootstrap.Data, server, saved.Value.Token);
        _ = _brandingService.SyncFromBootstrapBrandingAsync(server, bootstrap.Data.Branding);
        return true;
    }

    public async Task<LoginOutcome> SignInAsync(
        ServerProfile server,
        string email,
        string password,
        bool rememberSession,
        CancellationToken ct = default)
    {
        _profiles.SetActiveProfile(server.Id);
        _session.ConnectionState = ConnectionState.Connecting;

        var outcome = await _apiClient.LoginAsync(server.BaseUrl, email, password, ct);
        if (outcome.RequiresMfa)
        {
            _session.ConnectionState = ConnectionState.Disconnected;
            return outcome;
        }

        if (!outcome.IsAuthenticated || string.IsNullOrWhiteSpace(outcome.Token))
        {
            _session.ConnectionState = ConnectionState.Disconnected;
            return outcome;
        }

        return await CompleteAuthenticatedBootstrapAsync(server, email, outcome.Token, rememberSession, ct);
    }

    public async Task<LoginOutcome> SignInWithSocialAsync(
        ServerProfile server,
        string providerKey,
        bool rememberSession,
        CancellationToken ct = default)
    {
        _profiles.SetActiveProfile(server.Id);
        _session.ConnectionState = ConnectionState.Connecting;

        var callback = await _socialOAuth.AuthorizeInBrowserAsync(server.BaseUrl, providerKey, ct);
        if (!callback.IsSuccess || string.IsNullOrWhiteSpace(callback.Code) || string.IsNullOrWhiteSpace(callback.CodeVerifier))
        {
            _session.ConnectionState = ConnectionState.Disconnected;
            return new LoginOutcome(
                IsAuthenticated: false,
                RequiresMfa: false,
                Message: callback.ErrorMessage ?? "Social sign-in did not complete.",
                ErrorCode: callback.IsCancelled ? "CANCELLED" : "SOCIAL_AUTH_FAILED");
        }

        var outcome = await _apiClient.ExchangeSocialCodeAsync(server.BaseUrl, callback.Code, callback.CodeVerifier, ct);
        if (outcome.RequiresMfa)
        {
            _session.ConnectionState = ConnectionState.Disconnected;
            return outcome;
        }

        if (!outcome.IsAuthenticated || string.IsNullOrWhiteSpace(outcome.Token))
        {
            _session.ConnectionState = ConnectionState.Disconnected;
            return outcome;
        }

        return await CompleteAuthenticatedBootstrapAsync(server, email: null, outcome.Token, rememberSession, ct);
    }

    public async Task<ApiResult<MfaStatusData>> GetMfaStatusAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return ApiResult<MfaStatusData>.Success(new MfaStatusData(
                SecurityTwoFactorEnabled: true,
                RequiresTwoFactorChallenge: true,
                AuthenticatorApp: new MfaAppStatusDto(true, 8),
                EmailAuthentication: new MfaEmailStatusDto(true, _session.User?.Email),
                Passkeys: new MfaPasskeysStatusDto(true, 1),
                ConfiguredMethodsCount: 3));
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<MfaStatusData>.Failure("Not authenticated.");
        }

        return await _apiClient.GetMfaStatusAsync(_session.ActiveServer.BaseUrl, _session.AccessToken, ct);
    }

    public async Task<LoginOutcome> CompleteMfaChallengeAsync(
        ServerProfile server,
        string? email,
        string challengeId,
        string? code,
        string? recoveryCode,
        bool rememberSession,
        CancellationToken ct = default)
    {
        var outcome = await _apiClient.VerifyChallengeAsync(server.BaseUrl, challengeId, code, recoveryCode, ct);
        if (!outcome.IsAuthenticated || string.IsNullOrWhiteSpace(outcome.Token))
        {
            return outcome;
        }

        return await CompleteAuthenticatedBootstrapAsync(server, email, outcome.Token, rememberSession, ct);
    }

    public async Task<ApiResult<string>> SendEmailCodeAsync(ServerProfile server, string challengeId, CancellationToken ct = default) =>
        await _apiClient.SendEmailChallengeAsync(server.BaseUrl, challengeId, ct);

    public async Task<ApiResult<DesktopContextDto>> SwitchContextAsync(
        int? schoolId = null,
        int? semester = null,
        int? schoolYearStart = null,
        CancellationToken ct = default)
    {
        if (_session.IsDemoPreview && _session.Context is not null && _session.SidebarCounts is not null)
        {
            var nextSchool = schoolId is not null
                ? _session.Context.AccessibleSchools.FirstOrDefault(s => s.Id == schoolId) ?? _session.Context.CurrentSchool
                : _session.Context.CurrentSchool;
            var nextSem = semester ?? _session.Context.Semester;
            var nextYear = schoolYearStart ?? _session.Context.SchoolYearStart;
            var nextSemLabel = _session.Context.AvailableSemesters.FirstOrDefault(s => s.Value == nextSem)?.Label ?? $"Semester {nextSem}";
            var nextYearStr = $"{nextYear} - {nextYear + 1}";
            var isHistorical = nextSem != _session.Context.InstitutionSemester || nextYear != _session.Context.InstitutionSchoolYearStart;

            var updated = _session.Context with
            {
                CurrentSchoolId = nextSchool?.Id,
                CurrentSchool = nextSchool,
                Semester = nextSem,
                SemesterLabel = nextSemLabel,
                SchoolYearStart = nextYear,
                SchoolYearString = nextYearStr,
                IsHistoricalTerm = isHistorical,
            };

            _session.ApplyContextUpdate(updated, _session.SidebarCounts);
            return ApiResult<DesktopContextDto>.Success(updated);
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return ApiResult<DesktopContextDto>.Failure("No active authenticated session.");
        }

        _session.ConnectionState = ConnectionState.Syncing;
        var result = await _apiClient.UpdateContextAsync(
            _session.ActiveServer.BaseUrl,
            _session.AccessToken,
            _session.Context?.CurrentSchoolId,
            new UpdateContextRequest(schoolId, semester, schoolYearStart),
            ct);

        if (!result.IsSuccess || result.Data is null)
        {
            _session.ConnectionState = ConnectionState.Offline;
            _session.StatusMessage = result.ErrorMessage ?? "Context update failed";
            return ApiResult<DesktopContextDto>.Failure(result.ErrorMessage ?? "Context update failed", result.ErrorCode, result.StatusCode);
        }

        _profiles.UpdateProfileMetadata(_session.ActiveServer.Id, null, result.Data.Context.CurrentSchoolId);
        _session.ApplyContextUpdate(result.Data.Context, result.Data.SidebarCounts);
        return ApiResult<DesktopContextDto>.Success(result.Data.Context);
    }

    public async Task<bool> RefreshBootstrapAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            _session.LastSyncedAt = DateTimeOffset.Now;
            return true;
        }

        if (_session.ActiveServer is null || string.IsNullOrWhiteSpace(_session.AccessToken))
        {
            return false;
        }

        _session.ConnectionState = ConnectionState.Syncing;
        var bootstrap = await _apiClient.GetBootstrapAsync(
            _session.ActiveServer.BaseUrl,
            _session.AccessToken,
            _session.Context?.CurrentSchoolId,
            ct);

        if (!bootstrap.IsSuccess || bootstrap.Data is null)
        {
            _session.ConnectionState = ConnectionState.Offline;
            _session.StatusMessage = bootstrap.ErrorMessage ?? "Unable to sync with server";
            return false;
        }

        _session.ApplyBootstrap(bootstrap.Data, _session.ActiveServer, _session.AccessToken);
        _ = _brandingService.SyncFromBootstrapBrandingAsync(_session.ActiveServer, bootstrap.Data.Branding);
        return true;
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        var server = _session.ActiveServer;
        var token = _session.AccessToken;
        var activeProfileId = _profiles.GetActiveProfile().Id;

        try
        {
            if (server is not null)
            {
                _vault.ClearToken(server.Id);
            }

            if (!string.IsNullOrWhiteSpace(activeProfileId)
                && !string.Equals(activeProfileId, server?.Id, StringComparison.Ordinal))
            {
                _vault.ClearToken(activeProfileId);
            }

            if (server is not null && !string.IsNullOrWhiteSpace(token))
            {
                using var logoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                logoutCts.CancelAfter(TimeSpan.FromSeconds(3));
                await _apiClient.LogoutAsync(server.BaseUrl, token, logoutCts.Token);
            }
        }
        catch
        {
            // Local session and saved credentials still clear cleanly even if server logout fails or times out.
        }
        finally
        {
            _session.SignOut();
        }
    }

    public void ForceLocalSignOut()
    {
        var serverId = _session.ActiveServer?.Id;
        if (!string.IsNullOrWhiteSpace(serverId))
        {
            _vault.ClearToken(serverId);
        }

        var activeProfileId = _profiles.GetActiveProfile().Id;
        if (!string.IsNullOrWhiteSpace(activeProfileId)
            && !string.Equals(activeProfileId, serverId, StringComparison.Ordinal))
        {
            _vault.ClearToken(activeProfileId);
        }

        _session.SignOut();
    }

    public void EnterOfflinePreview()
    {
        _session.EnterDemoPreview(_profiles.GetActiveProfile());
    }

    public async Task<(bool Verified, bool HelloAvailable, string? Message)> VerifyShiftUnlockWithHelloAsync(string prompt)
    {
        try
        {
            var availability = await UserConsentVerifier.CheckAvailabilityAsync();
            if (availability != UserConsentVerifierAvailability.Available)
            {
                return (false, false, "Windows Hello is not configured on this PC. Unlock using your password.");
            }

            var result = await UserConsentVerifier.RequestVerificationAsync(prompt);
            return result == UserConsentVerificationResult.Verified
                ? (true, true, null)
                : (false, true, "Windows Hello verification was cancelled or did not match.");
        }
        catch (Exception ex)
        {
            return (false, false, $"Windows Hello is unavailable: {ex.Message}");
        }
    }

    public async Task<(bool Verified, string? Message)> VerifyShiftUnlockWithPasswordAsync(
        string password,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            return (false, "Enter your account password to unlock.");
        }

        if (_session.IsDemoPreview)
        {
            return (true, null);
        }

        var server = _session.ActiveServer;
        var email = _session.User?.Email;
        if (server is null || string.IsNullOrWhiteSpace(email))
        {
            return (false, "Active session context is missing. Please sign in again.");
        }

        var outcome = await _apiClient.LoginAsync(server.BaseUrl, email, password, ct);
        if (outcome.IsAuthenticated || outcome.RequiresMfa)
        {
            // Clean up temporary verification token if the server issued one, keeping active session intact.
            if (!string.IsNullOrWhiteSpace(outcome.Token)
                && !string.Equals(outcome.Token, _session.AccessToken, StringComparison.Ordinal))
            {
                _ = _apiClient.LogoutAsync(server.BaseUrl, outcome.Token, CancellationToken.None);
            }

            return (true, null);
        }

        return (false, outcome.Message ?? "Incorrect password. Please try again.");
    }

    private async Task<LoginOutcome> CompleteAuthenticatedBootstrapAsync(
        ServerProfile server,
        string? email,
        string token,
        bool rememberSession,
        CancellationToken ct)
    {
        var bootstrap = await _apiClient.GetBootstrapAsync(server.BaseUrl, token, server.LastSchoolId, ct);
        if (!bootstrap.IsSuccess || bootstrap.Data is null)
        {
            await _apiClient.LogoutAsync(server.BaseUrl, token, ct);
            _session.ConnectionState = ConnectionState.Disconnected;
            return new LoginOutcome(
                IsAuthenticated: false,
                RequiresMfa: false,
                Message: bootstrap.ErrorMessage ?? "This account cannot access the KoAkademy Admin Desktop.",
                ErrorCode: bootstrap.ErrorCode);
        }

        var resolvedEmail = string.IsNullOrWhiteSpace(email)
            ? bootstrap.Data.User.Email
            : email.Trim();

        _profiles.UpdateProfileMetadata(server.Id, resolvedEmail, bootstrap.Data.Context.CurrentSchoolId);
        if (rememberSession)
        {
            _vault.SaveToken(server.Id, resolvedEmail, token);
        }
        else
        {
            _vault.ClearToken(server.Id);
        }

        _session.ApplyBootstrap(bootstrap.Data, server, token);
        _ = _brandingService.SyncFromBootstrapBrandingAsync(server, bootstrap.Data.Branding);
        return new LoginOutcome(true, false, Token: token, Message: "Signed in successfully.");
    }

    private static async Task<bool> VerifyWindowsHelloAsync(string prompt)
    {
        try
        {
            var availability = await UserConsentVerifier.CheckAvailabilityAsync();
            if (availability != UserConsentVerifierAvailability.Available)
            {
                return true;
            }

            var result = await UserConsentVerifier.RequestVerificationAsync(prompt);
            return result == UserConsentVerificationResult.Verified;
        }
        catch
        {
            return true;
        }
    }
}
