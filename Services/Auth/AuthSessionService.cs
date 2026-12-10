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

    private DesktopBootstrapData? _lastBootstrap;
    private int _isRevalidating;

    public string? LastSignOutNotice { get; private set; }

    public string? ConsumeSignOutNotice()
    {
        var notice = LastSignOutNotice;
        LastSignOutNotice = null;
        return notice;
    }

    public async Task<bool> TryRestoreSavedSessionAsync(CancellationToken ct = default)
    {
        if (!_profiles.Preferences.KeepSessionSignedIn)
        {
            return false;
        }

        var server = _profiles.GetActiveProfile();
        var saved = _vault.RetrieveToken(server.Id, server.BaseUrl);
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

        // Fast stale-while-revalidate restore: if we have an encrypted bootstrap snapshot from a prior
        // verified session, enter the workspace immediately (<50ms) and revalidate live in the background.
        // This guarantees slow networks, wake-from-sleep Wi-Fi delays, or temporary server hiccups never
        // bounce the user back to the sign-in screen.
        var cachedSnapshot = _vault.LoadSessionSnapshot(server.Id, server.BaseUrl);
        if (cachedSnapshot?.Bootstrap is not null)
        {
            _lastBootstrap = cachedSnapshot.Bootstrap;
            _session.ApplyBootstrap(
                cachedSnapshot.Bootstrap,
                server,
                saved.Value.Token,
                initialState: ConnectionState.Syncing,
                customStatusMessage: $"Reconnecting to {server.Name}...",
                syncedAt: cachedSnapshot.SavedAtUtc.ToLocalTime());

            _ = RevalidateRestoredSessionInBackgroundAsync(server, saved.Value.Token, saved.Value.Email);
            return true;
        }

        // First-time restore (e.g., upgrading from legacy PasswordVault without a snapshot yet):
        // validate online with automatic retry on transient timeout/network glitches.
        _session.ConnectionState = ConnectionState.Connecting;
        _session.StatusMessage = $"Restoring session on {server.Name}...";

        var bootstrap = await GetBootstrapWithRetryAsync(server, saved.Value.Token, maxAttempts: 2, ct);
        if (!bootstrap.IsSuccess || bootstrap.Data is null)
        {
            if (IsHardSessionInvalidation(bootstrap))
            {
                _vault.ClearToken(server.Id, server.BaseUrl);
                LastSignOutNotice = "Your saved session expired or was revoked. Please sign in again.";
            }
            else
            {
                LastSignOutNotice = "Could not reach the server to verify your saved session. Check your connection or try signing in.";
            }

            _session.ConnectionState = ConnectionState.Disconnected;
            _session.StatusMessage = bootstrap.ErrorMessage ?? "Saved session could not be restored";
            return false;
        }

        _lastBootstrap = bootstrap.Data;
        _vault.SaveToken(server.Id, saved.Value.Email, saved.Value.Token, server.BaseUrl);
        _vault.SaveSessionSnapshot(server.Id, server.BaseUrl, saved.Value.Email, bootstrap.Data);
        _session.ApplyBootstrap(bootstrap.Data, server, saved.Value.Token);
        _ = _brandingService.SyncFromBootstrapBrandingAsync(server, bootstrap.Data.Branding);
        return true;
    }

    public async Task<bool> VerifySessionStillValidAsync(CancellationToken ct = default)
    {
        if (_session.IsDemoPreview)
        {
            return true;
        }

        var server = _session.ActiveServer;
        var token = _session.AccessToken;
        if (server is null || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var check = await _apiClient.GetBootstrapAsync(server.BaseUrl, token, _session.Context?.CurrentSchoolId ?? server.LastSchoolId, ct);
        if (check.IsSuccess && check.Data is not null)
        {
            _lastBootstrap = check.Data;
            if (_profiles.Preferences.KeepSessionSignedIn)
            {
                _vault.SaveSessionSnapshot(server.Id, server.BaseUrl, check.Data.User.Email, check.Data);
            }
            _session.ApplyBootstrap(check.Data, server, token);
            return true;
        }

        // Only treat an explicit 401 or explicit account-suspension/admin-revocation 403 as invalid.
        // Transient network blips or 5xx responses must never wipe a valid saved session.
        if (IsHardSessionInvalidation(check))
        {
            return false;
        }

        return true;
    }

    public void SetKeepSessionSignedIn(bool keepSignedIn)
    {
        _profiles.UpdatePreferences(p => p with { KeepSessionSignedIn = keepSignedIn });

        var server = _session.ActiveServer ?? _profiles.GetActiveProfile();
        if (keepSignedIn)
        {
            if (_session.IsAuthenticated && !_session.IsDemoPreview && !string.IsNullOrWhiteSpace(_session.AccessToken))
            {
                var email = _session.User?.Email ?? server.LastEmail ?? string.Empty;
                _vault.SaveToken(server.Id, email, _session.AccessToken, server.BaseUrl);
                if (_lastBootstrap is not null)
                {
                    _vault.SaveSessionSnapshot(server.Id, server.BaseUrl, email, _lastBootstrap);
                }
            }
        }
        else
        {
            _vault.ClearToken(server.Id, server.BaseUrl);
        }
    }

    private async Task RevalidateRestoredSessionInBackgroundAsync(ServerProfile server, string token, string email)
    {
        if (Interlocked.Exchange(ref _isRevalidating, 1) == 1)
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var bootstrap = await GetBootstrapWithRetryAsync(server, token, maxAttempts: 2, cts.Token);

            // Abort if the user manually signed out or switched servers while we were revalidating.
            if (!_session.IsAuthenticated
                || _session.IsDemoPreview
                || !string.Equals(_session.AccessToken, token, StringComparison.Ordinal))
            {
                return;
            }

            if (bootstrap.IsSuccess && bootstrap.Data is not null)
            {
                _lastBootstrap = bootstrap.Data;
                if (_profiles.Preferences.KeepSessionSignedIn)
                {
                    _vault.SaveToken(server.Id, bootstrap.Data.User.Email, token, server.BaseUrl);
                    _vault.SaveSessionSnapshot(server.Id, server.BaseUrl, bootstrap.Data.User.Email, bootstrap.Data);
                }
                _session.ApplyBootstrap(bootstrap.Data, server, token);
                _ = _brandingService.SyncFromBootstrapBrandingAsync(server, bootstrap.Data.Branding);
                return;
            }

            if (IsHardSessionInvalidation(bootstrap))
            {
                LastSignOutNotice = "Your saved session expired or was revoked from another device. Please sign in again.";
                ForceLocalSignOut();
                return;
            }

            // Network offline, DNS hiccup, timeout, or server 5xx: stay signed in using saved snapshot!
            _session.MarkOffline($"Offline — using saved session for {server.Name}. Press F5 to reconnect.");
        }
        catch
        {
            if (_session.IsAuthenticated && !_session.IsDemoPreview)
            {
                _session.MarkOffline($"Offline — using saved session for {server.Name}. Press F5 to reconnect.");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _isRevalidating, 0);
        }
    }

    private async Task<ApiResult<DesktopBootstrapData>> GetBootstrapWithRetryAsync(
        ServerProfile server,
        string token,
        int maxAttempts,
        CancellationToken ct)
    {
        ApiResult<DesktopBootstrapData>? last = null;
        for (var attempt = 1; attempt <= Math.Max(1, maxAttempts); attempt++)
        {
            last = await _apiClient.GetBootstrapAsync(server.BaseUrl, token, server.LastSchoolId, ct);
            if (last.IsSuccess && last.Data is not null)
            {
                return last;
            }

            if (IsHardSessionInvalidation(last) || ct.IsCancellationRequested)
            {
                return last;
            }

            if (attempt < maxAttempts)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(900), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        return last ?? ApiResult<DesktopBootstrapData>.Failure("Unable to reach server.");
    }

    private static bool IsHardSessionInvalidation(ApiResult<DesktopBootstrapData> result)
    {
        if (result.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return true;
        }

        if (result.StatusCode == System.Net.HttpStatusCode.Forbidden
            && (string.Equals(result.ErrorCode, "ACCOUNT_SUSPENDED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(result.ErrorCode, "ADMIN_ACCESS_REQUIRED", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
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
            if (IsHardSessionInvalidation(bootstrap))
            {
                LastSignOutNotice = "Your session expired or was revoked. Please sign in again.";
                ForceLocalSignOut();
                return false;
            }

            _session.MarkOffline(bootstrap.ErrorMessage ?? "Unable to sync with server");
            return false;
        }

        _lastBootstrap = bootstrap.Data;
        if (_profiles.Preferences.KeepSessionSignedIn)
        {
            _vault.SaveToken(_session.ActiveServer.Id, bootstrap.Data.User.Email, _session.AccessToken, _session.ActiveServer.BaseUrl);
            _vault.SaveSessionSnapshot(_session.ActiveServer.Id, _session.ActiveServer.BaseUrl, bootstrap.Data.User.Email, bootstrap.Data);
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
            LastSignOutNotice = null;
            _lastBootstrap = null;
            if (server is not null)
            {
                _vault.ClearToken(server.Id, server.BaseUrl);
            }

            if (!string.IsNullOrWhiteSpace(activeProfileId)
                && !string.Equals(activeProfileId, server?.Id, StringComparison.Ordinal))
            {
                _vault.ClearToken(activeProfileId, _profiles.GetActiveProfile().BaseUrl);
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

    public void ForceLocalSignOut(string? notice = null)
    {
        if (!string.IsNullOrWhiteSpace(notice))
        {
            LastSignOutNotice = notice;
        }

        _lastBootstrap = null;
        var serverId = _session.ActiveServer?.Id;
        var serverUrl = _session.ActiveServer?.BaseUrl;
        if (!string.IsNullOrWhiteSpace(serverId))
        {
            _vault.ClearToken(serverId, serverUrl);
        }

        var activeProfile = _profiles.GetActiveProfile();
        if (!string.IsNullOrWhiteSpace(activeProfile.Id)
            && !string.Equals(activeProfile.Id, serverId, StringComparison.Ordinal))
        {
            _vault.ClearToken(activeProfile.Id, activeProfile.BaseUrl);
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

        LastSignOutNotice = null;
        _lastBootstrap = bootstrap.Data;
        _profiles.UpdateProfileMetadata(server.Id, resolvedEmail, bootstrap.Data.Context.CurrentSchoolId);
        _profiles.UpdatePreferences(p => p with { KeepSessionSignedIn = rememberSession });
        if (rememberSession)
        {
            _vault.SaveToken(server.Id, resolvedEmail, token, server.BaseUrl);
            _vault.SaveSessionSnapshot(server.Id, server.BaseUrl, resolvedEmail, bootstrap.Data);
        }
        else
        {
            _vault.ClearToken(server.Id, server.BaseUrl);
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
