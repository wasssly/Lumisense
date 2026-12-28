namespace Lumisense;

internal static class AtlTrackAccess
{
    // ATL 8.2 дополняет общий словарь форматов даже при чтении разных файлов (AudioDataIOFactory.GetFromIds).
    private static readonly Lock Gate = new();

    public static ATL.Track Open(string path, bool readPictures = false) => Open(path, readPictures, out _);

    internal static ATL.Track Open(string path, bool readPictures, out long waitMilliseconds)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        // Отложенное чтение обложки повторно открывает файл уже за пределами блокировки.
        lock (Gate)
        {
            waitMilliseconds = (long)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return new ATL.Track(path, readPictures ? new ATL.ReadWriteOptions { LoadPicturesOnDemand = false } : null);
        }
    }

    public static bool Save(ATL.Track track)
    {
        lock (Gate) return track.Save();
    }
}
