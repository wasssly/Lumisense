using Lumisense;
using Xunit;

namespace Lumisense.Tests;

public sealed class SignalPathDescriberTests
{
    private static SignalPathState State(
        bool exclusive = true,
        string? outputFormat = "44.1 kHz · 2 ch · 32-bit",
        bool equalizer = false,
        bool volumeScaled = false,
        bool lossless = true,
        int sourceBits = 16,
        int outputBits = 32,
        int? decodedBits = null) =>
        new(44100, 2, ".flac", exclusive, outputFormat, false, false, equalizer, false, false, volumeScaled, true,
            SourceBitDepth: sourceBits, OutputChannels: 2, OutputBits: outputBits,
            Lossless: lossless, DecodedBitDepth: decodedBits ?? sourceBits);

    [Fact]
    public void ExclusiveWithoutProcessingAtFileRate_IsBitPerfect()
    {
        var description = SignalPathDescriber.Describe(State(), localized: false);

        Assert.True(description.IsBitPerfect);
        Assert.Contains("FLAC 44.1 kHz", description.Text);
        Assert.Contains("WASAPI Exclusive", description.Text);
    }

    [Fact]
    public void ProcessingSharedModeOrRateMismatch_IsNotBitPerfect()
    {
        Assert.False(SignalPathDescriber.Describe(State() with { Crossfade = true }, false).IsBitPerfect);
        Assert.False(SignalPathDescriber.Describe(State(equalizer: true), false).IsBitPerfect);
        Assert.False(SignalPathDescriber.Describe(State(volumeScaled: true), false).IsBitPerfect);
        Assert.False(SignalPathDescriber.Describe(State(exclusive: false), false).IsBitPerfect);
        Assert.False(SignalPathDescriber.Describe(State(outputFormat: "48 kHz · 2 ch · 32-bit"), false).IsBitPerfect);
    }

    [Fact]
    public void LossySourceOrNarrowDevice_IsNotBitPerfect()
    {
        Assert.False(SignalPathDescriber.IsBitPerfect(State(lossless: false)));
        Assert.False(SignalPathDescriber.IsBitPerfect(State(sourceBits: 0)));
        Assert.False(SignalPathDescriber.IsBitPerfect(State(sourceBits: 24, outputBits: 16)));
        Assert.False(SignalPathDescriber.IsBitPerfect(State(sourceBits: 24, outputBits: 24, decodedBits: 16)));
        Assert.True(SignalPathDescriber.IsBitPerfect(State(sourceBits: 24, outputBits: 24)));
    }

    [Fact]
    public void BitPerfectPath_DoesNotListTheBypassedLimiter()
    {
        Assert.DoesNotContain("Limiter", SignalPathDescriber.Describe(State(), false).Text);
        Assert.Contains("Limiter", SignalPathDescriber.Describe(State(equalizer: true), false).Text);
    }

    [Fact]
    public void ActiveStages_AreListedInOrder()
    {
        var text = SignalPathDescriber.Describe(State(equalizer: true, volumeScaled: true), false).Text;

        Assert.True(text.IndexOf("Equalizer") < text.IndexOf("Volume"));
        Assert.True(text.IndexOf("Volume") < text.IndexOf("WASAPI"));
    }
}
