namespace WarnoStudio.Ndf.Binary;

/// <summary>
/// Builds one resource catalog that lists everything the game's CoreCatalog lists plus whatever other catalogs add.
/// AssetCooker is told to skip what such a catalog lists; a mod's catalog alone is not enough, because a mod made for an
/// older WARNO lacks every asset Eugen added since, and AssetCooker would then try (and fail) to cook those from sources
/// only Eugen has.
/// </summary>
public static class NdfCatalogMerge
{
    /// <summary>The game's catalog with the entries only the other catalogs have added to it. The game's own entries are never changed.</summary>
    public static byte[] Union(byte[] coreCatalog, IEnumerable<byte[]> others)
    {
        var core = NdfBinaryDatabase.Load(coreCatalog);
        var topLevel = core.TopLevel.ToList();
        foreach (var bytes in others)
        {
            var other = NdfBinaryDatabase.Load(bytes);
            for (var i = 0; i < topLevel.Count; i++)
            {
                var match = other.TopLevel.FirstOrDefault(t => t.Value.ClassName == topLevel[i].Value.ClassName);
                if (match is not null)
                    topLevel[i] = topLevel[i] with { Value = (NdfBinaryValue.Obj)AddMissing(topLevel[i].Value, match.Value) };
            }
        }
        return new NdfBinaryDatabase(topLevel, core.PropertyOwners).Save();
    }

    /// <summary>Keeps <paramref name="baseValue"/> and adds the map entries only <paramref name="extra"/> has, at any depth.</summary>
    private static NdfBinaryValue AddMissing(NdfBinaryValue baseValue, NdfBinaryValue extra)
    {
        switch (baseValue, extra)
        {
            case (NdfBinaryValue.Obj b, NdfBinaryValue.Obj e) when b.ClassName == e.ClassName:
                return new NdfBinaryValue.Obj(b.ClassName,
                    b.Fields.Select(f => e.Get(f.Key) is { } ev ? new KeyValuePair<string, NdfBinaryValue>(f.Key, AddMissing(f.Value, ev)) : f).ToList(),
                    b.Origin);
            case (NdfBinaryValue.ListV b, NdfBinaryValue.ListV e) when b.Items.Count == e.Items.Count:
                return new NdfBinaryValue.ListV(b.Items.Select((item, i) => AddMissing(item, e.Items[i])).ToList());
            case (NdfBinaryValue.MapV b, NdfBinaryValue.MapV e):
                var index = new Dictionary<NdfBinaryValue, int>();
                var entries = new List<KeyValuePair<NdfBinaryValue, NdfBinaryValue>>(b.Entries.Count);
                foreach (var entry in b.Entries) { index.TryAdd(entry.Key, entries.Count); entries.Add(entry); }
                foreach (var entry in e.Entries)
                {
                    if (index.TryGetValue(entry.Key, out var at))
                        entries[at] = new(entries[at].Key, AddMissing(entries[at].Value, entry.Value));   // e.g. a pack both list
                    else { index.Add(entry.Key, entries.Count); entries.Add(entry); }
                }
                return new NdfBinaryValue.MapV(entries);
            default:
                return baseValue;
        }
    }
}
