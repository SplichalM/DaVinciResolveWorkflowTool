using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// Info.txt identifies a candidate, not a complete inventory of Resolve's caches.
internal static class RenderCacheSize
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    private static string? Identity(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!GetFileInformationByHandle(stream.SafeFileHandle, out var info)) return null;
        return $"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}";
    }

    internal static long? Measure(string root, string name, CancellationToken token,
        Func<string, string?>? identity = null)
    {
        try
        {
            if (!Path.IsPathFullyQualified(root) || string.IsNullOrWhiteSpace(name)) return null;
            root = Path.GetFullPath(root);
            for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
                ProjectSnapshot.CheckPath(dir.FullName);
            var volume = ProjectVolume.Read(root);
            if (!volume.Capacity.Ready || volume.HasNestedMount(root)) return null;
            var markers = new List<string>();
            foreach (var cacheName in new[] { "CacheClip", "CacheClips" })
            {
                token.ThrowIfCancellationRequested();
                var cache = Path.Combine(root, cacheName);
                if (!Directory.Exists(cache)) continue;
                ProjectSnapshot.CheckPath(cache);
                foreach (var child in Directory.EnumerateDirectories(cache))
                {
                    token.ThrowIfCancellationRequested();
                    ProjectSnapshot.CheckPath(child);
                    if (!Guid.TryParse(Path.GetFileName(child), out _)) continue;
                    var marker = Path.Combine(child, "Info.txt");
                    if (!File.Exists(marker)) continue;
                    ProjectSnapshot.CheckPath(marker);
                    var file = new FileInfo(marker);
                    if (file.Length > 4096) return null;
                    var lines = File.ReadAllLines(marker, new System.Text.UTF8Encoding(false, true));
                    if (lines.Length == 3 && lines[0].StartsWith("Database Name: ", StringComparison.Ordinal)
                        && lines[0].Length > 15 && lines[1].StartsWith("User Name: ", StringComparison.Ordinal)
                        && lines[1].Length > 11 && lines[2] == "Project Name: " + name)
                        markers.Add(child);
                }
            }
            if (markers.Count != 1) return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>();
            pending.Push(markers[0]);
            long bytes = 0;
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                ProjectSnapshot.CheckPath(directory);
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos())
                {
                    token.ThrowIfCancellationRequested();
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                    if (entry is DirectoryInfo) pending.Push(entry.FullName);
                    else if (entry is FileInfo file && file.Extension.Equals(".dvcc", StringComparison.OrdinalIgnoreCase)
                        && IsObservedRenderOutput(markers[0], file.FullName))
                    {
                        var id = (identity ?? Identity)(file.FullName);
                        if (id == null) return null;
                        if (seen.Add(id)) bytes = checked(bytes + file.Length);
                    }
                }
            }
            // Zero does not prove that no cache exists elsewhere.
            return bytes > 0 ? bytes : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or OverflowException or System.Text.DecoderFallbackException)
        { return null; }
    }
    // Only the layout observed in the isolated Resolve 21 pilot is classified.
    private static bool IsObservedRenderOutput(string projectCache, string file)
    {
        var parts = Path.GetRelativePath(projectCache, file).Split(Path.DirectorySeparatorChar);
        return parts.Length == 5 && Guid.TryParse(parts[0], out _) && Guid.TryParse(parts[1], out _)
            && Guid.TryParse(parts[2], out _) && parts[3].Equals("Output", StringComparison.OrdinalIgnoreCase);
    }

}
