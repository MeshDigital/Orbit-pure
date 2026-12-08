using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Microsoft.Extensions.Logging;

namespace SLSKDONET.Services.Shell;

/// <summary>A single item in the native Windows tray context menu.</summary>
public sealed record TrayMenuEntry(
    string? Label,
    bool IsEnabled = true,
    bool IsBold = false,
    bool IsChecked = false,
    bool IsSeparator = false,
    Action? OnClick = null)
{
    public static readonly TrayMenuEntry Separator = new(null, IsSeparator: true);
}

/// <summary>
/// Single-icon Windows notification-area (system tray) host built directly on <c>Shell_NotifyIcon</c>.
///
/// Why this exists instead of pairing Avalonia's <see cref="TrayIcon"/> with a separate
/// <c>Shell_NotifyIcon</c> in <see cref="WindowsToastService"/>: Windows ties balloon/Action Center
/// notifications to a specific <c>(hWnd, uID)</c> tray icon. Having both Avalonia's internal
/// <c>Win32TrayIconImpl</c> and <see cref="WindowsToastService"/> call <c>NIM_ADD</c> produced two
/// identical ORBIT icons in the Windows system tray whenever a toast fired (including the first
/// close-to-tray hint). Owning the single icon here lets the icon, its tooltip, its native context
/// menu, Explorer-restart recovery (<c>TaskbarCreated</c>), and Windows Action Center toasts all
/// share one <c>NOTIFYICONDATA</c> — never two icons, not even briefly.
/// </summary>
public sealed class WindowsTrayIconHost : IDisposable
{
    private const int NIM_ADD = 0x00000000;
    private const int NIM_MODIFY = 0x00000001;
    private const int NIM_DELETE = 0x00000002;

    private const int NIF_MESSAGE = 0x00000001;
    private const int NIF_ICON = 0x00000002;
    private const int NIF_TIP = 0x00000004;
    private const int NIF_INFO = 0x00000010;

    private const int NIIF_INFO = 0x00000001;
    private const int NIIF_WARNING = 0x00000002;
    private const int NIIF_ERROR = 0x00000003;

    private const int IDI_APPLICATION = 32512;

    private const uint WM_NULL = 0x0000;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_APP = 0x8000;
    private const uint TrayCallbackMessage = WM_APP + 2;

    private const long NIN_BALLOONUSERCLICK = 0x0400 + 5; // WM_USER + 5

    private const uint MF_STRING = 0x00000000;
    private const uint MF_GRAYED = 0x00000001;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_SEPARATOR = 0x00000800;

    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_BOTTOMALIGN = 0x0020;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RETURNCMD = 0x0100;

    private const int IconUid = 42;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, [MarshalAs(UnmanagedType.Bool)] bool fByPos);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hWnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly ILogger _logger;
    private Window? _window;
    private IntPtr _hwnd;
    private IntPtr _ownedIcon;
    private uint _taskbarCreatedMsg;
    private Win32Properties.CustomWndProcHookCallback? _hook;
    private string _tooltip = ShellStatusFormatter.AppName;
    private IReadOnlyList<TrayMenuEntry> _menuEntries = Array.Empty<TrayMenuEntry>();
    private bool _disposed;

    public WindowsTrayIconHost(ILogger logger)
    {
        _logger = logger;
    }

    public bool IsActive { get; private set; }

    public event Action? LeftClicked;
    public event Action? DoubleClicked;
    public event Action? BalloonClicked;

    public bool Start(Window mainWindow)
    {
        if (!OperatingSystem.IsWindows() || _disposed || IsActive)
            return IsActive;

        var hwnd = mainWindow.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return false;

        _window = mainWindow;
        _hwnd = hwnd;
        _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");

        var small = new IntPtr[1];
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath) && ExtractIconEx(exePath, 0, null, small, 1) > 0)
            _ownedIcon = small[0];

        _hook = WndProcHook;
        Win32Properties.AddWndProcHookCallback(mainWindow, _hook);

        if (!AddIcon())
        {
            Win32Properties.RemoveWndProcHookCallback(mainWindow, _hook);
            _hook = null;
            ReleaseOwnedIcon();
            return false;
        }

        IsActive = true;
        return true;
    }

    public void SetTooltip(string tip)
    {
        var bounded = ShellStatusFormatter.Truncate(tip, ShellStatusFormatter.MaxTooltipLength);
        if (_tooltip == bounded) return;
        _tooltip = bounded;

        if (!IsActive || _hwnd == IntPtr.Zero) return;
        try
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = IconUid,
                uFlags = NIF_TIP,
                szTip = _tooltip,
            };
            Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Tray] Updating tray tooltip failed");
        }
    }

    public void SetMenuEntries(IReadOnlyList<TrayMenuEntry> entries)
    {
        _menuEntries = entries ?? Array.Empty<TrayMenuEntry>();
    }

    public bool ShowBalloon(string title, string message, ToastSeverity severity)
    {
        if (!IsActive || _hwnd == IntPtr.Zero) return false;
        try
        {
            var data = new NOTIFYICONDATA
            {
                cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                hWnd = _hwnd,
                uID = IconUid,
                uFlags = NIF_INFO,
                szInfoTitle = ShellStatusFormatter.Truncate(title, 63),
                szInfo = ShellStatusFormatter.Truncate(message, 255),
                dwInfoFlags = severity switch
                {
                    ToastSeverity.Warning => NIIF_WARNING,
                    ToastSeverity.Error => NIIF_ERROR,
                    _ => NIIF_INFO,
                },
            };
            return Shell_NotifyIcon(NIM_MODIFY, ref data);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[Tray] Showing Windows balloon notification failed");
            return false;
        }
    }

    private bool AddIcon()
    {
        var data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = IconUid,
            uFlags = NIF_ICON | NIF_TIP | NIF_MESSAGE,
            uCallbackMessage = (int)TrayCallbackMessage,
            hIcon = _ownedIcon != IntPtr.Zero ? _ownedIcon : LoadIcon(IntPtr.Zero, (IntPtr)IDI_APPLICATION),
            szTip = _tooltip,
        };
        return Shell_NotifyIcon(NIM_ADD, ref data);
    }

    private IntPtr WndProcHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed) return IntPtr.Zero;

        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            // Explorer restarted — re-register our single tray icon automatically.
            try
            {
                IsActive = AddIcon();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Tray] Re-adding tray icon after Explorer restart failed");
            }
            return IntPtr.Zero;
        }

        if (msg == TrayCallbackMessage)
        {
            var evt = lParam.ToInt64() & 0xFFFF;
            switch ((uint)evt)
            {
                case WM_LBUTTONUP:
                    SafeInvoke(LeftClicked, "left-click");
                    handled = true;
                    break;
                case WM_LBUTTONDBLCLK:
                    SafeInvoke(DoubleClicked, "double-click");
                    handled = true;
                    break;
                case WM_RBUTTONUP:
                case WM_CONTEXTMENU:
                    ShowContextMenu();
                    handled = true;
                    break;
                default:
                    if (lParam.ToInt64() == NIN_BALLOONUSERCLICK)
                    {
                        SafeInvoke(BalloonClicked, "balloon-click");
                        handled = true;
                    }
                    break;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var entries = _menuEntries;
        if (entries.Count == 0 || _hwnd == IntPtr.Zero) return;

        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            var actions = new Dictionary<uint, Action>();
            uint nextId = 1;
            uint? defaultId = null;

            foreach (var entry in entries)
            {
                if (entry.IsSeparator)
                {
                    AppendMenu(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
                    continue;
                }

                var id = nextId++;
                var flags = MF_STRING;
                if (!entry.IsEnabled) flags |= MF_GRAYED;
                if (entry.IsChecked) flags |= MF_CHECKED;

                AppendMenu(hMenu, flags, (UIntPtr)id, entry.Label ?? string.Empty);

                if (entry.IsBold && defaultId is null)
                    defaultId = id;

                if (entry.OnClick is not null)
                    actions[id] = entry.OnClick;
            }

            if (defaultId is { } def)
                SetMenuDefaultItem(hMenu, def, fByPos: false);

            if (!GetCursorPos(out var pt)) return;

            // Win32 requirement (KB135788): SetForegroundWindow before TrackPopupMenuEx and
            // PostMessage(WM_NULL) after, so clicking outside the menu always dismisses it.
            SetForegroundWindow(_hwnd);
            var selected = TrackPopupMenuEx(
                hMenu,
                TPM_RIGHTBUTTON | TPM_NONOTIFY | TPM_RETURNCMD | TPM_BOTTOMALIGN | TPM_LEFTALIGN,
                pt.X,
                pt.Y,
                _hwnd,
                IntPtr.Zero);
            PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (selected != 0 && actions.TryGetValue(selected, out var action))
                SafeInvoke(action, $"menu item #{selected}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Tray] Showing native context menu failed");
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private void SafeInvoke(Action? action, string what)
    {
        if (action is null) return;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Tray] {Action} handler failed", what);
        }
    }

    private void ReleaseOwnedIcon()
    {
        if (_ownedIcon != IntPtr.Zero)
        {
            DestroyIcon(_ownedIcon);
            _ownedIcon = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_window is not null && _hook is not null)
        {
            try
            {
                Win32Properties.RemoveWndProcHookCallback(_window, _hook);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Tray] Removing WndProc hook failed");
            }
            _hook = null;
        }

        if (IsActive && _hwnd != IntPtr.Zero)
        {
            IsActive = false;
            try
            {
                var data = new NOTIFYICONDATA
                {
                    cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
                    hWnd = _hwnd,
                    uID = IconUid,
                };
                Shell_NotifyIcon(NIM_DELETE, ref data);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "[Tray] Removing tray icon on exit failed");
            }
        }

        ReleaseOwnedIcon();
        _window = null;
        _hwnd = IntPtr.Zero;
    }
}
