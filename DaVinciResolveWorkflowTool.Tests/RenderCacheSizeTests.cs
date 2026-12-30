using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class RenderCacheSizeTests
{
    [TestMethod]
    public void CountsOnlyIdentifiedCacheAndDeduplicatesFileIdentity()
    {
        var root = Directory.CreateTempSubdirectory("render-cache-test-");
        try
        {
            var cache = Directory.CreateDirectory(Path.Combine(root.FullName, "CacheClips", Guid.NewGuid().ToString()));
            File.WriteAllText(Path.Combine(cache.FullName, "Info.txt"), "Database Name: SPEED\nUser Name: guest\nProject Name: Test\n");
            var output = Directory.CreateDirectory(Path.Combine(cache.FullName, Guid.NewGuid().ToString(),
                Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), "Output"));
            File.WriteAllBytes(Path.Combine(output.FullName, "one.dvcc"), new byte[9]);
            File.WriteAllBytes(Path.Combine(cache.FullName, "unknown.dvcc"), new byte[777]);
            File.WriteAllBytes(Path.Combine(output.FullName, "two.dvcc"), new byte[9]);
            File.WriteAllBytes(Path.Combine(cache.FullName, "photo.jpg"), new byte[100]);
            Directory.CreateDirectory(Path.Combine(root.FullName, "Cache"));
            File.WriteAllBytes(Path.Combine(root.FullName, "Cache", "other.dvcc"), new byte[500]);
            Assert.AreEqual(9L, RenderCacheSize.Measure(root.FullName, "Test", default, _ => "same-file"));
            Assert.AreEqual(18L, RenderCacheSize.Measure(root.FullName, "Test", default, path => path));
            Assert.IsNull(RenderCacheSize.Measure(root.FullName, "Wrong", default, path => path));
            Assert.IsNull(RenderCacheSize.Measure(root.FullName, "Test", default, _ => null));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            Assert.ThrowsExactly<OperationCanceledException>(() => RenderCacheSize.Measure(root.FullName, "Test", cancel.Token, path => path));
            if (!OperatingSystem.IsWindows())
            {
                var link = Path.Combine(cache.FullName, "link.dvcc");
                File.CreateSymbolicLink(link, Path.Combine(output.FullName, "one.dvcc"));
                Assert.IsNull(RenderCacheSize.Measure(root.FullName, "Test", default, path => path));
                File.Delete(link);
            }
            var second = Directory.CreateDirectory(Path.Combine(root.FullName, "CacheClip", Guid.NewGuid().ToString()));
            File.Copy(Path.Combine(cache.FullName, "Info.txt"), Path.Combine(second.FullName, "Info.txt"));
            Assert.IsNull(RenderCacheSize.Measure(root.FullName, "Test", default, path => path));
        }
        finally { root.Delete(true); }
    }
}
