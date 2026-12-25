using System.Buffers.Binary;
using System.IO.Compression;

namespace POE2Overlay.App.Diagnostics;

/// <summary>Writes a picture as PNG: 24-bit color, no transparency. Small on purpose, so that a report needs no imaging library.</summary>
public static class PngWriter
{
    /// <param name="bgra">Rows from the top, four bytes per pixel: blue, green, red and one that is not used.</param>
    public static void Write(Stream to, ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < (long)width * height * 4) throw new ArgumentException("The picture is smaller than its size says.");
        to.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10]);
        Span<byte> head = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head, width); BinaryPrimitives.WriteInt32BigEndian(head[4..], height);
        head[8] = 8; head[9] = 2; head[10] = head[11] = head[12] = 0;
        Chunk(to, "IHDR"u8, head);

        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + width * 3]; row[0] = 1;                     // each byte is stored as the difference with the pixel to its left
            for (var y = 0; y < height; y++)
            {
                var from = bgra.Slice(y * width * 4, width * 4); byte r = 0, g = 0, b = 0;
                for (int x = 0, i = 1; x < width; x++, i += 3)
                {
                    byte nb = from[x * 4], ng = from[x * 4 + 1], nr = from[x * 4 + 2];
                    row[i] = (byte)(nr - r); row[i + 1] = (byte)(ng - g); row[i + 2] = (byte)(nb - b);
                    r = nr; g = ng; b = nb;
                }
                z.Write(row);
            }
        }
        Chunk(to, "IDAT"u8, packed.GetBuffer().AsSpan(0, (int)packed.Length));
        Chunk(to, "IEND"u8, []);
    }

    private static void Chunk(Stream to, ReadOnlySpan<byte> kind, ReadOnlySpan<byte> data)
    {
        Span<byte> four = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, data.Length); to.Write(four);
        to.Write(kind); to.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(four, ~Crc(Crc(0xFFFFFFFF, kind), data)); to.Write(four);
    }

    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }
}
