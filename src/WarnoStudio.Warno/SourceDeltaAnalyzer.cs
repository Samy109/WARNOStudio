using System.IO.Compression;
using System.Security.Cryptography;

namespace WarnoStudio.Warno;

public enum DeltaKind
{
    Added,
    Modified,
    Deleted
}

public sealed record SourceDelta(
    string RelativePath,
    DeltaKind Kind,
    string? FullPath);

/// <summary>
/// Measures exactly what an editable SDK mod changed relative to its own base.zip.
/// </summary>
public sealed class SourceDeltaAnalyzer
{
    private static readonly string[] SourceTrees = ["GameData", "CommonData"];

    /// <summary>
    /// Changes of a mod's source files against vanilla. A compiled Workshop mod has no base.zip of its own:
    /// pass the installed game's base.zip as <paramref name="baseZipOverride"/>. Such a mod only ships the
    /// files it changed, so files it lacks are not deletions (<paramref name="reportDeletions"/> = false).
    /// </summary>
    public IReadOnlyList<SourceDelta> Analyze(string modRootPath, CancellationToken ct = default,
        string? baseZipOverride = null, bool reportDeletions = true)
    {
        var baseZipPath = baseZipOverride ?? Path.Combine(modRootPath, "base.zip");
        if (!File.Exists(baseZipPath))
        {
            throw new FileNotFoundException($"Editable mod at '{modRootPath}' is missing base.zip.");
        }

        var diskFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tree in SourceTrees)
        {
            var treeDir = Path.Combine(modRootPath, tree);
            if (!Directory.Exists(treeDir)) continue;

            foreach (var file in Directory.EnumerateFiles(treeDir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Normalize(Path.GetRelativePath(modRootPath, file));
                diskFiles[rel] = file;
            }
        }

        var deltas = new List<SourceDelta>();
        using var archive = ZipFile.OpenRead(baseZipPath);
        var zipEntries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
            var rel = Normalize(entry.FullName);
            zipEntries.TryAdd(rel, entry);
        }

        foreach (var (relPath, fullPath) in diskFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!zipEntries.TryGetValue(relPath, out var zipEntry))
            {
                deltas.Add(new SourceDelta(relPath, DeltaKind.Added, fullPath));
                continue;
            }

            var diskSize = new FileInfo(fullPath).Length;
            if (diskSize != zipEntry.Length)
            {
                deltas.Add(new SourceDelta(relPath, DeltaKind.Modified, fullPath));
                continue;
            }

            var diskHash = Sha256File(fullPath);
            using var zs = zipEntry.Open();
            var zipHash = Sha256Stream(zs);
            if (!diskHash.Equals(zipHash, StringComparison.Ordinal))
            {
                deltas.Add(new SourceDelta(relPath, DeltaKind.Modified, fullPath));
            }
        }

        foreach (var relPath in zipEntries.Keys)
        {
            if (reportDeletions && IsInSourceTree(relPath) && !diskFiles.ContainsKey(relPath))
            {
                deltas.Add(new SourceDelta(relPath, DeltaKind.Deleted, null));
            }
        }

        deltas.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        return deltas;
    }

    /// <summary>True when the mod ships its NDF source text (GameData/CommonData .ndf files).</summary>
    public static bool HasSourceText(string modRootPath) =>
        SourceTrees.Any(t => Directory.Exists(Path.Combine(modRootPath, t)) &&
            Directory.EnumerateFiles(Path.Combine(modRootPath, t), "*.ndf", SearchOption.AllDirectories).Any());

    public static string Sha256File(string path)
    {
        using var fs = File.OpenRead(path);
        return Sha256Stream(fs);
    }

    public static string Sha256Stream(Stream stream)
    {
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static bool IsInSourceTree(string relPath) =>
        SourceTrees.Any(t => relPath.StartsWith(t + "/", StringComparison.OrdinalIgnoreCase));

    private static string Normalize(string path) =>
        path.Replace('\\', '/').TrimStart('/');
}
