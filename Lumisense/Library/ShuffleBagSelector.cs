using System;
using System.Collections.Generic;
using System.Linq;

namespace Lumisense;

/// <summary>
/// Selects tracks from a shuffled bag. Every distinct active path is consumed once
/// before the bag is rebuilt, while the current path is excluded at cycle boundaries.
/// </summary>
public static class ShuffleBagSelector
{
    public static string? TakeNext(
        IList<string> bag,
        IEnumerable<string> activeTracks,
        string? excludePath,
        Random random,
        Func<string, string>? groupOf = null,
        IReadOnlyList<string>? recent = null)
    {
        ArgumentNullException.ThrowIfNull(bag);
        ArgumentNullException.ThrowIfNull(activeTracks);
        ArgumentNullException.ThrowIfNull(random);

        List<string> active = activeTracks
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (active.Count == 0) return null;
        if (active.Count == 1) return active[0];

        var activeSet = active.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (int i = bag.Count - 1; i >= 0; i--)
        {
            if (!activeSet.Contains(bag[i])) bag.RemoveAt(i);
        }

        // Восстановленная колода может быть частичной и содержать только текущий трек.
        // Удаляем текущий путь из неё, чтобы он не повторился; если допустимых кандидатов
        // не осталось, строим новую полную колоду.
        if (excludePath is not null)
        {
            for (int i = bag.Count - 1; i >= 0; i--)
            {
                if (string.Equals(bag[i], excludePath, StringComparison.OrdinalIgnoreCase))
                    bag.RemoveAt(i);
            }
        }

        if (bag.Count == 0)
        {
            foreach (string path in active)
                bag.Add(path);
            ShuffleInPlace(bag, random);
            MoveRecentToTheEnd(bag, recent, active.Count / 2);

            if (excludePath is not null && bag.Count > 1
                && string.Equals(bag[0], excludePath, StringComparison.OrdinalIgnoreCase))
            {
                int swapIndex = random.Next(1, bag.Count);
                (bag[0], bag[swapIndex]) = (bag[swapIndex], bag[0]);
            }
        }

        // Каждый трек круга выпадает ровно один раз, но порядок внутри колоды можно слегка подправить: берём ближайший к началу
        // трек из другой группы (папки), чтобы альбом не шёл подряд сам по себе.
        int pick = 0;
        if (groupOf is not null && excludePath is not null)
        {
            string previousGroup = groupOf(excludePath);
            int scan = Math.Min(bag.Count, SpacingLookahead);
            for (int i = 0; i < scan; i++)
            {
                if (!string.Equals(groupOf(bag[i]), previousGroup, StringComparison.OrdinalIgnoreCase))
                {
                    pick = i;
                    break;
                }
            }
        }

        string next = bag[pick];
        bag.RemoveAt(pick);
        return next;
    }

    private const int SpacingLookahead = 8;

    // Новая колода начинается не с недавно игравших треков: последние до половины плейлиста уходят в её конец, так что трек не
    // возвращается сразу после границы круга, после ручного выбора строки или после смены набора папок. Остальные остаются
    // в случайном порядке, а половина плейлиста всегда свободна, чтобы порядок кругов не становился одинаковым.
    private static void MoveRecentToTheEnd(IList<string> bag, IReadOnlyList<string>? recent, int limit)
    {
        if (recent is null || recent.Count == 0 || limit <= 0) return;

        var avoid = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = recent.Count - 1; i >= 0 && avoid.Count < limit; i--)
            avoid.Add(recent[i]);

        var fresh = new List<string>(bag.Count);
        var tail = new List<string>();
        foreach (string path in bag)
            (avoid.Contains(path) ? tail : fresh).Add(path);

        if (tail.Count == 0 || fresh.Count == 0) return;

        bag.Clear();
        foreach (string path in fresh) bag.Add(path);
        foreach (string path in tail) bag.Add(path);
    }

    private static void ShuffleInPlace(IList<string> list, Random random)
    {
        for (int i = list.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
    }
}
