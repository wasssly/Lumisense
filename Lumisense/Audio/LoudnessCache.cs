using System.IO;
using System.Text.Json;

namespace Lumisense;

internal sealed class LoudnessCache(string filePath)
{
    internal readonly record struct FileStamp(long Length, long WriteTicks)
    {
        public static FileStamp? Read(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.Length, info.LastWriteTimeUtc.Ticks) : null;
        }
    }

    private sealed record Entry(double Lufs, long Length, long WriteTicks);

    public static LoudnessCache Shared { get; } = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumisense", "loudness-cache.json"));

    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private Dictionary<string, Entry>? _entries;
    private long _revision;
    private long _savedRevision;

    private Dictionary<string, Entry> Load()
    {
        if (_entries is not null) return _entries;

        try
        {
            _entries = File.Exists(filePath)
                ? JsonSerializer.Deserialize<Dictionary<string, Entry>>(File.ReadAllText(filePath)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Logger.Warn($"Не удалось прочитать кэш громкости: {ex.Message}");
            _entries = new();
        }

        return _entries;
    }

    public bool TryGetLufs(string path, out double lufs)
    {
        lufs = 0;
        try
        {
            if (FileStamp.Read(path) is not { } stamp) return false;
            lock (_gate)
            {
                if (!Load().TryGetValue(path, out var entry) || entry is null) return false;
                if (entry.Length != stamp.Length || entry.WriteTicks != stamp.WriteTicks) return false;
                lufs = entry.Lufs;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Фоновый вызов. Чтение кэша не ждёт записи на диск, а параллельные обновления попадают в общий снимок.
    public bool Store(string path, FileStamp stamp, double lufs, CancellationToken token)
    {
        if (!double.IsFinite(lufs)) return false;
        try
        {
            if (FileStamp.Read(path) != stamp) return false;
            long version;
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                Load()[path] = new Entry(lufs, stamp.Length, stamp.WriteTicks);
                version = ++_revision;
            }

            lock (_writeGate)
            {
                if (_savedRevision >= version) return true;
                Dictionary<string, Entry> snapshot;
                lock (_gate)
                {
                    snapshot = new(Load());
                    version = _revision;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
                string temp = filePath + ".tmp";
                using (var stream = File.Create(temp))
                    JsonSerializer.Serialize(stream, snapshot);
                File.Move(temp, filePath, overwrite: true);
                _savedRevision = version;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Warn($"Не удалось сохранить кэш громкости: {ex.Message}");
            return false;
        }
    }
}
