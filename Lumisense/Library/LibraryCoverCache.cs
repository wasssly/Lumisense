using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Lumisense;

// Миниатюры обложек для окна библиотеки: первый показ читает встроенную картинку или файл cover/folder рядом с треком,
// дальше миниатюра берётся из маленького JPEG в папке данных, и библиотека открывается без чтения тегов тысяч файлов.
internal static class LibraryCoverCache
{
    internal const int ThumbnailSize = 200;
    internal const int AlbumThumbnailSize = 384;

    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lumisense", "library-covers");
    private static readonly string[] FolderImageNames = { "cover", "folder", "front", "album", "albumart" };
    private static readonly string[] FolderImageExtensions = { ".jpg", ".jpeg", ".png" };
    private static readonly SemaphoreSlim Gate = new(3);

    public static async Task<BitmapSource?> GetAsync(IReadOnlyList<string> trackPaths, CancellationToken token,
        bool largeCover = false)
    {
        await Gate.WaitAsync(token);
        try
        {
            return await Task.Run(() => Load(trackPaths, largeCover), token);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static BitmapSource? Load(IReadOnlyList<string> trackPaths, bool largeCover)
    {
        // Обложки одного альбома почти всегда одинаковы: хватает первых нескольких треков, а не всего альбома.
        foreach (string path in trackPaths.Take(3))
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;

                string cacheFile = Path.Combine(CacheDirectory, CacheKey(path, info) + ".jpg");
                // Старые миниатюры 200 px обновляем только при показе плитки, сохраняя тот же файл кэша.
                BitmapSource? cached = null;
                if (File.Exists(cacheFile))
                {
                    cached = Decode(File.ReadAllBytes(cacheFile), largeCover ? 0 : ThumbnailSize);
                    if (!largeCover || cached.PixelWidth >= AlbumThumbnailSize) return cached;
                }

                byte[]? bytes = ReadEmbeddedCover(path) ?? ReadFolderImage(path);
                if (bytes is null)
                {
                    if (cached != null) return cached;
                    continue;
                }

                BitmapSource thumbnail = Decode(bytes, largeCover ? AlbumThumbnailSize : ThumbnailSize);
                TrySaveThumbnail(thumbnail, cacheFile);
                return thumbnail;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException)
            {
                // Битая обложка или недоступный файл: пробуем следующий трек альбома.
            }
        }

        return null;
    }

    internal static string CacheKey(string path, FileInfo info)
    {
        string source = $"{path.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(source)));
    }

    private static byte[]? ReadEmbeddedCover(string path)
    {
        try
        {
            var pictures = AtlTrackAccess.Open(path, readPictures: true).EmbeddedPictures;
            return pictures.Count > 0 && pictures[0].PictureData is { Length: > 0 } data ? data : null;
        }
        catch
        {
            // Формат без поддержки тегов или повреждённый файл: обложки в нём просто нет.
            return null;
        }
    }

    private static byte[]? ReadFolderImage(string trackPath)
    {
        string? directory = Path.GetDirectoryName(trackPath);
        if (directory is null) return null;

        foreach (string name in FolderImageNames)
        {
            foreach (string extension in FolderImageExtensions)
            {
                string candidate = Path.Combine(directory, name + extension);
                if (File.Exists(candidate)) return File.ReadAllBytes(candidate);
            }
        }

        return null;
    }

    private static BitmapSource Decode(byte[] bytes, int width)
    {
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = width;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static void TrySaveThumbnail(BitmapSource thumbnail, string cacheFile)
    {
        try
        {
            Directory.CreateDirectory(CacheDirectory);
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(thumbnail));
            string temp = cacheFile + ".tmp";
            using (var file = File.Create(temp))
                encoder.Save(file);
            File.Move(temp, cacheFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Кэш — только ускорение: без него миниатюра просто строится заново при следующем открытии.
        }
    }
}
