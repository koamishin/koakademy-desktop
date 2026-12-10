using System.Runtime.InteropServices;
using System.Text;
using KoAkademyDesktop.Core.Branding;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel;
using WinRT.Interop;

namespace KoAkademyDesktop.Services.Theming;

/// <summary>
/// Applies runtime window and Windows 11 taskbar branding (icon + display name + relaunch identity)
/// for packaged WinUI 3 (MSIX) windows using trim-safe Win32 P/Invoke and direct COM vtable calls.
/// </summary>
internal sealed class Win32TaskbarBrandingHelper : IDisposable
{
    private const uint WM_SETICON = 0x0080;
    private const nint ICON_SMALL = 0;
    private const nint ICON_BIG = 1;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const ushort VT_LPWSTR = 31;

    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    private static readonly Guid ClsidTaskbarList = new("56FDF344-FD6D-11D0-958A-006097C9A090");
    private static readonly Guid IidTaskbarList = new("56FDF342-FD6D-11D0-958A-006097C9A090");
    private static readonly Guid IidTaskbarList3 = new("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF");
    private static readonly Guid AppUserModelFmtId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");

    private static readonly PropertyKey PkeyRelaunchCommand = new(AppUserModelFmtId, 2);
    private static readonly PropertyKey PkeyRelaunchIconResource = new(AppUserModelFmtId, 3);
    private static readonly PropertyKey PkeyRelaunchDisplayName = new(AppUserModelFmtId, 4);
    private static readonly PropertyKey PkeyAppUserModelId = new(AppUserModelFmtId, 5);

    private nint _hIconBig;
    private nint _hIconSmall;
    private nint _hOverlayIcon;
    private string? _lastAppliedIcoPath;
    private string? _lastAppliedAumid;
    private bool _disposed;

    public void ApplyWindowAndTaskbarBranding(
        Window window,
        string profileId,
        string appName,
        string icoPath,
        bool isWindowAlreadyActivated)
    {
        if (_disposed)
        {
            return;
        }

        var hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == 0)
        {
            return;
        }

        var resolvedIcoPath = ResolveFullIconPath(icoPath);
        if (string.IsNullOrWhiteSpace(resolvedIcoPath) || !File.Exists(resolvedIcoPath))
        {
            return;
        }

        var defaultIconFullPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        var isDefaultIcon = string.Equals(resolvedIcoPath, defaultIconFullPath, StringComparison.OrdinalIgnoreCase);
        var aumid = BuildTaskbarAumid(profileId, resolvedIcoPath, isDefaultIcon);
        var identityChanged = !string.Equals(_lastAppliedIcoPath, resolvedIcoPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_lastAppliedAumid, aumid, StringComparison.Ordinal);

        // 1. Update HWND shell property store so Windows 11 Taskbar renders this server's icon and name
        //    instead of forcing the static MSIX manifest Square44x44Logo tile.
        if (!isDefaultIcon || !IsPackagedApp())
        {
            TryApplyWindowPropertyStore(hwnd, aumid, appName, resolvedIcoPath);
        }

        // 2. Load real 48x48 and 16x16 Win32 HICONs and apply via WM_SETICON + AppWindow.SetIcon.
        var newBig = LoadImageW(0, resolvedIcoPath, IMAGE_ICON, 48, 48, LR_LOADFROMFILE);
        var newSmall = LoadImageW(0, resolvedIcoPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);

        if (newBig != 0)
        {
            SendMessageW(hwnd, WM_SETICON, ICON_BIG, newBig);
            try
            {
                window.AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(newBig));
            }
            catch
            {
                try { window.AppWindow.SetIcon(resolvedIcoPath); } catch { }
            }

            if (_hIconBig != 0 && _hIconBig != newBig)
            {
                DestroyIcon(_hIconBig);
            }

            _hIconBig = newBig;
        }
        else
        {
            try { window.AppWindow.SetIcon(resolvedIcoPath); } catch { }
        }

        if (newSmall != 0)
        {
            SendMessageW(hwnd, WM_SETICON, ICON_SMALL, newSmall);
            if (_hIconSmall != 0 && _hIconSmall != newSmall)
            {
                DestroyIcon(_hIconSmall);
            }

            _hIconSmall = newSmall;
        }

        // 3. When branding changes after the window is already visible on the taskbar,
        //    re-register the taskbar tab via ITaskbarList so explorer.exe redraws the icon immediately.
        if (isWindowAlreadyActivated && identityChanged)
        {
            TryRefreshTaskbarTab(hwnd);
        }

        _lastAppliedIcoPath = resolvedIcoPath;
        _lastAppliedAumid = aumid;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_hIconBig != 0)
        {
            DestroyIcon(_hIconBig);
            _hIconBig = 0;
        }

        if (_hIconSmall != 0)
        {
            DestroyIcon(_hIconSmall);
            _hIconSmall = 0;
        }

        if (_hOverlayIcon != 0)
        {
            DestroyIcon(_hOverlayIcon);
            _hOverlayIcon = 0;
        }
    }

    public unsafe void SetTaskbarBadgeCount(Window window, int count)
    {
        if (_disposed)
        {
            return;
        }

        var hwnd = WindowNative.GetWindowHandle(window);
        if (hwnd == 0)
        {
            return;
        }

        var clsid = ClsidTaskbarList;
        var iid = IidTaskbarList3;
        var hr = CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out var taskbarPtr);
        if (hr != 0 || taskbarPtr == 0)
        {
            return;
        }

        nint newOverlay = 0;
        try
        {
            var vtable = *(nint**)taskbarPtr;
            var hrInit = (delegate* unmanaged[Stdcall]<nint, int>)vtable[3];
            var setOverlayIcon = (delegate* unmanaged[Stdcall]<nint, nint, nint, char*, int>)vtable[18];

            if (hrInit(taskbarPtr) != 0)
            {
                return;
            }

            if (count <= 0)
            {
                _ = setOverlayIcon(taskbarPtr, hwnd, 0, null);
                if (_hOverlayIcon != 0)
                {
                    DestroyIcon(_hOverlayIcon);
                    _hOverlayIcon = 0;
                }
                return;
            }

            newOverlay = CreateBadgeIcon(count);
            if (newOverlay == 0)
            {
                return;
            }

            var description = count == 1 ? "1 unread notification" : $"{count} unread notifications";
            fixed (char* descPtr = description)
            {
                _ = setOverlayIcon(taskbarPtr, hwnd, newOverlay, descPtr);
            }

            if (_hOverlayIcon != 0 && _hOverlayIcon != newOverlay)
            {
                DestroyIcon(_hOverlayIcon);
            }
            _hOverlayIcon = newOverlay;
            newOverlay = 0;
        }
        catch
        {
            // Non-fatal taskbar overlay failure.
        }
        finally
        {
            if (newOverlay != 0)
            {
                DestroyIcon(newOverlay);
            }

            var vtable = *(nint**)taskbarPtr;
            var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
            _ = release(taskbarPtr);
        }
    }

    private static unsafe nint CreateBadgeIcon(int count)
    {
        const int size = 16;
        var bmi = new BitmapInfoHeader
        {
            BiSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            BiWidth = size,
            BiHeight = -size, // top-down DIB
            BiPlanes = 1,
            BiBitCount = 32,
            BiCompression = 0, // BI_RGB
        };

        var hdc = GetDC(0);
        if (hdc == 0)
        {
            return 0;
        }

        nint hColor = 0;
        nint hMask = 0;
        try
        {
            hColor = CreateDIBSection(hdc, ref bmi, 0, out var bitsPtr, 0, 0);
            if (hColor == 0 || bitsPtr == 0)
            {
                return 0;
            }

            var pixels = new Span<uint>((void*)bitsPtr, size * size);
            pixels.Clear();

            // Draw crisp anti-aliased circular badge (amber-red #EF4444 with subtle border)
            const double center = 7.5;
            const double outerRadius = 7.4;
            const double innerRadius = 6.3;

            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var dx = x - center;
                    var dy = y - center;
                    var dist = Math.Sqrt(dx * dx + dy * dy);
                    if (dist <= innerRadius)
                    {
                        pixels[y * size + x] = 0xFFDC2626; // BGRA -> solid crimson red
                    }
                    else if (dist <= outerRadius)
                    {
                        var alpha = (byte)Math.Clamp((outerRadius - dist) / (outerRadius - innerRadius) * 255.0, 0, 255);
                        pixels[y * size + x] = ((uint)alpha << 24) | 0x0018181B;
                    }
                }
            }

            // Stamp crisp 3x5 pixel glyphs (1..9 or 9+)
            if (count <= 9)
            {
                StampGlyph3x5(pixels, size, count, startX: 6, startY: 5);
            }
            else
            {
                StampGlyph3x5(pixels, size, 9, startX: 3, startY: 5);
                // Small '+' at x=8..12, y=6..10
                SetWhitePixel(pixels, size, 10, 6);
                SetWhitePixel(pixels, size, 10, 7);
                SetWhitePixel(pixels, size, 8, 8);
                SetWhitePixel(pixels, size, 9, 8);
                SetWhitePixel(pixels, size, 10, 8);
                SetWhitePixel(pixels, size, 11, 8);
                SetWhitePixel(pixels, size, 12, 8);
                SetWhitePixel(pixels, size, 10, 9);
                SetWhitePixel(pixels, size, 10, 10);
            }

            hMask = CreateBitmap(size, size, 1, 1, 0);
            var info = new IconInfo
            {
                FIcon = true,
                HbmMask = hMask,
                HbmColor = hColor,
            };

            return CreateIconIndirect(ref info);
        }
        finally
        {
            if (hColor != 0) DeleteObject(hColor);
            if (hMask != 0) DeleteObject(hMask);
            _ = ReleaseDC(0, hdc);
        }
    }

    private static void StampGlyph3x5(Span<uint> pixels, int stride, int digit, int startX, int startY)
    {
        ReadOnlySpan<byte> rows = digit switch
        {
            1 => [0b010, 0b110, 0b010, 0b010, 0b111],
            2 => [0b111, 0b001, 0b111, 0b100, 0b111],
            3 => [0b111, 0b001, 0b111, 0b001, 0b111],
            4 => [0b101, 0b101, 0b111, 0b001, 0b001],
            5 => [0b111, 0b100, 0b111, 0b001, 0b111],
            6 => [0b111, 0b100, 0b111, 0b101, 0b111],
            7 => [0b111, 0b001, 0b001, 0b010, 0b010],
            8 => [0b111, 0b101, 0b111, 0b101, 0b111],
            9 => [0b111, 0b101, 0b111, 0b001, 0b111],
            _ => [0b111, 0b101, 0b101, 0b101, 0b111],
        };

        for (var r = 0; r < rows.Length; r++)
        {
            for (var c = 0; c < 3; c++)
            {
                if (((rows[r] >> (2 - c)) & 1) == 1)
                {
                    SetWhitePixel(pixels, stride, startX + c, startY + r);
                }
            }
        }
    }

    private static void SetWhitePixel(Span<uint> pixels, int stride, int x, int y)
    {
        if (x >= 0 && x < stride && y >= 0 && y < stride)
        {
            pixels[y * stride + x] = 0xFFFFFFFF;
        }
    }

    private static string ResolveFullIconPath(string icoPath)
    {
        if (string.IsNullOrWhiteSpace(icoPath))
        {
            return Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        }

        if (Path.IsPathRooted(icoPath))
        {
            return icoPath;
        }

        return Path.Combine(AppContext.BaseDirectory, icoPath.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string BuildTaskbarAumid(string profileId, string resolvedIcoPath, bool isDefaultIcon)
    {
        if (isDefaultIcon)
        {
            return BrandConfig.Aumid;
        }

        var profileToken = SanitizeAumidSegment(profileId, maxLen: 24);
        var iconToken = SanitizeAumidSegment(Path.GetFileNameWithoutExtension(resolvedIcoPath), maxLen: 24);
        var aumid = $"{BrandConfig.Aumid}.{profileToken}.{iconToken}";
        return aumid.Length <= 120 ? aumid : aumid[..120];
    }

    private static bool IsPackagedApp()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeAumidSegment(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Default";
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        foreach (var ch in raw)
        {
            if (sb.Length >= maxLen)
            {
                break;
            }

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "Default";
    }

    private static unsafe void TryApplyWindowPropertyStore(nint hwnd, string aumid, string appName, string resolvedIcoPath)
    {
        var iid = IidPropertyStore;
        var hr = SHGetPropertyStoreForWindow(hwnd, ref iid, out var propStore);
        if (hr != 0 || propStore == 0)
        {
            return;
        }

        try
        {
            var vtable = *(nint**)propStore;
            var setValue = (delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)vtable[6];
            var commit = (delegate* unmanaged[Stdcall]<nint, int>)vtable[7];

            SetStringProperty(propStore, setValue, PkeyAppUserModelId, aumid);
            SetStringProperty(propStore, setValue, PkeyRelaunchIconResource, $"{resolvedIcoPath},0");
            SetStringProperty(propStore, setValue, PkeyRelaunchDisplayName, appName);

            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                SetStringProperty(propStore, setValue, PkeyRelaunchCommand, exePath);
            }

            _ = commit(propStore);
        }
        catch
        {
            // Best-effort shell property store update.
        }
        finally
        {
            var vtable = *(nint**)propStore;
            var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
            _ = release(propStore);
        }
    }

    private static unsafe void SetStringProperty(
        nint propStore,
        delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int> setValue,
        PropertyKey key,
        string value)
    {
        var pv = new PropVariant
        {
            Vt = VT_LPWSTR,
            Ptr = Marshal.StringToCoTaskMemUni(value),
        };

        try
        {
            _ = setValue(propStore, &key, &pv);
        }
        finally
        {
            _ = PropVariantClear(ref pv);
        }
    }

    private static unsafe void TryRefreshTaskbarTab(nint hwnd)
    {
        var clsid = ClsidTaskbarList;
        var iid = IidTaskbarList;
        var hr = CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out var taskbarPtr);
        if (hr != 0 || taskbarPtr == 0)
        {
            return;
        }

        try
        {
            var vtable = *(nint**)taskbarPtr;
            var hrInit = (delegate* unmanaged[Stdcall]<nint, int>)vtable[3];
            var addTab = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[4];
            var deleteTab = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[5];
            var activateTab = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[6];

            if (hrInit(taskbarPtr) == 0)
            {
                _ = deleteTab(taskbarPtr, hwnd);
                _ = addTab(taskbarPtr, hwnd);
                _ = activateTab(taskbarPtr, hwnd);
            }
        }
        catch
        {
            // Non-fatal taskbar refresh error.
        }
        finally
        {
            var vtable = *(nint**)taskbarPtr;
            var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
            _ = release(taskbarPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid fmtid, uint pid)
    {
        public readonly Guid Fmtid = fmtid;
        public readonly uint Pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public nint Ptr;
        public nint Extra;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetPropertyStoreForWindow(nint hwnd, ref Guid riid, out nint ppv);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out nint ppv);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint LoadImageW(
        nint hInst,
        string name,
        uint type,
        int cx,
        int cy,
        uint fuLoad);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(nint hWnd, nint hDc);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateDIBSection(
        nint hdc,
        ref BitmapInfoHeader pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, nint lpBits);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint BiSize;
        public int BiWidth;
        public int BiHeight;
        public ushort BiPlanes;
        public ushort BiBitCount;
        public uint BiCompression;
        public uint BiSizeImage;
        public int BiXPelsPerMeter;
        public int BiYPelsPerMeter;
        public uint BiClrUsed;
        public uint BiClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool FIcon;
        public int XHotspot;
        public int YHotspot;
        public nint HbmMask;
        public nint HbmColor;
    }
}
