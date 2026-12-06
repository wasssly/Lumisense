using Xunit;

namespace Lumisense.Tests;

public sealed class LevelSmootherTests
{
    [Fact]
    public void Rising_IsMonotonicReachesTargetAndComesToRest()
    {
        var smoother = new LevelSmoother(1, 0.03, 0.17);
        smoother.Targets[0] = 1;

        double previous = 0;
        bool moving = true;
        for (int i = 0; i < 200 && moving; i++)
        {
            moving = smoother.Advance(0.016);
            Assert.InRange(smoother.Levels[0], previous, 1.0);
            previous = smoother.Levels[0];
        }

        Assert.False(moving);
        Assert.Equal(1.0, smoother.Levels[0]);
    }

    [Fact]
    public void Falling_IsSlowerThanRising()
    {
        var rising = new LevelSmoother(1, 0.03, 0.17);
        rising.Targets[0] = 1;
        var falling = new LevelSmoother(1, 0.03, 0.17);
        falling.Levels[0] = 1;

        for (int i = 0; i < 5; i++)
        {
            rising.Advance(0.016);
            falling.Advance(0.016);
        }

        Assert.True(rising.Levels[0] > 1 - falling.Levels[0]);
    }

    [Fact]
    public void Result_DoesNotDependOnFrameRate()
    {
        var coarse = new LevelSmoother(1, 0.03, 0.17);
        var fine = new LevelSmoother(1, 0.03, 0.17);
        coarse.Targets[0] = fine.Targets[0] = 1;

        coarse.Advance(0.04);
        for (int i = 0; i < 4; i++) fine.Advance(0.01);

        Assert.Equal(coarse.Levels[0], fine.Levels[0], 9);
    }
}
