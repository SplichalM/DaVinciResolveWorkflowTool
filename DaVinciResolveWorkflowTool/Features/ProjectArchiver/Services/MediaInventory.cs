using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Project = DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal enum MediaKind { Mandatory, Proxy, RenderCache, Optimized }
internal sealed class MediaInventory
{
    private sealed record Entry(long Bytes, MediaKind Kind);
    private readonly Dictionary<string, Entry> files = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly bool[] known = new bool[4];
    internal bool Complete { get; private set; }
    internal bool HasBase => known[0];
    internal static string FormatSize(long bytes) => bytes is > 0 and < 10737418 ? "< 0.01 GB" : $"{bytes / 1073741824d:0.##} GB";
    internal static string FormatUpper(long bytes) => $"{Math.Ceiling(bytes * 100m / 1073741824m) / 100m:0.##} GB";
    internal long? Size(MediaKind kind) => known[(int)kind] ? files.Values.Where(x => x.Kind == kind).Sum(x => x.Bytes) : null;
    internal (long Bytes, bool Complete, bool Bounded) Estimate(bool proxy, bool cache, bool optimized)
    {
        bool[] include = [true, proxy, cache, optimized];
        return (files.Values.Where(x => include[(int)x.Kind]).Sum(x => x.Bytes),
            known[0] && Complete && Enumerable.Range(1, 3).All(i => !include[i] || known[i]), false);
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
    private static bool Error(Exception e) => e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException;
    private static string Normalize(string name) => name.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();
    private static List<string> Named(string root, params string[] names)
    {
        Check(root);
        var wanted = names.Select(Normalize).ToHashSet();
        return Directory.EnumerateDirectories(root).Where(p => wanted.Contains(Normalize(Path.GetFileName(p)))).ToList();
    }
    private static bool ExistsDirectory(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Directory) != 0; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    private static bool SameId(string a, string b) => string.Equals(a.Replace("-", "").Trim('{', '}'), b.Replace("-", "").Trim('{', '}'), StringComparison.OrdinalIgnoreCase);
    private static string? ProjectChild(string root, Project project)
    {
        var child = Directory.EnumerateDirectories(root).FirstOrDefault(p => SameId(Path.GetFileName(p), project.Id));
        if (child != null) Check(child);
        return child;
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
    internal static MediaInventory Read(Project project, Project[] catalog, CancellationToken token)
    {
        var result = new MediaInventory { Complete = project.MediaPoolComplete };
        if (project.Roots.Length != 1) { result.Complete = false; return result; }
        string root = Path.GetFullPath(project.Roots[0]);
        var required = new HashSet<string>(project.MediaPoolPaths.Select(Path.GetFullPath), result.files.Comparer);
        var roots = new List<(string Path, MediaKind Kind)>();
        var optimizedDirectories = new List<string>();
        for (int i = 1; i <= 3; i++) result.known[i] = true;
        try
        {
            var proxy = project.OfflineProxyPath is string pp && Path.IsPathFullyQualified(pp) ? new List<string> { pp } : Named(root, "ProxyMedia", "Proxy Media");
            var caches = project.OfflineCachePath is string cp && Path.IsPathFullyQualified(cp) ? new List<string> { cp } : Named(root, "CacheClip", "CacheClips", "Cache Clip");
            var optim = Named(root, "OptimizedMedia", "Optimized Media");
            foreach (var p in proxy)
            {
                token.ThrowIfCancellationRequested();
                if (!ExistsDirectory(p)) continue;
                Check(p);
                var owned = ProjectChild(p, project);
                roots.Add((owned ?? p, MediaKind.Proxy));
            }
            foreach (var cache in caches)
            {
                token.ThrowIfCancellationRequested();
                if (!ExistsDirectory(cache)) continue;
                Check(cache);
                var owned = ProjectChild(cache, project);
                roots.Add((owned ?? cache, MediaKind.RenderCache));
                optim.AddRange(Named(cache, "OptimizedMedia", "Optimized Media"));
                if (owned != null) optim.AddRange(Named(owned, "OptimizedMedia", "Optimized Media"));
            }
            foreach (var p in optim.Distinct(result.files.Comparer))
            {
                Check(p);
                optimizedDirectories.Add(p);
                roots.Add((ProjectChild(p, project) ?? p, MediaKind.Optimized));
            }
        }
        catch (Exception e) when (Error(e)) { result.known[1] = result.known[2] = result.known[3] = false; }
        MediaKind Classify(string path)
        {
            var kind = roots.Where(x => Inside(x.Path, path)).OrderByDescending(x => x.Path.Length).Select(x => x.Kind).FirstOrDefault();
            return kind == MediaKind.RenderCache && optimizedDirectories.Any(p => Inside(p, path)) ? MediaKind.Mandatory : kind;
        }
        try
        {
            foreach (var path in Walk(root, token)) result.files[Path.GetFullPath(path)] = new(new FileInfo(path).Length, required.Contains(Path.GetFullPath(path)) ? MediaKind.Mandatory : Classify(path));
            result.known[0] = true;
        }
        catch (Exception e) when (Error(e)) { result.Complete = false; for (int i = 1; i <= 3; i++) result.known[i] = false; }
        foreach (var item in roots.Where(x => !Inside(root, x.Path) && !roots.Any(other => other.Path != x.Path && !Inside(root, other.Path) && Inside(other.Path, x.Path))))
        {
            try
            {
                foreach (var path in Walk(item.Path, token))
                {
                    var full = Path.GetFullPath(path);
                    var kind = required.Contains(full) ? MediaKind.Mandatory : Classify(full);
                    if (kind != MediaKind.Mandatory || required.Contains(full))
                        result.files[full] = new(new FileInfo(full).Length, kind);
                }
            }
            catch (Exception e) when (Error(e)) { result.known[(int)item.Kind] = false; }
        }
        foreach (var path in required)
        {
            token.ThrowIfCancellationRequested();
            try { Check(path); result.files[path] = new(new FileInfo(path).Length, MediaKind.Mandatory); }
            catch (Exception e) when (Error(e)) { result.Complete = false; }
        }
        return result;
    }
}
