using System.Text.Json;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Security;
using Windows.Security.Credentials;

namespace KoAkademyDesktop.Services.Auth;

/// <summary>
/// Persistent workstation credential &amp; session snapshot store.
/// Primary storage uses Windows DPAPI (CurrentUser scope via CryptProtectData) at
/// %LocalAppData%\KoAkademyDesktop\Session\ so tokens survive reliably across unpackaged
/// EXE/MSI installs, MSIX updates, and reboots. Automatically reads and migrates legacy
/// WinRT PasswordVault credentials.
/// </summary>
public sealed class CredentialVaultService
{
    private const string ResourcePrefix = $"{BrandConfig.StorageFolder}:Token:";

    private readonly string _sessionDir;
    private readonly string _vaultFilePath;
    private readonly object _fileLock = new();

    public CredentialVaultService()
    {
        _sessionDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder,
            "Session");
        _vaultFilePath = Path.Combine(_sessionDir, "vault.dat");
    }

    public void SaveToken(string serverProfileId, string email, string token, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(serverProfileId) || string.IsNullOrWhiteSpace(token))
        {
            return;
        }

        var cleanEmail = email?.Trim() ?? string.Empty;
        var cleanToken = token.Trim();
        var normalizedUrl = NormalizeUrl(baseUrl);

        lock (_fileLock)
        {
            try
            {
                var store = LoadDpapiStoreLocked();
                store.Entries.RemoveAll(e =>
                    string.Equals(e.ServerId, serverProfileId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(normalizedUrl)
                        && string.Equals(NormalizeUrl(e.BaseUrl), normalizedUrl, StringComparison.OrdinalIgnoreCase)));

                store.Entries.Add(new SavedVaultTokenEntry(
                    ServerId: serverProfileId,
                    BaseUrl: normalizedUrl,
                    Email: cleanEmail,
                    Token: cleanToken,
                    SavedAtUtc: DateTimeOffset.UtcNow));

                SaveDpapiStoreLocked(store);
            }
            catch
            {
                // Best effort; fallback to WinRT PasswordVault below.
            }
        }

        try
        {
            var vault = new PasswordVault();
            var resource = ResourcePrefix + serverProfileId;
            ClearLegacyPasswordVault(serverProfileId);
            vault.Add(new PasswordCredential(resource, string.IsNullOrWhiteSpace(cleanEmail) ? "admin" : cleanEmail, cleanToken));
        }
        catch
        {
            // Unpackaged EXE/MSI environments may restrict WinRT PasswordVault; DPAPI vault is authoritative.
        }
    }

    public (string Email, string Token)? RetrieveToken(string serverProfileId, string? baseUrl = null)
    {
        var normalizedUrl = NormalizeUrl(baseUrl);

        lock (_fileLock)
        {
            try
            {
                var store = LoadDpapiStoreLocked();
                var exact = store.Entries.FirstOrDefault(e =>
                    string.Equals(e.ServerId, serverProfileId, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(e.Token)
                    && (string.IsNullOrWhiteSpace(normalizedUrl)
                        || string.IsNullOrWhiteSpace(e.BaseUrl)
                        || string.Equals(NormalizeUrl(e.BaseUrl), normalizedUrl, StringComparison.OrdinalIgnoreCase)));

                if (exact is not null)
                {
                    return (exact.Email, exact.Token);
                }

                if (!string.IsNullOrWhiteSpace(normalizedUrl))
                {
                    var byUrl = store.Entries
                        .OrderByDescending(e => e.SavedAtUtc)
                        .FirstOrDefault(e =>
                            string.Equals(NormalizeUrl(e.BaseUrl), normalizedUrl, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(e.Token));
                    if (byUrl is not null)
                    {
                        return (byUrl.Email, byUrl.Token);
                    }
                }
            }
            catch
            {
            }
        }

        // Seamless migration from legacy WinRT PasswordVault entries
        var legacy = TryRetrieveFromLegacyPasswordVault(serverProfileId);
        if (legacy is not null)
        {
            SaveToken(serverProfileId, legacy.Value.Email, legacy.Value.Token, baseUrl);
            return legacy;
        }

        return null;
    }

    public void ClearToken(string serverProfileId, string? baseUrl = null)
    {
        var normalizedUrl = NormalizeUrl(baseUrl);

        lock (_fileLock)
        {
            try
            {
                var store = LoadDpapiStoreLocked();
                var removed = store.Entries.RemoveAll(e =>
                    string.Equals(e.ServerId, serverProfileId, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(normalizedUrl)
                        && string.Equals(NormalizeUrl(e.BaseUrl), normalizedUrl, StringComparison.OrdinalIgnoreCase)));
                if (removed > 0)
                {
                    SaveDpapiStoreLocked(store);
                }
            }
            catch
            {
            }
        }

        ClearLegacyPasswordVault(serverProfileId);
        ClearSessionSnapshot(serverProfileId);
    }

    public void SaveSessionSnapshot(string serverProfileId, string? baseUrl, string email, DesktopBootstrapData bootstrap)
    {
        if (string.IsNullOrWhiteSpace(serverProfileId))
        {
            return;
        }

        lock (_fileLock)
        {
            try
            {
                Directory.CreateDirectory(_sessionDir);
                var path = GetSnapshotPath(serverProfileId);
                var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
                var snapshot = new SavedSessionSnapshot(
                    ServerId: serverProfileId,
                    BaseUrl: NormalizeUrl(baseUrl),
                    Email: email?.Trim() ?? bootstrap.User.Email,
                    SavedAtUtc: DateTimeOffset.UtcNow,
                    Bootstrap: bootstrap);

                var json = JsonSerializer.Serialize(snapshot, DesktopJsonContext.Default.SavedSessionSnapshot);
                var bytes = WindowsDpapiHelper.ProtectText(json, encrypt: true);
                File.WriteAllBytes(tempPath, bytes);
                File.Move(tempPath, path, overwrite: true);
            }
            catch
            {
            }
        }
    }

    public SavedSessionSnapshot? LoadSessionSnapshot(string serverProfileId, string? baseUrl = null)
    {
        if (string.IsNullOrWhiteSpace(serverProfileId))
        {
            return null;
        }

        var normalizedUrl = NormalizeUrl(baseUrl);
        lock (_fileLock)
        {
            try
            {
                var directPath = GetSnapshotPath(serverProfileId);
                var direct = TryReadSnapshotFile(directPath);
                if (direct is not null
                    && (string.IsNullOrWhiteSpace(normalizedUrl)
                        || string.IsNullOrWhiteSpace(direct.BaseUrl)
                        || string.Equals(NormalizeUrl(direct.BaseUrl), normalizedUrl, StringComparison.OrdinalIgnoreCase)))
                {
                    return direct;
                }

                if (!string.IsNullOrWhiteSpace(normalizedUrl) && Directory.Exists(_sessionDir))
                {
                    foreach (var file in Directory.GetFiles(_sessionDir, "bootstrap_*.dat"))
                    {
                        var candidate = TryReadSnapshotFile(file);
                        if (candidate is not null
                            && string.Equals(NormalizeUrl(candidate.BaseUrl), normalizedUrl, StringComparison.OrdinalIgnoreCase))
                        {
                            return candidate;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return null;
    }

    public void ClearSessionSnapshot(string serverProfileId)
    {
        if (string.IsNullOrWhiteSpace(serverProfileId))
        {
            return;
        }

        lock (_fileLock)
        {
            try
            {
                var path = GetSnapshotPath(serverProfileId);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }

    private SavedVaultStore LoadDpapiStoreLocked()
    {
        if (!File.Exists(_vaultFilePath))
        {
            return new SavedVaultStore([]);
        }

        var raw = File.ReadAllBytes(_vaultFilePath);
        var json = WindowsDpapiHelper.UnprotectText(raw);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new SavedVaultStore([]);
        }

        var loaded = JsonSerializer.Deserialize(json, DesktopJsonContext.Default.SavedVaultStore);
        return loaded?.Entries is not null ? loaded : new SavedVaultStore([]);
    }

    private void SaveDpapiStoreLocked(SavedVaultStore store)
    {
        Directory.CreateDirectory(_sessionDir);
        var tempPath = $"{_vaultFilePath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(store, DesktopJsonContext.Default.SavedVaultStore);
        var bytes = WindowsDpapiHelper.ProtectText(json, encrypt: true);
        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, _vaultFilePath, overwrite: true);
    }

    private static SavedSessionSnapshot? TryReadSnapshotFile(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var raw = File.ReadAllBytes(path);
        var json = WindowsDpapiHelper.UnprotectText(raw);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var snapshot = JsonSerializer.Deserialize(json, DesktopJsonContext.Default.SavedSessionSnapshot);
        if (snapshot is null)
        {
            return null;
        }

        // Keep snapshots valid up to 30 days (matching Sanctum default 30-day token TTL)
        if (DateTimeOffset.UtcNow - snapshot.SavedAtUtc > TimeSpan.FromDays(30))
        {
            return null;
        }

        return snapshot;
    }

    private static (string Email, string Token)? TryRetrieveFromLegacyPasswordVault(string serverProfileId)
    {
        try
        {
            var vault = new PasswordVault();
            var resource = ResourcePrefix + serverProfileId;
            var credentials = vault.FindAllByResource(resource);
            var credential = credentials.FirstOrDefault();
            if (credential is null)
            {
                return null;
            }

            credential.RetrievePassword();
            return string.IsNullOrWhiteSpace(credential.Password)
                ? null
                : (credential.UserName, credential.Password);
        }
        catch
        {
            return null;
        }
    }

    private static void ClearLegacyPasswordVault(string serverProfileId)
    {
        try
        {
            var vault = new PasswordVault();
            var resource = ResourcePrefix + serverProfileId;
            var existing = vault.FindAllByResource(resource);
            foreach (var item in existing)
            {
                vault.Remove(item);
            }
        }
        catch
        {
            // Expected when no legacy credential exists.
        }
    }

    private string GetSnapshotPath(string serverProfileId)
    {
        var safe = new string(serverProfileId.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        return Path.Combine(_sessionDir, $"bootstrap_{safe}.dat");
    }

    private static string? NormalizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        return url.Trim().TrimEnd('/').ToLowerInvariant();
    }
}
