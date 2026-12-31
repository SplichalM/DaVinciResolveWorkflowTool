using System;
using System.IO;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal sealed class ArchiveSpaceException(string message, Exception? inner = null) : IOException(message, inner);

internal static class ArchiveSpace
{
    internal const long Reserve = 16L * 1024 * 1024;
    internal static string Volume(string path, DiskCapacity capacity) =>
        capacity.VolumeName ?? Path.GetPathRoot(path) ?? path;
    internal static string Details(string volume, long required, long available) =>
        $"Insufficient disk space on {volume}\nMissing: {MediaInventory.FormatUpper(Math.Max(0, required - available))}\n" +
        $"Required: {MediaInventory.FormatUpper(required)}\nAvailable: {MediaInventory.FormatSize(available)}";

    internal static void Require(string path, long required, Func<string, DiskCapacity>? read = null)
    {
        var capacity = (read ?? (p => ProjectVolume.Read(p).Capacity))(path);
        if (!capacity.Ready) throw new IOException("Free disk space cannot be verified: " + path);
        if (required > capacity.Free)
            throw new ArchiveSpaceException(Details(Volume(path, capacity), required, capacity.Free));
    }

    // Snapshot sizes are only a budgeting estimate for additional DRP/gallery exports.
    // Combine budgets when scratch and the archive are on the same filesystem.
    internal static void RequireCombined(string destination, long fileBytes, string scratch, long snapshotBytes,
        Func<string, DiskCapacity>? read = null)
    {
        read ??= p => ProjectVolume.Read(p).Capacity;
        var disk = read(destination);
        var scratchDisk = read(scratch);
        var archiveRequired = checked(fileBytes + snapshotBytes + Reserve);
        var scratchRequired = checked(snapshotBytes * 3 + Reserve);
        if (!disk.Ready || !scratchDisk.Ready)
            throw new IOException("Free disk space cannot be verified for archive or scratch storage.");
        if (string.Equals(Volume(destination, disk), Volume(scratch, scratchDisk),
                          OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            var required = checked(archiveRequired + scratchRequired);
            if (required > Math.Min(disk.Free, scratchDisk.Free))
                throw new ArchiveSpaceException(Details(Volume(destination, disk), required, Math.Min(disk.Free, scratchDisk.Free)));
        }
        else
        {
            if (archiveRequired > disk.Free) throw new ArchiveSpaceException(Details(Volume(destination, disk), archiveRequired, disk.Free));
            if (scratchRequired > scratchDisk.Free) throw new ArchiveSpaceException(Details(Volume(scratch, scratchDisk), scratchRequired, scratchDisk.Free));
        }
    }

    internal static bool IsFull(Exception exception)
    {
        for (Exception? e = exception; e != null; e = e.InnerException)
        {
            if (e is ArchiveSpaceException) return true;
            if (e is IOException && ((uint)e.HResult is 0x80070070 or 0x80070027 || e.HResult == 28)) return true;
            if (e.Message.Contains("[Errno 28]", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("No space left on device", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("Insufficient disk space on", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static string Explain(Exception ex, string path, long? remaining = null)
    {
        if (ex is ArchiveSpaceException || ex.Message.Contains("Insufficient disk space on", StringComparison.OrdinalIgnoreCase))
            return ex.Message;
        if (!IsFull(ex)) return ex.Message;
        var cap = ProjectVolume.Read(path).Capacity;
        var volume = Volume(path, cap);
        return (cap.Ready && remaining.HasValue && remaining.Value > cap.Free
            ? Details(volume, remaining.Value, cap.Free)
            : $"Insufficient disk space on {volume}\n" +
              (cap.Ready ? $"Available: {MediaInventory.FormatSize(cap.Free)}\n" : "") +
              "Missing: unknown (write interrupted)") + "\n" + ex.Message;
    }
}
