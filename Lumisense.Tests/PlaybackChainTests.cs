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
        new(null, false, false, 0, 100, 0, 0, gain);

    [Fact]
    public void Build_ChainsEveryStageAndKeepsFormat()
    {
        var equalizer = new EqualizerSampleProvider(new ConstantSource(0.25f));

        ChainParts chain = PlaybackChain.Build(equalizer, Options(1f));

        var output = PlaybackChain.BuildOutput(new GaplessSampleProvider(chain.Master), false, false);
        Assert.Equal(48000, output.Meter.WaveFormat.SampleRate);
        Assert.Equal(2, output.Meter.WaveFormat.Channels);
        Assert.NotNull(chain.ParametricEq);
        Assert.NotNull(output.Limiter);
    }

    [Fact]
    public void Build_AppliesVolumeGainThroughTheMasterStage()
    {
        var equalizer = new EqualizerSampleProvider(new ConstantSource(0.5f));
        ChainParts chain = PlaybackChain.Build(equalizer, Options(0.5f));
        float[] buffer = new float[9600];

        chain.Master.Read(buffer);

        Assert.Equal(0.25f, buffer[^1], 2);
    }
}
