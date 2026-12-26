namespace Lumisense;

// Фоновое измерение громкости файла для ReplayGain без тегов; кэш и применение результата остаются за вызывающим.
internal static class LoudnessScanner
{
    // Тег ReplayGain или запись в кэше делают измерение лишним.
    public static bool IsNeeded(string path) => !LoudnessCache.Shared.TryGetLufs(path, out _) && !ReplayGainReader.HasGainTag(path);

    // Возвращает null для тишины и нечитаемого результата (±бесконечность, NaN), которые нельзя положить в кэш.
    public static double? Measure(string path, CancellationToken ct) => Analyze(path, false, ct).Lufs;

    internal static (double? Lufs, float[]? Peaks) Analyze(string path, bool waveform, CancellationToken ct)
    {
        // Фоновая работа не должна отнимать процессор у воспроизведения.
        var thread = Thread.CurrentThread;
        var previousPriority = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal;
        try
        {
            using var reader = TrackReaderFactory.Open(path);
            var peaks = waveform ? new WaveformGenerator.Peaks(reader.WaveFormat.Channels) : null;
            double lufs = LoudnessAnalyzer.MeasureIntegratedLufs(reader, ct, peaks);
            return (double.IsFinite(lufs) ? lufs : null, peaks?.Finish());
        }
        finally
        {
            thread.Priority = previousPriority;
        }
    }
}
