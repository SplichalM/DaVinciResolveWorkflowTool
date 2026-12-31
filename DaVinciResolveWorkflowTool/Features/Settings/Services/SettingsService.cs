using DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;
using System.Collections.Generic;
using System.IO;

namespace DaVinciResolveWorkflowTool.Features.Settings.Services;

public sealed class SettingsService(DatabaseAdapter database)
{
    public string ProjectFolder
    {
        get => Read(SettingDefaults.ProjectFolder);
        set => Write(SettingDefaults.ProjectFolder, value);
    }

    public string ResolveProjectFilesFolder
    {
        get => Read(SettingDefaults.ResolveProjectFilesFolder);
        set => Write(SettingDefaults.ResolveProjectFilesFolder, value);
    }

    public string ArchiveFolder
    {
        get => Read(SettingDefaults.ArchiveFolder);
        set => Write(SettingDefaults.ArchiveFolder, value);
    }

    internal sealed record FolderSettings(string ProjectFolder, string ArchiveFolder, string ResolveProjectFilesFolder);

    internal FolderSettings ReadFolders()
    {
        using var connection = database.OpenSettingsReadConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM settings WHERE key IN ($work, $archive, $library)";
        command.Parameters.AddWithValue("$work", SettingDefaults.ProjectFolder);
        command.Parameters.AddWithValue("$archive", SettingDefaults.ArchiveFolder);
        command.Parameters.AddWithValue("$library", SettingDefaults.ResolveProjectFilesFolder);
        using var reader = command.ExecuteReader();
        var values = new Dictionary<string, string>();
        while (reader.Read()) values.Add(reader.GetString(0), reader.GetString(1));
        if (values.Count != 3) throw new IOException("Required folder settings are missing.");
        return new(values[SettingDefaults.ProjectFolder], values[SettingDefaults.ArchiveFolder], values[SettingDefaults.ResolveProjectFilesFolder]);
    }

    private string Read(string key)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM settings WHERE key = $key";
        command.Parameters.AddWithValue("$key", key);
        return (string?)command.ExecuteScalar() ?? string.Empty;
    }

    private void Write(string key, string value)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
        database.UpdateBackup(connection);
    }
}
