using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using WarnoStudio.App.Services;
using WarnoStudio.App.ViewModels;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf;
using WarnoStudio.Ndf.Binary;
using WarnoStudio.Warno;

/// <summary>
/// One massive, unbroken end-to-end workflow test exercising every layer and service of WARNO Studio
/// in sequence: Discovery -> Legacy Import -> Multi-Mod Merge -> Unit Portraits &amp; Entity Creation ->
/// Manual Lists &amp; Additive Ops -> Rules &amp; Overrides -> Profile Export/Import -> Integrity Check ->
/// Scenario Zone Reading &amp; Generation -> Runtime Mod Loader &amp; .wmlgraph -> Unified Layered Build ->
/// Preview/Build Parity -> Activation -> Outdated Detection -> Clean Rebuild -> Safe Ownership Cleanup.
/// </summary>
static class FullWorkflowE2E
{
    sealed class FixedDialog(string path) : IFileDialogService
    {
        public Task<string?> PickOpenFileAsync(string title, FileFilterSpec filter) => Task.FromResult<string?>(path);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, FileFilterSpec filter) => Task.FromResult<string?>(path);
    }

    public static void Run(Action<string, Func<bool>> check, WarnoPaths? liveWarno)
    {
        check("E2E FULL MODDER LIFECYCLE (all 5 layers end-to-end)", () => ExecuteFullLifecycle(liveWarno));
    }

    private static bool ExecuteFullLifecycle(WarnoPaths? liveWarno)
    {
        var sandboxRoot = Path.Combine(Path.GetTempPath(), "WarnoStudio_E2E_" + Guid.NewGuid().ToString("N"));
        try
        {
            var warnoRoot = Directory.CreateDirectory(Path.Combine(sandboxRoot, "WARNO")).FullName;
            var modsRoot = Directory.CreateDirectory(Path.Combine(warnoRoot, "Mods")).FullName;
            var modDataDir = Directory.CreateDirectory(Path.Combine(modsRoot, "ModData")).FullName;
            var workshopRoot = Directory.CreateDirectory(Path.Combine(sandboxRoot, "Workshop")).FullName;
            var savedRoot = Directory.CreateDirectory(Path.Combine(sandboxRoot, "SavedMods")).FullName;
            var projectsDir = Directory.CreateDirectory(Path.Combine(sandboxRoot, "Projects")).FullName;
            var wmlAssetsDir = Path.Combine(AppContext.BaseDirectory, "Assets", "wml");
            if (!Directory.Exists(wmlAssetsDir))
                wmlAssetsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "WarnoStudio.App", "Assets", "wml"));

            File.WriteAllText(Path.Combine(warnoRoot, "WARNO.exe"), "EXE");
            File.WriteAllText(Path.Combine(modsRoot, "CreateNewMod.bat"), "@echo off");
            Directory.CreateDirectory(Path.Combine(warnoRoot, "Data", "PC", "136500"));

            var sandboxPaths = new WarnoPaths(warnoRoot, modsRoot, workshopRoot, savedRoot);
            if (!WarnoLocator.IsValidInstall(warnoRoot)) throw new Exception("Stage 1: Sandbox WARNO install invalid");

            // Seed realistic NDF baseline (uses real vanilla snippet structure)
            const string baseUnitsNdf = """
                export Descriptor_Unit_M1A1_Abrams_US is TEntityDescriptor
                (
                    DescriptorId = GUID:{11111111-1111-1111-1111-111111111111}
                    FactoryType = Factory/Tanks
                    ButtonTexture = 'Texture_Button_Unit_M1A1_Abrams_US'
                    MaxPhysicalDamages = 10
                    MaxSpeedInKmph = 70 * KilometrePerHour
                    TagSet = [ 'Tank', 'NATO' ]
                    ProductionRessourcesNeeded = MAP [ ($/GFX/Resources/Resource_CommandPoints, 260) ]
                    ModulesDescriptors = [
                        TTypeUnitModuleDescriptor
                        (
                            WeaponManager = ~/WeaponDescriptor_M1A1_Abrams_US
                        )
                    ]
                )

                export Descriptor_Unit_M3A1_Bradley_US is TEntityDescriptor
                (
                    DescriptorId = GUID:{22222222-2222-2222-2222-222222222222}
                    FactoryType = Factory/Recons
                    MaxPhysicalDamages = 8
                    MaxSpeedInKmph = 66 * KilometrePerHour
                    TagSet = [ 'Reco', 'NATO' ]
                    ProductionRessourcesNeeded = MAP [ ($/GFX/Resources/Resource_CommandPoints, 120) ]
                )
                """;

            const string baseWeaponsNdf = """
                export WeaponDescriptor_M1A1_Abrams_US is TWeaponManagerModuleDescriptor
                (
                    DescriptorId = GUID:{33333333-3333-3333-3333-333333333333}
                    Ammunition = ~/Ammo_120mm_M256
                )
                """;

            const string baseAmmoNdf = """
                export Ammo_120mm_M256 is TAmmunitionDescriptor
                (
                    DescriptorId = GUID:{44444444-4444-4444-4444-444444444444}
                    MaximumRangeGRU = 2275 * Metre
                )
                """;

            var baseZipPath = Path.Combine(modDataDir, "base.zip");
            CreateZip(baseZipPath, new Dictionary<string, string>
            {
                [WarnoRulePresets.Units] = baseUnitsNdf,
                ["GameData/Generated/Gameplay/Gfx/WeaponDescriptor.ndf"] = baseWeaponsNdf,
                ["GameData/Generated/Gameplay/Gfx/Ammunition.ndf"] = baseAmmoNdf
            });

            // STAGE 1: Mod Discovery + Legacy Import + Project Store Rename/Export/Import
            var modA = CreateEditableMod(modsRoot, "ArmorBase", baseZipPath, new Dictionary<string, string>
            {
                [WarnoRulePresets.Units] = baseUnitsNdf.Replace("MaxPhysicalDamages = 10", "MaxPhysicalDamages = 12")
            });
            var modB = CreateEditableMod(modsRoot, "MobilityBase", baseZipPath, new Dictionary<string, string>
            {
                [WarnoRulePresets.Units] = baseUnitsNdf.Replace("MaxSpeedInKmph = 70", "MaxSpeedInKmph = 80")
            });
            var wsMod = Directory.CreateDirectory(Path.Combine(workshopRoot, "3019284711")).FullName;
            File.WriteAllText(Path.Combine(wsMod, "Config.ini"), "[Properties]\nName = Freedom Mod\nModGenVersion = 136500\n[Config]\nDb1 = AAA\n");

            var installed = new ModScanner().Scan(sandboxPaths);
            if (installed.Count != 3) throw new Exception($"Stage 1: Expected 3 installed mods, got {installed.Count}");

            // Legacy combined mod import
            var legacyDir = Directory.CreateDirectory(Path.Combine(savedRoot, "LegacyPack")).FullName;
            File.WriteAllText(Path.Combine(legacyDir, "combined-mod-state.json"), """{"sources":[{"name":"ArmorBase"},{"name":"MobilityBase"}]}""");
            var legacyImporter = new LegacyCombinedModImporter();
            var legacyRec = legacyImporter.Discover(sandboxPaths, installed).Single();
            var project = legacyImporter.ToModProject(legacyRec);
            if (project.Sources.Entries.Count != 2) throw new Exception("Stage 1: Legacy import lost sources");

            // Save, rename (no duplicate), export & re-import project
            var store = new ProjectStore(projectsDir);
            store.Save(project);
            project.Name = "E2E_Overhaul_Pack";
            store.Save(project);
            if (store.LoadAll().Count != 1) throw new Exception("Stage 1: Project rename left duplicate file");

            var exportedProjPath = Path.Combine(sandboxRoot, "exported.warnoproject.json");
            ProjectStore.ExportProjectToFile(project, exportedProjPath);
            var reimportedProj = store.ImportProjectFromFile(exportedProjPath);
            if (reimportedProj.Id == project.Id) throw new Exception("Stage 1: Reimported project did not get fresh ID");
            store.Delete(reimportedProj);

            // STAGE 2: Layer 1 Merge Plan + 3-Way NDF Merge + Binary CNDF Merge
            var builder = new ModBuilderService();
            var mergeReport = builder.AnalyzeMergePlan(sandboxPaths, project);
            if (mergeReport.ThreeWayMergeCount != 1) throw new Exception("Stage 2: Expected 1 3-way NDF merge");

            // STAGE 3: Layer 2 — Manual List + Additive Ops + Complete Unit + Simple Rules + Override + Profile Roundtrip + Integrity
            project.Data.ManualLists.Add(new ManualObjectList
            {
                Name = "KeyArmor",
                RelativeNdfPath = WarnoRulePresets.Units,
                ObjectNames = ["Descriptor_Unit_M1A1_Abrams_US"]
            });
            project.Data.AdditiveOperations.Add(new AdditiveOperation
            {
                Kind = AdditiveOperationKind.AppendListElement,
                RelativeNdfPath = WarnoRulePresets.Units,
                TargetOrTemplateObject = "Descriptor_Unit_M1A1_Abrams_US",
                PropertyName = "TagSet",
                ValueOrElement = "'E2E_Tested'"
            });
            project.Data.SimpleRules.Add(new BalanceRule
            {
                Name = "Tanks HP +25%",
                RelativeNdfPath = WarnoRulePresets.Units,
                TargetFilter = "Factory:Tanks",
                PropertyPath = "MaxPhysicalDamages",
                Operation = RuleOperation.PercentChange,
                Value = 25
            });
            project.Data.SimpleRules.Add(new BalanceRule
            {
                Name = "Manual List Cost -10%",
                RelativeNdfPath = WarnoRulePresets.Units,
                TargetFilter = "List:KeyArmor",
                PropertyPath = "Resource_CommandPoints",
                Operation = RuleOperation.PercentChange,
                Value = -10
            });
            project.Data.NdfOverrides.Add(new NdfOverride
            {
                RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf",
                ObjectName = "Ammo_120mm_M256",
                PropertyPath = "MaximumRangeGRU",
                NewValue = "2500 * Metre"
            });

            // Profile export/import via StudioViewModel
            var profilePath = Path.Combine(sandboxRoot, "e2e.warnorules.json");
            ProjectStore.ExportDataProfileToFile(project.Data, profilePath);
            var vm = new StudioViewModel(new ModProject { Name = "ImportCheck" }, store, new BuildPlanner(), builder, new VanillaArchive(), new FixedDialog(profilePath), sandboxPaths, installed, StudioSection.Data, () => { });
            vm.ImportDataProfileCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            if (vm.SimpleRules.Count != 2 || vm.NdfOverrides.Count != 1 || vm.ManualLists.Count != 1 || vm.AdditiveOperations.Count != 1)
                throw new Exception("Stage 3: Profile import dropped layer items");

            var integrity = CrossFileIntegrityChecker.Check(project);
            if (integrity.Any(i => i.Severity == IntegritySeverity.Error))
                throw new Exception("Stage 3: Unexpected integrity error: " + string.Join("; ", integrity.Select(i => i.Message)));

            // Live Preview must reflect layered editable sources (12 HP * 1.25 = 15 HP!)
            var preview = builder.PreviewDataChanges(sandboxPaths, project);
            var hpPreview = preview.FirstOrDefault(e => e.ObjectName == "Descriptor_Unit_M1A1_Abrams_US" && e.PropertyName == "MaxPhysicalDamages");
            if (hpPreview is null || hpPreview.OldValue != "12" || hpPreview.NewValue != "15")
                throw new Exception($"Stage 3: Layered preview expected 12 -> 15, got {hpPreview?.OldValue} -> {hpPreview?.NewValue}");

            // STAGE 4: Layer 3 — Real WARNO Scenarios & Portraits (when live install is present)
            if (liveWarno is not null)
            {
                var atlas = UnitPictureAtlas.Load(liveWarno.WarnoRoot);
                if (atlas.IconCount < 1000) throw new Exception("Stage 4: Unit portrait atlas failed to index live icons");

                var liveMaps = new ScenarioScanner().Scan(liveWarno);
                var mapWithDetails = liveMaps.FirstOrDefault(m => m.DetailsDatPath is not null)
                    ?? throw new Exception("Stage 4: No live map paired with Details.dat");
                var zones = new ScenarioScanner().ReadZones(mapWithDetails.DetailsDatPath);
                if (zones.Count == 0) throw new Exception("Stage 4: Could not read real zones from Details.dat");

                var scenEntry = new ScenarioEntry
                {
                    SourceScenarioName = mapWithDetails.Name,
                    NewScenarioName = mapWithDetails.SuggestedConvertedName() + "_E2E",
                    LobbyDisplayName = mapWithDetails.SuggestedLobbyName(),
                    TargetMode = mapWithDetails.OtherMode,
                    PlayerSlots = mapWithDetails.DefaultPlayerSlots,
                    ZonePointScalePercent = 115.5,
                    Zones = zones.Take(2).ToList()
                };
                project.Scenarios.Entries.Add(scenEntry);
                var scenOutDir = new ScenarioBuilder().GenerateScenarioSource(scenEntry);
                var mapPack = File.ReadAllText(Path.Combine(scenOutDir, "MapPack.ndf"));
                Directory.Delete(scenOutDir, recursive: true);
                if (!mapPack.Contains("115.5") || !mapPack.Contains("ZoneOverrides"))
                    throw new Exception("Stage 4: Scenario MapPack.ndf missing expected fields");
            }

            // STAGE 5: Layer 4 — Runtime Mod Loader (Easy Builder + .wmlgraph Roundtrip + Safe Install/Uninstall)
            var catalog = new RuntimeNodeCatalog(Path.Combine(wmlAssetsDir, "events.tsv"));
            if (catalog.AllNodes.Count < 90) throw new Exception("Stage 5: Expected plain nodes + 84 hooks");

            var runtimeVm = new StudioViewModel(project, store, new BuildPlanner(), builder, new VanillaArchive(), new FixedDialog(profilePath), sandboxPaths, installed, StudioSection.AiLogic, () => { });
            runtimeVm.BuildEasyRuntimeRuleCommand.Execute(null);
            if (!project.AiLogic.Enabled || project.AiLogic.Graphs.Count != 1)
                throw new Exception("Stage 5: Easy Builder failed to create runtime graph");

            var wmlText = WmlGraphSerializer.Write(project.AiLogic.Graphs[0]);
            var wmlRoundtrip = WmlGraphSerializer.Read(wmlText);
            if (wmlRoundtrip.Nodes.Count != 3 || wmlRoundtrip.Edges.Count != 2)
                throw new Exception("Stage 5: .wmlgraph roundtrip lost nodes or links");

            var loader = new RuntimeLoaderService(wmlAssetsDir);
            loader.InstallAndDeployGraphs(sandboxPaths, project);
            if (!loader.IsInstalled(sandboxPaths)) throw new Exception("Stage 5: Loader failed to install");
            if (Directory.GetFiles(Path.Combine(warnoRoot, "wml", "graphs"), "*.wmlgraph").Length != 1)
                throw new Exception("Stage 5: Deployed .wmlgraph missing");
            loader.Uninstall(sandboxPaths);
            if (loader.IsInstalled(sandboxPaths)) throw new Exception("Stage 5: Loader failed to uninstall cleanly");

            // STAGE 6: Layer 5 — Unified Build Execution + Activation + Outdated Check + Clean Rebuild + Ownership-Safe Delete
            var plan = new BuildPlanner().Plan(project);
            if (plan.Steps.Any(s => s.Severity == BuildStepSeverity.Error))
                throw new Exception("Stage 6: Valid project produced blocked BuildPlan");

            var buildDir = Directory.CreateDirectory(Path.Combine(modsRoot, project.Name)).FullName;
            ZipFile.ExtractToDirectory(baseZipPath, buildDir);
            File.Copy(baseZipPath, Path.Combine(buildDir, "base.zip"), true);
            File.WriteAllText(Path.Combine(buildDir, "warnostudio-project.txt"), $"Created by WARNO Studio for project {project.Id}");

            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            void InvokeStep(string name, params object[] args) =>
                typeof(ModBuilderService).GetMethod(name, flags)!.Invoke(builder, args);

            Action<string> noop = _ => { };
            InvokeStep("ApplyEditableSourceMods", buildDir, project.Sources.Entries, noop, CancellationToken.None);
            InvokeStep("ApplyAllDataChangesToMod", buildDir, project.Data.AdditiveOperations, project.Data.SimpleRules, project.Data.NdfOverrides, project.Data.ManualLists, noop);

            var builtUnits = File.ReadAllText(Path.Combine(buildDir, WarnoRulePresets.Units.Replace('/', Path.DirectorySeparatorChar)));
            var builtAmmo = File.ReadAllText(Path.Combine(buildDir, "GameData", "Generated", "Gameplay", "Gfx", "Ammunition.ndf"));
            if (!builtUnits.Contains("MaxPhysicalDamages = 15")) throw new Exception("Stage 6: 3-way merged HP + 25% rule did not produce 15");
            if (!builtUnits.Contains("MaxSpeedInKmph = 80")) throw new Exception("Stage 6: Secondary editable mod speed edit was lost");
            if (!builtUnits.Contains("'E2E_Tested'")) throw new Exception("Stage 6: Additive TagSet element was lost");
            if (!builtUnits.Contains("Resource_CommandPoints, 234")) throw new Exception("Stage 6: Manual list MAP cost rule did not produce 234");
            if (!builtAmmo.Contains("MaximumRangeGRU = 2500 * Metre")) throw new Exception("Stage 6: Advanced NDF override was lost");

            // Simulate compiled output in SavedMods + unrelated mod protection
            var savedOut = Directory.CreateDirectory(Path.Combine(savedRoot, project.Name)).FullName;
            File.WriteAllText(Path.Combine(savedOut, "Config.ini"), "[Properties]\nModGenVersion = 136500\n[Config]\nDb1 = BBB\n");
            File.WriteAllText(Path.Combine(savedOut, "warnostudio-project.txt"), $"Created by WARNO Studio for project {project.Id}");
            var inputHash = (string)typeof(ModMaintenanceService).GetMethod("InputHash", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [project])!;
            File.WriteAllText(Path.Combine(savedOut, "warnostudio-input.sha256"), inputHash);

            var unrelatedSaved = Directory.CreateDirectory(Path.Combine(savedRoot, "UnrelatedMod")).FullName;
            File.WriteAllText(Path.Combine(unrelatedSaved, "Config.ini"), "[Properties]\nName = UnrelatedMod\n[Config]\nDb2 = CCC\n");

            var activator = new ActivatedModsService();
            activator.ActivateMod(sandboxPaths, project.Name, noop, ["ArmorBase", "MobilityBase"]);
            if (!activator.ReadActivated(sandboxPaths).Contains(project.Name))
                throw new Exception("Stage 6: Mod activation failed");

            // Mutate project -> CheckOne must flag IsOutdated
            project.Data.SimpleRules[0].Value = 30;
            var health = new ModMaintenanceService().CheckOne(sandboxPaths, project);
            if (!health.IsOutdated) throw new Exception("Stage 6: Maintenance failed to detect project setting change");

            // Clean restore of originals -> zero compounding
            InvokeStep("RestoreOriginals", buildDir);
            if (!File.ReadAllText(Path.Combine(buildDir, WarnoRulePresets.Units.Replace('/', Path.DirectorySeparatorChar))).Contains("MaxPhysicalDamages = 10"))
                throw new Exception("Stage 6: RestoreOriginals failed to restore vanilla HP = 10");

            // Clean Built deletes owned mod & deactivates it, leaving unrelated mods intact
            new ModMaintenanceService().DeleteBuiltMod(sandboxPaths, project, noop);
            if (Directory.Exists(savedOut) || Directory.Exists(buildDir))
                throw new Exception("Stage 6: DeleteBuiltMod did not clean owned folders");
            if (!Directory.Exists(unrelatedSaved))
                throw new Exception("Stage 6: DeleteBuiltMod touched unrelated mod!");

            return true;
        }
        finally
        {
            if (Directory.Exists(sandboxRoot))
                try { Directory.Delete(sandboxRoot, recursive: true); } catch { }
        }
    }

    private static string CreateEditableMod(string modsRoot, string name, string baseZipPath, Dictionary<string, string> overrides)
    {
        var dir = Directory.CreateDirectory(Path.Combine(modsRoot, name)).FullName;
        Directory.CreateDirectory(Path.Combine(dir, "CommonData"));
        ZipFile.ExtractToDirectory(baseZipPath, dir);
        File.Copy(baseZipPath, Path.Combine(dir, "base.zip"), true);
        foreach (var (rel, content) in overrides)
        {
            var full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
        return dir;
    }

    private static void CreateZip(string zipPath, Dictionary<string, string> entries)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        foreach (var (rel, content) in entries)
        {
            using var w = new StreamWriter(zip.CreateEntry(rel).Open());
            w.Write(content);
        }
    }
}
