namespace KoAkademyDesktop.Services.Updates;

public readonly record struct PromptEligibilityContext(
    bool IsStandaloneIdMaker,
    bool IsDebugCaptureMode,
    bool IsWorkstationLocked,
    bool IsWindowVisible,
    bool IsWindowMinimized,
    bool HasOpenModalDialog,
    bool IsXamlRootReady)
{
    public bool CanPresentPromptNow =>
        !IsStandaloneIdMaker
        && !IsDebugCaptureMode
        && !IsWorkstationLocked
        && IsWindowVisible
        && !IsWindowMinimized
        && !HasOpenModalDialog
        && IsXamlRootReady;
}

public enum UpdatePromptAction
{
    None,
    ShowPromptNow,
    DeferPrompt,
}

public sealed class UpdateCheckCoordinator
{
    private readonly object _sync = new();
    private readonly HashSet<string> _promptedVersionsThisSession = new(StringComparer.OrdinalIgnoreCase);

    public UpdateReleaseInfo? DeferredRelease { get; private set; }

    public bool HasDeferredPrompt
    {
        get
        {
            lock (_sync)
            {
                return DeferredRelease is not null;
            }
        }
    }

    public UpdatePromptAction OnCheckResult(UpdateCheckResult result, PromptEligibilityContext context)
    {
        lock (_sync)
        {
            if (result.IsSuccess && !result.IsUpdateAvailable)
            {
                DeferredRelease = null;
                return UpdatePromptAction.None;
            }

            if (!result.IsSuccess
                || !result.IsUpdateAvailable
                || result.LatestRelease is null
                || result.WasSkipped
                || !result.IsAutomaticCheck
                || context.IsStandaloneIdMaker
                || context.IsDebugCaptureMode)
            {
                return UpdatePromptAction.None;
            }

            var normalizedVersion = NormalizeVersionKey(result.LatestRelease.VersionString);
            if (_promptedVersionsThisSession.Contains(normalizedVersion))
            {
                return UpdatePromptAction.None;
            }

            if (!context.CanPresentPromptNow)
            {
                DeferredRelease = result.LatestRelease;
                return UpdatePromptAction.DeferPrompt;
            }

            _promptedVersionsThisSession.Add(normalizedVersion);
            DeferredRelease = null;
            return UpdatePromptAction.ShowPromptNow;
        }
    }

    public UpdateReleaseInfo? TryConsumeDeferredPrompt(PromptEligibilityContext context)
    {
        lock (_sync)
        {
            if (DeferredRelease is null || !context.CanPresentPromptNow)
            {
                return null;
            }

            var release = DeferredRelease;
            var normalizedVersion = NormalizeVersionKey(release.VersionString);
            DeferredRelease = null;

            if (!_promptedVersionsThisSession.Add(normalizedVersion))
            {
                return null;
            }

            return release;
        }
    }

    public void MarkVersionHandled(string versionString)
    {
        if (string.IsNullOrWhiteSpace(versionString))
        {
            return;
        }

        var normalized = NormalizeVersionKey(versionString);
        lock (_sync)
        {
            _promptedVersionsThisSession.Add(normalized);
            if (DeferredRelease is not null
                && string.Equals(NormalizeVersionKey(DeferredRelease.VersionString), normalized, StringComparison.OrdinalIgnoreCase))
            {
                DeferredRelease = null;
            }
        }
    }

    private static string NormalizeVersionKey(string versionString) =>
        versionString.Trim().TrimStart('v', 'V');
}
