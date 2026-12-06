using System;
using Xunit;

namespace Lumisense.Tests;

public sealed class SpringEaseTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(0.86)]
    [InlineData(0.7)]
    public void StartsAtZeroAndEndsAtOne(double damping)
    {
        var ease = new SpringEase(damping);

        Assert.Equal(0, ease.Ease(0), 6);
        Assert.Equal(1, ease.Ease(1), 6);
    }

    [Fact]
    public void CriticallyDamped_NeverOvershootsAndOnlyRises()
    {
        var ease = new SpringEase(1.0);

        double previous = 0;
        for (int i = 1; i <= 200; i++)
        {
            double value = ease.Ease(i / 200.0);
            Assert.InRange(value, previous - 1e-9, 1 + 1e-9);
            previous = value;
        }
    }

    [Fact]
    public void Underdamped_OvershootsMoreWhenLessDamped()
    {
        static double Peak(SpringEase ease)
        {
            double peak = 0;
            for (int i = 0; i <= 400; i++) peak = Math.Max(peak, ease.Ease(i / 400.0));
            return peak;
        }

        double snappy = Peak(new SpringEase(0.86)), bouncy = Peak(new SpringEase(0.7));

        Assert.InRange(snappy, 1.0, 1.02);
        Assert.True(bouncy > snappy);
        Assert.InRange(bouncy, 1.02, 1.1);
    }
}
