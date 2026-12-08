using System.Text.Json;
using KoAkademyDesktop.Core.Models;

namespace KoAkademyDesktop.Services.Auth;

public sealed class ServerProfileService
{
    private readonly string _storageDir;
    private readonly string _profilesPath;
    private readonly string _preferencesPath;

    private List<ServerProfile> _profiles = [];
    private AppPreferences _preferences = new();

    public ServerProfileService()
    {
        _storageDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KoAkademyDesktop");
        _profilesPath = Path.Combine(_storageDir, "servers.json");
        _preferencesPath = Path.Combine(_storageDir, "preferences.json");

        Load();
    }

    public IReadOnlyList<ServerProfile> Profiles => _profiles;

    public AppPreferences Preferences => _preferences;

    public ServerProfile GetActiveProfile()
    {
        var active = _profiles.FirstOrDefault(p => p.Id == _preferences.ActiveServerProfileId);
        return active ?? _profiles[0];
    }

    public void SetActiveProfile(string profileId)
    {
        if (_profiles.All(p => p.Id != profileId))
        {
            return;
        }

        _preferences = _preferences with { ActiveServerProfileId = profileId };
        SavePreferences();
    }

    public ServerProfile UpsertProfile(ServerProfile profile)
    {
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
        return normalized;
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
        if (_profiles.Count <= 1)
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
        return true;
    }

    public void UpdatePreferences(Func<AppPreferences, AppPreferences> updater)
    {
        _preferences = updater(_preferences);
        SavePreferences();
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

        if (_profiles.Count == 0)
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
            Directory.CreateDirectory(_storageDir);
            var json = JsonSerializer.Serialize(_preferences, DesktopJsonContext.Default.AppPreferences);
            File.WriteAllText(_preferencesPath, json);
        }
        catch
        {
            // Non-fatal persistence error.
        }
    }
}
