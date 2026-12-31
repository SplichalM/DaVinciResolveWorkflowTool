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

internal sealed record ArchiveOutcome(string Folder, bool SourceRemoved, string? Warning = null, string? NameWarning = null);
internal sealed class ArchiveExecution(IArchiveResolve resolve, Func<string, DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.DiskCapacity>? readCapacity = null)
{
    internal const string IncompleteMarker = ".archive-incomplete";
    internal const string Manifest = ".archive-checksums.json";
    private static readonly StringComparer Paths = ArchiveFileTransfer.Paths;

    internal async Task<ArchiveOutcome> ExecuteAsync(Project project, string work, string archive, string library,
        ArchiveOptions options, Action<string>? progress, CancellationToken token, bool checkLibrary = true, ArchiveProgressJournal? run = null)
    {
        run?.Start("Preflight");
        if (project.IsArchived || project.Roots.Length != 1) throw new IOException("Project has no unique working folder.");
        if (!project.MediaPoolComplete) throw new IOException("Media Pool inventory is incomplete. Refresh the catalog before archiving.");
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
        PhysicalPathSafety.RequireMoveSupport(options.Move);
        PhysicalPathSafety.Separate(root, archiveRoot);
        if (checkLibrary) { PhysicalPathSafety.Separate(root, library); PhysicalPathSafety.Separate(archiveRoot, library); }
        var originalRootIdentity = PhysicalPathSafety.Identity(root);
        var originalArchiveRootIdentity = PhysicalPathSafety.Identity(archiveRoot);
        run?.Done("Preflight");
        var scratch = new ScratchWorkspace("resolve-archive-");
        run?.Paths(scratch: scratch.FullName);
        string snapshot = scratch.NewPath("source.drp");
        string? staging = null;
        bool published = false;
        bool preserveScratch = false;
        string? nameWarning = null;
        string? quarantine = null;
        MoveJournal? journal = null;
        try
        {
            progress?.Invoke("Preparing Resolve project");
            run?.Start("Snapshots", detail: project.Id);
            ArchiveSpace.Require(scratch.FullName, ArchiveSpace.Reserve, readCapacity);
            preserveScratch = true;
            var live = await resolve.SnapshotAsync(project.Name, project.Id, snapshot, token);
            scratch.RecordExport(snapshot, CancellationToken.None);
            preserveScratch = false;
            ValidateDrp(snapshot);
            run?.Advance("Snapshots", project.Id);
            token.ThrowIfCancellationRequested();
            run?.Start("SourceInventory");
            string? database = checkLibrary ? Path.Combine(project.ProjectFileFolder, "Project.db") : null;
            var dbHash = options.Move ? ArchiveMoveSafety.SnapshotDatabaseHash(database, live.SourceProof,
                receipt => run?.RecordChecksum("SnapshotSourceDatabase", receipt)) : null;
            if (options.Move) originalState = SourceState(root, token, allowLinks: true);
            // Resolve's live Media Pool is authoritative; also retain the independently discovered source dependencies.
            var mandatory = live.Media.Concat(project.AllMediaPaths).Distinct(Paths).ToArray();
            run?.Done("SourceInventory");
            run?.Start("Plan");
            progress?.Invoke("Building file list");
            var executionProject = live.ApplyWorkingPaths(project, options.Proxy, checkLibrary);
            PhysicalPathSafety.Require(root, originalRootIdentity);
            PhysicalPathSafety.Require(archiveRoot, originalArchiveRootIdentity);
            var plan = ArchiveFileTransfer.Build(executionProject, work, archive, options, mandatory, live.Proxies, token,
                fusionPaths: live.FusionBindings?.Select(b => b.Source), supplementalPaths: live.SupplementalFiles, protectedLibrary: checkLibrary ? library : null,
                verifiedExistingDestination: run?.VerifiedExistingDestination(archiveRoot));
            var excludedHashes = options.Move ? ArchiveMoveSafety.HashExcluded(plan, originalState!, token) : null;
            run?.PlanFiles(plan);
            run?.Done("Plan");
            run?.Start("Capacity");
            var resumed = run?.VerifiedResumeRoot(plan, archiveRoot);
            long alreadyCopied = resumed == null ? 0 : plan.Files.Where(f => File.Exists(Path.Combine(resumed, f.Relative)))
                .Sum(f => Math.Min(f.Length, new FileInfo(Path.Combine(resumed, f.Relative)).Length));
            ArchiveSpace.RequireCombined(archiveRoot, plan.Bytes - alreadyCopied, scratch.FullName,
                new FileInfo(snapshot).Length, readCapacity);
            run?.Done("Capacity");
            token.ThrowIfCancellationRequested();
            run?.Start("Staging");
            staging = resumed ?? Path.Combine(archiveRoot, ".archive-" + Guid.NewGuid().ToString("N"));
            run?.Paths(staging: staging, destination: plan.Destination);
            if (resumed == null)
            {
                Directory.CreateDirectory(staging);
                using (new FileStream(Path.Combine(staging, IncompleteMarker), FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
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
            progress?.Invoke("Verifying SHA-256 checksums");
            ArchiveFileTransfer.Verify(plan, staging, hashes, false, token, () => run?.Verified("VerifyCopiedFiles"), receipt => run?.RecordChecksum("VerifyCopiedFiles", receipt));
            run?.Done("VerifyCopiedFiles");
            token.ThrowIfCancellationRequested();
            // The final pathname must already exist when Resolve relinks the media.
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
            var drp = Path.Combine(plan.Destination, ArchiveNames.Available(plan.Destination, "project.drp", true));
            var liveMedia = live.Media.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Media[p], Paths);
            var manualMedia = plan.ManualMediaFor(liveMedia.Keys);
            if (manualMedia.Count == 0) run?.Skip("ManualRelink", "No colliding external media");
            var liveProxies = options.Proxy
                ? live.Proxies.Select(Path.GetFullPath).Distinct(Paths).ToDictionary(p => p, p => plan.Proxies[p], Paths)
                : new Dictionary<string, string>(Paths);
            progress?.Invoke("Relinking and reopening archived Resolve project");
            scratch.RequireRoot();
            preserveScratch = true;
            var cleanupWarning = await resolve.RelinkAsync(project.Name, project.Id, options.ResolveName, snapshot, drp,
                plan.CacheFolder, plan.ProxyFolder, plan.WorkingFolders[project.Id].Optimized,
                Path.Combine(plan.Destination, "Gallery"), liveMedia, liveProxies, options.Proxy, live.ClipBindings, live.FusionBindings,
                plan.Fusion, manualMedia, () => { if (manualMedia.Count > 0) run?.Start("ManualRelink", manualMedia.Count); }, token);
            preserveScratch = cleanupWarning != null;
            ValidateDrp(drp);
            run?.Advance("RelinkProjects", project.Id);
            foreach (var mapping in manualMedia)
                run?.Advance("ManualRelink", mapping.Key + " -> " + mapping.Value);
            token.ThrowIfCancellationRequested();
            run?.Start("VerifyProjectNames");
            var actualName = ReadDrpName(drp);
            if (string.Equals(options.ResolveName, actualName, StringComparison.Ordinal))
                run?.Advance("VerifyProjectNames", project.Id);
            else
            {
                nameWarning = ProjectNameMismatch(options.ResolveName, actualName, drp);
                run?.Warn("VerifyProjectNames", nameWarning);
            }
            progress?.Invoke("Verifying final archive");
            run?.Start("VerifyFinalFiles");
            ArchiveFileTransfer.Verify(plan, plan.Destination, hashes, false, token, () => run?.Verified("VerifyFinalFiles"), receipt => run?.RecordChecksum("VerifyFinalFiles", receipt));
            run?.Done("VerifyFinalFiles");
            token.ThrowIfCancellationRequested();
            run?.Start("Manifest");
            var drpHash = ArchiveFileTransfer.Hash(drp, token);
            var copied = plan.Files.ToDictionary(f => f.Relative, f => hashes[f.Source], Paths);
            var manifestState = SourceState(plan.Destination, token);
            var manifest = new
            {
                Version = 1, HasUnverifiedDependencies = live.DependencyWarnings is { Length: > 0 }, SourceProjectId = project.Id, ProjectName = actualName, RequestedProjectName = options.ResolveName, NameWarning = nameWarning, ProjectFile = Path.GetFileName(drp),
                DependencyWarnings = live.DependencyWarnings ?? [],
                LinkedSources = plan.LinkedSources,
                LinkedArchivePaths = plan.LinkedArchivePaths,
                SourceFilePaths = plan.Files.Select(f => new { Source = f.Source, Archive = f.Relative }).ToArray(),
                RetainedPreviousFiles = run?.RetainedPreviousFiles ?? [],
                ManualMedia = plan.ManualMedia.ToDictionary(p => p.Key, p => Path.GetRelativePath(plan.Destination, p.Value), Paths),
                FusionFiles = plan.Fusion.ToDictionary(p => p.Key, p => Path.GetRelativePath(plan.Destination, p.Value), Paths),
                SupplementalFiles = plan.Supplemental.ToDictionary(p => p.Key, p => Path.GetRelativePath(plan.Destination, p.Value), Paths),
                Directories = manifestState.Where(x => x.Value.Directory).Select(x => x.Key).ToArray(),
                Files = manifestState.Where(x => !x.Value.Directory).Select(x => Path.Combine(plan.Destination, x.Key))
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
            var manifestReceipt = ArchiveMoveSafety.WriteManifest(manifestPath, manifest);
            var archiveHashes = manifest.Files.ToDictionary(f => Path.Combine(plan.Destination, f.Path), f => f.SHA256, Paths);
            var archiveLengths = manifest.Files.ToDictionary(f => Path.Combine(plan.Destination, f.Path), f => f.Length, Paths);
            foreach (var retained in manifest.RetainedPreviousFiles)
            {
                var retainedPath = Path.Combine(plan.Destination, retained.Path);
                if (!archiveHashes.TryGetValue(retainedPath, out var hash) || hash != retained.SHA256 ||
                    !archiveLengths.TryGetValue(retainedPath, out var length) || length != retained.Length)
                    throw new IOException("Retained previous archive file changed: " + retained.Path);
            }
            if (plan.Files.Any(f => !archiveHashes.TryGetValue(Path.Combine(plan.Destination, f.Relative), out var hash) || hash != hashes[f.Source]) ||
                !archiveHashes.TryGetValue(drp, out var savedDrpHash) || savedDrpHash != drpHash)
                throw new IOException("Incomplete archive manifest or DRP checksum: " + drp);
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
            published = true;
            run?.Done("Publish");
            if (live.DependencyWarnings is { Length: > 0 })
            {
                preserveScratch = cleanupWarning != null;
                return new(plan.Destination, false, "Archive copy created; original retained because dependencies require verification: " + string.Join("; ", live.DependencyWarnings) + " " + cleanupWarning, nameWarning);
            }
            if (cleanupWarning != null)
            {
                preserveScratch = true;
                return new(plan.Destination, false, "Archive verified; original retained. " + cleanupWarning, nameWarning);
            }
            if (!options.Move) return new(plan.Destination, false, NameWarning: nameWarning);

            // No destructive action until every source and archive file has been rechecked and leased.
            run?.Start("MovePreflight");
            progress?.Invoke("Rechecking original before Move");
            if (!plan.CoversSource(originalState!))
                return new(plan.Destination, false, "Archive verified; unarchived files outside proven excluded helper categories. Original retained.", nameWarning);
            var sourceHashes = ArchiveMoveSafety.CombineSourceHashes(hashes, excludedHashes!);
            var sourceIdentities = plan.Files.ToDictionary(f => f.Source, f => f.Identity, Paths);
            foreach (var e in originalState!.Where(x => !x.Value.Directory && x.Value.LinkTarget == null))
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
            VerifyArchive(token);
            ArchiveMoveSafety.RequireState(root, originalState!, token);
            sourceLease.Recheck(token, receipt => run?.RecordChecksum("SourceLeaseRecheck", receipt));
            if (checkLibrary) CheckShared(project, work, library, token);
            ArchiveMoveSafety.RequireState(root, originalState!, token);
            PhysicalPathSafety.Require(root, originalRootIdentity);
            PhysicalPathSafety.Require(archiveRoot, originalArchiveRootIdentity);
            ArchiveMoveSafety.RequireDatabase(database, dbHash, token, receipt => run?.RecordChecksum("VerifySourceDatabase", receipt)); // Last slow check before the native call.
            token.ThrowIfCancellationRequested();
            var renamed = Path.Combine(Path.GetDirectoryName(root)!, ".archive-moved-" + Guid.NewGuid().ToString("N"));
            journal = new MoveJournal(root, plan.Destination, renamed, [project.Id]);
            run?.RecordCleanupCheckpoint(root, originalRootIdentity, originalState!, sourceHashes);
            run?.Done("MovePreflight");
            run?.Start("RemoveProjects", detail: project.Id);
            journal.Record("before-project-removal", project.Id);
            preserveScratch = true;
            scratch.RequireRoot();
            await resolve.RemoveIsolatedAsync(project.Name, project.Id, scratch.FullName, dbHash, CancellationToken.None);
            preserveScratch = false;
            journal.Record("project-removed", project.Id);
            run?.Advance("RemoveProjects", project.Id);
            token.ThrowIfCancellationRequested();
            // Keep archive handles open through cleanup, but release source handles before renaming.
            ArchiveMoveSafety.RequireState(root, originalState!, CancellationToken.None);
            sourceLease.Recheck(CancellationToken.None, receipt => run?.RecordChecksum("SourceLeaseRecheck", receipt));
            VerifyArchive(CancellationToken.None);
            run?.Start("CheckRemaining");
            if (checkLibrary && SharedArchiveExecution.HasRemainingUse(root, work, library, CancellationToken.None))
                return new(plan.Destination, false, "Archive verified; another project needs the original files. Recovery log: " + journal.Path, nameWarning);
            run?.Done("CheckRemaining");
            sourceLease.Dispose();
            progress?.Invoke("Closing DaVinci Resolve before removing original files");
            await resolve.CloseForMoveAsync(token);
            token.ThrowIfCancellationRequested();
            quarantine = root;
            try
            {
                ArchiveFileTransfer.Check(root);
                ArchiveMoveSafety.RequireState(root, originalState!, CancellationToken.None);
                run?.Paths(quarantine: renamed);
                token.ThrowIfCancellationRequested();
                run?.Start("Quarantine");
                journal.Record("before-quarantine");
                PhysicalPathSafety.Require(root, originalRootIdentity);
                await ArchiveMoveSafety.IsolateSourceAsync(root, renamed, originalState!, originalRootIdentity, token, progress,
                    detail => run?.RecordQuarantineRetry(detail)); // Never fall back to deletion in the active source folder.
                quarantine = renamed;
                PhysicalPathSafety.Require(quarantine, originalRootIdentity);
                journal.Record("quarantined");
                run?.Done("Quarantine");
                if (checkLibrary && SharedArchiveExecution.HasRemainingUse(root, work, library, CancellationToken.None))
                    throw new IOException("A new project dependency appeared; quarantined files retained.");
                run?.Start("RemoveSourceEntries", originalState!.Count + 1);
                journal.Record("before-cleanup");
                ArchiveMoveSafety.DeleteQuarantine(root, quarantine, originalState!, sourceHashes, originalRootIdentity,
                    () => VerifyArchive(CancellationToken.None), token, path => run?.Removed(path), receipt => run?.RecordChecksum("VerifyQuarantinedSource", receipt));
                run?.Flush();
                journal.Record("complete");
                return new(plan.Destination, true, NameWarning: nameWarning);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                return new(plan.Destination, false, (File.Exists(Path.Combine(plan.Destination, IncompleteMarker)) ? "Archive verification failed; remaining original files retained in " : "Archive verified; original files retained in ") + quarantine + ". " + ArchiveSpace.Explain(ex, plan.Destination) + " Recovery log: " + journal.Path, nameWarning);
            }
        }
        catch (Exception ex) when (published && (ex is IOException or UnauthorizedAccessException or OperationCanceledException))
        {
            return new(staging!, false, (File.Exists(Path.Combine(staging!, IncompleteMarker)) ? "Archive verification failed. Original cleanup stopped: " : "Archive verified. Original cleanup stopped: ") + ArchiveSpace.Explain(ex, staging!) + (journal != null ? " Recovery log: " + journal.Path : ""), nameWarning);
        }
        catch (Exception ex) when (staging != null && !published && ex is not OperationCanceledException)
        {
            throw new IOException(ArchiveSpace.Explain(ex, staging) + "\nIncomplete archive retained at " + staging, ex);
        }
        catch (Exception ex) when (ArchiveSpace.IsFull(ex) && ex is not ArchiveSpaceException)
        { throw new ArchiveSpaceException(ArchiveSpace.Explain(ex, staging ?? scratch.FullName), ex); }
        finally
        {
            journal?.Dispose();
            // Scratch may contain isolated native working folders. Retain them on uncertainty,
            // and never enumerate/delete unexpected contents managed by Resolve.
            if (!preserveScratch)
            {
                run?.Start("ScratchCleanup");
                bool cleaned = scratch.TryCleanup();
                run?.Done("ScratchCleanup", cleaned ? "Removed verified scratch" : "Unverified scratch retained");
            }
            else run?.Skip("ScratchCleanup", "Native outcome uncertain; retained");
        }
    }

    internal sealed record SourceEntry(bool Directory, long Length, DateTime Written, PhysicalIdentity? Identity = null,
        string? LinkTarget = null, PhysicalIdentity? TargetIdentity = null);
    internal static Dictionary<string, SourceEntry> SourceState(string root, CancellationToken token, bool allowLinks = false)
    {
        ArchiveFileTransfer.Check(root);
        var rootIdentity = PhysicalPathSafety.Identity(root);
        var entries = new Dictionary<string, SourceEntry>(Paths);
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var folder))
            foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, item.FullName);
                if (allowLinks && OperatingSystem.IsWindows() && (item.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var raw = PhysicalPathSafety.RawLinkTarget(item.FullName);
                    var linkIdentity = PhysicalPathSafety.LinkIdentity(item.FullName);
                    PhysicalPathSafety.RequireSameVolume(rootIdentity, linkIdentity, item.FullName);
                    var target = PhysicalPathSafety.ResolveReference(item.FullName, out var followed);
                    if (!followed) throw new IOException("Unverified source link: " + item.FullName);
                    entries.Add(relative, new(item is DirectoryInfo, 0, default, linkIdentity, raw,
                        PhysicalPathSafety.Identity(target)));
                    continue; // never traverse a linked target during source ownership verification or deletion
                }
                ArchiveFileTransfer.Check(item.FullName);
                var identity = PhysicalPathSafety.Identity(item.FullName);
                PhysicalPathSafety.RequireSameVolume(rootIdentity, identity, item.FullName);
                PhysicalPathSafety.RequireSingleLink(item.FullName, identity);
                if (item is DirectoryInfo) { entries.Add(relative, new(true, 0, default, identity)); pending.Push(item.FullName); }
                else entries.Add(relative, new(false, ((FileInfo)item).Length, item.LastWriteTimeUtc, identity));
            }
        return entries;
    }
    internal static bool SameState(Dictionary<string, SourceEntry> first, Dictionary<string, SourceEntry> second) =>
        first.Count == second.Count && first.All(x => second.TryGetValue(x.Key, out var value) && x.Value == value);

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
                    p.AllMediaPaths.Any(path => PhysicalPathSafety.ReferenceMayUseRoot(original.Roots[0], path)) ||
                    p.Roots.Any(path => ArchiveFileTransfer.OverlappingWorkingFolder(original.Roots[0], path)) ||
                    ArchiveFileTransfer.OverlappingWorkingFolder(original.Roots[0], p.OfflineProxyPath) ||
                    ArchiveFileTransfer.OverlappingWorkingFolder(original.Roots[0], p.OfflineCachePath) ||
                    ArchiveFileTransfer.OverlappingWorkingFolder(original.Roots[0], p.OfflineGalleryPath))))
                throw new IOException("Cannot prove the working folder is exclusive to this project. Use Copy to keep the original.");
        }
        finally { foreach (var p in scan.Projects) p.DisposeThumbnails(); }
    }

    internal static string ProjectNameMismatch(string expected, string actual, string path) =>
        $"Expected name: {expected}\nCurrent name: {actual}\nExport: {path}";

    internal static string ReadDrpName(string path, bool verifyFull = true)
    {
        ArchiveFileTransfer.Check(path);
        using var zip = ZipFile.OpenRead(path);
        var entries = zip.Entries.Where(e => e.FullName == "project.xml").ToArray();
        if (entries.Length != 1 || entries[0].Length <= 0 || entries[0].Length > 1024L * 1024 * 1024)
            throw new IOException("Missing, duplicate or oversized DRP project.xml: " + path);
        using var stream = entries[0].Open();
        // Native Resolve XML has C++ names such as ListMgt::LmPowerNodeList.
        // Disable namespace interpretation, prohibit DTDs/entities, and scan the complete document.
        using var reader = new System.Xml.XmlTextReader(stream)
        {
            Namespaces = false, DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null
        };
        string? actual = null;
        try
        {
            if (reader.MoveToContent() != System.Xml.XmlNodeType.Element || reader.Name != "SM_Project")
                throw new IOException("Unexpected DRP XML project root: " + path);
            while (!reader.EOF)
            {
                if (reader.Depth == 1 && reader.NodeType == System.Xml.XmlNodeType.Element && reader.Name == "ProjectName")
                {
                    if (actual != null) throw new IOException("Duplicate DRP project name: " + path);
                    actual = reader.ReadElementContentAsString();
                    if (!verifyFull && !string.IsNullOrWhiteSpace(actual)) return actual;
                    continue;
                }
                reader.Read();
            }
        }
        catch (System.Xml.XmlException ex) { throw new IOException("Invalid exported DRP project metadata: " + path, ex); }
        if (string.IsNullOrWhiteSpace(actual)) throw new IOException("Missing exported DRP project name: " + path);
        return actual;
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
