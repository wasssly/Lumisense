using Xunit;

namespace Lumisense.Tests;

public sealed class DiscordPauseActivityTests
{
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "https://example.com/cover.jpg")]
    public void CardAndCompactStatusShareUnbrandedTitle(bool playing, string? cover)
    {
        var settings = new AppSettings { DiscordRichPresenceShowTrackInfo = true };
        var presence = DiscordRichPresenceManager.BuildPresence(settings, "Нойман", "Cakeboy", playing, 0, 60, cover);
        Assert.Equal(DiscordRPC.StatusDisplayType.Details, presence.StatusDisplay);
        Assert.Equal("Нойман", presence.Details);
        Assert.Equal(playing ? "Cakeboy" : "Cakeboy · На паузе", presence.State);
    }

    [Fact]
    public void HiddenTrackKeepsGenericStatus()
    {
        var settings = new AppSettings { DiscordRichPresenceShowTrackInfo = false };
        var presence = DiscordRichPresenceManager.BuildPresence(settings, "Бездна", "Артист", false, 0, 60, null);
        Assert.Equal(DiscordRPC.StatusDisplayType.Name, presence.StatusDisplay);
        Assert.Equal("Lumisense", presence.Details);
        Assert.Equal("На паузе", presence.State);
    }

    [Fact]
    public void LongUnicodeMetadataKeepsPauseSuffixAndWholeCharacters()
    {
        var settings = new AppSettings { DiscordRichPresenceShowTrackInfo = true };
        string value = new string('Я', 57) + "🎧🎧🎧🎧";
        var presence = DiscordRichPresenceManager.BuildPresence(settings, value, value, false, 0, 60, null);
        Assert.Equal(new string('Я', 57) + "🎧🎧🎧", presence.Details);
        Assert.EndsWith(" · На паузе", presence.State);
        Assert.DoesNotContain("�", presence.State);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(presence.State!) <= 128);
    }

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
