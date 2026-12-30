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

    private static Dictionary<string, string> ReadSettings(DatabaseAdapter database)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings";
        using var reader = command.ExecuteReader();
        var settings = new Dictionary<string, string>();
        while (reader.Read())
            settings.Add(reader.GetString(0), reader.GetString(1));
        return settings;
    }

    [TestMethod]
    public void FirstStartCreatesEmptyFolderSettings()
    {
        var settings = ReadSettings(new DatabaseAdapter(DatabasePath));

        Assert.HasCount(3, settings);
        Assert.AreEqual("", settings["project_folder"]);
        Assert.AreEqual("", settings["resolve_project_files_folder"]);
        Assert.AreEqual("", settings["archive_folder"]);
    }

    [TestMethod]
    public void RepeatedInitializationOnlyAddsMissingSettings()
    {
        var database = new DatabaseAdapter(DatabasePath);
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DELETE FROM settings WHERE key = 'resolve_project_files_folder';
                UPDATE settings SET value = 'Projects' WHERE key = 'project_folder';
                UPDATE settings SET value = 'Archive' WHERE key = 'archive_folder';
                INSERT INTO settings VALUES ('other', 'keep');
                """;
            command.ExecuteNonQuery();
        }

        for (var i = 0; i < 2; i++)
        {
            var settings = ReadSettings(new DatabaseAdapter(DatabasePath));
            Assert.HasCount(4, settings);
            Assert.AreEqual("Projects", settings["project_folder"]);
            Assert.AreEqual("", settings["resolve_project_files_folder"]);
            Assert.AreEqual("Archive", settings["archive_folder"]);
            Assert.AreEqual("keep", settings["other"]);
        }
    }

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
        Assert.AreEqual("", second.ResolveProjectFilesFolder);
        second.ResolveProjectFilesFolder = "/Library/Resolve Projects";

        var third = Start();
        Assert.AreEqual(first.ProjectFolder, third.ProjectFolder);
        Assert.AreEqual("/Library/Resolve Projects", third.ResolveProjectFilesFolder);
        Assert.AreEqual(first.ArchiveFolder, third.ArchiveFolder);
        third.ProjectFolder = "";

        var fourth = Start();
        Assert.AreEqual("", fourth.ProjectFolder);
        Assert.AreEqual(third.ResolveProjectFilesFolder, fourth.ResolveProjectFilesFolder);
        Assert.AreEqual(first.ArchiveFolder, fourth.ArchiveFolder);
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
