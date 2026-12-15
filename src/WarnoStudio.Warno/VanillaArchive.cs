using System.IO.Compression;
using System.Text;

namespace WarnoStudio.Warno;

/// <summary>
/// Reads vanilla WARNO NDF source files directly from WARNO\Mods\ModData\base.zip.
/// </summary>
public sealed class VanillaArchive
{
    public static string GetBaseZipPath(WarnoPaths paths) =>
        Path.Combine(paths.ModsRoot, "ModData", "base.zip");

    public static bool Exists(WarnoPaths paths) =>
        File.Exists(GetBaseZipPath(paths));

    public IReadOnlyList<string> ListNdfFiles(WarnoPaths paths)
    {
        var zipPath = GetBaseZipPath(paths);
        if (!File.Exists(zipPath))
        {
            return [];
        }

        using var archive = ZipFile.OpenRead(zipPath);
        return archive.Entries
            .Where(e => e.FullName.EndsWith(".ndf", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.FullName.Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string ReadText(WarnoPaths paths, string relativePath)
    {
        var zipPath = GetBaseZipPath(paths);
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException($"WARNO SDK base.zip not found at {zipPath}.");
        }

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.Entries.FirstOrDefault(e =>
            e.FullName.Replace('\\', '/').Equals(normalized, StringComparison.OrdinalIgnoreCase));

        if (entry is null)
        {
            throw new FileNotFoundException($"'{normalized}' was not found inside WARNO's base.zip.");
        }

        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
