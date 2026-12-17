using System.Security.Cryptography;
using WarnoStudio.Core.Models;
using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

public sealed record RebaseCheckReport(
    int InstalledRevision,
    IReadOnlyList<string> OutdatedModNames,
    IReadOnlyList<string> MigrationNotes);

/// <summary>
/// Reads vanilla compiled databases from WARNO's Data\PC\&lt;revision&gt;\Transactions.dat (and pre-Nov 2026 Glad.dat),
/// rebases outdated compiled Workshop mods across WARNO revisions using 3-way binary NDF merging + learned schema migration,
/// and verifies compiled database integrity.
/// </summary>
public sealed class ModRebaserService
{
    private const string RebaseCacheFolder = ".warnostudio-rebased";

    public RebaseCheckReport InspectForRebase(WarnoPaths paths, IReadOnlyList<SourceModEntry> sources)
    {
        var installed = MergePlannerService.DetectInstalledRevision(paths.WarnoRoot) ?? 0;
        var outdated = new List<string>();
        var notes = new List<string>();

        foreach (var src in sources.Where(s => s.Enabled && s.Kind != SourceModKind.EditableLocal))
        {
            if (installed > 0 && src.ModGenVersion is not null && src.ModGenVersion > 0 && src.ModGenVersion != installed)
            {
                outdated.Add(src.ModName);
                var oldArchive = FindVanillaNdfArchive(paths.WarnoRoot, src.ModGenVersion.Value, exactOnly: true);
                notes.Add(oldArchive is not null
                    ? $"Will automatically rebase '{src.ModName}' from ModGen {src.ModGenVersion} → {installed}."
                    : $"'{src.ModName}' targets ModGen {src.ModGenVersion} (old vanilla archive not on disk; will keep best-effort payload).");
            }
        }

        return new RebaseCheckReport(installed, outdated, notes);
    }

    /// <summary>
    /// Rebases an outdated compiled Workshop mod from its original ModGen revision to the installed revision
    /// using 3-way semantic binary NDF merging + learned VersionMigrationService schema rules.
    /// Results are cached in Saved Games\EugenSystems\WARNO\mod\.warnostudio-rebased\.
    /// </summary>
    public string? TryRebaseCompiledMod(
        WarnoPaths paths,
        SourceModEntry source,
        string sourcePayloadRoot,
        int installedRevision,
        Action<string>? log = null)
    {
        if (installedRevision <= 0 || source.ModGenVersion is null || source.ModGenVersion <= 0 || source.ModGenVersion == installedRevision)
            return null;

        var oldArchivePath = FindVanillaNdfArchive(paths.WarnoRoot, source.ModGenVersion.Value, exactOnly: true);
        var newArchivePath = FindVanillaNdfArchive(paths.WarnoRoot, installedRevision, exactOnly: false);
        if (oldArchivePath is null || newArchivePath is null) return null;

        var safeId = new string((source.WorkshopId ?? source.ModName).Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        var cacheDir = Path.Combine(paths.SavedModsRoot, RebaseCacheFolder, $"{safeId}-{source.ModGenVersion}-to-{installedRevision}");
        var doneMarker = Path.Combine(cacheDir, ".rebased-ok");
        // The author can update a mod without changing its revision: the cache is only reused for the same files.
        var files = Directory.EnumerateFiles(sourcePayloadRoot, "*", SearchOption.AllDirectories).ToList();
        var stamp = $"{source.ModGenVersion}->{installedRevision}|{files.Count}|{files.Sum(f => new FileInfo(f).Length)}|" +
                    $"{(files.Count == 0 ? 0 : files.Max(f => File.GetLastWriteTimeUtc(f).Ticks))}";
        if (File.Exists(doneMarker) && File.ReadAllText(doneMarker) == stamp)
        {
            log?.Invoke($"  Using cached rebased copy of '{source.ModName}' (ModGen {source.ModGenVersion} → {installedRevision}).");
            return cacheDir;
        }

        log?.Invoke($"  Rebasing '{source.ModName}' from ModGen {source.ModGenVersion} → {installedRevision}...");
        if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true);
        Directory.CreateDirectory(cacheDir);

        var oldArchive = new EdatArchive(oldArchivePath);
        var newArchive = new EdatArchive(newArchivePath);
        var targetUsesTxn = newArchivePath.EndsWith("Transactions.dat", StringComparison.OrdinalIgnoreCase);
        var migration = VersionMigrationService.Learn(oldArchivePath, newArchivePath);
        var droppedProps = new HashSet<string>(StringComparer.Ordinal);
        var configHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int rebasedCount = 0;

        foreach (var file in Directory.EnumerateFiles(sourcePayloadRoot, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourcePayloadRoot, file);
            var isDb = NdfBinaryLayout.IsDatabase(rel);
            if (isDb)
            {
                var targetRel = targetUsesTxn && NdfBinaryLayout.IsLegacyDatabase(rel)
                    ? NdfBinaryLayout.ToTransactionPath(rel)
                    : !targetUsesTxn && NdfBinaryLayout.IsTransactionDatabase(rel)
                        ? NdfBinaryLayout.ToLegacyPath(rel)
                        : rel;

                var dest = Path.Combine(cacheDir, targetRel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);

                var modBytes = File.ReadAllBytes(file);
                if (NdfBinaryContainer.IsBinaryNdf(modBytes))
                {
                    var oldVanBytes = ReadFromArchive(oldArchive, rel, oldArchivePath.EndsWith("Transactions.dat", StringComparison.OrdinalIgnoreCase));
                    var newVanBytes = ReadFromArchive(newArchive, targetRel, targetUsesTxn);

                    if (oldVanBytes is not null && newVanBytes is not null &&
                        NdfBinaryContainer.IsBinaryNdf(oldVanBytes) && NdfBinaryContainer.IsBinaryNdf(newVanBytes))
                    {
                        var oldDb = NdfBinaryDatabase.Load(oldVanBytes);
                        var modDb = NdfBinaryDatabase.Load(modBytes);
                        var newDb = NdfBinaryDatabase.Load(newVanBytes);

                        // 3-way rebase: mod changes take priority over vanilla patch changes
                        var merged = NdfBinarySemanticMerger.Merge(
                            oldDb,
                            [new BinaryNdfVariant(source.ModName, modDb), new BinaryNdfVariant($"WARNO {installedRevision}", newDb)]);

                        var migrated = migration.Migrate(merged.Database, droppedProps);
                        var (settled, _) = NdfBinaryPoolOrder.Settle(migrated);
                        var output = settled.SaveWithDebugInfo();
                        File.WriteAllBytes(dest, output.Database);
                        if (targetUsesTxn)
                        {
                            File.WriteAllBytes(NdfBinaryLayout.DebugInfoPath(dest), output.DebugInfo);
                        }
                        configHashes[NdfBinaryLayout.ManifestKey(targetRel)] = Convert.ToHexString(MD5.HashData(output.Database)).ToLowerInvariant();
                        rebasedCount++;
                        continue;
                    }
                }

                File.Copy(file, dest, overwrite: true);
                configHashes[NdfBinaryLayout.ManifestKey(targetRel)] = Convert.ToHexString(MD5.HashData(modBytes)).ToLowerInvariant();
            }
            else if (!rel.EndsWith(".dbg", StringComparison.OrdinalIgnoreCase))
            {
                var dest = Path.Combine(cacheDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, overwrite: true);
            }
        }

        // Update Config.ini in the rebased copy with the current ModGenVersion and [Config] hashes
        var configPath = Path.Combine(cacheDir, "Config.ini");
        var ini = File.Exists(configPath) ? IniDocument.Load(configPath) : new IniDocument();
        ini.Set("Properties", "ModGenVersion", installedRevision.ToString());
        foreach (var (k, v) in configHashes) ini.Set("Config", k, v);
        ini.Save(configPath);

        File.WriteAllText(doneMarker, stamp);
        log?.Invoke($"  Rebased {rebasedCount} compiled database(s) for '{source.ModName}'" +
                    (droppedProps.Count > 0 ? $" (stripped {droppedProps.Count} removed schema property type(s))." : "."));
        return cacheDir;
    }

    public byte[]? TryReadVanillaCompiledNdf(string warnoRoot, int? revision, string relativeNdfPath)
    {
        var archivePath = FindVanillaNdfArchive(warnoRoot, revision ?? MergePlannerService.DetectInstalledRevision(warnoRoot) ?? 0);
        if (archivePath is null) return null;

        try
        {
            var archive = new EdatArchive(archivePath);
            var isTxn = archivePath.EndsWith("Transactions.dat", StringComparison.OrdinalIgnoreCase);
            return ReadFromArchive(archive, relativeNdfPath, isTxn);
        }
        catch
        {
            return null;
        }
    }

    private static byte[]? ReadFromArchive(EdatArchive archive, string relativePath, bool archiveIsTxn)
    {
        var rel = relativePath;
        if (archiveIsTxn && NdfBinaryLayout.IsLegacyDatabase(rel)) rel = NdfBinaryLayout.ToTransactionPath(rel);
        else if (!archiveIsTxn && NdfBinaryLayout.IsTransactionDatabase(rel)) rel = NdfBinaryLayout.ToLegacyPath(rel);

        var normalized = rel.Replace('\\', '/').TrimStart('/');
        if (normalized.StartsWith("Gen/", StringComparison.OrdinalIgnoreCase)) normalized = normalized[4..];

        var match = archive.Entries.Values.FirstOrDefault(e =>
            e.Path.Replace('\\', '/').Equals(normalized, StringComparison.OrdinalIgnoreCase) ||
            e.Path.Replace('\\', '/').EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase));
        return match is null ? null : archive.ReadEntry(match);
    }

    public static string? FindVanillaNdfArchive(string warnoRoot, int revision, bool exactOnly = false)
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
            foreach (var candidate in new[] { "Transactions.dat", "Glad.dat", "NDF_Win.dat" })
            {
                var full = Path.Combine(dir, candidate);
                if (File.Exists(full)) return full;
            }
        }

        if (exactOnly) return null;

        // Fallback: highest revision folder that holds a full compiled database archive.
        var bestRev = -1;
        string? bestPath = null;
        foreach (var top in Directory.EnumerateDirectories(pcDir))
        {
            var dirs = new List<string> { top };
            dirs.AddRange(Directory.EnumerateDirectories(top));
            foreach (var d in dirs)
            {
                if (!int.TryParse(Path.GetFileName(d), out var r)) continue;
                foreach (var candidate in new[] { "Transactions.dat", "Glad.dat", "NDF_Win.dat" })
                {
                    var full = Path.Combine(d, candidate);
                    if (File.Exists(full) && r > bestRev)
                    {
                        bestRev = r;
                        bestPath = full;
                    }
                }
            }
        }
        return bestPath;
    }

    /// <summary>
    /// Verifies that every staged compiled database (.ndfbin and .txn) is a structurally valid EUG0/CNDF container.
    /// </summary>
    public static int VerifyCompiledModIntegrity(string modOutputDir, Action<string>? log = null)
    {
        var verified = 0;
        var files = Directory.EnumerateFiles(modOutputDir, "*.ndfbin", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(modOutputDir, "*.txn", SearchOption.AllDirectories));

        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(file);
            if (!NdfBinaryContainer.IsBinaryNdf(bytes)) throw new InvalidDataException($"Invalid compiled database {file}.");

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
