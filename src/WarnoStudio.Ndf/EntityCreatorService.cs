using WarnoStudio.Core.Models;

namespace WarnoStudio.Ndf;

public sealed record NewUnitBlueprint(
    string InternalName,
    string Coalition,
    int CommandPoints,
    int MaxHealth,
    int MaxSpeedKmph,
    string WeaponName,
    int WeaponRangeMeters);

public sealed record CreatedUnitBundle(
    string UnitDescriptorName,
    string WeaponDescriptorName,
    string AmmunitionDescriptorName,
    Guid UnitGuid,
    Guid WeaponGuid,
    Guid AmmoGuid,
    IReadOnlyList<NdfOverride> GeneratedOverrides);

/// <summary>
/// Creates a complete, cross-referenced WARNO unit across UniteDescriptor, WeaponDescriptor,
/// and Ammunition with synchronized fresh GUIDs.
/// </summary>
public static class EntityCreatorService
{
    public static CreatedUnitBundle CreateCompleteUnit(NewUnitBlueprint spec)
    {
        var safe = new string(spec.InternalName.Trim().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        if (string.IsNullOrWhiteSpace(safe)) safe = "Custom_Unit";

        var unitName = $"Descriptor_Unit_{safe}";
        var weaponName = $"WeaponDescriptor_{safe}";
        var ammoName = $"Ammo_{safe}_{new string(spec.WeaponName.Where(char.IsLetterOrDigit).ToArray())}";

        var unitGuid = Guid.NewGuid();
        var weaponGuid = Guid.NewGuid();
        var ammoGuid = Guid.NewGuid();

        var overrides = new List<NdfOverride>
        {
            new()
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
                ObjectName = unitName,
                PropertyPath = "DescriptorId",
                NewValue = $"GUID:{{{unitGuid:D}}}",
                Enabled = true
            },
            new()
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
                ObjectName = unitName,
                PropertyPath = "Resource_CommandPoints",
                NewValue = spec.CommandPoints.ToString(),
                Enabled = true
            },
            new()
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
                ObjectName = unitName,
                PropertyPath = "MaxPhysicalDamages",
                NewValue = spec.MaxHealth.ToString(),
                Enabled = true
            },
            new()
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
                ObjectName = unitName,
                PropertyPath = "MaxSpeedInKmph",
                NewValue = $"{spec.MaxSpeedKmph} * KilometrePerHour",
                Enabled = true
            },
            new()
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/WeaponDescriptor.ndf",
                ObjectName = weaponName,
                PropertyPath = "DescriptorId",
                NewValue = $"GUID:{{{weaponGuid:D}}}",
                Enabled = true
            },
            new()
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf",
                ObjectName = ammoName,
                PropertyPath = "DescriptorId",
                NewValue = $"GUID:{{{ammoGuid:D}}}",
                Enabled = true
            },
            new()
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf",
                ObjectName = ammoName,
                PropertyPath = "PorteeMaximale",
                NewValue = $"{spec.WeaponRangeMeters} * Metre",
                Enabled = true
            }
        };

        return new CreatedUnitBundle(unitName, weaponName, ammoName, unitGuid, weaponGuid, ammoGuid, overrides);
    }
}
