using Avalonia.Controls;
using Avalonia.Interactivity;
using WarnoStudio.App.ViewModels;

namespace WarnoStudio.App.Views;

public partial class StudioView : UserControl
{
    public StudioView()
    {
        InitializeComponent();
    }

    private async void OnCopyBuildLog(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not StudioViewModel vm) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        await clipboard.SetTextAsync(string.Join(Environment.NewLine, vm.BuildLogs));
        vm.StatusMessage = $"Copied {vm.BuildLogs.Count} log line(s) to the clipboard.";
    }
}
