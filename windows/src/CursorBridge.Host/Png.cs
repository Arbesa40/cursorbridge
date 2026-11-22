using System.Buffers.Binary;
using System.IO.Compression;

namespace CursorBridge.Host;

// Minimal PNG and DIB conversion
internal static class Png
{
    private static readonly byte[] Signature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[]? FromDib(byte[] dib)
    {
        if (dib.Length < 40) return null;
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(0));
        var width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4));
        var rawHeight = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8));
        var bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        var compression = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(16));
        var colorsUsed = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(32));
        if (headerSize < 40 || width <= 0 || rawHeight == 0 || (bpp != 24 && bpp != 32)) return null;
        if (compression != 0 && compression != 3) return null;
        var topDown = rawHeight < 0;
        var height = Math.Abs(rawHeight);
        if ((long)width * height > 64L * 1024 * 1024) return null;

        var offset = headerSize + (compression == 3 && headerSize == 40 ? 12 : 0) + colorsUsed * 4;
        var stride = (width * bpp + 31) / 32 * 4;
        if (offset + (long)stride * height > dib.Length) return null;

        var rgba = new byte[width * height * 4];
        var anyAlpha = false;
        for (var y = 0; y < height; y++)
        {
            var src = offset + (topDown ? y : height - 1 - y) * stride;
            var dst = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var s = src + x * (bpp / 8);
                rgba[dst + x * 4] = dib[s + 2];
                rgba[dst + x * 4 + 1] = dib[s + 1];
                rgba[dst + x * 4 + 2] = dib[s];
                var a = bpp == 32 ? dib[s + 3] : (byte)255;
                rgba[dst + x * 4 + 3] = a;
                if (a != 0) anyAlpha = true;
            }
        }
        if (bpp == 32 && !anyAlpha)
        {
            for (var i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        }
        return Encode(width, height, rgba);
    }

    public static byte[] Encode(int width, int height, byte[] rgba)
    {
        using var ms = new MemoryStream();
        ms.Write(Signature);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR", ihdr);

        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
            {
                var row = width * 4;
                for (var y = 0; y < height; y++)
                {
                    z.WriteByte(0);
                    z.Write(rgba, y * row, row);
                }
            }
            WriteChunk(ms, "IDAT", raw.ToArray());
        }
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    public static byte[]? ToDib(byte[] png)
    {
        try
        {
            return ToDibCore(png);
        }
        catch (Exception e) when (e is InvalidDataException or IndexOutOfRangeException or ArgumentException or IOException)
        {
            return null;
        }
    }

    private static byte[]? ToDibCore(byte[] png)
    {
        if (png.Length < 33 || !png.AsSpan(0, 8).SequenceEqual(Signature)) return null;
        int width = 0, height = 0, colorType = -1;
        using var idat = new MemoryStream();
        var pos = 8;
        while (pos + 8 <= png.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = System.Text.Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = pos + 8;
            if (len < 0 || data + len + 4 > png.Length) return null;
            switch (type)
            {
                case "IHDR":
                    width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(data));
                    height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(data + 4));
                    var depth = png[data + 8];
                    colorType = png[data + 9];
                    var interlace = png[data + 12];
                    if (depth != 8 || interlace != 0 || (colorType != 2 && colorType != 6)) return null;
                    break;
                case "IDAT":
                    idat.Write(png, data, len);
                    break;
            }
            if (type == "IEND") break;
            pos = data + len + 4;
        }
        if (width <= 0 || height <= 0 || (long)width * height > 64L * 1024 * 1024) return null;

        var channels = colorType == 6 ? 4 : 3;
        var rowBytes = width * channels;
        var raw = new byte[(rowBytes + 1) * height];
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        {
            var read = 0;
            while (read < raw.Length)
            {
                var n = z.Read(raw, read, raw.Length - read);
                if (n == 0) return null;
                read += n;
            }
        }

        var prev = new byte[rowBytes];
        var cur = new byte[rowBytes];
        var stride = width * 4;
        var dib = new byte[40 + stride * height];
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(0), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 32);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20), stride * height);

        for (var y = 0; y < height; y++)
        {
            var filter = raw[y * (rowBytes + 1)];
            Array.Copy(raw, y * (rowBytes + 1) + 1, cur, 0, rowBytes);
            for (var i = 0; i < rowBytes; i++)
            {
                int a = i >= channels ? cur[i - channels] : 0;
                int b = prev[i];
                int c = i >= channels ? prev[i - channels] : 0;
                cur[i] = filter switch
                {
                    0 => cur[i],
                    1 => (byte)(cur[i] + a),
                    2 => (byte)(cur[i] + b),
                    3 => (byte)(cur[i] + ((a + b) >> 1)),
                    4 => (byte)(cur[i] + Paeth(a, b, c)),
                    _ => throw new InvalidDataException("bad PNG filter"),
                };
            }
            var dst = 40 + (height - 1 - y) * stride;
            for (var x = 0; x < width; x++)
            {
                var s = x * channels;
                dib[dst + x * 4] = cur[s + 2];
                dib[dst + x * 4 + 1] = cur[s + 1];
                dib[dst + x * 4 + 2] = cur[s];
                dib[dst + x * 4 + 3] = channels == 4 ? cur[s + 3] : (byte)255;
            }
            (prev, cur) = (cur, prev);
        }
        return dib;
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        var crc = 0xFFFFFFFFu;
        crc = Crc(crc, typeBytes);
        crc = Crc(crc, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFFFFFFu);
        s.Write(crcBytes);
    }

    private static uint Crc(uint crc, byte[] data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
