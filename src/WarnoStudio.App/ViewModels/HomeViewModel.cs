using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Warno;

namespace WarnoStudio.App.ViewModels;

public sealed partial class HomeViewModel : ObservableObject
{
    private readonly ProjectStore _projectStore;
    private readonly WarnoLocator _locator;
    private readonly ModScanner _scanner;
    private readonly Action<ModProject, StudioSection> _openProject;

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

    public HomeViewModel(
        ProjectStore projectStore,
        WarnoLocator locator,
        ModScanner scanner,
        Action<ModProject, StudioSection> openProject)
    {
        _projectStore = projectStore;
        _locator = locator;
        _scanner = scanner;
        _openProject = openProject;

        RefreshEnvironment();
        ReloadProjects();
    }

    public void ReloadProjects()
    {
        Projects.Clear();
        foreach (var project in _projectStore.LoadAll())
        {
            Projects.Add(project);
        }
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
        WarnoStatusTitle = "WARNO Detected";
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
            WarnoStatusTitle = "WARNO Set Manually";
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
}
