using Xunit;

namespace Lumisense.Tests;

public sealed class LevelSpringsTests
{
    [Fact]
    public void Rising_ReachesTargetWithoutOvershootAndComesToRest()
    {
        var springs = new LevelSprings(1, 0.02, 0.1);
        springs.Targets[0] = 1;

        double previous = 0;
        bool moving = true;
        for (int i = 0; i < 200; i++)
        {
            moving = springs.Advance(0.01);
            Assert.InRange(springs.Levels[0], previous, 1.0);
            previous = springs.Levels[0];
        }

        Assert.False(moving);
        Assert.Equal(1.0, springs.Levels[0]);
    }

    [Fact]
    public void Falling_IsSlowerThanRising()
    {
        var rising = new LevelSprings(1, 0.02, 0.1);
        rising.Targets[0] = 1;
        var falling = new LevelSprings(1, 0.02, 0.1);
        falling.Levels[0] = 1;

        for (int i = 0; i < 10; i++)
        {
            rising.Advance(0.01);
            falling.Advance(0.01);
        }

        Assert.True(rising.Levels[0] > 1 - falling.Levels[0]);
    }

    [Fact]
    public void Reset_ClearsLevelsAndTargets()
    {
        var springs = new LevelSprings(3, 0.02, 0.1);
        springs.Targets[1] = 1;
        springs.Advance(0.05);

        springs.Reset();

        Assert.All(springs.Levels, level => Assert.Equal(0.0, level));
        Assert.All(springs.Targets, target => Assert.Equal(0.0, target));
    }
}
