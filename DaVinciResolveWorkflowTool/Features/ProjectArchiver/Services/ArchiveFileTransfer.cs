using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal sealed record ArchiveOptions(string FolderName, string ResolveName, bool Proxy, bool Cache, bool Optimized, bool Move);
internal sealed record ArchiveFile(string Source, string Relative, long Length, DateTime Written, PhysicalIdentity? Identity = null);
internal sealed record ArchivePlan(string Source, string Destination, ArchiveFile[] Files, string[] Directories,
    Dictionary<string, string> Media, Dictionary<string, string> Proxies, long Bytes, string CacheFolder, string ProxyFolder)
{
    internal Dictionary<string, string> LinkedSources { get; init; } = new(ArchiveFileTransfer.Paths);
    internal Dictionary<string, string> LinkedArchivePaths { get; init; } = new(ArchiveFileTransfer.Paths);
    internal Dictionary<string, PhysicalIdentity?> LinkedTargetIdentities { get; init; } = new(ArchiveFileTransfer.Paths);
    internal PhysicalIdentity? SourceIdentity { get; init; }
    internal PhysicalIdentity? ArchiveParentIdentity { get; init; }
    internal Dictionary<string, string> Fusion { get; init; } = new(ArchiveFileTransfer.Paths);
    internal Dictionary<string, string> Supplemental { get; init; } = new(ArchiveFileTransfer.Paths);
    internal Dictionary<string, string> ManualMedia { get; init; } = new(ArchiveFileTransfer.Paths);
    internal Dictionary<string, string> ManualMediaFor(IEnumerable<string> paths) =>
        paths.Select(Path.GetFullPath).Distinct(ArchiveFileTransfer.Paths).Where(ManualMedia.ContainsKey)
            .ToDictionary(p => p, p => ManualMedia[p], ArchiveFileTransfer.Paths);
    internal Dictionary<string, (string Cache, string Proxy, string Optimized)> WorkingFolders { get; init; } = new(StringComparer.Ordinal);
    // Only named, project-owned optional directories are eligible for intentionally excluded files.
    internal Dictionary<string, bool> InternalExclusions { get; init; } = new(ArchiveFileTransfer.Paths);
    internal void VerifyLinks()
    {
        foreach (var link in LinkedSources)
        {
            var shortcut = PhysicalPathSafety.ReadFolderShortcut(link.Key);
            var actual = PhysicalPathSafety.ResolveReference(link.Key, out var linked);
            if (shortcut != null) { actual = shortcut; linked = true; }
            if (!linked || !ArchiveFileTransfer.Paths.Equals(actual, link.Value))
                throw new IOException("Linked project source changed: " + link.Key);
            PhysicalPathSafety.Require(actual, LinkedTargetIdentities[link.Key]);
        }
    }
    internal bool CoversSource(Dictionary<string, ArchiveExecution.SourceEntry> state)
    {
        var copied = Files.Select(f => f.Source).ToHashSet(ArchiveFileTransfer.Paths);
        foreach (var entry in state.Where(x => !x.Value.Directory || x.Value.LinkTarget != null))
        {
            var path = Path.Combine(Source, entry.Key);
            if (entry.Value.LinkTarget != null ? LinkedSources.ContainsKey(path) : copied.Contains(path)) continue;
            // A more specific Optimized Media category overrides its parent CacheClip category.
            var category = InternalExclusions.Where(x => ArchiveFileTransfer.Inside(x.Key, path))
                .OrderByDescending(x => x.Key.Length).FirstOrDefault();
            if (category.Key == null || !category.Value) return false;
        }
        return true;
    }
}

internal static class ArchiveFileTransfer
{
    internal static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static void Check(string path)
    {
        ProjectSnapshot.CheckPath(path);
        for (var dir = Directory.GetParent(path); dir != null; dir = dir.Parent)
            ProjectSnapshot.CheckPath(dir.FullName);
    }

    // Portable archive names: reserve Windows device aliases on every platform.
    internal static string Name(string name) => ArchiveNames.Component(name, false, archiveRoot: true);

    internal static readonly string[] ProxyNames = ["ProxyMedia", "Proxy Media"];
    internal static readonly string[] CacheNames = ["CacheClip", "Cache Clip", "CacheClips", "Cache Clips"];
    internal static readonly string[] OptimizedNames = ["OptimizedMedia", "Optimized Media"];
    internal static bool NamedDirectChild(string root, string path, string[] names) =>
        Paths.Equals(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)), Path.TrimEndingDirectorySeparator(root)) &&
        names.Contains(Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), StringComparer.OrdinalIgnoreCase);
    internal static bool ValidInternalConfiguration(string root, string path, string[] names) =>
        !Inside(root, path) || NamedDirectChild(root, path, names);
    private static string ShortHash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    private static string[] Named(string root, params string[] names)
    {
        if (!Directory.Exists(root)) return [];
        _ = PhysicalPathSafety.ResolveReference(root, out _);
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.GetDirectories(root).Where(p => wanted.Contains(Path.GetFileName(p))).ToArray();
    }
    private static string? ExistingFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try { _ = PhysicalPathSafety.ResolveReference(path, out _); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (!Directory.Exists(path)) throw new IOException("Working folder is not a directory.");
        return path;
    }
    private static string ProjectChild(string folder, Project project)
    {
        var id = project.Id.Replace("-", "").Trim('{', '}');
        var matches = Directory.EnumerateDirectories(folder).Where(p =>
            string.Equals(Path.GetFileName(p).Replace("-", "").Trim('{', '}'), id, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : folder;
    }

    // These are estimates of what will be retained; the transfer never deletes external files.
    internal static string[] RetainedWorkingMedia(Project project)
    {
        if (project.Roots.Length != 1) return [];
        var root = project.Roots[0];
        var retained = new List<string>();
        bool External(string? path) => !string.IsNullOrWhiteSpace(path) &&
            (!Path.IsPathFullyQualified(path) || !Inside(root, path));
        if (External(project.OfflineProxyPath)) retained.Add("Proxy Media");
        if (External(project.OfflineCachePath)) { retained.Add("Render Cache"); retained.Add("Optimized Media"); }
        if (External(project.OfflineOptimizedPath) && !retained.Contains("Optimized Media")) retained.Add("Optimized Media");
        if (External(project.OfflineGalleryPath)) retained.Add("Gallery");
        return retained.ToArray();
    }

    internal static bool OverlappingWorkingFolder(string root, string? path) =>
        !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) &&
        (Inside(root, path) || Inside(path, root) ||
            (Directory.Exists(root) && Directory.Exists(path) &&
             (PhysicalPathSafety.PhysicalInside(root, PhysicalPathSafety.ResolveReference(path, out _)) ||
              PhysicalPathSafety.PhysicalInside(PhysicalPathSafety.ResolveReference(path, out _), root))));

    internal static ArchivePlan Build(Project project, string work, string archive, ArchiveOptions options,
        IEnumerable<string> mediaPaths, IEnumerable<string> proxyPaths, CancellationToken token, Project[]? sharedMembers = null, Project[]? selectedMembers = null, IEnumerable<string>? fusionPaths = null, IEnumerable<string>? supplementalPaths = null, string? protectedLibrary = null, string? verifiedExistingDestination = null)
    {
        if (project.IsArchived || project.Roots.Length != 1) throw new IOException("Select a project with one verified working folder.");
        if (!Path.IsPathFullyQualified(work) || !Path.IsPathFullyQualified(archive)) throw new IOException("Set both project folders first.");
        work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(work));
        archive = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Roots[0]));
        if (!Paths.Equals(Path.GetDirectoryName(root), work) || Inside(root, archive) || Inside(archive, root))
            throw new IOException("Source and archive folders must be separate project locations.");
        PhysicalPathSafety.RequireMoveSupport(options.Move);
        Check(root); Check(archive);
        if (!Directory.Exists(root) || !Directory.Exists(archive)) throw new IOException("Source or archive folder is missing.");
        PhysicalPathSafety.Separate(root, archive);
        var sourceIdentity = PhysicalPathSafety.Identity(root);
        var archiveIdentity = PhysicalPathSafety.Identity(archive);
        if (ProjectVolume.Read(root).HasNestedMount(root) || ProjectVolume.Read(archive).HasNestedMount(archive))
            throw new IOException("Nested mounted volumes are not supported.");
        var final = Path.Combine(archive, Name(options.FolderName));
        if (ArchiveNames.ExistsPortable(archive, Path.GetFileName(final)) &&
            (verifiedExistingDestination == null || !Paths.Equals(final, verifiedExistingDestination)))
            throw new IOException("The destination already exists. Choose another name.");
        var sources = new Dictionary<string, ArchiveFile>(Paths);
        var physicalSources = new Dictionary<PhysicalIdentity, ArchiveFile>();
        var links = new Dictionary<string, string>(Paths);
        var linkIds = new Dictionary<string, PhysicalIdentity?>(Paths);
        var linkDestinations = new Dictionary<string, string>(Paths);
        var folderDestinations = new Dictionary<PhysicalIdentity, string>();
        var walkedLinks = new HashSet<string>(Paths);
        var walkedLinkIds = new HashSet<PhysicalIdentity>();
        void RecordLink(string alias, string actual)
        {
            if (protectedLibrary != null && (PhysicalPathSafety.PhysicalInside(protectedLibrary, actual) ||
                (Directory.Exists(actual) && PhysicalPathSafety.PhysicalInside(actual, protectedLibrary))))
                throw new IOException("Linked target overlaps Resolve project library: " + alias);
            var id = PhysicalPathSafety.Identity(actual);
            if (links.TryGetValue(alias, out var previous) && (!Paths.Equals(previous, actual) || linkIds[alias] != id))
                throw new IOException("Linked target changed: " + alias);
            links[alias] = actual;
            linkIds[alias] = id;
        }
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relocated = new HashSet<string>(Paths);
        var names = new ArchiveNames();
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var media = new Dictionary<string, string>(Paths);
        var proxies = new Dictionary<string, string>(Paths);
        var fusion = new Dictionary<string, string>(Paths);
        var supplemental = new Dictionary<string, string>(Paths);
        var omit = new HashSet<string>(Paths);
        var optional = new List<(string Source, MediaKind Kind, string CategoryRoot)>();
        var grouped = sharedMembers != null;
        var members = sharedMembers ?? [project];
        var chosen = selectedMembers ?? [project];
        var chosenIds = chosen.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var optimizedRoots = Named(root, OptimizedNames).ToList();
        var workingFolders = new Dictionary<string, (string Cache, string Proxy, string Optimized)>(StringComparer.Ordinal);
        var categoryTargets = new Dictionary<string, string>(Paths);

        string[] Roots(string? configured, params string[] aliases)
        {
            // An explicitly configured but missing folder is not permission to guess a different folder.
            // Misconfigured internal ordinary directories remain mandatory data.
            string[] results;
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured) &&
                ValidInternalConfiguration(root, Path.GetFullPath(configured), aliases))
                results = ExistingFolder(configured) is string path ? [path] : [];
            else results = Named(root, aliases);
            if (results.Length > 1) throw new IOException("Multiple working folders match the same media type.");
            return results;
        }
        // This is a new archive-only namespace. Never merge external content into a user's
        // existing folder called External Media (or a case/normalization equivalent).
        var externalFolder = ArchiveNames.Available(root, "External Media", false);
        string DestinationFor(string folder, string category)
        {
            if (Inside(root, folder)) return Path.Combine(final, Path.GetRelativePath(root, folder));
            // Preserve a local category directory byte-for-byte, even if Resolve's live
            // working folder points outside it. Isolate the external tree at directory level,
            // never rename or merge Resolve-managed files with coincident relative names.
            var target = ArchiveNames.ExistsPortable(root, category)
                ? Path.Combine(final, externalFolder, category) : Path.Combine(final, category);
            return grouped ? Path.Combine(target, ShortHash(OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder)) : target;
        }

        void AddOptional(string folder, MediaKind kind, Project member)
        {
            // The configured external helper root is copied, never moved or deleted.
            // Prefer a uniquely matching project UUID child. If no unique match exists,
            // retain the complete verified configured helper tree rather than losing cache.
            // Add() deduplicates common source files when selected projects share that tree.
            var source = Inside(root, folder) ? folder : ProjectChild(folder, member);
            optional.Add((source, kind, folder));
        }

        foreach (var member in members)
        {
            var isChosen = chosenIds.Contains(member.Id);
            bool OutsideUnselected(string? path) => !isChosen && !string.IsNullOrWhiteSpace(path) &&
                (!Path.IsPathFullyQualified(path) || !Inside(root, path));
            var proxyRoots = OutsideUnselected(member.OfflineProxyPath) ? [] : Roots(member.OfflineProxyPath, ProxyNames);
            var cacheRoots = OutsideUnselected(member.OfflineCachePath) ? [] : Roots(member.OfflineCachePath, CacheNames);
            var finalProxy = proxyRoots.FirstOrDefault() is string prox ? DestinationFor(prox, "ProxyMedia") : Path.Combine(final, "ProxyMedia");
            var finalCache = cacheRoots.FirstOrDefault() is string cach ? DestinationFor(cach, "CacheClip") : Path.Combine(final, "CacheClip");
            if (isChosen) workingFolders[member.Id] = (finalCache, finalProxy, Path.Combine(finalCache, "OptimizedMedia"));
            foreach (var p in proxyRoots.Where(p => isChosen || Inside(root, p)))
            {
                omit.Add(p);
                categoryTargets[p] = DestinationFor(p, "ProxyMedia");
                AddOptional(p, MediaKind.Proxy, member);
            }
            foreach (var c in cacheRoots.Where(c => isChosen || Inside(root, c)))
            {
                omit.Add(c);
                categoryTargets[c] = DestinationFor(c, "CacheClip");
                AddOptional(c, MediaKind.RenderCache, member);
                var child = ProjectChild(c, member);
                var nested = Named(c, OptimizedNames)
                    .Concat(Paths.Equals(child, c) ? [] : Named(child, OptimizedNames));
                foreach (var o in nested.Distinct(Paths))
                {
                    optimizedRoots.Add(o);
                    categoryTargets[o] = Inside(root, o) ? DestinationFor(o, "OptimizedMedia")
                        : Path.Combine(categoryTargets[c], Path.GetRelativePath(c, o));
                    omit.Add(o);
                    AddOptional(o, MediaKind.Optimized, member);
                }
            }
            if (isChosen && ExistingFolder(member.OfflineOptimizedPath) is string configuredOptimized &&
                (!Inside(root, configuredOptimized) || NamedDirectChild(root, configuredOptimized, OptimizedNames) ||
                 optimizedRoots.Contains(configuredOptimized, Paths)))
            {
                workingFolders[member.Id] = (finalCache, finalProxy,
                    categoryTargets.TryGetValue(configuredOptimized, out var existingTarget) ? existingTarget : DestinationFor(configuredOptimized, "OptimizedMedia"));
                if (!optional.Any(x => Paths.Equals(x.CategoryRoot, configuredOptimized)))
                {
                    optimizedRoots.Add(configuredOptimized);
                    omit.Add(configuredOptimized);
                    categoryTargets[configuredOptimized] = DestinationFor(configuredOptimized, "OptimizedMedia");
                    AddOptional(configuredOptimized, MediaKind.Optimized, member);
                }
            }
        }
        foreach (var o in optimizedRoots.Distinct(Paths).Where(o => !optional.Any(x => Paths.Equals(x.CategoryRoot, o))))
        {
            if (!Inside(root, o)) continue;
            omit.Add(o);
            categoryTargets[o] = DestinationFor(o, "OptimizedMedia");
            AddOptional(o, MediaKind.Optimized, project);
        }
        if (optional.GroupBy(x => x.CategoryRoot, Paths).Any(g => g.Select(x => x.Kind).Distinct().Count() > 1))
            throw new IOException("Working folders overlap incompatible media categories.");
        var (finalCacheFolder, finalProxyFolder, _) = workingFolders[project.Id];
        if (omit.Any(p => Inside(p, root) || Inside(p, archive) || Inside(archive, p) ||
            Paths.Equals(Path.TrimEndingDirectorySeparator(p), Path.TrimEndingDirectorySeparator(Path.GetPathRoot(p)!)) ||
            members.Any(member => Path.IsPathFullyQualified(member.ProjectFileFolder) &&
                OverlappingWorkingFolder(p, member.ProjectFileFolder))))
            throw new IOException("A configured working folder overlaps a drive, project, Resolve library or archive root.");
        // Cache may contain Optimized Media, but other overlapping categories are ambiguous.
        foreach (var a in optional)
            foreach (var b in optional)
                if (a.Kind != b.Kind)
                {
                    var first = PhysicalPathSafety.ResolveReference(a.CategoryRoot, out _);
                    var second = PhysicalPathSafety.ResolveReference(b.CategoryRoot, out _);
                    if (PhysicalPathSafety.PhysicalInside(first, second) &&
                        !(a.Kind == MediaKind.RenderCache && b.Kind == MediaKind.Optimized &&
                          !PhysicalPathSafety.PhysicalInside(second, first)))
                        throw new IOException("Configured working folders physically overlap incompatible media categories.");
                }

        bool ResolveManaged(string relative)
        {
            var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            return ProxyNames.Concat(CacheNames).Concat(OptimizedNames)
                .Concat(["Capture", "Gallery", "Media"]).Contains(first, StringComparer.OrdinalIgnoreCase);
        }
        void Add(string source, string relative, bool strict = false)
        {
            token.ThrowIfCancellationRequested();
            source = Path.GetFullPath(source);
            Check(source);
            PhysicalPathSafety.RequireClassification(root, source);
            var identity = PhysicalPathSafety.Identity(source);
            if (options.Move && Inside(root, source)) PhysicalPathSafety.RequireSingleLink(source, identity);
            if (sources.TryGetValue(source, out var prior))
            {
                if (prior.Identity != identity) throw new IOException("Ambiguous physical source name: " + source);
                return;
            }
            if (identity is { Links: 1 } && physicalSources.TryGetValue(identity, out var existing))
            {
                sources.Add(source, existing);
                return; // same physical object reached through a different DOS path, not two hardlinks
            }
            var intended = relative;
            relative = names.File(relative, strict || Inside(root, source) || ResolveManaged(relative));
            if (!string.Equals(relative, intended, StringComparison.Ordinal))
                relocated.Add(Path.Combine(final, relative));
            if (!Inside(final, Path.GetFullPath(Path.Combine(final, relative))))
                throw new IOException("Unsafe archive file path.");
            var file = new FileInfo(source);
            if (!file.Exists || (file.Attributes & FileAttributes.Directory) != 0)
                throw new IOException("A required file is missing: " + source);
            if (!destinations.Add(relative) || directories.Contains(relative) ||
                StringComparer.OrdinalIgnoreCase.Equals(relative, ".archive-incomplete") ||
                StringComparer.OrdinalIgnoreCase.Equals(relative, ".archive-checksums.json"))
                throw new IOException("Archive destination name conflict: " + relative);
            var entry = new ArchiveFile(source, relative, file.Length, file.LastWriteTimeUtc, identity);
            sources.Add(source, entry);
            if (identity is { Links: 1 }) physicalSources.Add(identity, entry);
        }

        string External(string source, string category) => Path.Combine(externalFolder, category,
            ShortHash(Path.GetDirectoryName(source) ?? source), Path.GetFileName(source));
        string LinkFolderDestination(string actual)
        {
            if (Inside(root, actual)) return Path.GetRelativePath(root, actual);
            var id = PhysicalPathSafety.Identity(actual);
            if (id != null && folderDestinations.TryGetValue(id, out var saved)) return saved;
            string relative = External(actual, "Linked Folders");
            if (id != null) folderDestinations[id] = relative;
            return relative;
        }
        void Walk(string folder, string relative, Func<string, bool> skip, bool externalLink = false, bool strict = false)
        {
            token.ThrowIfCancellationRequested();
            Check(folder);
            PhysicalPathSafety.RequireClassification(root, folder);
            var physicalRoot = PhysicalPathSafety.Identity(folder);
            if (ProjectVolume.Read(folder).HasNestedMount(folder)) throw new IOException("Nested mounted volume.");
            var pending = new Stack<(string Path, string Relative)>();
            pending.Push((folder, relative));
            while (pending.TryPop(out var dir))
            {
                token.ThrowIfCancellationRequested();
                if (skip(dir.Path)) continue;
                if (dir.Relative != ".")
                {
                    directories.Add(names.Directory(dir.Relative, strict || ResolveManaged(dir.Relative)));
                }
                var children = new DirectoryInfo(dir.Path).EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
                names.ReserveOriginalNames(dir.Relative, children.Select(c => c.Name), strict || ResolveManaged(dir.Relative));
                foreach (var child in children)
                {
                    token.ThrowIfCancellationRequested();
                    if (skip(child.FullName)) continue;
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        if (externalLink) throw new IOException("Nested external link requires explicit review: " + child.FullName);
                        var physical = PhysicalPathSafety.ResolveReference(child.FullName, out var followed);
                        if (!followed) throw new IOException("Link target could not be verified: " + child.FullName);
                        if (PhysicalPathSafety.PhysicalInside(archive, physical) ||
                            (Directory.Exists(physical) && PhysicalPathSafety.PhysicalInside(physical, archive)))
                            throw new IOException("Linked target overlaps archive storage: " + child.FullName);
                        if (Directory.Exists(physical) && PhysicalPathSafety.PhysicalInside(physical, root))
                            throw new IOException("Cyclic/ancestor linked folder: " + child.FullName);
                        RecordLink(child.FullName, physical);
                        if (Directory.Exists(physical))
                        {
                            var linkedRelative = LinkFolderDestination(physical);
                            linkDestinations[child.FullName] = names.Directory(linkedRelative);
                            if (!Inside(root, physical) && walkedLinks.Add(physical) &&
                                (PhysicalPathSafety.Identity(physical) is not PhysicalIdentity id || walkedLinkIds.Add(id)))
                                Walk(physical, linkedRelative, _ => false, true);
                        }
                        else
                        {
                            Add(physical, Inside(root, physical) ? Path.GetRelativePath(root, physical) : External(physical, "Linked Files"));
                            linkDestinations[child.FullName] = sources[physical].Relative;
                        }
                        continue;
                    }
                    PhysicalPathSafety.RequireSameVolume(physicalRoot, PhysicalPathSafety.Identity(child.FullName), child.FullName);
                    var target = dir.Relative == "." ? child.Name : Path.Combine(dir.Relative, child.Name);
                    if (child is DirectoryInfo) pending.Push((child.FullName, target));
                    else
                    {
                        Add(child.FullName, target, strict);
                        var shortcutTarget = PhysicalPathSafety.ReadFolderShortcut(child.FullName);
                        if (shortcutTarget != null)
                        {
                            if (externalLink || PhysicalPathSafety.PhysicalInside(shortcutTarget, root) ||
                                PhysicalPathSafety.PhysicalInside(archive, shortcutTarget) ||
                                PhysicalPathSafety.PhysicalInside(shortcutTarget, archive))
                                throw new IOException("Nested, cyclic or overlapping folder shortcut: " + child.FullName);
                            RecordLink(child.FullName, shortcutTarget);
                            var linkedRelative = LinkFolderDestination(shortcutTarget);
                            linkDestinations[child.FullName] = names.Directory(linkedRelative);
                            if (!Inside(root, shortcutTarget) && walkedLinks.Add(shortcutTarget) &&
                                (PhysicalPathSafety.Identity(shortcutTarget) is not PhysicalIdentity id || walkedLinkIds.Add(id)))
                                Walk(shortcutTarget, linkedRelative, _ => false, true);
                        }
                    }
                }
            }
        }
        Walk(root, ".", p => omit.Any(o => Inside(o, p)), strict: true);
        foreach (var item in optional.Distinct())
        {
            if (!(item.Kind switch { MediaKind.Proxy => options.Proxy, MediaKind.RenderCache => options.Cache, _ => options.Optimized })) continue;
            var target = Inside(root, item.Source) ? Path.GetRelativePath(root, item.Source) :
                Path.GetRelativePath(final, Path.GetFullPath(Path.Combine(categoryTargets[item.CategoryRoot], Path.GetRelativePath(item.CategoryRoot, item.Source))));
            var actual = PhysicalPathSafety.ResolveReference(item.Source, out var followed);
            if (followed)
            {
                if (PhysicalPathSafety.PhysicalInside(actual, root) || PhysicalPathSafety.PhysicalInside(actual, archive) ||
                    PhysicalPathSafety.PhysicalInside(archive, actual))
                    throw new IOException("Linked optional folder overlaps protected source/archive: " + item.Source);
                RecordLink(item.Source, actual);
                linkDestinations[item.Source] = names.Directory(Path.TrimEndingDirectorySeparator(target), true);
            }
            Walk(actual, Path.TrimEndingDirectorySeparator(target), p => item.Kind == MediaKind.RenderCache &&
                optimizedRoots.Any(o => Inside(PhysicalPathSafety.ResolveReference(o, out _), p)), followed, true);
        }
        void AddReferenced(IEnumerable<string> paths, Dictionary<string, string> map, string category)
        {
            foreach (var source in paths.Select(Path.GetFullPath).Distinct(Paths).OrderBy(x => x, StringComparer.Ordinal))
            {
                var physical = PhysicalPathSafety.ResolveReference(source, out var followed);
                if (followed) RecordLink(source, physical);
                if (!sources.ContainsKey(physical)) Add(physical, Inside(root, physical) ? Path.GetRelativePath(root, physical) : External(physical, category), category == "Proxy");
                if (followed) linkDestinations[source] = sources[physical].Relative;
                map.Add(source, Path.Combine(final, sources[physical].Relative));
            }
        }
        AddReferenced(mediaPaths, media, "Sources");
        AddReferenced(fusionPaths ?? [], fusion, "Fusion");
        foreach (var category in (supplementalPaths ?? []).Distinct(Paths).GroupBy(p => Path.GetExtension(p).ToLowerInvariant() switch
        { ".cube" or ".lut" or ".ilut" or ".olut" or ".3dl" or ".clf" or ".csp" => "LUT",
          ".ttf" or ".otf" or ".ttc" => "Fonts", _ => "Dependencies" }))
            AddReferenced(category, supplemental, category.Key);
        if (options.Proxy) AddReferenced(proxyPaths, proxies, "Proxy");
        // Parent directories implicitly created for files must not collide with another file.
        foreach (var file in sources.Values)
            for (var parent = Path.GetDirectoryName(file.Relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (destinations.Contains(parent)) throw new IOException("Archive file/directory conflict.");
        // The destination mapping used by Resolve is exactly the same mapping used by the copy.
        string FolderPath(string path) => Path.Combine(final, names.Directory(Path.GetRelativePath(final, path), true));
        foreach (var id in workingFolders.Keys.ToArray())
        {
            var f = workingFolders[id];
            workingFolders[id] = (FolderPath(f.Cache), FolderPath(f.Proxy), FolderPath(f.Optimized));
        }
        (finalCacheFolder, finalProxyFolder, _) = workingFolders[project.Id];
        foreach (var path in directories.ToArray())
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                directories.Add(parent);
        // Same-name external assets are individually relinked even when their source
        // directory hashes already distinguish them. Never rely on a filename-only search.
        var duplicateNames = media.GroupBy(p => Path.GetFileName(p.Key).Normalize(NormalizationForm.FormC), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(x => x.Value).Distinct(Paths).Count() > 1)
            .SelectMany(g => g).Where(p => Inside(Path.Combine(final, externalFolder), p.Value))
            .Select(p => p.Key).ToHashSet(Paths);
        var manualMedia = media.Where(p => duplicateNames.Contains(p.Key) || relocated.Contains(p.Value))
            .ToDictionary(p => p.Key, p => p.Value, Paths);
        if (sources.Values.Any(f => string.Equals(f.Relative, ArchiveResultFile.Name, StringComparison.OrdinalIgnoreCase)) ||
            directories.Any(d => string.Equals(d, ArchiveResultFile.Name, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("Source contains the reserved archive result name. Original data was retained.");
        long bytes = sources.Values.Distinct().Aggregate(0L, (sum, entry) => checked(sum + entry.Length));
        return new(root, final, sources.Values.Distinct().OrderBy(x => x.Relative, StringComparer.Ordinal).ToArray(),
            directories.OrderBy(x => x.Length).ToArray(), media, proxies, bytes, finalCacheFolder, finalProxyFolder)
        {
            LinkedSources = links,
            LinkedArchivePaths = linkDestinations,
            LinkedTargetIdentities = linkIds,
            SourceIdentity = sourceIdentity,
            ArchiveParentIdentity = archiveIdentity,
            WorkingFolders = workingFolders,
            Fusion = fusion,
            Supplemental = supplemental,
            ManualMedia = manualMedia,
            InternalExclusions = optional.Where(o => Inside(root, o.CategoryRoot))
                .GroupBy(o => o.CategoryRoot, Paths).ToDictionary(g => g.Key, g => g.First().Kind switch
                { MediaKind.Proxy => !options.Proxy, MediaKind.RenderCache => !options.Cache, _ => !options.Optimized }, Paths)
        };
    }

    internal static string Hash(string path, CancellationToken token)
    {
        Check(path);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int count;
        while ((count = stream.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    internal static Dictionary<string, string> Copy(ArchivePlan plan, string staging, Action<string>? progress, CancellationToken token, ArchiveProgressJournal? journal = null, bool resume = false)
    {
        token.ThrowIfCancellationRequested();
        plan.VerifyLinks();
        var hashes = new Dictionary<string, string>(Paths);
        var stagingIdentity = PhysicalPathSafety.Identity(staging);
        foreach (var path in plan.Directories)
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.Combine(staging, path));
        }
        long done = 0;
        int lastPercent = -1;
        string? lastPhase = null;
        void Report(string phase)
        {
            var percent = (int)(plan.Bytes == 0 ? 100 : done * 100d / plan.Bytes);
            if (percent != lastPercent || lastPhase != phase)
            { lastPercent = percent; lastPhase = phase; progress?.Invoke($"{phase} - {percent}%"); }
        }
        foreach (var file in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            Check(file.Source);
            PhysicalPathSafety.Require(file.Source, file.Identity);
            PhysicalPathSafety.Require(plan.Source, plan.SourceIdentity);
            PhysicalPathSafety.Require(Path.GetDirectoryName(plan.Destination)!, plan.ArchiveParentIdentity);
            PhysicalPathSafety.Require(staging, stagingIdentity);
            var target = Path.Combine(staging, file.Relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                bool existing = resume && File.Exists(target);
                PhysicalIdentity? targetIdentity = null;
                if (existing)
                {
                    Check(target);
                    targetIdentity = PhysicalPathSafety.Identity(target);
                    PhysicalPathSafety.RequireSingleLink(target, targetIdentity);
                }
                using (var input = File.Open(file.Source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = File.Open(target, existing ? FileMode.Open : FileMode.CreateNew,
                                             existing ? FileAccess.ReadWrite : FileAccess.Write, FileShare.None))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    if (file.Identity != null && PhysicalPathSafety.FromHandle(input.SafeFileHandle, file.Source) != file.Identity)
                        throw new IOException("Physical source changed while opening: " + file.Source);
                    if (existing && (targetIdentity == null || PhysicalPathSafety.FromHandle(output.SafeFileHandle, target) != targetIdentity))
                        throw new IOException("Interrupted archive file identity could not be verified: " + target);
                    var info = new FileInfo(file.Source);
                    if (info.Length != file.Length || info.LastWriteTimeUtc != file.Written) throw new IOException("Source changed during archive.");
                    var buffer = new byte[1024 * 1024];
                    // Do not truncate or overwrite a partial copy. Before appending anything,
                    // compare every byte already present against the locked, unchanged source.
                    if (existing)
                    {
                        long prefix = output.Length;
                        if (prefix > file.Length) throw new IOException("Interrupted file is larger than its source; retained: " + target);
                        var existingBuffer = new byte[buffer.Length];
                        long remainingPrefix = prefix;
                        Report("Verifying existing files");
                        while (remainingPrefix > 0)
                        {
                            int count = (int)Math.Min(buffer.Length, remainingPrefix);
                            input.ReadExactly(buffer.AsSpan(0, count));
                            output.ReadExactly(existingBuffer.AsSpan(0, count));
                            if (!buffer.AsSpan(0, count).SequenceEqual(existingBuffer.AsSpan(0, count)))
                                throw new IOException("Interrupted file is incomplete or changed; retained without overwriting: " + target);
                            hash.AppendData(buffer, 0, count);
                            remainingPrefix -= count;
                            done += count;
                            Report("Verifying existing files");
                        }
                    }
                    int read;
                    while ((read = input.Read(buffer)) != 0)
                    {
                        output.Write(buffer, 0, read);
                        hash.AppendData(buffer, 0, read);
                        done += read;
                        Report("Copying");
                    }
                    output.Flush(true);
                    PhysicalPathSafety.Require(file.Source, file.Identity);
                    if (input.Length != file.Length || output.Length != file.Length ||
                        File.GetLastWriteTimeUtc(file.Source) != file.Written) throw new IOException("Source changed during archive.");
                    hashes.Add(file.Source, Convert.ToHexString(hash.GetHashAndReset()));
                }
                if (existing) PhysicalPathSafety.Require(target, targetIdentity);
                File.SetLastWriteTimeUtc(target, file.Written);
            }
            catch (Exception ex) when (ArchiveSpace.IsFull(ex))
            { throw new ArchiveSpaceException(ArchiveSpace.Explain(ex, target, Math.Max(0, plan.Bytes - done)), ex); }
            journal?.Copied(file, hashes[file.Source]);
            // A cancellation request is observed before the next file, after flushing this complete receipt.
            // If this was the last file, the caller records completion before stopping.
        }
        plan.VerifyLinks();
        return hashes;
    }

    internal static void Verify(ArchivePlan plan, string root, Dictionary<string, string> hashes, bool verifySource, CancellationToken token, Action? verified = null, Action<ArchiveChecksumReceipt>? receipt = null)
    {
        plan.VerifyLinks();
        var issues = new List<string>();
        foreach (var directory in plan.Directories)
            if (!Directory.Exists(Path.Combine(root, directory))) issues.Add("Missing directory: " + directory);
        foreach (var file in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            void VerifyFile(string path, string label)
            {
                string? actualHash = null, error = null;
                long? actualLength = null;
                try
                {
                    if (!File.Exists(path)) { error = "Missing file: " + label; issues.Add(error); return; }
                    actualLength = new FileInfo(path).Length;
                    actualHash = Hash(path, CancellationToken.None);
                    if (actualLength != file.Length || actualHash != hashes[file.Source])
                    {
                        error = $"File mismatch: {label}\\nExpected: {file.Length} bytes, SHA-256 {hashes[file.Source]}\\nActual: {actualLength} bytes, SHA-256 {actualHash}";
                        issues.Add(error);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { error = $"Cannot verify {label}: {ex.Message}"; issues.Add(error); }
                finally
                {
                    receipt?.Invoke(new(path, file.Length, actualLength, hashes[file.Source], actualHash, error == null && actualHash != null, error));
                }
            }
            int before = issues.Count;
            VerifyFile(Path.Combine(root, file.Relative), file.Relative);
            if (verifySource) VerifyFile(file.Source, "Source: " + file.Source);
            if (issues.Count == before) verified?.Invoke();
        }
        if (issues.Count != 0) throw new IOException("Archive checksum verification failed:\n" + string.Join("\n\n", issues));
    }
}
