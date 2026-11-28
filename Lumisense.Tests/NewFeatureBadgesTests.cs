using Xunit;

namespace Lumisense.Tests;

public class NewFeatureBadgesTests
{
    [Theory]
    [InlineData("1.24.0", "1.24.0", true)]
    [InlineData("1.24.0", "1.24.9", true)]
    [InlineData("1.24.0", "1.25.3", true)]
    [InlineData("1.24.0", "1.26.0", false)]
    [InlineData("1.24.0", "2.0.0", false)]
    [InlineData("1.25.0", "1.24.0", true)]
    [InlineData("garbage", "1.24.0", false)]
    [InlineData("1.24.0", "garbage", false)]
    public void IsWithinWindow_ShowsBadgeOnlyForTheIntroducingAndNextMinorVersion(string introduced, string current, bool expected)
    {
        Assert.Equal(expected, NewFeatureBadges.IsWithinWindow(introduced, current));
    }

    [Fact]
    public void IsActive_HidesDismissedAndUnknownKeys()
    {
        Assert.True(NewFeatureBadges.IsActive("IslandMoveKey", new List<string>(), "1.24.0"));
        Assert.False(NewFeatureBadges.IsActive("IslandMoveKey", new List<string> { "IslandMoveKey" }, "1.24.0"));
        Assert.False(NewFeatureBadges.IsActive("NoSuchSetting", new List<string>(), "1.24.0"));
        Assert.True(NewFeatureBadges.IsActive("IslandMoveKey", null, "1.25.0"));
        Assert.False(NewFeatureBadges.IsActive("IslandMoveKey", null, "1.27.0"));
    }
}
