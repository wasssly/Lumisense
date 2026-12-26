using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

// Значение по умолчанию у ползунка берётся из AppSettings по x:Name. Тест сверяет имена и диапазоны с разметкой:
// опечатка в имени оставила бы ползунок без метки молча, а значение вне диапазона поставило бы метку на край дорожки.
public sealed class SliderDefaultTests
{
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string SettingsDirectory([CallerFilePath] string testFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "Lumisense", "Settings"));

    private static List<(string Name, string Style, double Min, double Max)> Sliders()
    {
        var result = new List<(string, string, double, double)>();
        foreach (string file in Directory.EnumerateFiles(SettingsDirectory(), "*SettingsPage.xaml"))
        {
            foreach (XElement slider in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "Slider"))
            {
                string? name = (string?)slider.Attribute(X + "Name");
                if (name is null) continue;

                string style = (string?)slider.Attribute("Style") ?? "";
                double min = double.Parse((string?)slider.Attribute("Minimum") ?? "0", CultureInfo.InvariantCulture);
                double max = double.Parse((string?)slider.Attribute("Maximum") ?? "10", CultureInfo.InvariantCulture);
                result.Add((name, style, min, max));
            }
        }

        return result;
    }

    [Fact]
    public void EveryDefault_BelongsToASliderAndLiesInsideItsRange()
    {
        if (!Directory.Exists(SettingsDirectory())) return; // тесты запущены без исходников приложения

        var sliders = Sliders().ToDictionary(s => s.Name);
        StaThread.Run(() =>
        {
            foreach ((string name, Func<System.Windows.Controls.Slider, double> get) in SettingsSliderDefaults.Build())
            {
                Assert.True(sliders.TryGetValue(name, out var info), $"В разметке настроек нет ползунка {name}");

                var probe = new System.Windows.Controls.Slider { Minimum = info.Min, Maximum = info.Max };
                Assert.InRange(get(probe), info.Min, info.Max);
            }
        });
    }

    [Fact]
    public void EverySettingsAccentSlider_HasADefault()
    {
        if (!Directory.Exists(SettingsDirectory())) return;

        var defaults = SettingsSliderDefaults.Build();
        string[] missing = Sliders()
            .Where(s => s.Style.Contains("SettingsAccentSliderStyle") && !defaults.ContainsKey(s.Name))
            .Select(s => s.Name)
            .ToArray();

        Assert.True(missing.Length == 0, "Нет значения по умолчанию у ползунков: " + string.Join(", ", missing));
    }

    [Theory]
    [InlineData(100, 100, true)]
    [InlineData(99, 100, false)]
    [InlineData(150, 100, false)]
    public void IsAtDefault_ComparesAgainstTheClampedDefault(double value, double defaultValue, bool expected)
    {
        StaThread.Run(() =>
        {
            var slider = new System.Windows.Controls.Slider { Minimum = 50, Maximum = 200, Value = value };
            Assert.Equal(expected, SliderDefault.IsAtDefault(slider, defaultValue));
        });
    }

    [Theory]
    [InlineData(0, 4, true)]
    [InlineData(-4, 4, true)]
    [InlineData(5, 4, false)]
    [InlineData(8, 14, true)]
    [InlineData(10, 14, false)]
    public void DefaultMarker_HidesOnlyWhenItOverlapsHandle(double distance, double width, bool hidden)
    {
        Assert.Equal(hidden, SliderDefaultMarker.OverlapsHandle(distance, width));
    }

    [Fact]
    public void IsAtDefault_ClampsADefaultOutsideTheRange()
    {
        StaThread.Run(() =>
        {
            var slider = new System.Windows.Controls.Slider { Minimum = 0, Maximum = 10, Value = 10 };
            Assert.True(SliderDefault.IsAtDefault(slider, 25));
        });
    }
}
