using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.Features.Settings.Services;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.ViewModels;

public sealed class ProjectArchiverViewModel(SettingsService? settings = null) : INotifyPropertyChanged
{
    private CancellationTokenSource? active;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Status { get; private set; } = "";
    public Project[] Projects { get; private set; } = [];
    public int SortIndex
    {
        get;
        set
        {
            if (field == value || value < 0) return;
            field = value;
            Projects = Sort(Projects, value);
            PropertyChanged?.Invoke(this, new(nameof(Projects)));
        }
    }

    public static Project[] Sort(Project[] projects, int index)
    {
        var names = StringComparer.CurrentCultureIgnoreCase;
        return (index switch
        {
            1 => projects.OrderBy(p => p.DisplayName, names),
            2 => projects.OrderByDescending(p => p.DisplayName, names),
            _ => projects.OrderBy(p => p.NameDate == null).ThenBy(p => p.NameDate)
                .ThenBy(p => p.DisplayName, names)
        }).ToArray();
    }

    public void FolderFailed(Project project)
    {
        if (!Projects.Contains(project)) return;
        Status = "Unable to open the working folder. Refresh to check availability.";
        PropertyChanged?.Invoke(this, new(nameof(Status)));
    }

    public void Cancel() => active?.Cancel();

    public async Task RefreshAsync()
    {
        Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        var token = request.Token;
        Projects = [];
        Status = "Loading saved projects…";
        PropertyChanged?.Invoke(this, new(null));
        try
        {
            var result = await Task.Run(() => new ProjectArchiverService().Scan(
                settings?.ResolveProjectFilesFolder ?? "", settings?.ProjectFolder ?? "", token), token);
            token.ThrowIfCancellationRequested();
            Projects = Sort(result.Projects, SortIndex);
            Status = Projects.Length switch
            {
                0 => "No matching projects.",
                1 => "1 Project Available to Archive",
                _ => $"{Projects.Length} Projects Available to Archive"
            };
            if (result.Warnings > 0) Status += $" · Skipped or incomplete entries: {result.Warnings}";
            PropertyChanged?.Invoke(this, new(null));

            foreach (var group in ProjectArchiverService.SizeGroups(result.Projects))
            {
                var bytes = await Task.Run(() => ProjectArchiverService.Measure(group.Key, token), token);
                token.ThrowIfCancellationRequested();
                foreach (var project in group) project.SetSize(bytes);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            Status = "Cannot load projects. Check Project Folder and Resolve Projects in Settings.";
            PropertyChanged?.Invoke(this, new(nameof(Status)));
        }
        finally
        {
            if (active == request) active = null;
        }
    }
}
