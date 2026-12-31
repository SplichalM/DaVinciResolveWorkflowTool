using Avalonia.Controls;
using Avalonia.Interactivity;
using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Views;

public partial class ArchiveProgressPanel : UserControl
{
    public ArchiveProgressPanel() => InitializeComponent();
    private void CancelClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProjectArchiverViewModel model) model.CancelArchive();
    }
    private void CloseResultClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProjectArchiverViewModel model) model.CloseArchiveResult();
    }
    private async void ResumeClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProjectArchiverViewModel model)
            await model.ContinueArchiveAsync(ConfirmLibrarySwitchAsync, ShowResumeErrorAsync);
    }

    private async void ResumeStartupClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is ProjectArchiverViewModel model) await model.ResumeStartupAsync(ConfirmLibrarySwitchAsync, ShowResumeErrorAsync); }
    private async void EndStartupClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is ProjectArchiverViewModel model) await model.EndStartupAsync(); }
    private void DismissStartupClicked(object? sender, RoutedEventArgs e)
    { if (DataContext is ProjectArchiverViewModel model) model.DismissStartupError(); }

    // Reuse the same library-switch confirmation rules as a new archive.
    private async System.Threading.Tasks.Task<bool> ConfirmLibrarySwitchAsync(Infrastructure.ResolveAdapter.ResolveLibrarySwitch change)
    {
        if (TopLevel.GetTopLevel(this) is not Window parent) return false;
        var dialog = new Window { Title = "Switch Project Library", Width = 430, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var cancel = new Button { Content = "Cancel" };
        var proceed = new Button { Content = "Continue", Classes = { "primary" } };
        dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(18), Spacing = 16,
            Children = { new TextBlock { Text = $"Current: {change.Current}\nRequired: {change.Required}\n\nSave and close any open Resolve project before continuing.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { cancel, proceed } } } };
        cancel.Click += (_, _) => dialog.Close(false);
        proceed.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(parent);
    }
    private async System.Threading.Tasks.Task ShowResumeErrorAsync(string details)
    {
        if (TopLevel.GetTopLevel(this) is not Window parent) return;
        var close = new Button { Content = "Close" };
        var dialog = new Window { Title = "Archive interrupted", Width = 600, Height = 350,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var text = new TextBox { Text = details, AcceptsReturn = true, IsReadOnly = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Avalonia.Thickness(18), RowSpacing = 8 };
        layout.Children.Add(text);Grid.SetRow(close,1);layout.Children.Add(close);dialog.Content=layout;
        close.Click += (_,_)=>dialog.Close();
        await dialog.ShowDialog(parent);
    }
    private async void ExportResultClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ProjectArchiverViewModel model || !model.CanExportArchiveResult ||
            TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            var file = await top.StorageProvider.SaveFilePickerAsync(new Avalonia.Platform.Storage.FilePickerSaveOptions
            {
                Title = "Export archive result",
                SuggestedFileName = "archive-result.json",
                DefaultExtension = "json",
                FileTypeChoices = [new Avalonia.Platform.Storage.FilePickerFileType("JSON report") { Patterns = ["*.json"] }]
            });
            if (file == null) return;
            using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await model.ExportArchiveResultAsync(stream);
        }
        catch (System.Exception ex) { model.SetArchiveExportError(ex.Message); }
    }
}
