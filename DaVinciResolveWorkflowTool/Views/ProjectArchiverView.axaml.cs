using Avalonia.Platform.Storage;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using Avalonia.Controls;

namespace DaVinciResolveWorkflowTool.Views;

public partial class ProjectArchiverView : UserControl
{
    public ProjectArchiverView() => InitializeComponent();

    private async void RefreshClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.ProjectArchiverViewModel model) await model.RefreshAsync();
    }

    private void DetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProjectArchiverDataModel project })
            Cards.SelectedItem = project;
    }

    private async void FolderClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProjectArchiverDataModel project } ||
            DataContext is not ViewModels.ProjectArchiverViewModel model || !project.CanOpen) return;
        try
        {
            var directory = await System.Threading.Tasks.Task.Run(() =>
                ProjectArchiverService.OpenTarget(project));
            if (directory != null && System.Array.IndexOf(model.Projects, project) >= 0 &&
                TopLevel.GetTopLevel(this) is { } window &&
                await window.Launcher.LaunchDirectoryInfoAsync(directory)) return;
        }
        catch (System.Exception) { /* Platform launcher unavailable. */ }
        model.FolderFailed(project);
    }
}
