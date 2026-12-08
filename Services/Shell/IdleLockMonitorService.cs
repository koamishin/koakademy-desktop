using System.Runtime.InteropServices;
using KoAkademyDesktop.Core.Context;
using KoAkademyDesktop.Services.Auth;

namespace KoAkademyDesktop.Services.Shell;

/// <summary>
/// Monitors OS-wide keyboard/mouse inactivity via Win32 GetLastInputInfo and triggers
/// Fast Shift-Lock when the configured idle threshold is reached (Data Privacy compliance).
/// </summary>
public sealed class IdleLockMonitorService : IDisposable
{
    private readonly AppSessionContext _session;
    private readonly ServerProfileService _profileService;

    private CancellationTokenSource? _cts;
    private bool _isLocked;
    private bool _disposed;

    public IdleLockMonitorService(AppSessionContext session, ServerProfileService profileService)
    {
        _session = session;
        _profileService = profileService;
    }

    public bool SuppressIdleLock { get; set; }

    public event Action? IdleLockTriggered;

    public void SetLockedState(bool isLocked)
    {
        _isLocked = isLocked;
    }

    public void Start()
    {
        Stop();
        if (_disposed || !_session.IsAuthenticated)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = RunLoopAsync(token);
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (SuppressIdleLock || _isLocked || !_session.IsAuthenticated)
                {
                    continue;
                }

                var timeoutMinutes = _profileService.Preferences.AutoLockIdleMinutes;
                if (timeoutMinutes <= 0)
                {
                    continue;
                }

                var idle = GetSystemIdleDuration();
                if (idle >= TimeSpan.FromMinutes(timeoutMinutes))
                {
                    _isLocked = true;
                    IdleLockTriggered?.Invoke();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private static TimeSpan GetSystemIdleDuration()
    {
        var info = new LastInputInfo
        {
            CbSize = (uint)Marshal.SizeOf<LastInputInfo>(),
        };

        if (!GetLastInputInfo(ref info))
        {
            return TimeSpan.Zero;
        }

        // Unsigned 32-bit subtraction safely handles 49.7-day GetTickCount wrap-around.
        var elapsedMs = unchecked(GetTickCount() - info.DwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint CbSize;
        public uint DwTime;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo plii);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetTickCount();
}
