using Lumisense;
using System;
using System.Linq;
using NAudio.Wave;
using Xunit;

namespace Lumisense.Tests;

public sealed class LimiterSampleProviderTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(24, 2)]
    [InlineData(95, 2)]
    [InlineData(96, 1)]
    [InlineData(97, 2)]
    public void ShortStreams_KeepExactLengthAndFirstFrame(int frames, int channels)
    {
        foreach (bool enabled in new[] { true, false })
        {
            float[] input = Enumerable.Range(1, frames * channels).Select(i => i / 256f).ToArray();
            var limiter = new LimiterSampleProvider(new ArrayProvider(input, channels)) { Enabled = enabled };
            var block = new float[7 * channels];
            var output = new List<float>();
            int n;
            while ((n = limiter.Read(block)) > 0)
            {
                output.AddRange(block[..n]);
                Assert.Equal(0, limiter.Read(Span<float>.Empty));
            }
            Assert.Equal(input, output);
            Assert.Equal(0, limiter.Read(block));
        }
    }

    [Fact]
    public void ShortImpulse_IsLimitedWithoutLeadingSilence()
    {
        var limiter = new LimiterSampleProvider(new ArrayProvider([2f, -2f], 2));
        float[] output = new float[12];
        Assert.Equal(2, limiter.Read(output));
        Assert.InRange(output[0], 0.9f, LimiterSampleProvider.Ceiling);
        Assert.Equal(-output[0], output[1]);
        Assert.Equal(0, limiter.Read(output));
    }

    private static float[] Run(float[] input, int channels, bool enabled = true)
    {
        var provider = new LimiterSampleProvider(new ArrayProvider(input, channels)) { Enabled = enabled };
        var output = new float[input.Length];
        int offset = 0;
        while (offset < output.Length)
        {
            int read = provider.Read(output.AsSpan(offset, Math.Min(480, output.Length - offset)));
            if (read == 0) break;
            offset += read;
        }

        return output;
    }

    [Fact]
    public void QuietSignal_IsOnlyDelayed()
    {
        float[] input = Enumerable.Range(0, 4800).Select(i => 0.5f * (float)Math.Sin(i * 0.05)).ToArray();
        float[] output = Run(input, 1);

        for (int i = 0; i < input.Length; i++)
            Assert.Equal(input[i], output[i], 6);
    }

    [Fact]
    public void StreamLength_IsPreserved_AndTheTailIsFlushed()
    {
        float[] input = Enumerable.Repeat(0.25f, 1000).ToArray();
        var provider = new LimiterSampleProvider(new ArrayProvider(input, 2));

        var all = new System.Collections.Generic.List<float>();
        var buffer = new float[64];
        int read;
        while ((read = provider.Read(buffer)) > 0)
            all.AddRange(buffer.Take(read));

        Assert.Equal(input.Length, all.Count);
        Assert.All(all, sample => Assert.Equal(0.25f, sample, 6));
    }

    [Fact]
    public void LoudSignal_NeverExceedsCeiling()
    {
        float[] input = Enumerable.Range(0, 48000).Select(i => 2.5f * (float)Math.Sin(i * 0.03)).ToArray();
        float[] output = Run(input, 1);

        Assert.True(output.Max(sample => Math.Abs(sample)) <= LimiterSampleProvider.Ceiling + 1e-6f);
        Assert.True(output.Max(sample => Math.Abs(sample)) > 0.9f);
    }

    [Fact]
    public void Disabled_DoesNotChangeLevel()
    {
        float[] input = Enumerable.Repeat(1.5f, 4800).ToArray();
        float[] output = Run(input, 2, enabled: false);

        Assert.Equal(1.5f, output[^1], 6);
    }

    private sealed class ArrayProvider : ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public ArrayProvider(float[] samples, int channels)
        {
            _samples = samples;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(Span<float> buffer)
        {
            int count = Math.Min(buffer.Length, _samples.Length - _position);
            _samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }
}
