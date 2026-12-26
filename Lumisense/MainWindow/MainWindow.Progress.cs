using System.ComponentModel;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using WpfSlider = System.Windows.Controls.Slider;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Lumisense;

// Перемотка и прогресс воспроизведения: seek, перетаскивание по полосе, таймер прогресса. Вынесено из
// MainWindow.xaml.cs только ради навигации, логика не менялась.
public partial class MainWindow
{
    // Перемотка во время игры выполняется потоком вывода чуть позже: до этого CurrentTime показывает старую позицию. Пока она не
    // применилась, позицией считается цель перемотки, иначе остров и другие окна успели бы получить снимок со старым временем
    // (строка текста откатывалась бы назад), а быстрая серия хоткеев отсчитывала бы шаги от старого времени.
    private TimeSpan? _pendingSeekTarget;
    private long _pendingSeekSince;
    private const long PendingSeekWindowMs = 600;

    private TimeSpan CurrentPlaybackPosition()
    {
        if (_audioFile is null) return TimeSpan.Zero;

        TimeSpan actual = _audioFile.CurrentTime;
        if (_pendingSeekTarget is { } target)
        {
            if (Environment.TickCount64 - _pendingSeekSince < PendingSeekWindowMs && Math.Abs((actual - target).TotalSeconds) > 1.0)
                return target;

            _pendingSeekTarget = null;
        }

        return actual;
    }

    private void SeekCurrentAudioFile(TimeSpan position)
    {
        if (_audioFile is null)
            return;

        var audioFile = _audioFile;
        var tempoProvider = _tempoProvider;
        var masterVolume = _masterVolume;
        var mixer = _gapless;
        void ApplySeek()
        {
            audioFile.CurrentTime = position;
            tempoProvider?.Clear();
            mixer?.ResetRemainingFrames();
        }

        // Перемотка идёт через audio thread с короткими затуханием и нарастанием, чтобы не было щелчка.
        // Если Read не вызывается (вывод остановлен), перемотка выполняется здесь.
        if (_isPlaying && masterVolume is not null)
        {
            _pendingSeekTarget = position;
            _pendingSeekSince = Environment.TickCount64;
            masterVolume.RequestSeek(ApplySeek);
            _ = Task.Delay(300).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
            {
                if (ReferenceEquals(_masterVolume, masterVolume))
                    masterVolume.TakePendingSeek()?.Invoke();
            }), TaskScheduler.Default);
            return;
        }

        _pendingSeekTarget = null;
        ApplySeek();

        // На паузе таймер прогресса остановлен: сообщаем новую позицию подписчикам (мини-плеер, остров, Now Playing) сразу.
        if (!_isPlaying)
            RaiseProgressChanged(position.TotalSeconds, _audioFile.TotalTime.TotalSeconds);
    }

    public void ExternalSeekRatio(double ratio)
    {
        if (_audioFile == null) return;

        var newTime = TimeSpan.FromSeconds(_audioFile.TotalTime.TotalSeconds * Math.Clamp(ratio, 0.0, 1.0));
        SeekCurrentAudioFile(newTime);
        ProgressSlider.Value = newTime.TotalSeconds;
        CurrentTimeText.Text = PlaybackTimeFormat.Format(newTime);
    }

    private void ProgressOverlay_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var overlay = (FrameworkElement)sender;
        overlay.CaptureMouse();
        _isDraggingProgressOverlay = true;
        _isUserInteractingWithProgress = true;
        ProgressSlider.Focus();
        UpdateSliderValueFromMouse(ProgressSlider, e.GetPosition(overlay).X, overlay.ActualWidth);
    }

    private void ProgressOverlay_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var overlay = (FrameworkElement)sender;
        double x = e.GetPosition(overlay).X;
        UpdateProgressHover(overlay, x);

        if (!_isDraggingProgressOverlay) return;
        UpdateSliderValueFromMouse(ProgressSlider, x, overlay.ActualWidth);
    }

    private void ProgressOverlay_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e) => HideProgressHover();

    private System.Windows.Controls.ToolTip? _progressHoverTip;

    // Как в SoundCloud: над Waveform курсор показывает время в этой точке и подсвечивает участок до неё. Обычная полоса и
    // Material остаются как были.
    private void UpdateProgressHover(FrameworkElement overlay, double x)
    {
        ProgressBarAppearance appearance = ProgressAppearanceApplier.For(_settings, ProgressSurface.Main);
        if (_audioFile == null || ProgressWaveform.Visibility != Visibility.Visible || overlay.ActualWidth <= 0
            || (!appearance.HoverTime && !appearance.HoverHighlight))
        {
            HideProgressHover();
            return;
        }

        double ratio = Math.Clamp(x / overlay.ActualWidth, 0.0, 1.0);
        var time = TimeSpan.FromSeconds(_audioFile.TotalTime.TotalSeconds * ratio);
        ProgressWaveform.HoverRatio = appearance.HoverHighlight ? ratio : null;

        if (!appearance.HoverTime)
        {
            if (_progressHoverTip != null) _progressHoverTip.IsOpen = false;
            return;
        }

        _progressHoverTip ??= new System.Windows.Controls.ToolTip
        {
            Placement = PlacementMode.Relative,
            IsHitTestVisible = false,
            Focusable = false
        };
        _progressHoverTip.PlacementTarget = overlay;
        _progressHoverTip.Content = PlaybackTimeFormat.Format(time);
        _progressHoverTip.HorizontalOffset = x + 12;
        _progressHoverTip.VerticalOffset = -34;
        _progressHoverTip.IsOpen = true;
    }

    private void HideProgressHover()
    {
        ProgressWaveform.HoverRatio = null;
        if (_progressHoverTip != null) _progressHoverTip.IsOpen = false;
    }

    private void ProgressOverlay_MouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var overlay = (FrameworkElement)sender;
        overlay.ReleaseMouseCapture();
        _isDraggingProgressOverlay = false;
        _isUserInteractingWithProgress = false;
    }

    // Общий шаг 5 секунд с клампингом по границам трека и обновлением UI для колеса над прогресс-баром и хоткеев
    // (_integrations.HotKeys.SeekForwardPressed/SeekBackwardPressed).
    void IIntegrationHost.SeekBy(double seconds) => SeekBy(seconds);

    private void SeekBy(double seconds)
    {
        if (_audioFile == null) return;

        var newTime = CurrentPlaybackPosition() + TimeSpan.FromSeconds(seconds);
        if (newTime < TimeSpan.Zero) newTime = TimeSpan.Zero;
        if (newTime > _audioFile.TotalTime) newTime = _audioFile.TotalTime;

        SeekCurrentAudioFile(newTime);
        ProgressSlider.Value = newTime.TotalSeconds;
        CurrentTimeText.Text = PlaybackTimeFormat.Format(newTime);
        RaiseProgressChanged(newTime.TotalSeconds, _audioFile.TotalTime.TotalSeconds);
    }

    // Колесо над прогресс-баром перематывает с тем же шагом, что хоткеи; e.Delta > 0 (вверх) — вперёд, как в VolumeRow_MouseWheel.
    private void ProgressOverlay_MouseWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (_audioFile == null) return;

        SeekBy(Math.Sign(e.Delta) * PlaybackSteps.SeekSeconds);
        e.Handled = true;
    }

    // Флагом _isSyncingProgressFromPlayback метод управляет сам: иначе ProgressSlider_ValueChanged принял бы присваивание
    // за перемотку пользователем и дёргал бы _audioFile.CurrentTime.
    private void SetProgressSliderValue(double seconds)
    {
        _isSyncingProgressFromPlayback = true;
        ProgressSlider.Value = seconds;
        _isSyncingProgressFromPlayback = false;
    }

    private void StopProgressTimerAndAnimation()
    {
        _progressTimer.Stop();
        FlushPlaybackClock();
        _isSyncingProgressFromPlayback = false;
    }

    private void FlushPlaybackClock()
    {
        if (!_playbackClock.IsRunning) return;
        _playbackClock.Stop();
        _settings.TotalListenSeconds += _playbackClock.Elapsed.TotalSeconds;
        _settings.AddListenSeconds(_playbackClock.Elapsed.TotalSeconds, DateTime.Now);
        _playbackClock.Reset();
    }

    private void ProgressTimer_Tick(object? sender, EventArgs e)
    {
        // Пока ползунок зажат — значение не трогаем: неточность перемотки в mp3/aac иначе "дёргала" бы ползунок.
        if (_audioFile == null || _isUserInteractingWithProgress) return;

        // SetProgressSliderValue вызывает ProgressSlider_ValueChanged, который уже обновляет
        // синхронный текст для этой позиции — повторный вызов здесь дублировал эту работу.
        // Пока главное окно скрыто (трей, мини-режим) или свёрнуто, слайдер, waveform и текст никто не видит:
        // пропускаем их, а при показе окна SyncProgressUiAfterWindowShown подтягивает актуальную позицию.
        double shownSeconds = CurrentPlaybackPosition().TotalSeconds;
        if (IsMainWindowShownOnScreen)
            SetProgressSliderValue(shownSeconds);

        RaiseProgressChanged(shownSeconds, _audioFile.TotalTime.TotalSeconds);

        // UI-таймер продолжает синхронизировать позицию и в паузе, но статистика и отметка
        // прослушивания относятся только к фактическому воспроизведению.
        if (!_isPlaying)
            return;

        _settings.StatsStartedAt ??= DateTime.Now.ToString("O");

        // Накапливаем только естественный прирост позиции между тиками. Скачок назад или
        // вперёд больше одного интервала — это перемотка, а не прозвучавший звук.
        double position = _audioFile.CurrentTime.TotalSeconds;
        if (_lastTickPositionSeconds >= 0)
        {
            double delta = position - _lastTickPositionSeconds;
            if (delta > 0 && delta <= MaxNaturalTickAdvanceSeconds)
                _actuallyPlayedSeconds += delta;
        }
        _lastTickPositionSeconds = position;
        // К моменту автоматического перехода нужен свежий снимок даже при выключенном Gapless.
        if (_audioFile.TotalTime.TotalSeconds - position <= GaplessArmWindowSeconds) GetAvailableActiveTracks();
        UpdateGaplessState();

        // Засчитывается, только когда реально прозвучала половина трека. Раньше проверялась
        // сама позиция, поэтому перетаскивание ползунка в конец сразу давало +1 к статистике.
        if (!_halfPlayCounted && _audioFile.TotalTime.TotalSeconds > 0
            && _actuallyPlayedSeconds >= _audioFile.TotalTime.TotalSeconds / 2.0)
        {
            _halfPlayCounted = true;
            if (_currentTrackPath != null)
                PlayCountManager.Increment(_currentTrackPath);
        }

        // Привязка к времени, а не к числу тиков: иначе при смене частоты таймера автосохранение «поплыло» бы.
        if (!_autoSaveStopwatch.IsRunning)
            _autoSaveStopwatch.Start();
        else if (_autoSaveStopwatch.Elapsed >= AutoSaveInterval)
        {
            _autoSaveStopwatch.Restart();
            // Только позиция: полная запись settings.json с плейлистами раз в 30 с давала около 100 МиБ записи в час.
            // Остальное состояние сохраняют смена трека, пауза и выход.
            if (_playlistRestoreCompleted)
            {
                double savedPosition = _audioFile.CurrentTime.TotalSeconds;
                string? trackPath = GetCurrentTrackPath();
                BackgroundTask.FireAndForget(SettingsManager.SavePlaybackPositionAsync(_settings, trackPath, savedPosition),
                    "SavePlaybackPosition");
            }
        }
    }

    private bool IsMainWindowShownOnScreen => IsVisible && WindowState != WindowState.Minimized;

    // Слайдер, waveform и текст не обновлялись, пока окно было скрыто: подтягиваем их к текущей позиции при показе.
    private void SyncProgressUiAfterWindowShown()
    {
        if (_audioFile == null || _isUserInteractingWithProgress || !IsMainWindowShownOnScreen) return;
        SetProgressSliderValue(_audioFile.CurrentTime.TotalSeconds);
    }

    private void ProgressSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        CurrentTimeText.Text = PlaybackTimeFormat.Format(TimeSpan.FromSeconds(e.NewValue));

        // Общая точка любого изменения позиции (перемотка, таймер, SeekBy): проще синхронизировать waveform здесь, чем дублировать.
        double progressRatio = ProgressSlider.Maximum > 0 ? e.NewValue / ProgressSlider.Maximum : 0;
        ProgressWaveform.Progress = progressRatio;
        ProgressMaterial.Progress = progressRatio;
        UpdateMainWindowSyncedLyrics(TimeSpan.FromSeconds(e.NewValue));

        // Пропускаем seek, если это сам таймер обновил слайдер под текущую позицию воспроизведения —
        // иначе будет лишняя перемотка 4 раза в секунду даже когда никто не трогает ползунок
        if (_isSyncingProgressFromPlayback) return;

        // Во всех остальных случаях — клик в любую точку трека, перетаскивание ползунка
        // или стрелки клавиатуры — сразу перематываем воспроизведение, точно как громкость
        if (_audioFile != null)
            SeekCurrentAudioFile(TimeSpan.FromSeconds(e.NewValue));
    }
}
