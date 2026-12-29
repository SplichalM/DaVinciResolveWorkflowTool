using DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;

namespace DaVinciResolveWorkflowTool.Features.Settings.Services;

public sealed class SettingsService(DatabaseAdapter database)
{
    public string ProjectFolder
    {
        get => Read("project_folder");
        set => Write("project_folder", value);
    }

    public string ResolveProjectFilesFolder
    {
        get => Read("resolve_project_files_folder");
        set => Write("resolve_project_files_folder", value);
    }

    public string ArchiveFolder
    {
        get => Read("archive_folder");
        set => Write("archive_folder", value);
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
    }
}
