namespace Lumisense;

internal static class PlaybackTimeFormat
{
    // Формат "mm:ss" берёт только минутный компонент: час выпадал, и 75:00 показывалось как 15:00.
    public static string Format(TimeSpan time) =>
        time.TotalHours >= 1 ? $"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : time.ToString(@"mm\:ss");

    internal const int MaxCachedDurations = 10_000;

    internal static double CachedDuration(string path, IReadOnlyDictionary<string, double> previous,
        Dictionary<string, double> current, Func<string, double> readSeconds)
    {
        if (TrackTagCache.KeyOf(path) is not { } key) return 0;
        if (!previous.TryGetValue(key, out double seconds)) seconds = readSeconds(path);
        if (double.IsFinite(seconds) && seconds > 0 && current.Count < MaxCachedDurations) current[key] = seconds;
        return seconds;
    }

    internal static (TimeSpan Total, int Unknown) QueueDuration(
        IEnumerable<string> paths, Func<string, double> readSeconds, CancellationToken token)
    {
        var durations = new Dictionary<string, double>(PlaylistPaths.Comparer);
        double total = 0;
        int unknown = 0;
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!durations.TryGetValue(path, out double seconds))
                durations[path] = seconds = readSeconds(path);

            if (double.IsFinite(seconds) && seconds > 0) total += seconds;
            else unknown++;
        }

        return (TimeSpan.FromSeconds(total), unknown);
    }
}
