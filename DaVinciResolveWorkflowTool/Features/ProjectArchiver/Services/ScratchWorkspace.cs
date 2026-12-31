using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// A fresh workspace is not permission to recursively delete everything subsequently found in it.
internal sealed class ScratchWorkspace
{
    private readonly PhysicalIdentity? rootIdentity;
    private readonly Dictionary<string, (PhysicalIdentity Identity, string Hash)> owned = new(ArchiveFileTransfer.Paths);
    internal string FullName { get; }

    internal ScratchWorkspace(string prefix)
    {
        FullName = Directory.CreateTempSubdirectory(prefix).FullName;
        rootIdentity = PhysicalPathSafety.Identity(FullName);
    }

    internal void RequireRoot()
    {
        ArchiveFileTransfer.Check(FullName);
        PhysicalPathSafety.Require(FullName, rootIdentity);
    }

    internal string NewPath(string name)
    {
        RequireRoot();
        if (Path.GetFileName(name) != name) throw new IOException("Invalid scratch filename.");
        var path = Path.Combine(FullName, name);
        try { File.GetAttributes(path); }
        catch (FileNotFoundException) { return path; }
        throw new IOException("Scratch output already exists: " + path);
    }

    // Only the exact output of a successful native export, never a directory listing.
    internal void RecordExport(string path, CancellationToken token)
    {
        RequireChild(path);
        if (!OperatingSystem.IsWindows()) return;
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var identity = PhysicalPathSafety.FromHandle(stream.SafeFileHandle, path);
        PhysicalPathSafety.RequireSingleLink(path, identity);
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream));
        token.ThrowIfCancellationRequested();
        Record(path, identity, hash);
    }

    internal void Record(string path, PhysicalIdentity? identity, string hash)
    {
        RequireChild(path);
        if (identity == null) return; // No unverified path-based removal on unsupported platforms.
        PhysicalPathSafety.RequireSingleLink(path, identity);
        PhysicalPathSafety.Require(path, identity);
        if (identity.Directory) throw new IOException("Scratch file expected: " + path);
        owned.Add(path, (identity, hash));
    }

    private void RequireChild(string path)
    {
        RequireRoot();
        if (!ArchiveFileTransfer.Paths.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), FullName))
            throw new IOException("Scratch file must be a direct child: " + path);
    }

    internal bool TryCleanup()
    {
        if (rootIdentity == null) return false;
        try
        {
            RequireRoot();
            foreach (var entry in owned)
            {
                RequireRoot();
                // Unknown, replaced, changed, linked or inaccessible files are left untouched.
                try { PhysicalPathSafety.DeleteFile(entry.Key, entry.Value.Identity, entry.Value.Hash, CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Debug.WriteLine("Scratch file retained: " + entry.Key + ": " + ex.Message); }
            }
            RequireRoot();
            // The handle-based operation refuses a nonempty directory. No recursive fallback.
            PhysicalPathSafety.DeleteDirectory(FullName, rootIdentity);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("Scratch workspace retained: " + FullName + ": " + ex.Message);
            return false;
        }
    }
}
