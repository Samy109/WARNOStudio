using System.Text.Json;
using System.Text.Json.Serialization;
using WarnoStudio.Core.Models;

namespace WarnoStudio.Core.Services;

/// <summary>
/// Persists ModProjects as clean, human-readable JSON files in a dedicated workspace folder.
/// </summary>
public sealed class ProjectStore
{
    public const string ProjectExtension = ".warnoproject.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public string RootDirectory { get; }

    public ProjectStore(string? rootDirectory = null)
    {
        RootDirectory = rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "WARNO Studio",
            "Projects");
    }

    public IReadOnlyList<ModProject> LoadAll()
    {
        if (!Directory.Exists(RootDirectory))
        {
            return [];
        }

        var projects = new List<ModProject>();
        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*" + ProjectExtension))
        {
            try
            {
                var json = File.ReadAllText(file);
                var project = JsonSerializer.Deserialize<ModProject>(json, JsonOptions);
                if (project is not null)
                {
                    projects.Add(project);
                }
            }
            catch
            {
                // Skip unreadable or corrupted project files rather than crashing the library view.
            }
        }

        return projects
            .OrderByDescending(p => p.UpdatedUtc)
            .ToList();
    }

    public string Save(ModProject project)
    {
        Directory.CreateDirectory(RootDirectory);
        project.UpdatedUtc = DateTimeOffset.UtcNow;

        var idPrefix = project.Id[..Math.Min(8, project.Id.Length)];
        var safeName = SanitizeFileName(project.Name);
        var path = Path.Combine(RootDirectory, $"{safeName}_{idPrefix}{ProjectExtension}");
        var tempPath = path + ".tmp";

        var json = JsonSerializer.Serialize(project, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);

        // Remove any older file for the same project ID if the project was renamed.
        var suffix = $"_{idPrefix}{ProjectExtension}";
        foreach (var existing in Directory.EnumerateFiles(RootDirectory, "*" + suffix))
        {
            if (!string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(existing); } catch { }
            }
        }

        return path;
    }

    public void Delete(ModProject project)
    {
        if (!Directory.Exists(RootDirectory))
        {
            return;
        }

        var suffix = $"_{project.Id[..Math.Min(8, project.Id.Length)]}{ProjectExtension}";
        foreach (var file in Directory.EnumerateFiles(RootDirectory, "*" + suffix))
        {
            File.Delete(file);
        }
    }

    public static void ExportProjectToFile(ModProject project, string destinationPath)
    {
        var json = JsonSerializer.Serialize(project, JsonOptions);
        File.WriteAllText(destinationPath, json);
    }

    public ModProject ImportProjectFromFile(string sourcePath)
    {
        var json = File.ReadAllText(sourcePath);
        var project = JsonSerializer.Deserialize<ModProject>(json, JsonOptions)
            ?? throw new InvalidDataException("Not a valid WARNO Studio project file.");

        // Assign a fresh ID on import so importing a shared project never overwrites an existing local one.
        project.Id = Guid.NewGuid().ToString("N");
        project.UpdatedUtc = DateTimeOffset.UtcNow;
        Save(project);
        return project;
    }

    public static void ExportDataProfileToFile(DataChangesLayer data, string destinationPath)
    {
        var json = JsonSerializer.Serialize(data, JsonOptions);
        File.WriteAllText(destinationPath, json);
    }

    public static DataChangesLayer ImportDataProfileFromFile(string sourcePath)
    {
        var json = File.ReadAllText(sourcePath);
        return JsonSerializer.Deserialize<DataChangesLayer>(json, JsonOptions)
            ?? throw new InvalidDataException("Not a valid WARNO Studio rules profile.");
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "UntitledMod" : cleaned;
    }
}
