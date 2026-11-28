using static Lumisense.BackgroundTask;

namespace Lumisense;

// Фоновое измерение громкости треков без ReplayGain-тегов; результат кэшируется и применяется как ReplayGain.
public partial class MainWindow
{
    private CancellationTokenSource? _loudnessScanCts;

    private void StartLoudnessScanIfNeeded(string path)
    {
        Interlocked.Exchange(ref _loudnessScanCts, null)?.Cancel();
        if (!_settings.ReplayGainEnabled || !_settings.LoudnessScanEnabled) return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _loudnessScanCts = cts;
        FireAndForget(ScanLoudnessAsync(path, cts), nameof(ScanLoudnessAsync));
    }

    private async Task ScanLoudnessAsync(string path, CancellationTokenSource cts)
    {
        try
        {
            if (!await Task.Run(() => LoudnessScanner.IsNeeded(path), cts.Token)) return;

            double? lufs = await Task.Run(() => LoudnessScanner.Measure(path, cts.Token), cts.Token);
            if (lufs is null) return;

            LoudnessCache.Store(path, lufs.Value);
            if (!_isExiting && PathEquals(path, _currentTrackPath))
                RefreshReplayGain();
        }
        catch (OperationCanceledException)
        {
            // Трек сменился или плеер закрывается.
        }
        catch (Exception ex)
        {
            Logger.Warn($"Не удалось измерить громкость файла {path}: {ex.Message}");
        }
        finally
        {
            Interlocked.CompareExchange(ref _loudnessScanCts, null, cts);
            cts.Dispose();
        }
    }
}
