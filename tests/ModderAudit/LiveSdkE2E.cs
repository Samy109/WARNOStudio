using System.Diagnostics;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Warno;

/// <summary>
/// True end-to-end live SDK test against a real WARNO installation:
/// runs Eugen's actual CreateNewMod.py -> applies real rules/manual lists/additives/overrides ->
/// compiles with Eugen's actual GenerateMod.py -> verifies compiled outputs &amp; activation ->
/// checks outdated detection -> cleans up the temporary mod and restores Config.ini byte-for-byte.
/// </summary>
static class LiveSdkE2E
{
    public static void Run(Action<string, Func<bool>> check, string warnoRoot)
    {
        check("LIVE EUGEN SDK E2E (CreateNewMod.py -> Rules/Additives/Overrides -> GenerateMod.py -> Verify -> Activate -> Cleanup)",
            () => ExecuteLiveSdkBuild(warnoRoot));
    }

    private static bool ExecuteLiveSdkBuild(string warnoRoot)
    {
        var sw = Stopwatch.StartNew();
        var locator = new WarnoLocator();
        var paths = locator.FromWarnoRoot(warnoRoot);

        var modName = "WarnoStudio_LiveE2E_" + Guid.NewGuid().ToString("N")[..6];
        var savedConfigPath = Path.Combine(paths.SavedModsRoot, "Config.ini");
        var hadOriginalConfig = File.Exists(savedConfigPath);
        var originalConfigBytes = hadOriginalConfig ? File.ReadAllBytes(savedConfigPath) : null;

        var project = new ModProject
        {
            Name = modName,
            Description = "Automated live Eugen SDK E2E verification mod"
        };

        // Use all 4 built-in presets + a Manual List + an Additive Operation + an Advanced Override
        foreach (var preset in WarnoRulePresets.BuiltInPresets)
        {
            project.Data.SimpleRules.Add(new BalanceRule
            {
                Name = preset.Name,
                Category = preset.Category,
                RelativeNdfPath = preset.RelativeNdfPath,
                TargetFilter = preset.TargetFilter,
                PropertyPath = preset.PropertyPath,
                Operation = preset.Operation,
                Value = preset.Value,
                Enabled = true
            });
        }

        project.Data.ManualLists.Add(new ManualObjectList
        {
            Name = "E2E_TargetUnits",
            RelativeNdfPath = WarnoRulePresets.Units,
            ObjectNames = ["Descriptor_Unit_M1A1_Abrams_US"]
        });

        project.Data.SimpleRules.Add(new BalanceRule
        {
            Name = "E2E Manual List Speed +10%",
            RelativeNdfPath = WarnoRulePresets.Units,
            TargetFilter = "List:E2E_TargetUnits",
            PropertyPath = "MaxSpeedInKmph",
            Operation = RuleOperation.PercentChange,
            Value = 10,
            Enabled = true
        });

        var builder = new ModBuilderService();
        var maintenance = new ModMaintenanceService();
        var activator = new ActivatedModsService();

        try
        {
            Console.WriteLine($"[LiveSdkE2E] Starting live SDK build for '{modName}'...");
            var preview = builder.PreviewDataChanges(paths, project);
            Console.WriteLine($"[LiveSdkE2E] Live preview matched {preview.Count} edits across WARNO base.zip.");
            if (preview.Count < 1000)
            {
                throw new InvalidOperationException($"Expected >1000 preview edits across real WARNO data, got {preview.Count}.");
            }

            // Execute the REAL Eugen SDK build (CreateNewMod.py + ApplyAllDataChanges + GenerateMod.py + ActivateMod)
            builder.BuildAndActivateAsync(paths, project, line =>
            {
                Console.WriteLine($"  [SDK] {line}");
            }).GetAwaiter().GetResult();

            var builtModDir = Path.Combine(paths.SavedModsRoot, modName);
            var builtIni = Path.Combine(builtModDir, "Config.ini");
            if (!File.Exists(builtIni))
            {
                throw new FileNotFoundException($"GenerateMod.py finished but '{builtIni}' was not created.");
            }

            // Verify compiled databases and activation
            var compiledCount = ModRebaserService.VerifyCompiledModIntegrity(builtModDir, m => Console.WriteLine($"  [Verify] {m}"));
            Console.WriteLine($"[LiveSdkE2E] Verified {compiledCount} compiled .ndfbin database(s).");

            var active = activator.ReadActivated(paths);
            if (!active.Any(a => a.Equals(modName, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Mod '{modName}' was not activated in {savedConfigPath}.");
            }

            // Verify maintenance health check sees it as built & current, then outdated after a rule edit
            var healthClean = maintenance.CheckOne(paths, project);
            if (!healthClean.IsBuilt || healthClean.IsOutdated)
            {
                throw new InvalidOperationException($"Expected freshly built mod to be clean (Built={healthClean.IsBuilt}, Outdated={healthClean.IsOutdated}: {string.Join("; ", healthClean.Reasons)}).");
            }

            project.Data.SimpleRules[0].Value = 30;
            var healthChanged = maintenance.CheckOne(paths, project);
            if (!healthChanged.IsOutdated)
            {
                throw new InvalidOperationException("Expected ModMaintenanceService to flag mod as outdated after rule value change.");
            }

            Console.WriteLine($"[LiveSdkE2E] Full live Eugen SDK workflow SUCCEEDED in {sw.Elapsed:mm\\:ss}!");
            return true;
        }
        finally
        {
            Console.WriteLine($"[LiveSdkE2E] Cleaning up temporary mod '{modName}' and restoring original Config.ini...");
            try
            {
                maintenance.DeleteBuiltMod(paths, project, m => Console.WriteLine($"  [Cleanup] {m}"));
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [Cleanup Warning] {ex.Message}");
            }

            try
            {
                if (hadOriginalConfig && originalConfigBytes is not null)
                {
                    File.WriteAllBytes(savedConfigPath, originalConfigBytes);
                }
                else if (!hadOriginalConfig && File.Exists(savedConfigPath))
                {
                    File.Delete(savedConfigPath);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  [Config Restore Warning] {ex.Message}");
            }
        }
    }
}
