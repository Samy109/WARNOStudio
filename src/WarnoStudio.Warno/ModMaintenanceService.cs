using WarnoStudio.Core.Models;

namespace WarnoStudio.Warno;

public sealed record ModpackHealthStatus(
    ModProject Project,
    string BuiltModName,
    bool IsBuilt,
    bool IsOutdated,
    IReadOnlyList<string> Reasons);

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
        var savedDir = Path.Combine(paths.SavedModsRoot, modName);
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

    public void DeleteBuiltMod(WarnoPaths paths, ModProject project, Action<string>? log = null)
    {
        var modName = ModBuilderService.SanitizeModName(project.Name);
        var savedDir = Path.Combine(paths.SavedModsRoot, modName);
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
