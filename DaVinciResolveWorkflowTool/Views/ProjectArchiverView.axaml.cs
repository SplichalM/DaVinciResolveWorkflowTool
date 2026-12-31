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

    private async void ArchiveResultClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.ProjectArchiverViewModel model || model.SelectedProject is not { IsArchived: true } project) return;
        try { await model.OpenArchivedResultAsync(project); }
        catch (Exception ex) { await ShowArchiveDetailsAsync("Archive result unavailable", "The archive result could not be read. Existing files were retained.", ex.Message); }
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

    private bool archiveConfirmationOpen;

    private async void ArchiveClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (archiveConfirmationOpen || DataContext is not ViewModels.ProjectArchiverViewModel model || !model.CanArchive) return;
        archiveConfirmationOpen = true;
        try
        {
            var initialSelection = model.SelectedProject;
            await model.RecheckArchiveCapacityAsync();
            if (!ReferenceEquals(initialSelection, model.SelectedProject)) return;
            if (model.ArchiveCapacityBlocked) { await FlashCapacityGaugeAsync(); return; }
            var confirmation = await model.GetArchiveConfirmationAsync();
            if (confirmation == null || !ReferenceEquals(initialSelection, model.SelectedProject) || TopLevel.GetTopLevel(this) is not Window parent) return;
            if (!await CreateArchiveConfirmationDialog(confirmation).ShowDialog<bool>(parent)) return;
            await model.RecheckArchiveCapacityAsync();
            if (model.ArchiveCapacityBlocked) { await FlashCapacityGaugeAsync(); return; }
            if (!ReferenceEquals(initialSelection, model.SelectedProject) || (await model.GetArchiveConfirmationAsync())?.Signature != confirmation.Signature)
            {
                await ShowArchiveDetailsAsync("Archive settings changed", "Review the updated settings and try again. No archive was started.", "The selected projects, destinations or options changed after confirmation.", severe: false);
                return;
            }
            await model.ArchiveProjectAsync(ConfirmLibrarySwitchAsync, ShowArchiveErrorAsync, ChooseRecoveryAsync, confirmedRequest: confirmation.Signature);
        }
        catch (Exception ex)
        {
            await ShowArchiveDetailsAsync("Archive request interrupted", "Review the details, refresh and retry if appropriate.", ex.Message);
        }
        finally { archiveConfirmationOpen = false; }
    }

    internal static Window CreateArchiveConfirmationDialog(ViewModels.ProjectArchiverViewModel.ArchiveConfirmation confirmation)
    {
        var dialog = new Window
        {
            Title = "Confirm Archive", Width = 760, Height = 645, MinWidth = 480, MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        var start = new Button { Content = "Start", Classes = { "primary" } };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), RowSpacing = 16, Margin = new Thickness(18) };
        layout.Children.Add(new TextBlock { Text = "Archive Settings", FontSize = 23, FontWeight = Avalonia.Media.FontWeight.SemiBold });
        var content = new StackPanel { Spacing = 11 };
        Border Divider()
        {
            var divider = new Border { Height = 1, Margin = new Thickness(0, 3) };
            if (Application.Current?.TryFindResource("PanelDividerBrush", out var brush) == true && brush is Avalonia.Media.IBrush dividerBrush)
                divider.Background = dividerBrush;
            else divider.Background = Avalonia.Media.Brush.Parse("#333438");
            return divider;
        }
        string[] titles = ["Project Selection", "Folders", "Archive Options"];
        for (int i = 0; i < confirmation.Sections.Length; i++)
        {
            var section = confirmation.Sections[i];
            if (content.Children.Count > 0) content.Children.Add(Divider());
            var rows = new StackPanel { Spacing = 5 };
            rows.Children.Add(new TextBlock { Text = titles[i], FontWeight = Avalonia.Media.FontWeight.SemiBold,
                Foreground = Avalonia.Media.Brush.Parse("#DF5140"), Margin = new Thickness(0, 0, 0, 3) });
            foreach (var (label, value) in section)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("135,*"), ColumnSpacing = 10 };
                row.Children.Add(new TextBlock { Text = label, Classes = { "muted" }, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
                var data = new TextBlock { Text = value, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                Grid.SetColumn(data, 1); row.Children.Add(data); rows.Children.Add(row);
            }
            content.Children.Add(rows);
        }
        content.Children.Add(Divider());
        var warning = new TextBlock { Text = confirmation.Warning, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Foreground = confirmation.Move ? Avalonia.Media.Brush.Parse("#DF5140") : Avalonia.Media.Brush.Parse("#DEDEE0") };
        var warningPanel = new Border { Classes = { "panel" }, Padding = new Thickness(12, 9), Child = warning };
        Grid.SetRow(warningPanel, 2); layout.Children.Add(warningPanel);
        var scroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        Grid.SetRow(scroll, 1); layout.Children.Add(scroll);
        var buttons = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Spacing = 8, Children = { cancel, start } };
        Grid.SetRow(buttons, 3); layout.Children.Add(buttons); dialog.Content = layout;
        cancel.Click += (_, _) => dialog.Close(false);
        start.Click += (_, _) => dialog.Close(true);
        return dialog;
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
        ShowArchiveDetailsAsync("Archive failed", "Archive stopped. Review the details below.", details);

    private async System.Threading.Tasks.Task ShowArchiveDetailsAsync(string title, string summary, string details, bool severe = true)
    {
        if (TopLevel.GetTopLevel(this) is not Window parent) return;
        await CreateArchiveDetailsDialog(title, summary, details, severe).ShowDialog(parent);
    }

    internal static Window CreateArchiveDetailsDialog(string title, string summary, string details, bool severe = true)
    {
        var dialog = new Window
        {
            Title = title, Width = 560, Height = details.Length > 350 ? 420 : 235, MinWidth = 420, MinHeight = 210,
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
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            Foreground = Avalonia.Media.Brush.Parse(severe ? "#DF5140" : "#DEDEE0")
        });
        Grid.SetRow(text, 1); layout.Children.Add(text);
        Grid.SetRow(close, 2); layout.Children.Add(close);
        dialog.Content = layout;
        close.Click += (_, _) => dialog.Close();
        return dialog;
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
