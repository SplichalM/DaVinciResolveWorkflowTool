using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// Hold read-sharing-only handles throughout the irreversible part of Move. Windows
// rejects ordinary writes, replacement and deletion while these handles are open.
// Other platforms may not enforce sharing against unrelated native processes.
internal sealed class MoveReadLease : IDisposable
{
    private readonly Dictionary<string, (FileStream Stream, string Hash, long Length, DateTime Write, PhysicalIdentity? Identity)> files = new(ArchiveFileTransfer.Paths);
    private MoveReadLease() { }
    private static string Digest(Stream stream, CancellationToken token, Action<int>? bytesRead = null)
    {
        stream.Position = 0;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int count;
        while ((count = stream.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); sha.AppendData(buffer, 0, count); bytesRead?.Invoke(count); }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
    internal static MoveReadLease Acquire(IEnumerable<KeyValuePair<string, string>> expected, CancellationToken token,
        IReadOnlyDictionary<string, long>? expectedLengths = null, IReadOnlyDictionary<string, PhysicalIdentity?>? expectedIdentities = null, Action<ArchiveChecksumReceipt>? receipt = null, Action<int>? bytesRead = null)
    {
        var result = new MoveReadLease();
        var issues = new List<string>();
        try
        {
            foreach (var file in expected)
            {
                token.ThrowIfCancellationRequested();
                long? actualLength = null;
                string? actualHash = null, error = null;
                long? expectedLength = expectedLengths != null && expectedLengths.TryGetValue(file.Key, out var saved) ? saved : null;
                try
                {
                    ArchiveFileTransfer.Check(file.Key);
                    var stream = File.Open(file.Key, FileMode.Open, FileAccess.Read, FileShare.Read);
                    try
                    {
                        var identity = PhysicalPathSafety.Identity(file.Key);
                        if (expectedIdentities != null && expectedIdentities.TryGetValue(file.Key, out var originalIdentity) && originalIdentity != identity)
                            throw new IOException("Physical file identity changed since source snapshot: " + file.Key);
                        if (identity != null && PhysicalPathSafety.FromHandle(stream.SafeFileHandle, file.Key) != identity)
                            throw new IOException("Physical file changed while opening: " + file.Key);
                        var before = File.GetLastWriteTimeUtc(file.Key);
                        var length = stream.Length;
                        var actual = Digest(stream, token, bytesRead);
                        actualLength = length; actualHash = actual;
                        if (actual != file.Value || stream.Length != length ||
                            File.GetLastWriteTimeUtc(file.Key) != before ||
                            (expectedLengths != null && (!expectedLengths.TryGetValue(file.Key, out var savedLength) || savedLength != length)))
                            throw new IOException($"Expected: {(expectedLengths != null && expectedLengths.TryGetValue(file.Key, out var bytes) ? bytes.ToString() : "unknown")} bytes, SHA-256 {file.Value}\nActual: {length} bytes, SHA-256 {actual}");
                        result.files.Add(file.Key, (stream, file.Value, length, before, identity));
                    }
                    catch { stream.Dispose(); throw; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { error = file.Key + ": " + ex.Message; issues.Add(error); }
                finally
                {
                    if (!token.IsCancellationRequested)
                        receipt?.Invoke(new(file.Key, expectedLength, actualLength, file.Value, actualHash, error == null && actualHash != null, error));
                }
            }
            if (issues.Count != 0) throw new IOException("File checksum verification failed:\n" + string.Join("\n\n", issues));
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    internal void Recheck(CancellationToken token, Action<ArchiveChecksumReceipt>? receipt = null)
    {
        foreach (var (path, file) in files)
        {
            token.ThrowIfCancellationRequested();
            long? actualLength = null;
            string? actualHash = null, error = null;
            try
            {
                ArchiveFileTransfer.Check(path);
                PhysicalPathSafety.Require(path, file.Identity);
                var info = new FileInfo(path);
                if (info.Exists) actualLength = info.Length;
                // Windows lease prevents writes; only non-Windows actually computes a new digest.
                if (!OperatingSystem.IsWindows()) actualHash = Digest(file.Stream, token);
                if (!info.Exists || info.Length != file.Length || info.LastWriteTimeUtc != file.Write ||
                    (actualHash != null && actualHash != file.Hash))
                    throw new IOException("Verified file changed during Move: " + path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { error = ex.Message; throw; }
            finally
            {
                if (!token.IsCancellationRequested)
                    receipt?.Invoke(new(path, file.Length, actualLength, file.Hash, actualHash,
                        error == null, error ?? (actualHash == null ? "Read-only lease metadata verified; checksum not recomputed" : null)));
            }
        }
    }
    public void Dispose()
    {
        foreach (var value in files.Values) value.Stream.Dispose();
        files.Clear();
    }
}

internal static class ArchiveMoveSafety
{
    private static readonly StringComparer Paths = ArchiveFileTransfer.Paths;
    internal static Action<int>? HashProgress(Action<string>? progress, string phase, long total)
    {
        if (progress == null) return null;
        long done = 0;
        int last = -1;
        return count =>
        {
            done += count;
            int percent = total == 0 ? 100 : (int)Math.Min(100, 100d * done / total);
            if (percent != last) { last = percent; progress($"{phase} - {percent}%"); }
        };
    }
    internal static Dictionary<string, string> HashExcluded(ArchivePlan plan, Dictionary<string, ArchiveExecution.SourceEntry> initial, CancellationToken token)
    {
        var copied = plan.Files.Select(f => f.Source).ToHashSet(Paths);
        var excluded = new Dictionary<string, string>(Paths);
        foreach (var entry in initial.Where(e => !e.Value.Directory && e.Value.LinkTarget == null))
        {
            var path = Path.Combine(plan.Source, entry.Key);
            if (!copied.Contains(path)) excluded[path] = ArchiveFileTransfer.Hash(path, token);
        }
        RequireState(plan.Source, initial, token);
        return excluded;
    }
    internal static Dictionary<string, string> CombineSourceHashes(Dictionary<string, string> copied, Dictionary<string, string> excluded)
    {
        var result = new Dictionary<string, string>(copied, Paths);
        foreach (var entry in excluded) result.Add(entry.Key, entry.Value);
        return result;
    }
    internal static void RequireState(string root, Dictionary<string, ArchiveExecution.SourceEntry> original, CancellationToken token)
    {
        if (!ArchiveExecution.SameState(original, ArchiveExecution.SourceState(root, token, allowLinks: original.Values.Any(x => x.LinkTarget != null))))
            throw new IOException("Original working folder changed; source retained.");
    }
    // Resolve may exit before Windows releases every source-folder lock. Retry only the
    // actual same-directory rename for transient access/sharing errors, never deletion.
    // Re-establish the complete verified inventory and root identity before every attempt.
    internal static async Task IsolateSourceAsync(string root, string quarantine,
        Dictionary<string, ArchiveExecution.SourceEntry> original, PhysicalIdentity? rootIdentity,
        CancellationToken token, Action<string>? progress = null, Action<string>? recordRetry = null,
        Action<string, string>? move = null, Func<CancellationToken, Task>? wait = null)
    {
        const int maxRetries = 30;
        var retryLimit = TimeSpan.FromSeconds(30);
        System.Diagnostics.Stopwatch? retryClock = null;
        Exception? lastFailure = null;
        IOException Locked() => new("Original folder is still locked or its access is denied after waiting for Windows. Original retained. Close applications using the folder, then Continue. " + lastFailure?.Message, lastFailure);
        if (!Path.IsPathFullyQualified(root) || !Path.IsPathFullyQualified(quarantine) ||
            Paths.Equals(root, quarantine) || !Paths.Equals(Path.GetDirectoryName(root), Path.GetDirectoryName(quarantine)))
            throw new IOException("Invalid source isolation path. Original retained.");
        if (OperatingSystem.IsWindows() && rootIdentity is not { Directory: true })
            throw new IOException("Original folder identity unavailable. Original retained.");
        move ??= Directory.Move;
        wait ??= ct => Task.Delay(TimeSpan.FromSeconds(1), ct);
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            ArchiveFileTransfer.Check(root);
            PhysicalPathSafety.Require(root, rootIdentity);
            RequireState(root, original, token);
            PhysicalPathSafety.Require(root, rootIdentity);
            // File.Exists and Directory.Exists suppress access errors. Require proven absence,
            // not an inaccessible destination or an ambiguous previous rename.
            try
            {
                _ = File.GetAttributes(quarantine);
                throw new IOException("Isolation destination already exists. Original retained.");
            }
            catch (FileNotFoundException) { }
            token.ThrowIfCancellationRequested();
            if (retryClock != null && retryClock.Elapsed >= retryLimit) throw Locked();
            try { move(root, quarantine); }
            catch (Exception ex) when (IsRetryableIsolationFailure(ex))
            {
                lastFailure = ex;
                retryClock ??= System.Diagnostics.Stopwatch.StartNew();
                if (attempt == maxRetries || retryClock.Elapsed >= retryLimit) throw Locked();
                var detail = $"Waiting for Windows to release the original folder ({attempt + 1}/{maxRetries}): {ex.Message}";
                progress?.Invoke(detail);
                recordRetry?.Invoke(detail);
                await wait(token);
                continue;
            }
            // Never retry after a successful rename or a failed post-rename safety check.
            PhysicalPathSafety.Require(quarantine, rootIdentity);
            return;
        }
    }

    private static bool IsRetryableIsolationFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException &&
        (uint)ex.HResult is 0x80070005 or 0x80070020 or 0x80070021;

    internal static Dictionary<string, ArchiveExecution.SourceEntry> PublishedState(string root, Dictionary<string, string> expectedHashes,
        IEnumerable<string> expectedDirectories, CancellationToken token)
    {
        var state = ArchiveExecution.SourceState(root, token);
        var errors = new List<string>();
        if (!state.Remove(ArchiveExecution.IncompleteMarker, out var marker) || marker.Directory)
            errors.Add("Missing or invalid incomplete archive marker.");
        var actualFiles = state.Where(e => !e.Value.Directory).Select(e => Path.Combine(root, e.Key)).ToHashSet(Paths);
        foreach (var missing in expectedHashes.Keys.Except(actualFiles, Paths)) errors.Add("Missing file: " + missing);
        foreach (var extra in actualFiles.Except(expectedHashes.Keys, Paths)) errors.Add("Unexpected file: " + extra);
        var actualDirs = state.Where(e => e.Value.Directory).Select(e => e.Key).ToHashSet(Paths);
        foreach (var missing in expectedDirectories.Except(actualDirs, Paths)) errors.Add("Missing directory: " + missing);
        foreach (var extra in actualDirs.Except(expectedDirectories, Paths)) errors.Add("Unexpected directory: " + extra);
        if (errors.Count != 0)
            throw new IOException("Archive contents do not match the final manifest:\n" + string.Join("\n", errors));
        return state;
    }

    // Both Copy and Move pass through this publication gate. Keep the read lease until the caller finishes.
    internal static MoveReadLease Publish(string root, Dictionary<string, string> hashes,
        Dictionary<string, long> lengths, IEnumerable<string> directories, CancellationToken token,
        out Dictionary<string, ArchiveExecution.SourceEntry> finalState, Action<ArchiveChecksumReceipt>? receipt = null, Action<string>? progress = null)
    {
        var expectedDirectories = directories.ToArray();
        // Compare file sets and hashes even when an inventory mismatch already exists, so one dialog
        // can report missing, unexpected and corrupted files together.
        var errors = new List<string>();
        try { PublishedState(root, hashes, expectedDirectories, token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add(ex.Message); }
        MoveReadLease? lease = null;
        try
        {
            try { lease = MoveReadLease.Acquire(hashes, token, lengths, receipt: receipt, bytesRead: HashProgress(progress, "Checking final archive manifest", lengths.Values.Sum())); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { errors.Add(ex.Message); }
            if (errors.Count != 0) throw new IOException(string.Join("\n\n", errors));
            if (lease == null) throw new IOException("Archive verification lease unavailable.");
            finalState = PublishedState(root, hashes, expectedDirectories, token);
            lease.Recheck(token, receipt);
            token.ThrowIfCancellationRequested();
            var marker = Path.Combine(root, ArchiveExecution.IncompleteMarker);
            ArchiveFileTransfer.Check(marker);
            File.Delete(marker); // Only our incomplete marker; all copied files remain.
            try { VerifyArchiveInventory(root, finalState, token); }
            catch
            {
                // A concurrent directory change during publication must not expose a false complete archive.
                MarkIncomplete(root);
                throw;
            }
            return lease;
        }
        catch { lease?.Dispose(); throw; }
    }

    internal static (string Hash, long Length) WriteManifest(string path, object manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { WriteIndented = true });
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { stream.Write(bytes); stream.Flush(true); }
        return (Convert.ToHexString(SHA256.HashData(bytes)), bytes.LongLength);
    }

    internal static void MarkIncomplete(string root)
    {
        ArchiveFileTransfer.Check(root);
        var marker = Path.Combine(root, ArchiveExecution.IncompleteMarker);
        if (File.Exists(marker))
            ArchiveFileTransfer.Check(marker);
        else
            using (new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
    }

    internal static void VerifyArchiveInventory(string root, Dictionary<string, ArchiveExecution.SourceEntry> expected, CancellationToken token)
    {
        var actual = ArchiveExecution.SourceState(root, token);
        var errors = new List<string>();
        foreach (var missing in expected.Keys.Except(actual.Keys, Paths)) errors.Add("Missing archive entry: " + missing);
        foreach (var extra in actual.Keys.Except(expected.Keys, Paths)) errors.Add("Unexpected archive entry: " + extra);
        foreach (var entry in expected)
            if (actual.TryGetValue(entry.Key, out var value) && value != entry.Value)
                errors.Add($"Archive entry changed: {entry.Key} (expected {entry.Value.Length} bytes, actual {value.Length} bytes)");
        if (errors.Count != 0)
            throw new IOException("The verified archive inventory changed; source cleanup stopped:\n" + string.Join("\n", errors));
    }
    internal static string? SnapshotDatabaseHash(string? path,
        DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter.ResolveSnapshotSourceProof? proof,
        Action<ArchiveChecksumReceipt>? receipt = null)
    {
        if (path == null) return null;
        static bool Valid(string? hash) => hash is { Length: 64 } && hash.All(Uri.IsHexDigit);
        var before = proof?.BeforeExport;
        var exported = proof?.AfterExport;
        var closed = proof?.AfterClose;
        bool exportOk = Valid(before) && Valid(exported) && string.Equals(before, exported, StringComparison.OrdinalIgnoreCase);
        bool closeOk = exportOk && Valid(closed) && string.Equals(before, closed, StringComparison.OrdinalIgnoreCase);
        receipt?.Invoke(new(path, null, null, before, exported, exportOk, "Database before and immediately after DRP export"));
        receipt?.Invoke(new(path, null, null, before, closed, closeOk, "Database after closing exported project"));
        return closeOk ? before!.ToUpperInvariant() : null;
    }

    internal static void RequireDatabase(string? path, string? expectedHash, CancellationToken token, Action<ArchiveChecksumReceipt>? receipt = null)
    {
        if (path == null) return;
        if (expectedHash == null)
        {
            receipt?.Invoke(new(path, null, null, null, null, false, "No stable source database hash across DRP export and close"));
            throw new IOException("The source database state could not be tied to the DRP export. Original retained.");
        }
        var actual = ArchiveFileTransfer.Hash(path, token);
        var ok = expectedHash != null && actual == expectedHash;
        receipt?.Invoke(new(path, null, new FileInfo(path).Length, expectedHash, actual, ok));
        if (!ok) throw new IOException("The Resolve project changed after its export. Original retained.");
    }
    internal static void DeleteQuarantine(string root, string quarantine, Dictionary<string, ArchiveExecution.SourceEntry> initial,
        Dictionary<string, string> sourceHashes, PhysicalIdentity? rootIdentity, Action verifyArchive, CancellationToken token, Action<string>? removed = null, Action<ArchiveChecksumReceipt>? receipt = null, bool verifyAllSourceBeforeCleanup = true)
    {
        PhysicalPathSafety.RequireMoveSupport(true);
        PhysicalPathSafety.Require(quarantine, rootIdentity);
        RequireState(quarantine, initial, token);
        if (verifyAllSourceBeforeCleanup)
        foreach (var entry in initial.Where(e => !e.Value.Directory && e.Value.LinkTarget == null))
        {
            var original = Path.Combine(root, entry.Key);
            var moved = Path.Combine(quarantine, entry.Key);
            sourceHashes.TryGetValue(original, out var hash);
            var actual = ArchiveFileTransfer.Hash(moved, token);
            bool ok = hash != null && actual == hash;
            receipt?.Invoke(new(moved, entry.Value.Length, new FileInfo(moved).Length, hash, actual, ok));
            if (!ok) throw new IOException("Source checksum changed. Data retained at " + quarantine);
        }
        verifyArchive();
        RequireState(quarantine, initial, token);
        // Link handles explicitly use OPEN_REPARSE_POINT: deleting them never follows the target.
        foreach (var entry in initial.Where(e => e.Value.LinkTarget != null))
        {
            token.ThrowIfCancellationRequested();
            PhysicalPathSafety.Require(quarantine, rootIdentity);
            var path = Path.Combine(quarantine, entry.Key);
            PhysicalPathSafety.DeleteLink(path, entry.Value.Identity ?? throw new IOException("Unverified physical link identity"), entry.Value.LinkTarget!);
            removed?.Invoke(path);
        }
        foreach (var entry in initial.Where(e => !e.Value.Directory && e.Value.LinkTarget == null))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(quarantine, entry.Key);
            ArchiveFileTransfer.Check(path);
            var info = new FileInfo(path);
            var expected = sourceHashes[Path.Combine(root, entry.Key)];
            if (info.Length != entry.Value.Length || info.LastWriteTimeUtc != entry.Value.Written)
                throw new IOException("Source metadata changed during cleanup: " + path);
            PhysicalPathSafety.Require(quarantine, rootIdentity);
            // Hash once on the very handle that performs deletion, never on a stale pathname.
            PhysicalPathSafety.DeleteFile(path, entry.Value.Identity ?? throw new IOException("Unverified physical source identity"), expected, token);
            receipt?.Invoke(new(path, entry.Value.Length, entry.Value.Length, expected, expected, true, "Verified handle deletion"));
            removed?.Invoke(path);
        }
        foreach (var entry in initial.Where(e => e.Value.Directory && e.Value.LinkTarget == null).OrderByDescending(e => e.Key.Length))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(quarantine, entry.Key);
            ArchiveFileTransfer.Check(path);
            PhysicalPathSafety.Require(quarantine, rootIdentity);
            PhysicalPathSafety.DeleteDirectory(path, entry.Value.Identity ?? throw new IOException("Unverified physical directory identity"));
            removed?.Invoke(path);
        }
        token.ThrowIfCancellationRequested();
        PhysicalPathSafety.DeleteDirectory(quarantine, rootIdentity ?? throw new IOException("Unverified physical source root"));
        removed?.Invoke(quarantine);
    }
}

// A durable append-only recovery log outside the working and archive trees.
// It is retained on every outcome and never authorizes an automatic retry.
internal sealed class MoveJournal : IDisposable
{
    private readonly FileStream stream;
    internal string Path { get; }
    internal MoveJournal(string source, string destination, string quarantine, IEnumerable<string> ids)
    {
        var parent = System.IO.Path.GetDirectoryName(destination)!;
        ArchiveFileTransfer.Check(parent);
        Path = System.IO.Path.Combine(parent, ".archive-move-" + Guid.NewGuid().ToString("N") + ".jsonl");
        stream = new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        try { Record("prepared", new { Source = source, Destination = destination, Quarantine = quarantine, Projects = ids.ToArray() }); }
        catch { stream.Dispose(); throw; }
    }
    internal void Record(string phase, object? detail = null)
    {
        var data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { Time = DateTimeOffset.UtcNow, Phase = phase, Detail = detail }) + "\n");
        stream.Write(data);
        stream.Flush(true);
    }
    public void Dispose() => stream.Dispose();
}
