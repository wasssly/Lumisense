namespace Lumisense;

internal static class AtlTrackAccess
{
    // ATL 8.2 дополняет общий словарь форматов даже при чтении разных файлов (AudioDataIOFactory.GetFromIds).
    private static readonly Lock Gate = new();

    public static ATL.Track Open(string path, bool readPictures = false)
    {
        // Отложенное чтение обложки повторно открывает файл уже за пределами блокировки.
        lock (Gate)
            return new ATL.Track(path, readPictures ? new ATL.ReadWriteOptions { LoadPicturesOnDemand = false } : null);
    }

    public static bool Save(ATL.Track track)
    {
        lock (Gate) return track.Save();
    }
}
