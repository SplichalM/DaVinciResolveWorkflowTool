using System;
using System.Linq;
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

    private bool flashingCapacity;
    private async void BlockedArchivePressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not ViewModels.ProjectArchiverViewModel model || !model.ArchiveCapacityBlocked ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        await FlashCapacityGaugeAsync();
    }

    internal async System.Threading.Tasks.Task FlashCapacityGaugeAsync()
    {
        // The actual Archive Project button remains disabled. The transparent overlay
        // only provides brief feedback; it cannot start an archive or change selection.
        if (flashingCapacity || this.FindControl<Viewbox>("ArchiveCapacityGauge") is not { } gauge) return;
        flashingCapacity = true;
        try
        {
            gauge.Opacity = 0.28;
            await System.Threading.Tasks.Task.Delay(220);
            gauge.Opacity = 1;
        }
        finally { gauge.Opacity = 1; flashingCapacity = false; }
    }

    private async void RecheckSpaceClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) await model.RecheckArchiveCapacityAsync(); }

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

    private void CancelArchiveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    { if (DataContext is ViewModels.ProjectArchiverViewModel model) model.CancelArchive(); }

    private async void ArchiveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.ProjectArchiverViewModel model || !model.CanArchive) return;
        var initialSelection = model.SelectedProject;
        await model.RecheckArchiveCapacityAsync();
        if (!ReferenceEquals(initialSelection, model.SelectedProject)) return;
        if (model.ArchiveCapacityBlocked) { await FlashCapacityGaugeAsync(); return; }
        if (!model.CanArchive) return;
        if (model.MoveArchive)
        {
            if (TopLevel.GetTopLevel(this) is not Window parent) return;
            var selected = model.SelectedProject;
            var projects = model.ShowSharedProjectSettings ? model.SelectedSharedProjects : new[] { selected! };
            var retainSharedFolder = model.ShowSharedRetentionWarning;
            var selectedIds = projects.Select(p => p.Id).ToArray();
            var dialog = new Window
            {
                Title = "Confirm Move",
                Width = 430,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            var cancel = new Button { Content = "Cancel", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
            var confirm = new Button { Content = "Continue", Classes = { "primary" } };
            var retained = projects.SelectMany(ArchiveFileTransfer.RetainedWorkingMedia).Distinct().ToArray();
            var warning = retained.Length == 0 ? "" : "\n\nWarning: " + string.Join(" and ", retained) +
                " are configured outside the project folder and will not be deleted.";
            var scope = retainSharedFolder
                ? "The entire shared working folder will be retained because other projects still use it."
                : "The working folder may be removed only after all dependencies and archive files are verified.";
            var message = new TextBlock { Text = $"Move {model.PlannedArchiveName}?\n\nProjects: {string.Join(", ", projects.Select(p => p.Name))}\nSource: {selected?.Roots[0]}\n\n{scope} External source files, proxy media, render cache, optimized media and gallery are retained." + warning,
                TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            dialog.Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(18), Spacing = 16,
                Children = { message, new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Spacing = 8, Children = { cancel, confirm } } }
            };
            cancel.Click += (_, _) => dialog.Close(false);
            confirm.Click += (_, _) => dialog.Close(true);
            if (!await dialog.ShowDialog<bool>(parent) || !ReferenceEquals(selected, model.SelectedProject) || !model.MoveArchive ||
                !selectedIds.SequenceEqual((model.ShowSharedProjectSettings ? model.SelectedSharedProjects : new[] { model.SelectedProject! }).Select(p => p.Id))) return;
        }
        await model.ArchiveProjectAsync(ConfirmLibrarySwitchAsync, ShowArchiveErrorAsync, ChooseRecoveryAsync);
    }

    private async System.Threading.Tasks.Task<ArchiveRecoveryChoice> ChooseRecoveryAsync(ArchiveRecovery recovery, bool canResume)
    {
        if (TopLevel.GetTopLevel(this) is not Window parent) return ArchiveRecoveryChoice.Cancel;
        var dialog = new Window
        {
            Title = "Interrupted Archive", Width = 780, Height = 500, MinWidth = 480, MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = new Button { Content = "Cancel" };
        var start = new Button { Content = recovery.Unsafe ? "Reviewed – Start New" : "Start New", IsEnabled = !recovery.NativeSessionStillRunning };
        var resume = new Button { Content = "Resume verified copy", IsVisible = canResume, Classes = { "primary" } };
        var details = new TextBox { Text = recovery.Details, IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        ScrollViewer.SetVerticalScrollBarVisibility(details, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12, Margin = new Thickness(18) };
        layout.Children.Add(new TextBlock
        {
            Text = recovery.Unsafe
                ? "The previous operation may have changed Resolve or source data. Save and restart Resolve, inspect the original projects and archive paths below, and start a fresh operation only after confirming the prior action has stopped. No old files will be removed automatically."
                : "An archive was interrupted. Resume rechecks the library, project, source and copied files. Start New keeps the incomplete archive untouched. Cancel leaves everything as is.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        });
        Grid.SetRow(details, 1); layout.Children.Add(details);
        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Spacing = 8, Children = { cancel, start, resume } };
        Grid.SetRow(buttons, 2); layout.Children.Add(buttons); dialog.Content = layout;
        cancel.Click += (_, _) => dialog.Close(ArchiveRecoveryChoice.Cancel);
        start.Click += (_, _) => dialog.Close(ArchiveRecoveryChoice.StartNew);
        resume.Click += (_, _) => dialog.Close(ArchiveRecoveryChoice.Resume);
        return await dialog.ShowDialog<ArchiveRecoveryChoice>(parent);
    }

    private System.Threading.Tasks.Task ShowArchiveErrorAsync(string details) =>
        ShowArchiveDetailsAsync("Archive verification failed",
            "The archive could not be completed or verified. Review the details below; any incomplete copy is kept for inspection.", details);

    private async System.Threading.Tasks.Task ShowArchiveDetailsAsync(string title, string summary, string details)
    {
        if (TopLevel.GetTopLevel(this) is not Window parent) return;
        var dialog = new Window
        {
            Title = title, Width = 780, Height = 470, MinWidth = 420, MinHeight = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var close = new Button { Content = "Close", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var text = new TextBox
        {
            Text = details, IsReadOnly = true, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontFamily = Avalonia.Media.FontFamily.Default
        };
        ScrollViewer.SetVerticalScrollBarVisibility(text, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12, Margin = new Thickness(18) };
        layout.Children.Add(new TextBlock
        {
            Text = summary,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        });
        Grid.SetRow(text, 1); layout.Children.Add(text);
        Grid.SetRow(close, 2); layout.Children.Add(close);
        dialog.Content = layout;
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(parent);
    }

    private async System.Threading.Tasks.Task<bool> ConfirmLibrarySwitchAsync(
        Infrastructure.ResolveAdapter.ResolveLibrarySwitch change)
    {
        if (TopLevel.GetTopLevel(this) is not Window parent) return false;
        var dialog = new Window
        {
            Title = "Switch Project Library", Width = 430, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right };
        var proceed = new Button { Content = "Continue", Classes = { "primary" } };
        var message = new TextBlock
        {
            Text = $"The active Resolve project library must be switched before continuing.\n\nCurrent: {change.Current}\nRequired: {change.Required}\n\nSave and close any open project in DaVinci Resolve first. Then click Continue to switch libraries and start archiving, or Cancel to stop the operation.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(18), Spacing = 16,
            Children = { message, new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Spacing = 8, Children = { cancel, proceed } } }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        proceed.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(parent);
    }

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
