using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiteDroid.Services;

internal static class WindowTracker
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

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

    internal static bool Track(nint target, nint bar, bool detached)
    {
        if (target == 0 || !IsWindowVisible(target) || IsIconic(target) || !GetWindowRect(target, out var rect))
            return false;
        // Use physical pixels. Raise the bar only when its emulator is active.
        var active = GetForegroundWindow() == target;
        uint flags = 0x11; // SWP_NOSIZE | SWP_NOACTIVATE
        if (detached) flags |= 0x02;
        if (!active) flags |= 0x04;
        return SetWindowPos(bar, active ? target : 0, rect.Right, rect.Top, 0, 0, flags);
    }

    internal static bool Pin(nint window, bool enabled) =>
        SetWindowPos(window, enabled ? -1 : -2, 0, 0, 0, 0, 0x13);
}
