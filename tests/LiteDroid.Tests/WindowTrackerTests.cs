using LiteDroid.Services;
using Xunit;

namespace LiteDroid.Tests;

public sealed class WindowTrackerTests
{
    [Fact]
    public void ComputeDockPosition_DocksOnRightWhenSpaceAvailable()
    {
        var (x, y) = WindowTracker.ComputeDockPosition(
            targetLeft: 100, targetTop: 80, targetRight: 600,
            barWidth: 46, barHeight: 500,
            workLeft: 0, workTop: 0, workRight: 1920, workBottom: 1040);

        Assert.Equal(600, x);
        Assert.Equal(80, y);
    }

    [Fact]
    public void ComputeDockPosition_FlipsToLeftNearRightScreenEdge()
    {
        var (x, y) = WindowTracker.ComputeDockPosition(
            targetLeft: 1400, targetTop: 100, targetRight: 1900,
            barWidth: 46, barHeight: 500,
            workLeft: 0, workTop: 0, workRight: 1920, workBottom: 1040);

        Assert.Equal(1354, x);
        Assert.Equal(100, y);
    }

    [Fact]
    public void ComputeDockPosition_ClampsInsideRightEdgeWhenMaximized()
    {
        var (x, y) = WindowTracker.ComputeDockPosition(
            targetLeft: 0, targetTop: 0, targetRight: 1920,
            barWidth: 46, barHeight: 500,
            workLeft: 0, workTop: 0, workRight: 1920, workBottom: 1040);

        Assert.Equal(1874, x);
        Assert.Equal(0, y);
    }

    [Fact]
    public void ComputeDockPosition_ClampsVerticallyToWorkArea()
    {
        var (_, yTop) = WindowTracker.ComputeDockPosition(
            targetLeft: 100, targetTop: -30, targetRight: 600,
            barWidth: 46, barHeight: 500,
            workLeft: 0, workTop: 0, workRight: 1920, workBottom: 1040);
        Assert.Equal(0, yTop);

        var (_, yBottom) = WindowTracker.ComputeDockPosition(
            targetLeft: 100, targetTop: 800, targetRight: 600,
            barWidth: 46, barHeight: 500,
            workLeft: 0, workTop: 0, workRight: 1920, workBottom: 1040);
        Assert.Equal(540, yBottom);
    }
}
