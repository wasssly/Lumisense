using System.IO;
using Xunit;

namespace Lumisense.Tests;

public sealed class AudioDecoderRegressionTests
{
    [Fact]
    public void SurroundVorbis_SeeksByFrameAndPreservesAllSixChannels()
    {
        // FFmpeg sine=frequency=809:sample_rate=44100:duration=1.2 -ac 6 -c:a libvorbis.
        using var reader = TrackReaderFactory.Open(Fixture("surround.ogg"));
        Assert.IsType<VorbisTrackReader>(reader);
        Assert.Equal(6, reader.WaveFormat.Channels);
        Assert.Equal(44100, reader.WaveFormat.SampleRate);
        var buffer = new float[6 * 1024];
        foreach (int start in new[] { 22050, 0 })
        {
            reader.CurrentTime = TimeSpan.FromSeconds(start / 44100d);
            int total = 0;
            float peak = 0;
            int n;
            while ((n = reader.Read(buffer)) > 0)
            {
                Assert.Equal(0, n % 6);
                total += n;
                for (int i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(buffer[i]));
            }
            Assert.InRange(peak, 0.001f, 1f);
            Assert.Equal((52920 - start) * 6, total);
        }
    }

    // Файлы получены через FFmpeg из anoisesrc=seed=703:duration=1.2:sample_rate=48000:amplitude=0.25, -ac 2 -b:a 96k или -q:a 3 для VBR.
    private static string Fixture(string extension) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "audio." + extension);

    [Theory]
    [InlineData("mp3")]
    [InlineData("vbr.mp3")]
    [InlineData("opus")]
    [InlineData("ogg")]
    public void DecodeAndRewind_PreserveLengthAndSignal(string extension)
    {
        using var reader = TrackReaderFactory.Open(Fixture(extension));
        Assert.Equal(48000, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.Equal(TimeSpan.FromSeconds(1.2), reader.TotalTime);
        var buffer = new float[2048];
        var start = new float[1024];
        Assert.Equal(start.Length, reader.Read(start));
        Assert.Contains(start, x => Math.Abs(x) > 0.02);
        // Эталон FFmpeg (pcm_f32le) отличает правильный срез от равного по длине, но сдвинутого.
        if (extension == "mp3") Assert.InRange(Math.Abs(start[0] + 0.03929375f), 0, 0.0001f);
        if (extension == "vbr.mp3") Assert.InRange(Math.Abs(start[0] + 0.05544156f), 0, 0.0001f);
        int count = start.Length;
        int n;
        while ((n = reader.Read(buffer)) > 0)
        {
            count += n;
            Assert.True(buffer.AsSpan(0, n).IndexOfAnyExceptInRange(-1f, 1f) < 0);
        }
        Assert.Equal(115200, count);

        reader.CurrentTime = TimeSpan.FromSeconds(0.5);
        Assert.Equal(TimeSpan.FromSeconds(0.5), reader.CurrentTime);
        Assert.True(reader.Read(buffer) > 0);
        reader.CurrentTime = TimeSpan.Zero;
        Assert.Equal(start.Length, reader.Read(buffer.AsSpan(0, start.Length)));
        for (int i = 0; i < start.Length; i++)
            Assert.InRange(Math.Abs(start[i] - buffer[i]), 0, 0.0001f);
    }

    [Theory]
    [InlineData("ogg")]
    [InlineData("opus")]
    public void Decode_WarmedUpReaderLimitsManagedAllocations(string extension)
    {
        using var reader = TrackReaderFactory.Open(Fixture(extension));
        if (extension == "opus") Assert.IsType<OpusTrackReader>(reader);
        else Assert.IsType<VorbisTrackReader>(reader);
        var buffer = new float[2048];
        reader.Read(buffer);
        long before = GC.GetAllocatedBytesForCurrentThread();
        int n;
        int samples = 0;
        while ((n = reader.Read(buffer)) > 0) samples += n;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(samples > 96000);
        Assert.InRange(allocated, 0, 300000);
    }
}
