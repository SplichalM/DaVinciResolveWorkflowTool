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
}
