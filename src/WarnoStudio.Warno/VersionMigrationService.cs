using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

/// <summary>
/// Learns schema changes between two WARNO vanilla revisions (removed properties,
/// companion-conditional removals like ProjectileSpeedGRU on missile ammo, and class renames)
/// directly from Data\PC\&lt;rev&gt; compiled archives, and applies them during mod rebasing.
/// </summary>
public sealed class VersionMigrationService
{
    private const int MinCompanions = 10;

    private readonly Dictionary<string, HashSet<string>> _removed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, HashSet<string>>> _removedWith = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _classRenames = new(StringComparer.Ordinal);

    public bool IsEmpty => _removed.Count == 0 && _removedWith.Count == 0 && _classRenames.Count == 0;

    private sealed class ClassUsage
    {
        public Dictionary<string, HashSet<string>> Properties { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, HashSet<string>>> Always { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, HashSet<string>>> Ever { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Dictionary<string, int>> Count { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ExportClasses { get; } = new(StringComparer.Ordinal);
    }

    public static VersionMigrationService Learn(string oldArchivePath, string newArchivePath)
    {
        var before = ScanArchive(oldArchivePath);
        var after = ScanArchive(newArchivePath);
        return new VersionMigrationService(before, after);
    }

    private VersionMigrationService(ClassUsage before, ClassUsage after)
    {
        // 1. Properties removed unconditionally from a class
        foreach (var (cls, oldProps) in before.Properties)
        {
            if (!after.Properties.TryGetValue(cls, out var nowProps)) continue;
            foreach (var prop in oldProps)
            {
                if (!nowProps.Contains(prop))
                {
                    if (!_removed.TryGetValue(cls, out var set)) _removed[cls] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(prop);
                }
            }
        }

        // 2. Properties removed conditionally when a companion property is set (e.g. ProjectileSpeedGRU when MissileDescriptor is set)
        foreach (var (cls, companions) in before.Always)
        {
            if (!after.Properties.TryGetValue(cls, out var nowProps)) continue;
            if (!after.Count.TryGetValue(cls, out var afterCounts)) continue;
            if (!after.Ever.TryGetValue(cls, out var afterEver)) continue;

            foreach (var (q, alwaysWithQ) in companions)
            {
                if (before.Count[cls][q] < MinCompanions) continue;
                if (!afterCounts.TryGetValue(q, out var nowCount) || nowCount < MinCompanions) continue;
                var nowWithQ = afterEver[q];

                foreach (var prop in alwaysWithQ)
                {
                    if (prop == q || !nowProps.Contains(prop) || nowWithQ.Contains(prop)) continue;
                    if (!_removedWith.TryGetValue(cls, out var byComp)) _removedWith[cls] = byComp = new(StringComparer.Ordinal);
                    if (!byComp.TryGetValue(q, out var set)) byComp[q] = set = new(StringComparer.Ordinal);
                    set.Add(prop);
                }
            }
        }

        // 3. Class renames (same export path changed class and old class no longer exists)
        var renameVotes = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var (exportPath, newCls) in after.ExportClasses)
        {
            if (!before.ExportClasses.TryGetValue(exportPath, out var oldCls) || oldCls == newCls) continue;
            if (after.Properties.ContainsKey(oldCls) || before.Properties.ContainsKey(newCls)) continue;
            if (!renameVotes.TryGetValue(oldCls, out var votes)) renameVotes[oldCls] = votes = new(StringComparer.Ordinal);
            votes[newCls] = votes.GetValueOrDefault(newCls) + 1;
        }
        foreach (var (oldCls, votes) in renameVotes)
        {
            var top = votes.OrderByDescending(kv => kv.Value).First();
            var total = votes.Values.Sum();
            if (top.Value * 10 >= total * 9)
            {
                _classRenames[oldCls] = top.Key;
            }
        }
    }

    public NdfBinaryDatabase Migrate(NdfBinaryDatabase db, HashSet<string> droppedNotes)
    {
        if (IsEmpty) return db;

        var rewriter = new NdfBinaryRewrite(afterObject: obj =>
        {
            var className = _classRenames.TryGetValue(obj.ClassName, out var renamed) ? renamed : obj.ClassName;
            _removed.TryGetValue(className, out var gone);
            HashSet<string>? goneWith = null;
            if (_removedWith.TryGetValue(className, out var pairs))
            {
                foreach (var f in obj.Fields)
                {
                    if (pairs.TryGetValue(f.Key, out var blocked))
                    {
                        goneWith ??= new HashSet<string>(StringComparer.Ordinal);
                        goneWith.UnionWith(blocked);
                    }
                }
            }

            if (className == obj.ClassName && gone is null && goneWith is null) return obj;

            var kept = new List<KeyValuePair<string, NdfBinaryValue>>(obj.Fields.Count);
            bool changed = className != obj.ClassName;
            foreach (var f in obj.Fields)
            {
                if ((gone is not null && gone.Contains(f.Key)) || (goneWith is not null && goneWith.Contains(f.Key)))
                {
                    droppedNotes.Add($"{className}.{f.Key}");
                    changed = true;
                    continue;
                }
                kept.Add(f);
            }

            return changed ? new NdfBinaryValue.Obj(className, kept, obj.Origin) : obj;
        });

        return rewriter.Apply(db);
    }

    private static ClassUsage ScanArchive(string archivePath)
    {
        var usage = new ClassUsage();
        var archive = new EdatArchive(archivePath);
        var visited = new HashSet<NdfBinaryValue.Obj>(ReferenceEqualityComparer.Instance);

        foreach (var entry in archive.Entries.Values)
        {
            if (!entry.Path.EndsWith(".txn", StringComparison.OrdinalIgnoreCase) &&
                !entry.Path.EndsWith(".ndfbin", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var bytes = archive.ReadEntry(entry);
                if (!NdfBinaryContainer.IsBinaryNdf(bytes)) continue;
                var db = NdfBinaryDatabase.Load(bytes);
                foreach (var top in db.TopLevel)
                {
                    if (top.ExportPath is not null) usage.ExportClasses[top.ExportPath] = top.Value.ClassName;
                    Walk(top.Value, usage, visited);
                }
            }
            catch
            {
                // Skip unreadable/non-NDF entries cleanly
            }
        }

        return usage;
    }

    private static void Walk(NdfBinaryValue value, ClassUsage usage, HashSet<NdfBinaryValue.Obj> visited)
    {
        switch (value)
        {
            case NdfBinaryValue.Obj obj:
                if (!visited.Add(obj)) return;
                RecordObject(obj, usage);
                foreach (var f in obj.Fields) Walk(f.Value, usage, visited);
                break;
            case NdfBinaryValue.ListV list:
                foreach (var item in list.Items) Walk(item, usage, visited);
                break;
            case NdfBinaryValue.MapV map:
                foreach (var e in map.Entries) { Walk(e.Key, usage, visited); Walk(e.Value, usage, visited); }
                break;
            case NdfBinaryValue.Pair pair:
                Walk(pair.First, usage, visited);
                Walk(pair.Second, usage, visited);
                break;
        }
    }

    private static void RecordObject(NdfBinaryValue.Obj obj, ClassUsage usage)
    {
        var cls = obj.ClassName;
        if (!usage.Properties.TryGetValue(cls, out var props)) usage.Properties[cls] = props = new(StringComparer.Ordinal);
        if (!usage.Always.TryGetValue(cls, out var always)) usage.Always[cls] = always = new(StringComparer.Ordinal);
        if (!usage.Ever.TryGetValue(cls, out var ever)) usage.Ever[cls] = ever = new(StringComparer.Ordinal);
        if (!usage.Count.TryGetValue(cls, out var count)) usage.Count[cls] = count = new(StringComparer.Ordinal);

        var fieldNames = obj.Fields.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var name in fieldNames)
        {
            props.Add(name);
            count[name] = count.GetValueOrDefault(name) + 1;
            if (!always.TryGetValue(name, out var alw))
            {
                always[name] = new HashSet<string>(fieldNames, StringComparer.Ordinal);
            }
            else
            {
                alw.IntersectWith(fieldNames);
            }

            if (!ever.TryGetValue(name, out var ev))
            {
                ever[name] = new HashSet<string>(fieldNames, StringComparer.Ordinal);
            }
            else
            {
                ev.UnionWith(fieldNames);
            }
        }
    }
}
