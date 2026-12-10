using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;
using KoAkademyDesktop.Services.Auth;
using Microsoft.UI.Xaml;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace KoAkademyDesktop.Services.Theming;

public sealed record BrandingSyncResult(
    bool IsSuccess,
    string AppName,
    bool HasIcon,
    string? Message = null);

public sealed partial class AppBrandingService
{
    public const string DefaultAppName = BrandConfig.AppName;
    private const string DefaultIconRelativePath = "Assets/AppIcon.ico";
    private const string DefaultBrandLogoRelativePath = "Assets/BrandLogo.png";
    private const long MaxIconBytes = 5L * 1024 * 1024;
    private const int MaxHtmlBytes = 256 * 1024;

    private static readonly int[] IcoFrameSizes = [16, 32, 48, 64, 256];

    private readonly ServerProfileService _profileService;
    private readonly KoAkademyApiClient _apiClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Win32TaskbarBrandingHelper _taskbarBranding = new();
    private readonly string _brandingRootDir;

    private Window? _attachedWindow;
    private bool _windowActivated;

    public AppBrandingService(
        ServerProfileService profileService,
        KoAkademyApiClient apiClient,
        IHttpClientFactory httpClientFactory)
    {
        _profileService = profileService;
        _apiClient = apiClient;
        _httpClientFactory = httpClientFactory;
        _brandingRootDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder,
            "Branding");

        LoadStateFromActiveProfile();
    }

    public string CurrentAppName { get; private set; } = DefaultAppName;

    public string CurrentBrandInitial => ComputeInitial(CurrentAppName);

    public string? CurrentIconPngPath { get; private set; }

    public string? CurrentIconIcoPath { get; private set; }

    public string? CurrentLogoUrl { get; private set; }

    public bool HasServerIcon { get; private set; }

    public bool HasCustomIcon =>
        !string.IsNullOrWhiteSpace(CurrentIconPngPath) && File.Exists(CurrentIconPngPath);

    public event EventHandler? BrandingChanged;

    public void AttachWindow(Window window)
    {
        if (_attachedWindow is not null)
        {
            _attachedWindow.Activated -= AttachedWindow_Activated;
            _attachedWindow.Closed -= AttachedWindow_Closed;
        }

        _attachedWindow = window;
        _windowActivated = false;
        _attachedWindow.Activated += AttachedWindow_Activated;
        _attachedWindow.Closed += AttachedWindow_Closed;

        _profileService.ProfilesChanged -= ProfileService_ProfilesChanged;
        _profileService.ProfilesChanged += ProfileService_ProfilesChanged;

        ApplyActiveServerBrandingFromCache();
    }

    private void AttachedWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (!_windowActivated)
        {
            _windowActivated = true;
        }
    }

    private void AttachedWindow_Closed(object sender, WindowEventArgs args)
    {
        _taskbarBranding.Dispose();
    }

    public void ApplyActiveServerBrandingFromCache()
    {
        LoadStateFromActiveProfile();
        ApplyWindowChrome();
        BrandingChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateUnreadBadge(int unreadCount)
    {
        if (_attachedWindow is null)
        {
            return;
        }

        _taskbarBranding.SetTaskbarBadgeCount(_attachedWindow, unreadCount);
    }

    public async Task<BrandingSyncResult> SyncServerBrandingAsync(
        ServerProfile server,
        ServerProbeResult? existingProbe = null,
        bool forceRefreshIcon = false,
        bool syncDisplayName = false,
        CancellationToken ct = default)
    {
        var probe = existingProbe ?? await _apiClient.ProbeServerAsync(server.BaseUrl, ct);
        if (!probe.IsReachable)
        {
            if (string.Equals(server.Id, _profileService.GetActiveProfile().Id, StringComparison.Ordinal))
            {
                ApplyActiveServerBrandingFromCache();
            }

            return new BrandingSyncResult(
                IsSuccess: false,
                AppName: server.EffectiveAppName,
                HasIcon: !string.IsNullOrWhiteSpace(server.CachedIconPngPath) && File.Exists(server.CachedIconPngPath),
                Message: probe.ErrorMessage ?? "Server is unreachable.");
        }

        var resolvedAppName = !string.IsNullOrWhiteSpace(probe.InstitutionName)
            && (!BrandConfig.IsWhiteLabelBuild || !KoAkademyApiClient.IsGenericPlatformName(probe.InstitutionName))
            ? probe.InstitutionName.Trim()
            : (!string.IsNullOrWhiteSpace(server.BrandingAppName) ? server.BrandingAppName : DefaultAppName);

        string? cachedPngPath = server.CachedIconPngPath;
        string? cachedIcoPath = server.CachedIconIcoPath;
        string? resolvedLogoUrl = probe.LogoUrl ?? probe.FaviconUrl ?? server.BrandingLogoUrl;

        var needsIconFetch = forceRefreshIcon
            || string.IsNullOrWhiteSpace(cachedPngPath)
            || !File.Exists(cachedPngPath)
            || string.IsNullOrWhiteSpace(cachedIcoPath)
            || !File.Exists(cachedIcoPath)
            || (!string.IsNullOrWhiteSpace(probe.LogoUrl)
                && !string.Equals(probe.LogoUrl, server.BrandingLogoUrl, StringComparison.OrdinalIgnoreCase));

        if (needsIconFetch)
        {
            var candidates = BuildIconCandidates(server.BaseUrl, probe.LogoUrl, probe.FaviconUrl);
            var fetched = await DownloadAndConvertFirstValidIconAsync(server.Id, server.BaseUrl, candidates, ct);
            if (fetched is not null)
            {
                cachedPngPath = fetched.Value.PngPath;
                cachedIcoPath = fetched.Value.IcoPath;
                resolvedLogoUrl = fetched.Value.SourceUrl;
            }
        }

        var shouldSyncDisplayName = syncDisplayName
            || KoAkademyApiClient.IsGenericPlatformName(server.BrandingAppName)
            || KoAkademyApiClient.IsGenericPlatformName(server.Name);

        var updated = _profileService.UpdateProfileBranding(
            profileId: server.Id,
            appName: resolvedAppName,
            shortName: probe.ShortName,
            logoUrl: resolvedLogoUrl,
            themeColor: probe.ThemeColor,
            cachedPngPath: cachedPngPath,
            cachedIcoPath: cachedIcoPath,
            syncDisplayName: shouldSyncDisplayName);

        var finalProfile = updated ?? server;
        if (string.Equals(finalProfile.Id, _profileService.GetActiveProfile().Id, StringComparison.Ordinal))
        {
            ApplyActiveServerBrandingFromCache();
        }

        var hasIcon = !string.IsNullOrWhiteSpace(finalProfile.CachedIconPngPath)
            && File.Exists(finalProfile.CachedIconPngPath);

        var statusMessage = hasIcon
            ? $"Applied branding for {finalProfile.EffectiveAppName} (name & icon)."
            : $"Applied server name ({finalProfile.EffectiveAppName}); using default icon.";

        return new BrandingSyncResult(
            IsSuccess: true,
            AppName: finalProfile.EffectiveAppName,
            HasIcon: hasIcon,
            Message: statusMessage);
    }

    public async Task SyncFromBootstrapBrandingAsync(
        ServerProfile server,
        DesktopBrandingDto branding,
        CancellationToken ct = default)
    {
        var candidates = new[]
        {
            branding.OrganizationName,
            branding.AppName,
            server.BrandingAppName,
            branding.OrganizationShortName,
            branding.AppShortName,
        };

        var appName = candidates.FirstOrDefault(c => !KoAkademyApiClient.IsGenericPlatformName(c))?.Trim()
            ?? (BrandConfig.IsWhiteLabelBuild
                ? (!string.IsNullOrWhiteSpace(server.BrandingAppName) ? server.BrandingAppName : DefaultAppName)
                : (!string.IsNullOrWhiteSpace(branding.AppName) ? branding.AppName.Trim() : server.BrandingAppName));

        var shortName = !string.IsNullOrWhiteSpace(branding.OrganizationShortName)
            ? branding.OrganizationShortName.Trim()
            : branding.AppShortName;

        var absoluteLogoUrl = KoAkademyApiClient.ResolveAbsoluteUrl(server.BaseUrl, branding.LogoUrl);

        var syntheticProbe = new ServerProbeResult(
            IsReachable: true,
            InstitutionName: appName,
            ShortName: shortName,
            LogoUrl: absoluteLogoUrl,
            FaviconUrl: null,
            ThemeColor: branding.ThemeColor);

        await SyncServerBrandingAsync(
            server,
            existingProbe: syntheticProbe,
            forceRefreshIcon: false,
            syncDisplayName: false,
            ct: ct);
    }

    private void ProfileService_ProfilesChanged(object? sender, EventArgs e)
    {
        ApplyActiveServerBrandingFromCache();
    }

    private void LoadStateFromActiveProfile()
    {
        var active = _profileService.GetActiveProfile();
        CurrentAppName = active.EffectiveAppName;
        CurrentLogoUrl = active.BrandingLogoUrl;
        HasServerIcon = !string.IsNullOrWhiteSpace(active.CachedIconPngPath) && File.Exists(active.CachedIconPngPath);
        CurrentIconPngPath = HasServerIcon
            ? active.CachedIconPngPath
            : ResolveBundledAssetPath(DefaultBrandLogoRelativePath);
        CurrentIconIcoPath = !string.IsNullOrWhiteSpace(active.CachedIconIcoPath) && File.Exists(active.CachedIconIcoPath)
            ? active.CachedIconIcoPath
            : ResolveBundledAssetPath(DefaultIconRelativePath);
    }

    private static string? ResolveBundledAssetPath(string relativePath)
    {
        var fullPath = Path.Combine(AppContext.BaseDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(fullPath) ? fullPath : null;
    }

    private void ApplyWindowChrome()
    {
        var window = _attachedWindow;
        if (window is null)
        {
            return;
        }

        var activeProfile = _profileService.GetActiveProfile();
        var profileId = activeProfile.Id;
        var appName = CurrentAppName;
        var icoPath = !string.IsNullOrWhiteSpace(CurrentIconIcoPath) && File.Exists(CurrentIconIcoPath)
            ? CurrentIconIcoPath
            : DefaultIconRelativePath;

        void ApplyOnUi()
        {
            try
            {
                window.Title = appName;
            }
            catch
            {
                // Ignore window title errors during shutdown.
            }

            try
            {
                _taskbarBranding.ApplyWindowAndTaskbarBranding(
                    window,
                    profileId,
                    appName,
                    icoPath,
                    isWindowAlreadyActivated: _windowActivated);
            }
            catch
            {
                try
                {
                    window.AppWindow.SetIcon(DefaultIconRelativePath);
                }
                catch
                {
                    // Non-fatal fallback error.
                }
            }
        }

        if (window.DispatcherQueue.HasThreadAccess)
        {
            ApplyOnUi();
        }
        else
        {
            window.DispatcherQueue.TryEnqueue(ApplyOnUi);
        }
    }

    private static List<string> BuildIconCandidates(string baseUrl, string? logoUrl, string? faviconUrl)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? raw)
        {
            var resolved = KoAkademyApiClient.ResolveAbsoluteUrl(baseUrl, raw);
            if (!string.IsNullOrWhiteSpace(resolved) && seen.Add(resolved))
            {
                result.Add(resolved);
            }
        }

        AddIfValid(logoUrl);
        AddIfValid(faviconUrl);
        AddIfValid("/logo.png");
        AddIfValid("/apple-touch-icon.png");
        AddIfValid("/favicon.ico");

        return result;
    }

    private async Task<(string PngPath, string IcoPath, string SourceUrl)?> DownloadAndConvertFirstValidIconAsync(
        string profileId,
        string baseUrl,
        List<string> candidates,
        CancellationToken ct)
    {
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var candidateUrl in candidates)
        {
            if (!tried.Add(candidateUrl))
            {
                continue;
            }

            var converted = await TryFetchAndConvertUrlAsync(profileId, candidateUrl, ct);
            if (converted is not null)
            {
                return converted;
            }
        }

        // Last-resort HTML <link rel="icon"> discovery from server root page
        var htmlIcons = await DiscoverIconsFromHtmlAsync(baseUrl, ct);
        foreach (var htmlIconUrl in htmlIcons)
        {
            if (!tried.Add(htmlIconUrl))
            {
                continue;
            }

            var converted = await TryFetchAndConvertUrlAsync(profileId, htmlIconUrl, ct);
            if (converted is not null)
            {
                return converted;
            }
        }

        return null;
    }

    private async Task<(string PngPath, string IcoPath, string SourceUrl)?> TryFetchAndConvertUrlAsync(
        string profileId,
        string url,
        CancellationToken ct)
    {
        try
        {
            var client = CreateBrandingHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/*"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.5));

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                || contentType.Contains("html", StringComparison.OrdinalIgnoreCase)
                || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
                || contentType.Contains("svg", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (response.Content.Headers.ContentLength is long len && len > MaxIconBytes)
            {
                return null;
            }

            var rawBytes = await ReadBoundedBytesAsync(response.Content, MaxIconBytes, ct);
            if (rawBytes is null || rawBytes.Length < 16)
            {
                return null;
            }

            if (LooksLikeTextOrSvg(rawBytes))
            {
                return null;
            }

            return await PersistIconFilesAsync(profileId, url, rawBytes, ct);
        }
        catch
        {
            return null;
        }
    }

    private async Task<List<string>> DiscoverIconsFromHtmlAsync(string baseUrl, CancellationToken ct)
    {
        var urls = new List<string>();
        try
        {
            var client = CreateBrandingHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl.TrimEnd('/') + "/"));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                return urls;
            }

            var bytes = await ReadBoundedBytesAsync(response.Content, MaxHtmlBytes, ct);
            if (bytes is null || bytes.Length == 0)
            {
                return urls;
            }

            var html = Encoding.UTF8.GetString(bytes);
            foreach (Match match in LinkTagRegex().Matches(html))
            {
                var tag = match.Value;
                var relMatch = RelAttrRegex().Match(tag);
                if (!relMatch.Success)
                {
                    continue;
                }

                var rel = relMatch.Groups["val"].Value;
                if (!rel.Contains("icon", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var hrefMatch = HrefAttrRegex().Match(tag);
                if (!hrefMatch.Success)
                {
                    continue;
                }

                var resolved = KoAkademyApiClient.ResolveAbsoluteUrl(baseUrl, hrefMatch.Groups["val"].Value);
                if (!string.IsNullOrWhiteSpace(resolved) && !urls.Contains(resolved, StringComparer.OrdinalIgnoreCase))
                {
                    urls.Add(resolved);
                }
            }
        }
        catch
        {
            // Ignore HTML discovery errors.
        }

        return urls;
    }

    private async Task<(string PngPath, string IcoPath, string SourceUrl)?> PersistIconFilesAsync(
        string profileId,
        string sourceUrl,
        byte[] rawBytes,
        CancellationToken ct)
    {
        var hashHex = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant()[..12];
        var profileDir = Path.Combine(_brandingRootDir, SanitizeDirectoryName(profileId));
        Directory.CreateDirectory(profileDir);

        var pngPath = Path.Combine(profileDir, $"logo_{hashHex}.png");
        var icoPath = Path.Combine(profileDir, $"app_{hashHex}.ico");

        if (File.Exists(pngPath) && File.Exists(icoPath))
        {
            return (pngPath, icoPath, sourceUrl);
        }

        var isOriginalIco = IsIcoHeader(rawBytes);

        byte[]? png128 = null;
        var icoFrames = new List<(int Size, byte[] PngBytes)>();

        try
        {
            using var ms = new MemoryStream(rawBytes, writable: false);
            using var ras = ms.AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(ras).AsTask(ct);

            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
            {
                return null;
            }

            png128 = await RenderCenteredSquarePngAsync(decoder, 128, ct);

            foreach (var size in IcoFrameSizes)
            {
                var frameBytes = await RenderCenteredSquarePngAsync(decoder, size, ct);
                icoFrames.Add((size, frameBytes));
            }
        }
        catch
        {
            if (!isOriginalIco)
            {
                return null;
            }
        }

        if (icoFrames.Count > 0)
        {
            var icoBytes = BuildMultiSizeIco(icoFrames);
            await File.WriteAllBytesAsync(icoPath, icoBytes, ct);
        }
        else if (isOriginalIco)
        {
            await File.WriteAllBytesAsync(icoPath, rawBytes, ct);
        }
        else
        {
            return null;
        }

        if (png128 is not null)
        {
            await File.WriteAllBytesAsync(pngPath, png128, ct);
        }
        else
        {
            pngPath = icoPath;
        }

        CleanupStaleCacheFiles(profileDir, Path.GetFileName(pngPath), Path.GetFileName(icoPath));
        return (pngPath, icoPath, sourceUrl);
    }

    private static async Task<byte[]> RenderCenteredSquarePngAsync(
        BitmapDecoder decoder,
        int targetSize,
        CancellationToken ct)
    {
        var srcW = decoder.PixelWidth;
        var srcH = decoder.PixelHeight;
        var scale = Math.Min((double)targetSize / srcW, (double)targetSize / srcH);
        var scaledW = Math.Max(1u, Math.Min((uint)targetSize, (uint)Math.Round(srcW * scale)));
        var scaledH = Math.Max(1u, Math.Min((uint)targetSize, (uint)Math.Round(srcH * scale)));

        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW,
            ScaledHeight = scaledH,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };

        var pixelProvider = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask(ct);

        var srcPixels = pixelProvider.DetachPixelData();
        var canvas = new byte[targetSize * targetSize * 4];

        var offsetX = (int)((targetSize - scaledW) / 2);
        var offsetY = (int)((targetSize - scaledH) / 2);
        var srcStride = (int)scaledW * 4;
        var dstStride = targetSize * 4;

        for (var y = 0; y < (int)scaledH; y++)
        {
            var srcOffset = y * srcStride;
            var dstOffset = (offsetY + y) * dstStride + (offsetX * 4);
            System.Buffer.BlockCopy(srcPixels, srcOffset, canvas, dstOffset, srcStride);
        }

        using var outStream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream).AsTask(ct);
        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Straight,
            (uint)targetSize,
            (uint)targetSize,
            96,
            96,
            canvas);
        await encoder.FlushAsync().AsTask(ct);

        outStream.Seek(0);
        using var netStream = outStream.AsStreamForRead();
        using var resultMs = new MemoryStream((int)outStream.Size);
        await netStream.CopyToAsync(resultMs, ct);
        return resultMs.ToArray();
    }

    private static byte[] BuildMultiSizeIco(List<(int Size, byte[] PngBytes)> frames)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        // ICONDIR header (6 bytes)
        writer.Write((ushort)0); // Reserved
        writer.Write((ushort)1); // Type: 1 = ICO
        writer.Write((ushort)frames.Count);

        var imageOffset = (uint)(6 + (16 * frames.Count));
        foreach (var (size, pngBytes) in frames)
        {
            writer.Write(size >= 256 ? (byte)0 : (byte)size); // Width (0 = 256)
            writer.Write(size >= 256 ? (byte)0 : (byte)size); // Height (0 = 256)
            writer.Write((byte)0); // ColorCount
            writer.Write((byte)0); // Reserved
            writer.Write((ushort)1); // Planes
            writer.Write((ushort)32); // BitCount
            writer.Write((uint)pngBytes.Length);
            writer.Write(imageOffset);
            imageOffset += (uint)pngBytes.Length;
        }

        foreach (var (_, pngBytes) in frames)
        {
            writer.Write(pngBytes);
        }

        writer.Flush();
        return ms.ToArray();
    }

    private static void CleanupStaleCacheFiles(string profileDir, string keepPngName, string keepIcoName)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(profileDir))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, keepPngName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, keepIcoName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // Ignore locked previous icon files; they will be cleaned on a future refresh.
                }
            }
        }
        catch
        {
            // Non-fatal cleanup error.
        }
    }

    private HttpClient CreateBrandingHttpClient()
    {
        var client = _httpClientFactory.CreateClient("ServerBranding");
        client.Timeout = TimeSpan.FromSeconds(10);
        return client;
    }

    private static async Task<byte[]?> ReadBoundedBytesAsync(HttpContent content, long maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    private static bool IsIcoHeader(byte[] bytes) =>
        bytes.Length >= 6
        && bytes[0] == 0
        && bytes[1] == 0
        && bytes[2] == 1
        && bytes[3] == 0;

    private static bool LooksLikeTextOrSvg(byte[] bytes)
    {
        var inspectLen = Math.Min(bytes.Length, 128);
        var head = Encoding.UTF8.GetString(bytes, 0, inspectLen).TrimStart();
        return head.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("<html", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
            || head.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeDirectoryName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }

        return sb.Length > 0 ? sb.ToString() : "default";
    }

    private static string ComputeInitial(string appName)
    {
        if (!string.IsNullOrWhiteSpace(appName))
        {
            foreach (var ch in appName.Trim())
            {
                if (char.IsLetterOrDigit(ch))
                {
                    return char.ToUpperInvariant(ch).ToString();
                }
            }
        }

        return "K";
    }

    [GeneratedRegex(@"<link\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkTagRegex();

    [GeneratedRegex(@"\brel\s*=\s*[""'](?<val>[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelAttrRegex();

    [GeneratedRegex(@"\bhref\s*=\s*[""'](?<val>[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HrefAttrRegex();
}
