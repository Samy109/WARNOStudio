using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WarnoStudio.App.Services;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Warno;

namespace WarnoStudio.App.ViewModels;

public sealed partial class HomeViewModel : ObservableObject
{
    private static readonly FileFilterSpec ProjectFilter = new("WARNO Studio Project (*.warnoproject.json)", ["*.warnoproject.json", "*.json"]);

    private readonly ProjectStore _projectStore;
    private readonly WarnoLocator _locator;
    private readonly ModScanner _scanner;
    private readonly IFileDialogService _dialogs;
    private readonly ModMaintenanceService _maintenance = new();
    private readonly ModBuilderService _builder = new();
    private readonly LegacyCombinedModImporter _legacyImporter = new();
    private readonly Action<ModProject, StudioSection> _openProject;

    [ObservableProperty]
    private string _libraryNotice = string.Empty;

    [ObservableProperty]
    private bool _isUpdatingOutdated;

    [ObservableProperty]
    private bool _isCheckingOutdated;

    [ObservableProperty]
    private double _updateProgress;

    [ObservableProperty]
    private bool _updateProgressKnown;

    public bool IsLibraryBusy => IsUpdatingOutdated || IsCheckingOutdated;

    partial void OnIsUpdatingOutdatedChanged(bool value) => OnPropertyChanged(nameof(IsLibraryBusy));
    partial void OnIsCheckingOutdatedChanged(bool value) => OnPropertyChanged(nameof(IsLibraryBusy));

    public ObservableCollection<ModpackHealthStatus> OutdatedModpacks { get; } = [];
    public ObservableCollection<SdkModStatus> OutdatedSdkMods { get; } = [];

    [ObservableProperty]
    private string _warnoStatusTitle = "Searching for WARNO...";

    [ObservableProperty]
    private string _warnoPathSummary = string.Empty;

    [ObservableProperty]
    private bool _isWarnoDetected;

    [ObservableProperty]
    private string _manualWarnoPath = string.Empty;

    public WarnoPaths? DetectedPaths { get; private set; }

    public ObservableCollection<ModProject> Projects { get; } = [];
    public ObservableCollection<InstalledMod> InstalledMods { get; } = [];
    public ObservableCollection<InstalledMod> FilteredInstalledMods { get; } = [];

    [ObservableProperty]
    private string _installedModSearch = string.Empty;

    public bool HasNoProjects => Projects.Count == 0;

    partial void OnInstalledModSearchChanged(string value) => RefilterInstalledMods();

    private void RefilterInstalledMods()
    {
        FilteredInstalledMods.Clear();
        var query = InstalledModSearch.Trim();
        foreach (var mod in InstalledMods)
            if (query.Length == 0 || mod.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                FilteredInstalledMods.Add(mod);
    }

    public HomeViewModel(
        ProjectStore projectStore,
        WarnoLocator locator,
        ModScanner scanner,
        IFileDialogService dialogs,
        Action<ModProject, StudioSection> openProject)
    {
        _projectStore = projectStore;
        _locator = locator;
        _scanner = scanner;
        _dialogs = dialogs;
        _openProject = openProject;
        InstalledMods.CollectionChanged += (_, _) => RefilterInstalledMods();
        Projects.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoProjects));

        RefreshEnvironment();
        ReloadProjects();
        WarnAboutIdClashes();
    }

    private void WarnAboutIdClashes()
    {
        if (DetectedPaths is null) return;
        try
        {
            foreach (var (active, others) in _maintenance.FindIdClashes(DetectedPaths))
                LibraryNotice = $"'{active}' is active in WARNO, but {string.Join(", ", others.Select(o => $"'{o}'"))} has the same Workshop ID, so WARNO may ask to relaunch and start the wrong mod. " +
                                "Press 'Use in WARNO' on the project you want to play; the others are moved out of WARNO's mod folder, not deleted.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only a hint */ }
    }

    public void ReloadProjects()
    {
        Projects.Clear();
        foreach (var project in _projectStore.LoadAll())
        {
            Projects.Add(project);
        }
        if(_projectStore.LoadErrors.Count>0) LibraryNotice=string.Join(Environment.NewLine,_projectStore.LoadErrors);
    }

    [RelayCommand]
    private void RefreshEnvironment()
    {
        InstalledMods.Clear();
        DetectedPaths = _locator.Locate();
        if (DetectedPaths is null)
        {
            IsWarnoDetected = false;
            WarnoStatusTitle = "WARNO not detected automatically";
            WarnoPathSummary = "Install WARNO via Steam or configure the folder path.";
            return;
        }

        IsWarnoDetected = true;
        WarnoStatusTitle = "WARNO found";
        WarnoPathSummary = DetectedPaths.WarnoRoot;
        ManualWarnoPath = DetectedPaths.WarnoRoot;

        foreach (var mod in _scanner.Scan(DetectedPaths))
        {
            InstalledMods.Add(mod);
        }
    }

    [RelayCommand]
    private void SetManualWarnoFolder()
    {
        if (string.IsNullOrWhiteSpace(ManualWarnoPath)) return;
        try
        {
            DetectedPaths = _locator.FromWarnoRoot(ManualWarnoPath);
            IsWarnoDetected = true;
            WarnoStatusTitle = "WARNO folder set";
            WarnoPathSummary = DetectedPaths.WarnoRoot;
            InstalledMods.Clear();
            foreach (var mod in _scanner.Scan(DetectedPaths))
            {
                InstalledMods.Add(mod);
            }
        }
        catch (Exception ex)
        {
            IsWarnoDetected = false;
            DetectedPaths=null;
            InstalledMods.Clear();
            WarnoStatusTitle = "Invalid WARNO folder";
            WarnoPathSummary = ex.Message;
        }
    }

    [RelayCommand]
    private void NewModProject()
    {
        var project = new ModProject
        {
            Name = $"New WARNO Mod {Projects.Count + 1}",
            Description = "Unified WARNO mod project"
        };
        _projectStore.Save(project);
        _openProject(project, StudioSection.Data);
    }

    [RelayCommand]
    private void QuickCombine()
    {
        var project = new ModProject
        {
            Name = $"Combined Modpack {Projects.Count + 1}",
            Description = "Multi-mod combination built in WARNO Studio"
        };
        _projectStore.Save(project);
        _openProject(project, StudioSection.Sources);
    }

    [RelayCommand]
    private void OpenExistingProject(ModProject? project)
    {
        if (project is null) return;
        _openProject(project, StudioSection.Data);
    }

    [RelayCommand]
    private void DeleteProject(ModProject? project)
    {
        if (project is null) return;
        _projectStore.Delete(project);
        Projects.Remove(project);
    }

    [RelayCommand]
    private void ActivateBuiltMod(ModProject? project)
    {
        if (project is null || DetectedPaths is null) return;
        try
        {
            var notes = new List<string>();
            _maintenance.ActivateBuiltMod(DetectedPaths, project, notes.Add);
            LibraryNotice = string.Join(Environment.NewLine, notes);
        }
        catch (Exception ex)
        {
            LibraryNotice = $"Could not activate '{project.Name}': {ex.Message}";
        }
    }

    [RelayCommand]
    private void DeleteBuiltMod(ModProject? project)
    {
        if (project is null || DetectedPaths is null) return;
        try
        {
            var notes = new List<string>();
            _maintenance.DeleteBuiltMod(DetectedPaths, project, notes.Add);
            LibraryNotice = notes.Count == 0
                ? $"No built files found in WARNO for '{project.Name}'."
                : $"Cleaned built mod '{project.Name}' from WARNO ({notes.Count} step(s)).";
        }
        catch (Exception ex)
        {
            LibraryNotice = $"Delete built mod failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task FindOutdatedModpacksAsync()
    {
        if (IsCheckingOutdated || IsUpdatingOutdated) return;
        OutdatedModpacks.Clear();
        if (DetectedPaths is null)
        {
            LibraryNotice = "WARNO installation not detected.";
            return;
        }

        OutdatedSdkMods.Clear();
        IsCheckingOutdated = true;
        LibraryNotice = "Checking modpacks and SDK mods against the installed WARNO...";
        IReadOnlyList<ModpackHealthStatus> statuses;
        try
        {
            var paths = DetectedPaths;
            var projects = Projects.ToList();
            var (checkedStatuses, sdkMods) = await Task.Run(() =>
                (_maintenance.CheckAll(paths, projects).ToList(), _maintenance.FindOutdatedSdkMods(paths).ToList()));
            statuses = checkedStatuses;
            foreach (var st in statuses.Where(s => s.IsOutdated))
            {
                OutdatedModpacks.Add(st);
            }
            foreach (var mod in sdkMods)
            {
                OutdatedSdkMods.Add(mod);
            }
        }
        catch (Exception ex)
        {
            LibraryNotice = $"Check failed: {ex.Message}";
            return;
        }
        finally
        {
            IsCheckingOutdated = false;
        }

        var found = new List<string>();
        if (OutdatedModpacks.Count > 0) found.Add($"{OutdatedModpacks.Count} modpack(s): {string.Join(", ", OutdatedModpacks.Select(m => m.Project.Name))}");
        if (OutdatedSdkMods.Count > 0) found.Add($"{OutdatedSdkMods.Count} SDK mod(s) in WARNO\\Mods: {string.Join(", ", OutdatedSdkMods.Select(m => m.Name))}");
        LibraryNotice = found.Count == 0
            ? $"Everything is up to date with WARNO ({statuses.Count(s => s.IsBuilt)} built modpack(s) checked)."
            : $"Outdated: {string.Join("; ", found)}. Click 'Update Outdated' to update them.";
    }

    [RelayCommand]
    private async Task UpdateOutdatedModpacksAsync()
    {
        if (DetectedPaths is null || IsUpdatingOutdated) return;
        if (OutdatedModpacks.Count == 0 && OutdatedSdkMods.Count == 0)
        {
            await FindOutdatedModpacksAsync();
            if (OutdatedModpacks.Count == 0 && OutdatedSdkMods.Count == 0) return;
        }

        IsUpdatingOutdated = true;
        var updated = 0;
        var failed = 0;
        var targets = OutdatedModpacks.ToList();
        var sdkTargets = OutdatedSdkMods.ToList();
        var totalSteps = Math.Max(1, targets.Count + sdkTargets.Count);
        UpdateProgress = 0;
        UpdateProgressKnown = true;
        var log=new List<string>();
        var failures=new List<string>();

        try
        {
            // SDK mods first: a modpack may use one as a source.
            foreach (var mod in sdkTargets)
            {
                LibraryNotice = $"Updating '{mod.Name}' to the current WARNO ({updated + failed + 1} of {totalSteps})...";
                try
                {
                    var paths = DetectedPaths;
                    await Task.Run(() => _maintenance.UpdateSdkModAsync(paths, mod, log.Add));
                    updated++;
                }
                catch (Exception ex)
                {
                    failed++;
                    log.Add($"{mod.Name}: {ex.Message}");
                    failures.Add($"{mod.Name}: {ex.Message}");
                    LibraryNotice = $"Failed updating '{mod.Name}': {ex.Message}";
                }
                UpdateProgress = (double)(updated + failed) / totalSteps;
            }

            foreach (var status in targets)
            {
                LibraryNotice = $"Updating '{status.Project.Name}' ({updated + failed + 1} of {totalSteps})...";
                try
                {
                    var paths = DetectedPaths;
                    var done = updated + failed;
                    await Task.Run(() => _builder.BuildAndActivateAsync(paths, status.Project, log.Add, activate:false,
                        progress: p => Avalonia.Threading.Dispatcher.UIThread.Post(() => UpdateProgress = (done + p) / totalSteps)));
                    updated++;
                }
                catch (Exception ex)
                {
                    failed++;
                    log.Add($"{status.Project.Name}: {ex.Message}");
                    failures.Add($"{status.Project.Name}: {ex.Message}");
                    LibraryNotice = $"Failed updating '{status.Project.Name}': {ex.Message}";
                }
                UpdateProgress = (double)(updated + failed) / totalSteps;
            }

            UpdateProgress = 1;
            IsUpdatingOutdated = false;
            await FindOutdatedModpacksAsync();
            var logPath=Path.Combine(Path.GetTempPath(),$"WarnoStudio-update-{Guid.NewGuid():N}.log");
            await File.WriteAllLinesAsync(logPath,log);
            LibraryNotice = failed == 0
                ? $"Updated {updated} mod(s). Backups of updated SDK mods are in Documents\\WARNO Studio\\Backups. Log: {logPath}"
                : $"Updated {updated} mod(s); {failed} failed: {string.Join(" | ", failures)}. Log: {logPath}";
        }
        finally
        {
            IsUpdatingOutdated = false;
            UpdateProgressKnown = false;
        }
    }

    [RelayCommand]
    private void ImportLegacyCombinedMods()
    {
        if (DetectedPaths is null)
        {
            LibraryNotice = "WARNO installation not detected.";
            return;
        }

        var found = _legacyImporter.Discover(DetectedPaths, InstalledMods);
        if (found.Count == 0)
        {
            LibraryNotice = "No legacy WARNOUltiMod / UltiAI MODerator combined mods found on disk.";
            return;
        }

        var imported = 0;
        foreach (var rec in found)
        {
            if (Projects.Any(p => p.Name.Equals(rec.ModName, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var project = _legacyImporter.ToModProject(rec);
            _projectStore.Save(project);
            imported++;
        }

        ReloadProjects();
        LibraryNotice = imported == 0
            ? $"All {found.Count} legacy combined mod(s) are already in your WARNO Studio Library."
            : $"Imported {imported} legacy combined mod(s) with priority order preserved.";
    }

    [RelayCommand]
    private async Task ImportProjectAsync()
    {
        var path = await _dialogs.PickOpenFileAsync("Import WARNO Studio Project", ProjectFilter);
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            var imported = _projectStore.ImportProjectFromFile(path);
            ReloadProjects();
            LibraryNotice = $"Imported project '{imported.Name}'.";
        }
        catch (Exception ex)
        {
            LibraryNotice = $"Import failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportProjectAsync(ModProject? project)
    {
        if (project is null) return;
        var suggested = $"{project.Name}.warnoproject.json";
        var path = await _dialogs.PickSaveFileAsync("Export WARNO Studio Project", suggested, "warnoproject.json", ProjectFilter);
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            ProjectStore.ExportProjectToFile(project, path);
            LibraryNotice = $"Exported '{project.Name}' to {Path.GetFileName(path)}.";
        }
        catch (Exception ex)
        {
            LibraryNotice = $"Export failed: {ex.Message}";
        }
    }
}
