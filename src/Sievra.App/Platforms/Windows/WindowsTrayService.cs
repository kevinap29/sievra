using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Sievra.Contracts.Platform;
using Sievra.Contracts.Settings;

namespace Sievra.App.Platforms.Windows;

public sealed class WindowsTrayService : ITrayNotificationService, IAppPreferencesRuntimeSync, IDisposable
{
    private const uint TrayIconId = 1;
    private const uint WmNull = 0x0000;
    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmContextMenu = 0x007B;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmPowerBroadcast = 0x0218;
    private const uint WmUser = 0x0400;
    private const uint WmApp = 0x8000;
    private const uint WmTrayIcon = WmApp + 1;
    private const uint NinBalloonUserClick = WmUser + 5;

    private const uint PbtApmResumeSuspend = 0x0007;
    private const uint PbtApmResumeAutomatic = 0x0012;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint NifInfo = 0x00000010;

    private const uint NiifWarning = 0x00000002;
    private const uint NiifError = 0x00000003;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;
    private const int IdiApplication = 32512;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;

    private const uint CmdOpen = 1001;
    private const uint CmdTogglePauseAll = 1002;
    private const uint CmdPreferences = 1003;
    private const uint CmdQuit = 1004;

    private const long ResumeDebounceMs = 2000;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly ILogger<WindowsTrayService> _logger;
    private readonly Lock _syncRoot = new();
    private readonly WndProcDelegate _wndProcDelegate;

    private volatile AppPreferencesDto _preferences = new(
        MinimizeToTray: true,
        StartWithWindows: false,
        StartMaximized: true,
        IsStartupRegistrationSupported: OperatingSystem.IsWindows());

    private volatile bool _isWindowVisible = true;
    private int _disposedFlag;
    private bool _initialized;
    private bool _trayIconAdded;
    private bool _ownsIconHandle;
    private int _uiThreadId;
    private IntPtr _hInstance;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private string? _windowClassName;
    private uint _taskbarCreatedMessage;
    private long _lastResumeTickMs;

    private Action? _onOpen;
    private Action? _onTogglePauseAll;
    private Action? _onOpenPreferences;
    private Action? _onQuit;
    private Action? _onSystemResumed;
    private Func<bool>? _isAllPausedProvider;

    public WindowsTrayService(ILogger<WindowsTrayService> logger)
    {
        _logger = logger;
        _wndProcDelegate = WndProc;
    }

    public AppPreferencesDto CurrentPreferences => _preferences;

    public bool IsWindowVisible => _isWindowVisible;

    public void ApplyPreferences(AppPreferencesDto preferences)
    {
        if (preferences is not null)
        {
            _preferences = preferences;
        }
    }

    public void SetWindowVisible(bool isVisible)
    {
        _isWindowVisible = isVisible;
    }

    /// <summary>
    /// Initializes the hidden Win32 tray host window and adds the notification area icon.
    /// Must be called on the WinUI UI thread so the native window shares the active message pump.
    /// </summary>
    public void Initialize(
        Action onOpen,
        Action onTogglePauseAll,
        Action onOpenPreferences,
        Action onQuit,
        Action onSystemResumed,
        Func<bool> isAllPausedProvider)
    {
        lock (_syncRoot)
        {
            if (_initialized || Volatile.Read(ref _disposedFlag) != 0)
            {
                return;
            }

            _onOpen = onOpen;
            _onTogglePauseAll = onTogglePauseAll;
            _onOpenPreferences = onOpenPreferences;
            _onQuit = onQuit;
            _onSystemResumed = onSystemResumed;
            _isAllPausedProvider = isAllPausedProvider;

            try
            {
                _uiThreadId = Environment.CurrentManagedThreadId;
                _hInstance = GetModuleHandleW(null);
                _windowClassName = $"SievraTrayHost_{Guid.NewGuid():N}";
                _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

                var wndClass = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
                    hInstance = _hInstance,
                    lpszClassName = _windowClassName
                };

                if (RegisterClassExW(ref wndClass) == 0)
                {
                    var err = Marshal.GetLastWin32Error();
                    _logger.LogWarning("RegisterClassExW failed for tray host window (Win32 error {Error}).", err);
                    return;
                }

                // Use a hidden top-level window (hWndParent = IntPtr.Zero, never shown) so it receives
                // both Shell_NotifyIconW callbacks AND top-level broadcasts (WM_POWERBROADCAST, TaskbarCreated).
                _hwnd = CreateWindowExW(
                    dwExStyle: 0,
                    lpClassName: _windowClassName,
                    lpWindowName: "SievraTrayHost",
                    dwStyle: 0,
                    x: 0,
                    y: 0,
                    nWidth: 0,
                    nHeight: 0,
                    hWndParent: IntPtr.Zero,
                    hMenu: IntPtr.Zero,
                    hInstance: _hInstance,
                    lpParam: IntPtr.Zero);

                if (_hwnd == IntPtr.Zero)
                {
                    var err = Marshal.GetLastWin32Error();
                    _logger.LogWarning("CreateWindowExW failed for tray host window (Win32 error {Error}).", err);
                    UnregisterClassW(_windowClassName, _hInstance);
                    _windowClassName = null;
                    return;
                }

                LoadTrayIconLocked();
                AddTrayIconLocked();
                _initialized = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to initialize Windows System Tray service.");
                CleanupNativeResourcesLocked();
            }
        }
    }

    public void NotifyAlert(string title, string message, bool isError = false)
    {
        if (Volatile.Read(ref _disposedFlag) != 0 || _isWindowVisible)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        lock (_syncRoot)
        {
            if (!_initialized || !_trayIconAdded || _hwnd == IntPtr.Zero || Volatile.Read(ref _disposedFlag) != 0)
            {
                return;
            }

            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayIconId,
                uFlags = NifInfo,
                szTip = string.Empty,
                szInfoTitle = Truncate(string.IsNullOrWhiteSpace(title) ? "Sievra" : title, 63),
                szInfo = Truncate(message ?? string.Empty, 255),
                dwInfoFlags = isError ? NiifError : NiifWarning
            };

            Shell_NotifyIconW(NimModify, ref nid);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        lock (_syncRoot)
        {
            CleanupNativeResourcesLocked();
            _initialized = false;
            _onOpen = null;
            _onTogglePauseAll = null;
            _onOpenPreferences = null;
            _onQuit = null;
            _onSystemResumed = null;
            _isAllPausedProvider = null;
        }
    }

    private void LoadTrayIconLocked()
    {
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Platforms", "Windows", "appicon.ico");
        if (File.Exists(iconPath))
        {
            var loaded = LoadImageW(
                IntPtr.Zero,
                iconPath,
                ImageIcon,
                0,
                0,
                LrLoadFromFile | LrDefaultSize);

            if (loaded != IntPtr.Zero)
            {
                _hIcon = loaded;
                _ownsIconHandle = true;
                return;
            }
        }

        _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(IdiApplication));
        _ownsIconHandle = false;
    }

    private void AddTrayIconLocked()
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayIcon,
            hIcon = _hIcon,
            szTip = "Sievra — File Explorer & Sync Manager",
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };

        _trayIconAdded = Shell_NotifyIconW(NimAdd, ref nid);
        if (!_trayIconAdded)
        {
            _logger.LogWarning("Shell_NotifyIconW(NIM_ADD) returned false.");
        }
    }

    private void CleanupNativeResourcesLocked()
    {
        if (_trayIconAdded && _hwnd != IntPtr.Zero)
        {
            var nid = new NOTIFYICONDATAW
            {
                cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
                hWnd = _hwnd,
                uID = TrayIconId,
                szTip = string.Empty,
                szInfo = string.Empty,
                szInfoTitle = string.Empty
            };

            Shell_NotifyIconW(NimDelete, ref nid);
            _trayIconAdded = false;
        }

        if (_ownsIconHandle && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _ownsIconHandle = false;
        }

        _hIcon = IntPtr.Zero;

        if (_hwnd != IntPtr.Zero)
        {
            var hwndToClose = _hwnd;
            _hwnd = IntPtr.Zero;

            if (Environment.CurrentManagedThreadId == _uiThreadId)
            {
                DestroyWindow(hwndToClose);
                TryUnregisterWindowClassLocked();
            }
            else
            {
                PostMessageW(hwndToClose, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
        }
        else if (Environment.CurrentManagedThreadId == _uiThreadId)
        {
            TryUnregisterWindowClassLocked();
        }
    }

    private void TryUnregisterWindowClassLocked()
    {
        if (!string.IsNullOrEmpty(_windowClassName) && UnregisterClassW(_windowClassName, _hInstance))
        {
            _windowClassName = null;
        }
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WmTrayIcon)
            {
                var trayEvent = (uint)(lParam.ToInt64() & 0xFFFF);
                if (trayEvent is WmLButtonUp or WmLButtonDblClk or NinBalloonUserClick)
                {
                    _onOpen?.Invoke();
                }
                else if (trayEvent is WmRButtonUp or WmContextMenu)
                {
                    ShowContextMenu(hWnd);
                }

                return IntPtr.Zero;
            }

            if (msg == WmPowerBroadcast)
            {
                var powerEvent = (uint)wParam.ToInt64();
                if (powerEvent is PbtApmResumeAutomatic or PbtApmResumeSuspend)
                {
                    var nowMs = Environment.TickCount64;
                    var prevMs = Interlocked.Read(ref _lastResumeTickMs);
                    if (nowMs - prevMs >= ResumeDebounceMs
                        && Interlocked.CompareExchange(ref _lastResumeTickMs, nowMs, prevMs) == prevMs)
                    {
                        _onSystemResumed?.Invoke();
                    }
                }

                return new IntPtr(1);
            }

            if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
            {
                lock (_syncRoot)
                {
                    if (_initialized && Volatile.Read(ref _disposedFlag) == 0)
                    {
                        AddTrayIconLocked();
                    }
                }

                return IntPtr.Zero;
            }

            if (msg == WmClose)
            {
                DestroyWindow(hWnd);
                lock (_syncRoot)
                {
                    TryUnregisterWindowClassLocked();
                }

                return IntPtr.Zero;
            }

            if (msg == WmDestroy)
            {
                lock (_syncRoot)
                {
                    TryUnregisterWindowClassLocked();
                }

                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unhandled exception inside tray host window procedure.");
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(IntPtr hWnd)
    {
        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            return;
        }

        uint selectedCommand = 0;
        try
        {
            var isAllPaused = false;
            try
            {
                isAllPaused = _isAllPausedProvider?.Invoke() ?? false;
            }
            catch
            {
                // Fallback to default label.
            }

            AppendMenuW(hMenu, MfString, new UIntPtr(CmdOpen), "Open Sievra");
            SetMenuDefaultItem(hMenu, CmdOpen, 0);
            AppendMenuW(hMenu, MfString, new UIntPtr(CmdTogglePauseAll), isAllPaused ? "Resume All Syncs" : "Pause All Syncs");
            AppendMenuW(hMenu, MfString, new UIntPtr(CmdPreferences), "Preferences...");
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, new UIntPtr(CmdQuit), "Quit Sievra");

            SetForegroundWindow(hWnd);
            GetCursorPos(out var pt);

            selectedCommand = TrackPopupMenuEx(
                hMenu,
                TpmReturnCmd | TpmNoNotify | TpmRightButton,
                pt.X,
                pt.Y,
                hWnd,
                IntPtr.Zero);

            PostMessageW(hWnd, WmNull, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(hMenu);
        }

        switch (selectedCommand)
        {
            case CmdOpen:
                _onOpen?.Invoke();
                break;
            case CmdTogglePauseAll:
                _onTogglePauseAll?.Invoke();
                break;
            case CmdPreferences:
                _onOpenPreferences?.Invoke();
                break;
            case CmdQuit:
                _onQuit?.Invoke();
                break;
        }
    }

    private static string Truncate(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value ?? string.Empty;
        }

        return value[..(maxLength - 1)] + "…";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst,
        string name,
        uint type,
        int cx,
        int cy,
        uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(
        IntPtr hMenu,
        uint uFlags,
        int x,
        int y,
        IntPtr hWnd,
        IntPtr lptpm);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
