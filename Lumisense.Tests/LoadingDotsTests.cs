using Xunit;

namespace Lumisense.Tests;

public sealed class LoadingDotsTests
{
    [Theory]
    [InlineData(48, 20)]
    [InlineData(26, 14)]
    [InlineData(10, 40)]
    public void RowAndJumpFitInsideTheElement(double width, double height)
    {
        double diameter = LoadingDots.DiameterFor(width, height);

        Assert.True(diameter * 4.3 <= width + 1e-9);
        Assert.True(diameter * 1.6 <= height + 1e-9);
    }

    [Fact]
    public void DotsJumpOneAfterAnother()
    {
        double peak = LoadingDots.CycleSeconds / 4;

        Assert.Equal(1, LoadingDots.LiftAt(peak, 0), 6);
        Assert.True(LoadingDots.LiftAt(peak, 1) < LoadingDots.LiftAt(peak, 0));
        Assert.True(LoadingDots.LiftAt(peak, 2) < LoadingDots.LiftAt(peak, 1));
    }

    [Fact]
    public void DotNeverSinksBelowItsRestingPlace()
    {
        for (double t = 0; t < LoadingDots.CycleSeconds * 2; t += 0.01)
            Assert.InRange(LoadingDots.LiftAt(t, 1), 0, 1);
    }
}
