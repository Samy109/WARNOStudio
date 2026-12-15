using System.Diagnostics;

namespace WarnoStudio.Warno;

/// <summary>
/// Locates a working Python 3 interpreter for WARNO's SDK scripts (CreateNewMod.py / GenerateMod.py).
/// </summary>
public sealed class PythonLocator
{
    public const string MissingMessage =
        "WARNO's mod tools require Python 3, which was not found on this PC. " +
        "Install Python 3 from python.org (check 'Add python.exe to PATH') and try again.";

    private string? _cachedExecutable;

    public string Find(string modsRoot, Action<string>? log = null)
    {
        if (!string.IsNullOrEmpty(_cachedExecutable) && File.Exists(_cachedExecutable))
        {
            log?.Invoke($"Using Python at {_cachedExecutable}");
            return _cachedExecutable;
        }

        foreach (var (exe, prefixArgs) in GetCandidates(modsRoot))
        {
            if (TryProbe(exe, prefixArgs, out var resolvedExe, out var version))
            {
                log?.Invoke($"Using Python {version} at {resolvedExe}");
                _cachedExecutable = resolvedExe;
                return resolvedExe;
            }
        }

        throw new InvalidOperationException(MissingMessage);
    }

    private static IEnumerable<(string Exe, string[] Args)> GetCandidates(string modsRoot)
    {
        // Older WARNO builds bundled Python under Mods\Utils\Python
        yield return (Path.Combine(modsRoot, "Utils", "Python", "python.exe"), []);

        // Windows py launcher
        var winDir = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        yield return (Path.Combine(winDir, "py.exe"), ["-3"]);

        // PATH lookups
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var name in new[] { "py.exe", "python3.exe", "python.exe" })
            {
                var full = Path.Combine(dir, name);
                if (File.Exists(full))
                {
                    yield return (full, name.Equals("py.exe", StringComparison.OrdinalIgnoreCase) ? ["-3"] : []);
                }
            }
        }

        // Standard python.org installs
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roots = new[]
        {
            Path.Combine(localApp, "Programs", "Python"),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };

        foreach (var root in roots.Where(Directory.Exists))
        {
            IEnumerable<string> dirs;
            try
            {
                dirs = Directory.EnumerateDirectories(root, "Python3*").OrderByDescending(d => d);
            }
            catch
            {
                continue;
            }

            foreach (var dir in dirs)
            {
                var exe = Path.Combine(dir, "python.exe");
                if (File.Exists(exe))
                {
                    yield return (exe, []);
                }
            }
        }
    }

    private static bool TryProbe(string executable, string[] prefixArgs, out string resolvedExe, out string version)
    {
        resolvedExe = string.Empty;
        version = string.Empty;
        if (!File.Exists(executable)) return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executable,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in prefixArgs) psi.ArgumentList.Add(arg);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("import sys; print('%d.%d' % sys.version_info[:2]); print(sys.executable)");

            using var proc = Process.Start(psi);
            if (proc is null) return false;
            var output = proc.StandardOutput.ReadToEnd();
            if (!proc.WaitForExit(10_000) || proc.ExitCode != 0)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            var lines = output.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (lines.Length < 2 || !lines[0].StartsWith("3.", StringComparison.Ordinal) || !File.Exists(lines[1]))
            {
                return false;
            }

            version = lines[0];
            resolvedExe = lines[1];
            return true;
        }
        catch
        {
            return false;
        }
    }
}
