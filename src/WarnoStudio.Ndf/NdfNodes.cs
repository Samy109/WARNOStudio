namespace WarnoStudio.Ndf;

public sealed class NdfDocument
{
    public List<NdfObject> Objects { get; } = [];

    public NdfObject? FindObject(string name) =>
        Objects.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed class NdfObject
{
    internal int Start, NameStart, End, Line;
    public bool IsAlias { get; internal set; }
    public string? Visibility { get; set; } // "export", "private", "unnamed", or null
    public string Name { get; set; } = string.Empty;
    public string TypeName { get; set; } = string.Empty;
    public List<NdfProperty> Properties { get; } = [];

    public NdfProperty? FindProperty(string name) =>
        Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed class NdfProperty
{
    internal int Start;
    public string Name { get; set; } = string.Empty;
    public NdfValue Value { get; set; } = new NdfPrimitiveValue("nil");
}

public abstract class NdfValue
{
    internal int Start, End, Line;
    public abstract string ToCompactString();
}

public sealed class NdfPrimitiveValue : NdfValue
{
    public string Raw { get; set; }

    public NdfPrimitiveValue(string raw) => Raw = raw;

    public override string ToCompactString() => Raw;
}

public sealed class NdfObjectValue : NdfValue
{
    public NdfObject Object { get; }

    public NdfObjectValue(NdfObject obj) => Object = obj;

    public override string ToCompactString() => $"{Object.TypeName} ({Object.Properties.Count} props)";
}

public sealed class NdfListValue : NdfValue
{
    public bool IsMap { get; set; }
    public List<NdfValue> Items { get; } = [];

    public override string ToCompactString() => IsMap
        ? $"MAP [{Items.Count} entries]"
        : $"[{Items.Count} items]";
}

public sealed class NdfTupleValue : NdfValue
{
    public List<NdfValue> Elements { get; } = [];

    public override string ToCompactString() =>
        $"({string.Join(", ", Elements.Select(e => e.ToCompactString()))})";
}
