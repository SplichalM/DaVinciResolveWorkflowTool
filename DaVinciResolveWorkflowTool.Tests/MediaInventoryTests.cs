using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class MediaInventoryTests
{
    [TestMethod]
    public async Task FolderInventoryCountsAllToggleCombinationsAndReusesResult()
    {
        var temp = Directory.CreateTempSubdirectory("inventory-");
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(temp.FullName, "Project")).FullName;
            string proxy = Directory.CreateDirectory(Path.Combine(root, "pRoXy Media")).FullName;
            string cache = Directory.CreateDirectory(Path.Combine(root, "Cache Clip")).FullName;
            string optimized = Directory.CreateDirectory(Path.Combine(cache, "Optimized Media")).FullName;
            File.WriteAllBytes(Path.Combine(proxy, "proxy"), new byte[11]);
            File.WriteAllBytes(Path.Combine(cache, "render"), new byte[20]);
            File.WriteAllBytes(Path.Combine(optimized, "optimized"), new byte[30]);
            string source = Path.Combine(root, "source"); File.WriteAllBytes(source, new byte[10]);
            string external = Path.Combine(temp.FullName, "external"); File.WriteAllBytes(external, new byte[7]);
            var project = new ProjectArchiverDataModel("Test", "abc", [root], 2, 1, 1, null) { MediaPoolPaths = [source, external, external], MediaPoolComplete = true };
            project.SetSize(71); project.SetExternalSize(7, true);
            var inv = MediaInventory.Read(project, [project], default);
            Assert.AreEqual(11L, inv.Size(MediaKind.Proxy));
            Assert.AreEqual(20L, inv.Size(MediaKind.RenderCache));
            Assert.AreEqual(30L, inv.Size(MediaKind.Optimized));
            var model = new ProjectArchiverViewModel();
            typeof(ProjectArchiverViewModel).GetProperty("Projects")!.SetValue(model, new[] { project });
            model.SelectCard(project);
            await model.InventoryTask;
            var task = model.InventoryTask;
            for (int i = 0; i < 8; i++)
            {
                bool p = (i & 1) != 0, c = (i & 2) != 0, o = (i & 4) != 0;
                var estimate = inv.Estimate(p, c, o);
                Assert.AreEqual(17 + (p ? 11 : 0) + (c ? 20 : 0) + (o ? 30 : 0), estimate.Bytes);
                Assert.IsTrue(estimate.Complete);
                model.IncludeProxy = p; model.IncludeCache = c; model.IncludeOptimized = o;
                Assert.AreSame(task, model.InventoryTask);
                Assert.AreEqual("≈ " + MediaInventory.FormatSize(estimate.Bytes), model.ArchiveTotalDisplay);
            }
            model.Dispose();
        }
        finally { temp.Delete(true); }
    }
    [TestMethod]
    public void MissingFoldersAreZeroAndSharedRootsUseIdOrWholeFolder()
    {
        var temp = Directory.CreateTempSubdirectory("inventory-shared-");
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(temp.FullName, "Project")).FullName;
            var project = new ProjectArchiverDataModel("Test", Guid.NewGuid().ToString(), [root], 0, 0, 0, null) { MediaPoolComplete = true };
            project.SetSize(0); project.SetExternalSize(0, true);
            var empty = MediaInventory.Read(project, [project], default);
            Assert.AreEqual(0L, empty.Size(MediaKind.Proxy)); Assert.AreEqual(0L, empty.Size(MediaKind.RenderCache)); Assert.AreEqual(0L, empty.Size(MediaKind.Optimized));
            string shared = Directory.CreateDirectory(Path.Combine(temp.FullName, "shared")).FullName;
            string other = Directory.CreateDirectory(Path.Combine(shared, Guid.NewGuid().ToString())).FullName;
            File.WriteAllBytes(Path.Combine(other, "render"), new byte[12]);
            File.WriteAllBytes(Path.Combine(shared, "unrelated"), new byte[99]);
            string opt = Directory.CreateDirectory(Path.Combine(shared, "OptimizedMedia", new string('a', 32))).FullName;
            File.WriteAllBytes(Path.Combine(opt, "unrelated"), new byte[33]);
            string proxies = Directory.CreateDirectory(Path.Combine(temp.FullName, "proxies")).FullName;
            File.WriteAllBytes(Path.Combine(proxies, "unrelated"), new byte[50]);
            project = project with { OfflineCachePath = shared, OfflineProxyPath = proxies };
            project.SetSize(0); project.SetExternalSize(0, true);
            Assert.AreEqual(50L, MediaInventory.Read(project, [project], default).Size(MediaKind.Proxy));
            string ownedProxy = Directory.CreateDirectory(Path.Combine(proxies, project.Id)).FullName;
            File.WriteAllBytes(Path.Combine(ownedProxy, "mine"), new byte[9]);
            var inv = MediaInventory.Read(project, [project], default);
            Assert.AreEqual(9L, inv.Size(MediaKind.Proxy));
            Assert.AreEqual(111L, inv.Size(MediaKind.RenderCache));
            Assert.AreEqual(33L, inv.Size(MediaKind.Optimized));
            Assert.AreEqual(0L, inv.Estimate(false, false, false).Bytes);
            Assert.AreEqual(111L, inv.Estimate(false, true, false).Bytes);
            Assert.AreEqual(144L, inv.Estimate(false, true, true).Bytes);
            string optimizedChild = Directory.CreateDirectory(Path.Combine(shared, "OptimizedMedia", project.Id)).FullName;
            File.WriteAllBytes(Path.Combine(optimizedChild, "mine"), new byte[7]);
            var selected = MediaInventory.Read(project, [project], default);
            Assert.AreEqual(111L, selected.Size(MediaKind.RenderCache));
            Assert.AreEqual(7L, selected.Size(MediaKind.Optimized));
            Assert.AreEqual(118L, selected.Estimate(false, true, true).Bytes);
            string owned = Directory.CreateDirectory(Path.Combine(shared, project.Id)).FullName;
            File.WriteAllBytes(Path.Combine(owned, "mine"), new byte[12]);
            Assert.AreEqual(12L, MediaInventory.Read(project, [project], default).Size(MediaKind.RenderCache));
        }
        finally { temp.Delete(true); }
    }
    [TestMethod]
    public void CachedBaseDoesNotScanUnrelatedProjectFilesAndCanArriveLater()
    {
        var temp = Directory.CreateTempSubdirectory("inventory-base-");
        try
        {
            string root = Directory.CreateDirectory(Path.Combine(temp.FullName, "Project")).FullName;
            if (!OperatingSystem.IsWindows())
                Directory.CreateSymbolicLink(Path.Combine(root, "arbitrary"), temp.FullName);
            var project = new ProjectArchiverDataModel("Test", "abc", [root], 0, 0, 0, null) { MediaPoolComplete = true };
            var inventory = MediaInventory.Read(project, [project], default);
            Assert.IsFalse(inventory.HasBase);
            project.SetSize(123); project.SetExternalSize(4, true);
            inventory = inventory.WithBase(project);
            Assert.IsTrue(inventory.HasBase);
            Assert.AreEqual(127L, inventory.Estimate(false, false, false).Bytes);
            Assert.IsTrue(inventory.Estimate(false, false, false).Complete);
        }
        finally { temp.Delete(true); }
    }

}
