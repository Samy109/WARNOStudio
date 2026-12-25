using System.Text.Json;
using WarnoStudio.Core.Models;

namespace WarnoStudio.Warno;

public sealed record LegacyCombinedModRecord(
    string ModName,
    string StateFilePath,
    IReadOnlyList<SourceModEntry> ResolvedSources);

/// <summary>
/// Discovers and imports legacy combined mods created by WARNOUltiMod or WARNO UltiAI MODerator
/// into native WARNO Studio ModProjects, matching source mods by Workshop ID or name.
/// </summary>
public sealed class LegacyCombinedModImporter
{
    private static readonly string[] KnownStateFiles =
    [
        "combined-mod-state.json",
        "warno-moderator-state.json",
        ".warno-moderator-state.json",
        "combine-state.json"
    ];

    public IReadOnlyList<LegacyCombinedModRecord> Discover(
        WarnoPaths paths,
        IReadOnlyList<InstalledMod> installedMods)
    {
        var results = new List<LegacyCombinedModRecord>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in new[] { paths.SavedModsRoot, GeneratedMods.SetAsideRoot(paths), paths.ModsRoot })
        {
            if (!Directory.Exists(root)) continue;

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var modName = Path.GetFileName(dir);
                if (seenNames.Contains(modName)) continue;

                var stateFile = KnownStateFiles
                    .Select(f => Path.Combine(dir, f))
                    .FirstOrDefault(File.Exists);

                if (stateFile is null) continue;

                var sources = TryParseLegacySources(stateFile, installedMods);
                if (sources.Count == 0) continue;

                seenNames.Add(modName);
                results.Add(new LegacyCombinedModRecord(modName, stateFile, sources));
            }
        }

        return results;
    }

    public ModProject ToModProject(LegacyCombinedModRecord record)
    {
        var project = new ModProject
        {
            Name = record.ModName,
            Description = $"Imported from legacy combined mod ({record.ResolvedSources.Count} source mod(s))."
        };

        foreach (var src in record.ResolvedSources)
        {
            project.Sources.Entries.Add(src);
        }

        return project;
    }

    private static List<SourceModEntry> TryParseLegacySources(
        string stateFilePath,
        IReadOnlyList<InstalledMod> installedMods)
    {
        var resolved = new List<SourceModEntry>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(stateFilePath));
            if (!doc.RootElement.TryGetProperty("sources", out var sourcesEl) ||
                sourcesEl.ValueKind != JsonValueKind.Array)
            {
                return resolved;
            }

            foreach (var item in sourcesEl.EnumerateArray())
            {
                var name = item.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                var workshopId = item.TryGetProperty("workshopId", out var w) ? w.ToString() : null;
                var rootPath = item.TryGetProperty("rootPath", out var r) ? r.GetString() : null;

                // Resolve against currently installed mods (by Workshop ID first, then by name for re-published mods!)
                var match = (!string.IsNullOrWhiteSpace(workshopId)
                        ? installedMods.FirstOrDefault(m => string.Equals(m.WorkshopId, workshopId, StringComparison.OrdinalIgnoreCase))
                        : null)
                    ?? (!string.IsNullOrWhiteSpace(name)
                        ? installedMods.FirstOrDefault(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                        : null);

                if (match is not null)
                {
                    resolved.Add(new SourceModEntry
                    {
                        ModName = match.Name,
                        Kind = match.Kind,
                        WorkshopId = match.WorkshopId,
                        LocalPath = match.RootPath,
                        ModGenVersion = match.ModGenVersion,
                        Enabled = true
                    });
                }
                else if (!string.IsNullOrWhiteSpace(name))
                {
                    resolved.Add(new SourceModEntry
                    {
                        ModName = name,
                        Kind = string.IsNullOrWhiteSpace(workshopId) ? SourceModKind.EditableLocal : SourceModKind.WorkshopCompiled,
                        WorkshopId = workshopId,
                        LocalPath = rootPath,
                        Enabled = true
                    });
                }
            }
        }
        catch
        {
            resolved.Clear();
        }

        return resolved;
    }
}
