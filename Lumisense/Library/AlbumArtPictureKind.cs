namespace Lumisense;

// Не привязан к конкретной библиотеке тегов (раньше протекал TagLib.PictureType, теперь
// ATL.PictureInfo.PIC_TYPE) — см. AlbumArtPictureKindExtensions.FromAtl.
public enum AlbumArtPictureKind
{
    Other,
    FrontCover,
    BackCover,
    Artist,
    Media,
    Illustration
}

public static class AlbumArtPictureKindExtensions
{
    public static AlbumArtPictureKind FromAtl(ATL.PictureInfo.PIC_TYPE type) => type switch
    {
        ATL.PictureInfo.PIC_TYPE.Front => AlbumArtPictureKind.FrontCover,
        ATL.PictureInfo.PIC_TYPE.Back => AlbumArtPictureKind.BackCover,
        ATL.PictureInfo.PIC_TYPE.Artist => AlbumArtPictureKind.Artist,
        ATL.PictureInfo.PIC_TYPE.CD => AlbumArtPictureKind.Media,
        ATL.PictureInfo.PIC_TYPE.Illustration => AlbumArtPictureKind.Illustration,
        _ => AlbumArtPictureKind.Other
    };

    // ATL.NET не отдаёт MIME-тип отдельным полем — определяем по первым байтам картинки.
    public static string DetectAlbumArtMimeType(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            return "image/gif";
        if (bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D)
            return "image/bmp";
        return "image/jpeg";
    }

    // Смещение настоящего начала картинки, если перед ней в теге остались лишние байты; -1, если известной подписи нет.
    public static int FindImageStart(byte[] bytes)
    {
        for (int i = 0; i + 12 <= bytes.Length && i < 512; i++)
        {
            if (bytes[i] == 0x89 && bytes[i + 1] == 0x50 && bytes[i + 2] == 0x4E && bytes[i + 3] == 0x47) return i;
            if (bytes[i] == 0xFF && bytes[i + 1] == 0xD8 && bytes[i + 2] == 0xFF) return i;
            if (bytes[i] == 0x47 && bytes[i + 1] == 0x49 && bytes[i + 2] == 0x46 && bytes[i + 3] == 0x38) return i;
            if (bytes[i] == 0x52 && bytes[i + 1] == 0x49 && bytes[i + 2] == 0x46 && bytes[i + 3] == 0x46
                && bytes[i + 8] == 0x57 && bytes[i + 9] == 0x45 && bytes[i + 10] == 0x42 && bytes[i + 11] == 0x50) return i;
        }

        return -1;
    }

    public static string DescribeImageHead(byte[] bytes) =>
        $"{bytes.Length} байт, начало {Convert.ToHexString(bytes, 0, Math.Min(12, bytes.Length))}";
}
