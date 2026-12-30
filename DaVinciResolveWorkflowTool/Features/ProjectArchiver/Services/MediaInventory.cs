using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal enum MediaKind { Mandatory, Proxy, RenderCache, Optimized }
internal sealed record RuntimeMedia(string ProjectId, string Name, string? CacheRoot, string[] ProxyPaths, bool ProxyComplete);
internal sealed class MediaInventory
{
    private sealed record Entry(long Bytes, MediaKind Kind, bool InRoot);
    private readonly Dictionary<string, Entry> files = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly bool[] known = new bool[4];
    internal bool Complete { get; private set; }
    internal long? OptimizedUpperBound { get; private set; }
    private long optimizedUpperExternal;
    internal bool HasBase => known[0];
    internal static string FormatSize(long bytes) => bytes is > 0 and < 10737418 ? "< 0.01 GB" : $"{bytes / 1073741824d:0.##} GB";
    internal static string FormatUpper(long bytes) => $"{Math.Ceiling(bytes * 100m / 1073741824m) / 100m:0.##} GB";
    internal long? Size(MediaKind kind) => known[(int)kind] ? files.Values.Where(x => x.Kind == kind).Sum(x => x.Bytes) : null;
    internal (long Bytes, bool Complete, bool Bounded) Estimate(bool proxy, bool cache, bool optimized)
    {
        bool[] include = [true, proxy, cache, optimized];
        long bytes = 0;
        foreach (var file in files.Values)
            if (include[(int)file.Kind]) bytes = checked(bytes + file.Bytes);
        bool bounded = optimized && !known[3] && OptimizedUpperBound.HasValue;
        if (bounded) bytes = checked(bytes + optimizedUpperExternal);
        bool certain = known[0] && Complete && Enumerable.Range(1, 3).All(i => !include[i] || known[i] || (i == 3 && bounded));
        return (bytes, certain && !bounded, certain && bounded);
    }
    private static bool Inside(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
    private static void Check(string path)
    {
        ProjectSnapshot.CheckPath(path);
        for (var dir = Directory.GetParent(path); dir != null; dir = dir.Parent) ProjectSnapshot.CheckPath(dir.FullName);
    }
    private void Add(string path, string root, MediaKind kind, bool reclassify = false)
    {
        path = Path.GetFullPath(path);
        Check(path);
        var entry = new Entry(new FileInfo(path).Length, kind, Inside(root, path));
        if (!files.TryGetValue(path, out var previous) || reclassify || kind == MediaKind.Mandatory || previous.Kind != MediaKind.Mandatory)
            files[path] = entry;
    }
    private static IEnumerable<string> Walk(string root, CancellationToken token)
    {
        Check(root);
        if (ProjectVolume.Read(root).HasNestedMount(root)) throw new IOException("Nested mount");
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var dir))
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                ProjectSnapshot.CheckPath(entry.FullName);
                if (entry is DirectoryInfo) pending.Push(entry.FullName);
                else yield return entry.FullName;
            }
    }
    private static bool FileError(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException;

    internal static MediaInventory Read(Project project, Project[] catalog, RuntimeMedia? runtime, CancellationToken token)
    {
        var result = new MediaInventory { Complete = project.MediaPoolComplete };
        if (project.Roots.Length != 1) { result.Complete = false; return result; }
        string root = Path.GetFullPath(project.Roots[0]);
        var required = new HashSet<string>(project.MediaPoolPaths, result.files.Comparer);
        try
        {
            foreach (var path in Walk(root, token)) result.Add(path, root, MediaKind.Mandatory);
            result.known[0] = true;
        }
        catch (Exception e) when (FileError(e)) { result.Complete = false; }
        foreach (var path in required)
        {
            token.ThrowIfCancellationRequested();
            try { result.Add(path, root, MediaKind.Mandatory); }
            catch (Exception e) when (FileError(e)) { result.Complete = false; }
        }
        if (runtime != null && (!SameId(runtime.ProjectId, project.Id) || runtime.Name != project.Name)) runtime = null;
        {
            result.known[1] = runtime?.ProxyComplete ?? project.OfflineProxyComplete;
            foreach (var path in (runtime?.ProxyPaths ?? project.OfflineProxyPaths).Distinct(result.files.Comparer))
            {
                token.ThrowIfCancellationRequested();
                if (required.Contains(path)) continue;
                try
                {
                    // Explicit proxy evidence reclassifies the folder copy, never a required source.
                    result.Add(path, root, MediaKind.Proxy, reclassify: true);
                }
                catch (Exception e) when (FileError(e)) { result.known[1] = false; }
            }
        }
        var effectiveCache = runtime?.CacheRoot ?? project.OfflineCachePath;
        var candidates = effectiveCache is string configured && Path.IsPathFullyQualified(configured)
            ? new[] { configured } : new[] { Path.Combine(root, "CacheClip"), Path.Combine(root, "CacheClips") };
        var matches = new List<(string Root, string Project)>();
        bool exclusive = effectiveCache is string activeCache && Path.IsPathFullyQualified(activeCache)
            && !project.Shared && catalog.Count(p => p.Name == project.Name) <= 1;
        try
        {
            foreach (var cache in candidates.Distinct(result.files.Comparer))
            {
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(cache)) continue;
                Check(cache);
                if (catalog.Any(p => !ReferenceEquals(p, project) && p.Roots.Any(r => Inside(r, cache) || Inside(cache, r)))) exclusive = false;
                foreach (var child in Directory.EnumerateDirectories(cache))
                {
                    Check(child);
                    if (!Guid.TryParse(Path.GetFileName(child), out _)) continue;
                    var marker = Path.Combine(child, "Info.txt"); Check(marker);
                    if (new FileInfo(marker).Length > 4096) { exclusive = false; continue; }
                    var lines = File.ReadAllLines(marker, new System.Text.UTF8Encoding(false, true));
                    if (lines.Length == 3 && lines[0].StartsWith("Database Name: ", StringComparison.Ordinal) && lines[1].StartsWith("User Name: ", StringComparison.Ordinal) && lines[2] == "Project Name: " + project.Name)
                        matches.Add((cache, child));
                    else exclusive = false;
                }
            }
            if (!exclusive && effectiveCache is string sharedCache && Path.IsPathFullyQualified(sharedCache) && Directory.Exists(sharedCache))
            {
                Check(sharedCache);
                var optimizedRoot = Path.Combine(sharedCache, "OptimizedMedia");
                long upper = 0, additional = 0;
                if (Directory.Exists(optimizedRoot))
                {
                    foreach (var file in Walk(optimizedRoot, token))
                    {
                        Check(file);
                        var length = new FileInfo(file).Length;
                        upper = checked(upper + length);
                        if (!result.files.ContainsKey(Path.GetFullPath(file))) additional = checked(additional + length);
                    }
                }
                result.OptimizedUpperBound = upper;
                result.optimizedUpperExternal = additional;
                if (upper == 0) result.known[3] = true;
            }
            if (matches.Count == 1 && exclusive)
            {
                var match = matches[0];
                bool renderKnown = result.Classify(match.Project, root, MediaKind.RenderCache, required, token, path =>
                {
                    var parts = Path.GetRelativePath(match.Project, path).Split(Path.DirectorySeparatorChar);
                    return parts.Length == 5 && parts[3] == "Output" && parts.Take(3).All(p => Guid.TryParse(p, out _)) && path.EndsWith(".dvcc", StringComparison.OrdinalIgnoreCase);
                });
                // Completeness only follows a catalog-exclusive, marker-identified cache root.
                result.known[2] = exclusive && renderKnown;
                if (exclusive)
                {
                    var optimized = Path.Combine(match.Root, "OptimizedMedia");
                    bool optimizedKnown = true;
                    if (Directory.Exists(optimized)) optimizedKnown = result.Classify(optimized, root, MediaKind.Optimized, required, token, path =>
                    {
                        var parts = Path.GetRelativePath(optimized, path).Split(Path.DirectorySeparatorChar);
                        return parts.Length == 3 && parts.Take(2).All(p => p.Length == 32 && p.All(Uri.IsHexDigit)) && path.EndsWith(".dvcc", StringComparison.OrdinalIgnoreCase);
                    });
                    result.known[3] = optimizedKnown;
                }
            }
        }
        catch (Exception e) when (FileError(e)) { result.known[2] = result.known[3] = false; }
        return result;
    }
    private bool Classify(string directory, string root, MediaKind kind, HashSet<string> required, CancellationToken token, Func<string, bool> predicate)
    {
        bool complete = true;
        foreach (var path in Walk(directory, token))
        {
            if (!predicate(path))
            {
                if (path.EndsWith(".dvcc", StringComparison.OrdinalIgnoreCase)) complete = false;
                continue;
            }
            if (required.Contains(path)) continue;
            Add(path, root, kind, reclassify: true);
        }
        return complete;
    }
    internal static bool SameId(string a, string b) => string.Equals(a.Replace("-", "").Trim('{', '}'), b.Replace("-", "").Trim('{', '}'), StringComparison.OrdinalIgnoreCase);
}
