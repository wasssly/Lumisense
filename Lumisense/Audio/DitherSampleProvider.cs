using System;
using System.Threading;
using NAudio.Wave;

namespace Lumisense;

// TPDF-дизеринг последним звеном цепочки: в монопольном режиме float округляется до 16/24 бит, и без шума
// квантования остаётся гармонической «зернистостью» на тихих местах. Нуль в TargetBits — без обработки.
public sealed class DitherSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private int _targetBits;
    private int _exact;
    private uint _state = 0x9E3779B9u;

    public DitherSampleProvider(ISampleProvider source) => _source = source;

    public WaveFormat WaveFormat => _source.WaveFormat;

    // Разрядность устройства: дизерим только 16 и 24 бита, остальное (float, 32) оставляем как есть.
    public int TargetBits
    {
        get => Volatile.Read(ref _targetBits);
        set => Volatile.Write(ref _targetBits, value is 16 or 24 ? value : 0);
    }

    // Bit-perfect путь: вместо шума отсчёты подгоняются под преобразование в целые внутри NAudio.
    public bool Exact
    {
        get => Volatile.Read(ref _exact) != 0;
        set => Volatile.Write(ref _exact, value ? 1 : 0);
    }

    public int Read(Span<float> buffer)
    {
        int read = _source.Read(buffer);
        int bits = TargetBits;
        if (read <= 0 || bits == 0) return read;

        Span<float> samples = buffer[..read];
        if (Exact)
        {
            KeepIntegers(samples, bits);
            return read;
        }

        if (IsSilent(samples)) return read;

        // Один шаг младшего разряда: амплитуда треугольного шума — ±1 LSB.
        float lsb = 1f / (1 << (bits - 1));
        for (int i = 0; i < samples.Length; i++)
        {
            float noise = (NextUniform() - NextUniform()) * lsb;
            samples[i] = Math.Clamp(samples[i] + noise, -1f, 1f);
        }

        return read;
    }

    // Декодер делит целые на 2^(bits-1), а NAudio умножает на 2^(bits-1)−1 и отбрасывает дробь: без поправки почти
    // каждый отсчёт уходит на 1 LSB. Неточным остаётся только отрицательный максимум, его NAudio обрезает.
    private static void KeepIntegers(Span<float> samples, int bits)
    {
        double decodeScale = 1 << (bits - 1);
        double encodeScale = decodeScale - 1;
        for (int i = 0; i < samples.Length; i++)
        {
            double value = Math.Round(samples[i] * decodeScale);
            if (value != 0) samples[i] = (float)((value + 0.5 * Math.Sign(value)) / encodeScale);
        }
    }

    // Цифровая тишина (пауза, начало fade-in) остаётся тишиной, а не шипением на −96 dBFS.
    private static bool IsSilent(ReadOnlySpan<float> samples)
    {
        foreach (float sample in samples)
            if (sample != 0f) return false;
        return true;
    }

    // xorshift32: равномерное число в [0, 1).
    private float NextUniform()
    {
        uint x = _state;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _state = x;
        return (x >> 8) * (1f / (1 << 24));
    }
}
