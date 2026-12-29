using System;
using Avalonia.Media;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

public sealed record DiskCapacity(long Total, long Free, long Projects, bool Pending, bool Incomplete)
{
    public static DiskCapacity Loading => new(0, 0, 0, true, false);
    public static DiskCapacity Unavailable => new(0, 0, 0, false, true);
    public bool Ready => Total > 0 && Free >= 0 && Free <= Total;
    private long Used => Total - Free;
    public double UsedShare => Ready ? (double)Used / Total : 0;
    public double ProjectShare => Ready && Projects > 0 && Projects <= Used ? (double)Projects / Total : 0;
    public string Percent => Ready ? $"{UsedShare:P0}" : "—";
    public string TotalText => Format(Total);
    public string UsedText => Format(Used);
    public string FreeText => Format(Free);
    public string ProjectsText => !Ready ? Format(0) :
        Projects == 0 && (Pending || Incomplete) ? (Pending ? "Calculating…" : "Incomplete") :
        $"≈ {Format(Projects)}" + (Pending ? " · Calculating…" : Incomplete ? " · Incomplete" :
            Projects > Used ? " · Logical only" : "");

    private string Format(long bytes) => !Ready ? (Pending ? "Loading…" : "Unavailable") :
        bytes is > 0 and < 5368709 ? "< 0.01 GB" : $"{bytes / 1073741824d:0.##} GB";

    // Draw the estimated project portion over the used arc, leaving the free track exposed.
    public Geometry? UsedArc => Arc(UsedShare);
    public Geometry? ProjectArc => Arc(ProjectShare);

    private static Geometry? Arc(double share)
    {
        if (share <= 0) return null;
        if (share >= 1) return Geometry.Parse("M100,12 A88,88 0 0 1 100,188 A88,88 0 0 1 100,12");
        double angle = share * Math.Tau;
        return Geometry.Parse(FormattableString.Invariant(
            $"M100,12 A88,88 0 {(share > 0.5 ? 1 : 0)} 1 {100 + 88 * Math.Sin(angle)},{100 - 88 * Math.Cos(angle)}"));
    }
}
