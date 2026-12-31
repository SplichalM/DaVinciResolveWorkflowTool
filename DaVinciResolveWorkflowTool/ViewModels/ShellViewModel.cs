using DaVinciResolveWorkflowTool.Features.Settings.Services;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DaVinciResolveWorkflowTool.ViewModels;

public sealed class ShellViewModel(SettingsService? service = null) : INotifyPropertyChanged
{
    private int selectedIndex;
    public ProjectStarterViewModel ProjectStarter { get; } = new();
    public ProjectArchiverViewModel ProjectArchiver { get; } = new(service);
    public SettingsViewModel Settings { get; } = new(service);

    public int SelectedIndex
    {
        get => selectedIndex;
        set
        {
            if (value is < 0 or > 2 || value == selectedIndex || ProjectArchiver.ShowArchiveScreen) return;
            selectedIndex = value;
            if (value == 1) _ = ProjectArchiver.EnterArchiverAsync(() => SelectedIndex == 1);
            else ProjectArchiver.Cancel();
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
