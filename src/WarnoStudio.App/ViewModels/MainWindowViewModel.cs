using CommunityToolkit.Mvvm.ComponentModel;
using WarnoStudio.Core.Models;
using WarnoStudio.Core.Services;
using WarnoStudio.Warno;

namespace WarnoStudio.App.ViewModels;

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly ProjectStore _projectStore;
    private readonly BuildPlanner _buildPlanner;
    private readonly ModBuilderService _modBuilder = new();
    private readonly VanillaArchive _vanillaArchive = new();

    [ObservableProperty]
    private ObservableObject _currentScreen;

    public HomeViewModel Home { get; }

    public MainWindowViewModel(
        ProjectStore projectStore,
        BuildPlanner buildPlanner,
        WarnoLocator locator,
        ModScanner scanner)
    {
        _projectStore = projectStore;
        _buildPlanner = buildPlanner;

        Home = new HomeViewModel(projectStore, locator, scanner, OpenProject);
        _currentScreen = Home;
    }

    private void OpenProject(ModProject project, StudioSection initialSection)
    {
        var studio = new StudioViewModel(
            project,
            _projectStore,
            _buildPlanner,
            _modBuilder,
            _vanillaArchive,
            Home.DetectedPaths,
            Home.InstalledMods,
            initialSection,
            ReturnHome);

        CurrentScreen = studio;
    }

    private void ReturnHome()
    {
        Home.ReloadProjects();
        CurrentScreen = Home;
    }
}
