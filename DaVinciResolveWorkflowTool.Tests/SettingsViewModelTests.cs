using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public sealed class SettingsViewModelTests
{
    [TestMethod]
    public void FolderPathsStartEmptyAndChangeIndependently()
    {
        var settings = new SettingsViewModel();
        Assert.AreEqual(string.Empty, settings.ProjectFolder);
        Assert.AreEqual(string.Empty, settings.ArchiveFolder);

        settings.ResolveProjectFilesFolder = "Resolve Projects";
        settings.ProjectFolder = "Projects";
        settings.ArchiveFolder = "Archive";
        Assert.AreEqual("Projects", settings.ProjectFolder);

        settings.ProjectFolder = string.Empty;
        Assert.AreEqual(string.Empty, settings.ProjectFolder);
        Assert.AreEqual("Resolve Projects", settings.ResolveProjectFilesFolder);
        Assert.AreEqual("Archive", settings.ArchiveFolder);
    }

    [TestMethod]
    public void OnlyChangedFolderRaisesNotification()
    {
        var settings = new SettingsViewModel();
        var notifications = new List<string?>();
        settings.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);

        settings.ArchiveFolder = "Archive";
        settings.ArchiveFolder = "Archive";
        settings.ResolveProjectFilesFolder = "Resolve Projects";
        settings.ProjectFolder = "Projects";

        CollectionAssert.AreEqual(
            new[]
            {
                nameof(SettingsViewModel.ArchiveFolder),
                nameof(SettingsViewModel.ResolveProjectFilesFolder),
                nameof(SettingsViewModel.ProjectFolder)
            },
            notifications);
    }
}
