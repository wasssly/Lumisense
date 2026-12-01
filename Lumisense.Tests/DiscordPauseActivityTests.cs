using Xunit;

namespace Lumisense.Tests;

public sealed class DiscordPauseActivityTests
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void ActivityIsHiddenOnPauseUnlessEnabled(bool isPlaying, bool showWhenPaused, bool expected)
    {
        var settings = new AppSettings { DiscordRichPresenceShowWhenPaused = showWhenPaused };

        Assert.Equal(expected, DiscordRichPresenceManager.ShouldShowActivity(settings, isPlaying));
    }
}
