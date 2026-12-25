namespace WarnoStudio.Warno;

/// <summary>
/// The generated mods in Saved Games\EugenSystems\WARNO\mod, and the ones WARNO Studio has set aside.
///
/// In a lobby WARNO refers to mods by Workshop ID, not by name, and takes the first installed mod with that ID. Every
/// mod that was never uploaded has ID 0, so with two of them installed the game can pick the inactive one. It then asks
/// to relaunch "to activate appropriate mods", starts the wrong mod, and crashes if that mod is outdated. So only one
/// mod per ID may be in the game's folder; the others are moved to a folder next to it, never deleted.
/// </summary>
public static class GeneratedMods
{
    public const string SetAsideFolderName = "mod-set-aside";

    public static string SetAsideRoot(WarnoPaths paths) =>
        Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(paths.SavedModsRoot)))!, SetAsideFolderName);

    /// <summary>The generated mod's folder: in the game's mod folder, else set aside. Falls back to the first when neither exists.</summary>
    public static string Find(WarnoPaths paths, string modName)
    {
        var installed = Path.Combine(paths.SavedModsRoot, modName);
        if (Directory.Exists(installed)) return installed;
        var aside = Path.Combine(SetAsideRoot(paths), modName);
        return Directory.Exists(aside) ? aside : installed;
    }

    /// <summary>The mod's Workshop ID as WARNO reads it: 0 when it is missing or empty.</summary>
    internal static string ReadId(string configPath)
    {
        var id = IniDocument.Load(configPath).Get("Properties", "ID")?.Split(';')[0].Trim();
        return ulong.TryParse(id, out var value) ? value.ToString() : "0";
    }

    /// <summary>Other mods in the game's mod folder with the same Workshop ID as <paramref name="modName"/>.</summary>
    public static IReadOnlyList<string> FindSameId(WarnoPaths paths, string modName)
    {
        var own = Path.Combine(paths.SavedModsRoot, modName, "Config.ini");
        if (!File.Exists(own)) return [];
        var id = ReadId(own);
        return Directory.EnumerateDirectories(paths.SavedModsRoot)
            .Select(dir => Path.GetFileName(dir)!)
            .Where(name => !name.Equals(modName, StringComparison.OrdinalIgnoreCase) &&
                           !name.Contains(".warnostudio-", StringComparison.OrdinalIgnoreCase)) // a running build's own folders
            .Where(name =>
            {
                var config = Path.Combine(paths.SavedModsRoot, name, "Config.ini");
                return File.Exists(config) && ReadId(config) == id;
            })
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Moves every other mod with the same Workshop ID as <paramref name="modName"/> out of the game's mod folder.</summary>
    public static void SetAsideSameId(WarnoPaths paths, string modName, Action<string>? log = null)
    {
        foreach (var other in FindSameId(paths, modName)) SetAside(paths, other, modName, log);
    }

    /// <summary>
    /// For a mod built without activating it: it gives way to an active mod with the same ID. When it is itself active,
    /// the inactive ones give way.
    /// </summary>
    internal static void SetAsideAfterBuild(WarnoPaths paths, string modName, IReadOnlyList<string> active, Action<string>? log = null)
    {
        var sameId = FindSameId(paths, modName);
        bool IsActive(string name) => active.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (IsActive(modName))
            foreach (var other in sameId.Where(n => !IsActive(n))) SetAside(paths, other, modName, log);
        else if (sameId.FirstOrDefault(IsActive) is { } keep)
            SetAside(paths, modName, keep, log);
    }

    private static void SetAside(WarnoPaths paths, string other, string modName, Action<string>? log)
    {
        var root = SetAsideRoot(paths);
        var target = Path.Combine(root, other);
        try
        {
            Directory.CreateDirectory(root);
            // An older copy with this name stays, under another name.
            if (Directory.Exists(target)) Directory.Move(target, $"{target}-{DateTime.Now:yyyyMMdd-HHmmss-fff}");
            Directory.Move(Path.Combine(paths.SavedModsRoot, other), target);
            log?.Invoke($"Set aside '{other}': it has the same Workshop ID as '{modName}', and WARNO can't tell the two apart. Moved to {target}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Warning: '{other}' has the same Workshop ID as '{modName}' and could not be moved out of WARNO's mod folder ({e.Message}). " +
                        $"WARNO may ask to relaunch and start the wrong mod. Close WARNO, then press 'Use in WARNO' for '{modName}' on Home.");
        }
    }

    /// <summary>Puts a set-aside mod back in the game's mod folder.</summary>
    internal static void Restore(WarnoPaths paths, string modName)
    {
        var installed = Path.Combine(paths.SavedModsRoot, modName);
        var aside = Path.Combine(SetAsideRoot(paths), modName);
        if (!Directory.Exists(installed) && Directory.Exists(aside)) Directory.Move(aside, installed);
    }
}
