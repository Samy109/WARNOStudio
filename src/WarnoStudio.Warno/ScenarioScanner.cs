using System.Text.RegularExpressions;
using WarnoStudio.Core.Models;
using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

public sealed record DiscoveredScenario(
    string Name,
    string MapName,
    SkirmishGameMode Mode,
    int DefaultPlayerSlots,
    string DefinitionDatPath,
    string? DetailsDatPath)
{
    public SkirmishGameMode OtherMode =>
        Mode == SkirmishGameMode.Conquest ? SkirmishGameMode.Destruction : SkirmishGameMode.Conquest;

    public string SuggestedConvertedName()
    {
        var swapped = ScenarioScanner.SwapModeTag(Name, OtherMode);
        return swapped + "_WS";
    }

    public string SuggestedLobbyName()
    {
        var clean = Regex.Replace(Name, @"^_?\d+x\d+_", string.Empty);
        clean = Regex.Replace(clean, @"(?:^|_)(CONQ|DEST)(?:_|$)", "_", RegexOptions.IgnoreCase);
        clean = clean.Replace('_', ' ').Trim();
        clean = Regex.Replace(clean, @"\s+", " ");
        return $"{clean} ({OtherMode})".ToUpperInvariant();
    }
}

/// <summary>
/// Discovers all installed WARNO skirmish scenarios under Data\PC\&lt;revision&gt;\Scenarios\*_Definition.dat.
/// </summary>
public sealed partial class ScenarioScanner
{
    [GeneratedRegex(@"(?<![^_])(CONQ|DEST)(?![^_])", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ModeTagRegex();

    [GeneratedRegex(@"(\d+)x(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PlayerGridRegex();

    public IReadOnlyList<DiscoveredScenario> Scan(WarnoPaths paths)
    {
        var pcDir = Path.Combine(paths.WarnoRoot, "Data", "PC");
        if (!Directory.Exists(pcDir)) return [];

        // Walk revisions newest -> oldest (including nested Data\PC\<parent>\<rev>) so the latest definition wins.
        var allRevDirs = new List<(string Dir, int Rev)>();
        foreach (var top in Directory.EnumerateDirectories(pcDir))
        {
            if (int.TryParse(Path.GetFileName(top), out var topRev)) allRevDirs.Add((top, topRev));
            foreach (var nested in Directory.EnumerateDirectories(top))
            {
                if (int.TryParse(Path.GetFileName(nested), out var nestedRev)) allRevDirs.Add((nested, nestedRev));
            }
        }
        var revDirs = allRevDirs
            .OrderByDescending(x => x.Rev)
            .ThenByDescending(x => x.Dir.Length)
            .Select(x => x.Dir)
            .ToList();
        var details=revDirs.Select(d=>Path.Combine(d,"Scenarios")).Where(Directory.Exists)
            .SelectMany(d=>Directory.EnumerateFiles(d,"*_Details.dat"))
            .ToLookup(f=>Path.GetFileName(f)[..^"_Details.dat".Length],StringComparer.OrdinalIgnoreCase);

        var found = new Dictionary<string, DiscoveredScenario>(StringComparer.OrdinalIgnoreCase);

        foreach (var revDir in revDirs)
        {
            var scenDir = Path.Combine(revDir, "Scenarios");
            if (!Directory.Exists(scenDir)) continue;

            foreach (var defFile in Directory.EnumerateFiles(scenDir, "*_Definition.dat"))
            {
                var fileName = Path.GetFileName(defFile);
                var scenName = fileName[..^"_Definition.dat".Length];
                if (found.ContainsKey(scenName)) continue;

                var modeMatch = ModeTagRegex().Match(scenName);
                if (!modeMatch.Success) continue; // Only skirmish Conquest / Destruction scenarios

                var mode = modeMatch.Value.Equals("CONQ", StringComparison.OrdinalIgnoreCase)
                    ? SkirmishGameMode.Conquest
                    : SkirmishGameMode.Destruction;

                var slots = GuessSlots(scenName);
                var detailsPath = details[scenName]
                    .OrderByDescending(f => new FileInfo(f).Length)
                    .FirstOrDefault();
                var mapName = ExtractMapName(scenName);

                found[scenName] = new DiscoveredScenario(
                    scenName,
                    mapName,
                    mode,
                    slots,
                    defFile,
                    detailsPath);
            }
        }

        return found.Values
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string SwapModeTag(string scenarioName, SkirmishGameMode targetMode)
    {
        var tag = targetMode == SkirmishGameMode.Conquest ? "CONQ" : "DEST";
        var match = ModeTagRegex().Match(scenarioName);
        return match.Success
            ? scenarioName[..match.Index] + tag + scenarioName[(match.Index + match.Length)..]
            : $"{scenarioName}_{tag}";
    }

    /// <summary>
    /// Reads command zone names from a scenario's *_Details.dat edat archive so users can tune
    /// individual zone points (Conquest victory points / Destruction income).
    /// </summary>
    public IReadOnlyList<ScenarioZoneOverride> ReadZones(string? detailsDatPath)
    {
        var zones = new List<ScenarioZoneOverride>();
        if (string.IsNullOrWhiteSpace(detailsDatPath) || !File.Exists(detailsDatPath))
        {
            return zones;
        }

        try
        {
            var archive = new EdatArchive(detailsDatPath);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in archive.Entries.Values)
            {
                if (!Path.GetFileName(entry.Path).Equals("CommandZone.ndfbin", StringComparison.OrdinalIgnoreCase)) continue;
                var bytes = archive.ReadEntry(entry);
                if (NdfBinaryContainer.IsBinaryNdf(bytes))
                {
                    var db = NdfBinaryDatabase.Load(bytes);
                    new NdfBinaryRewrite(replaceObject: obj =>
                    {
                        if (obj.ClassName == "TGameDesignAddOn_CommandPoints" && obj.Get("Points") is { } ptsVal)
                        {
                            var zName = obj.Get("Name") is NdfBinaryValue.Text t ? t.Value : $"Zone {zones.Count + 1}";
                            if (int.TryParse(ptsVal.Describe(), out var pts) && pts >= 0 && seen.Add(zName))
                            {
                                zones.Add(new() { ZoneName = zName, OriginalPoints = pts, Points = pts });
                            }
                        }
                        return null;
                    }).Apply(db);
                }
            }
        }
        catch(InvalidDataException) { }
        catch(IOException) { }

        return zones;
    }

    public sealed record ScenarioMetadata(
        string MapSize,
        string Density,
        bool HasRivers,
        IReadOnlyList<string> Environments);

    public ScenarioMetadata ReadMetadata(string? definitionDatPath)
    {
        string mapSize = "SIZEMED", density = "DENSMED";
        bool hasRivers = false;
        var envs = new List<string>();
        if (string.IsNullOrWhiteSpace(definitionDatPath) || !File.Exists(definitionDatPath))
            return new(mapSize, density, hasRivers, envs);

        try
        {
            var archive = new EdatArchive(definitionDatPath);
            foreach (var e in archive.Entries.Values)
            {
                var p = e.Path.Replace('\\', '/');
                if (!p.EndsWith("/MapConfiguration.txn", StringComparison.OrdinalIgnoreCase) &&
                    !p.EndsWith("/MapConfiguration.ndfbin", StringComparison.OrdinalIgnoreCase))
                    continue;
                var config = NdfBinaryDatabase.Load(archive.ReadEntry(e)).TopLevel
                    .FirstOrDefault(t => t.Value.ClassName == "TMultiMapInfo")?.Value;
                if (config is null) continue;
                if (config.Get("HasRivers") is { } r) hasRivers = r.Describe().Equals("True", StringComparison.OrdinalIgnoreCase);
                if (config.Get("EnvironmentSettings") is NdfBinaryValue.ListV envList)
                {
                    foreach (var item in envList.Items) envs.Add(item.Describe());
                }
                break;
            }
        }
        catch { }
        return new(mapSize, density, hasRivers, envs);
    }

    private static int GuessSlots(string name)
    {
        var m=Regex.Match(name,@"(?:^|_)(\d+)vs(\d+)(?:_|$)",RegexOptions.IgnoreCase);
        if(!m.Success) m=PlayerGridRegex().Match(name);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var a) && int.TryParse(m.Groups[2].Value, out var b))
        {
            return Math.Clamp(a + b, 2, 20);
        }
        return 4;
    }

    private static string ExtractMapName(string name)
    {
        var clean = Regex.Replace(name, @"^_?\d+x\d+_", string.Empty);
        clean = ModeTagRegex().Replace(clean, string.Empty).Trim('_');
        return string.IsNullOrWhiteSpace(clean) ? name : clean.Replace('_', ' ');
    }
}
