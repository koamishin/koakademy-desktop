using System.Text.Json.Serialization.Metadata;
using KoAkademyDesktop.Core.Models;
using KoAkademyDesktop.Services.Resilience;

namespace KoAkademyDesktop.Services.Api;

internal sealed record DashboardCacheScope(string ProfileId, string Key);
internal sealed record DashboardSnapshot<T>(T Data, DateTimeOffset CheckedAt) where T : class;

public sealed partial class AdminDashboardService
{
    private static readonly object CacheLock = new();
    private static readonly Dictionary<(DashboardCacheScope Scope, string Key), object> RecentSnapshots = [];
    private static readonly SemaphoreSlim DiskCacheLock = new(1);

    internal DashboardCacheScope? CaptureCacheScope()
    {
        var account = OfflineAccountScope.Capture(_session);
        if (account is null || _session.Context is not { } term || _session.User is not { } user)
        {
            return null;
        }

        var permissions = string.Join("\n", (user.Permissions ?? []).Order(StringComparer.Ordinal));
        var key = OfflineAccountScope.Hash(FormattableString.Invariant(
            $"{account.Key}\n{term.SchoolYearStart}\n{term.Semester}\n{user.DepartmentId}\n{user.Role}\n{user.CanAccessAllOrganizations}\n{permissions}"));
        return new DashboardCacheScope(account.ProfileId, key);
    }

    internal async Task<DashboardSnapshot<T>?> ReadSnapshotAsync<T>(
        DashboardCacheScope scope, string key, JsonTypeInfo<T> typeInfo, CancellationToken ct) where T : class
    {
        lock (CacheLock)
        {
            if (RecentSnapshots.TryGetValue((scope, key), out var recent))
            {
                return (DashboardSnapshot<T>)recent;
            }
        }

        var (value, date) = await Task.Run(
            () => _cacheStore.TryLoadCacheAsync(scope.ProfileId, SnapshotFileKey(scope, key), typeInfo, ct),
            ct).ConfigureAwait(false);

        lock (CacheLock)
        {
            if (RecentSnapshots.TryGetValue((scope, key), out var recent))
            {
                return (DashboardSnapshot<T>)recent;
            }
        }
        return value is not null && date is { } checkedAt ? new(value, checkedAt) : null;
    }

    internal void SaveSnapshot<T>(DashboardCacheScope scope, string key, DashboardSnapshot<T> snapshot,
        JsonTypeInfo<T> typeInfo) where T : class
    {
        lock (CacheLock)
        {
            if (RecentSnapshots.Count >= 64)
            {
                RecentSnapshots.Clear();
            }
            RecentSnapshots[(scope, key)] = snapshot;
        }

        _ = Task.Run(async () =>
        {
            await DiskCacheLock.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (CacheLock)
                {
                    if (!RecentSnapshots.TryGetValue((scope, key), out var latest) || !ReferenceEquals(snapshot, latest))
                    {
                        return;
                    }
                }
                await _cacheStore.SaveCacheAsync(scope.ProfileId, SnapshotFileKey(scope, key), snapshot.Data, typeInfo,
                    requireEncryption: true).ConfigureAwait(false);
            }
            finally
            {
                DiskCacheLock.Release();
            }
        });
    }

    internal async Task RemoveSnapshotAsync(DashboardCacheScope scope, string key)
    {
        lock (CacheLock)
        {
            RecentSnapshots.Remove((scope, key));
        }

        await DiskCacheLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _cacheStore.RemoveCache(scope.ProfileId, SnapshotFileKey(scope, key));
        }
        finally
        {
            DiskCacheLock.Release();
        }
    }

    private static string SnapshotFileKey(DashboardCacheScope scope, string key) =>
        $"dashboard_v2_{OfflineAccountScope.Hash($"{scope.Key}\n{key}")}";
}
