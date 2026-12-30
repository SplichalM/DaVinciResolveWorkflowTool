using System.Runtime.ExceptionServices;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.ViewModels;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
[DoNotParallelize]
public class InventoryNavigationTests
{
    [TestMethod]
    public async Task NavigationKeepsSnapshotSkipsStaleRequestsAndBoundsIo()
    {
        var temp = Directory.CreateTempSubdirectory("navigation-");
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var model = new ProjectArchiverViewModel();
        try
        {
            ProjectArchiverDataModel Make(string id)
            {
                var root = Directory.CreateDirectory(Path.Combine(temp.FullName, id)).FullName;
                Directory.CreateDirectory(Path.Combine(root, "ProxyMedia"));
                File.WriteAllBytes(Path.Combine(root, "ProxyMedia", "proxy"), new byte[id == "a" ? 10 : 20]);
                var p = new ProjectArchiverDataModel(id, id, [root], 0, 0, 0, null) { MediaPoolComplete = true };
                p.SetSize(100); p.SetExternalSize(0, true); return p;
            }
            var a = Make("a"); var b = Make("b");
            typeof(ProjectArchiverViewModel).GetProperty("Projects")!.SetValue(model, new[] { a, b });
            int active = 0, maximum = 0, calls = 0;
            model.InventoryReader = (p, catalog, token) =>
            {
                int count = Interlocked.Increment(ref active);
                Interlocked.Exchange(ref maximum, Math.Max(maximum, count));
                try
                {
                    if (Interlocked.Increment(ref calls) == 2) { started.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
                    return MediaInventory.Read(p, catalog, token);
                }
                finally { Interlocked.Decrement(ref active); }
            };
            model.SelectCard(a); await model.InventoryTask;
            var cached = model.ProxyDisplay;
            model.ClosePanel(); model.SelectCard(a);
            Assert.AreEqual(cached, model.ProxyDisplay);
            Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(5)));
            var stale = model.InventoryTask;
            model.ClosePanel(); model.SelectCard(b); var skipped = model.InventoryTask;
            model.ClosePanel(); model.SelectCard(a); var latest = model.InventoryTask;
            Assert.AreEqual(cached, model.ProxyDisplay);
            release.Set();
            await Task.WhenAll(stale, skipped, latest);
            Assert.AreEqual(1, maximum);
            Assert.AreEqual(3, calls);
            Assert.AreEqual(cached, model.ProxyDisplay);
            Assert.AreSame(a, model.SelectedProject);
            await model.SetModeAsync(true);
            await model.SetModeAsync(false);
            typeof(ProjectArchiverViewModel).GetProperty("Projects")!.SetValue(model, new[] { a, b });
            model.SelectCard(a);
            Assert.AreEqual(cached, model.ProxyDisplay);
            await model.InventoryTask;
            model.SelectCard(b);
            await model.InventoryTask;
            Assert.AreSame(b, model.SelectedProject);
            Assert.AreEqual("≈ " + MediaInventory.FormatSize(80), model.ArchiveTotalDisplay);
        }
        finally { release.Set(); model.Dispose(); temp.Delete(true); }
    }

    [TestMethod]
    public void CooperativeCancellationDoesNotThrowEvenFirstChance()
    {
        using var request = new CancellationTokenSource(); request.Cancel();
        int thrown = 0;
        void OnException(object? sender, FirstChanceExceptionEventArgs e)
        { if (e.Exception is OperationCanceledException) Interlocked.Increment(ref thrown); }
        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            var p = new ProjectArchiverDataModel("test", "id", ["unused"], 0, 0, 0, null);
            MediaInventory.Read(p, [p], request.Token);
            Assert.AreEqual(0, thrown);
        }
        finally { AppDomain.CurrentDomain.FirstChanceException -= OnException; }
    }
}
