using Xunit;
using POE2Overlay.App;

namespace POE2Overlay.Tests;

public class FramePacerTests
{
    [Fact]
    public void KeepsTheBeatWhenAWaitEndsLate()
    {
        var (late, due) = FramePacer.Next(due: 100, now: 104, budgetMs: 10);
        Assert.Equal(0, late); Assert.Equal(110, due);
    }

    [Fact]
    public void ALateFrameStartsANewBeat()
    {
        var (late, due) = FramePacer.Next(due: 100, now: 135, budgetMs: 10);
        Assert.Equal(25, late); Assert.Equal(135, due);
    }

    [Fact]
    public void AFasterPaceCountsAtOnce()
    {
        var (_, due) = FramePacer.Next(due: 133, now: 101, budgetMs: 5);        // was idle at 30 a second, the game comes to the front
        Assert.Equal(106, due);
    }

    [Fact]
    public void TheFirstFrameIsNotLate() => Assert.Equal(0, FramePacer.Next(due: 0, now: 5000, budgetMs: 10).Late);
}
