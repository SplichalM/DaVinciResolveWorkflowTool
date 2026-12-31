using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Data.Sqlite;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

public sealed class ProjectArchiverService
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public (Project[] Projects, int Warnings) Scan(string library, string work, CancellationToken token = default, Action? copiedChunk = null, bool includeUnmapped = false)
    {
        if (token.IsCancellationRequested) return ([], 0);
        if (!Path.IsPathFullyQualified(library) || !Path.IsPathFullyQualified(work))
            throw new ArgumentException("Select both folders.");
        library = Path.GetFullPath(library);
        work = Path.GetFullPath(work);
        if (!Directory.Exists(library) || !Directory.Exists(work)) return ([], 1);
        try
        {
            ProjectSnapshot.CheckPath(library);
            ProjectSnapshot.CheckPath(work);
        }
        catch (Exception e) when (IsFileError(e)) { return ([], 1); }
        var temp = Path.GetRelativePath(library, Path.GetTempPath());
        if (!Path.IsPathRooted(temp) && temp != ".." &&
            !temp.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Temporary files would be inside the library.");
        var users = Path.Combine(library, "Users");
        if (!Directory.Exists(users)) return ([], 1);
        try { ProjectSnapshot.CheckPath(users); }
        catch (Exception e) when (IsFileError(e)) { return ([], 1); }
        var projects = new List<Project>();
        int warnings = 0;
        var pending = new Stack<string>();
        foreach (var user in Directory.GetDirectories(users))
        {
            if (token.IsCancellationRequested) return ([], 0);
            try
            {
                ProjectSnapshot.CheckPath(user);
                var folder = Path.Combine(user, "Projects");
                ProjectSnapshot.CheckPath(folder);
                pending.Push(folder);
            }
            catch (Exception e) when (IsFileError(e)) { warnings++; }
        }

        try
        {
        while (pending.TryPop(out var folder))
        {
            if (token.IsCancellationRequested) { foreach (var item in projects) item.DisposeThumbnails(); return ([], 0); }
            try
            {
                ProjectSnapshot.CheckPath(folder);
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                {
                    if (token.IsCancellationRequested) { foreach (var item in projects) item.DisposeThumbnails(); return ([], 0); }
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) { warnings++; continue; }
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                    else if (Paths.Equals(entry.Name, "Project.db"))
                    {
                        try
                        {
                            var result = ProjectSnapshot.Read(entry.FullName, token,
                                db => Load(db, work, token, includeUnmapped), copiedChunk);
                            if (result.Incomplete) warnings++;
                            if (result.Project != null)
                            {
                                var project = result.Project with { ProjectFileFolder = folder };
                                if (IsProvenPrivateTransfer(project, library)) project.DisposeThumbnails();
                                else projects.Add(project);
                            }
                        }
                        catch (Exception e) when (IsFileError(e) || e is SqliteException or InvalidDataException)
                        { warnings++; }
                    }
                }
            }
            catch (Exception e) when (IsFileError(e)) { warnings++; }
        }

        }
        catch
        {
            foreach (var project in projects) project.DisposeThumbnails();
            throw;
        }
        var counts = projects.SelectMany(p => p.Roots).CountBy(x => x, Paths).ToDictionary(Paths);
        return (projects.Select(p => p with { Shared = p.Roots.Any(root => counts[root] > 1) })
            .ToArray(), warnings);
    }

    // A real user project must never disappear just because its name resembles a temporary
    // project. Require the reserved, root-level transfer container AND both independently
    // stored working paths inside the same verified disposable cleanup directory.
    internal static bool IsProvenPrivateTransfer(Project project, string library)
    {
        try
        {
            var relative = Path.GetRelativePath(library, project.ProjectFileFolder).Split(Path.DirectorySeparatorChar);
            if (relative.Length != 5 || !Paths.Equals(relative[0], "Users") || !Paths.Equals(relative[2], "Projects") ||
                !System.Text.RegularExpressions.Regex.IsMatch(relative[3], @"^__WorkflowTool_ArchiveTransfer_[0-9a-f]{32}$")) return false;
            if (project.OfflineCachePath is not string cache || project.OfflineGalleryPath is not string gallery ||
                !Path.IsPathFullyQualified(cache) || !Path.IsPathFullyQualified(gallery)) return false;
            cache = Path.GetFullPath(cache); gallery = Path.GetFullPath(gallery);
            var cleanup = Path.GetDirectoryName(cache);
            if (cleanup == null || !Paths.Equals(cleanup, Path.GetDirectoryName(gallery)) ||
                !Paths.Equals(Path.GetFileName(cache), "CacheClip") || !Paths.Equals(Path.GetFileName(gallery), "Gallery") ||
                !Path.GetFileName(cleanup).StartsWith("cleanup-", StringComparison.Ordinal)) return false;
            var scratch = Path.GetDirectoryName(cleanup);
            if (scratch == null || !(Path.GetFileName(scratch).StartsWith("resolve-archive-", StringComparison.Ordinal) ||
                Path.GetFileName(scratch).StartsWith("resolve-shared-archive-", StringComparison.Ordinal)) ||
                !Paths.Equals(Path.GetDirectoryName(scratch), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))) return false;
            ArchiveFileTransfer.Check(cache); ArchiveFileTransfer.Check(gallery);
            return Directory.Exists(cache) && Directory.Exists(gallery);
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    }

    public static IEnumerable<IGrouping<string, Project>> SizeGroups(IEnumerable<Project> projects) =>
        projects.Where(p => p.Roots.Length == 1).GroupBy(p => p.Roots[0], Paths);

    private static bool IsFileError(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException;

    public static DirectoryInfo? OpenTarget(Project project)
    {
        if (project.Roots.Length != 1) return null;
        var folder = new DirectoryInfo(project.Roots[0]);
        if (!folder.Exists || folder.Parent == null) return null;
        ProjectSnapshot.CheckPath(folder.Parent.FullName);
        ProjectSnapshot.CheckPath(folder.FullName);
        return folder;
    }

    internal sealed record FolderMeasurement(long? Bytes, long? OwnedBytes, IReadOnlySet<string>? ActualFiles, PhysicalPath[]? Scopes = null);
    public static long? Measure(string root, CancellationToken token = default) => MeasureFolder(root, token).Bytes;

    internal static FolderMeasurement MeasureFolder(string root, CancellationToken token = default, bool includeLinks = true)
    {
        try
        {
            if (token.IsCancellationRequested) return new(null, null, null);
            long bytes = 0, ownedBytes = 0;
            var files = new HashSet<string>(ArchiveFileTransfer.Paths);
            var scopes = new List<PhysicalPath>();
            foreach (var (actual, _, length) in PhysicalPathSafety.EnumerateTree(root, token, scopes.Add, includeLinks))
            {
                if (!files.Add(actual)) continue;
                bytes = checked(bytes + length);
                if (ArchiveFileTransfer.Inside(root, actual)) ownedBytes = checked(ownedBytes + length);
            }
            return new(bytes, ownedBytes, files, scopes.Distinct().ToArray());
        }
        catch (Exception e) when (IsFileError(e) || e is OverflowException) { return new(null, null, null); }
    }

    private static (Project? Project, bool Incomplete) Load(
        SqliteConnection db, string work, CancellationToken token, bool includeUnmapped)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT ProjectName, SM_Project_id FROM SM_Project LIMIT 2";
        string name, id;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read() || row[0] is not string title || string.IsNullOrWhiteSpace(title)
                || row.IsDBNull(1)) throw new InvalidDataException();
            name = title;
            id = row[1] switch
            {
                byte[] blob => Convert.ToHexString(blob),
                string text => text,
                long number => number.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => throw new InvalidDataException()
            };
            if (string.IsNullOrWhiteSpace(id) || row.Read()) throw new InvalidDataException();
        }

        var media = new HashSet<string>(Paths);
        var roots = new HashSet<string>(Paths);
        bool incomplete = false, timelinePathsComplete = true;
        try
        {
            command.CommandText = "SELECT MediaFilePath FROM Sm2TiItem WHERE typeof(MediaFilePath)='text'";
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if (token.IsCancellationRequested) return (null, false);
                var path = rows.GetString(0);
                if (string.IsNullOrEmpty(path)) continue; // Internal, non-file timeline items.
                if (!Path.IsPathFullyQualified(path) || Path.EndsInDirectorySeparator(path))
                { timelinePathsComplete = false; continue; }
                try
                {
                    path = Path.GetFullPath(path);
                    if (!media.Add(path)) continue;
                    var relative = Path.GetRelativePath(work, path);
                    int split = relative.IndexOf(Path.DirectorySeparatorChar);
                    if (ArchiveFileTransfer.Inside(work, path) && split > 0)
                        roots.Add(Path.Combine(work, relative[..split]));
                }
                catch (Exception e) when (IsFileError(e)) { incomplete = true; timelinePathsComplete = false; }
            }
        }
        catch (SqliteException) { incomplete = true; timelinePathsComplete = false; }

        long? timelines = null;
        DateTimeOffset? modified = null;
        try
        {
            command.CommandText = "SELECT COUNT(*) FROM Sm2Timeline";
            timelines = (long?)command.ExecuteScalar();
        }
        catch (SqliteException) { incomplete = true; }
        try
        {
            command.CommandText = "SELECT LastModTimeInSecs FROM SM_Project";
            if (command.ExecuteScalar() is long seconds and > 0 and <= 253402300799)
                modified = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (SqliteException) { incomplete = true; }

        if (token.IsCancellationRequested) return (null, false);
        var inventory = MediaPoolPaths.Read(db, token);
        // Prefer the timeline-derived root. For a project without an internal timeline path,
        // Media Pool dependencies can identify its working folder even before the first edit.
        if (roots.Count == 0)
            foreach (var path in inventory.Paths)
            {
                if (!ArchiveFileTransfer.Inside(work, path)) continue;
                var relative = Path.GetRelativePath(work, path);
                var split = relative.IndexOf(Path.DirectorySeparatorChar);
                if (split > 0) roots.Add(Path.Combine(work, relative[..split]));
            }
        if (roots.Count == 0 && !includeUnmapped) return (null, incomplete);
        var required = media.Concat(inventory.Paths).Distinct(Paths).ToArray();
        int external = required.Count(path => !roots.Any(root => ArchiveFileTransfer.Inside(root, path)));
        var setup = ProjectSetup.Read(db);
        var workingPaths = ProjectSetup.ReadPaths(db);
        var project = new Project(name, id, roots.Order(Paths).ToArray(),
            media.Count, external, timelines, modified)
        { Created = setup.Created, MonitoringBits = setup.MonitoringBits, TimelinePaths = media.ToArray(), TimelinePathsComplete = timelinePathsComplete, MediaPoolPaths = inventory.Paths, MediaPoolComplete = inventory.Complete && timelinePathsComplete, OfflineCachePath = workingPaths.Cache, OfflineProxyPath = workingPaths.Proxy, OfflineGalleryPath = workingPaths.Gallery };
        if (token.IsCancellationRequested) return (null, false);
        if (!includeUnmapped && timelines > 0)
        {
            try
            {
                var formats = TimelineFormats.Read(db);
                project = project with { Resolutions = formats.Resolutions, Rates = formats.Rates };
            }
            catch (SqliteException) { incomplete = true; }
        }
        if (token.IsCancellationRequested) return (null, false);
        return (includeUnmapped ? project : project with { Thumbnails = ProjectThumbnail.Read(db, token) }, incomplete);
    }
}
