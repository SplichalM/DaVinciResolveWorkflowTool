using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class ArchiveDiskUsageTests
{
    [TestMethod]
    public void FitsUsesExactBytesInsteadOfRoundedPercent()
    {
        var disk = new DiskCapacity(100000, 1000, 0, false, false) { VolumeName = "F:" };
        var fits = new ArchiveDiskUsage(disk, 999);
        var exact = new ArchiveDiskUsage(disk, 1000);
        var over = new ArchiveDiskUsage(disk, 1001);
        Assert.AreEqual(fits.Percent, over.Percent);
        Assert.IsFalse(fits.OverCapacity);
        Assert.IsFalse(exact.OverCapacity);
        Assert.IsTrue(over.OverCapacity);
        Assert.AreEqual("Archive Disk Usage: F:", fits.Heading);
    }

    [TestMethod]
    public void ShowsFreeSpaceBeforeAndAfterAndHandlesMissingEstimate()
    {
        const long gb = 1073741824;
        var disk = new DiskCapacity(100 * gb, 20 * gb, 0, false, false);
        var usage = new ArchiveDiskUsage(disk, 15 * gb);
        Assert.AreEqual("100 GB", usage.TotalText);
        Assert.AreEqual("20 GB", usage.BeforeText);
        Assert.AreEqual("5 GB", usage.AfterText);
        Assert.IsFalse(usage.OverCapacity);
        Assert.AreEqual("-1 GB", new ArchiveDiskUsage(disk, 21 * gb).AfterText);
        Assert.AreEqual("-- GB", new ArchiveDiskUsage(disk, null).AfterText);
        Assert.AreEqual("—", new ArchiveDiskUsage(DiskCapacity.Unavailable, 15 * gb).Percent);
    }
}
