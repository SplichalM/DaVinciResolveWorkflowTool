using System;
using System.IO;
using System.Linq;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

public sealed record ProjectVolume(DiskCapacity Capacity, string[] NestedMounts)
{
    public static ProjectVolume Read(string folder)
    {
        try
        {
            if (!Path.IsPathFullyQualified(folder)) throw new IOException();
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            for (var dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
            {
                try
                {
                    var attributes = File.GetAttributes(dir.FullName);
                    if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                        (attributes & FileAttributes.Directory) == 0) throw new IOException();
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }

            // DriveInfo(path) alone can resolve to / on Unix. Match the deepest mount.
            var drives = DriveInfo.GetDrives();
            var drive = drives.Where(d => Contains(d.Name, folder))
                .OrderByDescending(d => d.Name.Length).FirstOrDefault();
            if (drive == null || !drive.IsReady) throw new IOException();
            var nested = drives.Where(d => d != drive && Contains(folder, d.Name))
                .Select(d => d.Name).ToArray();
            return new(new DiskCapacity(drive.TotalSize, drive.AvailableFreeSpace, 0, true, false)
            {
                VolumeName = OperatingSystem.IsWindows() ? drive.Name.TrimEnd(Path.DirectorySeparatorChar) : drive.Name
            }, nested);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        {
            return new(DiskCapacity.Unavailable, []);
        }
    }

    public bool HasNestedMount(string root) => NestedMounts.Any(path => Contains(root, path));

    private static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }
}
