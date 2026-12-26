using System.IO;

namespace Lumisense;

// Списки FlattenActive заменяются целиком. Завершившийся обход старого плейлиста не должен менять новый.
internal sealed class TrackAvailabilityCache
{
    private List<string>? _source;
    private List<string> _available = [];
    private long _refreshAfter;
    private CancellationTokenSource? _scan;

    public List<string> Get(List<string> active, IEnumerable<string> knownMissing, CancellationToken lifetime)
    {
        if (!ReferenceEquals(active, _source))
        {
            _scan?.Cancel();
            _source = active;
            var missing = PlaylistPaths.ToSet(knownMissing);
            _available = missing.Count == 0 ? active : active.Where(path => !missing.Contains(path)).ToList();
            _refreshAfter = 0;
        }
        else if (_scan != null || Environment.TickCount64 < _refreshAfter)
            return _available;

        _scan = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        Pending = RefreshAsync(active, _scan);
        BackgroundTask.FireAndForget(Pending, nameof(RefreshAsync));
        return _available;
    }

    internal async Task<List<string>?> RefreshAfterMissingAsync(List<string> active, string missing, CancellationToken lifetime)
    {
        _source = null;
        Get(active, [missing], lifetime);
        var scan = Pending;
        await scan;
        return !lifetime.IsCancellationRequested && ReferenceEquals(scan, Pending) ? _available : null;
    }

    internal Task Pending { get; private set; } = Task.CompletedTask;

    private async Task RefreshAsync(List<string> active, CancellationTokenSource scan)
    {
        try
        {
            var available = await Task.Run(() => active.Where(path =>
            {
                scan.Token.ThrowIfCancellationRequested();
                return File.Exists(path);
            }).ToList(), scan.Token);

            if (!scan.IsCancellationRequested && ReferenceEquals(scan, _scan))
            {
                _available = available;
                _refreshAfter = Environment.TickCount64 + 5000;
            }
        }
        catch (OperationCanceledException) when (scan.IsCancellationRequested)
        {
            // Список активных папок изменился или приложение закрыто.
        }
        finally
        {
            if (ReferenceEquals(scan, _scan)) _scan = null;
            scan.Dispose();
        }
    }
}
