using System;
using NAudio.Wave;
using Xunit;

namespace Lumisense.Tests;

public sealed class SmoothFadeSampleProviderTests
{
    private sealed class Constant(float value) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 1);

        public int Read(Span<float> buffer)
        {
            buffer.Fill(value);
            return buffer.Length;
        }
    }

    [Fact]
    public void FadeIn_FromSilence_RisesWithoutOvershoot()
    {
        var fade = new SmoothFadeSampleProvider(new Constant(1f), initiallySilent: true);
        fade.BeginFadeIn(10);
        var buffer = new float[1024];

        fade.Read(buffer);

        Assert.InRange(buffer[0], 0f, 0.01f);
        for (int i = 1; i < 480; i++) Assert.InRange(buffer[i], buffer[i - 1] - 1e-6f, 1f);
        Assert.Equal(1f, buffer[^1], 6);
    }

    [Fact]
    public void FadeOutStartedMidFadeIn_NeverJumpsUpInGain()
    {
        var fade = new SmoothFadeSampleProvider(new Constant(1f), initiallySilent: true);
        fade.BeginFadeIn(70);
        var rising = new float[1000];
        fade.Read(rising);
        float gainAtSwitch = rising[^1];

        fade.BeginFadeOut(24);
        var falling = new float[2000];
        fade.Read(falling);

        Assert.InRange(gainAtSwitch, 0.1f, 0.9f);
        Assert.True(falling[0] <= gainAtSwitch + 1e-3f);
        for (int i = 1; i < falling.Length; i++) Assert.True(falling[i] <= falling[i - 1] + 1e-6f);
        Assert.Equal(0f, falling[^1]);
    }

    [Fact]
    public void FadeOut_RaisesCompletionOnce()
    {
        var fade = new SmoothFadeSampleProvider(new Constant(1f));
        int raised = 0;
        fade.FadeOutComplete += (_, _) => raised++;
        fade.BeginFadeOut(5);
        var buffer = new float[2000];

        fade.Read(buffer);
        fade.Read(buffer);

        Assert.Equal(1, raised);
    }
}
