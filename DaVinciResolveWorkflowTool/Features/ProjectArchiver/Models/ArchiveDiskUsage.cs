using System;
using Avalonia.Media;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

public sealed record ArchiveDiskUsage(DiskCapacity Destination, long? ArchiveBytes, bool IsRestore = false)
{
    private string UsageTitle => IsRestore ? "Restore Disk Usage" : "Archive Disk Usage";
    public string Heading => Destination.Ready && !string.IsNullOrWhiteSpace(Destination.VolumeName)
        ? $"{UsageTitle}: {Destination.VolumeName}" : UsageTitle;

    public bool Ready => Destination.Ready && ArchiveBytes is >= 0;
    public bool OverCapacity => Ready && ArchiveBytes!.Value > Destination.Free;
    public long MissingBytes => OverCapacity ? ArchiveBytes!.Value - Destination.Free : 0;
    public string CapacityWarning => OverCapacity
        ? Services.ArchiveSpace.Details(Destination.VolumeName ?? "destination disk", ArchiveBytes!.Value, Destination.Free)
        : "";
    public string Percent => Ready
        ? $"{((decimal)Destination.Total - Destination.Free + ArchiveBytes!.Value) / Destination.Total:P0}"
        : "—";

    public string TotalText => Destination.Ready ? Format(Destination.Total) : "-- GB";
    public string BeforeText => Destination.Ready ? Format(Destination.Free) : "-- GB";
    public string AfterText => Ready ? Format(Destination.Free - ArchiveBytes!.Value) : "-- GB";

    private static string Format(long bytes) => $"{bytes / 1073741824d:0.##} GB";

    private DiskCapacity Projected => Destination with
    {
        Free = Ready ? Math.Max(0, Destination.Free - ArchiveBytes!.Value) : Destination.Free,
        Projects = Ready ? Math.Min(Destination.Free, ArchiveBytes!.Value) : 0
    };

    public Geometry? UsedArc => Projected.UsedArc;
    public Geometry? OtherUsedArc => Projected.OtherUsedArc;
}
