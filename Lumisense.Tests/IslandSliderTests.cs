using Xunit;

namespace Lumisense.Tests;

public sealed class IslandSliderTests
{
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.05)]
    [InlineData(1.3125)]
    [InlineData(1.8)]
    public void TrackCoversAWholeNumberOfPixels(double pixelsPerUnit)
    {
        double pixels = IslandSlider.SnappedThickness(4, pixelsPerUnit) * pixelsPerUnit;

        Assert.Equal(Math.Round(pixels), pixels, 9);
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.05)]
    [InlineData(1.3125)]
    [InlineData(1.8)]
    public void KnobIsCentredOnTheTrackInWholePixels(double pixelsPerUnit)
    {
        double track = IslandSlider.SnappedThickness(4, pixelsPerUnit) * pixelsPerUnit;
        double knob = IslandSlider.SnappedDiameter(12, 4, pixelsPerUnit) * pixelsPerUnit;
        double side = (knob - track) / 2;

        Assert.Equal(Math.Round(side), side, 9);
        Assert.InRange(knob, 12 * pixelsPerUnit - 1.000001, 12 * pixelsPerUnit + 1.000001);
    }
}
