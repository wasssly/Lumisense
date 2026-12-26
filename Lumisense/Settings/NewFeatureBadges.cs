namespace Lumisense;

// Какие метки «Новое» ещё показываются. Метка временная: она пропадает, когда пользователь трогает настройку (Dismiss),
// и сама перестаёт показываться через VisibleMinorVersions версий после той, в которой настройка появилась.
internal static class NewFeatureBadges
{
    // Сколько минорных версий после появления настройки метка ещё видна (появилась в 1.25 — видна в 1.25 и 1.26).
    internal const int VisibleMinorVersions = 1;

    // Ключ метки → версия появления настройки. Новая настройка добавляется сюда и в разметку (<local:SettingBadge Key="…" />).
    private static readonly Dictionary<string, string> Introduced = new(StringComparer.Ordinal)
    {
        ["IslandMoveKey"] = "1.25.0",
        ["LyricsDeezer"] = "1.25.0",
        ["LyricsLrcMux"] = "1.25.0",
        ["LyricsUnison"] = "1.25.0",
        ["NowPlayingMesh"] = "1.25.0",
        ["IslandRingSide"] = "1.25.0",
        ["IslandWordRoll"] = "1.25.0",
        ["IslandLyricsWordRoll"] = "1.25.0",
        ["IslandCornerRadius"] = "1.25.0",
        ["IslandCoverTransition"] = "1.25.0",
        ["IslandLyricsOpen"] = "1.25.0",
        ["IslandOpenCoverStyle"] = "1.25.0",
        ["IslandCoverGlow"] = "1.25.0",
        ["IslandWheelBrowseLyrics"] = "1.25.0",
        ["IslandWheelSeek"] = "1.25.0",
        ["ToggleStyleMiuix"] = "1.25.0",
        ["CardStyle"] = "1.25.0",
        ["SliderStyleMiuix"] = "1.25.0",
        ["MainWindowLayoutCenter"] = "1.25.0",
        ["CenterTinted"] = "1.25.0",
        ["CenterControls"] = "1.25.0",
        ["DiscordShowWhenPaused"] = "1.25.0",
        ["AutoMetadata"] = "1.25.0",
        ["EqualizerAutoEq"] = "1.25.0",
        ["AppIconHalftone"] = "1.26.0",
        ["IconPackSolar"] = "1.26.0",
        ["SmoothScrollAreas"] = "1.26.0",
        ["IslandCompactLyricsAuto"] = "1.26.0",
        ["IslandEqualizerStyle"] = "1.26.0",
        ["IslandEqualizerLevel"] = "1.26.0",
        ["TaskbarActions"] = "1.26.0",
        ["IncludeBetaUpdates"] = "1.26.0",
    };

    private static AppSettings? _settings;

    // Метки в уже открытых страницах скрываются сразу, без перестройки страницы.
    internal static event Action? Changed;

    // Окно настроек подключает настройки приложения: в них хранится, какие метки уже закрыты.
    internal static void Bind(AppSettings settings) => _settings = settings;

    internal static bool IsActive(string key) =>
        _settings is null || IsActive(key, _settings.DismissedNewBadges, UpdateChecker.GetCurrentVersion());

    internal static bool IsActive(string key, IReadOnlyCollection<string>? dismissed, string currentVersion)
    {
        if (dismissed?.Contains(key, StringComparer.Ordinal) == true) return false;
        if (!Introduced.TryGetValue(key, out string? introduced)) return false;

        return IsWithinWindow(introduced, currentVersion);
    }

    // Метка видна, пока текущая версия не ушла дальше VisibleMinorVersions минорных версий от версии появления.
    // Версию, которую не удалось разобрать, считаем устаревшей: лучше не показать метку, чем показывать её вечно.
    internal static bool IsWithinWindow(string introducedVersion, string currentVersion)
    {
        if (!SemanticVersion.TryParse(introducedVersion, out SemanticVersion introduced) || !SemanticVersion.TryParse(currentVersion, out SemanticVersion current))
            return false;

        return (current.Major, current.Minor).CompareTo((introduced.Major, introduced.Minor + VisibleMinorVersions)) <= 0;
    }

    // Пользователь потрогал настройку: метка больше не нужна ни сейчас, ни после перезапуска.
    internal static void Dismiss(string key)
    {
        AppSettings? settings = _settings;
        if (settings is null || settings.DismissedNewBadges.Contains(key, StringComparer.Ordinal)) return;

        settings.DismissedNewBadges.Add(key);
        BackgroundTask.FireAndForget(SettingsManager.SaveAsync(settings), "SaveDismissedBadges");
        Changed?.Invoke();
    }
}
