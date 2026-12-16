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

/// <summary>Generate a linked clone chain from the current SDK. Other modules and presentation
/// resources retain their template references unless explicitly cloned.</summary>
public static class EntityCreatorService
{
    private const string Gfx="GameData/Generated/Gameplay/Gfx/";
    private const string Abrams="Descriptor_Unit_M1A1_Abrams_US";
    private const string MissileCarrier="Descriptor_Unit_M901_TOW_US";
    public static CreatedUnitBundle CreateCompleteUnit(NewUnitBlueprint spec,Func<string,string>? read=null)
    {
        if(string.IsNullOrWhiteSpace(spec.InternalName) || string.IsNullOrWhiteSpace(spec.TemplateUnitName) ||
            spec.CommandPoints<0 || spec.MaxHealth<=0 || spec.MaxSpeedKmph<0 || spec.WeaponRangeMeters<0 ||
            spec.Coalition is not ("NATO" or "PACT" or "Inherit"))
            throw new ArgumentException("Check name, template, coalition and unit statistics.");
        var safe=new string(spec.InternalName.Trim().Select(c=>char.IsLetterOrDigit(c)?c:'_').ToArray()).Trim('_');
        if(safe.Length==0) throw new ArgumentException("Enter an entity name containing letters or digits.");
        var building=spec.Archetype==EntityArchetype.Building;
        var missile=spec.Archetype==EntityArchetype.MissileUnit;
        var template=spec.TemplateUnitName.Trim();
        if(template==Abrams && building) template="Descriptor_Unit_FOB_BEL";
        if(missile && (template==Abrams || template=="Descriptor_Unit_M901_ITV_US")) template=MissileCarrier;
        var unitName="Descriptor_Unit_"+safe;
        var weaponName="WeaponDescriptor_"+safe;
        var stem=new string(spec.WeaponName.Where(char.IsLetterOrDigit).ToArray());
        if(!building && stem.Length==0) throw new ArgumentException("Enter a weapon name.");
        var ammoName=$"Ammo_{safe}_{stem}";
        var unitGuid=Guid.NewGuid();
        var weaponGuid=Guid.NewGuid();
        var ammoGuid=Guid.NewGuid();
        var ops=new List<AdditiveOperation>();
        var overrides=new List<NdfOverride>();
        var files=new Dictionary<string,string>();
        string Source(string path)
        {
            if(!files.TryGetValue(path,out var source)) files[path]=source=read!(path);
            return source;
        }
        string Body(string path,string name)
        {
            var text=Source(path);
            var header=System.Text.RegularExpressions.Regex.Match(text,@"(?m)^[ \t]*(?:export\s+|private\s+)?"+
                System.Text.RegularExpressions.Regex.Escape(name)+@"\s+is\s+");
            if(!header.Success) throw new InvalidDataException($"Template {name} missing from {path}.");
            var end=text.IndexOf("\n)",header.Index,StringComparison.Ordinal);
            if(end<0) throw new InvalidDataException($"Incomplete template {name}.");
            return text[header.Index..(end+2)];
        }
        AdditiveOperation Clone(string path,string from,string name,Guid guid)
        {
            if(read!=null)
            {
                Body(path,from);
                if(System.Text.RegularExpressions.Regex.IsMatch(Source(path),@"(?m)^(?:export\s+|private\s+)?"+
                    System.Text.RegularExpressions.Regex.Escape(name)+@"\s+is\s+"))
                    throw new InvalidDataException($"{name} already exists.");
            }
            var op=new AdditiveOperation {RelativeNdfPath=path,TargetOrTemplateObject=from,NewObjectName=name,GeneratedGuid=guid.ToString("D")};
            ops.Add(op);
            return op;
        }
        void Set(AdditiveOperation target,string field,object value) => overrides.Add(new(){
            RelativeNdfPath=target.RelativeNdfPath,ObjectName=target.NewObjectName,PropertyPath=field,
            NewValue=Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture)!});
        string? TrySource(string path)
        {
            if (read is null) return null;
            if (files.TryGetValue(path, out var cached)) return cached;
            try
            {
                var loaded = read(path);
                if (!string.IsNullOrEmpty(loaded)) files[path] = loaded;
                return string.IsNullOrEmpty(loaded) ? null : loaded;
            }
            catch
            {
                return null;
            }
        }
        bool HasTemplate(string path, string name)
        {
            var src = TrySource(path);
            return src is not null && System.Text.RegularExpressions.Regex.IsMatch(src,
                @"(?m)^[ \t]*(?:export\s+|private\s+)?" + System.Text.RegularExpressions.Regex.Escape(name) + @"\s+is\s+");
        }
        void TryCloneLinked(AdditiveOperation parentOp, string parentBody, string targetFile, string refRegexPattern, string newName)
        {
            if (read is null) return;
            var match = System.Text.RegularExpressions.Regex.Match(parentBody, refRegexPattern);
            if (!match.Success) return;
            var templateRef = match.Groups[1].Value;
            if (!HasTemplate(targetFile, templateRef) || HasTemplate(targetFile, newName)) return;
            var linkedGuid = Guid.NewGuid();
            var cloned = Clone(targetFile, templateRef, newName, linkedGuid);
            Set(cloned, "DescriptorId", $"GUID:{{{linkedGuid:D}}}");
            parentOp.ReferenceReplacements.TryAdd(templateRef, newName);
        }

        AdditiveOperation? unit=null;
        if(spec.Archetype!=EntityArchetype.WeaponAndEffect)
        {
            unit=Clone(building?Gfx+"BuildingDescriptors.ndf":WarnoRulePresets.Units,template,unitName,unitGuid);
            Set(unit,"DescriptorId",$"GUID:{{{unitGuid:D}}}");
            Set(unit,"Resource_CommandPoints",spec.CommandPoints);
            Set(unit,"MaxPhysicalDamages",spec.MaxHealth);
            if(spec.Coalition!="Inherit") Set(unit,"Coalition","TWargameCoalition/"+spec.Coalition);
            if(!building) Set(unit,"MaxSpeedInKmph",spec.MaxSpeedKmph);

            if (read is not null && spec.IncludeCadavreAndShowroom)
            {
                var unitBody = Body(unit.RelativeNdfPath, template);
                if (building)
                {
                    TryCloneLinked(unit, unitBody, Gfx + "BuildingCadavreDescriptors.ndf",
                        @"/((?:Descriptor_Building_Cadavre|Cadavre)_\w+)\b", $"Descriptor_Building_Cadavre_{safe}");
                }
                else
                {
                    TryCloneLinked(unit, unitBody, Gfx + "UniteCadavreDescriptor.ndf",
                        @"/((?:Descriptor_Unit_Cadavre|Cadavre)_\w+)\b", $"Descriptor_Unit_Cadavre_{safe}");
                    var showRoomTemplate = template.Replace("Descriptor_Unit_", "ShowRoom_", StringComparison.Ordinal);
                    if (HasTemplate(Gfx + "ShowRoomUnits.ndf", showRoomTemplate) && !HasTemplate(Gfx + "ShowRoomUnits.ndf", $"ShowRoom_{safe}"))
                    {
                        var srGuid = Guid.NewGuid();
                        var sr = Clone(Gfx + "ShowRoomUnits.ndf", showRoomTemplate, $"ShowRoom_{safe}", srGuid);
                        Set(sr, "DescriptorId", $"GUID:{{{srGuid:D}}}");
                    }
                }
            }

            if (read is not null && spec.IncludeSoundAndEffects && !building)
            {
                var unitBody = Body(unit.RelativeNdfPath, template);
                TryCloneLinked(unit, unitBody, Gfx + "EffetsSurUnite.ndf",
                    @"/(EffetsSurUnite_\w+)\b", $"EffetsSurUnite_{safe}");
            }
        }
        if(!building)
        {
            var weaponTemplate=template.Replace("Descriptor_Unit_","WeaponDescriptor_",StringComparison.Ordinal);
            if(read!=null && unit!=null)
            {
                var link=System.Text.RegularExpressions.Regex.Match(Body(unit.RelativeNdfPath,template),@"/(WeaponDescriptor_\w+)\b");
                if(!link.Success) throw new InvalidDataException("Selected unit has no weapon descriptor.");
                weaponTemplate=link.Groups[1].Value;
            }
            var weapon=Clone(Gfx+"WeaponDescriptor.ndf",weaponTemplate,weaponName,weaponGuid);
            if(unit!=null) unit.ReferenceReplacements.Add(weaponTemplate,weaponName);
            var ammoPath=Gfx+(missile?"AmmunitionMissiles.ndf":"Ammunition.ndf");
            var ammoTemplate=missile?"Ammo_ATGM_BGM71C_ITOW_x2":"Ammo_Canon_AP_120_mm_L52_M68";
            if(read!=null)
            {
                var ammoFile=Source(ammoPath);
                var candidates=System.Text.RegularExpressions.Regex.Matches(Body(weapon.RelativeNdfPath,weaponTemplate),
                    @"\bAmmunition\s*=\s*[\w~$/]+/(Ammo_\w+)").Select(m=>m.Groups[1].Value)
                    .Where(n=>ammoFile.Contains(n+" is ",StringComparison.Ordinal)).ToList();
                ammoTemplate=candidates.FirstOrDefault(n=>n.Contains(spec.WeaponName,StringComparison.OrdinalIgnoreCase))??
                    candidates.FirstOrDefault()??throw new InvalidDataException($"No compatible ammunition in {weaponTemplate}.");
            }
            weapon.ReferenceReplacements.Add(ammoTemplate,ammoName);
            var ammo=Clone(ammoPath,ammoTemplate,ammoName,ammoGuid);
            Set(ammo,"DescriptorId",$"GUID:{{{ammoGuid:D}}}");
            Set(ammo,"MaximumRangeGRU",spec.WeaponRangeMeters);
            if (read is not null && spec.IncludeSoundAndEffects)
            {
                var ammoBody = Body(ammoPath, ammoTemplate);
                TryCloneLinked(ammo, ammoBody, Gfx + "FireDescriptor.ndf", @"/(FireDescriptor_\w+)\b", $"FireDescriptor_{safe}");
                TryCloneLinked(ammo, ammoBody, Gfx + "SmokeDescriptor.ndf", @"/(SmokeDescriptor_\w+)\b", $"SmokeDescriptor_{safe}");
                TryCloneLinked(ammo, ammoBody, Gfx + "SoundDescriptors.ndf", @"/(SoundDescriptor_\w+)\b", $"SoundDescriptor_{safe}");
            }
            if(missile)
            {
                var descriptor=ammoTemplate.Replace("Ammo_","Descriptor_Missile_");
                if(read!=null)
                {
                    var link=System.Text.RegularExpressions.Regex.Match(Body(ammoPath,ammoTemplate),@"MissileDescriptor\s*=\s*~/(Descriptor_Missile_\w+)");
                    if(!link.Success) throw new InvalidDataException("Missing missile descriptor reference.");
                    descriptor=link.Groups[1].Value;
                }
                var clone=Clone(Gfx+"MissileDescriptors.ndf",descriptor,"Descriptor_Missile_"+safe,Guid.NewGuid());
                ammo.ReferenceReplacements.Add(descriptor,clone.NewObjectName);
            }
        }
        return new(unitName,weaponName,ammoName,unitGuid,weaponGuid,ammoGuid,ops,overrides,
            ops.Select(o=>o.RelativeNdfPath).Distinct().ToList());
    }
}
