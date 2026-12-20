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
        var hasData=activeRules.Count+activeOverrides.Count+activeAdditives.Count>0;
        // Compiled Workshop mods ship the NDF source of what they changed. Whenever every source has that text,
        // the build works on text: diff each mod against vanilla line by line, merge, then run GenerateMod.
        // Only a project of compiled mods with no source text (and no edits) is merged as compiled files.
        var compiledSources=activeSources.Where(s=>s.Kind!=SourceModKind.EditableLocal).ToList();
        var textless=compiledSources.Where(s=>s.LocalPath is null || !SourceDeltaAnalyzer.HasSourceText(s.LocalPath)).ToList();
        var anyEditable=activeSources.Any(s=>s.Kind==SourceModKind.EditableLocal);
        var compiled=compiledSources.Count>0 && textless.Count==compiledSources.Count && !anyEditable && !hasData;
        if(compiledSources.Count>0 && !compiled && textless.Count>0)
            throw new InvalidOperationException($"{string.Join(", ",textless.Select(s=>$"'{s.ModName}'"))} ship only compiled files and no NDF source, so they can't be diffed line by line against vanilla. "+
                "Remove them from this project, or build them on their own (compiled mods without source can only be merged with each other, with no editable mods or NDF edits).");
        if(!compiled && compiledSources.Count>0)
        {
            var installed=MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
            foreach(var s in compiledSources)
                if(installed!=null && CurrentModGenVersion(paths,s) is int rev && rev!=installed)
                    throw new InvalidOperationException($"'{s.ModName}' was built for WARNO revision {rev} (installed: {installed}). Its source can only be diffed against the current game's files once the mod's author updates it.");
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
            ApplyEditableSourceMods(modSourceDir, activeSources, log, ct);
        }

        if (activeAdditives.Count > 0 || activeRules.Count > 0 || activeOverrides.Count > 0)
        {
            var totalEdits = ApplyAllDataChangesToMod(modSourceDir, activeAdditives, activeRules, activeOverrides, project.Data.ManualLists, log);
            log($"Applied {totalEdits} additive/rule/override edit(s).");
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
        log("Running Eugen GenerateMod.py (this may take a few minutes)...");
        await RunSdkScriptAsync(pythonExe, paths, "GenerateMod.py", ["WARNO", modFolderName], modSourceDir, log, ct);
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
            deltas = RebaseEditableDeltas(src, deltas, currentBaseZip, Path.Combine(rebaseDir, Guid.NewGuid().ToString("N")), log, ct);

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
            await RunSdkScriptAsync(pythonExe, paths, "UpdateMod.py", [modFolderName], modSourceDir, log, ct);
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
