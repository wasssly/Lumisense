using System;
using System.IO;
using System.Linq;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class EqualizerPresetStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lumisense-eq-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string name, string content)
    {
        string path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void Save_TrimsNameAndCopiesCurrentGains()
    {
        var settings = new AppSettings();
        settings.EqualizerBandGainsDb[0] = 3;

        Assert.True(EqualizerPresetStore.Save(settings, "  Bass  "));
        settings.EqualizerBandGainsDb[0] = -4;

        EqualizerPreset preset = Assert.Single(settings.EqualizerPresets);
        Assert.Equal("Bass", preset.Name);
        Assert.Equal(3, preset.GainsDb[0]);
    }

    [Fact]
    public void Save_ExistingName_OverwritesInsteadOfDuplicating()
    {
        var settings = new AppSettings();
        EqualizerPresetStore.Save(settings, "Mine");
        settings.EqualizerBandGainsDb[1] = 5;

        EqualizerPresetStore.Save(settings, "Mine");

        EqualizerPreset preset = Assert.Single(settings.EqualizerPresets);
        Assert.Equal(5, preset.GainsDb[1]);
    }

    [Fact]
    public void Save_EmptyName_IsRejected()
    {
        var settings = new AppSettings();

        Assert.False(EqualizerPresetStore.Save(settings, "   "));
        Assert.Empty(settings.EqualizerPresets);
    }

    [Fact]
    public void ExportThenImport_RoundTripsWithSuffixOnNameClash()
    {
        var settings = new AppSettings();
        settings.EqualizerBandGainsDb[2] = 6;
        EqualizerPresetStore.Save(settings, "Vocal");
        string path = Path.Combine(_dir, "vocal.json");

        EqualizerPresetStore.Export(settings.EqualizerPresets[0], path);
        EqualizerPreset? first = EqualizerPresetStore.Import(settings, path);
        EqualizerPreset? second = EqualizerPresetStore.Import(settings, path);

        Assert.Equal("Vocal (2)", first?.Name);
        Assert.Equal("Vocal (3)", second?.Name);
        Assert.Equal(6, first!.GainsDb[2]);
        Assert.Equal(3, settings.EqualizerPresets.Count);
    }

    [Fact]
    public void Import_ClampsGainsToFilterRange()
    {
        var settings = new AppSettings();
        string path = Write("loud.json", """{"Name":"Loud","GainsDb":[30,-30,0]}""");

        EqualizerPreset? preset = EqualizerPresetStore.Import(settings, path);

        Assert.NotNull(preset);
        Assert.Equal(new[] { EqualizerSampleProvider.MaxGainDb, EqualizerSampleProvider.MinGainDb, 0 }, preset!.GainsDb);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"Name":"","GainsDb":[1]}""")]
    [InlineData("""{"Name":"X","GainsDb":[]}""")]
    public void Import_InvalidContent_ReturnsNullAndAddsNothing(string content)
    {
        var settings = new AppSettings();

        Assert.Null(EqualizerPresetStore.Import(settings, Write("bad.json", content)));
        Assert.Empty(settings.EqualizerPresets);
    }

    [Fact]
    public void Import_MissingGains_GivesFlatPreset()
    {
        var settings = new AppSettings();

        EqualizerPreset? preset = EqualizerPresetStore.Import(settings, Write("flat.json", """{"Name":"Flat"}"""));

        Assert.NotNull(preset);
        Assert.All(preset!.GainsDb, g => Assert.Equal(0, g));
    }

    [Fact]
    public void Import_TooManyBandsOrTooLongName_IsRejected()
    {
        var settings = new AppSettings();
        string gains = string.Join(",", Enumerable.Repeat("0", 33));

        Assert.Null(EqualizerPresetStore.Import(settings, Write("many.json", $$"""{"Name":"X","GainsDb":[{{gains}}]}""")));
        Assert.Null(EqualizerPresetStore.Import(settings, Write("long.json", $$"""{"Name":"{{new string('a', 201)}}","GainsDb":[1]}""")));
    }

    [Fact]
    public void Import_OversizedOrMissingFile_ReturnsNull()
    {
        var settings = new AppSettings();
        string big = Write("big.json", new string(' ', 600 * 1024));

        Assert.Null(EqualizerPresetStore.Import(settings, big));
        Assert.Null(EqualizerPresetStore.Import(settings, Path.Combine(_dir, "missing.json")));
    }
}
