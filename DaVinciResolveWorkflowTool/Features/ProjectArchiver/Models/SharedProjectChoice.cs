using System.ComponentModel;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

public sealed class SharedProjectChoice(ProjectArchiverDataModel project) : INotifyPropertyChanged
{
    public ProjectArchiverDataModel Project { get; } = project;
    public string Name => Project.Name;
    public bool IsSelected
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
        }
    } = true;
    public event PropertyChangedEventHandler? PropertyChanged;
}