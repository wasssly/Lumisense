using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Lumisense;

// Значения AppSettings.ShuffleMode. "Deck" — прежнее поведение (ShuffleBagSelector), остальные режимы отличаются тем, как
// выбирается следующий трек.
public static class ShuffleModes
{
    public const string Deck = "Deck";
    public const string Random = "Random";
    public const string Favorites = "Favorites";
    public const string Rare = "Rare";
    public const string Folders = "Folders";

    public static readonly string[] All = { Deck, Random, Favorites, Rare, Folders };

    public static string Normalize(string? mode) =>
        mode is not null && Array.IndexOf(All, mode) >= 0 ? mode : Deck;
}

public static class ShuffleModeSelector
{
    // Вес избранного трека в режиме «Любимые чаще» относительно обычного (вес 1).
    internal const double FavoriteWeight = 3.0;

    // Нижняя граница веса в «Редкие чаще»: трек, который слушали десятки раз, всё равно иногда выпадает, а не исчезает навсегда.
    internal const double RareWeightFloor = 0.05;

    // bag нужен режимам «Колода» и «По папкам» (в последнем в колоде лежат первые треки ещё не сыгранных папок — реальные пути,
    // чтобы сохранение и восстановление колоды работали без изменений).
    public static string? TakeNext(
        string mode,
        IList<string> bag,
        IEnumerable<string> activeTracks,
        string? excludePath,
        Random random,
        Func<string, int>? playCount = null,
        Func<string, bool>? isFavorite = null,
        IReadOnlyList<string>? recent = null,
        bool atStart = false)
    {
        ArgumentNullException.ThrowIfNull(bag);
        ArgumentNullException.ThrowIfNull(activeTracks);
        ArgumentNullException.ThrowIfNull(random);

        switch (ShuffleModes.Normalize(mode))
        {
            case ShuffleModes.Random:
                return TakeWeighted(activeTracks, excludePath, random, _ => 1.0, recent);
            case ShuffleModes.Favorites:
                return TakeWeighted(activeTracks, excludePath, random,
                    path => isFavorite is not null && isFavorite(path) ? FavoriteWeight : 1.0, recent);
            case ShuffleModes.Rare:
                return TakeWeighted(activeTracks, excludePath, random,
                    path => Math.Max(RareWeightFloor, 1.0 / (1 + Math.Max(0, playCount?.Invoke(path) ?? 0))), recent);
            case ShuffleModes.Folders:
                return TakeFromFolders(bag, activeTracks, excludePath, random, recent, atStart);
            default:
                // Шаг «назад» из начала истории не берёт из колоды: иначе вперёд она недосчиталась бы треков, ушедших в прошлое.
                if (atStart)
                    return TakeWeighted(activeTracks, excludePath, random, _ => 1.0, recent);
                return ShuffleBagSelector.TakeNext(bag, activeTracks, excludePath, random, FolderOf, recent);
        }
    }

    // Случайный выбор с вероятностью, пропорциональной весу, умноженному на «усталость»: недавно игравшие треки и папки
    // получают меньший вес. Трек не повторяется подряд, если в плейлисте есть другие.
    private static string? TakeWeighted(
        IEnumerable<string> activeTracks, string? excludePath, Random random, Func<string, double> weight,
        IReadOnlyList<string>? recent = null)
    {
        List<string> active = Distinct(activeTracks);
        if (active.Count == 0) return null;
        if (active.Count == 1) return active[0];

        List<string> candidates = excludePath is null
            ? active
            : active.Where(path => !string.Equals(path, excludePath, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0) return active[0];

        var fatigue = Fatigue.Build(active, excludePath, recent);
        double total = 0;
        var weights = new double[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            double value = weight(candidates[i]) * fatigue.Factor(candidates[i]);
            weights[i] = double.IsFinite(value) && value > 0 ? value : 0;
            total += weights[i];
        }

        // Если «усталость» обнулила всех (крошечный плейлист), выбираем по базовым весам без неё.
        if (total <= 0)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                double value = weight(candidates[i]);
                weights[i] = double.IsFinite(value) && value > 0 ? value : 1.0;
                total += weights[i];
            }
        }

        double target = random.NextDouble() * total;
        for (int i = 0; i < candidates.Count; i++)
        {
            target -= weights[i];
            if (target < 0) return candidates[i];
        }

        return candidates[^1];
    }

    // Множитель веса по недавней истории. Последние HardWindow треков исключаются совсем, следующие до SoftWindow возвращаются
    // плавно; трек из той же папки, что и предыдущий, почти не выпадает, а из недавних папок выпадает вдвое реже.
    // Папки различают только при трёх и более группах: в плейлисте из одной папки это правило не имеет смысла.
    internal sealed class Fatigue
    {
        // В большом плейлисте окна растут вместе с ним: при 20 и 80 трек в списке на тысячи записей возвращался через час-полтора,
        // что на слух похоже на повтор. Предел нужен, чтобы вес не обнулял слишком много кандидатов.
        internal const int MaxHardWindow = 150, MaxSoftWindow = 600;
        private const int RecentFolderCount = 3;
        private const double SameFolderFactor = 0.12, RecentFolderFactor = 0.5, MinRecoveredFactor = 0.15;

        private readonly Dictionary<string, int> _distance = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _recentFolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly string? _previousFolder;
        private readonly int _hardWindow, _softWindow;
        private readonly bool _useFolders;

        private Fatigue(int hardWindow, int softWindow, bool useFolders, string? previousFolder)
        {
            _hardWindow = hardWindow;
            _softWindow = softWindow;
            _useFolders = useFolders;
            _previousFolder = previousFolder;
        }

        internal static Fatigue Build(List<string> active, string? excludePath, IReadOnlyList<string>? recent)
        {
            int count = active.Count;
            int hard = Math.Clamp(count / 5, 1, MaxHardWindow);
            int soft = Math.Clamp(count / 2, hard + 1, MaxSoftWindow);
            int folders = active.Select(FolderOf).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).Count();
            var fatigue = new Fatigue(hard, soft, folders >= 3, excludePath is null ? null : FolderOf(excludePath));

            if (recent is null) return fatigue;

            int distance = 1;
            for (int i = recent.Count - 1; i >= 0 && distance <= soft; i--, distance++)
            {
                fatigue._distance.TryAdd(recent[i], distance);
                if (distance <= RecentFolderCount) fatigue._recentFolders.Add(FolderOf(recent[i]));
            }

            return fatigue;
        }

        internal double Factor(string path)
        {
            double factor = 1.0;
            if (_distance.TryGetValue(path, out int distance))
            {
                factor = distance <= _hardWindow
                    ? 0
                    : MinRecoveredFactor + (1 - MinRecoveredFactor) * (distance - _hardWindow) / (_softWindow - _hardWindow + 1.0);
            }

            if (_useFolders)
            {
                // Папку берём срезом без выделения строки: в плейлисте на десятки тысяч треков это вызывается для каждого кандидата.
                ReadOnlySpan<char> folder = Path.GetDirectoryName(path.AsSpan());
                if (_previousFolder is not null && folder.Equals(_previousFolder, StringComparison.OrdinalIgnoreCase))
                    factor *= SameFolderFactor;
                else if (_recentFolders.GetAlternateLookup<ReadOnlySpan<char>>().Contains(folder))
                    factor *= RecentFolderFactor;
            }

            return factor;
        }
    }

    // Альбом играет подряд в порядке плейлиста, затем случайная ещё не сыгранная папка; пока не прошли все папки, они не повторяются.
    // Шаг назад (atStart) зеркален: предыдущий трек альбома, а перед первым треком папки встаёт последний трек другой папки.
    private static string? TakeFromFolders(
        IList<string> bag, IEnumerable<string> activeTracks, string? excludePath, Random random,
        IReadOnlyList<string>? recent, bool atStart)
    {
        List<string> active = Distinct(activeTracks);
        if (active.Count == 0) return null;
        if (active.Count == 1) return active[0];

        string? currentFolder = excludePath is null ? null : FolderOf(excludePath);
        if (currentFolder is not null)
        {
            List<string> sameFolder = active.Where(path => SameFolder(FolderOf(path), currentFolder)).ToList();
            int position = sameFolder.FindIndex(path => string.Equals(path, excludePath, StringComparison.OrdinalIgnoreCase));
            if (position >= 0 && !atStart && position + 1 < sameFolder.Count)
                return sameFolder[position + 1];
            if (position > 0 && atStart)
                return sameFolder[position - 1];
        }

        // Первый трек каждой папки в порядке плейлиста.
        var firstOfFolder = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in active)
            firstOfFolder.TryAdd(FolderOf(path), path);

        if (firstOfFolder.Count == 1) return firstOfFolder.Values.First();

        List<string> recentFolders = RecentFolders(recent, firstOfFolder.Count / 2);

        if (atStart)
        {
            // Назад из начала папки: последний трек другой папки, не из недавних. Колода вперёд (bag) здесь не трогается.
            List<string> others = firstOfFolder.Keys
                .Where(folder => !string.Equals(folder, currentFolder, StringComparison.OrdinalIgnoreCase)).ToList();
            List<string> rested = others.Where(folder => !recentFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)).ToList();
            List<string> pool = rested.Count > 0 ? rested : others;
            string chosen = pool[random.Next(pool.Count)];
            return active.Last(path => string.Equals(FolderOf(path), chosen, StringComparison.OrdinalIgnoreCase));
        }

        var validEntries = new HashSet<string>(firstOfFolder.Values, StringComparer.OrdinalIgnoreCase);
        for (int i = bag.Count - 1; i >= 0; i--)
        {
            if (!validEntries.Contains(bag[i]) || SameFolder(FolderOf(bag[i]), currentFolder))
                bag.RemoveAt(i);
        }

        if (bag.Count == 0)
        {
            foreach (var entry in firstOfFolder)
            {
                if (!SameFolder(entry.Key, currentFolder)) bag.Add(entry.Value);
            }

            for (int i = bag.Count - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (bag[i], bag[j]) = (bag[j], bag[i]);
            }

            // Недавно игравшие папки уходят в конец круга, чтобы альбом не возвращался сразу после границы круга.
            if (recentFolders.Count > 0)
            {
                var fresh = bag.Where(path => !recentFolders.Contains(FolderOf(path), StringComparer.OrdinalIgnoreCase)).ToList();
                if (fresh.Count > 0 && fresh.Count < bag.Count)
                {
                    var tail = bag.Where(path => !fresh.Contains(path)).ToList();
                    bag.Clear();
                    foreach (string path in fresh.Concat(tail)) bag.Add(path);
                }
            }
        }

        string next = bag[0];
        bag.RemoveAt(0);
        return next;
    }

    // Папки последних сыгранных треков, от новых к старым, не больше limit штук.
    private static List<string> RecentFolders(IReadOnlyList<string>? recent, int limit)
    {
        var folders = new List<string>();
        if (recent is null || limit <= 0) return folders;

        for (int i = recent.Count - 1; i >= 0 && folders.Count < limit; i--)
        {
            string folder = FolderOf(recent[i]);
            if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
        }

        return folders;
    }

    private static string FolderOf(string path) => Path.GetDirectoryName(path) ?? string.Empty;

    private static bool SameFolder(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static List<string> Distinct(IEnumerable<string> tracks) => tracks
        .Where(path => !string.IsNullOrWhiteSpace(path))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}
