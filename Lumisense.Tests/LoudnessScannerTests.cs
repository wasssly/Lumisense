using System;
using System.IO;
using System.Threading;
using Lumisense;
using NAudio.Wave;
using Xunit;

namespace Lumisense.Tests;

public sealed class LoudnessScannerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lumisense-scan-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string WriteWav(string name, double amplitude)
    {
        string path = Path.Combine(_dir, name);
        using var writer = new WaveFileWriter(path, WaveFormat.CreateIeeeFloatWaveFormat(48000, 1));
        var samples = new float[48000 * 4];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (float)(amplitude * Math.Sin(2 * Math.PI * 997 * i / 48000));
        writer.WriteSamples(samples, 0, samples.Length);
        return path;
    }

    [Fact]
    public void Measure_FullScaleSine_IsAboutMinus3Lufs()
    {
        double? lufs = LoudnessScanner.Measure(WriteWav("loud.wav", 1.0), TestContext.Current.CancellationToken);

        Assert.NotNull(lufs);
        Assert.InRange(lufs!.Value, -3.3, -2.7);
    }

    [Fact]
    public void Measure_Silence_ReturnsNull()
    {
        Assert.Null(LoudnessScanner.Measure(WriteWav("silence.wav", 0), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Measure_RestoresThreadPriority()
    {
        var before = Thread.CurrentThread.Priority;

        LoudnessScanner.Measure(WriteWav("p.wav", 0.5), TestContext.Current.CancellationToken);

        Assert.Equal(before, Thread.CurrentThread.Priority);
    }

    [Fact]
    public void Measure_Cancelled_Throws()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => LoudnessScanner.Measure(WriteWav("c.wav", 0.5), cts.Token));
    }
}
