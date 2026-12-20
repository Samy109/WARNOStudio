namespace WarnoStudio.Core.Models;

/// <summary>
/// Layer 2: Unifies the old Behavior Editor (Simple Rules) and NDF Editor (Advanced Overrides)
/// so both target the same mod databases without competing or creating separate mods.
/// </summary>
public sealed class DataChangesLayer
{
    public List<BalanceRule> SimpleRules { get; set; } = [];
    public List<NdfOverride> NdfOverrides { get; set; } = [];
    public List<ManualObjectList> ManualLists { get; set; } = [];
    public List<AdditiveOperation> AdditiveOperations { get; set; } = [];
    public List<ProjectTag> Tags { get; set; } = [];
}

/// <summary>
/// A tag this project puts on units: written into each unit's TagSet when the mod is built, so balance rules
/// (Apply To: Tag) and the game itself see it like any of WARNO's own tags.
/// </summary>
public sealed class ProjectTag : ProjectEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "MyTag";
    public string RelativeNdfPath { get; set; } = WarnoRulePresets.Units;
    public List<string> ObjectNames { get; set; } = [];

    public static bool IsValidName(string name) =>
        name.Length is > 0 and <= 64 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_');
}

public sealed class ManualObjectList
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Custom Unit Group";
    public string RelativeNdfPath { get; set; } = WarnoRulePresets.Units;
    public List<string> ObjectNames { get; set; } = [];
}

public enum AdditiveOperationKind
{
    CloneObjectFromTemplate,
    AddPropertyToObject,
    AppendListElement
}

public sealed class AdditiveOperation : ProjectEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public AdditiveOperationKind Kind { get; set; } = AdditiveOperationKind.CloneObjectFromTemplate;
    public string RelativeNdfPath { get; set; } = WarnoRulePresets.Units;
    public string TargetOrTemplateObject { get; set; } = string.Empty;
    public string NewObjectName { get; set; } = string.Empty;
    public string PropertyName { get; set; } = string.Empty;
    public string ValueOrElement { get; set; } = string.Empty;
    public Dictionary<string,string> ReferenceReplacements { get; set; } = new();
    public string? GeneratedGuid { get; set; }
}

public enum RuleOperation
{
    Multiply,
    Add,
    PercentChange,
    Set
}

public sealed class BalanceRule : ProjectEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Balance Rule";
    public string Category { get; set; } = "Units";
    public string RelativeNdfPath { get; set; } = WarnoRulePresets.Units;
    public string TargetFilter { get; set; } = string.Empty;
    public string PropertyPath { get; set; } = "MaxPhysicalDamages";
    public RuleOperation Operation { get; set; } = RuleOperation.PercentChange;
    public double Value { get; set; } = 20.0;
    /// <summary>For a Set on a True/False or choice field: the exact NDF value to write (e.g. True, 'armor', EVisionUnitType/Standard).</summary>
    public string? SetValue { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string ValueText => Operation == RuleOperation.Set && !string.IsNullOrWhiteSpace(SetValue)
        ? SetValue!
        : Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class NdfOverride : ProjectEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RelativeNdfPath { get; set; } = WarnoRulePresets.Units;
    public string ObjectName { get; set; } = string.Empty;
    public string PropertyPath { get; set; } = string.Empty;
    public string NewValue { get; set; } = string.Empty;
    public string? OriginalValue { get; set; }
}

public sealed record RuleEditPreview(
    string RuleOrOverrideName,
    string RelativeNdfPath,
    string ObjectName,
    string PropertyName,
    string OldValue,
    string NewValue,
    int LineNumber,
    string? Warning = null)
{
    public bool HasWarning => !string.IsNullOrEmpty(Warning);
}

public static class WarnoRulePresets
{
    public const string Units="GameData/Generated/Gameplay/TacticalUnits.ndf";
    public static string Canonical(string path)
    {
        var normalized=path.Replace('\\','/');
        return normalized.Equals("GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",StringComparison.OrdinalIgnoreCase)
            ? Units : normalized;
    }
    public static IReadOnlyList<string> CommonNdfFiles { get; } =
    [
        WarnoRulePresets.Units,
        "GameData/Generated/Gameplay/Gfx/Ammunition.ndf",
        "GameData/Generated/Gameplay/Gfx/AmmunitionMissiles.ndf",
        "GameData/Generated/Gameplay/Gfx/WeaponDescriptor.ndf",
        "GameData/Generated/Gameplay/Gfx/BuildingDescriptors.ndf"
    ];

    public static IReadOnlyList<BalanceRule> BuiltInPresets { get; } =
    [
        new()
        {
            Name = "Tank Health +25%",
            Category = "Units",
            RelativeNdfPath = WarnoRulePresets.Units,
            TargetFilter = "Factory:Tanks",
            PropertyPath = "MaxPhysicalDamages",
            Operation = RuleOperation.PercentChange,
            Value = 25
        },
        new()
        {
            Name = "Faster Recon (+20% Speed)",
            Category = "Units",
            RelativeNdfPath = WarnoRulePresets.Units,
            TargetFilter = "Factory:Recons",
            PropertyPath = "MaxSpeedInKmph",
            Operation = RuleOperation.PercentChange,
            Value = 20
        },
        new()
        {
            Name = "Longer Weapon Range (+15%)",
            Category = "Weapons",
            RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf",
            TargetFilter = string.Empty,
            PropertyPath = "MaximumRangeGRU",
            Operation = RuleOperation.PercentChange,
            Value = 15
        },
        new()
        {
            Name = "Cheaper Units (-20% Cost)",
            Category = "Economy",
            RelativeNdfPath = WarnoRulePresets.Units,
            TargetFilter = string.Empty,
            PropertyPath = "Resource_CommandPoints",
            Operation = RuleOperation.PercentChange,
            Value = -20
        }
    ];
}
