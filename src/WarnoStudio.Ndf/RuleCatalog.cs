using System.Globalization;
using System.Text.RegularExpressions;

namespace WarnoStudio.Ndf;

public enum RuleValueKind
{
    Number,
    Boolean,
    Choice
}

/// <summary>One way to pick the objects a rule changes, as the rule engine reads it ("Factory:Tanks").</summary>
public sealed record RuleFilterOption(string Kind, string Value, string Display, int Count)
{
    /// <summary>The objects this filter picks (empty for manual lists and single objects).</summary>
    public IReadOnlyList<string> Members { get; init; } = [];

    public string FilterText => Kind == RuleCatalog.AllKind ? "" : $"{Kind}:{Value}";
    public override string ToString() => Display;
}

/// <summary>A field a rule can change, with what the game data shows about its values.</summary>
public sealed record RulePropertyOption(
    string Name,
    RuleValueKind Kind,
    int ObjectCount,
    bool WholeNumbers,
    decimal? Min,
    decimal? Max,
    IReadOnlyList<string> Values)
{
    public string Display => ObjectCount == 0 ? $"{Name}  ·  not in this file" : Kind switch
    {
        RuleValueKind.Number => $"{Name}  ·  {(WholeNumbers ? "whole number" : "number")}  ·  {ObjectCount} object(s)  ·  {Min:0.####} to {Max:0.####}",
        RuleValueKind.Boolean => $"{Name}  ·  True / False  ·  {ObjectCount} object(s)",
        _ => $"{Name}  ·  {Values.Count} value(s)  ·  {ObjectCount} object(s)"
    };

    public override string ToString() => Display;
}

/// <summary>
/// Reads WARNO NDF text and lists what a balance rule can target in it: the factories, tags and objects to filter
/// on, and every field the rule engine can change, with its value type. Several texts (vanilla plus the project's
/// source mods) can be combined so that mod-added factories, tags, units and fields show up too.
/// </summary>
public sealed class RuleCatalog
{
    public const string AllKind = "All";
    public const string FactoryKind = "Factory";
    public const string TagKind = "Tag";
    public const string NameKind = "Name";
    public const string ListKind = "List";
    private const int MaxChoices = 400;

    public IReadOnlyList<RuleFilterOption> Factories { get; private init; } = [];
    public IReadOnlyList<RuleFilterOption> Tags { get; private init; } = [];
    public IReadOnlyList<RuleFilterOption> Objects { get; private init; } = [];
    public IReadOnlyList<RulePropertyOption> Properties { get; private init; } = [];

    private static readonly Regex Numeric = new(@"^([+-]?\d+(?:\.\d+)?(?:[Ee][+-]?\d+)?)(\s*\*\s*[A-Za-z_]\w*)?$", RegexOptions.CultureInvariant);

    private sealed class Field
    {
        public readonly HashSet<string> Objects = new(StringComparer.Ordinal);
        public readonly HashSet<string> Values = new(StringComparer.Ordinal);
        public bool AllNumeric = true, AllBool = true, Whole = true, Compound;
        public decimal Min = decimal.MaxValue, Max = decimal.MinValue;
    }

    public static RuleCatalog Build(IEnumerable<string> ndfTexts)
    {
        var factories = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var tags = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var objects = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var fields = new Dictionary<string, Field>(StringComparer.OrdinalIgnoreCase);

        foreach (var text in ndfTexts)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            foreach (var obj in NdfParser.Parse(text).Objects)
            {
                if (obj.IsAlias || obj.Name.Length == 0) continue;
                objects.Add(obj.Name);
                foreach (var (path, value) in NdfPatcher.Fields(obj))
                {
                    var leaf = path.Split('.').Last();
                    if (leaf.Equals("FactoryType", StringComparison.OrdinalIgnoreCase))
                    {
                        var factory = value.ToCompactString().Split('/').Last().Trim();
                        if (factory.Length > 0) Add(factories, factory, obj.Name);
                    }
                    if (leaf.Equals("TagSet", StringComparison.OrdinalIgnoreCase) && value is NdfListValue tagList)
                        foreach (var tag in tagList.Items.OfType<NdfPrimitiveValue>().Select(t => t.Raw.Trim('\'', '"')).Where(t => t.Length > 0))
                            Add(tags, tag, obj.Name);

                    // The rule engine changes single values; list items ("[3]") are reached through their parent path.
                    if (leaf.EndsWith(']')) continue;
                    if (!fields.TryGetValue(leaf, out var f)) fields[leaf] = f = new Field();
                    f.Objects.Add(obj.Name);
                    if (value is not (NdfPrimitiveValue or NdfBinaryExpressionValue))
                    {
                        f.Compound = true;
                        continue;
                    }
                    var raw = value.ToCompactString().Trim();
                    var m = Numeric.Match(raw);
                    if (m.Success && decimal.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    {
                        f.Min = Math.Min(f.Min, number);
                        f.Max = Math.Max(f.Max, number);
                        if (m.Groups[1].Value.Contains('.') || m.Groups[1].Value.Contains('e', StringComparison.OrdinalIgnoreCase)) f.Whole = false;
                        f.AllBool = false;
                    }
                    else
                    {
                        f.AllNumeric = false;
                        if (!raw.Equals("True", StringComparison.OrdinalIgnoreCase) && !raw.Equals("False", StringComparison.OrdinalIgnoreCase)) f.AllBool = false;
                    }
                    if (f.Values.Count <= MaxChoices) f.Values.Add(raw);
                }
            }
        }

        var properties = new List<RulePropertyOption>();
        foreach (var (name, f) in fields.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Fields that only hold objects or lists can't be changed by a balance rule.
            if (f.Compound && f.Values.Count == 0) continue;
            if (f.AllNumeric && f.Values.Count > 0)
                properties.Add(new(name, RuleValueKind.Number, f.Objects.Count, f.Whole, f.Min, f.Max, []));
            else if (f.AllBool && f.Values.Count > 0)
                properties.Add(new(name, RuleValueKind.Boolean, f.Objects.Count, true, null, null, ["True", "False"]));
            else if (f.Values.Count is > 0 and <= MaxChoices && !f.AllNumeric)
                properties.Add(new(name, RuleValueKind.Choice, f.Objects.Count, false, null, null,
                    f.Values.OrderBy(v => v, StringComparer.OrdinalIgnoreCase).ToList()));
        }

        static List<RuleFilterOption> Options(string kind, Dictionary<string, HashSet<string>> map) =>
            map.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
               .Select(kv => new RuleFilterOption(kind, kv.Key, $"{kv.Key}  ({kv.Value.Count})", kv.Value.Count)
               {
                   Members = kv.Value.OrderBy(o => o, StringComparer.OrdinalIgnoreCase).ToList()
               }).ToList();

        return new RuleCatalog
        {
            Factories = Options(FactoryKind, factories),
            Tags = Options(TagKind, tags),
            Objects = objects.Select(o => new RuleFilterOption(NameKind, o, o, 1)).ToList(),
            Properties = properties
        };
    }

    private static void Add(Dictionary<string, HashSet<string>> map, string key, string obj)
    {
        if (!map.TryGetValue(key, out var set)) map[key] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(obj);
    }
}
