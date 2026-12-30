using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// Hold read-sharing-only handles throughout the irreversible part of Move. Windows
// rejects ordinary writes, replacement and deletion while these handles are open.
// Other platforms may not enforce sharing against unrelated native processes.
internal sealed class MoveReadLease : IDisposable
{
    private readonly Dictionary<string, (FileStream Stream, string Hash, long Length, DateTime Write)> files = new(ArchiveFileTransfer.Paths);
    private MoveReadLease() { }
    private static string Digest(Stream stream, CancellationToken token)
    {
        stream.Position = 0;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int count;
        while ((count = stream.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); sha.AppendData(buffer, 0, count); }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
    internal static MoveReadLease Acquire(IEnumerable<KeyValuePair<string, string>> expected, CancellationToken token)
    {
        var result = new MoveReadLease();
        try
        {
            foreach (var file in expected)
            {
                token.ThrowIfCancellationRequested();
                ArchiveFileTransfer.Check(file.Key);
                var stream = File.Open(file.Key, FileMode.Open, FileAccess.Read, FileShare.Read);
                try
                {
                    var before = File.GetLastWriteTimeUtc(file.Key);
                    var length = stream.Length;
                    if (Digest(stream, token) != file.Value || stream.Length != length ||
                        File.GetLastWriteTimeUtc(file.Key) != before)
                        throw new IOException("File changed before Move: " + file.Key);
                    result.files.Add(file.Key, (stream, file.Value, length, before));
                }
                catch { stream.Dispose(); throw; }
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }
    internal void Recheck(CancellationToken token)
    {
        foreach (var (path, file) in files)
        {
            token.ThrowIfCancellationRequested();
            ArchiveFileTransfer.Check(path);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != file.Length || info.LastWriteTimeUtc != file.Write ||
                (!OperatingSystem.IsWindows() && Digest(file.Stream, token) != file.Hash))
                throw new IOException("Verified file changed during Move: " + path);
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
    internal static Dictionary<string, string> HashExcluded(ArchivePlan plan, Dictionary<string, ArchiveExecution.SourceEntry> initial, CancellationToken token)
    {
        var copied = plan.Files.Select(f => f.Source).ToHashSet(Paths);
        var excluded = new Dictionary<string, string>(Paths);
        foreach (var entry in initial.Where(e => !e.Value.Directory))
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
        if (!ArchiveExecution.SameState(original, ArchiveExecution.SourceState(root, token)))
            throw new IOException("Original working folder changed; source retained.");
    }
    internal static Dictionary<string, ArchiveExecution.SourceEntry> PublishedState(string root, Dictionary<string, string> expectedHashes, CancellationToken token)
    {
        var state = ArchiveExecution.SourceState(root, token);
        if (!state.Remove(ArchiveExecution.IncompleteMarker) ||
            !state.Where(e => !e.Value.Directory).Select(e => Path.Combine(root, e.Key)).ToHashSet(Paths).SetEquals(expectedHashes.Keys))
            throw new IOException("Archive contents do not match the final manifest.");
        return state;
    }
    internal static void VerifyArchiveInventory(string root, Dictionary<string, ArchiveExecution.SourceEntry> expected, CancellationToken token)
    {
        if (!ArchiveExecution.SameState(expected, ArchiveExecution.SourceState(root, token)))
            throw new IOException("The verified archive inventory changed; source retained.");
    }
    internal static void RequireDatabase(string? path, string? expectedHash, CancellationToken token)
    {
        if (path != null && (expectedHash == null || ArchiveFileTransfer.Hash(path, token) != expectedHash))
            throw new IOException("The Resolve project changed after its export. Original retained.");
    }
    internal static void DeleteQuarantine(string root, string quarantine, Dictionary<string, ArchiveExecution.SourceEntry> initial,
        Dictionary<string, string> sourceHashes, Action verifyArchive, CancellationToken token)
    {
        RequireState(quarantine, initial, token);
        foreach (var entry in initial.Where(e => !e.Value.Directory))
        {
            var original = Path.Combine(root, entry.Key);
            var moved = Path.Combine(quarantine, entry.Key);
            if (!sourceHashes.TryGetValue(original, out var hash) || ArchiveFileTransfer.Hash(moved, token) != hash)
                throw new IOException("Source checksum changed. Data retained at " + quarantine);
        }
        verifyArchive();
        RequireState(quarantine, initial, token);
        foreach (var entry in initial.Where(e => !e.Value.Directory))
        {
            token.ThrowIfCancellationRequested();
            var path = Path.Combine(quarantine, entry.Key);
            ArchiveFileTransfer.Check(path);
            var info = new FileInfo(path);
            if (info.Length != entry.Value.Length || info.LastWriteTimeUtc != entry.Value.Written ||
                ArchiveFileTransfer.Hash(path, token) != sourceHashes[Path.Combine(root, entry.Key)])
                throw new IOException("Source changed during cleanup: " + quarantine);
            File.Delete(path);
        }
        foreach (var entry in initial.Where(e => e.Value.Directory).OrderByDescending(e => e.Key.Length))
        {
            var path = Path.Combine(quarantine, entry.Key);
            ArchiveFileTransfer.Check(path);
            Directory.Delete(path, false);
        }
        Directory.Delete(quarantine, false);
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
