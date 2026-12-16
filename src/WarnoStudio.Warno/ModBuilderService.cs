using System.Diagnostics;
using WarnoStudio.Core.Models;
using WarnoStudio.Ndf;
using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

/// <summary>
/// Unified build engine for WARNO Studio:
/// - Previews data rules &amp; NDF overrides against Vanilla WARNO
/// - Computes full multi-mod merge plans across Base &amp; Sources
/// - Compiles Vanilla / Editable-Source-Merged / Compiled-Workshop-Combined mods safely and activates them.
/// </summary>
public sealed class ModBuilderService
{
    private const string OriginalsFolder = "warnostudio-originals";
    private const string MarkerFile = "warnostudio-project.txt";

    private readonly VanillaArchive _vanilla = new();
    private readonly PythonLocator _python = new();
    private readonly ActivatedModsService _activator = new();
    private readonly MergePlannerService _mergePlanner = new();
    private readonly SourceDeltaAnalyzer _deltaAnalyzer = new();
    private readonly ScenarioBuilder _scenarioBuilder = new();
    private readonly RuntimeLoaderService _runtimeLoader = new();
    private readonly ModRebaserService _rebaser = new();

    public MergePlanReport AnalyzeMergePlan(WarnoPaths paths, ModProject project, CancellationToken ct = default) =>
        _mergePlanner.Analyze(paths, project, ct);

    public IReadOnlyList<RuleEditPreview> PreviewDataChanges(WarnoPaths paths, ModProject project)
    {
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var previews = new List<RuleEditPreview>();

        foreach (var op in project.Data.AdditiveOperations.Where(a => a.Enabled))
        {
            var text = GetOrLoad(paths, texts, op.RelativeNdfPath);
            var result = NdfPatcher.ApplyAdditive(text, op);
            texts[op.RelativeNdfPath] = result.PatchedText;
            previews.AddRange(result.Edits);
        }

        foreach (var rule in project.Data.SimpleRules.Where(r => r.Enabled))
        {
            var text = GetOrLoad(paths, texts, rule.RelativeNdfPath);
            var result = NdfPatcher.ApplyRule(text, rule, project.Data.ManualLists);
            texts[rule.RelativeNdfPath] = result.PatchedText;
            previews.AddRange(result.Edits);
        }

        foreach (var ov in project.Data.NdfOverrides.Where(o => o.Enabled))
        {
            var text = GetOrLoad(paths, texts, ov.RelativeNdfPath);
            var result = NdfPatcher.ApplyOverride(text, ov);
            texts[ov.RelativeNdfPath] = result.PatchedText;
            previews.AddRange(result.Edits);
        }

        return previews;
    }

    public async Task BuildAndActivateAsync(
        WarnoPaths paths,
        ModProject project,
        Action<string> log,
        CancellationToken ct = default)
    {
        var modFolderName = SanitizeModName(project.Name);
        var activeSources = project.Sources.Entries.Where(e => e.Enabled).ToList();
        var activeRules = project.Data.SimpleRules.Where(r => r.Enabled).ToList();
        var activeOverrides = project.Data.NdfOverrides.Where(o => o.Enabled).ToList();
        var activeAdditives = project.Data.AdditiveOperations.Where(a => a.Enabled).ToList();
        var activeScenarios = project.Scenarios.Entries.Where(s => s.Enabled).ToList();
        var activeGraphs = project.AiLogic.Enabled
            ? project.AiLogic.Graphs.Where(g => g.Enabled).ToList()
            : [];

        if (activeSources.Count == 0 && activeRules.Count == 0 && activeOverrides.Count == 0 &&
            activeAdditives.Count == 0 && activeScenarios.Count == 0 && activeGraphs.Count == 0)
        {
            throw new InvalidOperationException(
                "Add at least one Base Source mod, Balance Rule, NDF Override, Additive Op, Scenario, or Runtime Graph before building.");
        }

        if (activeScenarios.Count > 0)
        {
            log($"Generating {activeScenarios.Count} skirmish scenario source(s)...");
            foreach (var scenario in activeScenarios)
            {
                var outDir = _scenarioBuilder.GenerateScenarioSource(scenario);
                log($"  Generated scenario '{scenario.NewScenarioName}' ({scenario.TargetMode}) → {outDir}");
            }
        }

        if (activeGraphs.Count > 0)
        {
            log($"Deploying {activeGraphs.Count} Runtime Mod Loader graph(s)...");
            _runtimeLoader.InstallAndDeployGraphs(paths, project, log);
        }

        // If this project ONLY contains Runtime Mod Loader graphs or scenario descriptors, we're already done!
        if (activeSources.Count == 0 && activeRules.Count == 0 && activeOverrides.Count == 0 && activeAdditives.Count == 0)
        {
            log($"Done! '{modFolderName}' is ready.");
            return;
        }

        var containedIds = activeSources
            .SelectMany(s => new[] { s.ModName, s.WorkshopId ?? string.Empty })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        // If any compiled Workshop mods are in Base & Sources, stage a compiled combined payload cleanly.
        if (activeSources.Any(s => s.Kind == SourceModKind.WorkshopCompiled))
        {
            if (activeRules.Count > 0 || activeOverrides.Count > 0)
            {
                log("NOTE: Compiled Workshop mods do not include raw .ndf source files; Layer 2 text rules/overrides only apply to Vanilla or Editable SDK bases.");
            }
            await BuildCompiledCombinedModAsync(paths, project, modFolderName, activeSources, containedIds, log, ct);
            return;
        }

        // Otherwise, build through Eugen's SDK (Vanilla or merged Editable SDK source mods + Data Layer edits).
        log($"Preparing SDK build for '{modFolderName}'...");
        var pythonExe = _python.Find(paths.ModsRoot, log);
        var modSourceDir = Path.Combine(paths.ModsRoot, modFolderName);
        var markerPath = Path.Combine(modSourceDir, MarkerFile);

        if (Directory.Exists(modSourceDir) && !File.Exists(markerPath))
        {
            throw new InvalidOperationException(
                $"A mod folder named '{modFolderName}' already exists in WARNO\\Mods and was not created by WARNO Studio. Rename your project to avoid overwriting it.");
        }

        if (!Directory.Exists(modSourceDir))
        {
            log("Running Eugen CreateNewMod.py...");
            await RunSdkScriptAsync(pythonExe, paths, "CreateNewMod.py", [modFolderName], paths.ModsRoot, log, ct);
            if (!Directory.Exists(modSourceDir))
            {
                throw new DirectoryNotFoundException($"WARNO SDK did not create {modSourceDir}.");
            }

            await File.WriteAllTextAsync(markerPath, $"Created by WARNO Studio for project {project.Id}", ct);
        }
        else
        {
            // Conflict-free WARNO patch migration: if ModData\base.zip changed since this mod was created,
            // restore untouched pre-patch originals first (zero merge conflicts!), run UpdateMod.py,
            // and clear originals so fresh post-patch baselines are saved before re-applying the project's profile.
            await UpgradeModIfGamePatchedAsync(pythonExe, paths, modSourceDir, modFolderName, log, ct);
        }

        log("Restoring clean baseline files before re-applying profile rules...");
        RestoreOriginals(modSourceDir);

        if (activeSources.Count > 0)
        {
            log($"Layering {activeSources.Count} editable source mod(s) with 3-way NDF merging...");
            ApplyEditableSourceMods(modSourceDir, activeSources, log, ct);
        }

        if (activeAdditives.Count > 0 || activeRules.Count > 0 || activeOverrides.Count > 0)
        {
            var totalEdits = ApplyAllDataChangesToMod(modSourceDir, activeAdditives, activeRules, activeOverrides, project.Data.ManualLists, log);
            log($"Applied {totalEdits} additive/rule/override edit(s).");
        }

        log("Running Eugen GenerateMod.py (this may take a few minutes)...");
        await RunSdkScriptAsync(pythonExe, paths, "GenerateMod.py", ["WARNO", modFolderName], modSourceDir, log, ct);

        log("Activating mod in WARNO...");
        _activator.ActivateMod(paths, modFolderName, log, containedIds);
        log($"Done! '{modFolderName}' is built and active in WARNO.");
    }

    private async Task BuildCompiledCombinedModAsync(
        WarnoPaths paths,
        ModProject project,
        string modFolderName,
        IReadOnlyList<SourceModEntry> activeSources,
        IReadOnlyList<string> containedIds,
        Action<string> log,
        CancellationToken ct)
    {
        log($"Analyzing merge plan for {activeSources.Count} source mod(s)...");
        var rebaseReport = _rebaser.InspectForRebase(paths, activeSources);
        foreach (var note in rebaseReport.MigrationNotes) log($"  [Rebase] {note}");

        var report = _mergePlanner.Analyze(paths, project, ct);
        foreach (var note in report.Notes) log($"  {note}");
        log($"Merge plan: {report.TotalFiles} files ({report.ConflictCount} priority conflicts resolved by order).");

        var outputDir = Path.Combine(paths.SavedModsRoot, modFolderName);
        var stageDir = outputDir + ".warnostudio-staging";
        var backupDir = outputDir + ".warnostudio-backup";

        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
        Directory.CreateDirectory(stageDir);

        try
        {
            // Copy runtime payloads from lowest priority -> highest priority so top mod wins conflicts.
            var mergedDeclared = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var mergedUsed = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = activeSources.Count - 1; i >= 0; i--)
            {
                ct.ThrowIfCancellationRequested();
                var src = activeSources[i];
                var sourceRoot = ResolveCompiledPayloadRoot(paths, src);
                if (sourceRoot is null || !Directory.Exists(sourceRoot))
                {
                    log($"  Skipping '{src.ModName}': compiled payload not found.");
                    continue;
                }

                log($"  Staging '{src.ModName}'...");
                foreach (var folder in MergePlannerService.RuntimeFolders)
                {
                    var srcFolder = Path.Combine(sourceRoot, folder);
                    if (!Directory.Exists(srcFolder)) continue;

                    foreach (var file in Directory.EnumerateFiles(srcFolder, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var rel = Path.GetRelativePath(sourceRoot, file);
                        if (rel.Equals(@"Gen\DeclaredFiles.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var line in await File.ReadAllLinesAsync(file, ct))
                                if (!string.IsNullOrWhiteSpace(line)) mergedDeclared.Add(line.Trim());
                            continue;
                        }
                        if (rel.Equals(@"Gen\UsedFiles.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            foreach (var line in await File.ReadAllLinesAsync(file, ct))
                                if (!string.IsNullOrWhiteSpace(line)) mergedUsed.Add(line.Trim());
                            continue;
                        }

                        var dest = Path.Combine(stageDir, rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

                        // When overwriting a compiled EUG0/CNDF database, compare against vanilla baseline so untouched copies don't clobber real edits and non-conflicting chunks merge!
                        if (File.Exists(dest) && rel.EndsWith(".ndfbin", StringComparison.OrdinalIgnoreCase))
                        {
                            var existingBytes = await File.ReadAllBytesAsync(dest, ct);
                            var incomingBytes = await File.ReadAllBytesAsync(file, ct);
                            if (NdfBinaryContainer.IsBinaryNdf(existingBytes) && NdfBinaryContainer.IsBinaryNdf(incomingBytes))
                            {
                                var vanillaBytes = _rebaser.TryReadVanillaCompiledNdf(paths.WarnoRoot, rebaseReport.InstalledRevision, rel);
                                var merge = BinaryNdfInspector.MergeCompiledDatabases(
                                    vanillaBytes, src.ModName, incomingBytes, "lower-priority mod", existingBytes);
                                foreach (var n in merge.Notes) log($"    {n}");
                                await File.WriteAllBytesAsync(dest, merge.ResultingBytes, ct);
                                continue;
                            }
                        }

                        File.Copy(file, dest, overwrite: true);
                    }
                }
            }

            if (mergedDeclared.Count > 0)
            {
                var genDir = Path.Combine(stageDir, "Gen");
                Directory.CreateDirectory(genDir);
                await File.WriteAllLinesAsync(Path.Combine(genDir, "DeclaredFiles.txt"), mergedDeclared, ct);
            }
            if (mergedUsed.Count > 0)
            {
                var genDir = Path.Combine(stageDir, "Gen");
                Directory.CreateDirectory(genDir);
                await File.WriteAllLinesAsync(Path.Combine(genDir, "UsedFiles.txt"), mergedUsed, ct);
            }

            // Write combined Config.ini using primary mod's manifest as base and updating Name/Config keys.
            WriteCombinedConfigIni(paths, activeSources, modFolderName, stageDir);

            // Verify every staged EUG0/CNDF database before promoting!
            ModRebaserService.VerifyCompiledModIntegrity(stageDir, log);

            // Atomic swap with rollback protection.
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true);
            if (Directory.Exists(outputDir)) Directory.Move(outputDir, backupDir);
            Directory.Move(stageDir, outputDir);
            if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true);

            _activator.ActivateMod(paths, modFolderName, log, containedIds);
            log($"Done! Combined mod '{modFolderName}' is staged and active in WARNO.");
        }
        catch
        {
            if (!Directory.Exists(outputDir) && Directory.Exists(backupDir))
            {
                Directory.Move(backupDir, outputDir);
            }
            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
            throw;
        }
    }

    private static string? ResolveCompiledPayloadRoot(WarnoPaths paths, SourceModEntry src)
    {
        if (src.Kind == SourceModKind.EditableLocal)
        {
            var saved = Path.Combine(paths.SavedModsRoot, src.ModName);
            return Directory.Exists(saved) ? saved : src.LocalPath;
        }
        return src.LocalPath;
    }

    private static void WriteCombinedConfigIni(
        WarnoPaths paths,
        IReadOnlyList<SourceModEntry> activeSources,
        string modName,
        string stageDir)
    {
        var mergedConfigKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var installedRev = MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
        var deckFormat = 0;

        for (var i = activeSources.Count - 1; i >= 0; i--)
        {
            var root = ResolveCompiledPayloadRoot(paths, activeSources[i]);
            if (root is null) continue;
            var iniPath = Path.Combine(root, "Config.ini");
            if (!File.Exists(iniPath)) continue;

            var ini = IniDocument.Load(iniPath);
            deckFormat = Math.Max(deckFormat, ini.GetInt("Properties", "DeckFormatVersion", 0));
            foreach (var (k, v) in ini.GetSection("Config"))
            {
                mergedConfigKeys[k] = v;
            }
        }

        var lines = new List<string>
        {
            "[Properties]",
            $"Name = {modName}",
            $"Description = Combined mod created by WARNO Studio ({string.Join(", ", activeSources.Select(s => s.ModName))})",
            "Author = WARNO Studio",
            $"ModGenVersion = {installedRev ?? activeSources[0].ModGenVersion ?? 0}",
            $"DeckFormatVersion = {deckFormat}",
            "",
            "[Config]"
        };
        foreach (var (k, v) in mergedConfigKeys.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            lines.Add($"{k} = {v}");
        }

        File.WriteAllLines(Path.Combine(stageDir, "Config.ini"), lines);
    }

    private void ApplyEditableSourceMods(
        string modSourceDir,
        IReadOnlyList<SourceModEntry> sources,
        Action<string> log,
        CancellationToken ct)
    {
        var originalsDir = Path.Combine(modSourceDir, OriginalsFolder);
        // Track which mod wrote each file first (highest priority first) so secondary editable NDFs 3-way merge cleanly.
        var writtenByMod = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var src in sources)
        {
            if (string.IsNullOrWhiteSpace(src.LocalPath) || !Directory.Exists(src.LocalPath)) continue;
            var deltas = _deltaAnalyzer.Analyze(src.LocalPath, ct);
            log($"  {src.ModName}: {deltas.Count} changed file(s)");

            foreach (var delta in deltas)
            {
                if (delta.Kind == DeltaKind.Deleted || delta.FullPath is null) continue;

                var relNative = delta.RelativePath.Replace('/', Path.DirectorySeparatorChar);
                var target = Path.Combine(modSourceDir, relNative);
                var backup = Path.Combine(originalsDir, relNative);

                if (File.Exists(target) && !File.Exists(backup))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(target, backup);
                }

                if (!writtenByMod.TryGetValue(delta.RelativePath, out var primaryModName))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(delta.FullPath, target, overwrite: true);
                    writtenByMod[delta.RelativePath] = src.ModName;
                }
                else if (delta.RelativePath.EndsWith(".ndf", StringComparison.OrdinalIgnoreCase) && File.Exists(backup))
                {
                    var vanillaText = File.ReadAllText(backup);
                    var primaryText = File.ReadAllText(target);
                    var secondaryText = File.ReadAllText(delta.FullPath);
                    var merge = NdfThreeWayMerger.Merge(vanillaText, primaryModName, primaryText, src.ModName, secondaryText);
                    File.WriteAllText(target, merge.MergedText);
                    log($"    3-way merged {Path.GetFileName(target)} ({merge.MergedPropertyCount} props, {merge.Conflicts.Count} conflict(s) won by {primaryModName})");
                }
            }
        }
    }

    private string GetOrLoad(WarnoPaths paths, Dictionary<string, string> cache, string relativePath)
    {
        if (!cache.TryGetValue(relativePath, out var text))
        {
            text = _vanilla.ReadText(paths, relativePath);
            cache[relativePath] = text;
        }
        return text;
    }

    private static async Task UpgradeModIfGamePatchedAsync(
        string pythonExe,
        WarnoPaths paths,
        string modSourceDir,
        string modFolderName,
        Action<string> log,
        CancellationToken ct)
    {
        var currentBase = VanillaArchive.GetBaseZipPath(paths);
        var modBase = Path.Combine(modSourceDir, "base.zip");
        if (!File.Exists(currentBase) || !File.Exists(modBase)) return;

        var currentHash = SourceDeltaAnalyzer.Sha256File(currentBase);
        var modHash = SourceDeltaAnalyzer.Sha256File(modBase);
        if (currentHash.Equals(modHash, StringComparison.Ordinal)) return;

        log("WARNO patch detected (base.zip changed): restoring clean originals to avoid UpdateMod conflicts...");
        RestoreOriginals(modSourceDir);

        var originalsDir = Path.Combine(modSourceDir, OriginalsFolder);
        if (Directory.Exists(originalsDir))
        {
            Directory.Delete(originalsDir, recursive: true);
        }

        var updateScript = Path.Combine(paths.ModsRoot, "Utils", "Scripts", "UpdateMod.py");
        if (File.Exists(updateScript))
        {
            log("Running Eugen UpdateMod.py on clean baseline (conflict-free)...");
            await RunSdkScriptAsync(pythonExe, paths, "UpdateMod.py", [modFolderName], modSourceDir, log, ct);
        }
        else
        {
            log("UpdateMod.py not found in SDK; recreating clean mod folder from latest WARNO...");
            Directory.Delete(modSourceDir, recursive: true);
            await RunSdkScriptAsync(pythonExe, paths, "CreateNewMod.py", [modFolderName], paths.ModsRoot, log, ct);
            await File.WriteAllTextAsync(Path.Combine(modSourceDir, MarkerFile), "Recreated by WARNO Studio after WARNO patch", ct);
        }
    }

    private static void RestoreOriginals(string modSourceDir)
    {
        var originalsDir = Path.Combine(modSourceDir, OriginalsFolder);
        if (!Directory.Exists(originalsDir)) return;

        foreach (var file in Directory.EnumerateFiles(originalsDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(originalsDir, file);
            var target = Path.Combine(modSourceDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static int ApplyAllDataChangesToMod(
        string modSourceDir,
        IReadOnlyList<AdditiveOperation> additives,
        IReadOnlyList<BalanceRule> rules,
        IReadOnlyList<NdfOverride> overrides,
        IReadOnlyList<ManualObjectList> manualLists,
        Action<string> log)
    {
        var originalsDir = Path.Combine(modSourceDir, OriginalsFolder);
        var totalEdits = 0;

        void EnsureBackup(string relativeNdfPath, string targetFile)
        {
            var backup = Path.Combine(originalsDir, relativeNdfPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(backup))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                File.Copy(targetFile, backup);
            }
        }

        foreach (var op in additives)
        {
            var target = Path.Combine(modSourceDir, op.RelativeNdfPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(target))
            {
                log($"  Skipping additive op '{op.Kind}': mod does not contain '{op.RelativeNdfPath}'.");
                continue;
            }

            EnsureBackup(op.RelativeNdfPath, target);
            var result = NdfPatcher.ApplyAdditive(File.ReadAllText(target), op);
            File.WriteAllText(target, result.PatchedText);
            totalEdits += result.Edits.Count;
            log($"  Additive '{op.Kind}' ({op.NewObjectName}{op.PropertyName}): {result.Edits.Count} edit(s) in {Path.GetFileName(target)}");
        }

        foreach (var rule in rules)
        {
            var target = Path.Combine(modSourceDir, rule.RelativeNdfPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(target))
            {
                throw new FileNotFoundException($"Mod does not contain '{rule.RelativeNdfPath}'.");
            }

            EnsureBackup(rule.RelativeNdfPath, target);
            var result = NdfPatcher.ApplyRule(File.ReadAllText(target), rule, manualLists);
            File.WriteAllText(target, result.PatchedText);
            totalEdits += result.Edits.Count;
            log($"  Rule '{rule.Name}': {result.Edits.Count} edit(s) in {Path.GetFileName(target)}");
        }

        foreach (var ov in overrides)
        {
            var target = Path.Combine(modSourceDir, ov.RelativeNdfPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(target))
            {
                throw new FileNotFoundException($"Mod does not contain '{ov.RelativeNdfPath}'.");
            }

            EnsureBackup(ov.RelativeNdfPath, target);
            var result = NdfPatcher.ApplyOverride(File.ReadAllText(target), ov);
            File.WriteAllText(target, result.PatchedText);
            totalEdits += result.Edits.Count;
            log($"  Override '{ov.ObjectName}.{ov.PropertyPath}': {result.Edits.Count} edit(s)");
        }

        return totalEdits;
    }

    private static async Task RunSdkScriptAsync(
        string pythonExe,
        WarnoPaths paths,
        string scriptName,
        IReadOnlyList<string> args,
        string workingDir,
        Action<string> log,
        CancellationToken ct)
    {
        var scriptPath = Path.Combine(paths.ModsRoot, "Utils", "Scripts", scriptName);
        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"WARNO SDK script not found: {scriptPath}");
        }

        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {scriptName}.");
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"WARNO SDK '{scriptName}' failed with exit code {proc.ExitCode}.");
        }
    }

    public static string SanitizeModName(string name)
    {
        var chars = name.Trim().Where(c => char.IsLetterOrDigit(c) || c is ' ' or '_' or '-').ToArray();
        var cleaned = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "WarnoStudioMod" : cleaned;
    }
}
