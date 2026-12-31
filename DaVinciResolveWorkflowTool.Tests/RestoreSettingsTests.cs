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
            var copy = model.GetArchiveConfirmation()!;
            Assert.IsFalse(copy.Move);
            StringAssert.Contains(copy.Summary, "Mode: Copy");
            StringAssert.Contains(copy.Summary, "Demo edit");
            StringAssert.Contains(copy.Summary, Path.Combine(archive, "New edit"));
            StringAssert.Contains(copy.Summary, library);
            StringAssert.Contains(copy.Summary, "Proxy Media: Included");
            StringAssert.Contains(copy.Summary, "Render Cache: Not included");
            StringAssert.Contains(copy.Warning, "Original projects and files: Retained");
            await model.ArchiveProjectAsync();
            Assert.IsFalse(model.ShowArchiveScreen);
            model.ToggleArchiveMode();
            var move = model.GetArchiveConfirmation()!;
            Assert.IsTrue(move.Move);
            Assert.AreNotEqual(copy.Signature, move.Signature);
            StringAssert.Contains(move.Warning, "Removed only after verification");
            await model.ArchiveProjectAsync(confirmedRequest: copy.Signature);
            Assert.IsFalse(model.ShowArchiveScreen);
            model.IncludeCache = true;
            Assert.AreNotEqual(move.Signature, model.GetArchiveConfirmation()!.Signature);
            await model.ArchiveProjectAsync(confirmedRequest: move.Signature);
            Assert.IsFalse(model.ShowArchiveScreen);
            Assert.AreEqual(0, Directory.GetFileSystemEntries(archive).Length);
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
