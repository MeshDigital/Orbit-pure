using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.VisualTree;

namespace SLSKDONET.Views.Avalonia;

/// <summary>
/// Windows only: ORBIT's top bar is also the window's title bar. Empty parts of the bar are reported to
/// Windows as a caption, so dragging, double-click, shake and the right-click window menu stay Windows'
/// own, and the maximise button is reported as one, so Windows 11 shows its snap layouts on hover.
/// Other systems keep their normal title bar. With the top bar hidden by its shortcut the
/// normal title bar returns, so the window can always be moved and closed.
///
/// A real subclass rather than Win32Properties.AddWndProcHookCallback: with several of those (media keys,
/// taskbar, tray) Avalonia returns only the last one's result, and these messages are all about the result.
/// </summary>
internal sealed class MergedTitleBar : IDisposable
{
    private const uint WmNcHitTest = 0x0084, WmNcMouseMove = 0x00A0, WmNcLButtonDown = 0x00A1,
        WmNcLButtonUp = 0x00A2, WmNcLButtonDblClk = 0x00A3, WmNcMouseLeave = 0x02A2;
    private const nint HtCaption = 2, HtMaxButton = 9;
    /// <summary>The top edge stays a resize edge.</summary>
    private const double ResizeEdge = 5;

    private readonly Window _window;
    private readonly Control _bar, _buttons;
    private readonly Button _maximize;
    private readonly nint _hwnd;
    private readonly SubclassProc _proc; // field: native code holds it

    private delegate nint SubclassProc(nint hWnd, uint msg, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(nint hWnd, SubclassProc proc, nuint id, nuint data);

    [DllImport("comctl32.dll")]
    private static extern bool RemoveWindowSubclass(nint hWnd, SubclassProc proc, nuint id);

    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint hWnd, uint msg, nint wParam, nint lParam);

    public static bool IsSupported => OperatingSystem.IsWindows();

    private MergedTitleBar(Window window, nint hwnd, Control bar, Control buttons, Button maximize)
    {
        (_window, _hwnd, _bar, _buttons, _maximize) = (window, hwnd, bar, buttons, maximize);
        _proc = WndProc;
        if (!SetWindowSubclass(hwnd, _proc, 1, 0))
            Serilog.Log.Warning("Title bar: Windows refused the hook, so the top bar can't drag the window");
    }

    public static MergedTitleBar? TryAttach(Window window, Control? bar, Control? buttons, Button? maximize) =>
        IsSupported && window.TryGetPlatformHandle()?.Handle is { } hwnd && hwnd != 0 && bar != null && buttons != null && maximize != null
            ? new MergedTitleBar(window, hwnd, bar, buttons, maximize)
            : null;

    public static void Extend(Window window, bool merged)
    {
        if (!IsSupported) return;
        window.ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.NoChrome; // the bar has its own buttons
        window.ExtendClientAreaTitleBarHeightHint = -1;
        window.ExtendClientAreaToDecorationsHint = merged;
    }

    private bool IsActive => _window.IsExtendedIntoWindowDecorations && _buttons.IsVisible;

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            var handled = false;
            var result = Handle(msg, wParam, lParam, ref handled);
            if (handled) return result;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Title bar: message {Message} failed", msg); // must not reach native code
        }
        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private nint Handle(uint msg, nint wParam, nint lParam, ref bool handled)
    {
        switch (msg)
        {
            case WmNcHitTest when IsActive:
                var hit = HitTest(lParam);
                if (hit != 0) handled = true;
                return hit;
            case WmNcMouseMove:
                _maximize.Classes.Set("hover", wParam == HtMaxButton);
                break;
            case WmNcMouseLeave:
                _maximize.Classes.Set("hover", false);
                break;
            case WmNcLButtonDown or WmNcLButtonDblClk when wParam == HtMaxButton:
                handled = true;
                break;
            case WmNcLButtonUp when wParam == HtMaxButton:
                handled = true;
                _maximize.Classes.Set("hover", false);
                _maximize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                break;
        }
        return 0;
    }

    private nint HitTest(nint lParam)
    {
        // Two signed 16-bit screen coordinates: negative on a monitor left of or above the main one.
        var screen = new PixelPoint(unchecked((short)(long)lParam), unchecked((short)((long)lParam >> 16)));
        var point = _window.PointToClient(screen);
        if (_window.WindowState != WindowState.Maximized && point.Y < ResizeEdge) return 0;
        if (Contains(_maximize, point)) return HtMaxButton;
        if (point.Y < 0 || point.X < 0 || point.X > _window.Bounds.Width || !IsBarHeight(point)) return 0;
        return IsInteractive(_window.InputHitTest(point) as Visual, _window) ? 0 : HtCaption;
    }

    private bool IsBarHeight(Point point) =>
        _bar.TranslatePoint(new Point(0, _bar.Bounds.Height), _window) is { } bottom && point.Y < bottom.Y;

    private bool Contains(Control control, Point point) =>
        control.IsEffectivelyVisible && control.TranslatePoint(default, _window) is { } origin
        && new Rect(origin, control.Bounds.Size).Contains(point);

    /// <summary>True when the pointer belongs to a control (or something with a tooltip), not to the empty bar.</summary>
    internal static bool IsInteractive(Visual? hit, Visual window)
    {
        for (var v = hit; v != null && v != window; v = v.GetVisualParent())
        {
            if (v is Thumb or ScrollBar || v is InputElement { Focusable: true } and not UserControl) return true;
            if (v is Control c && ToolTip.GetTip(c) != null) return true;
        }
        return false;
    }

    public void Dispose() => RemoveWindowSubclass(_hwnd, _proc, 1);
}
