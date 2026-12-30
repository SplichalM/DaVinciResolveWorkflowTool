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
    private void ContinueClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ProjectArchiverViewModel model) model.ContinueAfterArchive();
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
