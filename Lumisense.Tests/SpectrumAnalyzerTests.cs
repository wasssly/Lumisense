using System;
using System.Linq;
using Xunit;

namespace Lumisense.Tests;

public sealed class SpectrumAnalyzerTests
{
    private const int Rate = 48000;

    private static float[] Analyze(Func<int, float> sample, int frames = 4096)
    {
        var analyzer = new SpectrumAnalyzer(Rate);
        var samples = new float[frames];
        for (int i = 0; i < frames; i++) samples[i] = sample(i);

        analyzer.Push(samples, 1);
        var bands = new float[SpectrumAnalyzer.Bands];
        analyzer.Analyze(bands);
        return bands;
    }

    [Fact]
    public void Silence_GivesEmptyBands()
    {
        float[] bands = Analyze(_ => 0f);

        Assert.All(bands, band => Assert.Equal(0f, band));
    }

    [Theory]
    [InlineData(250)]
    [InlineData(1000)]
    [InlineData(4000)]
    public void Tone_LightsTheBandNearItsFrequency(double hz)
    {
        float[] bands = Analyze(i => (float)(0.5 * Math.Sin(2 * Math.PI * hz * i / Rate)));

        int loudest = Array.IndexOf(bands, bands.Max());
        double ratio = Math.Pow(14000.0 / 45, 1.0 / SpectrumAnalyzer.Bands);
        double centerHz = 45 * Math.Pow(ratio, loudest + 0.5);

        Assert.InRange(Math.Abs(Math.Log2(centerHz / hz)), 0, 0.3);
    }

    [Fact]
    public void LouderTone_GivesMoreEnergy()
    {
        float[] quiet = Analyze(i => (float)(0.05 * Math.Sin(2 * Math.PI * 1000 * i / Rate)));
        float[] loud = Analyze(i => (float)(0.5 * Math.Sin(2 * Math.PI * 1000 * i / Rate)));

        Assert.True(loud.Max() > quiet.Max() * 50);
    }
}
