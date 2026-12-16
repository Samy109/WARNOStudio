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
    public List<string> LoadErrors {get;}=[];

    public ProjectStore(string? rootDirectory = null)
    {
        RootDirectory = rootDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "WARNO Studio",
            "Projects");
    }

    public IReadOnlyList<ModProject> LoadAll()
    {
        LoadErrors.Clear();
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
                projects.Add(ReadProject(json));
            }
            catch(Exception ex)
            {
                LoadErrors.Add($"{Path.GetFileName(file)}: {ex.Message}");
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

        if (!Guid.TryParseExact(project.Id, "N", out _)) throw new InvalidDataException("Invalid project ID.");
        var idPrefix = project.Id;
        var safeName = SanitizeFileName(project.Name);
        var path = Path.Combine(RootDirectory, $"{safeName}_{idPrefix}{ProjectExtension}");
        var tempPath = path + ".tmp";

        var json = JsonSerializer.Serialize(project, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, overwrite: true);

        // Remove any older file for the same project ID if the project was renamed.
        foreach (var existing in FilesFor(project))
            if (!string.Equals(existing, path, StringComparison.OrdinalIgnoreCase))
                File.Delete(existing);

        return path;
    }

    public void Delete(ModProject project)
    {
        if (!Directory.Exists(RootDirectory))
        {
            return;
        }

        foreach (var file in FilesFor(project)) File.Delete(file);
    }

    private IEnumerable<string> FilesFor(ModProject project)
    {
        foreach(var file in Directory.EnumerateFiles(RootDirectory, "*" + ProjectExtension))
        {
            ModProject? stored;
            try { stored=JsonSerializer.Deserialize<ModProject>(File.ReadAllText(file),JsonOptions); }
            catch(JsonException) { continue; }
            if(stored?.Id==project.Id) yield return file;
        }
    }

    public static void ExportProjectToFile(ModProject project, string destinationPath)
    {
        var json = JsonSerializer.Serialize(project, JsonOptions);
        File.WriteAllText(destinationPath, json);
    }

    private static ModProject ReadProject(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("schemaVersion",out var version) ||
            version.GetInt32()!=ModProject.CurrentSchemaVersion || !doc.RootElement.TryGetProperty("data",out _))
            throw new InvalidDataException("Expected a supported WARNO Studio project.");
        var project = JsonSerializer.Deserialize<ModProject>(json, JsonOptions)
            ?? throw new InvalidDataException("Not a valid WARNO Studio project file.");

        if(!Guid.TryParseExact(project.Id,"N",out _) || project.Data==null || project.Sources?.Entries==null ||
           project.Scenarios?.Entries==null || project.AiLogic?.Graphs==null || string.IsNullOrWhiteSpace(project.Name))
            throw new InvalidDataException("Invalid project fields.");
        ValidateData(project.Data);
        return project;
    }

    private static void ValidateData(DataChangesLayer data)
    {
        if(data.SimpleRules==null || data.ManualLists==null || data.AdditiveOperations==null || data.NdfOverrides==null ||
           data.SimpleRules.Any(r=>r==null || r.TargetFilter==null || string.IsNullOrWhiteSpace(r.PropertyPath) || !Enum.IsDefined(r.Operation)) ||
           data.NdfOverrides.Any(o=>o==null) || data.ManualLists.Any(l=>l==null || l.ObjectNames==null || string.IsNullOrWhiteSpace(l.Name)) ||
           data.AdditiveOperations.Any(a=>a==null || !Enum.IsDefined(a.Kind)))
            throw new InvalidDataException("Invalid data layer.");
    }

    public ModProject ImportProjectFromFile(string sourcePath)
    {
        var project=ReadProject(File.ReadAllText(sourcePath));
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
        using var doc=JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("simpleRules",out _) || doc.RootElement.TryGetProperty("schemaVersion",out _))
            throw new InvalidDataException("Expected a WARNO rules profile.");
        var profile=JsonSerializer.Deserialize<DataChangesLayer>(json, JsonOptions)
            ?? throw new InvalidDataException("Not a valid WARNO Studio rules profile.");
        ValidateData(profile);
        return profile;
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "UntitledMod" : cleaned;
    }
}
