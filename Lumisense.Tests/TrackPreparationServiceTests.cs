using System.IO;
using Lumisense;
using NAudio.Wave;
using Xunit;

namespace Lumisense.Tests;

public sealed class TrackPreparationServiceTests
{
    [Fact]
    public async Task PrepareAsync_CancellationRequestedBeforeStart_DoesNotOpenFile()
    {
        var service = new TrackPreparationService();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        cts.Cancel();

        TrackPreparationOptions options = CreateOptions();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.PrepareAsync("missing-file.wav", options, cts.Token));
    }

    [Fact]
    public async Task PrepareAsync_MissingFile_PropagatesReaderError()
    {
        var service = new TrackPreparationService();
        TrackPreparationOptions options = CreateOptions();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            service.PrepareAsync(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav"),
                options,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PrepareAsync_ValidWave_CreatesConfiguredPipeline()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"lumisense-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(filePath, new WaveFormat(44100, 16, 1)))
            {
                writer.Write(new byte[44100 * 2], 0, 44100 * 2);
            }

            var service = new TrackPreparationService();
            TrackPreparationOptions options = CreateOptions(
                volumeSliderValue: 0.75,
                equalizerEnabled: true,
                playbackSpeed: 1.25,
                playbackPitch: 3.0);

            using PreparedTrack prepared = await service.PrepareAsync(
                filePath,
                options,
                TestContext.Current.CancellationToken);

            Assert.Equal(filePath, prepared.AudioFile.FileName);
            Assert.InRange(prepared.AudioFile.TotalTime.TotalSeconds, 0.99, 1.01);
            Assert.Equal(1.0, prepared.ReplayGainFactor);
            Assert.True(prepared.Equalizer.Enabled);
            Assert.Equal(1.25, prepared.TempoProvider.Tempo);
            Assert.InRange(prepared.TempoProvider.PitchSemiTones, 2.999999, 3.000001);
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(375, 375)]
    [InlineData(1000, 0)]
    [InlineData(1500, 0)]
    public async Task PrepareAsync_RestoresPositionBeforeReturningReader(int? savedMs, int expectedMs)
    {
        string path = Path.Combine(Path.GetTempPath(), $"lumisense-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(path, new WaveFormat(48000, 16, 1)))
                writer.Write(new byte[96000], 0, 96000);

            var options = CreateOptions() with
            {
                StartPosition = savedMs is int ms ? TimeSpan.FromMilliseconds(ms) : null
            };
            using var track = await new TrackPreparationService().PrepareAsync(path, options, TestContext.Current.CancellationToken);

            Assert.Equal(TimeSpan.FromMilliseconds(expectedMs), track.StartPosition);
            Assert.Equal(track.StartPosition, track.AudioFile.CurrentTime);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task PreparedTrack_Dispose_CanBeCalledRepeatedly()
    {
        string filePath = Path.Combine(Path.GetTempPath(), $"lumisense-{Guid.NewGuid():N}.wav");
        try
        {
            using (var writer = new WaveFileWriter(filePath, new WaveFormat(44100, 16, 1)))
            {
                writer.Write(new byte[44100 * 2], 0, 44100 * 2);
            }

            var service = new TrackPreparationService();
            PreparedTrack prepared = await service.PrepareAsync(
                filePath,
                CreateOptions(),
                TestContext.Current.CancellationToken);

            prepared.Dispose();
            prepared.Dispose();
        }
        finally
        {
            File.Delete(filePath);
        }
    }

    private static TrackPreparationOptions CreateOptions(
        double volumeSliderValue = 0.5,
        bool equalizerEnabled = false,
        double playbackSpeed = 1.0,
        double playbackPitch = 0.0) =>
        new(
            volumeSliderValue,
            UseLogarithmicVolume: true,
            ReplayGainEnabled: false,
            EqualizerEnabled: equalizerEnabled,
            EqualizerGains: new double[EqualizerSampleProvider.BandFrequencies.Length],
            PlaybackSpeed: playbackSpeed,
            PlaybackPitch: playbackPitch,
            TraceEnabled: false);

    [Fact]
    public void ComputeAudioFileVolume_LinearCurveUsesAudioTaper()
    {
        Assert.Equal(0.25f, TrackPreparationService.ComputeAudioFileVolume(0.5, false, 1.0), 5);
        Assert.Equal(1f, TrackPreparationService.ComputeAudioFileVolume(2.0, false, 1.0), 5);
        Assert.Equal(0f, TrackPreparationService.ComputeAudioFileVolume(-1.0, false, 1.0), 5);
    }

    [Fact]
    public void ComputeAudioFileVolume_LogarithmicCurveSpansSilenceToFullScale()
    {
        Assert.Equal(0f, TrackPreparationService.ComputeAudioFileVolume(0.0, true, 1.0), 5);
        Assert.Equal(1f, TrackPreparationService.ComputeAudioFileVolume(1.0, true, 1.0), 5);
        Assert.InRange(TrackPreparationService.ComputeAudioFileVolume(0.5, true, 1.0), 0.05f, 0.15f);
    }

    [Fact]
    public void ComputeAudioFileVolume_AppliesReplayGainFactor()
    {
        Assert.Equal(0.5f, TrackPreparationService.ComputeAudioFileVolume(1.0, false, 0.5), 5);
    }
}
