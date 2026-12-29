using System;
using Avalonia.Media;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

public sealed record DiskCapacity(long Total, long Free, long Projects, bool Pending, bool Incomplete)
{
    public static DiskCapacity Loading => new(0, 0, 0, true, false);
    public static DiskCapacity Unavailable => new(0, 0, 0, false, true);
    public string? VolumeName { get; init; }
    public string Heading => Ready && !string.IsNullOrWhiteSpace(VolumeName)
        ? $"Projects Disk Usage: {VolumeName}" : "Projects Disk Usage";

    public bool Ready => Total > 0 && Free >= 0 && Free <= Total;
    private long Used => Total - Free;
    public double UsedShare => Ready ? (double)Used / Total : 0;
    public double ProjectShare => Ready && Projects > 0 && Projects <= Used ? (double)Projects / Total : 0;
    public string Percent => Ready ? $"{UsedShare:P0}" : "—";
    public string TotalText => Format(Total);
    public string UsedText => Format(Used);
    public string FreeText => Format(Free);
    public string ProjectsText => !Ready ? Format(0) :
        Projects == 0 && (Pending || Incomplete) ? (Pending ? "Calculating…" : "—") :
        $"≈ {Format(Projects)}" + (Pending ? " · Calculating…" :
            Projects > Used ? " · Logical only" : "");

    public string? ProjectsHint => Incomplete ? "Only known folder sizes are included. Some projects could not be measured." : null;

    private string Format(long bytes) => !Ready ? (Pending ? "Loading…" : "Unavailable") :
        bytes is > 0 and < 5368709 ? "< 0.01 GB" : $"{bytes / 1073741824d:0.##} GB";

    // Overlay other usage from twelve o’clock, leaving projects at the end of the used arc.
    public Geometry? UsedArc => Arc(UsedShare);
    public Geometry? OtherUsedArc => Arc(UsedShare - ProjectShare);

    private static Geometry? Arc(double share)
    {
        if (share <= 0) return null;
        if (share >= 1) return Geometry.Parse("M100,18 A82,82 0 0 1 100,182 A82,82 0 0 1 100,18");
        double angle = share * Math.Tau;
        return Geometry.Parse(FormattableString.Invariant(
            $"M100,18 A82,82 0 {(share > 0.5 ? 1 : 0)} 1 {100 + 82 * Math.Sin(angle)},{100 - 82 * Math.Cos(angle)}"));
    }
}
