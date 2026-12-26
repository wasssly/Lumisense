using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;

namespace Lumisense;

// Считает пики амплитуды (0..1) для WaveformView — всегда BucketCount значений независимо
// от длительности, чтобы полоса была одной ширины и для трёхминутного трека, и для часового.
public static class WaveformGenerator
{
    // 300 делений: детальнее видимого на типичной ширине окна, с запасом для широкого/квадратного вида,
    // но достаточно мало, чтобы расчёт и отрисовка (WaveformView.OnRender) были дёшевы.
    public const int BucketCount = 300;

    // Сэмплов на один грубый пик до сжатия к BucketCount: фиксированный размер, а не от TotalTime —
    // для mp3 (VBR) длительность лишь оценка, и её погрешность сдвинула бы пики к концу трека.
    private const int ChunkSamples = 1024;

    // Не блокирует вызывающий поток — вызывается из UI-потока (MainWindow), а сам расчёт читает
    // и декодирует файл целиком, для длинных FLAC/WAV это не мгновенно.
    public static Task<float[]?> GenerateAsync(string filePath, CancellationToken ct = default)
        => Task.Run(() => Generate(filePath, ct), ct);

    internal sealed record CachedPeaks(LoudnessCache.FileStamp Stamp, float[] Values);

    internal static async Task<CachedPeaks?> ResolveAsync(string path, CachedPeaks? cached,
        Task<CachedPeaks?>? combined, CancellationToken token)
    {
        var stamp = await Task.Run(() => LoudnessCache.FileStamp.Read(path), token);
        if (stamp is null) return null;
        if (cached?.Stamp == stamp) return cached;

        var result = combined is null ? null : await combined.WaitAsync(token);
        if (result is null)
        {
            var peaks = await GenerateAsync(path, token);
            if (peaks is null) return null;
            result = new CachedPeaks(stamp.Value, peaks);
        }

        // Файл могли заменить, пока декодер читал старую версию.
        return await Task.Run(() => LoudnessCache.FileStamp.Read(path), token) == result.Stamp ? result : null;
    }

    internal sealed class Peaks(int channels)
    {
        private readonly int _chunkSize = ChunkSamples * Math.Max(1, channels);
        private readonly List<float> _chunks = [];
        private int _filled;
        private float _peak;

        // Анализ короткого файла заканчивается раньше, чем JIT успевает оптимизировать векторный цикл.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void Add(ReadOnlySpan<float> samples)
        {
            // Размер порции декодера и шаг измерения LUFS не должны сдвигать границы пиков.
            while (!samples.IsEmpty)
            {
                int count = Math.Min(samples.Length, _chunkSize - _filled);
                float peak = _peak;
                var block = samples[..count];
                if (Vector.IsHardwareAccelerated && block.Length >= Vector<float>.Count)
                {
                    var maxima = Vector<float>.Zero;
                    while (block.Length >= Vector<float>.Count)
                    {
                        maxima = Vector.Max(Vector.Abs(new Vector<float>(block)), maxima);
                        block = block[Vector<float>.Count..];
                    }
                    for (int i = 0; i < Vector<float>.Count; i++)
                        if (maxima[i] > peak) peak = maxima[i];
                }
                foreach (float sample in block)
                {
                    float amplitude = Math.Abs(sample);
                    if (amplitude > peak) peak = amplitude;
                }
                _peak = peak;
                samples = samples[count..];
                _filled += count;
                if (_filled != _chunkSize) continue;
                _chunks.Add(_peak);
                _filled = 0;
                _peak = 0;
            }
        }

        public float[]? Finish()
        {
            if (_filled > 0) _chunks.Add(_peak);
            if (_chunks.Count == 0) return null;

            // Даунсемплинг до BucketCount: берём максимум в группе, а не среднее, чтобы короткие громкие
            // всплески (удар барабана) не размазывались.
            var result = new float[BucketCount];
            for (int b = 0; b < BucketCount; b++)
            {
                int startIdx = (int)((long)b * _chunks.Count / BucketCount);
                int endIdx = (int)((long)(b + 1) * _chunks.Count / BucketCount);
                if (endIdx <= startIdx) endIdx = startIdx + 1;
                endIdx = System.Math.Min(endIdx, _chunks.Count);

                float maxInGroup = 0f;
                for (int i = startIdx; i < endIdx; i++)
                    if (_chunks[i] > maxInGroup) maxInGroup = _chunks[i];

                result[b] = maxInGroup;
            }

            // Нормализация к максимальному пику, иначе тихо смастеренные треки выглядели бы почти плоской линией.
            float overallMax = result.Max();
            if (overallMax > 0.0001f)
            {
                for (int i = 0; i < result.Length; i++)
                    result[i] = System.Math.Min(result[i] / overallMax, 1f);
            }

            return result;
        }
    }

    private static float[]? Generate(string filePath, CancellationToken ct)
    {
        try
        {
            using var reader = TrackReaderFactory.Open(filePath);
            int channels = reader.WaveFormat.Channels;
            var peaks = new Peaks(channels);
            // Читаем несколько блоков за раз, сохраняя разрешение волны и ограничивая размер буфера для многоканального аудио.
            int chunksPerRead = Math.Clamp(8 / channels, 1, 4);
            var buffer = new float[chunksPerRead * ChunkSamples * channels];
            int read;
            while ((read = reader.Read(buffer)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                peaks.Add(buffer.AsSpan(0, read));
            }
            return peaks.Finish();
        }
        catch (System.OperationCanceledException)
        {
            // Отмена пробрасывается как есть — Task.Run сам пометит задачу отменённой (в отличие от прочих ошибок ниже).
            throw;
        }
        catch (System.Exception ex)
        {
            // Повреждённый/недоступный файл — WaveformView по-прежнему показывает заглушку,
            // но причина больше не теряется и доступна в логах для диагностики.
            Logger.Warn($"Не удалось построить waveform для {filePath}: {ex.Message}");
            return null;
        }
    }
}
