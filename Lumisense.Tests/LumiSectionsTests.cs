using System;
using System.IO;
using System.Linq;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class LumiSectionsTests
{
    [Fact]
    public void SectionRoundTripCopiesOnlyItsOwnSettings()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lumisense-section-{Guid.NewGuid():N}{LumiSections.FileExtension}");
        try
        {
            var source = new AppSettings { SyncedLyricsGlowStrength = 77, SyncedLyricsBlurStrength = 7, IslandScalePercent = 90 };
            var section = LumiSections.Find("Lyrics")!;
            LumiSections.Export(path, source, section);

            var target = new AppSettings();
            int? changed = LumiSections.TryApply(path, target, section);

            Assert.True(changed > 0);
            Assert.Equal(77, target.SyncedLyricsGlowStrength);
            Assert.Equal(7, target.SyncedLyricsBlurStrength);
            Assert.Equal(new AppSettings().IslandScalePercent, target.IslandScalePercent);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void FileOfAnotherSectionIsRejected()
    {
        string path = Path.Combine(Path.GetTempPath(), $"lumisense-section-{Guid.NewGuid():N}{LumiSections.FileExtension}");
        try
        {
            LumiSections.Export(path, new AppSettings(), LumiSections.Find("Island")!);

            Assert.Null(LumiSections.TryApply(path, new AppSettings(), LumiSections.Find("Lyrics")!));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SectionsDoNotShareSettings()
    {
        var names = typeof(AppSettings).GetProperties()
            .Where(property => LumiSections.All.Count(section => section.Includes(property)) > 1)
            .Select(property => property.Name)
            .ToList();

        Assert.Equal(new System.Collections.Generic.List<string>(), names);
    }
}
