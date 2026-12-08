using System.Runtime.InteropServices;
using KoAkademyDesktop.Services.Auth;

namespace KoAkademyDesktop.Services.Hardware;

/// <summary>
/// Lightweight, trim-safe Windows audio cue helper for high-speed counter stations
/// (payment confirmed chime, blocking hold alert tone, error beep).
/// </summary>
public sealed class CounterSoundService
{
    private const uint MB_OK = 0x00000000;
    private const uint MB_ICONHAND = 0x00000010;
    private const uint MB_ICONEXCLAMATION = 0x00000030;
    private const uint MB_ICONASTERISK = 0x00000040;

    private readonly ServerProfileService _profileService;

    public CounterSoundService(ServerProfileService profileService)
    {
        _profileService = profileService;
    }

    public void PlaySuccess()
    {
        if (_profileService.Preferences.EnableCounterSoundCues)
        {
            _ = MessageBeep(MB_ICONASTERISK);
        }
    }

    public void PlayWarning()
    {
        if (_profileService.Preferences.EnableCounterSoundCues)
        {
            _ = MessageBeep(MB_ICONEXCLAMATION);
        }
    }

    public void PlayError()
    {
        if (_profileService.Preferences.EnableCounterSoundCues)
        {
            _ = MessageBeep(MB_ICONHAND);
        }
    }

    public void PlaySubtleClick()
    {
        if (_profileService.Preferences.EnableCounterSoundCues)
        {
            _ = MessageBeep(MB_OK);
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MessageBeep(uint uType);
}
