using WarnoStudio.Core.Models;

namespace WarnoStudio.Warno;

/// <summary>
/// Scans installed editable SDK mods under WARNO\Mods and compiled Steam Workshop subscriptions.
/// </summary>
public sealed class ModScanner
{
    private static readonly HashSet<string> ReservedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "ModData",
        "Utils",
        "ExampleAssets"
    };

    public IReadOnlyList<InstalledMod> Scan(WarnoPaths paths, CancellationToken cancellationToken = default)
    {
        var results = new List<InstalledMod>();

        ScanEditable(paths, results, cancellationToken);
        ScanWorkshop(paths, results, cancellationToken);

        results.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return results;
    }

    private static void ScanEditable(WarnoPaths paths, List<InstalledMod> results, CancellationToken ct)
    {
        if (!Directory.Exists(paths.ModsRoot))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(paths.ModsRoot))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(dir);
            var lower = name.ToLowerInvariant();
            if (ReservedFolders.Contains(name) ||
                lower.Contains(".warno-moderator-backup-") ||
                lower.Contains(".warno-moderator-incomplete-") ||
                lower.Contains(".warnostudio-incomplete-") ||
                !File.Exists(Path.Combine(dir, "base.zip")) ||
                !Directory.Exists(Path.Combine(dir, "GameData")) ||
                !Directory.Exists(Path.Combine(dir, "CommonData")))
            {
                continue;
            }

            var config = LoadBestConfig(paths, name, dir);
            results.Add(CreateDescriptor(name, dir, SourceModKind.EditableLocal, null, config));
        }
    }

    private static void ScanWorkshop(WarnoPaths paths, List<InstalledMod> results, CancellationToken ct)
    {
        if (!Directory.Exists(paths.WorkshopRoot))
        {
            return;
        }

        foreach (var dir in Directory.EnumerateDirectories(paths.WorkshopRoot))
        {
            ct.ThrowIfCancellationRequested();
            var configPath = Path.Combine(dir, "Config.ini");
            if (!File.Exists(configPath))
            {
                continue;
            }

            try
            {
                var config = IniDocument.Load(configPath);
                var workshopId = Path.GetFileName(dir);
                var name = config.Get("Properties", "Name") ?? workshopId;
                results.Add(CreateDescriptor(name, dir, SourceModKind.WorkshopCompiled, workshopId, config));
            }
            catch
            {
                // Ignore Workshop items mid-update by Steam.
            }
        }
    }

    private static IniDocument? LoadBestConfig(WarnoPaths paths, string name, string modRoot)
    {
        foreach (var candidate in new[]
                 {
                     Path.Combine(GeneratedMods.Find(paths, name), "Config.ini"),
                     Path.Combine(modRoot, "Config.ini")
                 })
        {
            if (File.Exists(candidate))
            {
                try
                {
                    return IniDocument.Load(candidate);
                }
                catch
                {
                    // Fall through to next candidate.
                }
            }
        }

        return null;
    }

    private static InstalledMod CreateDescriptor(
        string name,
        string root,
        SourceModKind kind,
        string? workshopId,
        IniDocument? config)
    {
        var tags = (config?.Get("Properties", "TagList") ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var modGen = config?.GetInt("Properties", "ModGenVersion", -1) ?? -1;
        var deckFormat = config?.GetInt("Properties", "DeckFormatVersion", 0) ?? 0;

        return new InstalledMod(
            name,
            root,
            kind,
            workshopId,
            modGen >= 0 ? modGen : ReadGenVersion(root),
            deckFormat,
            tags);
    }

    private static int? ReadGenVersion(string modRoot)
    {
        var versionPath = Path.Combine(modRoot, "Gen", "Version.ndf");
        if (!File.Exists(versionPath))
        {
            return null;
        }

        try
        {
            var digits = new string(File.ReadAllText(versionPath).Where(char.IsDigit).ToArray());
            return digits.Length is > 0 and <= 9 && int.TryParse(digits, out var val) ? val : null;
        }
        catch
        {
            return null;
        }
    }
}
