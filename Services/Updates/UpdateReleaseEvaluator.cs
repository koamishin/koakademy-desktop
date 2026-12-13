using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Updates;

public static class UpdateReleaseEvaluator
{
    public static readonly string RepositoryOwner = ResolveRepoOwner();
    public static readonly string RepositoryName = ResolveRepoName();
    public static readonly string UpdateRepoSlug = $"{RepositoryOwner}/{RepositoryName}";
    public static readonly string DefaultReleasesPageUrl = $"https://github.com/{UpdateRepoSlug}/releases";
    public static readonly string DefaultLatestReleaseApiUrl = $"https://api.github.com/repos/{UpdateRepoSlug}/releases/latest";

    private static readonly string[] AllowedDownloadHostSuffixes =
    [
        "github.com",
        "githubusercontent.com",
    ];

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

    public static Version NormalizeThreePart(Version v) =>
        new(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));

    public static string FormatVersion(Version v) =>
        $"{Math.Max(0, v.Major)}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";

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

    public static bool IsTrustedHttpsDownloadUri(string rawUrl, out Uri uri)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out uri!)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        var host = uri.Host;
        return AllowedDownloadHostSuffixes.Any(suffix =>
            host.Equals(suffix, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + suffix, StringComparison.OrdinalIgnoreCase));
    }

    public static string? ExtractSha256FromDigest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            return null;
        }

        const string prefix = "sha256:";
        if (digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var hex = digest[prefix.Length..].Trim();
            return hex.Length == 64 && hex.All(Uri.IsHexDigit) ? hex : null;
        }

        return null;
    }

    public static string? ParseExpectedChecksumFromText(string? checksumsContent, string targetFileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsContent) || string.IsNullOrWhiteSpace(targetFileName))
        {
            return null;
        }

        foreach (var rawLine in checksumsContent.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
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
                if (name.Equals(targetFileName, StringComparison.OrdinalIgnoreCase)
                    && hash.Length == 64
                    && hash.All(Uri.IsHexDigit))
                {
                    return hash;
                }
            }
        }

        return null;
    }

    public static async Task<bool> VerifyFileSha256Async(
        string filePath,
        string expectedHex,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)
            || !File.Exists(filePath)
            || string.IsNullOrWhiteSpace(expectedHex))
        {
            return false;
        }

        var cleaned = expectedHex.Trim();
        if (cleaned.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned["sha256:".Length..].Trim();
        }

        if (cleaned.Length != 64 || !cleaned.All(Uri.IsHexDigit))
        {
            return false;
        }

        await using var verifyStream = File.OpenRead(filePath);
        var hashBytes = await SHA256.HashDataAsync(verifyStream, ct);
        var actualHash = Convert.ToHexString(hashBytes);
        return string.Equals(actualHash, cleaned, StringComparison.OrdinalIgnoreCase);
    }

    public static GitHubReleaseAssetDto? SelectBestInstallerAsset(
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

    public static UpdateCheckResult EvaluateReleaseDto(
        GitHubReleaseDto? dto,
        Version currentVersion,
        string? skippedVersion,
        bool includeSkipped,
        bool isAutomatic,
        string arch,
        AppInstallChannel channel,
        string? appName = null,
        string? releasesPageUrl = null)
    {
        var effectiveAppName = string.IsNullOrWhiteSpace(appName) ? BrandConfig.AppName : appName.Trim();
        var effectiveReleasesUrl = string.IsNullOrWhiteSpace(releasesPageUrl) ? DefaultReleasesPageUrl : releasesPageUrl.Trim();
        var normalizedCurrent = NormalizeThreePart(currentVersion);
        var currentDisplay = FormatVersion(normalizedCurrent);

        if (dto is null || dto.Draft || dto.Prerelease)
        {
            return new UpdateCheckResult(
                IsSuccess: true,
                IsUpdateAvailable: false,
                CurrentVersion: currentDisplay,
                LatestRelease: null,
                Message: $"{effectiveAppName} v{currentDisplay} is up to date.",
                WasSkipped: false,
                IsAutomaticCheck: isAutomatic);
        }

        if (!TryParseSemVer(dto.TagName, out var latestVersion))
        {
            return new UpdateCheckResult(
                IsSuccess: false,
                IsUpdateAvailable: false,
                CurrentVersion: currentDisplay,
                LatestRelease: null,
                Message: $"Unable to parse latest release version '{dto.TagName}'.",
                WasSkipped: false,
                IsAutomaticCheck: isAutomatic);
        }

        var latestDisplay = FormatVersion(latestVersion);
        var assets = dto.Assets ?? [];
        var installerAsset = SelectBestInstallerAsset(assets, arch, channel);
        var checksumsAsset = assets.FirstOrDefault(a =>
            a.Name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        var expectedSha256 = ExtractSha256FromDigest(installerAsset?.Digest);
        var safeHtmlUrl = !string.IsNullOrWhiteSpace(dto.HtmlUrl)
            && IsTrustedHttpsDownloadUri(dto.HtmlUrl, out var trustedHtmlUri)
            ? trustedHtmlUri.AbsoluteUri
            : effectiveReleasesUrl;

        var releaseInfo = new UpdateReleaseInfo(
            TagName: dto.TagName,
            VersionString: latestDisplay,
            ParsedVersion: latestVersion,
            Title: string.IsNullOrWhiteSpace(dto.Name) ? $"{effectiveAppName} v{latestDisplay}" : dto.Name.Trim(),
            ReleaseNotes: string.IsNullOrWhiteSpace(dto.Body)
                ? UpdateSummaryFormatter.DefaultFallbackSummary
                : dto.Body.Trim(),
            HtmlUrl: safeHtmlUrl,
            PublishedAt: dto.PublishedAt,
            InstallerAssetName: installerAsset?.Name,
            InstallerDownloadUrl: installerAsset?.BrowserDownloadUrl,
            InstallerSizeBytes: installerAsset?.Size ?? 0,
            ExpectedSha256: expectedSha256,
            ChecksumsDownloadUrl: checksumsAsset?.BrowserDownloadUrl,
            IsSimulated: false);

        var isNewer = latestVersion > normalizedCurrent;
        var wasSkipped = isNewer
            && !includeSkipped
            && !string.IsNullOrWhiteSpace(skippedVersion)
            && string.Equals(skippedVersion.Trim().TrimStart('v', 'V'), latestDisplay, StringComparison.OrdinalIgnoreCase);

        var message = isNewer
            ? $"{effectiveAppName} v{latestDisplay} is available."
            : $"{effectiveAppName} v{currentDisplay} is up to date.";

        return new UpdateCheckResult(
            IsSuccess: true,
            IsUpdateAvailable: isNewer && !wasSkipped,
            CurrentVersion: currentDisplay,
            LatestRelease: releaseInfo,
            Message: message,
            WasSkipped: wasSkipped,
            IsAutomaticCheck: isAutomatic);
    }

    public static async Task<UpdateCheckResult> FetchAndEvaluateLatestReleaseAsync(
        HttpClient client,
        string latestReleaseApiUrl,
        Version currentVersion,
        string? skippedVersion,
        bool includeSkipped,
        bool isAutomatic,
        string arch,
        AppInstallChannel channel,
        CancellationToken ct = default,
        Action? onHttpResponseReceived = null,
        string? appName = null,
        string? releasesPageUrl = null)
    {
        var normalizedCurrent = NormalizeThreePart(currentVersion);
        var currentDisplay = FormatVersion(normalizedCurrent);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, latestReleaseApiUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

            using var response = await client.SendAsync(request, ct);
            onHttpResponseReceived?.Invoke();

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    IsSuccess: true,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: "No published updates yet. You are on the latest available build.",
                    WasSkipped: false,
                    IsAutomaticCheck: isAutomatic);
            }

            if (response.StatusCode == HttpStatusCode.Forbidden || response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return new UpdateCheckResult(
                    IsSuccess: false,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: "GitHub update check rate limit reached. Try again later or open GitHub Releases.",
                    WasSkipped: false,
                    IsAutomaticCheck: isAutomatic);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    IsSuccess: false,
                    IsUpdateAvailable: false,
                    CurrentVersion: currentDisplay,
                    LatestRelease: null,
                    Message: $"Update check failed (HTTP {(int)response.StatusCode}).",
                    WasSkipped: false,
                    IsAutomaticCheck: isAutomatic);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var release = await JsonSerializer.DeserializeAsync(stream, DesktopJsonContext.Default.GitHubReleaseDto, ct);
            return EvaluateReleaseDto(
                release,
                normalizedCurrent,
                skippedVersion,
                includeSkipped,
                isAutomatic,
                arch,
                channel,
                appName,
                releasesPageUrl);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(
                IsSuccess: false,
                IsUpdateAvailable: false,
                CurrentVersion: currentDisplay,
                LatestRelease: null,
                Message: "Could not check for updates: The request timed out.",
                WasSkipped: false,
                IsAutomaticCheck: isAutomatic);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                IsSuccess: false,
                IsUpdateAvailable: false,
                CurrentVersion: currentDisplay,
                LatestRelease: null,
                Message: $"Could not check for updates: {ex.Message}",
                WasSkipped: false,
                IsAutomaticCheck: isAutomatic);
        }
    }

    public static UpdateReleaseInfo BuildSimulatedRelease(
        Version currentVersion,
        string? requestedVersion = null,
        string? appName = null,
        string? releasesPageUrl = null)
    {
        var normalizedCurrent = NormalizeThreePart(currentVersion);
        var effectiveAppName = string.IsNullOrWhiteSpace(appName) ? BrandConfig.AppName : appName.Trim();
        var effectiveReleasesUrl = string.IsNullOrWhiteSpace(releasesPageUrl) ? DefaultReleasesPageUrl : releasesPageUrl.Trim();

        Version targetVersion;
        if (!string.IsNullOrWhiteSpace(requestedVersion) && TryParseSemVer(requestedVersion, out var parsedRequested))
        {
            targetVersion = parsedRequested;
        }
        else
        {
            targetVersion = new Version(normalizedCurrent.Major, normalizedCurrent.Minor, normalizedCurrent.Build + 1);
        }

        var versionString = FormatVersion(targetVersion);
        var slug = new string(effectiveAppName.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(slug))
        {
            slug = "koakademy";
        }

        var assetName = $"{slug}-setup-{versionString}-win-x64.exe";
        var releaseNotes = $"""
            ## What's New
            - **Seamless background updates** quietly check for new releases after startup without interrupting your workflow.
            - **Concise update prompt** highlights the key changes with clear **Update** and **Later** actions.
            - Faster startup session restore, cleaner download cancellation handling, and [full release notes]({effectiveReleasesUrl}).

            ### Deployment
            - Verify `SHA256SUMS.txt` integrity before deploying offline installers.
            """;

        return new UpdateReleaseInfo(
            TagName: $"v{versionString}",
            VersionString: versionString,
            ParsedVersion: targetVersion,
            Title: $"{effectiveAppName} v{versionString} — Seamless Update Experience",
            ReleaseNotes: releaseNotes,
            HtmlUrl: effectiveReleasesUrl,
            PublishedAt: DateTimeOffset.UtcNow.AddHours(-3),
            InstallerAssetName: assetName,
            InstallerDownloadUrl: $"https://github.com/{UpdateRepoSlug}/releases/download/v{versionString}/{assetName}",
            InstallerSizeBytes: 44_564_480,
            ExpectedSha256: null,
            ChecksumsDownloadUrl: null,
            IsSimulated: true);
    }
}
