using System.Numerics;

namespace Lumisense;

// Спектр для острова: энергия каналов, окно Ханна, БПФ и 40 логарифмических полос (45 Гц — 14 кГц) с лёгким подъёмом высоких частот.
// Push вызывает аудиопоток, Analyze — поток интерфейса; кольцо читается без блокировок, редкая «рваная» выборка не видна.
internal sealed class SpectrumAnalyzer
{
    public const int Bands = 40;

    private const double LowestHz = 45, HighestHz = 14000, UsableShare = 0.45;
    private const double WindowSeconds = 0.04, TiltDbPerOctave = 2, TiltPivotHz = 1000;
    private const int SmallestWindow = 1024;

    private readonly int _size, _mask;
    private readonly float[] _ring, _right;
    private readonly double[] _re, _im, _power, _cumulative;
    private readonly double[] _window, _cos, _sin;
    private readonly int[] _reverse;
    private readonly double[] _from = new double[Bands], _to = new double[Bands], _tilt = new double[Bands];
    private readonly double _scale;
    private int _head;

    public SpectrumAnalyzer(int sampleRate)
    {
        _size = SmallestWindow;
        while (_size < sampleRate * WindowSeconds) _size <<= 1;
        _mask = _size - 1;

        _ring = new float[_size];
        _right = new float[_size];
        _re = new double[_size];
        _im = new double[_size];
        _power = new double[_size / 2];
        _cumulative = new double[_size / 2 + 1];

        _window = new double[_size];
        double sum = 0;
        for (int i = 0; i < _size; i++)
        {
            _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (_size - 1));
            sum += _window[i];
        }

        // Синус с амплитудой A даёт мощность A² в своём бине.
        _scale = 4 / (sum * sum);

        int bits = BitOperations.Log2((uint)_size);
        _reverse = new int[_size];
        for (int i = 0; i < _size; i++)
        {
            int mirrored = 0;
            for (int bit = 0; bit < bits; bit++)
                if ((i >> bit & 1) != 0) mirrored |= 1 << (bits - 1 - bit);
            _reverse[i] = mirrored;
        }

        _cos = new double[_size / 2];
        _sin = new double[_size / 2];
        for (int k = 0; k < _size / 2; k++)
        {
            _cos[k] = Math.Cos(2 * Math.PI * k / _size);
            _sin[k] = Math.Sin(2 * Math.PI * k / _size);
        }

        double highest = Math.Min(HighestHz, sampleRate * UsableShare), binsPerHz = (double)_size / sampleRate;
        double ratio = Math.Pow(highest / LowestHz, 1.0 / Bands), edgeHz = LowestHz;
        double tiltExponent = TiltDbPerOctave * Math.Log(10) / 10;
        for (int b = 0; b < Bands; b++)
        {
            double nextHz = edgeHz * ratio;
            _from[b] = edgeHz * binsPerHz;
            _to[b] = nextHz * binsPerHz;
            _tilt[b] = Math.Exp(tiltExponent * Math.Log2(Math.Sqrt(edgeHz * nextHz) / TiltPivotHz));
            edgeHz = nextHz;
        }
    }

    public void Push(ReadOnlySpan<float> samples, int channels)
    {
        int head = Volatile.Read(ref _head);
        if (channels <= 0) return;
        for (int offset = 0; offset + channels <= samples.Length; offset += channels)
        {
            float left = samples[offset];
            if (channels > 2)
            {
                for (int c = 1; c < channels; c++) left += samples[offset + c];
                left /= channels;
            }
            _ring[head] = left;
            _right[head] = channels == 2 ? samples[offset + 1] : left;
            head = (head + 1) & _mask;
        }

        Volatile.Write(ref _head, head);
    }

    // Заполняет bands (не меньше Bands элементов) энергией полос: 1,0 — синус полной амплитуды.
    public void Analyze(float[] bands)
    {
        int oldest = Volatile.Read(ref _head);
        // Упаковываем L + iR в одно БПФ. Сумма мощностей зеркальных бинов убирает перекрёстные члены.
        for (int i = 0; i < _size; i++)
        {
            int index = (oldest + i) & _mask;
            _re[_reverse[i]] = _ring[index] * _window[i];
            _im[_reverse[i]] = _right[index] * _window[i];
        }
        Transform();

        double running = 0;
        for (int k = 0; k < _power.Length; k++)
        {
            _cumulative[k] = running;
            int mirror = (-k) & _mask;
            _power[k] = (_re[k] * _re[k] + _im[k] * _im[k]
                + _re[mirror] * _re[mirror] + _im[mirror] * _im[mirror]) * (_scale * 0.25);
            running += _power[k];
        }

        _cumulative[_power.Length] = running;
        for (int b = 0; b < Bands; b++) bands[b] = (float)((AreaUnder(_to[b]) - AreaUnder(_from[b])) * _tilt[b]);
    }

    // Площадь под кривой мощности от начала спектра до позиции x (в бинах; бин k занимает отрезок от k - 0,5 до k + 0,5).
    // Разность двух таких площадей даёт энергию любой полосы без перебора её бинов.
    private double AreaUnder(double x)
    {
        double shifted = Math.Clamp(x + 0.5, 0, _power.Length);
        int bin = Math.Min((int)shifted, _power.Length - 1);
        return _cumulative[bin] + (shifted - bin) * _power[bin];
    }

    // Вход уже разложен в _re в порядке с инверсией битов, поэтому остаются только «бабочки».
    private void Transform()
    {
        int n = _size;
        for (int span = 1; span < n; span <<= 1)
        {
            int stride = n / (2 * span);
            for (int start = 0; start < n; start += 2 * span)
            {
                for (int k = 0; k < span; k++)
                {
                    int a = start + k, b = a + span, twiddle = k * stride;
                    double c = _cos[twiddle], s = _sin[twiddle];
                    double tr = _re[b] * c + _im[b] * s, ti = _im[b] * c - _re[b] * s;
                    _re[b] = _re[a] - tr;
                    _im[b] = _im[a] - ti;
                    _re[a] += tr;
                    _im[a] += ti;
                }
            }
        }
    }
}
