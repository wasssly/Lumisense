using System;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

// LyricsService хранит выбор сервисов в статических полях: тест возвращает их, чтобы не влиять на остальные.
public sealed class LyricsExtraServiceSelectionTests : IDisposable
{
    private readonly AppSettings _original = new()
    {
        UseExtraLyricsSource = LyricsService.ExtraSourceEnabled,
        UseNetEaseLyrics = LyricsService.IsExtraSourceEnabled("NetEase"),
        UseQqMusicLyrics = LyricsService.IsExtraSourceEnabled("QQ Music"),
        UseKugouLyrics = LyricsService.IsExtraSourceEnabled("Kugou"),
        UsePaxsenixLyrics = LyricsService.IsExtraSourceEnabled("Paxsenix"),
        UseBetterLyrics = LyricsService.IsExtraSourceEnabled("Better Lyrics"),
        UseBinimumLyrics = LyricsService.IsExtraSourceEnabled("Binimum"),
        UseLyricsPlusLyrics = LyricsService.IsExtraSourceEnabled("LyricsPlus"),
        UseDeezerLyrics = LyricsService.IsExtraSourceEnabled("Deezer"),
        UseLrcMuxLyrics = LyricsService.IsExtraSourceEnabled("LRCMUX"),
        UseUnisonLyrics = LyricsService.IsExtraSourceEnabled("Unison"),
    };

    public void Dispose() => LyricsService.ApplyExtraSourceSettings(_original);

    [Fact]
    public void ExtraServices_OldServicesAreEnabledByDefault_NewOnesNeedExplicitConsent()
    {
        var settings = new AppSettings();

        Assert.True(settings.UseNetEaseLyrics);
        Assert.True(settings.UseQqMusicLyrics);
        Assert.True(settings.UseKugouLyrics);
        Assert.True(settings.UsePaxsenixLyrics);
        Assert.False(settings.UseBetterLyrics);
        Assert.False(settings.UseBinimumLyrics);
        Assert.False(settings.UseLyricsPlusLyrics);
        Assert.False(settings.UseDeezerLyrics);
        Assert.False(settings.UseLrcMuxLyrics);
        Assert.False(settings.UseUnisonLyrics);
    }

    [Fact]
    public void IsExtraSourceEnabled_ReflectsEachServiceCheckbox()
    {
        LyricsService.ApplyExtraSourceSettings(new AppSettings { UseExtraLyricsSource = true, UseKugouLyrics = false, UsePaxsenixLyrics = false });

        Assert.True(LyricsService.IsExtraSourceEnabled("NetEase"));
        Assert.True(LyricsService.IsExtraSourceEnabled("QQ Music"));
        Assert.False(LyricsService.IsExtraSourceEnabled("Kugou"));
        Assert.False(LyricsService.IsExtraSourceEnabled("Paxsenix"));
    }

    [Fact]
    public void IsExtraSourceEnabled_IsFalseForEveryServiceWhenMainSwitchIsOff()
    {
        LyricsService.ApplyExtraSourceSettings(new AppSettings { UseExtraLyricsSource = false });

        Assert.False(LyricsService.IsExtraSourceEnabled("NetEase"));
        Assert.False(LyricsService.IsExtraSourceEnabled("Paxsenix"));
    }

    [Fact]
    public void IsExtraSourceEnabled_ReflectsNewServiceCheckboxes()
    {
        LyricsService.ApplyExtraSourceSettings(new AppSettings
        {
            UseExtraLyricsSource = true, UseBetterLyrics = true, UseBinimumLyrics = false, UseLyricsPlusLyrics = true
        });

        Assert.True(LyricsService.IsExtraSourceEnabled("Better Lyrics"));
        Assert.False(LyricsService.IsExtraSourceEnabled("Binimum"));
        Assert.True(LyricsService.IsExtraSourceEnabled("LyricsPlus"));
    }

    [Fact]
    public void IsExtraSourceEnabled_ReflectsDeezerAndLrcMuxCheckboxes()
    {
        LyricsService.ApplyExtraSourceSettings(new AppSettings { UseExtraLyricsSource = true, UseDeezerLyrics = true, UseLrcMuxLyrics = false });

        Assert.True(LyricsService.IsExtraSourceEnabled("Deezer"));
        Assert.False(LyricsService.IsExtraSourceEnabled("LRCMUX"));
    }
}
