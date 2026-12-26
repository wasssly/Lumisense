using static Lumisense.BackgroundTask;

namespace Lumisense;

public partial class MainWindow
{
    private CancellationTokenSource? _loudnessScanCts;

    private void StartTrackAnalysis(string path)
    {
        Interlocked.Exchange(ref _loudnessScanCts, null)?.Cancel();
        _waveformCts?.Cancel();

        bool waveform = _settings.ProgressBarStyle == "Waveform";
        Task<WaveformGenerator.CachedPeaks?>? combined = null;
        if (_settings.ReplayGainEnabled && _settings.LoudnessScanEnabled)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            _loudnessScanCts = cts;
            var analysis = ScanLoudnessAsync(path, waveform, cts);
            if (waveform) combined = analysis;
            else FireAndForget(analysis, nameof(ScanLoudnessAsync));
        }

        if (waveform)
            FireAndForget(EnsureWaveformForCurrentTrackAsync(combined), nameof(EnsureWaveformForCurrentTrackAsync));
    }

    private async Task<WaveformGenerator.CachedPeaks?> ScanLoudnessAsync(string path, bool needPeaks, CancellationTokenSource cts)
    {
        try
        {
            _waveformCache.TryGetValue(path, out var cached);
            var token = cts.Token;
            var result = await Task.Run(() =>
            {
                if (!LoudnessScanner.IsNeeded(path) || LoudnessCache.FileStamp.Read(path) is not { } stamp)
                    return (Stored: false, Peaks: (WaveformGenerator.CachedPeaks?)null);

                var (lufs, peaks) = LoudnessScanner.Analyze(path, needPeaks && cached?.Stamp != stamp, token);
                token.ThrowIfCancellationRequested();
                if (LoudnessCache.FileStamp.Read(path) != stamp) return (Stored: false, Peaks: (WaveformGenerator.CachedPeaks?)null);
                bool stored = lufs.HasValue && LoudnessCache.Shared.Store(path, stamp, lufs.Value, token);
                return (Stored: stored, Peaks: peaks is null ? null : new WaveformGenerator.CachedPeaks(stamp, peaks));
            }, token);

            token.ThrowIfCancellationRequested();
            if (result.Stored && !_isExiting && PathEquals(path, _currentTrackPath))
                RefreshReplayGain();
            return result.Peaks;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Не удалось измерить громкость файла {path}: {ex.Message}");
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _loudnessScanCts, null, cts);
            cts.Dispose();
        }
    }
}
