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
    public void ClassifyEmulatorWindows_KeepsAlreadyEmbeddedDisplayAndFindsNewToolWindow()
    {
        var candidates = new[]
        {
            Candidate(302, "ToolWindow", "Qt653QWindowToolSaveBits", 48, 520, exStyle: WindowTracker.WsExToolWindow),
            Candidate(303, "Extended Controls", "Qt653QWindowIcon", 760, 560),
        };

        var result = WindowTracker.ClassifyEmulatorWindows(candidates, alreadyEmbeddedDisplay: 301);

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
    public void ComputeEmbeddedStyle_StripsTopLevelFrameAndAddsChildFlags()
    {
        var original = WindowTracker.WsPopup | WindowTracker.WsCaption | WindowTracker.WsThickFrame |
                       WindowTracker.WsSysMenu | WindowTracker.WsMinimizeBox | WindowTracker.WsMaximizeBox |
                       WindowTracker.WsBorder | WindowTracker.WsDlgFrame | WindowTracker.WsMaximize;

        var embedded = WindowTracker.ComputeEmbeddedStyle(original);

        Assert.Equal(0, embedded & WindowTracker.WsPopup);
        Assert.Equal(0, embedded & WindowTracker.WsCaption);
        Assert.Equal(0, embedded & WindowTracker.WsThickFrame);
        Assert.Equal(0, embedded & WindowTracker.WsSysMenu);
        Assert.Equal(0, embedded & WindowTracker.WsMinimizeBox);
        Assert.Equal(0, embedded & WindowTracker.WsMaximizeBox);
        Assert.Equal(0, embedded & WindowTracker.WsBorder);
        Assert.Equal(0, embedded & WindowTracker.WsDlgFrame);
        Assert.Equal(0, embedded & WindowTracker.WsMaximize);
        Assert.NotEqual(0, embedded & WindowTracker.WsChild);
        Assert.NotEqual(0, embedded & WindowTracker.WsVisible);
        Assert.NotEqual(0, embedded & WindowTracker.WsClipSiblings);
        Assert.NotEqual(0, embedded & WindowTracker.WsClipChildren);
    }

    [Fact]
    public void ComputeEmbeddedExStyle_StripsTopLevelExtendedFlags()
    {
        var original = WindowTracker.WsExAppWindow | WindowTracker.WsExToolWindow | WindowTracker.WsExWindowEdge |
                       WindowTracker.WsExClientEdge | WindowTracker.WsExTopmost | WindowTracker.WsExDlgModalFrame |
                       WindowTracker.WsExStaticEdge;

        var embedded = WindowTracker.ComputeEmbeddedExStyle(original);

        Assert.Equal(0, embedded & WindowTracker.WsExAppWindow);
        Assert.Equal(0, embedded & WindowTracker.WsExToolWindow);
        Assert.Equal(0, embedded & WindowTracker.WsExWindowEdge);
        Assert.Equal(0, embedded & WindowTracker.WsExClientEdge);
        Assert.Equal(0, embedded & WindowTracker.WsExTopmost);
        Assert.Equal(0, embedded & WindowTracker.WsExDlgModalFrame);
        Assert.Equal(0, embedded & WindowTracker.WsExStaticEdge);
    }

    [Fact]
    public void ComputeInitialHostSize_PortraitFitsInside125PercentLaptopWorkArea()
    {
        var (w, h) = WindowTracker.ComputeInitialHostSize(1080, 1920, 1536, 825);

        Assert.InRange(w, 340, 1536);
        Assert.InRange(h, 460, 825);
        Assert.True(h > w);
    }

    [Fact]
    public void ComputeInitialHostSize_LandscapeFitsInside125PercentLaptopWorkArea()
    {
        var (w, h) = WindowTracker.ComputeInitialHostSize(1920, 1080, 1536, 825);

        Assert.InRange(w, 460, 1536);
        Assert.InRange(h, 340, 825);
        Assert.True(w > h);
    }

    [Fact]
    public void ComputeInitialHostSize_ClampsToSmallMonitor()
    {
        var (w, h) = WindowTracker.ComputeInitialHostSize(1080, 1920, 800, 600);

        Assert.InRange(w, 1, 800);
        Assert.InRange(h, 1, 600);
    }
}
