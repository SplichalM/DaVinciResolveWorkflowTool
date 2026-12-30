using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using Avalonia.Controls;

namespace DaVinciResolveWorkflowTool.Views;

public partial class ProjectArchiverView : UserControl
{
    public ProjectArchiverView() => InitializeComponent();

    private async void ActiveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) await model.SetModeAsync(false); }
    private async void ArchivedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) await model.SetModeAsync(true); }

    private async void RefreshClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.ProjectArchiverViewModel model) await model.RefreshAsync();
    }

    private void ThumbnailMoved(object? sender, PointerEventArgs e)
    {
        if (sender is Border { DataContext: ProjectArchiverDataModel project } border)
            project.SelectThumbnail(e.GetPosition(border).X, border.Bounds.Width);
    }

    private void CardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Control source && (source is Button || source.FindAncestorOfType<Button>() != null))
            return;
        if (sender is Grid { DataContext: ProjectArchiverDataModel project } card &&
            e.GetCurrentPoint(card).Properties.IsLeftButtonPressed &&
            DataContext is ViewModels.ProjectArchiverViewModel model)
            model.SelectCard(project);
    }

    private void CloseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is ViewModels.ProjectArchiverViewModel model) model.ClosePanel();
    }

    private void CycleNamesClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.CycleNames(); }

    private void DetailsClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: ProjectArchiverDataModel project } &&
            DataContext is ViewModels.ProjectArchiverViewModel model)
            model.ToggleDetails(project);
    }

    private async void FolderClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        e.Handled = true;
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
