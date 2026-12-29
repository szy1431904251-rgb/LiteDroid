using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using LiteDroid.Services;

namespace LiteDroid;

/// <summary>
/// Native Win32 child container HWND that safely hosts the embedded Android Emulator window.
/// Always detaches the child emulator HWND before destroying its container window.
/// </summary>
public sealed class EmulatorViewportHost : HwndHost
{
    private nint _containerHwnd;
    private nint _embeddedHwnd;
    private SavedWindowState _savedState;

    public nint ContainerHandle => _containerHwnd;
    public nint EmbeddedHandle => _embeddedHwnd;
    public bool IsEmbedded => _embeddedHwnd != 0 && WindowTracker.IsValidWindow(_embeddedHwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        int exStyle,
        string className,
        string windowName,
        int style,
        int x,
        int y,
        int width,
        int height,
        nint hwndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(nint hwnd);

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        var style = unchecked((int)(
            WindowTracker.WsChild |
            WindowTracker.WsVisible |
            WindowTracker.WsClipChildren |
            WindowTracker.WsClipSiblings));

        var width = (int)Math.Max(1, ActualWidth);
        var height = (int)Math.Max(1, ActualHeight);

        _containerHwnd = CreateWindowExW(
            0,
            "static",
            string.Empty,
            style,
            0,
            0,
            width,
            height,
            hwndParent.Handle,
            0,
            0,
            0);

        return new HandleRef(this, _containerHwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        // Failsafe: never allow container destruction to abruptly destroy the running QEMU HWND.
        if (_embeddedHwnd != 0)
        {
            DetachForShutdown();
        }

        if (hwnd.Handle != 0)
        {
            DestroyWindow(hwnd.Handle);
        }
        _containerHwnd = 0;
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        SyncEmbeddedBounds();
    }

    public bool TryEmbed(nint emulatorHwnd)
    {
        if (_containerHwnd == 0 || !WindowTracker.IsValidWindow(emulatorHwnd))
            return false;

        if (!WindowTracker.TryGetClientSize(_containerHwnd, out var w, out var h))
        {
            w = 400;
            h = 700;
        }

        if (!WindowTracker.EmbedWindow(emulatorHwnd, _containerHwnd, w, h, out var saved))
            return false;

        _embeddedHwnd = emulatorHwnd;
        _savedState = saved;
        return true;
    }

    public void SyncEmbeddedBounds()
    {
        if (!IsEmbedded || _containerHwnd == 0) return;
        if (WindowTracker.TryGetClientSize(_containerHwnd, out var w, out var h))
        {
            WindowTracker.ResizeEmbedded(_embeddedHwnd, w, h);
        }
    }

    public void DetachToStandalone()
    {
        if (_embeddedHwnd == 0) return;
        WindowRect? currentRect = WindowTracker.TryGetWindowRect(_containerHwnd, out var rect) ? rect : null;
        WindowTracker.DetachWindow(_embeddedHwnd, _savedState, currentRect);
        _embeddedHwnd = 0;
    }

    public void DetachForShutdown()
    {
        if (_embeddedHwnd == 0) return;
        WindowTracker.HideAndDetachForShutdown(_embeddedHwnd);
        _embeddedHwnd = 0;
    }
}
