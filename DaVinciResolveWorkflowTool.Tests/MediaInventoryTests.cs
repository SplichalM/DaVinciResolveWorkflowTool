using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class MediaInventoryTests
{
    [TestMethod]
    public async Task InventoryCountsEightCombinationsAndSharedCacheRemainsUnknown()
    {
        var temp = Directory.CreateTempSubdirectory("inventory-");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temp.FullName, "Project"));
            var cache = Directory.CreateDirectory(Path.Combine(root.FullName, "CacheClip"));
            var owner = Directory.CreateDirectory(Path.Combine(cache.FullName, Guid.NewGuid().ToString()));
            var marker = Path.Combine(owner.FullName, "Info.txt");
            File.WriteAllText(marker, "Database Name: SPEED\nUser Name: guest\nProject Name: Test\n");
            var output = Directory.CreateDirectory(Path.Combine(owner.FullName, Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "Output"));
            var optimized = Directory.CreateDirectory(Path.Combine(cache.FullName, "OptimizedMedia", new string('a',32), new string('b',32)));
            File.WriteAllBytes(Path.Combine(output.FullName, "frame.dvcc"), new byte[20]);
            File.WriteAllBytes(Path.Combine(optimized.FullName, "frame.dvcc"), new byte[30]);
            var source = Path.Combine(root.FullName, "source.mov"); File.WriteAllBytes(source, new byte[10]);
            var external = Path.Combine(temp.FullName, "external.mov"); File.WriteAllBytes(external, new byte[7]);
            var proxy = Path.Combine(temp.FullName, "proxy.mov"); File.WriteAllBytes(proxy, new byte[11]);
            var project = new ProjectArchiverDataModel("Test", "abc", [root.FullName], 2, 1, 1, null)
            { MediaPoolPaths = [source, external, external], MediaPoolComplete = true };
            var runtime = new RuntimeMedia("abc", "Test", cache.FullName, [proxy, proxy], true);
            var inventory = MediaInventory.Read(project, [project], runtime, default);
            Assert.AreEqual(11L, inventory.Size(MediaKind.Proxy));
            Assert.AreEqual(20L, inventory.Size(MediaKind.RenderCache));
            Assert.AreEqual(30L, inventory.Size(MediaKind.Optimized));
            long mandatory = 17 + new FileInfo(marker).Length;
            var model = new DaVinciResolveWorkflowTool.ViewModels.ProjectArchiverViewModel
            { MediaProbe = (_, _, _) => Task.FromResult<RuntimeMedia?>(runtime) };
            typeof(DaVinciResolveWorkflowTool.ViewModels.ProjectArchiverViewModel).GetProperty("Projects")!.SetValue(model, new[] { project });
            model.SelectCard(project);
            await model.InventoryTask;
            Assert.AreEqual("< 0.01 GB", model.ProxyDisplay);
            Assert.AreEqual("< 0.01 GB", model.RenderCacheDisplay);
            Assert.AreEqual("< 0.01 GB", model.OptimizedDisplay);
            for (int i = 0; i < 8; i++)
            {
                var result = inventory.Estimate((i & 1) != 0, (i & 2) != 0, (i & 4) != 0);
                Assert.AreEqual(mandatory + ((i & 1) != 0 ? 11 : 0) + ((i & 2) != 0 ? 20 : 0) + ((i & 4) != 0 ? 30 : 0), result.Bytes);
                Assert.IsTrue(result.Complete);
                model.IncludeProxy = (i & 1) != 0;
                model.IncludeCache = (i & 2) != 0;
                model.IncludeOptimized = (i & 4) != 0;
                Assert.AreEqual("≈ " + MediaInventory.FormatSize(result.Bytes), model.ArchiveTotalDisplay);
            }
            model.Dispose();
            var withoutProxyProof = MediaInventory.Read(project, [project], null, default);
            Assert.IsNull(withoutProxyProof.Size(MediaKind.Proxy));
            Assert.IsNull(withoutProxyProof.Size(MediaKind.RenderCache));
            Assert.IsNull(withoutProxyProof.Size(MediaKind.Optimized));
            Assert.AreEqual(mandatory + 50, withoutProxyProof.Estimate(false, false, false).Bytes);
            Assert.IsTrue(withoutProxyProof.Estimate(false, false, false).Complete);
            Assert.IsFalse(withoutProxyProof.Estimate(true, false, false).Complete);
            var absent = MediaInventory.Read(project, [project], runtime with { ProxyPaths = [] }, default);
            Assert.AreEqual(0L, absent.Size(MediaKind.Proxy));
            var shared = project with { Shared = true };
            var sharedInventory = MediaInventory.Read(shared, [shared], runtime, default);
            Assert.IsNull(sharedInventory.Size(MediaKind.Optimized));
            Assert.AreEqual(30L, sharedInventory.OptimizedUpperBound);
            Assert.IsTrue(sharedInventory.Estimate(false, false, true).Bounded);
            Assert.IsFalse(sharedInventory.Estimate(false, false, false).Bounded);
            File.Delete(Path.Combine(optimized.FullName, "frame.dvcc"));
            var empty = MediaInventory.Read(project, [project], runtime, default);
            Assert.AreEqual(0L, empty.Size(MediaKind.Optimized));
            File.Delete(Path.Combine(output.FullName, "frame.dvcc"));
            var noRender = MediaInventory.Read(project, [project], runtime, default);
            Assert.AreEqual(0L, noRender.Size(MediaKind.RenderCache));
            var wrongRuntime = MediaInventory.Read(project, [project], runtime with { ProjectId = "other" }, default);
            Assert.IsNull(wrongRuntime.Size(MediaKind.Proxy));
            File.Delete(external);
            var missing = MediaInventory.Read(project, [project], runtime, default);
            Assert.IsFalse(missing.Estimate(false, false, false).Complete);
        }
        finally { temp.Delete(true); }
    }
}
