using System.Buffers.Binary;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models;
using DaVinciResolveWorkflowTool.ViewModels;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public sealed class ProjectCatalogTests
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory();
    private string Library => Path.Combine(temp.FullName, "Library");
    private string Work => Path.Combine(temp.FullName, "Work");
    private string Root => Path.Combine(Work, "Černý les");
    private string Clip => Path.Combine(Root, "raw", "a.mov");

    [TestInitialize]
    public void Setup() => Directory.CreateDirectory(Path.GetDirectoryName(Clip)!);

    [TestCleanup]
    public void Cleanup() => temp.Delete(true);

    private string Fixture(string name, params string[] paths)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Library, "Users", "guest",
            "Projects", "Nested", Guid.NewGuid().ToString()));
        var path = Path.Combine(folder.FullName, "Project.db");
        Execute(path, $"""
            CREATE TABLE SM_Project(ProjectName TEXT, SM_Project_id TEXT, LastModTimeInSecs INTEGER);
            INSERT INTO SM_Project VALUES ('{name}', 'p1', 1700000000);
            CREATE TABLE Sm2Timeline(Name TEXT, Sequence INTEGER);
            CREATE TABLE Sm2Sequence(Sm2Sequence_id INTEGER, Resolution BLOB, FrameRate BLOB);
            INSERT INTO Sm2Sequence VALUES (1, NULL, NULL), (2, NULL, NULL),
                (3, X'00000000000004BF0000000000000870', X'00000000000049400000000000000000');
            INSERT INTO Sm2Timeline VALUES ('A', 1), ('B', 2);
            CREATE TABLE Sm2TiItem(MediaFilePath TEXT);
            """);
        foreach (var media in paths)
            Execute(path, "INSERT INTO Sm2TiItem VALUES ($path)", media);
        return path;
    }

    private static void Execute(string file, string sql, string media = "")
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$path", media);
        command.ExecuteNonQuery();
    }

    private static void Pool(string db, params string[] media)
    {
        Execute(db, """
            CREATE TABLE Sm2MpMedia(Sm2MpMedia_id INTEGER, Video INTEGER);
            CREATE TABLE BtVideoInfo(BtVideoInfo_id INTEGER, EmbeddedAudio INTEGER, Clip BLOB);
            CREATE TABLE BtAudioInfo(BtAudioInfo_id INTEGER, Sm2MpMedia_id INTEGER, Clip BLOB);
            """);
        for (int i = 0; i < media.Length; i++)
        {
            var blob = MediaPoolPathsTests.Blob(Path.GetDirectoryName(media[i])!, Path.GetFileName(media[i]));
            Execute(db, $"INSERT INTO Sm2MpMedia VALUES ({i+1},{i+1}); INSERT INTO BtVideoInfo VALUES ({i+1},NULL,X'{Convert.ToHexString(blob)}')");
        }
    }

    [TestMethod]
    public void OnlyProvenPrivateTransferCopiesAreExcludedFromMembership()
    {
        var scratch = Directory.CreateTempSubdirectory("resolve-archive-");
        try
        {
            var cleanup = Directory.CreateDirectory(Path.Combine(scratch.FullName, "cleanup-test"));
            var cache = Directory.CreateDirectory(Path.Combine(cleanup.FullName, "CacheClip")).FullName;
            var gallery = Directory.CreateDirectory(Path.Combine(cleanup.FullName, "Gallery")).FullName;
            var folder = Path.Combine(Library, "Users", "guest", "Projects", "__WorkflowTool_ArchiveTransfer_" + new string('a',32), "copy");
            var copy = new ProjectArchiverDataModel("copy", "id", [Root], 1, 0, 1, null)
                { ProjectFileFolder = folder, OfflineCachePath = cache, OfflineGalleryPath = gallery };
            Assert.IsTrue(ProjectArchiverService.IsProvenPrivateTransfer(copy, Library));
            Assert.IsFalse(ProjectArchiverService.IsProvenPrivateTransfer(copy with { ProjectFileFolder = folder.Replace("__WorkflowTool_ArchiveTransfer_", "UserProject_") }, Library));
            Assert.IsFalse(ProjectArchiverService.IsProvenPrivateTransfer(copy with { OfflineGalleryPath = Root }, Library));
            Assert.IsFalse(ProjectArchiverService.IsProvenPrivateTransfer(copy with { OfflineCachePath = null }, Library));
        }
        finally { scratch.Delete(true); }
    }

    [TestMethod]
    public void CountsUnusedPoolMediaAndKeepsTimelineCountSeparate()
    {
        var unused = Path.Combine(temp.FullName, "unused.mov");
        var otherRoot = Path.Combine(Work, "Other", "interview.mov");
        var db = Fixture("Edit", Clip, unused);
        Pool(db, Clip, unused, otherRoot, otherRoot);
        var p = new ProjectArchiverService().Scan(Library, Work).Projects.Single();
        Assert.AreEqual(2, p.MediaCount);
        Assert.AreEqual(3, p.UniqueMediaCount);
        Assert.AreEqual(2, p.ExternalCount);
        Assert.AreEqual(Root, p.Roots.Single());
        Assert.IsTrue(p.MediaPoolComplete);
        CollectionAssert.AreEquivalent(new[] { Clip, unused, otherRoot }, p.AllMediaPaths);
    }

    [TestMethod]
    public void CommonExternalMediaDoesNotMakeDifferentProjectFoldersShared()
    {
        var common = Path.Combine(temp.FullName, "Downloads", "logo.png");
        var first = Fixture("First", Clip, common);
        Pool(first, Clip, common);
        var other = Path.Combine(Work, "Other", "b.mov");
        foreach (var path in new[] { Clip, common, other })
        { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "synthetic"); }
        var second = Fixture("Second", other, common);
        Execute(second, "UPDATE SM_Project SET SM_Project_id='p2'");
        Pool(second, other, common);
        var projects = new ProjectArchiverService().Scan(Library, Work).Projects;
        Assert.HasCount(2, projects);
        Assert.IsTrue(projects.All(p => !p.Shared && p.ExternalCount == 1));
        foreach (var project in projects)
            ArchiveExecution.CheckShared(project, Work, Library, default);
    }

    [TestMethod]
    public void MissingExternalReferencesDoNotBlockAnIndependentProjectMove()
    {
        File.WriteAllText(Clip, "synthetic");
        var first = Fixture("First", Clip); Pool(first, Clip);
        var other = Path.Combine(Work, "Other", "b.mov");
        Directory.CreateDirectory(Path.GetDirectoryName(other)!); File.WriteAllText(other, "synthetic");
        var missing = Path.Combine(temp.FullName, "Removed media", "missing.mov");
        var second = Fixture("Second", other, missing);
        Execute(second, "UPDATE SM_Project SET SM_Project_id='p2'"); Pool(second, other, missing);
        var projects = new ProjectArchiverService().Scan(Library, Work).Projects;
        ArchiveExecution.CheckShared(projects.Single(p => p.Name == "First"), Work, Library, default);
        Assert.IsFalse(PhysicalPathSafety.ReferenceMayUseRoot(Root, missing));
        Assert.IsTrue(PhysicalPathSafety.ReferenceMayUseRoot(Root, Path.Combine(Root, "missing.mov")));
        Assert.ThrowsExactly<FileNotFoundException>(() => PhysicalPathSafety.ResolveReference(missing, out _));
    }

    [TestMethod]
    public void ExistingAndMissingReferencesThroughAnAliasIntoProjectStayProtected()
    {
        File.WriteAllText(Clip, "synthetic");
        var alias = Path.Combine(temp.FullName, "alias");
        ArchiveExecutionTests.CreateJunction(alias, Root);
        try
        {
            Assert.IsTrue(PhysicalPathSafety.ReferenceMayUseRoot(Root, Path.Combine(alias, "raw", "a.mov")));
            Assert.IsTrue(PhysicalPathSafety.ReferenceMayUseRoot(Root, Path.Combine(alias, "raw", "missing.mov")));
        }
        finally { Directory.Delete(alias); }
    }

    [TestMethod]
    public void IncompletePoolIsNoneButVerifiedEmptyPoolIsZero()
    {
        var db = Fixture("Edit", Clip);
        var service = new ProjectArchiverService();
        var unknown = service.Scan(Library, Work).Projects.Single();
        Assert.AreEqual("Unique media paths   None", unknown.UniqueMediaPathLabel);
        Assert.AreEqual("External paths   None", unknown.ExternalPathLabel);
        Assert.IsTrue(unknown.IncompleteMediaPaths && unknown.ExternalPathWarning);
        Pool(db);
        var complete = service.Scan(Library, Work).Projects.Single();
        Assert.AreEqual("Unique media paths   1", complete.UniqueMediaPathLabel);
        Assert.AreEqual("External paths   0", complete.ExternalPathLabel);
        Assert.IsFalse(complete.IncompleteMediaPaths || complete.ExternalPathWarning);
    }

    [TestMethod]
    public void FailedTimelineInventoryRemainsVisibleFromMediaPoolButShowsNone()
    {
        var db = Fixture("Edit", Clip);
        Pool(db, Clip);
        Execute(db, "ALTER TABLE Sm2TiItem RENAME COLUMN MediaFilePath TO Unknown");
        var project = new ProjectArchiverService().Scan(Library, Work).Projects.Single();
        Assert.AreEqual("Unique timeline paths   None", project.TimelinePathLabel);
        Assert.AreEqual("Unique media paths   None", project.UniqueMediaPathLabel);
        Assert.AreEqual(Root, project.Roots.Single());
        Assert.IsTrue(project.IncompleteTimelinePaths && project.IncompleteMediaPaths);
    }

    [TestMethod]
    public void PoolOnlyProjectIsSharedAndBlocksSingleMove()
    {
        var db = Fixture("Edit", Clip);
        Pool(db, Clip);
        var service = new ProjectArchiverService();
        var original = service.Scan(Library, Work).Projects.Single();
        ArchiveExecution.CheckShared(original, Work, Library, default);
        var second = Fixture("New Project");
        Execute(second, "DELETE FROM Sm2Timeline; UPDATE SM_Project SET SM_Project_id='p2'");
        Pool(second, Clip);
        var projects = service.Scan(Library, Work).Projects;
        Assert.HasCount(2, projects);
        Assert.IsTrue(projects.All(p => p.Shared));
        var emptyTimeline = projects.Single(p => p.Id == "p2");
        Assert.AreEqual(0L, emptyTimeline.Timelines);
        Assert.AreEqual(0, emptyTimeline.MediaCount);
        Assert.AreEqual(1, emptyTimeline.UniqueMediaCount);
        Assert.AreEqual(Root, emptyTimeline.Roots.Single());
        Assert.ThrowsExactly<IOException>(() => ArchiveExecution.CheckShared(original, Work, Library, default));
    }

    [TestMethod]
    public void UnmappedIncompletePoolBlocksMove()
    {
        var db = Fixture("Edit", Clip);
        Pool(db, Clip);
        var service = new ProjectArchiverService();
        var original = service.Scan(Library, Work).Projects.Single();
        var hidden = Fixture("Hidden", Path.Combine(temp.FullName, "outside.mov"));
        Execute(hidden, "UPDATE SM_Project SET SM_Project_id='p2'");
        Assert.HasCount(1, service.Scan(Library, Work).Projects);
        Assert.HasCount(2, service.Scan(Library, Work, includeUnmapped: true).Projects);
        Assert.ThrowsExactly<IOException>(() => ArchiveExecution.CheckShared(original, Work, Library, default));
    }

    [TestMethod]
    public void FiltersBySegmentNormalizesAndKeepsSharedProjects()
    {
        var outside = Path.Combine(Work + "shop", "other", "a.mov");
        Fixture("Other", outside, "", "relative/file.mov", Path.Combine(Work, "..", "b.mov"));
        Fixture("One", Clip, Path.Combine(Root, "raw", "..", "raw", "a.mov"), outside, "");
        Fixture("Two", OperatingSystem.IsWindows() ? Clip.ToUpperInvariant() : Clip);
        Fixture("Three", Clip, Path.Combine(Work, "B", "b.mov"));
        var result = new ProjectArchiverService().Scan(Library, Work);
        Assert.AreEqual(0, result.Warnings);
        Assert.HasCount(3, result.Projects);
        Assert.IsTrue(result.Projects.All(p => p.Shared));
        var one = result.Projects.Single(p => p.Name == "One");
        Assert.AreEqual(2, one.MediaCount);
        Assert.AreEqual(1, one.ExternalCount);
        Assert.AreEqual(2L, one.Timelines);
        Assert.AreEqual("p1", one.Id);
        Assert.AreEqual(1700000000L, one.Modified?.ToUnixTimeSeconds());
        Assert.AreEqual(Root, ProjectArchiverService.OpenTarget(one)?.FullName);
        var ambiguous = result.Projects.Single(p => p.Name == "Three");
        Assert.HasCount(2, ambiguous.Roots);
        Assert.IsNull(ProjectArchiverService.OpenTarget(ambiguous));
        Assert.AreEqual(2, ProjectArchiverService.SizeGroups(result.Projects).Single().Count());
    }

    [TestMethod]
    public void IncompleteSchemaIsReportedAndSourceUntouched()
    {
        Execute(Fixture("Bad", Clip), "ALTER TABLE Sm2TiItem RENAME COLUMN MediaFilePath TO Unknown");
        Execute(Fixture("Missing", Clip), "DROP TABLE SM_Project");
        var db = Fixture("Partial", Clip);
        Execute(db, "DROP TABLE Sm2Timeline; ALTER TABLE SM_Project DROP COLUMN LastModTimeInSecs");
        var before = File.ReadAllBytes(db);
        var stamp = File.GetLastWriteTimeUtc(db);
        var result = new ProjectArchiverService().Scan(Library, Work);
        Assert.AreEqual(3, result.Warnings);
        Assert.IsNull(result.Projects.Single().Timelines);
        Assert.IsNull(result.Projects.Single().Modified);
        CollectionAssert.AreEqual(before, File.ReadAllBytes(db));
        Assert.AreEqual(stamp, File.GetLastWriteTimeUtc(db));
        Assert.HasCount(1, Directory.GetFiles(Path.GetDirectoryName(db)!));
    }

    [TestMethod]
    public void SkipsSidecarsAndExclusiveLocks()
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
            File.WriteAllText(Fixture("Busy", Clip) + suffix, "");
        using var locked = File.Open(Fixture("Locked", Clip), FileMode.Open, FileAccess.Read, FileShare.None);
        var result = new ProjectArchiverService().Scan(Library, Work);
        Assert.AreEqual(4, result.Warnings);
        Assert.IsEmpty(result.Projects);
    }

    [TestMethod]
    public void MeasuresNestedFilesAndReportsMissingOrLinkedFolders()
    {
        File.WriteAllBytes(Clip, new byte[1000]);
        File.WriteAllBytes(Path.Combine(Root, "b"), new byte[24]);
        Fixture("Test", Clip);
        var p = new ProjectArchiverService().Scan(Library, Work).Projects.Single();
        Assert.AreEqual(string.Empty, p.CardFolderLabel);
        Assert.AreEqual("-- B", p.Size);
        p.SetSize(ProjectArchiverService.Measure(Root));
        Assert.AreEqual("1 KB", p.Size);
        Assert.IsTrue(p.CanOpen);
        Directory.Move(Root, Root + "2");
        Assert.IsNull(ProjectArchiverService.OpenTarget(p));
        p.SetSize(ProjectArchiverService.Measure(Root));
        Assert.AreEqual("?? B", p.Size);
        Assert.IsFalse(p.CanOpen);
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(Root, Root + "2");
            Assert.IsNull(ProjectArchiverService.Measure(Root));
            Directory.CreateSymbolicLink(Path.Combine(Library, "Users", "alias"),
                Path.Combine(Library, "Users", "guest"));
            Assert.HasCount(1, new ProjectArchiverService().Scan(Library, Work).Projects);
        }
    }

    [TestMethod]
    public async Task PanelSeparatesCardSelectionFromDetailsAndClearsOnRefresh()
    {
        var model = new ProjectArchiverViewModel();
        var first = new ProjectArchiverDataModel("Edit", "a", [Root], 1, 0, 1, null);
        var second = first with { Name = "Color", Id = "b" };
        Assert.IsFalse(model.HasSelection);
        model.SelectCard(first);
        Assert.IsTrue(model.ShowArchiveSettings);
        Assert.IsFalse(model.ShowDetails);
        model.ToggleDetails(first);
        Assert.IsTrue(first.DetailsActive);
        Assert.IsFalse(model.ShowArchiveSettings);
        model.ToggleDetails(second);
        Assert.IsFalse(first.DetailsActive);
        Assert.IsTrue(second.DetailsActive);
        Assert.AreSame(second, model.SelectedProject);
        model.SelectCard(second);
        Assert.IsFalse(second.DetailsActive);
        Assert.IsTrue(model.ShowArchiveSettings);
        model.ClosePanel();
        Assert.IsNull(model.SelectedProject);
        model.ToggleDetails(first);
        model.ToggleDetails(first);
        Assert.IsFalse(model.HasSelection);
        model.ToggleDetails(second);
        await model.RefreshAsync();
        Assert.IsFalse(second.DetailsActive);
        Assert.IsFalse(model.HasSelection);
        Assert.IsFalse(model.ShowArchiveSettings);
        Assert.IsFalse(model.ShowDetails);
    }

    [TestMethod]
    public async Task ArchiveSettingsAreScopedToActiveSelectionAndReset()
    {
        var model = new ProjectArchiverViewModel();
        var active = new ProjectArchiverDataModel("Resolve name", "id", [Root], 0, 0, 0, null);
        var archived = active with { IsArchived = true };
        model.SelectCard(active);
        Assert.IsTrue(model.ShowArchiveSettings);
        Assert.AreEqual(Path.GetFileName(Root), model.FolderNamePlaceholder);
        Assert.AreEqual("Off", model.UnifyNamesLabel);
        Assert.AreEqual(Path.GetFileName(Root), model.PlannedArchiveName);
        Assert.IsFalse(model.ChangeProjectName);
        model.ChangeProjectName = true;
        model.NewProjectName = "   ";
        Assert.IsNull(model.RequestedName);
        Assert.AreEqual(Path.GetFileName(Root), model.PlannedArchiveName);
        bool notified = false;
        model.PropertyChanged += (_, _) => notified = true;
        model.NewProjectName = " New name ";
        Assert.IsTrue(notified);
        Assert.AreEqual("New name", model.PlannedArchiveName);
        Assert.AreEqual("New name", model.RequestedName);
        model.CycleNames();
        Assert.IsFalse(model.ChangeProjectName);
        Assert.AreEqual("Use Resolve Project Name", model.UnifyNamesLabel);
        Assert.AreEqual("Resolve name", model.PlannedArchiveName);
        model.CycleNames();
        Assert.AreEqual("Use Project Folder Name", model.UnifyNamesLabel);
        Assert.AreEqual(Path.GetFileName(Root), model.PlannedArchiveName);
        model.CycleNames();
        Assert.AreEqual("Off", model.UnifyNamesLabel);
        model.CycleNames();
        model.ChangeProjectName = true;
        Assert.AreEqual("Off", model.UnifyNamesLabel);
        model.IncludeProxy = true;
        model.ProxyInfo = true;
        Assert.IsTrue(model.IncludeProxy);
        Assert.IsTrue(model.ProxyInfo);
        Assert.AreEqual("Calculating…", model.ArchiveEstimate);
        active.SetSize(1073741824);
        StringAssert.Contains(model.ArchiveEstimate, "1 GB");

        StringAssert.Contains(model.ArchiveEstimate, "unavailable");
        var estimate = model.ArchiveEstimate;
        model.IncludeCache = true;
        model.IncludeOptimized = true;
        Assert.AreEqual(estimate, model.ArchiveEstimate, "Unknown classifications must not be counted twice.");

        model.ProxyInfo = false;
        Assert.IsFalse(model.ProxyInfo);
        model.ClosePanel();
        model.SelectCard(active);
        Assert.IsFalse(model.IncludeProxy);
        Assert.IsFalse(model.ProxyInfo);
        Assert.IsFalse(model.ChangeProjectName);
        Assert.AreEqual("", model.NewProjectName);
        model.SelectCard(archived);
        Assert.IsFalse(model.ShowArchiveSettings);
        Assert.IsTrue(model.ShowRestoreSettings);
        Assert.IsFalse(model.ShowDetails);
        await model.SetModeAsync(true);
        Assert.IsFalse(model.HasSelection);
        model.Dispose();
    }

    [TestMethod]
    public async Task CatalogReportsSingularAndPluralProjectCounts()
    {
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        {
            ProjectFolder = Work,
            ResolveProjectFilesFolder = Library
        };
        var model = new ProjectArchiverViewModel(settings);
        Fixture("A", Clip);
        await model.RefreshAsync();
        Assert.AreEqual("1 Project Available to Archive", model.Status);
        Fixture("B", Clip);
        await model.RefreshAsync();
        Assert.AreEqual("2 Projects Available to Archive", model.Status);
    }

    [TestMethod]
    public async Task RefreshPublishesCardsBeforeSizingAndDiscardsCancelledResults()
    {
        Fixture("First", Clip);
        Fixture("Second", Clip);
        File.WriteAllBytes(Clip, new byte[128]);
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        {
            ProjectFolder = Work,
            ResolveProjectFilesFolder = Library
        };
        var model = new ProjectArchiverViewModel(settings);
        ProjectArchiverDataModel[]? cancelled = null;
        model.PropertyChanged += (_, _) =>
        {
            if (model.Projects.Length == 0 || cancelled != null) return;
            cancelled = model.Projects;
            model.Cancel();
        };
        await model.RefreshAsync();
        await model.RefreshAsync();
        Assert.IsNotNull(cancelled);
        Assert.IsTrue(cancelled.All(p => p.Size == "-- B"));
        Assert.HasCount(2, model.Projects);
        Assert.IsTrue(model.Projects.All(p => p.Size == "128 B"));
        Assert.AreEqual(128L, model.Capacity.Projects);
        Assert.IsFalse(model.Capacity.Pending);
        Assert.IsFalse(model.Capacity.Incomplete);
        Assert.IsTrue(model.Capacity.Ready);
    }

    [TestMethod]
    public void ReadsOnlyTimelineSequencesAndListsDistinctValidFormats()
    {
        var db = Fixture("Formats", Clip);
        ProjectArchiverDataModel Scan() => new ProjectArchiverService().Scan(Library, Work).Projects.Single();
        var empty = Scan();
        Assert.AreEqual("Resolution unavailable", empty.ResolutionLabel);
        Assert.AreEqual("Frame rate unavailable", empty.FpsLabel);
        Execute(db, """
            UPDATE Sm2Sequence SET Resolution=X'0000000000000F000000000000000870',
                FrameRate=X'00000000000039400000000000000000' WHERE Sm2Sequence_id=1;
            UPDATE Sm2Sequence SET Resolution=zeroblob(16),
                FrameRate=X'00000000000039400000000000000000' WHERE Sm2Sequence_id=2;
            """);
        var single = Scan();
        Assert.AreEqual("3840 × 2160", single.ResolutionLabel);
        Assert.AreEqual("25 fps", single.FpsLabel);
        Execute(db, """
            UPDATE Sm2Sequence SET Resolution=X'00000000000008700000000000000F00',
                FrameRate=X'00000000000049400000000000000000' WHERE Sm2Sequence_id=2;
            """);
        var mixed = Scan();
        Assert.AreEqual("Mixed resolutions", mixed.ResolutionLabel);
        Assert.AreEqual("Mixed frame rates", mixed.FpsLabel);
        Assert.AreEqual("2160 × 3840, 3840 × 2160", mixed.ResolutionDetail);
        Assert.AreEqual("25 fps, 50 fps", mixed.FpsDetail);
    }

    [TestMethod]
    public void RejectsUnknownEncodingsAndToleratesMissingSequenceSchema()
    {
        var db = Fixture("Unknown", Clip);
        Execute(db, """
            UPDATE Sm2Sequence SET Resolution=X'0000000000000F00000000000000087000',
                FrameRate=X'00000000000039400000000000000001' WHERE Sm2Sequence_id=1;
            UPDATE Sm2Sequence SET Resolution=X'FFFFFFFFFFFFFFFF0000000000000870',
                FrameRate=X'000000000000F87F0000000000000000' WHERE Sm2Sequence_id=2;
            """);
        var service = new ProjectArchiverService();
        var project = service.Scan(Library, Work).Projects.Single();
        Assert.IsEmpty(project.Resolutions);
        Assert.IsEmpty(project.Rates);
        foreach (var sql in new[] { "ALTER TABLE Sm2Sequence DROP COLUMN FrameRate", "DROP TABLE Sm2Sequence" })
        {
            Execute(db, sql);
            var result = service.Scan(Library, Work);
            Assert.AreEqual(1, result.Warnings);
            Assert.AreEqual(2L, result.Projects.Single().Timelines);
            Assert.IsEmpty(result.Projects.Single().Rates);
        }
    }

    [TestMethod]
    public void SharedAndAmbiguousRootsPreserveResolveNamesAndIdentities()
    {
        Fixture("First edit", Clip);
        Execute(Fixture("Second edit", Clip), "UPDATE SM_Project SET SM_Project_id='p2'");
        Fixture("2026_01_02 Conflict", Clip, Path.Combine(Work, "Other", "b.mov"));
        var projects = new ProjectArchiverService().Scan(Library, Work).Projects;
        var shared = projects.Where(p => p.Roots.Length == 1 && p.Roots[0] == Root).OrderBy(p => p.Id).ToArray();
        Assert.HasCount(2, shared);
        Assert.IsTrue(shared.All(p => p.Shared && p.CardFolderLabel == "Shared"));
        Assert.AreEqual(("First edit", "p1"), (shared[0].Name, shared[0].Id));
        Assert.AreEqual(("Second edit", "p2"), (shared[1].Name, shared[1].Id));
        var conflict = projects.Single(p => p.Roots.Length > 1);
        Assert.AreEqual("Shared", conflict.CardFolderLabel);
        Assert.AreEqual("Ambiguous", conflict.Size);
        Assert.AreEqual("Project Folder · Ambiguous · Shared", conflict.FolderLabel);
        Assert.AreEqual("2026_01_02 Conflict", conflict.Name);
        Assert.AreEqual(new DateOnly(2026, 1, 2), conflict.NameDate);
    }

    [TestMethod]
    public void SortsByResolveNamesAndDatesRegardlessOfFolderNames()
    {
        Fixture("2025_03_04 Later", Path.Combine(Work, "2020_01_01 A", "a.mov"));
        Fixture("2024_02_29 Earlier", Path.Combine(Work, "Z", "a.mov"));
        Fixture("2023_02_29 Invalid", Path.Combine(Work, "2019_01_01 B", "a.mov"));
        var projects = new ProjectArchiverService().Scan(Library, Work).Projects;
        string[] Sorted(int mode) => ProjectArchiverViewModel.Sort(projects, mode)
            .Select(p => p.Name).ToArray();
        CollectionAssert.AreEqual(new[] { "2024_02_29 Earlier", "2025_03_04 Later", "2023_02_29 Invalid" }, Sorted(0));
        CollectionAssert.AreEqual(new[] { "2023_02_29 Invalid", "2024_02_29 Earlier", "2025_03_04 Later" }, Sorted(1));
        CollectionAssert.AreEqual(new[] { "2025_03_04 Later", "2024_02_29 Earlier", "2023_02_29 Invalid" }, Sorted(2));
        Assert.IsNull(projects.Single(p => p.Name == "2023_02_29 Invalid").NameDate);
    }

    [TestMethod]
    public void DetailsKeepLibraryAndWorkingFoldersSeparate()
    {
        var file = Fixture("Edit", Clip, Path.Combine(temp.FullName, "external.mov"));
        Fixture("Grade", Clip);
        var projects = new ProjectArchiverService().Scan(Library, Work).Projects;
        var edit = projects.Single(p => p.Name == "Edit");
        Assert.AreEqual(Path.GetDirectoryName(file), edit.ProjectFileFolder);
        Assert.AreEqual(Root, edit.Roots.Single());
        Assert.AreEqual("Project Folder · Shared", edit.FolderLabel);
        Assert.IsTrue(edit.HasExternalPaths);
        Assert.IsFalse(projects.Single(p => p.Name == "Grade").HasExternalPaths);
        Assert.AreEqual("Last modified   Unavailable", (edit with { Modified = null }).ModifiedLabel);
    }

    [TestMethod]
    public void SortsRealDatesBeforeUndatedNames()
    {
        string[] names = ["Z", "2024_02_29 A", "2023_02_29", "2022_01_01", "A"];
        var items = names.Select(n => new ProjectArchiverDataModel(n, "", [], 0, 0, null, null)).ToArray();
        CollectionAssert.AreEqual(new[] { names[3], names[1], names[2], "A", "Z" },
            ProjectArchiverViewModel.Sort(items, 0).Select(p => p.Name).ToArray());
        Assert.AreEqual(names[2], ProjectArchiverViewModel.Sort(items, 1)[1].Name);
        Assert.AreEqual("Z", ProjectArchiverViewModel.Sort(items, 2)[0].Name);
    }

    private static byte[] SetupBlob(byte[] message)
    {
        using var encoder = new ZstdSharp.Compressor();
        var frame = encoder.Wrap(message).ToArray();
        byte[] blob = [.. Convert.FromHexString(
            "00000001000000020000000e00530065007400750070004200410000000c0000000000000000010000000081"),
            .. frame];
        BinaryPrimitives.WriteInt32BigEndian(blob.AsSpan(31), frame.Length + 9);
        BinaryPrimitives.WriteInt32BigEndian(blob.AsSpan(39), frame.Length + 1);
        return blob;
    }

    private ProjectArchiverDataModel ReadSetup(byte[] blob)
    {
        var file = Fixture("Setup", Clip);
        Execute(file, $"CREATE TABLE SM_Config(FieldsBlob BLOB); INSERT INTO SM_Config VALUES (X'{Convert.ToHexString(blob)}')");
        return new ProjectArchiverService().Scan(Library, Work).Projects.Single();
    }

    [TestMethod]
    [DataRow(45, 10, 3840, 1920)]
    [DataRow(45, 8, 3840, 1606)]
    [DataRow(109, 10, 1920, 1080)]
    [DataRow(45, 12, 3840, 1920)]
    public void ReadsOnlyVerifiedMonitoringDepthsAndLocalCreationTime(int format, int bits, int width, int height)
    {
        var output = new byte[196];
        output[7] = 5;
        output[15] = (byte)format;
        output[63] = (byte)bits;
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(94), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(102), (ushort)height);
        output[122] = 0x80;
        output[123] = 0x3f;
        output.AsSpan(128, 4).Fill(0xff);
        output[139] = 1;
        output[146] = 0x02;
        output[147] = 0x21;
        output[191] = output[195] = 0x3f;
        var project = ReadSetup(SetupBlob([8, 1, 0xea, 7, 20, .. "Feb 29 2024 13:04:05"u8,
            0xda, 14, 0xc4, 1, .. output]));
        Assert.AreEqual(new DateTime(2024, 2, 29, 13, 4, 5), project.Created);
        Assert.AreEqual(DateTimeKind.Unspecified, project.Created?.Kind);
        Assert.AreEqual(bits == 12 ? null : (int?)bits, project.MonitoringBits);
        Assert.AreEqual(bits == 12 ? "Bit depth unavailable" : $"{bits} bit", project.MonitoringLabel);
    }

    [TestMethod]
    [DataRow("corrupt")]
    [DataRow("length")]
    [DataRow("version")]
    [DataRow("wrongOffset")]
    [DataRow("badPrefix")]
    [DataRow("truncated")]
    [DataRow("oversized")]
    [DataRow("unknown")]
    public void InvalidSetupLeavesProjectAvailable(string scenario)
    {
        var output = new byte[196];
        output[3] = scenario == "wrongOffset" ? (byte)5 : (byte)0;
        if (scenario == "badPrefix") output[0] = 1;
        output[7] = scenario switch { "version" => 6, "wrongOffset" => 0, _ => (byte)5 };
        output[63] = 10;
        var blob = scenario switch
        {
            "version" or "wrongOffset" or "badPrefix" => SetupBlob([0xea, 7, 20, .. "Feb 30 2024 13:04:05"u8, 0xda, 14, 0xc4, 1, .. output]),
            "oversized" => SetupBlob(new byte[1024 * 1024 + 1]),
            "truncated" => SetupBlob([0xea, 7, 20, 1]),
            _ => SetupBlob([0xea, 7, 20, .. "Feb 29 2024 13:04:05"u8])
        };
        if (scenario == "length") blob[31] = 127;
        if (scenario == "corrupt") blob[48] = 255;
        if (scenario == "unknown") blob[43] = 0;
        var project = ReadSetup(blob);
        Assert.IsNull(project.Created);
        Assert.IsNull(project.MonitoringBits);
    }

    [TestMethod]
    public void CapacitySharesRespectPhysicalDiskBounds()
    {
        var capacity = new DiskCapacity(100, 25, 20, false, false);
        Assert.AreEqual(0.75, capacity.UsedShare);
        Assert.AreEqual(0.20, capacity.ProjectShare);
        var sparse = capacity with { Projects = 90 };
        Assert.AreEqual(0d, sparse.ProjectShare);
        StringAssert.Contains(sparse.ProjectsText, "Logical only");
        Assert.IsFalse((capacity with { Free = 101 }).Ready);
        Assert.IsTrue(ProjectVolume.Read(Path.Combine(Work, "Missing")).Capacity.Ready);
        Assert.IsFalse(ProjectVolume.Read("relative").Capacity.Ready);
        var mounts = new ProjectVolume(capacity, [Path.Combine(Root, "mounted")]);
        Assert.IsTrue(mounts.HasNestedMount(Root));
        Assert.IsFalse(mounts.HasNestedMount(Root + "2"));
    }

    [TestMethod]
    public async Task DashboardReportsProgressAndPartialResultsWithoutCountingAmbiguousRoots()
    {
        File.WriteAllBytes(Clip, new byte[256]);
        Fixture("Edit", Clip);
        Fixture("Offline", Path.Combine(Work, "Missing", "clip.mov"));
        Fixture("Ambiguous", Clip, Path.Combine(Work, "Other", "clip.mov"));
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        {
            ProjectFolder = Work,
            ResolveProjectFilesFolder = Library
        };
        var model = new ProjectArchiverViewModel(settings);
        var updates = new List<DiskCapacity>();
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(model.Capacity)) updates.Add(model.Capacity);
        };
        await model.RefreshAsync();
        Assert.IsTrue(updates.Any(c => c.Pending && c.Projects == 256));
        Assert.IsFalse(model.Capacity.Pending);
        Assert.AreEqual(256L, model.Capacity.Projects);
        Assert.IsTrue(model.Capacity.Incomplete);
        Assert.IsNotNull(model.Capacity.ProjectsHint);
        Assert.AreEqual((model.Capacity with { Incomplete = false }).ProjectsText, model.Capacity.ProjectsText);
        model.ToggleDetails(model.Projects[0]);
        await model.RefreshAsync();
        Assert.IsFalse(model.HasSelection);
        Directory.Delete(Root, true);
        await model.RefreshAsync();
        Assert.AreEqual("—", model.Capacity.ProjectsText);
    }

    [TestMethod]
    public void DiskHeadingUsesOnlyTheResolvedVolume()
    {
        var capacity = new DiskCapacity(100, 25, 20, false, false);
        foreach (var volume in new[] { "D:", "E:", "/", "/Volumes/Media" })
            Assert.AreEqual($"Projects Disk Usage: {volume}", (capacity with { VolumeName = volume }).Heading);
        Assert.AreEqual("Projects Disk Usage", DiskCapacity.Loading.Heading);
        Assert.AreEqual(ProjectVolume.Read(Work).Capacity.Heading, ProjectVolume.Read(Path.Combine(Work, "missing")).Capacity.Heading);
        Assert.AreEqual("Projects Disk Usage", (DiskCapacity.Unavailable with { VolumeName = "D:" }).Heading);
    }
    [TestMethod]
    public async Task RefreshHandlesMissingAndRestoredWorkingFolders()
    {
        Fixture("Edit", Clip);
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        { ProjectFolder = Work, ResolveProjectFilesFolder = Library };
        var model = new ProjectArchiverViewModel(settings);
        await model.RefreshAsync();
        Assert.HasCount(1, model.Projects);
        Assert.IsFalse(model.ProjectFolderMissing);
        settings.ProjectFolder = Path.Combine(temp.FullName, "missing");
        await model.RefreshAsync();
        Assert.IsEmpty(model.Projects);
        Assert.IsTrue(model.ProjectFolderMissing);
        Assert.IsTrue(model.Capacity.Incomplete);
        Assert.IsTrue(model.Capacity.Ready);
        settings.ProjectFolder = "relative";
        await model.RefreshAsync();
        Assert.IsEmpty(model.Projects);
        Assert.IsFalse(model.Capacity.Ready);
        settings.ProjectFolder = Work;
        settings.ResolveProjectFilesFolder = Path.Combine(temp.FullName, "missing-library");
        await model.RefreshAsync();
        Assert.IsFalse(model.ProjectFolderMissing);
        settings.ResolveProjectFilesFolder = Library;
        await model.RefreshAsync();
        Assert.HasCount(1, model.Projects);
        Directory.Delete(Root, true);
        Directory.Delete(Work);
        await model.RefreshAsync();
        Assert.IsEmpty(model.Projects);
        Assert.IsTrue(model.ProjectFolderMissing);
        Assert.IsTrue(model.Capacity.Incomplete);
    }
    [TestMethod]
    public void VolumeRejectsLinkedAncestorAndUnavailableDrive()
    {
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Combine(temp.FullName, "link");
            Directory.CreateSymbolicLink(link, Work);
            Assert.IsFalse(ProjectVolume.Read(Path.Combine(link, "missing")).Capacity.Ready);
        }
        else
        {
            var unavailable = Enumerable.Range('A', 26).Select(c => $"{(char)c}:\\")
                .FirstOrDefault(path => !DriveInfo.GetDrives().Any(d => string.Equals(d.Name, path, StringComparison.OrdinalIgnoreCase)));
            if (unavailable != null) Assert.IsFalse(ProjectVolume.Read(Path.Combine(unavailable, "missing")).Capacity.Ready);
        }
    }
    [TestMethod]
    public void ThumbnailPointerPositionsAreClampedToEqualSegments()
    {
        Assert.AreEqual(0, ProjectArchiverDataModel.ThumbnailIndex(-1, 100, 4));
        Assert.AreEqual(0, ProjectArchiverDataModel.ThumbnailIndex(24.99, 100, 4));
        Assert.AreEqual(1, ProjectArchiverDataModel.ThumbnailIndex(25, 100, 4));
        Assert.AreEqual(3, ProjectArchiverDataModel.ThumbnailIndex(100, 100, 4));
        Assert.AreEqual(0, ProjectArchiverDataModel.ThumbnailIndex(50, 0, 4));
        Assert.AreEqual(0, ProjectArchiverDataModel.ThumbnailIndex(50, 100, 0));
    }
    [TestMethod]
    public void RestoredThumbnailIndexMustRemainValid()
    {
        var project = new ProjectArchiverDataModel("Edit", "id", [], 0, 0, null, null)
        { Thumbnails = [null!, null!] };
        project.RestoreThumbnail(1);
        Assert.AreEqual(1, project.SelectedThumbnailIndex);
        project.RestoreThumbnail(2);
        Assert.AreEqual(0, project.SelectedThumbnailIndex);
        project.RestoreThumbnail(-1);
        Assert.AreEqual(0, project.SelectedThumbnailIndex);
    }
    [TestMethod]
    public async Task ArchiveModeReadsFoldersAndSwitchesVolumesWithoutInventedMetadata()
    {
        Fixture("Active", Clip);
        var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive"));
        var empty = ArchivedProjects.Scan(archive.FullName);
        Assert.IsEmpty(empty.Projects);
        Assert.AreEqual(0, empty.Warnings);
        var one = Directory.CreateDirectory(Path.Combine(archive.FullName, "One.dra"));
        Directory.CreateDirectory(Path.Combine(archive.FullName, "Two"));
        File.WriteAllBytes(Path.Combine(one.FullName, "file"), new byte[123]);
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(archive.FullName, "alias"), one.FullName);
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        { ProjectFolder = Work, ResolveProjectFilesFolder = Library, ArchiveFolder = archive.FullName };
        var model = new ProjectArchiverViewModel(settings);
        await model.RefreshAsync();
        model.SelectCard(model.Projects[0]);
        await model.SetModeAsync(true);
        Assert.IsFalse(model.HasSelection);
        Assert.IsTrue(model.Archived);
        Assert.HasCount(2, model.Projects);
        Assert.IsTrue(model.Projects.All(p => p.IsArchived && p.Id == "" && p.Timelines == null));
        Assert.AreEqual(123L, model.Capacity.Projects);
        Assert.AreEqual(ProjectVolume.Read(archive.FullName).Capacity.Heading, model.Capacity.Heading);
        settings.ArchiveFolder = Path.Combine(temp.FullName, "missing");
        await model.RefreshAsync();
        Assert.IsEmpty(model.Projects);
        Assert.IsTrue(model.Capacity.Incomplete);
        Assert.IsFalse(model.ProjectFolderMissing);
        await model.SetModeAsync(false);
        Assert.HasCount(1, model.Projects);
        Assert.AreEqual(ProjectVolume.Read(Work).Capacity.Heading, model.Capacity.Heading);
    }
    [TestMethod]
    public async Task RapidModeChangesDiscardCancelledMeasurement()
    {
        Fixture("Active", Clip);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.IsNull(ProjectArchiverService.Measure(Root, cancelled.Token));
        var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive"));
        Directory.CreateDirectory(Path.Combine(archive.FullName, "Old.dra"));
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        { ProjectFolder = Work, ResolveProjectFilesFolder = Library, ArchiveFolder = archive.FullName };
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var model = new ProjectArchiverViewModel(settings, (path, token) =>
        {
            if (path.StartsWith(archive.FullName, StringComparison.Ordinal))
            {
                entered.Set();
                release.Wait();
                return token.IsCancellationRequested ? null : 999;
            }
            return 123;
        });
        await model.RefreshAsync();
        var archived = model.SetModeAsync(true);
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
        var current = model.SetModeAsync(false);
        await current;
        model.SelectCard(model.Projects.Single());
        release.Set();
        await archived;
        Assert.IsFalse(model.Archived);
        Assert.AreEqual("Active", model.Projects.Single().Name);
        Assert.IsTrue(model.HasSelection);
        Assert.AreEqual(123L, model.Capacity.Projects);
        Assert.AreEqual(ProjectVolume.Read(Work).Capacity.Heading, model.Capacity.Heading);
    }
    [TestMethod]
    [DoNotParallelize] // Compares a process-wide temporary directory listing.
    public void SnapshotCopyAndScanCancelWithoutExceptionsOrTemporaryFiles()
    {
        var source = Fixture("Edit", Clip);
        var before = Directory.GetDirectories(Path.GetTempPath(), "catalog-*").ToHashSet();
        using var cancel = new CancellationTokenSource();
        bool queried = false;
        var result = ProjectSnapshot.Read(source, cancel.Token, db => { queried = true; return 1; },
            () => cancel.Cancel());
        Assert.AreEqual(0, result);
        Assert.IsFalse(queried);
        CollectionAssert.AreEquivalent(before.ToArray(), Directory.GetDirectories(Path.GetTempPath(), "catalog-*"));
        using var scanCancel = new CancellationTokenSource();
        var scan = new ProjectArchiverService().Scan(Library, Work, scanCancel.Token, () => scanCancel.Cancel());
        Assert.IsTrue(scanCancel.IsCancellationRequested);
        Assert.IsEmpty(scan.Projects);
        CollectionAssert.AreEquivalent(before.ToArray(), Directory.GetDirectories(Path.GetTempPath(), "catalog-*"));
    }
    [TestMethod]
    public async Task SwitchingFromActiveMeasurementToArchiveDiscardsOldResults()
    {
        Fixture("Active", Clip);
        var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive"));
        Directory.CreateDirectory(Path.Combine(archive.FullName, "Old.dra"));
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        { ProjectFolder = Work, ResolveProjectFilesFolder = Library, ArchiveFolder = archive.FullName };
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var model = new ProjectArchiverViewModel(settings, (path, token) =>
        {
            if (path == Root) { entered.Set(); release.Wait(); return token.IsCancellationRequested ? null : 999; }
            return 222;
        });
        var active = model.RefreshAsync();
        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
        await model.SetModeAsync(true);
        model.SelectCard(model.Projects.Single());
        release.Set();
        await active;
        Assert.IsTrue(model.Archived);
        Assert.AreEqual("Old.dra", model.Projects.Single().Name);
        Assert.IsTrue(model.HasSelection);
        Assert.AreEqual(222L, model.Capacity.Projects);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.IsEmpty(ArchivedProjects.Scan(archive.FullName, cancel.Token).Projects);
    }
    [TestMethod]
    public async Task CachedCatalogRevalidatesAndInvalidatesWhenRootsChange()
    {
        var database = Fixture("Original", Clip);
        var archive = Directory.CreateDirectory(Path.Combine(temp.FullName, "Archive"));
        Directory.CreateDirectory(Path.Combine(archive.FullName, "Old.dra"));
        var settings = new Features.Settings.Services.SettingsService(
            new Infrastructure.DatabaseAdapter.DatabaseAdapter(Path.Combine(temp.FullName, "settings.db")))
        { ProjectFolder = Work, ResolveProjectFilesFolder = Library, ArchiveFolder = archive.FullName };
        var model = new ProjectArchiverViewModel(settings);
        await model.RefreshAsync();
        var first = model.Projects.Single();
        await model.SetModeAsync(true);
        Execute(database, "UPDATE SM_Project SET ProjectName='Changed'");
        bool sawCached = false;
        model.PropertyChanged += (_, _) =>
        {
            if (model.ActiveMode && model.Status.Contains("Updating") &&
                model.Projects.Length == 1 && ReferenceEquals(first, model.Projects[0])) sawCached = true;
        };
        await model.SetModeAsync(false);
        Assert.IsTrue(sawCached);
        Assert.AreEqual("Changed", model.Projects.Single().Name);
        File.WriteAllText(database + "-wal", "busy");
        await model.RefreshAsync();
        Assert.IsEmpty(model.Projects);
        StringAssert.Contains(model.Status, "Skipped or incomplete");
        File.Delete(database + "-wal");
        await model.RefreshAsync();
        Assert.AreEqual("Changed", model.Projects.Single().Name);
        await model.SetModeAsync(true);
        settings.ProjectFolder = Path.Combine(temp.FullName, "missing");
        sawCached = false;
        await model.SetModeAsync(false);
        Assert.IsFalse(sawCached);
        Assert.IsEmpty(model.Projects);
        Assert.IsTrue(model.ProjectFolderMissing);
        model.Dispose();
    }
}
