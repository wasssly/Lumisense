using System;
using System.Threading;
using NAudio.Wave;

namespace Lumisense;

// Подставляет заранее подготовленный следующий источник без остановки выхода; с crossfadeFrames > 0 сводит оба по равной мощности.
// Switched и PreviousFinished приходят с audio thread; Disarm отдаёт токен, только если переключения ещё не было.
public sealed class GaplessSampleProvider : ISampleProvider
{
    private readonly object _armLock = new();
    private ISampleProvider _current;
    private Func<long>? _currentRemaining;

    private ISampleProvider? _next;
    private object? _token;
    private int _nextCrossfadeFrames;
    private Func<long>? _nextRemaining;

    private ISampleProvider? _previous;
    private readonly Func<double>? _playbackRate;
    private double _remaining = double.NaN;
    private int _resetRemaining;
    private int _mixedFrames;
    private int _mixFrames;
    private float[] _scratch = Array.Empty<float>();

    // Остаток в кадрах выходной частоты при скорости 1×. Декодер читает вперёд, поэтому
    // сверяемся с ним только при подключении и после перемотки, затем считаем выданные кадры.
    public GaplessSampleProvider(ISampleProvider first, Func<long>? remainingFrames = null, Func<double>? playbackRate = null)
    {
        _current = first;
        _currentRemaining = remainingFrames;
        _playbackRate = playbackRate;
    }

    internal bool HasCrossfade => Volatile.Read(ref _previous) is not null || ArmedCrossfadeFrames() > 0;

    internal void ResetRemainingFrames() => Volatile.Write(ref _resetRemaining, 1);

    private long FramesLeft(double rate)
    {
        if (Interlocked.Exchange(ref _resetRemaining, 0) != 0 || double.IsNaN(_remaining))
        {
            long frames = SafeRemaining(_currentRemaining);
            _remaining = frames == long.MaxValue ? double.PositiveInfinity : frames;
        }

        return double.IsPositiveInfinity(_remaining) ? long.MaxValue : (long)Math.Max(0, Math.Round(_remaining / rate));
    }

    public WaveFormat WaveFormat => _current.WaveFormat;

    public event Action<object>? Switched;
    public event Action? PreviousFinished;

    // true — следующий источник принят и будет подставлен.
    public bool Arm(ISampleProvider next, object token, int crossfadeFrames = 0, Func<long>? nextRemainingFrames = null)
    {
        var format = _current.WaveFormat;
        if (next.WaveFormat.SampleRate != format.SampleRate || next.WaveFormat.Channels != format.Channels
            || next.WaveFormat.Encoding != format.Encoding)
            return false;

        lock (_armLock)
        {
            if (_next is not null) return false;

            _next = next;
            _token = token;
            _nextCrossfadeFrames = Math.Max(0, crossfadeFrames);
            _nextRemaining = nextRemainingFrames;
            return true;
        }
    }

    public object? Disarm()
    {
        lock (_armLock)
        {
            object? token = _token;
            _next = null;
            _token = null;
            _nextRemaining = null;
            return token;
        }
    }

    public int Read(Span<float> buffer)
    {
        int channels = WaveFormat.Channels;
        buffer = buffer[..(buffer.Length - buffer.Length % channels)];
        double rate = Math.Max(0.25, _playbackRate?.Invoke() ?? 1);
        int total = 0;
        while (total < buffer.Length)
        {
            long remaining = FramesLeft(rate);
            if (_previous is not null)
            {
                int mixed = ReadMixing(buffer[total..], channels, rate);
                total += mixed;
                if (mixed == 0 && _previous is not null) break;
                continue;
            }

            if (TryStartCrossfade(remaining)) continue;

            var span = buffer[total..];
            int crossfade = ArmedCrossfadeFrames();
            if (crossfade > 0 && remaining != long.MaxValue && remaining > crossfade)
            {
                // Не читаем дальше точки начала перекрытия, чтобы оно стартовало точно, а не на границе большого буфера.
                long frames = Math.Max(1, remaining - crossfade);
                int limit = (int)Math.Min(span.Length, frames * channels);
                span = span[..Math.Max(channels, limit)];
            }

            int read = _current.Read(span);
            if (read > 0)
            {
                _remaining -= read / channels * rate;
                total += read;
                continue;
            }

            if (!TrySwitchAtEnd()) break;
        }

        return total;
    }

    private int ArmedCrossfadeFrames()
    {
        lock (_armLock) return _next is null ? 0 : _nextCrossfadeFrames;
    }

    private static long SafeRemaining(Func<long>? remaining)
    {
        if (remaining is null) return long.MaxValue;

        try
        {
            return remaining();
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            return long.MaxValue;
        }
    }

    private bool TryTakeNext(out ISampleProvider next, out object? token, out int crossfade, out Func<long>? nextRemaining, long? remaining = null)
    {
        lock (_armLock)
        {
            next = _next!;
            token = _token;
            crossfade = _nextCrossfadeFrames;
            nextRemaining = _nextRemaining;
            if (_next is null || (remaining.HasValue && (crossfade <= 0 || remaining.Value > crossfade))) return false;

            _next = null;
            _token = null;
            _nextRemaining = null;
            return true;
        }
    }

    private bool TryStartCrossfade(long remaining)
    {
        if (_currentRemaining is null || remaining <= 0) return false;
        if (!TryTakeNext(out var next, out var token, out int frames, out var nextRemaining, remaining)) return false;

        _previous = _current;
        _mixedFrames = 0;
        _mixFrames = (int)Math.Clamp(remaining, 1, frames);
        _current = next;
        _currentRemaining = nextRemaining;
        _remaining = double.NaN;
        if (token is not null) Switched?.Invoke(token);
        return true;
    }

    private bool TrySwitchAtEnd()
    {
        if (!TryTakeNext(out var next, out var token, out int crossfade, out var nextRemaining)) return false;

        _current = next;
        _currentRemaining = nextRemaining;
        _remaining = double.NaN;
        if (token is not null) Switched?.Invoke(token);
        // Если трек кончился раньше прогноза, микширования не будет, но прежний файл всё равно нужно освободить.
        if (crossfade > 0) PreviousFinished?.Invoke();
        return true;
    }

    private int ReadMixing(Span<float> buffer, int channels, double rate)
    {
        int frames = Math.Min(buffer.Length / channels, _mixFrames - _mixedFrames);
        buffer = buffer[..(frames * channels)];
        if (_scratch.Length < buffer.Length) _scratch = new float[buffer.Length];

        int previousRead = Fill(_previous!, _scratch.AsSpan(0, buffer.Length));
        int nextRead = Fill(_current, buffer);
        _remaining -= nextRead / channels * rate;
        int count = Math.Max(previousRead, nextRead);
        for (int i = 0; i < count; i += channels)
        {
            double angle = (_mixedFrames + i / channels) * (Math.PI / 2 / _mixFrames);
            var (sin, cos) = Math.SinCos(angle);
            for (int c = i; c < i + channels; c++)
            {
                float outgoing = c < previousRead ? _scratch[c] * (float)cos : 0f;
                float incoming = c < nextRead ? buffer[c] * (float)sin : 0f;
                buffer[c] = outgoing + incoming;
            }
        }

        _mixedFrames += count / channels;
        if (previousRead < buffer.Length || _mixedFrames >= _mixFrames)
        {
            _previous = null;
            PreviousFinished?.Invoke();
        }

        return count;
    }

    private static int Fill(ISampleProvider source, Span<float> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = source.Read(buffer[total..]);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}
