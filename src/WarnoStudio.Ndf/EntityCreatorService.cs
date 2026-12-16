using WarnoStudio.Core.Models;

namespace WarnoStudio.Ndf;

public enum EntityArchetype
{
    CompleteUnit,
    MissileUnit,
    Building,
    WeaponAndEffect
}

public sealed record NewUnitBlueprint(
    string InternalName,
    string Coalition,
    int CommandPoints,
    int MaxHealth,
    int MaxSpeedKmph,
    string WeaponName,
    int WeaponRangeMeters,
    EntityArchetype Archetype = EntityArchetype.CompleteUnit,
    string TemplateUnitName = "Descriptor_Unit_M1A1_Abrams_US",
    bool IncludeCadavreAndShowroom = true,
    bool IncludeSoundAndEffects = false);

public sealed record CreatedUnitBundle(
    string UnitDescriptorName,
    string WeaponDescriptorName,
    string AmmunitionDescriptorName,
    Guid UnitGuid,
    Guid WeaponGuid,
    Guid AmmoGuid,
    IReadOnlyList<AdditiveOperation> GeneratedAdditiveOperations,
    IReadOnlyList<NdfOverride> GeneratedOverrides,
    IReadOnlyList<string> TouchedFiles);

/// <summary>
/// Full cross-file WARNO entity creator modeled on WARNO's NDF dependency graph:
/// supports Units (UniteDescriptor -> WeaponDescriptor -> Ammunition + Cadavre + ShowRoom + Sound/Effects),
/// Missile Units (+ AmmunitionMissiles + MissileDescriptors), Buildings (+ BuildingCadavre), and Weapons/Effects.
/// Generates real AdditiveOperations (template clones with fresh GUIDs) plus property overrides.
/// </summary>
public static class EntityCreatorService
{
    public static CreatedUnitBundle CreateCompleteUnit(NewUnitBlueprint spec)
    {
        var safe = new string(spec.InternalName.Trim().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
        if (string.IsNullOrWhiteSpace(safe)) safe = "Custom_Entity";

        var weaponStem = new string(spec.WeaponName.Where(char.IsLetterOrDigit).ToArray());
        if (string.IsNullOrWhiteSpace(weaponStem)) weaponStem = "Primary";

        var unitName = spec.Archetype == EntityArchetype.Building
            ? $"Descriptor_Building_{safe}"
            : $"Descriptor_Unit_{safe}";
        var weaponName = $"WeaponDescriptor_{safe}";
        var ammoName = $"Ammo_{safe}_{weaponStem}";

        var unitGuid = Guid.NewGuid();
        var weaponGuid = Guid.NewGuid();
        var ammoGuid = Guid.NewGuid();

        var ops = new List<AdditiveOperation>();
        var overrides = new List<NdfOverride>();

        void AddClone(string ndfPath, string templateObj, string newObj, Guid guid)
        {
            ops.Add(new AdditiveOperation
            {
                Kind = AdditiveOperationKind.CloneObjectFromTemplate,
                RelativeNdfPath = ndfPath,
                TargetOrTemplateObject = templateObj,
                NewObjectName = newObj,
                GeneratedGuid = guid.ToString("D"),
                Enabled = true
            });
        }

        if (spec.Archetype == EntityArchetype.Building)
        {
            const string bldgPath = "GameData/Generated/Gameplay/Gfx/BuildingDescriptors.ndf";
            const string cadavrePath = "GameData/Generated/Gameplay/Gfx/BuildingCadavreDescriptors.ndf";

            AddClone(bldgPath, spec.TemplateUnitName, unitName, unitGuid);
            overrides.Add(new NdfOverride { RelativeNdfPath = bldgPath, ObjectName = unitName, PropertyPath = "MaxPhysicalDamages", NewValue = spec.MaxHealth.ToString() });

            if (spec.IncludeCadavreAndShowroom)
            {
                AddClone(cadavrePath, spec.TemplateUnitName + "_Cadavre", unitName + "_Cadavre", Guid.NewGuid());
            }
        }
        else if (spec.Archetype == EntityArchetype.WeaponAndEffect)
        {
            const string weaponPath = "GameData/Generated/Gameplay/Gfx/WeaponDescriptor.ndf";
            const string ammoPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf";
            const string effectPath = "GameData/Generated/Gameplay/Gfx/EffetsSurUnite.ndf";
            const string firePath = "GameData/Generated/Gameplay/Gfx/FireDescriptor.ndf";

            AddClone(weaponPath, "WeaponDescriptor_" + StripUnitPrefix(spec.TemplateUnitName), weaponName, weaponGuid);
            AddClone(ammoPath, "Ammo_" + weaponStem, ammoName, ammoGuid);
            overrides.Add(new NdfOverride { RelativeNdfPath = ammoPath, ObjectName = ammoName, PropertyPath = "PorteeMaximale", NewValue = $"{spec.WeaponRangeMeters} * Metre" });

            if (spec.IncludeSoundAndEffects)
            {
                AddClone(effectPath, "Effet_Default", $"Effet_{safe}", Guid.NewGuid());
                AddClone(firePath, "Fire_Default", $"Fire_{safe}", Guid.NewGuid());
            }
        }
        else
        {
            // CompleteUnit or MissileUnit — full WARNO cross-file chain
            const string unitPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf";
            const string weaponPath = "GameData/Generated/Gameplay/Gfx/WeaponDescriptor.ndf";
            const string ammoPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf";

            var templateStem = StripUnitPrefix(spec.TemplateUnitName);
            AddClone(unitPath, spec.TemplateUnitName, unitName, unitGuid);
            AddClone(weaponPath, $"WeaponDescriptor_{templateStem}", weaponName, weaponGuid);
            AddClone(ammoPath, $"Ammo_{weaponStem}", ammoName, ammoGuid);

            overrides.Add(new NdfOverride { RelativeNdfPath = unitPath, ObjectName = unitName, PropertyPath = "DescriptorId", NewValue = $"GUID:{{{unitGuid:D}}}" });
            overrides.Add(new NdfOverride { RelativeNdfPath = unitPath, ObjectName = unitName, PropertyPath = "Resource_CommandPoints", NewValue = spec.CommandPoints.ToString() });
            overrides.Add(new NdfOverride { RelativeNdfPath = unitPath, ObjectName = unitName, PropertyPath = "MaxPhysicalDamages", NewValue = spec.MaxHealth.ToString() });
            overrides.Add(new NdfOverride { RelativeNdfPath = unitPath, ObjectName = unitName, PropertyPath = "MaxSpeedInKmph", NewValue = $"{spec.MaxSpeedKmph} * KilometrePerHour" });
            overrides.Add(new NdfOverride { RelativeNdfPath = weaponPath, ObjectName = weaponName, PropertyPath = "DescriptorId", NewValue = $"GUID:{{{weaponGuid:D}}}" });
            overrides.Add(new NdfOverride { RelativeNdfPath = ammoPath, ObjectName = ammoName, PropertyPath = "DescriptorId", NewValue = $"GUID:{{{ammoGuid:D}}}" });
            overrides.Add(new NdfOverride { RelativeNdfPath = ammoPath, ObjectName = ammoName, PropertyPath = "PorteeMaximale", NewValue = $"{spec.WeaponRangeMeters} * Metre" });

            if (spec.Archetype == EntityArchetype.MissileUnit)
            {
                const string missileAmmoPath = "GameData/Generated/Gameplay/Gfx/AmmunitionMissiles.ndf";
                const string missileDescPath = "GameData/Generated/Gameplay/Gfx/MissileDescriptors.ndf";
                AddClone(missileAmmoPath, $"Ammo_Missile_{weaponStem}", $"Ammo_Missile_{safe}", Guid.NewGuid());
                AddClone(missileDescPath, $"Descriptor_Missile_{templateStem}", $"Descriptor_Missile_{safe}", Guid.NewGuid());
            }

            if (spec.IncludeCadavreAndShowroom)
            {
                AddClone("GameData/Generated/Gameplay/Gfx/UniteCadavreDescriptor.ndf", $"Descriptor_Unit_{templateStem}_Cadavre", $"{unitName}_Cadavre", Guid.NewGuid());
                AddClone("GameData/Generated/Gameplay/Gfx/ShowRoomUnits.ndf", $"ShowRoom_{templateStem}", $"ShowRoom_{safe}", Guid.NewGuid());
            }

            if (spec.IncludeSoundAndEffects)
            {
                AddClone("GameData/Generated/Gameplay/Gfx/SoundDescriptors.ndf", $"Sound_{weaponStem}", $"Sound_{safe}", Guid.NewGuid());
                AddClone("GameData/Generated/Gameplay/Gfx/EffetsSurUnite.ndf", "Effet_Default", $"Effet_{safe}", Guid.NewGuid());
            }
        }

        var touchedFiles = ops.Select(o => o.RelativeNdfPath)
            .Concat(overrides.Select(o => o.RelativeNdfPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CreatedUnitBundle(unitName, weaponName, ammoName, unitGuid, weaponGuid, ammoGuid, ops, overrides, touchedFiles);
    }

    private static string StripUnitPrefix(string name)
    {
        var clean = name.Trim();
        return clean.StartsWith("Descriptor_Unit_", StringComparison.OrdinalIgnoreCase)
            ? clean["Descriptor_Unit_".Length..]
            : clean;
    }
}
