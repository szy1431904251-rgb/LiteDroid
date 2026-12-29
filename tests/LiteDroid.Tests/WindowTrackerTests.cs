using LiteDroid.Services;
using Xunit;

namespace LiteDroid.Tests;

public sealed class WindowTrackerTests
{
    private static WindowCandidate Candidate(
        nint handle,
        string title,
        string className,
        int width,
        int height,
        bool isVisible = true,
        long exStyle = 0,
        long style = 0) =>
        new(handle, 1234, title, className, width, height, isVisible, false, style, exStyle, 0);

    [Fact]
    public void ClassifyEmulatorWindows_IdentifiesDisplayAndNarrowToolWindow()
    {
        var candidates = new[]
        {
            Candidate(101, "Android Emulator - PlayPhone:5554", "Qt653QWindowIcon", 460, 840),
            Candidate(102, "Emulator", "Qt653QWindowToolSaveBits", 46, 480, exStyle: WindowTracker.WsExToolWindow),
            Candidate(103, "Extended Controls - PlayPhone:5554", "Qt653QWindowIcon", 760, 560),
            Candidate(104, "", "Qt653QWindowIcon", 0, 0, isVisible: false),
        };

        var result = WindowTracker.ClassifyEmulatorWindows(candidates, avdNameHint: "PlayPhone", portHint: "5554");

        Assert.Equal((nint)101, result.DisplayWindow);
        Assert.Equal(new nint[] { 102 }, result.ToolWindows);
    }

    [Fact]
    public void ClassifyEmulatorWindows_HandlesHighDpiToolWindow()
    {
        var candidates = new[]
        {
            Candidate(201, "Android Emulator - PlayPhone:5556", "Qt653QWindowIcon", 920, 1680),
            Candidate(202, "", "Qt653QWindowToolSaveBits", 92, 960, exStyle: WindowTracker.WsExToolWindow),
        };

        var result = WindowTracker.ClassifyEmulatorWindows(candidates, avdNameHint: "PlayPhone", portHint: "5556");

        Assert.Equal((nint)201, result.DisplayWindow);
        Assert.Equal(new nint[] { 202 }, result.ToolWindows);
    }

    [Fact]
    public void ClassifyEmulatorWindows_KeepsAlreadyKnownDisplayAndFindsNewToolWindow()
    {
        var candidates = new[]
        {
            Candidate(302, "ToolWindow", "Qt653QWindowToolSaveBits", 48, 520, exStyle: WindowTracker.WsExToolWindow),
            Candidate(303, "Extended Controls", "Qt653QWindowIcon", 760, 560),
        };

        var result = WindowTracker.ClassifyEmulatorWindows(candidates, alreadyKnownDisplay: 301);

        Assert.Equal((nint)301, result.DisplayWindow);
        Assert.Equal(new nint[] { 302 }, result.ToolWindows);
    }

    [Fact]
    public void ClassifyEmulatorWindows_IgnoresDialogsAndZeroSizeOrHiddenHelpers()
    {
        var candidates = new[]
        {
            Candidate(401, "Extended Controls", "Qt653QWindowIcon", 760, 560),
            Candidate(402, "Saving state", "Qt653QWindowIcon", 380, 120),
            Candidate(403, "Error", "#32770", 420, 260),
            Candidate(404, "Warning", "#32770", 80, 300),
            Candidate(405, "", "Qt653QWindowIcon", 46, 480, isVisible: false),
            Candidate(406, "", "Qt653QWindowIcon", 0, 0, isVisible: true),
            Candidate(407, "Android Emulator - PlayPhone:5554", "Qt653QWindowIcon", 460, 840),
        };

        var result = WindowTracker.ClassifyEmulatorWindows(candidates, avdNameHint: "PlayPhone", portHint: "5554");

        Assert.Equal((nint)407, result.DisplayWindow);
        Assert.Empty(result.ToolWindows);
    }

    [Fact]
    public void ComputeDockedLayout_WeldsFlushToRightWithExactFrameHeight()
    {
        var layout = WindowTracker.ComputeDockedLayout(
            frame: new WindowRect(100, 80, 560, 900),
            barWidthPx: 58,
            workArea: new WindowRect(0, 0, 1920, 1040));

        Assert.Equal(DockSide.Right, layout.Side);
        Assert.Equal(560, layout.X);
        Assert.Equal(80, layout.Y);
        Assert.Equal(58, layout.Width);
        Assert.Equal(820, layout.Height);
    }

    [Fact]
    public void ComputeDockedLayout_FlipsFlushToLeftNearRightEdge()
    {
        var layout = WindowTracker.ComputeDockedLayout(
            frame: new WindowRect(1420, 100, 1900, 920),
            barWidthPx: 58,
            workArea: new WindowRect(0, 0, 1920, 1040));

        Assert.Equal(DockSide.Left, layout.Side);
        Assert.Equal(1362, layout.X);
        Assert.Equal(100, layout.Y);
        Assert.Equal(58, layout.Width);
        Assert.Equal(820, layout.Height);
    }

    [Fact]
    public void ComputeDockedLayout_UsesOverlayRightOffsetBelowTitlebarWhenMaximized()
    {
        var layout = WindowTracker.ComputeDockedLayout(
            frame: new WindowRect(0, 0, 1920, 1040),
            barWidthPx: 58,
            workArea: new WindowRect(0, 0, 1920, 1040),
            overlayTopOffsetPx: 48);

        Assert.Equal(DockSide.OverlayRight, layout.Side);
        Assert.Equal(1862, layout.X);
        Assert.Equal(48, layout.Y);
        Assert.Equal(58, layout.Width);
        Assert.Equal(992, layout.Height);
    }

    [Fact]
    public void ComputeDockedLayout_ClampsVerticallyWhenPartiallyOffScreen()
    {
        var topLayout = WindowTracker.ComputeDockedLayout(
            frame: new WindowRect(200, -40, 660, 760),
            barWidthPx: 46,
            workArea: new WindowRect(0, 0, 1920, 1040));
        Assert.Equal(0, topLayout.Y);
        Assert.Equal(760, topLayout.Height);

        var bottomLayout = WindowTracker.ComputeDockedLayout(
            frame: new WindowRect(200, 980, 660, 1780),
            barWidthPx: 46,
            workArea: new WindowRect(0, 0, 1920, 1040));
        Assert.Equal(880, bottomLayout.Y);
        Assert.Equal(160, bottomLayout.Height);
    }
}
