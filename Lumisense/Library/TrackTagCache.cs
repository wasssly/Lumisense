using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;

namespace Lumisense;

// Теги и обложка трека, прочитанные заранее; ReplayGain считается отдельно, из сохранённого ATL.Track.
internal sealed record TrackTags(
    ATL.Track Track,
    string? Title,
    string? Artist,
    string? Album,
    int BitrateKbps,
    BitmapImage? AlbumArt,
    byte[]? AlbumArtBytes,
    string? AlbumArtMimeType,
    AlbumArtPictureKind? AlbumArtPictureType,
    long TagsMilliseconds,
    long ArtworkMilliseconds);

// Небольшой LRU: ключ — путь + размер + время изменения, поэтому правка файла сбрасывает запись.
internal static class TrackTagCache
{
    private const int Capacity = 8;
    private const long ArtworkBudget = 24 * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly List<(string Key, TrackTags Tags, long Bytes)> Entries = [];

    // Чтение, которое уже идёт (предзагрузка соседа или повторный запрос), не запускается второй раз: остальные ждут результат.
    private static readonly Dictionary<string, Lazy<TrackTags>> InFlight = new();

    // Бросает исключение при ошибке чтения; неудачи не кэшируются.
    public static TrackTags GetOrLoad(string filePath)
    {
        string? key = KeyOf(filePath);
        return key is null ? Load(filePath) : GetByKey(filePath, key);
    }

    private static TrackTags GetByKey(string filePath, string key)
    {
        Lazy<TrackTags> pending;
        lock (Gate)
        {
            if (TryGetLocked(key, out var cached)) return cached;
            if (!InFlight.TryGetValue(key, out pending!))
            {
                pending = new Lazy<TrackTags>(() => Load(filePath), LazyThreadSafetyMode.ExecutionAndPublication);
                InFlight[key] = pending;
            }
        }

        try
        {
            var loaded = pending.Value;
            Store(key, loaded);
            return loaded;
        }
        finally
        {
            lock (Gate)
            {
                if (InFlight.TryGetValue(key, out var current) && ReferenceEquals(current, pending))
                    InFlight.Remove(key);
            }
        }
    }

    // Уже прочитанный ATL.Track без нового чтения файла; null, если трека нет в кэше. Для ReplayGain и превью обложек.
    public static ATL.Track? TryGetCachedTrack(string filePath)
    {
        string? key = KeyOf(filePath);
        if (key == null) return null;
        lock (Gate) return TryGetLocked(key, out var cached) ? cached.Track : null;
    }

    // ATL сериализует чтение. В очереди оставляем только соседей последнего выбранного трека.
    private static readonly Queue<string> Neighbors = new();
    private static bool _prefetchRunning;

    internal static void CancelPendingPrefetch()
    {
        lock (Gate) Neighbors.Clear();
    }

    internal static void Prefetch(IEnumerable<string> paths)
    {
        lock (Gate)
        {
            Neighbors.Clear();
            foreach (string path in paths) Neighbors.Enqueue(path);
            if (_prefetchRunning || Neighbors.Count == 0) return;
            _prefetchRunning = true;
        }

        _ = Task.Run(() =>
        {
            while (true)
            {
                string path;
                lock (Gate)
                {
                    if (Neighbors.Count == 0)
                    {
                        _prefetchRunning = false;
                        return;
                    }
                    path = Neighbors.Dequeue();
                }

                try
                {
                    string? key = KeyOf(path);
                    if (key != null) GetByKey(path, key);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"Предзагрузка тегов не удалась для {path}: {ex.Message}");
                }
            }
        });
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            Neighbors.Clear();
            Entries.Clear();
        }
    }

    internal static string? KeyOf(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            return info.Exists ? $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}" : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryGetLocked(string key, out TrackTags tags)
    {
        int index = Entries.FindIndex(e => e.Key == key);
        if (index < 0)
        {
            tags = null!;
            return false;
        }

        var entry = Entries[index];
        Entries.RemoveAt(index);
        Entries.Add(entry);
        tags = entry.Tags;
        return true;
    }

    private static void Store(string key, TrackTags tags)
    {
        long size = ArtworkBytes(tags);
        lock (Gate)
        {
            Entries.RemoveAll(e => e.Key == key);
            if (size > ArtworkBudget) return;
            Entries.Add((key, tags, size));
            long retained = 0;
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                retained += Entries[i].Bytes;
                if (Entries.Count - i <= Capacity && retained <= ArtworkBudget) continue;
                Entries.RemoveRange(0, i + 1);
                break;
            }
        }
    }

    internal static long CachedArtworkBytes
    {
        get { lock (Gate) return Entries.Sum(item => item.Bytes); }
    }

    private static long ArtworkBytes(TrackTags tags) =>
        tags.Track.EmbeddedPictures.Sum(picture => picture.PictureData?.LongLength ?? 0)
        + (tags.AlbumArt is { } bitmap ? 4L * bitmap.PixelWidth * bitmap.PixelHeight : 0);

    private static BitmapImage DecodeArtwork(byte[] pictureBytes)
    {
        using var stream = new MemoryStream(pictureBytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = TrackPreparationService.ArtworkDisplayDecodePixelWidth;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static string DescribePicture(ATL.Track track)
    {
        try { return AlbumArtPictureKindExtensions.DescribeImageHead(track.EmbeddedPictures[0].PictureData); }
        catch (Exception) { return "данные картинки недоступны"; }
    }

    private static TrackTags Load(string filePath)
    {
        var tagsTimer = Stopwatch.StartNew();
        var track = AtlTrackAccess.Open(filePath, readPictures: true, out long waitMilliseconds);
        string? artist = !string.IsNullOrWhiteSpace(track.Artist) ? track.Artist : track.AlbumArtist;
        TrackMetadataCache.Remember(filePath, track.Title, track.Artist, track.AlbumArtist, ArtistCredits.HasLiteralCommas(track));
        long tagsMilliseconds = tagsTimer.ElapsedMilliseconds;
        if (tagsMilliseconds > 500)
            Logger.Warn($"Медленное чтение тегов: {tagsMilliseconds} мс, ожидание ATL {waitMilliseconds} мс, диск {Path.GetPathRoot(filePath)}, {Path.GetExtension(filePath)}, {new FileInfo(filePath).Length / 1048576.0:0.#} МБ, " +
                $"картинки {track.EmbeddedPictures.Sum(p => p.PictureData?.Length ?? 0) / 1024} КБ");

        BitmapImage? art = null;
        byte[]? bytes = null;
        string? mime = null;
        AlbumArtPictureKind? pictureType = null;
        long artworkMilliseconds = 0;
        if (track.EmbeddedPictures.Count > 0)
        {
            var artworkTimer = Stopwatch.StartNew();
            // Нечитаемая первая картинка не должна лишать трек обложки, если в теге есть другая.
            Exception? failure = null;
            for (int i = 0; i < track.EmbeddedPictures.Count && art is null; i++)
            {
                try
                {
                    var picture = track.EmbeddedPictures[i];
                    var pictureBytes = picture.PictureData;
                    BitmapImage bitmap;
                    try
                    {
                        bitmap = DecodeArtwork(pictureBytes);
                    }
                    catch (Exception) when (AlbumArtPictureKindExtensions.FindImageStart(pictureBytes) > 0)
                    {
                        // Перед картинкой в теге бывают лишние байты (заголовок блока): пробуем с настоящего начала.
                        pictureBytes = pictureBytes[AlbumArtPictureKindExtensions.FindImageStart(pictureBytes)..];
                        bitmap = DecodeArtwork(pictureBytes);
                    }

                    bytes = pictureBytes;
                    art = bitmap;
                    mime = AlbumArtPictureKindExtensions.DetectAlbumArtMimeType(pictureBytes);
                    pictureType = AlbumArtPictureKindExtensions.FromAtl(picture.PicType);
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }

            // Формат без кодека Windows (например WebP) отличается от битого файла по подписи в начале данных.
            if (art is null && failure is not null)
                Logger.Warn($"Не удалось прочитать обложку файла {filePath}: {failure.Message} (картинок {track.EmbeddedPictures.Count}, {DescribePicture(track)})");

            artworkMilliseconds = artworkTimer.ElapsedMilliseconds;
        }

        return new TrackTags(track, track.Title, artist, track.Album, Math.Max(0, track.Bitrate), art, bytes, mime, pictureType,
            tagsMilliseconds, artworkMilliseconds);
    }
}
