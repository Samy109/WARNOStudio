namespace WarnoStudio.Ndf;

public sealed class NdfDocument
{
    public List<NdfObject> Objects { get; } = [];
    public int SkippedTokens { get; internal set; }

    public NdfObject? FindObject(string name) =>
        Objects.FirstOrDefault(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed class NdfTemplateParameter
{
    public string Name { get; set; } = string.Empty;
    public string? TypeAnnotation { get; set; }
    public NdfValue? DefaultValue { get; set; }
}

public sealed class NdfObject
{
    internal int Start, NameStart, End, Line;
    public bool IsAlias { get; internal set; }
    public bool IsTemplate { get; set; }
    public string? Visibility { get; set; } // "export", "private", "unnamed", "template", or null
    public string Name { get; set; } = string.Empty;
    public string? TypeAnnotation { get; set; }
    public string TypeName { get; set; } = string.Empty;
    public NdfValue? AliasValue { get; set; }
    public List<NdfTemplateParameter> TemplateParameters { get; } = [];
    public List<NdfProperty> MetaProperties { get; } = [];
    public List<NdfProperty> Properties { get; } = [];

    public NdfProperty? FindProperty(string name) =>
        Properties.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed class NdfProperty
{
    internal int Start;
    public string? Visibility { get; set; }
    public bool IsLocalDeclaration { get; set; } // true for `Name is Value`, false for `Name = Value`
    public string? TypeAnnotation { get; set; }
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
    public string? Prefix { get; set; }
    public bool IsMap
    {
        get => string.Equals(Prefix, "MAP", StringComparison.OrdinalIgnoreCase);
        set => Prefix = value ? "MAP" : (IsMap ? null : Prefix);
    }
    public List<NdfValue> Items { get; } = [];

    public override string ToCompactString() => IsMap
        ? $"MAP [{Items.Count} entries]"
        : string.IsNullOrEmpty(Prefix)
            ? $"[{Items.Count} items]"
            : $"{Prefix}[{Items.Count} items]";
}

public sealed class NdfTupleValue : NdfValue
{
    public bool IsGroupedExpression { get; set; }
    public List<NdfValue> Elements { get; } = [];

    public override string ToCompactString() =>
        $"({string.Join(", ", Elements.Select(e => e.ToCompactString()))})";
}

public sealed class NdfBinaryExpressionValue : NdfValue
{
    public NdfValue Left { get; set; }
    public string Operator { get; set; }
    public NdfValue Right { get; set; }

    public NdfBinaryExpressionValue(NdfValue left, string op, NdfValue right)
    {
        Left = left;
        Operator = op;
        Right = right;
    }

    public override string ToCompactString() =>
        $"{Left.ToCompactString()} {Operator} {Right.ToCompactString()}";
}

public sealed class NdfUnaryExpressionValue : NdfValue
{
    public string Operator { get; set; }
    public NdfValue Operand { get; set; }

    public NdfUnaryExpressionValue(string op, NdfValue operand)
    {
        Operator = op;
        Operand = operand;
    }

    public override string ToCompactString() => $"{Operator}{Operand.ToCompactString()}";
}

public sealed class NdfTernaryExpressionValue : NdfValue
{
    public NdfValue Condition { get; set; }
    public NdfValue WhenTrue { get; set; }
    public NdfValue WhenFalse { get; set; }

    public NdfTernaryExpressionValue(NdfValue condition, NdfValue whenTrue, NdfValue whenFalse)
    {
        Condition = condition;
        WhenTrue = whenTrue;
        WhenFalse = whenFalse;
    }

    public override string ToCompactString() =>
        $"{Condition.ToCompactString()} ? {WhenTrue.ToCompactString()} : {WhenFalse.ToCompactString()}";
}

public sealed class NdfDeclarationValue : NdfValue
{
    public string? Visibility { get; set; }
    public string Name { get; set; }
    public string? TypeAnnotation { get; set; }
    public NdfValue Value { get; set; }

    public NdfDeclarationValue(string? visibility, string name, string? typeAnnotation, NdfValue value)
    {
        Visibility = visibility;
        Name = name;
        TypeAnnotation = typeAnnotation;
        Value = value;
    }

    public override string ToCompactString() =>
        string.IsNullOrEmpty(Visibility)
            ? $"{Name} is {Value.ToCompactString()}"
            : $"{Visibility} {Name} is {Value.ToCompactString()}";
}
