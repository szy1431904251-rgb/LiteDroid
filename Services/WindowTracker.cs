using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LiteDroid.Services;

internal enum DockSide
{
    Right,
    Left,
    OverlayRight,
}

internal readonly record struct WindowRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

internal readonly record struct DockLayout(int X, int Y, int Width, int Height, DockSide Side);

internal sealed record WindowCandidate(
    nint Handle,
    int ProcessId,
    string Title,
    string ClassName,
    int Width,
    int Height,
    bool IsVisible,
    bool IsMinimized,
    long Style,
    long ExStyle,
    nint OwnerHandle);

internal sealed record EmulatorWindowSet(nint DisplayWindow, IReadOnlyList<nint> ToolWindows)
{
    public static readonly EmulatorWindowSet Empty = new(0, Array.Empty<nint>());
}

internal static class WindowTracker
{
    internal const int GwlExStyle = -20;
    private const uint GwOwner = 4;
    private const uint GwHwndPrev = 3;
    private const uint MonitorDefaultToNearest = 2;
    private const uint DwmwaExtendedFrameBounds = 9;

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    private const nint HwndTop = 0;
    private const nint HwndTopmost = -1;
    private const nint HwndNoTopmost = -2;

    internal const long WsExToolWindow = 0x00000080L;
    internal const long WsExAppWindow = 0x00040000L;
    internal const long WsExNoActivate = 0x08000000L;

    internal const uint EventSystemForeground = 0x0003;
    internal const uint EventSystemMoveSizeEnd = 0x000B;
    internal const uint EventSystemMinimizeStart = 0x0016;
    internal const uint EventSystemMinimizeEnd = 0x0017;
    internal const uint EventObjectDestroy = 0x8001;
    internal const uint EventObjectShow = 0x8002;
    internal const uint EventObjectHide = 0x8003;
    internal const uint EventObjectLocationChange = 0x800B;

    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    internal const int ObjIdWindow = 0;
    internal const int ChildIdSelf = 0;

    internal delegate void WinEventDelegate(
        nint hWinEventHook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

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

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, uint dwAttribute, out Rect pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder buffer, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder buffer, int maxCount);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint command);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint window, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint window, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(
        uint eventMin,
        uint eventMax,
        nint hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr64Native(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong32Native(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern nint SetWindowLongPtr64Native(nint hwnd, int index, nint value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong32Native(nint hwnd, int index, int value);

    private static nint GetWindowLongPtr64(nint hwnd, int index) =>
        nint.Size == 8 ? GetWindowLongPtr64Native(hwnd, index) : GetWindowLong32Native(hwnd, index);

    private static nint SetWindowLongPtr64(nint hwnd, int index, nint value) =>
        nint.Size == 8 ? SetWindowLongPtr64Native(hwnd, index, value) : SetWindowLong32Native(hwnd, index, unchecked((int)value));

    internal static EmulatorWindowSet ClassifyEmulatorWindows(
        IReadOnlyList<WindowCandidate> candidates,
        nint alreadyKnownDisplay = 0,
        string? avdNameHint = null,
        string? portHint = null)
    {
        var display = alreadyKnownDisplay;

        if (display == 0)
        {
            var hintMatches = new List<WindowCandidate>();
            var fallbackMatches = new List<WindowCandidate>();

            foreach (var c in candidates)
            {
                if (c.Handle == 0 || !c.IsVisible || c.Width < 200 || c.Height < 200)
                    continue;
                if ((c.ExStyle & WsExToolWindow) != 0)
                    continue;
                if (string.Equals(c.ClassName, "#32770", StringComparison.Ordinal))
                    continue;
                if (c.Title.Contains("Extended Controls", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (c.Width < 180 && c.Height > c.Width * 3.0)
                    continue;

                var hasHint = c.Title.Contains("Android Emulator", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrWhiteSpace(avdNameHint) && c.Title.Contains(avdNameHint, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(portHint) && c.Title.Contains(portHint, StringComparison.OrdinalIgnoreCase));

                if (hasHint)
                    hintMatches.Add(c);
                else if (c.Width >= 240 && c.Height >= 240)
                    fallbackMatches.Add(c);
            }

            var pool = hintMatches.Count > 0 ? hintMatches : fallbackMatches;
            WindowCandidate? best = null;
            long bestArea = -1;
            foreach (var c in pool)
            {
                var area = (long)c.Width * c.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    best = c;
                }
            }

            display = best?.Handle ?? 0;
        }

        var toolWindows = new List<nint>();
        foreach (var c in candidates)
        {
            if (c.Handle == 0 || c.Handle == display || !c.IsVisible || c.Width < 20 || c.Height < 20)
                continue;
            if (string.Equals(c.ClassName, "#32770", StringComparison.Ordinal))
                continue;
            if (c.Title.Contains("Extended Controls", StringComparison.OrdinalIgnoreCase)
                || c.Title.Contains("Error", StringComparison.OrdinalIgnoreCase)
                || c.Title.Contains("Warning", StringComparison.OrdinalIgnoreCase)
                || c.Title.Contains("Saving", StringComparison.OrdinalIgnoreCase))
                continue;

            var isNarrowVerticalBar = c.Width <= 160 && c.Height >= 180 && c.Height >= c.Width * 2.2;
            var isNarrowToolWindow = (c.ExStyle & WsExToolWindow) != 0
                && c.Width <= 180
                && c.Height >= 120
                && c.Height >= c.Width * 1.6
                && (string.IsNullOrWhiteSpace(c.Title)
                    || string.Equals(c.Title, "Emulator", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(c.Title, "ToolWindow", StringComparison.OrdinalIgnoreCase));

            if (isNarrowVerticalBar || isNarrowToolWindow)
                toolWindows.Add(c.Handle);
        }

        return new EmulatorWindowSet(display, toolWindows);
    }

    internal static DockLayout ComputeDockedLayout(
        WindowRect frame,
        int barWidthPx,
        WindowRect workArea,
        int overlayTopOffsetPx = 40)
    {
        var barW = Math.Max(16, barWidthPx);
        var minBand = Math.Min(160, Math.Max(1, workArea.Height));
        var rawTop = Math.Clamp(frame.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - minBand));
        var rawBottom = Math.Clamp(frame.Bottom, Math.Min(workArea.Bottom, rawTop + minBand), workArea.Bottom);
        var height = Math.Max(1, rawBottom - rawTop);

        if (frame.Right + barW <= workArea.Right)
        {
            return new DockLayout(frame.Right, rawTop, barW, height, DockSide.Right);
        }

        if (frame.Left - barW >= workArea.Left)
        {
            return new DockLayout(frame.Left - barW, rawTop, barW, height, DockSide.Left);
        }

        var overlayMinBand = Math.Min(120, Math.Max(1, workArea.Height));
        var top = Math.Min(
            Math.Max(workArea.Top, frame.Top + Math.Max(0, overlayTopOffsetPx)),
            Math.Max(workArea.Top, workArea.Bottom - overlayMinBand));
        var ovHeight = Math.Max(1, Math.Min(frame.Bottom, workArea.Bottom) - top);
        var x = Math.Max(workArea.Left, workArea.Right - barW);
        return new DockLayout(x, top, barW, ovHeight, DockSide.OverlayRight);
    }

    // emulator.exe can own the Qt windows itself or launch a QEMU child process.
    internal static EmulatorWindowSet FindWindows(
        Process launcher,
        nint alreadyKnownDisplay = 0,
        string? avdNameHint = null,
        string? portHint = null)
    {
        try
        {
            if (launcher.HasExited) return EmulatorWindowSet.Empty;

            var pids = new HashSet<int> { launcher.Id };
            foreach (var name in new[] { "qemu-system-x86_64", "qemu-system-aarch64" })
            {
                foreach (var process in Process.GetProcessesByName(name))
                {
                    using (process)
                    {
                        try
                        {
                            if (NtQueryInformationProcess(process.Handle, 0, out var info, Marshal.SizeOf<ProcessInfo>(), out _) == 0
                                && info.Parent == launcher.Id)
                            {
                                pids.Add(process.Id);
                            }
                        }
                        catch
                        {
                            // Another emulator instance may have exited concurrently.
                        }
                    }
                }
            }

            var candidates = new List<WindowCandidate>();
            var titleBuf = new StringBuilder(256);
            var classBuf = new StringBuilder(128);

            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out var pid);
                if (!pids.Contains((int)pid)) return true;

                if (!GetWindowRect(hwnd, out var rect)) return true;

                titleBuf.Clear();
                GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);

                classBuf.Clear();
                GetClassNameW(hwnd, classBuf, classBuf.Capacity);

                candidates.Add(new WindowCandidate(
                    Handle: hwnd,
                    ProcessId: (int)pid,
                    Title: titleBuf.ToString(),
                    ClassName: classBuf.ToString(),
                    Width: rect.Right - rect.Left,
                    Height: rect.Bottom - rect.Top,
                    IsVisible: IsWindowVisible(hwnd),
                    IsMinimized: IsIconic(hwnd),
                    Style: 0,
                    ExStyle: GetWindowLongPtr64(hwnd, GwlExStyle),
                    OwnerHandle: GetWindow(hwnd, GwOwner)));
                return true;
            }, 0);

            return ClassifyEmulatorWindows(candidates, alreadyKnownDisplay, avdNameHint, portHint);
        }
        catch
        {
            return EmulatorWindowSet.Empty;
        }
    }

    internal static bool IsValidWindow(nint hwnd) => hwnd != 0 && IsWindow(hwnd);

    internal static uint GetWindowProcessId(nint hwnd)
    {
        if (hwnd == 0) return 0;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    internal static bool TryGetVisibleFrameBounds(nint hwnd, out WindowRect rect)
    {
        rect = default;
        if (!IsValidWindow(hwnd)) return false;

        try
        {
            if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out var dwmRect, Marshal.SizeOf<Rect>()) == 0
                && dwmRect.Right > dwmRect.Left
                && dwmRect.Bottom > dwmRect.Top)
            {
                rect = new WindowRect(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
                return true;
            }
        }
        catch
        {
            // Fall back to GetWindowRect if DWM query is unavailable.
        }

        if (!GetWindowRect(hwnd, out var raw)) return false;
        rect = new WindowRect(raw.Left, raw.Top, raw.Right, raw.Bottom);
        return true;
    }

    internal static double GetScaleFactor(nint hwnd)
    {
        if (hwnd == 0) return 1.0;
        try
        {
            var dpi = GetDpiForWindow(hwnd);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    internal static void ApplyDockWindowStyles(nint dockHwnd)
    {
        if (!IsValidWindow(dockHwnd)) return;
        var orig = GetWindowLongPtr64(dockHwnd, GwlExStyle);
        var updated = ((orig & 0xFFFFFFFFL) & ~WsExAppWindow) | WsExToolWindow | WsExNoActivate;
        SetWindowLongPtr64(dockHwnd, GwlExStyle, unchecked((nint)updated));
        SetWindowPos(dockHwnd, 0, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
    }

    internal static nint HookProcessEvents(uint processId, WinEventDelegate callback)
    {
        if (processId == 0) return 0;
        return SetWinEventHook(
            EventSystemMoveSizeEnd,
            EventObjectLocationChange,
            0,
            callback,
            processId,
            0,
            WinEventOutOfContext | WinEventSkipOwnProcess);
    }

    internal static nint HookForegroundEvents(WinEventDelegate callback) =>
        SetWinEventHook(
            EventSystemForeground,
            EventSystemForeground,
            0,
            callback,
            0,
            0,
            WinEventOutOfContext | WinEventSkipOwnProcess);

    internal static void UnhookEvents(nint hook)
    {
        if (hook != 0)
        {
            UnhookWinEvent(hook);
        }
    }

    internal static bool Pin(nint window, bool enabled) =>
        SetWindowPos(window, enabled ? HwndTopmost : HwndNoTopmost, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate);

    internal static bool TryComputeDockSync(nint targetHwnd, nint dockHwnd, double barWidthDip, out DockLayout layout)
    {
        layout = default;
        if (!IsValidWindow(targetHwnd) || !IsWindowVisible(targetHwnd) || IsIconic(targetHwnd))
            return false;
        if (!TryGetVisibleFrameBounds(targetHwnd, out var frame) || frame.Width < 100 || frame.Height < 100)
            return false;

        var scale = GetScaleFactor(targetHwnd);
        var barWidthPx = (int)Math.Round(barWidthDip * scale);
        var overlayOffsetPx = (int)Math.Round(38 * scale);

        WindowRect workArea;
        var monitor = MonitorFromWindow(targetHwnd, MonitorDefaultToNearest);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != 0 && GetMonitorInfoW(monitor, ref info))
        {
            workArea = new WindowRect(info.Work.Left, info.Work.Top, info.Work.Right, info.Work.Bottom);
        }
        else
        {
            workArea = new WindowRect(frame.Left - barWidthPx, frame.Top, frame.Right + barWidthPx, frame.Bottom);
        }

        layout = ComputeDockedLayout(frame, barWidthPx, workArea, overlayOffsetPx);
        return true;
    }

    internal static bool ApplyDockPlacement(nint targetHwnd, nint dockHwnd, DockLayout layout, bool pinned, bool forceTopOfTarget)
    {
        if (!IsValidWindow(dockHwnd)) return false;

        var flags = SwpNoActivate;
        nint insertAfter;

        if (pinned)
        {
            insertAfter = HwndTopmost;
        }
        else
        {
            var prev = IsValidWindow(targetHwnd) ? GetWindow(targetHwnd, GwHwndPrev) : HwndTop;
            if (prev == dockHwnd)
            {
                flags |= SwpNoZOrder;
                insertAfter = HwndTop;
            }
            else if (!forceTopOfTarget && prev == HwndTop)
            {
                insertAfter = HwndTop;
            }
            else
            {
                insertAfter = prev;
            }
        }

        return SetWindowPos(dockHwnd, insertAfter, layout.X, layout.Y, layout.Width, layout.Height, flags);
    }

    internal static void SetToolWindowVisible(nint hwnd, bool visible)
    {
        if (!IsValidWindow(hwnd)) return;
        ShowWindowAsync(hwnd, visible ? SwShowNoActivate : SwHide);
    }
}
