using Xunit;

namespace Lumisense.Tests;

public class ToggleAppearanceTests
{
    [Theory]
    [InlineData("Miuix", true)]
    [InlineData("Default", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Apply_SetsIsMiuixOnlyForMiuix(string? style, bool expected)
    {
        ToggleAppearance.Instance.Apply(style);

        Assert.Equal(expected, ToggleAppearance.Instance.IsMiuix);
        ToggleAppearance.Instance.Apply("Default");
    }

    [Fact]
    public void Apply_RaisesPropertyChangedOnlyWhenValueChanges()
    {
        int raised = 0;
        ToggleAppearance.Instance.Apply("Default");
        ToggleAppearance.Instance.PropertyChanged += (_, _) => raised++;

        ToggleAppearance.Instance.Apply("Default");
        ToggleAppearance.Instance.Apply("Miuix");
        ToggleAppearance.Instance.Apply("Miuix");
        ToggleAppearance.Instance.Apply("Default");

        Assert.Equal(2, raised);
    }
}
