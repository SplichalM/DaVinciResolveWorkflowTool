using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class SavedWorkingPathReader
{
    internal static string Read(string path, string id, string hash)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFileName(path) != "Project.db" ||
            !Guid.TryParse(id, out var expected) || expected == Guid.Empty || hash.Length != 64)
            throw new IOException("Invalid saved project identity request.");
        ArchiveFileTransfer.Check(path);
        return ProjectSnapshot.Read(path, CancellationToken.None, db =>
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT SM_Project_id FROM SM_Project LIMIT 2";
            using (var row = command.ExecuteReader())
                if (!row.Read() || row[0] is not string value || !Guid.TryParse(value, out var actual) || actual != expected || row.Read())
                    throw new IOException("Saved project identity differs from the native project.");
            var paths = ProjectSetup.TryReadPaths(db) ?? throw new IOException("Saved working folders unavailable.");
            return JsonSerializer.Serialize(new { paths.Cache, paths.Gallery, paths.Proxy });
        }, expectedSha256: hash);
    }
}
