using System.Text.Json;
using KoAkademyDesktop.Core.Branding;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Api;

namespace KoAkademyDesktop.Services.Auth;

public sealed class ServerProfileService
{
    private const string CompileTimeLockedProfileId = "brand-locked";
    private readonly string _storageDir;
    private readonly string _profilesPath;
    private readonly string _preferencesPath;

    private List<ServerProfile> _profiles = [];
    private AppPreferences _preferences = new();

    public ServerProfileService()
    {
        _storageDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            BrandConfig.StorageFolder);
        _profilesPath = Path.Combine(_storageDir, "servers.json");
        _preferencesPath = Path.Combine(_storageDir, "preferences.json");

        Load();
    }

    public IReadOnlyList<ServerProfile> Profiles => _profiles;

    public AppPreferences Preferences => _preferences;

    public event EventHandler? ProfilesChanged;
    public event EventHandler? CashierSettingsChanged;

    public bool IsCompileTimeLocked => BrandConfig.IsServerLocked;

    public bool IsDefaultServerLocked =>
        BrandConfig.IsServerLocked
        || (_preferences.IsDefaultServerLocked
            && !string.IsNullOrWhiteSpace(_preferences.DefaultServerProfileId)
            && _profiles.Any(p => p.Id == _preferences.DefaultServerProfileId));

    public ServerProfile? GetDefaultProfile()
    {
        if (!IsDefaultServerLocked)
        {
            return null;
        }

        if (BrandConfig.IsServerLocked)
        {
            return ResolveLockedBrandProfile() ?? _profiles[0];
        }

        return _profiles.FirstOrDefault(p => p.Id == _preferences.DefaultServerProfileId);
    }

    public ServerProfile GetActiveProfile()
    {
        if (BrandConfig.IsServerLocked)
        {
            return ResolveLockedBrandProfile() ?? _profiles[0];
        }

        if (IsDefaultServerLocked)
        {
            var locked = _profiles.FirstOrDefault(p => p.Id == _preferences.DefaultServerProfileId);
            if (locked is not null)
            {
                return locked;
            }
        }

        var active = _profiles.FirstOrDefault(p => p.Id == _preferences.ActiveServerProfileId);
        return active ?? _profiles[0];
    }

    public void SetActiveProfile(string profileId, bool bypassDefaultLock = false)
    {
        if (BrandConfig.IsServerLocked)
        {
            return;
        }

        if (_profiles.All(p => p.Id != profileId))
        {
            return;
        }

        if (IsDefaultServerLocked
            && !bypassDefaultLock
            && !string.Equals(profileId, _preferences.DefaultServerProfileId, StringComparison.Ordinal))
        {
            return;
        }

        _preferences = _preferences with { ActiveServerProfileId = profileId };
        SavePreferences();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetDefaultServer(string profileId, bool lockSelection = true)
    {
        if (BrandConfig.IsServerLocked || _profiles.All(p => p.Id != profileId))
        {
            return;
        }

        _preferences = _preferences with
        {
            ActiveServerProfileId = profileId,
            DefaultServerProfileId = lockSelection ? profileId : null,
            IsDefaultServerLocked = lockSelection,
        };
        SavePreferences();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UnlockDefaultServer()
    {
        if (BrandConfig.IsServerLocked)
        {
            return;
        }

        if (!_preferences.IsDefaultServerLocked && string.IsNullOrWhiteSpace(_preferences.DefaultServerProfileId))
        {
            return;
        }

        _preferences = _preferences with
        {
            DefaultServerProfileId = null,
            IsDefaultServerLocked = false,
        };
        SavePreferences();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    public ServerProfile UpsertProfile(ServerProfile profile)
    {
        if (BrandConfig.IsServerLocked)
        {
            return GetActiveProfile();
        }
        var normalized = profile with
        {
            Name = profile.Name.Trim(),
            BaseUrl = NormalizeBaseUrl(profile.BaseUrl),
            EnvironmentTag = string.IsNullOrWhiteSpace(profile.EnvironmentTag)
                ? GuessEnvironmentTag(profile.BaseUrl)
                : profile.EnvironmentTag.Trim().ToUpperInvariant(),
        };

        var idx = _profiles.FindIndex(p => p.Id == normalized.Id);
        if (idx >= 0)
        {
            _profiles[idx] = normalized;
        }
        else
        {
            _profiles.Add(normalized);
        }

        SaveProfiles();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        return normalized;
    }

    public ServerProfile? UpdateProfileBranding(
        string profileId,
        string? appName,
        string? shortName,
        string? logoUrl,
        string? themeColor,
        string? cachedPngPath,
        string? cachedIcoPath,
        bool syncDisplayName = false)
    {
        var idx = _profiles.FindIndex(p => p.Id == profileId);
        if (idx < 0)
        {
            return null;
        }

        var existing = _profiles[idx];
        var incomingAppName = string.IsNullOrWhiteSpace(appName) ? null : appName.Trim();

        // Never downgrade a specific institution name back to a generic platform name ("KoAkademy", "Portal").
        var cleanAppName = !string.IsNullOrWhiteSpace(incomingAppName)
            && (!KoAkademyApiClient.IsGenericPlatformName(incomingAppName)
                || KoAkademyApiClient.IsGenericPlatformName(existing.BrandingAppName))
            ? incomingAppName
            : existing.BrandingAppName;

        var nextName = existing.Name;
        if (!string.IsNullOrWhiteSpace(cleanAppName))
        {
            var isGenericName = KoAkademyApiClient.IsGenericPlatformName(existing.Name)
                || string.Equals(existing.Name.Trim(), existing.BaseUrl.Trim(), StringComparison.OrdinalIgnoreCase)
                || (Uri.TryCreate(existing.BaseUrl, UriKind.Absolute, out var uri)
                    && string.Equals(existing.Name.Trim(), uri.Host, StringComparison.OrdinalIgnoreCase));

            if (syncDisplayName || isGenericName)
            {
                nextName = cleanAppName;
            }
        }

        var guessedEnv = GuessEnvironmentTag(existing.BaseUrl);
        var nextEnv = string.IsNullOrWhiteSpace(existing.EnvironmentTag)
            || (string.Equals(existing.EnvironmentTag, "LOCAL", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(guessedEnv, "LOCAL", StringComparison.OrdinalIgnoreCase))
            ? guessedEnv
            : existing.EnvironmentTag;

        var updated = existing with
        {
            Name = nextName,
            EnvironmentTag = nextEnv,
            BrandingAppName = cleanAppName,
            BrandingShortName = string.IsNullOrWhiteSpace(shortName) ? existing.BrandingShortName : shortName.Trim(),
            BrandingLogoUrl = string.IsNullOrWhiteSpace(logoUrl) ? existing.BrandingLogoUrl : logoUrl.Trim(),
            BrandingThemeColor = string.IsNullOrWhiteSpace(themeColor) ? existing.BrandingThemeColor : themeColor.Trim(),
            CachedIconPngPath = string.IsNullOrWhiteSpace(cachedPngPath) ? existing.CachedIconPngPath : cachedPngPath,
            CachedIconIcoPath = string.IsNullOrWhiteSpace(cachedIcoPath) ? existing.CachedIconIcoPath : cachedIcoPath,
            BrandingFetchedAtUtc = DateTimeOffset.UtcNow,
        };

        _profiles[idx] = updated;
        SaveProfiles();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        return updated;
    }

    public void UpdateServerPin(string profileId, string? spkiSha256)
    {
        var idx = _profiles.FindIndex(p => p.Id == profileId);
        if (idx < 0)
        {
            return;
        }

        _profiles[idx] = _profiles[idx] with
        {
            PinnedSpkiSha256 = string.IsNullOrWhiteSpace(spkiSha256) ? null : spkiSha256.Trim(),
            CertificatePinnedAtUtc = string.IsNullOrWhiteSpace(spkiSha256) ? null : DateTimeOffset.UtcNow,
        };

        SaveProfiles();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void UpdateProfileMetadata(string profileId, string? lastEmail, int? lastSchoolId)
    {
        var idx = _profiles.FindIndex(p => p.Id == profileId);
        if (idx < 0)
        {
            return;
        }

        _profiles[idx] = _profiles[idx] with
        {
            LastEmail = lastEmail ?? _profiles[idx].LastEmail,
            LastSchoolId = lastSchoolId ?? _profiles[idx].LastSchoolId,
        };
        SaveProfiles();
    }

    public bool DeleteProfile(string profileId)
    {
        if (BrandConfig.IsServerLocked || _profiles.Count <= 1)
        {
            return false;
        }

        if (IsDefaultServerLocked && string.Equals(profileId, _preferences.DefaultServerProfileId, StringComparison.Ordinal))
        {
            return false;
        }

        var removed = _profiles.RemoveAll(p => p.Id == profileId) > 0;
        if (!removed)
        {
            return false;
        }

        if (_preferences.ActiveServerProfileId == profileId)
        {
            _preferences = _preferences with { ActiveServerProfileId = _profiles[0].Id };
            SavePreferences();
        }

        SaveProfiles();
        ProfilesChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void UpdatePreferences(Func<AppPreferences, AppPreferences> updater)
    {
        _preferences = updater(_preferences);
        SavePreferences();
    }

    internal AssessmentPdfSettings GetAssessmentSettings(string scope) =>
        _preferences.EnrollmentAssessmentSettings?.GetValueOrDefault(scope) ?? new AssessmentPdfSettings();

    internal void SetAssessmentSettings(string scope, AssessmentPdfSettings settings)
    {
        var layouts = new Dictionary<string, AssessmentPdfSettings>(_preferences.EnrollmentAssessmentSettings ?? []);
        layouts[scope] = settings;
        var updated = _preferences with { EnrollmentAssessmentSettings = layouts };
        WritePreferences(updated);
        _preferences = updated;
    }

    internal CashierDeskSettings GetCashierDeskSettings(string scope) =>
        Services.Finance.CashierWorkflowHelper.ResolveEffectiveSettings(
            _preferences.CashierDeskSettingsByScope,
            _preferences.DefaultReceiptPrinter,
            _preferences.AutoPrintReceiptOnPayment,
            scope);

    internal void SetCashierDeskSettings(string scope, CashierDeskSettings settings)
    {
        var map = new Dictionary<string, CashierDeskSettings>(_preferences.CashierDeskSettingsByScope ?? []);
        map[scope] = settings;
        var updated = _preferences with { CashierDeskSettingsByScope = map };
        WritePreferences(updated);
        _preferences = updated;
        CashierSettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public string ExportPreferencesJson()
    {
        var portable = _preferences with
        {
            ActiveServerProfileId = null,
            DefaultServerProfileId = null,
            IsDefaultServerLocked = false,
            WorkstationDeviceId = null,
            SavedTabRoutes = null,
        };
        return JsonSerializer.Serialize(portable, DesktopJsonContext.Default.AppPreferences);
    }

    public (bool IsSuccess, string Message) ImportPreferencesJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return (false, "Selected file is empty.");
        }

        try
        {
            var imported = JsonSerializer.Deserialize(json, DesktopJsonContext.Default.AppPreferences);
            if (imported is null)
            {
                return (false, $"File does not contain a valid {BrandConfig.AppName} preferences profile.");
            }

            // Preserve this workstation's locked server identity and device ID.
            _preferences = imported with
            {
                ActiveServerProfileId = _preferences.ActiveServerProfileId,
                DefaultServerProfileId = _preferences.DefaultServerProfileId,
                IsDefaultServerLocked = _preferences.IsDefaultServerLocked,
                WorkstationDeviceId = _preferences.WorkstationDeviceId,
                SavedTabRoutes = _preferences.SavedTabRoutes,
            };

            SavePreferences();
            ProfilesChanged?.Invoke(this, EventArgs.Empty);
            return (true, "Workstation preferences profile imported and applied.");
        }
        catch (Exception ex)
        {
            return (false, $"Could not import preferences: {ex.Message}");
        }
    }

    public static string NormalizeBaseUrl(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "http://127.0.0.1:8000";
        }

        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed;
        }

        return trimmed;
    }

    public static string GuessEnvironmentTag(string url)
    {
        var lower = url.ToLowerInvariant();
        if (lower.Contains("localhost") || lower.Contains("127.0.0.1") || lower.Contains(".test"))
        {
            return "LOCAL";
        }

        if (lower.Contains("staging") || lower.Contains("stage") || lower.Contains("dev."))
        {
            return "STAGING";
        }

        return "PROD";
    }

    private void Load()
    {
        try
        {
            Directory.CreateDirectory(_storageDir);

            if (File.Exists(_profilesPath))
            {
                var json = File.ReadAllText(_profilesPath);
                var loaded = JsonSerializer.Deserialize(json, DesktopJsonContext.Default.ListServerProfile);
                if (loaded is { Count: > 0 })
                {
                    _profiles = loaded;
                }
            }

            if (File.Exists(_preferencesPath))
            {
                var json = File.ReadAllText(_preferencesPath);
                var loaded = JsonSerializer.Deserialize(json, DesktopJsonContext.Default.AppPreferences);
                if (loaded is not null)
                {
                    _preferences = loaded;
                }
            }
        }
        catch
        {
            // Fall back to clean defaults on corrupt settings file.
        }

        if (BrandConfig.HasLockedServerUrl)
        {
            var normalizedLockedUrl = NormalizeBaseUrl(BrandConfig.LockedServerUrl);
            var existingBrand = _profiles.FirstOrDefault(p =>
                string.Equals(p.Id, CompileTimeLockedProfileId, StringComparison.Ordinal)
                || string.Equals(NormalizeBaseUrl(p.BaseUrl), normalizedLockedUrl, StringComparison.OrdinalIgnoreCase));

            if (existingBrand is null)
            {
                existingBrand = new ServerProfile
                {
                    Id = CompileTimeLockedProfileId,
                    Name = BrandConfig.AppName,
                    BaseUrl = normalizedLockedUrl,
                    EnvironmentTag = GuessEnvironmentTag(normalizedLockedUrl),
                    BrandingAppName = BrandConfig.AppName,
                    BrandingShortName = BrandConfig.ShortName,
                    BrandingThemeColor = BrandConfig.DefaultPrimaryHex,
                };
                _profiles.Insert(0, existingBrand);
                SaveProfiles();
            }

            if (BrandConfig.IsServerLocked
                || string.IsNullOrWhiteSpace(_preferences.ActiveServerProfileId))
            {
                _preferences = _preferences with
                {
                    ActiveServerProfileId = existingBrand.Id,
                    DefaultServerProfileId = BrandConfig.IsServerLocked ? existingBrand.Id : _preferences.DefaultServerProfileId,
                    IsDefaultServerLocked = BrandConfig.IsServerLocked || _preferences.IsDefaultServerLocked,
                };
                SavePreferences();
            }
        }
        else if (_profiles.Count == 0)
        {
            var local = new ServerProfile
            {
                Id = "local-dev",
                Name = "Local Development",
                BaseUrl = "http://127.0.0.1:8000",
                EnvironmentTag = "LOCAL",
            };
            _profiles.Add(local);
            _preferences = _preferences with { ActiveServerProfileId = local.Id };
            SaveProfiles();
            SavePreferences();
        }

        if (string.IsNullOrWhiteSpace(_preferences.WorkstationDeviceId))
        {
            _preferences = _preferences with { WorkstationDeviceId = Guid.NewGuid().ToString("N") };
            SavePreferences();
        }
    }

    private ServerProfile? ResolveLockedBrandProfile()
    {
        if (!BrandConfig.HasLockedServerUrl)
        {
            return null;
        }

        var normalizedLockedUrl = NormalizeBaseUrl(BrandConfig.LockedServerUrl);
        return _profiles.FirstOrDefault(p =>
                   string.Equals(p.Id, CompileTimeLockedProfileId, StringComparison.Ordinal)
                   || string.Equals(NormalizeBaseUrl(p.BaseUrl), normalizedLockedUrl, StringComparison.OrdinalIgnoreCase))
               ?? _profiles.FirstOrDefault();
    }

    private void SaveProfiles()
    {
        try
        {
            Directory.CreateDirectory(_storageDir);
            var json = JsonSerializer.Serialize(_profiles, DesktopJsonContext.Default.ListServerProfile);
            File.WriteAllText(_profilesPath, json);
        }
        catch
        {
            // Non-fatal persistence error.
        }
    }

    private void SavePreferences()
    {
        try
        {
            WritePreferences(_preferences);
        }
        catch
        {
            // Non-fatal persistence error.
        }
    }

    private void WritePreferences(AppPreferences preferences)
    {
        Directory.CreateDirectory(_storageDir);
        var json = JsonSerializer.Serialize(preferences, DesktopJsonContext.Default.AppPreferences);
        File.WriteAllText(_preferencesPath, json);
    }
}
