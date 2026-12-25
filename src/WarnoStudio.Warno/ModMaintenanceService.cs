using WarnoStudio.Core.Models;

namespace WarnoStudio.Warno;

public sealed record ModpackHealthStatus(
    ModProject Project,
    string BuiltModName,
    bool IsBuilt,
    bool IsOutdated,
    IReadOnlyList<string> Reasons);

public sealed record SdkModStatus(string Name, string Folder);

/// <summary>
/// Checks built WARNO Studio projects for game/Workshop updates, cleanly deletes built mods
/// (from WARNO\Mods, Saved Games\...\mod, and ActivatedMods), and supports conflict-free
/// post-patch profile re-application.
/// </summary>
public sealed class ModMaintenanceService
{
    private readonly ActivatedModsService _activator = new();

    public IReadOnlyList<ModpackHealthStatus> CheckAll(WarnoPaths paths, IEnumerable<ModProject> projects)
    {
        var installedRev = MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
        var currentBaseZip = VanillaArchive.GetBaseZipPath(paths);
        var currentBaseHash = File.Exists(currentBaseZip) ? SourceDeltaAnalyzer.Sha256File(currentBaseZip) : null;

        var results = new List<ModpackHealthStatus>();
        foreach (var project in projects)
        {
            results.Add(CheckOne(paths, project, installedRev, currentBaseHash));
        }
        return results;
    }

    internal static string InputHash(ModProject project) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new {project.Name, project.Sources, project.Data, project.AiLogic, project.Scenarios})));

    public ModpackHealthStatus CheckOne(
        WarnoPaths paths,
        ModProject project,
        int? installedRev = null,
        string? currentBaseHash = null)
    {
        installedRev ??= MergePlannerService.DetectInstalledRevision(paths.WarnoRoot);
        var currentBaseZip = VanillaArchive.GetBaseZipPath(paths);
        currentBaseHash ??= File.Exists(currentBaseZip) ? SourceDeltaAnalyzer.Sha256File(currentBaseZip) : null;

        var modName = ModBuilderService.SanitizeModName(project.Name);
        var savedDir = GeneratedMods.Find(paths, modName);
        var savedConfigPath = Path.Combine(savedDir, "Config.ini");
        var sourceDir = Path.Combine(paths.ModsRoot, modName);
        var sourceBaseZip = Path.Combine(sourceDir, "base.zip");

        var isBuilt = File.Exists(savedConfigPath);
        if (!isBuilt)
        {
            return new ModpackHealthStatus(project, modName, false, false, ["Not built yet."]);
        }

        var reasons = new List<string>();
        var hashFile=Path.Combine(savedDir,"warnostudio-input.sha256");
        if(File.Exists(hashFile) && File.ReadAllText(hashFile)!=InputHash(project))
            reasons.Add("Project settings changed since build.");
        var builtWriteUtc = File.GetLastWriteTimeUtc(savedConfigPath);

        // 1. Check built ModGenVersion vs installed WARNO revision
        try
        {
            var ini = IniDocument.Load(savedConfigPath);
            var builtRev = ini.GetInt("Properties", "ModGenVersion", -1);
            if (installedRev is not null && builtRev > 0 && builtRev != installedRev)
            {
                reasons.Add($"WARNO updated (built for rev {builtRev}, installed rev {installedRev}).");
            }
        }
        catch
        {
            reasons.Add("Built Config.ini could not be read.");
        }

        // 2. Check editable mod base.zip SHA-256 vs current WARNO ModData\base.zip
        if (currentBaseHash is not null && File.Exists(sourceBaseZip))
        {
            var modBaseHash = SourceDeltaAnalyzer.Sha256File(sourceBaseZip);
            if (!modBaseHash.Equals(currentBaseHash, StringComparison.Ordinal))
            {
                reasons.Add("WARNO ModData\\base.zip changed since this mod was generated (clean UpdateMod + profile re-apply needed).");
            }
        }

        // 3. Check if any enabled source Workshop/local mod was updated more recently than the built output
        foreach (var src in project.Sources.Entries.Where(e => e.Enabled))
        {
            if (string.IsNullOrWhiteSpace(src.LocalPath) || !Directory.Exists(src.LocalPath))
            {
                reasons.Add($"Source mod '{src.ModName}' is missing on disk.");
                continue;
            }

            var srcConfig = Path.Combine(src.LocalPath, "Config.ini");
            var srcTime = File.Exists(srcConfig)
                ? File.GetLastWriteTimeUtc(srcConfig)
                : Directory.GetLastWriteTimeUtc(src.LocalPath);

            if (srcTime > builtWriteUtc.AddSeconds(2) ||
                Directory.EnumerateFiles(src.LocalPath, "*", SearchOption.AllDirectories)
                    .Any(f => File.GetLastWriteTimeUtc(f) > builtWriteUtc.AddSeconds(2)))
            {
                reasons.Add($"Source mod '{src.ModName}' was updated after this build.");
            }
        }

        return new ModpackHealthStatus(project, modName, true, reasons.Count > 0, reasons);
    }

    private static readonly string[] SdkSystemFolders = ["ModData", "Utils", "ExampleAssets"];

    /// <summary>
    /// Your own SDK mods in WARNO\Mods whose base.zip is from an older WARNO. Eugen's GenerateMod refuses these with
    /// "Mod outdated. Update required." Mods WARNO Studio builds are left out: they are rebuilt from their project.
    /// </summary>
    public IReadOnlyList<SdkModStatus> FindOutdatedSdkMods(WarnoPaths paths)
    {
        var currentZip = VanillaArchive.GetBaseZipPath(paths);
        if (!File.Exists(currentZip) || !Directory.Exists(paths.ModsRoot)) return [];
        var currentHash = SourceDeltaAnalyzer.Sha256File(currentZip);

        var result = new List<SdkModStatus>();
        foreach (var dir in Directory.EnumerateDirectories(paths.ModsRoot))
        {
            var name = Path.GetFileName(dir);
            if (SdkSystemFolders.Contains(name, StringComparer.OrdinalIgnoreCase) ||
                name.Contains(".warnostudio-", StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(dir, BuildFiles.Marker)))
                continue;
            var modZip = Path.Combine(dir, "base.zip");
            if (!File.Exists(modZip) ||
                !(Directory.Exists(Path.Combine(dir, "GameData")) || Directory.Exists(Path.Combine(dir, "CommonData"))))
                continue;
            if (!SourceDeltaAnalyzer.Sha256File(modZip).Equals(currentHash, StringComparison.Ordinal))
                result.Add(new SdkModStatus(name, dir));
        }
        return result;
    }

    /// <summary>
    /// Brings an SDK mod made on an older WARNO up to the installed one, like Eugen's UpdateMod but without leaving
    /// conflict markers: the mod's own changes are re-applied to the current game files (where the mod and the patch
    /// changed the same value, the mod's value is kept). The mod's files are backed up first.
    /// </summary>
    public async Task<string> UpdateSdkModAsync(WarnoPaths paths, SdkModStatus mod, Action<string> log, CancellationToken ct = default)
    {
        var currentZip = VanillaArchive.GetBaseZipPath(paths);
        var folder = mod.Folder;
        var backup = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WARNO Studio", "Backups",
            $"{mod.Name}-{DateTime.Now:yyyyMMdd-HHmmss}");
        log($"Backing up {mod.Name} to {backup}...");
        CopyModFiles(folder, backup, ct);

        var src = new SourceModEntry { ModName = mod.Name, Kind = SourceModKind.EditableLocal, LocalPath = folder };
        var deltas = new SourceDeltaAnalyzer().Analyze(folder, ct);
        var work = Path.Combine(Path.GetTempPath(), "WarnoStudio-update-" + Guid.NewGuid().ToString("N"));
        try
        {
            var rebased = ModBuilderService.RebaseEditableDeltas(src, deltas, currentZip, work, log, ct);
            var workPrefix = Path.GetFullPath(work) + Path.DirectorySeparatorChar;
            foreach (var d in rebased.Where(d => d.FullPath is not null &&
                         Path.GetFullPath(d.FullPath).StartsWith(workPrefix, StringComparison.OrdinalIgnoreCase)))
                File.Copy(d.FullPath!, ModFile(folder, d.RelativePath), overwrite: true);

            // Files the patch removed from the game: the mod's edited copy would point at things that no longer exist.
            using (var zip = System.IO.Compression.ZipFile.OpenRead(currentZip))
            {
                var current = zip.Entries.Select(e => e.FullName.Replace('\\', '/').TrimStart('/'))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var d in deltas.Where(d => d.Kind == DeltaKind.Modified && !current.Contains(d.RelativePath)))
                {
                    File.Delete(ModFile(folder, d.RelativePath));
                    log($"  {d.RelativePath} no longer exists in WARNO; removed (your edited copy is in the backup).");
                }
            }
        }
        finally
        {
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
        }

        // The rest of what Eugen's UpdateMod does: fresh scripts, new base, stale generated output cleared.
        foreach (var bat in Directory.EnumerateFiles(Path.GetDirectoryName(currentZip)!, "*.bat"))
            File.Copy(bat, Path.Combine(folder, Path.GetFileName(bat)), overwrite: true);
        foreach (var stale in new[] { "Gen", "base" })
        {
            var dir = Path.Combine(folder, stale);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        var tmp = Path.Combine(folder, "base.zip.tmp");
        File.Copy(currentZip, tmp, overwrite: true);
        File.Move(tmp, Path.Combine(folder, "base.zip"), overwrite: true);

        var python = new PythonLocator().Find(paths.ModsRoot, log);
        await ModBuilderService.RunSdkScriptAsync(python, paths, "CreateAssetDefinitionFiles.py", [mod.Name], folder, log, ct);
        log($"{mod.Name} is up to date with WARNO.");
        return backup;
    }

    private static string ModFile(string folder, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(folder, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Path outside the mod: {relative}");
        return full;
    }

    private static void CopyModFiles(string source, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            if (name.Equals("base", StringComparison.OrdinalIgnoreCase) || name.Equals("Gen", StringComparison.OrdinalIgnoreCase)) continue;
            if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) continue;
            CopyModFiles(dir, Path.Combine(target, name), ct);
        }
    }

    /// <summary>
    /// Makes an already built project the active mod without rebuilding it, bringing it back if it was set aside.
    /// </summary>
    public void ActivateBuiltMod(WarnoPaths paths, ModProject project, Action<string>? log = null)
    {
        var modName = ModBuilderService.SanitizeModName(project.Name);
        if (!BuildFiles.Owned(GeneratedMods.Find(paths, modName), project))
            throw new InvalidOperationException($"'{project.Name}' has not been built yet. Open it and build it first.");
        GeneratedMods.Restore(paths, modName);
        _activator.ActivateMod(paths, modName, log, project.Sources.Entries.Where(e => e.Enabled)
            .SelectMany(e => new[] { e.ModName, e.WorkshopId ?? string.Empty }).Where(s => s.Length > 0));
    }

    /// <summary>Active mods that share their Workshop ID with another mod in the game's folder, with those other mods.</summary>
    public IReadOnlyList<(string Active, IReadOnlyList<string> Others)> FindIdClashes(WarnoPaths paths) =>
        _activator.ReadActivated(paths).Select(a => (a, GeneratedMods.FindSameId(paths, a))).Where(c => c.Item2.Count > 0).ToList();

    public void DeleteBuiltMod(WarnoPaths paths, ModProject project, Action<string>? log = null)
    {
        var modName = ModBuilderService.SanitizeModName(project.Name);
        var savedDir = GeneratedMods.Find(paths, modName);
        var sourceDir = Path.Combine(paths.ModsRoot, modName);
        var savedOwned = BuildFiles.Owned(savedDir, project);
        var sourceOwned = BuildFiles.Owned(sourceDir, project);
        if (!savedOwned && !sourceOwned)
        {
            log?.Invoke("Nothing removed. No matching project ownership markers.");
            return;
        }
        if (savedOwned) _activator.DeactivateMod(paths, modName, log);

        if (savedOwned)
        {
            Directory.Delete(savedDir, recursive: true);
            log?.Invoke($"Removed built mod from {savedDir}");
        }

        // Only delete the WARNO\Mods folder if WARNO Studio created it.
        if (sourceOwned)
        {
            Directory.Delete(sourceDir, recursive: true);
            log?.Invoke($"Removed SDK source folder {sourceDir}");
        }
    }
}
