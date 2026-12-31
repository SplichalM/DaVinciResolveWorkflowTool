using System.IO.Compression;
using System.Text.Json;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public sealed class SharedArchiveExecutionTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("shared-archive-test-");
        public string Work => Path.Combine(scratch.FullName, "work");
        public string Archive => Path.Combine(scratch.FullName, "archive");
        public string Root => Path.Combine(Work, "source");
        public string Media => Path.Combine(Root, "Materials", "main.mov");
        public string External => Path.Combine(scratch.FullName, "external", "media.mov");
        public string Proxy => Path.Combine(Root, "ProxyMedia", "main.mov");
        public string Render => Path.Combine(Root, "CacheClip", "render.dvcc");
        public string Optimized => Path.Combine(Root, "CacheClip", "OptimizedMedia", "optimized.dvcc");
        public string Contract => Path.Combine(Root, "Documents", "contract.txt");
        public ProjectArchiverDataModel[] Projects { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Archive);
            foreach (var file in new[] { Media, External, Proxy, Render, Optimized, Contract })
            { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, Path.GetFileName(file)); }
            Projects = Enumerable.Range(1, 3).Select(i => new ProjectArchiverDataModel($"Project {i}", $"id-{i}", [Root], 2, 1, 1, null)
            { Shared = true, MediaPoolPaths = [Media, External], MediaPoolComplete = true }).ToArray();
        }
        public void Dispose() => scratch.Delete(true);
    }

    private sealed class FakeResolve(Fixture f) : IArchiveResolve
    {
        public readonly List<string> Snapshots = [];
        public readonly List<string> Exports = [];
        public readonly List<string> Removed = [];
        public bool FailSecond, WarnSecond;
        public bool DependencyWarning;
        public string? FusionFile;
        public string[] ExtraMedia = [];
        public Task<ResolveSnapshot> SnapshotAsync(string name, string id, string snapshot, CancellationToken token)
        { Snapshots.Add(id); Drp(snapshot, name); return Task.FromResult(new ResolveSnapshot([f.Media, f.External, ..ExtraMedia], [f.Proxy],
            FusionBindings: FusionFile == null ? null : [new(id, FusionFile)], DependencyWarnings: DependencyWarning && id == "id-2" ? ["Plugin requires verification"] : [])); }
        public Task<string?> RelinkAsync(string name, string id, string resolveName, string snapshot, string output,
            string cache, string proxy, string optimized, string gallery, Dictionary<string, string> media, Dictionary<string, string> proxies,
            bool includeProxy, ResolveClipBinding[]? clipBindings, ResolveFusionBinding[]? fusionBindings, Dictionary<string, string> fusion, Dictionary<string, string> manualMedia, Action? manualStarted, CancellationToken token)
        {
            Assert.IsTrue(media.Values.All(File.Exists));
            Assert.IsTrue(manualMedia.All(p => media[p.Key] == p.Value));
            if (manualMedia.Count > 0) manualStarted?.Invoke();
            Assert.IsTrue(fusion.Values.All(File.Exists));
            Assert.HasCount(includeProxy ? 1 : 0, proxies);
            if (FailSecond && Exports.Count == 1) throw new IOException("Second export failed");
            Exports.Add(resolveName);
            Drp(output, resolveName);
            return Task.FromResult<string?>(WarnSecond && Exports.Count == 2 ? "Cleanup could not be verified" : null);
        }
        public Task RemoveIsolatedAsync(string name, string id, string scratch, string? expectedDatabaseHash, CancellationToken token)
        {
            Assert.HasCount(Snapshots.Count, Exports);
            Assert.IsTrue(File.Exists(Path.Combine(f.Archive, "Group", ArchiveExecution.Manifest)));
            Assert.IsTrue(Directory.Exists(f.Root));
            Removed.Add(id);
            return Task.CompletedTask;
        }
        private static void Drp(string path, string name)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using var writer = new StreamWriter(zip.CreateEntry("project.xml").Open());
            writer.Write($"<SM_Project><ProjectName>{System.Security.SecurityElement.Escape(name)}</ProjectName><ListMgt::LmPowerNodeList/></SM_Project>");
        }
    }

    [TestMethod]
    public async Task SharedManualRelinkCountsEachProjectAndKeepsBothSourceFiles()
    {
        using var f = new Fixture();
        var duplicate = Path.Combine(f.Work, "extra", "media.mov");
        Directory.CreateDirectory(Path.GetDirectoryName(duplicate)!);
        File.WriteAllText(duplicate, "second external");
        var chosen = f.Projects.Take(2).ToArray();
        using var run = new ArchiveProgressJournal(Path.Combine(f.Archive, "manual-progress.db"));
        run.Begin("synthetic", chosen.Length, false);
        run.Start("Library"); run.Done("Library"); run.Start("Selection"); run.Done("Selection");
        var resolve = new FakeResolve(f) { ExtraMedia = [duplicate] };
        var result = await new SharedArchiveExecution(resolve).ExecuteAsync(chosen, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", false, false, false, false), null, default, false, run);
        var step = run.ReadProgress().Steps.Single(s => s.Key == "ManualRelink");
        Assert.IsTrue(step.Complete);
        Assert.AreEqual(4L, step.Target);
        Assert.AreEqual(4L, step.Current);
        Assert.HasCount(2, Directory.GetFiles(result.Folder, "media.mov", SearchOption.AllDirectories));
        Assert.IsTrue(File.Exists(f.External)); Assert.IsTrue(File.Exists(duplicate));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProgressJournalCompletesVerifiedArchive(bool move)
    {
        if (move && !OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        using var run = new ArchiveProgressJournal(db);
        run.Begin("synthetic", f.Projects.Length, move);
        run.Start("Library"); run.Done("Library");
        run.Start("Selection"); run.Done("Selection");
        var resolve = new FakeResolve(f);
        var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", false, false, false, move), null, default, false, run);
        Assert.AreEqual(move, outcome.SourceRemoved, outcome.Warning);
        Assert.IsNull(outcome.Warning);
        run.Finish(true, null);
        Assert.IsNull(run.Recover());
    }

    [TestMethod]
    public async Task StoredSharedArchiveReportRequiresEveryExportAndOriginalManifest()
    {
        using var f = new Fixture();
        var options = new ArchiveOptions("Group", "Ignored", false, false, false, false);
        var request = JsonSerializer.Serialize(new { Work = f.Work, Archive = f.Archive, Library = "synthetic", Options = options,
            Projects = f.Projects.Select(p => new { p.Id, p.Name, p.ProjectFileFolder, p.Roots }).ToArray(), Group = f.Projects.Select(p => p.Id).ToArray() });
        using var journal = new ArchiveProgressJournal(Path.Combine(f.Archive, "test-progress.db"));
        journal.Begin(request, f.Projects.Length, false); journal.SaveCatalogDetails(f.Projects);
        journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
        var outcome = await new SharedArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "", options, null, default, false, journal);
        var progress = journal.ReadProgress().AsResult(outcome.Warning);
        journal.PrepareResult(true, null);
        Assert.IsTrue(journal.PersistArchiveResult(progress, null, true, false, outcome.Folder));
        var card = ArchivedProjects.Scan(f.Archive).Projects.Single();
        Assert.IsFalse(card.ArchiveIncomplete);
        Assert.IsTrue(card.ArchiveResultAvailable);
        Assert.AreEqual("Project 1, Project 2, Project 3", card.ArchivedResolveName);
        Assert.AreEqual(string.Empty, card.CardFolderLabel);
        var report = ArchiveResultFile.Read(outcome.Folder, includeBytes: true);
        Assert.HasCount(3, report.Details);
        Assert.IsNotNull(report.ManifestHash);
        Assert.AreEqual(2, report.SchemaVersion);
        Assert.IsNotNull(report.EmbeddedManifest);
        var manifestPath = Path.Combine(outcome.Folder, ArchiveExecution.Manifest);
        var reportPath = Path.Combine(outcome.Folder, ArchiveResultFile.Name);
        Assert.IsFalse(File.Exists(manifestPath));
        using var exported = new MemoryStream();
        journal.ExportReport(exported, progress, null, true);
        CollectionAssert.AreEqual(report.Bytes!, exported.ToArray());
        var original = File.ReadAllText(reportPath);
        var rawManifest = report.EmbeddedManifest.Value.GetRawText();
        // Alter just the embedded manifest; its original Publish receipt must detect the change.
        var tampered = rawManifest.Replace("\"Version\": 2", "\"Version\": 1");
        Assert.AreNotEqual(rawManifest, tampered);
        File.WriteAllText(reportPath, original.Replace(rawManifest, tampered));
        Assert.IsTrue(ArchivedProjects.Scan(f.Archive).Projects.Single().ArchiveIncomplete);
        File.WriteAllText(reportPath, original);
        Assert.IsTrue(journal.PersistArchiveResult(progress, null, true, false, outcome.Folder));
        Assert.IsFalse(File.Exists(manifestPath));
        // A crash between saving the unified report and deleting the intermediate manifest is recoverable.
        File.WriteAllText(manifestPath, rawManifest);
        Assert.IsTrue(journal.PersistArchiveResult(progress, null, true, false, outcome.Folder));
        Assert.IsFalse(File.Exists(manifestPath));
        CollectionAssert.AreEqual(report.Bytes!, File.ReadAllBytes(reportPath));
        // A changed intermediate file is never silently removed.
        File.WriteAllText(manifestPath, rawManifest + " ");
        Assert.ThrowsExactly<IOException>(() => journal.PersistArchiveResult(progress, null, true, false, outcome.Folder));
        Assert.IsTrue(File.Exists(manifestPath));
        File.WriteAllText(manifestPath, rawManifest);
        Assert.IsTrue(journal.PersistArchiveResult(progress, null, true, false, outcome.Folder));
        Assert.IsFalse(File.Exists(manifestPath));
        // Older packages are still readable with their original separate manifest.
        var legacy = System.Text.Json.Nodes.JsonNode.Parse(original)!.AsObject();
        legacy["schemaVersion"] = 1;
        legacy.Remove("archiveManifest");
        File.WriteAllText(reportPath, legacy.ToJsonString());
        File.WriteAllText(manifestPath, rawManifest);
        Assert.IsFalse(ArchivedProjects.Scan(f.Archive).Projects.Single().ArchiveIncomplete);
        File.AppendAllText(manifestPath, " ");
        Assert.IsTrue(ArchivedProjects.Scan(f.Archive).Projects.Single().ArchiveIncomplete);
        // Return to the consolidated package for the DRP damage check.
        File.Delete(manifestPath);
        File.WriteAllText(reportPath, original);
        var drp = Directory.GetFiles(outcome.Folder, "*.drp").Last();
        var bytes = File.ReadAllBytes(drp); bytes[bytes.Length / 2] ^= 1; File.WriteAllBytes(drp, bytes);
        Assert.IsTrue(ArchivedProjects.Scan(f.Archive).Projects.Single().ArchiveIncomplete);
        Assert.IsTrue(File.Exists(f.Media));
    }

    [TestMethod]
    public async Task SharedMoveDeletesOnlyLocalJunctionAndKeepsExternalFolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var target = Path.GetDirectoryName(f.External)!;
        var link = Path.Combine(f.Root, "External");
        ArchiveExecutionTests.CreateJunction(link, target);
        var resolve = new FakeResolve(f);
        var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", false, false, false, true), null, default, false);
        Assert.IsTrue(outcome.SourceRemoved, outcome.Warning);
        Assert.IsFalse(Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(f.External));
        Assert.AreEqual("media.mov", File.ReadAllText(f.External));
        Assert.HasCount(1, Directory.GetFiles(outcome.Folder, "media.mov", SearchOption.AllDirectories));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SharedPublicationGateChecksEveryDrpAndManifest(bool move)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var target = Path.Combine(f.Archive, "Group");
        var damaged = new List<string>();
        void Tamper(string phase)
        {
            if (phase != "Checking final archive manifest") return;
            foreach (var drp in Directory.GetFiles(target, "*.drp"))
            { damaged.Add(Path.GetFileName(drp)); File.AppendAllText(drp, "changed"); }
            File.AppendAllText(Path.Combine(target, ArchiveExecution.Manifest), "manifest changed");
        }
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects,
            f.Projects, f.Work, f.Archive, "", new("Group", "Ignored", false, false, false, move), Tamper, default, false));
        Assert.HasCount(3, damaged);
        foreach (var name in damaged) StringAssert.Contains(error.Message, name);
        StringAssert.Contains(error.Message, ArchiveExecution.Manifest);
        Assert.IsTrue(File.Exists(Path.Combine(target, ArchiveExecution.IncompleteMarker)));
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsEmpty(resolve.Removed);
    }

    [TestMethod]
    public async Task SharedMoveWithUnverifiedDependencyRetainsEveryProjectAndDeduplicatesFusionFiles()
    {
        using var f = new Fixture();
        var loader = Path.Combine(Path.GetDirectoryName(f.External)!, "load.png");
        File.WriteAllText(loader, "synthetic");
        var resolve = new FakeResolve(f) { DependencyWarning = true, FusionFile = loader };
        var result = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", false, false, false, true), null, default, false);
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsEmpty(resolve.Removed);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.HasCount(1, Directory.GetFiles(result.Folder, "load.png", SearchOption.AllDirectories));
        StringAssert.Contains(result.Warning!, "Plugin requires verification");
        Assert.IsTrue(ArchivedProjects.Scan(f.Archive).Projects.Single().HasUnverifiedDependencies);
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    [DataRow(false, true, true)]
    [DataRow(true, true, true)]
    public async Task CopyExportsEachProjectAndSharedFilesOnce(bool proxy, bool cache, bool optimized)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored for group", proxy, cache, optimized, false), null, default, false);
        Assert.IsFalse(outcome.SourceRemoved);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsEmpty(resolve.Removed);
        CollectionAssert.AreEqual(f.Projects.Select(p => p.Name).ToArray(), resolve.Exports.ToArray());
        Assert.HasCount(3, Directory.GetFiles(outcome.Folder, "*.drp", SearchOption.TopDirectoryOnly));
        Assert.AreEqual(1, Directory.GetFiles(outcome.Folder, "main.mov", SearchOption.AllDirectories).Count(p => p.Contains("Materials")));
        Assert.AreEqual(proxy, File.Exists(Path.Combine(outcome.Folder, "ProxyMedia", "main.mov")));
        Assert.AreEqual(cache, File.Exists(Path.Combine(outcome.Folder, "CacheClip", "render.dvcc")));
        Assert.AreEqual(optimized, File.Exists(Path.Combine(outcome.Folder, "CacheClip", "OptimizedMedia", "optimized.dvcc")));
        Assert.IsTrue(File.Exists(Path.Combine(outcome.Folder, "Documents", "contract.txt")));
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(outcome.Folder, ArchiveExecution.Manifest)));
        Assert.AreEqual(3, manifest.RootElement.GetProperty("Projects").GetArrayLength());
        foreach (var exported in manifest.RootElement.GetProperty("Projects").EnumerateArray())
            StringAssert.Contains(exported.GetProperty("ProjectFile").GetString()!, exported.GetProperty("ProjectName").GetString()!);
        Assert.IsFalse(File.Exists(Path.Combine(outcome.Folder, ArchiveExecution.IncompleteMarker)));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SharedExternalCacheCopiesUniqueIdChildrenOrWholeConfiguredTree(bool matchingIds)
    {
        using var f = new Fixture();
        var cache = Path.Combine(Path.GetDirectoryName(f.External)!, "ExternalCache");
        Directory.CreateDirectory(cache);
        foreach (var p in f.Projects)
        {
            var dir = Path.Combine(cache, matchingIds ? p.Id : p.Id + "-unmatched");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, p.Id + ".cache"), "data");
        }
        var other = Path.Combine(cache, "other-project.cache");
        File.WriteAllText(other, "external");
        var projects = f.Projects.Select(p => p with { OfflineCachePath = cache }).ToArray();
        var result = await new SharedArchiveExecution(new FakeResolve(f)).ExecuteAsync(projects, projects,
            f.Work, f.Archive, "", new("Group", "Ignored", false, true, false, true), null, default, false);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        Assert.IsFalse(Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(other));
        var files = Directory.GetFiles(result.Folder, "*", SearchOption.AllDirectories);
        Assert.AreEqual(matchingIds ? 0 : 1, files.Count(path => Path.GetFileName(path) == "other-project.cache"));
        foreach (var p in projects)
            Assert.AreEqual(1, files.Count(path => Path.GetFileName(path) == p.Id + ".cache"));
        Assert.HasCount(3, Directory.GetDirectories(cache));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnySelectedIncompleteMediaPoolStopsBeforeGroupSnapshot(bool move)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var projects = f.Projects.Select((p, i) => i == 1 ? p with { MediaPoolComplete = false } : p).ToArray();
        await Assert.ThrowsExactlyAsync<IOException>(() => new SharedArchiveExecution(resolve).ExecuteAsync(projects, projects,
            f.Work, f.Archive, "", new("Group", "Ignored", true, true, true, move), null, default, false));
        Assert.IsEmpty(resolve.Snapshots);
        Assert.IsEmpty(resolve.Removed);
        Assert.IsTrue(File.Exists(f.Media));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PartialMoveRetainsEntireWorkingFolder(bool includeHelpers)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var before = Directory.GetFiles(f.Root, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllText);
        var chosen = f.Projects.Take(2).ToArray();
        var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(chosen, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", includeHelpers, includeHelpers, includeHelpers, true), null, default, false);
        Assert.IsTrue(outcome.SourceRemoved, outcome.Warning);
        CollectionAssert.AreEqual(chosen.Select(p => p.Id).ToArray(), resolve.Removed.ToArray());
        Assert.HasCount(before.Count, Directory.GetFiles(f.Root, "*", SearchOption.AllDirectories));
        foreach (var entry in before) Assert.AreEqual(entry.Value, File.ReadAllText(entry.Key));
        StringAssert.Contains(outcome.Warning!, "working folder was retained");
    }

    [TestMethod]
    public async Task FullMoveRemovesWorkingFolderAfterAllExportsAndHashes()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", true, true, true, true), null, default, false);
        Assert.IsTrue(outcome.SourceRemoved, outcome.Warning);
        Assert.IsFalse(Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(f.External));
        Assert.HasCount(3, resolve.Removed);
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, false, true)]
    [DataRow(false, true, false)]
    [DataRow(false, true, true)]
    [DataRow(true, false, false)]
    [DataRow(true, false, true)]
    [DataRow(true, true, false)]
    public async Task FullMoveAllowsExplicitlyExcludedNamedHelperCategories(bool proxy, bool cache, bool optimized)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", proxy, cache, optimized, true), null, default, false);
        Assert.IsTrue(outcome.SourceRemoved, outcome.Warning);
        Assert.IsFalse(Directory.Exists(f.Root));
        Assert.AreEqual(proxy, File.Exists(Path.Combine(outcome.Folder, "ProxyMedia", Path.GetFileName(f.Proxy))));
        Assert.AreEqual(cache, File.Exists(Path.Combine(outcome.Folder, "CacheClip", "render.dvcc")));
        Assert.AreEqual(optimized, File.Exists(Path.Combine(outcome.Folder, "CacheClip", "OptimizedMedia", "optimized.dvcc")));
    }

    [TestMethod]
    public async Task NewFileBetweenSharedRemovalsRetainsRemainingProjects()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var added = Path.Combine(f.Root, "new-material.mov");
        var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
            new("Group", "Ignored", true, true, true, true), message =>
            {
                if (message == "Removing verified Resolve project 2/3") File.WriteAllText(added, "new");
            }, default, false);
        Assert.IsFalse(outcome.SourceRemoved);
        Assert.HasCount(1, resolve.Removed);
        Assert.IsTrue(File.Exists(added));
        Assert.IsTrue(Directory.Exists(f.Root));
        StringAssert.Contains(outcome.Warning!, "Recovery log");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SecondExportProblemNeverRemovesAnyOriginal(bool warning)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f) { FailSecond = !warning, WarnSecond = warning };
        if (warning)
        {
            var outcome = await new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
                new("Group", "Ignored", true, true, true, true), null, default, false);
            Assert.IsFalse(outcome.SourceRemoved);
        }
        else await Assert.ThrowsExactlyAsync<IOException>(() => new SharedArchiveExecution(resolve).ExecuteAsync(f.Projects, f.Projects, f.Work, f.Archive, "",
                new("Group", "Ignored", true, true, true, true), null, default, false));
        Assert.IsEmpty(resolve.Removed);
        Assert.IsTrue(Directory.Exists(f.Root));
    }
}