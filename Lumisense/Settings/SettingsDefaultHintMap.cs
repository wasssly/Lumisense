namespace Lumisense;

// Подпись «По умолчанию» для настроек, у которых элемент напрямую показывает свойство AppSettings. Файл составлен по коду страниц.
internal static class SettingsDefaultHintMap
{
    public static void Attach(object page)
    {
        switch (page)
        {
            case AppearanceSettingsPage p:
                SettingsDefaultHint.Attach(p.ChangelogAutoTranslateCheckBox, nameof(AppSettings.ChangelogAutoTranslate));
                SettingsDefaultHint.Attach(p.CoverBaseFromCoverCheckBox, nameof(AppSettings.CoverBaseFromCover));
                SettingsDefaultHint.Attach(p.NavShowLabelsCheckBox, nameof(AppSettings.SettingsNavigationShowLabels));
                break;
            case CoverSettingsPage p:
                SettingsDefaultHint.Attach(p.BadgePartStateCheckBox, nameof(AppSettings.TrackStateBadgeShowState));
                SettingsDefaultHint.Attach(p.BadgePartExtensionCheckBox, nameof(AppSettings.TrackStateBadgeShowExtension));
                SettingsDefaultHint.Attach(p.BadgePartBitrateCheckBox, nameof(AppSettings.TrackStateBadgeShowBitrate));
                SettingsDefaultHint.Attach(p.BadgePartSampleRateCheckBox, nameof(AppSettings.TrackStateBadgeShowSampleRate));
                SettingsDefaultHint.Attach(p.BadgePartFileSizeCheckBox, nameof(AppSettings.TrackStateBadgeShowFileSize));
                SettingsDefaultHint.Attach(p.AlbumArtGesturesCheckBox, nameof(AppSettings.AlbumArtGesturesEnabled));
                break;
            case IntegrationsSettingsPage p:
                SettingsDefaultHint.Attach(p.DiscordRichPresenceEnabledCheckBox, nameof(AppSettings.DiscordRichPresenceEnabled));
                SettingsDefaultHint.Attach(p.DiscordRichPresenceShowTrackInfoCheckBox, nameof(AppSettings.DiscordRichPresenceShowTrackInfo));
                SettingsDefaultHint.Attach(p.DiscordRichPresenceShowTimelineCheckBox, nameof(AppSettings.DiscordRichPresenceShowTimeline));
                SettingsDefaultHint.Attach(p.DiscordRichPresenceShowWhenPausedCheckBox, nameof(AppSettings.DiscordRichPresenceShowWhenPaused));
                SettingsDefaultHint.Attach(p.DiscordRichPresenceShowCoverArtCheckBox, nameof(AppSettings.DiscordRichPresenceShowCoverArt));
                SettingsDefaultHint.Attach(p.DiscordRichPresenceShowButtonsCheckBox, nameof(AppSettings.DiscordRichPresenceShowButtons));
                break;
            case IslandSettingsPage p:
                SettingsDefaultHint.Attach(p.IslandTrackToastCheckBox, nameof(AppSettings.IslandTrackToast));
                SettingsDefaultHint.Attach(p.IslandAutoCollapseCheckBox, nameof(AppSettings.IslandAutoCollapse));
                SettingsDefaultHint.Attach(p.IslandEqualizerCheckBox, nameof(AppSettings.IslandShowEqualizer));
                SettingsDefaultHint.Attach(p.IslandCompactDeviceCheckBox, nameof(AppSettings.IslandCompactShowDevice));
                SettingsDefaultHint.Attach(p.IslandAccentRimCheckBox, nameof(AppSettings.IslandAccentRim));
                SettingsDefaultHint.Attach(p.IslandProgressRimCheckBox, nameof(AppSettings.IslandProgressRim));
                SettingsDefaultHint.Attach(p.IslandCoverPreviewCheckBox, nameof(AppSettings.IslandCoverPreview));
                SettingsDefaultHint.Attach(p.IslandExternalVolumeCheckBox, nameof(AppSettings.IslandExternalVolume));
                SettingsDefaultHint.Attach(p.IslandQuietInGamesCheckBox, nameof(AppSettings.IslandQuietInGames));
                SettingsDefaultHint.Attach(p.IslandSwipeInvertedCheckBox, nameof(AppSettings.IslandSwipeInverted));
                SettingsDefaultHint.Attach(p.IslandRoundCoverCheckBox, nameof(AppSettings.IslandRoundCover));
                SettingsDefaultHint.Attach(p.IslandNotchHoverOpenCheckBox, nameof(AppSettings.IslandNotchHoverOpen));
                SettingsDefaultHint.Attach(p.IslandAcceptDropsCheckBox, nameof(AppSettings.IslandAcceptDrops));
                SettingsDefaultHint.Attach(p.IslandLyricsShimmerCheckBox, nameof(AppSettings.IslandLyricsShimmer));
                SettingsDefaultHint.Attach(p.IslandWordRollCheckBox, nameof(AppSettings.IslandWordRoll));
                SettingsDefaultHint.Attach(p.IslandLyricsWordRollCheckBox, nameof(AppSettings.IslandLyricsWordRoll));
                SettingsDefaultHint.Attach(p.IslandCompactLyricsAutoCheckBox, nameof(AppSettings.IslandCompactLyricsAuto));
                SettingsDefaultHint.Attach(p.IslandWheelBrowseLyricsCheckBox, nameof(AppSettings.IslandWheelBrowseLyrics));
                SettingsDefaultHint.Attach(p.IslandWheelSeekCheckBox, nameof(AppSettings.IslandWheelSeek));
                SettingsDefaultHint.Attach(p.IslandReadAlongCheckBox, nameof(AppSettings.IslandReadAlong));
                SettingsDefaultHint.Attach(p.IslandHideSystemToastCheckBox, nameof(AppSettings.IslandHideSystemToast));
                SettingsDefaultHint.Attach(p.IslandEqualizerStyleCombo, nameof(AppSettings.IslandEqualizerStyle));
                SettingsDefaultHint.Attach(p.IslandEqualizerLevelCombo, nameof(AppSettings.IslandEqualizerLevel));
                SettingsDefaultHint.Attach(p.IslandLeftButtonCombo, nameof(AppSettings.IslandLeftButton));
                SettingsDefaultHint.Attach(p.IslandRightButtonCombo, nameof(AppSettings.IslandRightButton));
                SettingsDefaultHint.Attach(p.IslandCoverTransitionCombo, nameof(AppSettings.IslandCoverTransition));
                SettingsDefaultHint.Attach(p.IslandLyricsOpenCombo, nameof(AppSettings.IslandLyricsOpenAnimation));
                SettingsDefaultHint.Attach(p.IslandShapeCombo, nameof(AppSettings.IslandShape));
                SettingsDefaultHint.Attach(p.IslandBackdropCombo, nameof(AppSettings.IslandBackdrop));
                SettingsDefaultHint.Attach(p.IslandOpenCoverStyleCombo, nameof(AppSettings.IslandOpenCoverStyle));
                SettingsDefaultHint.Attach(p.IslandSeekStyleCombo, nameof(AppSettings.IslandSeekStyle));
                SettingsDefaultHint.Attach(p.IslandRingSideCombo, nameof(AppSettings.IslandRingSide));
                SettingsDefaultHint.Attach(p.IslandMoveKeyCombo, nameof(AppSettings.IslandMoveKey));
                SettingsDefaultHint.Attach(p.IslandScaleSlider, nameof(AppSettings.IslandScalePercent), value => $"{value:0.##}%");
                SettingsDefaultHint.Attach(p.IslandWidthSlider, nameof(AppSettings.IslandWidthPercent), value => $"{value:0.##}%");
                SettingsDefaultHint.Attach(p.IslandTopGapSlider, nameof(AppSettings.IslandTopGap), value => $"{value:0.##} px");
                SettingsDefaultHint.Attach(p.IslandHideSlider, nameof(AppSettings.IslandHideSeconds), value => $"{value:0.##} с");
                SettingsDefaultHint.Attach(p.IslandCollapseSlider, nameof(AppSettings.IslandCollapseSeconds), value => $"{value:0.##} с");
                SettingsDefaultHint.Attach(p.IslandCornerRadiusSlider, nameof(AppSettings.IslandCornerRadiusPercent), value => $"{value:0.##}%");
                SettingsDefaultHint.Attach(p.IslandCoverGlowSlider, nameof(AppSettings.IslandCoverGlowPercent), value => $"{value:0.##}%");
                break;
            case LibrarySettingsPage p:
                SettingsDefaultHint.Attach(p.AutoMetadataEnabledToggle, nameof(AppSettings.AutoMetadataEnabled));
                SettingsDefaultHint.Attach(p.AutoMetadataFingerprintToggle, nameof(AppSettings.AutoMetadataFingerprint));
                break;
            case LyricsSettingsPage p:
                SettingsDefaultHint.Attach(p.SyncedLyricsScaleCheckBox, nameof(AppSettings.SyncedLyricsScaleActiveLine));
                SettingsDefaultHint.Attach(p.SyncedLyricsFadeCheckBox, nameof(AppSettings.SyncedLyricsFadeDistantLines));
                SettingsDefaultHint.Attach(p.SyncedLyricsBlurCheckBox, nameof(AppSettings.SyncedLyricsBlurInactive));
                SettingsDefaultHint.Attach(p.UseExtraLyricsSourceCheckBox, nameof(AppSettings.UseExtraLyricsSource));
                SettingsDefaultHint.Attach(p.UseNetEaseLyricsCheckBox, nameof(AppSettings.UseNetEaseLyrics));
                SettingsDefaultHint.Attach(p.UseQqMusicLyricsCheckBox, nameof(AppSettings.UseQqMusicLyrics));
                SettingsDefaultHint.Attach(p.UseKugouLyricsCheckBox, nameof(AppSettings.UseKugouLyrics));
                SettingsDefaultHint.Attach(p.UsePaxsenixLyricsCheckBox, nameof(AppSettings.UsePaxsenixLyrics));
                SettingsDefaultHint.Attach(p.UseBetterLyricsCheckBox, nameof(AppSettings.UseBetterLyrics));
                SettingsDefaultHint.Attach(p.UseBinimumLyricsCheckBox, nameof(AppSettings.UseBinimumLyrics));
                SettingsDefaultHint.Attach(p.UseLyricsPlusLyricsCheckBox, nameof(AppSettings.UseLyricsPlusLyrics));
                SettingsDefaultHint.Attach(p.UseDeezerLyricsCheckBox, nameof(AppSettings.UseDeezerLyrics));
                SettingsDefaultHint.Attach(p.UseLrcMuxLyricsCheckBox, nameof(AppSettings.UseLrcMuxLyrics));
                SettingsDefaultHint.Attach(p.UseUnisonLyricsCheckBox, nameof(AppSettings.UseUnisonLyrics));
                SettingsDefaultHint.Attach(p.HideCoverInLyricsCheckBox, nameof(AppSettings.HideCoverInLyricsPanel));
                SettingsDefaultHint.Attach(p.SyncedLyricsFontSizeSlider, nameof(AppSettings.SyncedLyricsFontSize), value => $"{value:0.##} px");
                SettingsDefaultHint.Attach(p.NowPlayingLyricsFontSizeSlider, nameof(AppSettings.NowPlayingLyricsFontSize), value => $"{value:0.##} px");
                SettingsDefaultHint.Attach(p.SyncedLyricsGlowStrengthSlider, nameof(AppSettings.SyncedLyricsGlowStrength), value => $"{value:0.##}%");
                SettingsDefaultHint.Attach(p.SyncedLyricsBlurStrengthSlider, nameof(AppSettings.SyncedLyricsBlurStrength), value => $"{value:0.##} px");
                SettingsDefaultHint.Attach(p.SyncedLyricsFadeStrengthSlider, nameof(AppSettings.SyncedLyricsFadeStrength), value => $"{value:0.##}%");
                SettingsDefaultHint.Attach(p.SyncedLyricsScalePercentSlider, nameof(AppSettings.SyncedLyricsScalePercent));
                break;
            case MiniPlayerSettingsPage p:
                SettingsDefaultHint.Attach(p.MiniAlwaysOnTopCheckBox, nameof(AppSettings.MiniPlayerAlwaysOnTop));
                SettingsDefaultHint.Attach(p.GameOverlayCompatibilityCheckBox, nameof(AppSettings.GameOverlayCompatibilityMode));
                SettingsDefaultHint.Attach(p.GameOverlayAutoDetectCheckBox, nameof(AppSettings.GameOverlayCompatibilityAutoDetect));
                SettingsDefaultHint.Attach(p.MiniPinnedCheckBox, nameof(AppSettings.MiniPlayerPinned));
                SettingsDefaultHint.Attach(p.MiniSnapToEdgesCheckBox, nameof(AppSettings.MiniPlayerSnapToEdges));
                SettingsDefaultHint.Attach(p.MiniShowProgressCheckBox, nameof(AppSettings.MiniPlayerShowProgress));
                SettingsDefaultHint.Attach(p.MiniShowArtworkProgressCheckBox, nameof(AppSettings.MiniPlayerShowArtworkProgress));
                SettingsDefaultHint.Attach(p.MiniArtistMarqueeCheckBox, nameof(AppSettings.MiniPlayerArtistMarquee));
                SettingsDefaultHint.Attach(p.MiniOpacitySlider, nameof(AppSettings.MiniPlayerOpacity), value => $"{value:0.##}%");
                SettingsDefaultHint.Attach(p.MiniArtworkProgressThicknessSlider, nameof(AppSettings.MiniPlayerArtworkProgressThickness));
                break;
            case NotificationsSettingsPage p:
                SettingsDefaultHint.Attach(p.TrackChangeToastCheckBox, nameof(AppSettings.ShowTrackChangeToast));
                SettingsDefaultHint.Attach(p.ToastArtNextToTextCheckBox, nameof(AppSettings.TrackChangeToastArtNextToText));
                SettingsDefaultHint.Attach(p.ToastWidthSlider, nameof(AppSettings.TrackChangeToastWidth), value => $"{value:0.##} px");
                break;
            case PlaybackSettingsPage p:
                SettingsDefaultHint.Attach(p.RememberVolumeCheckBox, nameof(AppSettings.RememberVolume));
                SettingsDefaultHint.Attach(p.LogarithmicVolumeCheckBox, nameof(AppSettings.UseLogarithmicVolume));
                SettingsDefaultHint.Attach(p.RaisePlaybackPriorityCheckBox, nameof(AppSettings.RaisePlaybackPriority));
                SettingsDefaultHint.Attach(p.TrackLoadTraceCheckBox, nameof(AppSettings.TrackLoadTraceEnabled));
                SettingsDefaultHint.Attach(p.NeverAutoPlayLastTrackOnStartupCheckBox, nameof(AppSettings.NeverAutoPlayLastTrackOnStartup));
                SettingsDefaultHint.Attach(p.SaveQueueBetweenRestartsCheckBox, nameof(AppSettings.SaveQueueBetweenRestarts));
                SettingsDefaultHint.Attach(p.AutoRefreshPlaylistFoldersCheckBox, nameof(AppSettings.AutoRefreshPlaylistFolders));
                SettingsDefaultHint.Attach(p.ReplayGainCheckBox, nameof(AppSettings.ReplayGainEnabled));
                SettingsDefaultHint.Attach(p.ReplayGainAlbumCheckBox, nameof(AppSettings.ReplayGainAlbumMode));
                SettingsDefaultHint.Attach(p.LoudnessScanCheckBox, nameof(AppSettings.LoudnessScanEnabled));
                SettingsDefaultHint.Attach(p.LimiterCheckBox, nameof(AppSettings.LimiterEnabled));
                SettingsDefaultHint.Attach(p.PlaybackSpeedChangesPitchCheckBox, nameof(AppSettings.PlaybackSpeedChangesPitch));
                SettingsDefaultHint.Attach(p.GaplessCheckBox, nameof(AppSettings.GaplessEnabled));
                SettingsDefaultHint.Attach(p.CrossfadeSkipSameAlbumCheckBox, nameof(AppSettings.CrossfadeSkipSameAlbum));
                SettingsDefaultHint.Attach(p.ReplayGainPreampSlider, nameof(AppSettings.ReplayGainPreampDb), value => $"{value:0.##}{value:0.#} dB");
                SettingsDefaultHint.Attach(p.PlaybackBalanceSlider, nameof(AppSettings.PlaybackBalance));
                SettingsDefaultHint.Attach(p.StereoWidthSlider, nameof(AppSettings.StereoWidthPercent), value => $"{value:0.##}%");
                SettingsDefaultHint.Attach(p.CrossfeedSlider, nameof(AppSettings.CrossfeedPercent), value => value < 1 ? LocalizationService.Translate("Выкл.") : $"{value:0}%");
                SettingsDefaultHint.Attach(p.LoudnessCompensationSlider, nameof(AppSettings.LoudnessCompensationPercent), value => value < 1 ? LocalizationService.Translate("Выкл.") : $"{value:0}%");
                SettingsDefaultHint.Attach(p.CrossfadeSlider, nameof(AppSettings.CrossfadeSeconds), value => value < 1 ? LocalizationService.Translate("Выкл.") : $"{value:0}%");
                break;
            case UpdatesSettingsPage p:
                SettingsDefaultHint.Attach(p.IncludeBetaUpdatesToggle, nameof(AppSettings.IncludeBetaUpdates));
                break;
            case WindowSettingsPage p:
                SettingsDefaultHint.Attach(p.AlwaysOnTopCheckBox, nameof(AppSettings.AlwaysOnTop));
                SettingsDefaultHint.Attach(p.MinimizeToTrayCheckBox, nameof(AppSettings.MinimizeToTrayOnClose));
                SettingsDefaultHint.Attach(p.StartHiddenInTrayCheckBox, nameof(AppSettings.StartHiddenInTray));
                SettingsDefaultHint.Attach(p.ClassicShowSideButtonsCheckBox, nameof(AppSettings.ClassicShowSideButtons));
                SettingsDefaultHint.Attach(p.GlassControlsBackgroundCheckBox, nameof(AppSettings.GlassControlsBackground));
                SettingsDefaultHint.Attach(p.CenterTintedBackgroundCheckBox, nameof(AppSettings.CenterTintedBackground));
                SettingsDefaultHint.Attach(p.CenterControlsBackgroundCheckBox, nameof(AppSettings.CenterControlsBackground));
                SettingsDefaultHint.Attach(p.ControlButtonsBackgroundCheckBox, nameof(AppSettings.ControlButtonsBackground));
                SettingsDefaultHint.Attach(p.CompactCoverAlignmentCombo, nameof(AppSettings.CompactCoverAlignment));
                break;
        }
    }
}
