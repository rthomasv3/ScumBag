using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Scum_Bag.Services;

/// <summary>
/// Notification area (system tray) support for Windows: minimizing the window hides it
/// to a tray icon, clicking the icon brings it back, and a second instance of the app
/// asks the running one to show itself instead of starting twice.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsTray : IDisposable
{
    #region Constants

    private const string ShowMessageName = "ScumBag_ShowWindow";
    private const string Tooltip = "Scum Bag";

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_SIZE = 0x0005;
    private const uint WM_NULL = 0x0000;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_SYSCOMMAND = 0x0112;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_TRAYICON = 0x8001; // WM_APP + 1

    private const int SC_MINIMIZE = 0xF020;
    private const int SIZE_MINIMIZED = 1;

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_RESTORE = 9;

    private const int NIM_ADD = 0;
    private const int NIM_DELETE = 2;
    private const int NIF_MESSAGE = 0x1;
    private const int NIF_ICON = 0x2;
    private const int NIF_TIP = 0x4;

    private const uint MF_STRING = 0x0;
    private const uint MF_SEPARATOR = 0x800;
    private const uint TPM_RIGHTBUTTON = 0x2;
    private const uint TPM_RETURNCMD = 0x100;

    private const int MenuOpen = 1;
    private const int MenuExit = 2;

    private const int ASFW_ANY = -1;

    #endregion

    #region Fields

    private static readonly UIntPtr SubclassId = new(0x5C0B);

    private readonly IntPtr _window;
    private readonly SubclassProc _subclassProc;
    private readonly uint _showMessage;
    private readonly uint _taskbarCreatedMessage;
    private IntPtr _icon;
    private bool _iconAdded;
    private bool _disposed;

    #endregion

    #region Constructor

    public WindowsTray(IntPtr window)
    {
        _window = window;
        _showMessage = RegisterWindowMessageW(ShowMessageName);
        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
        _subclassProc = WindowProc; // kept in a field so the delegate is not collected

        _icon = LoadAppIcon();

        if (!SetWindowSubclass(_window, _subclassProc, SubclassId, UIntPtr.Zero))
        {
            throw new InvalidOperationException("Unable to subclass the main window.");
        }

        AddIcon();
    }

    #endregion

    #region Public Methods

    /// <summary>
    /// Asks an already running instance (found by its window title) to show its window.
    /// Returns true if such a window was found.
    /// </summary>
    public static bool ShowExistingInstance(string windowTitle)
    {
        IntPtr existing = FindWindowW(null, windowTitle);

        if (existing == IntPtr.Zero)
        {
            return false;
        }

        AllowSetForegroundWindow(ASFW_ANY);
        PostMessageW(existing, RegisterWindowMessageW(ShowMessageName), IntPtr.Zero, IntPtr.Zero);
        return true;
    }

    public void HideToTray()
    {
        AddIcon();
        ShowWindow(_window, SW_HIDE);
    }

    public void ShowFromTray()
    {
        ShowWindow(_window, SW_SHOW);

        if (IsIconic(_window))
        {
            ShowWindow(_window, SW_RESTORE);
        }

        SetForegroundWindow(_window);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RemoveIcon();
        RemoveWindowSubclass(_window, _subclassProc, SubclassId);

        if (_icon != IntPtr.Zero)
        {
            DestroyIcon(_icon);
            _icon = IntPtr.Zero;
        }
    }

    #endregion

    #region Private Methods

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (msg == WM_SYSCOMMAND && ((int)wParam.ToInt64() & 0xFFF0) == SC_MINIMIZE)
        {
            HideToTray();
            return IntPtr.Zero;
        }

        if (msg == WM_SIZE && wParam.ToInt64() == SIZE_MINIMIZED)
        {
            HideToTray();
        }
        else if (msg == WM_TRAYICON)
        {
            uint mouseMessage = (uint)(lParam.ToInt64() & 0xFFFF);

            if (mouseMessage == WM_LBUTTONUP || mouseMessage == WM_LBUTTONDBLCLK)
            {
                ShowFromTray();
            }
            else if (mouseMessage == WM_RBUTTONUP)
            {
                ShowMenu();
            }

            return IntPtr.Zero;
        }
        else if (msg == _showMessage && _showMessage != 0)
        {
            ShowFromTray();
            return IntPtr.Zero;
        }
        else if (msg == _taskbarCreatedMessage && _taskbarCreatedMessage != 0)
        {
            // Explorer restarted: the notification area forgot our icon.
            _iconAdded = false;
            AddIcon();
        }
        else if (msg == WM_DESTROY)
        {
            RemoveIcon();
        }

        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        IntPtr menu = CreatePopupMenu();

        if (menu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenuW(menu, MF_STRING, (UIntPtr)MenuOpen, "Open Scum Bag");
            AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(menu, MF_STRING, (UIntPtr)MenuExit, "Exit");

            GetCursorPos(out POINT point);

            // Required so the menu closes when the user clicks elsewhere.
            SetForegroundWindow(_window);
            int command = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, point.X, point.Y, 0, _window, IntPtr.Zero);
            PostMessageW(_window, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (command == MenuOpen)
            {
                ShowFromTray();
            }
            else if (command == MenuExit)
            {
                PostMessageW(_window, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void AddIcon()
    {
        if (_iconAdded)
        {
            return;
        }

        NOTIFYICONDATAW data = CreateIconData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = WM_TRAYICON;
        data.hIcon = _icon;
        data.szTip = Tooltip;

        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    private void RemoveIcon()
    {
        if (!_iconAdded)
        {
            return;
        }

        NOTIFYICONDATAW data = CreateIconData();
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _iconAdded = false;
    }

    private NOTIFYICONDATAW CreateIconData()
    {
        return new NOTIFYICONDATAW()
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _window,
            uID = 1,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty,
        };
    }

    private static IntPtr LoadAppIcon()
    {
        IntPtr small = IntPtr.Zero;
        string exePath = Environment.ProcessPath;

        if (!string.IsNullOrEmpty(exePath))
        {
            ExtractIconExW(exePath, 0, IntPtr.Zero, out small, 1);
        }

        return small != IntPtr.Zero ? small : LoadIconW(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
    }

    #endregion

    #region Native

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id, UIntPtr data);

    [DllImport("comctl32.dll", SetLastError = true)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc proc, UIntPtr id);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATAW data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string file, int index, IntPtr large, out IntPtr small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string className, string windowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int command);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string text);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    #endregion
}
