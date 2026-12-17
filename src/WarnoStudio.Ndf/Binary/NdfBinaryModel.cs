using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ZstdSharp;

namespace WarnoStudio.Ndf.Binary;

/// <summary>
/// Tracks the debug-info source line of a decompiled binary NDF object so rewritten/merged
/// databases preserve matching .dbg entries.
/// </summary>
public sealed class NdfBinaryOrigin
{
    private readonly IReadOnlyList<byte[]>? _lines;
    private readonly int _index;

    public NdfBinaryOrigin(IReadOnlyList<byte[]>? lines, int index)
    {
        _lines = lines;
        _index = index;
    }

    public byte[] DebugLine() => _lines is not null && _index >= 0 && _index < _lines.Count ? _lines[_index] : [];
}

/// <summary>
/// Immutable, structurally comparable value of a compiled WARNO binary NDF database (.ndfbin / .txn).
/// Object identity (shared compiled objects) is tracked by reference equality via ReferenceEqualityComparer.Instance.
/// </summary>
public abstract class NdfBinaryValue : IEquatable<NdfBinaryValue>
{
    private int _hash;

    public sealed override bool Equals(object? obj) => obj is NdfBinaryValue v && Equals(v);

    public bool Equals(NdfBinaryValue? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || other.GetType() != GetType()) return false;
        return other.GetHashCode() == GetHashCode() && EqualsCore(other);
    }

    public sealed override int GetHashCode()
    {
        if (_hash == 0)
        {
            var computed = ComputeHash();
            _hash = computed == 0 ? 1 : computed;
        }
        return _hash;
    }

    protected abstract bool EqualsCore(NdfBinaryValue other);
    protected abstract int ComputeHash();
    public abstract string Describe();

    public static bool Same(NdfBinaryValue? left, NdfBinaryValue? right) =>
        left is null ? right is null : left.Equals(right);

    public sealed class Raw : NdfBinaryValue
    {
        public int Type { get; }
        public byte[] Data { get; }

        public Raw(int type, byte[] data)
        {
            Type = type;
            Data = data;
        }

        protected override bool EqualsCore(NdfBinaryValue other)
        {
            var o = (Raw)other;
            return o.Type == Type && o.Data.AsSpan().SequenceEqual(Data);
        }

        protected override int ComputeHash()
        {
            var h = new HashCode();
            h.Add(Type);
            h.AddBytes(Data);
            return h.ToHashCode();
        }

        public override string Describe() => Type switch
        {
            0x00 => Data.Length > 0 && Data[0] != 0 ? "True" : "False",
            0x02 when Data.Length >= 4 => BinaryPrimitives.ReadInt32LittleEndian(Data).ToString(CultureInfo.InvariantCulture),
            0x03 when Data.Length >= 4 => BinaryPrimitives.ReadUInt32LittleEndian(Data).ToString(CultureInfo.InvariantCulture),
            0x05 when Data.Length >= 4 => FormatFloat(BinaryPrimitives.ReadSingleLittleEndian(Data)),
            _ => $"0x{Type:X2}:{Convert.ToHexString(Data)}"
        };

        private static string FormatFloat(float value)
        {
            if (value == (long)value && Math.Abs(value) < 1e6f) return ((long)value).ToString(CultureInfo.InvariantCulture);
            return value.ToString("G6", CultureInfo.InvariantCulture);
        }
    }

    public sealed class Text : NdfBinaryValue
    {
        public int Type { get; }
        public string Value { get; }

        public Text(int type, string value)
        {
            Type = type;
            Value = value;
        }

        protected override bool EqualsCore(NdfBinaryValue other)
        {
            var o = (Text)other;
            return o.Type == Type && string.Equals(o.Value, Value, StringComparison.Ordinal);
        }

        protected override int ComputeHash() => HashCode.Combine(Type, Value);
        public override string Describe() => $"'{Value}'";
    }

    public sealed class Null : NdfBinaryValue
    {
        public static readonly Null Instance = new();
        private Null() { }
        protected override bool EqualsCore(NdfBinaryValue other) => true;
        protected override int ComputeHash() => 6;
        public override string Describe() => "nil";
    }

    public sealed class Import : NdfBinaryValue
    {
        public string Path { get; }
        public Import(string path) => Path = path;
        protected override bool EqualsCore(NdfBinaryValue other) => string.Equals(((Import)other).Path, Path, StringComparison.Ordinal);
        protected override int ComputeHash() => HashCode.Combine(31, Path);
        public override string Describe() => Path;
    }

    public sealed class ExportRef : NdfBinaryValue
    {
        public string Path { get; }
        public ExportRef(string path) => Path = path;
        protected override bool EqualsCore(NdfBinaryValue other) => string.Equals(((ExportRef)other).Path, Path, StringComparison.Ordinal);
        protected override int ComputeHash() => HashCode.Combine(62, Path);
        public override string Describe() => Path;
    }

    public sealed class Obj : NdfBinaryValue
    {
        public string ClassName { get; }
        public IReadOnlyList<KeyValuePair<string, NdfBinaryValue>> Fields { get; }
        public NdfBinaryOrigin? Origin { get; }

        public Obj(string className, IReadOnlyList<KeyValuePair<string, NdfBinaryValue>> fields, NdfBinaryOrigin? origin)
        {
            ClassName = className;
            Fields = fields;
            Origin = origin;
        }

        public NdfBinaryValue? Get(string name)
        {
            for (int i = 0; i < Fields.Count; i++)
            {
                if (string.Equals(Fields[i].Key, name, StringComparison.Ordinal)) return Fields[i].Value;
            }
            return null;
        }

        protected override bool EqualsCore(NdfBinaryValue other)
        {
            var o = (Obj)other;
            if (!string.Equals(o.ClassName, ClassName, StringComparison.Ordinal) || o.Fields.Count != Fields.Count) return false;
            for (int i = 0; i < Fields.Count; i++)
            {
                if (!string.Equals(o.Fields[i].Key, Fields[i].Key, StringComparison.Ordinal) ||
                    !o.Fields[i].Value.Equals(Fields[i].Value))
                    return false;
            }
            return true;
        }

        protected override int ComputeHash()
        {
            var h = new HashCode();
            h.Add(ClassName, StringComparer.Ordinal);
            foreach (var f in Fields)
            {
                h.Add(f.Key, StringComparer.Ordinal);
                h.Add(f.Value);
            }
            return h.ToHashCode();
        }

        public override string Describe() => $"{ClassName}(...)";
    }

    public sealed class ListV : NdfBinaryValue
    {
        public IReadOnlyList<NdfBinaryValue> Items { get; }
        public ListV(IReadOnlyList<NdfBinaryValue> items) => Items = items;

        protected override bool EqualsCore(NdfBinaryValue other)
        {
            var o = (ListV)other;
            if (o.Items.Count != Items.Count) return false;
            for (int i = 0; i < Items.Count; i++)
            {
                if (!o.Items[i].Equals(Items[i])) return false;
            }
            return true;
        }

        protected override int ComputeHash()
        {
            var h = new HashCode();
            h.Add(3);
            foreach (var item in Items) h.Add(item);
            return h.ToHashCode();
        }

        public override string Describe() => $"[{Items.Count} items]";
    }

    public sealed class MapV : NdfBinaryValue
    {
        public IReadOnlyList<KeyValuePair<NdfBinaryValue, NdfBinaryValue>> Entries { get; }
        public MapV(IReadOnlyList<KeyValuePair<NdfBinaryValue, NdfBinaryValue>> entries) => Entries = entries;

        protected override bool EqualsCore(NdfBinaryValue other)
        {
            var o = (MapV)other;
            if (o.Entries.Count != Entries.Count) return false;
            for (int i = 0; i < Entries.Count; i++)
            {
                if (!o.Entries[i].Key.Equals(Entries[i].Key) || !o.Entries[i].Value.Equals(Entries[i].Value)) return false;
            }
            return true;
        }

        protected override int ComputeHash()
        {
            var h = new HashCode();
            h.Add(4);
            foreach (var e in Entries)
            {
                h.Add(e.Key);
                h.Add(e.Value);
            }
            return h.ToHashCode();
        }

        public override string Describe() => $"MAP[{Entries.Count} entries]";
    }

    public sealed class Pair : NdfBinaryValue
    {
        public NdfBinaryValue First { get; }
        public NdfBinaryValue Second { get; }

        public Pair(NdfBinaryValue first, NdfBinaryValue second)
        {
            First = first;
            Second = second;
        }

        protected override bool EqualsCore(NdfBinaryValue other)
        {
            var o = (Pair)other;
            return o.First.Equals(First) && o.Second.Equals(Second);
        }

        protected override int ComputeHash() => HashCode.Combine(5, First, Second);
        public override string Describe() => $"({First.Describe()}, {Second.Describe()})";
    }
}

public readonly record struct NdfBinaryPropKey(string ClassName, string Property);

public sealed record NdfBinaryTopLevel(string? ExportPath, NdfBinaryValue.Obj Value);

public sealed record NdfBinaryWriteOutput(byte[] Database, byte[] DebugInfo);

/// <summary>
/// A fully decompiled WARNO binary NDF database (.ndfbin / .txn).
/// </summary>
public sealed class NdfBinaryDatabase
{
    public IReadOnlyList<NdfBinaryTopLevel> TopLevel { get; }
    public IReadOnlyDictionary<NdfBinaryPropKey, string> PropertyOwners { get; }

    /// <summary>Objects in the file that nothing referenced; they are not kept.</summary>
    public int DroppedOrphans { get; init; }

    public NdfBinaryDatabase(
        IReadOnlyList<NdfBinaryTopLevel> topLevel,
        IReadOnlyDictionary<NdfBinaryPropKey, string> propertyOwners)
    {
        TopLevel = topLevel;
        PropertyOwners = propertyOwners;
    }

    public static NdfBinaryDatabase Load(byte[] file, byte[]? debugInfo = null) =>
        NdfBinaryReader.Read(file, debugInfo);

    public byte[] Save() => NdfBinaryWriter.Write(this).Database;
    public NdfBinaryWriteOutput SaveWithDebugInfo() => NdfBinaryWriter.Write(this);
}

/// <summary>
/// Reads and writes .dbg companion files (u32 uncompressed length + zstd frame of newline-delimited lines).
/// </summary>
public static class NdfBinaryDebugInfo
{
    public static List<byte[]> Read(byte[] file)
    {
        if (file.Length < 4) throw new InvalidDataException("Truncated debug info.");
        var size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(0, 4));
        var text = NdfBinaryContainer.DecompressZstd(file.AsSpan(4), size);
        var lines = new List<byte[]>();
        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == (byte)'\n')
            {
                lines.Add(text[start..i]);
                start = i + 1;
            }
        }
        return lines;
    }

    public static byte[] Write(IEnumerable<byte[]> lines)
    {
        using var ms = new MemoryStream();
        foreach (var line in lines)
        {
            ms.Write(line);
            ms.WriteByte((byte)'\n');
        }
        var raw = ms.ToArray();
        using var compressor = new Compressor();
        var packed = compressor.Wrap(raw).ToArray();
        var output = new byte[4 + packed.Length];
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(0, 4), raw.Length);
        Buffer.BlockCopy(packed, 0, output, 4, packed.Length);
        return output;
    }
}

/// <summary>
/// Maps legacy (.ndfbin) and post-Nov-2026 (.txn) compiled database layouts inside Gen\NDF\.
/// </summary>
public static class NdfBinaryLayout
{
    private const string Root = @"Gen\NDF\";
    private const string LegacyExt = ".ndfbin";
    private const string TxnExt = ".txn";
    private static readonly (string Folder, string FileName)[] NamedFolders =
    [
        ("Localisation", "DicoDef"),
        ("ResourcePacks", "ResourcePackDefinition")
    ];

    public static bool IsLegacyDatabase(string relativePath)
    {
        var norm = relativePath.Replace('/', '\\');
        return norm.StartsWith(Root, StringComparison.OrdinalIgnoreCase) &&
               norm.EndsWith(LegacyExt, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTransactionDatabase(string relativePath)
    {
        var norm = relativePath.Replace('/', '\\');
        return norm.StartsWith(Root, StringComparison.OrdinalIgnoreCase) &&
               norm.EndsWith(TxnExt, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDatabase(string relativePath) =>
        IsLegacyDatabase(relativePath) || IsTransactionDatabase(relativePath);

    public static string ToTransactionPath(string legacyPath)
    {
        var norm = legacyPath.Replace('/', '\\');
        var stem = norm[..^LegacyExt.Length];
        var parts = stem[Root.Length..].Split('\\');
        if (parts.Length == 2)
        {
            foreach (var (folder, fileName) in NamedFolders)
            {
                if (parts[0].Equals(folder, StringComparison.OrdinalIgnoreCase))
                    return $@"{stem}\{fileName}{TxnExt}";
            }
        }
        return stem + TxnExt;
    }

    public static string ToLegacyPath(string transactionPath)
    {
        var norm = transactionPath.Replace('/', '\\');
        var stem = norm[..^TxnExt.Length];
        var parts = stem[Root.Length..].Split('\\');
        if (parts.Length == 3)
        {
            foreach (var (folder, fileName) in NamedFolders)
            {
                if (parts[0].Equals(folder, StringComparison.OrdinalIgnoreCase) &&
                    parts[2].Equals(fileName, StringComparison.OrdinalIgnoreCase))
                    return $@"{Root}{parts[0]}\{parts[1]}{LegacyExt}";
            }
        }
        return stem + LegacyExt;
    }

    public static string DebugInfoPath(string transactionPath) =>
        transactionPath[..^TxnExt.Length] + ".dbg";

    public static string ManifestKey(string relativePath)
    {
        var legacy = IsTransactionDatabase(relativePath) ? ToLegacyPath(relativePath) : relativePath.Replace('/', '\\');
        return legacy[Root.Length..^LegacyExt.Length].Replace('\\', '/');
    }
}

/// <summary>
/// Structural rewriter for NdfBinaryDatabase that preserves untouched object identity.
/// </summary>
public sealed class NdfBinaryRewrite
{
    private readonly Func<NdfBinaryValue.Obj, NdfBinaryValue.Obj?>? _replaceObject;
    private readonly Func<NdfBinaryValue, NdfBinaryValue?>? _replaceLeaf;
    private readonly Func<NdfBinaryValue.Obj, NdfBinaryValue.Obj>? _afterObject;
    private readonly Dictionary<NdfBinaryValue.Obj, NdfBinaryValue.Obj> _done = new(ReferenceEqualityComparer.Instance);

    public NdfBinaryRewrite(
        Func<NdfBinaryValue.Obj, NdfBinaryValue.Obj?>? replaceObject = null,
        Func<NdfBinaryValue, NdfBinaryValue?>? replaceLeaf = null,
        Func<NdfBinaryValue.Obj, NdfBinaryValue.Obj>? afterObject = null)
    {
        _replaceObject = replaceObject;
        _replaceLeaf = replaceLeaf;
        _afterObject = afterObject;
    }

    public NdfBinaryDatabase Apply(NdfBinaryDatabase database)
    {
        var top = new List<NdfBinaryTopLevel>(database.TopLevel.Count);
        foreach (var t in database.TopLevel) top.Add(t with { Value = RewriteObject(t.Value) });
        return new NdfBinaryDatabase(top, database.PropertyOwners);
    }

    public NdfBinaryValue.Obj RewriteObject(NdfBinaryValue.Obj value)
    {
        if (_done.TryGetValue(value, out var cached)) return cached;
        if (_replaceObject is not null)
        {
            var replacement = _replaceObject(value);
            if (replacement is not null && !ReferenceEquals(replacement, value))
            {
                var replaced = RewriteObject(replacement);
                _done[value] = replaced;
                return replaced;
            }
        }

        _done[value] = value;
        var fields = new List<KeyValuePair<string, NdfBinaryValue>>(value.Fields.Count);
        var changed = false;
        foreach (var f in value.Fields)
        {
            var next = RewriteValue(f.Value);
            changed |= !ReferenceEquals(next, f.Value);
            fields.Add(ReferenceEquals(next, f.Value) ? f : new KeyValuePair<string, NdfBinaryValue>(f.Key, next));
        }

        var result = changed ? new NdfBinaryValue.Obj(value.ClassName, fields, value.Origin) : value;
        if (_afterObject is not null) result = _afterObject(result);
        _done[value] = result;
        return result;
    }

    public NdfBinaryValue RewriteValue(NdfBinaryValue value)
    {
        switch (value)
        {
            case NdfBinaryValue.Obj obj:
                return RewriteObject(obj);
            case NdfBinaryValue.ListV list:
            {
                var items = new List<NdfBinaryValue>(list.Items.Count);
                var changed = false;
                foreach (var item in list.Items)
                {
                    var next = RewriteValue(item);
                    changed |= !ReferenceEquals(next, item);
                    items.Add(next);
                }
                return changed ? new NdfBinaryValue.ListV(items) : value;
            }
            case NdfBinaryValue.MapV map:
            {
                var entries = new List<KeyValuePair<NdfBinaryValue, NdfBinaryValue>>(map.Entries.Count);
                var changed = false;
                foreach (var e in map.Entries)
                {
                    var k = RewriteValue(e.Key);
                    var v = RewriteValue(e.Value);
                    changed |= !ReferenceEquals(k, e.Key) || !ReferenceEquals(v, e.Value);
                    entries.Add(new KeyValuePair<NdfBinaryValue, NdfBinaryValue>(k, v));
                }
                return changed ? new NdfBinaryValue.MapV(entries) : value;
            }
            case NdfBinaryValue.Pair pair:
            {
                var a = RewriteValue(pair.First);
                var b = RewriteValue(pair.Second);
                return !ReferenceEquals(a, pair.First) || !ReferenceEquals(b, pair.Second)
                    ? new NdfBinaryValue.Pair(a, b)
                    : value;
            }
            default:
                return _replaceLeaf?.Invoke(value) ?? value;
        }
    }
}

/// <summary>
/// Enforces WARNO's Tropic Storm TPoolModel.ModelList ordering invariant:
/// all Required=True elements must precede optional elements.
/// </summary>
public static class NdfBinaryPoolOrder
{
    public static (NdfBinaryDatabase Database, IReadOnlyList<string> Reordered) Settle(NdfBinaryDatabase database)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var currentOwner = "";
        var rewrite = new NdfBinaryRewrite(afterObject: obj =>
        {
            if (!BreaksRule(obj)) return obj;
            var list = ((NdfBinaryValue.ListV)obj.Get("ModelList")!).Items;
            var ordered = new List<NdfBinaryValue>(list.Count);
            foreach (var item in list) if (IsRequired(item)) ordered.Add(item);
            foreach (var item in list) if (!IsRequired(item)) ordered.Add(item);
            var fields = obj.Fields.Select(f =>
                f.Key == "ModelList" ? new KeyValuePair<string, NdfBinaryValue>(f.Key, new NdfBinaryValue.ListV(ordered)) : f).ToList();
            changed.Add(currentOwner);
            return new NdfBinaryValue.Obj(obj.ClassName, fields, obj.Origin);
        });

        var top = new List<NdfBinaryTopLevel>(database.TopLevel.Count);
        foreach (var t in database.TopLevel)
        {
            currentOwner = t.ExportPath is not null
                ? t.ExportPath[(t.ExportPath.LastIndexOf('/') + 1)..]
                : "an anonymous constant";
            top.Add(t with { Value = rewrite.RewriteObject(t.Value) });
        }

        return (changed.Count == 0 ? database : new NdfBinaryDatabase(top, database.PropertyOwners), changed.ToList());
    }

    private static bool IsRequired(NdfBinaryValue element) =>
        element is NdfBinaryValue.Obj obj &&
        obj.Get("Required") is NdfBinaryValue.Raw { Type: 0x00 } raw &&
        raw.Data.Length > 0 && raw.Data[0] != 0;

    private static bool BreaksRule(NdfBinaryValue.Obj pool)
    {
        if (pool.ClassName != "TPoolModel" || pool.Get("ModelList") is not NdfBinaryValue.ListV list) return false;
        bool sawOptional = false;
        foreach (var item in list.Items)
        {
            if (!IsRequired(item)) sawOptional = true;
            else if (sawOptional) return true;
        }
        return false;
    }
}
