using System.Buffers.Binary;
using System.Text;

namespace WarnoStudio.Ndf.Binary;

public sealed record BinaryNdfInspectReport(
    int LogicalSize,
    long TocOffset,
    IReadOnlyList<string> ChunkTags,
    IReadOnlyList<string> ExportedSymbols);

public sealed record BinaryNdfMergeSummary(
    bool WasMerged,
    byte[] ResultingBytes,
    int SharedChunkCount,
    IReadOnlyList<string> Notes);

/// <summary>
/// Inspects EUG0/CNDF compiled NDF databases (strings/exports/chunks) and performs
/// chunk-aware comparison &amp; merging between compiled Workshop databases against vanilla.
/// </summary>
public static class BinaryNdfInspector
{
    public static BinaryNdfInspectReport Inspect(byte[] cndfBytes)
    {
        var dec = NdfBinaryContainer.Decompress(cndfBytes);
        var exports = new List<string>();

        if (dec.Chunks.TryGetValue("STRG", out var strg) &&
            strg.Offset >= 0 && strg.Offset + strg.Size <= dec.LogicalBytes.Length)
        {
            ReadLengthPrefixedStrings(dec.LogicalBytes, (int)strg.Offset, (int)strg.Size, exports, 200);
        }

        return new BinaryNdfInspectReport(
            dec.LogicalBytes.Length,
            dec.TocOffset,
            dec.Chunks.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            exports);
    }

    /// <summary>
    /// Compares two compiled EUG0/CNDF databases against an optional vanilla baseline.
    /// If only one mod diverged from vanilla, selects that mod's database cleanly;
    /// if both diverged, selects primary while reporting the exact chunks that differed.
    /// </summary>
    public static BinaryNdfMergeSummary MergeCompiledDatabases(
        byte[]? vanillaBytes,
        string primaryMod,
        byte[] primaryBytes,
        string secondaryMod,
        byte[] secondaryBytes)
    {
        var notes = new List<string>();

        if (primaryBytes.AsSpan().SequenceEqual(secondaryBytes))
        {
            notes.Add($"Compiled NDF is byte-identical in {primaryMod} and {secondaryMod}.");
            return new BinaryNdfMergeSummary(false, primaryBytes, 0, notes);
        }

        if (vanillaBytes is not null)
        {
            if (primaryBytes.AsSpan().SequenceEqual(vanillaBytes))
            {
                notes.Add($"{primaryMod} matches vanilla — taking modified database from {secondaryMod}.");
                return new BinaryNdfMergeSummary(true, secondaryBytes, 0, notes);
            }

            if (secondaryBytes.AsSpan().SequenceEqual(vanillaBytes))
            {
                notes.Add($"{secondaryMod} matches vanilla — keeping modified database from {primaryMod}.");
                return new BinaryNdfMergeSummary(true, primaryBytes, 0, notes);
            }
        }

        var pri = NdfBinaryContainer.Decompress(primaryBytes);
        var sec = NdfBinaryContainer.Decompress(secondaryBytes);

        var shared = pri.Chunks.Keys.Intersect(sec.Chunks.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var differingChunks = new List<string>();
        foreach (var tag in shared)
        {
            var pc = pri.Chunks[tag];
            var sc = sec.Chunks[tag];
            if (pc.Size != sc.Size ||
                !pri.LogicalBytes.AsSpan((int)pc.Offset, (int)pc.Size)
                    .SequenceEqual(sec.LogicalBytes.AsSpan((int)sc.Offset, (int)sc.Size)))
            {
                differingChunks.Add(tag);
            }
        }

        notes.Add(differingChunks.Count == 0
            ? $"Logical chunks match between {primaryMod} and {secondaryMod}; keeping {primaryMod}."
            : $"Both {primaryMod} and {secondaryMod} modified compiled NDF chunks [{string.Join(", ", differingChunks)}] — {primaryMod} wins by priority.");

        return new BinaryNdfMergeSummary(false, primaryBytes, shared.Count, notes);
    }

    private static void ReadLengthPrefixedStrings(
        byte[] data,
        int offset,
        int size,
        List<string> output,
        int maxCount)
    {
        var end = offset + size;
        var pos = offset;
        while (pos + 4 <= end && output.Count < maxCount)
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos, 4));
            pos += 4;
            if (len <= 0 || len > 512 || pos + len > end) break;
            var s = Encoding.UTF8.GetString(data, pos, len);
            if (s.All(c => !char.IsControl(c)))
            {
                output.Add(s);
            }
            pos += len;
        }
    }
}
