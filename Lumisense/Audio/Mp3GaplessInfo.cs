using System;
using System.IO;

namespace Lumisense;

// Задержка энкодера и добивка из заголовков Xing/Info: по ним срезается тишина на стыках треков при gapless.
internal readonly record struct Mp3GaplessInfo(int SamplesPerFrame, long FrameCount, int EncoderDelay, int EndPadding)
{
    public bool IsXing { get; init; }
    public bool VerifiedSize { get; init; }

    // Полная задержка декодера до компенсации в Media Foundation.
    public const int DecoderDelay = 529;

    public static Mp3GaplessInfo? TryRead(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> data = stackalloc byte[512];
            int count = stream.ReadAtLeast(data[..10], 10, throwOnEndOfStream: false);
            int start = AudioOffset(data[..count]);
            if (start >= stream.Length) return null;
            if (start > 0)
            {
                stream.Position = start;
                count = 0;
            }
            count += stream.ReadAtLeast(data[count..], data.Length - count, throwOnEndOfStream: false);
            return Parse(data[..count], stream.Length - start);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static int AudioOffset(ReadOnlySpan<byte> data)
    {
        if (data.Length < 10 || !data[..3].SequenceEqual("ID3"u8)) return 0;
        int size = (data[6] << 21) | (data[7] << 14) | (data[8] << 7) | data[9];
        return 10 + size + ((data[5] & 0x10) != 0 ? 10 : 0);
    }

    internal static Mp3GaplessInfo? Parse(ReadOnlySpan<byte> data, long fileSize = 0)
    {
        int offset = AudioOffset(data);

        // Первый кадр: 11 бит синхронизации.
        while (offset + 4 < data.Length && !(data[offset] == 0xFF && (data[offset + 1] & 0xE0) == 0xE0))
            offset++;
        if (offset + 4 >= data.Length) return null;

        int version = (data[offset + 1] >> 3) & 3;
        int layer = (data[offset + 1] >> 1) & 3;
        if (version == 1 || layer != 1) return null; // нужен Layer III, версия 1 зарезервирована

        bool mpeg1 = version == 3;
        bool mono = ((data[offset + 3] >> 6) & 3) == 3;
        bool crc = (data[offset + 1] & 1) == 0;
        int sideInfo = mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17);
        int tag = offset + 4 + sideInfo + (crc ? 2 : 0);
        if (tag + 8 > data.Length) return null;

        ReadOnlySpan<byte> id = data.Slice(tag, 4);
        if (!id.SequenceEqual("Xing"u8) && !id.SequenceEqual("Info"u8)) return null;

        int flags = data[tag + 7];
        int position = tag + 8;
        if ((flags & 1) == 0 || position + 4 > data.Length) return null; // без числа кадров длину не посчитать
        long frames = (long)((uint)data[position] << 24 | (uint)data[position + 1] << 16 | (uint)data[position + 2] << 8 | data[position + 3]);
        position += 4;
        bool verifiedSize = false;
        if ((flags & 2) != 0)
        {
            if (position + 4 > data.Length) return null;
            uint bytes = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            verifiedSize = fileSize > offset && bytes == fileSize - offset;
            position += 4;
        }
        if ((flags & 4) != 0) position += 100;
        if ((flags & 8) != 0) position += 4;

        // Расширение LAME: 21 байт до трёх байт «задержка 12 бит + добивка 12 бит».
        int delayPosition = position + 21;
        if (delayPosition + 3 > data.Length || frames == 0) return null;
        ReadOnlySpan<byte> encoder = data.Slice(position, 4);
        bool lavc = encoder.SequenceEqual("Lavc"u8) && data[position + 4] is >= (byte)'0' and <= (byte)'9';
        if (!lavc && !encoder.SequenceEqual("LAME"u8)) return null;

        int delay = (data[delayPosition] << 4) | (data[delayPosition + 1] >> 4);
        int padding = ((data[delayPosition + 1] & 0x0F) << 8) | data[delayPosition + 2];
        // Lavc пишет поля задержки в том же месте. Пустое расширение не даёт оснований срезать звук.
        if (lavc && (delay == 0 || padding < DecoderDelay)) return null;
        return new Mp3GaplessInfo(mpeg1 ? 1152 : 576, frames, delay, padding)
        {
            IsXing = id.SequenceEqual("Xing"u8),
            VerifiedSize = verifiedSize
        };
    }
}
