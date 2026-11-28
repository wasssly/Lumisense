using System;
using Lumisense;
using NAudio.Wave;
using Xunit;

namespace Lumisense.Tests;

public sealed class PlaybackChainTests
{
    private sealed class ConstantSource(float value) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

        public int Read(Span<float> buffer)
        {
            buffer.Fill(value);
            return buffer.Length;
        }
    }

    private static ChainOptions Options(float gain) =>
        new(null, false, false, 0, 100, 0, 0, gain, false, false);

    [Fact]
    public void Build_ChainsEveryStageAndKeepsFormat()
    {
        var equalizer = new EqualizerSampleProvider(new ConstantSource(0.25f));

        ChainParts chain = PlaybackChain.Build(equalizer, Options(1f));

        Assert.Equal(48000, chain.Meter.WaveFormat.SampleRate);
        Assert.Equal(2, chain.Meter.WaveFormat.Channels);
        Assert.NotNull(chain.ParametricEq);
        Assert.NotNull(chain.Limiter);
    }

    [Fact]
    public void Build_AppliesVolumeGainThroughTheMasterStage()
    {
        var equalizer = new EqualizerSampleProvider(new ConstantSource(0.5f));
        ChainParts chain = PlaybackChain.Build(equalizer, Options(0.5f));
        float[] buffer = new float[9600];

        chain.Meter.Read(buffer);

        Assert.Equal(0.25f, buffer[^1], 2);
    }
}
