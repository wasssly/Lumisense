using System.Windows.Controls;

namespace Lumisense;

// Значения по умолчанию ползунков настроек. Ключ — x:Name ползунка; значение берётся из AppSettings и ProgressBarAppearance,
// чтобы не дублироваться в разметке. SliderDefaultTests сверяет имена и диапазоны с XAML.
internal static class SettingsSliderDefaults
{
    internal static Dictionary<string, Func<Slider, double>> Build()
    {
        var s = new AppSettings();
        var p = new ProgressBarAppearance();

        return new Dictionary<string, Func<Slider, double>>(StringComparer.Ordinal)
        {
            ["InterfaceScaleSlider"] = _ => s.InterfaceScale * 100,
            ["IslandScaleSlider"] = _ => s.IslandScalePercent,
            ["IslandWidthSlider"] = _ => s.IslandWidthPercent,
            ["IslandTopGapSlider"] = _ => s.IslandTopGap,
            ["IslandCollapseSlider"] = _ => s.IslandCollapseSeconds,
            ["IslandHideSlider"] = _ => s.IslandHideSeconds,
            ["IslandCornerRadiusSlider"] = _ => s.IslandCornerRadiusPercent,
            ["IslandCoverGlowSlider"] = _ => s.IslandCoverGlowPercent,
            ["SyncedLyricsFontSizeSlider"] = _ => s.SyncedLyricsFontSize,
            ["NowPlayingLyricsFontSizeSlider"] = _ => s.NowPlayingLyricsFontSize,
            ["SyncedLyricsGlowStrengthSlider"] = _ => s.SyncedLyricsGlowStrength,
            ["SyncedLyricsFadeStrengthSlider"] = _ => s.SyncedLyricsFadeStrength,
            ["SyncedLyricsScalePercentSlider"] = _ => s.SyncedLyricsScalePercent,
            // 0 в настройках значит «показывать все строки»: на ползунке это правый край.
            ["SyncedLyricsVisibleLinesSlider"] = slider => LyricsHighlightStyle.NormalizeVisibleLines(s.SyncedLyricsVisibleLines) == 0
                ? slider.Maximum : LyricsHighlightStyle.NormalizeVisibleLines(s.SyncedLyricsVisibleLines),
            ["SyncedLyricsBlurStrengthSlider"] = _ => s.SyncedLyricsBlurStrength,
            ["MiniOpacitySlider"] = _ => s.MiniPlayerOpacity,
            ["MiniArtworkProgressThicknessSlider"] = _ => s.MiniPlayerArtworkProgressThickness,
            ["ToastWidthSlider"] = _ => s.TrackChangeToastWidth,
            ["ToastOpacitySlider"] = _ => Math.Round(s.TrackChangeToastOpacity * 100),
            ["ToastColorStrengthSlider"] = _ => Math.Round(s.TrackChangeToastColorStrength * 100),
            ["ReplayGainPreampSlider"] = _ => s.ReplayGainPreampDb,
            ["PlaybackBalanceSlider"] = _ => s.PlaybackBalance,
            ["StereoWidthSlider"] = _ => s.StereoWidthPercent,
            ["CrossfeedSlider"] = _ => s.CrossfeedPercent,
            ["LoudnessCompensationSlider"] = _ => s.LoudnessCompensationPercent,
            ["CrossfadeSlider"] = _ => s.CrossfadeSeconds,
            ["ProgressThicknessSlider"] = _ => Math.Round(p.TrackThickness * 100),
            ["ProgressThumbSlider"] = _ => Math.Round(p.ThumbSize * 100),
            ["ProgressWaveAmplitudeSlider"] = _ => Math.Round(p.WaveAmplitude * 100),
            ["ProgressWaveLengthSlider"] = _ => Math.Round(p.WaveLength * 100),
            ["ProgressWaveSpeedSlider"] = _ => Math.Round(p.WaveSpeed * 100),
            ["ProgressWaveformGapSlider"] = _ => Math.Round(p.WaveformGap * 100),
            ["ProgressWaveformOpacitySlider"] = _ => Math.Round(p.WaveformUnplayedOpacity * 100),
        };
    }
}
