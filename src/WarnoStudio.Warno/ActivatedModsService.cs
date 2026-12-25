using System.Text.RegularExpressions;

namespace WarnoStudio.Warno;

/// <summary>
/// Manages WARNO's ActivatedMods list in Saved Games\EugenSystems\WARNO\mod\Config.ini.
/// </summary>
public sealed partial class ActivatedModsService
{
    private const string DefaultComment =
        ";Set every mod you want activated for the next game startup separated by a '|'.";

    [GeneratedRegex(@"^(\s*ActivatedMods\s*=)([^;\r\n]*)(;[^\r\n]*)?", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex ActivatedModsLineRegex();

    public IReadOnlyList<string> ReadActivated(WarnoPaths paths)
    {
        var configPath = Path.Combine(paths.SavedModsRoot, "Config.ini");
        if (!File.Exists(configPath)) return [];

        var content = File.ReadAllText(configPath);
        var match = ActivatedModsLineRegex().Match(content);
        if (!match.Success) return [];

        return match.Groups[2].Value
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    public void ActivateMod(
        WarnoPaths paths,
        string modName,
        Action<string>? log = null,
        IEnumerable<string>? containedSourceIdsOrNames = null)
    {
        var ownConfigPath = Path.Combine(paths.SavedModsRoot, modName, "Config.ini");
        if (!File.Exists(ownConfigPath))
        {
            throw new FileNotFoundException($"Built mod manifest not found at {ownConfigPath}.");
        }

        var contained = new HashSet<string>(containedSourceIdsOrNames ?? [], StringComparer.OrdinalIgnoreCase);
        var ownFingerprints = IniDocument.Load(ownConfigPath).GetSection("Config");
        var sameId = new HashSet<string>(GeneratedMods.FindSameId(paths, modName), StringComparer.OrdinalIgnoreCase);
        var current = ReadActivated(paths);
        var kept = new List<string> { modName };
        var deactivated = new List<string>();

        foreach (var entry in current)
        {
            if (entry.Equals(modName, StringComparison.OrdinalIgnoreCase)) continue;

            if (contained.Contains(entry))
            {
                deactivated.Add($"'{entry}' (merged into this mod)");
                continue;
            }

            if (sameId.Contains(entry))
            {
                deactivated.Add($"'{entry}' (same Workshop ID)");
                continue;
            }

            var otherConfig = FindInstalledConfig(paths, entry);
            if (otherConfig is null)
            {
                deactivated.Add($"'{entry}' (not installed)");
                continue;
            }

            if (HasFingerprintConflict(ownFingerprints, otherConfig))
            {
                deactivated.Add($"'{entry}' (incompatible database fingerprint)");
                continue;
            }

            kept.Add(entry);
        }

        WriteActivated(paths, kept);
        var note = deactivated.Count == 0
            ? "."
            : $" and deactivated: {string.Join(", ", deactivated)}.";
        log?.Invoke($"Activated '{modName}' in WARNO{note}");
        GeneratedMods.SetAsideSameId(paths, modName, log);
    }

    public void DeactivateMod(WarnoPaths paths, string modName, Action<string>? log = null)
    {
        var current = ReadActivated(paths);
        var kept = current.Where(e => !e.Equals(modName, StringComparison.OrdinalIgnoreCase)).ToList();
        if (kept.Count == current.Count) return;

        WriteActivated(paths, kept);
        log?.Invoke($"Deactivated '{modName}' in WARNO's ActivatedMods.");
    }

    private static string? FindInstalledConfig(WarnoPaths paths, string entry)
    {
        var candidates = new List<string>();
        if (entry.All(char.IsDigit))
        {
            candidates.Add(Path.Combine(paths.WorkshopRoot, entry, "Config.ini"));
        }

        candidates.Add(Path.Combine(paths.SavedModsRoot, entry, "Config.ini"));
        candidates.Add(Path.Combine(paths.ModsRoot, entry, "Config.ini"));
        return candidates.FirstOrDefault(File.Exists);
    }

    private static bool HasFingerprintConflict(IReadOnlyDictionary<string, string> ours, string otherConfigPath)
    {
        var theirs = IniDocument.Load(otherConfigPath).GetSection("Config");
        foreach (var (key, value) in ours)
        {
            if (theirs.TryGetValue(key, out var otherVal) &&
                !value.Trim().Equals(otherVal.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void WriteActivated(WarnoPaths paths, IReadOnlyList<string> entries)
    {
        Directory.CreateDirectory(paths.SavedModsRoot);
        var configPath = Path.Combine(paths.SavedModsRoot, "Config.ini");
        var joined = entries.Count == 0 ? string.Empty : string.Join("|", entries) + "|";

        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, $"[General]\r\nActivatedMods = {joined}{DefaultComment}\r\n");
            return;
        }

        var content = File.ReadAllText(configPath);
        if (ActivatedModsLineRegex().IsMatch(content))
        {
            var updated = ActivatedModsLineRegex().Replace(content, m =>
            {
                var comment = m.Groups[3].Success ? m.Groups[3].Value : DefaultComment;
                return $"{m.Groups[1].Value} {joined}{comment}";
            }, 1);
            content=updated;
        }
        else
        {
            var section=Regex.Match(content,@"(?im)^\[General\][ \t]*\r?$");
            var line=$"ActivatedMods = {joined}{DefaultComment}";
            content=section.Success ? content.Insert(section.Index+section.Length-(section.Value.EndsWith('\r')?1:0),"\r\n"+line)
                : content+$"\r\n[General]\r\n{line}\r\n";
        }
        var temp=configPath+"."+Guid.NewGuid().ToString("N")+".tmp";
        try { File.WriteAllText(temp,content); File.Move(temp,configPath,true); }
        finally { File.Delete(temp); }
    }
}
