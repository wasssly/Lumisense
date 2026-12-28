using System;
using System.IO;
using System.Text.Json;
using Lumisense;
using Xunit;

namespace Lumisense.Tests;

// Все тесты пишут settings.json во временный файл (Path.GetTempFileName) и удаляют его в
// finally — SettingsIntegrityService.TryLoad принимает путь параметром, поэтому реальный
// %AppData%\Lumisense\settings.json пользователя/CI-раннера здесь никогда не затрагивается.
public sealed class SettingsIntegrityServiceTests : IDisposable
{
    private readonly string _tempPath = Path.GetTempFileName();

    public void Dispose()
    {
        if (File.Exists(_tempPath)) File.Delete(_tempPath);
    }

    private bool TryLoad(string json, out AppSettings? settings, out string? failure)
    {
        File.WriteAllText(_tempPath, json);
        return SettingsIntegrityService.TryLoad(_tempPath, out settings, out failure);
    }

    [Fact]
    public void RemovedFingerprintSettings_AreNotResavedButUnknownFieldsSurvive()
    {
        const string json = """
            {"AutoMetadataEnabled":true,"AutoMetadataFingerprint":true,"AcoustIdApiKey":"old-key",
             "AcoustIdProtectedUserKey":"old-user-key","FutureSetting":42}
            """;
        Assert.True(TryLoad(json, out var settings, out var failure), failure);
        Assert.True(settings!.AutoMetadataEnabled);
        var field = Assert.Single(settings.ForwardCompatibleProperties!);
        Assert.Equal("FutureSetting", field.Key);
        Assert.Equal(42, field.Value.GetInt32());
    }

    [Theory]
    [InlineData("Notch", "Notch")]
    [InlineData("Circle", "Circle")]
    [InlineData("Hexagon", "Capsule")]
    public void TryLoad_KeepsKnownIslandShapesAndResetsUnknownOnes(string stored, string expected)
    {
        Assert.True(TryLoad($"{{\"IslandShape\": \"{stored}\"}}", out var settings, out _));
        Assert.Equal(expected, settings!.IslandShape);
    }

    [Theory]
    [InlineData(5, 30)]
    [InlineData(100, 100)]
    [InlineData(150, 150)]
    [InlineData(400, 150)]
    public void TryLoad_ClampsCoverGlowBrightness(int stored, int expected)
    {
        Assert.True(TryLoad($"{{\"IslandCoverGlowPercent\": {stored}}}", out var settings, out _));
        Assert.Equal(expected, settings!.IslandCoverGlowPercent);
    }

    [Theory]
    [InlineData("Plain", "Plain")]
    [InlineData("Vinyl", "Vinyl")]
    [InlineData("Glow", "Glow")]
    [InlineData("Stack", "Stack")]
    [InlineData("Cube", "Plain")]
    public void TryLoad_KeepsKnownOpenCoverStylesAndFallsBackToPlain(string stored, string expected)
    {
        Assert.True(TryLoad($"{{\"IslandOpenCoverStyle\": \"{stored}\"}}", out var settings, out _));
        Assert.Equal(expected, settings!.IslandOpenCoverStyle);
    }

    [Theory]
    [InlineData(10, 50)]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    [InlineData(115, 115)]
    [InlineData(130, 115)]
    [InlineData(500, 115)]
    public void TryLoad_ClampsIslandCornerRadius(int stored, int expected)
    {
        Assert.True(TryLoad($"{{\"IslandCornerRadiusPercent\": {stored}}}", out var settings, out _));
        Assert.Equal(expected, settings!.IslandCornerRadiusPercent);
    }

    [Theory]
    [InlineData("Deck", "Deck")]
    [InlineData("Ribbon", "Ribbon")]
    [InlineData("Carousel", "Deck")]
    public void TryLoad_KeepsKnownCoverTransitionsAndFallsBackToDeck(string stored, string expected)
    {
        Assert.True(TryLoad($"{{\"IslandCoverTransition\": \"{stored}\"}}", out var settings, out _));
        Assert.Equal(expected, settings!.IslandCoverTransition);
    }

    [Theory]
    [InlineData("Cascade", "Cascade")]
    [InlineData("Classic", "Classic")]
    [InlineData("Fancy", "Cascade")]
    public void TryLoad_KeepsKnownLyricsOpenAnimationsAndFallsBackToCascade(string stored, string expected)
    {
        Assert.True(TryLoad($"{{\"IslandLyricsOpenAnimation\": \"{stored}\"}}", out var settings, out _));
        Assert.Equal(expected, settings!.IslandLyricsOpenAnimation);
    }

    [Theory]
    [InlineData("Better Lyrics")]
    [InlineData("Binimum")]
    [InlineData("LyricsPlus")]
    [InlineData("Deezer")]
    [InlineData("LRCMUX")]
    [InlineData("Unison")]
    public void TryLoad_KeepsNewLyricsSearchSources(string source)
    {
        Assert.True(TryLoad($"{{\"LyricsManualSearchSource\": \"{source}\"}}", out var settings, out _));
        Assert.Equal(source, settings!.LyricsManualSearchSource);
    }

    [Theory]
    [InlineData(11, 12)]
    [InlineData(26, 20)]
    [InlineData(16, 16)]
    public void TryLoad_ClampsLyricsFontSizeToSliderRange(double stored, double expected)
    {
        Assert.True(TryLoad($"{{\"SyncedLyricsFontSize\": {stored.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}", out var settings, out _));
        Assert.Equal(expected, settings!.SyncedLyricsFontSize);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(55, 55)]
    public void TryLoad_ClampsLyricsGlowStrengthToSliderRange(int stored, int expected)
    {
        Assert.True(TryLoad($"{{\"SyncedLyricsGlowStrength\": {stored}}}", out var settings, out _));
        Assert.Equal(expected, settings!.SyncedLyricsGlowStrength);
    }

    [Theory]
    [InlineData("Glow", "Glow")]
    [InlineData("Wave", "Orbit")]
    public void TryLoad_FallsBackToDefaultDeviceCardAnimation(string stored, string expected)
    {
        Assert.True(TryLoad($"{{\"DeviceCardAnimation\": \"{stored}\"}}", out var settings, out _));
        Assert.Equal(expected, settings!.DeviceCardAnimation);
    }

    [Fact]
    public void TryLoad_DropsInvalidDeviceKindOverrides()
    {
        Assert.True(TryLoad("{\"DeviceKindOverrides\": {\"a\": \"Headphones\", \"b\": \"Toaster\", \"c\": \"Unknown\"}}", out var settings, out _));
        Assert.Equal(new[] { "a" }, settings!.DeviceKindOverrides.Keys);
        Assert.Equal("Headphones", settings.DeviceKindOverrides["a"]);
    }

    [Fact]
    public void TryLoad_MissingFile_ReturnsFalse()
    {
        File.Delete(_tempPath);

        bool result = SettingsIntegrityService.TryLoad(_tempPath, out AppSettings? settings, out string? failure);

        Assert.False(result);
        Assert.Null(settings);
        Assert.NotNull(failure);
    }

    [Fact]
    public void TryLoad_MalformedJson_ReturnsFalse()
    {
        bool result = TryLoad("{ not valid json", out AppSettings? settings, out string? failure);

        Assert.False(result);
        Assert.Null(settings);
        Assert.NotNull(failure);
    }

    [Fact]
    public void TryLoad_JsonArrayRoot_ReturnsFalse()
    {
        bool result = TryLoad("[1, 2, 3]", out AppSettings? settings, out _);

        Assert.False(result);
        Assert.Null(settings);
    }

    [Fact]
    public void TryLoad_NewerSchemaVersionThanCurrent_LoadsKnownProfileAndPreservesAdditiveFields()
    {
        string json = $$"""
        {
          "SettingsSchemaVersion": {{AppSettings.CurrentSettingsSchemaVersion + 1}},
          "Theme": "Light",
          "SavedPlaylistFolders": [
            { "DisplayName": "Music", "Tracks": ["C:\\Music\\track.mp3"] }
          ],
          "FutureAdditiveSetting": "must-survive"
        }
        """;

        bool result = TryLoad(json, out AppSettings? settings, out string? failure);

        Assert.True(result);
        Assert.NotNull(settings);
        Assert.Null(failure);
        Assert.Equal("Light", settings!.Theme);
        Assert.Single(settings.SavedPlaylistFolders);
        Assert.Single(settings.SavedPlaylistFolders[0].Tracks);
        Assert.Equal(AppSettings.CurrentSettingsSchemaVersion, settings.SettingsSchemaVersion);
        Assert.NotNull(settings.ForwardCompatibleProperties);
        Assert.Equal("must-survive", settings.ForwardCompatibleProperties!["FutureAdditiveSetting"].GetString());
        Assert.Contains("FutureAdditiveSetting", JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void TryLoad_NewerSchemaVersion_PreservesNestedFutureAudioSettings()
    {
        string json = $$"""
        {
          "SettingsSchemaVersion": {{AppSettings.CurrentSettingsSchemaVersion + 1}},
          "TrackLoadTraceEnabled": true,
          "FutureAudioDiagnostics": { "BufferHistoryDepth": 12, "Enabled": true }
        }
        """;

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.True(settings!.TrackLoadTraceEnabled);
        Assert.True(settings.ForwardCompatibleProperties!["FutureAudioDiagnostics"].TryGetProperty("Enabled", out JsonElement enabled));
        Assert.True(enabled.GetBoolean());
        Assert.Contains("FutureAudioDiagnostics", JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void TryLoad_TrackLoadTraceSetting_IsPreserved()
    {
        string json = $"{{\"SettingsSchemaVersion\": {AppSettings.CurrentSettingsSchemaVersion}, \"TrackLoadTraceEnabled\": true}}";

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.True(settings!.TrackLoadTraceEnabled);
    }

    [Fact]
    public void TryLoad_EmptyObject_SucceedsWithDefaults()
    {
        bool result = TryLoad("{}", out AppSettings? settings, out string? failure);

        Assert.True(result);
        Assert.NotNull(settings);
        Assert.Null(failure);
        Assert.Equal("Dark", settings!.Theme);
        Assert.False(settings.TrackLoadTraceEnabled);
        Assert.Equal(AppSettings.CurrentSettingsSchemaVersion, settings.SettingsSchemaVersion);
    }

    [Fact]
    public void TryLoad_RetiredWasapiExclusiveSetting_IsIgnored()
    {
        // Старые профили могли содержать opt-in Exclusive. После удаления режима неизвестное
        // JSON-поле не должно ломать загрузку и не требует ручного редактирования settings.json.
        string json = $"{{\"SettingsSchemaVersion\": {AppSettings.CurrentSettingsSchemaVersion}, \"UseWasapiExclusiveMode\": true}}";

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.NotNull(settings);
        Assert.Equal(AppSettings.CurrentSettingsSchemaVersion, settings!.SettingsSchemaVersion);
    }

    [Fact]
    public void TryLoad_InvalidEnumLikeValue_FallsBackToDefault()
    {
        bool result = TryLoad("{\"Theme\": \"Neon\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Dark", settings!.Theme);
    }

    [Fact]
    public void TryLoad_ValidEnumLikeValue_IsPreserved()
    {
        bool result = TryLoad("{\"Theme\": \"Light\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Light", settings!.Theme);
    }

    [Theory]
    [InlineData("Slider")]
    [InlineData("Waveform")]
    [InlineData("Material")]
    [InlineData("MaterialSlider")]
    public void TryLoad_ProgressBarStyle_KnownValuesArePreserved(string style)
    {
        bool result = TryLoad("{\"ProgressBarStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.ProgressBarStyle);
    }

    [Fact]
    public void TryLoad_UnknownProgressBarStyle_FallsBackToSlider()
    {
        bool result = TryLoad("{\"ProgressBarStyle\": \"Rainbow\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Slider", settings!.ProgressBarStyle);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Material")]
    [InlineData("Miuix")]
    public void TryLoad_SliderStyle_KnownValuesArePreserved(string style)
    {
        bool result = TryLoad("{\"SliderStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.SliderStyle);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Miuix")]
    public void TryLoad_ToggleStyle_KnownValuesArePreserved(string style)
    {
        bool result = TryLoad("{\"ToggleStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.ToggleStyle);
    }

    [Fact]
    public void TryLoad_UnknownToggleStyle_FallsBackToDefault()
    {
        bool result = TryLoad("{\"ToggleStyle\": \"Neon\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Default", settings!.ToggleStyle);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Glass")]
    [InlineData("Depth")]
    public void TryLoad_CardStyle_KnownValuesArePreserved(string style)
    {
        bool result = TryLoad("{\"CardStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.CardStyle);
    }

    [Fact]
    public void TryLoad_UnknownSliderStyle_FallsBackToDefault()
    {
        bool result = TryLoad("{\"SliderStyle\": \"Neon\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Default", settings!.SliderStyle);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Material")]
    [InlineData("MaterialSlider")]
    public void TryLoad_MiniPlayerProgressStyle_KnownValuesArePreserved(string style)
    {
        bool result = TryLoad("{\"MiniPlayerProgressStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.MiniPlayerProgressStyle);
    }

    [Fact]
    public void TryLoad_UnknownMiniPlayerProgressStyle_FallsBackToDefault()
    {
        bool result = TryLoad("{\"MiniPlayerProgressStyle\": \"Neon\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Default", settings!.MiniPlayerProgressStyle);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Material")]
    [InlineData("MaterialSlider")]
    public void TryLoad_MiniPlayerArtworkProgressStyle_KnownValuesArePreserved(string style)
    {
        bool result = TryLoad("{\"MiniPlayerArtworkProgressStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.MiniPlayerArtworkProgressStyle);
    }

    [Fact]
    public void TryLoad_UnknownMiniPlayerArtworkProgressStyle_FallsBackToDefault()
    {
        bool result = TryLoad("{\"MiniPlayerArtworkProgressStyle\": \"Neon\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Default", settings!.MiniPlayerArtworkProgressStyle);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Vinyl")]
    [InlineData("StaticCircle")]
    public void TryLoad_MiniPlayerArtworkStyle_KnownValuesArePreserved(string style)
    {
        bool result = TryLoad("{\"MiniPlayerArtworkStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.MiniPlayerArtworkStyle);
    }

    [Fact]
    public void TryLoad_InvalidAccentColorHex_FallsBackToDefault()
    {
        bool result = TryLoad("{\"AccentColorHex\": \"not-a-color\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("#0078D4", settings!.AccentColorHex);
    }

    [Fact]
    public void TryLoad_ValidAccentColorHex_IsPreserved()
    {
        bool result = TryLoad("{\"AccentColorHex\": \"#FF00AA\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("#FF00AA", settings!.AccentColorHex);
    }

    [Theory]
    [InlineData(0.5, 0.85)] // ниже минимума — прижимается к 0.85
    [InlineData(2.0, 1.35)] // выше максимума — прижимается к 1.35
    [InlineData(1.1, 1.1)]  // в допустимом диапазоне — не меняется
    public void TryLoad_InterfaceScale_IsClampedToAllowedRange(double input, double expected)
    {
        // Проверяем нормализацию современной настройки. Без SettingsSchemaVersion файл
        // трактуется как legacy schema 0, а её миграция намеренно задаёт нейтральный масштаб 1.0.
        string json = JsonSerializer.Serialize(new
        {
            SettingsSchemaVersion = AppSettings.CurrentSettingsSchemaVersion,
            InterfaceScale = input
        });

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(expected, settings!.InterfaceScale, precision: 5);
    }

    [Theory]
    [InlineData(0.25, 2.0)]
    [InlineData(1.5, 2.0)]
    [InlineData(5.0, 4.0)]
    [InlineData(2.5, 2.5)]
    public void TryLoad_MiniArtworkProgressThickness_IsClampedToSafeRange(double input, double expected)
    {
        string json = JsonSerializer.Serialize(new
        {
            SettingsSchemaVersion = AppSettings.CurrentSettingsSchemaVersion,
            MiniPlayerArtworkProgressThickness = input
        });

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(expected, settings!.MiniPlayerArtworkProgressThickness, precision: 5);
    }

    [Fact]
    public void TryLoad_MiniPlayerMenuActions_KeepsSavedEmptyListAsFullMenu()
    {
        string json = JsonSerializer.Serialize(new
        {
            SettingsSchemaVersion = AppSettings.CurrentSettingsSchemaVersion,
            DisabledMiniPlayerContextMenuActions = Array.Empty<string>()
        });

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Empty(settings!.DisabledMiniPlayerContextMenuActions);
    }

    [Fact]
    public void TryLoad_MiniPlayerMenuActions_UsesDefaultsWhenSettingIsAbsent()
    {
        string json = JsonSerializer.Serialize(new
        {
            SettingsSchemaVersion = AppSettings.CurrentSettingsSchemaVersion
        });

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(
            new AppSettings().DisabledMiniPlayerContextMenuActions,
            settings!.DisabledMiniPlayerContextMenuActions);
    }

    [Fact]
    public void TryLoad_LegacySchemaWithoutVersion_UsesNeutralInterfaceScale()
    {
        bool result = TryLoad("{\"InterfaceScale\": 1.35}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(1.0, settings!.InterfaceScale, precision: 5);
        Assert.Equal(AppSettings.CurrentSettingsSchemaVersion, settings.SettingsSchemaVersion);
    }

    [Fact]
    public void TryLoad_VolumeAboveMax_IsClampedToOne()
    {
        bool result = TryLoad("{\"SavedVolume\": 5.5}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(1.0, settings!.SavedVolume, precision: 5); // 5.5 выше максимума 1.0 — прижимается
    }

    [Fact]
    public void TryLoad_PinnedTrackNotInFavorites_IsDropped()
    {
        string json = """
        {
            "FavoriteTracks": ["C:\\Music\\a.mp3"],
            "PinnedFavoriteTracks": ["C:\\Music\\a.mp3", "C:\\Music\\b.mp3"]
        }
        """;

        bool result = TryLoad(json, out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Single(settings!.PinnedFavoriteTracks);
        Assert.Equal("C:\\Music\\a.mp3", settings.PinnedFavoriteTracks[0]);
    }

    [Fact]
    public void TryLoad_UnknownUpdateDownloadSource_FallsBackToGitHub()
    {
        bool result = TryLoad("{\"UpdateDownloadSource\": \"SomeRandomMirror\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("GitHub", settings!.UpdateDownloadSource);
    }

    [Theory]
    [InlineData("Sidebar")]
    [InlineData("Pills")]
    [InlineData("FloatingBar")]
    public void TryLoad_KnownSettingsNavigationStyle_IsKept(string style)
    {
        bool result = TryLoad("{\"SettingsNavigationStyle\": \"" + style + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(style, settings!.SettingsNavigationStyle);
    }

    [Fact]
    public void TryLoad_UnknownSettingsNavigationStyle_FallsBackToSidebar()
    {
        // «Tabs» был в промежуточной сборке и убран: такое значение тоже должно безопасно вернуться к боковой панели.
        bool result = TryLoad("{\"SettingsNavigationStyle\": \"Tabs\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Sidebar", settings!.SettingsNavigationStyle);
        Assert.Equal("Sidebar", new AppSettings().SettingsNavigationStyle);
        Assert.False(new AppSettings().SettingsNavigationShowLabels);
    }

    [Theory]
    [InlineData("Below")]
    [InlineData("Selected")]
    public void TryLoad_KnownSettingsNavigationLabelMode_IsKept(string mode)
    {
        bool result = TryLoad("{\"SettingsNavigationLabelMode\": \"" + mode + "\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal(mode, settings!.SettingsNavigationLabelMode);
    }

    [Fact]
    public void TryLoad_UnknownSettingsNavigationLabelMode_FallsBackToBelow()
    {
        bool result = TryLoad("{\"SettingsNavigationLabelMode\": \"Inline\"}", out AppSettings? settings, out _);

        Assert.True(result);
        Assert.Equal("Below", settings!.SettingsNavigationLabelMode);
    }
}
