using System.Net;
using System.Security.Cryptography;
using System.Text;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Updates;

var checks = 0;

// -----------------------------------------------------------------------------
// 1. UpdateSummaryFormatter contracts
// -----------------------------------------------------------------------------
{
    var nullSummary = UpdateSummaryFormatter.Format(null);
    var blankSummary = UpdateSummaryFormatter.Format("   \r\n\t  ");
    var nullPlain = UpdateSummaryFormatter.FormatPlainText(null);
    Check(!nullSummary.HasMoreDetails && !blankSummary.HasMoreDetails,
        "Null or whitespace release notes do not report extra details");
    Check(nullPlain.Contains("Includes stability, security, and performance improvements.", StringComparison.Ordinal),
        "Null release notes fall back to standard stability/security/performance message");
    Check(ContainsText(nullSummary, "Includes stability, security, and performance improvements."),
        "Formatted summary exposes fallback text when release notes are missing");

    const string rawMarkdown = """
        <!-- internal release checklist -->
        ## What's New in v0.26.0

        ### Highlights
        - **Seamless** auto-update checks on startup with `lazy` [background sync](https://github.com/koamishin/koakademy-desktop/pull/42)
        * __Cleaner__ Fluent 2 prompt for [staff workflows](https://example.test/docs)
        • Reduced memory footprint during batch exports
        1. Fixed rare modal overlap when workstation locks

        ```powershell
        winget install Microsoft.winappcli
        Write-Host "should never appear"
        ```

        ---

        ### Deployment
        Run `KoAkademyDesktopSetup.exe /VERYSILENT` on managed workstations.

        ### SHA256 Checksums
        abcdef0123456789abcdef0123456789abcdef0123456789abcdef01234567  KoAkademyDesktopSetup.exe
        """;

    var formatted = UpdateSummaryFormatter.Format(rawMarkdown);
    var plain = UpdateSummaryFormatter.FormatPlainText(rawMarkdown);
    Check(formatted.Highlights.Count is >= 1 and <= 3,
        "Formatter caps highlights to at most maxHighlights (3)");
    Check(formatted.HasMoreDetails,
        "Formatter reports HasMoreDetails when source changelog exceeds concise budget");
    Check(formatted.Highlights.Sum(h => h.Length) <= 240 && plain.Length <= 240,
        "Formatter enforces default 240-character concise budget");
    AssertNoRawMarkdownLeakage(formatted, plain);
    Check(!ContainsAny(formatted, plain, "winget install", "should never appear", "internal release checklist", "KoAkademyDesktopSetup.exe /VERYSILENT", "abcdef0123456789"),
        "Formatter strips fenced code blocks, HTML comments, deployment sections, and SHA256 dumps");
    Check(ContainsAny(formatted, plain, "background sync") && !ContainsAny(formatted, plain, "https://github.com/koamishin"),
        "Formatter keeps markdown link labels while stripping URLs");

    var longLine = "- " + string.Join(' ', Enumerable.Repeat("wordtoken", 25));
    var truncated = UpdateSummaryFormatter.Format(longLine, maxHighlights: 3, maxHighlightChars: 60, maxTotalChars: 240);
    Check(truncated.Highlights.Count == 1 && truncated.Highlights[0].Length <= 60 && truncated.Highlights[0].EndsWith('…'),
        "Overlong highlight is truncated at a word boundary with ellipsis within maxHighlightChars");
    Check(!truncated.Highlights[0].Contains("wordtoke…", StringComparison.Ordinal) || truncated.Highlights[0].EndsWith("wordtoken…", StringComparison.Ordinal),
        "Word-boundary truncation avoids chopping mid-word when spaces exist");

    var tightBudget = UpdateSummaryFormatter.Format("- First concise improvement\n- Second concise improvement\n- Third concise improvement",
        maxHighlights: 2, maxHighlightChars: 40, maxTotalChars: 45);
    Check(tightBudget.Highlights.Count <= 2 && tightBudget.Highlights.Sum(h => h.Length) <= 45 && tightBudget.HasMoreDetails,
        "Tight maxHighlights and maxTotalChars budgets are respected and signal HasMoreDetails");

    var shortNotes = UpdateSummaryFormatter.Format("- Faster startup");
    Check(shortNotes.Highlights.Count == 1 && !shortNotes.HasMoreDetails,
        "Short single-item notes stay concise without claiming HasMoreDetails");

    // Adversarial boundary checks: 100KB notes, pathological markers, deployment-only notes, nested markdown
    var nestedRes = UpdateSummaryFormatter.Format("> > - **_[`DeepNested`](https://example.test/a)_** and ~~strike~~");
    Check(nestedRes.Headline == "DeepNested and strike",
        "Deeply nested markdown formatting strips cleanly");

    var deployOnly = UpdateSummaryFormatter.Format("### Deployment\n- Run `setup.exe /VERYSILENT`\n### Checksums\nabcdef");
    Check(deployOnly.Headline == UpdateSummaryFormatter.DefaultFallbackSummary && deployOnly.HasMoreDetails,
        "Deployment-only release notes return fallback summary with HasMoreDetails=true");

    var boilerplateIntroOnly = UpdateSummaryFormatter.Format(
        "Native WinUI 3 enterprise administrative workspace by Koamishin for Windows 10/11 (x64, self-contained .NET 11).");
    Check(boilerplateIntroOnly.Headline == UpdateSummaryFormatter.DefaultFallbackSummary && boilerplateIntroOnly.HasMoreDetails,
        "Generic packaging/tagline intro is filtered out in favor of friendly fallback summary");

    var boilerplatePlusReal = UpdateSummaryFormatter.Format(
        "Native WinUI 3 enterprise administrative workspace by Koamishin for Windows 10/11 (x64, self-contained .NET 11).\n- Redesigned notification center\n- Compact visual program picker");
    Check(boilerplatePlusReal.Highlights.SequenceEqual(["Redesigned notification center", "Compact visual program picker"]),
        "Real highlights are kept cleanly after skipping boilerplate release tagline");

    var hugeSb = new StringBuilder(110_000);
    hugeSb.AppendLine("## What's New");
    for (var i = 0; i < 1200; i++)
    {
        hugeSb.AppendLine($"- Improvement #{i}: **faster** [link {i}](https://github.com/koamishin/koakademy-desktop/pull/{i}) and `code_{i}` across modules.");
    }
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var hugeRes = UpdateSummaryFormatter.Format(hugeSb.ToString());
    sw.Stop();
    Check(sw.ElapsedMilliseconds < 1000 && hugeRes.Highlights.Count == 3 && hugeRes.Highlights.Sum(h => h.Length) <= 240 && hugeRes.HasMoreDetails,
        "100KB release notes condense quickly within concise character budget");

    var pathological = "- " + new string('*', 2000) + " " + new string('[', 500) + "text" + new string('_', 2000);
    sw.Restart();
    var pathRes = UpdateSummaryFormatter.Format(pathological);
    sw.Stop();
    Check(sw.ElapsedMilliseconds < 1000 && !pathRes.Headline.Contains("**", StringComparison.Ordinal),
        "Pathological repeated markdown markers do not trigger catastrophic backtracking");

    // Regression checks for Defect 3 (UTF-16 surrogate pair boundary truncation) & Defect 4 (~~~ fences, multi-line links, parens URLs, math < >, bare \r)
    var unclosedTilde = UpdateSummaryFormatter.Format("- Visible item\n~~~\nsecret tilde command\n");
    Check(!unclosedTilde.Highlights.Any(h => h.Contains("secret", StringComparison.OrdinalIgnoreCase) || h.Contains("~~~", StringComparison.Ordinal)),
        "Unclosed ~~~ code fence is stripped");

    var multiLineLink = UpdateSummaryFormatter.Format("- Check out [multi\nline link](https://example.test/path) for details");
    Check(multiLineLink.Headline == "Check out multi line link for details"
        && !multiLineLink.Highlights.Any(h => h.Contains("](", StringComparison.Ordinal) || h.Contains("https://", StringComparison.OrdinalIgnoreCase)),
        "Multi-line markdown links preserve label and never leak raw URL markers");

    var emojiNoSpace = UpdateSummaryFormatter.Format("- " + new string('A', 24) + "🚀" + "tail", maxHighlights: 3, maxHighlightChars: 26, maxTotalChars: 240);
    var emojiEarlySpace = UpdateSummaryFormatter.Format("- Hello " + new string('x', 18) + "🚀" + "end", maxHighlights: 3, maxHighlightChars: 26, maxTotalChars: 240);
    Check(IsValidUtf16(emojiNoSpace.Headline) && emojiNoSpace.Headline.Length <= 26
        && IsValidUtf16(emojiEarlySpace.Headline) && emojiEarlySpace.Headline.Length <= 26,
        "Truncation near emoji surrogate pairs never produces broken UTF-16 surrogates");

    var crOnly = UpdateSummaryFormatter.Format("## What's New\r- Item A\r- Item B\r");
    var lfOnly = UpdateSummaryFormatter.Format("## What's New\n- Item A\n- Item B\n");
    Check(crOnly.Highlights.SequenceEqual(lfOnly.Highlights),
        "Bare CR line endings normalize identically to LF");

    var htmlAndMath = UpdateSummaryFormatter.Format("- Fixed <b>button alignment</b> and <script>alert(1)</script> issue\n- Improved speed when count < 10 and limit > 5");
    Check(htmlAndMath.Highlights.Count == 2
        && !htmlAndMath.Highlights[0].Contains("<b>", StringComparison.Ordinal)
        && !htmlAndMath.Highlights[0].Contains("<script>", StringComparison.Ordinal)
        && htmlAndMath.Highlights[1].Contains("count < 10 and limit > 5", StringComparison.Ordinal),
        "Raw HTML tags are stripped while math comparisons '< ... >' remain intact");

    var parenUrl = UpdateSummaryFormatter.Format("- See [Release Notes (Wiki)](https://en.wikipedia.org/wiki/KoAkademy_(software)) for info");
    Check(parenUrl.Headline == "See Release Notes (Wiki) for info",
        "Markdown link URLs containing balanced parentheses strip cleanly without dangling ')'");
}

// -----------------------------------------------------------------------------
// 2. UpdateReleaseEvaluator contracts
// -----------------------------------------------------------------------------
{
    (string Input, bool ExpectedOk, Version? ExpectedVersion)[] semVerCases =
    [
        ("v0.26.0", true, new Version(0, 26, 0)),
        ("V1.2.3", true, new Version(1, 2, 3)),
        ("0.26.1-beta.2+sha.99", true, new Version(0, 26, 1)),
        ("v1.2.3-beta.1", true, new Version(1, 2, 3)),
        ("v1.2", true, new Version(1, 2, 0)),
        ("v1.2.3.4", true, new Version(1, 2, 3)),
        ("2.4", true, new Version(2, 4, 0)),
        ("release-2026", false, null),
        ("1", false, null),
        ("", false, null),
        ("   ", false, null),
        ("nightly-latest", false, null),
    ];

    foreach (var (input, expectedOk, expectedVer) in semVerCases)
    {
        var ok = UpdateReleaseEvaluator.TryParseSemVer(input, out var parsed);
        Check(ok == expectedOk && (!expectedOk || parsed == expectedVer),
            $"TryParseSemVer handles '{input}'");
    }

    Check(UpdateReleaseEvaluator.FormatVersion(new Version(0, 26, 0)) == "0.26.0",
        "FormatVersion formats 3-part SemVer");
    Check(UpdateReleaseEvaluator.FormatVersion(new Version(1, 2, 3, 9)) == "1.2.3",
        "FormatVersion normalizes 4-part Version to 3 parts");

    Check(UpdateReleaseEvaluator.FormatBytes(0) == "—" && UpdateReleaseEvaluator.FormatBytes(-10) == "—",
        "FormatBytes renders non-positive sizes as em-dash");
    Check(UpdateReleaseEvaluator.FormatBytes(512) == "512 B"
        && UpdateReleaseEvaluator.FormatBytes(2048) == "2 KB"
        && UpdateReleaseEvaluator.FormatBytes(5L * 1024 * 1024) == "5 MB"
        && UpdateReleaseEvaluator.FormatBytes(2L * 1024 * 1024 * 1024) == "2 GB",
        "FormatBytes scales B, KB, MB, and GB accurately");

    (string Url, bool Trusted)[] uriCases =
    [
        ("https://github.com/koamishin/koakademy-desktop/releases/download/v0.26.0/setup.exe", true),
        ("https://objects.githubusercontent.com/github-production-release-asset/123", true),
        ("https://release-assets.githubusercontent.com/asset.msi", true),
        ("http://github.com/koamishin/koakademy-desktop/releases/download/v0.26.0/setup.exe", false),
        ("https://evilgithub.com/setup.exe", false),
        ("https://github.com.attacker.test/setup.exe", false),
        ("https://example.test/setup.exe", false),
        ("https://user@github.com/koamishin/koakademy-desktop/releases/download/v0.26.0/setup.exe", false),
        ("https://user:pass@objects.githubusercontent.com/setup.exe", false),
        ("https://objects.githubusercontent.com./setup.exe", false),
        ("javascript:alert(1)", false),
        ("file:///C:/Windows/System32/calc.exe", false),
        ("/releases/download/v0.26.0/setup.exe", false),
        ("not-a-url", false),
    ];

    foreach (var (url, trusted) in uriCases)
    {
        var actual = UpdateReleaseEvaluator.IsTrustedHttpsDownloadUri(url, out var parsedUri);
        Check(actual == trusted && (!trusted || parsedUri.Scheme == Uri.UriSchemeHttps),
            $"IsTrustedHttpsDownloadUri enforces HTTPS GitHub hosts for '{url}'");
    }

    var validHex = new string('a', 64);
    Check(UpdateReleaseEvaluator.ExtractSha256FromDigest("sha256:" + validHex) == validHex,
        "ExtractSha256FromDigest extracts valid 64-char sha256 digest");
    Check(UpdateReleaseEvaluator.ExtractSha256FromDigest("SHA256:" + validHex.ToUpperInvariant())?.Equals(validHex, StringComparison.OrdinalIgnoreCase) == true,
        "ExtractSha256FromDigest handles uppercase prefix and hex");
    Check(UpdateReleaseEvaluator.ExtractSha256FromDigest("md5:" + validHex) is null
        && UpdateReleaseEvaluator.ExtractSha256FromDigest("sha256:short") is null
        && UpdateReleaseEvaluator.ExtractSha256FromDigest(null) is null,
        "ExtractSha256FromDigest rejects non-sha256 or malformed digests");

    var sampleAssets = new List<GitHubReleaseAssetDto>
    {
        new("KoAkademyDesktop-win-x64-setup.exe", "https://github.com/x/y/releases/download/v0.26.0/KoAkademyDesktop-win-x64-setup.exe", 42_000_000, "application/octet-stream", "sha256:" + validHex),
        new("KoAkademyDesktop-win-arm64-setup.exe", "https://github.com/x/y/releases/download/v0.26.0/KoAkademyDesktop-win-arm64-setup.exe", 41_000_000, "application/octet-stream", null),
        new("KoAkademyDesktop-win-x86-setup.exe", "https://github.com/x/y/releases/download/v0.26.0/KoAkademyDesktop-win-x86-setup.exe", 40_000_000, "application/octet-stream", null),
        new("KoAkademyDesktop-win-x64.msi", "https://github.com/x/y/releases/download/v0.26.0/KoAkademyDesktop-win-x64.msi", 45_000_000, "application/octet-stream", null),
        new("KoAkademyDesktop-win-arm64.msix", "https://github.com/x/y/releases/download/v0.26.0/KoAkademyDesktop-win-arm64.msix", 48_000_000, "application/octet-stream", null),
        new("SHA256SUMS.txt", "https://github.com/x/y/releases/download/v0.26.0/SHA256SUMS.txt", 256, "text/plain", null),
    };

    Check(UpdateReleaseEvaluator.SelectBestInstallerAsset(sampleAssets, "win-x64", AppInstallChannel.InnoSetup)?.Name == "KoAkademyDesktop-win-x64-setup.exe",
        "SelectBestInstallerAsset chooses win-x64 setup EXE for InnoSetup");
    Check(UpdateReleaseEvaluator.SelectBestInstallerAsset(sampleAssets, "win-x64", AppInstallChannel.Msi)?.Name == "KoAkademyDesktop-win-x64.msi",
        "SelectBestInstallerAsset chooses win-x64 MSI for Msi channel");
    Check(UpdateReleaseEvaluator.SelectBestInstallerAsset(sampleAssets, "win-arm64", AppInstallChannel.Msix)?.Name == "KoAkademyDesktop-win-arm64.msix",
        "SelectBestInstallerAsset chooses win-arm64 MSIX for Msix channel");
    Check(UpdateReleaseEvaluator.SelectBestInstallerAsset(sampleAssets, "win-x86", AppInstallChannel.Portable)?.Name == "KoAkademyDesktop-win-x86-setup.exe",
        "SelectBestInstallerAsset chooses win-x86 installer for Portable channel");
    Check(UpdateReleaseEvaluator.SelectBestInstallerAsset([], "win-x64", AppInstallChannel.InnoSetup) is null,
        "SelectBestInstallerAsset returns null when asset list is empty");

    var current = new Version(0, 25, 0);
    var newerDto = new GitHubReleaseDto(
        TagName: "v0.26.0",
        Name: "KoAkademy v0.26.0",
        Body: "- Seamless startup check",
        HtmlUrl: "https://github.com/koamishin/koakademy-desktop/releases/tag/v0.26.0",
        Draft: false,
        Prerelease: false,
        PublishedAt: new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero),
        Assets: sampleAssets);

    var draftRes = UpdateReleaseEvaluator.EvaluateReleaseDto(newerDto with { Draft = true }, current, null, includeSkipped: false, isAutomatic: true, "win-x64", AppInstallChannel.InnoSetup);
    var preRes = UpdateReleaseEvaluator.EvaluateReleaseDto(newerDto with { Prerelease = true }, current, null, includeSkipped: false, isAutomatic: true, "win-x64", AppInstallChannel.InnoSetup);
    var equalRes = UpdateReleaseEvaluator.EvaluateReleaseDto(newerDto with { TagName = "v0.25.0" }, current, null, includeSkipped: false, isAutomatic: true, "win-x64", AppInstallChannel.InnoSetup);
    var olderRes = UpdateReleaseEvaluator.EvaluateReleaseDto(newerDto with { TagName = "v0.24.9" }, current, null, includeSkipped: false, isAutomatic: true, "win-x64", AppInstallChannel.InnoSetup);
    Check(draftRes is { IsSuccess: true, IsUpdateAvailable: false }
        && preRes is { IsSuccess: true, IsUpdateAvailable: false }
        && equalRes is { IsSuccess: true, IsUpdateAvailable: false }
        && olderRes is { IsSuccess: true, IsUpdateAvailable: false },
        "Draft, prerelease, equal, and older releases are ignored without error");

    var skippedAuto = UpdateReleaseEvaluator.EvaluateReleaseDto(newerDto, current, "v0.26.0", includeSkipped: false, isAutomatic: true, "win-x64", AppInstallChannel.InnoSetup);
    Check(skippedAuto is { IsSuccess: true, IsUpdateAvailable: false, WasSkipped: true, IsAutomaticCheck: true, LatestRelease: not null },
        "Skipped version suppresses auto-update availability when includeSkipped is false");

    var skippedManual = UpdateReleaseEvaluator.EvaluateReleaseDto(newerDto, current, "0.26.0", includeSkipped: true, isAutomatic: false, "win-x64", AppInstallChannel.InnoSetup);
    Check(skippedManual is { IsSuccess: true, IsUpdateAvailable: true, WasSkipped: false, IsAutomaticCheck: false }
        && skippedManual.LatestRelease?.ExpectedSha256 == validHex
        && skippedManual.LatestRelease?.ChecksumsDownloadUrl?.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal) == true,
        "Manual check with includeSkipped=true surfaces skipped release with SHA256 metadata");

    // Regression checks for Defect 1 (untrusted HtmlUrl sanitization in EvaluateReleaseDto)
    foreach (var badHtmlUrl in new[]
    {
        "file:///C:/Windows/System32/calc.exe",
        "javascript:alert(1)",
        "https://user@github.com/koamishin/koakademy-desktop/releases",
        "https://evil.example/releases",
        "http://github.com/koamishin/koakademy-desktop/releases",
    })
    {
        var sanitizedRes = UpdateReleaseEvaluator.EvaluateReleaseDto(
            newerDto with { HtmlUrl = badHtmlUrl },
            current,
            null,
            includeSkipped: false,
            isAutomatic: true,
            "win-x64",
            AppInstallChannel.InnoSetup);
        Check(sanitizedRes.LatestRelease?.HtmlUrl == UpdateReleaseEvaluator.DefaultReleasesPageUrl,
            $"EvaluateReleaseDto sanitizes untrusted HtmlUrl '{badHtmlUrl}' to default releases URL");
    }

    // HTTP mock tests for FetchAndEvaluateLatestReleaseAsync
    const string apiUrl = "https://api.github.com/repos/koamishin/koakademy-desktop/releases/latest";
    var okJson = $$"""
        {
          "tag_name": "v0.26.0",
          "name": "KoAkademy v0.26.0",
          "body": "- Faster startup\n- Concise update prompt",
          "html_url": "https://github.com/koamishin/koakademy-desktop/releases/tag/v0.26.0",
          "draft": false,
          "prerelease": false,
          "published_at": "2026-12-10T08:00:00Z",
          "assets": [
            {
              "name": "KoAkademyDesktop-win-x64-setup.exe",
              "browser_download_url": "https://github.com/koamishin/koakademy-desktop/releases/download/v0.26.0/KoAkademyDesktop-win-x64-setup.exe",
              "size": 42000000,
              "content_type": "application/octet-stream",
              "digest": "sha256:{{validHex}}"
            }
          ]
        }
        """;

    var http200 = await RunFetch(new MockReleaseHandler(HttpStatusCode.OK, okJson), apiUrl, current);
    Check(http200 is { IsSuccess: true, IsUpdateAvailable: true, IsAutomaticCheck: true } && http200.LatestRelease?.VersionString == "0.26.0",
        "FetchAndEvaluateLatestReleaseAsync parses HTTP 200 release payload");

    var http404 = await RunFetch(new MockReleaseHandler(HttpStatusCode.NotFound, """{"message":"Not Found"}"""), apiUrl, current);
    Check(http404 is { IsSuccess: true, IsUpdateAvailable: false },
        "FetchAndEvaluateLatestReleaseAsync treats HTTP 404 as no published updates");

    var http403 = await RunFetch(new MockReleaseHandler(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}"""), apiUrl, current);
    var http429 = await RunFetch(new MockReleaseHandler(HttpStatusCode.TooManyRequests, """{"message":"Too Many Requests"}"""), apiUrl, current);
    var http500 = await RunFetch(new MockReleaseHandler(HttpStatusCode.InternalServerError, "Internal Server Error"), apiUrl, current);
    var badJson = await RunFetch(new MockReleaseHandler(HttpStatusCode.OK, "{not-valid-json"), apiUrl, current);
    var netFail = await RunFetch(new MockReleaseHandler(throwException: new HttpRequestException("Network unreachable")), apiUrl, current);
    Check(!http403.IsSuccess && !http429.IsSuccess && !http500.IsSuccess && !badJson.IsSuccess && !netFail.IsSuccess
        && !http403.IsUpdateAvailable && !http429.IsUpdateAvailable && !http500.IsUpdateAvailable && !badJson.IsUpdateAvailable && !netFail.IsUpdateAvailable,
        "HTTP 403/429/500, malformed JSON, and network failures return non-throwing unsuccessful UpdateCheckResult");

    // CancellationToken vs HttpClient timeout differentiation
    using var cancelledCts = new CancellationTokenSource();
    cancelledCts.Cancel();
    var userCancelRethrown = false;
    try
    {
        using var cancelClient = new HttpClient(new MockReleaseHandler(
            throwException: new TaskCanceledException("cancelled", null, cancelledCts.Token)));
        await UpdateReleaseEvaluator.FetchAndEvaluateLatestReleaseAsync(
            cancelClient, apiUrl, current, null, false, true, "win-x64", AppInstallChannel.InnoSetup, cancelledCts.Token);
    }
    catch (OperationCanceledException)
    {
        userCancelRethrown = true;
    }
    Check(userCancelRethrown,
        "FetchAndEvaluateLatestReleaseAsync rethrows OperationCanceledException when caller ct is cancelled");

    var timeoutFetch = await RunFetch(
        new MockReleaseHandler(throwException: new TaskCanceledException("HttpClient.Timeout elapsed")),
        apiUrl,
        current);
    Check(!timeoutFetch.IsSuccess && !timeoutFetch.IsUpdateAvailable
        && timeoutFetch.Message?.Contains("timed out", StringComparison.OrdinalIgnoreCase) == true,
        "FetchAndEvaluateLatestReleaseAsync turns HttpClient timeout into non-throwing timeout result");

    // VerifyFileSha256Async against real temporary file
    var tempFile = Path.Combine(Path.GetTempPath(), $"ko-update-test-{Guid.NewGuid():N}.bin");
    try
    {
        var payloadBytes = Encoding.UTF8.GetBytes("koakademy-update-integrity-check");
        await File.WriteAllBytesAsync(tempFile, payloadBytes);
        var expectedFileHex = Convert.ToHexString(SHA256.HashData(payloadBytes));
        var matchUpper = await UpdateReleaseEvaluator.VerifyFileSha256Async(tempFile, expectedFileHex, CancellationToken.None);
        var matchLower = await UpdateReleaseEvaluator.VerifyFileSha256Async(tempFile, expectedFileHex.ToLowerInvariant(), CancellationToken.None);
        var mismatch = await UpdateReleaseEvaluator.VerifyFileSha256Async(tempFile, new string('0', 64), CancellationToken.None);
        Check(matchUpper && matchLower && !mismatch,
            "VerifyFileSha256Async validates matching checksums case-insensitively and rejects mismatches");
    }
    finally
    {
        try { File.Delete(tempFile); } catch { }
    }

    // BuildSimulatedRelease
    var simDefault = UpdateReleaseEvaluator.BuildSimulatedRelease(current, null);
    var simExplicit = UpdateReleaseEvaluator.BuildSimulatedRelease(current, "0.99.0");
    var simSummary = UpdateSummaryFormatter.Format(simDefault.ReleaseNotes);
    Check(simDefault.IsSimulated && simDefault.ParsedVersion > current,
        "BuildSimulatedRelease produces a simulated release strictly newer than current version");
    Check(simExplicit.IsSimulated && simExplicit.VersionString == "0.99.0" && simExplicit.ParsedVersion == new Version(0, 99, 0),
        "BuildSimulatedRelease honors explicit requested version");
    Check(simSummary.Highlights.Count >= 1,
        "Simulated release notes condense cleanly via UpdateSummaryFormatter");
    AssertNoRawMarkdownLeakage(simSummary, UpdateSummaryFormatter.FormatPlainText(simDefault.ReleaseNotes));
}

// -----------------------------------------------------------------------------
// 3. UpdateCheckCoordinator contracts
// -----------------------------------------------------------------------------
{
    var ready = new PromptEligibilityContext(
        IsStandaloneIdMaker: false,
        IsDebugCaptureMode: false,
        IsWorkstationLocked: false,
        IsWindowVisible: true,
        IsWindowMinimized: false,
        HasOpenModalDialog: false,
        IsXamlRootReady: true);

    var release26 = UpdateReleaseEvaluator.BuildSimulatedRelease(new Version(0, 25, 0), "0.26.0");
    var release27 = UpdateReleaseEvaluator.BuildSimulatedRelease(new Version(0, 25, 0), "0.27.0");
    var release28 = UpdateReleaseEvaluator.BuildSimulatedRelease(new Version(0, 25, 0), "0.28.0");
    var release29 = UpdateReleaseEvaluator.BuildSimulatedRelease(new Version(0, 25, 0), "0.29.0");

    var coordinator = new UpdateCheckCoordinator();

    // Non-auto, error, up-to-date, skipped, standalone, debug capture -> None
    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release26, "avail", WasSkipped: false, IsAutomaticCheck: false), ready) == UpdatePromptAction.None,
        "Manual check results do not auto-trigger prompt coordinator");
    Check(coordinator.OnCheckResult(new UpdateCheckResult(false, false, "0.25.0", null, "err", WasSkipped: false, IsAutomaticCheck: true), ready) == UpdatePromptAction.None,
        "Failed auto-check is silently dropped");
    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, false, "0.25.0", release26, "up to date", WasSkipped: false, IsAutomaticCheck: true), ready) == UpdatePromptAction.None,
        "Up-to-date auto-check produces no prompt");
    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release26, "skipped", WasSkipped: true, IsAutomaticCheck: true), ready) == UpdatePromptAction.None,
        "Skipped release is silently dropped");
    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release26, "avail", WasSkipped: false, IsAutomaticCheck: true), ready with { IsStandaloneIdMaker = true }) == UpdatePromptAction.None
        && !coordinator.HasDeferredPrompt,
        "Standalone ID Maker mode suppresses and does not defer update prompts");
    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release26, "avail", WasSkipped: false, IsAutomaticCheck: true), ready with { IsDebugCaptureMode = true }) == UpdatePromptAction.None
        && !coordinator.HasDeferredPrompt,
        "Debug capture mode suppresses and does not defer update prompts");

    // Deferral across all 5 transient blockers
    PromptEligibilityContext[] blockers =
    [
        ready with { IsWorkstationLocked = true },
        ready with { IsWindowVisible = false },
        ready with { IsWindowMinimized = true },
        ready with { HasOpenModalDialog = true },
        ready with { IsXamlRootReady = false },
    ];

    foreach (var blockedCtx in blockers)
    {
        var c = new UpdateCheckCoordinator();
        var action = c.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release26, "avail", WasSkipped: false, IsAutomaticCheck: true), blockedCtx);
        Check(action == UpdatePromptAction.DeferPrompt && c.HasDeferredPrompt,
            "Auto-prompt defers when window/lock/modal/XamlRoot is not ready");
        Check(c.TryConsumeDeferredPrompt(blockedCtx) is null && c.HasDeferredPrompt,
            "Deferred prompt remains queued while blocker persists");
        var consumed = c.TryConsumeDeferredPrompt(ready);
        Check(consumed?.VersionString == "0.26.0" && !c.HasDeferredPrompt,
            "Deferred prompt is consumed once eligibility context clears");
        Check(c.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release26, "avail", WasSkipped: false, IsAutomaticCheck: true), ready) == UpdatePromptAction.None,
            "Consumed deferred version is deduplicated for the rest of the session");
    }

    // Immediate show & session deduplication (Later never re-prompts)
    var auto26 = new UpdateCheckResult(true, true, "0.25.0", release26, "avail", WasSkipped: false, IsAutomaticCheck: true);
    Check(coordinator.OnCheckResult(auto26, ready) == UpdatePromptAction.ShowPromptNow,
        "Eligible auto-check prompts immediately");
    Check(coordinator.OnCheckResult(auto26, ready) == UpdatePromptAction.None,
        "Same version never auto-prompts twice in the same session");

    coordinator.MarkVersionHandled("0.27.0");
    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release27, "avail", WasSkipped: false, IsAutomaticCheck: true), ready) == UpdatePromptAction.None,
        "MarkVersionHandled prevents subsequent auto-prompt for handled version");

    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release28, "avail", WasSkipped: false, IsAutomaticCheck: true), ready with { HasOpenModalDialog = true }) == UpdatePromptAction.DeferPrompt,
        "Version 0.28.0 defers while another modal is open");
    coordinator.MarkVersionHandled("0.28.0");
    Check(!coordinator.HasDeferredPrompt && coordinator.TryConsumeDeferredPrompt(ready) is null,
        "MarkVersionHandled clears matching deferred release");

    Check(coordinator.OnCheckResult(new UpdateCheckResult(true, true, "0.25.0", release29, "avail", WasSkipped: false, IsAutomaticCheck: true), ready) == UpdatePromptAction.ShowPromptNow,
        "A newer unhandled version still prompts automatically");

    // Concurrent stress test across 20 tasks interleaving OnCheckResult, TryConsumeDeferredPrompt, MarkVersionHandled
    var concurrentCoord = new UpdateCheckCoordinator();
    var concurrentAuto = new UpdateCheckResult(true, true, "0.25.0", release29, "avail", WasSkipped: false, IsAutomaticCheck: true);
    var concurrentBlocked = ready with { HasOpenModalDialog = true };
    var showWins = 0;
    var consumeWins = 0;
    var stressTasks = Enumerable.Range(0, 20).Select(t => Task.Run(() =>
    {
        for (var step = 0; step < 200; step++)
        {
            if (concurrentCoord.OnCheckResult(concurrentAuto, (t + step) % 3 == 0 ? concurrentBlocked : ready) == UpdatePromptAction.ShowPromptNow)
            {
                Interlocked.Increment(ref showWins);
            }
            if (concurrentCoord.TryConsumeDeferredPrompt(ready) is not null)
            {
                Interlocked.Increment(ref consumeWins);
            }
            if (step == 150)
            {
                concurrentCoord.MarkVersionHandled("0.29.0");
            }
        }
    })).ToArray();
    await Task.WhenAll(stressTasks);
    Check(showWins + consumeWins <= 1,
        "UpdateCheckCoordinator never auto-prompts the same version more than once under 20-thread contention");
}

// -----------------------------------------------------------------------------
// 4. UpdateSimulationOptions contracts
// -----------------------------------------------------------------------------
{
    var off = UpdateSimulationOptions.Resolve([], null, _ => null);
    Check(!off.Enabled && off.TargetVersion is null && off.StartupDelayMs == 2500,
        "Simulation defaults to disabled with 2500ms startup delay");

    var argFlag = UpdateSimulationOptions.Resolve(["KoAkademyDesktop.dll", "--simulate-update"], null, _ => null);
    Check(argFlag.Enabled && argFlag.TargetVersion is null && argFlag.StartupDelayMs == 350,
        "--simulate-update CLI flag enables simulation with 350ms startup delay");

    var argVer = UpdateSimulationOptions.Resolve(["--simulate-update=0.99.0"], null, _ => null);
    Check(argVer.Enabled && argVer.TargetVersion == "0.99.0" && argVer.StartupDelayMs == 350,
        "--simulate-update=<ver> sets explicit target version");

    var launchArgVer = UpdateSimulationOptions.Resolve(null, "--other --simulate-update=0.99.0", _ => null);
    Check(launchArgVer.Enabled && launchArgVer.TargetVersion == "0.99.0" && launchArgVer.StartupDelayMs == 350,
        "launchArguments --simulate-update=<ver> resolves simulation options");

    var launchFlag = UpdateSimulationOptions.Resolve(null, "--simulate-update", _ => null);
    Check(launchFlag.Enabled && launchFlag.StartupDelayMs == 350,
        "launchArguments --simulate-update resolves simulation options");

    foreach (var truthy in new[] { "1", "true", "TRUE", "yes", "Yes" })
    {
        var envOpt = UpdateSimulationOptions.Resolve(null, null, key => key == "KOAKADEMY_SIMULATE_UPDATE" ? truthy : null);
        Check(envOpt.Enabled && envOpt.TargetVersion is null && envOpt.StartupDelayMs == 350,
            $"KOAKADEMY_SIMULATE_UPDATE={truthy} enables simulation");
    }

    var envVer = UpdateSimulationOptions.Resolve(null, null, key => key == "KOAKADEMY_SIMULATE_UPDATE" ? "0.99.0" : null);
    Check(envVer.Enabled && envVer.TargetVersion == "0.99.0" && envVer.StartupDelayMs == 350,
        "KOAKADEMY_SIMULATE_UPDATE=<ver> enables simulation with explicit version");

    var envOff = UpdateSimulationOptions.Resolve(null, null, key => key == "KOAKADEMY_SIMULATE_UPDATE" ? "0" : null);
    Check(!envOff.Enabled && envOff.StartupDelayMs == 2500,
        "KOAKADEMY_SIMULATE_UPDATE=0 keeps simulation disabled");
}

Console.WriteLine($"Passed {checks} update workflow contract checks.");

static async Task<UpdateCheckResult> RunFetch(MockReleaseHandler handler, string apiUrl, Version currentVersion)
{
    using var client = new HttpClient(handler);
    return await UpdateReleaseEvaluator.FetchAndEvaluateLatestReleaseAsync(
        client,
        apiUrl,
        currentVersion,
        skippedVersion: null,
        includeSkipped: false,
        isAutomatic: true,
        arch: "win-x64",
        channel: AppInstallChannel.InnoSetup,
        ct: CancellationToken.None);
}

void AssertNoRawMarkdownLeakage(ConciseUpdateSummary summary, string plainText)
{
    string[] forbidden = ["###", "##", "**", "__", "`", "](https://", "```", "<!--"];
    foreach (var token in forbidden)
    {
        Check(!summary.Headline.Contains(token, StringComparison.Ordinal)
            && !plainText.Contains(token, StringComparison.Ordinal)
            && summary.Highlights.All(h => !h.Contains(token, StringComparison.Ordinal)),
            $"No raw markdown token '{token}' leaks into formatted update summary");
    }
}

static bool ContainsText(ConciseUpdateSummary summary, string needle) =>
    summary.Headline.Contains(needle, StringComparison.OrdinalIgnoreCase)
    || summary.Highlights.Any(h => h.Contains(needle, StringComparison.OrdinalIgnoreCase));

static bool ContainsAny(ConciseUpdateSummary summary, string plainText, params string[] needles) =>
    needles.Any(n => ContainsText(summary, n) || plainText.Contains(n, StringComparison.OrdinalIgnoreCase));

static bool IsValidUtf16(string value)
{
    for (var i = 0; i < value.Length; i++)
    {
        if (char.IsHighSurrogate(value[i]))
        {
            if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
            {
                return false;
            }
            i++;
        }
        else if (char.IsLowSurrogate(value[i]))
        {
            return false;
        }
    }

    return true;
}

void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new InvalidOperationException(description);
    }

    checks++;
}

sealed class MockReleaseHandler(
    HttpStatusCode status = HttpStatusCode.OK,
    string body = "{}",
    Exception? throwException = null) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (throwException is not null)
        {
            throw throwException;
        }

        return Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
    }
}
