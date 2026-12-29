using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DaVinciResolveWorkflowTool.ViewModels;

public sealed class SettingsViewModel : INotifyPropertyChanged
{
    public string ProjectFolder
    {
        get;
        set => SetFolder(ref field, value);
    } = string.Empty;

    public string ArchiveFolder
    {
        get;
        set => SetFolder(ref field, value);
    } = string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetFolder(ref string folder, string value, [CallerMemberName] string? name = null)
    {
        if (folder == value) return;
        folder = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
