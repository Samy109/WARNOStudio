using System.Buffers.Binary;
using System.Text;

namespace WarnoStudio.Ndf.Binary;

public sealed record BinaryNdfInspectReport(
    int LogicalSize,
    long TocOffset,
    IReadOnlyList<string> ChunkTags,
    IReadOnlyList<string> ClassNames,
    IReadOnlyList<string> PropertyNames,
    IReadOnlyList<string> ExportedSymbols);

public sealed record BinaryNdfMergeSummary(
    bool WasMerged,
    byte[] ResultingBytes,
    int SharedChunkCount,
    IReadOnlyList<string> DifferingChunks,
    IReadOnlyList<string> Notes);

/// <summary>
/// Inspects EUG0/CNDF compiled NDF databases (CLAS, PROP, STRG, OBJT, TOPO chunks) and performs
/// vanilla-baseline delta merging between compiled Workshop databases.
/// </summary>
public static class BinaryNdfInspector
{
    public static BinaryNdfInspectReport Inspect(byte[] cndfBytes)
    {
        var dec = NdfBinaryContainer.Decompress(cndfBytes);
        var classes = ReadChunkStrings(dec, "CLAS", 400);
        var props = ReadChunkStrings(dec, "PROP", 400);
        var strings = ReadChunkStrings(dec, "STRG", 400);

        return new BinaryNdfInspectReport(
            dec.LogicalBytes.Length,
            dec.TocOffset,
            dec.Chunks.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList(),
            classes,
            props,
            strings);
    }

    /// <summary>
    /// Compares two compiled EUG0/CNDF databases against a vanilla baseline (when available).
    /// - If only one mod diverged from vanilla, selects that mod's database automatically.
    /// - Otherwise runs an object-level semantic merge.
    /// - If the semantic merge fails, the primary file is kept unchanged and the lost secondary changes
    ///   are reported as a conflict (raw chunks are never spliced between files).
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
            return new BinaryNdfMergeSummary(false, primaryBytes, 0, [], notes);
        }

        if (vanillaBytes is not null)
        {
            if (primaryBytes.AsSpan().SequenceEqual(vanillaBytes))
            {
                notes.Add($"{primaryMod} matches vanilla — keeping real changes from {secondaryMod}.");
                return new BinaryNdfMergeSummary(true, secondaryBytes, 0, [], notes);
            }

            if (secondaryBytes.AsSpan().SequenceEqual(vanillaBytes))
            {
                notes.Add($"{secondaryMod} matches vanilla — keeping real changes from {primaryMod}.");
                return new BinaryNdfMergeSummary(true, primaryBytes, 0, [], notes);
            }
        }

        // Perform full object-, property-, map-, and list-level 3-way semantic binary NDF merge!
        try
        {
            var vanDb = vanillaBytes is not null && NdfBinaryContainer.IsBinaryNdf(vanillaBytes)
                ? NdfBinaryDatabase.Load(vanillaBytes)
                : null;
            var priDb = NdfBinaryDatabase.Load(primaryBytes);
            var secDb = NdfBinaryDatabase.Load(secondaryBytes);

            var semantic = NdfBinarySemanticMerger.Merge(
                vanDb,
                [new BinaryNdfVariant(primaryMod, priDb), new BinaryNdfVariant(secondaryMod, secDb)]);

            var compiled = semantic.Database.Save();
            notes.Add($"Semantic binary NDF merge: {semantic.ChangedObjects} object(s) merged across [{string.Join(", ", semantic.ChangedByMods)}] with {semantic.Conflicts.Count} conflict(s).");
            if (semantic.ReorderedPools.Count > 0)
            {
                notes.Add($"Settled TPoolModel Required-first ordering on {semantic.ReorderedPools.Count} pool(s).");
            }
            foreach (var c in semantic.Conflicts.Take(10))
            {
                notes.Add($"Conflict at {c.Path}: {c.WinnerMod} ({c.WinnerValue}) overrode {string.Join(", ", c.OverriddenMods)}.");
            }

            var differingTags = semantic.Conflicts.Count > 0 ? new List<string> { "OBJE" } : new List<string>();
            return new BinaryNdfMergeSummary(true, compiled, 9, differingTags, notes);
        }
        catch (Exception ex)
        {
            notes.Add($"Semantic binary NDF merge fell back to chunk inspection ({ex.Message}).");
        }

        var pri = NdfBinaryContainer.Decompress(primaryBytes);
        var sec = NdfBinaryContainer.Decompress(secondaryBytes);

        var shared = pri.Chunks.Keys.Intersect(sec.Chunks.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var differing = new List<string>();

        foreach(var tag in pri.Chunks.Keys.Union(sec.Chunks.Keys).Except(shared))
        {
            differing.Add(tag);
            notes.Add($"Chunk {tag} is missing in one input. Keeping the primary layout.");
        }
        foreach (var tag in shared)
        {
            var pSpan = GetChunkSpan(pri, tag);
            var sSpan = GetChunkSpan(sec, tag);
            if (!pSpan.SequenceEqual(sSpan))
            {
                differing.Add(tag);
            }
        }

        // Never splice raw chunks between compiled files: chunks reference each other by index
        // (strings, classes, objects), so a spliced file can load yet silently mean something else.
        // When the semantic merge cannot run, keep the primary file intact and report the conflict.
        // Reaching here means both inputs differ from each other and from vanilla, so the secondary's changes are lost.
        notes.Add($"CONFLICT: semantic merge failed, so changes from {secondaryMod} in this compiled file were NOT merged; {primaryMod} is kept unchanged.");

        notes.Add(differing.Count == 0
            ? $"Logical chunks match between {primaryMod} and {secondaryMod}; keeping {primaryMod}."
            : $"Both {primaryMod} and {secondaryMod} modified compiled NDF chunks [{string.Join(", ", differing)}] — {primaryMod} wins by priority.");

        return new BinaryNdfMergeSummary(false, primaryBytes, shared.Count, differing, notes);
    }

    private static ReadOnlySpan<byte> GetChunkSpan(DecompressedNdfBinary dec, string tag)
    {
        var c = dec.Chunks[tag];
        return dec.LogicalBytes.AsSpan((int)c.Offset, (int)c.Size);
    }

    private static List<string> ReadChunkStrings(DecompressedNdfBinary dec, string tag, int maxCount)
    {
        var output = new List<string>();
        if (!dec.Chunks.TryGetValue(tag, out var chunk)) return output;
        if (chunk.Offset < 0 || chunk.Offset + chunk.Size > dec.LogicalBytes.Length) return output;

        var end = (int)(chunk.Offset + chunk.Size);
        var pos = (int)chunk.Offset;
        while (pos + 4 <= end && output.Count < maxCount)
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(dec.LogicalBytes.AsSpan(pos, 4));
            pos += 4;
            if (len <= 0 || len > 512 || pos + len > end) break;
            var s = Encoding.UTF8.GetString(dec.LogicalBytes, pos, len);
            if (s.All(c => !char.IsControl(c)))
            {
                output.Add(s);
            }
            pos += len;
        }
        return output;
    }
}
