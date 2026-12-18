using System.Windows;
using System.Windows.Threading;

namespace Lumisense;

public partial class MainWindow
{
    private const double SleepFadeSeconds = 10;
    private const double SleepTrackEndFadeSeconds = 3;

    private DispatcherTimer? _sleepTimer;
    private DateTime? _sleepDeadline;
    private bool _sleepAfterTrack;
    private bool _sleepFadeStarted;

    private void SleepTimerMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.MenuItem { Tag: string tag }) return;

        if (tag == "track") StartSleepTimer(null, afterTrack: true);
        else if (tag == "off") CancelSleepTimer();
        else if (int.TryParse(tag, out int minutes)) StartSleepTimer(TimeSpan.FromMinutes(minutes), afterTrack: false);
    }

    private void StartSleepTimer(TimeSpan? duration, bool afterTrack)
    {
        CancelSleepTimer();
        _sleepAfterTrack = afterTrack;
        _sleepDeadline = duration.HasValue ? DateTime.UtcNow + duration.Value : null;
        _sleepTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _sleepTimer.Tick -= SleepTimer_Tick;
        _sleepTimer.Tick += SleepTimer_Tick;
        _sleepTimer.Start();
        UpdateSleepTimerToolTip();
    }

    private void CancelSleepTimer()
    {
        _sleepTimer?.Stop();
        _sleepDeadline = null;
        _sleepAfterTrack = false;
        // Затухание уже могло начаться: возвращаем громкость, если музыка ещё играет.
        if (_sleepFadeStarted && _isPlaying) _activeFade?.BeginFadeIn(400);
        _sleepFadeStarted = false;
        UpdateSleepTimerToolTip();
    }

    private void UpdateSleepTimerToolTip()
    {
        string stop = LocalizationService.Translate("Стоп");
        if (_sleepAfterTrack)
            StopButton.ToolTip = $"{stop} ({LocalizationService.Translate("таймер сна: после трека")})";
        else if (_sleepDeadline is { } deadline)
        {
            int minutes = (int)Math.Ceiling(Math.Max(0, (deadline - DateTime.UtcNow).TotalMinutes));
            StopButton.ToolTip = $"{stop} ({string.Format(LocalizationService.Translate("таймер сна: {0} мин"), minutes)})";
        }
        else
            StopButton.ToolTip = stop;
    }

    private void SleepTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isPlaying)
        {
            // На паузе таймер не нужен: отсчёт «после трека» и минуты на паузе были бы сюрпризом.
            if (_sleepAfterTrack || _sleepDeadline is null) return;
        }

        double remaining;
        double fadeSeconds;
        if (_sleepAfterTrack)
        {
            if (_audioFile is null) return;
            remaining = (_audioFile.TotalTime - _audioFile.CurrentTime).TotalSeconds;
            fadeSeconds = SleepTrackEndFadeSeconds;
        }
        else if (_sleepDeadline is { } deadline)
        {
            remaining = (deadline - DateTime.UtcNow).TotalSeconds;
            fadeSeconds = SleepFadeSeconds;
        }
        else return;

        if (remaining <= fadeSeconds && !_sleepFadeStarted && _isPlaying)
        {
            _sleepFadeStarted = true;
            _activeFade?.BeginFadeOut(Math.Max(remaining, 0.3) * 1000);
        }

        if (remaining > 0.3) return;

        _sleepTimer?.Stop();
        _sleepDeadline = null;
        _sleepAfterTrack = false;
        _sleepFadeStarted = false;
        UpdateSleepTimerToolTip();
        if (_isPlaying) BackgroundTask.FireAndForget(PausePlaybackAsync(), nameof(PausePlaybackAsync));
    }
}
