using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class AutoMetadataTests
{
    [Fact]
    public void Defaults_KeepExperimentalFeatureOff()
    {
        var settings = new AppSettings();

        Assert.False(settings.AutoMetadataEnabled);
        Assert.False(settings.AutoMetadataFingerprint);
    }

    [Theory]
    [InlineData(@"C:\m\05. Artist - Song name.mp3", "Artist", "Song name")]
    [InlineData(@"C:\m\Only_Title.flac", "", "Only Title")]
    public void GuessFromFileName_SplitsArtistAndTitle(string path, string artist, string title)
    {
        var guess = AutoMetadataService.GuessFromFileName(path);

        Assert.Equal(artist, guess.Artist);
        Assert.Equal(title, guess.Title);
    }

    [Fact]
    public void ParseMusicBrainz_ReadsArtistAlbumYearAndSortsByScore()
    {
        const string json = """
        {"recordings":[
          {"id":"r1","score":70,"title":"Low","artist-credit":[{"name":"A"}],"releases":[]},
          {"id":"r2","score":100,"title":"Song","artist-credit":[{"name":"X","joinphrase":" & "},{"name":"Y"}],
           "releases":[{"id":"rel1","title":"Album","date":"2019-05-01","media":[{"track":[{"number":"3"}]}]}]}
        ]}
        """;

        var list = AutoMetadataService.ParseMusicBrainz(json);

        Assert.Equal(2, list.Count);
        Assert.Equal("Song", list[0].Title);
        Assert.Equal("X & Y", list[0].Artist);
        Assert.Equal("Album", list[0].Album);
        Assert.Equal(2019, list[0].Year);
        Assert.Equal(3, list[0].TrackNumber);
        Assert.Equal("rel1", list[0].ReleaseId);
    }

    [Fact]
    public void ParseAcoustId_ConvertsScoreToPercent()
    {
        const string json = """
        {"results":[{"score":0.93,"recordings":[{"title":"T","artists":[{"name":"Art"}],
          "releases":[{"id":"rel","title":"Alb","date":{"year":2020}}]}]}]}
        """;

        var list = AutoMetadataService.ParseAcoustId(json);

        Assert.Single(list);
        Assert.Equal(93, list[0].Score);
        Assert.Equal(2020, list[0].Year);
    }

    [Fact]
    public void IsConfident_UsesScoreThreshold()
    {
        var high = new AutoMetadataService.Candidate("t", "a", "", 0, 0, null, AutoMetadataService.ConfidentScore, "MusicBrainz");
        var low = high with { Score = AutoMetadataService.ConfidentScore - 1 };

        Assert.True(AutoMetadataService.IsConfident(high));
        Assert.False(AutoMetadataService.IsConfident(low));
    }

    [Fact]
    public void TryBuildFileName_UsesTagsInsteadOfOldFileName()
    {
        string? name = FileNameNormalizer.TryBuildFileName(
            @"C:\m\006 - Кровосток - Амфибия [audiovk.com].mp3", null, "Кровосток", "Амфибия", "", 0);

        Assert.Equal("Кровосток - Амфибия.mp3", name);
    }

    [Fact]
    public void TryBuildFileName_ReturnsNullForUnknownTemplateToken()
    {
        Assert.Null(FileNameNormalizer.TryBuildFileName(@"C:\m\a.mp3", "{Nope}", "A", "B", "", 0));
    }

    [Fact]
    public void MatchScore_ExactMatchIsConfident_UnknownArtistIsNot()
    {
        Assert.Equal(100, AutoMetadataService.MatchScore("Кровосток", "Амфибия", "Кровосток", "Амфибия"));
        Assert.True(AutoMetadataService.MatchScore("", "Амфибия", "Кровосток", "Амфибия") < AutoMetadataService.ConfidentScore);
    }

    [Fact]
    public void MatchScore_IgnoresFeatAndBrackets_PenalisesOtherArtist()
    {
        Assert.True(AutoMetadataService.MatchScore("Sabbat", "ЭТО КАК?", "Sabbat feat. X", "Это как? (Bonus)") >= AutoMetadataService.ConfidentScore);
        Assert.True(AutoMetadataService.MatchScore("Sabbat", "Song", "Другой", "Song") < 90);
        Assert.Equal(0, AutoMetadataService.MatchScore("A", "Первое", "A", "Совсем другое"));
    }

    [Fact]
    public void ParseItunes_ReadsAlbumYearTrackAndScores()
    {
        const string json = """
            {"results":[
              {"trackName":"Амфибия","artistName":"Кровосток","collectionName":"Сказки дедушки","releaseDate":"2006-05-03T07:00:00Z","trackNumber":4},
              {"trackName":"Что-то иное","artistName":"Кто-то","collectionName":"X","releaseDate":"2010-01-01T00:00:00Z","trackNumber":1}
            ]}
            """;

        var list = AutoMetadataService.ParseItunes(json, "Кровосток", "Амфибия");

        var only = Assert.Single(list);
        Assert.Equal("iTunes", only.Source);
        Assert.Equal("Сказки дедушки", only.Album);
        Assert.Equal(2006, only.Year);
        Assert.Equal(4, only.TrackNumber);
        Assert.True(AutoMetadataService.IsConfident(only));
    }

    [Fact]
    public void ParseDeezer_ReadsArtistAlbumWithoutYear()
    {
        const string json = """
            {"data":[{"title":"Амфибия","artist":{"name":"Кровосток"},"album":{"title":"Сказки дедушки"}}]}
            """;

        var only = Assert.Single(AutoMetadataService.ParseDeezer(json, "Кровосток", "Амфибия"));

        Assert.Equal("Deezer", only.Source);
        Assert.Equal("Кровосток", only.Artist);
        Assert.Equal(0, only.Year);
    }

    [Fact]
    public void ParsersReadDuration()
    {
        var itunes = Assert.Single(AutoMetadataService.ParseItunes(
            """{"results":[{"trackName":"Амфибия","artistName":"Кровосток","trackTimeMillis":222500}]}""", "Кровосток", "Амфибия"));
        var deezer = Assert.Single(AutoMetadataService.ParseDeezer(
            """{"data":[{"title":"Амфибия","artist":{"name":"Кровосток"},"duration":223}]}""", "Кровосток", "Амфибия"));

        Assert.Equal(222, itunes.DurationSeconds);
        Assert.Equal(223, deezer.DurationSeconds);
    }

    [Theory]
    [InlineData(100, 223, 225, 100)]  // та же версия
    [InlineData(100, 223, 230, 95)]   // чуть другая длина
    [InlineData(100, 223, 240, 80)]   // заметно другая
    [InlineData(100, 223, 400, 60)]   // другая версия
    [InlineData(100, 0, 400, 100)]    // длительность варианта неизвестна
    [InlineData(100, 223, 0, 100)]    // длительность файла неизвестна
    public void AdjustScoreByDuration_PenalisesDifferentVersions(int score, int candidate, int file, int expected) =>
        Assert.Equal(expected, AutoMetadataService.AdjustScoreByDuration(score, candidate, file));

    [Theory]
    [InlineData(0, 1, 1)]   // «как в общем режиме»: берётся общий
    [InlineData(1, 2, 0)]   // «не трогать» важнее общего режима
    [InlineData(2, 0, 1)]   // «добавить, если нет»
    [InlineData(3, 0, 2)]   // «заменить»
    public void FolderRow_EffectiveCover_FollowsGeneralModeUnlessOverridden(int choice, int general, int expected)
    {
        var row = new AutoMetadataFolderWindow.FolderRow("a.mp3", () => { }) { CoverChoice = choice };
        Assert.Equal(expected, row.EffectiveCover(general));
    }

    [Fact]
    public void FolderRow_HasWork_RequiresTagsOrCover()
    {
        var row = new AutoMetadataFolderWindow.FolderRow("a.mp3", () => { }) { Fields = AutoMetadataFolderWindow.TagFields.None, CoverChoice = 1 };
        Assert.False(row.HasWork(2));

        row.CoverChoice = 3;
        Assert.True(row.HasWork(0));

        row.CoverChoice = 0;
        Assert.True(row.HasWork(2));
        Assert.False(row.HasWork(0));
    }
}
