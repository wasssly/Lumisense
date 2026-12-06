using System;
using Xunit;

namespace Lumisense.Tests;

public sealed class BandMeterTests
{
    private static float[] Spectrum(int band, float power)
    {
        var spectrum = new float[SpectrumAnalyzer.Bands];
        spectrum[band] = power;
        return spectrum;
    }

    [Fact]
    public void NoSound_KeepsEveryBarAtZero()
    {
        var meter = new BandMeter(8);
        var spectrum = new float[SpectrumAnalyzer.Bands];

        for (int i = 0; i < 20; i++) meter.Measure(spectrum, 0.016);

        Assert.All(meter.Heights, height => Assert.Equal(0.0, height));
    }

    [Fact]
    public void SuddenSound_RaisesItsBarToTheTop()
    {
        var meter = new BandMeter(SpectrumAnalyzer.Bands);

        meter.Measure(Spectrum(5, 0.1f), 0.016);

        Assert.Equal(1.0, meter.Heights[5], 6);
        Assert.Equal(0.0, meter.Heights[6]);
    }

    [Fact]
    public void SteadySound_SettlesAtTheRestingHeight()
    {
        var meter = new BandMeter(SpectrumAnalyzer.Bands);
        float[] spectrum = Spectrum(5, 0.01f);

        for (int i = 0; i < 1200; i++) meter.Measure(spectrum, 0.016);

        Assert.InRange(meter.Heights[5], 0.45, 0.55);
    }

    [Fact]
    public void LouderMoment_RisesAboveTheRestingHeight()
    {
        var meter = new BandMeter(SpectrumAnalyzer.Bands);
        for (int i = 0; i < 1200; i++) meter.Measure(Spectrum(5, 0.01f), 0.016);

        meter.Measure(Spectrum(5, 0.1f), 0.016);

        Assert.True(meter.Heights[5] > 0.9);
    }

    [Fact]
    public void Heights_StayInsideZeroToOne()
    {
        var meter = new BandMeter(6);
        var random = new Random(7);
        var spectrum = new float[SpectrumAnalyzer.Bands];

        for (int frame = 0; frame < 200; frame++)
        {
            for (int i = 0; i < spectrum.Length; i++) spectrum[i] = (float)Math.Pow(random.NextDouble(), 6);
            meter.Measure(spectrum, 0.016);
            Assert.All(meter.Heights, height => Assert.InRange(height, 0.0, 1.0));
        }
    }
}
