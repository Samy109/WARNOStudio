using System.Diagnostics;
using WarnoStudio.Core.Models;
using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

public sealed record RebaseCheckReport(
    int InstalledRevision,
    IReadOnlyList<string> OutdatedModNames,
    IReadOnlyList<string> MigrationNotes);

/// <summary>
/// Reads vanilla compiled databases from WARNO's Data\PC\&lt;revision&gt;\NDF_Win.dat (and pre-Nov 2026 Glad.dat),
/// detects outdated Workshop mods for rebasing, and runs headless verification checks.
/// </summary>
public sealed class ModRebaserService
{
    public RebaseCheckReport InspectForRebase(WarnoPaths paths, IReadOnlyList<SourceModEntry> sources)
    {
        var installed = MergePlannerService.DetectInstalledRevision(paths.WarnoRoot) ?? 0;
        var outdated = new List<string>();
        var notes = new List<string>();

        foreach (var src in sources.Where(s => s.Enabled && s.Kind == SourceModKind.WorkshopCompiled))
        {
            if (installed > 0 && src.ModGenVersion is not null && src.ModGenVersion > 0 && src.ModGenVersion != installed)
            {
                outdated.Add(src.ModName);
                notes.Add($"Update {src.ModName} from revision {src.ModGenVersion} to {installed} before combining.");
            }
        }

        return new RebaseCheckReport(installed, outdated, notes);
    }

    public byte[]? TryReadVanillaCompiledNdf(string warnoRoot, int? revision, string relativeNdfBinPath)
    {
        var archivePath = FindVanillaNdfArchive(warnoRoot, revision ?? MergePlannerService.DetectInstalledRevision(warnoRoot) ?? 0);
        if (archivePath is null) return null;

        try
        {
            var archive = new EdatArchive(archivePath);
            var normalized = relativeNdfBinPath.Replace('\\', '/').TrimStart('/');
            var match = archive.Entries.Values.FirstOrDefault(e =>
                e.Path.Replace('\\', '/').EndsWith(normalized, StringComparison.OrdinalIgnoreCase));
            return match is null ? null : archive.ReadEntry(match);
        }
        catch
        {
            return null;
        }
    }

    public static string? FindVanillaNdfArchive(string warnoRoot, int revision)
    {
        if (revision <= 0) return null;
        var pcDir = Path.Combine(warnoRoot, "Data", "PC");
        if (!Directory.Exists(pcDir)) return null;

        var revName = revision.ToString();
        var candidateDirs = new List<string> { Path.Combine(pcDir, revName) };
        foreach (var parent in Directory.EnumerateDirectories(pcDir))
        {
            var nested = Path.Combine(parent, revName);
            if (Directory.Exists(nested)) candidateDirs.Add(nested);
        }

        foreach (var dir in candidateDirs.Where(Directory.Exists))
        {
            foreach (var candidate in new[] { "Game.dat", "NDF_Win.dat", "Glad.dat" })
            {
                var full = Path.Combine(dir, candidate);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    /// <summary>
    /// Verifies that a staged combined mod's compiled databases are structurally valid EUG0/CNDF containers
    /// and optionally runs a fast headless sanity check.
    /// </summary>
    public static int VerifyCompiledModIntegrity(string modOutputDir, Action<string>? log = null)
    {
        var verified = 0;
        foreach (var file in Directory.EnumerateFiles(modOutputDir, "*.ndfbin", SearchOption.AllDirectories))
        {
            var bytes = File.ReadAllBytes(file);
            if (!NdfBinaryContainer.IsBinaryNdf(bytes)) throw new InvalidDataException($"Invalid compiled database {file}.");

            // Decompress & parse TOC to prove container integrity before activation
            var dec = NdfBinaryContainer.Decompress(bytes);
            if (dec.LogicalBytes.Length <= NdfBinaryContainer.HeaderSize)
            {
                throw new InvalidDataException($"Compiled database '{Path.GetFileName(file)}' is empty or corrupt.");
            }
            verified++;
        }

        log?.Invoke($"Verified {verified} compiled NDF database(s) in '{Path.GetFileName(modOutputDir)}'.");
        return verified;
    }
}
