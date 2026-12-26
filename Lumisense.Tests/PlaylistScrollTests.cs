using Xunit;

namespace Lumisense.Tests;

public sealed class PlaylistScrollTests
{
    [Theory]
    [InlineData(0, 20, 0)]
    [InlineData(300, 30, 200)]
    [InlineData(300, 130, 300)]
    [InlineData(300, 230, 400)]
    [InlineData(700, 260, 700)]
    public void CenteredOffset_RespectsViewportAndListBounds(double offset, double rowTop, double expected)
    {
        Assert.Equal(expected, MainWindow.CenteredPlaylistOffset(offset, rowTop, 40, 300, 700));
    }
}
