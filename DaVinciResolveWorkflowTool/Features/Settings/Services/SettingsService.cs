using DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;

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
