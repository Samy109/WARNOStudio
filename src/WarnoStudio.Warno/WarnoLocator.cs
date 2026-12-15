using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WarnoStudio.Warno;

/// <summary>
/// Discovers the local WARNO Steam installation, Mods SDK folder, Workshop folder, and Saved Games mod folder.
/// </summary>
public sealed partial class WarnoLocator
{
    private const string WarnoAppId = "1611600";

    [GeneratedRegex("\"path\"\\s+\"([^\"]+)\"", RegexOptions.Compiled)]
    private static partial Regex LibraryPathRegex();

    public WarnoPaths? Locate()
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var steamRoot in GetSteamRoots())
        {
            foreach (var lib in GetLibrariesFromSteamRoot(steamRoot))
            {
                libraries.Add(lib);
            }
        }

        foreach (var lib in GetDriveLibraries())
        {
            libraries.Add(lib);
        }

        string? fallbackLibrary = null;
        foreach (var library in libraries)
        {
            var warnoRoot = Path.Combine(library, "steamapps", "common", "WARNO");
            if (!IsValidInstall(warnoRoot))
            {
                continue;
            }

            if (File.Exists(Path.Combine(library, "steamapps", $"appmanifest_{WarnoAppId}.acf")))
            {
                return BuildPaths(warnoRoot, library);
            }

            fallbackLibrary ??= library;
        }

        return fallbackLibrary is null
            ? null
            : BuildPaths(Path.Combine(fallbackLibrary, "steamapps", "common", "WARNO"), fallbackLibrary);
    }

    public WarnoPaths FromWarnoRoot(string warnoRoot)
    {
        var fullRoot = Path.GetFullPath(warnoRoot.Trim());
        if (!IsValidInstall(fullRoot))
        {
            throw new DirectoryNotFoundException("The selected folder does not appear to be a valid WARNO installation.");
        }

        var parent = Directory.GetParent(fullRoot)?.Parent?.Parent?.FullName ?? fullRoot;
        return BuildPaths(fullRoot, parent);
    }

    public static bool IsValidInstall(string warnoRoot) =>
        Directory.Exists(warnoRoot) &&
        File.Exists(Path.Combine(warnoRoot, "WARNO.exe")) &&
        File.Exists(Path.Combine(warnoRoot, "Mods", "CreateNewMod.bat"));

    private static WarnoPaths BuildPaths(string warnoRoot, string steamLibrary)
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var savedMods = Path.Combine(userProfile, "Saved Games", "EugenSystems", "WARNO", "mod");
        var workshop = Path.Combine(steamLibrary, "steamapps", "workshop", "content", WarnoAppId);
        return new WarnoPaths(warnoRoot, Path.Combine(warnoRoot, "Mods"), workshop, savedMods);
    }

    private static IEnumerable<string> GetSteamRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (OperatingSystem.IsWindows())
        {
            TryAddRegistrySteamRoots(roots);
        }

        foreach (var fallback in new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam" })
        {
            if (Directory.Exists(fallback))
            {
                roots.Add(fallback);
            }
        }

        return roots;
    }

    [SupportedOSPlatform("windows")]
    private static void TryAddRegistrySteamRoots(HashSet<string> roots)
    {
        var keys = new (RegistryKey Hive, string SubKey)[]
        {
            (Registry.CurrentUser, @"Software\Valve\Steam"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam"),
            (Registry.LocalMachine, @"SOFTWARE\Valve\Steam")
        };

        foreach (var (hive, subKey) in keys)
        {
            try
            {
                using var key = hive.OpenSubKey(subKey);
                if (key is null) continue;
                foreach (var valueName in new[] { "SteamPath", "InstallPath" })
                {
                    if (key.GetValue(valueName) is string value && Directory.Exists(value))
                    {
                        roots.Add(Path.GetFullPath(value));
                    }
                }
            }
            catch
            {
                // Ignore inaccessible registry keys.
            }
        }
    }

    private static IEnumerable<string> GetLibrariesFromSteamRoot(string steamRoot)
    {
        yield return steamRoot;

        var vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
        if (!File.Exists(vdfPath))
        {
            yield break;
        }

        string text;
        try
        {
            text = File.ReadAllText(vdfPath);
        }
        catch
        {
            yield break;
        }

        foreach (Match match in LibraryPathRegex().Matches(text))
        {
            var raw = match.Groups[1].Value.Replace(@"\\", @"\");
            if (Directory.Exists(raw))
            {
                yield return Path.GetFullPath(raw);
            }
        }
    }

    private static IEnumerable<string> GetDriveLibraries()
    {
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady) continue;
            foreach (var rel in new[]
                     {
                         "SteamLibrary",
                         "Steam",
                         @"Games\Steam",
                         @"Games\SteamLibrary",
                         @"Program Files (x86)\Steam",
                         @"Program Files\Steam"
                     })
            {
                var candidate = Path.Combine(drive.RootDirectory.FullName, rel);
                if (Directory.Exists(Path.Combine(candidate, "steamapps")))
                {
                    yield return Path.GetFullPath(candidate);
                }
            }
        }
    }
}
