using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf;
using WarnoStudio.Ndf.Binary;
using WarnoStudio.Warno;
using Xunit;

namespace WarnoStudio.Tests;

public sealed class CoreAndNdfTests
{
    [Fact]
    public void ProjectStore_RoundTrips_AllUnifiedLayers()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WarnoStudioTests_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProjectStore(tempDir);
            var project = new ModProject
            {
                Name = "Combined Realism Overhaul",
                Description = "Merges two mods + custom tank armor + custom scenario"
            };
            project.Sources.Entries.Add(new SourceModEntry { ModName = "ModA", Kind = SourceModKind.WorkshopCompiled, WorkshopId = "12345" });
            project.Data.SimpleRules.Add(new BalanceRule { Name = "Tougher Tanks", TargetFilter = "Tag: Tank", Value = 25 });
            project.Data.NdfOverrides.Add(new NdfOverride { ObjectName = "Descriptor_Unit_M1A1", PropertyPath = "MaxSpeed", NewValue = "72" });
            project.Scenarios.Entries.Add(new ScenarioEntry { SourceScenarioName = "Conq_2x2_Death_Row", TargetMode = SkirmishGameMode.Destruction });

            store.Save(project);
            var loaded = store.LoadAll();

            Assert.Single(loaded);
            Assert.Equal("Combined Realism Overhaul", loaded[0].Name);
            Assert.Single(loaded[0].Sources.Entries);
            Assert.Single(loaded[0].Data.SimpleRules);
            Assert.Single(loaded[0].Data.NdfOverrides);
            Assert.Single(loaded[0].Scenarios.Entries);
            Assert.False(loaded[0].RequiresRuntimeLoader);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BuildPlanner_AllowsEditableAndCompiledSourcesTogether()
    {
        var project = new ModProject { Name = "Mixed" };
        project.Sources.Entries.Add(new SourceModEntry { ModName = "Local", Kind = SourceModKind.EditableLocal });
        project.Sources.Entries.Add(new SourceModEntry { ModName = "Workshop", Kind = SourceModKind.WorkshopCompiled });

        var plan = new BuildPlanner().Plan(project);

        Assert.DoesNotContain(plan.Steps, s => s.Severity == BuildStepSeverity.Error);
        Assert.Contains(plan.Steps, s => s.Stage.EndsWith(". Build"));

        project.Data.SimpleRules.Add(new BalanceRule { Name = "Range +10%" });
        Assert.DoesNotContain(new BuildPlanner().Plan(project).Steps, s => s.Severity == BuildStepSeverity.Error);
    }

    [Fact]
    public void BuildPlanner_DetectsMultiplayerSafety_AndGeneratesOrderedSteps()
    {
        var planner = new BuildPlanner();
        var project = new ModProject { Name = "Tactical Pack" };
        project.Sources.Entries.Add(new SourceModEntry { ModName = "BaseModA" });
        project.Sources.Entries.Add(new SourceModEntry { ModName = "BaseModB" });
        project.Data.SimpleRules.Add(new BalanceRule { Name = "Range +10%" });
        project.AiLogic.Enabled = true;
        project.AiLogic.Graphs.Add(new LogicGraph { Name = "Smart Retreat", Enabled = true });

        var plan = planner.Plan(project);

        Assert.False(plan.UsesVanillaBase);
        Assert.Equal(2, plan.ActiveSourceModCount);
        Assert.True(plan.RequiresRuntimeLoader);
        Assert.False(plan.IsMultiplayerSafe);
        Assert.Contains(plan.Steps, s => s.Stage == "1. Base" && s.Description.Contains("BaseModA"));
        Assert.Contains(plan.Steps, s => s.Stage.EndsWith(". Runtime Mod Loader") && s.Severity == BuildStepSeverity.Warning);
    }

    [Fact]
    public void NdfParser_ParsesWarnoObjectsListsMapsAndExpressions()
    {
        const string sample = """
            // Sample WARNO Unit Descriptor
            export Descriptor_Unit_M1A1_US is TEntityDescriptor
            (
                DescriptorId = GUID:{12345678-1234-1234-1234-1234567890ab}
                ClassNameForDebug = 'Unit_M1A1_US'
                ModulesDescriptors = [
                    TTypeUnitModuleDescriptor
                    (
                        Nationalite = ECoalition/NATO
                        MaxSpeed = 72 * KilometrePerHour
                    ),
                    TDamageModuleDescriptor
                    (
                        MaxPhysicalDamages = 10
                        Resistances = MAP [
                            ('Front', 20),
                            ('Side', 10)
                        ]
                    )
                ]
            )
            """;

        var doc = NdfParser.Parse(sample);

        var unit = Assert.Single(doc.Objects);
        Assert.Equal("export", unit.Visibility);
        Assert.Equal("Descriptor_Unit_M1A1_US", unit.Name);
        Assert.Equal("TEntityDescriptor", unit.TypeName);
        Assert.Equal("GUID:{12345678-1234-1234-1234-1234567890ab}", unit.FindProperty("DescriptorId")?.Value.ToCompactString());

        var modules = Assert.IsType<NdfListValue>(unit.FindProperty("ModulesDescriptors")?.Value);
        Assert.Equal(2, modules.Items.Count);

        var firstMod = Assert.IsType<NdfObjectValue>(modules.Items[0]);
        Assert.Equal("72 * KilometrePerHour", firstMod.Object.FindProperty("MaxSpeed")?.Value.ToCompactString());

        var written = NdfWriter.Write(doc);
        var reparsed = NdfParser.Parse(written);
        Assert.Single(reparsed.Objects);
        Assert.Equal("Descriptor_Unit_M1A1_US", reparsed.Objects[0].Name);
    }

    [Fact]
    public void IniDocument_ParsesWarnoModConfig()
    {
        const string ini = """
            [Properties]
            Name = Freedom Mod
            ModGenVersion = 134567
            DeckFormatVersion = 4
            TagList = Gameplay, Units, Realism
            """;

        var doc = IniDocument.Parse(ini);

        Assert.Equal("Freedom Mod", doc.Get("Properties", "Name"));
        Assert.Equal(134567, doc.GetInt("Properties", "ModGenVersion"));
        Assert.Equal(4, doc.GetInt("Properties", "DeckFormatVersion"));
    }

    [Fact]
    public void NdfPatcher_AppliesBalanceRule_WithFilterAndPreservesUnitSuffixAndComments()
    {
        const string ndf = """
            // Tanks
            export Descriptor_Unit_M1A1_Tank_US is TEntityDescriptor
            (
                MaxPhysicalDamages = 10 // base hp
                MaxSpeedInKmph = 70 * KilometrePerHour
            )

            export Descriptor_Unit_Infantry_US is TEntityDescriptor
            (
                MaxPhysicalDamages = 8
            )
            """;

        var rule = new BalanceRule
        {
            Name = "Tank HP +50%",
            TargetFilter = "Tank",
            PropertyPath = "MaxPhysicalDamages",
            Operation = RuleOperation.PercentChange,
            Value = 50
        };

        var result = NdfPatcher.ApplyRule(ndf, rule);

        var edit = Assert.Single(result.Edits);
        Assert.Equal("Descriptor_Unit_M1A1_Tank_US", edit.ObjectName);
        Assert.Equal("10", edit.OldValue);
        Assert.Equal("15", edit.NewValue);
        Assert.Contains("MaxPhysicalDamages = 15 // base hp", result.PatchedText);
        Assert.Contains("MaxPhysicalDamages = 8", result.PatchedText);
    }

    [Fact]
    public void NdfPatcher_AppliesDirectOverride_OnlyToTargetObject()
    {
        const string ndf = """
            export Descriptor_Unit_M1A1_US is TEntityDescriptor
            (
                MaxSpeedInKmph = 70 * KilometrePerHour
            )
            export Descriptor_Unit_T80_SOV is TEntityDescriptor
            (
                MaxSpeedInKmph = 68 * KilometrePerHour
            )
            """;

        var ov = new NdfOverride
        {
            ObjectName = "Descriptor_Unit_M1A1_US",
            PropertyPath = "MaxSpeedInKmph",
            NewValue = "85 * KilometrePerHour"
        };

        var result = NdfPatcher.ApplyOverride(ndf, ov);

        var edit = Assert.Single(result.Edits);
        Assert.Equal("70 * KilometrePerHour", edit.OldValue);
        Assert.Equal("85 * KilometrePerHour", edit.NewValue);
        Assert.Contains("MaxSpeedInKmph = 85 * KilometrePerHour", result.PatchedText);
        Assert.Contains("MaxSpeedInKmph = 68 * KilometrePerHour", result.PatchedText);
    }

    [Fact]
    public void NdfThreeWayMerger_KeepsIndependentChanges_AndReportsConflicts()
    {
        const string vanilla = """
            export Descriptor_Unit_M1A1_US is TEntityDescriptor
            (
                MaxPhysicalDamages = 10
                MaxSpeedInKmph = 70
                CommandPoints = 250
            )
            """;

        const string primary = """
            export Descriptor_Unit_M1A1_US is TEntityDescriptor
            (
                MaxPhysicalDamages = 14
                MaxSpeedInKmph = 70
                CommandPoints = 280
            )
            """;

        const string secondary = """
            export Descriptor_Unit_M1A1_US is TEntityDescriptor
            (
                MaxPhysicalDamages = 12
                MaxSpeedInKmph = 82
                CommandPoints = 250
            )
            """;

        var merge = NdfThreeWayMerger.Merge(vanilla, "PrimaryMod", primary, "SecondaryMod", secondary);

        Assert.Contains("MaxPhysicalDamages = 14", merge.MergedText); // primary wins conflict
        Assert.Contains("MaxSpeedInKmph = 82", merge.MergedText);     // secondary's independent edit kept!
        Assert.Contains("CommandPoints = 280", merge.MergedText);     // primary's independent edit kept!
        var conflict = Assert.Single(merge.Conflicts);
        Assert.Equal("MaxPhysicalDamages", conflict.PropertyName);
        Assert.Equal("PrimaryMod", conflict.WinningMod);
        Assert.Equal("14", conflict.WinningValue);
        Assert.Equal("12", conflict.LosingValue);
    }

    [Fact]
    public void MergePlannerService_DetectsSingleSourceIdenticalAndPriorityConflict()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "WarnoMergePlanTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var modA = Path.Combine(tempRoot, "Workshop", "1001");
            var modB = Path.Combine(tempRoot, "Workshop", "1002");
            Directory.CreateDirectory(Path.Combine(modA, "GameData"));
            Directory.CreateDirectory(Path.Combine(modB, "GameData"));

            File.WriteAllText(Path.Combine(modA, "GameData", "OnlyA.dat"), "AAA");
            File.WriteAllText(Path.Combine(modA, "GameData", "Same.dat"), "IDENTICAL");
            File.WriteAllText(Path.Combine(modB, "GameData", "Same.dat"), "IDENTICAL");
            File.WriteAllText(Path.Combine(modA, "GameData", "Conflict.dat"), "FROM_A");
            File.WriteAllText(Path.Combine(modB, "GameData", "Conflict.dat"), "FROM_B");

            var paths = new WarnoPaths(tempRoot, Path.Combine(tempRoot, "Mods"), Path.Combine(tempRoot, "Workshop"), Path.Combine(tempRoot, "Saved"));
            var project = new ModProject { Name = "TestPack" };
            project.Sources.Entries.Add(new SourceModEntry { ModName = "ModA", Kind = SourceModKind.WorkshopCompiled, LocalPath = modA });
            project.Sources.Entries.Add(new SourceModEntry { ModName = "ModB", Kind = SourceModKind.WorkshopCompiled, LocalPath = modB });

            var report = new MergePlannerService().Analyze(paths, project);

            Assert.Equal(2, report.SourceModCount);
            Assert.Equal(3, report.TotalFiles);
            Assert.Equal(1, report.ConflictCount);
            Assert.Contains(report.Decisions, d => d.RelativePath == "GameData/OnlyA.dat" && d.Kind == MergeDecisionKind.SingleSource);
            Assert.Contains(report.Decisions, d => d.RelativePath == "GameData/Same.dat" && d.Kind == MergeDecisionKind.Identical);
            Assert.Contains(report.Decisions, d => d.RelativePath == "GameData/Conflict.dat" && d.Kind == MergeDecisionKind.PriorityConflict && d.WinningMod == "ModA");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void RuntimeNodeCatalog_LoadsPlainNodesAndAll84HooksFromEventsTsv()
    {
        var tsvPath = Path.Combine(
            "e:\\Backup\\Coding Projects\\WARNOStudio\\src\\WarnoStudio.App\\Assets\\wml\\events.tsv");
        var catalog = new RuntimeNodeCatalog(tsvPath);

        Assert.True(catalog.PlainNodes.Count >= 15);
        Assert.True(catalog.AllNodes.Count > catalog.PlainNodes.Count + 70);
        Assert.Contains(catalog.AllNodes, n => n.TypeKey == "hook:Brain_ProcessGenerator");
        Assert.Contains(catalog.PlainNodes, n => n.Category == "4. Game Rules");
    }

    [Fact]
    public void RuntimeLoaderService_InstallsDeploysGraphsAndUninstallsCleanly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "WarnoLoaderTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var warnoDir = Path.Combine(tempRoot, "WARNO");
            var assetsDir = Path.Combine(tempRoot, "wml-assets");
            Directory.CreateDirectory(warnoDir);
            Directory.CreateDirectory(assetsDir);

            File.WriteAllText(Path.Combine(assetsDir, "XINPUT9_1_0.dll"), "MOCK_LOADER");
            File.WriteAllText(Path.Combine(assetsDir, "graphs.dll"), "MOCK_GRAPHS");
            File.WriteAllText(Path.Combine(assetsDir, "wml.ini"), "[wml]\n");

            var paths = new WarnoPaths(warnoDir, Path.Combine(warnoDir, "Mods"), Path.Combine(tempRoot, "Workshop"), Path.Combine(tempRoot, "Saved"));
            var project = new ModProject { Name = "RuntimeMod" };
            project.AiLogic.Enabled = true;
            project.AiLogic.Graphs.Add(RuntimeNodeCatalog.CreateStarterTemplates()[0]);

            var service = new RuntimeLoaderService(assetsDir);
            Assert.True(service.IsLoaderBundled);
            Assert.False(service.IsInstalled(paths));

            service.InstallAndDeployGraphs(paths, project);
            Assert.True(service.IsInstalled(paths));
            Assert.Single(Directory.GetFiles(Path.Combine(warnoDir, "wml", "graphs"), "*.wmlgraph"));

            Assert.True(service.Uninstall(paths));
            Assert.False(service.IsInstalled(paths));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ScenarioScanner_SwapsConquestAndDestructionModeTags()
    {
        Assert.Equal("_2x2_Death_Row_DEST", ScenarioScanner.SwapModeTag("_2x2_Death_Row_CONQ", SkirmishGameMode.Destruction));
        Assert.Equal("_2x2_Death_Row_CONQ", ScenarioScanner.SwapModeTag("_2x2_Death_Row_DEST", SkirmishGameMode.Conquest));
    }

    [Fact]
    public void NdfBinaryContainer_RoundTripsZstd_AndMergerDetectsVanillaBaseline()
    {
        var bodyA = System.Text.Encoding.ASCII.GetBytes("TOC0\0\0\0\0VANILLA_PAYLOAD_DATA");
        var bodyB = System.Text.Encoding.ASCII.GetBytes("TOC0\0\0\0\0MODIFIED_PAYLOAD_XYZ");

        var vanillaBin = NdfBinaryContainer.Compress(bodyA, NdfBinaryContainer.HeaderSize);
        var secondaryBin = NdfBinaryContainer.Compress(bodyB, NdfBinaryContainer.HeaderSize);

        Assert.True(NdfBinaryContainer.IsBinaryNdf(vanillaBin));
        var decompressed = NdfBinaryContainer.Decompress(vanillaBin);
        Assert.Equal(NdfBinaryContainer.HeaderSize + bodyA.Length, decompressed.LogicalBytes.Length);

        var merge = BinaryNdfInspector.MergeCompiledDatabases(vanillaBin, "PrimaryUntouched", vanillaBin, "SecondaryEdited", secondaryBin);
        Assert.True(merge.WasMerged);
        Assert.Equal(secondaryBin, merge.ResultingBytes);
    }

    [Fact]
    public void EntityCreator_And_IntegrityChecker_ValidateGuids()
    {
        var bundle = EntityCreatorService.CreateCompleteUnit(new NewUnitBlueprint("M1A2_Test", "NATO", 280, 12, 72, "120mm", 2275));
        Assert.Equal(7, bundle.GeneratedOverrides.Count);

        var project = new ModProject { Name = "GuidTest" };
        project.Data.NdfOverrides.AddRange(bundle.GeneratedOverrides);
        var okIssues = CrossFileIntegrityChecker.Check(project);
        Assert.Single(okIssues);
        Assert.Equal(IntegritySeverity.Ok, okIssues[0].Severity);

        // Introduce duplicate GUID -> must report Error
        project.Data.NdfOverrides.Add(new NdfOverride
        {
            ObjectName = "DuplicateUnit",
            PropertyPath = "DescriptorId",
            NewValue = $"GUID:{{{bundle.UnitGuid:D}}}"
        });
        var errIssues = CrossFileIntegrityChecker.Check(project);
        Assert.Contains(errIssues, i => i.Severity == IntegritySeverity.Error && i.Message.Contains("Duplicate GUID"));
    }

    [Fact]
    public void WmlGraphSerializer_RoundTripsExactWmlgraph1Format()
    {
        var template = RuntimeNodeCatalog.CreateStarterTemplates()[0];
        var serialized = WmlGraphSerializer.Write(template);

        Assert.StartsWith("wmlgraph 1", serialized);
        Assert.Contains("node 1 event_Brain_ProcessGenerator", serialized);
        Assert.Contains("link 1 then 2 exec", serialized);

        var reparsed = WmlGraphSerializer.Read(serialized);
        Assert.Equal(template.Name, reparsed.Name);
        Assert.Equal(template.Nodes.Count, reparsed.Nodes.Count);
        Assert.Equal(template.Edges.Count, reparsed.Edges.Count);
    }

    [Fact]
    public void ProjectStore_RenamingProject_DoesNotLeaveDuplicateFileBehind()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WarnoRenameTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProjectStore(tempDir);
            var project = new ModProject { Name = "Original Name" };
            store.Save(project);

            project.Name = "Renamed Modpack";
            store.Save(project);

            var loaded = store.LoadAll();
            Assert.Single(loaded);
            Assert.Equal("Renamed Modpack", loaded[0].Name);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProjectStore_ExportsAndImports_ProjectsAndRulesProfiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "WarnoExportImportTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var store = new ProjectStore(Path.Combine(tempDir, "Projects"));
            var original = new ModProject { Name = "Shared Overhaul" };
            original.Data.SimpleRules.Add(new BalanceRule { Name = "Tank +20%", Value = 20 });

            var exportedProjPath = Path.Combine(tempDir, "shared.warnoproject.json");
            ProjectStore.ExportProjectToFile(original, exportedProjPath);
            var importedProj = store.ImportProjectFromFile(exportedProjPath);

            Assert.Equal("Shared Overhaul", importedProj.Name);
            Assert.NotEqual(original.Id, importedProj.Id);
            Assert.Single(importedProj.Data.SimpleRules);

            var exportedRulesPath = Path.Combine(tempDir, "rules.warnorules.json");
            ProjectStore.ExportDataProfileToFile(original.Data, exportedRulesPath);
            var importedRules = ProjectStore.ImportDataProfileFromFile(exportedRulesPath);

            Assert.Single(importedRules.SimpleRules);
            Assert.Equal("Tank +20%", importedRules.SimpleRules[0].Name);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ModMaintenanceService_DetectsOutdatedRevisionAndBaseZip_AndDeletesBuiltModCleanly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "WarnoMaintTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var warnoDir = Path.Combine(tempRoot, "WARNO");
            var modsDir = Path.Combine(warnoDir, "Mods");
            var savedDir = Path.Combine(tempRoot, "Saved");
            Directory.CreateDirectory(Path.Combine(warnoDir, "Data", "PC", "136000"));
            Directory.CreateDirectory(Path.Combine(modsDir, "ModData"));
            Directory.CreateDirectory(Path.Combine(modsDir, "MyPack"));
            Directory.CreateDirectory(Path.Combine(savedDir, "MyPack"));

            File.WriteAllText(Path.Combine(modsDir, "ModData", "base.zip"), "NEW_PATCH_BASE_ZIP");
            File.WriteAllText(Path.Combine(modsDir, "MyPack", "base.zip"), "OLD_PATCH_BASE_ZIP");

            File.WriteAllText(Path.Combine(savedDir, "MyPack", "Config.ini"), "[Properties]\nModGenVersion = 135000\n[Config]\n");
            File.WriteAllText(Path.Combine(savedDir, "Config.ini"), "[General]\nActivatedMods = MyPack|OtherMod|;\n");

            var paths = new WarnoPaths(warnoDir, modsDir, Path.Combine(tempRoot, "Workshop"), savedDir);
            var project = new ModProject { Name = "MyPack" };
            foreach(var root in new[]{savedDir,modsDir})
                File.WriteAllText(Path.Combine(root,"MyPack","warnostudio-project.txt"),$"Created by WARNO Studio for project {project.Id}");
            var service = new ModMaintenanceService();

            var status = service.CheckOne(paths, project);
            Assert.True(status.IsBuilt);
            Assert.True(status.IsOutdated);
            Assert.Contains(status.Reasons, r => r.Contains("135000") && r.Contains("136000"));
            Assert.Contains(status.Reasons, r => r.Contains("base.zip"));

            service.DeleteBuiltMod(paths, project);
            Assert.False(Directory.Exists(Path.Combine(savedDir, "MyPack")));
            Assert.False(Directory.Exists(Path.Combine(modsDir, "MyPack")));
            Assert.DoesNotContain("MyPack", new ActivatedModsService().ReadActivated(paths));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void NdfPatcher_SupportsManualLists_AndAllAdditiveOperations()
    {
        const string ndf = """
            export Descriptor_Unit_M1A1_US is TEntityDescriptor
            (
                DescriptorId = GUID:{11111111-1111-1111-1111-111111111111}
                MaxPhysicalDamages = 10
                TagSet = [ 'Tank', 'NATO' ]
            )
            export Descriptor_Unit_T80_SOV is TEntityDescriptor
            (
                DescriptorId = GUID:{22222222-2222-2222-2222-222222222222}
                MaxPhysicalDamages = 10
            )
            """;

        // 1. Manual List targeting only M1A1
        var manualList = new ManualObjectList
        {
            Name = "NATO Heavies",
            ObjectNames = ["Descriptor_Unit_M1A1_US"]
        };
        var listRule = new BalanceRule
        {
            Name = "Manual List HP +50%",
            TargetFilter = "List:NATO Heavies",
            PropertyPath = "MaxPhysicalDamages",
            Operation = RuleOperation.PercentChange,
            Value = 50
        };
        var listRes = NdfPatcher.ApplyRule(ndf, listRule, [manualList]);
        Assert.Single(listRes.Edits);
        Assert.Equal("Descriptor_Unit_M1A1_US", listRes.Edits[0].ObjectName);

        // 2. Additive: AppendListElement
        var appendRes = NdfPatcher.ApplyAdditive(listRes.PatchedText, new AdditiveOperation
        {
            Kind = AdditiveOperationKind.AppendListElement,
            TargetOrTemplateObject = "Descriptor_Unit_M1A1_US",
            PropertyName = "TagSet",
            ValueOrElement = "'Elite'"
        });
        Assert.Contains("'Elite'", appendRes.PatchedText);

        // 3. Additive: AddPropertyToObject
        var addPropRes = NdfPatcher.ApplyAdditive(appendRes.PatchedText, new AdditiveOperation
        {
            Kind = AdditiveOperationKind.AddPropertyToObject,
            TargetOrTemplateObject = "Descriptor_Unit_M1A1_US",
            PropertyName = "CustomArmorFlag",
            ValueOrElement = "True"
        });
        Assert.Contains("CustomArmorFlag = True", addPropRes.PatchedText);

        // 4. Additive: CloneObjectFromTemplate with fresh GUID
        var cloneGuid = Guid.NewGuid().ToString("D");
        var cloneRes = NdfPatcher.ApplyAdditive(addPropRes.PatchedText, new AdditiveOperation
        {
            Kind = AdditiveOperationKind.CloneObjectFromTemplate,
            TargetOrTemplateObject = "Descriptor_Unit_M1A1_US",
            NewObjectName = "Descriptor_Unit_M1A2_SEP_US",
            GeneratedGuid = cloneGuid
        });
        Assert.Contains("export Descriptor_Unit_M1A2_SEP_US is TEntityDescriptor", cloneRes.PatchedText);
        Assert.Contains($"GUID:{{{cloneGuid}}}", cloneRes.PatchedText);
    }

    [Fact]
    public void EntityCreator_MissileUnitWithOptionalFiles_GeneratesFullCrossFileBundle()
    {
        var bundle = EntityCreatorService.CreateCompleteUnit(new NewUnitBlueprint(
            InternalName: "M901_ITV_Custom",
            Coalition: "NATO",
            CommandPoints: 95,
            MaxHealth: 8,
            MaxSpeedKmph: 65,
            WeaponName: "TOW2",
            WeaponRangeMeters: 2800,
            Archetype: EntityArchetype.MissileUnit,
            TemplateUnitName: "Descriptor_Unit_M901_ITV_US",
            IncludeCadavreAndShowroom: true,
            IncludeSoundAndEffects: true));

        Assert.Contains(WarnoRulePresets.Units,bundle.TouchedFiles);
        Assert.Contains(bundle.TouchedFiles, f => f.EndsWith("AmmunitionMissiles.ndf"));
        var missile=Assert.Single(bundle.GeneratedAdditiveOperations,o=>o.RelativeNdfPath.EndsWith("MissileDescriptors.ndf"));
        Assert.Contains(bundle.GeneratedAdditiveOperations,o=>o.ReferenceReplacements.ContainsValue(missile.NewObjectName));
        Assert.Equal(4,bundle.GeneratedAdditiveOperations.Count);
    }

    [Fact]
    public void LegacyCombinedModImporter_DiscoversAndResolvesByNameAndWorkshopId()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "WarnoLegacyImportTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var savedMod = Path.Combine(tempRoot, "Saved", "OldCombinedPack");
            Directory.CreateDirectory(savedMod);
            File.WriteAllText(Path.Combine(savedMod, "combined-mod-state.json"), """
                {
                  "sources": [
                    { "name": "Freedom Mod", "workshopId": "3019284711" },
                    { "name": "Sound Pack", "workshopId": "9999999" }
                  ]
                }
                """);

            var paths = new WarnoPaths(tempRoot, Path.Combine(tempRoot, "Mods"), Path.Combine(tempRoot, "Workshop"), Path.Combine(tempRoot, "Saved"));
            var installed = new List<InstalledMod>
            {
                new("Freedom Mod", @"C:\Workshop\3019284711", SourceModKind.WorkshopCompiled, "3019284711", 136000, 4, []),
                new("Sound Pack", @"C:\Workshop\8888888", SourceModKind.WorkshopCompiled, "8888888", 136000, 4, []) // re-published under new ID!
            };

            var importer = new LegacyCombinedModImporter();
            var records = importer.Discover(paths, installed);
            var rec = Assert.Single(records);
            Assert.Equal("OldCombinedPack", rec.ModName);
            Assert.Equal(2, rec.ResolvedSources.Count);
            Assert.Equal("8888888", rec.ResolvedSources[1].WorkshopId); // matched by name!

            var project = importer.ToModProject(rec);
            Assert.Equal("OldCombinedPack", project.Name);
            Assert.Equal(2, project.Sources.Entries.Count);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ModRebaserService_DetectsOutdatedWorkshopModsAndVerifiesBinaryIntegrity()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "WarnoRebaseTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(tempRoot, "Data", "PC", "136000"));
            var modOut = Path.Combine(tempRoot, "OutMod");
            Directory.CreateDirectory(modOut);
            var validBin = NdfBinaryContainer.Compress(System.Text.Encoding.ASCII.GetBytes("TOC0\0\0\0\0PAYLOAD"), NdfBinaryContainer.HeaderSize);
            File.WriteAllBytes(Path.Combine(modOut, "test.ndfbin"), validBin);

            var paths = new WarnoPaths(tempRoot, Path.Combine(tempRoot, "Mods"), Path.Combine(tempRoot, "Workshop"), Path.Combine(tempRoot, "Saved"));
            var report = new ModRebaserService().InspectForRebase(paths,
            [
                new SourceModEntry { ModName = "OldMod", Kind = SourceModKind.WorkshopCompiled, ModGenVersion = 132000, Enabled = true }
            ]);

            Assert.Equal(136000, report.InstalledRevision);
            Assert.Single(report.OutdatedModNames);
            Assert.Equal(1, ModRebaserService.VerifyCompiledModIntegrity(modOut));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
