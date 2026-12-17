namespace WarnoStudio.Ndf;

/// <summary>One region of a 3-way sequence alignment: either all three versions agree (stable) or at least one changed.</summary>
public sealed record SequenceHunk<T>(bool Stable, IReadOnlyList<T> Base, IReadOnlyList<T> Primary, IReadOnlyList<T> Secondary);

/// <summary>
/// Line-by-line / item-by-item 3-way merge (diff3), the same approach git uses for text files.
/// Works on any sequence: lines of a text file, items of an NDF list, unnamed objects of a compiled database.
/// Both mods' changes are kept; when both insert at the same place, both insertions are kept (primary first);
/// only regions that both mods changed differently are conflicts, and those go to the primary (higher priority).
/// </summary>
public static class SequenceMerge
{
    /// <summary>Edit distance beyond which alignment is abandoned (keeps memory bounded on unrelated inputs).</summary>
    public const int MaxEditDistance = 20000;

    /// <summary>
    /// Merges three versions. <paramref name="mergeItem"/> is asked to merge an item that both mods changed in place
    /// (same position, same count); it returns the merged item, or null when the change can't be combined.
    /// <paramref name="onConflict"/> receives every region that is resolved in the primary's favour.
    /// Returns null only when the versions are too different to align.
    /// </summary>
    public static List<T>? Merge<T>(
        IReadOnlyList<T> original,
        IReadOnlyList<T> primary,
        IReadOnlyList<T> secondary,
        Func<T, T, bool> equals,
        Func<T, T, T, T?>? mergeItem,
        Action<SequenceHunk<T>>? onConflict)
    {
        var hunks = Hunks(original, primary, secondary, equals);
        if (hunks is null) return null;
        var result = new List<T>(primary.Count + secondary.Count);
        foreach (var hunk in hunks)
        {
            if (hunk.Stable) { result.AddRange(hunk.Primary); continue; }
            var primaryKept = SameSequence(hunk.Base, hunk.Primary, equals);
            var secondaryKept = SameSequence(hunk.Base, hunk.Secondary, equals);
            if (primaryKept) { result.AddRange(hunk.Secondary); continue; }
            if (secondaryKept || SameSequence(hunk.Primary, hunk.Secondary, equals)) { result.AddRange(hunk.Primary); continue; }
            if (hunk.Base.Count == 0)
            {
                // Both inserted at the same place: keep both (primary first), without duplicating shared items.
                result.AddRange(hunk.Primary);
                result.AddRange(hunk.Secondary.Where(s => !hunk.Primary.Any(p => equals(p, s))));
                continue;
            }
            if (mergeItem is not null && hunk.Primary.Count == hunk.Base.Count && hunk.Secondary.Count == hunk.Base.Count)
            {
                for (int i = 0; i < hunk.Base.Count; i++)
                {
                    var o = hunk.Base[i]; var a = hunk.Primary[i]; var b = hunk.Secondary[i];
                    if (equals(o, b) || equals(a, b)) { result.Add(a); continue; }
                    if (equals(o, a)) { result.Add(b); continue; }
                    var merged = mergeItem(o, a, b);
                    if (merged is null)
                    {
                        onConflict?.Invoke(new SequenceHunk<T>(false, [o], [a], [b]));
                        result.Add(a);
                    }
                    else result.Add(merged);
                }
                continue;
            }
            onConflict?.Invoke(hunk);
            result.AddRange(hunk.Primary);
        }
        return result;
    }

    /// <summary>Line-based 3-way merge of plain text files (keeps the primary's line endings).</summary>
    public static (string Text, int Conflicts)? MergeLines(string original, string primary, string secondary)
    {
        if (primary == original || primary == secondary) return (secondary, 0);
        if (secondary == original) return (primary, 0);
        var nl = primary.Contains("\r\n") ? "\r\n" : "\n";
        static string[] Lines(string s) => s.Replace("\r\n", "\n").Split('\n');
        var conflicts = 0;
        var merged = Merge(Lines(original), Lines(primary), Lines(secondary), string.Equals, null, _ => conflicts++);
        return merged is null ? null : (string.Join(nl, merged), conflicts);
    }

    /// <summary>Aligns three versions into stable and changed regions (diff3).</summary>
    public static List<SequenceHunk<T>>? Hunks<T>(IReadOnlyList<T> o, IReadOnlyList<T> a, IReadOnlyList<T> b, Func<T, T, bool> equals)
    {
        var toA = MatchMap(o, a, equals);
        var toB = MatchMap(o, b, equals);
        if (toA is null || toB is null) return null;
        var hunks = new List<SequenceHunk<T>>();
        int io = 0, ia = 0, ib = 0;
        while (true)
        {
            int run = 0;
            while (io + run < o.Count && toA[io + run] == ia + run && toB[io + run] == ib + run) run++;
            if (run > 0)
            {
                hunks.Add(new(true, Slice(o, io, run), Slice(a, ia, run), Slice(b, ib, run)));
                io += run; ia += run; ib += run;
                continue;
            }
            int next = io;
            while (next < o.Count && !(toA[next] >= ia && toB[next] >= ib)) next++;
            int endA = next < o.Count ? toA[next] : a.Count;
            int endB = next < o.Count ? toB[next] : b.Count;
            if (next > io || endA > ia || endB > ib)
                hunks.Add(new(false, Slice(o, io, next - io), Slice(a, ia, endA - ia), Slice(b, ib, endB - ib)));
            if (next >= o.Count) break;
            io = next; ia = endA; ib = endB;
        }
        return hunks;
    }

    private static bool SameSequence<T>(IReadOnlyList<T> x, IReadOnlyList<T> y, Func<T, T, bool> equals)
    {
        if (x.Count != y.Count) return false;
        for (int i = 0; i < x.Count; i++) if (!equals(x[i], y[i])) return false;
        return true;
    }

    private static IReadOnlyList<T> Slice<T>(IReadOnlyList<T> list, int start, int count)
    {
        var slice = new T[count];
        for (int i = 0; i < count; i++) slice[i] = list[start + i];
        return slice;
    }

    /// <summary>For each index of <paramref name="from"/>, the matched index in <paramref name="to"/> or -1 (Myers diff).</summary>
    private static int[]? MatchMap<T>(IReadOnlyList<T> from, IReadOnlyList<T> to, Func<T, T, bool> equals)
    {
        var map = new int[from.Count];
        Array.Fill(map, -1);
        int pre = 0;
        while (pre < from.Count && pre < to.Count && equals(from[pre], to[pre])) { map[pre] = pre; pre++; }
        int suf = 0;
        while (suf < from.Count - pre && suf < to.Count - pre && equals(from[from.Count - 1 - suf], to[to.Count - 1 - suf]))
        {
            map[from.Count - 1 - suf] = to.Count - 1 - suf;
            suf++;
        }
        int n = from.Count - pre - suf, m = to.Count - pre - suf;
        if (n == 0 || m == 0) return map;

        int max = n + m, offset = max + 1;
        var v = new int[2 * max + 3];
        var trace = new List<int[]>();
        int final = -1;
        for (int d = 0; d <= max && d <= MaxEditDistance; d++)
        {
            var snapshot = new int[2 * d + 1];
            Array.Copy(v, offset - d, snapshot, 0, 2 * d + 1);
            trace.Add(snapshot);
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                int y = x - k;
                while (x < n && y < m && equals(from[pre + x], to[pre + y])) { x++; y++; }
                v[offset + k] = x;
                if (x >= n && y >= m) { final = d; break; }
            }
            if (final >= 0) break;
        }
        if (final < 0) return null;

        int cx = n, cy = m;
        for (int d = final; d > 0; d--)
        {
            var prev = trace[d];
            int k = cx - cy;
            int Get(int kk) => prev[kk + d];
            int prevK = k == -d || (k != d && Get(k - 1) < Get(k + 1)) ? k + 1 : k - 1;
            int prevX = Get(prevK), prevY = prevX - prevK;
            while (cx > prevX && cy > prevY) { cx--; cy--; map[pre + cx] = pre + cy; }
            cx = prevX; cy = prevY;
        }
        while (cx > 0 && cy > 0) { cx--; cy--; map[pre + cx] = pre + cy; }
        return map;
    }
}
