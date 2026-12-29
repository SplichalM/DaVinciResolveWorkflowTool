using DaVinciResolveWorkflowTool.Features.Settings.Services;
using DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;
using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public sealed class DatabaseTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private string DatabasePath => Path.Combine(root.FullName, "app", "workflow.db");

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    [TestMethod]
    public void InitializationCreatesVersionedDatabaseAndCanRepeat()
    {
        for (var i = 0; i < 2; i++)
        {
            var database = new DatabaseAdapter(DatabasePath);
            Assert.IsTrue(File.Exists(DatabasePath));
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            Assert.AreEqual(1L, command.ExecuteScalar());
        }
    }

    [TestMethod]
    public void FolderChangesSurviveRestartIndependently()
    {
        SettingsViewModel Start() => new ShellViewModel(
            new SettingsService(new DatabaseAdapter(DatabasePath))).Settings;

        var first = Start();
        Assert.AreEqual("", first.ProjectFolder);
        Assert.AreEqual("", first.ArchiveFolder);
        first.ProjectFolder = "D:/Střih/O'Brien";
        first.ArchiveFolder = "/Volumes/Archive 1";

        var second = Start();
        Assert.AreEqual(first.ProjectFolder, second.ProjectFolder);
        Assert.AreEqual(first.ArchiveFolder, second.ArchiveFolder);
        second.ProjectFolder = "";

        var third = Start();
        Assert.AreEqual("", third.ProjectFolder);
        Assert.AreEqual(first.ArchiveFolder, third.ArchiveFolder);
    }

    [TestMethod]
    public void NewerSchemaIsRejectedWithoutDowngrading()
    {
        var database = new DatabaseAdapter(DatabasePath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version = 999";
        command.ExecuteNonQuery();

        Assert.ThrowsExactly<InvalidDataException>(() => new DatabaseAdapter(DatabasePath));
        command.CommandText = "PRAGMA user_version";
        Assert.AreEqual(999L, command.ExecuteScalar());
    }
}
