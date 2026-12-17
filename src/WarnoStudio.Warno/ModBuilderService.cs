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
    private static readonly SemaphoreSlim BuildLock = new(1,1);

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
        var sources=project.Sources.Entries.Where(s=>s.Enabled).ToList();
        if(sources.Any(s=>s.Kind!=SourceModKind.EditableLocal))
            throw new InvalidOperationException("NDF preview requires an editable base.");
        var changes=sources.Select(s=>(s.ModName,Deltas:_deltaAnalyzer.Analyze(s.LocalPath ??
            throw new InvalidDataException($"Missing source {s.ModName}.")))).ToList();
        string Load(string path)
        {
            if(texts.TryGetValue(path,out var cached)) return cached;
            string? content=null,owner=null;
            foreach(var source in changes)
            {
                var delta=source.Deltas.FirstOrDefault(d=>d.RelativePath.Equals(path,StringComparison.OrdinalIgnoreCase));
                if(delta==null) continue;
                if(owner==null)
                {
                    if(delta.FullPath==null) throw new InvalidDataException($"{path} deleted by {source.ModName}.");
                    content=File.ReadAllText(delta.FullPath);
                    owner=source.ModName;
                }
                else if(delta.FullPath!=null && delta.Kind!=DeltaKind.Added)
                    content=NdfThreeWayMerger.Merge(_vanilla.ReadText(paths,path),owner,content!,source.ModName,File.ReadAllText(delta.FullPath)).MergedText;
            }
            return content??_vanilla.ReadText(paths,path);
        }

        foreach (var op in project.Data.AdditiveOperations.Where(a => a.Enabled))
        {
            var key=BuildFiles.Relative(WarnoRulePresets.Canonical(op.RelativeNdfPath));
            var text=Load(key);
            var result = NdfPatcher.ApplyAdditive(text, op);
            if(result.Edits.Count==0) throw new InvalidDataException($"Cannot apply {op.Kind} to {op.TargetOrTemplateObject} in {key}.");
            texts[key] = result.PatchedText;
            previews.AddRange(result.Edits);
        }

        foreach (var rule in project.Data.SimpleRules.Where(r => r.Enabled))
        {
            var key=BuildFiles.Relative(WarnoRulePresets.Canonical(rule.RelativeNdfPath));
            var text=Load(key);
            var result = NdfPatcher.ApplyRule(text, rule, project.Data.ManualLists);
            texts[key] = result.PatchedText;
            previews.AddRange(result.Edits);
        }

        foreach (var ov in project.Data.NdfOverrides.Where(o => o.Enabled))
        {
            var key=BuildFiles.Relative(WarnoRulePresets.Canonical(ov.RelativeNdfPath));
            var text=Load(key);
            var result = NdfPatcher.ApplyOverride(text, ov);
            texts[key] = result.PatchedText;
            previews.AddRange(result.Edits);
        }

        return previews;
    }

    public async Task BuildAndActivateAsync(
        WarnoPaths paths,
        ModProject project,
        Action<string> log,
        CancellationToken ct = default, bool activate=true)
    {
        await BuildLock.WaitAsync(ct);
        try
        {
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<ModProject>(
                System.Text.Json.JsonSerializer.Serialize(project))!;
            await BuildAsync(paths, snapshot, log, ct,activate);
        }
        finally { BuildLock.Release(); }
    }

    private async Task BuildAsync(WarnoPaths paths, ModProject project, Action<string> log, CancellationToken ct,bool activate)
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

        var errors=CrossFileIntegrityChecker.Check(project).Where(i=>i.Severity==IntegritySeverity.Error).ToList();
        if(errors.Count>0) throw new InvalidDataException(string.Join(Environment.NewLine,errors.Select(e=>e.Message)));
        var compiled=activeSources.Any(s=>s.Kind!=SourceModKind.EditableLocal);
        var hasData=activeRules.Count+activeOverrides.Count+activeAdditives.Count>0;
        if(compiled && (hasData || activeSources.Any(s=>s.Kind==SourceModKind.EditableLocal)))
            throw new InvalidOperationException("Compiled sources cannot be combined with editable sources or NDF changes.");
        foreach(var source in activeSources)
        {
            if(!Directory.Exists(source.LocalPath))
                throw new InvalidOperationException($"Missing source {source.ModName}.");
            var revision=MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
            if(compiled && revision!=null && source.ModGenVersion is >0 && source.ModGenVersion!=revision)
                throw new InvalidOperationException($"Update {source.ModName} for revision {revision} before combining. Compiled files cannot be migrated safely.");
            if(compiled && !MergePlannerService.RuntimeFolders.Select(f=>Path.Combine(source.LocalPath,f))
                .Any(f=>Directory.Exists(f) && Directory.EnumerateFiles(f,"*",SearchOption.AllDirectories).Any()))
                throw new InvalidDataException($"No runtime files in {source.ModName}.");
        }
        foreach(var entry in activeScenarios) ScenarioBuilder.Validate(entry);
        async Task DeployExtrasAsync(string? targetModDir)
        {
            foreach(var entry in activeScenarios)
                await _scenarioBuilder.BuildAndPackScenarioAsync(paths, entry, targetModDir, log, ct);
            if(activeGraphs.Count>0) _runtimeLoader.InstallAndDeployGraphs(paths,project,log);
            else _runtimeLoader.ClearDeployedGraphs(paths);
        }
        if(activeSources.Count==0 && !hasData)
        {
            await DeployExtrasAsync(null);
            return;
        }
        var saved = Path.Combine(paths.SavedModsRoot,modFolderName);
        var modSourceDir = Path.Combine(paths.ModsRoot,modFolderName);
        BuildFiles.RequireAvailable(saved,project);
        if(!compiled) BuildFiles.RequireAvailable(modSourceDir,project);
        foreach(var source in activeSources)
            if(new[]{saved,modSourceDir}.Any(p=>Path.GetFullPath(source.LocalPath!).TrimEnd(Path.DirectorySeparatorChar)
                .Equals(Path.GetFullPath(p),StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A source cannot also be the output directory.");
        using var transaction = new OutputTransaction();
        var containedIds = activeSources
            .SelectMany(s => new[] { s.ModName, s.WorkshopId ?? string.Empty })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        if (compiled)
        {
            await BuildCompiledCombinedModAsync(paths, project, modFolderName, activeSources, transaction, log, ct);
        }
        else
        {
        var pythonExe = _python.Find(paths.ModsRoot, log);
        var markerPath = Path.Combine(modSourceDir, BuildFiles.Marker);
        transaction.Reserve(saved);
        transaction.Reserve(modSourceDir, copy:true);
        if (!Directory.Exists(modSourceDir))
        {
            log("Running Eugen CreateNewMod.py...");
            await RunSdkScriptAsync(pythonExe, paths, "CreateNewMod.py", [modFolderName], paths.ModsRoot, log, ct);
            if (!Directory.Exists(modSourceDir))
            {
                throw new DirectoryNotFoundException($"WARNO SDK did not create {modSourceDir}.");
            }

            await File.WriteAllTextAsync(markerPath, BuildFiles.Owner(project), ct);
        }
        else
        {
            // Conflict-free WARNO patch migration: if ModData\base.zip changed since this mod was created,
            // restore untouched pre-patch originals first (zero merge conflicts!), run UpdateMod.py,
            // and clear originals so fresh post-patch baselines are saved before re-applying the project's profile.
            await UpgradeModIfGamePatchedAsync(pythonExe, paths, modSourceDir, modFolderName, project.Sources.AutoMigrateOlderVersions, log, ct);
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

        log("Checking that new NDF references resolve across files...");
        var unresolved=CheckBuildReferences(modSourceDir,ct);
        if(unresolved.Count>0)
        {
            foreach(var issue in unresolved.Take(50)) log($"  [Error] {issue.Scope}: {issue.Message}");
            throw new InvalidDataException($"{unresolved.Count} unresolved NDF reference(s). The game would fail to generate or load this mod."+
                Environment.NewLine+string.Join(Environment.NewLine,unresolved.Take(10).Select(i=>$"{i.Scope}: {i.Message}")));
        }

        log("Running Eugen GenerateMod.py (this may take a few minutes)...");
        await RunSdkScriptAsync(pythonExe, paths, "GenerateMod.py", ["WARNO", modFolderName], modSourceDir, log, ct);

        }
        ct.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(Path.Combine(saved,BuildFiles.Marker),BuildFiles.Owner(project),ct);
        await File.WriteAllTextAsync(Path.Combine(saved,"warnostudio-input.sha256"),ModMaintenanceService.InputHash(project),ct);
        if(activate)
        {
            await DeployExtrasAsync(saved);
            log("Activating mod in WARNO...");
            _activator.ActivateMod(paths, modFolderName, log, containedIds);
        }
        transaction.Commit();
        log($"Done! '{modFolderName}' is built.");
    }

    private async Task BuildCompiledCombinedModAsync(
        WarnoPaths paths,
        ModProject project,
        string modFolderName,
        IReadOnlyList<SourceModEntry> activeSources,
        OutputTransaction transaction,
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
        var stageDir = outputDir + ".warnostudio-staging-" + Guid.NewGuid().ToString("N");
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

                // Automatically rebase outdated Workshop mods across WARNO revisions when enabled
                if (project.Sources.AutoMigrateOlderVersions && src.Kind == SourceModKind.WorkshopCompiled && rebaseReport.InstalledRevision > 0)
                {
                    var rebasedRoot = _rebaser.TryRebaseCompiledMod(paths, src, sourceRoot, rebaseReport.InstalledRevision, log);
                    if (rebasedRoot is not null) sourceRoot = rebasedRoot;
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

                        // When overwriting a compiled EUG0/CNDF database (.ndfbin or .txn), perform full 3-way semantic binary NDF merge!
                        if (File.Exists(dest) && (rel.EndsWith(".ndfbin", StringComparison.OrdinalIgnoreCase) || rel.EndsWith(".txn", StringComparison.OrdinalIgnoreCase)))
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

                        if (File.Exists(dest) && !File.ReadAllBytes(dest).AsSpan().SequenceEqual(File.ReadAllBytes(file)))
                            log($"    {rel}: also changed by a lower-priority mod and can't be merged; keeping {src.ModName}");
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

            ct.ThrowIfCancellationRequested();
            transaction.Reserve(outputDir);
            Directory.Move(stageDir, outputDir);
        }
        catch
        {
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
                var first=!writtenByMod.ContainsKey(delta.RelativePath);

                var relNative = delta.RelativePath.Replace('/', Path.DirectorySeparatorChar);
                var target = Path.Combine(modSourceDir, relNative);
                var backup = Path.Combine(originalsDir, relNative);

                if(first && !File.Exists(target) && delta.FullPath!=null)
                    File.AppendAllLines(Path.Combine(modSourceDir,"warnostudio-added.txt"),[delta.RelativePath]);
                if (first && File.Exists(target) && !File.Exists(backup))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(target, backup);
                }

                if (!writtenByMod.TryGetValue(delta.RelativePath, out var primaryModName))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    if(delta.FullPath==null) File.Delete(target);
                    else File.Copy(delta.FullPath, target, overwrite: true);
                    writtenByMod[delta.RelativePath] = src.ModName;
                }
                else if (delta.FullPath!=null && File.Exists(target))
                {
                    // Base is the vanilla original, or empty when the file is new in both mods.
                    var baseBytes = File.Exists(backup) ? File.ReadAllBytes(backup) : [];
                    var primaryBytes = File.ReadAllBytes(target);
                    var secondaryBytes = File.ReadAllBytes(delta.FullPath);
                    var name = Path.GetFileName(target);
                    if (secondaryBytes.AsSpan().SequenceEqual(primaryBytes) || secondaryBytes.AsSpan().SequenceEqual(baseBytes)) continue;
                    if (primaryBytes.AsSpan().SequenceEqual(baseBytes))
                    {
                        File.WriteAllBytes(target, secondaryBytes);
                        log($"    {name}: only {src.ModName} changed it; using its version");
                        continue;
                    }
                    if (!IsText(baseBytes) || !IsText(primaryBytes) || !IsText(secondaryBytes))
                    {
                        log($"    {name}: binary file changed by both {primaryModName} and {src.ModName}; keeping {primaryModName} (higher priority)");
                        continue;
                    }
                    var vanillaText = File.Exists(backup) ? File.ReadAllText(backup) : "";
                    var primaryText = File.ReadAllText(target);
                    var secondaryText = File.ReadAllText(delta.FullPath);
                    if (delta.RelativePath.EndsWith(".ndf", StringComparison.OrdinalIgnoreCase))
                    {
                        var merge = NdfThreeWayMerger.Merge(vanillaText, primaryModName, primaryText, src.ModName, secondaryText);
                        File.WriteAllText(target, merge.MergedText);
                        log($"    3-way merged {name} ({merge.MergedPropertyCount} change(s), {merge.Conflicts.Count} conflict(s) won by {primaryModName})");
                        foreach (var c in merge.Conflicts.Take(20))
                            log($"      conflict {c.ObjectName} {c.PropertyName}: kept {c.WinningMod}");
                    }
                    else if (SequenceMerge.MergeLines(vanillaText, primaryText, secondaryText) is { } lines)
                    {
                        File.WriteAllText(target, lines.Text);
                        log($"    line-merged {name} ({lines.Conflicts} conflicting region(s) won by {primaryModName})");
                    }
                    else log($"    {name}: versions too different to line-merge; keeping {primaryModName} (higher priority)");
                }
            }
        }
    }

    private static bool IsText(byte[] bytes) => Array.IndexOf(bytes, (byte)0) < 0;

    private static async Task UpgradeModIfGamePatchedAsync(
        string pythonExe,
        WarnoPaths paths,
        string modSourceDir,
        string modFolderName,
        bool allowMigration,
        Action<string> log,
        CancellationToken ct)
    {
        var currentBase = VanillaArchive.GetBaseZipPath(paths);
        var modBase = Path.Combine(modSourceDir, "base.zip");
        if (!File.Exists(currentBase) || !File.Exists(modBase)) return;

        var currentHash = SourceDeltaAnalyzer.Sha256File(currentBase);
        var modHash = SourceDeltaAnalyzer.Sha256File(modBase);
        if (currentHash.Equals(modHash, StringComparison.Ordinal)) return;

        if (!allowMigration) throw new InvalidOperationException("SDK migration disabled. Update the project base first.");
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
            throw new FileNotFoundException("SDK migration requires UpdateMod.py. Existing project preserved.");
        }
    }

    /// <summary>
    /// Every reference that this build added to a file (rules, overrides, clones, merged source mods) must resolve to
    /// a name defined somewhere in the mod's NDF tree (its vanilla base copy included).
    /// </summary>
    private static IReadOnlyList<IntegrityIssue> CheckBuildReferences(string modSourceDir,CancellationToken ct)
    {
        var originalsDir=Path.Combine(modSourceDir,OriginalsFolder);
        var changed=new List<(string Path,string OriginalText,string FinalText)>();
        if(Directory.Exists(originalsDir))
        {
            foreach(var backup in Directory.EnumerateFiles(originalsDir,"*.ndf",SearchOption.AllDirectories))
            {
                var rel=Path.GetRelativePath(originalsDir,backup);
                var target=Path.Combine(modSourceDir,rel);
                if(!File.Exists(target)) continue;
                var original=File.ReadAllText(backup);
                var final=File.ReadAllText(target);
                if(original!=final) changed.Add((rel.Replace('\\','/'),original,final));
            }
        }
        var addedList=Path.Combine(modSourceDir,"warnostudio-added.txt");
        if(File.Exists(addedList))
        {
            foreach(var rel in File.ReadAllLines(addedList).Where(l=>l.EndsWith(".ndf",StringComparison.OrdinalIgnoreCase)))
            {
                var target=Path.Combine(modSourceDir,rel.Replace('/',Path.DirectorySeparatorChar));
                if(File.Exists(target)) changed.Add((rel,"",File.ReadAllText(target)));
            }
        }
        if(changed.Count==0) return [];

        var defined=new HashSet<string>(StringComparer.Ordinal);
        var originalsPrefix=Path.GetFullPath(originalsDir)+Path.DirectorySeparatorChar;
        foreach(var file in Directory.EnumerateFiles(modSourceDir,"*.ndf",SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if(Path.GetFullPath(file).StartsWith(originalsPrefix,StringComparison.OrdinalIgnoreCase)) continue;
            foreach(var name in CrossFileIntegrityChecker.DefinedNames(File.ReadAllText(file))) defined.Add(name);
        }
        return CrossFileIntegrityChecker.CheckReferences(changed,defined);
    }

    private static void RestoreOriginals(string modSourceDir)
    {
        var originalsDir = Path.Combine(modSourceDir, OriginalsFolder);
        var added=Path.Combine(modSourceDir,"warnostudio-added.txt");
        if (!Directory.Exists(originalsDir) && !File.Exists(added)) return;
        Directory.CreateDirectory(originalsDir);

        foreach (var file in Directory.EnumerateFiles(originalsDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(originalsDir, file);
            var target = Path.Combine(modSourceDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        if(File.Exists(added))
        {
            foreach(var path in File.ReadAllLines(added))
            {
                File.Delete(BuildFiles.DataFile(modSourceDir,path));
                File.Delete(BuildFiles.DataFile(originalsDir,path));
            }
            File.Delete(added);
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

        string ResolveOrMaterialize(string relativeNdfPath)
        {
            var canonical = WarnoRulePresets.Canonical(relativeNdfPath);
            var target = BuildFiles.DataFile(modSourceDir, canonical);
            if (!File.Exists(target))
            {
                // Current WARNO CreateNewMod.py extracts vanilla files under Mods\<ModName>\base\GameData\...
                // Copy the file from base\ into the mod's overlay tree before patching.
                var baseCopy = BuildFiles.DataFile(Path.Combine(modSourceDir, "base"), canonical);
                if (File.Exists(baseCopy))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(baseCopy, target, overwrite: true);
                }
            }
            return target;
        }

        foreach (var op in additives)
        {
            var target = ResolveOrMaterialize(op.RelativeNdfPath);
            if (!File.Exists(target))
            {
                throw new FileNotFoundException($"Missing additive target {op.RelativeNdfPath}.");
            }

            EnsureBackup(WarnoRulePresets.Canonical(op.RelativeNdfPath), target);
            var result = NdfPatcher.ApplyAdditive(File.ReadAllText(target), op);
            if(result.Edits.Count==0) throw new InvalidDataException($"Missing or ambiguous target for {op.Kind}: {op.TargetOrTemplateObject}.");
            if(result.Edits.Count>0) File.WriteAllText(target, result.PatchedText);
            totalEdits += result.Edits.Count;
            log($"  Additive '{op.Kind}' ({op.NewObjectName}{op.PropertyName}): {result.Edits.Count} edit(s) in {Path.GetFileName(target)}");
        }

        foreach (var rule in rules)
        {
            var target = ResolveOrMaterialize(rule.RelativeNdfPath);
            if (!File.Exists(target))
            {
                throw new FileNotFoundException($"Mod does not contain '{rule.RelativeNdfPath}'.");
            }

            EnsureBackup(WarnoRulePresets.Canonical(rule.RelativeNdfPath), target);
            var result = NdfPatcher.ApplyRule(File.ReadAllText(target), rule, manualLists);
            if(result.Edits.Count>0) File.WriteAllText(target, result.PatchedText);
            totalEdits += result.Edits.Count;
            log($"  Rule '{rule.Name}': {result.Edits.Count} edit(s) in {Path.GetFileName(target)}");
        }

        foreach (var ov in overrides)
        {
            var target = ResolveOrMaterialize(ov.RelativeNdfPath);
            if (!File.Exists(target))
            {
                throw new FileNotFoundException($"Mod does not contain '{ov.RelativeNdfPath}'.");
            }

            EnsureBackup(WarnoRulePresets.Canonical(ov.RelativeNdfPath), target);
            var result = NdfPatcher.ApplyOverride(File.ReadAllText(target), ov);
            if(result.Edits.Count>0) File.WriteAllText(target, result.PatchedText);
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
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(scriptPath);
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {scriptName}.");
        // Answer any interactive y/n prompt (e.g. GenerateMod.py PromptRemoveUnchangedFiles) and close stdin so it never hangs.
        try
        {
            await proc.StandardInput.WriteLineAsync("y");
            proc.StandardInput.Close();
        }
        catch { }
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        try { await proc.WaitForExitAsync(ct); }
        catch(OperationCanceledException)
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree:true);
            await proc.WaitForExitAsync();
            throw;
        }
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
