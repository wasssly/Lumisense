using NAudio.Wave;

namespace Lumisense;

// Плавное включение и выключение звука. Затухание идёт от ТЕКУЩЕЙ громкости, а не от полной, поэтому быстрый
// Next/Previous или пауза посреди нарастания не дают щелчка. Скорость постоянная, из середины переход короче.
internal sealed class SmoothFadeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly double _sampleRate;
    private readonly object _lock = new();
    private double _gain, _target, _slope;
    private bool _fadeOutPending;

    public SmoothFadeSampleProvider(ISampleProvider source, bool initiallySilent = false)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        _sampleRate = source.WaveFormat.SampleRate;
        _gain = _target = initiallySilent ? 0 : 1;
        _slope = 1;
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    // Звук стал полностью тихим после BeginFadeOut; приходит с аудиопотока.
    public event EventHandler? FadeOutComplete;

    public void BeginFadeIn(double milliseconds) => Begin(1, milliseconds);

    public void BeginFadeOut(double milliseconds)
    {
        Begin(0, milliseconds);
        lock (_lock) _fadeOutPending = true;
    }

    private void Begin(double target, double milliseconds)
    {
        lock (_lock)
        {
            _target = target;
            _slope = 1.0 / Math.Max(1, _sampleRate * milliseconds / 1000.0);
            if (target > 0) _fadeOutPending = false;
        }
    }

    public int Read(Span<float> buffer)
    {
        int read = _source.Read(buffer);

        double gain, target, slope;
        lock (_lock)
        {
            gain = _gain;
            target = _target;
            slope = _slope;
        }

        // Постоянная громкость (полная или тишина) — без пересчёта каждого отсчёта.
        if (gain == target)
        {
            if (gain != 1) ApplyConstant(buffer[..Math.Max(read, 0)], gain);
        }
        else
        {
            for (int frame = 0; frame + _channels <= read; frame += _channels)
            {
                gain = gain < target ? Math.Min(target, gain + slope) : Math.Max(target, gain - slope);
                for (int c = 0; c < _channels; c++) buffer[frame + c] *= (float)gain;
            }
        }

        bool completed = false;
        lock (_lock)
        {
            // Пока выполнялось чтение, могли вызвать Begin*: тогда новую цель не затираем.
            if (_target == target) _gain = gain;
            if (_gain == 0 && _target == 0 && _fadeOutPending)
            {
                _fadeOutPending = false;
                completed = true;
            }
        }

        if (completed) FadeOutComplete?.Invoke(this, EventArgs.Empty);
        return read;
    }

    private static void ApplyConstant(Span<float> samples, double gain)
    {
        float value = (float)gain;
        for (int i = 0; i < samples.Length; i++) samples[i] *= value;
    }
}
