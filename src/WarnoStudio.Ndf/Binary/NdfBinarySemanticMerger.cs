namespace WarnoStudio.Ndf.Binary;

public sealed record BinaryNdfVariant(string ModName, NdfBinaryDatabase Database);

public sealed record BinaryNdfConflict(
    string Path,
    string WinnerMod,
    IReadOnlyList<string> OverriddenMods,
    string WinnerValue);

public sealed record BinaryNdfSemanticMergeResult(
    NdfBinaryDatabase Database,
    IReadOnlyList<BinaryNdfConflict> Conflicts,
    IReadOnlyList<string> ChangedByMods,
    int ChangedObjects,
    IReadOnlyList<string> ReorderedPools);

/// <summary>
/// Full object-, property-, map-, and list-level 3-way N-mod semantic merger for compiled
/// WARNO binary NDF databases (.ndfbin / .txn).
/// </summary>
public sealed class NdfBinarySemanticMerger
{
    private static readonly string[] IdentityFields = ["_ShortDatabaseName", "Name", "DescriptorId"];

    private readonly List<BinaryNdfConflict> _conflicts = [];
    private readonly HashSet<string> _changedBy = new(StringComparer.OrdinalIgnoreCase);
    private int _changedObjects;

    public static BinaryNdfSemanticMergeResult Merge(
        NdfBinaryDatabase? vanilla,
        IReadOnlyList<BinaryNdfVariant> variants)
    {
        if (variants.Count == 0)
            throw new ArgumentException("At least one variant is required to merge.", nameof(variants));

        var merger = new NdfBinarySemanticMerger();
        var merged = merger.MergeCore(vanilla, variants);
        var (settled, reordered) = NdfBinaryPoolOrder.Settle(merged);

        return new BinaryNdfSemanticMergeResult(
            settled,
            merger._conflicts,
            merger._changedBy.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList(),
            merger._changedObjects,
            reordered);
    }

    private NdfBinaryDatabase MergeCore(NdfBinaryDatabase? vanilla, IReadOnlyList<BinaryNdfVariant> variants)
    {
        // Merge property owner tables (vanilla first, then lower priority to higher priority so primary wins)
        var owners = new Dictionary<NdfBinaryPropKey, string>();
        if (vanilla is not null)
        {
            foreach (var kv in vanilla.PropertyOwners) owners[kv.Key] = kv.Value;
        }
        for (int i = variants.Count - 1; i >= 0; i--)
        {
            foreach (var kv in variants[i].Database.PropertyOwners) owners[kv.Key] = kv.Value;
        }

        var vanillaExports = IndexExports(vanilla);
        var variantExports = variants.Select(v => IndexExports(v.Database)).ToList();

        // Collect all export paths in declaration order (vanilla order first, then each variant's new exports)
        var exportOrder = new List<string>();
        var seenExports = new HashSet<string>(StringComparer.Ordinal);
        if (vanilla is not null)
        {
            foreach (var t in vanilla.TopLevel)
            {
                if (t.ExportPath is not null && seenExports.Add(t.ExportPath)) exportOrder.Add(t.ExportPath);
            }
        }
        foreach (var v in variants)
        {
            foreach (var t in v.Database.TopLevel)
            {
                if (t.ExportPath is not null && seenExports.Add(t.ExportPath)) exportOrder.Add(t.ExportPath);
            }
        }

        // Unnamed top-level objects have no key, so align them item by item (diff3) instead of by position:
        // an object one mod inserts no longer shifts every later object onto the wrong partner.
        var vanAnon = vanilla?.TopLevel.Where(t => t.ExportPath is null).Select(t => t.Value).ToList() ?? [];
        var anonMerged = FoldSequences(
            "<anon>",
            vanAnon,
            variants.Select(v => (v.ModName, (IReadOnlyList<NdfBinaryValue.Obj>)v.Database.TopLevel
                .Where(t => t.ExportPath is null).Select(t => t.Value).ToList())).ToList(),
            (o, x, y, modX, modY) => MergeTopLevelObject("<anon>", o, [(modX, x), (modY, y)]) ?? x);
        var topLevel = anonMerged.Select(o => new NdfBinaryTopLevel(null, o)).ToList();

        var mergedExports = new Dictionary<string, NdfBinaryValue.Obj>(StringComparer.Ordinal);
        foreach (var path in exportOrder)
        {
            vanillaExports.TryGetValue(path, out var vanObj);
            var modValues = new List<(string Mod, NdfBinaryValue.Obj? Obj)>(variants.Count);
            for (int i = 0; i < variants.Count; i++)
            {
                variantExports[i].TryGetValue(path, out var modObj);
                modValues.Add((variants[i].ModName, modObj));
            }

            var mergedObj = MergeTopLevelObject(path, vanObj, modValues);
            if (mergedObj is not null) mergedExports[path] = mergedObj;
        }

        // One side deleting an export that the merged result still uses (a game patch removes a weapon a mod's unit
        // still fires) would leave a dangling reference: keep the definition, from the highest-priority side that has it.
        var pending = new Queue<NdfBinaryValue>(topLevel.Select(t => (NdfBinaryValue)t.Value).Concat(mergedExports.Values));
        var seen = new HashSet<NdfBinaryValue>(ReferenceEqualityComparer.Instance);
        while (pending.Count > 0)
        {
            var value = pending.Dequeue();
            switch (value)
            {
                case NdfBinaryValue.ExportRef er when !mergedExports.ContainsKey(er.Path):
                {
                    var restoredFrom = variants.Select((v, i) => (v.ModName, Obj: variantExports[i].GetValueOrDefault(er.Path)))
                        .FirstOrDefault(x => x.Obj is not null);
                    var restored = restoredFrom.Obj ?? vanillaExports.GetValueOrDefault(er.Path);
                    if (restored is null) break; // missing everywhere: nothing to restore
                    mergedExports[er.Path] = restored;
                    _conflicts.Add(new BinaryNdfConflict(er.Path, restoredFrom.ModName ?? "vanilla", [],
                        "kept: removed by one side but still referenced"));
                    pending.Enqueue(restored);
                    break;
                }
                case NdfBinaryValue.Obj obj when seen.Add(obj):
                    foreach (var f in obj.Fields) pending.Enqueue(f.Value);
                    break;
                case NdfBinaryValue.ListV list:
                    foreach (var item in list.Items) pending.Enqueue(item);
                    break;
                case NdfBinaryValue.MapV map:
                    foreach (var e in map.Entries) { pending.Enqueue(e.Key); pending.Enqueue(e.Value); }
                    break;
                case NdfBinaryValue.Pair pair:
                    pending.Enqueue(pair.First);
                    pending.Enqueue(pair.Second);
                    break;
            }
        }

        foreach (var path in exportOrder)
        {
            if (mergedExports.TryGetValue(path, out var obj)) topLevel.Add(new NdfBinaryTopLevel(path, obj));
        }

        return new NdfBinaryDatabase(topLevel, owners);
    }

    private static Dictionary<string, NdfBinaryValue.Obj> IndexExports(NdfBinaryDatabase? db)
    {
        var map = new Dictionary<string, NdfBinaryValue.Obj>(StringComparer.Ordinal);
        if (db is null) return map;
        foreach (var t in db.TopLevel)
        {
            if (t.ExportPath is not null) map[t.ExportPath] = t.Value;
        }
        return map;
    }

    private NdfBinaryValue.Obj? MergeTopLevelObject(
        string path,
        NdfBinaryValue.Obj? vanilla,
        List<(string Mod, NdfBinaryValue.Obj? Obj)> variants)
    {
        // Identify which mods actually diverged from vanilla
        var changed = new List<(string Mod, NdfBinaryValue.Obj? Obj)>();
        foreach (var (mod, obj) in variants)
        {
            if (!NdfBinaryValue.Same(vanilla, obj))
            {
                changed.Add((mod, obj));
            }
        }

        if (changed.Count == 0) return vanilla;
        if (changed.Count == 1)
        {
            _changedBy.Add(changed[0].Mod);
            _changedObjects++;
            return changed[0].Obj;
        }

        // If all changed mods agree on the exact same value, no conflict
        if (changed.Skip(1).All(c => NdfBinaryValue.Same(changed[0].Obj, c.Obj)))
        {
            foreach (var c in changed) _changedBy.Add(c.Mod);
            _changedObjects++;
            return changed[0].Obj;
        }

        // If all changed mods still have an Obj of the same class, merge field-by-field!
        var nonNull = changed.Where(c => c.Obj is not null).ToList();
        if (nonNull.Count == changed.Count &&
            (vanilla is null || nonNull.All(c => c.Obj!.ClassName == vanilla.ClassName)) &&
            nonNull.All(c => c.Obj!.ClassName == nonNull[0].Obj!.ClassName))
        {
            foreach (var c in changed) _changedBy.Add(c.Mod);
            _changedObjects++;
            return MergeObjects(path, vanilla, nonNull.Select(c => (c.Mod, c.Obj!)).ToList());
        }

        // Otherwise, highest-priority mod wins and record conflict
        var winner = changed[0];
        var losers = changed.Skip(1)
            .Where(c => !NdfBinaryValue.Same(winner.Obj, c.Obj))
            .Select(c => c.Mod)
            .ToList();
        if (losers.Count > 0)
        {
            _conflicts.Add(new BinaryNdfConflict(path, winner.Mod, losers, winner.Obj?.Describe() ?? "<deleted>"));
        }
        _changedBy.Add(winner.Mod);
        _changedObjects++;
        return winner.Obj;
    }

    private NdfBinaryValue.Obj MergeObjects(
        string path,
        NdfBinaryValue.Obj? vanilla,
        List<(string Mod, NdfBinaryValue.Obj Obj)> variants)
    {
        var fieldOrder = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (vanilla is not null)
        {
            foreach (var f in vanilla.Fields)
                if (seen.Add(f.Key)) fieldOrder.Add(f.Key);
        }
        foreach (var (_, obj) in variants)
        {
            foreach (var f in obj.Fields)
                if (seen.Add(f.Key)) fieldOrder.Add(f.Key);
        }

        var mergedFields = new List<KeyValuePair<string, NdfBinaryValue>>(fieldOrder.Count);
        foreach (var fieldName in fieldOrder)
        {
            var vanVal = vanilla?.Get(fieldName);
            var modVals = variants.Select(v => (v.Mod, v.Obj.Get(fieldName))).ToList();
            var mergedVal = MergeValue($"{path}.{fieldName}", vanVal, modVals);
            if (mergedVal is not null)
            {
                mergedFields.Add(new KeyValuePair<string, NdfBinaryValue>(fieldName, mergedVal));
            }
        }

        return new NdfBinaryValue.Obj(variants[0].Obj.ClassName, mergedFields, variants[0].Obj.Origin ?? vanilla?.Origin);
    }

    private NdfBinaryValue? MergeValue(
        string path,
        NdfBinaryValue? vanilla,
        List<(string Mod, NdfBinaryValue? Value)> variants)
    {
        var changed = variants.Where(v => !NdfBinaryValue.Same(vanilla, v.Value)).ToList();
        if (changed.Count == 0) return vanilla;
        if (changed.Count == 1) return changed[0].Value;
        if (changed.Skip(1).All(c => NdfBinaryValue.Same(changed[0].Value, c.Value))) return changed[0].Value;

        // Recursive object merge
        if (changed.All(c => c.Value is NdfBinaryValue.Obj) &&
            (vanilla is null or NdfBinaryValue.Obj))
        {
            var cls = ((NdfBinaryValue.Obj)changed[0].Value!).ClassName;
            if (changed.All(c => ((NdfBinaryValue.Obj)c.Value!).ClassName == cls) &&
                (vanilla is null || ((NdfBinaryValue.Obj)vanilla).ClassName == cls))
            {
                return MergeObjects(path, vanilla as NdfBinaryValue.Obj,
                    changed.Select(c => (c.Mod, (NdfBinaryValue.Obj)c.Value!)).ToList());
            }
        }

        // Map merge by key
        if (changed.All(c => c.Value is NdfBinaryValue.MapV) &&
            (vanilla is null or NdfBinaryValue.MapV))
        {
            return MergeMaps(path, vanilla as NdfBinaryValue.MapV,
                changed.Select(c => (c.Mod, (NdfBinaryValue.MapV)c.Value!)).ToList());
        }

        // List merge (by object identity, set-like delta, or positional)
        if (changed.All(c => c.Value is NdfBinaryValue.ListV) &&
            (vanilla is null or NdfBinaryValue.ListV))
        {
            return MergeLists(path, vanilla as NdfBinaryValue.ListV,
                changed.Select(c => (c.Mod, (NdfBinaryValue.ListV)c.Value!)).ToList());
        }

        // Conflict: highest priority wins
        var winner = changed[0];
        var losers = changed.Skip(1)
            .Where(c => !NdfBinaryValue.Same(winner.Value, c.Value))
            .Select(c => c.Mod)
            .ToList();
        if (losers.Count > 0)
        {
            _conflicts.Add(new BinaryNdfConflict(path, winner.Mod, losers, winner.Value?.Describe() ?? "<removed>"));
        }
        return winner.Value;
    }

    private NdfBinaryValue.MapV MergeMaps(
        string path,
        NdfBinaryValue.MapV? vanilla,
        List<(string Mod, NdfBinaryValue.MapV Map)> variants)
    {
        var keyOrder = new List<NdfBinaryValue>();
        var seen = new HashSet<NdfBinaryValue>();
        var vanDict = new Dictionary<NdfBinaryValue, NdfBinaryValue>();
        if (vanilla is not null)
        {
            foreach (var e in vanilla.Entries)
            {
                if (seen.Add(e.Key)) keyOrder.Add(e.Key);
                vanDict[e.Key] = e.Value;
            }
        }

        var modDicts = new List<Dictionary<NdfBinaryValue, NdfBinaryValue>>(variants.Count);
        foreach (var (_, map) in variants)
        {
            var dict = new Dictionary<NdfBinaryValue, NdfBinaryValue>();
            foreach (var e in map.Entries)
            {
                if (seen.Add(e.Key)) keyOrder.Add(e.Key);
                dict[e.Key] = e.Value;
            }
            modDicts.Add(dict);
        }

        var entries = new List<KeyValuePair<NdfBinaryValue, NdfBinaryValue>>(keyOrder.Count);
        foreach (var key in keyOrder)
        {
            vanDict.TryGetValue(key, out var vanVal);
            var vals = new List<(string Mod, NdfBinaryValue? Value)>(variants.Count);
            for (int i = 0; i < variants.Count; i++)
            {
                modDicts[i].TryGetValue(key, out var mv);
                vals.Add((variants[i].Mod, mv));
            }
            var merged = MergeValue($"{path}[{key.Describe()}]", vanVal, vals);
            if (merged is not null)
            {
                entries.Add(new KeyValuePair<NdfBinaryValue, NdfBinaryValue>(key, merged));
            }
        }

        return new NdfBinaryValue.MapV(entries);
    }

    private NdfBinaryValue.ListV MergeLists(
        string path,
        NdfBinaryValue.ListV? vanilla,
        List<(string Mod, NdfBinaryValue.ListV List)> variants)
    {
        // Strategy 1: If all elements are Obj with a stable identity field (DescriptorId / Name / _ShortDatabaseName), merge by key!
        if (TryKeyListByIdentity(vanilla, variants, out var keyedResult))
        {
            return keyedResult;
        }

        // Strategy 1b: modules and other object lists keyed by class name when each class appears once per list.
        if (TryKeyList(vanilla, variants, o => o.ClassName, "class", out var classResult))
        {
            return classResult;
        }

        // Strategy 2: If all variants kept the exact same length as vanilla, merge position-by-position
        if (vanilla is not null && variants.All(v => v.List.Items.Count == vanilla.Items.Count))
        {
            var items = new List<NdfBinaryValue>(vanilla.Items.Count);
            for (int i = 0; i < vanilla.Items.Count; i++)
            {
                var idx = i;
                var vals = variants.Select(v => (v.Mod, (NdfBinaryValue?)v.List.Items[idx])).ToList();
                var merged = MergeValue($"{path}[{i}]", vanilla.Items[i], vals);
                if (merged is not null) items.Add(merged);
            }
            return new NdfBinaryValue.ListV(items);
        }

        // Strategy 3: Set-like list of unique items (e.g., TagSet, unit lists, module export refs): combine additions & removals
        if (vanilla is not null &&
            HasUniqueItems(vanilla.Items) &&
            variants.All(v => HasUniqueItems(v.List.Items)))
        {
            var vanSet = new HashSet<NdfBinaryValue>(vanilla.Items);
            var removed = new HashSet<NdfBinaryValue>();
            var added = new List<NdfBinaryValue>();
            var addedSet = new HashSet<NdfBinaryValue>();

            foreach (var (_, list) in variants)
            {
                var curSet = new HashSet<NdfBinaryValue>(list.Items);
                foreach (var vItem in vanilla.Items)
                {
                    if (!curSet.Contains(vItem)) removed.Add(vItem);
                }
                foreach (var item in list.Items)
                {
                    if (!vanSet.Contains(item) && addedSet.Add(item)) added.Add(item);
                }
            }

            var merged = new List<NdfBinaryValue>();
            foreach (var vItem in vanilla.Items)
            {
                if (!removed.Contains(vItem)) merged.Add(vItem);
            }
            merged.AddRange(added);
            return new NdfBinaryValue.ListV(merged);
        }

        // Strategy 4: item-by-item (diff3) merge, keeping every mod's insertions, removals and edits;
        // only items that two mods changed differently go to the higher-priority mod.
        if (vanilla is not null)
        {
            var items = FoldSequences(
                path,
                vanilla.Items,
                variants.Select(v => (v.Mod, v.List.Items)).ToList(),
                (o, x, y, modX, modY) => MergeValue(path, o, [(modX, x), (modY, y)]) ?? x);
            return new NdfBinaryValue.ListV(items);
        }

        // Fallback: primary list wins, record conflict
        var winner = variants[0];
        var losers = variants.Skip(1)
            .Where(v => !NdfBinaryValue.Same(winner.List, v.List))
            .Select(v => v.Mod)
            .ToList();
        if (losers.Count > 0)
        {
            _conflicts.Add(new BinaryNdfConflict(path, winner.Mod, losers, winner.List.Describe()));
        }
        return winner.List;
    }

    private bool TryKeyListByIdentity(
        NdfBinaryValue.ListV? vanilla,
        List<(string Mod, NdfBinaryValue.ListV List)> variants,
        out NdfBinaryValue.ListV merged)
    {
        merged = default!;
        var allItems = (vanilla?.Items ?? []).Concat(variants.SelectMany(v => v.List.Items)).ToList();
        if (allItems.Count == 0 || !allItems.All(i => i is NdfBinaryValue.Obj)) return false;

        string? keyField = null;
        foreach (var candidate in IdentityFields)
        {
            if (allItems.All(i => ((NdfBinaryValue.Obj)i).Get(candidate) is not null))
            {
                keyField = candidate;
                break;
            }
        }
        if (keyField is null) return false;

        bool TryIndex(NdfBinaryValue.ListV? list, out Dictionary<NdfBinaryValue, NdfBinaryValue.Obj> map, out List<NdfBinaryValue> order)
        {
            map = new Dictionary<NdfBinaryValue, NdfBinaryValue.Obj>();
            order = [];
            if (list is null) return true;
            foreach (var item in list.Items)
            {
                var obj = (NdfBinaryValue.Obj)item;
                var key = obj.Get(keyField)!;
                if (!map.TryAdd(key, obj)) return false; // duplicate identity key
                order.Add(key);
            }
            return true;
        }

        if (!TryIndex(vanilla, out var vanMap, out var vanOrder)) return false;
        var modMaps = new List<Dictionary<NdfBinaryValue, NdfBinaryValue.Obj>>(variants.Count);
        var keyOrder = new List<NdfBinaryValue>(vanOrder);
        var seenKeys = new HashSet<NdfBinaryValue>(vanOrder);

        foreach (var (_, list) in variants)
        {
            if (!TryIndex(list, out var mMap, out var mOrder)) return false;
            modMaps.Add(mMap);
            foreach (var k in mOrder)
            {
                if (seenKeys.Add(k)) keyOrder.Add(k);
            }
        }

        var result = new List<NdfBinaryValue>(keyOrder.Count);
        foreach (var key in keyOrder)
        {
            vanMap.TryGetValue(key, out var vanObj);
            var vals = new List<(string Mod, NdfBinaryValue? Value)>(variants.Count);
            for (int i = 0; i < variants.Count; i++)
            {
                modMaps[i].TryGetValue(key, out var mo);
                vals.Add((variants[i].Mod, mo));
            }
            var item = MergeValue($"[{keyField}={key.Describe()}]", vanObj, vals);
            if (item is not null) result.Add(item);
        }

        merged = new NdfBinaryValue.ListV(result);
        return true;
    }

    private bool TryKeyList(
        NdfBinaryValue.ListV? vanilla,
        List<(string Mod, NdfBinaryValue.ListV List)> variants,
        Func<NdfBinaryValue.Obj, string> keyOf,
        string label,
        out NdfBinaryValue.ListV merged)
    {
        merged = default!;
        var lists = (vanilla is null ? [] : new[] { vanilla }).Concat(variants.Select(v => v.List)).ToList();
        if (lists.All(l => l.Items.Count == 0) || !lists.All(l => l.Items.All(i => i is NdfBinaryValue.Obj))) return false;
        if (!lists.All(l => l.Items.Select(i => keyOf((NdfBinaryValue.Obj)i)).Distinct(StringComparer.Ordinal).Count() == l.Items.Count)) return false;

        Dictionary<string, NdfBinaryValue.Obj> Index(NdfBinaryValue.ListV? list) =>
            list?.Items.Cast<NdfBinaryValue.Obj>().ToDictionary(keyOf, StringComparer.Ordinal) ?? new(StringComparer.Ordinal);
        var vanMap = Index(vanilla);
        var modMaps = variants.Select(v => Index(v.List)).ToList();
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in lists)
            foreach (NdfBinaryValue.Obj item in list.Items)
                if (seen.Add(keyOf(item))) order.Add(keyOf(item));

        var result = new List<NdfBinaryValue>(order.Count);
        foreach (var key in order)
        {
            vanMap.TryGetValue(key, out var vanObj);
            var vals = variants.Select((v, i) => (v.Mod, (NdfBinaryValue?)modMaps[i].GetValueOrDefault(key))).ToList();
            var item = MergeValue($"[{label}={key}]", vanObj, vals);
            if (item is not null) result.Add(item);
        }
        merged = new NdfBinaryValue.ListV(result);
        return true;
    }

    /// <summary>
    /// diff3-merges each mod's version of a sequence into the result, highest priority first, so every mod's
    /// changes are kept and overlapping changes are decided by load order.
    /// </summary>
    private List<T> FoldSequences<T>(
        string path,
        IReadOnlyList<T> vanilla,
        List<(string Mod, IReadOnlyList<T> Items)> variants,
        Func<T, T, T, string, string, T> mergeItem) where T : NdfBinaryValue
    {
        IReadOnlyList<T> result = variants[0].Items;
        var resultMod = variants[0].Mod;
        foreach (var (mod, items) in variants.Skip(1))
        {
            var winner = resultMod;
            var merged = SequenceMerge.Merge<T>(vanilla, result, items, (x, y) => NdfBinaryValue.Same(x, y),
                (o, x, y) => mergeItem(o, x, y, winner, mod),
                h => _conflicts.Add(new BinaryNdfConflict(path, winner, [mod],
                    $"{h.Primary.Count} item(s) kept over {h.Secondary.Count} from {mod}")));
            if (merged is null)
            {
                _conflicts.Add(new BinaryNdfConflict(path, winner, [mod], "sequence too different to align"));
                continue;
            }
            result = merged;
            resultMod = winner;
        }
        foreach (var (mod, items) in variants)
            if (!items.SequenceEqual(vanilla)) _changedBy.Add(mod);
        return result.ToList();
    }

    private static bool HasUniqueItems(IReadOnlyList<NdfBinaryValue> items)
    {
        var set = new HashSet<NdfBinaryValue>();
        foreach (var item in items)
        {
            if (!set.Add(item)) return false;
        }
        return true;
    }
}
