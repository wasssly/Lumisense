using System.Windows;
using Xunit;
using Point = System.Windows.Point;

namespace Lumisense.Tests;

public sealed class IslandOutlineTests
{
    [Theory]
    [InlineData(200, 48, 24)]
    [InlineData(420, 184, 38)]
    [InlineData(210, 34, 17)]
    public void Outline_FillsTheRectangleAndKeepsCornersRounded(double width, double height, double radius)
    {
        var rect = new Rect(0, 0, width, height);

        var outline = IslandOutline.Create(rect, radius);

        Assert.Equal(width, outline.Bounds.Width, 1);
        Assert.Equal(height, outline.Bounds.Height, 1);
        Assert.True(outline.FillContains(new Point(width / 2, height / 2)));
        Assert.False(outline.FillContains(new Point(0.5, 0.5)));
        Assert.False(outline.FillContains(new Point(width - 0.5, height - 0.5)));
    }

    [Fact]
    public void Outline_StartingAtTopCenterIsTheSameShape()
    {
        var rect = new Rect(0, 0, 300, 60);

        var plain = IslandOutline.Create(rect, 30);
        var fromCenter = IslandOutline.Create(rect, 30, fromTopCenter: true);

        Assert.Equal(plain.Bounds.Width, fromCenter.Bounds.Width, 3);
        Assert.Equal(plain.Bounds.Height, fromCenter.Bounds.Height, 3);
        Assert.Equal(plain.GetArea(), fromCenter.GetArea(), 3);
    }

    [Fact]
    public void Outline_WithoutRoundingIsAPlainRectangle()
    {
        var outline = IslandOutline.Create(new Rect(0, 0, 100, 40), 0);

        Assert.True(outline.FillContains(new Point(0.5, 0.5)));
    }
}
