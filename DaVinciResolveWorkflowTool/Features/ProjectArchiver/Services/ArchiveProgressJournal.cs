using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

public sealed record ArchiveRecovery(string Id, string Request, string? Staging, string? Destination, string? Scratch,
    string? Quarantine, string? StagingIdentity, bool Unsafe, bool NativeSessionStillRunning, string Details, string State = "Review", string? Outcome = null, bool ReuseAfterRelink = false, string? RelinkSourceRun = null, bool PublishedRebuild = false, string? RetainedBackup = null, string? RetainedBackupIdentity = null, bool FinalCleanup = false);

internal sealed record ArchiveChecksumReceipt(string Path, long? ExpectedLength, long? ActualLength,
    string? ExpectedSha256, string? ActualSha256, bool Verified, string? Detail = null);

public sealed record ArchiveStepProgress(string Key, string Label, long Current, long? Target, string State, string? Detail = null)
{
    public string Counter => State == "Skipped" ? "Skipped" : $"{Current} / {(Target.HasValue ? Target.Value.ToString() : "-")}";
    public bool Complete => State == "Complete";
    public bool Warning => State is "Warning" or "Failed" or "Unverified";
    public string? ResultDetail => Warning ? Detail : null;
    public bool HasResultDetail => !string.IsNullOrWhiteSpace(ResultDetail);
    public string CounterWithWarning => Warning ? Counter + " !" : Counter;
    public bool Running => State == "Running";
    public bool Skipped => State == "Skipped";
}
public sealed record ArchiveRunProgress(ArchiveStepProgress[] Steps)
{
    public int CompletedPercent
    {
        get
        {
            var applicable = Steps.Where(s => !s.Skipped).ToArray();
            if (applicable.Length == 0) return 0;
            double sum = applicable.Sum(s => s.Complete ? 1d : s.Target > 0 ? Math.Min(1d, (double)s.Current / s.Target.Value) : 0d);
            if (applicable.All(s => s.Complete)) return 100;
            return Math.Min(99, (int)Math.Round(100 * sum / applicable.Length, MidpointRounding.AwayFromZero));
        }
    }

    public ArchiveRunProgress AsResult(string? detail)
    {
        var failed = Steps.LastOrDefault(s => s.State == "Running")?.Key;
        return new(Steps.Select(s => s.State switch
        {
            "Running" when s.Key == failed => s with { State = "Failed", Detail = detail ?? "Step did not finish." },
            "Running" or "Pending" => s with { State = "Incomplete", Detail = null },
            "Unverified" => s with { Detail = detail ?? "Result could not be verified." },
            _ => s
        }).ToArray());
    }

    // Each applicable workflow stage has equal weight; this is completion, not an ETA.
    public int Percent
    {
        get
        {
            var applicable = Steps.Where(s => !s.Skipped).ToArray();
            if (applicable.Length == 0) return 0;
            double sum = applicable.Sum(s => (s.Complete || s.Warning) ? 1d : s.Target > 0 ? Math.Min(1d, (double)s.Current / s.Target.Value) : 0d);
            return applicable.All(s => s.Complete || s.Warning) ? 100 : Math.Min(99, (int)Math.Floor(100 * sum / applicable.Length));
        }
    }
}

internal sealed class ArchiveProgressJournal : IDisposable
{
    private readonly FileStream lease;
    private readonly Func<string[]> nativeSessions;
    private readonly SqliteConnection connection;
    private SqliteTransaction? batch;
    private int batchCount;
    private string? id;
    private string? savedReportFolder;
    private long lastProgressTimestamp;
    internal Action<ArchiveRunProgress>? ProgressChanged { get; set; }
    internal string? ResumeStaging { get; private set; }
    private string? resumeIdentity;
    private string? resumeRelinkRun;
    private string? previousDrp;
    private string? previousResult;
    private bool resumePublished;
    private string? resumeAttemptId;
    private string? retainedBackup;
    private string? retainedBackupIdentity;
    private sealed record RetainedMetadata(string Folder, string Identity);
    private Dictionary<string, string>? previousGenerated;
    private Dictionary<string, string>? previousHashes;
    internal string DatabasePath { get; }
    private static readonly (string Key, string Kind, bool Dynamic)[] Steps =
    [
        ("Library", "Control", false), ("Selection", "Control", false), ("Preflight", "Control", false),
        ("Snapshots", "Native", true), ("SourceInventory", "Control", false), ("Plan", "Control", false),
        ("Capacity", "Control", false), ("Staging", "Transfer", false), ("CopyFiles", "Transfer", true),
        ("VerifyCopiedFiles", "Control", true), ("PlaceArchive", "Mutation", false),
        ("RelinkProjects", "Native", true), ("ManualRelink", "Native", true), ("VerifyProjectNames", "Control", true), ("VerifyFinalFiles", "Control", true),
        ("Manifest", "Transfer", false), ("Publish", "Mutation", false),
        ("MovePreflight", "Control", false), ("RemoveProjects", "Irreversible", true),
        ("CheckRemaining", "Control", false), ("Quarantine", "Irreversible", false),
        ("RemoveSourceEntries", "Irreversible", true), ("ScratchCleanup", "Mutation", false)
    ];

    private static string Label(string key) => key switch
    {
        "Library" => "Verify Resolve project library",
        "Selection" => "Verify selected projects and settings",
        "Preflight" => "Check archive prerequisites",
        "Snapshots" => "Export original Resolve projects",
        "SourceInventory" => "Scan source files and dependencies",
        "Plan" => "Build archive file list",
        "Capacity" => "Check available disk space",
        "Staging" => "Prepare archive folder",
        "CopyFiles" => "Copy project files",
        "VerifyCopiedFiles" => "Verify copied files",
        "PlaceArchive" => "Place archive in final location",
        "RelinkProjects" => "Relink and verify Resolve projects",
        "ManualRelink" => "Manual relink of colliding external media",
        "VerifyProjectNames" => "Verify exported project names",
        "VerifyFinalFiles" => "Verify final archive files",
        "Manifest" => "Write checksum manifest",
        "Publish" => "Validate and complete archive",
        "MovePreflight" => "Recheck originals before Move",
        "RemoveProjects" => "Remove verified Resolve projects",
        "CheckRemaining" => "Check remaining project dependencies",
        "Quarantine" => "Isolate original working folder",
        "RemoveSourceEntries" => "Remove verified original files",
        "ScratchCleanup" => "Clean verified temporary files",
        _ => key
    };

    internal static ArchiveRunProgress InitialProgress(int projects, bool move) =>
        new(Steps.Select(s => new ArchiveStepProgress(s.Key, Label(s.Key), 0,
            s.Key is "Snapshots" or "RelinkProjects" or "VerifyProjectNames" or "RemoveProjects" ? projects : s.Dynamic ? null : 1,
            !move && (s.Key is "MovePreflight" or "RemoveProjects" or "CheckRemaining" or "Quarantine" or "RemoveSourceEntries") ? "Skipped" : "Pending")).ToArray());

    internal ArchiveRunProgress ReadProgress()
    {
        using var command = Command("SELECT name,currentCount,targetCount,state,detail FROM steps WHERE runId=$id ORDER BY ordinal", ("$id", Run));
        using var reader = command.ExecuteReader();
        var rows = new List<ArchiveStepProgress>();
        while (reader.Read()) rows.Add(new(reader.GetString(0), Label(reader.GetString(0)), reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4)));
        return new(rows.ToArray());
    }

    private void NotifyProgress(bool force = true)
    {
        if (ProgressChanged == null || id == null) return;
        long now = Environment.TickCount64;
        if (!force && now - lastProgressTimestamp < 100) return;
        lastProgressTimestamp = now;
        // Presentation must never authorize, block, or change a durable archive operation.
        try { ProgressChanged(ReadProgress()); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Archive progress display: " + ex.Message); }
    }

    internal static ArchiveProgressJournal OpenLocal()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) throw new IOException("Local application data unavailable.");
        return new(Path.Combine(root, "DaVinciResolveWorkflowTool", "archive-progress.db"));
    }

    internal ArchiveProgressJournal(string path, Func<string[]>? nativeSessions = null)
    {
        this.nativeSessions = nativeSessions ?? ResolveSessions;
        DatabasePath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        // FileShare.None prevents competing application processes from recovering or starting another run.
        lease = new FileStream(DatabasePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString());
            connection.Open();
            Execute("PRAGMA foreign_keys=ON; PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;");
            var version = Scalar("PRAGMA user_version;");
            if (version < 0 || version > 2) throw new IOException("Unsupported archive progress database version.");
            Execute("""
                CREATE TABLE IF NOT EXISTS runs (
                    id TEXT PRIMARY KEY, request TEXT NOT NULL, startedUtc TEXT NOT NULL,
                    state TEXT NOT NULL, staging TEXT, destination TEXT, scratch TEXT, quarantine TEXT, error TEXT, stagingIdentity TEXT, requiresReview INTEGER NOT NULL DEFAULT 0, nativeSessions TEXT
                );
                CREATE TABLE IF NOT EXISTS steps (
                    runId TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
                    ordinal INTEGER NOT NULL, name TEXT NOT NULL, kind TEXT NOT NULL,
                    currentCount INTEGER NOT NULL DEFAULT 0 CHECK(currentCount >= 0),
                    targetCount INTEGER CHECK(targetCount IS NULL OR targetCount >= currentCount),
                    state TEXT NOT NULL DEFAULT 'Pending', detail TEXT, PRIMARY KEY(runId,name)
                );
                CREATE TABLE IF NOT EXISTS files (
                    runId TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
                    ordinal INTEGER NOT NULL, source TEXT NOT NULL, relativePath TEXT NOT NULL,
                    length INTEGER NOT NULL, sourceIdentity TEXT, sha256 TEXT, state TEXT NOT NULL DEFAULT 'Pending',
                    PRIMARY KEY(runId,relativePath)
                );
                CREATE TABLE IF NOT EXISTS events (
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                    runId TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
                    timeUtc TEXT NOT NULL, step TEXT, state TEXT NOT NULL, detail TEXT
                );
                CREATE TABLE IF NOT EXISTS checksums (
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                    runId TEXT NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
                    timeUtc TEXT NOT NULL, stage TEXT NOT NULL, path TEXT NOT NULL,
                    expectedLength INTEGER, actualLength INTEGER, expectedSha256 TEXT, actualSha256 TEXT,
                    verified INTEGER NOT NULL, detail TEXT
                );
                PRAGMA user_version=2;
                """);
        }
        catch { connection?.Dispose(); lease.Dispose(); throw; }
    }

    private static string[] ResolveSessions()
    {
        var ids = new List<string>();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("Resolve"))
        {
            using (process)
            {
                try { ids.Add(process.Id + ":" + process.StartTime.ToUniversalTime().Ticks); }
                catch (InvalidOperationException) { } // exited while inspecting
                catch (System.ComponentModel.Win32Exception ex) { throw new IOException("Cannot verify Resolve process identity.", ex); }
            }
        }
        return ids.ToArray();
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = batch;
        command.CommandText = sql;
        foreach (var p in parameters) command.Parameters.AddWithValue(p.Name, p.Value ?? DBNull.Value);
        return command;
    }
    private int Execute(string sql, params (string, object?)[] parameters)
    { using var command = Command(sql, parameters); return command.ExecuteNonQuery(); }
    private long Scalar(string sql, params (string, object?)[] parameters)
    { using var command = Command(sql, parameters); return Convert.ToInt64(command.ExecuteScalar()); }
    private string Run => id ?? throw new InvalidOperationException("No archive journal run.");
    private static string Now => DateTimeOffset.UtcNow.ToString("O");
    private void Event(string step, string state, string? detail = null) =>
        Execute("INSERT INTO events(runId,timeUtc,step,state,detail) VALUES($id,$time,$step,$state,$detail)",
            ("$id", Run), ("$time", Now), ("$step", step), ("$state", state), ("$detail", detail));

    internal void RecordQuarantineRetry(string detail)
    { Event("Quarantine", "WaitingForUnlock", detail); Flush(); }

    internal bool CanResumeCurrent()
    {
        var prior = Recover(prepare: false);
        return prior != null && prior.Id == Run && !prior.Unsafe && !prior.NativeSessionStillRunning &&
            (prior.Staging == null || (OperatingSystem.IsWindows() && prior.StagingIdentity != null));
    }

    internal ArchiveRecovery? Recover(bool prepare = true)
    {
        Flush();
        string? existing, request, staging, destination, scratch, quarantine, error, stagingIdentity, recordedSessions, state;
        using (var command = Command("SELECT id,request,staging,destination,scratch,quarantine,error,stagingIdentity,nativeSessions,state FROM runs WHERE state <> 'Acknowledged' ORDER BY startedUtc LIMIT 1"))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return null;
            existing = reader.GetString(0); request = reader.GetString(1);
            string? Get(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            staging = Get(2); destination = Get(3); scratch = Get(4); quarantine = Get(5); error = Get(6); stagingIdentity = Get(7); recordedSessions = Get(8); state = Get(9);
        }
        // A library lookup is read-only. Only a confirmed switch can mutate Resolve.
        bool lookupOnly = Scalar("SELECT count(*) FROM events WHERE runId=$id AND step='Library' AND state='ReadOnlyCheck'", ("$id", existing)) != 0 &&
            Scalar("SELECT count(*) FROM events WHERE runId=$id AND step='Library' AND state='SwitchRequested'", ("$id", existing)) == 0;
        // Older versions journaled the read-only lookup as a native action. Recognize the
        // exact pre-switch registry rejection and nothing else, even after a review reset.
        bool legacyLookupRejected = error == "The Settings folder does not identify a unique registered Resolve disk library" &&
            staging == null && destination == null && scratch == null && quarantine == null &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name<>'Library' AND state NOT IN ('Pending','Skipped')", ("$id", existing)) == 0 &&
            Scalar("SELECT count(*) FROM events WHERE runId=$id AND step='Library' AND state='SwitchRequested'", ("$id", existing)) == 0;
        bool unsafeLibrary = !lookupOnly && !legacyLookupRejected &&
            Scalar("""
                SELECT count(*) FROM events AS started WHERE runId=$id AND step='Library' AND state='Running'
                AND NOT EXISTS (SELECT 1 FROM events AS ended WHERE ended.runId=started.runId AND ended.step='Library'
                    AND ended.sequence>started.sequence AND ended.state IN ('Complete','Skipped'))
                """, ("$id", existing)) != 0;
        // A single, completed relink followed by a manifest failure is still before publication
        // and source removal. Only reuse the verified copies; export and relink again from source.
        bool reuseAfterRelink = OperatingSystem.IsWindows() && staging != null && destination != null &&
            stagingIdentity != null && quarantine == null && !unsafeLibrary &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='RelinkProjects' AND state='Complete' AND targetCount=1 AND currentCount=1", ("$id", existing)) == 1 &&
            Scalar("SELECT count(*) FROM events WHERE runId=$id AND step='VerifyFinalFiles' AND state='Complete'", ("$id", existing)) == 1 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='Manifest' AND state IN ('Running','Unverified','Failed')", ("$id", existing)) == 1 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND ((name='Publish' AND state<>'Pending') OR (name='MovePreflight' AND state NOT IN ('Pending','Skipped')))", ("$id", existing)) == 0 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND kind='Irreversible' AND state NOT IN ('Pending','Skipped')", ("$id", existing)) == 0 &&
            Scalar("SELECT count(*) FROM files WHERE runId=$id", ("$id", existing)) > 0 &&
            Scalar("SELECT count(*) FROM files WHERE runId=$id AND (state<>'Copied' OR sha256 IS NULL OR length(sha256)<>64)", ("$id", existing)) == 0;
        // A published single-project Move can be rebuilt from verified copied data only
        // before any destructive operation. A new snapshot and relink are mandatory.
        bool publishedRebuild = OperatingSystem.IsWindows() && staging != null && destination != null &&
            stagingIdentity != null && quarantine == null && !unsafeLibrary &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='RelinkProjects' AND state='Complete' AND targetCount=1 AND currentCount=1", ("$id", existing)) == 1 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name IN ('Manifest','Publish') AND state='Complete'", ("$id", existing)) == 2 &&
            Scalar("SELECT count(*) FROM events WHERE runId=$id AND step='VerifyFinalFiles' AND state='Complete'", ("$id", existing)) == 1 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='MovePreflight' AND state='Pending'", ("$id", existing)) == 1 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND kind='Irreversible' AND state<>'Pending'", ("$id", existing)) == 0 &&
            Scalar("SELECT count(*) FROM files WHERE runId=$id", ("$id", existing)) > 0 &&
            Scalar("SELECT count(*) FROM files WHERE runId=$id AND (state<>'Copied' OR sha256 IS NULL OR length(sha256)<>64)", ("$id", existing)) == 0;
        if (publishedRebuild)
        {
            try
            {
                var expected = JsonSerializer.Deserialize<PhysicalIdentity>(stagingIdentity!) ?? throw new IOException("Published folder identity unavailable.");
                // The journal may still store the pre-rename staging name. Only the exact
                // destination with the persisted physical identity may be used, and a second
                // surviving staging folder makes the state ambiguous.
                if (!expected.Directory || File.Exists(Path.Combine(destination!, ArchiveExecution.IncompleteMarker)) ||
                    (!ArchiveFileTransfer.Paths.Equals(staging!, destination!) && (Directory.Exists(staging!) || File.Exists(staging!))))
                    throw new IOException("Published folder state changed.");
                PhysicalPathSafety.Require(destination!, expected);
                _ = ReadPublishedRecoveryReport(existing, destination!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
            { publishedRebuild = false; }
        }
        string? relinkSourceRun = reuseAfterRelink || publishedRebuild ? existing : null;
        // A recovery attempt has its own durable lineage. Before a new relink or any
        // irreversible stage, it can reuse the original receipts even if copying was interrupted.
        bool invalidLineage = false;
        RetainedMetadata? recoveryBackup = null;
        if (relinkSourceRun == null && OperatingSystem.IsWindows() && staging != null && stagingIdentity != null &&
            !unsafeLibrary && quarantine == null &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name IN ('RelinkProjects','Publish') AND state<>'Pending'", ("$id", existing)) == 0 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND kind='Irreversible' AND state NOT IN ('Pending','Skipped')", ("$id", existing)) == 0)
        {
            string? explicitSource;
            using (var lineage = Command("SELECT detail FROM events WHERE runId=$id AND step='Recovery' AND state='ReusingVerifiedRelink' ORDER BY sequence DESC LIMIT 1", ("$id", existing)))
                explicitSource = lineage.ExecuteScalar() as string;
            if (explicitSource != null)
            {
                using var candidate = Command("""
                    SELECT r.id, (SELECT count(*) FROM steps s WHERE s.runId=r.id AND s.name='Publish' AND s.state='Complete')
                    FROM runs r WHERE r.id=$source AND r.state='Acknowledged' AND r.request=$request
                    AND r.stagingIdentity=$identity AND r.destination=$staging AND r.quarantine IS NULL
                    AND NOT EXISTS (SELECT 1 FROM events e WHERE e.runId=r.id AND e.step='Run' AND e.state='Ended')
                    AND EXISTS (SELECT 1 FROM steps s WHERE s.runId=r.id AND s.name='RelinkProjects' AND s.state='Complete' AND s.targetCount=1 AND s.currentCount=1)
                    AND EXISTS (SELECT 1 FROM events e WHERE e.runId=r.id AND e.step='VerifyFinalFiles' AND e.state='Complete')
                    AND NOT EXISTS (SELECT 1 FROM steps s WHERE s.runId=r.id AND s.kind='Irreversible' AND s.state NOT IN ('Pending','Skipped'))
                    AND NOT EXISTS (SELECT 1 FROM files f WHERE f.runId=r.id AND (f.state<>'Copied' OR f.sha256 IS NULL OR length(f.sha256)<>64))
                    """, ("$source", explicitSource), ("$request", request), ("$identity", stagingIdentity), ("$staging", staging));
                bool found = false, wasPublished = false;
                using (var row = candidate.ExecuteReader())
                    if (row.Read()) { found = true; wasPublished = row.GetInt64(1) == 1; }
                if (found)
                {
                    try
                    {
                        if (wasPublished)
                        {
                            recoveryBackup = ReadRetentionBackup(existing, staging);
                            _ = ReadPublishedRecoveryReport(explicitSource, staging, recoveryBackup?.Folder);
                        }
                        relinkSourceRun = explicitSource;
                        publishedRebuild = wasPublished;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
                    { invalidLineage = true; }
                }
                else invalidLineage = true;
            }
        }
        // If a recovery attempt itself stopped before transferring anything, its previous
        // acknowledged relink remains the authoritative source of verified file receipts.
        // Match exact immutable request and physical staging identity, and reject any
        // past publication/deletion or explicitly ended ancestor (including older journals).
        if (relinkSourceRun == null && !invalidLineage && OperatingSystem.IsWindows() && staging != null && stagingIdentity != null &&
            !unsafeLibrary && quarantine == null &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name IN ('CopyFiles','PlaceArchive','RelinkProjects','Publish') AND state<>'Pending'", ("$id", existing)) == 0 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND kind='Irreversible' AND state NOT IN ('Pending','Skipped')", ("$id", existing)) == 0)
        {
            using var candidate = Command("""
                SELECT r.id FROM runs r WHERE r.id<>$id AND r.state='Acknowledged' AND r.request=$request
                AND r.stagingIdentity=$identity AND r.destination=$staging AND r.quarantine IS NULL
                AND NOT EXISTS (SELECT 1 FROM events e WHERE e.runId=r.id AND e.step='Run' AND e.state='Ended')
                AND EXISTS (SELECT 1 FROM steps s WHERE s.runId=r.id AND s.name='RelinkProjects' AND s.state='Complete' AND s.targetCount=1 AND s.currentCount=1)
                AND EXISTS (SELECT 1 FROM events e WHERE e.runId=r.id AND e.step='VerifyFinalFiles' AND e.state='Complete')
                AND EXISTS (SELECT 1 FROM steps s WHERE s.runId=r.id AND s.name='Manifest' AND s.state IN ('Running','Unverified','Failed'))
                AND NOT EXISTS (SELECT 1 FROM steps s WHERE s.runId=r.id AND ((s.name='Publish' AND s.state<>'Pending') OR (s.kind='Irreversible' AND s.state NOT IN ('Pending','Skipped'))))
                AND EXISTS (SELECT 1 FROM files f WHERE f.runId=r.id)
                AND NOT EXISTS (SELECT 1 FROM files f WHERE f.runId=r.id AND (f.state<>'Copied' OR f.sha256 IS NULL OR length(f.sha256)<>64))
                ORDER BY r.startedUtc DESC LIMIT 2
                """, ("$id", existing), ("$request", request), ("$identity", stagingIdentity), ("$staging", staging));
            using var rows = candidate.ExecuteReader();
            if (rows.Read()) { var candidateId = rows.GetString(0); if (!rows.Read()) relinkSourceRun = candidateId; }
        }
        // Persist the pre-recovery observations before resetting volatile checks.
        bool unsafeRun = unsafeLibrary || invalidLineage || Scalar("""
            SELECT count(*) FROM steps WHERE runId=$id AND
            ((kind='Irreversible' AND state NOT IN ('Pending','Skipped')) OR
             (kind IN ('Native','Mutation') AND name<>'PlaceArchive' AND state IN ('Running','Unverified','Failed')) OR
             (name='Publish' AND state='Complete' AND $published=0) OR
             (name='RelinkProjects' AND state='Complete' AND $reuse=0))
            """, ("$id", existing), ("$reuse", reuseAfterRelink || publishedRebuild ? 1 : 0), ("$published", publishedRebuild ? 1 : 0)) != 0 || (!legacyLookupRejected && Scalar("SELECT requiresReview FROM runs WHERE id=$id", ("$id", existing)) != 0);
        // The native removal was already acknowledged, but the original folder was never
        // quarantined. This is a separate recovery path; never export or remove a project again.
        bool finalCleanup = false;
        if (OperatingSystem.IsWindows() && state != "Result" && stagingIdentity != null && destination != null &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name IN ('Manifest','Publish','MovePreflight','RemoveProjects','CheckRemaining') AND state='Complete'", ("$id", existing)) == 5 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='RemoveSourceEntries' AND state IN ('Pending','Running','Unverified','Failed')", ("$id", existing)) == 1 &&
            Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='Quarantine' AND state IN ('Pending','Running','Unverified','Failed','Complete')", ("$id", existing)) == 1)
        {
            try
            {
                using var saved = JsonDocument.Parse(request!);
                var value = saved.RootElement;
                var roots = value.GetProperty("Projects").EnumerateArray().SelectMany(p => p.GetProperty("Roots").EnumerateArray().Select(r => r.GetString()!)).Distinct(ArchiveFileTransfer.Paths).ToArray();
                var root = roots.Single();
                if (!value.GetProperty("Options").GetProperty("Move").GetBoolean() ||
                    !ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(root), value.GetProperty("Work").GetString()) ||
                    !ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(destination), value.GetProperty("Archive").GetString()) ||
                    (Directory.Exists(root) == (quarantine != null && Directory.Exists(quarantine))) ||
                    (quarantine != null && File.Exists(quarantine)))
                    throw new IOException("Original folder state does not support cleanup-only recovery.");
                if (!Directory.Exists(root) &&
                    Scalar("SELECT count(*) FROM events WHERE runId=$id AND step='Recovery' AND state='MoveCleanupCheckpoint'", ("$id", existing)) == 0)
                    throw new IOException("Previously moved folder has no durable identity checkpoint.");
                var identity = JsonSerializer.Deserialize<PhysicalIdentity>(stagingIdentity) ?? throw new IOException("Archive identity unavailable.");
                PhysicalPathSafety.Require(destination, identity);
                var report = ReadPublishedRecoveryReport(existing, destination);
                if (report.EmbeddedManifest!.Value.GetProperty("HasUnverifiedDependencies").GetBoolean())
                    throw new IOException("Archive dependencies are not fully verified.");
                finalCleanup = true;
                unsafeRun = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException)
            { finalCleanup = false; }
        }
        // A directory rename is recoverable only when one exact physical folder still exists,
        // with the original identity and incomplete marker. Never overwrite another destination.
        if (!unsafeRun && !finalCleanup && Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='PlaceArchive' AND state<>'Pending'", ("$id", existing)) != 0)
        {
            try
            {
                if (!OperatingSystem.IsWindows() || staging == null || destination == null || stagingIdentity == null)
                    throw new IOException("Placement identity unavailable.");
                var expected = JsonSerializer.Deserialize<PhysicalIdentity>(stagingIdentity) ?? throw new IOException("Placement identity unavailable.");
                if (!expected.Directory) throw new IOException("Placement identity is not a directory.");
                var candidates = new[] { staging, destination }.Distinct(ArchiveFileTransfer.Paths).Where(Directory.Exists).ToArray();
                if (candidates.Length != 1) throw new IOException("Ambiguous placed archive.");
                PhysicalPathSafety.Require(candidates[0], expected);
                if (!publishedRebuild)
                {
                    var incomplete = Path.Combine(candidates[0], ArchiveExecution.IncompleteMarker);
                    ArchiveFileTransfer.Check(incomplete);
                    if (!File.Exists(incomplete) || new FileInfo(incomplete).Length != 0) throw new IOException("Incomplete marker unavailable.");
                }
                staging = candidates[0];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            { unsafeRun = true; }
        }
        // A completed native call or a file-system-only failure does not require restarting Resolve.
        bool unresolvedNative = unsafeLibrary || Scalar("""
            SELECT count(*) FROM steps WHERE runId=$id AND name IN ('Snapshots','RelinkProjects','ManualRelink','RemoveProjects')
            AND state IN ('Running','Unverified','Failed')
            """, ("$id", existing)) != 0;
        bool sameNative = unresolvedNative && recordedSessions != null &&
            (JsonSerializer.Deserialize<string[]>(recordedSessions) ?? []).Intersect(nativeSessions(), StringComparer.Ordinal).Any();
        var details = new StringBuilder($"Interrupted archive {existing}\nRequest: {request}\nStaging: {staging}\nDestination: {destination}\nScratch: {scratch}\nQuarantine: {quarantine}\n{error}\n");
        if (sameNative) details.AppendLine("The original Resolve process is still running. Save and restart Resolve before recovery.");
        using (var command = Command("SELECT name,currentCount,targetCount,state,detail FROM steps WHERE runId=$id ORDER BY ordinal", ("$id", existing)))
        using (var reader = command.ExecuteReader())
            while (reader.Read()) details.AppendLine($"{reader.GetString(0)}: {reader.GetInt64(1)}/{(reader.IsDBNull(2) ? "?" : reader.GetInt64(2).ToString())} {reader.GetString(3)} {(reader.IsDBNull(4) ? "" : reader.GetString(4))}");
        if (prepare && !finalCleanup)
        {
            using var transaction = connection.BeginTransaction();
            batch = transaction;
            try
            {
                Execute("INSERT INTO events(runId,timeUtc,step,state,detail) VALUES($id,$time,'Recovery','Observed',$detail)",
                    ("$id", existing), ("$time", Now), ("$detail", details.ToString()));
                Execute("UPDATE runs SET state='Review',requiresReview=$unsafe WHERE id=$id", ("$id", existing), ("$unsafe", unsafeRun ? 1 : 0));
                Execute("UPDATE steps SET state='Unverified' WHERE runId=$id AND state='Running'", ("$id", existing));
                Execute("UPDATE steps SET currentCount=0,state='Pending' WHERE runId=$id AND kind='Control' AND state<>'Skipped'", ("$id", existing));
                transaction.Commit();
            }
            finally { batch = null; }
        }
        return new(existing, request!, staging, destination, scratch, quarantine, stagingIdentity, unsafeRun, sameNative, details.ToString(), state ?? "Review", error, relinkSourceRun != null && !unsafeRun, !unsafeRun ? relinkSourceRun : null, publishedRebuild && !unsafeRun, !unsafeRun ? recoveryBackup?.Folder : null, !unsafeRun ? recoveryBackup?.Identity : null, finalCleanup);
    }

    internal void CheckIntegrity()
    {
        using (var command = Command("PRAGMA quick_check"))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read() || reader.GetString(0) != "ok" || reader.Read())
                throw new IOException("Archive progress database integrity check failed. No archive data was changed.");
        }
        using (var command = Command("PRAGMA foreign_key_check"))
        using (var reader = command.ExecuteReader())
            if (reader.Read()) throw new IOException("Archive progress database has inconsistent records.");
        if (Scalar("SELECT count(*) FROM runs WHERE state <> 'Acknowledged'") > 1)
            throw new IOException("Multiple unreviewed archive records found; no automatic recovery is safe.");
    }

    internal ArchiveRunProgress OpenInterruptedResult(string expectedId)
    {
        if (id != null) throw new IOException("An archive journal is already open.");
        var prior = Recover(prepare: false);
        if (prior == null || prior.Id != expectedId) throw new IOException("The interrupted archive record changed.");
        id = prior.Id;
        return ReadProgress();
    }

    internal void AcknowledgeEndedArchive()
    {
        // Explicit End Archive is a decision to retain partial files and end the run, not to delete them.
        Flush();
        var prior = Recover(prepare: false);
        if (prior == null || prior.Id != Run || prior.NativeSessionStillRunning)
            throw new IOException("Resolve may still be executing the interrupted request. Restart Resolve before acknowledging it.");
        using var transaction = connection.BeginTransaction();
        batch = transaction;
        try
        {
            Execute("UPDATE runs SET state='Acknowledged' WHERE id=$id", ("$id", Run));
            Event("Run", "Ended", "User ended the interrupted archive; all existing files were retained.");
            transaction.Commit();
        }
        finally { batch = null; }
        id = null;
    }

    internal void Begin(string request, int projects, bool move, ArchiveRecovery? prior = null, bool resume = false)
    {
        if (id != null) throw new IOException("Archive journal already active.");
        if (prior?.NativeSessionStillRunning == true) throw new IOException("The original Resolve session is still running; restart Resolve first.");
        if (resume && (prior == null || prior.Unsafe || prior.Request != request || string.IsNullOrEmpty(prior.Staging) || prior.StagingIdentity == null))
            throw new IOException("Interrupted archive cannot be resumed safely.");
        if (Scalar("SELECT count(*) FROM runs WHERE state <> 'Acknowledged'") != (prior == null ? 0 : 1))
            throw new IOException("An interrupted archive requires review before continuing.");
        id = Guid.NewGuid().ToString("N");
        savedReportFolder = null;
        using var tx = connection.BeginTransaction();
        batch = tx;
        try
        {
            if (prior != null)
                if (Execute("UPDATE runs SET state='Acknowledged' WHERE id=$id AND state='Review'", ("$id", prior.Id)) != 1)
                    throw new IOException("Recovery record changed.");
            ResumeStaging = resume ? prior!.Staging : null;
            resumeIdentity = resume ? prior!.StagingIdentity : null;
            resumeRelinkRun = resume && prior!.ReuseAfterRelink ? prior.RelinkSourceRun ?? prior.Id : null;
            resumePublished = resume && prior!.PublishedRebuild;
            retainedBackup = resumePublished ? prior!.RetainedBackup : null;
            retainedBackupIdentity = resumePublished ? prior!.RetainedBackupIdentity : null;
            resumeAttemptId = resume && prior!.ReuseAfterRelink && prior.RelinkSourceRun != null && prior.RelinkSourceRun != prior.Id ? prior.Id : null;
            previousDrp = null; previousResult = null; previousHashes = null; previousGenerated = null;
            retainedPreviousFiles.Clear();
            Execute("INSERT INTO runs(id,request,startedUtc,state,staging,stagingIdentity) VALUES($id,$request,$time,'Running',$staging,$identity)",
                ("$id", Run), ("$request", request), ("$time", Now), ("$staging", ResumeStaging), ("$identity", resumeIdentity));
            for (int i = 0; i < Steps.Length; ++i)
            {
                var step = Steps[i];
                long? target = step.Dynamic ? null : 1;
                if (step.Key is "Snapshots" or "RelinkProjects" or "VerifyProjectNames" or "RemoveProjects") target = projects;
                bool skipped = !move && (step.Key is "MovePreflight" or "RemoveProjects" or "CheckRemaining" or "Quarantine" or "RemoveSourceEntries");
                Execute("INSERT INTO steps(runId,ordinal,name,kind,targetCount,state) VALUES($id,$ordinal,$name,$kind,$target,$state)",
                    ("$id", Run), ("$ordinal", i), ("$name", step.Key), ("$kind", step.Kind), ("$target", target), ("$state", skipped ? "Skipped" : "Pending"));
            }
            Event("Run", "Started");
            if (resumeRelinkRun != null) Event("Recovery", "ReusingVerifiedRelink", resumeRelinkRun);
            if (retainedBackup != null && retainedBackupIdentity != null)
                Event("Recovery", "PreviousArchiveMetadataRetentionReady", JsonSerializer.Serialize(new RetainedMetadata(retainedBackup, retainedBackupIdentity)));
            tx.Commit();
        }
        finally { batch = null; }
        NotifyProgress();
    }

    internal void Paths(string? staging = null, string? destination = null, string? scratch = null, string? quarantine = null, PhysicalIdentity? stagingIdentity = null)
    {
        Flush();
        Execute("UPDATE runs SET staging=coalesce($s,staging),destination=coalesce($d,destination),scratch=coalesce($t,scratch),quarantine=coalesce($q,quarantine),stagingIdentity=coalesce($identity,stagingIdentity) WHERE id=$id",
            ("$s", staging), ("$d", destination), ("$t", scratch), ("$q", quarantine), ("$identity", stagingIdentity == null ? null : JsonSerializer.Serialize(stagingIdentity)), ("$id", Run));
    }

    internal string? VerifiedExistingDestination(string archiveRoot)
    {
        if (ResumeStaging == null || Path.GetFileName(ResumeStaging).StartsWith(".archive-", StringComparison.Ordinal)) return null;
        if (!OperatingSystem.IsWindows() || resumeIdentity == null || !ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(ResumeStaging), archiveRoot))
            throw new IOException("Cannot verify the placed archive path.");
        var expected = JsonSerializer.Deserialize<PhysicalIdentity>(resumeIdentity);
        if (expected == null || !expected.Directory) throw new IOException("Placed archive identity unavailable.");
        PhysicalPathSafety.Require(ResumeStaging, expected);
        return ResumeStaging;
    }

    private RetainedMetadata? ReadRetentionBackup(string runId, string staging)
    {
        using var command = Command("SELECT detail FROM events WHERE runId=$id AND step='Recovery' AND state='PreviousArchiveMetadataRetentionReady' ORDER BY sequence DESC LIMIT 1", ("$id", runId));
        if (command.ExecuteScalar() is not string json) return null;
        var backup = JsonSerializer.Deserialize<RetainedMetadata>(json) ?? throw new IOException("Previous metadata backup receipt is invalid.");
        if (!Path.IsPathFullyQualified(backup.Folder) || !ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(backup.Folder), Path.GetDirectoryName(staging)) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(backup.Folder), @"^\.archive-relink-backup-[0-9a-f]{32}$"))
            throw new IOException("Previous metadata backup path is invalid.");
        var expected = JsonSerializer.Deserialize<PhysicalIdentity>(backup.Identity) ?? throw new IOException("Previous metadata backup identity unavailable.");
        if (!expected.Directory) throw new IOException("Previous metadata backup is not a directory.");
        PhysicalPathSafety.Require(backup.Folder, expected);
        return backup;
    }

    private static string ContainedRecoveryFile(string folder, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathFullyQualified(relative)) throw new IOException("Invalid previous archive path.");
        var file = Path.GetFullPath(Path.Combine(folder, relative));
        if (!ArchiveFileTransfer.Inside(folder, file) || ArchiveFileTransfer.Paths.Equals(folder, file)) throw new IOException("Previous archive path escapes its folder.");
        return file;
    }

    private static string RecoveryFile(string folder, string? backup, string relative)
    {
        var original = ContainedRecoveryFile(folder, relative);
        var retained = backup == null ? null : ContainedRecoveryFile(backup, relative);
        bool inOriginal = File.Exists(original), inBackup = retained != null && File.Exists(retained);
        if (inOriginal == inBackup) throw new IOException("Previous archive file missing or ambiguous: " + relative);
        var result = inOriginal ? original : retained!;
        ArchiveFileTransfer.Check(result);
        return result;
    }

    private StoredArchiveResult ReadPublishedRecoveryReport(string runId, string folder, string? backup = null)
    {
        var resultPath = RecoveryFile(folder, backup, ArchiveResultFile.Name);
        var report = ArchiveResultFile.Read(Path.GetDirectoryName(resultPath)!);
        if (report.RunId != runId || report.Completed || report.EmbeddedManifest == null || report.SchemaVersion != 2)
            throw new IOException("Previous published result is not the incomplete Move report.");
        var manifestPath = Path.Combine(folder, ArchiveExecution.Manifest);
        using var receipt = Command("SELECT actualSha256 FROM checksums WHERE runId=$id AND stage='Publish' AND path=$path AND verified=1 AND actualSha256=expectedSha256 ORDER BY sequence DESC LIMIT 1",
            ("$id", runId), ("$path", manifestPath));
        var manifest = report.EmbeddedManifest.Value;
        if (receipt.ExecuteScalar() is not string hash || report.ManifestHash != hash ||
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.GetRawText()))) != hash)
            throw new IOException("Previous published report does not match the journal's manifest checksum.");
        if (backup == null) _ = ArchiveResultFile.ValidateManifest(folder, CancellationToken.None, report);
        else
        {
            var files = new Dictionary<string, string>(ArchiveFileTransfer.Paths);
            foreach (var e in manifest.GetProperty("Files").EnumerateArray())
            {
                var relative = e.GetProperty("Path").GetString()!;
                var path = RecoveryFile(folder, backup, relative);
                var expected = e.GetProperty("SHA256").GetString()!;
                if (new FileInfo(path).Length != e.GetProperty("Length").GetInt64() || expected.Length != 64 || !files.TryAdd(relative, expected))
                    throw new IOException("Previous retained file receipt is invalid: " + relative);
            }
            var drp = manifest.GetProperty("ProjectFile").GetString()!;
            var exported = RecoveryFile(folder, backup, drp);
            if (!files.TryGetValue(drp, out var checksum) || ArchiveFileTransfer.Hash(exported, CancellationToken.None) != checksum)
                throw new IOException("Previous retained project export differs from its manifest.");
            ArchiveExecution.ValidateDrp(exported);
        }
        return report;
    }

    internal void PreparePublishedResumeMarker(string staging)
    {
        if (!resumePublished) return;
        if (ResumeStaging == null || !ArchiveFileTransfer.Paths.Equals(ResumeStaging, staging)) throw new IOException("Previous archive folder changed.");
        var expected = JsonSerializer.Deserialize<PhysicalIdentity>(resumeIdentity!) ?? throw new IOException("Previous archive identity unavailable.");
        PhysicalPathSafety.Require(staging, expected);
        _ = ReadPublishedRecoveryReport(resumeRelinkRun!, staging, retainedBackup);
        var marker = Path.Combine(staging, ArchiveExecution.IncompleteMarker);
        Event("Recovery", "PublishedArchiveRebuildStarting", resumeRelinkRun);
        Flush();
        if (File.Exists(marker))
        {
            ArchiveFileTransfer.Check(marker);
            if (new FileInfo(marker).Length != 0) throw new IOException("Previous incomplete marker changed.");
        }
        else using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        Event("Recovery", "PublishedArchiveRebuildStarted", resumeRelinkRun);
    }

    // A verified, previously published transfer may be a superset of the fresh plan.
    // Carry retired paths forward as historical archive content, never as current source
    // receipts. Bind their exact bytes to the old and new manifests, even on another retry.
    internal sealed record RetainedArchiveFile(string Source, string Path, long Length, string SHA256);
    private Dictionary<string, RetainedArchiveFile> retainedPreviousFiles = new(ArchiveFileTransfer.Paths);
    internal RetainedArchiveFile[] RetainedPreviousFiles => retainedPreviousFiles.Values.OrderBy(x => x.Path, ArchiveFileTransfer.Paths).ToArray();

    internal string? VerifiedResumeRoot(ArchivePlan plan, string archiveRoot)
    {
        if (ResumeStaging == null) return null;
        if (!OperatingSystem.IsWindows() || resumeIdentity == null ||
            !ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(ResumeStaging), archiveRoot) ||
            (!Path.GetFileName(ResumeStaging).StartsWith(".archive-", StringComparison.Ordinal) && !ArchiveFileTransfer.Paths.Equals(ResumeStaging, plan.Destination)))
            throw new IOException("Cannot verify the previous staging folder. Start a new archive, leaving the old copy unchanged.");
        var expected = JsonSerializer.Deserialize<PhysicalIdentity>(resumeIdentity);
        if (expected == null || !expected.Directory) throw new IOException("Missing staging identity.");
        PhysicalPathSafety.Require(ResumeStaging, expected);
        var actual = ArchiveExecution.SourceState(ResumeStaging, System.Threading.CancellationToken.None);
        var files = plan.Files.Select(f => f.Relative).Append(ArchiveExecution.IncompleteMarker).ToHashSet(ArchiveFileTransfer.Paths);
        var directories = plan.Directories.ToHashSet(ArchiveFileTransfer.Paths);
        foreach (var f in plan.Files)
        {
            var parent = Path.GetDirectoryName(f.Relative);
            while (!string.IsNullOrEmpty(parent)) { directories.Add(parent); parent = Path.GetDirectoryName(parent); }
        }
        if (resumeRelinkRun != null)
        {
            // Legacy completed relinks have no durable DRP checksum. Retain the old export,
            // but never trust it for Move: verify the exact previous transfer and regenerate it.
            Dictionary<string, (long Length, string Hash)>? publishedFiles = null;
            if (resumePublished)
            {
                var report = ReadPublishedRecoveryReport(resumeRelinkRun, ResumeStaging, retainedBackup);
                var manifest = report.EmbeddedManifest!.Value;
                publishedFiles = manifest.GetProperty("Files").EnumerateArray().ToDictionary(
                    e => e.GetProperty("Path").GetString()!, e => (e.GetProperty("Length").GetInt64(), e.GetProperty("SHA256").GetString()!), ArchiveFileTransfer.Paths);
                var publishedDirs = manifest.GetProperty("Directories").EnumerateArray().Select(e => e.GetString()!).ToHashSet(ArchiveFileTransfer.Paths);
                var actualFiles = actual.Where(e => !e.Value.Directory).Select(e => e.Key).ToHashSet(ArchiveFileTransfer.Paths);
                if (!publishedFiles.Keys.Append(ArchiveResultFile.Name).All(relative => actualFiles.Contains(relative) ||
                        (retainedBackup != null && File.Exists(ContainedRecoveryFile(retainedBackup, relative)))) ||
                    !publishedDirs.All(dir => actual.TryGetValue(dir, out var item) && item.Directory))
                    throw new IOException("Previous published archive contains unexpected or missing entries; retained.");
                foreach (var dir in publishedDirs) directories.Add(dir);
            }
            previousHashes = new(ArchiveFileTransfer.Paths);
            retainedPreviousFiles.Clear();
            var expectedFiles = plan.Files.ToDictionary(f => f.Relative, ArchiveFileTransfer.Paths);
            void RetainPrevious(RetainedArchiveFile entry)
            {
                if (publishedFiles == null || !publishedFiles.TryGetValue(entry.Path, out var saved) ||
                    saved.Length != entry.Length || saved.Hash != entry.SHA256 ||
                    directories.Contains(entry.Path) || !actual.TryGetValue(entry.Path, out var actualEntry) ||
                    actualEntry.Directory || actualEntry.Length != entry.Length || entry.SHA256.Length != 64 ||
                    !Path.IsPathFullyQualified(entry.Source))
                    throw new IOException("Previous archive file receipt is invalid; retained: " + entry.Path);
                var target = RecoveryFile(ResumeStaging, retainedBackup, entry.Path);
                if (!ArchiveFileTransfer.Paths.Equals(target, ContainedRecoveryFile(ResumeStaging, entry.Path)) ||
                    ArchiveFileTransfer.Hash(target, CancellationToken.None) != entry.SHA256)
                    throw new IOException("Previous archive file no longer matches its verified bytes; retained: " + entry.Path);
                if (expectedFiles.TryGetValue(entry.Path, out var currentFile))
                {
                    if (!ArchiveFileTransfer.Paths.Equals(currentFile.Source, entry.Source) || currentFile.Length != entry.Length)
                        throw new IOException("Previous archive path conflicts with the current plan; retained: " + entry.Path);
                    previousHashes.Add(entry.Path, entry.SHA256);
                }
                else
                {
                    retainedPreviousFiles.Add(entry.Path, entry);
                    files.Add(entry.Path); // Keep the historical bytes inside the archive, not in scratch.
                }
            }
            if (publishedFiles != null)
            {
                var oldManifest = ReadPublishedRecoveryReport(resumeRelinkRun, ResumeStaging, retainedBackup).EmbeddedManifest!.Value;
                if (oldManifest.TryGetProperty("RetainedPreviousFiles", out var historical))
                    foreach (var e in historical.EnumerateArray())
                        RetainPrevious(e.Deserialize<RetainedArchiveFile>() ?? throw new IOException("Invalid historical archive receipt."));
            }
            using (var command = Command("SELECT source,relativePath,length,sourceIdentity,sha256 FROM files WHERE runId=$id AND state='Copied'", ("$id", resumeRelinkRun)))
            using (var reader = command.ExecuteReader())
            {
                while (reader.Read())
                {
                    var relative = reader.GetString(1);
                    var source = reader.GetString(0);
                    var length = reader.GetInt64(2);
                    if (!expectedFiles.TryGetValue(relative, out var file) && publishedFiles != null &&
                        !reader.IsDBNull(3) && !reader.IsDBNull(4))
                    {
                        RetainPrevious(new RetainedArchiveFile(source, relative, length, reader.GetString(4)));
                        continue;
                    }
                    if (file == null || !ArchiveFileTransfer.Paths.Equals(file.Source, source) ||
                        file.Length != length || reader.IsDBNull(3) || JsonSerializer.Serialize(file.Identity) != reader.GetString(3) ||
                        reader.IsDBNull(4) || reader.GetString(4).Length != 64 || !actual.TryGetValue(relative, out var item) || item.Directory || item.Length != file.Length)
                        throw new IOException("Previously verified archive plan changed; existing data was retained: " + relative);
                    if (publishedFiles != null && (!publishedFiles.TryGetValue(relative, out var saved) || saved.Length != file.Length || saved.Hash != reader.GetString(4)))
                        throw new IOException("Previous copied file receipt differs from the published manifest: " + relative);
                    previousHashes.Add(relative, reader.GetString(4));
                }
            }
            foreach (var retained in retainedPreviousFiles.Values)
                Event("Recovery", "PreviousArchiveFileRetained", retained.Path);
            // A newly discovered file can be copied from the fresh verified source inventory.
            // Every previously verified file must still match its original receipt and bytes;
            // an extra existing target without such a receipt is never silently adopted.
            var attemptFiles = new Dictionary<string, (string Source, long Length, string Identity, string? Hash)>(ArchiveFileTransfer.Paths);
            if (resumeAttemptId != null)
            {
                using var command = Command("""
                    SELECT f.source,f.relativePath,f.length,f.sourceIdentity,f.sha256
                    FROM files f JOIN runs r ON r.id=f.runId
                    WHERE r.state='Acknowledged' AND r.stagingIdentity=$identity
                    AND r.request=(SELECT request FROM runs WHERE id=$current)
                    AND EXISTS (SELECT 1 FROM events e WHERE e.runId=r.id AND e.step='Recovery' AND e.state='ReusingVerifiedRelink' AND e.detail=$ancestor)
                    AND NOT EXISTS (SELECT 1 FROM events e WHERE e.runId=r.id AND e.step='Run' AND e.state='Ended')
                    AND NOT EXISTS (SELECT 1 FROM steps s WHERE s.runId=r.id AND ((s.name IN ('RelinkProjects','Publish') AND s.state<>'Pending') OR (s.kind='Irreversible' AND s.state NOT IN ('Pending','Skipped'))))
                    ORDER BY r.startedUtc DESC, f.ordinal
                    """, ("$identity", resumeIdentity), ("$current", Run), ("$ancestor", resumeRelinkRun));
                using var rows = command.ExecuteReader();
                var currentFiles = plan.Files.ToDictionary(f => f.Relative, ArchiveFileTransfer.Paths);
                while (rows.Read())
                {
                    var relative = rows.GetString(1);
                    var candidate = (Source: rows.GetString(0), Length: rows.GetInt64(2), Identity: rows.IsDBNull(3) ? "" : rows.GetString(3), Hash: rows.IsDBNull(4) ? null : rows.GetString(4));
                    if (!currentFiles.TryGetValue(relative, out var currentFile) || !ArchiveFileTransfer.Paths.Equals(candidate.Source, currentFile.Source) ||
                        candidate.Length != currentFile.Length || candidate.Identity != JsonSerializer.Serialize(currentFile.Identity)) continue;
                    if (!attemptFiles.TryGetValue(relative, out var current) || (current.Hash == null && candidate.Hash != null))
                        attemptFiles[relative] = candidate;
                }
            }
            foreach (var addition in plan.Files.Where(f => !previousHashes.ContainsKey(f.Relative)).ToArray())
                if (actual.TryGetValue(addition.Relative, out var additionState))
                {
                    if (!attemptFiles.TryGetValue(addition.Relative, out var old) || !ArchiveFileTransfer.Paths.Equals(old.Source, addition.Source) ||
                        old.Length != addition.Length || old.Identity != JsonSerializer.Serialize(addition.Identity) || additionState.Directory || additionState.Length > addition.Length)
                        throw new IOException("New file already exists without a matching transfer record; retained: " + addition.Relative);
                    if (old.Hash != null)
                    {
                        if (additionState.Length != addition.Length) throw new IOException("Completed recovery file changed: " + addition.Relative);
                        previousHashes.Add(addition.Relative, old.Hash);
                    }
                }
            if (actual.TryGetValue(ArchiveResultFile.Name, out var resultEntry))
            {
                if (resultEntry.Directory) throw new IOException("Previous result is not a regular file.");
                var previous = ArchiveResultFile.Read(ResumeStaging);
                if (previous.RunId != resumeRelinkRun || previous.Completed || (previous.EmbeddedManifest != null) != resumePublished)
                    throw new IOException("Previous result is not the incomplete run's report; retained.");
                previousResult = Path.Combine(ResumeStaging, ArchiveResultFile.Name);
                files.Add(ArchiveResultFile.Name);
            }
            var extra = actual.Where(e => !e.Value.Directory && !files.Contains(e.Key)).ToArray();
            if (publishedFiles == null)
            {
                if (extra.Length != 1 || Path.GetDirectoryName(extra[0].Key) is not "" ||
                    !Path.GetExtension(extra[0].Key).Equals(".drp", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Previous archive export is missing or ambiguous; all files were retained.");
                previousDrp = Path.Combine(ResumeStaging, extra[0].Key);
                ArchiveExecution.ValidateDrp(previousDrp);
                files.Add(extra[0].Key);
            }
            else
            {
                var report = ReadPublishedRecoveryReport(resumeRelinkRun, ResumeStaging, retainedBackup);
                var drpRelative = report.EmbeddedManifest!.Value.GetProperty("ProjectFile").GetString()!;
                var drpLocation = RecoveryFile(ResumeStaging, retainedBackup, drpRelative);
                previousDrp = ArchiveFileTransfer.Inside(ResumeStaging, drpLocation) ? drpLocation : null;
                previousGenerated = new(ArchiveFileTransfer.Paths);
                foreach (var e in extra)
                {
                    var path = Path.Combine(ResumeStaging, e.Key);
                    if (!publishedFiles.TryGetValue(e.Key, out var saved) || saved.Length != e.Value.Length || ArchiveFileTransfer.Hash(path, CancellationToken.None) != saved.Hash)
                        throw new IOException("Previous generated archive file changed; retained: " + e.Key);
                    if (!ArchiveFileTransfer.Paths.Equals(path, previousDrp)) previousGenerated.Add(e.Key, saved.Hash);
                    files.Add(e.Key);
                }
            }
            // Resolve can create empty standard directories during its previous control import.
            foreach (var e in actual.Where(e => e.Value.Directory && !directories.Contains(e.Key)))
                if (e.Key is "Capture" or "Gallery" && !actual.Keys.Any(k => k.StartsWith(e.Key + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    directories.Add(e.Key);
        }
        if ((!resumePublished && (!actual.TryGetValue(ArchiveExecution.IncompleteMarker, out var marker) || marker.Directory || marker.Length != 0)) ||
            actual.Any(e => e.Value.Directory ? !directories.Contains(e.Key) : !files.Contains(e.Key)))
            throw new IOException("Previous incomplete archive contains unexpected files or directories; it was retained.");
        PhysicalPathSafety.Require(ResumeStaging, expected);
        return ResumeStaging;
    }

    internal void RetainPreviousRelinkExport(string archiveRoot, CancellationToken token)
    {
        if (previousDrp == null && previousResult == null && (previousGenerated == null || previousGenerated.Count == 0)) return;
        token.ThrowIfCancellationRequested();
        var expected = JsonSerializer.Deserialize<PhysicalIdentity>(resumeIdentity!) ?? throw new IOException("Missing previous archive identity.");
        PhysicalPathSafety.Require(ResumeStaging!, expected);
        var backup = retainedBackup ?? Path.Combine(archiveRoot, ".archive-relink-backup-" + Guid.NewGuid().ToString("N"));
        if (retainedBackup == null)
        {
            if (Directory.Exists(backup) || File.Exists(backup)) throw new IOException("Previous export backup location already exists.");
            Event("Recovery", "PreviousArchiveMetadataRetentionPlanned", backup);
            Flush();
            Directory.CreateDirectory(backup);
            ArchiveFileTransfer.Check(backup);
            var backupIdentity = PhysicalPathSafety.Read(backup).Identity;
            PhysicalPathSafety.RequireSameVolume(PhysicalPathSafety.Read(archiveRoot).Identity, backupIdentity, backup);
            retainedBackup = backup; retainedBackupIdentity = JsonSerializer.Serialize(backupIdentity);
            Event("Recovery", "PreviousArchiveMetadataRetentionReady", JsonSerializer.Serialize(new RetainedMetadata(backup, retainedBackupIdentity)));
            Flush();
        }
        else
        {
            var backupIdentity = JsonSerializer.Deserialize<PhysicalIdentity>(retainedBackupIdentity!) ?? throw new IOException("Previous metadata backup identity unavailable.");
            PhysicalPathSafety.Require(backup, backupIdentity);
        }
        if (previousDrp != null)
        {
            ArchiveFileTransfer.Check(previousDrp);
            var identity = PhysicalPathSafety.Read(previousDrp).Identity;
            PhysicalPathSafety.RequireSingleLink(previousDrp, identity);
            ArchiveExecution.ValidateDrp(previousDrp);
            var retained = Path.Combine(backup, Path.GetFileName(previousDrp));
            PhysicalPathSafety.Require(ResumeStaging!, expected);
            PhysicalPathSafety.Require(previousDrp, identity);
            File.Move(previousDrp, retained);
            PhysicalPathSafety.Require(retained, identity);
            Event("Recovery", "PreviousExportRetained", retained);
        }
        if (previousResult != null)
        {
            var previous = ArchiveResultFile.Read(ResumeStaging!);
            if (previous.RunId != resumeRelinkRun || previous.Completed || (previous.EmbeddedManifest != null) != resumePublished)
                throw new IOException("Previous incomplete report changed; retained.");
            var reportIdentity = PhysicalPathSafety.Read(previousResult).Identity;
            PhysicalPathSafety.RequireSingleLink(previousResult, reportIdentity);
            var reportBackup = Path.Combine(backup, ArchiveResultFile.Name);
            PhysicalPathSafety.Require(ResumeStaging!, expected);
            PhysicalPathSafety.Require(previousResult, reportIdentity);
            File.Move(previousResult, reportBackup);
            PhysicalPathSafety.Require(reportBackup, reportIdentity);
            Event("Recovery", "PreviousReportRetained", reportBackup);
        }
        foreach (var generated in previousGenerated ?? new Dictionary<string, string>())
        {
            var from = Path.Combine(ResumeStaging!, generated.Key);
            var to = Path.Combine(backup, generated.Key);
            if (!ArchiveFileTransfer.Inside(ResumeStaging!, from) || !ArchiveFileTransfer.Inside(backup, to)) throw new IOException("Previous generated file path escaped archive.");
            ArchiveFileTransfer.Check(from);
            var generatedId = PhysicalPathSafety.Read(from).Identity;
            PhysicalPathSafety.RequireSingleLink(from, generatedId);
            if (ArchiveFileTransfer.Hash(from, token) != generated.Value) throw new IOException("Previous generated file changed; retained.");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            ArchiveFileTransfer.Check(Path.GetDirectoryName(to)!);
            PhysicalPathSafety.Require(from, generatedId);
            File.Move(from, to);
            PhysicalPathSafety.Require(to, generatedId);
            Event("Recovery", "PreviousGeneratedFileRetained", to);
        }
        previousDrp = null; previousResult = null; previousGenerated = null;
    }

    internal void StartLibraryCheck()
    {
        Event("Library", "ReadOnlyCheck");
        Start("Library");
    }

    internal void RecordLibrarySwitchRequest()
    {
        Flush();
        Execute("UPDATE runs SET nativeSessions=$sessions WHERE id=$id", ("$sessions", JsonSerializer.Serialize(nativeSessions())), ("$id", Run));
        Event("Library", "SwitchRequested");
    }

    internal void Start(string step, long? target = null, string? detail = null)
    {
        Flush();
        if (step is "Library" or "Snapshots" or "RelinkProjects" or "RemoveProjects")
            Execute("UPDATE runs SET nativeSessions=$sessions WHERE id=$id", ("$sessions", JsonSerializer.Serialize(nativeSessions())), ("$id", Run));
        if (Execute("UPDATE steps SET targetCount=coalesce($target,targetCount),state='Running',detail=$detail WHERE runId=$id AND name=$name AND state IN ('Pending','Running')",
            ("$target", target), ("$detail", detail), ("$id", Run), ("$name", step)) != 1)
            throw new IOException("Invalid archive step: " + step);
        Event(step, "Running", detail);
        NotifyProgress();
    }
    internal void Advance(string step, string? detail = null)
    {
        Flush();
        if (Execute("""
            UPDATE steps SET currentCount=currentCount+1,
                state=CASE WHEN currentCount+1=targetCount THEN 'Complete' ELSE 'Running' END,
                detail=$detail WHERE runId=$id AND name=$name AND state='Running' AND currentCount<targetCount
            """, ("$detail", detail), ("$id", Run), ("$name", step)) != 1)
            throw new IOException("Invalid archive advancement: " + step);
        Event(step, "Advanced", detail);
        NotifyProgress();
    }
    internal void Done(string step, string? detail = null)
    {
        Flush();
        if (Execute("UPDATE steps SET currentCount=targetCount,state='Complete',detail=$detail WHERE runId=$id AND name=$name AND state='Running' AND targetCount IS NOT NULL AND (name NOT IN ('CopyFiles','VerifyCopiedFiles','VerifyFinalFiles') OR currentCount=targetCount)",
            ("$detail", detail), ("$id", Run), ("$name", step)) != 1)
            throw new IOException("Invalid archive completion: " + step);
        Event(step, "Complete", detail);
        NotifyProgress();
    }
    internal void Warn(string step, string detail)
    {
        Flush();
        if (step != "VerifyProjectNames" ||
            Execute("UPDATE steps SET state='Warning',detail=$detail WHERE runId=$id AND name=$name AND state='Running'",
                ("$detail", detail), ("$id", Run), ("$name", step)) != 1)
            throw new IOException("Invalid archive step warning: " + step);
        Event(step, "Warning", detail);
        NotifyProgress();
    }

    internal void Skip(string step, string detail)
    {
        Flush();
        Execute("UPDATE steps SET state='Skipped',detail=$detail WHERE runId=$id AND name=$name AND state IN ('Pending','Running')",
            ("$detail", detail), ("$id", Run), ("$name", step));
        Event(step, "Skipped", detail);
        NotifyProgress();
    }

    internal void PlanFiles(ArchivePlan plan)
    {
        Flush();
        using var tx = connection.BeginTransaction();
        batch = tx;
        try
        {
            for (int i = 0; i < plan.Files.Length; ++i)
            {
                var f = plan.Files[i];
                Execute("INSERT INTO files(runId,ordinal,source,relativePath,length,sourceIdentity) VALUES($id,$n,$source,$path,$length,$identity)",
                    ("$id", Run), ("$n", i), ("$source", f.Source), ("$path", f.Relative), ("$length", f.Length), ("$identity", JsonSerializer.Serialize(f.Identity)));
            }
            Execute("UPDATE steps SET targetCount=$count WHERE runId=$id AND name IN ('CopyFiles','VerifyCopiedFiles','VerifyFinalFiles')",
                ("$count", plan.Files.Length), ("$id", Run));
            tx.Commit();
        }
        finally { batch = null; }
        NotifyProgress();
    }

    internal void Copied(ArchiveFile file, string sha256)
    {
        if (previousHashes != null && previousHashes.TryGetValue(file.Relative, out var expected) && expected != sha256)
            throw new IOException("Previously verified file content changed; existing data was retained: " + file.Relative);
        // Batch receipts for tiny files; a crash can lose the last batch, which must be reverified.
        batch ??= connection.BeginTransaction();
        if (Execute("UPDATE files SET state='Copied',sha256=$hash WHERE runId=$id AND relativePath=$path AND state='Pending'",
            ("$hash", sha256), ("$id", Run), ("$path", file.Relative)) != 1) throw new IOException("Unexpected file receipt.");
        Execute("UPDATE steps SET currentCount=currentCount+1 WHERE runId=$id AND name='CopyFiles' AND state='Running'", ("$id", Run));
        if (++batchCount >= 32) Flush();
        NotifyProgress(false);
    }

    internal void Removed(string path)
    {
        batch ??= connection.BeginTransaction();
        if (Execute("""
            UPDATE steps SET currentCount=currentCount+1,
                state=CASE WHEN currentCount+1=targetCount THEN 'Complete' ELSE 'Running' END,
                detail=$path WHERE runId=$id AND name='RemoveSourceEntries' AND state='Running' AND currentCount<targetCount
            """, ("$path", path), ("$id", Run)) != 1) throw new IOException("Unexpected source cleanup receipt.");
        Event("RemoveSourceEntries", "Removed", path);
        if (++batchCount >= 32) Flush();
        NotifyProgress(false);
    }

    internal void Verified(string step)
    {
        batch ??= connection.BeginTransaction();
        if (Execute("UPDATE steps SET currentCount=currentCount+1 WHERE runId=$id AND name=$step AND state='Running' AND currentCount<targetCount",
            ("$id", Run), ("$step", step)) != 1) throw new IOException("Unexpected checksum receipt.");
        if (++batchCount >= 32) Flush();
        NotifyProgress(false);
    }

    internal void RecordChecksum(string stage, ArchiveChecksumReceipt receipt)
    {
        batch ??= connection.BeginTransaction();
        Execute("""
            INSERT INTO checksums(runId,timeUtc,stage,path,expectedLength,actualLength,expectedSha256,actualSha256,verified,detail)
            VALUES($id,$time,$stage,$path,$el,$al,$eh,$ah,$verified,$detail)
            """, ("$id", Run), ("$time", Now), ("$stage", stage), ("$path", receipt.Path),
            ("$el", receipt.ExpectedLength), ("$al", receipt.ActualLength), ("$eh", receipt.ExpectedSha256),
            ("$ah", receipt.ActualSha256), ("$verified", receipt.Verified ? 1 : 0), ("$detail", receipt.Detail));
        if (++batchCount >= 32) Flush();
    }

    internal void PrepareResult(bool success, string? detail)
    {
        Flush();
        if (success && Scalar("SELECT count(*) FROM steps WHERE runId=$id AND state NOT IN ('Complete','Skipped','Warning')", ("$id", Run)) != 0)
            throw new IOException("Archive journal still contains unfinished steps; recovery record retained.");
        Execute("UPDATE runs SET state=$state,error=$error WHERE id=$id",
            ("$state", success ? "Result" : "Review"), ("$error", detail), ("$id", Run));
        Event("Run", success ? "Result" : "Review", detail);
    }

    private sealed record CleanupCheckpoint(string Root, PhysicalIdentity Identity, Dictionary<string, ArchiveExecution.SourceEntry> Entries, Dictionary<string, string> Hashes);

    internal void RecordCleanupCheckpoint(string root, PhysicalIdentity? identity,
        Dictionary<string, ArchiveExecution.SourceEntry> entries, Dictionary<string, string> hashes)
    {
        if (identity == null) return;
        Event("Recovery", "MoveCleanupCheckpoint", JsonSerializer.Serialize(new CleanupCheckpoint(root, identity, entries,
            hashes.Where(p => ArchiveFileTransfer.Inside(root, p.Key)).ToDictionary(p => p.Key, p => p.Value, ArchiveFileTransfer.Paths))));
        Flush();
    }

    internal async System.Threading.Tasks.Task ResumeFinalCleanupAsync(ArchiveRecovery prior, CancellationToken token, Action<string>? progress = null,
        Func<CancellationToken, System.Threading.Tasks.Task>? closeResolve = null,
        Action<string, string, string, string[], CancellationToken>? verifyLibrary = null)
    {
        if (!prior.FinalCleanup || prior.Id != Run || prior.Destination == null || prior.StagingIdentity == null)
            throw new IOException("Cleanup-only recovery is not available.");
        var current = Recover(prepare: false);
        if (current == null || !current.FinalCleanup || current.Id != prior.Id || current.Request != prior.Request)
            throw new IOException("Interrupted cleanup changed. Existing files retained.");
        using var request = JsonDocument.Parse(prior.Request);
        var value = request.RootElement;
        var projects = value.GetProperty("Projects").EnumerateArray().ToArray();
        var root = projects.SelectMany(p => p.GetProperty("Roots").EnumerateArray().Select(r => r.GetString()!)).Distinct(ArchiveFileTransfer.Paths).Single();
        var work = value.GetProperty("Work").GetString()!;
        var library = value.GetProperty("Library").GetString()!;
        var archive = value.GetProperty("Archive").GetString()!;
        var folder = prior.Destination;
        var ids = projects.Select(p => p.GetProperty("Id").GetString()!).ToArray();
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(library) ||
            !ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(root), work) ||
            !ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(folder), archive))
            throw new IOException("Cleanup paths do not match the saved request.");
        bool alreadyQuarantined = !Directory.Exists(root);
        var liveRoot = alreadyQuarantined ? prior.Quarantine ?? throw new IOException("Missing quarantined folder.") : root;
        if (!ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(liveRoot), work))
            throw new IOException("Quarantine escaped the working folder.");
        ArchiveFileTransfer.Check(liveRoot); ArchiveFileTransfer.Check(folder); ArchiveFileTransfer.Check(library);
        PhysicalPathSafety.Separate(liveRoot, folder);
        var archiveId = JsonSerializer.Deserialize<PhysicalIdentity>(prior.StagingIdentity) ?? throw new IOException("Archive identity unavailable.");
        PhysicalPathSafety.Require(folder, archiveId);
        var report = ReadPublishedRecoveryReport(Run, folder);
        var manifest = report.EmbeddedManifest!.Value;
        var archiveHashes = new Dictionary<string, string>(ArchiveFileTransfer.Paths);
        var archiveLengths = new Dictionary<string, long>(ArchiveFileTransfer.Paths);
        foreach (var e in manifest.GetProperty("Files").EnumerateArray())
        {
            var path = ContainedRecoveryFile(folder, e.GetProperty("Path").GetString()!);
            archiveHashes.Add(path, e.GetProperty("SHA256").GetString()!);
            archiveLengths.Add(path, e.GetProperty("Length").GetInt64());
        }
        var reportPath = Path.Combine(folder, ArchiveResultFile.Name);
        archiveHashes.Add(reportPath, ArchiveFileTransfer.Hash(reportPath, token));
        archiveLengths.Add(reportPath, new FileInfo(reportPath).Length);
        var archiveState = ArchiveExecution.SourceState(folder, token);
        if (!archiveState.Where(e => !e.Value.Directory).Select(e => Path.Combine(folder, e.Key)).ToHashSet(ArchiveFileTransfer.Paths).SetEquals(archiveHashes.Keys) ||
            !archiveState.Where(e => e.Value.Directory).Select(e => e.Key).ToHashSet(ArchiveFileTransfer.Paths)
             .SetEquals(manifest.GetProperty("Directories").EnumerateArray().Select(e => e.GetString()!)))
            throw new IOException("Archive inventory changed. Original retained.");
        progress?.Invoke("Closing DaVinci Resolve before resuming original cleanup");
        await (closeResolve ?? DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter.ResolveAdapter.CloseResolveForMoveAsync)(token);
        void VerifyLibrary()
        {
            if (verifyLibrary != null) { verifyLibrary(root, work, library, ids, token); return; }
            var scan = new ProjectArchiverService().Scan(library, work, token, includeUnmapped: true);
            try
            {
                if (scan.Warnings != 0 || scan.Projects.Any(p => !p.MediaPoolComplete || ids.Contains(p.Id, StringComparer.Ordinal)) ||
                    SharedArchiveExecution.HasRemainingUse(root, work, library, token) ||
                    (alreadyQuarantined && SharedArchiveExecution.HasRemainingUse(liveRoot, work, library, token)))
                    throw new IOException("A project still requires the source folder or the library cannot be verified.");
            }
            finally { foreach (var project in scan.Projects) project.DisposeThumbnails(); }
        }
        VerifyLibrary();
        var originalState = ArchiveExecution.SourceState(liveRoot, token, allowLinks: true);
        var rootId = PhysicalPathSafety.Read(liveRoot).Identity;
        int originalCount = originalState.Count;
        Dictionary<string, string> sourceHashes;
        using (var command = Command("SELECT detail FROM events WHERE runId=$id AND step='Recovery' AND state='MoveCleanupCheckpoint' ORDER BY sequence DESC LIMIT 1", ("$id", Run)))
        {
            if (command.ExecuteScalar() is string json)
            {
                var old = JsonSerializer.Deserialize<CleanupCheckpoint>(json) ?? throw new IOException("Invalid source checkpoint.");
                if (!ArchiveFileTransfer.Paths.Equals(old.Root, root) || old.Identity != rootId ||
                    (alreadyQuarantined
                        ? originalState.Any(e => !old.Entries.TryGetValue(e.Key, out var savedEntry) || savedEntry != e.Value)
                        : !ArchiveExecution.SameState(old.Entries, originalState)))
                    throw new IOException("Source inventory changed since the verified Move checkpoint.");
                originalCount = old.Entries.Count;
                sourceHashes = new(old.Hashes, ArchiveFileTransfer.Paths);
                if (alreadyQuarantined)
                    foreach (var missing in old.Entries.Keys.Except(originalState.Keys, ArchiveFileTransfer.Paths))
                        Event("Recovery", "PreviouslyRemovedOrAbsent", missing);
            }
            else
            {
                // Older journals do not contain the root identity. Prove the original folder from
                // every present file's recorded physical identity and checksum and the published
                // archive. Never approve unknown files, links, or excluded files on this path.
                if (alreadyQuarantined || originalState.Count == 0 || originalState.Values.Any(e => e.LinkTarget != null))
                    throw new IOException("Original source identity cannot be established from the old journal.");
                var copied = new Dictionary<string, (string Source, string Relative, long Length, PhysicalIdentity Identity, string Hash)>(ArchiveFileTransfer.Paths);
                using (var rows = Command("SELECT source,relativePath,length,sourceIdentity,sha256 FROM files WHERE runId=$id AND state='Copied' AND sourceIdentity IS NOT NULL AND sha256 IS NOT NULL", ("$id", Run)))
                using (var reader = rows.ExecuteReader())
                    while (reader.Read())
                        if (ArchiveFileTransfer.Inside(root, reader.GetString(0)))
                            copied.Add(reader.GetString(0), (reader.GetString(0), reader.GetString(1), reader.GetInt64(2),
                                JsonSerializer.Deserialize<PhysicalIdentity>(reader.GetString(3)) ?? throw new IOException("Invalid source identity."), reader.GetString(4)));
                sourceHashes = new(ArchiveFileTransfer.Paths);
                foreach (var e in originalState.Where(p => !p.Value.Directory))
                {
                    var path = Path.Combine(root, e.Key);
                    if (!copied.TryGetValue(path, out var saved) || saved.Identity != e.Value.Identity || saved.Length != e.Value.Length ||
                        !archiveHashes.TryGetValue(ContainedRecoveryFile(folder, saved.Relative), out var hash) || hash != saved.Hash ||
                        // Windows Recheck proves identity, length and metadata under the read lease;
                        // it intentionally does not store a second digest. Require both the original
                        // full-hash receipt and the later successful lease recheck.
                        Scalar("SELECT count(*) FROM checksums WHERE runId=$id AND stage='MovePreflight' AND path=$path AND verified=1 AND actualSha256=$hash AND expectedSha256=$hash AND actualLength=$length",
                            ("$id", Run), ("$path", saved.Source), ("$hash", saved.Hash), ("$length", saved.Length)) == 0 ||
                        Scalar("SELECT count(*) FROM checksums WHERE runId=$id AND stage='SourceLeaseRecheck' AND path=$path AND verified=1 AND expectedSha256=$hash AND actualLength=$length AND expectedLength=$length AND (actualSha256=$hash OR (actualSha256 IS NULL AND detail='Read-only lease metadata verified; checksum not recomputed'))",
                            ("$id", Run), ("$path", saved.Source), ("$hash", saved.Hash), ("$length", saved.Length)) == 0)
                        throw new IOException("Source file does not match the old verified receipt: " + e.Key);
                    sourceHashes.Add(path, saved.Hash);
                }
                if (sourceHashes.Count == 0) throw new IOException("No original file identity could be established.");
                var archivedDirs = manifest.GetProperty("Directories").EnumerateArray().Select(e => e.GetString()!).ToHashSet(ArchiveFileTransfer.Paths);
                if (originalState.Any(e => e.Value.Directory && !archivedDirs.Contains(e.Key)))
                    throw new IOException("Original folder contains unverified directories.");
                RecordCleanupCheckpoint(root, rootId, originalState, sourceHashes);
            }
        }
        progress?.Invoke("Verifying archive before final cleanup");
        using var archiveLease = MoveReadLease.Acquire(archiveHashes, token, archiveLengths,
            receipt: receipt => RecordChecksum("CleanupArchiveRecheck", receipt),
            bytesRead: ArchiveMoveSafety.HashProgress(progress, "Verifying archive before final cleanup", archiveLengths.Values.Sum()));
        void VerifyArchive()
        {
            PhysicalPathSafety.Require(folder, archiveId);
            ArchiveMoveSafety.VerifyArchiveInventory(folder, archiveState, token); // all bytes are leased and were already hashed
        }
        VerifyArchive(); VerifyLibrary();
        ArchiveMoveSafety.RequireState(liveRoot, originalState, token);
        PhysicalPathSafety.Require(liveRoot, rootId);
        var renamed = prior.Quarantine ?? Path.Combine(work, ".archive-moved-" + Guid.NewGuid().ToString("N"));
        if (!ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(renamed), work) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(renamed), @"^\.archive-moved-[0-9a-f]{32}$") ||
            File.Exists(renamed) || (!alreadyQuarantined && Directory.Exists(renamed)))
            throw new IOException("Quarantine path is invalid or occupied. Original retained.");
        using var journal = new MoveJournal(root, folder, renamed, ids);
        Flush();
        if (!alreadyQuarantined)
        {
            Execute("UPDATE steps SET state='Pending',currentCount=0,detail=NULL WHERE runId=$id AND name='Quarantine'", ("$id", Run));
            Paths(quarantine: renamed);
            Start("Quarantine");
            journal.Record("before-quarantine");
            token.ThrowIfCancellationRequested();
            await ArchiveMoveSafety.IsolateSourceAsync(root, renamed, originalState, rootId, token, progress, RecordQuarantineRetry);
            PhysicalPathSafety.Require(renamed, rootId);
            journal.Record("quarantined"); Done("Quarantine");
        }
        else
        {
            PhysicalPathSafety.Require(renamed, rootId);
            Execute("UPDATE steps SET state='Complete',currentCount=targetCount,detail=NULL WHERE runId=$id AND name='Quarantine'", ("$id", Run));
            Event("Recovery", "QuarantineAlreadyVerified", renamed);
        }
        VerifyLibrary();
        Execute("UPDATE steps SET state='Pending',currentCount=$count,detail=NULL WHERE runId=$id AND name='RemoveSourceEntries'",
            ("$id", Run), ("$count", originalCount - originalState.Count));
        Start("RemoveSourceEntries", originalCount + 1);
        journal.Record("before-cleanup");
        ArchiveMoveSafety.DeleteQuarantine(root, renamed, originalState, sourceHashes, rootId, VerifyArchive, token,
            path => Removed(path), receipt => RecordChecksum("VerifyQuarantinedSource", receipt), verifyAllSourceBeforeCleanup: false);
        Flush(); journal.Record("complete");
        if (Scalar("SELECT count(*) FROM steps WHERE runId=$id AND name='ScratchCleanup' AND state='Pending'", ("$id", Run)) == 1)
            Skip("ScratchCleanup", "Previous temporary files retained");
    }

    internal void SaveCatalogDetails(IEnumerable<DaVinciResolveWorkflowTool.Features.ProjectArchiver.Models.ProjectArchiverDataModel> projects)
        => Event("Catalog", "Metadata", JsonSerializer.Serialize(projects.Select(ArchivedProjectDetails.From).ToArray()));

    internal bool PersistArchiveResult(ArchiveRunProgress result, string? outcome, bool success, bool allowStaging, string? expectedFolder = null)
    {
        Flush();
        string? staging, destination, identity, request;
        using (var command = Command("SELECT staging,destination,stagingIdentity,request FROM runs WHERE id=$id", ("$id", Run)))
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return false;
            string? Get(int i) => reader.IsDBNull(i) ? null : reader.GetString(i);
            staging = Get(0); destination = Get(1); identity = Get(2); request = Get(3);
        }
        var folder = destination != null && Directory.Exists(destination) ? destination : allowStaging && staging != null && Directory.Exists(staging) ? staging : null;
        if (folder == null) return false;
        if (expectedFolder != null && !ArchiveFileTransfer.Paths.Equals(folder, expectedFolder)) throw new IOException("Archive result outcome folder differs from the journal.");
        if (request == null) throw new IOException("Archive result has no verified request.");
        using var json = JsonDocument.Parse(request);
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(json.RootElement.GetProperty("Archive").GetString()!));
        if (!ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(folder), parent)) throw new IOException("Archive result target is outside the configured archive folder.");
        ArchiveFileTransfer.Check(folder);
        var expected = identity == null ? null : JsonSerializer.Deserialize<PhysicalIdentity>(identity);
        if (expected == null && (OperatingSystem.IsWindows() || expectedFolder == null)) throw new IOException("Archive result folder identity is unavailable.");
        if (expected != null && !expected.Directory) throw new IOException("Invalid archive result folder identity.");
        PhysicalPathSafety.Require(folder, expected);
        var final = Path.Combine(folder, ArchiveResultFile.Name);
        var manifestPath = Path.Combine(folder, ArchiveExecution.Manifest);
        string? verifiedHash;
        using (var receipt = Command("""SELECT actualSha256 FROM checksums WHERE runId=$id AND stage='Publish' AND path=$path AND verified=1 AND actualSha256=expectedSha256 ORDER BY sequence DESC LIMIT 1""",
            ("$id", Run), ("$path", manifestPath)))
            verifiedHash = receipt.ExecuteScalar() as string;
        // The intermediate manifest is still required for the existing publish and Move leases.
        // Compact it only after publication and after the unified report has been durably saved.
        PhysicalIdentity? manifestIdentity = null;
        byte[]? manifest = null;
        if (verifiedHash != null && File.Exists(manifestPath))
        {
            ArchiveFileTransfer.Check(manifestPath);
            manifestIdentity = PhysicalPathSafety.Identity(manifestPath);
            using var input = File.Open(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length > 256L * 1024 * 1024) throw new IOException("Archive manifest exceeds report size limit.");
            manifest = new byte[checked((int)input.Length)];
            input.ReadExactly(manifest);
            if (Convert.ToHexString(SHA256.HashData(manifest)) != verifiedHash)
                throw new IOException("Intermediate manifest checksum changed. Original manifest retained.");
        }
        StoredArchiveResult stored;
        if (ArchiveNames.ExistsPortable(folder, ArchiveResultFile.Name))
        {
            if (!File.Exists(final)) throw new IOException("An existing archive result was not overwritten.");
            stored = ArchiveResultFile.Read(folder);
            if (stored.RunId != Run) throw new IOException("An existing archive result was not overwritten.");
            if (success && !stored.Completed)
            {
                if (stored.EmbeddedManifest == null || verifiedHash == null || stored.ManifestHash != verifiedHash)
                    throw new IOException("Previous incomplete report lacks the verified manifest.");
                ArchiveResultFile.ValidateManifest(folder, CancellationToken.None, stored);
                var reportId = PhysicalPathSafety.Identity(final);
                var oldHash = ArchiveFileTransfer.Hash(final, CancellationToken.None);
                var temporary = Path.Combine(parent, ".workflow-result-" + Guid.NewGuid().ToString("N") + ".tmp");
                var backup = Path.Combine(parent, ".workflow-result-retained-" + Guid.NewGuid().ToString("N") + ".json");
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    WriteReport(stream, result, outcome, true, Encoding.UTF8.GetBytes(stored.EmbeddedManifest.Value.GetRawText()));
                    if (stream.Length > 256L * 1024 * 1024) throw new IOException("Unified archive result exceeds the readable size limit.");
                    stream.Flush(true);
                }
                PhysicalPathSafety.Require(folder, expected);
                PhysicalPathSafety.Require(final, reportId);
                if (ArchiveFileTransfer.Hash(final, CancellationToken.None) != oldHash) throw new IOException("Previous report changed.");
                File.Replace(temporary, final, backup);
                if (ArchiveFileTransfer.Hash(backup, CancellationToken.None) != oldHash)
                    throw new IOException("Previous report differed during replacement; backup retained.");
                stored = ArchiveResultFile.Read(folder);
                if (stored.RunId != Run || !stored.Completed || stored.ManifestHash != verifiedHash)
                    throw new IOException("Updated archive result could not be verified.");
            }
        }
        else
        {
            if (success && manifest == null) throw new IOException("Verified manifest is unavailable; journal retained.");
            var temporary = Path.Combine(parent, ".workflow-result-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                WriteReport(stream, result, outcome, success, manifest);
                if (stream.Length > 256L * 1024 * 1024) throw new IOException("Unified archive result exceeds the readable size limit.");
                stream.Flush(true);
            }
            PhysicalPathSafety.Require(folder, expected);
            File.Move(temporary, final); // Never overwrite unknown archive content.
            stored = ArchiveResultFile.Read(folder);
            if (stored.RunId != Run) throw new IOException("Saved archive result identity changed.");
        }
        // Keep the new report protected against concurrent writes/deletion while retiring the old manifest.
        using var reportLease = File.Open(final, FileMode.Open, FileAccess.Read, FileShare.Read);
        stored = ArchiveResultFile.Read(folder);
        if (stored.RunId != Run) throw new IOException("Saved archive result identity changed.");
        if (stored.SchemaVersion == 2 && stored.EmbeddedManifest != null)
        {
            if (verifiedHash == null || stored.ManifestHash != verifiedHash)
                throw new IOException("Saved archive manifest differs from the original verified receipt.");
            ArchiveResultFile.ValidateManifest(folder, CancellationToken.None, stored);
            if (manifest != null)
            {
                PhysicalPathSafety.Require(folder, expected);
                if (OperatingSystem.IsWindows())
                    PhysicalPathSafety.DeleteFile(manifestPath, manifestIdentity ?? throw new IOException("Manifest identity unavailable."), verifiedHash, CancellationToken.None);
                else
                {
                    // Copy-only platforms: only the reserved, verified, app-created intermediate file.
                    ArchiveFileTransfer.Check(manifestPath);
                    if (ArchiveFileTransfer.Hash(manifestPath, CancellationToken.None) != verifiedHash)
                        throw new IOException("Intermediate manifest changed before cleanup.");
                    File.Delete(manifestPath);
                }
            }
        }
        else if (success && stored.SchemaVersion == 2)
            throw new IOException("Saved archive result has no embedded manifest.");
        savedReportFolder = folder;
        return true;
    }

    internal void ExportReport(Stream output, ArchiveRunProgress result, string? outcome, bool success)
    {
        // A saved report is exactly what the live result view exports, including its manifest.
        if (savedReportFolder != null)
        {
            var saved = ArchiveResultFile.Read(savedReportFolder, includeBytes: true);
            if (saved.RunId != Run || saved.Bytes == null) throw new IOException("Saved archive result changed.");
            output.Write(saved.Bytes);
            return;
        }
        // If saving the report did not finish, export the journal anyway. Include the
        // intermediate manifest only when its original Publish receipt still matches.
        Flush();
        byte[]? manifest = null;
        try
        {
            using var destination = Command("SELECT destination FROM runs WHERE id=$id", ("$id", Run));
            if (destination.ExecuteScalar() is string folder)
            {
                var path = Path.Combine(folder, ArchiveExecution.Manifest);
                using var receipt = Command("""SELECT actualSha256 FROM checksums WHERE runId=$id AND stage='Publish' AND path=$path AND verified=1 AND actualSha256=expectedSha256 ORDER BY sequence DESC LIMIT 1""",
                    ("$id", Run), ("$path", path));
                if (receipt.ExecuteScalar() is string hash && File.Exists(path))
                {
                    ArchiveFileTransfer.Check(path);
                    using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (input.Length <= 256L * 1024 * 1024)
                    {
                        var bytes = new byte[checked((int)input.Length)];
                        input.ReadExactly(bytes);
                        if (Convert.ToHexString(SHA256.HashData(bytes)) == hash) manifest = bytes;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        WriteReport(output, result, outcome, success, manifest);
    }

    private void WriteReport(Stream output, ArchiveRunProgress result, string? outcome, bool success, byte[]? manifest)
    {
        Flush();
        using var writer = new Utf8JsonWriter(output, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion", 2);
        writer.WritePropertyName("archiveManifest");
        if (manifest == null) writer.WriteNullValue();
        else writer.WriteRawValue(manifest, skipInputValidation: false);
        writer.WriteString("archiveTool", ArchiveResultFile.Tool);
        writer.WriteString("generatedUtc", Now);
        writer.WriteBoolean("archiveCompleted", success);
        writer.WriteNumber("completedPercent", result.CompletedPercent);
        writer.WriteNumber("incompletePercent", 100 - result.CompletedPercent);
        writer.WriteString("outcome", outcome);
        writer.WritePropertyName("catalogProjects");
        using (var metadata = Command("SELECT detail FROM events WHERE runId=$id AND step='Catalog' AND state='Metadata' ORDER BY sequence DESC LIMIT 1", ("$id", Run)))
        {
            var value = metadata.ExecuteScalar() as string;
            if (value != null) { using var data = JsonDocument.Parse(value); data.RootElement.WriteTo(writer); }
            else { writer.WriteStartArray(); writer.WriteEndArray(); }
        }
        writer.WritePropertyName("run");
        WriteRows(writer, "SELECT id,request,startedUtc,state,staging,destination,scratch,quarantine,error,stagingIdentity,requiresReview FROM runs WHERE id=$id");
        writer.WritePropertyName("steps");
        JsonSerializer.Serialize(writer, result.Steps, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        writer.WritePropertyName("files");
        WriteRows(writer, "SELECT ordinal,source,relativePath,length,sourceIdentity,sha256,state FROM files WHERE runId=$id ORDER BY ordinal");
        writer.WritePropertyName("checksumVerifications");
        WriteRows(writer, "SELECT sequence,timeUtc,stage,path,expectedLength,actualLength,expectedSha256,actualSha256,verified,detail FROM checksums WHERE runId=$id ORDER BY sequence");
        writer.WritePropertyName("events");
        WriteRows(writer, "SELECT sequence,timeUtc,step,state,detail FROM events WHERE runId=$id ORDER BY sequence");
        writer.WriteEndObject();
        writer.Flush();
    }

    private void WriteRows(Utf8JsonWriter writer, string sql)
    {
        using var command = Command(sql, ("$id", Run));
        using var reader = command.ExecuteReader();
        writer.WriteStartArray();
        while (reader.Read())
        {
            writer.WriteStartObject();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                string key = reader.GetName(i);
                writer.WritePropertyName(key);
                if (reader.IsDBNull(i)) writer.WriteNullValue();
                else if (key == "verified" || key == "requiresReview") writer.WriteBooleanValue(reader.GetInt64(i) != 0);
                else if (key == "request")
                {
                    try { using var json = JsonDocument.Parse(reader.GetString(i)); json.RootElement.WriteTo(writer); }
                    catch (JsonException) { writer.WriteStringValue(reader.GetString(i)); }
                }
                else if (reader.GetValue(i) is long number) writer.WriteNumberValue(number);
                else writer.WriteStringValue(reader.GetString(i));
            }
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    internal void Flush()
    {
        if (batch == null) return;
        var tx = batch; batch = null; batchCount = 0;
        try { tx.Commit(); } finally { tx.Dispose(); }
    }

    internal void Finish(bool success, string? detail)
    {
        if (id == null) return;
        Flush();
        if (success)
        {
            // Complete means all applicable steps have an explicit outcome; never erase an uncertain run.
            if (Scalar("SELECT count(*) FROM steps WHERE runId=$id AND state NOT IN ('Complete','Skipped','Warning')", ("$id", Run)) != 0)
                throw new IOException("Archive journal still contains unfinished steps; recovery record retained.");
            Execute("DELETE FROM runs WHERE id=$id OR state='Acknowledged'", ("$id", Run));
        }
        else
        {
            Execute("UPDATE runs SET state='Review',error=$error WHERE id=$id", ("$error", detail), ("$id", Run));
            Event("Run", "Review", detail);
        }
        id = null;
    }

    public void Dispose()
    {
        try { Flush(); }
        finally { connection.Dispose(); lease.Dispose(); }
    }
}
