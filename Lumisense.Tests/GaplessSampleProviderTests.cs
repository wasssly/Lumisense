using Lumisense;
using System;
using System.Linq;
using NAudio.Wave;
using Xunit;

namespace Lumisense.Tests;

public sealed class GaplessSampleProviderTests
{
    [Theory]
    [InlineData("a", "B", false)]
    [InlineData("a", "c", true)]
    [InlineData("c", "b", true)]
    [InlineData("b", "B", false)]
    public void RejectedTransition_OnlyBlocksTheSamePair(string current, string next, bool expected)
    {
        Assert.Equal(expected, MainWindow.CanPrepareGapless(current, next, ("a", "b")));
    }

    [Fact]
    public void SwitchesToArmedSourceWithinTheSameRead()
    {
        var provider = new GaplessSampleProvider(new Source(Enumerable.Repeat(1f, 100).ToArray()));
        object? switched = null;
        int switchCount = 0;
        provider.Switched += token => { switched = token; switchCount++; };
        Assert.True(provider.Arm(new Source(Enumerable.Repeat(2f, 100).ToArray()), "next"));

        var buffer = new float[150];
        int read = provider.Read(buffer);

        Assert.Equal(150, read);
        Assert.Equal(1f, buffer[99]);
        Assert.Equal(2f, buffer[100]);
        Assert.Equal("next", switched);
        Assert.Equal(1, switchCount);
    }

    [Fact]
    public void WithoutArmedSource_ReturnsRemainderThenZero()
    {
        var provider = new GaplessSampleProvider(new Source(Enumerable.Repeat(1f, 100).ToArray()));

        var buffer = new float[150];
        Assert.Equal(100, provider.Read(buffer));
        Assert.Equal(0, provider.Read(buffer));
    }

    [Fact]
    public void ArmWithDifferentFormat_IsRejected()
    {
        var provider = new GaplessSampleProvider(new Source(new float[10], sampleRate: 48000));

        Assert.False(provider.Arm(new Source(new float[10], sampleRate: 44100), "next"));
        Assert.False(provider.Arm(new Source(new float[10], channels: 1), "next"));
    }

    [Fact]
    public void SecondArmIsRejectedUntilDisarmed()
    {
        var provider = new GaplessSampleProvider(new Source(new float[10]));

        Assert.True(provider.Arm(new Source(new float[10]), "first"));
        Assert.False(provider.Arm(new Source(new float[10]), "second"));
        Assert.Equal("first", provider.Disarm());
        Assert.True(provider.Arm(new Source(new float[10]), "second"));
    }

    [Fact]
    public void Disarm_PreventsSwitching()
    {
        var provider = new GaplessSampleProvider(new Source(Enumerable.Repeat(1f, 20).ToArray()));
        bool switched = false;
        provider.Switched += _ => switched = true;
        provider.Arm(new Source(Enumerable.Repeat(2f, 20).ToArray()), "next");
        Assert.NotNull(provider.Disarm());
        Assert.Null(provider.Disarm());

        var buffer = new float[40];
        Assert.Equal(20, provider.Read(buffer));
        Assert.False(switched);
    }

    [Fact]
    public void DisarmAfterSwitch_ReturnsNull()
    {
        var provider = new GaplessSampleProvider(new Source(new float[4]));
        provider.Arm(new Source(new float[4]), "next");

        provider.Read(new float[8]);

        Assert.Null(provider.Disarm());
    }

    [Fact]
    public void Crossfade_MixesAroundTheEndAndHandsOverToTheNextSource()
    {
        var first = new Source(Enumerable.Repeat(1f, 1000).ToArray(), channels: 1);
        var second = new Source(Enumerable.Repeat(2f, 1000).ToArray(), channels: 1);
        var provider = new GaplessSampleProvider(first, () => 1000 - first.Position);
        int switched = 0, finished = 0;
        provider.Switched += _ => switched++;
        provider.PreviousFinished += () => finished++;
        Assert.True(provider.Arm(second, "next", crossfadeFrames: 200, nextRemainingFrames: () => 1000 - second.Position));

        var output = new float[1800];
        int total = 0;
        while (total < output.Length)
        {
            int read = provider.Read(output.AsSpan(total, Math.Min(100, output.Length - total)));
            if (read == 0) break;
            total += read;
        }

        Assert.Equal(1800, total);
        Assert.All(output.Take(800), value => Assert.Equal(1f, value));
        Assert.InRange(output[800], 0.99f, 1.01f);
        Assert.InRange(output[999], 1.95f, 2.05f);
        Assert.All(output.Skip(1000), value => Assert.Equal(2f, value));
        Assert.Equal(1, switched);
        Assert.Equal(1, finished);
    }

    [Fact]
    public void Crossfade_WithoutRemainingFallsBackToPlainSwitchAtTheEnd()
    {
        var provider = new GaplessSampleProvider(new Source(Enumerable.Repeat(1f, 100).ToArray(), channels: 1));
        provider.Arm(new Source(Enumerable.Repeat(2f, 100).ToArray(), channels: 1), "next", crossfadeFrames: 50);

        var buffer = new float[150];
        provider.Read(buffer);

        Assert.Equal(1f, buffer[99]);
        Assert.Equal(2f, buffer[100]);
    }

    [Theory]
    [InlineData(240, true, 48000)]
    [InlineData(480, true, 48000)]
    [InlineData(960, true, 48000)]
    [InlineData(4800, true, 48000)]
    [InlineData(480, false, 48000)]
    [InlineData(480, true, 0)]
    public void OutputChain_PreservesDurationAndLimitsTheSum(int blockFrames, bool limit, int overlap)
    {
        static ISampleProvider Chain(Source input)
        {
            var tempo = new SoundTouchSampleProvider(input) { TailFadeEnabled = false };
            var eq = new EqualizerSampleProvider(tempo) { Enabled = false };
            return PlaybackChain.Build(eq, new ChainOptions(null, false, false, 0, 100, 0, 0, 1f)).Master;
        }

        var samples = Enumerable.Repeat(0.9f, 192000).ToArray();
        var first = new Source(samples);
        var second = new Source(samples);
        var mixer = new GaplessSampleProvider(Chain(first), () => 96000 - first.Position / 2);
        int finished = 0;
        mixer.PreviousFinished += () => finished++;
        Assert.True(mixer.Arm(Chain(second), "next", overlap, () => 96000 - second.Position / 2));
        var output = PlaybackChain.BuildOutput(mixer, limit, true).Meter;
        var buffer = new float[blockFrames * 2];
        int total = 0;
        float peak = 0;
        int read;
        while ((read = output.Read(buffer)) > 0)
        {
            total += read;
            for (int i = 0; i < read; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
        }

        Assert.Equal((192000 - overlap) * 2, total);
        Assert.Equal(overlap > 0 ? 1 : 0, finished);
        Assert.False(mixer.HasCrossfade);
        if (limit) Assert.InRange(peak, 0.89f, LimiterSampleProvider.Ceiling);
        else Assert.True(peak > 1.25f);
    }

    [Fact]
    public void EarlyEnd_ReleasesPreviousTrackEvenWhenOverlapCannotStart()
    {
        var mixer = new GaplessSampleProvider(new Source(new float[10]), () => 1000);
        Assert.True(mixer.Arm(new Source(new float[10]), "next", 50));
        var events = new List<string>();
        mixer.Switched += _ => events.Add("switch");
        mixer.PreviousFinished += () => events.Add("release");
        Assert.Equal(20, mixer.Read(new float[30]));
        Assert.Equal(new[] { "switch", "release" }, events);
    }

    [Fact]
    public void SeekAndTempoChange_RecalculateTransitionBoundary()
    {
        long left = 1000;
        double rate = 1;
        var mixer = new GaplessSampleProvider(new Source(new float[2000]), () => left, () => rate);
        Assert.True(mixer.Arm(new Source(new float[500]), "next", 50));
        bool switched = false;
        mixer.Switched += _ => switched = true;
        mixer.Read(new float[100]);
        left = 300;
        mixer.ResetRemainingFrames();
        mixer.Read(new float[200]);
        rate = 2;
        mixer.Read(new float[100]);
        Assert.False(switched);
        mixer.Read(new float[2]);
        Assert.True(switched);
    }

    private sealed class Source : ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public Source(float[] samples, int sampleRate = 48000, int channels = 2)
        {
            _samples = samples;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        }

        public WaveFormat WaveFormat { get; }

        public int Position => _position;

        public int Read(Span<float> buffer)
        {
            int count = Math.Min(buffer.Length, _samples.Length - _position);
            _samples.AsSpan(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }
    }
}
