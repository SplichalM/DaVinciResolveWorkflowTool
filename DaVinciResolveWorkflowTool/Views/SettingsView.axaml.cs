using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Views;

public partial class SettingsView : UserControl
{
    public SettingsView() => InitializeComponent();

    private async void BrowseProjectFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel settings && await PickFolderAsync("Select project folder") is string path)
            settings.ProjectFolder = path;
    }

    private async void BrowseResolveProjectFilesFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel settings &&
            await PickFolderAsync("Select Resolve project files folder") is string path)
            settings.ResolveProjectFilesFolder = path;
    }

    private async void BrowseArchiveFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel settings && await PickFolderAsync("Select archive folder") is string path)
            settings.ArchiveFolder = path;
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is not { CanPickFolder: true }) return null;

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        if (folders.Count == 0) return null;
        using var folder = folders[0];
        return folder.TryGetLocalPath();
    }
}
