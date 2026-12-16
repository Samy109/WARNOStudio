using System.Buffers.Binary;
using System.Text;
using ZstdSharp;

namespace WarnoStudio.Ndf.Binary;

public sealed record NdfBinaryChunk(string Tag, long Offset, long Size);

public sealed record DecompressedNdfBinary(
    byte[] LogicalBytes,
    long TocOffset,
    IReadOnlyDictionary<string, NdfBinaryChunk> Chunks);

/// <summary>
/// EUG0/CNDF compiled NDF binary container reader &amp; writer supporting LZ4 (flag 1) and Zstd (flag 2).
/// </summary>
public static class NdfBinaryContainer
{
    public const int HeaderSize = 0x28;
    private const int CompressionLz4 = 1;
    private const int CompressionZstd = 2;

    public static bool IsBinaryNdf(ReadOnlySpan<byte> data) =>
        data.Length >= 0x2C &&
        data[0] == (byte)'E' && data[1] == (byte)'U' && data[2] == (byte)'G' && data[3] == (byte)'0' &&
        data[8] == (byte)'C' && data[9] == (byte)'N' && data[10] == (byte)'D' && data[11] == (byte)'F';

    public static DecompressedNdfBinary Decompress(byte[] file)
    {
        if (!IsBinaryNdf(file))
        {
            throw new InvalidDataException("Not a valid EUG0/CNDF compiled NDF database.");
        }

        var flags = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(12, 4));
        var tocOffset = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(16, 8));
        var bodySize = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(0x28, 4));

        var logical = new byte[HeaderSize + bodySize];
        Buffer.BlockCopy(file, 0, logical, 0, HeaderSize);

        var compressedSpan = file.AsSpan(0x2C);
        var destSpan = logical.AsSpan(HeaderSize, bodySize);

        int written;
        if (flags == CompressionLz4)
        {
            written = DecodeLz4Block(compressedSpan, destSpan);
        }
        else if (flags == CompressionZstd)
        {
            using var decompressor = new Decompressor();
            written = decompressor.Unwrap(compressedSpan, destSpan);
        }
        else
        {
            throw new InvalidDataException($"Unsupported CNDF compression flag {flags}.");
        }

        if (written != bodySize)
        {
            throw new InvalidDataException($"CNDF decompressed size mismatch: expected {bodySize}, got {written}.");
        }

        var chunks = ParseToc(logical, tocOffset);
        return new DecompressedNdfBinary(logical, tocOffset, chunks);
    }

    public static byte[] Compress(byte[] logicalBodyAfterHeader, long tocOffset)
    {
        using var compressor = new Compressor();
        var packed = compressor.Wrap(logicalBodyAfterHeader).ToArray();

        var output = new byte[0x2C + packed.Length];
        output[0] = (byte)'E'; output[1] = (byte)'U'; output[2] = (byte)'G'; output[3] = (byte)'0';
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4, 4), 1);
        output[8] = (byte)'C'; output[9] = (byte)'N'; output[10] = (byte)'D'; output[11] = (byte)'F';
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(12, 4), CompressionZstd);
        BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(16, 8), tocOffset);
        BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(24, 8), HeaderSize);
        BinaryPrimitives.WriteInt64LittleEndian(output.AsSpan(32, 8), HeaderSize + logicalBodyAfterHeader.Length);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(0x28, 4), logicalBodyAfterHeader.Length);
        Buffer.BlockCopy(packed, 0, output, 0x2C, packed.Length);
        return output;
    }

    private static Dictionary<string, NdfBinaryChunk> ParseToc(byte[] logical, long tocOffset)
    {
        var chunks = new Dictionary<string, NdfBinaryChunk>(StringComparer.OrdinalIgnoreCase);
        if (tocOffset < HeaderSize || tocOffset > logical.Length - 8) throw new InvalidDataException("Invalid TOC offset.");

        var pos = (int)tocOffset;
        // TOC starts with 'TOC0' + u32 count
        if (logical[pos] == (byte)'T' && logical[pos + 1] == (byte)'O' &&
            logical[pos + 2] == (byte)'C' && logical[pos + 3] == (byte)'0')
        {
            var count = BinaryPrimitives.ReadInt32LittleEndian(logical.AsSpan(pos + 4, 4));
            pos += 8;
            if(count<0 || count>(logical.Length-pos)/24) throw new InvalidDataException("Truncated TOC.");
            for (var i = 0; i < count; i++)
            {
                var tag = Encoding.ASCII.GetString(logical, pos, 4).TrimEnd('\0');
                var offset = BinaryPrimitives.ReadInt64LittleEndian(logical.AsSpan(pos + 8, 8));
                var size = BinaryPrimitives.ReadInt64LittleEndian(logical.AsSpan(pos + 16, 8));
                if(offset<HeaderSize || size<0 || offset>logical.Length-size || !chunks.TryAdd(tag,new(tag,offset,size)))
                    throw new InvalidDataException($"Invalid chunk {tag}.");
                pos += 24;
            }
        }

        else throw new InvalidDataException("Missing TOC.");
        return chunks;
    }

    /// <summary>Standard raw LZ4 block decoder (zero external dependency).</summary>
    public static int DecodeLz4Block(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        var s = 0;
        var d = 0;

        while (s < src.Length)
        {
            var token = src[s++];
            var literalLen = token >> 4;
            if (literalLen == 15)
            {
                byte extra;
                do
                {
                    extra = src[s++];
                    literalLen += extra;
                } while (extra == 255);
            }

            src.Slice(s, literalLen).CopyTo(dst.Slice(d, literalLen));
            s += literalLen;
            d += literalLen;

            if (s >= src.Length) break;

            var offset = src[s] | (src[s + 1] << 8);
            s += 2;

            var matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                byte extra;
                do
                {
                    extra = src[s++];
                    matchLen += extra;
                } while (extra == 255);
            }

            var matchPos = d - offset;
            for (var i = 0; i < matchLen; i++)
            {
                dst[d++] = dst[matchPos + i];
            }
        }

        return d;
    }

    public static byte[] DecompressZstd(ReadOnlySpan<byte> compressed, int expectedSize)
    {
        var output = new byte[expectedSize];
        using var decompressor = new Decompressor();
        var written = decompressor.Unwrap(compressed, output);
        if (written != expectedSize)
        {
            throw new InvalidDataException($"Zstd size mismatch: expected {expectedSize}, got {written}.");
        }
        return output;
    }
}
