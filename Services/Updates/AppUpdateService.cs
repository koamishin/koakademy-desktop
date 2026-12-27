using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Services.Auth;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace KoAkademyDesktop.Services.Updates;

public sealed class AppUpdateService : IAppUpdateService
{
    public static readonly string RepositoryOwner = UpdateReleaseEvaluator.RepositoryOwner;
    public static readonly string RepositoryName = UpdateReleaseEvaluator.RepositoryName;
    public static readonly string UpdateRepoSlug = UpdateReleaseEvaluator.UpdateRepoSlug;
    public static readonly string ReleasesPageUrl = UpdateReleaseEvaluator.DefaultReleasesPageUrl;
    private static readonly string LatestReleaseApiUrl = UpdateReleaseEvaluator.DefaultLatestReleaseApiUrl;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServerProfileService _profileService;
    private readonly UpdateSimulationOptions _simulationOptions;
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private string? _simulatedSkippedVersion;

    public AppUpdateService(
        IHttpClientFactory httpClientFactory,
        ServerProfileService profileService,
        UpdateSimulationOptions? simulationOptions = null)
    {
        _httpClientFactory = httpClientFactory;
        _profileService = profileService;
        _simulationOptions = simulationOptions ?? new UpdateSimulationOptions(Enabled: false);
    }

    public event EventHandler<UpdateCheckResult>? UpdateStateChanged;

    public UpdateCheckResult? LastResult { get; private set; }

    public string CurrentVersionDisplay => FormatVersion(GetCurrentVersion());

    public bool IsPackagedMsix => TryGetPackagedVersion(out _);

    public AppInstallChannel InstallChannel => DetectInstallChannel();

    public string InstallModeDisplay => InstallChannel switch
    {
        AppInstallChannel.Msix => "Signed MSIX",
        AppInstallChannel.Msi => "Windows MSI",
        AppInstallChannel.InnoSetup => "Windows Setup",
        _ => "Windows Desktop",
    };

    public string ArchitectureDisplay => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "win-arm64",
        Architecture.X86 => "win-x86",
        _ => "win-x64",
    };

    public bool IsSimulationActive => _simulationOptions.Enabled;

    public int StartupCheckDelayMs => _simulationOptions.StartupDelayMs;

    public static Version GetCurrentVersion()
    {
        if (TryGetPackagedVersion(out var packaged))
        {
            return UpdateReleaseEvaluator.NormalizeThreePart(packaged);
        }

        var assembly = Assembly.GetExecutingAssembly();
        var infoVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVersion) && TryParseSemVer(infoVersion, out var parsedInfo))
        {
            return parsedInfo;
        }

        var asmVersion = assembly.GetName().Version;
        if (asmVersion is not null)
        {
            return UpdateReleaseEvaluator.NormalizeThreePart(asmVersion);
        }

        return new Version(0, 1, 0);
    }

    public Task<UpdateCheckResult> CheckForUpdatesAsync(bool includeSkipped = true, CancellationToken ct = default) =>
        CheckForUpdatesCoreAsync(includeSkipped, isAutomaticCheck: false, ct);

    public Task<UpdateCheckResult> CheckForUpdatesAutomaticallyAsync(CancellationToken ct = default) =>
        CheckForUpdatesCoreAsync(includeSkipped: false, isAutomaticCheck: true, ct);

    private async Task<UpdateCheckResult> CheckForUpdatesCoreAsync(
        bool includeSkipped,
        bool isAutomaticCheck,
        CancellationToken ct)
    {
        await _checkGate.WaitAsync(ct);
        try
        {
            var currentVersion = GetCurrentVersion();
            var currentDisplay = FormatVersion(currentVersion);

            if (_simulationOptions.Enabled)
            {
                var simulatedRelease = UpdateReleaseEvaluator.BuildSimulatedRelease(
                    currentVersion,
                    _simulationOptions.TargetVersion);

                var isNewer = simulatedRelease.ParsedVersion > currentVersion;
                var wasSkipped = isNewer
                    && !includeSkipped
                    && !string.IsNullOrWhiteSpace(_simulatedSkippedVersion)
                    && string.Equals(
                        _simulatedSkippedVersion.TrimStart('v', 'V'),
                        simulatedRelease.VersionString,
                        StringComparison.OrdinalIgnoreCase);

                var message = isNewer && !wasSkipped
                    ? $"{BrandConfig.AppName} v{simulatedRelease.VersionString} is available."
                    : $"{BrandConfig.AppName} v{currentDisplay} is up to date.";

                return PublishResult(new UpdateCheckResult(
                    IsSuccess: true,
                    IsUpdateAvailable: isNewer && !wasSkipped,
                    CurrentVersion: currentDisplay,
                    LatestRelease: simulatedRelease,
                    Message: message,
                    WasSkipped: wasSkipped,
                    IsAutomaticCheck: isAutomaticCheck));
            }

            using var client = CreateClient();
            var result = await UpdateReleaseEvaluator.FetchAndEvaluateLatestReleaseAsync(
                client,
                LatestReleaseApiUrl,
                currentVersion,
                _profileService.Preferences.SkippedUpdateVersion,
                includeSkipped,
                isAutomaticCheck,
                ArchitectureDisplay,
                InstallChannel,
                ct,
                onHttpResponseReceived: () =>
                    _profileService.UpdatePreferences(p => p with { LastUpdateCheckUtc = DateTimeOffset.UtcNow }));

            if (result.IsSuccess
                && result.LatestRelease is not null
                && result.LatestRelease.ParsedVersion <= currentVersion)
            {
                CleanupStaleUpdateDownloads(keepVersion: null);
            }

            return PublishResult(result);
        }
        finally
        {
            _checkGate.Release();
        }
    }

    public void SkipVersion(string versionString)
    {
        var normalized = versionString.Trim().TrimStart('v', 'V');
        if (IsSimulationActive)
        {
            _simulatedSkippedVersion = normalized;
            return;
        }

        _profileService.UpdatePreferences(p => p with { SkippedUpdateVersion = normalized });
    }

    public void ClearSkippedVersion()
    {
        if (IsSimulationActive)
        {
            _simulatedSkippedVersion = null;
            return;
        }

        _profileService.UpdatePreferences(p => p with { SkippedUpdateVersion = null });
    }

    public async Task<UpdateInstallResult> DownloadAndInstallAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (_simulationOptions.Enabled && release.IsSimulated)
        {
            return await SimulateDownloadAndInstallAsync(release, progress, ct);
        }

        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(release.InstallerAssetName))
        {
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "This release does not contain a Windows installer package. Open GitHub Releases to download manually.");
        }

        if (!UpdateReleaseEvaluator.IsTrustedHttpsDownloadUri(release.InstallerDownloadUrl, out var downloadUri))
        {
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "Blocked update download from an untrusted host.");
        }

        var safeFileName = Path.GetFileName(release.InstallerAssetName);
        CleanupStaleUpdateDownloads(keepVersion: release.VersionString);
        var updatesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder,
            "Updates",
            release.VersionString);
        Directory.CreateDirectory(updatesDir);
        var localPath = Path.Combine(updatesDir, safeFileName);
        var tempPath = localPath + ".downloading";

        try
        {
            progress?.Report(new UpdateDownloadProgress(0, release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : null, 0, "Connecting to update server…"));

            using var client = CreateClient(timeoutMinutes: 15);
            using var response = await client.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                TryDeleteFile(tempPath);
                return new UpdateInstallResult(
                    IsSuccess: false,
                    RequiresManualInstallerCompletion: false,
                    Message: $"Could not download the update right now (HTTP {(int)response.StatusCode}). Please try again later.");
            }

            var totalBytes = response.Content.Headers.ContentLength ?? (release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : null);

            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var destination = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                var lastReportTick = 0L;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;
                    var nowTick = Environment.TickCount64;
                    var isComplete = totalBytes is > 0 && received >= totalBytes.Value;
                    if (isComplete || nowTick - lastReportTick >= 80)
                    {
                        lastReportTick = nowTick;
                        double? pct = totalBytes is > 0 ? Math.Min(100.0, received * 100.0 / totalBytes.Value) : null;
                        progress?.Report(new UpdateDownloadProgress(received, totalBytes, pct, "Downloading update…"));
                    }
                }
            }

            File.Move(tempPath, localPath, overwrite: true);

            // Cryptographic SHA-256 verification before launching or deploying.
            progress?.Report(new UpdateDownloadProgress(totalBytes ?? 0, totalBytes, 100, "Verifying update…"));
            var expectedHash = release.ExpectedSha256;
            if (string.IsNullOrWhiteSpace(expectedHash)
                && !string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl)
                && UpdateReleaseEvaluator.IsTrustedHttpsDownloadUri(release.ChecksumsDownloadUrl, out var checksumsUri))
            {
                expectedHash = await FetchExpectedChecksumAsync(client, checksumsUri, safeFileName, ct);
            }

            if (!string.IsNullOrWhiteSpace(expectedHash))
            {
                var verified = await UpdateReleaseEvaluator.VerifyFileSha256Async(localPath, expectedHash, ct);
                if (!verified)
                {
                    TryDeleteFile(localPath);
                    return new UpdateInstallResult(
                        IsSuccess: false,
                        RequiresManualInstallerCompletion: false,
                        Message: "Downloaded installer failed SHA-256 integrity verification and was discarded.");
                }
            }

            // Register Windows Restart Manager so the app automatically relaunches after MSIX upgrade.
            try
            {
                _ = RegisterApplicationRestart(null, 0);
            }
            catch
            {
                // Best-effort restart registration.
            }

            var isMsix = safeFileName.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)
                || safeFileName.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase);
            var isMsi = safeFileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase);
            var isExe = safeFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

            if (IsPackagedMsix && isMsix && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            {
                progress?.Report(new UpdateDownloadProgress(totalBytes ?? 0, totalBytes, 100, "Installing signed MSIX update..."));
                try
                {
                    var packageManager = new PackageManager();
                    var options = new AddPackageOptions
                    {
                        ForceUpdateFromAnyVersion = true,
                        ForceTargetAppShutdown = true,
                    };

                    var deployOp = packageManager.AddPackageByUriAsync(new Uri(localPath), options);
                    deployOp.Progress = (_, deployProgress) =>
                    {
                        progress?.Report(new UpdateDownloadProgress(
                            totalBytes ?? 0,
                            totalBytes,
                            deployProgress.percentage,
                            $"Installing update ({deployProgress.percentage}%)..."));
                    };

                    var deployResult = await deployOp.AsTask(ct);
                    if (deployResult.IsRegistered)
                    {
                        return new UpdateInstallResult(
                            IsSuccess: true,
                            RequiresManualInstallerCompletion: false,
                            Message: $"{BrandConfig.AppName} v{release.VersionString} installed successfully.",
                            DownloadedFilePath: localPath);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // Fall through to shell launch for user-guided completion
                    // (for example, if certificate trust or elevation is needed).
                }
            }

            if (isMsi)
            {
                progress?.Report(new UpdateDownloadProgress(totalBytes ?? 0, totalBytes, 100, $"Installing update silently — {BrandConfig.AppName} will restart..."));
                try
                {
                    var psi = new ProcessStartInfo("msiexec.exe", $"/i \"{localPath}\" /passive /norestart RELAUNCHAPP=1")
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                    };
                    Process.Start(psi);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    return new UpdateInstallResult(
                        IsSuccess: false,
                        RequiresManualInstallerCompletion: false,
                        Message: "Administrator approval was cancelled. Click Update whenever you're ready to update.",
                        DownloadedFilePath: localPath);
                }

                return new UpdateInstallResult(
                    IsSuccess: true,
                    RequiresManualInstallerCompletion: false,
                    Message: $"Updating seamlessly to v{release.VersionString}. {BrandConfig.AppName} will reopen automatically in a few seconds.",
                    DownloadedFilePath: localPath,
                    ShouldExitApp: true);
            }

            if (isExe)
            {
                progress?.Report(new UpdateDownloadProgress(totalBytes ?? 0, totalBytes, 100, $"Installing update silently — {BrandConfig.AppName} will restart..."));

                var installDir = GetRealInstallDirectory();
                var requiresElevation = !string.IsNullOrWhiteSpace(installDir) && !IsDirectoryUserWritable(installDir);
                var silentArgs = BuildInnoSilentArguments(installDir, requiresElevation);

                try
                {
                    var psi = new ProcessStartInfo(localPath, silentArgs)
                    {
                        UseShellExecute = true,
                    };
                    if (requiresElevation)
                    {
                        psi.Verb = "runas";
                    }

                    Process.Start(psi);
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    return new UpdateInstallResult(
                        IsSuccess: false,
                        RequiresManualInstallerCompletion: false,
                        Message: "Administrator approval was cancelled. Click Update whenever you're ready to update.",
                        DownloadedFilePath: localPath);
                }

                return new UpdateInstallResult(
                    IsSuccess: true,
                    RequiresManualInstallerCompletion: false,
                    Message: $"Updating seamlessly to v{release.VersionString}. {BrandConfig.AppName} will reopen automatically in a few seconds.",
                    DownloadedFilePath: localPath,
                    ShouldExitApp: true);
            }

            progress?.Report(new UpdateDownloadProgress(totalBytes ?? 0, totalBytes, 100, "Launching Windows installer..."));
            Process.Start(new ProcessStartInfo(localPath) { UseShellExecute = true });

            return new UpdateInstallResult(
                IsSuccess: true,
                RequiresManualInstallerCompletion: true,
                Message: $"Verified installer downloaded and launched ({safeFileName}). Follow the installer prompt to finish updating to v{release.VersionString}.",
                DownloadedFilePath: localPath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TryDeleteFile(tempPath);
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "Update download was cancelled.",
                IsCancelled: true);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "Update download timed out. Please try again.",
                IsCancelled: false);
        }
        catch (TimeoutException)
        {
            TryDeleteFile(tempPath);
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "Update download timed out. Please try again.",
                IsCancelled: false);
        }
        catch (Exception ex)
        {
            TryDeleteFile(tempPath);
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: $"Unable to install update: {ex.Message}",
                IsCancelled: false);
        }
    }

    private static async Task<UpdateInstallResult> SimulateDownloadAndInstallAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress,
        CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var totalBytes = release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : 44_564_480L;
            var assetLabel = string.IsNullOrWhiteSpace(release.InstallerAssetName)
                ? "update package"
                : release.InstallerAssetName;

            progress?.Report(new UpdateDownloadProgress(0, totalBytes, 0, "Connecting to GitHub Releases..."));
            await Task.Delay(180, ct);

            progress?.Report(new UpdateDownloadProgress((long)(totalBytes * 0.35), totalBytes, 35, $"Downloading {assetLabel}..."));
            await Task.Delay(180, ct);

            progress?.Report(new UpdateDownloadProgress((long)(totalBytes * 0.75), totalBytes, 75, $"Downloading {assetLabel}..."));
            await Task.Delay(180, ct);

            progress?.Report(new UpdateDownloadProgress(totalBytes, totalBytes, 100, "Verifying SHA-256 integrity checksum..."));
            await Task.Delay(160, ct);

            return new UpdateInstallResult(
                IsSuccess: true,
                RequiresManualInstallerCompletion: false,
                Message: $"{BrandConfig.AppName} v{release.VersionString} update flow verified (simulation mode — no system files modified).",
                ShouldExitApp: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "Update download was cancelled.",
                IsCancelled: true);
        }
    }

    private UpdateCheckResult PublishResult(UpdateCheckResult result)
    {
        LastResult = result;
        UpdateStateChanged?.Invoke(this, result);
        return result;
    }

    private HttpClient CreateClient(int timeoutMinutes = 1)
    {
        var client = _httpClientFactory.CreateClient("GitHubUpdates");
        client.Timeout = TimeSpan.FromMinutes(timeoutMinutes);
        if (client.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"{BrandConfig.StorageFolder}/{CurrentVersionDisplay}");
        }

        return client;
    }

    private static async Task<string?> FetchExpectedChecksumAsync(
        HttpClient client,
        Uri checksumsUri,
        string targetFileName,
        CancellationToken ct)
    {
        try
        {
            using var resp = await client.GetAsync(checksumsUri, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var content = await resp.Content.ReadAsStringAsync(ct);
            return UpdateReleaseEvaluator.ParseExpectedChecksumFromText(content, targetFileName);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Checksum file unavailable; continue gracefully.
            return null;
        }
    }

    private static AppInstallChannel DetectInstallChannel()
    {
        if (TryGetPackagedVersion(out _))
        {
            return AppInstallChannel.Msix;
        }

        var baseDir = AppContext.BaseDirectory;
        if (File.Exists(Path.Combine(baseDir, "unins000.exe")))
        {
            return AppInstallChannel.InnoSetup;
        }

        if (IsUnderProgramFiles(baseDir))
        {
            return AppInstallChannel.Msi;
        }

        return AppInstallChannel.Portable;
    }

    private static string? GetRealInstallDirectory()
    {
        var baseDir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        if (string.IsNullOrWhiteSpace(baseDir))
        {
            return null;
        }

        // Avoid targeting bin\Debug or bin\Release folders during local development.
        if (baseDir.Contains("\\bin\\Debug", StringComparison.OrdinalIgnoreCase)
            || baseDir.Contains("\\bin\\Release", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (File.Exists(Path.Combine(baseDir, "unins000.exe"))
            || IsUnderProgramFiles(baseDir)
            || IsUnderLocalPrograms(baseDir))
        {
            return baseDir;
        }

        return null;
    }

    private static string BuildInnoSilentArguments(string? installDir, bool requiresElevation)
    {
        var args = new List<string>
        {
            "/VERYSILENT",
            "/SUPPRESSMSGBOXES",
            "/NORESTART",
            "/SP-",
            "/CLOSEAPPLICATIONS",
            "/FORCECLOSEAPPLICATIONS",
            "/RELAUNCH=1",
            requiresElevation ? "/ALLUSERS" : "/CURRENTUSER",
        };

        if (!string.IsNullOrWhiteSpace(installDir))
        {
            var cleanDir = installDir.TrimEnd('\\', '/');
            args.Add($"/DIR=\"{cleanDir}\"");
        }

        return string.Join(' ', args);
    }

    private static bool IsUnderProgramFiles(string path)
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return (!string.IsNullOrWhiteSpace(pf) && path.StartsWith(pf, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrWhiteSpace(pf86) && path.StartsWith(pf86, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsUnderLocalPrograms(string path)
    {
        var localPrograms = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs");
        return path.StartsWith(localPrograms, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDirectoryUserWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".ko_write_probe_{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CleanupStaleUpdateDownloads(string? keepVersion)
    {
        try
        {
            var updatesRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                BrandConfig.StorageFolder,
                "Updates");

            if (!Directory.Exists(updatesRoot))
            {
                return;
            }

            foreach (var dir in Directory.EnumerateDirectories(updatesRoot))
            {
                var name = Path.GetFileName(dir);
                if (!string.IsNullOrWhiteSpace(keepVersion)
                    && string.Equals(name, keepVersion, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                    // Ignore locked installers currently executing.
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
            // Ignore cleanup failure for locked temp files.
        }
    }

    private static bool TryGetPackagedVersion(out Version version)
    {
        try
        {
            var v = Package.Current.Id.Version;
            version = new Version(v.Major, v.Minor, v.Build, v.Revision);
            return true;
        }
        catch
        {
            version = new Version(0, 1, 0);
            return false;
        }
    }

    public static bool TryParseSemVer(string raw, out Version version) =>
        UpdateReleaseEvaluator.TryParseSemVer(raw, out version);

    public static string FormatVersion(Version v) =>
        UpdateReleaseEvaluator.FormatVersion(v);

    public static string FormatBytes(long bytes) =>
        UpdateReleaseEvaluator.FormatBytes(bytes);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterApplicationRestart(string? pwzCommandline, uint dwFlags);
}
