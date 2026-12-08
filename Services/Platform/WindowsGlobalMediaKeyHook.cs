using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace SLSKDONET.Services.Platform;

/// <summary>
/// Registers Windows global hardware media hotkeys (Play/Pause, Next, Previous, Stop) on a
/// top-level Avalonia <see cref="Window"/> so keyboard media keys control ORBIT playback even
/// when the window is minimised or in the background (#694).
/// No-op on non-Windows platforms; fails open if another app already holds a hotkey.
/// </summary>
public sealed class WindowsGlobalMediaKeyHook : IDisposable
{
    private const uint WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;

    private const uint VkMediaNextTrack = 0xB0;
    private const uint VkMediaPrevTrack = 0xB1;
    private const uint VkMediaStop = 0xB2;
    private const uint VkMediaPlayPause = 0xB3;

    private const int IdPlayPause = 0x4F01;
    private const int IdNextTrack = 0x4F02;
    private const int IdPrevTrack = 0x4F03;
    private const int IdStop = 0x4F04;

    private readonly Window _window;
    private readonly Action _onPlayPause;
    private readonly Action _onNext;
    private readonly Action _onPrevious;
    private readonly Action _onStop;
    private readonly List<int> _registeredIds = new();
    private nint _hwnd;
    private Win32Properties.CustomWndProcHookCallback? _hook;
    private bool _disposed;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);

    private WindowsGlobalMediaKeyHook(
        Window window,
        Action onPlayPause,
        Action onNext,
        Action onPrevious,
        Action onStop)
    {
        _window = window;
        _onPlayPause = onPlayPause;
        _onNext = onNext;
        _onPrevious = onPrevious;
        _onStop = onStop;
    }

    public static WindowsGlobalMediaKeyHook? TryAttach(
        Window window,
        Action onPlayPause,
        Action onNext,
        Action onPrevious,
        Action onStop)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        var handle = window.TryGetPlatformHandle()?.Handle ?? nint.Zero;
        if (handle == nint.Zero)
            return null;

        var instance = new WindowsGlobalMediaKeyHook(window, onPlayPause, onNext, onPrevious, onStop);
        instance.Attach(handle);
        return instance;
    }

    private void Attach(nint hwnd)
    {
        _hwnd = hwnd;
        TryRegister(IdPlayPause, VkMediaPlayPause);
        TryRegister(IdNextTrack, VkMediaNextTrack);
        TryRegister(IdPrevTrack, VkMediaPrevTrack);
        TryRegister(IdStop, VkMediaStop);

        if (_registeredIds.Count == 0)
            return;

        _hook = WndProc;
        Win32Properties.AddWndProcHookCallback(_window, _hook);
    }

    private void TryRegister(int id, uint vk)
    {
        if (RegisterHotKey(_hwnd, id, ModNoRepeat, vk))
            _registeredIds.Add(id);
    }

    private nint WndProc(nint hWnd, uint msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg != WmHotkey)
            return nint.Zero;

        int id = unchecked((int)wParam);
        switch (id)
        {
            case IdPlayPause:
                _onPlayPause();
                handled = true;
                break;
            case IdNextTrack:
                _onNext();
                handled = true;
                break;
            case IdPrevTrack:
                _onPrevious();
                handled = true;
                break;
            case IdStop:
                _onStop();
                handled = true;
                break;
        }
        return nint.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_hook is not null)
        {
            Win32Properties.RemoveWndProcHookCallback(_window, _hook);
            _hook = null;
        }

        if (_hwnd != nint.Zero && OperatingSystem.IsWindows())
        {
            foreach (var id in _registeredIds)
                UnregisterHotKey(_hwnd, id);
        }
        _registeredIds.Clear();
    }
}
