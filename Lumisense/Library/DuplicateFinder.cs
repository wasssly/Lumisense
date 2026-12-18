namespace Lumisense;

internal sealed record DuplicateCandidate(
    string Path, string Artist, string Title, double DurationSeconds, long SizeBytes, int BitrateKbps);

// Дубликаты — файлы с одинаковыми исполнителем и названием и почти равной длительностью: так отличаются
// ремиксы и версии, которые по тегам совпадают. Первый в группе — лучшая копия.
internal static class DuplicateFinder
{
    public const double DurationToleranceSeconds = 2;

    private static readonly HashSet<string> LosslessExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".flac", ".wav", ".ape", ".wv", ".aiff", ".aif", ".alac" };

    public static List<IReadOnlyList<DuplicateCandidate>> Find(IEnumerable<DuplicateCandidate> candidates)
    {
        var groups = new List<IReadOnlyList<DuplicateCandidate>>();
        var byKey = candidates
            .GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(c => (Key: Normalize(c.Artist) + "\u0001" + Normalize(c.Title), Item: c))
            .Where(x => Normalize(x.Item.Title).Length > 0)
            .GroupBy(x => x.Key);

        foreach (var sameName in byKey)
        {
            var sorted = sameName.Select(x => x.Item).OrderBy(c => c.DurationSeconds).ToList();
            var cluster = new List<DuplicateCandidate>();
            foreach (var item in sorted)
            {
                if (cluster.Count > 0 && item.DurationSeconds - cluster[0].DurationSeconds > DurationToleranceSeconds)
                {
                    AddIfDuplicates(groups, cluster);
                    cluster = new List<DuplicateCandidate>();
                }

                cluster.Add(item);
            }

            AddIfDuplicates(groups, cluster);
        }

        return groups
            .OrderBy(g => Normalize(g[0].Artist), StringComparer.Ordinal)
            .ThenBy(g => Normalize(g[0].Title), StringComparer.Ordinal)
            .ToList();
    }

    private static void AddIfDuplicates(List<IReadOnlyList<DuplicateCandidate>> groups, List<DuplicateCandidate> cluster)
    {
        if (cluster.Count < 2) return;
        groups.Add(cluster
            .OrderByDescending(c => IsLossless(c.Path))
            .ThenByDescending(c => c.BitrateKbps)
            .ThenByDescending(c => c.SizeBytes)
            .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .ToList());
    }

    public static bool IsLossless(string path) => LosslessExtensions.Contains(System.IO.Path.GetExtension(path));

    // Регистр, пробелы и знаки препинания не различают одну и ту же запись.
    internal static string Normalize(string? value) =>
        string.IsNullOrEmpty(value)
            ? string.Empty
            : new string(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
