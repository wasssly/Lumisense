using Xunit;

namespace Lumisense.Tests;

public class SliderAppearanceTests
{
    [Theory]
    [InlineData("Material", true)]
    [InlineData("Miuix", true)]
    [InlineData("Default", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Apply_SetsIsMaterialOnlyForMaterial(string? style, bool expected)
    {
        SliderAppearance.Instance.Apply(style);

        Assert.Equal(expected, SliderAppearance.Instance.IsMaterial);
        SliderAppearance.Instance.Apply("Default");
    }

    [Theory]
    [InlineData("Miuix", true)]
    [InlineData("Material", false)]
    [InlineData("Default", false)]
    [InlineData(null, false)]
    public void Apply_SetsIsMiuixOnlyForMiuix(string? style, bool expected)
    {
        SliderAppearance.Instance.Apply(style);

        Assert.Equal(expected, SliderAppearance.Instance.IsMiuix);
        SliderAppearance.Instance.Apply("Default");
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void SliderMiuixConverter_ForcedViewStaysMaterial(bool global, bool? forced, bool expected)
    {
        object second = forced.HasValue ? forced.Value : System.Windows.DependencyProperty.UnsetValue;

        object result = SliderMiuixConverter.Instance.Convert(
            new object[] { global, second }, typeof(bool), null!, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Apply_RaisesPropertyChangedOnlyWhenValueChanges()
    {
        int raised = 0;
        SliderAppearance.Instance.Apply("Default");
        SliderAppearance.Instance.PropertyChanged += (_, _) => raised++;

        SliderAppearance.Instance.Apply("Default");
        SliderAppearance.Instance.Apply("Material");
        SliderAppearance.Instance.Apply("Material");
        SliderAppearance.Instance.Apply("Default");

        Assert.Equal(2, raised);
    }

    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public void SliderMaterialConverter_OverrideBeatsGlobalSetting(bool global, bool? forced, bool expected)
    {
        object second = forced.HasValue ? forced.Value : System.Windows.DependencyProperty.UnsetValue;

        object result = SliderMaterialConverter.Instance.Convert(
            new object[] { global, second }, typeof(bool), null!, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(expected, result);
    }
}
