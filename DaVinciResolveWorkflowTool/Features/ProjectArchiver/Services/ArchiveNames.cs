using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// A path allocator keeps source spelling distinct and destination names portable.
// Files and directories share the same namespace. Never overwrite an existing entry.
internal sealed class ArchiveNames
{
    private readonly Dictionary<string, string> directories = new(StringComparer.Ordinal) { ["."] = "." };
    private readonly Dictionary<string, HashSet<string>> occupied = new(StringComparer.Ordinal)
    {
        ["."] = new(StringComparer.OrdinalIgnoreCase) { ArchiveExecution.IncompleteMarker, ArchiveExecution.Manifest }
    };
    private static readonly string[] Devices =
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
         "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"];

    internal static string Component(string raw, bool file, bool archiveRoot = false)
    {
        var value = new string(raw.Normalize(NormalizationForm.FormC).Select(c =>
            char.IsControl(c) || "<>:\\/\"|?*".Contains(c) ? '_' : c).ToArray());
        if (value.Length == 0) value = "_";
        int end = value.TrimEnd(' ', '.').Length;
        if (end < value.Length) value = value[..end] + new string('_', value.Length - end);
        if (Devices.Contains(value.Split('.')[0].TrimEnd(' '), StringComparer.OrdinalIgnoreCase) ||
            archiveRoot && value.StartsWith(".archive-", StringComparison.OrdinalIgnoreCase)) value = "_" + value;
        // Reserve room for collision suffixes; retain the filename extension.
        return Limit(value, "", file);
    }

    private static string Limit(string name, string suffix, bool file)
    {
        var ext = file ? Path.GetExtension(name) : "";
        if (Encoding.UTF8.GetByteCount(ext) > 40 || ext.Length == name.Length) ext = "";
        var stem = ext.Length > 0 ? name[..^ext.Length] : name;
        var b = new StringBuilder();
        var remaining = 240 - Encoding.UTF8.GetByteCount(suffix + ext);
        foreach (var rune in stem.EnumerateRunes())
        {
            if (rune.Utf8SequenceLength > remaining) break;
            b.Append(rune.ToString());
            remaining -= rune.Utf8SequenceLength;
        }
        if (b.Length == 0) b.Append('_');
        // Truncation must not introduce a trailing dot or space.
        var result = b.ToString() + suffix + ext;
        return result.TrimEnd('.', ' ');
    }

    private static string Key(string value) => value.TrimEnd(' ', '.').Normalize(NormalizationForm.FormC);
    internal static bool ExistsPortable(string folder, string name) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Any(e => StringComparer.OrdinalIgnoreCase.Equals(Key(e.Name.TrimEnd(' ', '.')), Key(name)));

    internal static string Available(string folder, string raw, bool file)
    {
        var used = new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Select(e => Key(e.Name.TrimEnd(' ', '.'))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Unique(used, raw, file);
    }

    private static string Unique(HashSet<string> used, string raw, bool file)
    {
        var name = Component(raw, file);
        var candidate = name;
        for (int i = 1; !used.Add(Key(candidate)); i = checked(i + 1))
            candidate = Limit(name, "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), file);
        return candidate;
    }

    private static string[] Parts(string path)
    {
        if (Path.IsPathRooted(path)) throw new IOException("Unsafe archive path.");
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Any(p => p.Length == 0 || p is "." or "..")) throw new IOException("Unsafe archive path.");
        return parts;
    }

    private const string CollisionFolder = "files_with_same_name";
    private readonly Dictionary<string, List<string>> collisionFolders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> originalNames = new(StringComparer.Ordinal);

    private HashSet<string> Used(string parent)
    {
        if (!occupied.TryGetValue(parent, out var used))
            occupied[parent] = used = new(StringComparer.OrdinalIgnoreCase);
        return used;
    }

    private static string Combine(string parent, string leaf) => parent == "." ? leaf : Path.Combine(parent, leaf);

    // Keep every original basename (even the spelling and Unicode representation).
    // If the host cannot represent the name safely, fail before any deletion.
    private static void VerifyOriginal(string name)
    {
        if (OperatingSystem.IsWindows() &&
            (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.EndsWith(' ') || name.EndsWith('.') ||
             Devices.Contains(name.Split('.')[0].TrimEnd(' '), StringComparer.OrdinalIgnoreCase)))
            throw new IOException("Windows cannot retain this original name safely: " + name);
    }

    internal void ReserveOriginalNames(string rawParent, IEnumerable<string> names, bool strict = false)
    {
        var parent = Directory(rawParent, strict);
        if (!originalNames.TryGetValue(parent, out var reserved))
            originalNames[parent] = reserved = new(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names) reserved.Add(Key(name));
    }

    private string Allocate(string parent, string raw, bool strict)
    {
        VerifyOriginal(raw);
        if (Used(parent).Add(Key(raw))) return Combine(parent, raw);
        if (strict) throw new IOException("Resolve-managed path collision; original structure retained: " + Combine(parent, raw));
        if (!collisionFolders.TryGetValue(parent, out var folders))
            collisionFolders[parent] = folders = [];
        foreach (var folder in folders)
            if (Used(folder).Add(Key(raw))) return Combine(folder, raw);
        var label = CollisionFolder;
        var reserved = originalNames.GetValueOrDefault(parent);
        for (int i = 1; Used(parent).Contains(Key(label)) || reserved?.Contains(Key(label)) == true; i = checked(i + 1))
            label = CollisionFolder + "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Used(parent).Add(Key(label));
        var target = Combine(parent, label);
        folders.Add(target);
        Used(target).Add(Key(raw));
        return Combine(target, raw);
    }

    internal string Directory(string relative, bool strict = false)
    {
        if (relative == ".") return ".";
        var parts = Parts(relative);
        var source = ".";
        var target = ".";
        foreach (var part in parts)
        {
            source = Combine(source, part);
            if (!directories.TryGetValue(source, out var assigned))
                directories[source] = assigned = Allocate(target, part, strict);
            if (strict && !string.Equals(source, assigned, StringComparison.Ordinal))
                throw new IOException("Resolve-managed folder cannot be relocated: " + source);
            target = assigned;
        }
        return target;
    }

    internal string File(string relative, bool strict = false)
    {
        var parts = Parts(relative);
        var parent = parts.Length == 1 ? "." : Directory(Path.Combine(parts[..^1]), strict);
        return Allocate(parent, parts[^1], strict);
    }
}
