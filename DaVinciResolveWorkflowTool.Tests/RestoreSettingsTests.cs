using System.IO.Compression;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.Features.Settings.Services;
using DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;
using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class RestoreSettingsTests
{
    [TestMethod]
    public void SettingsIntegrityRestoresVerifiedBackupAndRetainsDamagedOriginal()
    {
        var temp = Directory.CreateTempSubdirectory("settings-recovery-test-");
        try
        {
            var path = Path.Combine(temp.FullName, "settings.db");
            var original = new DatabaseAdapter(path, protect: true);
            new SettingsService(original) { ProjectFolder = "saved-work", ArchiveFolder = "saved-archive" };
            Assert.IsTrue(File.Exists(path + ".verified-backup"));
            const string damaged = "intentionally damaged synthetic settings database";
            File.WriteAllText(path, damaged);
            var recovered = new DatabaseAdapter(path, protect: true);
            var settings = new SettingsService(recovered);
            Assert.AreEqual("saved-work", settings.ProjectFolder);
            Assert.AreEqual("saved-archive", settings.ArchiveFolder);
            Assert.IsNotNull(recovered.RecoveryNotice);
            var evidence = Directory.GetDirectories(temp.FullName, "settings-recovery-*").Single();
            Assert.AreEqual(damaged, File.ReadAllText(Path.Combine(evidence, "settings.db")));
            Assert.IsFalse(File.Exists(path + ".restore-pending"));
            // A second crash during restoration can be recovered without discarding evidence.
            File.WriteAllText(path + ".restore-pending", "verified-settings-restore-v1");
            var resumed = new DatabaseAdapter(path, protect: true);
            Assert.AreEqual("saved-work", new SettingsService(resumed).ProjectFolder);
            Assert.IsFalse(File.Exists(path + ".restore-pending"));
            Assert.AreEqual(damaged, File.ReadAllText(Path.Combine(evidence, "settings.db")));
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public void SettingsCorruptionWithoutBackupFailsClosedWithoutOverwriting()
    {
        var temp = Directory.CreateTempSubdirectory("settings-corruption-test-");
        try
        {
            var path = Path.Combine(temp.FullName, "settings.db");
            File.WriteAllText(path, "synthetic damaged database");
            Assert.ThrowsExactly<IOException>(() => new DatabaseAdapter(path, protect: true));
            Assert.AreEqual("synthetic damaged database", File.ReadAllText(path));
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task StartupRecoveryShowsOriginalStepsAndExportsEndedReportWithoutDeletingFiles()
    {
        var temp = Directory.CreateTempSubdirectory("startup-recovery-test-");
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(temp.FullName, "Work")).FullName;
            var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive")).FullName;
            var library = Directory.CreateDirectory(Path.Combine(temp.FullName, "Library")).FullName;
            var source = Directory.CreateDirectory(Path.Combine(work, "Demo")).FullName;
            var sourceFile = Path.Combine(source, "source.txt"); File.WriteAllText(sourceFile, "untouched");
            var journalPath = Path.Combine(temp.FullName, "progress.db");
            var signature = System.Text.Json.JsonSerializer.Serialize(new
            {
                Work = work, Library = library, Archive = archive,
                Options = new ArchiveOptions("Demo", "Demo", false, false, false, false),
                Projects = new[] { new { Id = "id", Name = "Demo", ProjectFileFolder = library, Roots = new[] { source } } }, Group = Array.Empty<string>()
            });
            using (var journal = new ArchiveProgressJournal(journalPath, () => []))
            {
                journal.Begin(signature, 1, false);
                journal.Start("Library"); journal.Done("Library");
                journal.Start("Selection"); journal.Done("Selection");
                journal.Start("Preflight"); journal.Done("Preflight");
            }
            var settings = new SettingsService(new DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
                { ProjectFolder = work, ArchiveFolder = archive, ResolveProjectFilesFolder = library };
            var model = new ProjectArchiverViewModel(settings) { JournalFactory = () => new ArchiveProgressJournal(journalPath, () => []) };
            model.BeginStartupCheck(); await model.EnterArchiverAsync(() => true);
            Assert.IsTrue(model.StartupRecoveryVisible);
            Assert.IsTrue(model.CanResumeStartup);
            Assert.IsFalse(model.ArchiveRunning);
            StringAssert.Contains(model.StartupRecoveryProjects, "Demo");
            await model.EndStartupAsync();
            Assert.IsFalse(model.StartupRecoveryVisible);
            Assert.IsTrue(model.ArchiveResultVisible);
            Assert.IsTrue(model.ArchiveSteps.Single(s => s.Key == "Preflight").Complete);
            Assert.IsFalse(model.ArchiveSteps.Single(s => s.Key == "Snapshots").Complete);
            Assert.IsFalse(model.ShowResumeArchive);
            using var report = new MemoryStream(); await model.ExportArchiveResultAsync(report);
            var json = System.Text.Encoding.UTF8.GetString(report.ToArray());
            StringAssert.Contains(json, "checksumVerifications");
            StringAssert.Contains(json, "Preflight");
            model.CloseArchiveResult(); model.Dispose();
            using var ended = new ArchiveProgressJournal(journalPath, () => []);
            Assert.IsNull(ended.Recover(prepare: false));
            Assert.AreEqual("untouched", File.ReadAllText(sourceFile));
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EndFailedLibraryLookupClearsRecoveryWithSameResolveSession(bool legacy)
    {
        var temp = Directory.CreateTempSubdirectory("lookup-recovery-test-");
        try
        {
            var journalPath = Path.Combine(temp.FullName, "progress.db");
            const string error = "The Settings folder does not identify a unique registered Resolve disk library";
            using (var journal = new ArchiveProgressJournal(journalPath, () => ["same-resolve"]))
            {
                journal.Begin("synthetic", 1, true);
                if (legacy) journal.Start("Library"); else journal.StartLibraryCheck();
                journal.PrepareResult(false, error);
            }
            // Legacy releases may already have marked the read-only failure as requiring review.
            if (legacy)
            {
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = journalPath, Pooling = false }.ToString());
                connection.Open(); using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE runs SET requiresReview=1; UPDATE steps SET state='Pending' WHERE name='Library';";
                cmd.ExecuteNonQuery();
            }
            var settings = new SettingsService(new DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")));
            var model = new ProjectArchiverViewModel(settings) { JournalFactory = () => new ArchiveProgressJournal(journalPath, () => ["same-resolve"]) };
            await model.EnterArchiverAsync(() => true);
            Assert.IsTrue(model.StartupRecoveryVisible);
            await model.EndStartupAsync();
            Assert.IsTrue(model.ArchiveResultVisible);
            model.CloseArchiveResult();
            Assert.IsFalse(model.ArchiveResultVisible);
            model.Dispose();
            using var next = new ArchiveProgressJournal(journalPath, () => ["same-resolve"]);
            Assert.IsNull(next.Recover(prepare: false));
            next.Begin("another project", 1, false);
            next.AcknowledgeEndedArchive();
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public void ConfirmedLibrarySwitchRemainsBlockedWhileNativeSessionIsUnverified()
    {
        var temp = Directory.CreateTempSubdirectory("switch-recovery-test-");
        try
        {
            var journalPath = Path.Combine(temp.FullName, "progress.db");
            using (var journal = new ArchiveProgressJournal(journalPath, () => ["same-resolve"]))
            {
                journal.Begin("synthetic", 1, true);
                journal.StartLibraryCheck(); journal.RecordLibrarySwitchRequest();
            }
            using var reopened = new ArchiveProgressJournal(journalPath, () => ["same-resolve"]);
            var prior = reopened.Recover()!;
            Assert.IsTrue(prior.Unsafe);
            Assert.IsTrue(prior.NativeSessionStillRunning);
            Assert.IsTrue(reopened.Recover(prepare: false)!.NativeSessionStillRunning);
            reopened.OpenInterruptedResult(prior.Id);
            Assert.ThrowsExactly<IOException>(() => reopened.AcknowledgeEndedArchive());
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task StartupRecoveryBlocksUnsafeNativeRunAndPreservesItOnInspection()
    {
        var temp = Directory.CreateTempSubdirectory("startup-native-test-");
        try
        {
            var journalPath = Path.Combine(temp.FullName, "progress.db");
            using (var journal = new ArchiveProgressJournal(journalPath, () => ["test-session"]))
            {
                journal.Begin("synthetic", 1, true);
                journal.Start("RemoveProjects");
            }
            using (var journal = new ArchiveProgressJournal(journalPath, () => ["test-session"]))
            {
                journal.CheckIntegrity();
                var prior = journal.Recover(prepare: false)!;
                Assert.IsTrue(prior.Unsafe);
                Assert.IsTrue(prior.NativeSessionStillRunning);
                StringAssert.Contains(prior.Details, "RemoveProjects: 0/1 Running");
                var progress = journal.OpenInterruptedResult(prior.Id);
                Assert.IsTrue(progress.Steps.Single(s => s.Key == "RemoveProjects").Running);
                Assert.ThrowsExactly<IOException>(() => journal.AcknowledgeEndedArchive());
            }
            var settings = new SettingsService(new DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")));
            var model = new ProjectArchiverViewModel(settings) { JournalFactory = () => new ArchiveProgressJournal(journalPath, () => ["test-session"]) };
            await model.EnterArchiverAsync(() => true);
            Assert.IsTrue(model.StartupRecoveryVisible);
            Assert.IsFalse(model.CanResumeStartup);
            Assert.IsFalse(model.ArchiveRunning);
            model.Dispose();
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task ArchiveConfirmationUsesActualOptionsAndRejectsAbsentOrChangedApproval()
    {
        var temp = Directory.CreateTempSubdirectory("confirmation-test-");
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(temp.FullName, "Work")).FullName;
            var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive")).FullName;
            var library = Directory.CreateDirectory(Path.Combine(temp.FullName, "Library")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(work, "Demo")).FullName;
            var source = Path.Combine(root, "material.txt"); File.WriteAllText(source, "untouched");
            var settings = new SettingsService(new DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
                { ProjectFolder = work, ArchiveFolder = archive, ResolveProjectFilesFolder = library };
            var project = new ProjectArchiverDataModel("Demo edit", "id", [root], 0, 0, 0, null) { MediaPoolComplete = true };
            project.SetSize(1024); project.SetExternalSize(0, true);
            var model = new ProjectArchiverViewModel(settings);
            model.DestinationReader = _ => new DiskCapacity(1000000000, 900000000, 0, false, false);
            model.SelectCard(project);
            await model.DestinationTask; await model.InventoryTask;
            model.ChangeProjectName = true; model.NewProjectName = "New edit"; model.IncludeProxy = true;
            var copy = (await model.GetArchiveConfirmationAsync())!;
            Assert.IsFalse(copy.Move);
            StringAssert.Contains(copy.Summary, "Mode: Copy");
            StringAssert.Contains(copy.Summary, "Demo edit");
            StringAssert.Contains(copy.Summary, Path.Combine(archive, "New edit"));
            StringAssert.Contains(copy.Summary, library);
            StringAssert.Contains(copy.Summary, "Proxy Media: Included");
            StringAssert.Contains(copy.Summary, "Render Cache: Not included");
            StringAssert.Contains(copy.Warning, "Copy keeps all original projects and files.");
            await model.ArchiveProjectAsync();
            Assert.IsFalse(model.ShowArchiveScreen);
            model.ToggleArchiveMode();
            var move = (await model.GetArchiveConfirmationAsync())!;
            Assert.IsTrue(move.Move);
            Assert.AreNotEqual(copy.Signature, move.Signature);
            StringAssert.Contains(move.Warning, "only after verification");
            await model.ArchiveProjectAsync(confirmedRequest: copy.Signature);
            Assert.IsFalse(model.ShowArchiveScreen);
            model.IncludeCache = true;
            Assert.AreNotEqual(move.Signature, (await model.GetArchiveConfirmationAsync())!.Signature);
            await model.ArchiveProjectAsync(confirmedRequest: move.Signature);
            Assert.IsFalse(model.ShowArchiveScreen);
            Assert.AreEqual(0, Directory.GetFileSystemEntries(archive).Length);
            Assert.AreEqual("untouched", File.ReadAllText(source));
            model.Dispose();
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task IncompleteMediaInventoryUsesDialogAndNeverStartsArchive()
    {
        var temp = Directory.CreateTempSubdirectory("archive-error-dialog-");
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(temp.FullName, "Work")).FullName;
            var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive")).FullName;
            var library = Directory.CreateDirectory(Path.Combine(temp.FullName, "Library")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(work, "Demo")).FullName;
            var file = Path.Combine(root, "material.txt"); File.WriteAllText(file, "untouched");
            var settings = new SettingsService(new DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
                { ProjectFolder = work, ArchiveFolder = archive, ResolveProjectFilesFolder = library };
            var project = new ProjectArchiverDataModel("Demo", "id", [root], 0, 0, 0, null) { MediaPoolComplete = false };
            project.SetSize(1024); project.SetExternalSize(0, true);
            var model = new ProjectArchiverViewModel(settings) { JournalFactory = () => throw new AssertFailedException("Archive started") };
            model.DestinationReader = _ => new DiskCapacity(1000000000, 900000000, 0, false, false);
            model.SelectCard(project);
            await model.DestinationTask; await model.InventoryTask;
            var confirmation = (await model.GetArchiveConfirmationAsync())!;
            var messages = new List<string>();
            await model.ArchiveProjectAsync(showArchiveError: message => { messages.Add(message); return Task.CompletedTask; }, confirmedRequest: confirmation.Signature);
            Assert.HasCount(1, messages);
            StringAssert.Contains(messages[0], "Media Pool inventory is incomplete");
            Assert.AreEqual("", model.ArchiveProgress);
            Assert.IsFalse(model.ShowArchiveProgress);
            Assert.IsFalse(model.ShowArchiveScreen);
            Assert.HasCount(0, Directory.GetFileSystemEntries(archive));
            Assert.AreEqual("untouched", File.ReadAllText(file));
            model.Dispose();
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task UnavailableSettingsCannotStartArchiveAndCanBeRetried()
    {
        var temp = Directory.CreateTempSubdirectory("settings-unavailable-");
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(temp.FullName, "Work")).FullName;
            var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive")).FullName;
            var library = Directory.CreateDirectory(Path.Combine(temp.FullName, "Library")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(work, "Demo")).FullName;
            var source = Path.Combine(root, "material.txt"); File.WriteAllText(source, "untouched");
            var path = Path.Combine(temp.FullName, "settings.db");
            var database = new DatabaseAdapter(path);
            var settings = new SettingsService(database) { ProjectFolder = work, ArchiveFolder = archive, ResolveProjectFilesFolder = library };
            var project = new ProjectArchiverDataModel("Demo", "id", [root], 0, 0, 0, null) { MediaPoolComplete = true };
            project.SetSize(1024); project.SetExternalSize(0, true);
            var model = new ProjectArchiverViewModel(settings) { JournalFactory = () => throw new AssertFailedException("Archive journal must not open") };
            model.DestinationReader = _ => new DiskCapacity(1000000000, 900000000, 0, false, false);
            model.SelectCard(project);
            await model.DestinationTask; await model.InventoryTask;
            var confirmation = (await model.GetArchiveConfirmationAsync())!;
            using (var locked = database.OpenConnection())
            {
                using var command = locked.CreateCommand();
                command.CommandText = "BEGIN EXCLUSIVE"; command.ExecuteNonQuery();
                var error = await Assert.ThrowsExactlyAsync<IOException>(async () => { await model.GetArchiveConfirmationAsync(); });
                StringAssert.Contains(error.Message, "Settings unavailable");
                string? reported = null;
                await model.ArchiveProjectAsync(showArchiveError: message => { reported = message; return Task.CompletedTask; }, confirmedRequest: confirmation.Signature);
                StringAssert.Contains(reported!, "Settings unavailable");
                await Assert.ThrowsExactlyAsync<IOException>(async () => await model.RecheckArchiveCapacityAsync());
                Assert.IsFalse(model.ShowArchiveScreen);
                Assert.AreEqual(0, Directory.GetFileSystemEntries(archive).Length);
                command.CommandText = "ROLLBACK"; command.ExecuteNonQuery();
            }
            await model.RecheckArchiveCapacityAsync();
            Assert.AreEqual(confirmation.Signature, (await model.GetArchiveConfirmationAsync())!.Signature);
            Assert.AreEqual("untouched", File.ReadAllText(source));
            model.Dispose();
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task KnownEstimateBlocksArchiveAndRecheckRestoresAvailability()
    {
        var temp = Directory.CreateTempSubdirectory("space-ui-test-");
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(temp.FullName, "Work")).FullName;
            var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive")).FullName;
            var root = Directory.CreateDirectory(Path.Combine(work, "Demo")).FullName;
            var settings = new SettingsService(new DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
                { ProjectFolder = work, ArchiveFolder = archive };
            const long gb = 1073741824;
            var active = new ProjectArchiverDataModel("Demo", "id", [root], 0, 0, 0, null) { MediaPoolComplete = true };
            active.SetSize(20 * gb); active.SetExternalSize(0, true);
            var model = new ProjectArchiverViewModel(settings);
            long free = 10 * gb;
            model.DestinationReader = _ => new DiskCapacity(100 * gb, free, 0, false, false) { VolumeName = "F:" };
            model.SelectCard(active);
            await model.DestinationTask; await model.InventoryTask;
            Assert.IsTrue(model.ArchiveCapacityBlocked);
            Assert.IsFalse(model.CanArchive);
            Assert.AreEqual(10 * gb, model.ArchiveUsage.MissingBytes);
            StringAssert.Contains(model.ArchiveCapacityWarning, "F:");
            StringAssert.Contains(model.ArchiveCapacityWarning, "10 GB");
            free = 25 * gb;
            await model.RecheckArchiveCapacityAsync();
            Assert.IsFalse(model.ArchiveCapacityBlocked);
            Assert.IsTrue(model.CanArchive);
            model.Dispose();
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public async Task ArchivedCardUsesMeasuredSizeAndConfiguredWorkingDestination()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var work = Directory.CreateDirectory(Path.Combine(temp.FullName, "Work")).FullName;
            var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive")).FullName;
            var folder = Directory.CreateDirectory(Path.Combine(archive, "Folder name.dra")).FullName;
            var settings = new SettingsService(new DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
            { ProjectFolder = work, ArchiveFolder = archive };
            using (var zip = ZipFile.Open(Path.Combine(folder, "project.drp"), ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("project.xml").Open()))
                writer.Write("<SM_Project><ProjectName>Resolve name</ProjectName></SM_Project>");
            var archived = ArchivedProjects.Scan(archive).Projects.Single();
            const long gb = 1073741824;
            archived.SetSize(15 * gb);
            var model = new ProjectArchiverViewModel(settings);
            string? queried = null;
            int scans = 0;
            model.DestinationReader = path =>
            {
                queried = path;
                return new DiskCapacity(100 * gb, 20 * gb, 0, false, false) { VolumeName = "Test" };
            };
            model.InventoryReader = (_, _, _) => { scans++; throw new InvalidOperationException("Restore must not scan optional media."); };
            model.SelectCard(archived);
            await model.DestinationTask;
            Assert.AreEqual(work, queried);
            Assert.AreEqual(0, scans);
            Assert.IsTrue(model.ShowRestoreSettings);
            Assert.IsFalse(model.ShowDetails);
            Assert.IsFalse(model.ShowArchiveSettings);
            Assert.AreEqual("Restore Project", model.TransferActionLabel);
            Assert.AreEqual("Folder name", model.PlannedArchiveName);
            Assert.AreEqual("15 GB", model.ArchiveTotalDisplay);
            Assert.AreEqual("Restore Disk Usage: Test", model.ArchiveUsage.Heading);
            Assert.AreEqual("5 GB", model.ArchiveUsage.AfterText);
            model.CycleNames();
            Assert.AreEqual("Resolve name", model.PlannedArchiveName);
            model.CycleNames();
            Assert.AreEqual("Folder name", model.PlannedArchiveName);
            model.ChangeProjectName = true;
            model.NewProjectName = "New name";
            Assert.AreEqual("New name", model.PlannedArchiveName);
            model.ToggleDetails(archived);
            Assert.IsTrue(model.ShowDetails);
            Assert.IsFalse(model.ShowRestoreSettings);
            model.Dispose();

            var active = new ProjectArchiverDataModel("Active", "id", [work], 0, 0, 1, null);
            var activeModel = new ProjectArchiverViewModel(settings);
            activeModel.DestinationReader = path =>
            {
                queried = path;
                return new DiskCapacity(100 * gb, 20 * gb, 0, false, false);
            };
            activeModel.SelectCard(active);
            await activeModel.DestinationTask;
            await activeModel.InventoryTask;
            Assert.AreEqual(archive, queried);
            Assert.IsTrue(activeModel.ShowArchiveSettings);
            activeModel.Dispose();
        }
        finally { temp.Delete(true); }
    }
}
