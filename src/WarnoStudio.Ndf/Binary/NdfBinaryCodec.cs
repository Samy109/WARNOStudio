using System.Buffers.Binary;
using System.Text;

namespace WarnoStudio.Ndf.Binary;

/// <summary>
/// Full decompiler for WARNO compiled binary NDF databases (.ndfbin / .txn).
/// Decodes all TOC tables (OBJE, TOPO, CHNK, CLAS, PROP, STRG, TRAN, IMPR, EXPR) and
/// every binary value tag into an immutable NdfBinaryDatabase object graph.
/// </summary>
public sealed class NdfBinaryReader
{
    private const uint ObjectEnd = 0xABABABAB;
    private const uint ImportRef = 0xAAAAAAAA;
    private const uint ObjectRef = 0xBBBBBBBB;

    public static int FixedSize(int type) => type switch
    {
        0x00 or 0x01 => 1,
        0x18 or 0x19 => 2,
        0x02 or 0x03 or 0x05 or 0x0D => 4,
        0x06 or 0x13 or 0x1D or 0x1F or 0x21 => 8,
        0x0B or 0x0F => 12,
        0x0C or 0x10 or 0x1A or 0x25 => 16,
        _ => -1
    };

    private sealed record RawRef(int Index);
    private sealed record RawList(List<object> Items);
    private sealed record RawMap(List<(object Key, object Value)> Entries);
    private sealed record RawPair(object First, object Second);
    private sealed record RawObject(int Cls, int[] Props, object[] Values);

    private readonly byte[] _d;
    private readonly string[] _classes, _strings, _tran, _propNames;
    private readonly int[] _propClasses, _topo;
    private readonly List<RawObject> _raw = [];
    private readonly Dictionary<int, string> _exports, _imports;
    private readonly NdfBinaryValue.Obj?[] _built;
    private readonly bool[] _building;
    private readonly Dictionary<NdfBinaryPropKey, string> _owners = [];
    private readonly List<byte[]>? _debugLines;
    private int _p;

    private NdfBinaryReader(byte[] file, byte[]? debugInfo)
    {
        var dec = NdfBinaryContainer.Decompress(file);
        _d = dec.LogicalBytes;

        foreach (var req in new[] { "OBJE", "TOPO", "CHNK", "CLAS", "PROP", "STRG", "TRAN", "IMPR", "EXPR" })
        {
            if (!dec.Chunks.ContainsKey(req)) throw new InvalidDataException($"Missing {req} table.");
        }

        _classes = ReadStrings(dec.Chunks["CLAS"]);
        _strings = ReadStrings(dec.Chunks["STRG"]);
        _tran = ReadStrings(dec.Chunks["TRAN"]);

        var propTable = dec.Chunks["PROP"];
        var names = new List<string>();
        var owners = new List<int>();
        for (int q = (int)propTable.Offset, end = (int)(propTable.Offset + propTable.Size); q < end;)
        {
            int len = ReadInt32(q);
            names.Add(Latin1(q + 4, len));
            owners.Add(ReadInt32(q + 4 + len));
            q += 8 + len;
        }
        _propNames = [.. names];
        _propClasses = [.. owners];

        _exports = ReadTree(dec.Chunks["EXPR"]);
        _imports = ReadTree(dec.Chunks["IMPR"]);

        var topoTable = dec.Chunks["TOPO"];
        _topo = new int[topoTable.Size / 4];
        for (int i = 0; i < _topo.Length; i++) _topo[i] = ReadInt32((int)topoTable.Offset + 4 * i);

        ReadObjects(dec.Chunks["OBJE"]);
        _built = new NdfBinaryValue.Obj?[_raw.Count];
        _building = new bool[_raw.Count];

        _debugLines = debugInfo is null ? null : NdfBinaryDebugInfo.Read(debugInfo);
        if (_debugLines is not null && _debugLines.Count != _raw.Count)
            throw new InvalidDataException($"Debug info lists {_debugLines.Count} objects but database has {_raw.Count}.");
    }

    public static NdfBinaryDatabase Read(byte[] file, byte[]? debugInfo = null) =>
        new NdfBinaryReader(file, debugInfo).Build();

    private int ReadInt32(int at) => BinaryPrimitives.ReadInt32LittleEndian(_d.AsSpan(at, 4));
    private uint ReadUInt32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(_d.AsSpan(at, 4));
    private string Latin1(int at, int len) => Encoding.Latin1.GetString(_d, at, len);

    private string[] ReadStrings(NdfBinaryChunk table)
    {
        var list = new List<string>();
        for (int q = (int)table.Offset, end = (int)(table.Offset + table.Size); q < end;)
        {
            int len = ReadInt32(q);
            list.Add(Latin1(q + 4, len));
            q += 4 + len;
        }
        return [.. list];
    }

    private Dictionary<int, string> ReadTree(NdfBinaryChunk table)
    {
        var result = new Dictionary<int, string>();
        if (table.Size == 0) return result;
        Walk((int)table.Offset, "", result);
        return result;
    }

    private void Walk(int at, string prefix, Dictionary<int, string> result)
    {
        var seg = _tran[ReadInt32(at)];
        var path = prefix.Length == 0 ? seg : $"{prefix}/{seg}";
        var target = ReadInt32(at + 4);
        if (target != -1) result[target] = path;
        var children = ReadInt32(at + 8);
        for (int i = 0; i < children; i++)
        {
            Walk(at + 12 + ReadInt32(at + 12 + 4 * i), path, result);
        }
    }

    private void ReadObjects(NdfBinaryChunk table)
    {
        _p = (int)table.Offset;
        int end = (int)(table.Offset + table.Size);
        var props = new List<int>();
        var values = new List<object>();

        while (_p < end)
        {
            int cls = ReadInt32(_p);
            _p += 4;
            props.Clear();
            values.Clear();

            while (true)
            {
                uint prop = ReadUInt32(_p);
                _p += 4;
                if (prop == ObjectEnd) break;
                props.Add((int)prop);
                values.Add(ReadValue());
            }

            _raw.Add(new RawObject(cls, [.. props], [.. values]));
        }

        if (_p != end) throw new InvalidDataException("OBJE table overran its bounds.");
    }

    private object ReadValue()
    {
        int type = ReadInt32(_p);
        _p += 4;
        int size = FixedSize(type);
        if (size >= 0)
        {
            var data = new byte[size];
            Buffer.BlockCopy(_d, _p, data, 0, size);
            _p += size;
            return new NdfBinaryValue.Raw(type, data);
        }

        switch (type)
        {
            case 0x07:
            case 0x1C:
            {
                int index = ReadInt32(_p);
                _p += 4;
                return new NdfBinaryValue.Text(type, _strings[index]);
            }
            case 0x08:
            case 0x14:
            {
                int len = ReadInt32(_p);
                var bytes = new byte[len];
                Buffer.BlockCopy(_d, _p + 4, bytes, 0, len);
                _p += 4 + len;
                return new NdfBinaryValue.Raw(type, bytes);
            }
            case 0x09:
            {
                uint kind = ReadUInt32(_p);
                if (kind == ImportRef)
                {
                    int importIdx = ReadInt32(_p + 4);
                    _p += 8;
                    if (!_imports.TryGetValue(importIdx, out var importPath))
                        throw new InvalidDataException($"Unnamed import {importIdx}.");
                    return new NdfBinaryValue.Import(importPath);
                }
                if (kind == ObjectRef)
                {
                    int target = ReadInt32(_p + 4);
                    _p += 12;
                    return target == -1 ? NdfBinaryValue.Null.Instance : new RawRef(target);
                }
                throw new InvalidDataException($"Unknown reference kind 0x{kind:X8}.");
            }
            case 0x11:
            {
                int count = ReadInt32(_p);
                _p += 4;
                var items = new List<object>(count);
                for (int i = 0; i < count; i++) items.Add(ReadValue());
                return new RawList(items);
            }
            case 0x12:
            {
                int count = ReadInt32(_p);
                _p += 4;
                var map = new List<(object, object)>(count);
                for (int i = 0; i < count; i++)
                {
                    var key = ReadValue();
                    map.Add((key, ReadValue()));
                }
                return new RawMap(map);
            }
            case 0x22:
            {
                var first = ReadValue();
                return new RawPair(first, ReadValue());
            }
            default:
                throw new InvalidDataException($"Unknown binary NDF value tag 0x{type:X2} at offset {_p - 4}.");
        }
    }

    private NdfBinaryDatabase Build()
    {
        var topLevel = new List<NdfBinaryTopLevel>(_topo.Length);
        foreach (var index in _topo)
        {
            _exports.TryGetValue(index, out var exportPath);
            topLevel.Add(new NdfBinaryTopLevel(exportPath, BuildObject(index)));
        }

        // Some shipped files carry objects nothing references (left over by the game's compiler). No object or
        // other file can reach them, so they are dropped; they are still decoded to make sure the file is well-formed.
        var orphans = 0;
        for (int i = 0; i < _built.Length; i++)
        {
            if (_built[i] is not null) continue;
            BuildObject(i);
            orphans++;
        }

        return new NdfBinaryDatabase(topLevel, _owners) { DroppedOrphans = orphans };
    }

    private NdfBinaryValue.Obj BuildObject(int index)
    {
        if (_built[index] is { } existing) return existing;
        if (_building[index]) throw new InvalidDataException("Cyclic binary NDF object references are not supported.");
        _building[index] = true;

        var raw = _raw[index];
        var fields = new List<KeyValuePair<string, NdfBinaryValue>>(raw.Props.Length);
        for (int i = 0; i < raw.Props.Length; i++)
        {
            var name = _propNames[raw.Props[i]];
            var owner = _propClasses[raw.Props[i]];
            if (owner != raw.Cls)
            {
                _owners[new NdfBinaryPropKey(_classes[raw.Cls], name)] = _classes[owner];
            }
            fields.Add(new KeyValuePair<string, NdfBinaryValue>(name, ConvertValue(raw.Values[i])));
        }

        _building[index] = false;
        return _built[index] = new NdfBinaryValue.Obj(_classes[raw.Cls], fields, new NdfBinaryOrigin(_debugLines, index));
    }

    private NdfBinaryValue ConvertValue(object value) => value switch
    {
        NdfBinaryValue v => v,
        RawRef r => _exports.TryGetValue(r.Index, out var path)
            ? new NdfBinaryValue.ExportRef(path)
            : BuildObject(r.Index),
        RawList l => new NdfBinaryValue.ListV(l.Items.Select(ConvertValue).ToList()),
        RawMap m => new NdfBinaryValue.MapV(m.Entries.Select(e => new KeyValuePair<NdfBinaryValue, NdfBinaryValue>(ConvertValue(e.Key), ConvertValue(e.Value))).ToList()),
        RawPair p => new NdfBinaryValue.Pair(ConvertValue(p.First), ConvertValue(p.Second)),
        _ => throw new InvalidOperationException($"Unexpected raw value type {value.GetType().Name}.")
    };
}

/// <summary>
/// Full compiler for WARNO binary NDF databases (.ndfbin / .txn).
/// Reproduces WARNO's exact compiler layout (BFS object indexing, TRAN/IMPR/EXPR trees,
/// Zstd-compressed EUG0/CNDF container, and matching .dbg debug info).
/// </summary>
public sealed class NdfBinaryWriter
{
    private readonly record struct PropRef(int Cls, string Name);

    private sealed class IndexedTable<T> where T : notnull
    {
        private readonly Dictionary<T, int> _lookup = [];
        public List<T> Items { get; } = [];

        public int Get(T key)
        {
            if (_lookup.TryGetValue(key, out var idx)) return idx;
            idx = Items.Count;
            _lookup[key] = idx;
            Items.Add(key);
            return idx;
        }
    }

    private sealed class TreeNode(int segment)
    {
        public int Segment { get; } = segment;
        public int Target = -1;
        public List<TreeNode> Children { get; } = [];
        public Dictionary<string, TreeNode> Lookup { get; } = new(StringComparer.Ordinal);
    }

    private sealed class LeBuffer(int capacity)
    {
        private byte[] _data = new byte[capacity];
        public int Size { get; private set; }

        private void Ensure(int extra)
        {
            if (Size + extra > _data.Length)
                Array.Resize(ref _data, Math.Max(_data.Length * 2, Size + extra));
        }

        public void WriteInt(int v)
        {
            Ensure(4);
            PutInt(Size, v);
            Size += 4;
        }

        public void WriteUInt(uint v) => WriteInt((int)v);

        public void PutInt(int at, int v) =>
            BinaryPrimitives.WriteInt32LittleEndian(_data.AsSpan(at, 4), v);

        public void WriteLong(long v)
        {
            Ensure(8);
            BinaryPrimitives.WriteInt64LittleEndian(_data.AsSpan(Size, 8), v);
            Size += 8;
        }

        public void WriteBytes(ReadOnlySpan<byte> bytes)
        {
            Ensure(bytes.Length);
            bytes.CopyTo(_data.AsSpan(Size));
            Size += bytes.Length;
        }

        public byte[] ToArray() => _data[..Size];
    }

    private readonly NdfBinaryDatabase _db;
    private readonly List<NdfBinaryValue.Obj> _objects = [];
    private readonly List<List<int>> _references = [];
    private readonly Dictionary<NdfBinaryValue.Obj, int> _index = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, NdfBinaryValue.Obj> _exports = new(StringComparer.Ordinal);
    private readonly List<(string Path, int Index)> _exportOrder = [];
    private readonly List<int> _topo = [];
    private readonly IndexedTable<string> _classes = new(), _strings = new(), _tran = new(), _imports = new();
    private readonly IndexedTable<PropRef> _props = new();

    private NdfBinaryWriter(NdfBinaryDatabase db)
    {
        _db = db;
        var seenTop = new HashSet<NdfBinaryValue.Obj>(ReferenceEqualityComparer.Instance);
        foreach (var top in db.TopLevel)
        {
            if (!seenTop.Add(top.Value))
                throw new InvalidDataException($"{top.ExportPath ?? "An anonymous object"} is listed twice at top level.");
            if (top.ExportPath is not null && !_exports.TryAdd(top.ExportPath, top.Value))
                throw new InvalidDataException($"Duplicate export {top.ExportPath}.");
        }
    }

    public static NdfBinaryWriteOutput Write(NdfBinaryDatabase db)
    {
        var writer = new NdfBinaryWriter(db);
        var bytes = writer.Compile();
        var debugLines = writer._objects.Select(o => o.Origin?.DebugLine() ?? []).ToList();
        return new NdfBinaryWriteOutput(bytes, NdfBinaryDebugInfo.Write(debugLines));
    }

    private byte[] Compile()
    {
        AssignIndices();
        var body = new LeBuffer(1 << 16);
        var tables = new List<(string Name, long Offset, long Size)>();

        long start = NdfBinaryContainer.HeaderSize + body.Size;
        WriteObjects(body);
        start = RecordTable(tables, "OBJE", start, body);

        foreach (var i in _topo) body.WriteInt(i);
        start = RecordTable(tables, "TOPO", start, body);

        body.WriteInt(0);
        body.WriteInt(_objects.Count);
        start = RecordTable(tables, "CHNK", start, body);

        foreach (var name in _classes.Items) WriteString(body, name);
        start = RecordTable(tables, "CLAS", start, body);

        foreach (var prop in _props.Items)
        {
            WriteString(body, prop.Name);
            body.WriteInt(prop.Cls);
        }
        start = RecordTable(tables, "PROP", start, body);

        foreach (var text in _strings.Items) WriteString(body, text);
        start = RecordTable(tables, "STRG", start, body);

        var importPaths = _imports.Items.Select((p, idx) => (p, idx)).ToList();
        var importTree = BuildTree(importPaths);
        var exportTree = BuildTree(_exportOrder);

        foreach (var seg in _tran.Items) WriteString(body, seg);
        start = RecordTable(tables, "TRAN", start, body);

        WriteTree(body, importTree);
        start = RecordTable(tables, "IMPR", start, body);

        WriteTree(body, exportTree);
        RecordTable(tables, "EXPR", start, body);

        long toc = NdfBinaryContainer.HeaderSize + body.Size;
        body.WriteBytes("TOC0"u8);
        body.WriteInt(tables.Count);
        foreach (var (name, offset, size) in tables)
        {
            body.WriteBytes(Encoding.ASCII.GetBytes(name));
            body.WriteInt(0);
            body.WriteLong(offset);
            body.WriteLong(size);
        }

        return NdfBinaryContainer.Compress(body.ToArray(), toc);
    }

    private static long RecordTable(List<(string, long, long)> tables, string name, long start, LeBuffer body)
    {
        long end = NdfBinaryContainer.HeaderSize + body.Size;
        tables.Add((name, start, end - start));
        return end;
    }

    private static void WriteString(LeBuffer w, string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        w.WriteInt(bytes.Length);
        w.WriteBytes(bytes);
    }

    private void AssignIndices()
    {
        var queue = new Queue<int>();
        foreach (var top in _db.TopLevel)
        {
            Resolve(top.Value, queue);
            while (queue.Count > 0)
            {
                int current = queue.Dequeue();
                var refs = _references[current];
                foreach (var field in _objects[current].Fields)
                {
                    Collect(field.Value, refs, queue);
                }
            }
        }

        foreach (var top in _db.TopLevel)
        {
            int idx = _index[top.Value];
            _topo.Add(idx);
            if (top.ExportPath is not null) _exportOrder.Add((top.ExportPath, idx));
        }
    }

    private void Collect(NdfBinaryValue value, List<int> refs, Queue<int> queue)
    {
        switch (value)
        {
            case NdfBinaryValue.Obj obj:
                refs.Add(Resolve(obj, queue));
                break;
            case NdfBinaryValue.ExportRef er:
                if (!_exports.TryGetValue(er.Path, out var target))
                    throw new InvalidDataException($"Reference to missing export {er.Path}.");
                refs.Add(Resolve(target, queue));
                break;
            case NdfBinaryValue.ListV list:
                foreach (var item in list.Items) Collect(item, refs, queue);
                break;
            case NdfBinaryValue.MapV map:
                foreach (var e in map.Entries)
                {
                    Collect(e.Key, refs, queue);
                    Collect(e.Value, refs, queue);
                }
                break;
            case NdfBinaryValue.Pair pair:
                Collect(pair.First, refs, queue);
                Collect(pair.Second, refs, queue);
                break;
        }
    }

    private int Resolve(NdfBinaryValue.Obj value, Queue<int> queue)
    {
        if (_index.TryGetValue(value, out var existing)) return existing;
        int idx = _objects.Count;
        _objects.Add(value);
        _references.Add([]);
        _index[value] = idx;
        queue.Enqueue(idx);
        return idx;
    }

    private void WriteObjects(LeBuffer w)
    {
        for (int i = 0; i < _objects.Count; i++)
        {
            var obj = _objects[i];
            int cls = _classes.Get(obj.ClassName);
            w.WriteInt(cls);
            int cursor = 0;
            foreach (var field in obj.Fields)
            {
                var owner = _db.PropertyOwners.TryGetValue(new NdfBinaryPropKey(obj.ClassName, field.Key), out var declaring)
                    ? _classes.Get(declaring)
                    : cls;
                w.WriteInt(_props.Get(new PropRef(owner, field.Key)));
                WriteValue(w, field.Value, _references[i], ref cursor);
            }
            w.WriteUInt(0xABABABAB);
        }
    }

    private void WriteValue(LeBuffer w, NdfBinaryValue value, List<int> children, ref int cursor)
    {
        switch (value)
        {
            case NdfBinaryValue.Raw raw:
                w.WriteInt(raw.Type);
                if (raw.Type is 0x08 or 0x14) w.WriteInt(raw.Data.Length);
                else if (NdfBinaryReader.FixedSize(raw.Type) != raw.Data.Length)
                    throw new InvalidDataException($"Invalid payload length for tag 0x{raw.Type:X2}.");
                w.WriteBytes(raw.Data);
                break;
            case NdfBinaryValue.Text text:
                w.WriteInt(text.Type);
                w.WriteInt(_strings.Get(text.Value));
                break;
            case NdfBinaryValue.Import imp:
                w.WriteInt(0x09);
                w.WriteUInt(0xAAAAAAAA);
                w.WriteInt(_imports.Get(imp.Path));
                break;
            case NdfBinaryValue.ExportRef or NdfBinaryValue.Obj:
                int target = children[cursor++];
                w.WriteInt(0x09);
                w.WriteUInt(0xBBBBBBBB);
                w.WriteInt(target);
                w.WriteInt(_classes.Get(_objects[target].ClassName));
                break;
            case NdfBinaryValue.Null:
                w.WriteInt(0x09);
                w.WriteUInt(0xBBBBBBBB);
                w.WriteInt(-1);
                w.WriteInt(-1);
                break;
            case NdfBinaryValue.ListV list:
                w.WriteInt(0x11);
                w.WriteInt(list.Items.Count);
                foreach (var item in list.Items) WriteValue(w, item, children, ref cursor);
                break;
            case NdfBinaryValue.MapV map:
                w.WriteInt(0x12);
                w.WriteInt(map.Entries.Count);
                foreach (var e in map.Entries)
                {
                    WriteValue(w, e.Key, children, ref cursor);
                    WriteValue(w, e.Value, children, ref cursor);
                }
                break;
            case NdfBinaryValue.Pair pair:
                w.WriteInt(0x22);
                WriteValue(w, pair.First, children, ref cursor);
                WriteValue(w, pair.Second, children, ref cursor);
                break;
            default:
                throw new InvalidDataException($"Cannot encode {value.GetType().Name}.");
        }
    }

    private TreeNode? BuildTree(List<(string Path, int Index)> paths)
    {
        TreeNode? root = null;
        string? rootName = null;
        foreach (var (path, idx) in paths)
        {
            var segments = path.Split('/');
            if (root is null)
            {
                rootName = segments[0];
                root = new TreeNode(_tran.Get(rootName));
            }
            else if (!string.Equals(segments[0], rootName, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Path {path} has unexpected root {segments[0]}.");
            }

            var node = root;
            for (int i = 1; i < segments.Length; i++)
            {
                if (!node.Lookup.TryGetValue(segments[i], out var child))
                {
                    child = new TreeNode(_tran.Get(segments[i]));
                    node.Lookup[segments[i]] = child;
                    node.Children.Add(child);
                }
                node = child;
            }
            node.Target = idx;
        }
        return root;
    }

    private static void WriteTree(LeBuffer w, TreeNode? root)
    {
        if (root is null) return;
        var buf = new LeBuffer(1024);
        WriteNode(buf, root);
        w.WriteBytes(buf.ToArray());
    }

    private static void WriteNode(LeBuffer s, TreeNode node)
    {
        node.Children.Sort((a, b) => a.Segment.CompareTo(b.Segment));
        s.WriteInt(node.Segment);
        s.WriteInt(node.Target);
        s.WriteInt(node.Children.Count);
        int offsets = s.Size;
        for (int i = 0; i < node.Children.Count; i++) s.WriteInt(0);
        for (int i = 0; i < node.Children.Count; i++)
        {
            int childStart = s.Size;
            WriteNode(s, node.Children[i]);
            s.PutInt(offsets + 4 * i, childStart - offsets);
        }
    }
}
