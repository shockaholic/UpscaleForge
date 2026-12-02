using System.Buffers.Binary;
using System.IO.Compression;

namespace UpscaleForge.Core.Media;

/// <summary>
/// Writes RGB24 frames as uncompressed PNG (zlib "stored" blocks). Every ncnn engine reads PNG, while the newer
/// waifu2x builds no longer read PPM/BMP; skipping compression keeps the cost close to a raw dump.
/// </summary>
public sealed class PngWriter
{
    static readonly byte[] Signature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
    static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Width and height from a PNG's IHDR chunk, or null if the file is not a PNG.</summary>
    public static (int Width, int Height)? ReadSize(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            Span<byte> h = stackalloc byte[24];
            if (fs.Read(h) != 24 || !h[..8].SequenceEqual(Signature)) return null;
            return (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(h[16..20]),
                    System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(h[20..24]));
        }
        catch { return null; }
    }

    readonly int _width, _height;
    readonly byte[] _ihdr;
    readonly byte[] _idat;     // zlib stream of filter byte + row for every row
    readonly int _rowBytes;

    public PngWriter(int width, int height)
    {
        _width = width;
        _height = height;
        _rowBytes = width * 3;
        _ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(_ihdr.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(_ihdr.AsSpan(4), height);
        _ihdr[8] = 8;  // bit depth
        _ihdr[9] = 2;  // colour type RGB
        _idat = new byte[ZlibSize((long)(_rowBytes + 1) * height)];
    }

    static int ZlibSize(long raw)
    {
        long blocks = Math.Max(1, (raw + 65534) / 65535);
        return checked((int)(2 + raw + blocks * 5 + 4));
    }

    /// <summary>Encodes one rgb24 frame (width*height*3 bytes) and writes the PNG file.</summary>
    public async Task WriteAsync(string path, byte[] rgb, CancellationToken ct)
    {
        int len = Encode(rgb);
        await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, useAsync: true);
        await fs.WriteAsync(Signature, ct);
        await WriteChunkAsync(fs, "IHDR"u8.ToArray(), _ihdr, _ihdr.Length, ct);
        await WriteChunkAsync(fs, "IDAT"u8.ToArray(), _idat, len, ct);
        await WriteChunkAsync(fs, "IEND"u8.ToArray(), [], 0, ct);
    }

    int Encode(byte[] rgb)
    {
        var dst = _idat.AsSpan();
        dst[0] = 0x78; dst[1] = 0x01; // zlib header, no compression
        int o = 2;
        long raw = (long)(_rowBytes + 1) * _height;
        long done = 0;
        int row = 0, colInRow = -1; // -1 = the filter byte of the row comes next
        uint a = 1, b = 0;
        while (done < raw)
        {
            int block = (int)Math.Min(65535, raw - done);
            dst[o] = (byte)(done + block == raw ? 1 : 0);
            BinaryPrimitives.WriteUInt16LittleEndian(dst[(o + 1)..], (ushort)block);
            BinaryPrimitives.WriteUInt16LittleEndian(dst[(o + 3)..], (ushort)~block);
            o += 5;
            int left = block;
            while (left > 0)
            {
                if (colInRow < 0)
                {
                    dst[o++] = 0; // filter type None
                    colInRow = 0;
                    left--;
                    continue;
                }
                int n = Math.Min(left, _rowBytes - colInRow);
                rgb.AsSpan(row * _rowBytes + colInRow, n).CopyTo(dst[o..]);
                o += n;
                left -= n;
                colInRow += n;
                if (colInRow == _rowBytes) { colInRow = -1; row++; }
            }
            done += block;
        }
        // Adler-32 over the uncompressed data (filter bytes included).
        for (int r = 0; r < _height; r++)
        {
            b = (b + a) % 65521; // filter byte 0 adds nothing to a
            var span = rgb.AsSpan(r * _rowBytes, _rowBytes);
            int i = 0;
            while (i < span.Length)
            {
                int n = Math.Min(3800, span.Length - i);
                for (int k = 0; k < n; k++) { a += span[i + k]; b += a; }
                a %= 65521; b %= 65521;
                i += n;
            }
        }
        BinaryPrimitives.WriteUInt32BigEndian(dst[o..], (b << 16) | a);
        return o + 4;
    }

    static async Task WriteChunkAsync(Stream s, byte[] type, byte[] data, int length, CancellationToken ct)
    {
        var head = new byte[8];
        BinaryPrimitives.WriteInt32BigEndian(head, length);
        type.CopyTo(head, 4);
        await s.WriteAsync(head, ct);
        if (length > 0) await s.WriteAsync(data.AsMemory(0, length), ct);
        uint crc = Crc(Crc(0xFFFFFFFF, type), data.AsSpan(0, length)) ^ 0xFFFFFFFF;
        var tail = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tail, crc);
        await s.WriteAsync(tail, ct);
    }

    static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var x in data) crc = CrcTable[(crc ^ x) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    static uint[] BuildCrcTable()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }
}
