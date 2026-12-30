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
internal sealed record ArchiveFile(string Source, string Relative, long Length, DateTime Written);
internal sealed record ArchivePlan(string Source, string Destination, ArchiveFile[] Files, string[] Directories,
    Dictionary<string, string> Media, Dictionary<string, string> Proxies, long Bytes, string CacheFolder, string ProxyFolder)
{
    internal Dictionary<string, string> Fusion { get; init; } = new(ArchiveFileTransfer.Paths);
    internal Dictionary<string, string> Supplemental { get; init; } = new(ArchiveFileTransfer.Paths);
    internal Dictionary<string, (string Cache, string Proxy, string Optimized)> WorkingFolders { get; init; } = new(StringComparer.Ordinal);
    // Only named, project-owned optional directories are eligible for intentionally excluded files.
    internal Dictionary<string, bool> InternalExclusions { get; init; } = new(ArchiveFileTransfer.Paths);
    internal bool CoversSource(Dictionary<string, ArchiveExecution.SourceEntry> state)
    {
        var copied = Files.Select(f => f.Source).ToHashSet(ArchiveFileTransfer.Paths);
        foreach (var entry in state.Where(x => !x.Value.Directory))
        {
            var path = Path.Combine(Source, entry.Key);
            if (copied.Contains(path)) continue;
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

    internal static string Name(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name != name.Trim() ||
            name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            name.StartsWith(".archive-", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Invalid archive name.");
        return name;
    }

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
        Check(root);
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.GetDirectories(root).Where(p => wanted.Contains(Path.GetFileName(p))).ToArray();
    }
    private static string? ExistingFolder(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        try { Check(path); }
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
        (Inside(root, path) || Inside(path, root));

    internal static ArchivePlan Build(Project project, string work, string archive, ArchiveOptions options,
        IEnumerable<string> mediaPaths, IEnumerable<string> proxyPaths, CancellationToken token, Project[]? sharedMembers = null, Project[]? selectedMembers = null, IEnumerable<string>? fusionPaths = null, IEnumerable<string>? supplementalPaths = null)
    {
        if (project.IsArchived || project.Roots.Length != 1) throw new IOException("Select a project with one verified working folder.");
        if (!Path.IsPathFullyQualified(work) || !Path.IsPathFullyQualified(archive)) throw new IOException("Set both project folders first.");
        work = Path.TrimEndingDirectorySeparator(Path.GetFullPath(work));
        archive = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project.Roots[0]));
        if (!Paths.Equals(Path.GetDirectoryName(root), work) || Inside(root, archive) || Inside(archive, root))
            throw new IOException("Source and archive folders must be separate project locations.");
        Check(root); Check(archive);
        if (!Directory.Exists(root) || !Directory.Exists(archive)) throw new IOException("Source or archive folder is missing.");
        if (ProjectVolume.Read(root).HasNestedMount(root) || ProjectVolume.Read(archive).HasNestedMount(archive))
            throw new IOException("Nested mounted volumes are not supported.");
        var final = Path.Combine(archive, Name(options.FolderName));
        if (Directory.Exists(final) || File.Exists(final)) throw new IOException("The destination already exists. Choose another name.");
        var sources = new Dictionary<string, ArchiveFile>(Paths);
        var destinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
        string DestinationFor(string folder, string category) => Inside(root, folder)
            ? Path.Combine(final, Path.GetRelativePath(root, folder))
            : grouped ? Path.Combine(final, category, ShortHash(OperatingSystem.IsWindows() ? folder.ToUpperInvariant() : folder)) : Path.Combine(final, category);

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
                if (a.Kind != b.Kind && Inside(a.CategoryRoot, b.CategoryRoot) &&
                    !(a.Kind == MediaKind.RenderCache && b.Kind == MediaKind.Optimized &&
                      !Paths.Equals(a.CategoryRoot, b.CategoryRoot)))
                    throw new IOException("Configured working folders overlap incompatible media categories.");

        void Add(string source, string relative)
        {
            token.ThrowIfCancellationRequested();
            source = Path.GetFullPath(source);
            Check(source);
            if (sources.ContainsKey(source)) return;
            if (Path.IsPathRooted(relative) || relative == "." || !Inside(final, Path.GetFullPath(Path.Combine(final, relative))))
                throw new IOException("Unsafe archive file path.");
            var file = new FileInfo(source);
            if (!file.Exists || (file.Attributes & FileAttributes.Directory) != 0)
                throw new IOException("A required file is missing: " + source);
            if (!destinations.Add(relative) || directories.Contains(relative) ||
                StringComparer.OrdinalIgnoreCase.Equals(relative, ".archive-incomplete") ||
                StringComparer.OrdinalIgnoreCase.Equals(relative, ".archive-checksums.json"))
                throw new IOException("Archive destination name conflict: " + relative);
            sources.Add(source, new(source, relative, file.Length, file.LastWriteTimeUtc));
        }

        string External(string source, string category) => Path.Combine("External Media", category,
            ShortHash(Path.GetDirectoryName(source) ?? source), Path.GetFileName(source));
        void Walk(string folder, string relative, Func<string, bool> skip)
        {
            token.ThrowIfCancellationRequested();
            Check(folder);
            if (ProjectVolume.Read(folder).HasNestedMount(folder)) throw new IOException("Nested mounted volume.");
            var pending = new Stack<(string Path, string Relative)>();
            pending.Push((folder, relative));
            while (pending.TryPop(out var dir))
            {
                token.ThrowIfCancellationRequested();
                if (skip(dir.Path)) continue;
                if (dir.Relative != ".")
                {
                    if (destinations.Contains(dir.Relative)) throw new IOException("Archive directory conflict.");
                    directories.Add(dir.Relative);
                }
                foreach (var child in new DirectoryInfo(dir.Path).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked entry: " + child.FullName);
                    if (skip(child.FullName)) continue;
                    var target = dir.Relative == "." ? child.Name : Path.Combine(dir.Relative, child.Name);
                    if (child is DirectoryInfo) pending.Push((child.FullName, target));
                    else Add(child.FullName, target);
                }
            }
        }
        Walk(root, ".", p => omit.Any(o => Inside(o, p)));
        foreach (var item in optional.Distinct())
        {
            if (!(item.Kind switch { MediaKind.Proxy => options.Proxy, MediaKind.RenderCache => options.Cache, _ => options.Optimized })) continue;
            var target = Inside(root, item.Source) ? Path.GetRelativePath(root, item.Source) :
                Path.GetRelativePath(final, Path.GetFullPath(Path.Combine(categoryTargets[item.CategoryRoot], Path.GetRelativePath(item.CategoryRoot, item.Source))));
            Walk(item.Source, Path.TrimEndingDirectorySeparator(target), p => item.Kind == MediaKind.RenderCache && optimizedRoots.Any(o => Inside(o, p)));
        }
        void AddReferenced(IEnumerable<string> paths, Dictionary<string, string> map, string category)
        {
            foreach (var source in paths.Select(Path.GetFullPath).Distinct(Paths))
            {
                if (!sources.ContainsKey(source)) Add(source, Inside(root, source) ? Path.GetRelativePath(root, source) : External(source, category));
                map.Add(source, Path.Combine(final, sources[source].Relative));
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
        long bytes = sources.Values.Aggregate(0L, (sum, entry) => checked(sum + entry.Length));
        var capacity = ProjectVolume.Read(archive).Capacity;
        if (!capacity.Ready || bytes > capacity.Free) throw new IOException("Insufficient or unknown destination free space.");
        return new(root, final, sources.Values.OrderBy(x => x.Relative, StringComparer.Ordinal).ToArray(),
            directories.OrderBy(x => x.Length).ToArray(), media, proxies, bytes, finalCacheFolder, finalProxyFolder)
        {
            WorkingFolders = workingFolders,
            Fusion = fusion,
            Supplemental = supplemental,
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
    internal static Dictionary<string, string> Copy(ArchivePlan plan, string staging, Action<string>? progress, CancellationToken token)
    {
        var hashes = new Dictionary<string, string>(Paths);
        foreach (var path in plan.Directories) Directory.CreateDirectory(Path.Combine(staging, path));
        long done = 0;
        int lastPercent = -1;
        foreach (var file in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            Check(file.Source);
            var target = Path.Combine(staging, file.Relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var input = File.Open(file.Source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var info = new FileInfo(file.Source);
                if (info.Length != file.Length || info.LastWriteTimeUtc != file.Written) throw new IOException("Source changed during archive.");
                var buffer = new byte[1024 * 1024];
                int count;
                while ((count = input.Read(buffer)) != 0)
                {
                    token.ThrowIfCancellationRequested(); hash.AppendData(buffer, 0, count); output.Write(buffer, 0, count);
                    done += count;
                    var percent = (int)(plan.Bytes == 0 ? 100 : done * 100d / plan.Bytes);
                    if (percent != lastPercent) { lastPercent = percent; progress?.Invoke($"Copying — {percent}%"); }
                }
                output.Flush(true);
                if (input.Length != file.Length || output.Length != file.Length ||
                    File.GetLastWriteTimeUtc(file.Source) != file.Written) throw new IOException("Source changed during archive.");
                hashes.Add(file.Source, Convert.ToHexString(hash.GetHashAndReset()));
            }
            File.SetLastWriteTimeUtc(target, file.Written);
            // Report at most once per percentage point, including large source files.
        }
        return hashes;
    }

    internal static void Verify(ArchivePlan plan, string root, Dictionary<string, string> hashes, bool verifySource, CancellationToken token)
    {
        var issues = new List<string>();
        foreach (var directory in plan.Directories)
            if (!Directory.Exists(Path.Combine(root, directory))) issues.Add("Missing directory: " + directory);
        foreach (var file in plan.Files)
        {
            token.ThrowIfCancellationRequested();
            void VerifyFile(string path, string label)
            {
                try
                {
                    if (!File.Exists(path)) { issues.Add("Missing file: " + label); return; }
                    var actualLength = new FileInfo(path).Length;
                    var actualHash = Hash(path, token);
                    if (actualLength != file.Length || actualHash != hashes[file.Source])
                        issues.Add($"File mismatch: {label}\nExpected: {file.Length} bytes, SHA-256 {hashes[file.Source]}\nActual: {actualLength} bytes, SHA-256 {actualHash}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { issues.Add($"Cannot verify {label}: {ex.Message}"); }
            }
            VerifyFile(Path.Combine(root, file.Relative), file.Relative);
            if (verifySource) VerifyFile(file.Source, "Source: " + file.Source);
        }
        if (issues.Count != 0) throw new IOException("Archive checksum verification failed:\n" + string.Join("\n\n", issues));
    }
}
