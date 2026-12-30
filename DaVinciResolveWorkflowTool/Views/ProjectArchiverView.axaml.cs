using System;
using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using Avalonia.Controls;

namespace DaVinciResolveWorkflowTool.Views;

public partial class ProjectArchiverView : UserControl
{
    private ProjectArchiverDataModel? scrollAnchorProject;
    private bool previousNamingVisible;
    private double previousSharedY, previousSharedHeight, previousScrollY;

    public ProjectArchiverView()
    {
        InitializeComponent();
        LayoutUpdated += PreserveSharedSettingsPosition;
        Unloaded += (_, _) => scrollAnchorProject = null;
    }

    private void PreserveSharedSettingsPosition(object? sender, EventArgs e)
    {
        var scroll = this.FindControl<ScrollViewer>("ArchiveSettingsPanel");
        var shared = this.FindControl<StackPanel>("SharedProjectSettingsPanel");
        if (DataContext is not ViewModels.ProjectArchiverViewModel model || model.SelectedProject == null ||
            scroll is not { IsEffectivelyVisible: true } || shared is not { IsEffectivelyVisible: true } ||
            shared.TranslatePoint(new Point(0, 0), scroll) is not Point position)
        {
            scrollAnchorProject = null;
            return;
        }

        var namingVisible = model.ShowNamingSettings;
        // Only compensate content inserted or removed above the visible shared section.
        // Leave ordinary scrolling, resizing, and switching to another project untouched.
        var sameProject = ReferenceEquals(scrollAnchorProject, model.SelectedProject);
        var wasVisible = previousSharedY < scroll.Viewport.Height && previousSharedY + previousSharedHeight > 0;
        if (sameProject && previousNamingVisible != namingVisible && previousScrollY > 0 && wasVisible)
        {
            var targetY = Math.Clamp(scroll.Offset.Y + position.Y - previousSharedY, 0,
                Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            scroll.Offset = new Vector(scroll.Offset.X, targetY);
        }

        scrollAnchorProject = model.SelectedProject;
        previousNamingVisible = namingVisible;
        previousSharedY = position.Y;
        previousSharedHeight = shared.Bounds.Height;
        previousScrollY = scroll.Offset.Y;
    }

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

    private void ChangeNameClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.ChangeProjectName = !model.ChangeProjectName; }

    private void ProxyClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.IncludeProxy = !model.IncludeProxy; }

    private void CacheClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.IncludeCache = !model.IncludeCache; }

    private void OptimizedClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.IncludeOptimized = !model.IncludeOptimized; }

    private void ProxyInfoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.ProxyInfo = !model.ProxyInfo; }

    private void CacheInfoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.CacheInfo = !model.CacheInfo; }

    private void OptimizedInfoClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.OptimizedInfo = !model.OptimizedInfo; }

    private void SharedStrategyClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.ToggleSharedStrategy(); }

    private void ArchiveModeClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.ToggleArchiveMode(); }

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
