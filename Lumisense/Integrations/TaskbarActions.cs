namespace Lumisense;

// Действия, которые можно вынести в меню значка плеера на панели задач (Jump List, правая кнопка мыши).
// Идентификаторы сохраняются в настройках и передаются запущенному экземпляру аргументом --action=<id>.
internal static class TaskbarActions
{
    public const string PlayPause = "PlayPause";
    public const string Next = "Next";
    public const string Previous = "Previous";
    public const string Shuffle = "Shuffle";
    public const string Mini = "Mini";
    public const string Library = "Library";
    public const string Mute = "Mute";

    public const string ArgumentPrefix = "--action=";

    // Порядок в списке настроек и в меню Windows.
    public static readonly IReadOnlyList<(string Id, string Title)> All = new[]
    {
        (PlayPause, "Воспроизведение / пауза"),
        (Next, "Следующий трек"),
        (Previous, "Предыдущий трек"),
        (Shuffle, "Перемешивание"),
        (Mute, "Без звука"),
        (Mini, "Мини-плеер"),
        (Library, "Библиотека")
    };

    public static List<string> Defaults() => new() { PlayPause, Next, Previous };

    public static bool IsKnown(string? id) => All.Any(action => string.Equals(action.Id, id, StringComparison.Ordinal));

    // Из командной строки второго запуска: "--action=Next" → "Next"; всё остальное и неизвестные идентификаторы дают null.
    public static string? ParseArgument(IEnumerable<string> args)
    {
        foreach (string arg in args)
        {
            if (!arg.StartsWith(ArgumentPrefix, StringComparison.OrdinalIgnoreCase)) continue;

            string id = arg[ArgumentPrefix.Length..].Trim();
            return All.FirstOrDefault(action => string.Equals(action.Id, id, StringComparison.OrdinalIgnoreCase)).Id;
        }

        return null;
    }
}
