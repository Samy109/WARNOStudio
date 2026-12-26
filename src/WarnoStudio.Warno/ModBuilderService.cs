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
        var vanillaZip=VanillaArchive.GetBaseZipPath(paths);
        var changes=sources.Select(s=>(s.ModName,Deltas:s.Kind==SourceModKind.EditableLocal
            ? _deltaAnalyzer.Analyze(s.LocalPath ?? throw new InvalidDataException($"Missing source {s.ModName}."))
            : _deltaAnalyzer.Analyze(s.LocalPath ?? throw new InvalidDataException($"Missing source {s.ModName}."),default,vanillaZip,false))).ToList();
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

        foreach (var group in project.Data.Tags.Where(t => t.Enabled && t.ObjectNames.Count > 0)
                     .GroupBy(t => BuildFiles.Relative(WarnoRulePresets.Canonical(t.RelativeNdfPath)), StringComparer.OrdinalIgnoreCase))
        {
            var result = NdfPatcher.ApplyTags(Load(group.Key), group.ToList(), group.Key);
            texts[group.Key] = result.PatchedText;
            previews.AddRange(result.Edits);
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
        CancellationToken ct = default, bool activate=true, Action<double>? progress=null)
    {
        await BuildLock.WaitAsync(ct);
        try
        {
            _progress = progress;
            Progress(0);
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<ModProject>(
                System.Text.Json.JsonSerializer.Serialize(project))!;
            await BuildAsync(paths, snapshot, log, ct,activate);
            Progress(1);
        }
        finally
        {
            _progress = null;
            BuildLock.Release();
        }
    }

    // Build progress, 0..1, for the progress bar. Builds never overlap (BuildLock), so one field is enough.
    private Action<double>? _progress;
    private void Progress(double value) => _progress?.Invoke(Math.Clamp(value, 0, 1));

    private async Task BuildAsync(WarnoPaths paths, ModProject project, Action<string> log, CancellationToken ct,bool activate)
    {
        var modFolderName = SanitizeModName(project.Name);
        // Copies, with the revision read from each mod's current files: the project keeps the one seen when the mod was added.
        var activeSources = project.Sources.Entries.Where(e => e.Enabled).Select(e => new SourceModEntry
        {
            ModName = e.ModName, Kind = e.Kind, WorkshopId = e.WorkshopId, LocalPath = e.LocalPath,
            ModGenVersion = CurrentModGenVersion(paths, e) ?? e.ModGenVersion
        }).ToList();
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
        var activeTags = project.Data.Tags.Where(t => t.Enabled && t.ObjectNames.Count > 0).ToList();
        var hasData=activeRules.Count+activeOverrides.Count+activeAdditives.Count+activeTags.Count>0;
        // Compiled Workshop mods ship the NDF source of what they changed, so the build works on text:
        // diff each mod against vanilla line by line, merge, apply the project's rules, then generate with Eugen's SDK.
        // Their art only exists cooked (Workshop mods never ship the PNG/FBX/WAV sources AssetCooker needs), so
        // GenerateWithCarriedArtAsync has AssetCooker skip it and carries each mod's cooked files instead.
        // Only a compiled mod that ships no NDF source at all forces the compiled-file merge.
        var compiledSources=activeSources.Where(s=>s.Kind!=SourceModKind.EditableLocal).ToList();
        var needCompiledMerge=compiledSources.Where(s=>s.LocalPath is null || !SourceDeltaAnalyzer.HasSourceText(s.LocalPath)).ToList();
        var compiled=needCompiledMerge.Count>0;
        var artSources=compiled ? [] : compiledSources.Where(s=>HasCookedArt(s.LocalPath!)).ToList();
        if(compiled)
        {
            log($"{string.Join(", ",needCompiledMerge.Select(s=>$"'{s.ModName}'"))} ship{(needCompiledMerge.Count==1?"s":"")} no NDF source, "+
                "so it can't be diffed against vanilla; this project is merged as compiled files.");
            if(hasData)
                throw new InvalidOperationException($"{string.Join(", ",needCompiledMerge.Select(s=>$"'{s.ModName}'"))} ship{(needCompiledMerge.Count==1?"s":"")} no NDF source, so this project is merged as compiled files, "+
                    "and NDF rules, overrides and additive ops need NDF source to apply to. Remove those edits, or remove those mods.");
            foreach(var editable in activeSources.Where(s=>s.Kind==SourceModKind.EditableLocal))
                if(!Directory.Exists(GeneratedMods.Find(paths,editable.ModName)))
                    throw new InvalidOperationException($"'{editable.ModName}' is an editable mod and has not been generated yet. Build it once on its own so its compiled files exist, then build this project again.");
        }
        if(!compiled && compiledSources.Count>0)
        {
            var installed=MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
            foreach(var s in compiledSources)
                if(installed!=null && CurrentModGenVersion(paths,s) is int rev && rev!=installed)
                {
                    if(ModRebaserService.FindVanillaNdfArchive(paths.WarnoRoot,rev,exactOnly:true) is null)
                        throw new InvalidOperationException($"'{s.ModName}' was built for WARNO revision {rev} (installed: {installed}), and that revision's game data is no longer in WARNO\\Data\\PC, "+
                            "so Studio can't tell its own changes apart from Eugen's changes since. Remove it from this project until its author updates it.");
                    if(!Directory.Exists(Path.Combine(s.LocalPath!,"Gen","NDF")))
                        throw new InvalidOperationException($"'{s.ModName}' was built for WARNO revision {rev} (installed: {installed}) and ships no compiled data to compare against that revision. Remove it from this project until its author updates it.");
                    log($"'{s.ModName}' was built for WARNO revision {rev}; its changes will be carried over to {installed}.");
                }
        }
        foreach(var source in activeSources)
        {
            if(!Directory.Exists(source.LocalPath))
                throw new InvalidOperationException($"Missing source {source.ModName}.");
            var revision=MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
            if(compiled)
            {
                if(revision!=null && source.ModGenVersion is >0 && source.ModGenVersion!=revision)
                {
                    if(!project.Sources.AutoMigrateOlderVersions)
                        throw new InvalidOperationException($"'{source.ModName}' was built for WARNO revision {source.ModGenVersion} (installed: {revision}). "+
                            "Turn on 'Auto-migrate older versions' so WARNO Studio rebases it, or update the mod itself.");
                    if(ModRebaserService.FindVanillaNdfArchive(paths.WarnoRoot,source.ModGenVersion.Value,exactOnly:true) is null)
                        throw new InvalidOperationException($"'{source.ModName}' was built for WARNO revision {source.ModGenVersion} (installed: {revision}), "+
                            $"and that revision's game data is no longer on disk, so it can't be rebased. Update the mod itself first.");
                    log($"'{source.ModName}' targets WARNO revision {source.ModGenVersion}; it will be rebased to {revision}.");
                }
            }
            if(compiled && !MergePlannerService.RuntimeFolders.Select(f=>Path.Combine(ResolveCompiledPayloadRoot(paths,source) ?? source.LocalPath,f))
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
        Progress(0.03);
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
            await UpgradeModIfGamePatchedAsync(pythonExe, paths, modSourceDir, modFolderName, log, ct);
        }

        Progress(0.10);
        log("Restoring clean baseline files before re-applying profile rules...");
        RestoreOriginals(modSourceDir);
        Progress(0.12);

        if (activeSources.Count > 0)
        {
            log($"Layering {activeSources.Count} editable source mod(s) with 3-way NDF merging...");
            ApplyEditableSourceMods(modSourceDir, activeSources, paths, log, ct);
        }

        if (hasData)
        {
            var totalEdits = ApplyAllDataChangesToMod(modSourceDir, activeTags, activeAdditives, activeRules, activeOverrides, project.Data.ManualLists, log);
            log($"Applied {totalEdits} tag/additive/rule/override edit(s).");
        }
        Progress(0.60);

        log("Checking that new NDF references resolve across files...");
        var unresolved=CheckBuildReferences(modSourceDir,ct);
        if(unresolved.Count>0)
        {
            foreach(var issue in unresolved.Take(50)) log($"  [Error] {issue.Scope}: {issue.Message}");
            throw new InvalidDataException($"{unresolved.Count} unresolved NDF reference(s). The game would fail to generate or load this mod."+
                Environment.NewLine+string.Join(Environment.NewLine,unresolved.Take(10).Select(i=>$"{i.Scope}: {i.Message}")));
        }

        Progress(0.65);
        if (artSources.Count == 0)
        {
            log("Running Eugen GenerateMod.py (this may take a few minutes)...");
            await RunSdkScriptAsync(pythonExe, paths, "GenerateMod.py", ["WARNO", modFolderName], modSourceDir, log, ct);
        }
        else
        {
            await GenerateWithCarriedArtAsync(pythonExe, paths, modSourceDir, modFolderName, artSources, log, ct);
        }
        Progress(0.93);

        // GenerateMod only creates empty DecorsSets/Maps/Scenarios folders; copy the compiled mods' own datapacks in,
        // lowest priority first so a higher-priority mod's file wins.
        for (var i = activeSources.Count - 1; i >= 0; i--)
        {
            var src = activeSources[i];
            if (src.Kind == SourceModKind.EditableLocal || src.LocalPath is null) continue;
            foreach (var folder in new[] { "DecorsSets", "Maps", "Scenarios" })
            {
                var from = Path.Combine(src.LocalPath, folder);
                if (!Directory.Exists(from)) continue;
                var copied = 0;
                foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
                {
                    var dest = Path.Combine(saved, folder, Path.GetRelativePath(from, file));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(file, dest, overwrite: true);
                    copied++;
                }
                if (copied > 0) log($"  Copied {copied} {folder} file(s) from {src.ModName}.");
            }
        }
        Progress(0.96);

        // Eugen generates a blank Config.ini (DeckFormatVersion 0, no tags, no [Config]), which marks the result as a
        // non-gameplay mod; WARNO then asks to relaunch to activate the "appropriate mods". Carry the sources' values.
        ApplySourceModProperties(Path.Combine(saved, "Config.ini"), paths, activeSources, log);
        }
        ct.ThrowIfCancellationRequested();
        await File.WriteAllTextAsync(Path.Combine(saved,BuildFiles.Marker),BuildFiles.Owner(project),ct);
        await File.WriteAllTextAsync(Path.Combine(saved,"warnostudio-input.sha256"),ModMaintenanceService.InputHash(project),ct);
        if(activate)
        {
            Progress(0.97);
            await DeployExtrasAsync(saved);
            log("Activating mod in WARNO...");
            _activator.ActivateMod(paths, modFolderName, log, containedIds);
        }
        transaction.Commit();
        // This build replaces the project's set-aside copy.
        var aside = Path.Combine(GeneratedMods.SetAsideRoot(paths), modFolderName);
        if (BuildFiles.Owned(aside, project))
        {
            try { Directory.Delete(aside, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"Could not remove the older copy in {aside}: {e.Message}"); }
        }
        // Built without activating (updating outdated modpacks): it must not sit beside an active mod with the same ID.
        if (!activate) GeneratedMods.SetAsideAfterBuild(paths, modFolderName, _activator.ReadActivated(paths), log);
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
                if (rebaseReport.InstalledRevision > 0 && src.ModGenVersion is > 0 && src.ModGenVersion != rebaseReport.InstalledRevision)
                {
                    sourceRoot = _rebaser.TryRebaseCompiledMod(paths, src, sourceRoot, rebaseReport.InstalledRevision, log)
                        ?? throw new InvalidOperationException($"Could not rebase '{src.ModName}' from WARNO revision {src.ModGenVersion} to {rebaseReport.InstalledRevision}.");
                }

                Progress(0.05 + 0.80 * (activeSources.Count - 1 - i) / activeSources.Count);
                log($"  Staging '{src.ModName}'...");
                // An editable mod's generated folder holds a copy of every vanilla source file. Stage only the ones
                // it really changed, or its untouched copies would override other mods' edits to the same files.
                HashSet<string>? changedSource = null;
                if (src.Kind == SourceModKind.EditableLocal && src.LocalPath is not null &&
                    File.Exists(Path.Combine(src.LocalPath, "base.zip")))
                {
                    changedSource = _deltaAnalyzer.Analyze(src.LocalPath, ct)
                        .Where(d => d.Kind != DeltaKind.Deleted)
                        .Select(d => d.RelativePath.Replace('\\', '/'))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    log($"    {changedSource.Count} source file(s) changed by '{src.ModName}'; its unchanged vanilla copies are skipped.");
                }
                foreach (var folder in MergePlannerService.RuntimeFolders)
                {
                    var srcFolder = Path.Combine(sourceRoot, folder);
                    if (!Directory.Exists(srcFolder)) continue;

                    foreach (var file in Directory.EnumerateFiles(srcFolder, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var rel = Path.GetRelativePath(sourceRoot, file);
                        if (changedSource is not null &&
                            (folder.Equals("GameData", StringComparison.OrdinalIgnoreCase) ||
                             folder.Equals("CommonData", StringComparison.OrdinalIgnoreCase)) &&
                            !changedSource.Contains(rel.Replace('\\', '/')))
                            continue;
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
            Progress(0.88);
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

    /// <summary>True when a compiled mod ships cooked art (textures, meshes, sounds, animations) in its Gen folder.</summary>
    internal static bool HasCookedArt(string modRoot) =>
        new[] { "PC", "Assets", "Animation", "MeshPack" }.Any(f =>
        {
            var dir = Path.Combine(modRoot, "Gen", f);
            return Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Any();
        });

    private static int? CurrentModGenVersion(WarnoPaths paths, SourceModEntry src)
    {
        var root = ResolveCompiledPayloadRoot(paths, src);
        var ini = root is null ? null : Path.Combine(root, "Config.ini");
        if (ini is null || !File.Exists(ini)) return null;
        try
        {
            var rev = IniDocument.Load(ini).GetInt("Properties", "ModGenVersion", -1);
            return rev > 0 ? rev : null;
        }
        catch { return null; }
    }

    private static string? ResolveCompiledPayloadRoot(WarnoPaths paths, SourceModEntry src)
    {
        if (src.Kind == SourceModKind.EditableLocal)
        {
            var saved = GeneratedMods.Find(paths, src.ModName);
            return Directory.Exists(saved) ? saved : src.LocalPath;
        }
        return src.LocalPath;
    }

    /// <summary>
    /// Gives a generated mod the gameplay identity of the mods it was built from: the highest DeckFormatVersion,
    /// every source's Steam tags, and every source's [Config] compatibility entries (one per game database the mod
    /// replaces; the value is the same for that database in every mod). Comments and other keys are kept.
    /// </summary>
    internal static void ApplySourceModProperties(string configPath, WarnoPaths paths, IReadOnlyList<SourceModEntry> sources, Action<string> log)
    {
        if (!File.Exists(configPath)) throw new FileNotFoundException($"Generated mod has no Config.ini: {configPath}");
        static string Value(string line)
        {
            var v = line[(line.IndexOf('=') + 1)..];
            var semi = v.IndexOf(';');
            return (semi >= 0 ? v[..semi] : v).Trim();
        }
        var deck = 0;
        var tags = new List<string>();
        var config = new List<KeyValuePair<string, string>>();
        foreach (var src in sources)
        {
            var root = ResolveCompiledPayloadRoot(paths, src);
            var ini = root is null ? null : Path.Combine(root, "Config.ini");
            if (ini is null || !File.Exists(ini)) continue;
            // [Config] values are per-revision hashes of game databases: an outdated mod's would be wrong for this game.
            var installed = MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
            var outdated = installed is not null && CurrentModGenVersion(paths, src) is int rev && rev != installed;
            var section = "";
            foreach (var raw in File.ReadAllLines(ini))
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) { section = line[1..line.IndexOf(']')]; continue; }
                if (!line.Contains('=')) continue;
                var key = line[..line.IndexOf('=')].Trim();
                if (section.Equals("Properties", StringComparison.OrdinalIgnoreCase))
                {
                    if (key.Equals("DeckFormatVersion", StringComparison.OrdinalIgnoreCase) && int.TryParse(Value(line), out var d)) deck = Math.Max(deck, d);
                    if (key.Equals("TagList", StringComparison.OrdinalIgnoreCase))
                        foreach (var t in Value(line).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            if (!tags.Contains(t, StringComparer.OrdinalIgnoreCase)) tags.Add(t);
                }
                else if (!outdated && section.Equals("Config", StringComparison.OrdinalIgnoreCase) && !config.Any(c => c.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
                    config.Add(new(key, Value(line)));
            }
        }

        var lines = File.ReadAllLines(configPath).ToList();
        string Replace(string line, string value)
        {
            var eq = line.IndexOf('=');
            var semi = line.IndexOf(';', eq);
            return line[..(eq + 1)] + " " + value + (semi >= 0 ? " " + line[semi..] : "");
        }
        var current = "";
        var configStart = -1;
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith('[')) { current = line[1..line.IndexOf(']')]; if (current.Equals("Config", StringComparison.OrdinalIgnoreCase)) configStart = i; continue; }
            if (!line.Contains('=')) continue;
            var key = line[..line.IndexOf('=')].Trim();
            if (current.Equals("Properties", StringComparison.OrdinalIgnoreCase))
            {
                if (key.Equals("DeckFormatVersion", StringComparison.OrdinalIgnoreCase) && int.TryParse(Value(line), out var d) && deck > d)
                    lines[i] = Replace(lines[i], deck.ToString());
                if (key.Equals("TagList", StringComparison.OrdinalIgnoreCase) && tags.Count > 0)
                {
                    var merged = Value(line).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                    foreach (var t in tags) if (!merged.Contains(t, StringComparer.OrdinalIgnoreCase)) merged.Add(t);
                    lines[i] = Replace(lines[i], string.Join(",", merged));
                }
            }
            else if (current.Equals("Config", StringComparison.OrdinalIgnoreCase)) existing.Add(key);
        }
        var add = config.Where(c => !existing.Contains(c.Key)).Select(c => $"{c.Key}={c.Value}").ToList();
        if (add.Count > 0)
        {
            if (configStart < 0)
            {
                if (lines.Count > 0 && lines[^1].Trim().Length > 0) lines.Add("");
                lines.Add("[Config] ; Used for mod compatibility check, do not modify");
                lines.AddRange(add);
            }
            else
            {
                var end = configStart + 1;
                while (end < lines.Count && !lines[end].TrimStart().StartsWith('[')) end++;
                while (end > configStart + 1 && lines[end - 1].Trim().Length == 0) end--;
                lines.InsertRange(end, add);
            }
        }
        File.WriteAllLines(configPath, lines);
        log($"Config.ini: DeckFormatVersion {deck}, tags [{string.Join(", ", tags)}], {config.Count} compatibility entr{(config.Count == 1 ? "y" : "ies")} from the source mods.");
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
        var tags = new List<string>();

        for (var i = activeSources.Count - 1; i >= 0; i--)
        {
            var root = ResolveCompiledPayloadRoot(paths, activeSources[i]);
            if (root is null) continue;
            var iniPath = Path.Combine(root, "Config.ini");
            if (!File.Exists(iniPath)) continue;

            var ini = IniDocument.Load(iniPath);
            deckFormat = Math.Max(deckFormat, ini.GetInt("Properties", "DeckFormatVersion", 0));
            foreach (var tag in (ini.Get("Properties", "TagList") ?? "").Split(';')[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) tags.Add(tag);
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
            $"TagList = {string.Join(",", tags)}",
            "ID = 0",
            "Version = 0",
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
        WarnoPaths paths,
        Action<string> log,
        CancellationToken ct)
    {
        var installedRevision = MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
        var originalsDir = Path.Combine(modSourceDir, OriginalsFolder);
        // Track which mod wrote each file first (highest priority first) so secondary editable NDFs 3-way merge cleanly.
        var writtenByMod = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var currentBaseZip = Path.Combine(modSourceDir, "base.zip");
        var rebaseDir = Path.Combine(Path.GetTempPath(), "WarnoStudio-rebase-" + Guid.NewGuid().ToString("N"));
        // An SDK mod folder only holds the files a mod overrides; vanilla lives in its base.zip.
        // The 3-way merge base must be that vanilla file, never an empty one.
        using var vanillaZip = File.Exists(currentBaseZip) ? System.IO.Compression.ZipFile.OpenRead(currentBaseZip) : null;
        var vanillaEntries = new Dictionary<string, System.IO.Compression.ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        if (vanillaZip != null)
            foreach (var e in vanillaZip.Entries)
                if (!string.IsNullOrEmpty(e.Name)) vanillaEntries.TryAdd(e.FullName.Replace('\\', '/').TrimStart('/'), e);
        byte[] VanillaBytes(string relPath, string backupPath)
        {
            if (File.Exists(backupPath)) return File.ReadAllBytes(backupPath);
            if (!vanillaEntries.TryGetValue(relPath, out var entry)) return [];
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        var merged = 0;
        try
        {
        foreach (var src in sources)
        {
            Progress(0.12 + 0.45 * merged++ / Math.Max(1, sources.Count));
            if (string.IsNullOrWhiteSpace(src.LocalPath) || !Directory.Exists(src.LocalPath)) continue;
            var isCompiled = src.Kind != SourceModKind.EditableLocal;
            var deltas = isCompiled
                ? _deltaAnalyzer.Analyze(src.LocalPath, ct, currentBaseZip, reportDeletions: false)
                : _deltaAnalyzer.Analyze(src.LocalPath, ct);
            log(isCompiled
                ? $"  {src.ModName}: {deltas.Count} source file(s) differ from vanilla (compared line by line against the game's own files)"
                : $"  {src.ModName}: {deltas.Count} changed file(s)");
            deltas = isCompiled
                ? RebaseOutdatedCompiledDeltas(src, deltas, paths, installedRevision, VanillaBytes, Path.Combine(rebaseDir, Guid.NewGuid().ToString("N")), log)
                : RebaseEditableDeltas(src, deltas, currentBaseZip, Path.Combine(rebaseDir, Guid.NewGuid().ToString("N")), log, ct);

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
                    var baseBytes = VanillaBytes(delta.RelativePath, backup);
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
                    var vanillaText = DecodeText(baseBytes);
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
        finally
        {
            if (Directory.Exists(rebaseDir)) Directory.Delete(rebaseDir, recursive: true);
        }
    }

    /// <summary>
    /// An editable mod made on an older WARNO keeps that version's vanilla text in every file it touched. Re-applies
    /// its own changes (mod file vs its own base.zip) onto the current game's files, so the patch's changes survive;
    /// where the mod and the patch changed the same value, the mod's value is kept.
    /// </summary>
    /// <summary>
    /// A Workshop mod built for an older WARNO ships whole copies of that revision's files, so a plain diff against
    /// today's files would also undo everything Eugen changed since. Its compiled data, compared with that revision's
    /// game data, says exactly which objects and fields the mod itself changed; only those are carried onto today's files.
    /// </summary>
    internal static IReadOnlyList<SourceDelta> RebaseOutdatedCompiledDeltas(
        SourceModEntry src,
        IReadOnlyList<SourceDelta> deltas,
        WarnoPaths paths,
        int? installedRevision,
        Func<string, string, byte[]> vanillaBytes,
        string workDir,
        Action<string> log)
    {
        var modRevision = CurrentModGenVersion(paths, src);
        if (installedRevision is null || modRevision is null || modRevision == installedRevision) return deltas;
        log($"  {src.ModName} was built for WARNO {modRevision}; finding its own changes so Eugen's changes since then are kept...");
        var changes = ModRebaserService.LearnModChanges(paths.WarnoRoot, src.LocalPath!, modRevision.Value, log)
            ?? throw new InvalidOperationException($"'{src.ModName}': WARNO {modRevision}'s game data or the mod's compiled data is missing, so its changes can't be told apart from Eugen's.");
        Directory.CreateDirectory(workDir);
        var kept = new List<SourceDelta>();
        int dropped = 0, carriedFiles = 0, carriedObjects = 0, alreadyCurrent = 0;
        foreach (var delta in deltas)
        {
            if (delta.FullPath is null || !delta.RelativePath.EndsWith(".ndf", StringComparison.OrdinalIgnoreCase))
            {
                kept.Add(delta);
                continue;
            }
            var current = vanillaBytes(delta.RelativePath, "");
            if (current.Length == 0)
            {
                kept.Add(delta); // a file of the mod's own
                continue;
            }
            var currentText = DecodeText(current);
            var result = NdfTransplant.Apply(currentText, File.ReadAllText(delta.FullPath), changes);
            foreach (var note in result.Notes) log($"    {Path.GetFileName(delta.RelativePath)}: {note}");
            if (result.ObjectsCarried == 0 || result.Text == currentText)
            {
                if (result.ObjectsCarried > 0) alreadyCurrent += result.ObjectsCarried;
                dropped++;
                continue;
            }
            var path = Path.Combine(workDir, delta.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, result.Text);
            kept.Add(delta with { FullPath = path });
            carriedFiles++;
            carriedObjects += result.ObjectsCarried;
        }
        log($"    carried {carriedObjects} changed object(s) in {carriedFiles} file(s) onto WARNO {installedRevision}; " +
            $"{dropped} file(s) only differed because of Eugen's own changes and keep the current game's version");
        if (alreadyCurrent > 0)
            log($"    {alreadyCurrent} of its changes already match the current game, so there was nothing to carry for them");
        return kept;
    }

    public static IReadOnlyList<SourceDelta> RebaseEditableDeltas(
        SourceModEntry src,
        IReadOnlyList<SourceDelta> deltas,
        string currentBaseZip,
        string workDir,
        Action<string> log,
        CancellationToken ct)
    {
        var modBaseZip = Path.Combine(src.LocalPath!, "base.zip");
        if (!File.Exists(currentBaseZip) || !File.Exists(modBaseZip) ||
            SourceDeltaAnalyzer.Sha256File(modBaseZip) == SourceDeltaAnalyzer.Sha256File(currentBaseZip))
            return deltas;

        log($"  {src.ModName} was made on an older WARNO; re-applying its changes to the current game files...");
        using var oldZip = System.IO.Compression.ZipFile.OpenRead(modBaseZip);
        using var newZip = System.IO.Compression.ZipFile.OpenRead(currentBaseZip);
        static Dictionary<string, System.IO.Compression.ZipArchiveEntry> Index(System.IO.Compression.ZipArchive zip)
        {
            var map = new Dictionary<string, System.IO.Compression.ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in zip.Entries)
                if (!string.IsNullOrEmpty(e.Name)) map.TryAdd(e.FullName.Replace('\\', '/').TrimStart('/'), e);
            return map;
        }
        static byte[] Read(System.IO.Compression.ZipArchiveEntry e)
        {
            using var s = e.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        static string Decode(byte[] bytes) => new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8, true).ReadToEnd();
        var oldEntries = Index(oldZip);
        var newEntries = Index(newZip);

        var result = new List<SourceDelta>(deltas.Count);
        int rebased = 0, kept = 0, conflicts = 0;
        foreach (var delta in deltas)
        {
            ct.ThrowIfCancellationRequested();
            if (delta.Kind != DeltaKind.Modified || delta.FullPath is null ||
                !oldEntries.TryGetValue(delta.RelativePath, out var oldEntry))
            {
                result.Add(delta);
                continue;
            }
            var modBytes = File.ReadAllBytes(delta.FullPath);
            var oldBytes = Read(oldEntry);
            byte[]? newBytes = newEntries.TryGetValue(delta.RelativePath, out var newEntry) ? Read(newEntry) : null;
            if (newBytes is null || newBytes.AsSpan().SequenceEqual(oldBytes))
            {
                // The patch didn't touch this file (or removed it): the mod's file is already right.
                result.Add(delta);
                continue;
            }
            if (!IsText(modBytes) || !IsText(oldBytes) || !IsText(newBytes))
            {
                log($"    {delta.RelativePath}: binary file changed by both {src.ModName} and the WARNO update; keeping {src.ModName}'s");
                kept++;
                result.Add(delta);
                continue;
            }

            var oldText = Decode(oldBytes);
            var modText = File.ReadAllText(delta.FullPath);
            var newText = Decode(newBytes);
            string merged;
            if (delta.RelativePath.EndsWith(".ndf", StringComparison.OrdinalIgnoreCase))
            {
                var m = NdfThreeWayMerger.Merge(oldText, src.ModName, modText, "WARNO update", newText);
                merged = m.MergedText;
                conflicts += m.Conflicts.Count;
                foreach (var c in m.Conflicts.Take(10))
                    log($"    {delta.RelativePath}: {c.ObjectName} {c.PropertyName} changed by both; kept {src.ModName}'s");
            }
            else if (SequenceMerge.MergeLines(oldText, modText, newText) is { } lines)
            {
                merged = lines.Text;
                conflicts += lines.Conflicts;
            }
            else
            {
                log($"    {delta.RelativePath}: too different from the current game to rebase; keeping {src.ModName}'s file");
                kept++;
                result.Add(delta);
                continue;
            }

            var outPath = Path.Combine(workDir, delta.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
            File.WriteAllText(outPath, merged);
            result.Add(delta with { FullPath = outPath });
            rebased++;
        }
        log($"  {src.ModName}: rebased {rebased} file(s) onto the current game" +
            (conflicts > 0 ? $"; {conflicts} value(s) changed by both kept as the mod has them" : "") +
            (kept > 0 ? $"; {kept} file(s) kept as-is" : "") + ".");
        return result;
    }

    private static bool IsText(byte[] bytes) => Array.IndexOf(bytes, (byte)0) < 0;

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

        // The output mod is WARNO Studio's own: its edits are re-applied from the project after the update,
        // so updating the SDK baseline is always safe, whatever the source-migration setting says.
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
            // UpdateMod.py takes no arguments (it refuses any with "no parameters required"): the mod is the working folder.
            await RunSdkScriptAsync(pythonExe, paths, "UpdateMod.py", [], modSourceDir, log, ct);
            if (!SourceDeltaAnalyzer.Sha256File(modBase).Equals(currentHash, StringComparison.Ordinal))
                throw new InvalidOperationException("Eugen UpdateMod.py finished but the mod's base.zip still doesn't match the game's, so GenerateMod would refuse it as outdated.");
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
        // Names the engine provides ($/M3D/..., $/Camera/..., $/GUIOption/...) are defined in no NDF file.
        // Vanilla's own files reference them, so any name vanilla references is known to resolve in the game.
        var baseZip=Path.Combine(modSourceDir,"base.zip");
        if(File.Exists(baseZip))
        {
            using var zip=System.IO.Compression.ZipFile.OpenRead(baseZip);
            foreach(var entry in zip.Entries.Where(e=>e.FullName.EndsWith(".ndf",StringComparison.OrdinalIgnoreCase)))
            {
                ct.ThrowIfCancellationRequested();
                using var reader=new StreamReader(entry.Open());
                var text=reader.ReadToEnd();
                foreach(var name in CrossFileIntegrityChecker.DefinedNames(text)) defined.Add(name);
                foreach(var reference in CrossFileIntegrityChecker.References(text)) defined.Add(reference.Name);
            }
        }
        return CrossFileIntegrityChecker.CheckReferences(changed,defined);
    }

    private static string DecodeText(byte[] bytes) =>
        new StreamReader(new MemoryStream(bytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true).ReadToEnd();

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
            foreach(var path in File.ReadAllLines(added).Where(l=>l.Length>0))
            {
                BuildFiles.DeleteAdded(modSourceDir,path);
                BuildFiles.DeleteAdded(originalsDir,path);
            }
            File.Delete(added);
        }
    }

    private static int ApplyAllDataChangesToMod(
        string modSourceDir,
        IReadOnlyList<ProjectTag> tags,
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

        // Tags first, so additions and rules that filter on a tag see the units carrying it.
        foreach (var group in tags.GroupBy(t => WarnoRulePresets.Canonical(t.RelativeNdfPath), StringComparer.OrdinalIgnoreCase))
        {
            var target = ResolveOrMaterialize(group.Key);
            if (!File.Exists(target)) throw new FileNotFoundException($"Mod does not contain '{group.Key}' for tags {string.Join(", ", group.Select(t => t.Name))}.");
            EnsureBackup(group.Key, target);
            var result = NdfPatcher.ApplyTags(File.ReadAllText(target), group.ToList(), group.Key);
            if (result.Edits.Count > 0) File.WriteAllText(target, result.PatchedText);
            totalEdits += result.Edits.Count;
            log($"  Tags {string.Join(", ", group.Select(t => t.Name))}: added to {result.Edits.Select(e => e.ObjectName).Distinct().Count()} object(s) in {Path.GetFileName(target)}");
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

    /// <summary>
    /// Eugen's GenerateMod, step by step, for a project that includes compiled mods with cooked art.
    /// 1. Eugen's own up-to-date check, unchanged-file cleanup and NDF compile (WARNO -generatemod), from GenerateMod.py.
    /// 2. AssetCooker, excluding the art those mods already shipped cooked (their ResourceFile/Catalog.cat lists it),
    ///    so it cooks everything that has sources here: editable mods' art and localisation, the new mod's own pack.
    /// 3. Each art mod's cooked files are copied into Gen. Files Eugen cooked in step 2 are never replaced;
    ///    between art mods, the higher-priority mod's file wins.
    /// 4. Eugen's CopyModGenData.py publishes the result to Saved Games.
    /// Catalog.cat, DataPackerConfig.ndf and every NDF database therefore come from Eugen's tools, never from a mod.
    /// </summary>
    private async Task GenerateWithCarriedArtAsync(
        string pythonExe,
        WarnoPaths paths,
        string modSourceDir,
        string modFolderName,
        IReadOnlyList<SourceModEntry> artSources,
        Action<string> log,
        CancellationToken ct)
    {
        var scripts = Path.Combine(paths.ModsRoot, "Utils", "Scripts");
        log($"{string.Join(", ", artSources.Select(s => $"'{s.ModName}'"))} ship{(artSources.Count == 1 ? "s" : "")} cooked art without its sources; "+
            "AssetCooker will skip that art and the cooked files are carried over.");

        log("Running Eugen's NDF generation (GenerateMod.py: up-to-date check, unchanged-file cleanup, WARNO -generatemod)...");
        var script = string.Join(Environment.NewLine,
            "import sys",
            "sys.path.insert(0, sys.argv[1])",
            "import utils, GenerateMod as G",
            "if not utils.IsModUpToDate(sys.argv[3]): sys.exit('Error: Mod outdated. Update required.')",
            "G.PromptRemoveUnchangedFiles()",
            "G.GenerateMod(sys.argv[2], sys.argv[3])");
        var scriptFile = Path.Combine(Path.GetTempPath(), $"warnostudio-generate-{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(scriptFile, script, ct);
        try
        {
            await RunToolAsync(pythonExe, [scriptFile, scripts, "WARNO", modFolderName], modSourceDir, log, ct, "NDF generation", answerYes: true);
        }
        finally { File.Delete(scriptFile); }
        Progress(0.75);

        await CookAndCarryArtAsync(paths, modSourceDir, artSources, log, ct);

        log("Running Eugen CopyModGenData.py...");
        await RunSdkScriptAsync(pythonExe, paths, "CopyModGenData.py", ["WARNO", modFolderName], modSourceDir, log, ct);
        log("Mod Generation Success!");
    }

    /// <summary>Steps 2 and 3 of <see cref="GenerateWithCarriedArtAsync"/>: cook what has sources, then carry the cooked art.</summary>
    internal async Task CookAndCarryArtAsync(
        WarnoPaths paths,
        string modSourceDir,
        IReadOnlyList<SourceModEntry> artSources,
        Action<string> log,
        CancellationToken ct)
    {
        var excludeDir = Path.Combine(modSourceDir, "warnostudio-exclude");
        if (Directory.Exists(excludeDir)) Directory.Delete(excludeDir, recursive: true);
        Directory.CreateDirectory(excludeDir);
        var catalogs = new List<byte[]>();
        foreach (var src in artSources)
        {
            var catalog = Path.Combine(src.LocalPath!, "Gen", "ResourceFile", "Catalog.cat");
            if (!File.Exists(catalog))
                throw new InvalidDataException($"'{src.ModName}' ships cooked art but no Gen/ResourceFile/Catalog.cat, so AssetCooker can't be told to skip its art.");
            catalogs.Add(File.ReadAllBytes(catalog));
        }
        // One catalog of everything to skip: the game's own assets plus the mods' cooked art. Passing the mods' catalogs
        // as extra -e arguments is not the same: AssetCooker then skips only what the last one lists, and a mod made for
        // an older WARNO doesn't list the assets Eugen added since, so AssetCooker tried to cook those and failed.
        var coreCatalog = Path.Combine(paths.WarnoRoot, "Tools", "CoreCatalog.cat");
        File.WriteAllBytes(Path.Combine(excludeDir, "skip.cat"), NdfCatalogMerge.Union(File.ReadAllBytes(coreCatalog), catalogs));
        // Paths need an Eugen mount point; ZZ: is the Gen folder.
        var cookerArgs = new List<string> { "-e", "ZZ:/../warnostudio-exclude/skip.cat" };
        cookerArgs.AddRange(["-g", "./Gen/", "--common-data", "./CommonData/", "--game-data", "./GameData/"]);
        log("Running Eugen AssetCooker for everything that has sources...");
        var cooker = Path.Combine(paths.WarnoRoot, "Tools", "AssetCooker.exe");
        try
        {
            await RunToolAsync(cooker, cookerArgs, modSourceDir, log, ct, "AssetCooker");
        }
        finally { Directory.Delete(excludeDir, recursive: true); }
        Progress(0.80);

        var gen = Path.Combine(modSourceDir, "Gen");
        var skipTop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "NDF", "Intermediate", "ResourceFile", "DataPackerConfig.ndf", "GenerationReport.txt", "DeclaredFiles.txt", "UsedFiles.txt" };
        var plan = new List<(string From, string To)>();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var src in artSources)   // highest priority first: the first claim on a path wins
        {
            var from = Path.Combine(src.LocalPath!, "Gen");
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(from, file);
                var top = rel.Split(Path.DirectorySeparatorChar)[0];
                if (skipTop.Contains(top)) continue;
                if (rel.StartsWith(Path.Combine("Localisation", "Intermediate") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                var to = Path.Combine(gen, rel);
                if (File.Exists(to) || !claimed.Add(rel)) continue;   // cooked by Eugen this build, or a higher-priority mod's
                plan.Add((file, to));
            }
        }
        var total = Math.Max(1L, plan.Sum(p => new FileInfo(p.From).Length));
        long done = 0;
        log($"Carrying {plan.Count} cooked art file(s) ({total / (1024 * 1024)} MB)...");
        foreach (var (from, to) in plan)
        {
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to);
            done += new FileInfo(to).Length;
            Progress(0.80 + 0.10 * done / total);
        }
        foreach (var list in new[] { "DeclaredFiles.txt", "UsedFiles.txt" })
        {
            var target = Path.Combine(gen, list);
            var lines = File.Exists(target) ? File.ReadAllLines(target).Where(l => l.Length > 0).ToList() : [];
            var seen = new HashSet<string>(lines, StringComparer.OrdinalIgnoreCase);
            foreach (var src in artSources)
            {
                var from = Path.Combine(src.LocalPath!, "Gen", list);
                if (!File.Exists(from)) continue;
                foreach (var line in File.ReadAllLines(from).Where(l => l.Length > 0))
                    if (seen.Add(line)) lines.Add(line);
            }
            await File.WriteAllLinesAsync(target, lines, ct);
        }
        Progress(0.90);
    }

    private static async Task RunToolAsync(
        string exe, IReadOnlyList<string> args, string workingDir, Action<string> log, CancellationToken ct, string name, bool answerYes = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = workingDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {name}.");
        try
        {
            if (answerYes) await proc.StandardInput.WriteLineAsync("y");
            proc.StandardInput.Close();
        }
        catch { }
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        try { await proc.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
            throw;
        }
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"{name} failed with exit code {proc.ExitCode}.");
    }

    internal static async Task RunSdkScriptAsync(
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
