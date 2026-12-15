namespace WarnoStudio.Core.Models;

/// <summary>
/// Layer 2: Unifies the old Behavior Editor (Simple Rules) and NDF Editor (Advanced Overrides)
/// so both target the same mod databases without competing or creating separate mods.
/// </summary>
public sealed class DataChangesLayer
{
    public List<BalanceRule> SimpleRules { get; set; } = [];
    public List<NdfOverride> NdfOverrides { get; set; } = [];
}

public enum RuleOperation
{
    Multiply,
    Add,
    PercentChange,
    Set
}

public sealed class BalanceRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Balance Rule";
    public string Category { get; set; } = "Units";
    public string RelativeNdfPath { get; set; } = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf";
    public string TargetFilter { get; set; } = string.Empty;
    public string PropertyPath { get; set; } = "MaxPhysicalDamages";
    public RuleOperation Operation { get; set; } = RuleOperation.PercentChange;
    public double Value { get; set; } = 20.0;
    public bool Enabled { get; set; } = true;
}

public sealed class NdfOverride
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RelativeNdfPath { get; set; } = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf";
    public string ObjectName { get; set; } = string.Empty;
    public string PropertyPath { get; set; } = string.Empty;
    public string NewValue { get; set; } = string.Empty;
    public string? OriginalValue { get; set; }
    public bool Enabled { get; set; } = true;
}

public sealed record RuleEditPreview(
    string RuleOrOverrideName,
    string RelativeNdfPath,
    string ObjectName,
    string PropertyName,
    string OldValue,
    string NewValue,
    int LineNumber);

public static class WarnoRulePresets
{
    public static IReadOnlyList<string> CommonNdfFiles { get; } =
    [
        "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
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
            RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
            TargetFilter = "Tank",
            PropertyPath = "MaxPhysicalDamages",
            Operation = RuleOperation.PercentChange,
            Value = 25
        },
        new()
        {
            Name = "Faster Recon (+20% Speed)",
            Category = "Units",
            RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
            TargetFilter = "Reco",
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
            PropertyPath = "PorteeMaximale",
            Operation = RuleOperation.PercentChange,
            Value = 15
        },
        new()
        {
            Name = "Cheaper Units (-20% Cost)",
            Category = "Economy",
            RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
            TargetFilter = string.Empty,
            PropertyPath = "Resource_CommandPoints",
            Operation = RuleOperation.PercentChange,
            Value = -20
        }
    ];
}
