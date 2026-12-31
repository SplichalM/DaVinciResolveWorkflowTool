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

internal sealed class SharedArchiveExecution(IArchiveResolve resolve, Func<string, DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.DiskCapacity>? readCapacity = null)
{
    private static readonly StringComparer Paths = ArchiveFileTransfer.Paths;
    private sealed record Item(Project Project, string Name, string Snapshot, ResolveSnapshot Live, string? Database, string? DatabaseHash);
    private sealed record ExportedProject(string SourceProjectId, string ProjectName, string ProjectFile, string SHA256, string? RequestedProjectName = null);

    internal async Task<ArchiveOutcome> ExecuteAsync(Project[] chosen, Project[] members, string work, string archive,
        string library, ArchiveOptions options, Action<string>? progress, CancellationToken token, bool checkLibrary = true, ArchiveProgressJournal? run = null)
    {
        run?.Start("Preflight");
        if (chosen.Length == 0 || members.Length < 2 || chosen.Any(p => !members.Contains(p)) ||
            members.Any(p => p.IsArchived || p.Roots.Length != 1) ||
            members.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != members.Length ||
            chosen.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != chosen.Length)
            throw new IOException("Choose at least one project from a verified shared project folder.");
        if (chosen.Any(p => !p.MediaPoolComplete))
            throw new IOException("A selected project's Media Pool inventory is incomplete. Refresh the catalog before archiving.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(chosen[0].Roots[0]));
        if (members.Any(p => !Paths.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(p.Roots[0])))))
            throw new IOException("Shared projects must have exactly the same working folder.");
        ArchiveFileTransfer.Name(options.FolderName);
        if (checkLibrary && (!Path.IsPathFullyQualified(library) || !Directory.Exists(library) ||
            ArchiveFileTransfer.Inside(root, library) || ArchiveFileTransfer.Inside(library, root)))
            throw new IOException("Resolve project library is missing or overlaps the working folder.");

        PhysicalPathSafety.RequireMoveSupport(options.Move);
        var archiveRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive));
        PhysicalPathSafety.Separate(root, archiveRoot);
        if (checkLibrary) { PhysicalPathSafety.Separate(root, library); PhysicalPathSafety.Separate(archiveRoot, library); }
        var originalRootIdentity = PhysicalPathSafety.Identity(root);
        var originalArchiveRootIdentity = PhysicalPathSafety.Identity(archiveRoot);

        // Even a freshly checked catalog cannot authorize a whole-folder deletion if any dependency remains.
        bool retainRoot = chosen.Length != members.Length;
        if (checkLibrary) retainRoot |= CheckMembership(chosen, members, root, work, library, token, options.Move);
        run?.Done("Preflight");
        var scratch = new ScratchWorkspace("resolve-shared-archive-");
        run?.Paths(scratch: scratch.FullName);
        var items = new List<Item>();
        string? publishedFolder = null;
        string? staging = null;
        bool cleanupUncertain = false;
        string? nameWarning = null;
        int removed = 0;
        MoveJournal? journal = null;
        string? quarantine = null;
        try
        {
            run?.Start("Snapshots");
            ArchiveSpace.Require(scratch.FullName, ArchiveSpace.Reserve, readCapacity);
            for (int i = 0; i < chosen.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var project = chosen[i];
                var snapshot = scratch.NewPath($"source-{i + 1:D3}.drp");
                progress?.Invoke($"Preparing Resolve project {i + 1}/{chosen.Length}");
                cleanupUncertain = true;
                run?.Start("Snapshots", detail: project.Id);
                var live = await resolve.SnapshotAsync(project.Name, project.Id, snapshot, token);
                scratch.RecordExport(snapshot, CancellationToken.None);
                cleanupUncertain = false;
                ArchiveExecution.ValidateDrp(snapshot);
                run?.Advance("Snapshots", project.Id);
                token.ThrowIfCancellationRequested();
                var database = checkLibrary ? Path.Combine(project.ProjectFileFolder, "Project.db") : null;
                var hash = options.Move ? ArchiveMoveSafety.SnapshotDatabaseHash(database, live.SourceProof,
                    receipt => run?.RecordChecksum("SnapshotSourceDatabase", receipt)) : null;
                items.Add(new(project, chosen.Length == 1 ? options.ResolveName : project.Name, snapshot, live, database, hash));
            }

            run?.Start("SourceInventory");
            var original = options.Move ? ArchiveExecution.SourceState(root, token, allowLinks: true) : null;
            var media = items.SelectMany(i => i.Live.Media.Concat(i.Project.AllMediaPaths)).Distinct(Paths);
            var proxies = items.SelectMany(i => i.Live.Proxies).Distinct(Paths);
            run?.Done("SourceInventory");
            run?.Start("Plan");
            var effectiveChosen = items.Select(i => i.Live.ApplyWorkingPaths(i.Project, options.Proxy, checkLibrary)).ToArray();
            var effectiveMembers = members.Select(member =>
                effectiveChosen.FirstOrDefault(p => p.Id == member.Id) ??
                member with { OfflineProxyPath = null, OfflineCachePath = null, OfflineGalleryPath = null, OfflineOptimizedPath = null }).ToArray();
            PhysicalPathSafety.Require(root, originalRootIdentity);
            PhysicalPathSafety.Require(archiveRoot, originalArchiveRootIdentity);
            var plan = ArchiveFileTransfer.Build(effectiveChosen[0], work, archive, options, media, proxies, token,
                effectiveMembers, effectiveChosen,
                items.SelectMany(i => i.Live.FusionBindings ?? []).Select(b => b.Source),
                items.SelectMany(i => i.Live.SupplementalFiles ?? []), checkLibrary ? library : null, run?.VerifiedExistingDestination(archiveRoot));
            var excludedHashes = options.Move ? ArchiveMoveSafety.HashExcluded(plan, original!, token) : null;
            run?.PlanFiles(plan);
            run?.Done("Plan");
            run?.Start("Capacity");
            var resumed = run?.VerifiedResumeRoot(plan, archiveRoot);
            long alreadyCopied = resumed == null ? 0 : plan.Files.Where(f => File.Exists(Path.Combine(resumed, f.Relative)))
                .Sum(f => Math.Min(f.Length, new FileInfo(Path.Combine(resumed, f.Relative)).Length));
            long exportSize = items.Sum(i => new FileInfo(i.Snapshot).Length);
            ArchiveSpace.RequireCombined(archiveRoot, plan.Bytes - alreadyCopied, scratch.FullName, exportSize, readCapacity);

            run?.Done("Capacity");
            token.ThrowIfCancellationRequested();
            run?.Start("Staging");
            staging = resumed ?? Path.Combine(archiveRoot, ".archive-" + Guid.NewGuid().ToString("N"));
            run?.Paths(staging: staging, destination: plan.Destination);
            if (resumed == null)
            {
                Directory.CreateDirectory(staging);
                using (new FileStream(Path.Combine(staging, ArchiveExecution.IncompleteMarker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            }
            if (resumed != null) run?.PreparePublishedResumeMarker(staging);
            run?.Paths(stagingIdentity: PhysicalPathSafety.Identity(staging));
            run?.Done("Staging");
            token.ThrowIfCancellationRequested();
            run?.Start("CopyFiles");
            var hashes = ArchiveFileTransfer.Copy(plan, staging, progress, token, run, resumed != null);
            run?.Done("CopyFiles");
            token.ThrowIfCancellationRequested();
            run?.Start("VerifyCopiedFiles");
            ArchiveFileTransfer.Verify(plan, staging, hashes, false, token, () => run?.Verified("VerifyCopiedFiles"), receipt => run?.RecordChecksum("VerifyCopiedFiles", receipt));
            run?.Done("VerifyCopiedFiles");
            token.ThrowIfCancellationRequested();
            PhysicalPathSafety.Require(root, originalRootIdentity);
            PhysicalPathSafety.Require(archiveRoot, originalArchiveRootIdentity);
            var stagingIdentity = PhysicalPathSafety.Identity(staging);
            run?.Start("PlaceArchive");
            if (!Paths.Equals(staging, plan.Destination)) Directory.Move(staging, plan.Destination);
            PhysicalPathSafety.Require(plan.Destination, stagingIdentity);
            staging = plan.Destination;
            run?.Done("PlaceArchive");
            token.ThrowIfCancellationRequested();
            run?.RetainPreviousRelinkExport(archiveRoot, token);
            run?.Start("RelinkProjects");

            var exports = new List<ExportedProject>();
            var galleryRoot = Path.Combine(staging, "Gallery");
            var cleanupWarnings = new List<string>();
            var manualCount = items.Sum(item => plan.ManualMediaFor(item.Live.Media).Count);
            if (manualCount == 0) run?.Skip("ManualRelink", "No colliding external media");
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                token.ThrowIfCancellationRequested();
                var stem = ProjectFileStem(i + 1, item.Name);
                var drp = Path.Combine(staging, ArchiveNames.Available(staging, stem + ".drp", true));
                var liveMedia = item.Live.Media.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Media[p], Paths);
                var manualMedia = plan.ManualMediaFor(liveMedia.Keys);
                var liveProxy = options.Proxy
                    ? item.Live.Proxies.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Proxies[p], Paths)
                    : new Dictionary<string, string>(Paths);
                var (cache, proxy, optimized) = plan.WorkingFolders[item.Project.Id];
                var gallery = Path.Combine(galleryRoot, stem);
                progress?.Invoke($"Relinking and verifying project {i + 1}/{items.Count}");
                scratch.RequireRoot();
                cleanupUncertain = true;
                run?.Start("RelinkProjects", detail: item.Project.Id);
                var warning = await resolve.RelinkAsync(item.Project.Name, item.Project.Id, item.Name, item.Snapshot, drp,
                    cache, proxy, optimized, gallery, liveMedia, liveProxy, options.Proxy, item.Live.ClipBindings, item.Live.FusionBindings,
                    (item.Live.FusionBindings ?? []).Select(b => Path.GetFullPath(b.Source)).Distinct(Paths).ToDictionary(p => p, p => plan.Fusion[p], Paths),
                    manualMedia, () => { if (manualMedia.Count > 0) run?.Start("ManualRelink", manualCount); }, token);
                if (warning != null) cleanupWarnings.Add(warning);
                cleanupUncertain = cleanupWarnings.Count != 0;
                ArchiveExecution.ValidateDrp(drp);
                run?.Advance("RelinkProjects", item.Project.Id);
                foreach (var mapping in manualMedia)
                    run?.Advance("ManualRelink", item.Project.Id + ": " + mapping.Key + " -> " + mapping.Value);
                exports.Add(new(item.Project.Id, item.Name, Path.GetFileName(drp), ArchiveFileTransfer.Hash(drp, token)));
            }
            token.ThrowIfCancellationRequested();
            run?.Start("VerifyProjectNames");
            var nameWarnings = new List<string>();
            for (int i = 0; i < exports.Count; i++)
            {
                var export = exports[i];
                var path = Path.Combine(plan.Destination, export.ProjectFile);
                var actual = ArchiveExecution.ReadDrpName(path);
                if (string.Equals(export.ProjectName, actual, StringComparison.Ordinal))
                    run?.Advance("VerifyProjectNames", export.SourceProjectId);
                else
                    nameWarnings.Add(ArchiveExecution.ProjectNameMismatch(export.ProjectName, actual, path));
                exports[i] = export with { RequestedProjectName = export.ProjectName, ProjectName = actual };
            }
            if (nameWarnings.Count != 0)
            {
                nameWarning = string.Join("\n", nameWarnings);
                run?.Warn("VerifyProjectNames", nameWarning);
            }

            void VerifyExports(CancellationToken ct)
            {
                foreach (var export in exports)
                    if (ArchiveFileTransfer.Hash(Path.Combine(plan.Destination, export.ProjectFile), ct) != export.SHA256)
                        throw new IOException("An exported project changed after verification.");
            }
            progress?.Invoke("Verifying shared archive");
            run?.Start("VerifyFinalFiles");
            ArchiveFileTransfer.Verify(plan, plan.Destination, hashes, false, token, () => run?.Verified("VerifyFinalFiles"), receipt => run?.RecordChecksum("VerifyFinalFiles", receipt));
            run?.Done("VerifyFinalFiles");
            token.ThrowIfCancellationRequested();
            run?.Start("Manifest");
            VerifyExports(token);
            var state = ArchiveExecution.SourceState(plan.Destination, token);
            var manifest = new
            {
                Version = 2, HasUnverifiedDependencies = items.Any(i => i.Live.DependencyWarnings is { Length: > 0 }), SourceProjectId = exports[0].SourceProjectId, ProjectName = exports[0].ProjectName,
                ProjectFile = exports[0].ProjectFile, Projects = exports, NameWarning = nameWarning,
                LinkedSources = plan.LinkedSources,
                LinkedArchivePaths = plan.LinkedArchivePaths,
                SourceFilePaths = plan.Files.Select(f => new { Source = f.Source, Archive = f.Relative }).ToArray(),
                RetainedPreviousFiles = run?.RetainedPreviousFiles ?? [],
                ManualMedia = plan.ManualMedia.ToDictionary(p => p.Key, p => Path.GetRelativePath(plan.Destination, p.Value), Paths),
                DependencyWarnings = items.SelectMany(i => (i.Live.DependencyWarnings ?? []).Select(w => i.Name + ": " + w)).Distinct().ToArray(),
                FusionFiles = plan.Fusion.ToDictionary(p => p.Key, p => Path.GetRelativePath(plan.Destination, p.Value), Paths),
                SupplementalFiles = plan.Supplemental.ToDictionary(p => p.Key, p => Path.GetRelativePath(plan.Destination, p.Value), Paths),
                Files = state.Where(x => !x.Value.Directory && x.Key != ArchiveExecution.IncompleteMarker)
                    .Select(x => new { Path = x.Key, x.Value.Length,
                        SHA256 = ArchiveFileTransfer.Hash(Path.Combine(plan.Destination, x.Key), token) }).ToArray(),
                Directories = state.Where(x => x.Value.Directory).Select(x => x.Key).ToArray()
            };
            // Manifest must contain every planned file and each independently verified export.
            var entries = manifest.Files.ToDictionary(f => f.Path, Paths);
            if (manifest.RetainedPreviousFiles.Any(r => !entries.TryGetValue(r.Path, out var saved) ||
                    saved.SHA256 != r.SHA256 || saved.Length != r.Length) ||
                plan.Files.Any(f => !entries.TryGetValue(f.Relative, out var e) || e.SHA256 != hashes[f.Source]) ||
                exports.Any(e => !entries.TryGetValue(e.ProjectFile, out var f) || f.SHA256 != e.SHA256))
                throw new IOException("Incomplete archive manifest.");
            var manifestPath = Path.Combine(plan.Destination, ArchiveExecution.Manifest);
            var manifestReceipt = ArchiveMoveSafety.WriteManifest(manifestPath, manifest);
            var archiveHashes = manifest.Files.ToDictionary(e => Path.Combine(plan.Destination, e.Path), e => e.SHA256, Paths);
            var archiveLengths = manifest.Files.ToDictionary(e => Path.Combine(plan.Destination, e.Path), e => e.Length, Paths);
            archiveHashes.Add(manifestPath, manifestReceipt.Hash);
            archiveLengths.Add(manifestPath, manifestReceipt.Length);
            run?.Done("Manifest");
            token.ThrowIfCancellationRequested();
            run?.Start("Publish");
            progress?.Invoke("Checking final archive manifest");
            plan.VerifyLinks();
            PhysicalPathSafety.Require(plan.Destination, stagingIdentity);
            PhysicalPathSafety.Require(archiveRoot, originalArchiveRootIdentity);
            using var archiveLease = ArchiveMoveSafety.Publish(plan.Destination, archiveHashes, archiveLengths,
                manifest.Directories, token, out var finalState, receipt => run?.RecordChecksum("Publish", receipt), progress);
            publishedFolder = plan.Destination;
            run?.Done("Publish");
            if (manifest.DependencyWarnings.Length != 0)
                return new(publishedFolder, false, "Archive copy created; originals retained because dependencies require verification: " + string.Join("; ", manifest.DependencyWarnings) + " " + string.Join(" ", cleanupWarnings), nameWarning);
            if (cleanupWarnings.Count != 0)
                return new(publishedFolder, false, "Shared archive verified; originals retained. " + string.Join(" ", cleanupWarnings), nameWarning);
            if (!options.Move) return new(publishedFolder, false, NameWarning: nameWarning);

            run?.Start("MovePreflight");
            progress?.Invoke("Rechecking shared projects before Move");
            retainRoot |= !plan.CoversSource(original!);
            var sourceHashes = ArchiveMoveSafety.CombineSourceHashes(hashes, excludedHashes!);
            var sourceIdentities = plan.Files.ToDictionary(f => f.Source, f => f.Identity, Paths);
            foreach (var e in original!.Where(x => !x.Value.Directory && x.Value.LinkTarget == null))
                sourceIdentities[Path.Combine(root, e.Key)] = e.Value.Identity;
            using var sourceLease = MoveReadLease.Acquire(sourceHashes, token, expectedIdentities: sourceIdentities,
                receipt: receipt => run?.RecordChecksum("MovePreflight", receipt),
                bytesRead: ArchiveMoveSafety.HashProgress(progress, "Rechecking original files before Move", sourceHashes.Keys.Sum(p => new FileInfo(p).Length)));
            void VerifyArchive(CancellationToken ct)
            {
                try
                {
                    PhysicalPathSafety.Require(plan.Destination, stagingIdentity);
                    PhysicalPathSafety.Require(archiveRoot, originalArchiveRootIdentity);
                    archiveLease.Recheck(ct, receipt => run?.RecordChecksum("ArchiveLeaseRecheck", receipt));
                    ArchiveMoveSafety.VerifyArchiveInventory(plan.Destination, finalState, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ArchiveMoveSafety.MarkIncomplete(plan.Destination);
                    throw new IOException("Archive verification failed. " + ex.Message, ex);
                }
            }
            var removedIds = new HashSet<string>(StringComparer.Ordinal);
            var renamed = Path.Combine(Path.GetDirectoryName(root)!, ".archive-moved-" + Guid.NewGuid().ToString("N"));
            journal = new MoveJournal(root, plan.Destination, renamed, chosen.Select(p => p.Id));
            run?.RecordCleanupCheckpoint(root, originalRootIdentity, original!, sourceHashes);
            run?.Done("MovePreflight");
            run?.Start("RemoveProjects");
            foreach (var item in items)
            {
                var ct = token;
                progress?.Invoke($"Removing verified Resolve project {removed + 1}/{items.Count}");
                VerifyArchive(ct);
                ArchiveMoveSafety.RequireState(root, original!, ct);
                sourceLease.Recheck(ct, receipt => run?.RecordChecksum("SourceLeaseRecheck", receipt));
                if (checkLibrary)
                    retainRoot |= CheckMembership(chosen.Where(p => !removedIds.Contains(p.Id)).ToArray(),
                        members.Where(p => !removedIds.Contains(p.Id)).ToArray(), root, work, library, ct, true, removedIds);
                ArchiveMoveSafety.RequireState(root, original!, ct);
                PhysicalPathSafety.Require(root, originalRootIdentity);
                PhysicalPathSafety.Require(archiveRoot, originalArchiveRootIdentity);
                foreach (var remaining in items.Where(i => !removedIds.Contains(i.Project.Id)))
                    ArchiveMoveSafety.RequireDatabase(remaining.Database, remaining.DatabaseHash, ct, receipt => run?.RecordChecksum("VerifySourceDatabase", receipt));
                ct.ThrowIfCancellationRequested();
                run?.Start("RemoveProjects", detail: item.Project.Id);
                journal.Record("before-project-removal", item.Project.Id);
                scratch.RequireRoot();
                cleanupUncertain = true;
                await resolve.RemoveIsolatedAsync(item.Project.Name, item.Project.Id, scratch.FullName, item.DatabaseHash, CancellationToken.None);
                cleanupUncertain = false;
                removedIds.Add(item.Project.Id);
                removed++;
                journal.Record("project-removed", item.Project.Id);
                run?.Advance("RemoveProjects", item.Project.Id);
                token.ThrowIfCancellationRequested();
            }
            ArchiveMoveSafety.RequireState(root, original!, CancellationToken.None);
            sourceLease.Recheck(CancellationToken.None, receipt => run?.RecordChecksum("SourceLeaseRecheck", receipt));
            VerifyArchive(CancellationToken.None);
            run?.Start("CheckRemaining");
            if (checkLibrary) retainRoot |= HasRemainingUse(root, work, library, CancellationToken.None);
            run?.Done("CheckRemaining");
            if (retainRoot)
            {
                run?.Skip("Quarantine", "Working folder retained");
                run?.Skip("RemoveSourceEntries", "Working folder retained");
                journal.Record("complete-source-retained");
                return new(publishedFolder, true, "Selected Resolve projects moved. The entire working folder was retained because it is shared or contains unverified files.", nameWarning);
            }
            sourceLease.Dispose();
            progress?.Invoke("Closing DaVinci Resolve before removing original files");
            await resolve.CloseForMoveAsync(token);
            token.ThrowIfCancellationRequested();
            ArchiveFileTransfer.Check(root);
            ArchiveMoveSafety.RequireState(root, original!, CancellationToken.None);
            run?.Paths(quarantine: renamed);
            token.ThrowIfCancellationRequested();
            run?.Start("Quarantine");
            journal.Record("before-quarantine");
            PhysicalPathSafety.Require(root, originalRootIdentity);
            await ArchiveMoveSafety.IsolateSourceAsync(root, renamed, original!, originalRootIdentity, token, progress,
                detail => run?.RecordQuarantineRetry(detail));
            quarantine = renamed;
            PhysicalPathSafety.Require(quarantine, originalRootIdentity);
            journal.Record("quarantined");
            run?.Done("Quarantine");
            if (checkLibrary && HasRemainingUse(root, work, library, CancellationToken.None))
                throw new IOException("A new project dependency appeared; quarantined files retained.");
            run?.Start("RemoveSourceEntries", original!.Count + 1);
            journal.Record("before-cleanup");
            ArchiveMoveSafety.DeleteQuarantine(root, quarantine, original!, sourceHashes, originalRootIdentity,
                () => VerifyArchive(CancellationToken.None), token, path => run?.Removed(path), receipt => run?.RecordChecksum("VerifyQuarantinedSource", receipt));
            run?.Flush();
                journal.Record("complete");
            return new(publishedFolder, true, NameWarning: nameWarning);
        }
        catch (Exception ex) when (publishedFolder != null)
        {
            cleanupUncertain = true;
            return new(publishedFolder, false, (File.Exists(Path.Combine(publishedFolder, ArchiveExecution.IncompleteMarker)) ? "Shared archive verification failed. " : "Shared archive verified. ") + $"Move stopped after {removed}/{items.Count} project removals: {ex.Message}" +
                (quarantine != null ? " Source retained at " + quarantine : "") + (journal != null ? " Recovery log: " + journal.Path : ""), nameWarning);
        }
        catch (Exception ex) when (staging != null && ex is not OperationCanceledException)
        { cleanupUncertain = true; throw new IOException(ArchiveSpace.Explain(ex, staging) + "\nIncomplete archive retained at " + staging, ex); }
        catch (Exception ex) when (ArchiveSpace.IsFull(ex) && ex is not ArchiveSpaceException)
        { throw new ArchiveSpaceException(ArchiveSpace.Explain(ex, staging ?? scratch.FullName), ex); }
        finally
        {
            journal?.Dispose();
            // Retain scratch whenever a native operation has an uncertain outcome. Never delete
            // unknown contents or traverse a directory managed by Resolve.
            if (!cleanupUncertain)
            {
                run?.Start("ScratchCleanup");
                bool cleaned = scratch.TryCleanup();
                run?.Done("ScratchCleanup", cleaned ? "Removed verified scratch" : "Unverified scratch retained");
            }
            else run?.Skip("ScratchCleanup", "Native outcome uncertain; retained");
        }
    }

    private static string ProjectFileStem(int index, string name)
    {
        var safe = ArchiveNames.Component($"project-{index:D3} - {name}", false);
        return safe;
    }

    private static bool UsesRoot(Project p, string root) =>
        p.Roots.Any(path => ArchiveFileTransfer.OverlappingWorkingFolder(root, path)) ||
        p.AllMediaPaths.Any(path => PhysicalPathSafety.ReferenceMayUseRoot(root, path)) ||
        ArchiveFileTransfer.OverlappingWorkingFolder(root, p.OfflineProxyPath) ||
        ArchiveFileTransfer.OverlappingWorkingFolder(root, p.OfflineCachePath) ||
        ArchiveFileTransfer.OverlappingWorkingFolder(root, p.OfflineGalleryPath);

    internal static bool HasRemainingUse(string root, string work, string library, CancellationToken token)
    {
        var scan = new ProjectArchiverService().Scan(library, work, token, includeUnmapped: true);
        try { return scan.Warnings != 0 || scan.Projects.Any(p => !p.MediaPoolComplete || UsesRoot(p, root)); }
        finally { foreach (var project in scan.Projects) project.DisposeThumbnails(); }
    }

    private static bool CheckMembership(Project[] chosen, Project[] members, string root, string work, string library, CancellationToken token, bool requireComplete, HashSet<string>? removedIds = null)
    {
        var scan = new ProjectArchiverService().Scan(library, work, token, includeUnmapped: true);
        try
        {
            token.ThrowIfCancellationRequested();
            if (requireComplete && (scan.Warnings != 0 || scan.Projects.Any(p => !p.MediaPoolComplete)))
                throw new IOException("The full Resolve library could not be verified. No shared projects will be removed.");
            if (removedIds != null && scan.Projects.Any(p => removedIds.Contains(p.Id)))
                throw new IOException("A removed Resolve project reappeared. Original retained.");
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