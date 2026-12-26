using System;
using System.Linq;
using Xunit;

namespace Lumisense.Tests;

public sealed class SpectrumAnalyzerTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(2)]
    public void StereoBands_AveragePowerWithoutPhaseCancellation(int mode)
    {
        float Left(int i) => (float)Math.Sin(2 * Math.PI * 1000 * i / Rate);
        float Right(int i) => mode == 2 ? (float)Math.Cos(2 * Math.PI * 4000 * i / Rate) : mode * Left(i);
        var left = Analyze(Left);
        var right = Analyze(Right);
        var stereo = new SpectrumAnalyzer(Rate);
        var samples = Enumerable.Range(0, 4096).SelectMany(i => new[] { Left(i), Right(i) }).ToArray();
        stereo.Push(samples, 2);
        var result = new float[SpectrumAnalyzer.Bands];
        stereo.Analyze(result);
        for (int i = 0; i < result.Length; i++)
            Assert.Equal((left[i] + right[i]) / 2, result[i], 5);
    }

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
