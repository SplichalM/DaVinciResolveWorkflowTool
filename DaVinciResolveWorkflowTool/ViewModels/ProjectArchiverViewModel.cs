using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.Features.Settings.Services;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.ViewModels;

public sealed class ProjectArchiverViewModel(SettingsService? settings = null, Func<string, CancellationToken, long?>? measure = null) : INotifyPropertyChanged
{
    private CancellationTokenSource? active;
    public bool Archived { get; private set; }
    public bool ActiveMode => !Archived;
    public async Task SetModeAsync(bool archived)
    {
        if (Archived == archived) return;
        Archived = archived;
        PropertyChanged?.Invoke(this, new(nameof(Archived)));
        PropertyChanged?.Invoke(this, new(nameof(ActiveMode)));
        await RefreshAsync();
    }
    private readonly System.Collections.Generic.Dictionary<(string Folder, string Id), int> thumbnailSelections = new();
    private static (string Folder, string Id) ThumbnailKey(Project project) =>
        (OperatingSystem.IsWindows() ? project.ProjectFileFolder.ToUpperInvariant() : project.ProjectFileFolder, project.Id);
    public event PropertyChangedEventHandler? PropertyChanged;
    public DiskCapacity Capacity
    {
        get;
        private set
        {
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Capacity)));
        }
    } = DiskCapacity.Loading;

    public bool ProjectFolderMissing { get; private set; }

    public string Status { get; private set; } = "";
    public Project[] Projects { get; private set; } = [];
    private Project? selected;
    public Project? SelectedProject
    {
        get => selected;
        set
        {
            if (!ReferenceEquals(selected, value)) ShowPanel(value, false);
        }
    }

    public bool HasSelection => selected != null;
    public bool ShowDetails => selected?.DetailsActive == true;
    public bool ShowArchiveSettings => HasSelection && !ShowDetails;

    public void SelectCard(Project project) => ShowPanel(project, false);
    public void ClosePanel() => ShowPanel(null, false);

    public void ToggleDetails(Project project)
    {
        if (ReferenceEquals(selected, project) && ShowDetails) ClosePanel();
        else ShowPanel(project, true);
    }

    private void ShowPanel(Project? project, bool details)
    {
        if (selected != null) selected.DetailsActive = false;
        selected = project;
        if (selected != null) selected.DetailsActive = details;
        PropertyChanged?.Invoke(this, new(nameof(SelectedProject)));
        PropertyChanged?.Invoke(this, new(nameof(HasSelection)));
        PropertyChanged?.Invoke(this, new(nameof(ShowDetails)));
        PropertyChanged?.Invoke(this, new(nameof(ShowArchiveSettings)));
    }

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
            1 => projects.OrderBy(p => p.Name, names),
            2 => projects.OrderByDescending(p => p.Name, names),
            _ => projects.OrderBy(p => p.NameDate == null).ThenBy(p => p.NameDate)
                .ThenBy(p => p.Name, names)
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
        ClosePanel();
        foreach (var project in Projects)
        {
            if (!string.IsNullOrEmpty(project.ProjectFileFolder))
                thumbnailSelections[ThumbnailKey(project)] = project.SelectedThumbnailIndex;
            project.DisposeThumbnails();
        }
        Projects = [];
        ProjectFolderMissing = false;
        Capacity = DiskCapacity.Loading;
        Status = "Loading saved projects…";
        PropertyChanged?.Invoke(this, new(null));
        try
        {
            var archiveMode = Archived;
            var work = await Task.Run(() => archiveMode ? settings?.ArchiveFolder ?? "" : settings?.ProjectFolder ?? "");
            if (token.IsCancellationRequested) return;
            var volume = await Task.Run(() => ProjectVolume.Read(work));
            if (token.IsCancellationRequested) return;
            var folderExists = await Task.Run(() => System.IO.Path.IsPathFullyQualified(work) &&
                System.IO.Directory.Exists(work));
            if (token.IsCancellationRequested) return;
            Capacity = volume.Capacity;
            ProjectFolderMissing = !archiveMode && !folderExists;
            PropertyChanged?.Invoke(this, new(nameof(ProjectFolderMissing)));
            var result = await Task.Run(() => archiveMode ? ArchivedProjects.Scan(work, token) : new ProjectArchiverService().Scan(
                settings?.ResolveProjectFilesFolder ?? "", work, token));
            if (token.IsCancellationRequested)
            {
                foreach (var project in result.Projects) project.DisposeThumbnails();
                return;
            }
            ProjectFolderMissing = !archiveMode && !System.IO.Directory.Exists(work);
            foreach (var project in result.Projects)
                if (!string.IsNullOrEmpty(project.ProjectFileFolder) &&
                    thumbnailSelections.TryGetValue(ThumbnailKey(project), out var index))
                    project.RestoreThumbnail(index);
            Projects = Sort(result.Projects, SortIndex);
            Status = Projects.Length switch
            {
                0 => archiveMode ? "No archived projects found." : "No matching projects.",
                1 => archiveMode ? "1 Archived Project" : "1 Project Available to Archive",
                _ => archiveMode ? $"{Projects.Length} Archived Projects" : $"{Projects.Length} Projects Available to Archive"
            };
            if (result.Warnings > 0) Status += $" · Skipped or incomplete entries: {result.Warnings}";
            PropertyChanged?.Invoke(this, new(null));

            bool incomplete = result.Warnings > 0 || Projects.Any(p => p.Roots.Length != 1);
            long sum = 0;
            foreach (var group in ProjectArchiverService.SizeGroups(result.Projects))
            {
                var bytes = await Task.Run(() => volume.HasNestedMount(group.Key)
                    ? null : (measure ?? ProjectArchiverService.Measure)(group.Key, token));
                if (token.IsCancellationRequested) return;
                foreach (var project in group) project.SetSize(bytes);
                if (bytes is long size && size <= long.MaxValue - sum) sum += size;
                else incomplete = true;
                Capacity = volume.Capacity with { Projects = sum, Incomplete = incomplete };
            }
            if (token.IsCancellationRequested) return;
            Capacity = Capacity with { Pending = false, Incomplete = incomplete };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            Capacity = Capacity with { Pending = false, Incomplete = true };
            Status = Archived ? "Cannot load archives. Check Archive Folder in Settings." : "Cannot load projects. Check Project Folder and Resolve Projects in Settings.";
            PropertyChanged?.Invoke(this, new(nameof(Status)));
        }
        finally
        {
            if (active == request) active = null;
        }
    }
}
