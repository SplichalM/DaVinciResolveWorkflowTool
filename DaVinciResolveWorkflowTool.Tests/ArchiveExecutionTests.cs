using System.IO.Compression;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public sealed class ArchiveExecutionTests
{
    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("archive-test-");
        public string Work => Path.Combine(temp.FullName, "work");
        public string Archive => Path.Combine(temp.FullName, "archive");
        public string Root => Path.Combine(Work, "source");
        public string External => Path.Combine(temp.FullName, "external", "other.mov");
        public string Media => Path.Combine(Root, "Materials", "main.mov");
        public string Proxy => Path.Combine(Root, "Proxy Media", "main.mov");
        public string Cache => Path.Combine(Root, "CacheClip", "render.cache");
        public string Optimized => Path.Combine(Root, "CacheClip", "OptimizedMedia", "optim.cache");
        public Fixture()
        {
            Directory.CreateDirectory(Archive);
            Put(Media, "main"); Put(External, "external"); Put(Proxy, "proxy"); Put(Cache, "cache"); Put(Optimized, "optimized");
            Put(Path.Combine(Root, "Documents", "contract.txt"), "contract");
            Directory.CreateDirectory(Path.Combine(Root, "Empty"));
        }
        public ProjectArchiverDataModel Project => new("Original project", "ID", [Root], 2, 1, 1, null)
        { MediaPoolPaths = [Media, External], MediaPoolComplete = true };
        public bool RetainFixture;
        public void Dispose() { if (!RetainFixture) temp.Delete(true); }
        public static void Put(string path, string value)
        { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, value); }
    }

    private sealed class FakeResolve(Fixture f) : IArchiveResolve
    {
        public bool FailRelink, FailRemove, AlterTarget, AlterSource;
        public bool Removed;
        public bool FailClose;
        public int CloseCalls;
        public Task CloseForMoveAsync(CancellationToken token)
        { CloseCalls++; if (FailClose) throw new IOException("Resolve still holds source files."); return Task.CompletedTask; }
        public Action? NativeCleanup;
        public string? ExportedName;
        public string? WrongExportName;
        public string? CleanupWarning;
        public Dictionary<string, string>? Linked;
        public Dictionary<string, string>? ManualLinked;
        public string[] ExtraMedia = [];
        public ResolveWorkingPaths? WorkingPaths;
        public ResolveFusionBinding[]? FusionBindings;
        public string[]? DependencyWarnings, SupplementalFiles;
        public Dictionary<string, string>? LinkedFusion;
        public Task<ResolveSnapshot> SnapshotAsync(string name, string id, string snapshot, CancellationToken token)
        { Drp(snapshot, name); return Task.FromResult(new ResolveSnapshot([f.Media, f.External, ..ExtraMedia], [f.Proxy], WorkingPaths: WorkingPaths, FusionBindings: FusionBindings, DependencyWarnings: DependencyWarnings, SupplementalFiles: SupplementalFiles)); }
        public Task<string?> RelinkAsync(string name, string id, string resolveName, string snapshot, string output,
            string cache, string proxy, string optimized, string gallery, Dictionary<string, string> media, Dictionary<string, string> proxies,
            bool includeProxy, ResolveClipBinding[]? clipBindings, ResolveFusionBinding[]? fusionBindings, Dictionary<string, string> fusion, Dictionary<string, string> manualMedia, Action? manualStarted, CancellationToken token)
        {
            if (FailRelink) throw new IOException("Relink failed");
            Assert.IsTrue(media.Values.All(File.Exists));
            Assert.IsTrue(manualMedia.All(p => media[p.Key] == p.Value));
            if (manualMedia.Count > 0) manualStarted?.Invoke();
            Assert.HasCount(includeProxy ? 1 : 0, proxies);
            ExportedName = resolveName;
            Linked = media;
            ManualLinked = manualMedia;
            LinkedFusion = fusion;
            Assert.IsTrue(fusion.Values.All(File.Exists));
            if (AlterTarget) File.WriteAllText(media[f.Media], "altered");
            if (AlterSource) Fixture.Put(Path.Combine(f.Root, "Documents", "new.txt"), "new file");
            Drp(output, WrongExportName ?? resolveName);
            return Task.FromResult(CleanupWarning);
        }
        public Task RemoveIsolatedAsync(string name, string id, string scratch, string? expectedDatabaseHash, CancellationToken token)
        {
            Assert.IsTrue(Directory.Exists(f.Root));
            Assert.IsTrue(File.Exists(Path.Combine(f.Archive, "Moved", "project.drp")));
            Assert.IsTrue(File.Exists(Path.Combine(f.Archive, "Moved", ".archive-checksums.json")));
            if (FailRemove) throw new IOException("Remove failed");
            Removed = true;
            NativeCleanup?.Invoke();
            return Task.CompletedTask;
        }
        private static void Drp(string path, string name)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            using var entry = new StreamWriter(zip.CreateEntry("project.xml").Open());
            entry.Write("<SM_Project><ProjectName>" + System.Security.SecurityElement.Escape(name) + "</ProjectName><ListMgt::LmPowerNodeList/></SM_Project>");
        }
    }

    internal static void CreateJunction(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            Arguments = string.Concat("/d /c mklink /J ", (char)34, link, (char)34, " ", (char)34, target, (char)34),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, process.StandardError.ReadToEnd());
    }

    [TestMethod]
    public void SnapshotDatabaseProofDoesNotAdoptChangesAfterExport()
    {
        using var f = new Fixture();
        var db = Path.Combine(f.Root, "Project.db");
        Fixture.Put(db, "version A");
        var first = ArchiveFileTransfer.Hash(db, default);
        var proof = new ResolveSnapshotSourceProof(first.ToLowerInvariant(), first, first);
        Fixture.Put(db, "version B"); // after snapshot bridge returns, before source inventory
        var expected = ArchiveMoveSafety.SnapshotDatabaseHash(db, proof);
        Assert.AreEqual(first, expected);
        Assert.ThrowsExactly<IOException>(() => ArchiveMoveSafety.RequireDatabase(db, expected, default));
        Assert.IsTrue(File.Exists(db));
    }

    [TestMethod]
    public void MissingOrUnstableSnapshotProofNeverAuthorizesMove()
    {
        using var f = new Fixture();
        var db = Path.Combine(f.Root, "Project.db");
        Fixture.Put(db, "version A");
        var a = ArchiveFileTransfer.Hash(db, default);
        var b = new string('B', 64);
        foreach (var proof in new ResolveSnapshotSourceProof?[] { null, new(a, b, b), new(a, a, b), new(a, a, null), new("bad", "bad", "bad") })
        {
            var receipts = new List<ArchiveChecksumReceipt>();
            var expected = ArchiveMoveSafety.SnapshotDatabaseHash(db, proof, receipts.Add);
            Assert.IsNull(expected);
            Assert.HasCount(2, receipts);
            Assert.IsFalse(receipts[1].Verified);
            Assert.ThrowsExactly<IOException>(() => ArchiveMoveSafety.RequireDatabase(db, expected, default));
        }
        Assert.AreEqual(a, ArchiveMoveSafety.SnapshotDatabaseHash(db, new(a, a, a)));
        ArchiveMoveSafety.RequireDatabase(db, a, default);
    }

    [TestMethod]
    public void SpaceBudgetUsesAvailableCapacityOnBothVolumesAndReportsMissingBytes()
    {
        const long gb = 1073741824;
        DiskCapacity Read(string p) => new(100 * gb, (p == "archive" ? 5 : 20) * gb, 0, false, false)
            { VolumeName = p == "archive" ? "F:" : "C:" };
        var error = Assert.ThrowsExactly<ArchiveSpaceException>(() =>
            ArchiveSpace.RequireCombined("archive", 7 * gb, "scratch", gb, Read));
        StringAssert.Contains(error.Message, "F:");
        StringAssert.Contains(error.Message, "Missing: " + MediaInventory.FormatUpper(3 * gb + ArchiveSpace.Reserve));
        DiskCapacity Shared(string _) => new(100 * gb, 5 * gb, 0, false, false) { VolumeName = "F:" };
        Assert.ThrowsExactly<ArchiveSpaceException>(() =>
            ArchiveSpace.RequireCombined("archive", 3 * gb, "scratch", gb, Shared));
    }

    [TestMethod]
    public async Task CapacityFailureLeavesSourceAndReportsOnlyFailedStep()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        using var run = new ArchiveProgressJournal(Path.Combine(f.Archive, "capacity-test.db"));
        run.Begin("synthetic", 1, false);
        run.Start("Library"); run.Done("Library"); run.Start("Selection"); run.Done("Selection");
        DiskCapacity Read(string path) => new(1000000000, path == f.Archive ? 2 : 900000000, 0, false, false)
            { VolumeName = path == f.Archive ? "F:" : "C:" };
        var ex = await Assert.ThrowsExactlyAsync<ArchiveSpaceException>(() => new ArchiveExecution(resolve, Read).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Archive", "Name", false, false, false, false), null, default, false, run));
        StringAssert.Contains(ex.Message, "Insufficient disk space on F:");
        var result = run.ReadProgress().AsResult(ex.Message);
        var capacity = result.Steps.Single(s => s.Key == "Capacity");
        Assert.IsTrue(capacity.Warning);
        StringAssert.Contains(capacity.ResultDetail!, "Missing:");
        var copy = result.Steps.Single(s => s.Key == "CopyFiles");
        Assert.AreEqual("Incomplete", copy.State);
        Assert.IsFalse(copy.Warning); Assert.IsFalse(copy.Complete);
        Assert.IsTrue(run.CanResumeCurrent());
        Assert.IsFalse(Directory.Exists(Path.Combine(f.Archive, "Archive")));
        Assert.IsTrue(File.Exists(f.Media)); Assert.IsFalse(resolve.Removed);
    }

    [TestMethod]
    public async Task DiskFullDuringCopyResumesVerifiedPrefixWithoutOverwriting()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var original = Enumerable.Range(0, 3 * 1024 * 1024).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(f.Media, original);
        var path = Path.Combine(f.Archive, "disk-full-test.db");
        var options = new ArchiveOptions("Resume", "Name", false, false, false, false);
        using (var first = new ArchiveProgressJournal(path))
        {
            first.Begin("synthetic", 1, false);
            first.Start("Library"); first.Done("Library"); first.Start("Selection"); first.Done("Selection");
            var ex = await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(
                f.Project, f.Work, f.Archive, "", options, phase =>
                {
                    if (phase == "Copying - 33%")
                        throw new IOException("Synthetic disk full", unchecked((int)0x80070070));
                }, default, false, first));
            StringAssert.Contains(ex.Message, "Insufficient disk space");
            Assert.IsTrue(first.CanResumeCurrent());
            var result = first.ReadProgress().AsResult(ex.Message);
            Assert.AreEqual("Failed", result.Steps.Single(s => s.Key == "CopyFiles").State);
            Assert.IsFalse(result.Steps.Single(s => s.Key == "VerifyCopiedFiles").Warning);
            first.PrepareResult(false, ex.Message);
            first.Finish(false, ex.Message);
        }
        using var second = new ArchiveProgressJournal(path);
        var recovery = second.Recover()!;
        Assert.IsFalse(recovery.Unsafe);
        var partial = Path.Combine(recovery.Staging!, "Materials", "main.mov");
        long prefix = new FileInfo(partial).Length;
        Assert.IsTrue(prefix > 0 && prefix < original.Length);
        CollectionAssert.AreEqual(original.Take((int)prefix).ToArray(), File.ReadAllBytes(partial));
        second.Begin("synthetic", 1, false, recovery, resume: true);
        second.Start("Library"); second.Done("Library"); second.Start("Selection"); second.Done("Selection");
        var outcome = await new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            options, null, default, false, second);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(Path.Combine(outcome.Folder, "Materials", "main.mov")));
        CollectionAssert.AreEqual(original, File.ReadAllBytes(f.Media));
        Assert.IsFalse(outcome.SourceRemoved);
        second.Finish(true, null);
    }

    [TestMethod]
    public void PortableProjectAndGeneratedFileNamesUseUnderscores()
    {
        Assert.AreEqual("My_Project_", ArchiveFileTransfer.Name("My:Project?"));
        Assert.AreEqual("_CON", ArchiveFileTransfer.Name("CON"));
        Assert.AreEqual("_LPT1.txt", ArchiveNames.Component("LPT1.txt", true));
        Assert.AreEqual("_COM\u00b9.txt", ArchiveNames.Component("COM\u00b9.txt", true));
        Assert.AreEqual("name__", ArchiveFileTransfer.Name("name. "));
        using var f = new Fixture();
        Fixture.Put(Path.Combine(f.Archive, "PROJECT.DRP"), "unrelated");
        Assert.AreEqual("project_1.drp", ArchiveNames.Available(f.Archive, "project.drp", true));
    }

    [TestMethod]
    public void CollisionFoldersPreserveExactBasenamesAndDoNotMergeUserFolders()
    {
        var names = new ArchiveNames();
        names.ReserveOriginalNames("External Media", ["Clip.mov", "clip.mov", "files_with_same_name"]);
        Assert.AreEqual(Path.Combine("External Media", "Clip.mov"), names.File(Path.Combine("External Media", "Clip.mov")));
        Assert.AreEqual(Path.Combine("External Media", "files_with_same_name_1", "clip.mov"), names.File(Path.Combine("External Media", "clip.mov")));
        Assert.AreEqual(Path.Combine("External Media", "files_with_same_name_2", "CLIP.mov"), names.File(Path.Combine("External Media", "CLIP.mov")));
        Assert.AreEqual(Path.Combine("External Media", "files_with_same_name"), names.Directory(Path.Combine("External Media", "files_with_same_name")));
        Assert.AreEqual(Path.Combine("External Media", "caf\u00e9.mov"), names.File(Path.Combine("External Media", "caf\u00e9.mov")));
        var target = names.File(Path.Combine("External Media", "cafe\u0301.mov"));
        Assert.AreEqual("cafe\u0301.mov", Path.GetFileName(target));
        Assert.AreNotEqual(Path.GetDirectoryName(Path.Combine("External Media", "caf\u00e9.mov")), Path.GetDirectoryName(target));
    }

    [TestMethod]
    public void InternalAndResolveManagedCollisionFailsRatherThanRelocating()
    {
        foreach (var category in new[] { "Materials", "CacheClip", "Proxy Media", "Optimized Media", "Capture", "Gallery", "Media" })
        {
            var names = new ArchiveNames();
            Assert.AreEqual(Path.Combine(category, "first.mov"), names.File(Path.Combine(category, "first.mov"), true));
            Assert.ThrowsExactly<IOException>(() => names.File(Path.Combine(category, "FIRST.mov"), true));
        }
    }

    [TestMethod]
    public async Task ExternalMaterialsAreSeparateAndRelinkedEvenWhenBasenamesMatch()
    {
        using var f = new Fixture();
        var other = Path.Combine(f.Work, "outside", "other.mov");
        Fixture.Put(other, "second external");
        var occupied = Path.Combine(f.Root, "External Media", "existing.txt");
        Fixture.Put(occupied, "existing user file");
        var resolve = new FakeResolve(f) { ExtraMedia = [other] };
        using var run = new ArchiveProgressJournal(Path.Combine(f.Archive, "manual-progress.db"));
        run.Begin("synthetic", 1, false);
        run.Start("Library"); run.Done("Library"); run.Start("Selection"); run.Done("Selection");
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("CON", "Original project", false, false, false, false), null, default, false, run);
        var manual = run.ReadProgress().Steps.Single(s => s.Key == "ManualRelink");
        Assert.IsTrue(manual.Complete);
        Assert.AreEqual(2L, manual.Current);
        Assert.AreEqual(2L, manual.Target);
        Assert.HasCount(2, resolve.ManualLinked!);
        Assert.AreEqual("_CON", Path.GetFileName(result.Folder));
        Assert.AreEqual("existing user file", File.ReadAllText(Path.Combine(result.Folder, "External Media", "existing.txt")));
        var firstTarget = resolve.Linked![f.External];
        var secondTarget = resolve.Linked![other];
        Assert.AreNotEqual(firstTarget, secondTarget);
        Assert.AreEqual("other.mov", Path.GetFileName(firstTarget));
        Assert.AreEqual("other.mov", Path.GetFileName(secondTarget));
        StringAssert.StartsWith(firstTarget, Path.Combine(result.Folder, "External Media_1"));
        StringAssert.StartsWith(secondTarget, Path.Combine(result.Folder, "External Media_1"));
        Assert.AreEqual("external", File.ReadAllText(firstTarget));
        Assert.AreEqual("second external", File.ReadAllText(secondTarget));
        Assert.AreEqual("external", File.ReadAllText(f.External));
        Assert.IsFalse(resolve.Removed);
    }

    [TestMethod]
    public async Task CaseDistinctExternalFilesOnCaseSensitiveFilesystemRetainBothNamesAndContents()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var variant = Path.Combine(Path.GetDirectoryName(f.External)!, "OTHER.mov");
        Fixture.Put(variant, "different");
        if (File.ReadAllText(f.External) != "external") return; // host uses case-insensitive filesystem
        var resolve = new FakeResolve(f) { ExtraMedia = [variant] };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Copied", "Original project", false, false, false, false), null, default, false);
        var a = resolve.Linked![f.External]; var b = resolve.Linked![variant];
        Assert.AreEqual("other.mov", Path.GetFileName(a));
        Assert.AreEqual("OTHER.mov", Path.GetFileName(b));
        Assert.AreNotEqual(Path.GetDirectoryName(a), Path.GetDirectoryName(b));
        Assert.AreEqual("external", File.ReadAllText(a)); Assert.AreEqual("different", File.ReadAllText(b));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, ArchiveExecution.Manifest)));
    }

    [TestMethod]
    public void ArchiveHeaderUsesResolveNamesAndFullProjectAndDestinationPaths()
    {
        using var f = new Fixture();
        var header = DaVinciResolveWorkflowTool.ViewModels.ProjectArchiverViewModel.ArchiveHeader(
            [f.Project, f.Project with { Name = "Second Resolve project" }], f.Archive, "Renamed archive folder");
        Assert.AreEqual("Original project, Second Resolve project", header.Names);
        Assert.AreEqual(Path.GetFullPath(f.Root), header.ProjectFolder);
        Assert.AreEqual(Path.Combine(f.Archive, "Renamed archive folder"), header.ArchiveFolder);
    }

    [TestMethod]
    public async Task ResultReportContainsActualVerifiedHashesAndCanBeExportedTwice()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f) { WrongExportName = "Actual title" };
        using var run = new ArchiveProgressJournal(Path.Combine(f.Archive, "test-report.db"));
        run.Begin("""{"project":"Synthetic","move":false}""", 1, false);
        run.Start("Library"); run.Done("Library"); run.Start("Selection"); run.Done("Selection");
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Requested title", false, false, false, false), null, default, false, run);
        var progress = run.ReadProgress().AsResult(result.NameWarning);
        run.PrepareResult(true, result.NameWarning);
        Assert.IsTrue(progress.CompletedPercent < 100);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var stream = new MemoryStream();
            run.ExportReport(stream, progress, result.NameWarning, true);
            using var doc = System.Text.Json.JsonDocument.Parse(stream.ToArray());
            var root = doc.RootElement;
            Assert.IsTrue(root.GetProperty("archiveCompleted").GetBoolean());
            Assert.AreEqual(100, root.GetProperty("completedPercent").GetInt32() + root.GetProperty("incompletePercent").GetInt32());
            Assert.HasCount(23, root.GetProperty("steps").EnumerateArray().ToArray());
            var name = root.GetProperty("steps").EnumerateArray().Single(x => x.GetProperty("key").GetString() == "VerifyProjectNames");
            StringAssert.Contains(name.GetProperty("detail").GetString()!, "Actual title");
            Assert.AreEqual("Warning", name.GetProperty("state").GetString());
            var checks = root.GetProperty("checksumVerifications").EnumerateArray().ToArray();
            Assert.IsTrue(checks.Any(x => x.GetProperty("stage").GetString() == "Publish" &&
                x.GetProperty("path").GetString()!.EndsWith("project.drp") && x.GetProperty("verified").GetBoolean()));
            var copied = checks.First(x => x.GetProperty("stage").GetString() == "VerifyCopiedFiles");
            Assert.AreEqual(copied.GetProperty("expectedSha256").GetString(), copied.GetProperty("actualSha256").GetString());
            Assert.IsTrue(copied.GetProperty("verified").GetBoolean());
        }
        run.Finish(true, null);
        Assert.IsNull(run.Recover());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WrongExportNameReportsActualNameAndCompletesVerifiedArchive(bool move)
    {
        if (move && !OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var resolve = new FakeResolve(f) { WrongExportName = "not the selected name" };
        using var run = new ArchiveProgressJournal(Path.Combine(f.Archive, "test-progress.db"));
        run.Begin("synthetic", 1, move);
        run.Start("Library"); run.Done("Library"); run.Start("Selection"); run.Done("Selection");
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Moved", "Correct & name", false, false, false, move), null, default, false, run);
        StringAssert.Contains(result.NameWarning!, "Correct & name");
        StringAssert.Contains(result.NameWarning!, "not the selected name");
        Assert.AreEqual(move, resolve.Removed);
        Assert.AreEqual(!move, File.Exists(f.Media));
        Assert.IsFalse(File.Exists(Path.Combine(result.Folder, ArchiveExecution.IncompleteMarker)));
        var step = run.ReadProgress().Steps.Single(s => s.Key == "VerifyProjectNames");
        Assert.IsTrue(step.Warning);
        Assert.IsFalse(step.Complete);
        Assert.AreEqual(0L, step.Current);
        Assert.AreEqual(1L, step.Target);
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Folder, ArchiveExecution.Manifest)));
        Assert.AreEqual("not the selected name", manifest.RootElement.GetProperty("ProjectName").GetString());
        run.Finish(true, null);
    }

    [TestMethod]
    public void LiveProgressUsesKnownAndUnknownTargetsWithoutClaimingEarlyCompletion()
    {
        var initial = ArchiveProgressJournal.InitialProgress(3, false);
        Assert.HasCount(23, initial.Steps);
        Assert.AreEqual(0, initial.Percent);
        Assert.AreEqual("0 / 3", initial.Steps.Single(s => s.Key == "Snapshots").Counter);
        Assert.AreEqual("0 / -", initial.Steps.Single(s => s.Key == "CopyFiles").Counter);
        Assert.AreEqual("Skipped", initial.Steps.Single(s => s.Key == "RemoveProjects").Counter);
        using var f = new Fixture();
        using var journal = new ArchiveProgressJournal(Path.Combine(f.Archive, "test-progress.db"));
        var updates = new List<ArchiveRunProgress>();
        journal.ProgressChanged = updates.Add;
        journal.Begin("synthetic", 3, false);
        journal.Start("Library"); journal.Done("Library");
        journal.Start("Snapshots"); journal.Advance("Snapshots");
        var snapshot = updates.Last();
        Assert.AreEqual("1 / 3", snapshot.Steps.Single(s => s.Key == "Snapshots").Counter);
        Assert.IsTrue(snapshot.Steps.Single(s => s.Key == "Library").Complete);
        Assert.IsTrue(snapshot.Steps.Single(s => s.Key == "Snapshots").Running);
        Assert.IsTrue(snapshot.Percent > 0 && snapshot.Percent < 100);
    }

    [TestMethod]
    public async Task CancelWhileCopyingFinishesCurrentFileAndRecordsOnlyThatFile()
    {
        using var f = new Fixture();
        var firstFile = Path.Combine(f.Root, "000-first.bin");
        File.WriteAllBytes(firstFile, new byte[3 * 1024 * 1024]);
        using var cancel = new CancellationTokenSource();
        using var journal = new ArchiveProgressJournal(Path.Combine(f.Archive, "test-progress.db"));
        journal.Begin("synthetic", 1, false);
        journal.Start("Library"); journal.Done("Library");
        journal.Start("Selection"); journal.Done("Selection");
        var resolve = new FakeResolve(f);
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Moved", "Original project", false, false, false, false),
            phase => { if (phase.StartsWith("Copying - ", StringComparison.Ordinal)) cancel.Cancel(); }, cancel.Token, false, journal));
        var copyStep = journal.ReadProgress().Steps.Single(s => s.Key == "CopyFiles");
        Assert.AreEqual(1L, copyStep.Current);
        Assert.IsNull(resolve.Linked);
        Assert.IsFalse(resolve.Removed);
        var staging = Directory.GetDirectories(f.Archive, ".archive-*").Single();
        var copied = Path.Combine(staging, "000-first.bin");
        Assert.AreEqual(new FileInfo(firstFile).Length, new FileInfo(copied).Length);
        Assert.AreEqual(ArchiveFileTransfer.Hash(firstFile, default), ArchiveFileTransfer.Hash(copied, default));
        Assert.IsFalse(File.Exists(Path.Combine(staging, "Materials", "main.mov")));
        Assert.IsTrue(File.Exists(f.Media));
        Assert.IsTrue(File.Exists(Path.Combine(staging, ArchiveExecution.IncompleteMarker)));
    }

    [TestMethod]
    public async Task UserCancellationDoesNotKillNativeHelperBeforeItsResult()
    {
        using var cancel = new CancellationTokenSource();
        var info = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("powershell.exe")
            : new System.Diagnostics.ProcessStartInfo("/bin/sh");
        info.UseShellExecute = false; info.CreateNoWindow = true;
        info.RedirectStandardInput = true; info.RedirectStandardOutput = true; info.RedirectStandardError = true;
        if (OperatingSystem.IsWindows())
        {
            info.ArgumentList.Add("-NoProfile"); info.ArgumentList.Add("-NonInteractive"); info.ArgumentList.Add("-Command");
            info.ArgumentList.Add("$null = [Console]::ReadLine(); Write-Output 'ARCHIVE_PROGRESS:ManualRelink'; Start-Sleep -Milliseconds 250; Write-Output 'ARCHIVE_RESULT:finished'");
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("read request; printf 'ARCHIVE_PROGRESS:ManualRelink\\n'; sleep 0.25; printf 'ARCHIVE_RESULT:finished\\n'");
        }
        var (output, _) = await ResolveAdapter.RunProcessAsync(info, "synthetic", cancel.Token, cancel.Cancel, TimeSpan.FromSeconds(60));
        Assert.IsTrue(cancel.IsCancellationRequested);
        StringAssert.Contains(output, "ARCHIVE_RESULT:finished");
        // Pre-cancelled work never launches another process, even with an invalid executable.
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => ResolveAdapter.RunProcessAsync(
            new System.Diagnostics.ProcessStartInfo("does-not-exist"), "", cancel.Token, null, TimeSpan.FromSeconds(1)));
    }

    [TestMethod]
    public async Task StartupContinueReconstructsSavedOptionsAndResumesVerifiedFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var library = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(f.Work)!, "library")).FullName;
        var oldProject = f.Project with { ProjectFileFolder = library };
        var options = new ArchiveOptions("Saved archive", "Saved new name", false, false, false, false);
        var signature = System.Text.Json.JsonSerializer.Serialize(new
        {
            Work = f.Work, Library = library, Archive = f.Archive, Options = options,
            Projects = new[] { new { oldProject.Id, oldProject.Name, oldProject.ProjectFileFolder, oldProject.Roots } }, Group = Array.Empty<string>()
        });
        var journalPath = Path.Combine(Path.GetDirectoryName(f.Work)!, "progress.db");
        using var cancel = new CancellationTokenSource();
        var resolve = new FakeResolve(f) { WorkingPaths = new ResolveWorkingPaths(Path.Combine(f.Root, "CacheClip"), Path.Combine(f.Root, "Gallery"), null, null, true) };
        using (var journal = new ArchiveProgressJournal(journalPath, () => []))
        {
            journal.Begin(signature, 1, false);
            journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new ArchiveExecution(resolve).ExecuteAsync(oldProject,
                f.Work, f.Archive, library, options, phase => { if (phase == "Verifying SHA-256 checksums") cancel.Cancel(); }, cancel.Token, true, journal));
        }
        var staging = Directory.GetDirectories(f.Archive, ".archive-*").Single();
        var copiedBefore = PhysicalPathSafety.Identity(Path.Combine(staging, "Materials", "main.mov"));
        var settings = new DaVinciResolveWorkflowTool.Features.Settings.Services.SettingsService(new DaVinciResolveWorkflowTool.Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(Path.GetDirectoryName(f.Work)!, "settings.db")))
            { ProjectFolder = f.Work, ArchiveFolder = f.Archive, ResolveProjectFilesFolder = library };
        var model = new DaVinciResolveWorkflowTool.ViewModels.ProjectArchiverViewModel(settings)
        {
            JournalFactory = () => new ArchiveProgressJournal(journalPath, () => []),
            RecoveryCatalog = (_, _) => [oldProject], ArchiveResolveFactory = (_, _) => resolve,
            PrepareArchiveLibrary = (_, _, _) => Task.FromResult(true)
        };
        await model.EnterArchiverAsync(() => true);
        Assert.IsTrue(model.CanResumeStartup);
        await model.ResumeStartupAsync(null, error => throw new AssertFailedException(error));
        Assert.IsTrue(model.ArchiveResultVisible);
        Assert.AreEqual(100, model.ArchiveCompletedPercent);
        Assert.AreEqual("Saved new name", resolve.ExportedName);
        var result = Path.Combine(f.Archive, "Saved archive");
        Assert.AreEqual(copiedBefore, PhysicalPathSafety.Identity(Path.Combine(result, "Materials", "main.mov")));
        Assert.IsTrue(File.Exists(f.Media)); Assert.IsFalse(resolve.Removed);
        var reportFile = Path.Combine(result, ArchiveResultFile.Name);
        Assert.IsTrue(File.Exists(reportFile));
        Assert.IsFalse(File.Exists(Path.Combine(result, ArchiveExecution.Manifest)));
        var storedReport = ArchiveResultFile.Read(result, includeBytes: true);
        Assert.AreEqual(2, storedReport.SchemaVersion);
        Assert.IsNotNull(storedReport.EmbeddedManifest);
        using (var liveExport = new MemoryStream())
        {
            await model.ExportArchiveResultAsync(liveExport);
            CollectionAssert.AreEqual(storedReport.Bytes!, liveExport.ToArray());
        }
        var archived = ArchivedProjects.Scan(f.Archive).Projects.Single();
        Assert.IsTrue(archived.ArchiveResultAvailable);
        Assert.IsFalse(archived.ExternalArchive);
        Assert.IsFalse(archived.ArchiveIncomplete);
        Assert.AreEqual("Saved new name", archived.ArchivedResolveName);
        Assert.AreEqual(string.Empty, archived.CardFolderLabel);
        byte[] reportBytes = File.ReadAllBytes(reportFile);
        model.CloseArchiveResult();
        using (var next = new ArchiveProgressJournal(journalPath, () => []))
        {
            Assert.IsNull(next.Recover(prepare: false));
            next.Begin("another project", 1, false);
            next.AcknowledgeEndedArchive();
        }
        model.ToggleDetails(archived);
        await model.OpenArchivedResultAsync(archived);
        Assert.IsTrue(model.ArchiveResultVisible);
        Assert.IsTrue(model.CanExportArchiveResult);
        Assert.IsFalse(model.ShowResumeArchive);
        using var export = new MemoryStream(); await model.ExportArchiveResultAsync(export);
        CollectionAssert.AreEqual(reportBytes, export.ToArray());
        model.CloseArchiveResult();
        model.Dispose();
        // Missing original result stays visible as an external archive. New-catalog checks never write to it.
        var externalFolder = Directory.CreateDirectory(Path.Combine(f.Archive, "External fixture")).FullName;
        File.WriteAllText(Path.Combine(externalFolder, "document.txt"), "old file");
        var external = ArchivedProjects.Scan(f.Archive).Projects.Single(p => p.Name == "External fixture");
        Assert.AreEqual("External Archive", external.CardFolderLabel);
        Assert.IsTrue(external.ArchiveCardWarning);
        Assert.AreEqual("Not archived with Workflow Tool", external.ArchiveDetailNotice);
        Assert.AreEqual("old file", File.ReadAllText(Path.Combine(externalFolder, "document.txt")));
        File.WriteAllText(Path.Combine(result, "Materials", "main.mov"), "changed length");
        var damaged = ArchivedProjects.Scan(f.Archive).Projects.Single(p => p.Name == "Saved archive");
        Assert.IsTrue(damaged.ArchiveIncomplete);
        Assert.IsTrue(damaged.ArchiveResultAvailable);
        Assert.AreEqual("Incomplete Archive", damaged.CardFolderLabel);
        File.WriteAllText(reportFile, "broken JSON");
        var brokenReport = ArchivedProjects.Scan(f.Archive).Projects.Single(p => p.Name == "Saved archive");
        Assert.IsTrue(brokenReport.ArchiveIncomplete);
        Assert.IsFalse(brokenReport.ArchiveResultAvailable);
        Assert.IsFalse(brokenReport.ExternalArchive);
    }

    [TestMethod]
    public async Task RecoveryAfterPlacementReusesOnlyVerifiedPhysicalDestination()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        var options = new ArchiveOptions("Moved", "Original project", false, false, false, false);
        var resolve = new FakeResolve(f);
        using var cancel = new CancellationTokenSource();
        using (var journal = new ArchiveProgressJournal(db, () => []))
        {
            journal.Begin("synthetic", 1, false);
            journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
            journal.ProgressChanged = progress => { if (progress.Steps.Single(s => s.Key == "PlaceArchive").Complete) cancel.Cancel(); };
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
                f.Work, f.Archive, "", options, null, cancel.Token, false, journal));
        }
        var final = Path.Combine(f.Archive, "Moved");
        var before = PhysicalPathSafety.Identity(Path.Combine(final, "Materials", "main.mov"));
        using var next = new ArchiveProgressJournal(db, () => []);
        var prior = next.Recover()!;
        Assert.IsFalse(prior.Unsafe);
        Assert.AreEqual(final, prior.Staging);
        next.Begin("synthetic", 1, false, prior, resume: true);
        next.Start("Library"); next.Done("Library"); next.Start("Selection"); next.Done("Selection");
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "", options, null, default, false, next);
        Assert.AreEqual(final, result.Folder);
        Assert.AreEqual(before, PhysicalPathSafety.Identity(Path.Combine(final, "Materials", "main.mov")));
        Assert.IsFalse(File.Exists(Path.Combine(final, ArchiveExecution.IncompleteMarker)));
        Assert.IsTrue(File.Exists(f.Media)); Assert.IsFalse(resolve.Removed);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PublishedIncompleteMoveCanRebuildWithoutRecopyingAndSaveNewReport(bool interruptAfterRetention)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        var options = new ArchiveOptions("Moved", "Original project", false, false, false, true);
        var signature = System.Text.Json.JsonSerializer.Serialize(new { Archive = f.Archive });
        var resolve = new FakeResolve(f) { DependencyWarnings = ["Color plugin requires target installation: Timeline/clip / OFX: Color Space Transform"] };
        using (var journal = new ArchiveProgressJournal(db, () => []))
        {
            journal.Begin(signature, 1, true);
            journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
            var first = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "", options, null, default, false, journal);
            Assert.IsFalse(first.SourceRemoved);
            Assert.IsFalse(File.Exists(Path.Combine(first.Folder, ArchiveExecution.IncompleteMarker)));
            var result = journal.ReadProgress().AsResult(first.Warning);
            journal.PrepareResult(false, first.Warning);
            Assert.IsTrue(journal.PersistArchiveResult(result, first.Warning, false, allowStaging: false));
        }
        var final = Path.Combine(f.Archive, "Moved");
        var media = Path.Combine(final, "Materials", "main.mov");
        var before = PhysicalPathSafety.Read(media).Identity;
        var originalResult = ArchiveResultFile.Read(final);
        Assert.IsNotNull(originalResult.EmbeddedManifest);
        Assert.IsFalse(originalResult.Completed);
        if (interruptAfterRetention)
        {
            using var interrupted = new ArchiveProgressJournal(db, () => []);
            var published = interrupted.Recover()!;
            Assert.IsTrue(published.PublishedRebuild);
            interrupted.Begin(signature, 1, true, published, resume: true);
            interrupted.Paths(staging: final, destination: final, stagingIdentity: PhysicalPathSafety.Identity(final));
            var plan = ArchiveFileTransfer.Build(f.Project, f.Work, f.Archive, options, [f.Media, f.External], [f.Proxy], default,
                verifiedExistingDestination: interrupted.VerifiedExistingDestination(f.Archive));
            Assert.AreEqual(final, interrupted.VerifiedResumeRoot(plan, f.Archive));
            interrupted.PreparePublishedResumeMarker(final);
            interrupted.Start("PlaceArchive"); interrupted.Done("PlaceArchive");
            interrupted.RetainPreviousRelinkExport(f.Archive, default);
            Assert.IsFalse(File.Exists(Path.Combine(final, "project.drp")));
            Assert.IsFalse(File.Exists(Path.Combine(final, ArchiveResultFile.Name)));
            interrupted.PrepareResult(false, "Interrupted between export retention and relink");
        }
        if (interruptAfterRetention)
        {
            using var second = new ArchiveProgressJournal(db, () => []);
            var retry = second.Recover()!;
            Assert.IsTrue(retry.PublishedRebuild);
            Assert.IsNotNull(retry.RetainedBackup);
            second.Begin(signature, 1, true, retry, resume: true);
            second.PrepareResult(false, "Interrupted again before planning");
        }
        using var next = new ArchiveProgressJournal(db, () => []);
        var prior = next.Recover()!;
        Assert.IsFalse(prior.Unsafe);
        Assert.IsTrue(prior.PublishedRebuild);
        next.Begin(signature, 1, true, prior, resume: true);
        next.Start("Library"); next.Done("Library"); next.Start("Selection"); next.Done("Selection");
        resolve.DependencyWarnings = [];
        var done = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "", options, null, default, false, next);
        Assert.IsTrue(done.SourceRemoved, done.Warning);
        Assert.AreEqual(before, PhysicalPathSafety.Read(media).Identity);
        Assert.IsFalse(File.Exists(Path.Combine(final, ArchiveExecution.IncompleteMarker)));
        var progress = next.ReadProgress().AsResult(done.Warning);
        next.PrepareResult(true, "Archive verified. Original moved.");
        Assert.IsTrue(next.PersistArchiveResult(progress, "Archive verified. Original moved.", true, false));
        var completed = ArchiveResultFile.Read(final);
        Assert.IsTrue(completed.Completed);
        Assert.AreEqual(100, completed.Progress.CompletedPercent);
        Assert.AreNotEqual(originalResult.RunId, completed.RunId);
        var backup = Directory.GetDirectories(f.Archive, ".archive-relink-backup-*").Single();
        Assert.IsTrue(File.Exists(Path.Combine(backup, "project.drp")));
        Assert.IsTrue(File.Exists(Path.Combine(backup, ArchiveResultFile.Name)));
    }

    [TestMethod]
    [DataRow(5)]
    [DataRow(32)]
    [DataRow(33)]
    public async Task IsolationRetriesTransientWindowsRenameErrors(int code)
    {
        using var f = new Fixture();
        var target = Path.Combine(f.Work, ".archive-moved-" + Guid.NewGuid().ToString("N"));
        var state = ArchiveExecution.SourceState(f.Root, default);
        var identity = PhysicalPathSafety.Identity(f.Root);
        int attempts = 0, waits = 0;
        var updates = new List<string>();
        var events = new List<string>();
        await ArchiveMoveSafety.IsolateSourceAsync(f.Root, target, state, identity, default,
            updates.Add, events.Add, move: (source, destination) =>
            {
                if (++attempts <= 2)
                {
                    if (code == 5) throw new UnauthorizedAccessException("Source is still locked.");
                    throw new IOException("Source is still locked.", unchecked((int)(0x80070000u | (uint)code)));
                }
                Directory.Move(source, destination);
            },
            wait: _ => { waits++; return Task.CompletedTask; });
        Assert.AreEqual(3, attempts);
        Assert.AreEqual(2, waits);
        Assert.HasCount(2, updates);
        CollectionAssert.AreEqual(updates, events);
        Assert.IsFalse(Directory.Exists(f.Root));
        Assert.AreEqual("main", File.ReadAllText(Path.Combine(target, "Materials", "main.mov")));
        PhysicalPathSafety.Require(target, identity);
    }

    [TestMethod]
    [DataRow("changed")]
    [DataRow("occupied")]
    [DataRow("ambiguous")]
    [DataRow("replaced")]
    public async Task IsolationDoesNotRetryAfterSourceOrDestinationChanges(string scenario)
    {
        if (scenario == "replaced" && !OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var target = Path.Combine(f.Work, ".archive-moved-" + Guid.NewGuid().ToString("N"));
        var state = ArchiveExecution.SourceState(f.Root, default);
        var identity = PhysicalPathSafety.Identity(f.Root);
        int attempts = 0;
        try
        {
            await ArchiveMoveSafety.IsolateSourceAsync(f.Root, target, state, identity, default,
                move: (source, destination) =>
                {
                    attempts++;
                    if (scenario == "ambiguous") Directory.Move(source, destination);
                    throw new UnauthorizedAccessException("Source is still locked.");
                },
                wait: _ =>
                {
                    if (scenario == "changed") Fixture.Put(Path.Combine(f.Root, "Documents", "added.txt"), "new");
                    if (scenario == "occupied") Fixture.Put(Path.Combine(target, "unrelated.txt"), "keep");
                    if (scenario == "replaced")
                    {
                        Directory.Move(f.Root, Path.Combine(f.Work, "original"));
                        Directory.CreateDirectory(f.Root);
                    }
                    return Task.CompletedTask;
                });
            Assert.Fail("Isolation should have stopped without another rename.");
        }
        catch (IOException) { }
        Assert.AreEqual(1, attempts);
        if (scenario == "occupied")
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(target, "unrelated.txt")));
        if (scenario == "changed")
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(f.Root, "Documents", "added.txt")));
        if (scenario == "ambiguous")
            Assert.AreEqual("main", File.ReadAllText(Path.Combine(target, "Materials", "main.mov")));
        else if (scenario == "replaced")
            Assert.AreEqual("main", File.ReadAllText(Path.Combine(f.Work, "original", "Materials", "main.mov")));
        else
            Assert.AreEqual("main", File.ReadAllText(f.Media));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IsolationStopsAfterBoundOrNonTransientError(bool transient)
    {
        using var f = new Fixture();
        var target = Path.Combine(f.Work, ".archive-moved-" + Guid.NewGuid().ToString("N"));
        var state = ArchiveExecution.SourceState(f.Root, default);
        int attempts = 0, waits = 0;
        await Assert.ThrowsExactlyAsync<IOException>(() =>
            ArchiveMoveSafety.IsolateSourceAsync(f.Root, target, state, PhysicalPathSafety.Identity(f.Root), default,
                move: (_, _) =>
                {
                    attempts++;
                    if (transient) throw new UnauthorizedAccessException("Persistent access denial.");
                    throw new IOException("Non-transient error.");
                },
                wait: _ => { waits++; return Task.CompletedTask; }));
        Assert.AreEqual(transient ? 31 : 1, attempts);
        Assert.AreEqual(transient ? 30 : 0, waits);
        Assert.AreEqual("main", File.ReadAllText(f.Media));
        Assert.IsFalse(Directory.Exists(target));
    }

    [TestMethod]
    public async Task IsolationCancellationStopsWaitingAndRetainsSource()
    {
        using var f = new Fixture();
        using var cancellation = new CancellationTokenSource();
        var target = Path.Combine(f.Work, ".archive-moved-" + Guid.NewGuid().ToString("N"));
        var state = ArchiveExecution.SourceState(f.Root, default);
        int attempts = 0;
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            ArchiveMoveSafety.IsolateSourceAsync(f.Root, target, state, PhysicalPathSafety.Identity(f.Root), cancellation.Token,
                move: (_, _) => { attempts++; throw new UnauthorizedAccessException(); },
                wait: token => { cancellation.Cancel(); token.ThrowIfCancellationRequested(); return Task.CompletedTask; }));
        Assert.AreEqual(1, attempts);
        Assert.AreEqual("main", File.ReadAllText(f.Media));
        Assert.IsFalse(Directory.Exists(target));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    public async Task MoveCleanupRecoveryDoesNotReopenRemovedProject(bool legacy, bool partialQuarantine, bool unlockAfterClose)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        var options = new ArchiveOptions("Moved", "Original project", true, true, true, true);
        var signature = System.Text.Json.JsonSerializer.Serialize(new
        {
            Work = f.Work, Archive = f.Archive, Library = f.Work, Options = options,
            Projects = new[] { new { f.Project.Id, f.Project.Name, f.Project.Roots, f.Project.ProjectFileFolder } }, Group = Array.Empty<string>()
        });
        var resolve = new FakeResolve(f) { FailClose = true };
        var final = Path.Combine(f.Archive, "Moved");
        string runId;
        using (var journal = new ArchiveProgressJournal(db, () => []))
        {
            journal.Begin(signature, 1, true);
            journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
            var first = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, f.Work, options, null, default, false, journal);
            Assert.IsFalse(first.SourceRemoved);
            Assert.IsTrue(resolve.Removed);
            Assert.AreEqual(1, resolve.CloseCalls);
            Assert.IsTrue(File.Exists(f.Media));
            var result = journal.ReadProgress().AsResult(first.Warning);
            journal.PrepareResult(false, first.Warning);
            Assert.IsTrue(journal.PersistArchiveResult(result, first.Warning, false, false));
            runId = ArchiveResultFile.Read(final).RunId;
            if (partialQuarantine)
            {
                var quarantine = Path.Combine(f.Work, ".archive-moved-" + Guid.NewGuid().ToString("N"));
                var count = ArchiveExecution.SourceState(f.Root, default).Count;
                journal.Paths(quarantine: quarantine);
                journal.Start("Quarantine"); Directory.Move(f.Root, quarantine); journal.Done("Quarantine");
                journal.Start("RemoveSourceEntries", count + 1);
                var removed = Path.Combine(quarantine, "Materials", "main.mov");
                File.Delete(removed); journal.Removed(removed); journal.Flush();
                journal.PrepareResult(false, "Paused after one deletion");
            }
        }
        if (legacy)
        {
            using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "DELETE FROM events WHERE step='Recovery' AND state='MoveCleanupCheckpoint'";
            cmd.ExecuteNonQuery();
        }
        using var resumed = new ArchiveProgressJournal(db, () => []);
        var prior = resumed.Recover(prepare: false)!;
        Assert.IsTrue(prior.FinalCleanup, prior.Details);
        Assert.IsFalse(prior.Unsafe);
        resumed.OpenInterruptedResult(prior.Id);
        int closeCalls = 0, lockWaits = 0;
        Microsoft.Win32.SafeHandles.SafeFileHandle? lingeringLock = null;
        FileStream? lingeringFile = null;
        try
        {
            await resumed.ResumeFinalCleanupAsync(prior, default, progress: message =>
            {
                if (!message.StartsWith("Waiting for Windows to release the original folder", StringComparison.Ordinal)) return;
                lockWaits++;
                lingeringFile?.Dispose();
                lingeringLock?.Dispose(); // Release the actual non-delete-sharing handles after the first rename fails.
            }, closeResolve: _ =>
            {
                closeCalls++;
                if (unlockAfterClose)
                {
                    // An attributes-only handle does not participate in sharing checks. Open
                    // the directory for actual generic read and a media file without delete sharing.
                    lingeringLock = CreateFileW(f.Root, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                    Assert.IsFalse(lingeringLock.IsInvalid, "Could not hold the Windows source-directory handle.");
                    lingeringFile = File.Open(f.Media, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                return Task.CompletedTask;
            }, verifyLibrary: (_, _, _, _, _) => { });
        }
        finally { lingeringFile?.Dispose(); lingeringLock?.Dispose(); }
        Assert.AreEqual(1, closeCalls);
        Assert.AreEqual(unlockAfterClose ? 1 : 0, lockWaits);
        Assert.IsFalse(Directory.Exists(f.Root));
        if (prior.Quarantine != null) Assert.IsFalse(Directory.Exists(prior.Quarantine));
        Assert.IsTrue(File.Exists(Path.Combine(final, "Materials", "main.mov")));
        resumed.PrepareResult(true, "Archive verified. Original moved.");
        Assert.IsTrue(resumed.PersistArchiveResult(resumed.ReadProgress().AsResult(null), "Archive verified. Original moved.", true, false));
        var report = ArchiveResultFile.Read(final);
        Assert.IsTrue(report.Completed);
        Assert.AreEqual(runId, report.RunId);
        Assert.AreEqual(100, report.Progress.CompletedPercent);
    }

    [TestMethod]
    [DataRow("waveform", false)]
    [DataRow("waveform", true)]
    [DataRow("ordinary", false)]
    [DataRow("document", true)]
    [DataRow("tampered", false)]
    [DataRow("changed", false)]
    public async Task PublishedRecoveryCarriesForwardVerifiedRetiredFiles(string kind, bool interruptAfterRetention)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        var options = new ArchiveOptions("Moved", "Original project", false, true, false, true);
        var signature = System.Text.Json.JsonSerializer.Serialize(new { Archive = f.Archive });
        var final = Path.Combine(f.Archive, "Moved");
        var archivedMedia = Path.Combine(final, "Materials", "main.mov");
        var drive = Path.GetPathRoot(archivedMedia)!;
        var encoded = Path.Combine("audio", drive[0] + "_", archivedMedia[drive.Length..]);
        var fileName = kind == "ordinary" ? "ordinary.txt" : "main0_0.mov.pfl";
        var cacheRelative = Path.Combine(Path.GetDirectoryName(encoded)!, fileName);
        var cache = Path.Combine(Path.GetDirectoryName(f.External)!, "CacheClip");
        var retiredSource = kind == "document" ? Path.Combine(f.Root, "Documents", "prior.txt") : Path.Combine(cache, cacheRelative);
        Fixture.Put(retiredSource, "previous file contents");
        var project = f.Project with { OfflineCachePath = cache };
        var resolve = new FakeResolve(f) { DependencyWarnings = ["Requires verification"] };
        using (var journal = new ArchiveProgressJournal(db, () => []))
        {
            journal.Begin(signature, 1, true);
            journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
            var first = await new ArchiveExecution(resolve).ExecuteAsync(project, f.Work, f.Archive, "", options, null, default, false, journal);
            Assert.IsFalse(first.SourceRemoved);
            var result = journal.ReadProgress().AsResult(first.Warning);
            journal.PrepareResult(false, first.Warning);
            Assert.IsTrue(journal.PersistArchiveResult(result, first.Warning, false, allowStaging: false));
        }
        var relative = ArchiveResultFile.Read(final).EmbeddedManifest!.Value.GetProperty("SourceFilePaths").EnumerateArray()
            .Single(e => ArchiveFileTransfer.Paths.Equals(e.GetProperty("Source").GetString(), retiredSource)).GetProperty("Archive").GetString()!;
        var retiredCopy = Path.Combine(final, relative);
        Assert.IsTrue(File.Exists(retiredCopy));
        var mediaIdentity = PhysicalPathSafety.Read(archivedMedia).Identity;
        if (kind == "changed") File.AppendAllText(retiredSource, " changed");
        else File.Delete(retiredSource);
        if (kind == "tampered") File.WriteAllText(retiredCopy, "xrevious file contents");
        if (interruptAfterRetention)
        {
            using var interrupted = new ArchiveProgressJournal(db, () => []);
            var published = interrupted.Recover()!;
            Assert.IsTrue(published.PublishedRebuild);
            interrupted.Begin(signature, 1, true, published, resume: true);
            interrupted.Paths(staging: final, destination: final, stagingIdentity: PhysicalPathSafety.Identity(final));
            var plan = ArchiveFileTransfer.Build(project, f.Work, f.Archive, options, [f.Media, f.External], [f.Proxy], default,
                verifiedExistingDestination: interrupted.VerifiedExistingDestination(f.Archive));
            Assert.AreEqual(final, interrupted.VerifiedResumeRoot(plan, f.Archive));
            interrupted.PreparePublishedResumeMarker(final);
            interrupted.Start("PlaceArchive"); interrupted.Done("PlaceArchive");
            interrupted.RetainPreviousRelinkExport(f.Archive, default);
            Assert.IsTrue(File.Exists(retiredCopy));
            interrupted.PrepareResult(false, "Interrupted after retention");
        }
        using var next = new ArchiveProgressJournal(db, () => []);
        if (kind == "tampered")
        {
            // Recover must not allow damaged already-published data to become a basis for Move.
            try
            {
                var damaged = next.Recover()!;
                if (!damaged.Unsafe)
                {
                    next.Begin(signature, 1, true, damaged, resume: true);
                    next.Start("Library"); next.Done("Library"); next.Start("Selection"); next.Done("Selection");
                    await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(project, f.Work, f.Archive, "", options, null, default, false, next));
                }
            }
            catch (IOException) { }
            Assert.IsTrue(File.Exists(f.Media)); Assert.IsFalse(resolve.Removed);
            return;
        }
        var prior = next.Recover()!;
        Assert.IsTrue(prior.PublishedRebuild);
        next.Begin(signature, 1, true, prior, resume: true);
        next.Start("Library"); next.Done("Library"); next.Start("Selection"); next.Done("Selection");
        resolve.DependencyWarnings = [];
        if (kind == "changed")
        {
            await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(project, f.Work, f.Archive, "", options, null, default, false, next));
            Assert.IsTrue(File.Exists(f.Media)); Assert.IsFalse(resolve.Removed);
            Assert.AreEqual("previous file contents", File.ReadAllText(retiredCopy));
            return;
        }
        var completed = await new ArchiveExecution(resolve).ExecuteAsync(project, f.Work, f.Archive, "", options, null, default, false, next);
        Assert.IsTrue(completed.SourceRemoved, completed.Warning);
        Assert.AreEqual(mediaIdentity, PhysicalPathSafety.Read(archivedMedia).Identity);
        Assert.AreEqual("previous file contents", File.ReadAllText(retiredCopy));
        Assert.AreEqual(relative, next.RetainedPreviousFiles.Single().Path);
        var progress = next.ReadProgress().AsResult(completed.Warning);
        next.PrepareResult(true, "Archive verified. Original moved.");
        Assert.IsTrue(next.PersistArchiveResult(progress, "Archive verified. Original moved.", true, false));
        var retained = ArchiveResultFile.Read(final).EmbeddedManifest!.Value.GetProperty("RetainedPreviousFiles");
        Assert.AreEqual(relative, retained.EnumerateArray().Single().GetProperty("Path").GetString());
    }

    [TestMethod]
    public async Task RecoveryAfterCompletedRelinkReusesVerifiedFilesAndRegeneratesExport()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        var options = new ArchiveOptions("Moved", "Original project", false, false, false, true);
        var resolve = new FakeResolve(f);
        var signature = System.Text.Json.JsonSerializer.Serialize(new { Archive = f.Archive });
        using var cancel = new CancellationTokenSource();
        using (var journal = new ArchiveProgressJournal(db, () => []))
        {
            journal.Begin(signature, 1, true);
            journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
            journal.ProgressChanged = progress => { if (progress.Steps.Single(s => s.Key == "Manifest").Running) cancel.Cancel(); };
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
                f.Work, f.Archive, "", options, null, cancel.Token, false, journal));
            var failed = journal.ReadProgress().AsResult("Manifest interrupted");
            journal.PrepareResult(false, "Manifest interrupted");
            Assert.IsTrue(journal.PersistArchiveResult(failed, "Manifest interrupted", false, allowStaging: false));
        }
        var final = Path.Combine(f.Archive, "Moved");
        var before = PhysicalPathSafety.Read(Path.Combine(final, "Materials", "main.mov")).Identity;
        // Resolve-created empty working folders are not part of the transfer plan.
        Directory.CreateDirectory(Path.Combine(final, "Capture"));
        Directory.CreateDirectory(Path.Combine(final, "Gallery"));
        Assert.IsFalse(resolve.Removed);
        // A recovery itself may stop before it begins transferring. Its ancestor's
        // receipts must survive, even when the new inventory has added files.
        using (var retry = new ArchiveProgressJournal(db, () => []))
        {
            var original = retry.Recover()!;
            retry.Begin(signature, 1, true, original, resume: true);
            retry.Start("Library"); retry.Done("Library"); retry.Start("Selection"); retry.Done("Selection");
            retry.PrepareResult(false, "Retry stopped before copying");
        }
        var newFile = Path.Combine(f.Root, "Documents", "added.txt");
        Fixture.Put(newFile, "new file discovered after prior verification");
        using var next = new ArchiveProgressJournal(db, () => []);
        var prior = next.Recover()!;
        Assert.IsFalse(prior.Unsafe);
        Assert.IsTrue(prior.ReuseAfterRelink);
        next.Begin(signature, 1, true, prior, resume: true);
        next.Start("Library"); next.Done("Library"); next.Start("Selection"); next.Done("Selection");
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "", options, null, default, false, next);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        Assert.AreEqual("new file discovered after prior verification", File.ReadAllText(Path.Combine(final, "Documents", "added.txt")));
        Assert.AreEqual(before, PhysicalPathSafety.Read(Path.Combine(final, "Materials", "main.mov")).Identity);
        Assert.IsTrue(File.Exists(Path.Combine(final, "project.drp")));
        Assert.HasCount(1, Directory.GetFiles(final, "*.drp"));
        var retained = Directory.GetDirectories(f.Archive, ".archive-relink-backup-*").Single();
        Assert.IsTrue(File.Exists(Path.Combine(retained, "project.drp")));
        Assert.IsTrue(File.Exists(Path.Combine(retained, ArchiveResultFile.Name)));
    }

    [TestMethod]
    public async Task RecoveryAfterRelinkRefusesChangedCopiedBytesAndNeverRemovesSource()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        var options = new ArchiveOptions("Moved", "Original project", false, false, false, true);
        var resolve = new FakeResolve(f);
        using var cancel = new CancellationTokenSource();
        using (var journal = new ArchiveProgressJournal(db, () => []))
        {
            journal.Begin("synthetic", 1, true);
            journal.Start("Library"); journal.Done("Library"); journal.Start("Selection"); journal.Done("Selection");
            journal.ProgressChanged = progress => { if (progress.Steps.Single(s => s.Key == "Manifest").Running) cancel.Cancel(); };
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
                f.Work, f.Archive, "", options, null, cancel.Token, false, journal));
        }
        var final = Path.Combine(f.Archive, "Moved");
        var target = Path.Combine(final, "Materials", "main.mov");
        File.WriteAllText(target, "fake"); // same length, changed bytes
        using var next = new ArchiveProgressJournal(db, () => []);
        var prior = next.Recover()!;
        Assert.IsTrue(prior.ReuseAfterRelink);
        next.Begin("synthetic", 1, true, prior, resume: true);
        next.Start("Library"); next.Done("Library"); next.Start("Selection"); next.Done("Selection");
        await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", options, null, default, false, next));
        Assert.IsFalse(resolve.Removed);
        Assert.AreEqual("fake", File.ReadAllText(target));
        Assert.AreEqual("main", File.ReadAllText(f.Media));
        Assert.IsTrue(File.Exists(Path.Combine(final, "project.drp")));
    }

    [TestMethod]
    public async Task CancelAfterNativeDeletionRetainsOriginalWorkingFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        using var cancel = new CancellationTokenSource();
        var resolve = new FakeResolve(f) { NativeCleanup = () => cancel.Cancel() };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, cancel.Token, false);
        Assert.IsTrue(resolve.Removed);
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsTrue(File.Exists(f.Media));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "project.drp")));
    }

    [TestMethod]
    public void RecoveryBlocksNewRunUntilPreviousNativeSessionStops()
    {
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        using (var original = new ArchiveProgressJournal(db, () => ["synthetic-session"]))
        {
            original.Begin("synthetic", 1, true);
            original.Start("RemoveProjects");
        }
        using (var stillRunning = new ArchiveProgressJournal(db, () => ["synthetic-session"]))
        {
            var recovery = stillRunning.Recover()!;
            Assert.IsTrue(recovery.NativeSessionStillRunning);
            Assert.ThrowsExactly<IOException>(() => stillRunning.Begin("synthetic", 1, false, recovery));
        }
        using var restarted = new ArchiveProgressJournal(db, () => ["new-synthetic-session"]);
        var reviewed = restarted.Recover()!;
        Assert.IsTrue(reviewed.Unsafe);
        Assert.IsFalse(reviewed.NativeSessionStillRunning);
    }

    [TestMethod]
    public void ProgressDatabaseLocksConcurrentRunsAndResetsControls()
    {
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        using (var first = new ArchiveProgressJournal(db))
        {
            first.Begin("synthetic", 1, false);
            first.Start("Library"); first.Done("Library");
            Assert.ThrowsExactly<IOException>(() => new ArchiveProgressJournal(db));
        }
        using var second = new ArchiveProgressJournal(db);
        var recovered = second.Recover()!;
        Assert.IsFalse(recovered.Unsafe);
        StringAssert.Contains(recovered.Details, "Library: 1/1 Complete");
        StringAssert.Contains(second.Recover()!.Details, "Library: 0/1 Pending");
    }

    [TestMethod]
    public async Task ResumeRejectsDamagedExistingFileWithoutOverwritingIt()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        using var cancel = new CancellationTokenSource();
        using (var first = new ArchiveProgressJournal(db))
        {
            first.Begin("synthetic", 1, false);
            first.Start("Library"); first.Done("Library");
            first.Start("Selection"); first.Done("Selection");
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Project,
                f.Work, f.Archive, "", new("Moved", "Original project", false, false, false, false),
                phase => { if (phase == "Verifying SHA-256 checksums") cancel.Cancel(); }, cancel.Token, false, first));
        }
        using var second = new ArchiveProgressJournal(db);
        var recovery = second.Recover()!;
        var damaged = Path.Combine(recovery.Staging!, "Materials", "main.mov");
        File.WriteAllText(damaged, "damaged synthetic copy");
        second.Begin("synthetic", 1, false, recovery, resume: true);
        second.Start("Library"); second.Done("Library");
        second.Start("Selection"); second.Done("Selection");
        await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Moved", "Original project", false, false, false, false), null, default, false, second));
        Assert.AreEqual("damaged synthetic copy", File.ReadAllText(damaged));
        Assert.IsTrue(File.Exists(f.Media));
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
        run.Begin("synthetic", 1, move);
        run.Start("Library"); run.Done("Library");
        run.Start("Selection"); run.Done("Selection");
        var resolve = new FakeResolve(f);
        var outcome = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, move), null, default, false, run);
        Assert.AreEqual(move, outcome.SourceRemoved, outcome.Warning);
        Assert.IsNull(outcome.Warning);
        run.Finish(true, null);
        Assert.IsNull(run.Recover());
    }

    [TestMethod]
    public async Task InterruptedCopyReverifiesCompletedFilesAndContinues()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        using var cancel = new CancellationTokenSource();
        using (var first = new ArchiveProgressJournal(db))
        {
            first.Begin("synthetic", 1, false);
            first.Start("Library"); first.Done("Library");
            first.Start("Selection"); first.Done("Selection");
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Project,
                f.Work, f.Archive, "", new("Moved", "Original project", false, false, false, false),
                phase => { if (phase == "Verifying SHA-256 checksums") cancel.Cancel(); }, cancel.Token, false, first));
            first.Finish(false, "synthetic interruption");
        }
        using var second = new ArchiveProgressJournal(db);
        var recovery = second.Recover()!;
        Assert.IsFalse(recovery.Unsafe, recovery.Details);
        Assert.IsNotNull(recovery.Staging);
        Assert.IsTrue(Directory.Exists(recovery.Staging));
        second.Begin("synthetic", 1, false, recovery, resume: true);
        second.Start("Library"); second.Done("Library");
        second.Start("Selection"); second.Done("Selection");
        var result = await new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, false), null, default, false, second);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsFalse(Directory.Exists(recovery.Staging));
        Assert.IsTrue(Directory.Exists(result.Folder));
        second.Finish(true, null);
        Assert.IsNull(second.Recover());
    }

    [TestMethod]
    public void InterruptedIrreversibleStepNeverOffersResume()
    {
        using var f = new Fixture();
        var db = Path.Combine(f.Archive, "test-progress.db");
        using (var first = new ArchiveProgressJournal(db))
        {
            first.Begin("synthetic", 1, true);
            first.Start("Library"); first.Done("Library");
            first.Start("RemoveProjects", detail: "id");
        }
        using var second = new ArchiveProgressJournal(db);
        var recovery = second.Recover()!;
        Assert.IsTrue(recovery.Unsafe);
        StringAssert.Contains(recovery.Details, "RemoveProjects: 0/1 Running");
        Assert.IsTrue(second.Recover()!.Unsafe);
        Assert.ThrowsExactly<IOException>(() => second.Begin("synthetic", 1, true, recovery, resume: true));
        Assert.IsTrue(Directory.Exists(f.Root));
    }

    [TestMethod]
    public async Task LinkedFolderCopiesVerifiedTargetOnceAndCountsContentsOnce()
    {
        using var f = new Fixture { RetainFixture = true };
        var target = Path.GetDirectoryName(f.External)!;
        var extra = Path.Combine(target, "unused.txt");
        Fixture.Put(extra, "additional external bytes");
        var before = ProjectArchiverService.Measure(f.Root);
        long targetSize = Directory.GetFiles(target).Sum(p => new FileInfo(p).Length);
        string first = Path.Combine(f.Root, "External1"), second = Path.Combine(f.Root, "External2");
        CreateJunction(first, target);
        CreateJunction(second, target);
        var measured = ProjectArchiverService.MeasureFolder(f.Root);
        Assert.AreEqual(before!.Value + targetSize, measured.Bytes);
        Assert.AreEqual(before.Value, measured.OwnedBytes);
        var firstPath = Path.Combine(first, Path.GetFileName(f.External));
        var secondPath = Path.Combine(second, Path.GetFileName(f.External));
        var external = MediaPoolPaths.MeasureExternal(f.Root, [firstPath, secondPath, f.External], true, default, measured.ActualFiles);
        Assert.AreEqual(0L, external.Bytes);
        Assert.IsTrue(external.Complete);
        var resolve = new FakeResolve(f) { ExtraMedia = [firstPath, secondPath] };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, OperatingSystem.IsWindows()), null, default, false);
        Assert.AreEqual(OperatingSystem.IsWindows(), resolve.Removed);
        Assert.AreEqual(OperatingSystem.IsWindows(), result.SourceRemoved, result.Warning);
        Assert.AreEqual(!OperatingSystem.IsWindows(), Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(extra));
        Assert.IsTrue(File.Exists(f.External));
        Assert.AreEqual(resolve.Linked![firstPath], resolve.Linked[secondPath]);
        Assert.AreEqual(resolve.Linked[f.External], resolve.Linked[firstPath]);
        Assert.HasCount(1, Directory.GetFiles(result.Folder, "unused.txt", SearchOption.AllDirectories));
        StringAssert.Contains(resolve.Linked[firstPath], Path.Combine("External Media", "Linked Folders"));
    }

    [TestMethod]
    public async Task LocalWindowsFolderShortcutCopiesTargetButDoesNotFollowExecutable()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var target = Path.GetDirectoryName(f.External)!;
        var extra = Path.Combine(target, "shortcut-data.txt"); Fixture.Put(extra, "test bytes");
        var path = Path.Combine(f.Root, "External folder.lnk");
        var before = ProjectArchiverService.Measure(f.Root);
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
        object link = ((dynamic)shell).CreateShortcut(path);
        try { ((dynamic)link).TargetPath = target; ((dynamic)link).Save(); }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(link); System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        var measured = ProjectArchiverService.MeasureFolder(f.Root);
        Assert.AreEqual(before!.Value + new FileInfo(path).Length + new FileInfo(f.External).Length + new FileInfo(extra).Length, measured.Bytes);
        var resolve = new FakeResolve(f);
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        Assert.IsTrue(File.Exists(extra));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "External folder.lnk")));
        Assert.HasCount(1, Directory.GetFiles(result.Folder, "shortcut-data.txt", SearchOption.AllDirectories));
        var archivedMeasurement = ProjectArchiverService.MeasureFolder(result.Folder, includeLinks: false);
        Assert.AreEqual(Directory.GetFiles(result.Folder, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length), archivedMeasurement.Bytes);
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Folder, ArchiveExecution.Manifest)));
        Assert.IsTrue(manifest.RootElement.GetProperty("LinkedArchivePaths").TryGetProperty(path, out _));
    }

    [TestMethod]
    public void ExtendedDosPathCannotHidePhysicalFolderOverlap()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var alternate = @"\\?\\" + f.Root;
        Assert.AreEqual(PhysicalPathSafety.Read(f.Root).Identity, PhysicalPathSafety.Read(alternate).Identity);
        Assert.ThrowsExactly<IOException>(() => PhysicalPathSafety.Separate(f.Root, alternate));
    }

    [TestMethod]
    public async Task LongWindowsPathsSurviveVerifiedArchiveAndMove()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var relative = Path.Combine("Documents", new string('a', 100), new string('b', 100), new string('c', 70), "long.txt");
        var source = Path.Combine(f.Root, relative);
        Fixture.Put(source, "verified long path data");
        Assert.IsTrue(source.Length > 260);
        var native = PhysicalPathSafety.NativePath(source);
        Assert.AreEqual(@"\\?\" + source, native);
        Assert.AreEqual(native, PhysicalPathSafety.NativePath(native));
        Assert.AreEqual(PhysicalPathSafety.Read(source).Identity, PhysicalPathSafety.Read(native).Identity);
        var hash = ArchiveFileTransfer.Hash(source, default);
        var resolve = new FakeResolve(f);
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        var archived = Path.Combine(result.Folder, relative);
        Assert.IsTrue(archived.Length > 260);
        Assert.AreEqual(hash, ArchiveFileTransfer.Hash(archived, default));
        Assert.IsFalse(File.Exists(source));
        Assert.IsTrue(File.Exists(f.External));
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(result.Folder, ArchiveExecution.Manifest)));
        Assert.IsTrue(manifest.RootElement.GetProperty("Files").EnumerateArray().Any(x =>
            x.GetProperty("Path").GetString() == relative && x.GetProperty("SHA256").GetString() == hash));
    }

    [TestMethod]
    public void VerifiedJunctionHandleRemovesOnlyTheSyntheticLink()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture { RetainFixture = true };
        var target = Path.GetDirectoryName(f.External)!;
        var link = Path.Combine(f.Root, "External");
        CreateJunction(link, target);
        var id = PhysicalPathSafety.LinkIdentity(link);
        var rawTarget = PhysicalPathSafety.RawLinkTarget(link);
        PhysicalPathSafety.DeleteLink(link, id, rawTarget);
        Assert.IsFalse(Directory.Exists(link));
        Assert.IsTrue(Directory.Exists(target));
        Assert.AreEqual("external", File.ReadAllText(f.External));
    }

    [TestMethod]
    public async Task ChangedJunctionTargetPreventsPublicationAndMove()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture { RetainFixture = true };
        var firstTarget = Path.GetDirectoryName(f.External)!;
        var secondTarget = Path.Combine(Path.GetDirectoryName(firstTarget)!, "second-external");
        Fixture.Put(Path.Combine(secondTarget, "other.mov"), "second");
        var link = Path.Combine(f.Root, "External");
        CreateJunction(link, firstTarget);
        var originalLink = PhysicalPathSafety.LinkIdentity(link);
        var rawTarget = PhysicalPathSafety.RawLinkTarget(link);
        var resolve = new FakeResolve(f);
        void Change(string phase)
        {
            if (phase != "Checking final archive manifest") return;
            PhysicalPathSafety.DeleteLink(link, originalLink, rawTarget);
            CreateJunction(link, secondTarget);
        }
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Moved", "Original", false, false, false, true), Change, default, false));
        StringAssert.Contains(error.Message, "Linked project source changed");
        Assert.IsFalse(resolve.Removed);
        Assert.IsTrue(File.Exists(f.External));
        Assert.IsTrue(File.Exists(Path.Combine(secondTarget, "other.mov")));
        Assert.IsTrue(File.Exists(Path.Combine(f.Archive, "Moved", ArchiveExecution.IncompleteMarker)));
    }

    [TestMethod]
    public async Task AncestorJunctionNeverExpandsOrDeletesOutsideProject()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture { RetainFixture = true };
        var link = Path.Combine(f.Root, "Ancestor");
        CreateJunction(link, f.Work);
        Assert.IsNull(ProjectArchiverService.Measure(f.Root));
        var resolve = new FakeResolve(f);
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Moved", "Original", false, false, false, true), null, default, false));
        StringAssert.Contains(error.Message, "Cyclic/ancestor");
        Assert.IsFalse(resolve.Removed);
        Assert.IsTrue(File.Exists(f.Media));
    }

    [TestMethod]
    public void SameBytesAndTimestampDoNotAuthorizeReplacementIdentity()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var original = PhysicalPathSafety.Identity(f.Media);
        var timestamp = File.GetLastWriteTimeUtc(f.Media);
        File.Move(f.Media, f.Media + ".retained");
        File.WriteAllText(f.Media, "main");
        File.SetLastWriteTimeUtc(f.Media, timestamp);
        Assert.ThrowsExactly<IOException>(() => PhysicalPathSafety.Require(f.Media, original));
        Assert.IsTrue(File.Exists(f.Media + ".retained"));
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string file, string existing, IntPtr reserved);

    [TestMethod]
    public async Task HardLinkToExternalFileBlocksMoveWithoutTouchingExternal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var f = new Fixture();
        var alias = Path.Combine(f.Root, "linked.mov");
        Assert.IsTrue(CreateHardLinkW(alias, f.External, IntPtr.Zero));
        var resolve = new FakeResolve(f);
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Moved", "Original", false, false, false, true), null, default, false));
        StringAssert.Contains(error.Message, "Hard-linked");
        Assert.IsFalse(resolve.Removed);
        Assert.AreEqual("external", File.ReadAllText(f.External));
        Assert.IsTrue(File.Exists(alias));
    }

    [TestMethod]
    public async Task ExtraFileAfterPublicationInvalidatesMarkerBeforeNativeMove()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var target = Path.Combine(f.Archive, "Moved");
        void Tamper(string phase)
        {
            if (phase == "Rechecking original before Move")
                File.WriteAllText(Path.Combine(target, "unexpected.txt"), "extra");
        }
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), Tamper, default, false);
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsFalse(resolve.Removed);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(Path.Combine(target, ArchiveExecution.IncompleteMarker)));
        StringAssert.Contains(result.Warning!, "unexpected.txt");
        Assert.IsEmpty(ArchivedProjects.Scan(f.Archive).Projects);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PublicationGateReportsAllMismatchesAndRetainsIncompleteArchive(bool move)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var target = Path.Combine(f.Archive, "Moved");
        void Tamper(string phase)
        {
            if (phase != "Checking final archive manifest") return;
            File.WriteAllText(Path.Combine(target, "Materials", "main.mov"), "corruption");
            File.WriteAllText(Path.Combine(target, "Documents", "contract.txt"), "changed");
            File.Delete(Path.Combine(target, ArchiveExecution.Manifest)); // only synthetic fixture
            File.WriteAllText(Path.Combine(target, "unexpected.txt"), "extra");
            Directory.CreateDirectory(Path.Combine(target, "unexpectedFolder"));
        }
        var error = await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(f.Project,
            f.Work, f.Archive, "", new("Moved", "Original project", false, false, false, move), Tamper, default, false));
        StringAssert.Contains(error.Message, "main.mov");
        StringAssert.Contains(error.Message, "contract.txt");
        StringAssert.Contains(error.Message, "Expected:");
        StringAssert.Contains(error.Message, "Actual:");
        StringAssert.Contains(error.Message, ArchiveExecution.Manifest);
        StringAssert.Contains(error.Message, "unexpected.txt");
        StringAssert.Contains(error.Message, "unexpectedFolder");
        Assert.IsTrue(File.Exists(Path.Combine(target, ArchiveExecution.IncompleteMarker)));
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsFalse(resolve.Removed);
        Assert.IsEmpty(ArchivedProjects.Scan(f.Archive).Projects);
    }

    [TestMethod]
    public async Task ExtraDependenciesAreCopiedAndUnverifiedMoveRetainsOriginal()
    {
        using var f = new Fixture();
        var loader = Path.Combine(Path.GetDirectoryName(f.External)!, "loader.png");
        var lut = Path.Combine(Path.GetDirectoryName(f.External)!, "custom.cube");
        Fixture.Put(loader, "synthetic loader");
        Fixture.Put(lut, "synthetic LUT");
        var resolve = new FakeResolve(f) { FusionBindings = [new("timeline/loader", loader)],
            SupplementalFiles = [lut], DependencyWarnings = ["LUT requires target registration"] };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, CancellationToken.None, false);
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsFalse(resolve.Removed);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(loader));
        Assert.IsTrue(File.Exists(lut));
        var target = resolve.LinkedFusion![loader];
        Assert.AreEqual("synthetic loader", File.ReadAllText(target));
        StringAssert.Contains(target, Path.Combine("External Media", "Fusion"));
        Assert.IsTrue(Directory.EnumerateFiles(result.Folder, "custom.cube", SearchOption.AllDirectories).Any());
        StringAssert.Contains(File.ReadAllText(Path.Combine(result.Folder, ".archive-checksums.json")), "LUT requires target registration");
        StringAssert.Contains(result.Warning!, "original retained");
        Assert.IsTrue(ArchivedProjects.Scan(f.Archive).Projects.Single().HasUnverifiedDependencies);
    }

    [TestMethod]
    public async Task VerifiedFusionLoaderIsIncludedWithoutDuplicatingInsideProject()
    {
        using var f = new Fixture();
        var loader = Path.Combine(f.Root, "Materials", "fusion.png");
        Fixture.Put(loader, "fusion");
        var resolve = new FakeResolve(f) { FusionBindings = [new("timeline/loader", loader)] };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Copied", "Original project", false, false, false, false), null, CancellationToken.None, false);
        Assert.AreEqual(Path.Combine(result.Folder, "Materials", "fusion.png"), resolve.LinkedFusion![loader]);
        Assert.HasCount(1, Directory.GetFiles(result.Folder, "fusion.png", SearchOption.AllDirectories));
    }

    [TestMethod]
    public async Task MissingLiveCacheDoesNotReuseStaleExternalFolder()
    {
        using var f = new Fixture();
        var stale = Path.Combine(Path.GetDirectoryName(f.External)!, "stale");
        var missing = Path.Combine(Path.GetDirectoryName(f.External)!, "missing");
        Fixture.Put(Path.Combine(stale, "stale.cache"), "stale");
        var resolve = new FakeResolve(f) { WorkingPaths = new(missing, Path.Combine(f.Root, "Gallery"), Path.GetDirectoryName(f.Proxy), null, true) };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project with { OfflineCachePath = stale }, f.Work, f.Archive, "",
            new("Copy", "Original project", false, false, false, false), null, default, false);
        var files = Directory.GetFiles(result.Folder, "*", SearchOption.AllDirectories);
        Assert.IsFalse(files.Any(p => Path.GetFileName(p) == "stale.cache"));
        Assert.IsTrue(File.Exists(Path.Combine(stale, "stale.cache")));
    }

    [TestMethod]
    public async Task ArchiveUsesLiveWorkingFoldersRatherThanStaleCatalogPaths()
    {
        using var f = new Fixture();
        var stale = Path.Combine(Path.GetDirectoryName(f.External)!, "stale");
        var current = Path.Combine(Path.GetDirectoryName(f.External)!, "current");
        Fixture.Put(Path.Combine(stale, "stale.cache"), "stale");
        Fixture.Put(Path.Combine(current, "current.cache"), "current");
        var project = f.Project with { OfflineCachePath = stale };
        var resolve = new FakeResolve(f) { WorkingPaths = new(current, Path.Combine(f.Root, "Gallery"), Path.GetDirectoryName(f.Proxy), null, true) };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(project, f.Work, f.Archive, "",
            new("Copy", "Original project", false, true, false, false), null, default, false);
        var files = Directory.GetFiles(result.Folder, "*", SearchOption.AllDirectories);
        Assert.IsTrue(files.Any(p => Path.GetFileName(p) == "current.cache"));
        Assert.IsFalse(files.Any(p => Path.GetFileName(p) == "stale.cache"));
        Assert.IsTrue(File.Exists(Path.Combine(stale, "stale.cache")));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IncompleteCatalogMediaInventoryStopsBeforeCopyOrMove(bool move)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        await Assert.ThrowsExactlyAsync<IOException>(() => new ArchiveExecution(resolve).ExecuteAsync(
            f.Project with { MediaPoolComplete = false }, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, move), null, default, false));
        Assert.IsTrue(File.Exists(f.Media));
        Assert.IsFalse(resolve.Removed);
        Assert.IsEmpty(Directory.GetFileSystemEntries(f.Archive));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LibraryPreflightOnlyPreparesAfterUserConfirmation(bool accepted)
    {
        var asked = false;
        var prepared = false;
        var result = await ResolveAdapter.ConfirmAndPrepareLibraryAsync(new ResolveLibrarySwitch("Local", "Speed"),
            change => { asked = true; Assert.AreEqual("Speed", change.Required); return Task.FromResult(accepted); },
            allowSwitch => { Assert.IsTrue(asked); Assert.IsTrue(allowSwitch); prepared = true; return Task.CompletedTask; }, default);
        Assert.IsTrue(asked);
        Assert.AreEqual(accepted, prepared);
        Assert.AreEqual(accepted, result);
    }

    [TestMethod]
    public async Task LibraryPreflightDoesNotPromptOrPermitSwitchWhenAlreadyCorrect()
    {
        var prepared = false;
        var result = await ResolveAdapter.ConfirmAndPrepareLibraryAsync(null,
            _ => throw new InvalidOperationException("Unexpected warning"),
            allowSwitch => { Assert.IsFalse(allowSwitch); prepared = true; return Task.CompletedTask; }, default);
        Assert.IsTrue(result && prepared);
    }

    [TestMethod]
    public async Task CopyIncludesUnusedExternalPoolAndTimelineFiles()
    {
        using var f = new Fixture();
        var poolOnly = Path.Combine(Path.GetDirectoryName(f.External)!, "unused.mov");
        var timelineOnly = Path.Combine(Path.GetDirectoryName(f.External)!, "timeline.mov");
        Fixture.Put(poolOnly, "unused"); Fixture.Put(timelineOnly, "timeline");
        var project = f.Project with { MediaPoolPaths = [f.Media, f.External, poolOnly], TimelinePaths = [f.Media, timelineOnly] };
        var result = await new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(project, f.Work, f.Archive, "",
            new("New folder", "Renamed project", false, false, false, false), null, default, false);
        var files = Directory.GetFiles(result.Folder, "*", SearchOption.AllDirectories);
        Assert.IsTrue(files.Any(p => Path.GetFileName(p) == "unused.mov" && File.ReadAllText(p) == "unused"));
        Assert.IsTrue(files.Any(p => Path.GetFileName(p) == "timeline.mov" && File.ReadAllText(p) == "timeline"));
        Assert.IsTrue(File.Exists(poolOnly) && File.Exists(timelineOnly));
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
    public async Task CopyPreservesTreeAndSelectedMedia(bool proxy, bool cache, bool optimized)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("New folder", "Renamed project", proxy, cache, optimized, false), null, default, false);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsFalse(resolve.Removed);
        Assert.AreEqual("Renamed project", resolve.ExportedName);
        Assert.AreEqual("main", File.ReadAllText(Path.Combine(result.Folder, "Materials", "main.mov")));
        Assert.AreEqual("contract", File.ReadAllText(Path.Combine(result.Folder, "Documents", "contract.txt")));
        Assert.IsTrue(Directory.Exists(Path.Combine(result.Folder, "Empty")));
        Assert.AreEqual("external", File.ReadAllText(resolve.Linked![f.External]));
        Assert.AreEqual(proxy, File.Exists(Path.Combine(result.Folder, "Proxy Media", "main.mov")));
        Assert.AreEqual(cache, File.Exists(Path.Combine(result.Folder, "CacheClip", "render.cache")));
        Assert.AreEqual(optimized, File.Exists(Path.Combine(result.Folder, "CacheClip", "OptimizedMedia", "optim.cache")));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "project.drp")));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, ".archive-checksums.json")));
        Assert.IsFalse(File.Exists(Path.Combine(result.Folder, ArchiveExecution.IncompleteMarker)));
    }

    [TestMethod]
    public async Task ExistingProjectFileIsPreserved()
    {
        using var f = new Fixture();
        Fixture.Put(Path.Combine(f.Root, "project.drp"), "manual backup");
        var result = await new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Copy", "Original project", false, false, false, false), null, default, false);
        Assert.AreEqual("manual backup", File.ReadAllText(Path.Combine(result.Folder, "project.drp")));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "project_1.drp")));
        Assert.AreEqual("Original project", ArchivedProjects.Scan(f.Archive).Projects.Single().ArchivedResolveName);
    }

    [TestMethod]
    public async Task MoveDeletesOnlyOriginalFolderAfterVerification()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        Assert.IsTrue(resolve.Removed);
        Assert.IsFalse(Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(f.External));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "Materials", "main.mov")));
    }

    [TestMethod]
    public void SourceCoverageRejectsMissingMandatoryFiles()
    {
        using var f = new Fixture();
        var plan = ArchiveFileTransfer.Build(f.Project, f.Work, f.Archive,
            new("Moved", "Original project", false, false, false, true), [f.Media, f.External], [f.Proxy], default);
        var state = ArchiveExecution.SourceState(f.Root, default);
        Assert.IsTrue(plan.CoversSource(state));
        var incomplete = plan with { Files = plan.Files.Where(x => !x.Relative.EndsWith("contract.txt")).ToArray() };
        Assert.IsFalse(incomplete.CoversSource(state));
    }

    [TestMethod]
    [DataRow("Documents")]
    [DataRow("Materials")]
    [DataRow("Proxy Media Backup")]
    [DataRow("Pro xy Media")]
    [DataRow("")]
    public async Task MoveCopiesMisconfiguredHelperFoldersAsMandatoryData(string folder)
    {
        using var f = new Fixture();
        var ordinary = Path.Combine(f.Root, folder);
        var important = Path.Combine(ordinary, "important.txt");
        Fixture.Put(important, "important");
        var project = f.Project with { OfflineProxyPath = ordinary, OfflineCachePath = ordinary };
        var result = await new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        Assert.AreEqual("important", File.ReadAllText(Path.Combine(result.Folder, folder, "important.txt")));
        Assert.IsFalse(Directory.Exists(f.Root));
    }

    [TestMethod]
    [DataRow("CACHE CLIPS")]
    [DataRow("CacheClips")]
    [DataRow("cache clip")]
    [DataRow("CacheClip")]
    public void NamedHelperVariantsAreRecognizedExactly(string name)
    {
        using var f = new Fixture();
        Assert.IsTrue(ArchiveFileTransfer.NamedDirectChild(f.Root, Path.Combine(f.Root, name), ArchiveFileTransfer.CacheNames));
        Assert.IsFalse(ArchiveFileTransfer.NamedDirectChild(f.Root, Path.Combine(f.Root, "Documents", name), ArchiveFileTransfer.CacheNames));
        Assert.IsFalse(ArchiveFileTransfer.NamedDirectChild(f.Root, Path.Combine(f.Root, name + " backup"), ArchiveFileTransfer.CacheNames));
        Assert.IsTrue(ArchiveFileTransfer.NamedDirectChild(f.Root, Path.Combine(f.Root, "pROXY mEDIA"), ArchiveFileTransfer.ProxyNames));
    }

    [TestMethod]
    public void ExternalCacheCollisionPreservesBothTreesAndUsesTheExternalWorkingFolder()
    {
        using var f = new Fixture();
        var externalCache = Path.Combine(Path.GetDirectoryName(f.External)!, "CacheClip");
        var duplicate = Path.Combine(externalCache, Path.GetFileName(f.Cache));
        var duplicateOptimized = Path.Combine(externalCache, "OptimizedMedia", Path.GetFileName(f.Optimized));
        Fixture.Put(duplicate, "external render cache");
        Fixture.Put(duplicateOptimized, "external optimized media");
        var userFile = Path.Combine(f.Root, "External Media", "user.txt");
        Fixture.Put(userFile, "user documents");
        var project = f.Project with { OfflineCachePath = externalCache };
        var plan = ArchiveFileTransfer.Build(project, f.Work, f.Archive,
            new("Copy", "Original project", true, true, true, false), [f.Media], [], default);
        var local = Path.Combine("CacheClip", Path.GetFileName(f.Cache));
        var externalRoot = Path.Combine("External Media_1", "CacheClip");
        Assert.AreEqual(local, plan.Files.Single(x => x.Source == f.Cache).Relative);
        Assert.AreEqual(Path.Combine(externalRoot, Path.GetFileName(duplicate)), plan.Files.Single(x => x.Source == duplicate).Relative);
        Assert.AreEqual(Path.Combine(externalRoot, "OptimizedMedia", Path.GetFileName(duplicateOptimized)), plan.Files.Single(x => x.Source == duplicateOptimized).Relative);
        Assert.AreEqual(Path.Combine("CacheClip", "OptimizedMedia", Path.GetFileName(f.Optimized)), plan.Files.Single(x => x.Source == f.Optimized).Relative);
        Assert.AreEqual(Path.Combine("External Media", "user.txt"), plan.Files.Single(x => x.Source == userFile).Relative);
        Assert.AreEqual(Path.Combine(plan.Destination, externalRoot), plan.CacheFolder);
        Assert.AreEqual(Path.Combine(plan.CacheFolder, "OptimizedMedia"), plan.WorkingFolders[project.Id].Optimized);
    }

    [TestMethod]
    public async Task MoveRetainsExternalProxyAndOptimizedMedia()
    {
        using var f = new Fixture();
        var externalProxy = Path.Combine(Path.GetDirectoryName(f.External)!, "ProxyMedia");
        var externalCache = Path.Combine(Path.GetDirectoryName(f.External)!, "CacheClip");
        var proxy = Path.Combine(externalProxy, "other.mov");
        var optimized = Path.Combine(externalCache, "OptimizedMedia", "other.cache");
        Fixture.Put(proxy, "keep proxy");
        Fixture.Put(optimized, "keep optimized");
        var project = f.Project with { OfflineProxyPath = externalProxy, OfflineCachePath = externalCache };
        CollectionAssert.AreEquivalent(new[] { "Proxy Media", "Render Cache", "Optimized Media" }, ArchiveFileTransfer.RetainedWorkingMedia(project));
        var result = await new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        Assert.AreEqual("keep proxy", File.ReadAllText(proxy));
        Assert.AreEqual("keep optimized", File.ReadAllText(optimized));
    }

    [TestMethod]
    public async Task MoveRetainsWorkingFolderIfNativeRemovalTouchesOriginalCache()
    {
        using var f = new Fixture();
        var id = Guid.NewGuid().ToString();
        var cache = Path.Combine(Path.GetDirectoryName(f.Cache)!, id, "render.dvcc");
        Fixture.Put(cache, "render");
        var resolve = new FakeResolve(f) { NativeCleanup = () => File.Delete(cache) };
        var project = f.Project with { Id = id, OfflineCachePath = Path.GetDirectoryName(f.Cache) };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, true, false, true), null, default, false);
        Assert.IsFalse(result.SourceRemoved, result.Warning);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.IsTrue(File.Exists(Path.Combine(result.Folder, "CacheClip", id, "render.dvcc")));
    }

    [TestMethod]
    public async Task MoveRetainsOriginalWhenTemporaryCleanupIsNotSafe()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f) { CleanupWarning = "Cleanup could not be verified" };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsFalse(resolve.Removed);
        Assert.IsTrue(File.Exists(f.Media));
        StringAssert.Contains(result.Warning!, "Cleanup could not be verified");
    }

    [TestMethod]
    public void ResolveBridgeNeverDeletesProjectFolders()
    {
        var script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "ResolveArchive.py"));
        Assert.DoesNotContain(".DeleteFolder(", script);
        StringAssert.Contains(script, "pm.DeleteProject(request[\"SourceName\"])");
    }

    [TestMethod]
    [DataRow("source-new")]
    [DataRow("source-same-timestamp")]
    [DataRow("excluded-cache")]
    [DataRow("drp")]
    [DataRow("manifest")]
    [DataRow("archive-new")]
    public async Task FinalMoveRecheckRetainsOriginalOnLateChange(string change)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        void Change(string progress)
        {
            if (progress != "Rechecking original before Move") return;
            var target = Path.Combine(f.Archive, "Moved");
            switch (change)
            {
                case "source-new": Fixture.Put(Path.Combine(f.Root, "new.mov"), "new"); break;
                case "source-same-timestamp":
                    var timestamp = File.GetLastWriteTimeUtc(f.Media);
                    File.WriteAllText(f.Media, "edit");
                    File.SetLastWriteTimeUtc(f.Media, timestamp);
                    break;
                case "excluded-cache":
                    var cacheTimestamp = File.GetLastWriteTimeUtc(f.Cache);
                    File.WriteAllText(f.Cache, "alter");
                    File.SetLastWriteTimeUtc(f.Cache, cacheTimestamp);
                    break;
                case "drp": File.AppendAllText(Path.Combine(target, "project.drp"), "changed"); break;
                case "manifest": File.AppendAllText(Path.Combine(target, ArchiveExecution.Manifest), "changed"); break;
                case "archive-new": Fixture.Put(Path.Combine(target, "unexpected.txt"), "new"); break;
            }
        }
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), Change, default, false);
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsFalse(resolve.Removed);
        Assert.IsTrue(Directory.Exists(f.Root));
    }

    [TestMethod]
    public async Task QuarantineCollisionNeverFallsBackToDeletingActiveFolder()
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f);
        resolve.NativeCleanup = () =>
        {
            var journal = Directory.GetFiles(f.Archive, ".archive-move-*.jsonl").Single();
            using var prepared = System.Text.Json.JsonDocument.Parse(File.ReadLines(journal).First());
            var quarantine = prepared.RootElement.GetProperty("Detail").GetProperty("Quarantine").GetString()!;
            Directory.CreateDirectory(quarantine);
            Fixture.Put(Path.Combine(quarantine, "unrelated.txt"), "keep");
        };
        var result = await new ArchiveExecution(resolve).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsFalse(result.SourceRemoved);
        Assert.IsTrue(Directory.Exists(f.Root));
        Assert.AreEqual("main", File.ReadAllText(f.Media));
        StringAssert.Contains(result.Warning!, "Recovery log");
    }

    [TestMethod]
    public async Task MoveJournalRecordsVerifiedRemovalAndQuarantinePhases()
    {
        using var f = new Fixture();
        var result = await new ArchiveExecution(new FakeResolve(f)).ExecuteAsync(f.Project, f.Work, f.Archive, "",
            new("Moved", "Original project", false, false, false, true), null, default, false);
        Assert.IsTrue(result.SourceRemoved, result.Warning);
        var journal = Directory.GetFiles(f.Archive, ".archive-move-*.jsonl").Single();
        var log = File.ReadAllText(journal);
        StringAssert.Contains(log, "before-project-removal");
        StringAssert.Contains(log, "project-removed");
        StringAssert.Contains(log, "before-quarantine");
        StringAssert.Contains(log, "quarantined");
        StringAssert.Contains(log, "complete");
    }

    [TestMethod]
    [DataRow("relink")]
    [DataRow("hash")]
    [DataRow("remove")]
    [DataRow("changed")]
    [DataRow("missing")]
    [DataRow("shared")]
    [DataRow("collision")]
    public async Task FailureNeverRemovesSource(string failure)
    {
        using var f = new Fixture();
        var resolve = new FakeResolve(f)
        {
            FailRelink = failure == "relink", AlterTarget = failure == "hash",
            FailRemove = failure == "remove", AlterSource = failure == "changed"
        };
        var project = failure == "shared" ? f.Project with { Shared = true } : f.Project;
        if (failure == "missing") File.Delete(f.External);
        if (failure == "collision") Fixture.Put(Path.Combine(f.Archive, "Moved", "untouched"), "original");
        try
        {
            var result = await new ArchiveExecution(resolve).ExecuteAsync(project, f.Work, f.Archive, "",
                new("Moved", "Original project", false, false, false, true), null, default, false);
            Assert.IsFalse(result.SourceRemoved);
            Assert.IsNotNull(result.Warning);
        }
        catch (IOException) { }
        Assert.IsFalse(resolve.Removed);
        Assert.IsTrue(File.Exists(f.Media));
        Assert.AreEqual("main", File.ReadAllText(f.Media));
        if (failure == "collision")
            Assert.AreEqual("original", File.ReadAllText(Path.Combine(f.Archive, "Moved", "untouched")));
        if (failure is "relink" or "hash")
            Assert.IsEmpty(ArchivedProjects.Scan(f.Archive).Projects);
    }
}
