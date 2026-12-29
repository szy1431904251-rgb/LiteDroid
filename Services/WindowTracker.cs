using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiteDroid.Services;

internal static class WindowTracker
{
    private const uint MonitorDefaultToNearest = 2;
    private const uint SwpNoSize = 0x01;
    private const uint SwpNoMove = 0x02;
    private const uint SwpNoZOrder = 0x04;
    private const uint SwpNoActivate = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Status, Peb, Affinity, Priority, Pid, Parent;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint handle, int type, out ProcessInfo info, int size, out int length);
    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    // emulator.exe can own the window itself or launch a separate QEMU child.
    internal static nint Find(Process launcher)
    {
        try
        {
            if (launcher.HasExited) return 0;
            nint child = 0;
            foreach (var process in Process.GetProcessesByName("qemu-system-x86_64"))
            {
                using (process)
                {
                    try
                    {
                        if (NtQueryInformationProcess(process.Handle, 0, out var info, Marshal.SizeOf<ProcessInfo>(), out _) == 0
                            && info.Parent == launcher.Id && process.MainWindowHandle != 0)
                            child = process.MainWindowHandle;
                    }
                    catch { /* A different instance may have exited. */ }
                }
            }
            launcher.Refresh();
            return child != 0 ? child : launcher.MainWindowHandle;
        }
        catch { return 0; }
    }

    /// <summary>
    /// Computes the docked toolbar position inside the target monitor's work area.
    /// Prefers right edge; flips to left edge or clamps inside right edge when constrained.
    /// </summary>
    internal static (int X, int Y) ComputeDockPosition(
        int targetLeft, int targetTop, int targetRight,
        int barWidth, int barHeight,
        int workLeft, int workTop, int workRight, int workBottom)
    {
        var bw = Math.Max(barWidth, 0);
        var bh = Math.Max(barHeight, 0);

        var x = targetRight;
        if (bw > 0 && x + bw > workRight)
        {
            var leftCandidate = targetLeft - bw;
            x = leftCandidate >= workLeft
                ? leftCandidate
                : Math.Max(workLeft, workRight - bw);
        }

        var maxY = Math.Max(workTop, workBottom - bh);
        var y = Math.Clamp(targetTop, workTop, maxY);
        return (x, y);
    }

    internal static bool Track(nint target, nint bar, bool detached, bool pinned)
    {
        if (target == 0 || !IsWindowVisible(target) || IsIconic(target) || !GetWindowRect(target, out var rect))
            return false;

        var x = rect.Right;
        var y = rect.Top;

        if (!detached)
        {
            var bw = 0;
            var bh = 0;
            if (GetWindowRect(bar, out var barRect))
            {
                bw = barRect.Right - barRect.Left;
                bh = barRect.Bottom - barRect.Top;
            }

            var monitor = MonitorFromWindow(target, MonitorDefaultToNearest);
            if (monitor != 0)
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfoW(monitor, ref info))
                {
                    (x, y) = ComputeDockPosition(
                        rect.Left, rect.Top, rect.Right,
                        bw, bh,
                        info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
                }
            }
        }

        var active = GetForegroundWindow() == target;
        uint flags = SwpNoSize | SwpNoActivate;
        if (detached) flags |= SwpNoMove;

        nint insertAfter = 0; // HWND_TOP
        if (pinned || !active)
        {
            flags |= SwpNoZOrder;
        }

        return SetWindowPos(bar, insertAfter, x, y, 0, 0, flags);
    }

    internal static bool Pin(nint window, bool enabled) =>
        SetWindowPos(window, enabled ? -1 : -2, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);
}
