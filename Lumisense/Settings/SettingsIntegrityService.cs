using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lumisense;

// Загрузка старых settings.json, нормализация и резервные копии — данные не должны
// пропадать из-за одной битой строки или незавершённой записи.
internal static class SettingsIntegrityService
{
    internal const long MaxSettingsBytes = 64L * 1024 * 1024;
    private const int MaxRecoveryBackups = 5;
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 16 };
    private static readonly Regex ColorRegex = new("^#[0-9A-Fa-f]{6}([0-9A-Fa-f]{2})?$", RegexOptions.Compiled);

    internal static event Action? SizeLimitExceeded;

    internal static void CheckSize(long bytes)
    {
        if (bytes <= MaxSettingsBytes) return;
        SizeLimitExceeded?.Invoke();
        throw new IOException("Файл настроек превышает допустимый размер.");
    }

    internal static string Serialize(AppSettings settings, JsonSerializerOptions options)
    {
        string json = JsonSerializer.Serialize(settings, options);
        // Проверяем до публикации снимка, чтобы аварийное сохранение тоже оставалось читаемым.
        CheckSize(System.Text.Encoding.UTF8.GetByteCount(json));
        return json;
    }

    public static bool TryLoad(string path, out AppSettings? settings, out string? failure)
    {
        settings = null;
        failure = null;

        try
        {
            if (!File.Exists(path))
            {
                failure = "Файл настроек не найден.";
                return false;
            }

            if (new FileInfo(path).Length > MaxSettingsBytes)
            {
                failure = "Файл настроек превышает допустимый размер.";
                return false;
            }

            string json = File.ReadAllText(path);
            return TryLoadJson(json, out settings, out failure);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            failure = ex.Message;
            return false;
        }
    }

    public static bool TryLoadLatestRecoveryBackup(string settingsPath, out AppSettings? settings)
    {
        settings = null;
        string directory = GetRecoveryDirectory(settingsPath);
        if (!Directory.Exists(directory)) return false;

        try
        {
            foreach (string path in Directory.EnumerateFiles(directory, "settings_*.json")
                         .OrderByDescending(File.GetLastWriteTimeUtc))
            {
                if (TryLoad(path, out settings, out _))
                    return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Не удалось проверить резервные копии настроек: {ex.Message}");
        }

        settings = null;
        return false;
    }

    public static void CreateRecoveryBackups(string candidateJson, string settingsPath, string userDataBackupPath, string playlistBackupPath)
    {
        try
        {
            if (!HasUserData(candidateJson)) return;

            string settingsDirectory = Path.GetDirectoryName(settingsPath) ?? throw new InvalidOperationException("Не удалось определить папку настроек.");
            Directory.CreateDirectory(settingsDirectory);

            // Сохраняем прежние понятные пользователю имена для совместимости и ручной диагностики.
            WriteTextAtomically(userDataBackupPath, candidateJson);
            WriteTextAtomically(playlistBackupPath, candidateJson);

            string recoveryDirectory = GetRecoveryDirectory(settingsPath);
            Directory.CreateDirectory(recoveryDirectory);
            string name = $"settings_{DateTime.UtcNow:yyyyMMdd_HHmmss_fffffff}_{Guid.NewGuid():N}.json";
            WriteTextAtomically(Path.Combine(recoveryDirectory, name), candidateJson);
            PruneRecoveryBackups(recoveryDirectory);
        }
        catch (Exception ex)
        {
            // Резервная копия не должна блокировать основное сохранение, но ошибка остаётся в логе.
            Logger.Warn($"Не удалось обновить резервные копии пользовательских данных: {ex.Message}");
        }
    }

    private static bool TryLoadJson(string json, out AppSettings? settings, out string? failure)
    {
        settings = null;
        failure = null;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                failure = "Корень settings.json должен быть объектом.";
                return false;
            }

            int sourceSchemaVersion = ReadSchemaVersion(document.RootElement);
            if (sourceSchemaVersion > AppSettings.CurrentSettingsSchemaVersion)
            {
                // Профиль не подменяется дефолтами из-за additive-полей новой версии: System.Text.Json читает известную часть,
                // а extension data в AppSettings сохранит неизвестные поля при следующей записи.
                Logger.Warn($"settings.json имеет более новую schema {sourceSchemaVersion}; загружается совместимая часть профиля.");
            }

            AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (loaded == null)
            {
                failure = "Не удалось прочитать объект настроек.";
                return false;
            }

            ApplyMigrations(loaded, sourceSchemaVersion, json);
            Normalize(loaded);
            settings = loaded;
            return true;
        }
        catch (JsonException ex)
        {
            failure = ex.Message;
            return false;
        }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
        {
            failure = ex.Message;
            return false;
        }
    }

    private static int ReadSchemaVersion(JsonElement root)
    {
        if (!root.TryGetProperty(nameof(AppSettings.SettingsSchemaVersion), out JsonElement value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int schemaVersion))
            return 0;

        return Math.Max(0, schemaVersion);
    }

    private static void ApplyMigrations(AppSettings settings, int sourceSchemaVersion, string sourceJson)
    {
        if (sourceSchemaVersion < 1)
        {
            // До разделения режима Cover он одновременно окрашивал акцент и основу окна.
            if (!sourceJson.Contains("\"CoverBaseFromCover\"", StringComparison.Ordinal) &&
                string.Equals(settings.AccentColorMode, "Cover", StringComparison.OrdinalIgnoreCase))
            {
                settings.CoverBaseFromCover = true;
            }

            MigrateLegacyFlatPlaylist(settings);
            sourceSchemaVersion = 1;
        }

        if (sourceSchemaVersion < 2)
        {
            // В интерфейсе остались только None и Glow; прежние Scale/GlowScale безопасно
            // приводим к мягкому свечению, а не оставляем несуществующий эффект.
            if (!string.Equals(settings.SyncedLyricsHighlightEffect, "None", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(settings.SyncedLyricsHighlightEffect, "Glow", StringComparison.OrdinalIgnoreCase))
            {
                settings.SyncedLyricsHighlightEffect = "Glow";
            }

            sourceSchemaVersion = 2;
        }

        if (sourceSchemaVersion < 3)
        {
            // Новые поля имеют нейтральные defaults: стандартный масштаб и полный набор
            // анимаций, поэтому старые конфигурации сохраняют привычное поведение.
            settings.InterfaceScale = 1.0;
            settings.ReduceMotion = false;
            sourceSchemaVersion = 3;
        }

        if (sourceSchemaVersion < 4)
        {
            // До политики показа карточка появлялась при любой готовой смене трека.
            settings.TrackChangeToastPolicy = "EveryTrackChange";
            sourceSchemaVersion = 4;
        }

        if (sourceSchemaVersion < 5)
        {
            // Пустое имя — системный audio mapper Windows, то есть безопасное прежнее поведение.
            settings.OutputDeviceName = AudioOutputDeviceService.SystemDefaultDeviceName;
        }

        if (sourceSchemaVersion < 6)
        {
            settings.LyricsSearchPolicy = "AutoExact";
            sourceSchemaVersion = 6;
        }

        if (sourceSchemaVersion < 7)
        {
            MarkLegacyLooseFilesBucket(settings);
            sourceSchemaVersion = 7;
        }

        settings.SettingsSchemaVersion = AppSettings.CurrentSettingsSchemaVersion;
    }

    private static void Normalize(AppSettings settings)
    {
        var defaults = new AppSettings();

        settings.Theme = Allowed(settings.Theme, defaults.Theme, "Dark", "Light", "System");
        settings.Language = Allowed(settings.Language, defaults.Language, LocalizationService.Russian, LocalizationService.English);
        settings.AccentColorMode = Allowed(settings.AccentColorMode, defaults.AccentColorMode, "System", "Manual", "Cover");
        settings.AccentColorHex = ColorRegex.IsMatch(settings.AccentColorHex ?? string.Empty)
            ? settings.AccentColorHex ?? defaults.AccentColorHex
            : defaults.AccentColorHex;
        settings.WindowBackdropType = Allowed(settings.WindowBackdropType, defaults.WindowBackdropType, "Mica", "MicaAlt", "Acrylic", "Blur");
        settings.ProgressBarStyle = Allowed(settings.ProgressBarStyle, defaults.ProgressBarStyle, "Slider", "Waveform", "Material", "MaterialSlider");
        settings.SliderStyle = Allowed(settings.SliderStyle, defaults.SliderStyle, "Default", "Material", "Miuix");
        settings.ToggleStyle = Allowed(settings.ToggleStyle, defaults.ToggleStyle, "Default", "Miuix");
        settings.CardStyle = Allowed(settings.CardStyle, defaults.CardStyle, "Default", "Glass", "Depth");
        settings.PlaybackChannelMode = Allowed(settings.PlaybackChannelMode, defaults.PlaybackChannelMode, "Stereo", "Mono");
        settings.PlaybackBalance = Math.Clamp(settings.PlaybackBalance, -100, 100);
        settings.CrossfadeSeconds = Math.Clamp(settings.CrossfadeSeconds, 0, 12);
        settings.StereoWidthPercent = Math.Clamp(settings.StereoWidthPercent, 0, 200);
        settings.CrossfeedPercent = Math.Clamp(settings.CrossfeedPercent, 0, 100);
        settings.LoudnessCompensationPercent = Math.Clamp(settings.LoudnessCompensationPercent, 0, 100);
        settings.ReplayGainPreampDb = double.IsFinite(settings.ReplayGainPreampDb) ? Math.Clamp(settings.ReplayGainPreampDb, -ReplayGainReader.MaxPreampDb, ReplayGainReader.MaxPreampDb) : 0;
        settings.DeviceConnectStyle = Allowed(settings.DeviceConnectStyle, defaults.DeviceConnectStyle, "Island", "Off");
        settings.DeviceCardAnimation = Allowed(settings.DeviceCardAnimation, defaults.DeviceCardAnimation, "Orbit", "Glow");
        settings.DeviceKindOverrides = (settings.DeviceKindOverrides ?? new())
            .Where(pair => !string.IsNullOrEmpty(pair.Key) && Enum.TryParse(pair.Value, out AudioOutputKind kind) && kind != AudioOutputKind.Unknown)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        settings.TrackStateBadgeMode = Allowed(settings.TrackStateBadgeMode, defaults.TrackStateBadgeMode,
            "State", "Extension", "Quality", "FileSize", "Custom");
        settings.WasapiLatencyMilliseconds = settings.WasapiLatencyMilliseconds is 60 or 100 or 200
            ? settings.WasapiLatencyMilliseconds
            : defaults.WasapiLatencyMilliseconds;
        settings.LyricsDisplayMode = Allowed(settings.LyricsDisplayMode, defaults.LyricsDisplayMode, "Synced", "Plain");
        settings.ProgressAppearanceScope = Allowed(settings.ProgressAppearanceScope, defaults.ProgressAppearanceScope, "Shared", "PerWindow");
        settings.NowPlayingProgressStyle = Allowed(settings.NowPlayingProgressStyle, defaults.NowPlayingProgressStyle,
            "", "Slider", "Material", "MaterialSlider");
        settings.ProgressAppearanceMain ??= new ProgressBarAppearance();
        settings.ProgressAppearanceNowPlaying ??= new ProgressBarAppearance();
        settings.ProgressAppearanceMini ??= new ProgressBarAppearance();
        settings.ProgressAppearanceMain.Normalize();
        settings.ProgressAppearanceNowPlaying.Normalize();
        settings.ProgressAppearanceMini.Normalize();
        settings.SyncedLyricsHighlightEffect = Allowed(settings.SyncedLyricsHighlightEffect, defaults.SyncedLyricsHighlightEffect, "None", "Glow", "GlowPill", "Pill", "Bar");
        settings.SyncedLyricsFontSize = ClampFinite(settings.SyncedLyricsFontSize, LyricsHighlightStyle.MinSyncedFontSize, LyricsHighlightStyle.MaxSyncedFontSize, defaults.SyncedLyricsFontSize);
        settings.SyncedLyricsFadeStrength = Math.Clamp(settings.SyncedLyricsFadeStrength, 0, 100);
        settings.SyncedLyricsScalePercent = Math.Clamp(settings.SyncedLyricsScalePercent, LyricsHighlightStyle.MinScalePercent, LyricsHighlightStyle.MaxScalePercent);
        settings.SyncedLyricsVisibleLines = LyricsHighlightStyle.NormalizeVisibleLines(settings.SyncedLyricsVisibleLines);
        settings.SyncedLyricsGlowStrength = Math.Clamp(settings.SyncedLyricsGlowStrength, LyricsHighlightStyle.MinGlowStrength, LyricsHighlightStyle.MaxGlowStrength);
        settings.SyncedLyricsBlurStrength = Math.Clamp(settings.SyncedLyricsBlurStrength,
            LyricsHighlightStyle.MinBlurStrength, LyricsHighlightStyle.MaxBlurStrength);
        settings.NowPlayingLyricsFontSize = Math.Clamp(settings.NowPlayingLyricsFontSize,
            LyricsHighlightStyle.MinNowPlayingFontSize, LyricsHighlightStyle.MaxNowPlayingFontSize);
        settings.InterfaceScale = ClampFinite(settings.InterfaceScale, 0.85, 1.35, defaults.InterfaceScale);
        settings.SavedVolume = ClampFinite(settings.SavedVolume, 0, 1, defaults.SavedVolume);
        settings.PlaybackSpeed = ClampFinite(settings.PlaybackSpeed, 0.5, 2.0, defaults.PlaybackSpeed);
        settings.PlaybackPitchSemitones = ClampFinite(settings.PlaybackPitchSemitones, -12, 12, defaults.PlaybackPitchSemitones);
        settings.MiniPlayerOpacity = ClampFinite(settings.MiniPlayerOpacity, 0.2, 1.0, defaults.MiniPlayerOpacity);
        settings.TrackChangeToastWidth = ClampFinite(settings.TrackChangeToastWidth, 220, 560, defaults.TrackChangeToastWidth);
        settings.TrackChangeToastOpacity = ClampFinite(settings.TrackChangeToastOpacity, 0.3, 1.0, defaults.TrackChangeToastOpacity);
        settings.TrackChangeToastColorMode = Allowed(settings.TrackChangeToastColorMode, defaults.TrackChangeToastColorMode,
            "Default", "Cover", "Accent", "Custom");
        settings.TrackChangeToastColorHex = ColorRegex.IsMatch(settings.TrackChangeToastColorHex ?? string.Empty)
            ? settings.TrackChangeToastColorHex ?? defaults.TrackChangeToastColorHex
            : defaults.TrackChangeToastColorHex;
        settings.TrackChangeToastColorStrength = ClampFinite(settings.TrackChangeToastColorStrength, 0.2, 1.0, defaults.TrackChangeToastColorStrength);
        settings.TrackChangeToastCustomX = ClampFinite(settings.TrackChangeToastCustomX, 0, 1, defaults.TrackChangeToastCustomX);
        settings.TrackChangeToastCustomY = ClampFinite(settings.TrackChangeToastCustomY, 0, 1, defaults.TrackChangeToastCustomY);
        settings.MiniPlayerArtworkProgressThickness = ClampFinite(
            settings.MiniPlayerArtworkProgressThickness, 2.0, 4.0, defaults.MiniPlayerArtworkProgressThickness);
        settings.TotalListenSeconds = Math.Max(0, double.IsFinite(settings.TotalListenSeconds) ? settings.TotalListenSeconds : 0);
        // Ручная правка или порча файла не должна ломать окно статистики: берём только валидные даты и неотрицательные значения.
        settings.ListenSecondsByDay = (settings.ListenSecondsByDay ?? new Dictionary<string, int>())
            .Where(kv => kv.Value > 0 && DateTime.TryParseExact(kv.Key, "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            .OrderByDescending(kv => kv.Key, StringComparer.Ordinal).Take(AppSettings.ListenHistoryMaxDays)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
        settings.LastPositionSeconds = Math.Max(0, double.IsFinite(settings.LastPositionSeconds) ? settings.LastPositionSeconds : 0);

        settings.PlayerViewMode = AllowedOrNull(settings.PlayerViewMode, "Square", "Rectangular", "Mini");
        settings.LyricsManualSearchSource = Allowed(settings.LyricsManualSearchSource, defaults.LyricsManualSearchSource,
            "All", "LRCLIB", "NetEase", "QQ Music", "Kugou", "Paxsenix", "Better Lyrics", "Binimum", "LyricsPlus", "Deezer", "LRCMUX", "Unison");
        settings.ClassicControlSlots = MainWindow.NormalizeClassicSlots(settings.ClassicControlSlots);
        settings.MainWindowLayout = Allowed(settings.MainWindowLayout, defaults.MainWindowLayout, "Classic", "Glass", "Vinyl", "Compact", "Poster", "Center");
        // Иначе JsonExtensionData вернёт устаревшие ключи в settings.json при следующем сохранении.
        settings.ForwardCompatibleProperties?.Remove("AcoustIdApiKey");
        settings.ForwardCompatibleProperties?.Remove("AcoustIdProtectedUserKey");
        settings.ForwardCompatibleProperties?.Remove("AutoMetadataFingerprint");
        settings.CompactCoverAlignment = Allowed(settings.CompactCoverAlignment, defaults.CompactCoverAlignment, "Left", "Center");
        settings.RepeatMode = Allowed(settings.RepeatMode, defaults.RepeatMode, "Off", "All", "One");
        settings.MiniPlayerProgressStyle = Allowed(settings.MiniPlayerProgressStyle, defaults.MiniPlayerProgressStyle, "Default", "Material", "MaterialSlider");
        settings.MiniPlayerArtworkProgressStyle = Allowed(settings.MiniPlayerArtworkProgressStyle, defaults.MiniPlayerArtworkProgressStyle, "Default", "Material", "MaterialSlider");
        settings.MiniPlayerArtworkStyle = Allowed(settings.MiniPlayerArtworkStyle, defaults.MiniPlayerArtworkStyle, "Default", "Vinyl", "StaticCircle");
        settings.MiniPlayerSecondaryButton = Allowed(settings.MiniPlayerSecondaryButton, defaults.MiniPlayerSecondaryButton, "Repeat", "Shuffle", "Favorite");
        settings.MiniPlayerInfoMode = Allowed(settings.MiniPlayerInfoMode, defaults.MiniPlayerInfoMode, "TitleArtist", "TitleOnly", "TitleRemaining");
        settings.MiniPlayerButtonsLayout = Allowed(settings.MiniPlayerButtonsLayout, defaults.MiniPlayerButtonsLayout, "Below", "Overlay");
        settings.MiniPlayerArtworkProgressColorMode = Allowed(settings.MiniPlayerArtworkProgressColorMode, defaults.MiniPlayerArtworkProgressColorMode, "Accent", "Fixed");
        settings.MiniPlayerArtworkProgressColorHex = ColorRegex.IsMatch(settings.MiniPlayerArtworkProgressColorHex ?? string.Empty)
            ? settings.MiniPlayerArtworkProgressColorHex ?? defaults.MiniPlayerArtworkProgressColorHex
            : defaults.MiniPlayerArtworkProgressColorHex;
        settings.OutputDeviceName = Trim(settings.OutputDeviceName, 128);
        settings.LyricsSearchPolicy = Allowed(settings.LyricsSearchPolicy, defaults.LyricsSearchPolicy,
            "LocalOnly", "AutoExact", "ManualOnly");
        settings.TrackChangeToastPosition = Allowed(settings.TrackChangeToastPosition, defaults.TrackChangeToastPosition,
            "BottomRight", "BottomLeft", "BottomCenter", "TopRight", "TopLeft", "TopCenter", "Custom");
        settings.TrackChangeToastSize = Allowed(settings.TrackChangeToastSize, defaults.TrackChangeToastSize, "Small", "Medium", "Large");
        settings.TrackChangeToastPolicy = Allowed(settings.TrackChangeToastPolicy, defaults.TrackChangeToastPolicy,
            "EveryTrackChange", "PlaybackOnly", "ManualOnly");
        settings.AlbumArtTransitionStyle = Allowed(settings.AlbumArtTransitionStyle, defaults.AlbumArtTransitionStyle,
            "Slide", "Carousel");
        settings.NowPlayingBackground = Allowed(settings.NowPlayingBackground, defaults.NowPlayingBackground,
            "Clouds", "Mesh", "Cover", "Solid", "None");
        if (!System.Text.RegularExpressions.Regex.IsMatch(settings.NowPlayingBackgroundColor ?? string.Empty, "^#[0-9A-Fa-f]{6}$"))
            settings.NowPlayingBackgroundColor = defaults.NowPlayingBackgroundColor;
        settings.SettingsNavigationStyle = Allowed(settings.SettingsNavigationStyle, defaults.SettingsNavigationStyle,
            "Sidebar", "Pills", "FloatingBar");
        settings.SettingsNavigationLabelMode = Allowed(settings.SettingsNavigationLabelMode, defaults.SettingsNavigationLabelMode,
            "Below", "Selected");
        settings.DisabledAnimationAreas = AnimationAreas.Normalize(settings.DisabledAnimationAreas);
        settings.ContextMenuOrder = ContextMenuOrdering.Normalize(settings.ContextMenuOrder);
        settings.IslandScalePercent = Math.Clamp(settings.IslandScalePercent, 80, 120);
        settings.IslandWidthPercent = Math.Clamp(settings.IslandWidthPercent, 80, 130);
        settings.DismissedNewBadges = [.. (settings.DismissedNewBadges ?? []).Where(key => key is { Length: > 0 and <= 64 }).Distinct().Take(100)];
        settings.DisabledIslandMenuActions = [.. (settings.DisabledIslandMenuActions ?? []).Where(action => action is { Length: > 0 and <= 64 }).Distinct().Take(20)];
        settings.IslandTopGap = Math.Clamp(settings.IslandTopGap, 0, 40);
        settings.IslandHideSeconds = Math.Clamp(settings.IslandHideSeconds, 3, 60);
        settings.IslandCollapseSeconds = Math.Clamp(settings.IslandCollapseSeconds, 1, 15);
        settings.MiniPlayerStyle = Allowed(settings.MiniPlayerStyle, defaults.MiniPlayerStyle,
            "Classic", "Island");
        settings.IslandLeftButton = Allowed(settings.IslandLeftButton, defaults.IslandLeftButton,
            "Favorite", "Repeat", "Lyrics");
        settings.IslandRightButton = Allowed(settings.IslandRightButton, defaults.IslandRightButton,
            "Favorite", "Repeat", "Lyrics");
        settings.IslandCornerRadiusPercent = Math.Clamp(settings.IslandCornerRadiusPercent, 50, 115);
        settings.IslandCoverGlowPercent = Math.Clamp(settings.IslandCoverGlowPercent, 30, 150);
        settings.IslandOpenCoverStyle = Allowed(settings.IslandOpenCoverStyle, defaults.IslandOpenCoverStyle, "Plain", "Vinyl", "Glow", "Stack");
        settings.IslandCoverTransition = Allowed(settings.IslandCoverTransition, defaults.IslandCoverTransition, "Deck", "Ribbon");
        settings.IslandLyricsOpenAnimation = Allowed(settings.IslandLyricsOpenAnimation, defaults.IslandLyricsOpenAnimation, "Cascade", "Classic");
        settings.IslandBackdrop = Allowed(settings.IslandBackdrop, defaults.IslandBackdrop, "None", "Glow", "Matrix", "Wave", "Aura");
        settings.IslandShape = Allowed(settings.IslandShape, defaults.IslandShape, "Capsule", "Circle", "Notch");
        settings.IslandSeekStyle = Allowed(settings.IslandSeekStyle, defaults.IslandSeekStyle, "Plain", "Segments");
        if (settings.IslandRingSide == "Both")
            settings.IslandRingSide = "Right";
        settings.IslandRingSide = Allowed(settings.IslandRingSide, defaults.IslandRingSide, "Off", "Left", "Right");
        settings.IslandMoveKey = Allowed(settings.IslandMoveKey, defaults.IslandMoveKey, "Control", "Alt", "Shift");
        if (settings.IslandLeftButton == settings.IslandRightButton)
            settings.IslandRightButton = settings.IslandLeftButton == defaults.IslandRightButton ? defaults.IslandLeftButton : defaults.IslandRightButton;
        settings.MiniPlayerSizePreset = Allowed(settings.MiniPlayerSizePreset, defaults.MiniPlayerSizePreset,
            "Compact", "Current", "Classic");
        settings.FavoriteHeartAnimation = Allowed(settings.FavoriteHeartAnimation, defaults.FavoriteHeartAnimation,
            "None", "Sparks", "Fill", "Ring");
        settings.LyricsTextAlignment = Allowed(settings.LyricsTextAlignment, defaults.LyricsTextAlignment,
            "Left", "Center", "Right");
        settings.UpdateDownloadSource = Allowed(settings.UpdateDownloadSource, defaults.UpdateDownloadSource,
            "GitHub", "GhProxy", "GhProxyV4", "GhProxyV6", "GhProxyCdn", "GhProxyCom", "GhFast");

        settings.SavedPlaylistFolders = NormalizeFolders(settings.SavedPlaylistFolders);
        // Legacy-поле заполняется только при чтении schema 0 и очищается после переноса; null не заменяем
        // пустым списком, иначе свойство SavedPlaylist снова попало бы в settings.json.
        if (settings.SavedPlaylist != null)
            settings.SavedPlaylist = NormalizePaths(settings.SavedPlaylist);
        settings.FavoriteTracks = NormalizePaths(settings.FavoriteTracks);
        var favorites = new HashSet<string>(settings.FavoriteTracks, StringComparer.OrdinalIgnoreCase);
        settings.PinnedFavoriteTracks = NormalizePaths(settings.PinnedFavoriteTracks)
            .Where(favorites.Contains)
            .ToList();
        settings.ShuffleMode = ShuffleModes.Normalize(settings.ShuffleMode);
        settings.ShuffleHistory = NormalizePaths(settings.ShuffleHistory);
        settings.ShuffleBag = NormalizePaths(settings.ShuffleBag);
        settings.SavedQueue = settings.SaveQueueBetweenRestarts
            ? NormalizePaths(settings.SavedQueue, keepDuplicates: true)
            : new List<string>();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, count) in settings.PlayCounts ?? [])
        {
            if (string.IsNullOrWhiteSpace(path) || count < 0) continue;
            string key = path.Trim();
            counts[key] = Math.Max(count, counts.GetValueOrDefault(key));
        }
        settings.PlayCounts = counts;
        settings.EqualizerBandGainsDb = NormalizeGains(settings.EqualizerBandGainsDb);
        settings.EqualizerPresets = NormalizePresets(settings.EqualizerPresets);
        settings.DisabledTrackContextMenuActions = settings.DisabledTrackContextMenuActions?
            .Where(action => !string.IsNullOrWhiteSpace(action) && action.Length <= 64)
            .Distinct(StringComparer.Ordinal)
            .Take(20)
            .ToList() ?? new List<string>();
        settings.FileNameNormalizationTemplate = FileNameNormalizer.NormalizeTemplate(settings.FileNameNormalizationTemplate);

        NormalizeHotkeys(settings, defaults);
        settings.SettingsSchemaVersion = AppSettings.CurrentSettingsSchemaVersion;
    }

    private static void NormalizeHotkeys(AppSettings settings, AppSettings defaults)
    {
        settings.HotkeyPlayPause = NormalizeHotkey(settings.HotkeyPlayPause, defaults.HotkeyPlayPause);
        settings.HotkeyNext = NormalizeHotkey(settings.HotkeyNext, defaults.HotkeyNext);
        settings.HotkeyPrevious = NormalizeHotkey(settings.HotkeyPrevious, defaults.HotkeyPrevious);
        settings.HotkeyStop = NormalizeHotkey(settings.HotkeyStop, defaults.HotkeyStop);
        settings.HotkeyVolumeUp = NormalizeHotkey(settings.HotkeyVolumeUp, defaults.HotkeyVolumeUp);
        settings.HotkeyVolumeDown = NormalizeHotkey(settings.HotkeyVolumeDown, defaults.HotkeyVolumeDown);
        settings.HotkeyMute = NormalizeHotkey(settings.HotkeyMute, defaults.HotkeyMute);
        settings.HotkeyShuffle = NormalizeHotkey(settings.HotkeyShuffle, defaults.HotkeyShuffle);
        settings.HotkeyRepeat = NormalizeHotkey(settings.HotkeyRepeat, defaults.HotkeyRepeat);
        settings.HotkeySeekForward = NormalizeHotkey(settings.HotkeySeekForward, defaults.HotkeySeekForward);
        settings.HotkeySeekBackward = NormalizeHotkey(settings.HotkeySeekBackward, defaults.HotkeySeekBackward);
        settings.HotkeyDeleteTrack = NormalizeHotkey(settings.HotkeyDeleteTrack, defaults.HotkeyDeleteTrack);
    }

    private static HotkeyBinding NormalizeHotkey(HotkeyBinding? binding, HotkeyBinding fallback)
    {
        binding ??= fallback;
        binding.Key = binding.Key?.Trim() ?? string.Empty;
        if (binding.Key.Length > 64) binding.Key = string.Empty;
        return binding;
    }

    private static List<SavedPlaylistFolder> NormalizeFolders(IEnumerable<SavedPlaylistFolder>? folders)
    {
        if (folders == null) return new List<SavedPlaylistFolder>();

        return folders.Where(folder => folder != null).Select(folder => new SavedPlaylistFolder
        {
            DisplayName = Trim(folder.DisplayName, 200),
            SourcePath = TrimOrNull(folder.SourcePath, 32_768),
            IsEnabled = folder.IsEnabled,
            IsExpanded = folder.IsExpanded,
            IsLooseFilesBucket = folder.IsLooseFilesBucket,
            Tracks = NormalizePaths(folder.Tracks),
            ExcludedTracks = NormalizePaths(folder.ExcludedTracks)
        }).ToList();
    }

    private static List<string> NormalizePaths(IEnumerable<string>? paths, bool keepDuplicates = false)
    {
        if (paths is null) return [];

        var valid = paths
            .Where(path => !string.IsNullOrWhiteSpace(path) && path.Length <= 32_768)
            .Select(path => path.Trim());
        if (!keepDuplicates) valid = valid.Distinct(StringComparer.OrdinalIgnoreCase);
        return valid.ToList();
    }

    private static double[] NormalizeGains(IEnumerable<double>? gains) => gains?
        .Select(gain => double.IsFinite(gain) ? Math.Clamp(gain, -24, 24) : 0)
        .Take(32)
        .ToArray() ?? new double[10];

    private static List<EqualizerPreset> NormalizePresets(IEnumerable<EqualizerPreset>? presets) => presets?
        .Where(preset => preset != null)
        .Take(100)
        .Select(preset => new EqualizerPreset
        {
            Name = Trim(preset.Name, 200),
            GainsDb = NormalizeGains(preset.GainsDb)
        })
        .ToList() ?? new List<EqualizerPreset>();

    private static void MigrateLegacyFlatPlaylist(AppSettings settings)
    {
        settings.SavedPlaylistFolders ??= new List<SavedPlaylistFolder>();
        if (settings.SavedPlaylistFolders.Count == 0 && settings.SavedPlaylist is { Count: > 0 })
        {
            settings.SavedPlaylistFolders.Add(new SavedPlaylistFolder
            {
                DisplayName = "Загруженные файлы",
                SourcePath = null,
                IsEnabled = true,
                IsLooseFilesBucket = true,
                Tracks = settings.SavedPlaylist.ToList()
            });
        }

        // Свойство — лишь источник данных миграции: очищаем даже при пустом/дублирующем значении, чтобы
        // settings.json не хранил две независимые версии одного плейлиста.
        settings.SavedPlaylist = null;
    }

    // Ранние версии миграции сохраняли эту группу без флага; исправляем только точное системное имя старого
    // формата, вручную созданные папки не переименовываются.
    private static void MarkLegacyLooseFilesBucket(AppSettings settings)
    {
        foreach (SavedPlaylistFolder folder in settings.SavedPlaylistFolders ?? Enumerable.Empty<SavedPlaylistFolder>())
        {
            if (!folder.IsLooseFilesBucket && folder.SourcePath == null &&
                string.Equals(folder.DisplayName, "Загруженные файлы", StringComparison.Ordinal))
            {
                folder.IsLooseFilesBucket = true;
            }
        }
    }

    internal static bool HasUserData(string candidateJson)
    {
        using var document = JsonDocument.Parse(candidateJson);
        JsonElement root = document.RootElement;
        bool hasFolderTracks = root.TryGetProperty("SavedPlaylistFolders", out var folders) &&
            folders.ValueKind == JsonValueKind.Array && folders.EnumerateArray().Any(folder =>
                folder.TryGetProperty("Tracks", out var tracks) && tracks.ValueKind == JsonValueKind.Array && tracks.GetArrayLength() > 0);
        bool hasLegacyTracks = root.TryGetProperty("SavedPlaylist", out var legacy) &&
            legacy.ValueKind == JsonValueKind.Array && legacy.GetArrayLength() > 0;
        bool hasFavorites = HasNonEmptyArray(root, "FavoriteTracks") || HasNonEmptyArray(root, "PinnedFavoriteTracks");
        bool hasPlayCounts = root.TryGetProperty("PlayCounts", out var playCounts) &&
            playCounts.ValueKind == JsonValueKind.Object && playCounts.EnumerateObject().Any();
        bool hasListenTime = root.TryGetProperty("TotalListenSeconds", out var listenSeconds) &&
            listenSeconds.ValueKind == JsonValueKind.Number && listenSeconds.GetDouble() > 0;
        bool hasResumeState = root.TryGetProperty("LastTrackPath", out var lastTrack) &&
            lastTrack.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lastTrack.GetString());
        return hasFolderTracks || hasLegacyTracks || hasFavorites || hasPlayCounts || hasListenTime || hasResumeState;
    }

    private static void WriteTextAtomically(string destination, string contents)
    {
        string directory = Path.GetDirectoryName(destination) ?? throw new InvalidOperationException("Не удалось определить папку резервной копии.");
        Directory.CreateDirectory(directory);
        string temporaryPath = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, contents);
            File.Move(temporaryPath, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
            catch { /* best-effort cleanup */ }
        }
    }

    private static void PruneRecoveryBackups(string directory)
    {
        foreach (string path in Directory.EnumerateFiles(directory, "settings_*.json")
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .Skip(MaxRecoveryBackups))
        {
            try { File.Delete(path); }
            catch { /* retry next save */ }
        }
    }

    private static string GetRecoveryDirectory(string settingsPath) => Path.Combine(
        Path.GetDirectoryName(settingsPath) ?? throw new InvalidOperationException("Не удалось определить папку настроек."),
        "settings-backups");

    private static bool HasNonEmptyArray(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0;

    private static double ClampFinite(double value, double min, double max, double fallback) =>
        double.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static string Allowed(string? value, string fallback, params string[] allowed) =>
        value != null && allowed.Contains(value, StringComparer.OrdinalIgnoreCase) ? allowed.First(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) : fallback;

    private static string? AllowedOrNull(string? value, params string[] allowed) =>
        value != null && allowed.Contains(value, StringComparer.OrdinalIgnoreCase) ? allowed.First(v => string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) : null;

    private static string Trim(string? value, int maxLength) => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim()[..Math.Min(value.Trim().Length, maxLength)];

    private static string? TrimOrNull(string? value, int maxLength) => string.IsNullOrWhiteSpace(value) ? null : Trim(value, maxLength);
}
