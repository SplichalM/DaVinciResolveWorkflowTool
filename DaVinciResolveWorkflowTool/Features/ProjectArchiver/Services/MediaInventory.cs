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
    private sealed record Entry(long Bytes, MediaKind Kind, bool InRoot);
    private Project? project;
    private readonly Dictionary<string, Entry> files = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly bool[] known = new bool[4];
    internal bool Complete { get; private set; }
    internal bool HasBase => project?.MeasuredBytes != null;
    internal static string FormatSize(long bytes) => bytes is > 0 and < 10737418 ? "< 0.01 GB" : $"{bytes / 1073741824d:0.##} GB";
    internal static string FormatUpper(long bytes) => $"{Math.Ceiling(bytes * 100m / 1073741824m) / 100m:0.##} GB";
    internal long? Size(MediaKind kind) => known[(int)kind] ? files.Values.Where(x => x.Kind == kind).Sum(x => x.Bytes) : null;
    internal (long Bytes, bool Complete, bool Bounded) Estimate(bool proxy, bool cache, bool optimized)
    {
        bool[] include = [true, proxy, cache, optimized];
        long bytes = (project?.MeasuredBytes ?? 0) + (project?.ExternalBytes ?? 0);
        foreach (var file in files.Values)
            if (file.InRoot && !include[(int)file.Kind]) bytes -= file.Bytes;
            else if (!file.InRoot && include[(int)file.Kind]) bytes += file.Bytes;
        bool valid = bytes >= 0 && project?.MeasuredBytes != null && project.ExternalBytes != null && project.ExternalComplete;
        return (Math.Max(0, bytes), valid && Complete && Enumerable.Range(1, 3).All(i => !include[i] || known[i]), false);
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
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse point");
                if (entry is DirectoryInfo) pending.Push(entry.FullName);
                else yield return entry.FullName;
            }
    }
    internal static MediaInventory Read(Project project, Project[] catalog, CancellationToken token)
    {
        var result = new MediaInventory { Complete = project.MediaPoolComplete, project = project };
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
        foreach (var item in roots.Where(x => !roots.Any(other => other.Path != x.Path && Inside(other.Path, x.Path))))
        {
            try
            {
                foreach (var path in Walk(item.Path, token))
                {
                    var full = Path.GetFullPath(path);
                    var kind = Classify(full);
                    if (kind != MediaKind.Mandatory && !required.Contains(full))
                        result.files[full] = new(new FileInfo(full).Length, kind, Inside(root, full));
                }
            }
            catch (Exception e) when (Error(e))
            {
                foreach (var affected in roots.Where(x => Inside(item.Path, x.Path))) result.known[(int)affected.Kind] = false;
            }
        }
        return result;
    }
}
