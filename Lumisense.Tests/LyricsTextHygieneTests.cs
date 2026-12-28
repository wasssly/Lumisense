using System;
using System.Linq;
using Xunit;

namespace Lumisense.Tests;

public sealed class LyricsTextHygieneTests
{
    private static OnlineLyricsResult Online(string? plain, string? synced, string source = "NetEase") =>
        new(1, "Title", "Artist", string.Empty, 200, plain, synced, source);

    [Theory]
    [InlineData("作曲 : Mallu Magalhães", true)]
    [InlineData("作词：Someone", true)]
    [InlineData("Composer: Someone", true)]
    [InlineData("Produced by : Someone", true)]
    [InlineData("{\"t\":0,\"c\":[{\"tx\":\"作曲: \"}]}", true)]
    [InlineData("Synced by 16steyy", true)]
    [InlineData("Lyrics synced by someone", true)]
    [InlineData("Timed by Alex", true)]
    [InlineData("Синхронизировано: Вася", true)]
    [InlineData("Synced my heart with yours", false)]
    [InlineData("Made by hand", false)]
    [InlineData("I will write you a song", false)]
    [InlineData("Words fail me", false)]
    [InlineData("", false)]
    public void IsCreditLine_RecognizesServiceLines(string text, bool expected) =>
        Assert.Equal(expected, LyricsTextHygiene.IsCreditLine(text));

    [Fact]
    public void HasRealLyrics_FalseForCreditsOnlyLrc()
    {
        const string lrc = "[00:00.00-1] 作曲 : Mallu Magalhães\n[00:01.00-1] 作词 : Mallu Magalhães";

        Assert.False(LyricsTextHygiene.HasRealLyrics(lrc, null));
        Assert.False(Online(null, lrc).HasLyrics);
    }

    [Fact]
    public void CreateDocument_DropsCreditsAndKeepsSuffixedTimestamps()
    {
        const string lrc = "[00:00.00-1] 作曲 : Mallu Magalhães\n[00:12.50-1]First line\n[00:15.00,300]Second line";

        LyricsDocument document = LyricsService.CreateDocumentFromOnlineResult(Online(null, lrc));

        Assert.Equal(LyricsKind.Synced, document.Kind);
        Assert.Equal(new[] { "First line", "Second line" }, document.Lines.Select(line => line.Text).ToArray());
    }

    [Fact]
    public void CreateDocument_CleansRawLrcInPlainText()
    {
        const string plain = "[00:00.00-1] 作曲 : Someone\n[00:10.00-1]Hello\n\n[00:20.00-1]World";

        LyricsDocument document = LyricsService.CreateDocumentFromOnlineResult(Online(plain, null, "Kugou"));

        Assert.Equal(LyricsKind.Plain, document.Kind);
        Assert.DoesNotContain("[", document.PlainText);
        Assert.Contains("Hello", document.PlainText);
        Assert.DoesNotContain("作曲", document.PlainText);
    }

    [Fact]
    public void CreateDocument_CreditsOnlyResultIsEmpty() =>
        Assert.Equal(LyricsKind.None, LyricsService.CreateDocumentFromOnlineResult(Online("作曲 : A\n作词 : B", null)).Kind);

    [Theory]
    [InlineData("[Verse]", true)]
    [InlineData("[Verse 1]", true)]
    [InlineData("[Chorus: Artist]", true)]
    [InlineData("[Pre-Chorus]", true)]
    [InlineData("[Куплет 1]", true)]
    [InlineData("[Припев]", true)]
    [InlineData("(Chorus)", true)]
    [InlineData("【Verse 2】", true)]
    [InlineData("(Hold me tight)", false)]
    [InlineData("Verse of mine", false)]
    [InlineData("[ar:Artist]", false)]
    [InlineData("", false)]
    public void IsSectionMarker_RecognizesPartLabels(string text, bool expected) =>
        Assert.Equal(expected, LyricsTextHygiene.IsSectionMarker(text));

    [Fact]
    public void SyncedLyrics_DropsBareSectionsAndKeepsLyricsAndBreaks()
    {
        Assert.Equal("Припев", LyricsTextHygiene.CleanPlain("Припев"));
        const string lrc = "[00:01]Куплет 2:\n[00:02]Куплет начинается\n[00:03]ПРИПЕВ\n[00:04]Припев звучит\n"
            + "[00:05]Pre-Chorus\n[00:06](Вторая строка)\n[00:07]Бридж\n[00:08]";

        var document = LyricsService.CreateDocumentFromOnlineResult(Online(null, lrc));
        Assert.Equal(new[] { "Куплет начинается", "Припев звучит", "(Вторая строка)", "" },
            document.Lines.Select(line => line.Text).ToArray());
    }

    [Fact]
    public void CreateDocument_DropsSectionMarkersFromSyncedLyrics()
    {
        const string lrc = "[00:05.00][Verse 1]\n[00:06.00]First line\n[00:10.00][Chorus] Second line\n[00:15.00]";

        LyricsDocument document = LyricsService.CreateDocumentFromOnlineResult(Online(null, lrc));

        Assert.Equal(LyricsKind.Synced, document.Kind);
        Assert.Equal(new[] { "First line", "Second line", "" }, document.Lines.Select(line => line.Text).ToArray());
    }

    [Fact]
    public void CreateDocument_DropsSectionMarkersFromPlainLyrics()
    {
        LyricsDocument document = LyricsService.CreateDocumentFromOnlineResult(Online("[Verse 1]\nFirst line\n\n[Припев]\nSecond line", null));

        Assert.Equal(LyricsKind.Plain, document.Kind);
        Assert.Equal("First line" + Environment.NewLine + Environment.NewLine + "Second line", document.PlainText);
    }

    [Theory]
    [InlineData("I walk a lonely road\nThe only one that I have ever known\nDon't know where it goes\nBut it's only me and I walk alone")]
    [InlineData("Ночь, улица, фонарь, аптека\nБессмысленный и тусклый свет\nЖиви ещё хоть четверть века\nВсё будет так. Исхода нет")]
    [InlineData("Verse 1:\nOne two three four five six\nSeven eight nine ten eleven\n\nChorus:\nAnd we sing it all night long\nSing it all night long, sing it")]
    [InlineData("I walk a lonely road\nThe only one that I have ever known\nSee more at https://example.com/lyrics\nBut it's only me and I walk alone\nDon't know where it goes")]
    public void IsPlausibleLyricsComment_AcceptsRealLyrics(string comment)
    {
        Assert.True(LyricsTextHygiene.IsPlausibleLyricsComment(comment));
    }

    [Fact]
    public void IsPlausibleLyricsComment_AcceptsALongSingleParagraph()
    {
        string paragraph = string.Join(' ', Enumerable.Repeat("walking down the road tonight", 10));
        Assert.True(LyricsTextHygiene.IsPlausibleLyricsComment(paragraph));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Great song!")]
    [InlineData("Downloaded from vk.com/music_free")]
    [InlineData("Remastered 2011, track 5 of the album, original release")]
    [InlineData("01 02 03 04\n05 06 07 08\n09 10 11 12\n13 14 15 16\n17 18 19 20")]
    [InlineData("Ripped by DJ Foo\nEncoded by LAME 320 kbps\nVisit www.example.com for more\nBuy this album on iTunes\nAll rights reserved")]
    [InlineData("Lyrics by: Someone\nMusic by: Somebody")]
    public void IsPlausibleLyricsComment_RejectsComments_ThatAreNotLyrics(string? comment)
    {
        Assert.False(LyricsTextHygiene.IsPlausibleLyricsComment(comment));
    }

    [Theory]
    [InlineData("纯音乐，请欣赏")]
    [InlineData("此歌曲为没有填词的纯音乐，请您欣赏")]
    [InlineData("暂无歌词")]
    [InlineData("Instrumental")]
    [InlineData("No lyrics available")]
    [InlineData("Инструментал")]
    public void IsInstrumentalPlaceholder_RecognizesTracksWithoutWords(string text)
    {
        Assert.True(LyricsTextHygiene.IsInstrumentalPlaceholder(text));
    }

    [Theory]
    [InlineData("I walk a lonely road")]
    [InlineData("Hello darkness my old friend I have come to talk with you again because a vision softly creeping instrumental")]
    [InlineData("")]
    [InlineData(null)]
    public void IsInstrumentalPlaceholder_IgnoresRealLyrics(string? text)
    {
        Assert.False(LyricsTextHygiene.IsInstrumentalPlaceholder(text));
    }

    [Fact]
    public void HasRealLyrics_RejectsResultsThatAreOnlyAnInstrumentalPlaceholder()
    {
        Assert.False(LyricsTextHygiene.HasRealLyrics("[00:00.00]纯音乐，请欣赏", null));
        Assert.False(LyricsTextHygiene.HasRealLyrics(null, "纯音乐，请欣赏"));
        Assert.False(LyricsTextHygiene.HasRealLyrics(null, "作曲 : Someone" + Environment.NewLine + "纯音乐，请欣赏"));
        Assert.True(LyricsTextHygiene.HasRealLyrics("[00:00.00]纯音乐，请欣赏" + Environment.NewLine + "[00:10.00]Hello world", null));
        Assert.True(LyricsTextHygiene.HasRealLyrics(null, "Hello world"));
    }
}
