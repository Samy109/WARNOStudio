using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using WarnoStudio.App.ViewModels;
using WarnoStudio.App.Views;
using WarnoStudio.Core.Services;
using WarnoStudio.Warno;

namespace WarnoStudio.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var projectStore = new ProjectStore();
            var buildPlanner = new BuildPlanner();
            var locator = new WarnoLocator();
            var scanner = new ModScanner();

            desktop.MainWindow = new MainWindow
            {
                DataContext = new MainWindowViewModel(projectStore, buildPlanner, locator, scanner)
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
