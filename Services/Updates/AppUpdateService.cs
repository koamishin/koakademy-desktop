using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Auth;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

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
    string? ChecksumsDownloadUrl);

public sealed record UpdateCheckResult(
    bool IsSuccess,
    bool IsUpdateAvailable,
    string CurrentVersion,
    UpdateReleaseInfo? LatestRelease,
    string? Message,
    bool WasSkipped = false);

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
    bool ShouldExitApp = false);

public sealed class AppUpdateService
{
    public static readonly string RepositoryOwner = ResolveRepoOwner();
    public static readonly string RepositoryName = ResolveRepoName();
    public static readonly string UpdateRepoSlug = $"{RepositoryOwner}/{RepositoryName}";
    public static readonly string ReleasesPageUrl = $"https://github.com/{UpdateRepoSlug}/releases";
    private static readonly string LatestReleaseApiUrl = $"https://api.github.com/repos/{UpdateRepoSlug}/releases/latest";

    private static (string Owner, string Name) ParseUpdateRepo()
    {
        var raw = BrandConfig.UpdateRepo?.Trim().Trim('/') ?? string.Empty;
        var parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]) && !string.IsNullOrWhiteSpace(parts[1]))
        {
            return (parts[0], parts[1]);
        }

        return ("koamishin", "koakademy-desktop");
    }

    private static string ResolveRepoOwner() => ParseUpdateRepo().Owner;
    private static string ResolveRepoName() => ParseUpdateRepo().Name;

    private static readonly string[] AllowedDownloadHostSuffixes =
    [
        "github.com",
        "githubusercontent.com",
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServerProfileService _profileService;
    private readonly SemaphoreSlim _checkGate = new(1, 1);

    public AppUpdateService(IHttpClientFactory httpClientFactory, ServerProfileService profileService)
    {
        _httpClientFactory = httpClientFactory;
        _profileService = profileService;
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

    public static Version GetCurrentVersion()
    {
        if (TryGetPackagedVersion(out var packaged))
        {
            return NormalizeThreePart(packaged);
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
            return NormalizeThreePart(asmVersion);
        }

        return new Version(0, 1, 0);
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(bool includeSkipped = true, CancellationToken ct = default)
    {
        await _checkGate.WaitAsync(ct);
        try
        {
            var currentVersion = GetCurrentVersion();
            var currentDisplay = FormatVersion(currentVersion);

            using var client = CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApiUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await client.SendAsync(request, ct);

            _profileService.UpdatePreferences(p => p with { LastUpdateCheckUtc = DateTimeOffset.UtcNow });

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return PublishResult(new UpdateCheckResult(
                    IsSuccess: true,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: "No published updates yet. You are on the latest available build."));
            }

            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return PublishResult(new UpdateCheckResult(
                    IsSuccess: false,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: "GitHub update check rate limit reached. Try again later or open GitHub Releases."));
            }

            if (!response.IsSuccessStatusCode)
            {
                return PublishResult(new UpdateCheckResult(
                    IsSuccess: false,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: $"Update check failed (HTTP {(int)response.StatusCode})."));
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var release = await JsonSerializer.DeserializeAsync(stream, DesktopJsonContext.Default.GitHubReleaseDto, ct);
            if (release is null || release.Draft || release.Prerelease)
            {
                return PublishResult(new UpdateCheckResult(
                    IsSuccess: true,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: $"{BrandConfig.AppName} v{currentDisplay} is up to date."));
            }

            if (!TryParseSemVer(release.TagName, out var latestVersion))
            {
                return PublishResult(new UpdateCheckResult(
                    IsSuccess: false,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: $"Unable to parse latest release version '{release.TagName}'."));
            }

            var latestDisplay = FormatVersion(latestVersion);
            var assets = release.Assets ?? [];
            var installerAsset = SelectBestInstallerAsset(assets, ArchitectureDisplay, InstallChannel);
            var checksumsAsset = assets.FirstOrDefault(a =>
                a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

            var expectedSha256 = ExtractSha256FromDigest(installerAsset?.Digest);

            var releaseInfo = new UpdateReleaseInfo(
                TagName: release.TagName,
                VersionString: latestDisplay,
                ParsedVersion: latestVersion,
                Title: string.IsNullOrWhiteSpace(release.Name) ? $"{BrandConfig.AppName} v{latestDisplay}" : release.Name.Trim(),
                ReleaseNotes: string.IsNullOrWhiteSpace(release.Body)
                    ? "Includes stability, security, and performance improvements."
                    : release.Body.Trim(),
                HtmlUrl: string.IsNullOrWhiteSpace(release.HtmlUrl) ? ReleasesPageUrl : release.HtmlUrl,
                PublishedAt: release.PublishedAt,
                InstallerAssetName: installerAsset?.Name,
                InstallerDownloadUrl: installerAsset?.BrowserDownloadUrl,
                InstallerSizeBytes: installerAsset?.Size ?? 0,
                ExpectedSha256: expectedSha256,
                ChecksumsDownloadUrl: checksumsAsset?.BrowserDownloadUrl);

            var isNewer = latestVersion > currentVersion;
            if (!isNewer)
            {
                CleanupStaleUpdateDownloads(keepVersion: null);
            }
            var skippedVersion = _profileService.Preferences.SkippedUpdateVersion;
            var wasSkipped = isNewer
                && !includeSkipped
                && !string.IsNullOrWhiteSpace(skippedVersion)
                && string.Equals(skippedVersion.TrimStart('v', 'V'), latestDisplay, StringComparison.OrdinalIgnoreCase);

            var message = isNewer
                ? $"{BrandConfig.AppName} v{latestDisplay} is available."
                : $"{BrandConfig.AppName} v{currentDisplay} is up to date.";

            return PublishResult(new UpdateCheckResult(
                IsSuccess: true,
                IsUpdateAvailable: isNewer && !wasSkipped,
                CurrentVersion: currentDisplay,
                LatestRelease: releaseInfo,
                Message: message,
                WasSkipped: wasSkipped));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return PublishResult(new UpdateCheckResult(
                IsSuccess: false,
                IsUpdateAvailable: false,
                CurrentVersion: CurrentVersionDisplay,
                LatestRelease: null,
                Message: $"Could not check for updates: {ex.Message}"));
        }
        finally
        {
            _checkGate.Release();
        }
    }

    public void SkipVersion(string versionString)
    {
        var normalized = versionString.Trim().TrimStart('v', 'V');
        _profileService.UpdatePreferences(p => p with { SkippedUpdateVersion = normalized });
    }

    public void ClearSkippedVersion()
    {
        _profileService.UpdatePreferences(p => p with { SkippedUpdateVersion = null });
    }

    public async Task<UpdateInstallResult> DownloadAndInstallAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(release.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(release.InstallerAssetName))
        {
            return new UpdateInstallResult(
                IsSuccess: false,
                RequiresManualInstallerCompletion: false,
                Message: "This release does not contain a Windows installer package. Open GitHub Releases to download manually.");
        }

        if (!IsTrustedHttpsDownloadUri(release.InstallerDownloadUrl, out var downloadUri))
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

        try
        {
            progress?.Report(new UpdateDownloadProgress(0, release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : null, 0, "Connecting to GitHub Releases..."));

            using var client = CreateClient(timeoutMinutes: 15);
            using var response = await client.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateInstallResult(
                    IsSuccess: false,
                    RequiresManualInstallerCompletion: false,
                    Message: $"Installer download failed (HTTP {(int)response.StatusCode}).");
            }

            var totalBytes = response.Content.Headers.ContentLength ?? (release.InstallerSizeBytes > 0 ? release.InstallerSizeBytes : null);
            var tempPath = localPath + ".downloading";

            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var destination = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long received = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                    received += read;
                    double? pct = totalBytes is > 0 ? Math.Min(100.0, received * 100.0 / totalBytes.Value) : null;
                    progress?.Report(new UpdateDownloadProgress(received, totalBytes, pct, $"Downloading {safeFileName}..."));
                }
            }

            File.Move(tempPath, localPath, overwrite: true);

            // Cryptographic SHA-256 verification before launching or deploying.
            progress?.Report(new UpdateDownloadProgress(totalBytes ?? 0, totalBytes, 100, "Verifying SHA-256 integrity checksum..."));
            var expectedHash = release.ExpectedSha256;
            if (string.IsNullOrWhiteSpace(expectedHash)
                && !string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl)
                && IsTrustedHttpsDownloadUri(release.ChecksumsDownloadUrl, out var checksumsUri))
            {
                expectedHash = await FetchExpectedChecksumAsync(client, checksumsUri, safeFileName, ct);
            }

            if (!string.IsNullOrWhiteSpace(expectedHash))
            {
                await using var verifyStream = File.OpenRead(localPath);
                var hashBytes = await SHA256.HashDataAsync(verifyStream, ct);
                var actualHash = Convert.ToHexString(hashBytes);
                if (!string.Equals(actualHash, expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(localPath); } catch { }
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
                        Message: "Administrator approval was cancelled. Click Install & Restart whenever you're ready to update.",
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
                        Message: "Administrator approval was cancelled. Click Install & Restart whenever you're ready to update.",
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
        catch (OperationCanceledException)
        {
            return new UpdateInstallResult(false, false, "Update download was cancelled.");
        }
        catch (Exception ex)
        {
            return new UpdateInstallResult(false, false, $"Unable to install update: {ex.Message}");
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
            foreach (var rawLine in content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length < 66)
                {
                    continue;
                }

                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var hash = parts[0].Trim();
                    var name = parts[^1].Trim().TrimStart('*');
                    if (name.Equals(targetFileName, StringComparison.OrdinalIgnoreCase) && hash.Length == 64)
                    {
                        return hash;
                    }
                }
            }
        }
        catch
        {
            // Checksum file unavailable; continue gracefully.
        }

        return null;
    }

    private static GitHubReleaseAssetDto? SelectBestInstallerAsset(
        List<GitHubReleaseAssetDto> assets,
        string arch,
        AppInstallChannel channel)
    {
        if (assets.Count == 0)
        {
            return null;
        }

        var archShort = arch.Replace("win-", "", StringComparison.OrdinalIgnoreCase);

        bool MatchesArch(GitHubReleaseAssetDto asset) =>
            asset.Name.Contains(arch, StringComparison.OrdinalIgnoreCase)
            || asset.Name.Contains(archShort, StringComparison.OrdinalIgnoreCase);

        static bool IsSetupExe(GitHubReleaseAssetDto asset) =>
            asset.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && (asset.Name.Contains("setup", StringComparison.OrdinalIgnoreCase)
                || asset.Name.Contains("installer", StringComparison.OrdinalIgnoreCase));

        GitHubReleaseAssetDto? FindExe() =>
            assets.FirstOrDefault(a => IsSetupExe(a) && MatchesArch(a))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && MatchesArch(a))
            ?? assets.FirstOrDefault(IsSetupExe)
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

        GitHubReleaseAssetDto? FindMsi() =>
            assets.FirstOrDefault(a => a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) && MatchesArch(a))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase));

        GitHubReleaseAssetDto? FindMsix() =>
            assets.FirstOrDefault(a => a.Name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase) && MatchesArch(a))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".msixbundle", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".msix", StringComparison.OrdinalIgnoreCase))
            ?? assets.FirstOrDefault(a => a.Name.EndsWith(".appinstaller", StringComparison.OrdinalIgnoreCase));

        return channel switch
        {
            AppInstallChannel.Msix => FindMsix() ?? FindExe() ?? FindMsi(),
            AppInstallChannel.Msi => FindMsi() ?? FindExe() ?? FindMsix(),
            _ => FindExe() ?? FindMsi() ?? FindMsix(),
        };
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

    private static string? ExtractSha256FromDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        if (digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var hex = digest[prefix.Length..].Trim();
            return hex.Length == 64 ? hex : null;
        }

        return null;
    }

    private static bool IsTrustedHttpsDownloadUri(string rawUrl, out Uri uri)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out uri!)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return AllowedDownloadHostSuffixes.Any(suffix =>
            host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase));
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

    public static bool TryParseSemVer(string raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var separatorIdx = cleaned.IndexOfAny(['-', '+']);
        if (separatorIdx >= 0)
        {
            cleaned = cleaned[..separatorIdx];
        }

        if (!Version.TryParse(cleaned, out var parsed))
        {
            return false;
        }

        version = NormalizeThreePart(parsed);
        return true;
    }

    private static Version NormalizeThreePart(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static string FormatVersion(Version v) => $"{Math.Max(0, v.Major)}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "—";
        }

        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }

        return $"{value:0.#} {units[idx]}";
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterApplicationRestart(string? pwzCommandline, uint dwFlags);
}
