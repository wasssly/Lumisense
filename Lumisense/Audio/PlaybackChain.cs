namespace Lumisense;

// Звенья цепочки после эквалайзера; у гэплесс-следующего трека они строятся заранее и подставляются в поля при переходе.
internal sealed record ChainParts(
    ChannelModeSampleProvider ChannelMode,
    ParametricEqSampleProvider ParametricEq,
    StereoImageSampleProvider StereoImage,
    LoudnessSampleProvider Loudness,
    MasterVolumeSampleProvider Master);

internal readonly record struct ChainOptions(
    ParametricEqProfile? AutoEqProfile,
    bool EqualizerEnabled,
    bool Mono,
    int Balance,
    int StereoWidthPercent,
    int CrossfeedPercent,
    int LoudnessPercent,
    float VolumeGain);

// Собирает звенья после эквалайзера в одном порядке для текущего и для заранее готовящегося следующего трека.
internal static class PlaybackChain
{
    public static ChainParts Build(EqualizerSampleProvider equalizer, in ChainOptions options)
    {
        var parametricEq = new ParametricEqSampleProvider(equalizer) { Profile = options.AutoEqProfile, Enabled = options.EqualizerEnabled };
        var channelMode = new ChannelModeSampleProvider(parametricEq) { MonoEnabled = options.Mono, Balance = options.Balance };
        var stereoImage = new StereoImageSampleProvider(channelMode) { WidthPercent = options.StereoWidthPercent, CrossfeedPercent = options.CrossfeedPercent };
        var loudness = new LoudnessSampleProvider(stereoImage) { StrengthPercent = options.LoudnessPercent, VolumeGain = options.VolumeGain };
        var master = new MasterVolumeSampleProvider(loudness, options.VolumeGain);
        return new ChainParts(channelMode, parametricEq, stereoImage, loudness, master);
    }

    // Два допустимых пика при наложении могут превысить единицу. Ограничиваем сумму после ресемплинга.
    public static (LimiterSampleProvider Limiter, AudioLevelSampleProvider Meter) BuildOutput(
        GaplessSampleProvider mixer, bool limiterEnabled, bool meterEnabled)
    {
        var limiter = new LimiterSampleProvider(mixer) { Enabled = limiterEnabled };
        return (limiter, new AudioLevelSampleProvider(limiter) { Enabled = meterEnabled });
    }
}
