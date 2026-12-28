using System.Windows.Controls;
using Xunit;

namespace Lumisense.Tests;

public sealed class WordRollLayerTests
{
    [Theory]
    [InlineData("🎧")]
    [InlineData("и\u0306")]
    [InlineData("👩‍🎤")]
    [InlineData("A")]
    public void Fit_TruncatesAtTextElementBoundary(string first) => StaThread.Run(() =>
    {
        var source = new TextBlock { FontSize = 18 };
        double Width(string text)
        {
            source.Text = text;
            source.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            return source.DesiredSize.Width;
        }

        string title = first + "WWWW";
        double available = Width(first) + Width("…");
        Assert.Equal(first + "…", WordRollLayer.Fit(title, source, available));
        Assert.Equal(first, WordRollLayer.Fit(first, source, Width(first)));
        Assert.Null(WordRollLayer.Fit(title, source, 1));
    });

    [Fact]
    public void Fit_DoesNotReserveEllipsisWhenEntireTitleFits() => StaThread.Run(() =>
    {
        // WPF может подобрать другой шрифт для эмодзи. Измеряем строку в том же шрифте, что и при перекате.
        var source = new TextBlock { Text = "🎧🎧", FontSize = 18, FontFamily = new System.Windows.Media.FontFamily("Segoe UI Emoji") };
        source.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.Equal("🎧🎧", WordRollLayer.Fit(source.Text, source, source.DesiredSize.Width));
    });
}
