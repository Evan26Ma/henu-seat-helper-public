using System.Buffers.Binary;
using System.IO.Compression;

namespace HenuSeatTurbo.Core;

internal static class DemoCaptcha
{
    private static readonly string[] Digits =
    [
        "111101101101111", "010110010010111", "111001111100111",
        "111001111001111", "101101111001001", "111100111001111",
        "111100111101111", "111001010010010", "111101111101111", "111101111001111"
    ];

    public static byte[] Draw(string code)
    {
        const int width = 160, height = 54, scale = 7;
        var pixels = new byte[(width + 1) * height];
        for (var y = 0; y < height; y++) pixels.AsSpan(y * (width + 1) + 1, width).Fill(244);
        for (var i = 0; i < code.Length; i++)
        {
            var glyph = Digits[code[i] - '0'];
            for (var row = 0; row < 5; row++)
            for (var col = 0; col < 3; col++)
            {
                if (glyph[row * 3 + col] != '1') continue;
                for (var dy = 0; dy < scale; dy++)
                    pixels.AsSpan((9 + row * scale + dy) * (width + 1) + 1 + 16 + i * 36 + col * scale, scale).Fill(35);
            }
        }

        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        Span<byte> header = stackalloc byte[13];
        header.Clear();
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        WriteChunk(png, "IHDR"u8, header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(pixels);
        WriteChunk(png, "IDAT"u8, compressed.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream png, ReadOnlySpan<byte> name, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        png.Write(number);
        png.Write(name);
        png.Write(data);
        var crc = UpdateCrc(UpdateCrc(uint.MaxValue, name), data);
        BinaryPrimitives.WriteUInt32BigEndian(number, ~crc);
        png.Write(number);
    }

    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320 : crc >> 1;
        }
        return crc;
    }
}
