using System.IO;
using System.Text.Json;

namespace Lumisense;

// Формат файла для переноса настроек плеера на другой компьютер (.lumi) — обычный JSON с
// другим расширением, тот же подход, что и у settings.json (см. SettingsManager.Load/Save).
public class LumiProfile
{
    public int FormatVersion { get; set; } = 1;
    public DateTime ExportedAtUtc { get; set; } = DateTime.UtcNow;

    // Только предпочтения (тема, акцент, эквалайзер, хоткеи, мини-плеер): плейлист, избранное и локальные
    // для компьютера поля (последний трек, статистика, состояние окна) не входят, см. CloneSettingsForExport.
    public AppSettings Settings { get; set; } = new();
}

public static class LumiProfileIO
{
    public const string FileExtension = ".lumi";
    public const string FileFilter = "Профиль Lumisense (*.lumi)|*.lumi";

    private const long MaxProfileBytes = 4L * 1024 * 1024;
    private const int MaxJsonDepth = 16;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        MaxDepth = MaxJsonDepth
    };

    internal static JsonSerializerOptions Options => JsonOptions;

    public static void Export(string filePath, AppSettings liveSettings)
    {
        var profile = new LumiProfile { Settings = CloneSettingsForExport(liveSettings) };
        File.WriteAllText(filePath, JsonSerializer.Serialize(profile, JsonOptions));
    }

    // JSON-круг вместо ручного копирования: полный клон без риска расшарить вложенные списки с живыми настройками.
    private static AppSettings CloneSettingsForExport(AppSettings source)
    {
        var clone = JsonSerializer.Deserialize<AppSettings>(
            JsonSerializer.Serialize(source, JsonOptions), JsonOptions)!;

        clone.SavedPlaylistFolders = new List<SavedPlaylistFolder>();
        clone.SavedPlaylist = null;
        clone.FavoriteTracks = new List<string>();
        clone.PinnedFavoriteTracks = new List<string>();
        clone.LastTrackPath = null;
        clone.LastPositionSeconds = 0;
        clone.WasPlayingOnClose = false;
        clone.WasMiniPlayerOnClose = false;
        clone.RecentPlayedTracks = [];
        clone.ShuffleHistory = new List<string>();
        clone.ShuffleHistoryIndex = -1;
        clone.ShuffleBag = new List<string>();
        clone.SavedQueue = new List<string>();
        clone.PlayCounts = new Dictionary<string, int>();
        clone.TotalListenSeconds = 0;
        clone.StatsStartedAt = null;
        clone.ListenSecondsByDay = new Dictionary<string, int>();

        return clone;
    }

    // null — файл не читается (не .lumi, повреждён, не JSON и т.п.).
    public static LumiProfile? TryReadFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath) || new FileInfo(filePath).Length > MaxProfileBytes)
                return null;

            var json = File.ReadAllText(filePath);
            var profile = JsonSerializer.Deserialize<LumiProfile>(json, JsonOptions);
            return profile is not null && profile.FormatVersion == 1 && IsSafeSettings(profile.Settings)
                ? profile
                : null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsSafeSettings(AppSettings settings)
    {
        if ((settings.Language?.Length ?? 0) > 8 || (settings.AccentColorHex?.Length ?? 0) > 32 || (settings.WindowBackdropType?.Length ?? 0) > 32 ||
            (settings.ProgressBarStyle?.Length ?? 0) > 32 || (settings.SliderStyle?.Length ?? 0) > 32 || (settings.ToggleStyle?.Length ?? 0) > 32 || (settings.CardStyle?.Length ?? 0) > 32 || (settings.RepeatMode?.Length ?? 0) > 32 ||
            (settings.MiniPlayerSecondaryButton?.Length ?? 0) > 32 || (settings.MiniPlayerInfoMode?.Length ?? 0) > 32 ||
            (settings.MiniPlayerArtworkStyle?.Length ?? 0) > 32 ||
            (settings.MiniPlayerProgressStyle?.Length ?? 0) > 32 || (settings.MiniPlayerArtworkProgressStyle?.Length ?? 0) > 32 ||
            (settings.OutputDeviceName?.Length ?? 0) > 128 ||
            (settings.LyricsSearchPolicy?.Length ?? 0) > 32 ||
            (settings.TrackChangeToastPolicy?.Length ?? 0) > 32 ||
            (settings.MiniPlayerArtworkProgressColorMode?.Length ?? 0) > 32 ||
            (settings.MiniPlayerArtworkProgressColorHex?.Length ?? 0) > 32 ||
            (settings.FileNameNormalizationTemplate?.Length ?? 0) > 180 ||
            (settings.IconPack?.Length ?? 0) > 32 || (settings.AppIcon?.Length ?? 0) > 32 || (settings.WasapiMode?.Length ?? 0) > 32 ||
            (settings.TrackChangeToastArtSide?.Length ?? 0) > 32 || (settings.TrackChangeToastTextAlignment?.Length ?? 0) > 32)
            return false;

        if (settings.TrackChangeToastPolicy is not "EveryTrackChange" and not "PlaybackOnly" and not "ManualOnly")
            return false;
        if (settings.LyricsSearchPolicy is not "LocalOnly" and not "AutoExact" and not "ManualOnly")
            return false;
        if (!double.IsFinite(settings.InterfaceScale) || settings.InterfaceScale < AccessibilityPreferences.MinimumInterfaceScale ||
            settings.InterfaceScale > AccessibilityPreferences.MaximumInterfaceScale)
            return false;
        if (!double.IsFinite(settings.SyncedLyricsFontSize) || settings.SyncedLyricsFontSize < 11 || settings.SyncedLyricsFontSize > 28 ||
            settings.SyncedLyricsFadeStrength is < 0 or > 100 ||
            settings.SyncedLyricsScalePercent is < LyricsHighlightStyle.MinScalePercent or > LyricsHighlightStyle.MaxScalePercent ||
            settings.SyncedLyricsVisibleLines is < 0 or > LyricsHighlightStyle.MaxVisibleLines ||
            settings.NowPlayingLyricsFontSize is < LyricsHighlightStyle.MinNowPlayingFontSize or > LyricsHighlightStyle.MaxNowPlayingFontSize ||
            settings.SyncedLyricsGlowStrength is < 0 or > 100 ||
            settings.SyncedLyricsBlurStrength is < LyricsHighlightStyle.MinBlurStrength or > LyricsHighlightStyle.MaxBlurStrength ||
            (settings.SyncedLyricsHighlightEffect?.Length ?? 0) > 32 ||
            (settings.LyricsTextAlignment?.Length ?? 0) > 32 ||
            (settings.FavoriteHeartAnimation?.Length ?? 0) > 32 ||
            (settings.MiniPlayerSizePreset?.Length ?? 0) > 32 ||
            (settings.MiniPlayerStyle?.Length ?? 0) > 32 ||
            (settings.NowPlayingBackground?.Length ?? 0) > 32 ||
            (settings.NowPlayingBackgroundColor?.Length ?? 0) > 16 ||
            (settings.AlbumArtTransitionStyle?.Length ?? 0) > 32 ||
            (settings.SettingsNavigationStyle?.Length ?? 0) > 32 ||
            (settings.SettingsNavigationLabelMode?.Length ?? 0) > 32)
            return false;
        if (settings.IslandScalePercent is < 80 or > 120 || settings.IslandWidthPercent is < 80 or > 130 || settings.IslandCornerRadiusPercent is < 50 or > 115 || settings.IslandCoverGlowPercent is < 30 or > 150 || settings.IslandTopGap is < 0 or > 40
            || settings.IslandHideSeconds is < 3 or > 60 || settings.IslandCollapseSeconds is < 1 or > 15)
            return false;
        if (!double.IsFinite(settings.PlaybackSpeed) || settings.PlaybackSpeed < 0.5 || settings.PlaybackSpeed > 2.0)
            return false;
        if (!double.IsFinite(settings.PlaybackPitchSemitones) || settings.PlaybackPitchSemitones < -12.0 || settings.PlaybackPitchSemitones > 12.0)
            return false;

        if ((settings.EqualizerPresets?.Count ?? int.MaxValue) > 100 ||
            (settings.SavedPlaylistFolders?.Count ?? int.MaxValue) > 100 ||
            (settings.DisabledTrackContextMenuActions?.Count ?? int.MaxValue) > 20 ||
            (settings.DisabledMiniPlayerContextMenuActions?.Count ?? int.MaxValue) > 20 ||
            (settings.DisabledIslandMenuActions?.Count ?? int.MaxValue) > 20 ||
            HasOverlongHotkey(settings))
            return false;

        return settings.EqualizerPresets is not null && settings.DisabledTrackContextMenuActions is not null &&
               settings.DisabledTrackContextMenuActions.All(action => (action?.Length ?? int.MaxValue) <= 64) &&
               settings.DisabledIslandMenuActions is not null &&
               settings.DisabledIslandMenuActions.All(action => (action?.Length ?? int.MaxValue) <= 64) &&
               settings.DisabledMiniPlayerContextMenuActions is not null &&
               settings.DisabledMiniPlayerContextMenuActions.All(action => (action?.Length ?? int.MaxValue) <= 64) &&
               settings.EqualizerPresets.All(p =>
                   p is not null && (p.Name?.Length ?? int.MaxValue) <= 200 && p.GainsDb is not null &&
                   p.GainsDb.Length <= 32 && p.GainsDb.All(double.IsFinite) && p.GainsDb.All(g => g >= -100 && g <= 100));
    }

    // Все горячие клавиши (HotkeyBinding) проверяются одним правилом, чтобы новая клавиша не осталась без проверки.
    private static bool HasOverlongHotkey(AppSettings settings) =>
        typeof(AppSettings).GetProperties()
            .Where(property => property.PropertyType == typeof(HotkeyBinding))
            .Any(property => ((HotkeyBinding?)property.GetValue(settings))?.Key?.Length > 64);

    // Явный allowlist намеренно не использует reflection: добавление нового свойства в
    // AppSettings не должно автоматически сделать его импортируемым или сбрасываемым.
    // Настройки этого компьютера (CopyMachineSpecificSettings) импорт не трогает: позиции окон, устройство вывода и режим
    // WASAPI зависят от мониторов и звуковой карты, на другом компьютере окно оказалось бы за экраном, а режим не заработал бы.
    public static void Apply(AppSettings imported, AppSettings live)
    {
        CopyTransferableSettings(imported, live);
        MergeEqualizerPresets(imported, live);
    }

    // Пресеты эквалайзера — пользовательские данные, а не настройки поведения: они не заменяются, а добавляются к своим.
    // Совпадающая по имени и значениям запись пропускается (повторный импорт не плодит копии), одноимённая с другими
    // значениями получает суффикс — как при импорте одиночного пресета из файла.
    private static void MergeEqualizerPresets(AppSettings imported, AppSettings live)
    {
        const int MaxPresets = 100;

        foreach (EqualizerPreset preset in imported.EqualizerPresets ?? new List<EqualizerPreset>())
        {
            if (live.EqualizerPresets.Count >= MaxPresets) break;
            if (preset is null || string.IsNullOrWhiteSpace(preset.Name) || preset.GainsDb is null || preset.GainsDb.Length == 0) continue;

            // Фильтр режет усиление до ±12 дБ (см. импорт одиночного пресета), поэтому значения приводим к этому диапазону.
            double[] gains = preset.GainsDb
                .Select(gain => Math.Clamp(gain, EqualizerSampleProvider.MinGainDb, EqualizerSampleProvider.MaxGainDb))
                .ToArray();

            string baseName = preset.Name.Trim();
            if (live.EqualizerPresets.Any(existing => existing.Name == baseName && existing.GainsDb.SequenceEqual(gains)))
                continue;

            string name = baseName;
            int suffix = 2;
            while (live.EqualizerPresets.Any(existing => existing.Name == name))
                name = $"{baseName} ({suffix++})";

            live.EqualizerPresets.Add(new EqualizerPreset { Name = name, GainsDb = gains });
        }
    }

    // Сбрасывает только настройки поведения и интерфейса, сохраняя пользовательские данные,
    // статистику, пресеты и состояние текущего сеанса.
    public static void ResetToDefaults(AppSettings live)
    {
        var defaults = new AppSettings();
        CopyTransferableSettings(defaults, live);
        CopyMachineSpecificSettings(defaults, live);
    }

    // Только сброс настроек: возвращает положение окон, устройство вывода и режим WASAPI к значениям по умолчанию.
    // В импорт профиля эти поля не входят (см. Apply).
    private static void CopyMachineSpecificSettings(AppSettings source, AppSettings target)
    {
        target.OutputDeviceName = source.OutputDeviceName;
        target.MiniPlayerLeft = source.MiniPlayerLeft;
        target.MiniPlayerTop = source.MiniPlayerTop;
        target.SettingsWindowLeft = source.SettingsWindowLeft;
        target.SettingsWindowTop = source.SettingsWindowTop;
        if (source.WasapiMode is "Shared" or "Exclusive")
            target.WasapiMode = source.WasapiMode;
    }

    internal static void CopyTransferableSettings(AppSettings source, AppSettings target)
    {
        target.Theme = source.Theme;
        target.Language = source.Language;
        target.ChangelogAutoTranslate = source.ChangelogAutoTranslate;
        target.AccentColorMode = source.AccentColorMode;
        target.AccentColorHex = source.AccentColorHex;
        target.InterfaceScale = source.InterfaceScale;
        target.ReduceMotion = source.ReduceMotion;
        target.DisabledAnimationAreas = AnimationAreas.Normalize(source.DisabledAnimationAreas);
        target.ContextMenuOrder = ContextMenuOrdering.Normalize(source.ContextMenuOrder);
        // Профиль мог быть сохранён с более широкими допусками: приводим к диапазону слайдера, а не отклоняем весь файл.
        target.SyncedLyricsFontSize = Math.Clamp(source.SyncedLyricsFontSize, LyricsHighlightStyle.MinSyncedFontSize, LyricsHighlightStyle.MaxSyncedFontSize);
        target.SyncedLyricsHighlightEffect = source.SyncedLyricsHighlightEffect;
        target.SyncedLyricsScaleActiveLine = source.SyncedLyricsScaleActiveLine;
        target.SyncedLyricsFadeDistantLines = source.SyncedLyricsFadeDistantLines;
        target.SyncedLyricsFadeStrength = source.SyncedLyricsFadeStrength;
        target.SyncedLyricsScalePercent = source.SyncedLyricsScalePercent;
        target.SyncedLyricsVisibleLines = source.SyncedLyricsVisibleLines;
        target.NowPlayingLyricsFontSize = source.NowPlayingLyricsFontSize;
        target.SyncedLyricsBlurInactive = source.SyncedLyricsBlurInactive;
        target.SyncedLyricsGlowStrength = Math.Clamp(source.SyncedLyricsGlowStrength, LyricsHighlightStyle.MinGlowStrength, LyricsHighlightStyle.MaxGlowStrength);
        target.SyncedLyricsBlurStrength = source.SyncedLyricsBlurStrength;
        target.SyncedLyricsTransition = LyricsTransitionStyle.Normalize(source.SyncedLyricsTransition);
        target.CustomLyricsPresets = (source.CustomLyricsPresets ?? new List<LyricsPreset>())
            .Where(preset => preset is { Name.Length: > 0 and <= 40 } && !LyricsPreset.IsBuiltInName(preset.Name))
            .Select(preset => preset.Clone())
            .ToList();
        target.LyricsPresetName = source.LyricsPresetName is { Length: <= 40 } presetName ? presetName : string.Empty;
        target.CoverBaseFromCover = source.CoverBaseFromCover;
        target.WindowBackdropType = source.WindowBackdropType;
        target.ProgressBarStyle = source.ProgressBarStyle;
        target.SliderStyle = source.SliderStyle;
        target.ToggleStyle = source.ToggleStyle;
        target.CardStyle = source.CardStyle;
        target.AlwaysOnTop = source.AlwaysOnTop;
        target.RememberVolume = source.RememberVolume;
        target.SavedVolume = source.SavedVolume;
        target.UseLogarithmicVolume = source.UseLogarithmicVolume;
        target.ReplayGainEnabled = source.ReplayGainEnabled;
        target.LoudnessScanEnabled = source.LoudnessScanEnabled;
        target.ReplayGainAlbumMode = source.ReplayGainAlbumMode;
        target.ReplayGainPreampDb = source.ReplayGainPreampDb;
        target.PlaybackChannelMode = source.PlaybackChannelMode;
        target.PlaybackBalance = source.PlaybackBalance;
        target.TrackStateBadgeMode = source.TrackStateBadgeMode;
        target.TrackStateBadgeShowState = source.TrackStateBadgeShowState;
        target.TrackStateBadgeShowExtension = source.TrackStateBadgeShowExtension;
        target.TrackStateBadgeShowBitrate = source.TrackStateBadgeShowBitrate;
        target.TrackStateBadgeShowSampleRate = source.TrackStateBadgeShowSampleRate;
        target.TrackStateBadgeShowFileSize = source.TrackStateBadgeShowFileSize;
        target.LyricsDisplayMode = source.LyricsDisplayMode;
        target.ProgressAppearanceScope = source.ProgressAppearanceScope;
        target.NowPlayingProgressStyle = source.NowPlayingProgressStyle;
        target.ProgressAppearanceMain = (source.ProgressAppearanceMain ?? new ProgressBarAppearance()).Clone();
        target.ProgressAppearanceNowPlaying = (source.ProgressAppearanceNowPlaying ?? new ProgressBarAppearance()).Clone();
        target.ProgressAppearanceMini = (source.ProgressAppearanceMini ?? new ProgressBarAppearance()).Clone();
        target.DiscordRichPresenceEnabled = source.DiscordRichPresenceEnabled;
        target.DiscordRichPresenceShowTrackInfo = source.DiscordRichPresenceShowTrackInfo;
        target.DiscordRichPresenceShowTimeline = source.DiscordRichPresenceShowTimeline;
        target.DiscordRichPresenceShowWhenPaused = source.DiscordRichPresenceShowWhenPaused;
        target.PlaybackSpeed = source.PlaybackSpeed;
        target.PlaybackPitchSemitones = source.PlaybackPitchSemitones;
        target.PlaybackSpeedChangesPitch = source.PlaybackSpeedChangesPitch;
        target.LimiterEnabled = source.LimiterEnabled;
        target.DeviceSoundProfilesEnabled = source.DeviceSoundProfilesEnabled;
        target.MinimizeToTrayOnClose = source.MinimizeToTrayOnClose;
        target.StartHiddenInTray = source.StartHiddenInTray;
        target.TaskbarActions = [.. source.TaskbarActions];
        target.NeverAutoPlayLastTrackOnStartup = source.NeverAutoPlayLastTrackOnStartup;
        target.IsPlaylistVisible = source.IsPlaylistVisible;
        target.PlayerViewMode = source.PlayerViewMode;
        if (source.MainWindowLayout is "Classic" or "Glass" or "Vinyl" or "Compact" or "Poster" or "Center") target.MainWindowLayout = source.MainWindowLayout;
        if (source.CompactCoverAlignment is "Left" or "Center") target.CompactCoverAlignment = source.CompactCoverAlignment;
        target.LibraryTileSize = source.LibraryTileSize;
        target.GlassControlsBackground = source.GlassControlsBackground;
        target.CenterTintedBackground = source.CenterTintedBackground;
        target.CenterControlsBackground = source.CenterControlsBackground;
        target.AutoMetadataEnabled = source.AutoMetadataEnabled;
        target.AutoMetadataFingerprint = source.AutoMetadataFingerprint;
        target.AutoMetadataSourceFlags = source.AutoMetadataSourceFlags;
        target.ControlButtonsBackground = source.ControlButtonsBackground;
        target.PlayButtonAccentBackground = source.PlayButtonAccentBackground;
        target.PlayButtonRound = source.PlayButtonRound;
        target.ClassicShowSideButtons = source.ClassicShowSideButtons;
        target.ClassicControlSlots = MainWindow.NormalizeClassicSlots(source.ClassicControlSlots);
        target.IsShuffleEnabled = source.IsShuffleEnabled;
        target.RepeatMode = source.RepeatMode;
        target.AlbumArtTransitionEnabled = source.AlbumArtTransitionEnabled;
        if (source.AlbumArtTransitionStyle is "Slide" or "Carousel")
            target.AlbumArtTransitionStyle = source.AlbumArtTransitionStyle;
        target.AlbumArtGesturesEnabled = source.AlbumArtGesturesEnabled;
        target.MiniPlayerOpacity = source.MiniPlayerOpacity;
        target.MiniPlayerArtworkStyle = source.MiniPlayerArtworkStyle;
        target.MiniPlayerProgressStyle = source.MiniPlayerProgressStyle;
        target.MiniPlayerArtworkProgressStyle = source.MiniPlayerArtworkProgressStyle;
        target.MiniPlayerAlwaysOnTop = source.MiniPlayerAlwaysOnTop;
        target.MiniPlayerPinned = source.MiniPlayerPinned;
        target.MiniPlayerSnapToEdges = source.MiniPlayerSnapToEdges;
        target.MiniPlayerSecondaryButton = source.MiniPlayerSecondaryButton;
        target.MiniPlayerInfoMode = source.MiniPlayerInfoMode;
        target.MiniPlayerArtistMarquee = source.MiniPlayerArtistMarquee;
        target.LyricsSearchPolicy = source.LyricsSearchPolicy;
        target.ShowTrackChangeToast = source.ShowTrackChangeToast;
        target.TrackChangeToastPolicy = source.TrackChangeToastPolicy;
        target.TrackChangeToastPosition = source.TrackChangeToastPosition;
        target.TrackChangeToastCustomX = source.TrackChangeToastCustomX;
        target.TrackChangeToastColorMode = source.TrackChangeToastColorMode;
        target.TrackChangeToastColorHex = source.TrackChangeToastColorHex;
        target.TrackChangeToastColorStrength = source.TrackChangeToastColorStrength;
        target.TrackChangeToastCustomY = source.TrackChangeToastCustomY;
        target.TrackChangeToastMonitor = source.TrackChangeToastMonitor;
        target.TrackChangeToastSize = source.TrackChangeToastSize;
        target.TrackChangeToastWidth = source.TrackChangeToastWidth;
        target.TrackChangeToastOpacity = source.TrackChangeToastOpacity;
        target.TrackChangeToastArtNextToText = source.TrackChangeToastArtNextToText;
        target.MiniPlayerButtonsLayout = source.MiniPlayerButtonsLayout;
        target.MiniPlayerShowProgress = source.MiniPlayerShowProgress;
        target.MiniPlayerShowArtworkProgress = source.MiniPlayerShowArtworkProgress;
        target.MiniPlayerArtworkProgressColorMode = source.MiniPlayerArtworkProgressColorMode;
        target.MiniPlayerArtworkProgressColorHex = source.MiniPlayerArtworkProgressColorHex;
        target.HotkeyPlayPause = source.HotkeyPlayPause;
        target.HotkeyNext = source.HotkeyNext;
        target.HotkeyPrevious = source.HotkeyPrevious;
        target.HotkeyStop = source.HotkeyStop;
        target.HotkeyVolumeUp = source.HotkeyVolumeUp;
        target.HotkeyVolumeDown = source.HotkeyVolumeDown;
        target.HotkeyMute = source.HotkeyMute;
        target.HotkeyShuffle = source.HotkeyShuffle;
        target.HotkeyRepeat = source.HotkeyRepeat;
        target.HotkeySeekForward = source.HotkeySeekForward;
        target.HotkeySeekBackward = source.HotkeySeekBackward;
        target.HotkeyDeleteTrack = source.HotkeyDeleteTrack;
        target.ShuffleMode = source.ShuffleMode;
        target.UpdateDownloadSource = source.UpdateDownloadSource;
        target.EqualizerEnabled = source.EqualizerEnabled;
        target.EqualizerAutoHeadroom = source.EqualizerAutoHeadroom;
        target.EqualizerBandGainsDb = source.EqualizerBandGainsDb.ToArray();
        target.EqualizerAutoEqText = source.EqualizerAutoEqText;
        target.EqualizerAutoEqName = source.EqualizerAutoEqName;
        target.DiscordRichPresenceShowCoverArt = source.DiscordRichPresenceShowCoverArt;
        target.DiscordRichPresenceShowButtons = source.DiscordRichPresenceShowButtons;
        target.DiscordRichPresenceShowDownloadButton = source.DiscordRichPresenceShowDownloadButton;
        target.ResourceWatchdogEnabled = source.ResourceWatchdogEnabled;
        target.AutoRefreshPlaylistFolders = source.AutoRefreshPlaylistFolders;
        target.GameOverlayCompatibilityMode = source.GameOverlayCompatibilityMode;
        target.GameOverlayCompatibilityAutoDetect = source.GameOverlayCompatibilityAutoDetect;
        target.HotkeyToggleFavorite = source.HotkeyToggleFavorite;
        target.HotkeyToggleLyrics = source.HotkeyToggleLyrics;
        target.HotkeyToggleMiniPlayer = source.HotkeyToggleMiniPlayer;
        target.DisabledMiniPlayerContextMenuActions = MiniPlayerContextMenuActions.NormalizeDisabledActions(source.DisabledMiniPlayerContextMenuActions);

        // Строковые значения и число принимаем только допустимые (профиль мог прийти из другой версии), иначе остаётся текущее.
        if (IconPacks.IsKnown(source.IconPack))
            target.IconPack = source.IconPack;
        if (AppIcons.IsKnown(source.AppIcon))
            target.AppIcon = source.AppIcon;
        if (source.TrackChangeToastArtSide is "Left" or "Right")
            target.TrackChangeToastArtSide = source.TrackChangeToastArtSide;
        if (source.LyricsTextAlignment is "Left" or "Center" or "Right")
            target.LyricsTextAlignment = source.LyricsTextAlignment;
        if (HeartAnimation.IsKnown(source.FavoriteHeartAnimation))
            target.FavoriteHeartAnimation = source.FavoriteHeartAnimation;
        target.HideCoverInLyricsPanel = source.HideCoverInLyricsPanel;
        target.UseExtraLyricsSource = source.UseExtraLyricsSource;
        target.UseNetEaseLyrics = source.UseNetEaseLyrics;
        target.UseQqMusicLyrics = source.UseQqMusicLyrics;
        target.UseKugouLyrics = source.UseKugouLyrics;
        target.UsePaxsenixLyrics = source.UsePaxsenixLyrics;
        target.UseBetterLyrics = source.UseBetterLyrics;
        target.UseBinimumLyrics = source.UseBinimumLyrics;
        target.UseLyricsPlusLyrics = source.UseLyricsPlusLyrics;
        target.UseDeezerLyrics = source.UseDeezerLyrics;
        target.UseLrcMuxLyrics = source.UseLrcMuxLyrics;
        target.UseUnisonLyrics = source.UseUnisonLyrics;
        if (source.LyricsManualSearchSource is "All" or "LRCLIB" or "NetEase" or "QQ Music" or "Kugou" or "Paxsenix" or "Better Lyrics" or "Binimum" or "LyricsPlus" or "Deezer" or "LRCMUX" or "Unison")
            target.LyricsManualSearchSource = source.LyricsManualSearchSource;
        if (source.NowPlayingBackground is "Clouds" or "Mesh" or "Cover" or "Solid" or "None")
            target.NowPlayingBackground = source.NowPlayingBackground;
        // Профиль мог прийти из файла без этого поля: null здесь возможен, хотя в AppSettings свойство не помечено как nullable.
        string? backgroundColor = source.NowPlayingBackgroundColor;
        if (backgroundColor is not null && System.Text.RegularExpressions.Regex.IsMatch(backgroundColor, "^#[0-9A-Fa-f]{6}$"))
            target.NowPlayingBackgroundColor = backgroundColor;
        if (source.SettingsNavigationStyle is "Sidebar" or "Pills" or "FloatingBar")
            target.SettingsNavigationStyle = source.SettingsNavigationStyle;
        target.SettingsNavigationShowLabels = source.SettingsNavigationShowLabels;
        if (source.SettingsNavigationLabelMode is "Below" or "Selected")
            target.SettingsNavigationLabelMode = source.SettingsNavigationLabelMode;
        if (source.MiniPlayerStyle is "Classic" or "Island")
            target.MiniPlayerStyle = source.MiniPlayerStyle;
        target.IslandMonitor = source.IslandMonitor;
        target.IslandScalePercent = source.IslandScalePercent;
        target.IslandWidthPercent = source.IslandWidthPercent;
        target.IslandHideSystemToast = source.IslandHideSystemToast;
        target.DisabledIslandMenuActions = [.. source.DisabledIslandMenuActions.Where(action => action is { Length: > 0 and <= 64 }).Distinct().Take(20)];
        target.IslandTopGap = source.IslandTopGap;
        target.IslandHideSeconds = source.IslandHideSeconds;
        target.IslandCollapseSeconds = source.IslandCollapseSeconds;
        target.IslandTrackToast = source.IslandTrackToast;
        target.IslandAutoCollapse = source.IslandAutoCollapse;
        target.IslandShowEqualizer = source.IslandShowEqualizer;
        if (source.IslandEqualizerStyle is "Center" or "Meter" or "Wave") target.IslandEqualizerStyle = source.IslandEqualizerStyle;
        target.IslandEqualizerLevel = LevelFollower.NormalizeName(source.IslandEqualizerLevel);
        target.IslandCompactShowDevice = source.IslandCompactShowDevice;
        target.DeviceConnectStyle = source.DeviceConnectStyle;
        target.DeviceCardAnimation = source.DeviceCardAnimation;
        target.GaplessEnabled = source.GaplessEnabled;
        target.CrossfadeSeconds = source.CrossfadeSeconds;
        target.CrossfadeSkipSameAlbum = source.CrossfadeSkipSameAlbum;
        target.StereoWidthPercent = source.StereoWidthPercent;
        target.CrossfeedPercent = source.CrossfeedPercent;
        target.LoudnessCompensationPercent = source.LoudnessCompensationPercent;
        target.IslandAccentRim = source.IslandAccentRim;
        target.IslandProgressRim = source.IslandProgressRim;
        target.IslandCoverPreview = source.IslandCoverPreview;
        target.IslandExternalVolume = source.IslandExternalVolume;
        target.IslandQuietInGames = source.IslandQuietInGames;
        target.IslandSwipeInverted = source.IslandSwipeInverted;
        if (source.IslandLeftButton is "Favorite" or "Repeat" or "Lyrics")
            target.IslandLeftButton = source.IslandLeftButton;
        if (source.IslandRightButton is "Favorite" or "Repeat" or "Lyrics")
            target.IslandRightButton = source.IslandRightButton;
        if (target.IslandLeftButton == target.IslandRightButton)
            target.IslandRightButton = target.IslandLeftButton == "Lyrics" ? "Favorite" : "Lyrics";
        target.IslandRoundCover = source.IslandRoundCover;
        target.IslandAcceptDrops = source.IslandAcceptDrops;
        target.IslandCornerRadiusPercent = source.IslandCornerRadiusPercent;
        target.IslandCoverGlowPercent = source.IslandCoverGlowPercent;
        if (source.IslandOpenCoverStyle is "Plain" or "Vinyl" or "Glow" or "Stack") target.IslandOpenCoverStyle = source.IslandOpenCoverStyle;
        if (source.IslandCoverTransition is "Deck" or "Ribbon") target.IslandCoverTransition = source.IslandCoverTransition;
        if (source.IslandLyricsOpenAnimation is "Cascade" or "Classic") target.IslandLyricsOpenAnimation = source.IslandLyricsOpenAnimation;
        if (source.IslandShape is "Capsule" or "Circle" or "Notch") target.IslandShape = source.IslandShape;
        target.IslandNotchHoverOpen = source.IslandNotchHoverOpen;
        if (source.IslandBackdrop is "None" or "Glow" or "Matrix" or "Wave" or "Aura") target.IslandBackdrop = source.IslandBackdrop;
        if (source.IslandSeekStyle is "Plain" or "Segments") target.IslandSeekStyle = source.IslandSeekStyle;
        if (source.IslandRingSide is "Off" or "Left" or "Right") target.IslandRingSide = source.IslandRingSide;
        if (source.IslandMoveKey is "Control" or "Alt" or "Shift") target.IslandMoveKey = source.IslandMoveKey;
        target.IslandLyricsShimmer = source.IslandLyricsShimmer;
        target.IslandWordRoll = source.IslandWordRoll;
        target.IslandLyricsWordRoll = source.IslandLyricsWordRoll;
        target.IslandCompactLyricsAuto = source.IslandCompactLyricsAuto;
        target.IslandWheelBrowseLyrics = source.IslandWheelBrowseLyrics;
        target.IslandWheelSeek = source.IslandWheelSeek;
        target.IslandReadAlong = source.IslandReadAlong;
        if (MiniPlayerSizePreset.IsKnown(source.MiniPlayerSizePreset))
            target.MiniPlayerSizePreset = source.MiniPlayerSizePreset;
        if (source.TrackChangeToastTextAlignment is "Left" or "Center" or "Right")
            target.TrackChangeToastTextAlignment = source.TrackChangeToastTextAlignment;
        if (double.IsFinite(source.MiniPlayerArtworkProgressThickness))
            target.MiniPlayerArtworkProgressThickness = Math.Clamp(source.MiniPlayerArtworkProgressThickness, 2.0, 4.0);

        target.FileNameNormalizationTemplate = FileNameNormalizer.NormalizeTemplate(source.FileNameNormalizationTemplate);
        target.DisabledTrackContextMenuActions = TrackContextMenuActions.NormalizeDisabledActions(source.DisabledTrackContextMenuActions);
    }
}
