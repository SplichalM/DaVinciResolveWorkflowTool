using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public sealed class ScratchWorkspaceTests
{
    [TestMethod]
    public void RemovesOnlyRecordedUnchangedFileAndEmptyWorkspace()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows identity required.");
        var scratch = new ScratchWorkspace("scratch-test-");
        var path = scratch.NewPath("owned.drp");
        File.WriteAllText(path, "synthetic");
        scratch.RecordExport(path, CancellationToken.None);
        Assert.IsTrue(scratch.TryCleanup());
        Assert.IsFalse(Directory.Exists(scratch.FullName));
    }

    [TestMethod]
    public void RetainsUnknownAndChangedContents()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows identity required.");
        var scratch = new ScratchWorkspace("scratch-test-");
        var owned = scratch.NewPath("owned.drp");
        var changed = scratch.NewPath("changed.drp");
        var unknown = scratch.NewPath("unknown.txt");
        File.WriteAllText(owned, "synthetic");
        File.WriteAllText(changed, "synthetic");
        scratch.RecordExport(owned, CancellationToken.None);
        scratch.RecordExport(changed, CancellationToken.None);
        File.WriteAllText(changed, "changed");
        File.WriteAllText(unknown, "unknown");
        Assert.IsFalse(scratch.TryCleanup());
        Assert.IsFalse(File.Exists(owned));
        Assert.AreEqual("changed", File.ReadAllText(changed));
        Assert.AreEqual("unknown", File.ReadAllText(unknown));
        // Explicit fixture-only cleanup, never recursive.
        File.Delete(changed);
        File.Delete(unknown);
        Directory.Delete(scratch.FullName, false);
    }

    [TestMethod]
    public void RetainsReplacementAtRecordedPath()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows identity required.");
        var scratch = new ScratchWorkspace("scratch-test-");
        var owned = scratch.NewPath("owned.drp");
        var original = scratch.NewPath("original.drp");
        File.WriteAllText(owned, "synthetic");
        scratch.RecordExport(owned, CancellationToken.None);
        File.Move(owned, original);
        File.WriteAllText(owned, "synthetic");
        Assert.IsFalse(scratch.TryCleanup());
        Assert.IsTrue(File.Exists(owned));
        Assert.IsTrue(File.Exists(original));
        File.Delete(owned);
        File.Delete(original);
        Directory.Delete(scratch.FullName, false);
    }

    [TestMethod]
    public void ChangedRootPreventsAllCleanup()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Windows identity required.");
        var scratch = new ScratchWorkspace("scratch-test-");
        var owned = scratch.NewPath("owned.drp");
        File.WriteAllText(owned, "synthetic");
        scratch.RecordExport(owned, CancellationToken.None);
        string renamed = scratch.FullName + "-original";
        Directory.Move(scratch.FullName, renamed);
        Directory.CreateDirectory(scratch.FullName);
        File.WriteAllText(owned, "unrelated");
        Assert.IsFalse(scratch.TryCleanup());
        Assert.AreEqual("unrelated", File.ReadAllText(owned));
        Assert.AreEqual("synthetic", File.ReadAllText(Path.Combine(renamed, "owned.drp")));
        File.Delete(owned);
        Directory.Delete(scratch.FullName, false);
        File.Delete(Path.Combine(renamed, "owned.drp"));
        Directory.Delete(renamed, false);
    }
}
