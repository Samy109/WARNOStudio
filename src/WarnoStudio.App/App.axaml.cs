using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using WarnoStudio.App.Services;
using WarnoStudio.App.ViewModels;
using WarnoStudio.App.Views;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Ndf;
using WarnoStudio.Warno;

namespace WarnoStudio.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var projectStore = new ProjectStore();
            var buildPlanner = new BuildPlanner();
            var locator = new WarnoLocator();
            var scanner = new ModScanner();

            MainWindow? window = null;
            var dialogs = new AvaloniaFileDialogService(() => window);
            var mainVm = new MainWindowViewModel(projectStore, buildPlanner, locator, scanner, dialogs);
            window = new MainWindow { DataContext = mainVm };
            desktop.MainWindow = window;

            var args = desktop.Args ?? [];
            var idx = Array.IndexOf(args, "--capture-screenshots");
            if (idx >= 0 && idx + 1 < args.Length)
            {
                var outDir = args[idx + 1];
                window.Opened += async (_, _) =>
                {
                    await CaptureAllScreensAsync(window, mainVm, projectStore, buildPlanner, outDir);
                    desktop.Shutdown(0);
                };
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task CaptureAllScreensAsync(
        MainWindow window,
        MainWindowViewModel mainVm,
        ProjectStore projectStore,
        BuildPlanner buildPlanner,
        string outDir)
    {
        Directory.CreateDirectory(outDir);

        // Populate realistic demo data for clean documentation screenshots (without mutating user files on disk).
        var demoProject = new ModProject
        {
            Name = "NATO Realism Overhaul",
            Description = "Combines Freedom Mod + Better Sounds, boosts tank survivability, converts Death Row to Destruction, and adds an AI retreat rule."
        };
        demoProject.Sources.Entries.Add(new SourceModEntry { ModName = "Freedom Mod", Kind = SourceModKind.WorkshopCompiled, WorkshopId = "3019284711", ModGenVersion = 135420 });
        demoProject.Sources.Entries.Add(new SourceModEntry { ModName = "Tactical Sound Overhaul", Kind = SourceModKind.WorkshopCompiled, WorkshopId = "2981140290", ModGenVersion = 135420 });
        demoProject.Sources.Entries.Add(new SourceModEntry { ModName = "My Local Balance Tweaks", Kind = SourceModKind.EditableLocal, ModGenVersion = 135420 });

        demoProject.Data.SimpleRules.Add(new BalanceRule { Name = "Tank Health +25%", RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf", TargetFilter = "Tank", PropertyPath = "MaxPhysicalDamages", Operation = RuleOperation.PercentChange, Value = 25 });
        demoProject.Data.SimpleRules.Add(new BalanceRule { Name = "Faster Recon (+20% Speed)", RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf", TargetFilter = "Reco", PropertyPath = "MaxSpeedInKmph", Operation = RuleOperation.PercentChange, Value = 20 });
        demoProject.Data.SimpleRules.Add(new BalanceRule { Name = "Longer Weapon Range (+15%)", RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf", TargetFilter = "", PropertyPath = "PorteeMaximale", Operation = RuleOperation.PercentChange, Value = 15 });

        demoProject.Data.NdfOverrides.Add(new NdfOverride { RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf", ObjectName = "Descriptor_Unit_M1A1_Abrams_US", PropertyPath = "MaxSpeedInKmph", NewValue = "75 * KilometrePerHour" });
        demoProject.Data.NdfOverrides.Add(new NdfOverride { RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/Ammunition.ndf", ObjectName = "Ammo_Canon_AP_120mm_M829A1", PropertyPath = "PorteeMaximale", NewValue = "2450 * Metre" });
        demoProject.Data.ManualLists.Add(new ManualObjectList
        {
            Name = "NATO Heavy Tanks",
            RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
            ObjectNames = ["Descriptor_Unit_M1A1_Abrams_US", "Descriptor_Unit_Leopard_2A4_RFA"]
        });
        demoProject.Data.AdditiveOperations.Add(new AdditiveOperation
        {
            Kind = AdditiveOperationKind.AppendListElement,
            RelativeNdfPath = "GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf",
            TargetOrTemplateObject = "Descriptor_Unit_M1A1_Abrams_US",
            PropertyName = "TagSet",
            ValueOrElement = "'HeavyTank'"
        });

        demoProject.Scenarios.Entries.Add(new ScenarioEntry
        {
            SourceScenarioName = "_2x2_Death_Row_CONQ",
            NewScenarioName = "_2x2_Death_Row_DEST_WS",
            LobbyDisplayName = "DEATH ROW (DESTRUCTION)",
            TargetMode = SkirmishGameMode.Destruction,
            PlayerSlots = 4,
            ZonePointScalePercent = 120
        });

        demoProject.AiLogic.Enabled = true;
        foreach (var tpl in RuntimeNodeCatalog.CreateStarterTemplates())
        {
            demoProject.AiLogic.Graphs.Add(tpl);
        }

        // Seed Home view if empty so screenshot looks rich
        if (mainVm.Home.Projects.Count == 0)
        {
            mainVm.Home.Projects.Add(demoProject);
            mainVm.Home.Projects.Add(new ModProject { Name = "10v10 Destruction Pack", Description = "Converted Conquest maps with scaled zone income." });
        }

        if (mainVm.Home.InstalledMods.Count == 0)
        {
            mainVm.Home.InstalledMods.Add(new InstalledMod("Freedom Mod", @"C:\SteamLibrary\steamapps\workshop\content\1611600\3019284711", SourceModKind.WorkshopCompiled, "3019284711", 135420, 4, ["Gameplay"]));
            mainVm.Home.InstalledMods.Add(new InstalledMod("Tactical Sound Overhaul", @"C:\SteamLibrary\steamapps\workshop\content\1611600\2981140290", SourceModKind.WorkshopCompiled, "2981140290", 135420, 4, ["Audio"]));
            mainVm.Home.InstalledMods.Add(new InstalledMod("My Local Balance Tweaks", @"C:\SteamLibrary\steamapps\common\WARNO\Mods\My Local Balance Tweaks", SourceModKind.EditableLocal, null, 135420, 4, ["Balance"]));
        }

        // 1. Home screenshot
        await SaveWindowShotAsync(window, Path.Combine(outDir, "home.png"));

        // Open Studio with demoProject
        var studio = new StudioViewModel(
            demoProject,
            projectStore,
            buildPlanner,
            new ModBuilderService(),
            new VanillaArchive(),
            new AvaloniaFileDialogService(() => window),
            mainVm.Home.DetectedPaths,
            mainVm.Home.InstalledMods,
            StudioSection.Sources,
            () => { });

        // Populate realistic previews for each layer
        studio.MergePlanSummary = "3 mod(s) • 42 file(s) • 4 3-way NDF merge(s) • 2 priority conflict(s)";
        studio.FilteredMergeDecisions.Add(new FileMergeDecision("GameData/Generated/Gameplay/Gfx/UniteDescriptor.ndf", MergeDecisionKind.ThreeWayNdfMerge, "Freedom Mod", ["Freedom Mod", "My Local Balance Tweaks"], "3-way NDF property merge (Freedom Mod wins same-property conflicts)"));
        studio.FilteredMergeDecisions.Add(new FileMergeDecision("GameData/Generated/Gameplay/Gfx/Ammunition.ndf", MergeDecisionKind.PriorityConflict, "Freedom Mod", ["Freedom Mod", "Tactical Sound Overhaul"], "Priority conflict — Freedom Mod overrides Tactical Sound Overhaul"));
        studio.FilteredMergeDecisions.Add(new FileMergeDecision("GameData/Sounds/Weapons.dat", MergeDecisionKind.SingleSource, "Tactical Sound Overhaul", ["Tactical Sound Overhaul"], "From Tactical Sound Overhaul"));

        studio.PreviewSummary = "Matched 148 values across WARNO GameData (showing preview).";
        studio.PreviewEdits.Add(new RuleEditPreview("Tank Health +25%", "UniteDescriptor.ndf", "Descriptor_Unit_M1A1_Abrams_US", "MaxPhysicalDamages", "10", "13", 14210));
        studio.PreviewEdits.Add(new RuleEditPreview("Tank Health +25%", "UniteDescriptor.ndf", "Descriptor_Unit_Leopard_2A4_RFA", "MaxPhysicalDamages", "10", "13", 28942));
        studio.PreviewEdits.Add(new RuleEditPreview("Tank Health +25%", "UniteDescriptor.ndf", "Descriptor_Unit_T80BV_SOV", "MaxPhysicalDamages", "10", "13", 41088));
        studio.PreviewEdits.Add(new RuleEditPreview("Faster Recon (+20% Speed)", "UniteDescriptor.ndf", "Descriptor_Unit_M3A1_Bradley_CFV_US", "MaxSpeedInKmph", "66 * KilometrePerHour", "79 * KilometrePerHour", 55102));

        // Sample parsed NDF object for Advanced NDF screenshot
        var sampleDoc = NdfParser.Parse("""
            export Descriptor_Unit_M1A1_Abrams_US is TEntityDescriptor
            (
                DescriptorId = GUID:{12345678-1234-1234-1234-1234567890ab}
                ClassNameForDebug = 'Unit_M1A1_Abrams_US'
                Resource_CommandPoints = 265
                MaxPhysicalDamages = 10
                MaxSpeedInKmph = 72 * KilometrePerHour
            )
            export Descriptor_Unit_Leopard_2A4_RFA is TEntityDescriptor
            (
                DescriptorId = GUID:{22345678-1234-1234-1234-1234567890ab}
                Resource_CommandPoints = 250
                MaxPhysicalDamages = 10
            )
            export Descriptor_Unit_T80BV_SOV is TEntityDescriptor
            (
                DescriptorId = GUID:{32345678-1234-1234-1234-1234567890ab}
                Resource_CommandPoints = 240
                MaxPhysicalDamages = 10
            )
            """);
        foreach (var o in sampleDoc.Objects) studio.FilteredNdfObjects.Add(o);
        studio.SelectedNdfObject = sampleDoc.Objects[0];
        studio.NdfBrowserStatus = "Loaded 1,284 objects from UniteDescriptor.ndf.";
        studio.IntegrityIssues.Add(new IntegrityIssue(IntegritySeverity.Ok, demoProject.Name, "All enabled balance rules, NDF overrides, and GUID references passed integrity checks."));

        // Sample discovered scenario + zones
        var sampleScen = new DiscoveredScenario("_2x2_Death_Row_CONQ", "Death Row", SkirmishGameMode.Conquest, 4, "", null);
        studio.DiscoveredScenarios.Add(sampleScen);
        studio.DiscoveredScenarios.Add(new DiscoveredScenario("_3x3_Two_Ways_CONQ", "Two Ways", SkirmishGameMode.Conquest, 6, "", null));
        studio.SelectedDiscoveredScenario = sampleScen;
        studio.ScenarioScanStatus = "Found 42 installed skirmish scenario(s).";
        studio.DiscoveredScenarioZones.Add(new ScenarioZoneOverride { ZoneName = "CommandZone_Alpha", OriginalPoints = 2, Points = 3 });
        studio.DiscoveredScenarioZones.Add(new ScenarioZoneOverride { ZoneName = "CommandZone_Bravo", OriginalPoints = 2, Points = 2 });
        studio.DiscoveredScenarioZones.Add(new ScenarioZoneOverride { ZoneName = "CommandZone_Charlie", OriginalPoints = 3, Points = 4 });

        studio.BuildLogs.Add("Preparing SDK build for 'NATO Realism Overhaul'...");
        studio.BuildLogs.Add("Using Python 3.12 at C:\\Program Files\\Python312\\python.exe");
        studio.BuildLogs.Add("Layering 3 source mod(s) with 3-way NDF merging...");
        studio.BuildLogs.Add("  Rule 'Tank Health +25%': 84 edit(s) in UniteDescriptor.ndf");
        studio.BuildLogs.Add("  Deployed .wmlgraph: ws_demo_No_Early_Air_Strikes.wmlgraph (3 nodes, 2 links)");
        studio.BuildLogs.Add("Done! 'NATO Realism Overhaul' is built and active in WARNO.");

        mainVm.CurrentScreen = studio;

        // 2. Base & Sources
        studio.ActiveSection = StudioSection.Sources;
        await SaveWindowShotAsync(window, Path.Combine(outDir, "sources.png"));

        // 3. Units & Data (Simple Rules)
        studio.ActiveSection = StudioSection.Data;
        studio.IsAdvancedNdfMode = false;
        await SaveWindowShotAsync(window, Path.Combine(outDir, "data-simple.png"));

        // 4. Units & Data (Advanced NDF)
        studio.IsAdvancedNdfMode = true;
        await SaveWindowShotAsync(window, Path.Combine(outDir, "data-advanced.png"));

        // 5. Maps & Scenarios
        studio.ActiveSection = StudioSection.Scenarios;
        await SaveWindowShotAsync(window, Path.Combine(outDir, "scenarios.png"));

        // 6. Runtime Mod Loader (2D Node Canvas)
        studio.ActiveSection = StudioSection.AiLogic;
        studio.CanvasRevision++;
        await SaveWindowShotAsync(window, Path.Combine(outDir, "runtime-loader.png"));

        // 7. Review & Build
        studio.ActiveSection = StudioSection.Build;
        await SaveWindowShotAsync(window, Path.Combine(outDir, "build.png"));
    }

    private static async Task SaveWindowShotAsync(Window window, string filePath)
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            window.UpdateLayout();
        }, DispatcherPriority.Render);
        await Task.Delay(250);

        var pixelSize = new PixelSize((int)Math.Max(1, window.Bounds.Width), (int)Math.Max(1, window.Bounds.Height));
        using var rtb = new RenderTargetBitmap(pixelSize, new Vector(96, 96));
        rtb.Render(window);
        rtb.Save(filePath);
    }
}
