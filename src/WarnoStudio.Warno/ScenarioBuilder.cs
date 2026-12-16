using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using WarnoStudio.Core.Models;
using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

/// <summary>
/// Full WARNO Map/Scenario Mode Converter &amp; Datapacker pipeline:
/// extracts binary scenario zone files (*_Details.dat), rewrites TGameDesignAddOn_CommandPoints,
/// writes Eugen Scenario.ndf / MapPack.ndf / SCENARIO_DEFINITION.csv, and runs WARNO's
/// headless generation + AssetCooker.exe + DataPacker.exe to produce playable *_Definition.dat / *_Details.dat packs.
/// </summary>
public sealed class ScenarioBuilder
{
    public static void Validate(ScenarioEntry entry)
    {
        if (!Regex.IsMatch(entry.NewScenarioName, @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z") ||
            !Regex.IsMatch(entry.SourceScenarioName, @"\A[A-Za-z0-9_]+\z") ||
            !double.IsFinite(entry.ZonePointScalePercent) || entry.ZonePointScalePercent < 0 ||
            entry.PlayerSlots is < 2 or > 20 || entry.LobbyDisplayName.IndexOfAny(['\r', '\n', ';', '"']) >= 0)
            throw new InvalidDataException("Invalid scenario name, player count, lobby name, or zone scale.");
    }

    public string GenerateScenarioSource(ScenarioEntry entry, WarnoPaths? paths = null, Action<string>? log = null)
    {
        Validate(entry);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var scenarioRoot = Path.Combine(userProfile, "Saved Games", "EugenSystems", "WARNO", "Scenario", entry.NewScenarioName);
        var marker = Path.Combine(scenarioRoot, "warnostudio-scenario.txt");
        if (Directory.Exists(scenarioRoot) && (File.GetAttributes(scenarioRoot).HasFlag(FileAttributes.ReparsePoint) ||
            !File.Exists(marker) || File.ReadAllText(marker) != entry.Id))
            throw new InvalidOperationException("Scenario destination belongs to another scenario.");

        Directory.CreateDirectory(scenarioRoot);
        Directory.CreateDirectory(Path.Combine(scenarioRoot, "Scripting"));
        File.WriteAllText(marker, entry.Id);

        // Extract and patch binary zone files from source scenario's *_Details.dat when WARNO paths are available
        string mapName = entry.SourceScenarioName;
        var environments = new List<string> { "$/GFX/Environment/Env_Default" };
        string mapSize = "SIZEMED", density = "DENSMED";
        bool hasRivers = false;

        if (paths is not null && Directory.Exists(paths.WarnoRoot))
        {
            var scanner = new ScenarioScanner();
            var discovered = scanner.Scan(paths)
                .FirstOrDefault(s => s.Name.Equals(entry.SourceScenarioName, StringComparison.OrdinalIgnoreCase));

            if (discovered is not null)
            {
                ReadSourceDeclaration(discovered.DefinitionDatPath, ref mapName, environments, ref mapSize, ref density, ref hasRivers);
                if (!string.IsNullOrWhiteSpace(discovered.DetailsDatPath) && File.Exists(discovered.DetailsDatPath))
                {
                    var zoneFiles = ExtractAndPatchDetails(discovered.DetailsDatPath, entry);
                    foreach (var (rel, bytes) in zoneFiles)
                    {
                        var dest = Path.Combine(scenarioRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        File.WriteAllBytes(dest, bytes);
                    }
                    log?.Invoke($"  Extracted and patched {zoneFiles.Count} zone file(s) from {Path.GetFileName(discovered.DetailsDatPath)}.");
                }
            }
        }

        // Apply explicit user metadata overrides when provided
        if (!string.IsNullOrWhiteSpace(entry.MapSize)) mapSize = entry.MapSize.Trim();
        if (!string.IsNullOrWhiteSpace(entry.Density)) density = entry.Density.Trim();
        if (entry.HasRivers.HasValue) hasRivers = entry.HasRivers.Value;
        if (entry.EnvironmentSettings.Count > 0)
        {
            environments.Clear();
            environments.AddRange(entry.EnvironmentSettings.Where(e => !string.IsNullOrWhiteSpace(e)));
        }

        var token = MakeLocalisationToken(entry.NewScenarioName);
        var guid = CreateDeterministicGuid("WarnoStudio scenario " + entry.NewScenarioName);
        var combatRuleLabel = entry.TargetMode == SkirmishGameMode.Conquest ? "Conquest" : "Destruction";
        var envLines = string.Join("\n", environments.Select(e => $"        {e},"));

        var scenarioNdf =
            $"{entry.NewScenarioName} is Scenario\n" +
            "(\n" +
            $"    GUID = GUID:{{{guid:D}}}\n" +
            $"    ScenarioDirectory = '{entry.NewScenarioName}'\n" +
            $"    LevelBuildDirectory = '{mapName}'\n" +
            "    Category = 'Skirmish'\n" +
            ")\n";

        var mapPackNdf =
            $"// Built from {entry.SourceScenarioName} by WARNO Studio.\n" +
            "unnamed TemplateMultiMapInfo\n" +
            "(\n" +
            $"    ScenarioName = '{entry.NewScenarioName}'\n" +
            $"    Description = '{token}'\n" +
            $"    DefaultNbSlotsOpened = {entry.PlayerSlots}\n" +
            "    GameMode = EDeploymentMode/Skirmish\n" +
            $"    CombatRule = ECombatRule/{combatRuleLabel}\n" +
            "    EnvironmentSettings = [\n" +
            $"{envLines}\n" +
            "    ]\n" +
            $"    MapSize = '{mapSize}'\n" +
            $"    Density = '{density}'\n" +
            $"    HasRivers = {(hasRivers ? "true" : "false")}\n" +
            ")\n\n" +
            "unnamed TLocalisationDicoResource\n" +
            "(\n" +
            "    DicoToken = LocalisationConstantes/dico_maps\n" +
            $"    FileName = 'ScenariosData:/{entry.NewScenarioName}/SCENARIO_DEFINITION.csv'\n" +
            ")\n";

        var csv = $"\"TOKEN\";\"REFTEXT\"\n\"{token}\";\"{entry.LobbyDisplayName.Trim()}\"\n";

        File.WriteAllText(Path.Combine(scenarioRoot, "Scenario.ndf"), scenarioNdf, Encoding.UTF8);
        File.WriteAllText(Path.Combine(scenarioRoot, "MapPack.ndf"), mapPackNdf, Encoding.UTF8);
        File.WriteAllText(Path.Combine(scenarioRoot, "SCENARIO_DEFINITION.csv"), csv, Encoding.UTF8);
        File.WriteAllText(Path.Combine(scenarioRoot, "LobbyName.txt"), entry.LobbyDisplayName, Encoding.UTF8);
        return scenarioRoot;
    }

    /// <summary>
    /// Full 3-step Eugen scenario compilation pipeline: writes sources, runs WARNO headless generation +
    /// AssetCooker.exe + DataPacker.exe, and copies the resulting *_Definition.dat / *_Details.dat / *_Assets.dat
    /// into targetModScenariosDir when specified.
    /// </summary>
    public async Task<string> BuildAndPackScenarioAsync(
        WarnoPaths paths,
        ScenarioEntry entry,
        string? targetModOutputDir,
        Action<string> log,
        CancellationToken ct = default)
    {
        var scenarioRoot = GenerateScenarioSource(entry, paths, log);
        var toolsDir = Path.Combine(paths.WarnoRoot, "Tools");
        var warnoExe = Path.Combine(paths.WarnoRoot, "WARNO.exe");
        var cookerExe = Path.Combine(toolsDir, "AssetCooker.exe");
        var packerExe = Path.Combine(toolsDir, "DataPacker.exe");
        var packNdf = Path.Combine(toolsDir, "DataPacking", "datapack_local_scenarios.ndf");

        if (!File.Exists(warnoExe) || !File.Exists(cookerExe) || !File.Exists(packerExe) || !File.Exists(packNdf))
        {
            log($"  Scenario source written to {scenarioRoot} (WARNO Tools not present; skipped AssetCooker/DataPacker).");
            return scenarioRoot;
        }

        log($"  [Scenario 1/3] Running WARNO headless scenario generation for '{entry.NewScenarioName}'...");
        var genCode = await RunToolAsync(warnoExe,
            "CommonData:Clusters/Bootstrap/ClusterBootstrapGeneration.ndf -headless -uselocaldata", toolsDir, log, ct);
        if (genCode != 0) throw new InvalidOperationException($"WARNO scenario generation failed (exit code {genCode}).");

        log($"  [Scenario 2/3] Running AssetCooker.exe...");
        var cookCode = await RunToolAsync(cookerExe,
            "-e ProgDir:/CoreCatalog.cat -g ../Gen -l EugenSystems/WARNO", toolsDir, log, ct);
        if (cookCode != 0) throw new InvalidOperationException($"AssetCooker failed (exit code {cookCode}).");

        log($"  [Scenario 3/3] Running DataPacker.exe...");
        var packCode = await RunToolAsync(packerExe,
            "pack DataPacking/datapack_local_scenarios.ndf -gendir ../Gen -local-data EugenSystems/WARNO", toolsDir, log, ct);
        if (packCode != 0) throw new InvalidOperationException($"DataPacker failed (exit code {packCode}).");

        var datapacksDir = Path.Combine(Path.GetDirectoryName(paths.SavedModsRoot)!, "Datapacks", "Scenarios");
        if (!string.IsNullOrWhiteSpace(targetModOutputDir) && Directory.Exists(datapacksDir))
        {
            var destScenarios = Path.Combine(targetModOutputDir, "Scenarios");
            Directory.CreateDirectory(destScenarios);
            int copied = 0;
            foreach (var file in Directory.EnumerateFiles(datapacksDir, $"{entry.NewScenarioName}_*.dat"))
            {
                File.Copy(file, Path.Combine(destScenarios, Path.GetFileName(file)), overwrite: true);
                copied++;
            }
            log?.Invoke($"  Installed {copied} packed scenario datapack(s) into {destScenarios}.");
        }

        return scenarioRoot;
    }

    private static void ReadSourceDeclaration(
        string definitionDatPath,
        ref string mapName,
        List<string> environments,
        ref string mapSize,
        ref string density,
        ref bool hasRivers)
    {
        try
        {
            var archive = new EdatArchive(definitionDatPath);
            NdfBinaryValue.Obj? config = null, info = null;
            foreach (var e in archive.Entries.Values)
            {
                var p = e.Path.Replace('\\', '/');
                if (p.EndsWith("/MapConfiguration.txn", StringComparison.OrdinalIgnoreCase) ||
                    p.EndsWith("/MapConfiguration.ndfbin", StringComparison.OrdinalIgnoreCase))
                {
                    config = NdfBinaryDatabase.Load(archive.ReadEntry(e)).TopLevel
                        .FirstOrDefault(t => t.Value.ClassName == "TMultiMapInfo")?.Value;
                }
                else if (p.EndsWith("/ScenarioInfo.txn", StringComparison.OrdinalIgnoreCase) ||
                         p.EndsWith("/ScenarioInfo.ndfbin", StringComparison.OrdinalIgnoreCase))
                {
                    info = NdfBinaryDatabase.Load(archive.ReadEntry(e)).TopLevel
                        .FirstOrDefault(t => t.Value.ClassName == "TScenarioDefinition")?.Value;
                }
            }

            if (info?.Get("RootDatapackName") is NdfBinaryValue.Text rootText && !string.IsNullOrWhiteSpace(rootText.Value))
                mapName = rootText.Value;

            if (config is not null)
            {
                if (config.Get("HasRivers") is { } r)
                    hasRivers = r.Describe().Equals("True", StringComparison.OrdinalIgnoreCase);

                if (config.Get("EnvironmentSettings") is NdfBinaryValue.ListV envList && envList.Items.Count > 0)
                {
                    environments.Clear();
                    foreach (var item in envList.Items) environments.Add(item.Describe());
                }
            }
        }
        catch
        {
            // Keep safe defaults if declaration uses an unexpected layout
        }
    }

    private static Dictionary<string, byte[]> ExtractAndPatchDetails(string detailsDatPath, ScenarioEntry entry)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var archive = new EdatArchive(detailsDatPath);
        foreach (var e in archive.Entries.Values)
        {
            files[e.Path.Replace('\\', '/')] = archive.ReadEntry(e);
        }

        var scale = entry.ZonePointScalePercent / 100.0;
        var overrideByName = entry.Zones.ToDictionary(z => z.ZoneName, z => z.Points, StringComparer.OrdinalIgnoreCase);
        bool shouldPatch = Math.Abs(entry.ZonePointScalePercent - 100.0) > 0.001 || entry.Zones.Any(z => z.Points != z.OriginalPoints);
        if (!shouldPatch) return files;

        foreach (var zoneFile in new[] { "out/CommandZone.ndfbin", "out/LevelDesign.ndfbin" })
        {
            if (!files.TryGetValue(zoneFile, out var rawBytes) || !NdfBinaryContainer.IsBinaryNdf(rawBytes)) continue;
            try
            {
                var db = NdfBinaryDatabase.Load(rawBytes);
                bool modified = false;
                var patched = new NdfBinaryRewrite(replaceObject: obj =>
                {
                    if (obj.ClassName != "TGameDesignAddOn_CommandPoints" || obj.Get("Points") is not NdfBinaryValue.Raw ptsRaw)
                        return null;
                    if (!int.TryParse(ptsRaw.Describe(), out var oldPts)) return null;

                    var zName = obj.Get("Name") is NdfBinaryValue.Text t ? t.Value : string.Empty;
                    int newPts = overrideByName.TryGetValue(zName, out var explicitPts)
                        ? explicitPts
                        : Math.Clamp((int)Math.Round(oldPts * scale, MidpointRounding.AwayFromZero), 0, 99);
                    if (newPts == oldPts) return null;

                    var buf = new byte[ptsRaw.Data.Length];
                    BinaryPrimitives.WriteInt32LittleEndian(buf, newPts);
                    var fields = obj.Fields.Select(f =>
                        f.Key == "Points" ? new KeyValuePair<string, NdfBinaryValue>(f.Key, new NdfBinaryValue.Raw(ptsRaw.Type, buf)) : f).ToList();
                    modified = true;
                    return new NdfBinaryValue.Obj(obj.ClassName, fields, obj.Origin);
                }).Apply(db);

                if (modified) files[zoneFile] = patched.Save();
            }
            catch
            {
                // Preserve original zone file if binary layout differs
            }
        }

        return files;
    }

    private static async Task<int> RunToolAsync(string exe, string args, string workDir, Action<string> log, CancellationToken ct)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log($"    {e.Data}"); };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log($"    [ERR] {e.Data}"); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(ct);
        return process.ExitCode;
    }

    private static string MakeLocalisationToken(string scenarioName)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(scenarioName.ToUpperInvariant()));
        return "WS" + Convert.ToHexString(hash)[..6];
    }

    private static Guid CreateDeterministicGuid(string seed)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(seed));
        return new Guid(hash);
    }
}
