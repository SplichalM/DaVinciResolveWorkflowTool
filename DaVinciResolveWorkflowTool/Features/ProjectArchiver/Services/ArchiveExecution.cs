using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal sealed record ArchiveOutcome(string Folder, bool SourceRemoved, string? Warning = null);
internal sealed class ArchiveExecution(IArchiveResolve resolve)
{
    internal const string IncompleteMarker = ".archive-incomplete";
    internal const string Manifest = ".archive-checksums.json";
    private static readonly StringComparer Paths = ArchiveFileTransfer.Paths;

    internal async Task<ArchiveOutcome> ExecuteAsync(Project project, string work, string archive, string library,
        ArchiveOptions options, Action<string>? progress, CancellationToken token, bool checkLibrary = true)
    {
        if (project.IsArchived || project.Roots.Length != 1) throw new IOException("Project has no unique working folder.");
        if (options.Move && project.Shared) throw new IOException("Move is not available for a shared project folder. Use Copy.");
        ArchiveFileTransfer.Name(options.FolderName);
        if (string.IsNullOrWhiteSpace(options.ResolveName)) throw new IOException("Project name is empty.");
        if (checkLibrary && (!Path.IsPathFullyQualified(library) || !Directory.Exists(library)))
            throw new IOException("Resolve project library is missing.");
        var root = Path.GetFullPath(project.Roots[0]);
        if (checkLibrary && (ArchiveFileTransfer.Inside(root, library) || ArchiveFileTransfer.Inside(library, root)))
            throw new IOException("Project folder overlaps the Resolve library.");
        if (checkLibrary && options.Move) CheckShared(project, work, library, token);
        Dictionary<string, SourceEntry>? originalState = null;
        var archiveRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive));
        var scratch = Directory.CreateTempSubdirectory("resolve-archive-");
        string snapshot = Path.Combine(scratch.FullName, "source.drp");
        string? staging = null;
        bool published = false;
        string? quarantine = null;
        try
        {
            progress?.Invoke("Preparing Resolve project");
            var live = await resolve.SnapshotAsync(project.Name, project.Id, snapshot, token);
            ValidateDrp(snapshot);
            token.ThrowIfCancellationRequested();
            if (options.Move) originalState = SourceState(root, token);
            string? database = checkLibrary ? Path.Combine(project.ProjectFileFolder, "Project.db") : null;
            var dbHash = options.Move && database != null ? ArchiveFileTransfer.Hash(database, token) : null;
            // Resolve's live Media Pool is authoritative; also retain the independently discovered source dependencies.
            var mandatory = live.Media.Concat(project.AllMediaPaths).Distinct(Paths).ToArray();
            progress?.Invoke("Building file list");
            var plan = ArchiveFileTransfer.Build(project, work, archive, options, mandatory, live.Proxies, token);
            var free = ProjectVolume.Read(archiveRoot).Capacity;
            if (!free.Ready || checked(plan.Bytes + new FileInfo(snapshot).Length + 16 * 1024 * 1024) > free.Free)
                throw new IOException("Not enough free space for the files and exported Resolve project.");
            staging = Path.Combine(archiveRoot, ".archive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            using (new FileStream(Path.Combine(staging, IncompleteMarker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            var hashes = ArchiveFileTransfer.Copy(plan, staging, progress, token);
            progress?.Invoke("Verifying SHA-256 checksums");
            ArchiveFileTransfer.Verify(plan, staging, hashes, false, token);
            token.ThrowIfCancellationRequested();
            // The final pathname must already exist when Resolve relinks the media.
            Directory.Move(staging, plan.Destination);
            staging = plan.Destination;
            var drp = Path.Combine(plan.Destination, "project.drp");
            for (int suffix = 1; File.Exists(drp) || Directory.Exists(drp); suffix++)
                drp = Path.Combine(plan.Destination, $"project-archive-{suffix}.drp");
            var liveMedia = live.Media.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Media[p], Paths);
            var liveProxies = options.Proxy
                ? live.Proxies.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Proxies[p], Paths)
                : new Dictionary<string, string>(Paths);
            progress?.Invoke("Relinking and reopening archived Resolve project");
            var cleanupWarning = await resolve.RelinkAsync(project.Name, project.Id, options.ResolveName, snapshot, drp,
                plan.CacheFolder, plan.ProxyFolder,
                Path.Combine(plan.Destination, "Gallery"), liveMedia, liveProxies, options.Proxy, live.ProxyLinks, token);
            ValidateDrp(drp);
            progress?.Invoke("Verifying final archive");
            ArchiveFileTransfer.Verify(plan, plan.Destination, hashes, false, token);
            var drpHash = ArchiveFileTransfer.Hash(drp, token);
            var copied = plan.Files.ToDictionary(f => f.Relative, f => hashes[f.Source], Paths);
            var manifest = new
            {
                Version = 1, SourceProjectId = project.Id, ProjectName = options.ResolveName, ProjectFile = Path.GetFileName(drp),
                Files = SourceState(plan.Destination, token).Where(x => !x.Value.Directory).Select(x => Path.Combine(plan.Destination, x.Key))
                    .Where(p => !Paths.Equals(p, Path.Combine(plan.Destination, IncompleteMarker)))
                    .Select(p =>
                    {
                        token.ThrowIfCancellationRequested();
                        ArchiveFileTransfer.Check(p);
                        var relative = Path.GetRelativePath(plan.Destination, p);
                        return new { Path = relative, Length = new FileInfo(p).Length,
                            SHA256 = copied.TryGetValue(relative, out var hash) ? hash : ArchiveFileTransfer.Hash(p, token) };
                    }).ToArray()
            };
            var manifestPath = Path.Combine(plan.Destination, Manifest);
            using (var stream = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, manifest, new JsonSerializerOptions { WriteIndented = true }); stream.Flush(true); }
            token.ThrowIfCancellationRequested();
            if (ArchiveFileTransfer.Hash(drp, token) != drpHash) throw new IOException("DRP checksum mismatch.");
            File.Delete(Path.Combine(plan.Destination, IncompleteMarker));
            published = true;
            if (cleanupWarning != null)
                return new(plan.Destination, false, "Archive verified; original retained. " + cleanupWarning);
            if (!options.Move) return new(plan.Destination, false);

            // Never remove anything outside the original working folder, and never remove a shared folder.
            // Recheck the project library and all source files just before the irreversible step.
            progress?.Invoke("Rechecking original before Move");
            if (checkLibrary) CheckShared(project, work, library, token);
            if (database != null && ArchiveFileTransfer.Hash(database, token) != dbHash)
                return new(plan.Destination, false, "Archive verified; the Resolve project changed. Original retained.");
            ArchiveFileTransfer.Verify(plan, plan.Destination, hashes, true, token);
            if (!SameState(originalState!, SourceState(root, token)))
                return new(plan.Destination, false, "Archive verified; the original folder changed. Original retained.");
            if (!plan.CoversSource(originalState!))
                return new(plan.Destination, false, "Archive verified; unarchived files outside proven excluded helper categories. Original retained.");
            token.ThrowIfCancellationRequested();
            // Remove only the precisely identified Resolve entry after all verification. This releases Resolve's
            // open source handles on Windows; if it fails, do not touch the working folder.
            token.ThrowIfCancellationRequested();
            await resolve.RemoveAsync(project.Name, project.Id, CancellationToken.None);
            // Once the live entry is removed, complete cleanup or retain the source files with a warning.
            // Rename when possible; some Windows filesystem/Resolve handles prevent renaming the directory.
            var renamed = Path.Combine(Path.GetDirectoryName(root)!, ".archive-moved-" + Guid.NewGuid().ToString("N"));
            quarantine = root;
            try
            {
                ArchiveFileTransfer.Check(root);
                var remaining = SourceState(root, CancellationToken.None);
                // Resolve may remove its own render-cache and gallery entries when deleting
                // the precisely selected project. No other disappearance is accepted.
                var nativeRoots = NativeCleanupRoots(project, root);
                if (!RemainingState(originalState!, remaining, root, nativeRoots))
                    throw new IOException("Original changed during Move.");
                originalState = remaining;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try { Directory.Move(root, renamed); quarantine = renamed; break; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (attempt < 2) await Task.Delay(350);
                    }
                }
                if (!SameState(originalState!, SourceState(quarantine, CancellationToken.None)))
                    throw new IOException("Original changed during Move.");
                foreach (var file in plan.Files.Where(f => ArchiveFileTransfer.Inside(root, f.Source)))
                {
                    var relative = Path.GetRelativePath(root, file.Source);
                    if (!originalState!.ContainsKey(relative)) continue; // Only verified native removals above.
                    var moved = Path.Combine(quarantine, relative);
                    if (ArchiveFileTransfer.Hash(moved, CancellationToken.None) != hashes[file.Source])
                        throw new IOException("Original checksum changed.");
                }
                // Delete only entries present in the verified inventory, never recursively delete an unfamiliar tree.
                foreach (var entry in originalState!.Where(x => !x.Value.Directory))
                {
                    var path = Path.Combine(quarantine, entry.Key);
                    ArchiveFileTransfer.Check(path);
                    var info = new FileInfo(path);
                    if (info.Length != entry.Value.Length || info.LastWriteTimeUtc != entry.Value.Written)
                        throw new IOException("Unexpected change in original folder.");
                    File.Delete(path);
                }
                foreach (var entry in originalState!.Where(x => x.Value.Directory).OrderByDescending(x => x.Key.Length))
                    Directory.Delete(Path.Combine(quarantine, entry.Key), false);
                Directory.Delete(quarantine, false);
                quarantine = null;
                return new(plan.Destination, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(plan.Destination, false, "Archive verified; some original files were retained in " + quarantine);
            }
        }
        catch (Exception ex) when (published && (ex is IOException or UnauthorizedAccessException or OperationCanceledException))
        {
            return new(staging!, false, "Archive verified. Original cleanup stopped: " + ex.Message);
        }
        catch (Exception ex) when (staging != null && !published && ex is not OperationCanceledException)
        {
            throw new IOException(ex.Message + " Incomplete archive retained at " + staging, ex);
        }
        finally
        {
            // Incomplete results remain hidden from the normal archive catalog. They are never presented as successful.
            // Do not recursively delete a folder that might contain user-created files.
            try
            {
                var entries = SourceState(scratch.FullName, CancellationToken.None);
                foreach (var entry in entries.Where(x => !x.Value.Directory))
                {
                    var path = Path.Combine(scratch.FullName, entry.Key);
                    ArchiveFileTransfer.Check(path);
                    File.Delete(path);
                }
                foreach (var entry in entries.Where(x => x.Value.Directory).OrderByDescending(x => x.Key.Length))
                {
                    var path = Path.Combine(scratch.FullName, entry.Key);
                    ArchiveFileTransfer.Check(path);
                    Directory.Delete(path, false);
                }
                scratch.Delete(false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal sealed record SourceEntry(bool Directory, long Length, DateTime Written);
    internal static Dictionary<string, SourceEntry> SourceState(string root, CancellationToken token)
    {
        ArchiveFileTransfer.Check(root);
        var entries = new Dictionary<string, SourceEntry>(Paths);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                ArchiveFileTransfer.Check(item.FullName);
                var relative = Path.GetRelativePath(root, item.FullName);
                if (item is DirectoryInfo) { entries.Add(relative, new(true, 0, default)); pending.Push(item.FullName); }
                else entries.Add(relative, new(false, ((FileInfo)item).Length, item.LastWriteTimeUtc));
            }
        return entries;
    }
    internal static bool SameState(Dictionary<string, SourceEntry> first, Dictionary<string, SourceEntry> second) =>
        first.Count == second.Count && first.All(x => second.TryGetValue(x.Key, out var value) && x.Value == value);

    private static string[] NativeCleanupRoots(Project project, string root)
    {
        if (!Guid.TryParse(project.Id, out var id)) return [];
        var bases = new[] { project.OfflineCachePath, project.OfflineGalleryPath }
            .Where(p => p != null && Path.IsPathFullyQualified(p) && ArchiveFileTransfer.Inside(root, p))
            .Select(p => p!)
            .Concat(Directory.EnumerateDirectories(root).Where(p =>
                Path.GetFileName(p).Replace(" ", "").Equals("CacheClip", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(p).Equals(".gallery", StringComparison.OrdinalIgnoreCase)));
        // Compare UUIDs rather than guessing ownership based on a folder name substring.
        return bases.SelectMany(p => new[] { id.ToString("D"), id.ToString("N"), id.ToString("B") }
            .Select(name => Path.Combine(p, name))).Distinct(Paths).ToArray();
    }

    private static bool RemainingState(Dictionary<string, SourceEntry> before, Dictionary<string, SourceEntry> after,
        string root, string[] allowedMissing) =>
        after.All(x => before.TryGetValue(x.Key, out var entry) && entry == x.Value) &&
        before.All(x => after.ContainsKey(x.Key) ||
            allowedMissing.Any(p => ArchiveFileTransfer.Inside(p, Path.Combine(root, x.Key))));

    internal static void CheckShared(Project original, string work, string library, CancellationToken token)
    {
        var scan = new ProjectArchiverService().Scan(library, work, token, includeUnmapped: true);
        try
        {
            token.ThrowIfCancellationRequested();
            var current = scan.Projects.SingleOrDefault(p => p.Id == original.Id);
            if (scan.Warnings != 0 || current == null || !current.MediaPoolComplete ||
                current.Name != original.Name || !Paths.Equals(current.ProjectFileFolder, original.ProjectFileFolder) ||
                current.Roots.Length != 1 ||
                !Paths.Equals(current.Roots[0], original.Roots[0]) || current.Shared ||
                scan.Projects.Any(p => p.Id != original.Id && (!p.MediaPoolComplete ||
                    p.AllMediaPaths.Any(path => ArchiveFileTransfer.Inside(original.Roots[0], path)) ||
                    p.Roots.Any(path => ArchiveFileTransfer.Inside(original.Roots[0], path) || ArchiveFileTransfer.Inside(path, original.Roots[0])) ||
                    ArchiveFileTransfer.OverlappingWorkingFolder(original.Roots[0], p.OfflineProxyPath) ||
                    ArchiveFileTransfer.OverlappingWorkingFolder(original.Roots[0], p.OfflineCachePath) ||
                    ArchiveFileTransfer.OverlappingWorkingFolder(original.Roots[0], p.OfflineGalleryPath))))
                throw new IOException("Cannot prove the working folder is exclusive to this project. Use Copy to keep the original.");
        }
        finally { foreach (var p in scan.Projects) p.DisposeThumbnails(); }
    }

    internal static void ValidateDrp(string path)
    {
        ArchiveFileTransfer.Check(path);
        using var zip = ZipFile.OpenRead(path);
        var entry = zip.GetEntry("project.xml");
        if (entry == null || entry.Length == 0) throw new IOException("Invalid exported Resolve DRP.");
        using var reader = entry.Open();
        var bytes = new byte[81920];
        while (reader.Read(bytes, 0, bytes.Length) != 0) { }
    }
}
