using System.Buffers.Binary;
using System.Text;

namespace WarnoStudio.Warno;

public sealed record EdatEntry(string Path, long Offset, long Size);

/// <summary>
/// Reader for Eugen Systems "edat" binary archives (Data/PC/&lt;revision&gt;/*.dat),
/// supporting both v2 (pre-Nov 2026 Glad.dat / ZZ_n.dat) and v3 formats.
/// </summary>
public sealed class EdatArchive
{
    private readonly string _archivePath;
    private readonly Dictionary<string, EdatEntry> _entries;

    public IReadOnlyDictionary<string, EdatEntry> Entries => _entries;

    public EdatArchive(string archivePath)
    {
        _archivePath = archivePath;
        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        Span<byte> head = stackalloc byte[0x41];
        ReadExact(fs, 0, head);

        if (head[0] != (byte)'e' || head[1] != (byte)'d' || head[2] != (byte)'a' || head[3] != (byte)'t')
        {
            throw new InvalidDataException($"{archivePath} is not a valid Eugen edat archive.");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(head[4..8]);
        long dictOffset;
        int dictLength;
        long filesOffset;

        if (version == 2)
        {
            dictOffset = BinaryPrimitives.ReadUInt32LittleEndian(head[0x19..0x1D]);
            dictLength = BinaryPrimitives.ReadInt32LittleEndian(head[0x1D..0x21]);
            filesOffset = BinaryPrimitives.ReadUInt32LittleEndian(head[0x21..0x25]);
        }
        else if (version == 3)
        {
            dictOffset = BinaryPrimitives.ReadUInt32LittleEndian(head[8..12]);
            dictLength = BinaryPrimitives.ReadInt32LittleEndian(head[12..16]);
            filesOffset = BinaryPrimitives.ReadInt64LittleEndian(head[16..24]);
        }
        else
        {
            throw new InvalidDataException($"{archivePath} has unsupported edat version {version}.");
        }

        var dictionary = new byte[dictLength];
        ReadExact(fs, dictOffset, dictionary);

        _entries = new Dictionary<string, EdatEntry>(StringComparer.OrdinalIgnoreCase);
        WalkDictionary(dictionary, 0, dictLength, string.Empty, filesOffset, _entries);
    }

    public byte[] ReadEntry(EdatEntry entry)
    {
        using var fs = new FileStream(_archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var data = new byte[entry.Size];
        ReadExact(fs, entry.Offset, data);
        return data;
    }

    private static void WalkDictionary(
        byte[] dict,
        int pos,
        int end,
        string prefix,
        long filesOffset,
        Dictionary<string, EdatEntry> entries)
    {
        while (pos < end)
        {
            var group = BinaryPrimitives.ReadInt32LittleEndian(dict.AsSpan(pos, 4));
            var span = BinaryPrimitives.ReadInt32LittleEndian(dict.AsSpan(pos + 4, 4));
            var next = span != 0 ? pos + span : end;

            if (group == 0)
            {
                var offset = BinaryPrimitives.ReadInt64LittleEndian(dict.AsSpan(pos + 8, 8));
                var size = BinaryPrimitives.ReadInt64LittleEndian(dict.AsSpan(pos + 16, 8));
                var name = ReadNullTerminatedLatin1(dict, pos + 40);
                var fullPath = prefix + name;
                entries[fullPath] = new EdatEntry(fullPath, filesOffset + offset, size);
            }
            else
            {
                var nameEnd = FindNull(dict, pos + 8);
                var dirName = Encoding.Latin1.GetString(dict, pos + 8, nameEnd - (pos + 8));
                WalkDictionary(dict, nameEnd + 1, next, prefix + dirName, filesOffset, entries);
            }

            pos = next;
        }
    }

    private static int FindNull(byte[] data, int from)
    {
        for (var i = from; i < data.Length; i++)
        {
            if (data[i] == 0) return i;
        }
        throw new InvalidDataException("Unterminated string in edat dictionary.");
    }

    private static string ReadNullTerminatedLatin1(byte[] data, int from) =>
        Encoding.Latin1.GetString(data, from, FindNull(data, from) - from);

    private static void ReadExact(FileStream fs, long offset, Span<byte> destination)
    {
        fs.Seek(offset, SeekOrigin.Begin);
        var total = 0;
        while (total < destination.Length)
        {
            var read = fs.Read(destination[total..]);
            if (read <= 0)
            {
                throw new EndOfStreamException($"Unexpected end of edat archive at offset {offset + total}.");
            }
            total += read;
        }
    }
}
