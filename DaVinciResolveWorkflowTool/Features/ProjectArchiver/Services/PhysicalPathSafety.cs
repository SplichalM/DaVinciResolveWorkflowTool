using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// Handle-derived identity; a path string, timestamp or hash alone does not establish ownership.
internal sealed record PhysicalIdentity(ulong Volume, ulong Low, ulong High, uint Links, bool Directory);
internal sealed record PhysicalPath(PhysicalIdentity Identity, string Canonical);

internal static class PhysicalPathSafety
{
    private const uint ReadAttributes = 0x80, DeleteAccess = 0x10000, GenericRead = 0x80000000;
    private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
    private const uint OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
    private const uint ReparsePoint = 0x400, DirectoryAttribute = 0x10;
    private const int FileIdInfo = 18, FileDispositionInfo = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInformation
    {
        public uint Attributes;
        public FileTime Creation, Access, Write;
        public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInformation { public ulong Volume, Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispositionInformation { public byte DeleteFile; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out FileIdInformation information, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder name, uint size, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int kind, ref DispositionInformation information, uint size);

    private static IOException NativeError(string path, string action) =>
        new($"Cannot {action}: {path}. {new Win32Exception(Marshal.GetLastWin32Error()).Message}");

    // .NET System.IO handles extended paths itself. Native Win32 calls do not necessarily
    // inherit that support from the process manifest, so normalize once at the native boundary.
    // Keep ordinary paths in plans, reports and the Resolve API; never alter their filenames.
    internal static string NativePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return full;
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + full[2..];
        return @"\\?\" + full;
    }

    private static SafeFileHandle Open(string path, uint access, uint share, bool link = false)
    {
        if (!OperatingSystem.IsWindows()) throw new IOException("Verified physical Move is not supported on this operating system.");
        if (link)
        {
            ArchiveFileTransfer.Check(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path)) ?? throw new IOException("Link has no parent"));
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) throw new IOException("Expected a filesystem link: " + path);
        }
        else ArchiveFileTransfer.Check(path);
        var handle = CreateFileW(NativePath(path), access, share, IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) { var error = NativeError(path, "open a verified filesystem handle"); handle.Dispose(); throw error; }
        return handle;
    }

    internal static PhysicalIdentity FromHandle(SafeFileHandle handle, string path, bool link = false)
    {
        if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out var info) ||
            !GetFileInformationByHandleEx(handle, FileIdInfo, out var id, (uint)Marshal.SizeOf<FileIdInformation>()))
            throw NativeError(path, "verify physical file identity");
        bool directory = (info.Attributes & DirectoryAttribute) != 0;
        if (((info.Attributes & ReparsePoint) != 0) != link || (id.Low == 0 && id.High == 0) || id.Volume == 0)
            throw new IOException("Linked or unidentified filesystem object: " + path);
        return new(id.Volume, id.Low, id.High, directory ? 0u : info.NumberOfLinks, directory);
    }

    internal static PhysicalPath Read(string path)
    {
        using var handle = Open(path, ReadAttributes, ShareRead | ShareWrite | ShareDelete);
        var identity = FromHandle(handle, path);
        // Volume GUID canonicalizes drive-letter aliases, SUBST and short paths on local volumes.
        var buffer = new StringBuilder(32768);
        uint size = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 1);
        if (size == 0 || size >= buffer.Capacity || !buffer.ToString().StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
            throw NativeError(path, "identify the physical local volume/path");
        return new(identity, buffer.ToString().TrimEnd('\\'));
    }

    internal static PhysicalIdentity? Identity(string path) => OperatingSystem.IsWindows() ? Read(path).Identity : null;

    internal static void Require(string path, PhysicalIdentity? expected)
    {
        if (expected != null && Identity(path) != expected)
            throw new IOException("Physical filesystem identity changed: " + path);
    }

    internal static void RequireSingleLink(string path, PhysicalIdentity? identity)
    {
        if (identity is { Directory: false } && identity.Links != 1)
            throw new IOException($"Hard-linked file ({identity.Links} links): {path}. Move or archive publication stopped for safety.");
    }

    internal static void RequireMoveSupport(bool move)
    {
        if (move && !OperatingSystem.IsWindows())
            throw new IOException("Move requires verified handle-based deletion; only Windows is currently validated. Use Copy.");
    }

    internal static bool CanonicallyInside(string root, string path) =>
        path.Equals(root, StringComparison.OrdinalIgnoreCase) || path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);

    internal static bool PhysicalInside(string root, string path)
    {
        if (!OperatingSystem.IsWindows()) return ArchiveFileTransfer.Inside(root, path);
        var a = Read(root);
        var b = Read(path);
        return a.Identity == b.Identity || (a.Identity.Volume == b.Identity.Volume && CanonicallyInside(a.Canonical, b.Canonical));
    }

    internal static void Separate(string first, string second)
    {
        if (PhysicalInside(first, second) || PhysicalInside(second, first))
            throw new IOException($"Source/destination physically overlap: {first} / {second}");
    }

    internal static void RequireClassification(string root, string path)
    {
        if (OperatingSystem.IsWindows() && PhysicalInside(root, path) != ArchiveFileTransfer.Inside(root, path))
            throw new IOException("A filesystem alias changes the apparent project ownership: " + path);
    }

    internal static void RequireSameVolume(PhysicalIdentity? root, PhysicalIdentity? entry, string path)
    {
        if (root != null && entry != null && root.Volume != entry.Volume)
            throw new IOException("Nested physical volume: " + path);
    }

    internal static string ResolveReference(string path, out bool linked) =>
        ResolveReference(path, out linked, allowMissing: false, out _);

    private static string ResolveReference(string path, out bool linked, bool allowMissing, out string? missingParent)
    {
        path = Path.GetFullPath(path);
        linked = false;
        missingParent = null;
        for (int attempt = 0; attempt < 16; attempt++)
        {
            string root = Path.GetPathRoot(path) ?? throw new IOException("Missing path root: " + path);
            var cursor = root;
            var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            bool replaced = false;
            for (int i = 0; i < parts.Length; i++)
            {
                var parent = cursor;
                cursor = Path.Combine(cursor, parts[i]);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(cursor); }
                catch (Exception ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // The first missing component establishes that this particular reference
                    // has no existing file to delete. Previously traversed links were resolved.
                    missingParent = parent;
                    return path;
                }
                if ((attributes & FileAttributes.ReparsePoint) == 0) continue;
                FileSystemInfo entry = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(cursor) : new FileInfo(cursor);
                if (entry.LinkTarget == null) throw new IOException("Unsupported reparse point: " + cursor);
                var target = entry.ResolveLinkTarget(true) ?? throw new IOException("Unresolvable link: " + cursor);
                var actual = Path.GetFullPath(target.FullName);
                if (OperatingSystem.IsWindows() && actual.StartsWith(@"\\?\", StringComparison.Ordinal) && actual.Length > 6 && actual[5] == ':')
                    actual = actual[4..];
                if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(actual)) == null)
                    throw new IOException("Link to entire drive or volume is not supported: " + cursor);
                for (int j = i + 1; j < parts.Length; j++) actual = Path.Combine(actual, parts[j]);
                path = Path.GetFullPath(actual);
                linked = replaced = true;
                break;
            }
            if (!replaced)
            {
                ArchiveFileTransfer.Check(path);
                return path;
            }
        }
        throw new IOException("Cyclic or excessive link chain: " + path);
    }

    // A shell shortcut is a normal file, not a filesystem alias. Read only a local folder
    // target from its metadata; never execute the shortcut, arguments, or follow a network URL.
    internal static string? ReadFolderShortcut(string path)
    {
        if (!OperatingSystem.IsWindows() || !Path.GetExtension(path).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
            return null;
        ArchiveFileTransfer.Check(path);
        object? shell = null, shortcut = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) throw new IOException("Windows shortcut reader unavailable: " + path);
            shell = Activator.CreateInstance(type) ?? throw new IOException("Windows shortcut reader unavailable: " + path);
            shortcut = ((dynamic)shell).CreateShortcut(path);
            string arguments = ((dynamic)shortcut).Arguments ?? "";
            string raw = ((dynamic)shortcut).TargetPath ?? "";
            if (!string.IsNullOrWhiteSpace(arguments)) return null; // application/command shortcut, not a folder alias
            var target = Environment.ExpandEnvironmentVariables(raw);
            if (!Path.IsPathFullyQualified(target) || Path.GetPathRoot(target) is not { Length: 3 } volume || volume[1] != ':')
                throw new IOException("Shortcut target is not a verified local path: " + path);
            if (File.Exists(target) && !Directory.Exists(target)) return null; // keep the shortcut itself; not a folder
            var actual = ResolveReference(target, out _);
            if (!Directory.Exists(actual)) throw new IOException("Folder shortcut target unavailable: " + path);
            if (Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(actual)) == null)
                throw new IOException("Shortcut to an entire drive is not supported: " + path);
            _ = Read(actual);
            return actual;
        }
        catch (COMException ex) { throw new IOException("Cannot read Windows shortcut: " + path, ex); }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    internal static bool ReferenceMayUseRoot(string root, string path)
    {
        if (ArchiveFileTransfer.Inside(root, path)) return true;
        try
        {
            var actual = ResolveReference(path, out var linked, allowMissing: true, out var missingParent);
            if (ArchiveFileTransfer.Inside(root, actual)) return true;
            if (missingParent != null)
            {
                // Protect an existing alias/ancestor inside the project even if its leaf is
                // missing. A genuinely absent external reference cannot lose a file in Move.
                if (!Directory.Exists(missingParent) || !Directory.Exists(root)) return false;
                try { return PhysicalInside(root, missingParent); }
                catch (IOException) when (!linked &&
                    ArchiveFileTransfer.Paths.Equals(missingParent, Path.GetPathRoot(actual)) &&
                    !ArchiveFileTransfer.Paths.Equals(Path.GetPathRoot(root), Path.GetPathRoot(actual)))
                {
                    // A distinct drive root may not support physical file IDs (e.g. an
                    // offline or removable volume). Only the explicitly absent first path
                    // component qualifies; accessible files and unresolved links still block.
                    return false;
                }
            }
            return Directory.Exists(root) && PhysicalInside(root, actual);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return true; } // an unreadable alias cannot prove independence
    }

    // Actual files reached by an explicitly verified project-tree link. Logical paths
    // are retained for classification; repeated real targets are returned only once.
    internal static System.Collections.Generic.IEnumerable<(string Actual, string Logical, long Length)> EnumerateTree(
        string root, System.Threading.CancellationToken token, Action<PhysicalPath>? recordScope = null, bool includeLinks = true)
    {
        var path = ResolveReference(root, out var initialLink);
        if (OperatingSystem.IsWindows() && recordScope != null) recordScope(Read(path));
        var pending = new System.Collections.Generic.Stack<(string Actual, string Logical, bool ExternalLink, PhysicalIdentity? Volume)>();
        pending.Push((path, Path.GetFullPath(root), initialLink, Identity(path)));
        var seenDirs = new System.Collections.Generic.HashSet<string>(ArchiveFileTransfer.Paths);
        var seenDirectoryIds = new System.Collections.Generic.HashSet<PhysicalIdentity>();
        var seenFiles = new System.Collections.Generic.HashSet<string>(ArchiveFileTransfer.Paths);
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            ArchiveFileTransfer.Check(folder.Actual);
            if (!seenDirs.Add(folder.Actual)) continue;
            var folderId = Identity(folder.Actual);
            if (folderId != null && !seenDirectoryIds.Add(folderId)) continue;
            if (ArchiveFileTransfer.Paths.Equals(folder.Actual, path) && ProjectVolume.Read(folder.Actual).HasNestedMount(folder.Actual))
                throw new IOException("Nested mounted volume: " + folder.Actual);
            foreach (var child in new DirectoryInfo(folder.Actual).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var logical = Path.Combine(folder.Logical, child.Name);
                var actual = child.FullName;
                bool isLink = (child.Attributes & FileAttributes.ReparsePoint) != 0;
                if (isLink)
                {
                    if (!includeLinks) throw new IOException("Unexpected link in archive folder: " + logical);
                    if (folder.ExternalLink) throw new IOException("Nested external link requires review: " + logical);
                    actual = ResolveReference(actual, out var followed);
                    if (!followed) throw new IOException("Cannot resolve linked target: " + logical);
                    if (OperatingSystem.IsWindows() && recordScope != null) recordScope(Read(actual));
                    if (Directory.Exists(actual) && PhysicalInside(actual, path))
                        throw new IOException("Cyclic/ancestor linked folder: " + logical);
                }
                bool directory = isLink ? Directory.Exists(actual) : child is DirectoryInfo;
                if (directory)
                {
                    var identity = Identity(actual);
                    if (!isLink) RequireSameVolume(folder.Volume, identity, actual);
                    pending.Push((actual, logical, folder.ExternalLink || isLink, isLink ? identity : folder.Volume));
                }
                else if (seenFiles.Add(actual))
                {
                    // Enumeration supplies the ordinary file length as metadata; no file content or handle
                    // is needed for routine size estimates. An explicit link target is verified separately.
                    if (isLink) _ = Identity(actual);
                    yield return (actual, logical, isLink ? new FileInfo(actual).Length : ((FileInfo)child).Length);
                    var shortcutTarget = includeLinks ? ReadFolderShortcut(actual) : null;
                    if (shortcutTarget != null)
                    {
                        if (folder.ExternalLink || PhysicalInside(shortcutTarget, path))
                            throw new IOException("Nested or cyclic folder shortcut: " + logical);
                        if (OperatingSystem.IsWindows() && recordScope != null) recordScope(Read(shortcutTarget));
                        pending.Push((shortcutTarget, logical, true, Identity(shortcutTarget)));
                    }
                }
            }
        }
    }

    // The verified DELETE handle denies writes and competing deletes, and is the deletion target.
    // No path-based File.Delete fallback is allowed if the handle cannot be acquired.
    internal static void DeleteFile(string path, PhysicalIdentity expected, string hash, System.Threading.CancellationToken token)
    {
        using var handle = Open(path, GenericRead | DeleteAccess | ReadAttributes, ShareRead);
        RequireSingleLink(path, expected);
        if (FromHandle(handle, path) != expected || expected.Directory) throw new IOException("Physical file changed: " + path);
        using var stream = new FileStream(handle, FileAccess.Read);
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int count;
        while ((count = stream.Read(buffer)) != 0) { token.ThrowIfCancellationRequested(); sha.AppendData(buffer, 0, count); }
        if (Convert.ToHexString(sha.GetHashAndReset()) != hash || FromHandle(handle, path) != expected)
            throw new IOException("Physical file or checksum changed: " + path);
        token.ThrowIfCancellationRequested();
        DeleteHandle(handle, path);
    }

    internal static void DeleteDirectory(string path, PhysicalIdentity expected)
    {
        using var handle = Open(path, DeleteAccess | ReadAttributes, ShareRead);
        if (FromHandle(handle, path) != expected || !expected.Directory)
            throw new IOException("Physical directory changed: " + path);
        // FileDispositionInfo refuses nonempty directories. No recursive deletion.
        DeleteHandle(handle, path);
    }

    internal static string RawLinkTarget(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) == 0) throw new IOException("Expected a filesystem link: " + path);
        FileSystemInfo entry = (attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path) : new FileInfo(path);
        return entry.LinkTarget ?? throw new IOException("Unknown reparse point: " + path);
    }

    internal static PhysicalIdentity LinkIdentity(string path)
    {
        using var handle = Open(path, ReadAttributes, ShareRead | ShareWrite | ShareDelete, true);
        return FromHandle(handle, path, true);
    }

    internal static void DeleteLink(string path, PhysicalIdentity expected, string rawTarget)
    {
        using var handle = Open(path, DeleteAccess | ReadAttributes, ShareRead, true);
        if (FromHandle(handle, path, true) != expected || RawLinkTarget(path) != rawTarget)
            throw new IOException("Filesystem link identity or target changed: " + path);
        // OPEN_REPARSE_POINT is essential: this handle denotes the link itself, never its target.
        DeleteHandle(handle, path);
    }

    private static void DeleteHandle(SafeFileHandle handle, string path)
    {
        var info = new DispositionInformation { DeleteFile = 1 };
        if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref info, (uint)Marshal.SizeOf<DispositionInformation>()))
            throw NativeError(path, "remove the verified filesystem object by handle");
    }
}
