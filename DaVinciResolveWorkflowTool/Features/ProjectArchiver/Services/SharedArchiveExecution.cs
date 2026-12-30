using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal sealed class SharedArchiveExecution(IArchiveResolve resolve)
{
    private static readonly StringComparer Paths = ArchiveFileTransfer.Paths;
    private sealed record Item(Project Project, string Name, string Snapshot, ResolveSnapshot Live, string? Database, string? DatabaseHash);
    private sealed record ExportedProject(string SourceProjectId, string ProjectName, string ProjectFile, string SHA256);

    internal async Task<ArchiveOutcome> ExecuteAsync(Project[] chosen, Project[] members, string work, string archive,
        string library, ArchiveOptions options, Action<string>? progress, CancellationToken token, bool checkLibrary = true)
    {
        if (chosen.Length == 0 || members.Length < 2 || chosen.Any(p => !members.Contains(p)) ||
            members.Any(p => p.IsArchived || p.Roots.Length != 1) ||
            members.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != members.Length ||
            chosen.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != chosen.Length)
            throw new IOException("Choose at least one project from a verified shared project folder.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen[0].Roots[0]));
        if (members.Any(p => !Paths.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.Roots[0])))))
            throw new IOException("Shared projects must have exactly the same working folder.");
        ArchiveFileTransfer.Name(options.FolderName);
        if (checkLibrary && (!Path.IsPathFullyQualified(library) || !Directory.Exists(library) ||
            ArchiveFileTransfer.Inside(root, library) || ArchiveFileTransfer.Inside(library, root)))
            throw new IOException("Resolve project library is missing or overlaps the working folder.");

        // Even a freshly checked catalog cannot authorize a whole-folder deletion if any dependency remains.
        bool retainRoot = chosen.Length != members.Length;
        if (checkLibrary) retainRoot |= CheckMembership(chosen, members, root, work, library, token, options.Move);
        var scratch = Directory.CreateTempSubdirectory("resolve-shared-archive-");
        var items = new List<Item>();
        string? publishedFolder = null;
        string? staging = null;
        bool cleanupUncertain = false;
        int removed = 0;
        try
        {
            for (int i = 0; i < chosen.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var project = chosen[i];
                var snapshot = Path.Combine(scratch.FullName, $"source-{i + 1:D3}.drp");
                progress?.Invoke($"Preparing Resolve project {i + 1}/{chosen.Length}");
                var live = await resolve.SnapshotAsync(project.Name, project.Id, snapshot, token);
                ArchiveExecution.ValidateDrp(snapshot);
                var database = checkLibrary ? Path.Combine(project.ProjectFileFolder, "Project.db") : null;
                var hash = options.Move && database != null ? ArchiveFileTransfer.Hash(database, token) : null;
                items.Add(new(project, chosen.Length == 1 ? options.ResolveName : project.Name, snapshot, live, database, hash));
            }

            var original = options.Move ? ArchiveExecution.SourceState(root, token) : null;
            var media = items.SelectMany(i => i.Live.Media.Concat(i.Project.MediaPoolPaths)).Distinct(Paths);
            var proxies = items.SelectMany(i => i.Live.Proxies).Distinct(Paths);
            var plan = ArchiveFileTransfer.Build(chosen[0], work, archive, options, media, proxies, token, members, chosen);
            var free = ProjectVolume.Read(archive).Capacity;
            long exportSize = items.Sum(i => new FileInfo(i.Snapshot).Length);
            if (!free.Ready || checked(plan.Bytes + exportSize + 16 * 1024 * 1024) > free.Free)
                throw new IOException("Not enough free space for the shared archive.");

            staging = Path.Combine(Path.GetFullPath(archive), ".archive-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            using (new FileStream(Path.Combine(staging, ArchiveExecution.IncompleteMarker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            var hashes = ArchiveFileTransfer.Copy(plan, staging, progress, token);
            ArchiveFileTransfer.Verify(plan, staging, hashes, false, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, plan.Destination);
            staging = plan.Destination;

            var exports = new List<ExportedProject>();
            var cleanupWarnings = new List<string>();
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                token.ThrowIfCancellationRequested();
                var stem = ProjectFileStem(i + 1, item.Name);
                var drp = Path.Combine(staging, stem + ".drp");
                for (int suffix = 1; File.Exists(drp) || Directory.Exists(drp); suffix++)
                    drp = Path.Combine(staging, $"{stem}-{suffix}.drp");
                var liveMedia = item.Live.Media.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Media[p], Paths);
                var liveProxy = options.Proxy
                    ? item.Live.Proxies.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Proxies[p], Paths)
                    : new Dictionary<string, string>(Paths);
                var (cache, proxy) = plan.WorkingFolders[item.Project.Id];
                var gallery = Path.Combine(staging, "Gallery", stem);
                progress?.Invoke($"Relinking and verifying project {i + 1}/{items.Count}");
                var warning = await resolve.RelinkAsync(item.Project.Name, item.Project.Id, item.Name, item.Snapshot, drp,
                    cache, proxy, gallery, liveMedia, liveProxy, options.Proxy, item.Live.ProxyLinks, token);
                if (warning != null) { cleanupWarnings.Add(warning); cleanupUncertain = true; }
                ArchiveExecution.ValidateDrp(drp);
                exports.Add(new(item.Project.Id, item.Name, Path.GetFileName(drp), ArchiveFileTransfer.Hash(drp, token)));
            }

            void VerifyExports(CancellationToken ct)
            {
                foreach (var export in exports)
                    if (ArchiveFileTransfer.Hash(Path.Combine(plan.Destination, export.ProjectFile), ct) != export.SHA256)
                        throw new IOException("An exported project changed after verification.");
            }
            progress?.Invoke("Verifying shared archive");
            ArchiveFileTransfer.Verify(plan, plan.Destination, hashes, false, token);
            VerifyExports(token);
            var state = ArchiveExecution.SourceState(plan.Destination, token);
            var manifest = new
            {
                Version = 2, SourceProjectId = exports[0].SourceProjectId, ProjectName = exports[0].ProjectName,
                ProjectFile = exports[0].ProjectFile, Projects = exports,
                Files = state.Where(x => !x.Value.Directory && x.Key != ArchiveExecution.IncompleteMarker)
                    .Select(x => new { Path = x.Key, x.Value.Length,
                        SHA256 = ArchiveFileTransfer.Hash(Path.Combine(plan.Destination, x.Key), token) }).ToArray(),
                Directories = state.Where(x => x.Value.Directory).Select(x => x.Key).ToArray()
            };
            // Manifest must contain every planned file and each independently verified export.
            var entries = manifest.Files.ToDictionary(f => f.Path, Paths);
            if (plan.Files.Any(f => !entries.TryGetValue(f.Relative, out var e) || e.SHA256 != hashes[f.Source]) ||
                exports.Any(e => !entries.TryGetValue(e.ProjectFile, out var f) || f.SHA256 != e.SHA256))
                throw new IOException("Incomplete archive manifest.");
            var manifestPath = Path.Combine(plan.Destination, ArchiveExecution.Manifest);
            using (var stream = new FileStream(manifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { JsonSerializer.Serialize(stream, manifest, new JsonSerializerOptions { WriteIndented = true }); stream.Flush(true); }
            var manifestHash = ArchiveFileTransfer.Hash(manifestPath, token);
            void VerifyPublished(CancellationToken ct)
            {
                ArchiveFileTransfer.Verify(plan, plan.Destination, hashes, false, ct);
                VerifyExports(ct);
                if (ArchiveFileTransfer.Hash(manifestPath, ct) != manifestHash ||
                    manifest.Files.Any(e => ArchiveFileTransfer.Hash(Path.Combine(plan.Destination, e.Path), ct) != e.SHA256))
                    throw new IOException("Archive manifest verification failed.");
            }
            VerifyPublished(token);
            File.Delete(Path.Combine(plan.Destination, ArchiveExecution.IncompleteMarker));
            publishedFolder = plan.Destination;
            if (cleanupWarnings.Count != 0)
                return new(publishedFolder, false, "Shared archive verified; originals retained. " + string.Join(" ", cleanupWarnings));
            if (!options.Move) return new(publishedFolder, false);

            // Never manually delete any part of a shared working folder if even one project still needs it.
            progress?.Invoke("Rechecking shared projects before Move");
            if (checkLibrary) retainRoot |= CheckMembership(chosen, members, root, work, library, token, options.Move);
            ArchiveFileTransfer.Verify(plan, plan.Destination, hashes, true, token);
            if (!ArchiveExecution.SameState(original!, ArchiveExecution.SourceState(root, token)))
                return new(publishedFolder, false, "Archive verified; the shared source changed. Originals retained.");
            var copiedSource = plan.Files.Where(f => ArchiveFileTransfer.Inside(root, f.Source))
                .Select(f => Path.GetRelativePath(root, f.Source)).ToHashSet(Paths);
            // Unknown, unarchived files are not deleted even if all known projects were selected.
            retainRoot |= original!.Any(x => !x.Value.Directory && !copiedSource.Contains(x.Key));
            if (items.Any(i => i.Database != null && ArchiveFileTransfer.Hash(i.Database, token) != i.DatabaseHash))
                return new(publishedFolder, false, "Archive verified; a Resolve project changed. Originals retained.");
            VerifyPublished(token);
            token.ThrowIfCancellationRequested();
            foreach (var item in items)
            {
                progress?.Invoke($"Removing verified Resolve project {removed + 1}/{items.Count}");
                VerifyPublished(CancellationToken.None);
                if (!ArchiveExecution.SameState(original!, ArchiveExecution.SourceState(root, CancellationToken.None)))
                    throw new IOException("Shared source changed; remaining projects retained.");
                // Isolate generated-media locations in Resolve before deleting the individual
                // project, so that native cleanup does not intentionally target the shared tree.
                await resolve.RemoveSharedAsync(item.Project.Name, item.Project.Id, scratch.FullName, CancellationToken.None);
                removed++;
            }
            if (!ArchiveExecution.SameState(original!, ArchiveExecution.SourceState(root, CancellationToken.None)))
                return new(publishedFolder, false, "Archive verified; the working folder changed during native cleanup. No files were removed by the application.");
            if (checkLibrary) retainRoot |= HasRemainingUse(root, work, library, CancellationToken.None);
            if (retainRoot)
                return new(publishedFolder, true, "Selected Resolve projects moved. The entire working folder was retained because it is shared or contains unverified files.");

            // Whole-folder cleanup is allowed only after all projects are safely archived and every file has a verified copy.
            var quarantine = Path.Combine(Path.GetDirectoryName(root)!, ".archive-moved-" + Guid.NewGuid().ToString("N"));
            ArchiveFileTransfer.Check(root);
            Directory.Move(root, quarantine); // No fallback to deleting from the active source path.
            if (!ArchiveExecution.SameState(original!, ArchiveExecution.SourceState(quarantine, CancellationToken.None)))
                return new(publishedFolder, false, "Archive verified; source retained at " + quarantine);
            foreach (var file in plan.Files.Where(f => ArchiveFileTransfer.Inside(root, f.Source)))
            {
                var path = Path.Combine(quarantine, Path.GetRelativePath(root, file.Source));
                if (ArchiveFileTransfer.Hash(path, CancellationToken.None) != hashes[file.Source])
                    return new(publishedFolder, false, "Archive verified; source retained at " + quarantine);
            }
            VerifyPublished(CancellationToken.None);
            // Retain quarantined data if any change invalidates the plan.
            foreach (var entry in original!.Where(x => !x.Value.Directory))
            {
                var path = Path.Combine(quarantine, entry.Key);
                ArchiveFileTransfer.Check(path);
                var info = new FileInfo(path);
                if (info.Length != entry.Value.Length || info.LastWriteTimeUtc != entry.Value.Written)
                    throw new IOException("Source changed during cleanup: " + quarantine);
                File.Delete(path);
            }
            foreach (var entry in original!.Where(x => x.Value.Directory).OrderByDescending(x => x.Key.Length))
                Directory.Delete(Path.Combine(quarantine, entry.Key), false);
            Directory.Delete(quarantine, false);
            return new(publishedFolder, true);
        }
        catch (Exception ex) when (publishedFolder != null)
        {
            cleanupUncertain = true;
            return new(publishedFolder, false, $"Shared archive verified. Move stopped after {removed}/{items.Count} project removals: {ex.Message}");
        }
        catch (Exception ex) when (staging != null && ex is not OperationCanceledException)
        { cleanupUncertain = true; throw new IOException(ex.Message + " Incomplete archive retained at " + staging, ex); }
        finally
        {
            // Retain scratch whenever a native operation has an uncertain outcome. Never delete
            // unknown contents or traverse a directory managed by Resolve.
            if (!cleanupUncertain)
            {
                foreach (var item in items)
                    try { ArchiveFileTransfer.Check(item.Snapshot); File.Delete(item.Snapshot); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                try { scratch.Delete(false); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static string ProjectFileStem(int index, string name)
    {
        var safe = new string(name.Select(c => char.IsControl(c) || "<>:\\/\"|?*".Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
        if (safe.Length > 96) safe = safe[..96].TrimEnd(' ', '.');
        return safe.Length == 0 ? $"project-{index:D3}" : $"project-{index:D3} - {safe}";
    }

    private static bool UsesRoot(Project p, string root) =>
        p.Roots.Any(path => ArchiveFileTransfer.OverlappingWorkingFolder(root, path)) ||
        p.MediaPoolPaths.Any(path => ArchiveFileTransfer.Inside(root, path)) ||
        ArchiveFileTransfer.OverlappingWorkingFolder(root, p.OfflineProxyPath) ||
        ArchiveFileTransfer.OverlappingWorkingFolder(root, p.OfflineCachePath) ||
        ArchiveFileTransfer.OverlappingWorkingFolder(root, p.OfflineGalleryPath);

    private static bool HasRemainingUse(string root, string work, string library, CancellationToken token)
    {
        var scan = new ProjectArchiverService().Scan(library, work, token, includeUnmapped: true);
        try { return scan.Warnings != 0 || scan.Projects.Any(p => !p.MediaPoolComplete || UsesRoot(p, root)); }
        finally { foreach (var project in scan.Projects) project.DisposeThumbnails(); }
    }

    private static bool CheckMembership(Project[] chosen, Project[] members, string root, string work, string library, CancellationToken token, bool requireComplete)
    {
        var scan = new ProjectArchiverService().Scan(library, work, token, includeUnmapped: true);
        try
        {
            token.ThrowIfCancellationRequested();
            if (requireComplete && (scan.Warnings != 0 || scan.Projects.Any(p => !p.MediaPoolComplete)))
                throw new IOException("The full Resolve library could not be verified. No shared projects will be removed.");
            foreach (var member in members)
            {
                var current = scan.Projects.SingleOrDefault(p => p.Id == member.Id);
                if (current == null || current.Name != member.Name || !Paths.Equals(current.ProjectFileFolder, member.ProjectFileFolder) ||
                    current.Roots.Length != 1 || !Paths.Equals(current.Roots[0], root))
                    throw new IOException("Shared project membership changed. Refresh the catalog.");
            }
            var memberIds = members.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (scan.Projects.Any(p => !memberIds.Contains(p.Id) && p.Roots.Any(path => Paths.Equals(path, root))))
                throw new IOException("A new shared project was found. Refresh the catalog.");
            var chosenIds = chosen.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            return scan.Projects.Any(p => !chosenIds.Contains(p.Id) && UsesRoot(p, root));
        }
        finally { foreach (var project in scan.Projects) project.DisposeThumbnails(); }
    }
}