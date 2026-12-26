using System.Diagnostics;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;

namespace WarnoStudio.Warno;

/// <summary>
/// Installs, updates, and cleanly removes WarnoModLoader (XINPUT9_1_0.dll + graphs.dll),
/// deploys real .wmlgraph files into WARNO\wml\graphs\, and reads WarnoModLoader's game logs.
/// </summary>
public sealed class RuntimeLoaderService
{
    private const string LoaderDll = "XINPUT9_1_0.dll";
    private const string GraphsDll = "graphs.dll";
    private const string WmlIni = "wml.ini";
    private const string MarkerFile = "installed.txt";

    private readonly string _bundledWmlDir;

    public RuntimeLoaderService(string? bundledWmlDir = null)
    {
        _bundledWmlDir = bundledWmlDir ?? Path.Combine(AppContext.BaseDirectory, "Assets", "wml");
    }

    public bool IsLoaderBundled =>
        File.Exists(Path.Combine(_bundledWmlDir, LoaderDll)) &&
        File.Exists(Path.Combine(_bundledWmlDir, GraphsDll));

    public bool IsInstalled(WarnoPaths paths) =>
        File.Exists(Path.Combine(paths.WarnoRoot, LoaderDll)) &&
        File.Exists(Path.Combine(paths.WarnoRoot, "wml", MarkerFile));

    public static bool IsWarnoRunning() =>
        Process.GetProcessesByName("WARNO").Length > 0;

    public void ClearDeployedGraphs(WarnoPaths paths)
    {
        var root=Path.Combine(paths.WarnoRoot,"wml");
        var manifest=Path.Combine(root,"studio-graphs.txt");
        if(!File.Exists(manifest)) return;
        foreach(var name in File.ReadAllLines(manifest))
            if(Path.GetFileName(name)==name && name.StartsWith("ws_") && name.EndsWith(".wmlgraph"))
                if(Directory.Exists(Path.Combine(root,"graphs"))) File.Delete(Path.Combine(root,"graphs",name));
        File.Delete(manifest);
    }

    public void InstallAndDeployGraphs(
        WarnoPaths paths,
        ModProject project,
        Action<string>? log = null)
    {
        if (!IsLoaderBundled)
        {
            throw new FileNotFoundException($"Bundled WarnoModLoader assets were not found in '{_bundledWmlDir}'.");
        }

        if (IsWarnoRunning())
        {
            throw new InvalidOperationException("Close WARNO before installing or updating WarnoModLoader.");
        }

        var loaderDest = Path.Combine(paths.WarnoRoot, LoaderDll);
        var wmlDir = Path.Combine(paths.WarnoRoot, "wml");
        var markerPath = Path.Combine(wmlDir, MarkerFile);

        if (File.Exists(loaderDest) && !File.Exists(markerPath))
        {
            throw new InvalidOperationException(
                $"Another tool has already placed {LoaderDll} in the WARNO folder. Refusing to overwrite it.");
        }

        var modsDir = Path.Combine(wmlDir, "mods");
        var graphsDir = Path.Combine(wmlDir, "graphs");
        Directory.CreateDirectory(modsDir);
        Directory.CreateDirectory(graphsDir);

        var plugin=Path.Combine(modsDir,GraphsDll);
        if(File.Exists(plugin) && !File.Exists(markerPath))
            throw new InvalidOperationException("Existing graphs plugin is not owned by Studio.");
        var enabled=project.AiLogic.Enabled ? project.AiLogic.Graphs.Where(g=>g.Enabled).ToList() : [];
        var exports=enabled.ToDictionary(g=>$"ws_{Guid.ParseExact(project.Id,"N"):N}_{Guid.ParseExact(g.Id,"N"):N}.wmlgraph",
            WmlGraphSerializer.Write,StringComparer.OrdinalIgnoreCase);
        File.Copy(Path.Combine(_bundledWmlDir, LoaderDll), loaderDest, overwrite: true);
        File.Copy(Path.Combine(_bundledWmlDir, GraphsDll), Path.Combine(modsDir, GraphsDll), overwrite: true);

        var iniSrc = Path.Combine(_bundledWmlDir, WmlIni);
        var iniDest = Path.Combine(wmlDir, WmlIni);
        if (File.Exists(iniSrc) && !File.Exists(iniDest))
        {
            File.Copy(iniSrc, iniDest);
        }

        File.WriteAllText(markerPath, $"WARNO Mod Loader installed by WARNO Studio on {DateTimeOffset.Now:O}");

        ClearDeployedGraphs(paths);
        File.WriteAllLines(Path.Combine(wmlDir,"studio-graphs.txt"),exports.Keys);
        foreach(var (fileName,text) in exports)
            File.WriteAllText(Path.Combine(graphsDir,fileName),text);
        log?.Invoke($"Deployed {exports.Count} runtime graphs.");
    }

    public bool Uninstall(WarnoPaths paths, Action<string>? log = null)
    {
        if (IsWarnoRunning())
        {
            throw new InvalidOperationException("Close WARNO before removing WarnoModLoader.");
        }

        var loaderPath = Path.Combine(paths.WarnoRoot, LoaderDll);
        var markerPath = Path.Combine(paths.WarnoRoot, "wml", MarkerFile);

        if (!File.Exists(markerPath))
        {
            log?.Invoke("WarnoModLoader is not currently installed by WARNO Studio.");
            return false;
        }

        ClearDeployedGraphs(paths);
        if(Directory.Exists(Path.Combine(paths.WarnoRoot,"wml","mods"))) File.Delete(Path.Combine(paths.WarnoRoot,"wml","mods",GraphsDll));
        if (File.Exists(loaderPath)) File.Delete(loaderPath);
        File.Delete(markerPath);
        log?.Invoke("Removed WarnoModLoader from WARNO.");
        return true;
    }

    public string ReadGameLog(WarnoPaths paths)
    {
        var wmlDir = Path.Combine(paths.WarnoRoot, "wml");
        foreach (var candidate in new[] { "wml.log", "graphs.log", "loader.log" })
        {
            var full = Path.Combine(wmlDir, candidate);
            if (File.Exists(full))
            {
                var lines = File.ReadLines(full).TakeLast(150).ToList();
                return lines.Count == 0
                    ? $"({candidate} is empty — launch a single-player match in WARNO to populate it.)"
                    : string.Join(Environment.NewLine, lines);
            }
        }

        return "No WarnoModLoader log found yet. Deploy a graph and start a single-player match in WARNO.";
    }

    private static string Sanitize(string name)
    {
        var chars = name.Trim().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        var s = new string(chars).Trim('_');
        return string.IsNullOrWhiteSpace(s) ? "graph" : s;
    }
}
