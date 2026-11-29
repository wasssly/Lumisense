using Xunit;

namespace Lumisense.Tests;

public class CardAppearanceTests
{
    [Theory]
    [InlineData("Glass", "Glass")]
    [InlineData("Miuix", "Default")]
    [InlineData("Tiles", "Default")]
    [InlineData("Depth", "Depth")]
    [InlineData("Default", "Default")]
    [InlineData("Neon", "Default")]
    [InlineData(null, "Default")]
    public void Apply_KeepsKnownKindsAndFallsBackToDefault(string? style, string expected)
    {
        CardAppearance.Instance.Apply(style);

        Assert.Equal(expected, CardAppearance.Instance.Kind);
        CardAppearance.Instance.Apply("Default");
    }

    [Fact]
    public void Apply_RaisesPropertyChangedOnlyWhenKindChanges()
    {
        int raised = 0;
        CardAppearance.Instance.Apply("Default");
        CardAppearance.Instance.PropertyChanged += (_, _) => raised++;

        CardAppearance.Instance.Apply("Glass");
        CardAppearance.Instance.Apply("Glass");
        CardAppearance.Instance.Apply("Depth");
        CardAppearance.Instance.Apply("Default");

        Assert.Equal(3, raised);
    }
}
