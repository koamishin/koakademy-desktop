namespace KoAkademyDesktop.Services.Updates;

public sealed record UpdateReleaseInfo(
    string TagName,
    string VersionString,
    Version ParsedVersion,
    string Title,
    string ReleaseNotes,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    string? InstallerAssetName,
    string? InstallerDownloadUrl,
    long InstallerSizeBytes,
    string? ExpectedSha256,
    string? ChecksumsDownloadUrl,
    bool IsSimulated = false);

public sealed record UpdateCheckResult(
    bool IsSuccess,
    bool IsUpdateAvailable,
    string CurrentVersion,
    UpdateReleaseInfo? LatestRelease,
    string? Message,
    bool WasSkipped = false,
    bool IsAutomaticCheck = false);

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double? Percentage,
    string Stage);

public enum AppInstallChannel
{
    InnoSetup,
    Msi,
    Msix,
    Portable,
}

public sealed record UpdateInstallResult(
    bool IsSuccess,
    bool RequiresManualInstallerCompletion,
    string Message,
    string? DownloadedFilePath = null,
    bool ShouldExitApp = false,
    bool IsCancelled = false);

public sealed record UpdateSimulationOptions(
    bool Enabled,
    string? TargetVersion = null,
    int StartupDelayMs = 2500)
{
    public const string SimulateUpdateFlag = "--simulate-update";
    public const string SimulateUpdateEnvVar = "KOAKADEMY_SIMULATE_UPDATE";
    public const int DefaultProductionStartupDelayMs = 2500;
    public const int DefaultSimulatedStartupDelayMs = 350;

    public static UpdateSimulationOptions Resolve(
        string[]? commandLineArgs = null,
        string? launchArguments = null,
        Func<string, string?>? envReader = null)
    {
        var enabled = false;
        string? targetVersion = null;

        var tokens = new List<string>();
        if (commandLineArgs is { Length: > 0 })
        {
            tokens.AddRange(commandLineArgs);
        }

        if (!string.IsNullOrWhiteSpace(launchArguments))
        {
            tokens.AddRange(SplitArguments(launchArguments));
        }

        foreach (var rawToken in tokens)
        {
            if (string.IsNullOrWhiteSpace(rawToken))
            {
                continue;
            }

            var token = rawToken.Trim().Trim('"');
            if (string.Equals(token, SimulateUpdateFlag, StringComparison.OrdinalIgnoreCase))
            {
                enabled = true;
                continue;
            }

            if (token.StartsWith(SimulateUpdateFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                enabled = true;
                var rawVersion = token[(SimulateUpdateFlag.Length + 1)..].Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(rawVersion) && !IsExplicitDisableToken(rawVersion))
                {
                    targetVersion = NormalizeOptionalVersion(rawVersion);
                }
                else if (IsExplicitDisableToken(rawVersion))
                {
                    enabled = false;
                    targetVersion = null;
                }
            }
        }

        var readEnv = envReader ?? Environment.GetEnvironmentVariable;
        var envValue = readEnv(SimulateUpdateEnvVar)?.Trim();
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            if (IsExplicitEnableToken(envValue))
            {
                enabled = true;
            }
            else if (IsExplicitDisableToken(envValue))
            {
                // CLI flag takes precedence if explicitly enabled on the command line.
                if (!enabled)
                {
                    enabled = false;
                }
            }
            else
            {
                enabled = true;
                targetVersion ??= NormalizeOptionalVersion(envValue);
            }
        }

        var delayMs = enabled ? DefaultSimulatedStartupDelayMs : DefaultProductionStartupDelayMs;
        return new UpdateSimulationOptions(enabled, targetVersion, delayMs);
    }

    private static bool IsExplicitEnableToken(string value) =>
        string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);

    private static bool IsExplicitDisableToken(string value) =>
        string.Equals(value, "0", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "no", StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeOptionalVersion(string raw)
    {
        var trimmed = raw.Trim();
        return UpdateReleaseEvaluator.TryParseSemVer(trimmed, out var parsed)
            ? UpdateReleaseEvaluator.FormatVersion(parsed)
            : null;
    }

    private static IEnumerable<string> SplitArguments(string input)
    {
        var current = new System.Text.StringBuilder();
        var inQuotes = false;

        foreach (var ch in input)
        {
            if (ch == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }
}

public interface IAppUpdateService
{
    event EventHandler<UpdateCheckResult>? UpdateStateChanged;

    UpdateCheckResult? LastResult { get; }

    string CurrentVersionDisplay { get; }

    bool IsPackagedMsix { get; }

    AppInstallChannel InstallChannel { get; }

    string InstallModeDisplay { get; }

    string ArchitectureDisplay { get; }

    bool IsSimulationActive { get; }

    int StartupCheckDelayMs { get; }

    Task<UpdateCheckResult> CheckForUpdatesAsync(bool includeSkipped = true, CancellationToken ct = default);

    Task<UpdateCheckResult> CheckForUpdatesAutomaticallyAsync(CancellationToken ct = default);

    void SkipVersion(string versionString);

    void ClearSkippedVersion();

    Task<UpdateInstallResult> DownloadAndInstallAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);
}
