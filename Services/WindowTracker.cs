using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LiteDroid.Services;

internal readonly record struct WindowRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

internal readonly record struct SavedWindowState(long Style, long ExStyle, WindowRect Rect);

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
    internal const int GwlStyle = -16;
    internal const int GwlExStyle = -20;
    private const uint GwOwner = 4;

    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const int SwRestore = 9;

    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpAsyncWindowPos = 0x4000;

    internal const long WsPopup = 0x80000000L;
    internal const long WsChild = 0x40000000L;
    internal const long WsMinimize = 0x20000000L;
    internal const long WsVisible = 0x10000000L;
    internal const long WsClipSiblings = 0x04000000L;
    internal const long WsClipChildren = 0x02000000L;
    internal const long WsMaximize = 0x01000000L;
    internal const long WsCaption = 0x00C00000L;
    internal const long WsBorder = 0x00800000L;
    internal const long WsDlgFrame = 0x00400000L;
    internal const long WsSysMenu = 0x00080000L;
    internal const long WsThickFrame = 0x00040000L;
    internal const long WsMinimizeBox = 0x00020000L;
    internal const long WsMaximizeBox = 0x00010000L;

    internal const long WsExDlgModalFrame = 0x00000001L;
    internal const long WsExTopmost = 0x00000008L;
    internal const long WsExToolWindow = 0x00000080L;
    internal const long WsExWindowEdge = 0x00000100L;
    internal const long WsExClientEdge = 0x00000200L;
    internal const long WsExStaticEdge = 0x00020000L;
    internal const long WsExAppWindow = 0x00040000L;

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Status, Peb, Affinity, Priority, Pid, Parent;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(nint handle, int type, out ProcessInfo info, int size, out int length);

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
    private static extern bool GetClientRect(nint window, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetParent(nint child, nint newParent);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(nint window, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);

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

    internal static long ComputeEmbeddedStyle(long originalStyle)
    {
        const long removeMask = WsPopup | WsCaption | WsBorder | WsDlgFrame | WsSysMenu |
                                WsThickFrame | WsMinimizeBox | WsMaximizeBox | WsMinimize | WsMaximize;
        const long addMask = WsChild | WsVisible | WsClipSiblings | WsClipChildren;
        return ((originalStyle & 0xFFFFFFFFL) & ~removeMask) | addMask;
    }

    internal static long ComputeEmbeddedExStyle(long originalExStyle)
    {
        const long removeMask = WsExDlgModalFrame | WsExTopmost | WsExToolWindow |
                                WsExWindowEdge | WsExClientEdge | WsExStaticEdge | WsExAppWindow;
        return (originalExStyle & 0xFFFFFFFFL) & ~removeMask;
    }

    internal static EmulatorWindowSet ClassifyEmulatorWindows(
        IReadOnlyList<WindowCandidate> candidates,
        nint alreadyEmbeddedDisplay = 0,
        string? avdNameHint = null,
        string? portHint = null)
    {
        var display = alreadyEmbeddedDisplay;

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

    internal static (double WidthDip, double HeightDip) ComputeInitialHostSize(
        int lcdWidth,
        int lcdHeight,
        double workWidthDip,
        double workHeightDip,
        double toolbarWidthDip = 48,
        double footerHeightDip = 28,
        double chromeWidthDip = 16,
        double chromeHeightDip = 40)
    {
        if (lcdWidth <= 0) lcdWidth = 1080;
        if (lcdHeight <= 0) lcdHeight = 1920;
        if (workWidthDip <= 0) workWidthDip = 1280;
        if (workHeightDip <= 0) workHeightDip = 720;

        var maxVpW = Math.Max(260, workWidthDip * 0.85 - toolbarWidthDip - chromeWidthDip);
        var maxVpH = Math.Max(360, workHeightDip * 0.86 - footerHeightDip - chromeHeightDip);
        var aspect = (double)lcdWidth / lcdHeight;

        double vpW;
        double vpH;
        if (lcdHeight >= lcdWidth)
        {
            vpH = Math.Min(maxVpH, 760);
            vpW = vpH * aspect;
            if (vpW > maxVpW)
            {
                vpW = maxVpW;
                vpH = vpW / aspect;
            }
        }
        else
        {
            vpW = Math.Min(maxVpW, 960);
            vpH = vpW / aspect;
            if (vpH > maxVpH)
            {
                vpH = maxVpH;
                vpW = vpH * aspect;
            }
        }

        var totalWidth = Math.Min(workWidthDip, Math.Round(vpW + toolbarWidthDip + chromeWidthDip));
        var totalHeight = Math.Min(workHeightDip, Math.Round(vpH + footerHeightDip + chromeHeightDip));
        return (totalWidth, totalHeight);
    }

    // emulator.exe can own the Qt windows itself or launch a QEMU child process.
    internal static EmulatorWindowSet FindWindows(
        Process launcher,
        nint alreadyEmbeddedDisplay = 0,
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
                    Style: GetWindowLongPtr64(hwnd, GwlStyle),
                    ExStyle: GetWindowLongPtr64(hwnd, GwlExStyle),
                    OwnerHandle: GetWindow(hwnd, GwOwner)));
                return true;
            }, 0);

            return ClassifyEmulatorWindows(candidates, alreadyEmbeddedDisplay, avdNameHint, portHint);
        }
        catch
        {
            return EmulatorWindowSet.Empty;
        }
    }

    internal static bool IsValidWindow(nint hwnd) => hwnd != 0 && IsWindow(hwnd);

    internal static bool TryGetClientSize(nint hwnd, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!IsValidWindow(hwnd) || !GetClientRect(hwnd, out var rect)) return false;
        width = rect.Right - rect.Left;
        height = rect.Bottom - rect.Top;
        return width > 0 && height > 0;
    }

    internal static bool TryGetWindowRect(nint hwnd, out WindowRect rect)
    {
        rect = default;
        if (!IsValidWindow(hwnd) || !GetWindowRect(hwnd, out var raw)) return false;
        rect = new WindowRect(raw.Left, raw.Top, raw.Right, raw.Bottom);
        return true;
    }

    internal static bool EmbedWindow(nint childHwnd, nint containerHwnd, int width, int height, out SavedWindowState saved)
    {
        saved = default;
        if (!IsValidWindow(childHwnd) || !IsValidWindow(containerHwnd)) return false;

        var origStyle = GetWindowLongPtr64(childHwnd, GwlStyle);
        var origExStyle = GetWindowLongPtr64(childHwnd, GwlExStyle);
        GetWindowRect(childHwnd, out var rawRect);
        saved = new SavedWindowState(origStyle, origExStyle, new WindowRect(rawRect.Left, rawRect.Top, rawRect.Right, rawRect.Bottom));

        if (IsIconic(childHwnd))
        {
            ShowWindowAsync(childHwnd, SwRestore);
        }

        // Convert to WS_CHILD and strip top-level frame styles before SetParent (per MSDN).
        SetWindowLongPtr64(childHwnd, GwlStyle, unchecked((nint)ComputeEmbeddedStyle(origStyle)));
        SetWindowLongPtr64(childHwnd, GwlExStyle, unchecked((nint)ComputeEmbeddedExStyle(origExStyle)));

        Marshal.SetLastPInvokeError(0);
        var prevParent = SetParent(childHwnd, containerHwnd);
        if (prevParent == 0 && Marshal.GetLastWin32Error() != 0)
        {
            SetWindowLongPtr64(childHwnd, GwlStyle, unchecked((nint)(origStyle & 0xFFFFFFFFL)));
            SetWindowLongPtr64(childHwnd, GwlExStyle, unchecked((nint)(origExStyle & 0xFFFFFFFFL)));
            return false;
        }

        SetWindowPos(
            childHwnd,
            0,
            0,
            0,
            Math.Max(1, width),
            Math.Max(1, height),
            SwpFrameChanged | SwpNoZOrder | SwpNoActivate | SwpShowWindow | SwpAsyncWindowPos);
        return true;
    }

    internal static void ResizeEmbedded(nint childHwnd, int width, int height)
    {
        if (!IsValidWindow(childHwnd) || width <= 0 || height <= 0) return;
        SetWindowPos(
            childHwnd,
            0,
            0,
            0,
            width,
            height,
            SwpNoZOrder | SwpNoActivate | SwpAsyncWindowPos);
    }

    internal static void DetachWindow(nint childHwnd, SavedWindowState saved, WindowRect? targetScreenRect = null)
    {
        if (!IsValidWindow(childHwnd)) return;

        SetParent(childHwnd, 0);
        SetWindowLongPtr64(childHwnd, GwlStyle, unchecked((nint)(saved.Style & 0xFFFFFFFFL)));
        SetWindowLongPtr64(childHwnd, GwlExStyle, unchecked((nint)(saved.ExStyle & 0xFFFFFFFFL)));

        var rect = targetScreenRect is { Width: >= 200, Height: >= 200 } target
            ? target
            : saved.Rect;
        SetWindowPos(
            childHwnd,
            0,
            rect.Left,
            rect.Top,
            Math.Max(320, rect.Width),
            Math.Max(320, rect.Height),
            SwpFrameChanged | SwpNoZOrder | SwpShowWindow | SwpAsyncWindowPos);
    }

    internal static void HideAndDetachForShutdown(nint childHwnd)
    {
        if (!IsValidWindow(childHwnd)) return;
        ShowWindowAsync(childHwnd, SwHide);
        SetParent(childHwnd, 0);
    }

    internal static void SetToolWindowVisible(nint hwnd, bool visible)
    {
        if (!IsValidWindow(hwnd)) return;
        ShowWindowAsync(hwnd, visible ? SwShowNoActivate : SwHide);
    }
}
