using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using KoAkademyDesktop.Core.Branding;

namespace KoAkademyDesktop.Services.Shell;

/// <summary>
/// Trim-safe &amp; NativeAOT-safe Win32 System Tray (Shell_NotifyIconW) resident icon with native right-click menu.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 101;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint WM_NULL = 0x0000;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIIF_INFO = 0x00000001;
    private const uint NIIF_WARNING = 0x00000002;
    private const uint NIIF_ERROR = 0x00000003;
    private const uint NIIF_USER = 0x00000004;
    private const uint NIIF_LARGE_ICON = 0x00000020;

    private const uint NIN_BALLOONUSERCLICK = 0x0405;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_BOTTOMALIGN = 0x0020;

    private const nuint CMD_OPEN = 1001;
    private const nuint CMD_POS = 1002;
    private const nuint CMD_SCAN = 1003;
    private const nuint CMD_UPDATES = 1004;
    private const nuint CMD_EXIT = 1005;
    private const nuint CMD_LOCK = 1006;
    private const nuint CMD_SIGNOUT = 1007;

    private const string WindowClassName = $"{BrandConfig.StorageFolder}TrayHostWindow";

    private static SystemTrayService? _activeInstance;

    private readonly object _traySync = new();
    private nint _msgHwnd;
    private nint _hIcon;
    private nint _hLargeIcon;
    private bool _iconAdded;
    private bool _classRegistered;
    private bool _disposed;
    private string _appName = BrandConfig.AppName;
    private string? _lastBalloonRouteTag;
    private string? _lastBalloonNotificationId;

    public event Action? RestoreRequested;

    public event Action<string>? ActionRequested;

    public event Action<string, string?>? NotificationClicked;

    public unsafe void Initialize(string appName, string? icoPath)
    {
        if (_disposed || _msgHwnd != 0)
        {
            UpdateBranding(appName, icoPath);
            return;
        }

        _appName = string.IsNullOrWhiteSpace(appName) ? BrandConfig.AppName : appName.Trim();
        _activeInstance = this;

        var hInstance = GetModuleHandleW(null);
        fixed (char* classNamePtr = WindowClassName)
        {
            var wc = new WndClassExW
            {
                CbSize = (uint)Marshal.SizeOf<WndClassExW>(),
                LpfnWndProc = &StaticWndProc,
                HInstance = hInstance,
                LpszClassName = classNamePtr,
            };

            if (RegisterClassExW(ref wc) != 0)
            {
                _classRegistered = true;
            }
        }

        // Create a hidden message-only window (HWND_MESSAGE = -3) to receive tray icon callbacks.
        _msgHwnd = CreateWindowExW(
            0,
            WindowClassName,
            WindowClassName,
            0,
            0,
            0,
            0,
            0,
            new nint(-3),
            0,
            hInstance,
            0);

        if (_msgHwnd == 0)
        {
            return;
        }

        LoadTrayIcon(icoPath);
        AddOrUpdateNotifyIcon(isModify: false);
    }

    public void UpdateBranding(string appName, string? icoPath)
    {
        if (_disposed)
        {
            return;
        }

        _appName = string.IsNullOrWhiteSpace(appName) ? BrandConfig.AppName : appName.Trim();
        if (_msgHwnd == 0)
        {
            return;
        }

        LoadTrayIcon(icoPath);
        AddOrUpdateNotifyIcon(isModify: _iconAdded);
    }

    private void LoadTrayIcon(string? icoPath)
    {
        var resolved = !string.IsNullOrWhiteSpace(icoPath) && File.Exists(icoPath)
            ? icoPath
            : Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");

        if (!File.Exists(resolved))
        {
            return;
        }

        var loaded = LoadImageW(0, resolved, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
        if (loaded != 0)
        {
            if (_hIcon != 0 && _hIcon != loaded)
            {
                DestroyIcon(_hIcon);
            }

            _hIcon = loaded;
        }

        var loadedLarge = LoadImageW(0, resolved, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
        if (loadedLarge != 0)
        {
            if (_hLargeIcon != 0 && _hLargeIcon != loadedLarge)
            {
                DestroyIcon(_hLargeIcon);
            }

            _hLargeIcon = loadedLarge;
        }
    }

    /// <summary>
    /// Displays a native Windows 10/11 Action Center notification banner through Shell_NotifyIconW (NIF_INFO).
    /// Works reliably in unpackaged desktop builds without MSIX package identity or COM activator registration.
    /// </summary>
    public unsafe bool ShowNativeNotification(
        string title,
        string message,
        string? routeTag = null,
        string? notificationId = null,
        string? severity = null)
    {
        lock (_traySync)
        {
            if (_disposed || _msgHwnd == 0)
            {
                return false;
            }

            if (!_iconAdded)
            {
                AddOrUpdateNotifyIcon(isModify: false);
                if (!_iconAdded)
                {
                    return false;
                }
            }

            _lastBalloonRouteTag = string.IsNullOrWhiteSpace(routeTag) ? "overview" : routeTag;
            _lastBalloonNotificationId = notificationId;

            var infoIcon = _hLargeIcon != 0 ? _hLargeIcon : _hIcon;
            var infoFlags = infoIcon != 0
                ? NIIF_USER | NIIF_LARGE_ICON
                : severity?.ToLowerInvariant() switch
                {
                    "warning" => NIIF_WARNING,
                    "danger" or "error" => NIIF_ERROR,
                    _ => NIIF_INFO,
                };

            var nid = new NotifyIconDataW
            {
                CbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
                HWnd = _msgHwnd,
                UId = 1,
                UFlags = NIF_INFO | NIF_TIP | (_hIcon != 0 ? NIF_ICON : 0),
                HIcon = _hIcon,
                DwInfoFlags = infoFlags,
                HBalloonIcon = infoIcon,
            };

            var tip = _appName.Length <= 120 ? _appName : _appName[..120];
            for (var i = 0; i < tip.Length; i++)
            {
                nid.SzTip[i] = tip[i];
            }
            nid.SzTip[tip.Length] = '\0';

            var cleanTitle = string.IsNullOrWhiteSpace(title) ? _appName : title.Trim();
            if (cleanTitle.Length > 63)
            {
                cleanTitle = cleanTitle[..60] + "...";
            }
            for (var i = 0; i < cleanTitle.Length; i++)
            {
                nid.SzInfoTitle[i] = cleanTitle[i];
            }
            nid.SzInfoTitle[cleanTitle.Length] = '\0';

            var cleanMessage = string.IsNullOrWhiteSpace(message) ? cleanTitle : message.Trim();
            if (cleanMessage.Length > 255)
            {
                cleanMessage = cleanMessage[..252] + "...";
            }
            for (var i = 0; i < cleanMessage.Length; i++)
            {
                nid.SzInfo[i] = cleanMessage[i];
            }
            nid.SzInfo[cleanMessage.Length] = '\0';

            return Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }
    }

    private unsafe void AddOrUpdateNotifyIcon(bool isModify)
    {
        if (_msgHwnd == 0)
        {
            return;
        }

        var nid = new NotifyIconDataW
        {
            CbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
            HWnd = _msgHwnd,
            UId = 1,
            UFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != 0 ? NIF_ICON : 0),
            UCallbackMessage = WM_TRAYICON,
            HIcon = _hIcon,
        };

        var tip = _appName.Length <= 120 ? _appName : _appName[..120];
        for (var i = 0; i < tip.Length; i++)
        {
            nid.SzTip[i] = tip[i];
        }
        nid.SzTip[tip.Length] = '\0';

        if (Shell_NotifyIconW(isModify ? NIM_MODIFY : NIM_ADD, ref nid))
        {
            _iconAdded = true;
        }
    }

    private void ShowContextMenu()
    {
        if (_msgHwnd == 0)
        {
            return;
        }

        var hMenu = CreatePopupMenu();
        if (hMenu == 0)
        {
            return;
        }

        try
        {
            var shortName = _appName.Length > 34 ? $"{_appName[..31]}..." : _appName;
            AppendMenuW(hMenu, MF_STRING, CMD_OPEN, $"Open {shortName}");
            AppendMenuW(hMenu, MF_STRING, CMD_POS, "Cashier POS Terminal");
            AppendMenuW(hMenu, MF_STRING, CMD_SCAN, "Walk-Up ID / QR Lookup");
            AppendMenuW(hMenu, MF_STRING, CMD_LOCK, "Lock Workstation (Ctrl+L)");
            AppendMenuW(hMenu, MF_STRING, CMD_UPDATES, "Check for Updates");
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, CMD_SIGNOUT, "Sign Out");
            AppendMenuW(hMenu, MF_STRING, CMD_EXIT, $"Exit {shortName}");

            GetCursorPos(out var pt);
            SetForegroundWindow(_msgHwnd);
            var cmd = TrackPopupMenuEx(
                hMenu,
                TPM_RETURNCMD | TPM_NONOTIFY | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN,
                pt.X,
                pt.Y,
                _msgHwnd,
                0);
            PostMessageW(_msgHwnd, WM_NULL, 0, 0);

            switch ((nuint)cmd)
            {
                case CMD_OPEN:
                    RestoreRequested?.Invoke();
                    break;
                case CMD_POS:
                    ActionRequested?.Invoke("pos");
                    break;
                case CMD_SCAN:
                    ActionRequested?.Invoke("scan");
                    break;
                case CMD_LOCK:
                    ActionRequested?.Invoke("lock");
                    break;
                case CMD_UPDATES:
                    ActionRequested?.Invoke("updates");
                    break;
                case CMD_SIGNOUT:
                    ActionRequested?.Invoke("signout");
                    break;
                case CMD_EXIT:
                    ActionRequested?.Invoke("exit");
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint StaticWndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_TRAYICON)
        {
            var mouseMsg = (uint)(lParam & 0xFFFF);
            var instance = _activeInstance;
            if (instance is not null)
            {
                if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
                {
                    instance.RestoreRequested?.Invoke();
                }
                else if (mouseMsg == NIN_BALLOONUSERCLICK)
                {
                    var route = instance._lastBalloonRouteTag ?? "overview";
                    var notifId = instance._lastBalloonNotificationId;
                    instance.NotificationClicked?.Invoke(route, notifId);
                }
                else if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
                {
                    instance.ShowContextMenu();
                }
            }
            return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public unsafe void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_iconAdded && _msgHwnd != 0)
        {
            var nid = new NotifyIconDataW
            {
                CbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
                HWnd = _msgHwnd,
                UId = 1,
            };
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _iconAdded = false;
        }

        if (_msgHwnd != 0)
        {
            DestroyWindow(_msgHwnd);
            _msgHwnd = 0;
        }

        if (_hIcon != 0)
        {
            DestroyIcon(_hIcon);
            _hIcon = 0;
        }

        if (_hLargeIcon != 0)
        {
            DestroyIcon(_hLargeIcon);
            _hLargeIcon = 0;
        }

        if (_classRegistered)
        {
            UnregisterClassW(WindowClassName, GetModuleHandleW(null));
            _classRegistered = false;
        }

        if (ReferenceEquals(_activeInstance, this))
        {
            _activeInstance = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WndClassExW
    {
        public uint CbSize;
        public uint Style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> LpfnWndProc;
        public int CbClsExtra;
        public int CbWndExtra;
        public nint HInstance;
        public nint HIcon;
        public nint HCursor;
        public nint HbrBackground;
        public char* LpszMenuName;
        public char* LpszClassName;
        public nint HIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct NotifyIconDataW
    {
        public uint CbSize;
        public nint HWnd;
        public uint UId;
        public uint UFlags;
        public uint UCallbackMessage;
        public nint HIcon;
        public fixed char SzTip[128];
        public uint DwState;
        public uint DwStateMask;
        public fixed char SzInfo[256];
        public uint UTimeoutOrVersion;
        public fixed char SzInfoTitle[64];
        public uint DwInfoFlags;
        public Guid GuidItem;
        public nint HBalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);
}
