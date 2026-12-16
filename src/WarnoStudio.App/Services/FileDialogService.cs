using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace WarnoStudio.App.Services;

public sealed record FileFilterSpec(string Name, IReadOnlyList<string> Patterns);

public interface IFileDialogService
{
    Task<string?> PickOpenFileAsync(string title, FileFilterSpec filter);
    Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string defaultExtension, FileFilterSpec filter);
}

/// <summary>
/// Native Windows Open/Save file dialog service backed by Avalonia's TopLevel.StorageProvider.
/// </summary>
public sealed class AvaloniaFileDialogService : IFileDialogService
{
    private readonly Func<Window?> _windowProvider;

    public AvaloniaFileDialogService(Func<Window?> windowProvider)
    {
        _windowProvider = windowProvider;
    }

    public async Task<string?> PickOpenFileAsync(string title, FileFilterSpec filter)
    {
        var topLevel = TopLevel.GetTopLevel(_windowProvider());
        if (topLevel?.StorageProvider is null) return null;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(filter.Name) { Patterns = filter.Patterns },
                FilePickerFileTypes.All
            ]
        });

        return files.FirstOrDefault()?.TryGetLocalPath();
    }

    public async Task<string?> PickSaveFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        FileFilterSpec filter)
    {
        var topLevel = TopLevel.GetTopLevel(_windowProvider());
        if (topLevel?.StorageProvider is null) return null;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExtension,
            FileTypeChoices =
            [
                new FilePickerFileType(filter.Name) { Patterns = filter.Patterns },
                FilePickerFileTypes.All
            ]
        });

        return file?.TryGetLocalPath();
    }
}
