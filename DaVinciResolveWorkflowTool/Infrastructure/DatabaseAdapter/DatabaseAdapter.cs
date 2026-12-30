using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;

public sealed class DatabaseAdapter
{
    private const int CurrentVersion = 1;
    private readonly string connectionString;

    public static DatabaseAdapter OpenLocal()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create);
        if (string.IsNullOrEmpty(root))
            throw new DirectoryNotFoundException("Local application data directory is unavailable.");

        return new DatabaseAdapter(Path.Combine(root, "DaVinciResolveWorkflowTool", "workflow.db"));
    }

    public DatabaseAdapter(string path)
    {
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false
        }.ToString();
        Initialize();
    }

    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var version = (long)command.ExecuteScalar()!;
        if (version < 0 || version > CurrentVersion)
            throw new InvalidDataException($"Unsupported database version {version}.");

        if (version == 0)
        {
            command.CommandText = """
                CREATE TABLE settings (
                    key TEXT PRIMARY KEY NOT NULL,
                    value TEXT NOT NULL
                );
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        command.CommandText = "INSERT INTO settings (key, value) VALUES ($key, $value) ON CONFLICT(key) DO NOTHING";
        var key = command.Parameters.Add("$key", SqliteType.Text);
        var value = command.Parameters.Add("$value", SqliteType.Text);
        foreach (var setting in SettingDefaults.All)
        {
            key.Value = setting.Key;
            value.Value = setting.Value;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }
}
