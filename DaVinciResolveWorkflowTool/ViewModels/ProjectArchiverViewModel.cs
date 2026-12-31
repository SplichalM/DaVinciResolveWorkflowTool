using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using System;
using System.ComponentModel;
using System.Collections.Generic;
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
    private sealed record CatalogCache(string Work, string Library, Project[] Projects, string Status);
    private CatalogCache? activeCache;
    private CatalogCache? archiveCache;
    private static void DisposeCatalog(Project[] projects)
    { foreach (var project in projects) project.DisposeThumbnails(); }
    private void ClearCache(bool archived)
    {
        var cache = archived ? archiveCache : activeCache;
        if (cache != null) DisposeCatalog(cache.Projects);
        if (archived) archiveCache = null; else activeCache = null;
    }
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
    public bool ShowArchiveSettings => selected?.IsActive == true && !ShowDetails;
    public bool ShowRestoreSettings => selected?.IsArchived == true && !ShowDetails;
    public bool ShowTransferSettings => ShowArchiveSettings || ShowRestoreSettings;
    public string TransferSettingsTitle => ShowRestoreSettings ? "Restore Settings" : "Archive settings";
    public string TransferActionLabel => ShowRestoreSettings ? "Restore Project" : "Archive Project";
    public string TransferActionHint => ShowRestoreSettings ? "Restoring is not implemented yet" :
        ArchiveCapacityBlocked ? ArchiveUsage.CapacityWarning : "Create and verify an archive of the selected project.";
    public bool ArchiveCapacityBlocked => ShowArchiveSettings && ArchiveUsage.OverCapacity;
    public string ArchiveCapacityWarning => ArchiveCapacityBlocked ? ArchiveUsage.CapacityWarning : "";
    private CancellationTokenSource? archiveExecution;
    public bool ArchiveRunning => archiveExecution != null;
    public bool ArchiveResultVisible { get; private set; }
    public bool ShowArchiveScreen => ArchiveRunning || ArchiveResultVisible || StartupRecoveryVisible;
    public bool ShowArchiveActivity => ArchiveRunning && !ArchiveResultVisible;
    public int ArchiveCompletedPercent { get; private set; }
    public string ArchiveCompletedLabel => $"Completed {ArchiveCompletedPercent}%";
    public string ArchiveIncompleteLabel => $"Incomplete {100 - ArchiveCompletedPercent}%";
    private ArchiveProgressJournal? resultJournal;
    private ArchiveRunProgress? resultProgress;
    private StoredArchiveResult? storedResult;
    public string StoredArchiveNotice { get; private set; } = "";
    public bool HasStoredArchiveNotice => StoredArchiveNotice.Length != 0;
    private bool resultSuccess;
    private string? resultOutcome;
    private bool resultCanResume;
    public bool ArchiveExporting { get; private set; }
    public string ArchiveExportError { get; private set; } = "";
    public bool HasArchiveExportError => ArchiveExportError.Length > 0;
    public string ArchiveResultSummary => resultOutcome ?? "";
    public bool HasArchiveResultSummary => ArchiveResultVisible && !string.IsNullOrWhiteSpace(resultOutcome);
    public bool CanExportArchiveResult => ArchiveResultVisible && !ArchiveExporting && (resultJournal != null || storedResult?.Bytes != null) && resultProgress != null;
    public bool CanCloseArchiveResult => ArchiveResultVisible && !ArchiveRunning && !ArchiveExporting;
    public bool ShowResumeArchive => ArchiveResultVisible && !resultSuccess && !endInterruptedResult && storedResult == null;
    public bool CanContinueAfterArchive => CanCloseArchiveResult && ShowResumeArchive && resultCanResume && resultJournal != null &&
        (resultFromStartup || (selected is { IsActive: true } && ShowArchiveSettings));
    public string ArchiveResumeHint => !resultCanResume
        ? "Review the interrupted archive before starting again."
        : resultOutcome != null && ArchiveSpace.IsFull(new System.IO.IOException(resultOutcome))
            ? "Free up disk space, then click Continue."
            : "Resolve the issue, then click Continue.";

    public void SetArchiveExportError(string message)
    {
        ArchiveExportError = message;
        NotifyValues(nameof(ArchiveExportError), nameof(HasArchiveExportError));
    }

    public async Task ExportArchiveResultAsync(System.IO.Stream output)
    {
        if (!CanExportArchiveResult) return;
        var journal = resultJournal;
        var archived = storedResult;
        var progress = resultProgress!;
        ArchiveExporting = true;
        SetArchiveExportError("");
        NotifyRunControls();
        try
        {
            if (archived?.Bytes is byte[] bytes) await output.WriteAsync(bytes);
            else if (journal != null) await Task.Run(() => journal.ExportReport(output, progress, resultOutcome, resultSuccess));
        }
        finally { ArchiveExporting = false; NotifyRunControls(); }
    }

    private void CloseResultJournal(bool acknowledge = false)
    {
        var journal = resultJournal;
        if (journal == null) return;
        if (acknowledge && !resultSuccess) journal.AcknowledgeEndedArchive();
        else journal.Finish(resultSuccess, resultOutcome);
        journal.Dispose(); resultJournal = null;
    }

    public void CloseArchiveResult() => CloseArchiveResult(keepForResume: false);

    private void CloseArchiveResult(bool keepForResume)
    {
        if (!CanCloseArchiveResult) return;
        bool refresh = endInterruptedResult || (resultFromStartup && resultSuccess);
        try { CloseResultJournal(acknowledge: !keepForResume); }
        catch (Exception ex) { SetArchiveExportError(ex.Message); return; }
        resultProgress = null;
        storedResult = null;
        SetArchiveProgress("");
        StoredArchiveNotice = "";
        endInterruptedResult = false;
        startupCheck = null;
        ArchiveResultVisible = false;
        NotifyRunControls();
        NotifyValues(nameof(CanArchive));
        if (refresh) _ = RefreshAsync();
    }
    public async Task OpenArchivedResultAsync(Project project)
    {
        if (ShowArchiveScreen || !project.IsArchived || !project.ArchiveResultAvailable || project.Roots.Length != 1) return;
        var report = await Task.Run(() => ArchiveResultFile.Read(project.Roots[0], includeBytes: true));
        if (!ReferenceEquals(project, selected) || ShowArchiveScreen) return;
        storedResult = report;
        StoredArchiveNotice = project.ArchiveIncomplete ? "Saved result only. Current archive is incomplete or could not be verified." : "";
        resultProgress = report.Progress;
        resultSuccess = report.Completed;
        resultOutcome = report.Outcome;
        resultFromStartup = false;
        resultCanResume = false;
        endInterruptedResult = false;
        ArchiveRunName = report.Names;
        ArchiveProjectFolder = report.Source;
        ArchiveDestinationFolder = project.Roots[0];
        ArchiveCompletedPercent = report.Progress.CompletedPercent;
        SetRunProgress(report.Progress);
        SetArchiveExportError("");
        ArchiveResultVisible = true;
        NotifyRunControls();
    }

    public async Task ContinueArchiveAsync(Func<Infrastructure.ResolveAdapter.ResolveLibrarySwitch, Task<bool>>? confirmLibrarySwitch,
        Func<string, Task>? showArchiveError)
    {
        if (!CanContinueAfterArchive) return;
        // The original run remains durable until the safe recovery path acknowledges it.
        var resumedFromStartup = resultFromStartup;
        CloseArchiveResult(keepForResume: true);
        if (ArchiveResultVisible) return;
        if (resumedFromStartup)
        {
            await EnterArchiverAsync(() => true);
            if (CanResumeStartup) await ResumeStartupAsync(confirmLibrarySwitch, showArchiveError);
        }
        else await ArchiveProjectAsync(confirmLibrarySwitch, showArchiveError, resumeRequested: true);
    }

    private sealed record SavedProject(string Id, string Name, string ProjectFileFolder, string[] Roots);
    private sealed record SavedArchive(string Work, string Library, string Archive, ArchiveOptions Options, SavedProject[] Projects, string[] Group);
    private sealed record StartupInspection(ArchiveRecovery? Recovery, string? Error);
    internal Func<ArchiveProgressJournal> JournalFactory { get; set; } = ArchiveProgressJournal.OpenLocal;
    internal Func<string, Project[], Infrastructure.ResolveAdapter.IArchiveResolve> ArchiveResolveFactory { get; set; } = (library, projects) => new Infrastructure.ResolveAdapter.ResolveAdapter(library, projects);
    internal Func<Infrastructure.ResolveAdapter.IArchiveResolve, Func<Infrastructure.ResolveAdapter.ResolveLibrarySwitch, Task<bool>>?, CancellationToken, Task<bool>> PrepareArchiveLibrary { get; set; } =
        (adapter, confirm, token) => ((Infrastructure.ResolveAdapter.ResolveAdapter)adapter).PrepareArchiveLibraryAsync(confirm, token);
    internal Func<string, string, Project[]> RecoveryCatalog { get; set; } = (library, work) => new ProjectArchiverService().Scan(library, work).Projects;
    private Task<StartupInspection>? startupCheck;
    private ArchiveRecovery? startupRecovery;
    private SavedArchive? savedArchive;
    private bool endInterruptedResult, resultFromStartup;
    public bool StartupRecoveryVisible { get; private set; }
    public bool StartupRecoveryBusy { get; private set; }
    public string StartupRecoveryTitle => startupRecovery == null ? "Archive database unavailable" : "Interrupted Archive";
    public string StartupRecoveryMessage { get; private set; } = "";
    public string StartupRecoveryProjects => savedArchive == null ? "" : string.Join(", ", savedArchive.Projects.Select(p => p.Name));
    public string StartupRecoveryPaths => savedArchive == null ? "" :
        "Project Folder: " + string.Join(", ", savedArchive.Projects.SelectMany(p => p.Roots).Distinct()) + "\nArchive Folder: " + System.IO.Path.Combine(savedArchive.Archive, savedArchive.Options.FolderName);
    public bool CanResumeStartup => StartupRecoveryVisible && !StartupRecoveryBusy && startupRecovery is { Unsafe: false, NativeSessionStillRunning: false } prior &&
        savedArchive != null && (prior.Staging == null || (OperatingSystem.IsWindows() && prior.StagingIdentity != null));
    public bool CanEndStartup => StartupRecoveryVisible && !StartupRecoveryBusy && startupRecovery != null;
    public bool CanDismissStartupError => StartupRecoveryVisible && !StartupRecoveryBusy && startupRecovery == null;
    private string? startupDatabaseError;

    public void BeginStartupCheck() => startupCheck ??= Task.Run(() =>
    {
        try
        {
            using var journal = JournalFactory();
            journal.CheckIntegrity();
            return new StartupInspection(journal.Recover(prepare: false), null);
        }
        catch (Exception ex) { return new StartupInspection(null, ex.Message); }
    });

    public async Task EnterArchiverAsync(Func<bool> stillSelected)
    {
        if (ShowArchiveScreen) return;
        BeginStartupCheck();
        var inspection = await startupCheck!;
        if (!stillSelected() || ShowArchiveScreen) return;
        startupDatabaseError = inspection.Error;
        startupRecovery = inspection.Recovery;
        if (startupRecovery == null && inspection.Error == null) { await RefreshAsync(); return; }
        savedArchive = null;
        if (startupRecovery != null)
        {
            try
            {
                savedArchive = System.Text.Json.JsonSerializer.Deserialize<SavedArchive>(startupRecovery.Request);
                if (savedArchive == null || savedArchive.Options == null || savedArchive.Projects is not { Length: > 0 } || savedArchive.Group == null ||
                    savedArchive.Projects.Any(p => p.Roots is not { Length: 1 } || string.IsNullOrEmpty(p.Id) || string.IsNullOrEmpty(p.Name)) ||
                    savedArchive.Projects.Select(p => p.Id).Distinct().Count() != savedArchive.Projects.Length ||
                    savedArchive.Group.Distinct().Count() != savedArchive.Group.Length ||
                    !System.IO.Path.IsPathFullyQualified(savedArchive.Work) || !System.IO.Path.IsPathFullyQualified(savedArchive.Archive) || !System.IO.Path.IsPathFullyQualified(savedArchive.Library) ||
                    ArchiveFileTransfer.Name(savedArchive.Options.FolderName) != savedArchive.Options.FolderName)
                    throw new System.IO.IOException("Saved request is incomplete or invalid.");
            }
            catch (Exception) { savedArchive = null; }
        }
        StartupRecoveryMessage = inspection.Error != null ? inspection.Error + "\nArchive actions are blocked until the database can be checked." :
            startupRecovery!.NativeSessionStillRunning ? "Resolve may still be executing the previous request. Save and restart Resolve before recovery." :
            startupRecovery.Unsafe ? "A native or irreversible step needs manual review. Automatic continuation is blocked." :
            savedArchive == null ? "The saved request could not be verified. You can still review its result." :
            "An archive was interrupted. Verify and continue, or end the archive and review the result.";
        StartupRecoveryVisible = true;
        NotifyStartupRecovery();
        if (startupRecovery?.State == "Result") await EndStartupAsync(completed: true);
    }

    private void NotifyStartupRecovery() => NotifyValues(nameof(StartupRecoveryVisible), nameof(StartupRecoveryBusy), nameof(StartupRecoveryTitle),
        nameof(StartupRecoveryMessage), nameof(StartupRecoveryProjects), nameof(StartupRecoveryPaths), nameof(CanResumeStartup), nameof(CanEndStartup),
        nameof(CanDismissStartupError), nameof(ShowArchiveScreen), nameof(CanArchive));

    public void DismissStartupError()
    {
        if (!CanDismissStartupError) return;
        StartupRecoveryVisible = false;
        NotifyStartupRecovery();
        _ = RefreshAsync();
    }

    public async Task EndStartupAsync(bool completed = false)
    {
        if (!CanEndStartup) return;
        var prior = startupRecovery!;
        StartupRecoveryBusy = true; NotifyStartupRecovery();
        ArchiveProgressJournal? journal = null;
        try
        {
            journal = JournalFactory(); journal.CheckIntegrity();
            var progress = journal.OpenInterruptedResult(prior.Id);
            completed = completed && prior.State == "Result" && progress.Steps.All(s => s.Complete || s.Skipped || s.State == "Warning");
            resultProgress = progress.AsResult(prior.Outcome ?? "Archive interrupted; existing files retained.");
            resultSuccess = completed;
            endInterruptedResult = !completed;
            resultFromStartup = true;
            resultCanResume = false;
            resultOutcome = prior.Outcome ?? "Archive ended; existing files retained.";
            try
            {
                var savedResult = journal.PersistArchiveResult(resultProgress, resultOutcome, completed, allowStaging: !completed);
                if (completed && !savedResult) throw new System.IO.IOException("Completed archive result folder is unavailable.");
            }
            catch (Exception ex)
            {
                resultOutcome += "\nArchive result not saved to package: " + ex.Message;
                if (completed) { resultSuccess = false; endInterruptedResult = false; }
            }
            ArchiveRunName = savedArchive == null ? "Interrupted archive" : string.Join(", ", savedArchive.Projects.Select(p => p.Name));
            ArchiveProjectFolder = savedArchive == null ? "Unknown" : string.Join(", ", savedArchive.Projects.SelectMany(p => p.Roots).Distinct());
            ArchiveDestinationFolder = prior.Destination ?? prior.Staging ?? (savedArchive == null ? "Unknown" : System.IO.Path.Combine(savedArchive.Archive, savedArchive.Options.FolderName));
            resultJournal = journal; journal = null;
            ArchiveCompletedPercent = resultProgress.CompletedPercent;
            SetRunProgress(resultProgress);
            ArchiveResultVisible = true;
            StartupRecoveryVisible = false;
            startupRecovery = null;
            NotifyRunControls();
        }
        catch (Exception ex) { StartupRecoveryMessage = ex.Message; }
        finally { journal?.Dispose(); StartupRecoveryBusy = false; NotifyStartupRecovery(); }
        await Task.CompletedTask;
    }

    public async Task ResumeStartupAsync(Func<Infrastructure.ResolveAdapter.ResolveLibrarySwitch, Task<bool>>? confirmLibrarySwitch,
        Func<string, Task>? showArchiveError)
    {
        if (!CanResumeStartup || settings == null) return;
        var prior = startupRecovery!; var saved = savedArchive!;
        StartupRecoveryBusy = true; NotifyStartupRecovery();
        Project[] catalog = [];
        try
        {
            var folders = await ReadArchiveFoldersAsync();
            if (folders.ProjectFolder != saved.Work || folders.ResolveProjectFilesFolder != saved.Library || folders.ArchiveFolder != saved.Archive)
                throw new System.IO.IOException("The saved folder settings changed. Restore the original settings before continuing.");
            if (prior.FinalCleanup)
            {
                await ResumeFinalCleanupAsync(prior, saved);
                return;
            }
            catalog = await Task.Run(() => RecoveryCatalog(saved.Library, saved.Work));
            Project Match(SavedProject savedProject) => catalog.SingleOrDefault(p => p.Id == savedProject.Id && p.Name == savedProject.Name &&
                p.ProjectFileFolder == savedProject.ProjectFileFolder && p.Roots.SequenceEqual(savedProject.Roots) && p.MediaPoolComplete && !p.IsArchived)
                ?? throw new System.IO.IOException("The original project could not be verified: " + savedProject.Name);
            var chosen = saved.Projects.Select(Match).ToArray();
            var group = saved.Group.Select(id => catalog.Single(p => p.Id == id && p.Roots.SequenceEqual(chosen[0].Roots))).ToArray();
            var actualGroup = catalog.Where(p => p.Roots.SequenceEqual(chosen[0].Roots)).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (group.Length > 0 ? !actualGroup.SetEquals(saved.Group) : actualGroup.Count != 1)
                throw new System.IO.IOException("Shared project membership changed. Existing data was retained.");
            var signature = ArchiveRequestSignature(saved.Work, saved.Archive, saved.Library, saved.Options, chosen, group);
            if (signature != prior.Request) throw new System.IO.IOException("The original archive request could not be verified.");
            using (var journal = JournalFactory())
            {
                journal.CheckIntegrity(); var current = journal.Recover(prepare: false);
                if (current == null || current.Id != prior.Id || current.Unsafe || current.NativeSessionStillRunning)
                    throw new System.IO.IOException("The interrupted archive state changed. No archive was started.");
            }
            ClosePanel(); DisposeUncachedVisible(); Projects = catalog; catalog = [];
            ShowPanel(chosen[0], false);
            StartupRecoveryVisible = false; startupRecovery = null; StartupRecoveryBusy = false; NotifyStartupRecovery();
            await ExecuteArchiveAsync(chosen[0], chosen, group, saved.Options, saved.Work, saved.Archive, saved.Library, signature,
                confirmLibrarySwitch, showArchiveError, resumeRequested: true, fromStartup: true);
        }
        catch (Exception ex) { StartupRecoveryMessage = ex.Message; }
        finally { DisposeCatalog(catalog); StartupRecoveryBusy = false; NotifyStartupRecovery(); }
    }

    private async Task ResumeFinalCleanupAsync(ArchiveRecovery prior, SavedArchive saved)
    {
        using var request = new CancellationTokenSource();
        archiveExecution = request;
        ArchiveStopping = false;
        archiveFinished = false;
        ArchiveResultVisible = false;
        ArchiveRunName = string.Join(", ", saved.Projects.Select(p => p.Name));
        ArchiveProjectFolder = string.Join(", ", saved.Projects.SelectMany(p => p.Roots).Distinct());
        ArchiveDestinationFolder = prior.Destination!;
        ArchiveProgressJournal? journal = null;
        bool opened = false, success = false;
        string? outcome = null;
        try
        {
            journal = JournalFactory();
            journal.CheckIntegrity();
            SetRunProgress(journal.OpenInterruptedResult(prior.Id));
            opened = true;
            var stepProgress = new Progress<ArchiveRunProgress>(SetRunProgress);
            journal.ProgressChanged = ((IProgress<ArchiveRunProgress>)stepProgress).Report;
            var progress = new Progress<string>(SetArchiveProgress);
            StartupRecoveryVisible = false;
            startupRecovery = null;
            StartupRecoveryBusy = false;
            NotifyStartupRecovery(); NotifyRunControls();
            SetArchiveProgress("Resuming verified Move cleanup");
            await Task.Run(() => journal.ResumeFinalCleanupAsync(prior, request.Token, ((IProgress<string>)progress).Report));
            outcome = "Archive verified. Original moved.";
            journal.PrepareResult(true, outcome);
            var final = journal.ReadProgress().AsResult(outcome);
            if (!journal.PersistArchiveResult(final, outcome, true, allowStaging: false, expectedFolder: prior.Destination))
                throw new System.IO.IOException("Archive result could not be saved.");
            success = true;
        }
        catch (Exception ex)
        {
            outcome = "Original cleanup interrupted: " + ex.Message;
            if (!opened) throw;
            if (journal != null)
            {
                try { journal.PrepareResult(false, outcome); }
                catch (Exception journalError) { outcome += "\nRecovery record retained: " + journalError.Message; }
            }
        }
        finally
        {
            archiveExecution = null; ArchiveStopping = false; archiveFinished = false;
            if (opened && journal != null)
            {
                resultFromStartup = true; endInterruptedResult = false;
                resultProgress = journal.ReadProgress().AsResult(success ? null : outcome);
                resultCanResume = !success && journal.CanResumeCurrent();
                resultSuccess = success; resultOutcome = outcome; resultJournal = journal;
                journal.ProgressChanged = null; journal = null;
                ArchiveCompletedPercent = resultProgress.CompletedPercent;
                SetRunProgress(resultProgress);
                ArchiveResultVisible = true;
            }
            journal?.Dispose();
            NotifyRunControls(); SetArchiveProgress(outcome ?? "");
        }
    }

    public sealed class ProgressRow(ArchiveStepProgress value) : INotifyPropertyChanged
    {
        private ArchiveStepProgress step = value;
        public string Key => step.Key;
        public string Label => step.Label;
        public string Counter => step.CounterWithWarning;
        public bool Complete => step.Complete;
        public bool Warning => step.Warning;
        public string? Detail => step.ResultDetail;
        public bool HasDetail => step.HasResultDetail;
        public bool Running => step.Running;
        public bool Skipped => step.Skipped;
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void Update(ArchiveStepProgress next)
        {
            if (next == step) return;
            step = next;
            PropertyChanged?.Invoke(this, new(nameof(Counter)));
            PropertyChanged?.Invoke(this, new(nameof(Complete)));
            PropertyChanged?.Invoke(this, new(nameof(Warning)));
            PropertyChanged?.Invoke(this, new(nameof(Detail)));
            PropertyChanged?.Invoke(this, new(nameof(HasDetail)));
            PropertyChanged?.Invoke(this, new(nameof(Running)));
            PropertyChanged?.Invoke(this, new(nameof(Skipped)));
        }
    }

    public ProgressRow[] ArchiveSteps { get; private set; } = [];
    public int ArchivePercent { get; private set; }
    public string ArchivePercentLabel => ArchivePercent + "%";
    public string ArchiveRunName { get; private set; } = "";
    public string ArchiveProjectFolder { get; private set; } = "";
    public string ArchiveDestinationFolder { get; private set; } = "";
    public string ArchiveProjectFolderLabel => "Project Folder: " + ArchiveProjectFolder;
    public string ArchiveDestinationFolderLabel => "Archive Folder: " + ArchiveDestinationFolder;

    internal static (string Names, string ProjectFolder, string ArchiveFolder) ArchiveHeader(
        Project[] chosen, string archiveRoot, string folderName)
    {
        string FullPath(string value)
        {
            try { return System.IO.Path.GetFullPath(value); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or System.IO.IOException) { return value; }
        }
        var names = string.Join(", ", chosen.Select(p => p.Name));
        var projectFolder = chosen.SelectMany(p => p.Roots).Distinct().Count() == 1
            ? FullPath(chosen[0].Roots[0]) : string.Join(", ", chosen.SelectMany(p => p.Roots).Distinct().Select(FullPath));
        string archiveFolder;
        try { archiveFolder = FullPath(System.IO.Path.Combine(archiveRoot, folderName)); }
        catch (ArgumentException) { archiveFolder = archiveRoot + System.IO.Path.DirectorySeparatorChar + folderName; }
        return (names, projectFolder, archiveFolder);
    }
    public bool ArchiveStopping { get; private set; }
    private bool archiveFinished;
    public bool CanCancelArchive => ArchiveRunning && !ArchiveStopping && !archiveFinished;
    public string ArchiveCancelLabel => ArchiveStopping ? "Stopping..." : "Cancel";

    private void SetRunProgress(ArchiveRunProgress value)
    {
        if (ArchiveSteps.Length != value.Steps.Length ||
            !ArchiveSteps.Select(s => s.Key).SequenceEqual(value.Steps.Select(s => s.Key)))
        {
            ArchiveSteps = value.Steps.Select(s => new ProgressRow(s)).ToArray();
            NotifyValues(nameof(ArchiveSteps));
        }
        else
            for (int i = 0; i < ArchiveSteps.Length; i++) ArchiveSteps[i].Update(value.Steps[i]);
        ArchivePercent = value.Percent;
        NotifyValues(nameof(ArchivePercent), nameof(ArchivePercentLabel));
    }

    private void NotifyRunControls() => NotifyValues(nameof(ArchiveRunName), nameof(ArchiveProjectFolderLabel), nameof(ArchiveDestinationFolderLabel), nameof(ArchiveStopping), nameof(CanCancelArchive), nameof(ArchiveCancelLabel),
        nameof(ArchiveResultVisible), nameof(ArchiveResultSummary), nameof(HasArchiveResultSummary), nameof(ShowArchiveScreen), nameof(ShowArchiveActivity), nameof(ArchiveCompletedPercent), nameof(ArchiveCompletedLabel), nameof(ArchiveIncompleteLabel),
        nameof(ArchiveExporting), nameof(CanExportArchiveResult), nameof(CanContinueAfterArchive),
        nameof(CanCloseArchiveResult), nameof(ShowResumeArchive), nameof(ArchiveResumeHint), nameof(StoredArchiveNotice), nameof(HasStoredArchiveNotice));
    public bool CanArchive => startupDatabaseError == null && ShowArchiveSettings && !ArchiveCapacityBlocked && !ShowArchiveScreen && settings != null && selected?.Roots.Length == 1 &&
        (!ShowSharedProjectSettings || (SelectedSharedProjects.Length > 0 && SharedProjectChoices.Length > 1 &&
            SharedProjectChoices.All(c => c.Project.Roots.Length == 1)));
    public string ArchiveProgress { get; private set; } = "";
    public bool ShowArchiveProgress => ArchiveRunning && ArchiveProgress.Length != 0;
    private void SetArchiveProgress(string message)
    {
        ArchiveProgress = message;
        NotifyValues(nameof(ArchiveProgress), nameof(ShowArchiveProgress), nameof(ArchiveRunning), nameof(CanArchive));
    }
    public void CancelArchive()
    {
        if (!CanCancelArchive) return;
        ArchiveStopping = true;
        NotifyRunControls();
        archiveExecution?.Cancel();
        SetArchiveProgress("Stopping after the current file or safe Resolve operation. Copied data will be retained.");
    }
    internal sealed record ArchiveConfirmation(string Signature, (string Label, string Value)[][] Sections, string Warning, bool Move)
    {
        public string Summary => string.Join("\n\n", Sections.Select(section => string.Join("\n", section.Select(row => $"{row.Label}: {row.Value}"))));
    }

    private ArchiveOptions CaptureArchiveOptions(Project[] chosen) => new(
        ArchiveFileTransfer.Name(PlannedArchiveName), RequestedName ?? (MatchNamesActive ? PlannedArchiveName : chosen[0].Name),
        IncludeProxy, IncludeCache, IncludeOptimized, MoveArchive);

    private static string ArchiveRequestSignature(string work, string destination, string library, ArchiveOptions options,
        Project[] chosen, Project[] group) => System.Text.Json.JsonSerializer.Serialize(new
    {
        Work = work, Library = library, Archive = destination, Options = options,
        Projects = chosen.Select(p => new { p.Id, p.Name, p.ProjectFileFolder, p.Roots }).ToArray(),
        Group = group.Select(p => p.Id).ToArray()
    });

    internal async Task<ArchiveConfirmation?> GetArchiveConfirmationAsync()
    {
        if (!CanArchive || selected == null || settings == null) return null;
        var initial = selected;
        var folders = await ReadArchiveFoldersAsync();
        if (!CanArchive || !ReferenceEquals(initial, selected)) return null;
        var chosen = ShowSharedProjectSettings ? SelectedSharedProjects : [selected];
        var group = ShowSharedProjectSettings ? SharedProjectChoices.Select(c => c.Project).ToArray() : [];
        var options = CaptureArchiveOptions(chosen);
        var header = ArchiveHeader(chosen, folders.ArchiveFolder, options.FolderName);
        string YesNo(bool value) => value ? "Included" : "Not included";
        var names = string.Join("\n", chosen.Select(p =>
        {
            var target = chosen.Length == 1 ? options.ResolveName : p.Name;
            var name = p.Name == target ? p.Name : p.Name + " \u2192 " + target;
            var format = string.Join("  |  ", p.Resolutions.Concat(p.Rates.Select(rate => rate + " fps")));
            return format.Length == 0 ? name : name + "\n" + format;
        }));
        var projects = new List<(string, string)> { ("Mode", options.Move ? "Move" : "Copy"), ($"Projects ({chosen.Length})", names) };
        if (group.Length > 1) projects.Add(("Selection", $"{SharedStrategyLabel} ({chosen.Length}/{group.Length})"));
        (string, string)[][] sections = [projects.ToArray(),
            [("Project Folder", header.ProjectFolder), ("Archive Folder", header.ArchiveFolder), ("Resolve Library", folders.ResolveProjectFilesFolder)],
            [("Estimated size", ArchiveTotalDisplay), ("Naming", RequestedName != null ? "Custom name" : UnifyNamesLabel),
             ("Proxy Media", YesNo(options.Proxy)), ("Render Cache", YesNo(options.Cache)), ("Optimized Media", YesNo(options.Optimized)),
             ("External media", "Included where supported"), ("Filename collisions", "Original names retained; paths recorded")]];
        var retained = options.Move ? chosen.SelectMany(ArchiveFileTransfer.RetainedWorkingMedia).Distinct().ToArray() : [];
        var warning = !options.Move ? "Copy keeps all original projects and files." :
            (ShowSharedRetentionWarning ? "Move removes selected projects only after verification. Shared folder and external sources are retained." :
                "Move removes originals only after verification. External sources are retained.") +
            (retained.Length == 0 ? "" : " External folders: " + string.Join(", ", retained) + ".");
        return new(ArchiveRequestSignature(folders.ProjectFolder, folders.ArchiveFolder, folders.ResolveProjectFilesFolder, options, chosen, group),
            sections, warning, options.Move);
    }

    private async Task<SettingsService.FolderSettings> ReadArchiveFoldersAsync()
    {
        try { return await Task.Run(() => settings!.ReadFolders()); }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        { throw new System.IO.IOException("Settings unavailable. No archive can start until settings are readable. Refresh and retry.\n" + ex.Message, ex); }
    }

    public async Task ArchiveProjectAsync(Func<Infrastructure.ResolveAdapter.ResolveLibrarySwitch, Task<bool>>? confirmLibrarySwitch = null, Func<string, Task>? showArchiveError = null,
        bool resumeRequested = false, string? confirmedRequest = null)
    {
        if (selected == null || settings == null) return;
        if (!resumeRequested && ArchiveCapacityBlocked) return;
        if (!resumeRequested && !CanArchive) return;
        if (resumeRequested && (!ShowArchiveSettings || ShowArchiveScreen || selected.Roots.Length != 1)) return;
        var project = selected;
        SettingsService.FolderSettings folders;
        try { folders = await ReadArchiveFoldersAsync(); }
        catch (Exception ex)
        {
            SetArchiveProgress("");
            if (showArchiveError != null) await showArchiveError(ex.Message);
            return;
        }
        if (!ReferenceEquals(project, selected) || ShowArchiveScreen || (!resumeRequested && !CanArchive)) return;
        var group = ShowSharedProjectSettings ? SharedProjectChoices.Select(c => c.Project).ToArray() : [];
        var chosen = ShowSharedProjectSettings ? SelectedSharedProjects : [project];
        if (chosen.Any(p => !p.MediaPoolComplete))
        {
            SetArchiveProgress("");
            if (showArchiveError != null)
                await showArchiveError("Media Pool inventory is incomplete. Refresh the catalog and retry.");
            return;
        }
        var options = CaptureArchiveOptions(chosen);
        var work = folders.ProjectFolder;
        var destination = folders.ArchiveFolder;
        var library = folders.ResolveProjectFilesFolder;
        var signature = ArchiveRequestSignature(work, destination, library, options, chosen, group);
        if (!resumeRequested && confirmedRequest != signature) return;
        await ExecuteArchiveAsync(project, chosen, group, options, work, destination, library, signature,
            confirmLibrarySwitch, showArchiveError, resumeRequested);
    }

    private async Task ExecuteArchiveAsync(Project project, Project[] chosen, Project[] group, ArchiveOptions options,
        string work, string destination, string library, string signature,
        Func<Infrastructure.ResolveAdapter.ResolveLibrarySwitch, Task<bool>>? confirmLibrarySwitch, Func<string, Task>? showArchiveError,
        bool resumeRequested, bool fromStartup = false)
    {
        if (ArchiveRunning || settings == null || startupDatabaseError != null) return;
        resultFromStartup = fromStartup;
        endInterruptedResult = false;
        using var request = new CancellationTokenSource();
        archiveExecution = request;
        ArchiveStopping = false;
        archiveFinished = false;
        ArchiveResultVisible = false;
        SetArchiveExportError("");
        (ArchiveRunName, ArchiveProjectFolder, ArchiveDestinationFolder) = ArchiveHeader(chosen, destination, options.FolderName);
        SetRunProgress(ArchiveProgressJournal.InitialProgress(chosen.Length, options.Move));
        NotifyRunControls();
        SetArchiveProgress("Preparing archive…");
        var progress = new Progress<string>(message => { if (ReferenceEquals(archiveExecution, request) && !ArchiveStopping) SetArchiveProgress(message); });
        string? outcomeMessage = null;
        ArchiveProgressJournal? run = null;
        bool startedRun = false;
        bool hadRun = false;
        bool showRecovery = false;
        ArchiveRunProgress? finalProgress = null;
        bool verifiedResult = false;
        resultCanResume = false;
        try
        {
            run = JournalFactory();
            run.CheckIntegrity();
            var stepProgress = new Progress<ArchiveRunProgress>(value => { if (ReferenceEquals(archiveExecution, request) && !ArchiveResultVisible) SetRunProgress(value); });
            run.ProgressChanged = ((IProgress<ArchiveRunProgress>)stepProgress).Report;

            var prior = run.Recover(prepare: resumeRequested);
            bool resume = false;
            if (prior != null)
            {
                if (!resumeRequested)
                {
                    // There is only one recovery UI, even if a pending run was found at Start.
                    showRecovery = true;
                    return;
                }
                if (prior.Unsafe || prior.NativeSessionStillRunning || prior.Request != signature)
                    throw new System.IO.IOException("Cannot safely continue: original request or native state changed. Original and archive files retained.");
                resume = prior.Staging != null && prior.StagingIdentity != null;
                if (prior.Staging != null && !resume)
                    throw new System.IO.IOException("Cannot safely verify the previous staging folder. The partial archive was retained.");
            }
            if (resumeRequested && prior == null) throw new System.IO.IOException("No matching interrupted archive was found.");
            run.Begin(signature, chosen.Length, options.Move, prior, resume);
            startedRun = true;
            run.SaveCatalogDetails(chosen);
            hadRun = true;
            run.StartLibraryCheck();
            var adapter = ArchiveResolveFactory(library, chosen);
            SetArchiveProgress("Checking Resolve project library");
            async Task<bool> ConfirmSwitch(Infrastructure.ResolveAdapter.ResolveLibrarySwitch change)
            {
                if (confirmLibrarySwitch == null || !await confirmLibrarySwitch(change)) return false;
                run.RecordLibrarySwitchRequest();
                return true;
            }
            if (!await PrepareArchiveLibrary(adapter, ConfirmSwitch, request.Token))
            {
                outcomeMessage = "Archive cancelled. Original retained.";
                run.Skip("Library", "Library switch declined; no switch attempted");
                return;
            }
            run.Done("Library");
            run.Start("Selection");
            request.Token.ThrowIfCancellationRequested();
            var currentFolders = await ReadArchiveFoldersAsync();
            if (!ReferenceEquals(project, selected) || currentFolders.ResolveProjectFilesFolder != library ||
                currentFolders.ProjectFolder != work || currentFolders.ArchiveFolder != destination)
                throw new InvalidOperationException("Archive selection or settings changed. Please retry.");
            run.Done("Selection");
            var result = await Task.Run(() =>
            {
                return group.Length > 1
                    ? new SharedArchiveExecution(adapter).ExecuteAsync(chosen, group, work, destination, library, options,
                        ((IProgress<string>)progress).Report, request.Token, run: run)
                    : new ArchiveExecution(adapter).ExecuteAsync(project, work, destination, library, options,
                        ((IProgress<string>)progress).Report, request.Token, run: run);
            });
            archiveFinished = true;
            NotifyRunControls();
            outcomeMessage = result.Warning ?? (result.SourceRemoved ? "Archive verified. Original moved." : "Archive verified. Original retained.");
            if (showArchiveError != null && result.Warning != null &&
                System.IO.File.Exists(System.IO.Path.Combine(result.Folder, ArchiveExecution.IncompleteMarker)))
                await showArchiveError(result.Warning + "\nArchive: " + result.Folder);
            if (result.NameWarning != null) outcomeMessage += "\n" + result.NameWarning;
            finalProgress = run.ReadProgress().AsResult(result.Warning ?? result.NameWarning);
            verifiedResult = result.Warning == null || result.SourceRemoved;
            run.PrepareResult(verifiedResult, outcomeMessage);
            try
            {
                if (!run.PersistArchiveResult(finalProgress, outcomeMessage, verifiedResult, allowStaging: false, expectedFolder: result.Folder))
                    throw new System.IO.IOException("Archive result folder is unavailable.");
                resultCanResume = !verifiedResult && run.CanResumeCurrent();
                if (resultCanResume && run.Recover(prepare: false)?.FinalCleanup == true) resultFromStartup = true;
            }
            catch (Exception ex)
            {
                verifiedResult = false;
                outcomeMessage += "\nArchive result could not be saved; journal retained: " + ex.Message;
                run.PrepareResult(false, outcomeMessage);
            }
            startedRun = false;
            SetArchiveProgress(outcomeMessage);
            ClosePanel();
            DisposeUncachedVisible();
            Projects = [];
            ClearCache(true);
            ClearCache(false);
            await RefreshAsync();
        }
        catch (OperationCanceledException) { outcomeMessage = "Archive cancelled. Review the recovery record before retrying."; }
        catch (Exception ex)
        {
            outcomeMessage = ex.Message;
            if (showArchiveError != null) await showArchiveError(ex.Message);
        }
        finally
        {
            if (run != null)
            {
                try
                {
                    if (startedRun)
                    {
                        finalProgress ??= run.ReadProgress().AsResult(outcomeMessage);
                        verifiedResult = false;
                        resultCanResume = run.CanResumeCurrent();
                        if (resultCanResume && run.Recover(prepare: false)?.FinalCleanup == true) resultFromStartup = true;
                        run.PrepareResult(false, outcomeMessage ?? "Interrupted");
                        if (!resultCanResume)
                        {
                            try { run.PersistArchiveResult(finalProgress, outcomeMessage, false, allowStaging: false); }
                            catch (Exception ex) { outcomeMessage += "\nArchive result not saved to package: " + ex.Message; }
                        }
                    }
                    if (hadRun)
                    {
                        // Retain the report source while Continue has not been clicked.
                        resultJournal = run;
                        resultProgress = finalProgress;
                        resultSuccess = verifiedResult;
                        resultOutcome = outcomeMessage;
                        run.ProgressChanged = null;
                        run = null;
                    }
                }
                catch (Exception ex) { outcomeMessage = "Recovery record retained. " + ex.Message; }
                finally { run?.Dispose(); }
            }
            archiveExecution = null;
            if (hadRun)
            {
                var final = finalProgress ?? ArchiveProgressJournal.InitialProgress(chosen.Length, options.Move).AsResult(outcomeMessage);
                ArchiveCompletedPercent = final.CompletedPercent;
                SetRunProgress(final);
                ArchiveResultVisible = true;
            }
            ArchiveStopping = false;
            archiveFinished = false;
            NotifyRunControls();
            SetArchiveProgress(hadRun ? outcomeMessage ?? "Archive stopped." : "");
            if (showRecovery)
            {
                startupCheck = null;
                await EnterArchiverAsync(() => true);
            }
        }
        if (fromStartup && !hadRun)
        {
            startupCheck = null;
            await EnterArchiverAsync(() => true);
        }
    }
    public bool MoveArchive { get; private set; }
    public string ArchiveModeLabel => MoveArchive ? "Move" : "Copy";
    public void ToggleArchiveMode()
    {
        if (!ShowArchiveSettings) return;
        MoveArchive = !MoveArchive;
        NotifyValues(nameof(MoveArchive), nameof(ArchiveModeLabel), nameof(ShowSharedRetentionWarning));
    }

    public bool ShowSharedProjectSettings => ShowArchiveSettings && selected?.Shared == true;
    public bool SharedCustomSelection { get; private set; }
    public string SharedStrategyLabel => SharedCustomSelection ? "Custom Selection" : "Archive Together";
    public bool ShowSharedSelection => ShowSharedProjectSettings && SharedCustomSelection;
    public bool ShowNamingSettings => ShowTransferSettings &&
        (!ShowSharedProjectSettings || SelectedSharedProjects.Length == 1);
    private Project? NamingProject => ShowSharedProjectSettings && SelectedSharedProjects.Length == 1
        ? SelectedSharedProjects[0] : selected;
    public SharedProjectChoice[] SharedProjectChoices { get; private set; } = [];
    public Project[] SelectedSharedProjects => SharedProjectChoices
        .Where(choice => !SharedCustomSelection || choice.IsSelected).Select(choice => choice.Project).ToArray();
    public bool ShowSharedRetentionWarning => ShowSharedSelection && MoveArchive &&
        SharedProjectChoices.Any(choice => !choice.IsSelected);

    public void ToggleSharedStrategy()
    {
        if (!ShowSharedProjectSettings) return;
        SharedCustomSelection = !SharedCustomSelection;
        NotifySharedSettings();
    }

    private void SharedChoiceChanged(object? sender, PropertyChangedEventArgs e) =>
        NotifySharedSettings();

    private void SetSharedChoices(Project? project)
    {
        foreach (var choice in SharedProjectChoices) choice.PropertyChanged -= SharedChoiceChanged;
        SharedCustomSelection = false;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        SharedProjectChoices = project is { IsActive: true, Shared: true }
            ? Projects.Where(p => p.IsActive && p.Roots.Any(root => project.Roots.Contains(root, comparer)))
                .Select(p => new SharedProjectChoice(p)).ToArray()
            : [];
        foreach (var choice in SharedProjectChoices) choice.PropertyChanged += SharedChoiceChanged;
    }

    private void NotifySharedSettings()
    {
        if (!ShowNamingSettings)
        {
            changeProjectName = false;
            unifyNames = 0;
            resettingSettings = true;
            NewProjectName = "";
            resettingSettings = false;
        }
        NotifyValues(nameof(ShowSharedProjectSettings), nameof(SharedCustomSelection), nameof(SharedStrategyLabel),
            nameof(ShowSharedSelection), nameof(SharedProjectChoices), nameof(SelectedSharedProjects),
            nameof(ShowSharedRetentionWarning), nameof(ShowNamingSettings), nameof(CanArchive));
        NotifySettings();
    }

    public void SelectCard(Project project) => ShowPanel(project, false);
    public void ClosePanel() => ShowPanel(null, false);

    public void ToggleDetails(Project project)
    {
        if (ReferenceEquals(selected, project) && ShowDetails) ClosePanel();
        else ShowPanel(project, true);
    }

    private CancellationTokenSource? destinationRequest;
    private CancellationTokenSource? cacheRequest;
    private MediaInventory? mediaInventory;
    private bool cachePending;
    private void SelectedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Project.MeasuredBytes) or nameof(Project.ExternalBytes))
        {
            if (mediaInventory != null && selected != null) mediaInventory = mediaInventory.WithBase(selected);
            NotifyValues(nameof(ArchiveTotalDisplay), nameof(ArchiveUsage));
        }
    }
    private void ShowPanel(Project? project, bool details)
    {
        if (!ReferenceEquals(selected, project))
        {
            if (selected != null) selected.PropertyChanged -= SelectedChanged;
            ResetArchiveSettings();
            SetSharedChoices(project);
            if (project != null) project.PropertyChanged += SelectedChanged;
        }
        if (selected != null) selected.DetailsActive = false;
        selected = project;
        if (selected != null) selected.DetailsActive = details;
        PropertyChanged?.Invoke(this, new(nameof(SelectedProject)));
        PropertyChanged?.Invoke(this, new(nameof(HasSelection)));
        PropertyChanged?.Invoke(this, new(nameof(ShowDetails)));
        NotifyValues(nameof(ShowArchiveSettings), nameof(ShowRestoreSettings), nameof(ShowTransferSettings),
            nameof(TransferSettingsTitle), nameof(TransferActionLabel), nameof(TransferActionHint), nameof(CanArchive));
        NotifySettings();
        NotifySharedSettings();
        if (ShowTransferSettings)
        {
            DestinationTask = LoadDestinationAsync();
            if (ShowArchiveSettings && !ReferenceEquals(cacheProject, selected)) InventoryTask = LoadRenderCacheAsync(selected!);
        }
    }

    internal Task InventoryTask { get; private set; } = Task.CompletedTask;
    internal Func<Project, Project[], CancellationToken, MediaInventory> InventoryReader { get; set; } = MediaInventory.Read;
    private readonly SemaphoreSlim inventoryGate = new(1, 1);
    private readonly Dictionary<string, MediaInventory> inventoryCache = new(StringComparer.Ordinal);
    private Project? cacheProject;
    private static string InventoryKey(Project p) => string.Join("\n", p.ProjectFileFolder, p.Id, p.Name,
        string.Join("|", p.Roots), p.OfflineCachePath, p.OfflineProxyPath, p.Modified?.ToString("O"));
    private async Task LoadRenderCacheAsync(Project project)
    {
        cacheRequest?.Cancel();
        using var request = new CancellationTokenSource();
        cacheRequest = request;
        cacheProject = project;
        var key = InventoryKey(project);
        mediaInventory = inventoryCache.TryGetValue(key, out var cached) ? cached.WithBase(project) : null;
        cachePending = mediaInventory == null;
        NotifyMedia();
        var catalog = Projects;
        try
        {
            var result = await Task.Run(async () =>
            {
                await inventoryGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    return request.IsCancellationRequested ? null : InventoryReader(project, catalog, request.Token);
                }
                finally { inventoryGate.Release(); }
            });
            if (!request.IsCancellationRequested && result != null)
            {
                inventoryCache[key] = result;
                if (ReferenceEquals(project, selected) && ReferenceEquals(cacheRequest, request))
                    mediaInventory = result.WithBase(project);
            }
        }
        finally
        {
            if (ReferenceEquals(cacheRequest, request)) { cacheRequest = null; cachePending = false; NotifyMedia(); }
        }
    }
    private void NotifyValues(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new(name));
        if (names.Contains(nameof(ArchiveUsage)))
            foreach (var name in new[] { nameof(ArchiveCapacityBlocked), nameof(ArchiveCapacityWarning), nameof(TransferActionHint), nameof(CanArchive) })
                PropertyChanged?.Invoke(this, new(name));
    }
    private void NotifyMedia() => NotifyValues(nameof(RenderCacheDisplay), nameof(ProxyDisplay), nameof(OptimizedDisplay), nameof(ArchiveTotalDisplay), nameof(ArchiveUsage));
    private string MediaDisplay(MediaKind kind) => cachePending && mediaInventory == null ? "-- GB" : mediaInventory?.Size(kind) is long bytes ? MediaInventory.FormatSize(bytes) : "?? GB";
    public string RenderCacheDisplay => MediaDisplay(MediaKind.RenderCache);
    public string ProxyDisplay => MediaDisplay(MediaKind.Proxy);
    public string OptimizedDisplay => MediaDisplay(MediaKind.Optimized);
    private void ResetArchiveSettings()
    {
        cacheRequest?.Cancel();
        cacheProject = null;
        cachePending = false;
        mediaInventory = null;
        destinationRequest?.Cancel();
        changeProjectName = false;
        MoveArchive = false;
        unifyNames = 0;
        resettingSettings = true;
        NewProjectName = "";
        IncludeProxy = IncludeCache = IncludeOptimized = false;
        ProxyInfo = CacheInfo = OptimizedInfo = false;
        resettingSettings = false;
    }
    private DiskCapacity archiveDestination = DiskCapacity.Loading;
    private string? destinationPath;
    private long? TransferBytes => selected?.IsArchived == true ? selected.MeasuredBytes :
        mediaInventory?.HasBase == true ? mediaInventory.Estimate(IncludeProxy, IncludeCache, IncludeOptimized).Bytes : null;
    public ArchiveDiskUsage ArchiveUsage => new(archiveDestination, TransferBytes, selected?.IsArchived == true);
    internal Task DestinationTask { get; private set; } = Task.CompletedTask;
    public Task RecheckArchiveCapacityAsync() => DestinationTask = LoadDestinationAsync(reportSettingsError: true);
    internal Func<string, DiskCapacity> DestinationReader { get; set; } = path => ProjectVolume.Read(path).Capacity;
    private async Task LoadDestinationAsync(bool reportSettingsError = false)
    {
        destinationRequest?.Cancel();
        using var request = new CancellationTokenSource();
        destinationRequest = request;
        var restore = ShowRestoreSettings;
        try
        {
            string path;
            try
            {
                var folders = settings == null ? null : await ReadArchiveFoldersAsync();
                path = (restore ? folders?.ProjectFolder : folders?.ArchiveFolder) ?? "";
            }
            catch
            {
                if (!request.IsCancellationRequested)
                {
                    destinationPath = null;
                    archiveDestination = DiskCapacity.Unavailable;
                    NotifyValues(nameof(ArchiveUsage), nameof(ArchiveFreeSpace));
                    if (reportSettingsError) throw;
                }
                return;
            }
            if (request.IsCancellationRequested) return;
            if (destinationPath != path)
            {
                destinationPath = path;
                archiveDestination = DiskCapacity.Loading;
                NotifyValues(nameof(ArchiveUsage), nameof(ArchiveFreeSpace));
            }
            var value = await Task.Run(() => DestinationReader(path));
            if (!request.IsCancellationRequested) { archiveDestination = value; NotifyValues(nameof(ArchiveUsage), nameof(ArchiveFreeSpace)); }
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested)
            {
                archiveDestination = DiskCapacity.Unavailable;
                NotifyValues(nameof(ArchiveUsage), nameof(ArchiveFreeSpace));
                if (reportSettingsError) throw;
            }
        }
        finally { if (ReferenceEquals(destinationRequest, request)) destinationRequest = null; }
    }
    public string ArchiveFreeSpace => archiveDestination.FreeText;
    private bool resettingSettings;
    private void NotifySettings()
    {
        if (!resettingSettings) NotifyValues(nameof(ChangeProjectName), nameof(NewProjectName), nameof(RequestedName),
            nameof(MatchNamesActive), nameof(PlannedArchiveName), nameof(UnifyNamesLabel), nameof(FolderNamePlaceholder),
            nameof(IncludeProxy), nameof(IncludeCache), nameof(IncludeOptimized), nameof(ProxyInfo), nameof(CacheInfo),
            nameof(OptimizedInfo), nameof(ArchiveTotalDisplay), nameof(ArchiveUsage), nameof(ArchiveFreeSpace), nameof(ArchiveEstimate), nameof(ArchiveTotalHint),
            nameof(MoveArchive), nameof(ArchiveModeLabel));
    }
    private bool changeProjectName;
    public bool ChangeProjectName
    {
        get => changeProjectName;
        set { if (value && !ShowNamingSettings) return; changeProjectName = value; if (value) unifyNames = 0; NotifySettings(); }
    }
    public string NewProjectName
    {
        get;
        set { if (field == value || (!ShowNamingSettings && value.Length != 0)) return; field = value; NotifySettings(); }
    } = "";
    public string? RequestedName => ShowNamingSettings && ChangeProjectName && !string.IsNullOrWhiteSpace(NewProjectName) ? NewProjectName.Trim() : null;
    private int unifyNames;
    public bool MatchNamesActive => unifyNames != 0;
    public string PlannedArchiveName => RequestedName ?? (unifyNames == 1
        ? NamingProject?.ResolveProjectName ?? FolderNamePlaceholder : FolderNamePlaceholder);
    public string ArchiveTotalDisplay
    {
        get
        {
            if (TransferBytes is long bytes) return $"{bytes / 1073741824d:0.##} GB";
            return cachePending || selected?.SizeMeasured == false ? "-- GB" : "?? GB";
        }
    }
    public string ArchiveTotalHint => ShowRestoreSettings ? "Measured archive folder size." : "Working folder size; optional media and external dependencies are not fully classified. The final archive may be smaller or larger.";
    public string UnifyNamesLabel => unifyNames switch { 1 => "Use Resolve Project Name", 2 => "Use Project Folder Name", _ => "Off" };
    public void CycleNames() { if (!ShowNamingSettings) return; unifyNames = (unifyNames + 1) % 3; if (unifyNames != 0) changeProjectName = false; NotifySettings(); }
    public string FolderNamePlaceholder
    {
        get
        {
            if (selected?.Roots.Length != 1) return "Unavailable";
            var name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(selected.Roots[0]));
            return selected.IsArchived && name.EndsWith(".dra", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        }
    }
    public bool IncludeProxy { get; set { if (field == value) return; field = value; if (!resettingSettings) NotifyValues(nameof(IncludeProxy), nameof(ArchiveTotalDisplay), nameof(ArchiveUsage)); } }
    public bool IncludeCache { get; set { if (field == value) return; field = value; if (!resettingSettings) NotifyValues(nameof(IncludeCache), nameof(ArchiveTotalDisplay), nameof(ArchiveUsage)); } }
    public bool IncludeOptimized { get; set { if (field == value) return; field = value; if (!resettingSettings) NotifyValues(nameof(IncludeOptimized), nameof(ArchiveTotalDisplay), nameof(ArchiveUsage)); } }
    public bool ProxyInfo { get; set { if (field == value) return; field = value; if (!resettingSettings) NotifyValues(nameof(ProxyInfo)); } }
    public bool CacheInfo { get; set { if (field == value) return; field = value; if (!resettingSettings) NotifyValues(nameof(CacheInfo)); } }
    public bool OptimizedInfo { get; set { if (field == value) return; field = value; if (!resettingSettings) NotifyValues(nameof(OptimizedInfo)); } }
    public string ArchiveEstimate => selected?.MeasuredBytes is long bytes
        ? $"Folder: {bytes / 1073741824d:0.##} GB · total unavailable"
        : selected?.SizeMeasured == false ? "Calculating…" : "Unavailable";
    public string ArchiveEstimateWarning => "Folder size includes unclassified files. External media and optional sizes are unverified; the final total is unavailable.";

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

    public void Dispose()
    {
        Cancel();
        CancelArchive();
        if (!ArchiveRunning && !ArchiveExporting)
            try { CloseResultJournal(); } catch (Exception) { resultJournal?.Dispose(); resultJournal = null; /* retain recovery record on disk */ }
        ClosePanel();
        inventoryCache.Clear();
        DisposeUncachedVisible();
        Projects = [];
        ClearCache(false);
        ClearCache(true);
    }

    private void DisposeUncachedVisible()
    {
        foreach (var item in Projects)
        {
            if ((activeCache?.Projects.Any(p => ReferenceEquals(p, item)) ?? false) ||
                (archiveCache?.Projects.Any(p => ReferenceEquals(p, item)) ?? false)) continue;
            item.DisposeThumbnails();
        }
    }

    public async Task RefreshAsync()
    {
        Cancel();
        using var request = new CancellationTokenSource();
        active = request;
        var token = request.Token;
        ClosePanel();
        foreach (var project in Projects)
            if (!string.IsNullOrEmpty(project.ProjectFileFolder))
                thumbnailSelections[ThumbnailKey(project)] = project.SelectedThumbnailIndex;
        DisposeUncachedVisible();
        Projects = [];
        ProjectFolderMissing = false;
        Capacity = DiskCapacity.Loading;
        Status = "Loading saved projects…";
        PropertyChanged?.Invoke(this, new(null));
        try
        {
            var archiveMode = Archived;
            var paths = await Task.Run(() =>
            {
                var folders = settings?.ReadFolders();
                return (Work: archiveMode ? folders?.ArchiveFolder ?? "" : folders?.ProjectFolder ?? "",
                    Library: archiveMode ? "" : folders?.ResolveProjectFilesFolder ?? "");
            });
            var work = paths.Work;
            if (token.IsCancellationRequested) return;
            var cache = archiveMode ? archiveCache : activeCache;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (cache != null && (!string.Equals(cache.Work, work, comparison) ||
                                  !string.Equals(cache.Library, paths.Library, comparison)))
            {
                ClearCache(archiveMode);
                cache = null;
            }
            if (cache != null)
            {
                Projects = Sort(cache.Projects, SortIndex);
                Status = cache.Status + " · Updating…";
                PropertyChanged?.Invoke(this, new(null));
            }
            var volume = await Task.Run(() => ProjectVolume.Read(work));
            if (token.IsCancellationRequested) return;
            var folderExists = await Task.Run(() => System.IO.Path.IsPathFullyQualified(work) &&
                System.IO.Directory.Exists(work));
            if (token.IsCancellationRequested) return;
            Capacity = volume.Capacity;
            ProjectFolderMissing = !archiveMode && !folderExists;
            PropertyChanged?.Invoke(this, new(nameof(ProjectFolderMissing)));
            var result = await Task.Run(() => archiveMode ? ArchivedProjects.Scan(work, token) : new ProjectArchiverService().Scan(
                paths.Library, work, token));
            if (token.IsCancellationRequested)
            {
                foreach (var project in result.Projects) project.DisposeThumbnails();
                return;
            }
            var currentPaths = await Task.Run(() =>
            {
                var folders = settings?.ReadFolders();
                return (Work: archiveMode ? folders?.ArchiveFolder ?? "" : folders?.ProjectFolder ?? "",
                    Library: archiveMode ? "" : folders?.ResolveProjectFilesFolder ?? "");
            });
            if (token.IsCancellationRequested || !string.Equals(paths.Work, currentPaths.Work, comparison) ||
                !string.Equals(paths.Library, currentPaths.Library, comparison))
            {
                DisposeCatalog(result.Projects);
                if (!token.IsCancellationRequested)
                {
                    Projects = [];
                    ClearCache(archiveMode);
                    Status = "Settings changed. Refresh the catalog.";
                    Capacity = DiskCapacity.Unavailable;
                    PropertyChanged?.Invoke(this, new(null));
                }
                return;
            }
            var previousSelection = SelectedProject;
            var wasDetails = ShowDetails;
            var replacement = previousSelection == null ? null : result.Projects.FirstOrDefault(p =>
                p.IsArchived == previousSelection.IsArchived &&
                (p.IsArchived ? string.Equals(p.Roots.FirstOrDefault(), previousSelection.Roots.FirstOrDefault(), comparison)
                    : ThumbnailKey(p) == ThumbnailKey(previousSelection)));
            ClosePanel();
            DisposeUncachedVisible();
            Projects = [];
            ClearCache(archiveMode);
            ProjectFolderMissing = !archiveMode && !System.IO.Directory.Exists(work);
            foreach (var project in result.Projects)
                if (!string.IsNullOrEmpty(project.ProjectFileFolder) &&
                    thumbnailSelections.TryGetValue(ThumbnailKey(project), out var index))
                    project.RestoreThumbnail(index);
            Projects = Sort(result.Projects, SortIndex);
            if (replacement != null) ShowPanel(replacement, wasDetails);
            Status = Projects.Length switch
            {
                0 => archiveMode ? "No archived projects found." : "No matching projects.",
                1 => archiveMode ? "1 Archived Project" : "1 Project Available to Archive",
                _ => archiveMode ? $"{Projects.Length} Archived Projects" : $"{Projects.Length} Projects Available to Archive"
            };
            if (result.Warnings > 0) Status += $" · Skipped or incomplete entries: {result.Warnings}";
            if (result.Warnings == 0)
            {
                var fresh = new CatalogCache(work, paths.Library, Projects, Status);
                if (archiveMode) archiveCache = fresh; else activeCache = fresh;
            }
            PropertyChanged?.Invoke(this, new(null));

            bool incomplete = result.Warnings > 0 || Projects.Any(p => p.Roots.Length != 1);
            long sum = 0;
            foreach (var group in ProjectArchiverService.SizeGroups(result.Projects))
            {
                var measured = await Task.Run(() =>
                {
                    if (volume.HasNestedMount(group.Key)) return new ProjectArchiverService.FolderMeasurement(null, null, null);
                    if (measure == null) return ProjectArchiverService.MeasureFolder(group.Key, token, includeLinks: !archiveMode);
                    var custom = measure(group.Key, token);
                    return new ProjectArchiverService.FolderMeasurement(custom, custom, null);
                });
                var bytes = measured.Bytes;
                if (token.IsCancellationRequested) return;
                foreach (var project in group)
                {
                    project.SetSize(bytes);
                    if (!project.IsArchived)
                    {
                        var external = await Task.Run(() => MediaPoolPaths.MeasureExternal(group.Key, project.AllMediaPaths, project.MediaPoolComplete, token, measured.ActualFiles, measured.Scopes));
                        if (token.IsCancellationRequested) return;
                        project.SetExternalSize(external.Bytes, external.Complete);
                    }
                }
                if (measured.OwnedBytes is long size && size <= long.MaxValue - sum) sum += size;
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
            ClosePanel();
            DisposeUncachedVisible();
            Projects = [];
            ClearCache(Archived);
            Capacity = Capacity with { Pending = false, Incomplete = true };
            Status = Archived ? "Cannot load archives. Check Archive Folder in Settings." : "Cannot load projects. Check Project Folder and Resolve Projects in Settings.";
            PropertyChanged?.Invoke(this, new(null));
        }
        finally
        {
            if (active == request) active = null;
        }
    }
}
