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
    private long? baseBytes, externalBytes;
    private bool externalComplete;
    private readonly long[] internalTotals = new long[4], externalTotals = new long[4];
    private readonly bool[] known = new bool[4];
    internal bool Complete { get; private set; }
    internal bool HasBase => baseBytes != null;
    internal static string FormatSize(long bytes) => bytes is > 0 and < 10737418 ? "< 0.01 GB" : $"{bytes / 1073741824d:0.##} GB";
    internal static string FormatUpper(long bytes) => $"{Math.Ceiling(bytes * 100m / 1073741824m) / 100m:0.##} GB";
    internal long? Size(MediaKind kind) => known[(int)kind] ? internalTotals[(int)kind] + externalTotals[(int)kind] : null;
    internal (long Bytes, bool Complete, bool Bounded) Estimate(bool proxy, bool cache, bool optimized)
    {
        bool[] include = [true, proxy, cache, optimized];
        long bytes = (baseBytes ?? 0) + (externalBytes ?? 0);
        for (int i = 1; i <= 3; i++) bytes += include[i] ? externalTotals[i] : -internalTotals[i];
        bool valid = bytes >= 0 && baseBytes != null && externalBytes != null && externalComplete;
        return (Math.Max(0, bytes), valid && Complete && Enumerable.Range(1, 3).All(i => !include[i] || known[i]), false);
    }
    internal MediaInventory WithBase(Project project)
    {
        var copy = (MediaInventory)MemberwiseClone();
        copy.baseBytes = project.MeasuredBytes; copy.externalBytes = project.ExternalBytes; copy.externalComplete = project.ExternalComplete;
        return copy;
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
    private static List<string> Named(string root, params string[] names)
    {
        Check(root);
        var wanted = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateDirectories(root).Where(p => wanted.Contains(Path.GetFileName(p))).ToList();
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
        var children = Directory.EnumerateDirectories(root).Where(p => SameId(Path.GetFileName(p), project.Id)).ToArray();
        if (children.Length != 1) return null;
        Check(children[0]);
        return children[0];
    }
    private static IEnumerable<string> Walk(string root, CancellationToken token)
    {
        if (token.IsCancellationRequested) yield break;
        Check(root);
        if (ProjectVolume.Read(root).HasNestedMount(root)) throw new IOException("Nested mount");
        var pending = new Stack<string>(); pending.Push(root);
        while (pending.TryPop(out var dir))
            foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
            {
                if (token.IsCancellationRequested) yield break;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse point");
                if (entry is DirectoryInfo) pending.Push(entry.FullName);
                else yield return entry.FullName;
            }
    }
    internal static MediaInventory Read(Project project, Project[] catalog, CancellationToken token)
    {
        var result = new MediaInventory { Complete = project.MediaPoolComplete }.WithBase(project);
        if (token.IsCancellationRequested) return result;
        var files = new Dictionary<string, Entry>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (project.Roots.Length != 1) { result.Complete = false; return result; }
        string root = Path.GetFullPath(project.Roots[0]);
        var required = new HashSet<string>(project.AllMediaPaths.Select(Path.GetFullPath), files.Comparer);
        var roots = new List<(string Path, MediaKind Kind)>();
        var optimizedDirectories = new List<string>();
        for (int i = 1; i <= 3; i++) result.known[i] = true;
        try
        {
            List<string> Roots(string? configured, string[] names) =>
                configured is string p && Path.IsPathFullyQualified(p) &&
                ArchiveFileTransfer.ValidInternalConfiguration(root, Path.GetFullPath(p), names)
                    ? [p] : Named(root, names);
            var proxy = Roots(project.OfflineProxyPath, ArchiveFileTransfer.ProxyNames);
            var caches = Roots(project.OfflineCachePath, ArchiveFileTransfer.CacheNames);
            var optim = Named(root, ArchiveFileTransfer.OptimizedNames);
            foreach (var p in proxy)
            {
                if (token.IsCancellationRequested) return result;
                if (!ExistsDirectory(p)) continue;
                Check(p);
                var owned = ProjectChild(p, project);
                roots.Add((Inside(root, p) ? p : owned ?? p, MediaKind.Proxy));
            }
            foreach (var cache in caches)
            {
                if (token.IsCancellationRequested) return result;
                if (!ExistsDirectory(cache)) continue;
                Check(cache);
                var owned = ProjectChild(cache, project);
                roots.Add((Inside(root, cache) ? cache : owned ?? cache, MediaKind.RenderCache));
                optim.AddRange(Named(cache, "OptimizedMedia", "Optimized Media"));
                if (owned != null) optim.AddRange(Named(owned, "OptimizedMedia", "Optimized Media"));
            }
            foreach (var p in optim.Distinct(files.Comparer))
            {
                Check(p);
                optimizedDirectories.Add(p);
                roots.Add((Inside(root, p) ? p : ProjectChild(p, project) ?? p, MediaKind.Optimized));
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
                        files[full] = new(new FileInfo(full).Length, kind, Inside(root, full));
                }
            }
            catch (Exception e) when (Error(e))
            {
                foreach (var affected in roots.Where(x => Inside(item.Path, x.Path))) result.known[(int)affected.Kind] = false;
            }
        }
        if (token.IsCancellationRequested) return result;
        foreach (var file in files.Values)
            (file.InRoot ? result.internalTotals : result.externalTotals)[(int)file.Kind] += file.Bytes;
        return result;
    }
}
