using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter;

public sealed class DatabaseAdapter
{
    private const int CurrentVersion = 1;
    private readonly string connectionString;
    private readonly string databasePath;
    private readonly bool protect;
    public string? RecoveryNotice { get; private set; }
    public string? BackupWarning { get; private set; }

    public static DatabaseAdapter OpenLocal()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create);
        if (string.IsNullOrEmpty(root))
            throw new DirectoryNotFoundException("Local application data directory is unavailable.");

        return new DatabaseAdapter(Path.Combine(root, "DaVinciResolveWorkflowTool", "workflow.db"), protect: true);
    }

    public DatabaseAdapter(string path, bool protect = false)
    {
        var fullPath = Path.GetFullPath(path);
        databasePath = fullPath;
        this.protect = protect;
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Pooling = false
        }.ToString();
        if (protect) VerifyOrRestore();
        Initialize();
        if (protect)
        {
            using var connection = OpenConnection();
            UpdateBackup(connection);
        }
    }

    private sealed class IntegrityException(string message) : IOException(message);
    private static void CheckIntegrity(SqliteConnection connection, bool requireCurrent)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check";
        using (var reader = command.ExecuteReader())
            if (!reader.Read() || reader.GetString(0) != "ok" || reader.Read()) throw new IntegrityException("Settings database integrity check failed.");
        command.CommandText = "PRAGMA user_version";
        var version = (long)command.ExecuteScalar()!;
        if (version < 0 || version > CurrentVersion) throw new NotSupportedException("Unsupported settings database version: " + version);
        if (requireCurrent && version != CurrentVersion) throw new IntegrityException("Verified settings backup has no supported schema.");
        if (version == CurrentVersion)
        {
            command.CommandText = "SELECT count(*) FROM settings WHERE key IS NULL OR value IS NULL";
            if ((long)command.ExecuteScalar()! != 0) throw new IntegrityException("Invalid settings records.");
        }
    }
    private static void CheckFile(string file, bool backup)
    {
        if (!File.Exists(file) || new FileInfo(file).Length == 0) throw new IntegrityException("Settings database is missing or empty: " + file);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file,
            Mode = backup ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open(); CheckIntegrity(connection, backup);
    }
    private void VerifyOrRestore()
    {
        var backup = databasePath + ".verified-backup";
        var marker = databasePath + ".restore-pending";
        if (!File.Exists(databasePath) && !File.Exists(backup) && !File.Exists(marker)) return;
        try
        {
            if (File.Exists(marker)) throw new IntegrityException("A settings restore was interrupted.");
            CheckFile(databasePath, false);
            return;
        }
        catch (Exception ex) when (ex is IntegrityException || ex is SqliteException sql && sql.SqliteErrorCode is 11 or 26)
        {
            if (!File.Exists(backup)) throw new IOException("Settings database is damaged; no verified backup exists. Original files retained.", ex);
            CheckFile(backup, true);
            var parent = Path.GetDirectoryName(databasePath)!;
            var quarantine = Path.Combine(parent, "settings-recovery-" + Guid.NewGuid().ToString("N"));
            var staged = databasePath + ".restore-" + Guid.NewGuid().ToString("N");
            File.Copy(backup, staged, false); CheckFile(staged, true);
            if (!File.Exists(marker))
            {
                using var pending = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                pending.Write(System.Text.Encoding.UTF8.GetBytes("verified-settings-restore-v1")); pending.Flush(true);
            }
            else if (File.ReadAllText(marker) != "verified-settings-restore-v1") throw new IOException("Unrecognized settings recovery marker. No original data changed.");
            Directory.CreateDirectory(quarantine);
            // Preserve the damaged primary and SQLite sidecars before installing a verified copy.
            foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            {
                var original = databasePath + suffix;
                if (File.Exists(original)) File.Move(original, Path.Combine(quarantine, Path.GetFileName(original)));
            }
            File.Move(staged, databasePath);
            CheckFile(databasePath, false);
            File.Delete(marker);
            RecoveryNotice = "Settings restored from the last verified backup. Original files retained in " + quarantine;
        }
    }

    internal void UpdateBackup(SqliteConnection source)
    {
        if (!protect) return;
        var backup = databasePath + ".verified-backup";
        var staged = backup + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = staged, Pooling = false }.ToString()))
            {
                copy.Open(); source.BackupDatabase(copy); CheckIntegrity(copy, true);
            }
            File.Move(staged, backup, overwrite: true);
            BackupWarning = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or NotSupportedException)
        { BackupWarning = "Settings saved, but a verified backup could not be updated: " + ex.Message; }
    }

    internal SqliteConnection OpenSettingsReadConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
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
