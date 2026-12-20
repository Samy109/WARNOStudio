using WarnoStudio.Core.Models;

namespace WarnoStudio.Warno;

public enum MergeDecisionKind
{
    SingleSource,
    Identical,
    ThreeWayNdfMerge,
    PriorityConflict
}

public sealed record FileMergeDecision(
    string RelativePath,
    MergeDecisionKind Kind,
    string WinningMod,
    IReadOnlyList<string> ParticipatingMods,
    string Detail);

public sealed record MergePlanReport(
    int SourceModCount,
    int TotalFiles,
    int ConflictCount,
    int ThreeWayMergeCount,
    bool HasCompiledWorkshopMods,
    IReadOnlyList<string> Notes,
    IReadOnlyList<FileMergeDecision> Decisions);

/// <summary>
/// Analyzes a project's Base &amp; Sources stack in priority order and produces a full file-by-file
/// merge plan with conflict detection and revision checks.
/// </summary>
public sealed class MergePlannerService
{
    internal static readonly string[] RuntimeFolders =
        ["Gen", "GameData", "CommonData", "DatasMap", "DecorsSets", "Maps", "Scenarios"];

    private readonly SourceDeltaAnalyzer _deltaAnalyzer = new();

    public MergePlanReport Analyze(WarnoPaths paths, ModProject project, CancellationToken ct = default)
    {
        var activeSources = project.Sources.Entries.Where(e => e.Enabled).ToList();
        if (activeSources.Count == 0)
        {
            return new MergePlanReport(
                0, 0, 0, 0, false,
                ["No source mods selected — project will build cleanly from Vanilla WARNO."],
                []);
        }

        var notes = new List<string>();
        var installedRevision = DetectInstalledRevision(paths.WarnoRoot);
        var hasWorkshop = activeSources.Any(s => s.Kind == SourceModKind.WorkshopCompiled);

        // Map relativePath -> list of (ModName, FullPath, Kind) in priority order
        var fileMap = new Dictionary<string, List<(string ModName, string FullPath, SourceModKind Kind)>>(
            StringComparer.OrdinalIgnoreCase);

        // Compiled mods ship whole copies of the game's text files; like the build, only what differs from the current
        // game counts, and an outdated mod's files are first reduced to its own changes.
        var gameBaseZip = Path.Combine(paths.WarnoRoot, "Mods", "ModData", "base.zip");
        var rebaseDir = Path.Combine(Path.GetTempPath(), "WarnoStudio-plan-" + Guid.NewGuid().ToString("N"));
        var textChanges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // compiled mods' changed text files
        using var gameZip = File.Exists(gameBaseZip) ? System.IO.Compression.ZipFile.OpenRead(gameBaseZip) : null;
        var gameEntries = new Dictionary<string, System.IO.Compression.ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        if (gameZip is not null)
            foreach (var e in gameZip.Entries)
                if (!string.IsNullOrEmpty(e.Name)) gameEntries.TryAdd(e.FullName.Replace('\\', '/').TrimStart('/'), e);
        byte[] GameBytes(string relPath, string _)
        {
            if (!gameEntries.TryGetValue(relPath, out var entry)) return [];
            using var es = entry.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            return ms.ToArray();
        }
        var decisions = new List<FileMergeDecision>();
        var conflicts = 0;
        var threeWayMerges = 0;
        try
        {
        foreach (var src in activeSources)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(src.LocalPath) || !Directory.Exists(src.LocalPath))
            {
                notes.Add($"Warning: source mod '{src.ModName}' folder was not found on disk ({src.LocalPath}).");
                continue;
            }

            if (installedRevision is not null && src.ModGenVersion is not null && src.ModGenVersion != installedRevision)
            {
                notes.Add($"Note: '{src.ModName}' was made for WARNO {src.ModGenVersion} (installed: {installedRevision}); only its own changes are listed, carried onto the current game.");
            }

            var generated = Path.Combine(paths.SavedModsRoot, src.ModName);
            var useGenerated = src.Kind == SourceModKind.EditableLocal && Directory.Exists(generated) &&
                               activeSources.Any(s => s.Kind != SourceModKind.EditableLocal);
            if (useGenerated)
                notes.Add($"'{src.ModName}' is editable; its generated files are merged with the compiled mods.");
            if (src.Kind == SourceModKind.EditableLocal && !useGenerated && File.Exists(Path.Combine(src.LocalPath, "base.zip")))
            {
                var deltas = _deltaAnalyzer.Analyze(src.LocalPath, ct);
                foreach (var delta in deltas)
                {
                    AddCandidate(fileMap, delta.RelativePath, src.ModName, delta.FullPath??"", src.Kind);
                }
            }
            else
            {
                var payloadRoot = useGenerated ? generated : src.LocalPath;
                var textFromDeltas = src.Kind != SourceModKind.EditableLocal && gameZip is not null;
                if (textFromDeltas)
                {
                    var deltas = _deltaAnalyzer.Analyze(src.LocalPath, ct, gameBaseZip, reportDeletions: false);
                    try
                    {
                        deltas = ModBuilderService.RebaseOutdatedCompiledDeltas(src, deltas, paths, installedRevision, GameBytes,
                            Path.Combine(rebaseDir, Guid.NewGuid().ToString("N")),
                            line => { if (line.Contains("carried ") || line.Contains("already match")) notes.Add($"'{src.ModName}': {line.Trim()}"); });
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or FileNotFoundException)
                    {
                        notes.Add($"Warning: '{src.ModName}': {ex.Message}");
                    }
                    foreach (var delta in deltas)
                        if (delta.FullPath is not null)
                        {
                            AddCandidate(fileMap, delta.RelativePath, src.ModName, delta.FullPath, src.Kind);
                            textChanges.Add(delta.FullPath);
                        }
                }
                foreach (var folder in RuntimeFolders)
                {
                    if (textFromDeltas && folder is "GameData" or "CommonData") continue;
                    var dir = Path.Combine(payloadRoot, folder);
                    if (!Directory.Exists(dir)) continue;

                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        ct.ThrowIfCancellationRequested();
                        var rel = Path.GetRelativePath(payloadRoot, file).Replace('\\', '/');
                        AddCandidate(fileMap, rel, src.ModName, file, src.Kind);
                    }
                }
            }
        }


        foreach (var (relPath, candidates) in fileMap.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            var winner = candidates[0];
            var modNames = candidates.Select(c => c.ModName).ToList();

            if(candidates.Any(c=>c.FullPath==""))
            {
                bool conflict=candidates.Any(c=>c.FullPath!="");
                if(conflict) conflicts++;
                decisions.Add(new(relPath,conflict?MergeDecisionKind.PriorityConflict:MergeDecisionKind.SingleSource,
                    winner.ModName,modNames,winner.FullPath==""?"Delete file":"Keep file over lower-priority deletion"));
                continue;
            }
            if (candidates.Count == 1)
            {
                decisions.Add(new FileMergeDecision(
                    relPath,
                    MergeDecisionKind.SingleSource,
                    winner.ModName,
                    modNames,
                    $"From {winner.ModName}"));
                continue;
            }

            // Check if all copies are byte-identical
            var winnerHash = SourceDeltaAnalyzer.Sha256File(winner.FullPath);
            var allIdentical = candidates.Skip(1).All(c =>
                SourceDeltaAnalyzer.Sha256File(c.FullPath).Equals(winnerHash, StringComparison.Ordinal));

            if (allIdentical)
            {
                decisions.Add(new FileMergeDecision(
                    relPath,
                    MergeDecisionKind.Identical,
                    winner.ModName,
                    modNames,
                    $"Identical across {candidates.Count} mods"));
                continue;
            }

            // NDF source changes, editable or a compiled mod's, are 3-way property-merged by the build.
            if (relPath.EndsWith(".ndf", StringComparison.OrdinalIgnoreCase) &&
                candidates.All(c => c.Kind == SourceModKind.EditableLocal || textChanges.Contains(c.FullPath)))
            {
                threeWayMerges++;
                decisions.Add(new FileMergeDecision(
                    relPath,
                    MergeDecisionKind.ThreeWayNdfMerge,
                    winner.ModName,
                    modNames,
                    $"3-way NDF property merge ({winner.ModName} wins same-property conflicts)"));
                continue;
            }

            conflicts++;
            decisions.Add(new FileMergeDecision(
                relPath,
                MergeDecisionKind.PriorityConflict,
                winner.ModName,
                modNames,
                $"Priority conflict — {winner.ModName} overrides {string.Join(", ", modNames.Skip(1))}"));
        }

        }
        finally
        {
            if (Directory.Exists(rebaseDir)) Directory.Delete(rebaseDir, recursive: true);
        }

        return new MergePlanReport(
            activeSources.Count,
            decisions.Count,
            conflicts,
            threeWayMerges,
            hasWorkshop,
            notes,
            decisions);
    }

    public static int? DetectInstalledRevision(string warnoRoot)
    {
        var pcDir = Path.Combine(warnoRoot, "Data", "PC");
        if (!Directory.Exists(pcDir)) return null;

        int? latest = null;
        foreach (var dir in Directory.EnumerateDirectories(pcDir))
        {
            var name = Path.GetFileName(dir);
            if (int.TryParse(name, out var rev) && (latest is null || rev > latest))
            {
                latest = rev;
            }
        }
        return latest;
    }

    private static void AddCandidate(
        Dictionary<string, List<(string ModName, string FullPath, SourceModKind Kind)>> map,
        string relPath,
        string modName,
        string fullPath,
        SourceModKind kind)
    {
        if (!map.TryGetValue(relPath, out var list))
        {
            list = [];
            map[relPath] = list;
        }
        list.Add((modName, fullPath, kind));
    }
}
