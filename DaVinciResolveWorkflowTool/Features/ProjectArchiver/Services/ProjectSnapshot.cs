using System;
using System.IO;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class ProjectSnapshot
{
    internal static void CheckPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Linked entry.");
    }

    private static (long Length, DateTime Written, DateTime Created) Inspect(string source)
    {
        CheckPath(source);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            try { File.GetAttributes(source + suffix); }
            catch (FileNotFoundException) { continue; }
            throw new IOException("SQLite sidecar present.");
        }
        var file = new FileInfo(source);
        return (file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }

    public static T Read<T>(string source, CancellationToken token, Func<SqliteConnection, T> query, Action? copiedChunk = null, string? expectedSha256 = null)
    {
        if (token.IsCancellationRequested) return default!;
        var before = Inspect(source);
        var directory = new ScratchWorkspace("catalog-");
        try
        {
            var copy = directory.NewPath("snapshot.db");
            string? copiedHash = null;
            using (var input = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = File.Open(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var identity = OperatingSystem.IsWindows() ? PhysicalPathSafety.FromHandle(output.SafeFileHandle, copy) : null;
                using var digest = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                try
                {
                    if (before != Inspect(source)) throw new IOException();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer)) != 0)
                    {
                        if (token.IsCancellationRequested) return default!;
                        output.Write(buffer, 0, read);
                        digest.AppendData(buffer, 0, read);
                        copiedChunk?.Invoke();
                        if (output.Length > before.Length) throw new IOException();
                    }
                    if (token.IsCancellationRequested) return default!;
                    if (output.Length != before.Length || before != Inspect(source)) throw new IOException();
                }
                finally
                {
                    output.Flush();
                    copiedHash = Convert.ToHexString(digest.GetHashAndReset());
                    output.Dispose();
                    directory.Record(copy, identity, copiedHash);
                }
            }

            if (token.IsCancellationRequested) return default!;
            if (expectedSha256 != null && !string.Equals(expectedSha256, copiedHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The saved project database changed since export. Working folders are unverified.");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF;";
            command.ExecuteNonQuery();
            return query(db);
        }
        finally { directory.TryCleanup(); }
    }
}
