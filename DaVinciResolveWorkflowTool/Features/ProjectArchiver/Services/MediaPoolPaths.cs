using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class MediaPoolPaths
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Regex Range = new(@"^(.*)\[(\d{1,8})-(\d{1,8})\](\.[^\\/]+)$", RegexOptions.CultureInvariant);

    internal static (string[] Paths, bool Complete) Read(SqliteConnection db, CancellationToken token)
    {
        var paths = new HashSet<string>(PathComparer);
        bool complete = true;
        var queries = new List<string>();
        var pool = Columns(db, "Sm2MpMedia");
        var video = Columns(db, "BtVideoInfo");
        var audio = Columns(db, "BtAudioInfo");
        if (pool.Contains("Video") && video.IsSupersetOf(new[] { "BtVideoInfo_id", "Clip" }))
            queries.Add("SELECT CASE WHEN typeof(v.Clip)='blob' AND length(v.Clip)<=1048576 THEN v.Clip END FROM Sm2MpMedia m LEFT JOIN BtVideoInfo v ON v.BtVideoInfo_id=m.Video WHERE m.Video IS NOT NULL");
        else complete = false;
        if (pool.Contains("Sm2MpMedia_id") && audio.IsSupersetOf(new[] { "Sm2MpMedia_id", "Clip" }))
            queries.Add("SELECT CASE WHEN typeof(a.Clip)='blob' AND length(a.Clip)<=1048576 THEN a.Clip END FROM BtAudioInfo a WHERE EXISTS (SELECT 1 FROM Sm2MpMedia m WHERE m.Sm2MpMedia_id=a.Sm2MpMedia_id)");
        else complete = false;
        // Resolve databases expose EmbeddedAudio on either the media row or the
        // linked video row. Follow every present reference, including dangling
        // foreign keys, rather than declaring a recognized alternate schema incomplete.
        bool audioIdentity = audio.IsSupersetOf(new[] { "BtAudioInfo_id", "Clip" });
        bool embeddedOnMedia = pool.Contains("EmbeddedAudio") && audioIdentity;
        bool embeddedOnVideo = pool.Contains("Video") && video.IsSupersetOf(new[] { "BtVideoInfo_id", "EmbeddedAudio" }) && audioIdentity;
        if (embeddedOnMedia)
            queries.Add("SELECT CASE WHEN typeof(a.Clip)='blob' AND length(a.Clip)<=1048576 THEN a.Clip END FROM Sm2MpMedia m LEFT JOIN BtAudioInfo a ON a.BtAudioInfo_id=m.EmbeddedAudio WHERE m.EmbeddedAudio IS NOT NULL");
        if (embeddedOnVideo)
            queries.Add("SELECT CASE WHEN typeof(a.Clip)='blob' AND length(a.Clip)<=1048576 THEN a.Clip END FROM Sm2MpMedia m JOIN BtVideoInfo v ON v.BtVideoInfo_id=m.Video LEFT JOIN BtAudioInfo a ON a.BtAudioInfo_id=v.EmbeddedAudio WHERE v.EmbeddedAudio IS NOT NULL");
        if (!embeddedOnMedia && !embeddedOnVideo) complete = false;
        foreach (var query in queries)
        {
            try
            {
                using var command = db.CreateCommand();
                command.CommandText = query;
                using var rows = command.ExecuteReader();
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    if (rows[0] is not byte[] blob || !MediaClipEnvelope.TryReadPathParts(blob, out var directory, out var name) ||
                        !Path.IsPathFullyQualified(directory) || Path.GetFileName(name) != name || name is "." or "..")
                    { complete = false; continue; }
                    var range = Range.Match(name);
                    if (!range.Success)
                    {
                        var literal = Path.GetFullPath(Path.Combine(directory, name));
                        // Brackets and percent signs also occur in ordinary filenames.
                        // An existing exact file is evidence of a literal name; otherwise
                        // unsupported sequence notation remains an incomplete inventory.
                        if ((name.Contains('[') || name.Contains(']') || name.Contains('%')) && !File.Exists(literal))
                        { complete = false; continue; }
                        paths.Add(literal);
                        continue;
                    }
                    var startText = range.Groups[2].Value;
                    var endText = range.Groups[3].Value;
                    if (startText.Length != endText.Length || !int.TryParse(startText, out var start) ||
                        !int.TryParse(endText, out var end) || end < start || end - start > 100000)
                    { complete = false; continue; }
                    for (int i = start; i <= end; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var frame = range.Groups[1].Value + i.ToString("D" + startText.Length, System.Globalization.CultureInfo.InvariantCulture) + range.Groups[4].Value;
                        paths.Add(Path.GetFullPath(Path.Combine(directory, frame)));
                    }
                }
            }
            catch (SqliteException) { complete = false; }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { complete = false; }
        }
        return (new List<string>(paths).ToArray(), complete);
    }

    private static HashSet<string> Columns(SqliteConnection db, string table)
    {
        using var command = db.CreateCommand();
        // All table names are internal constants.
        command.CommandText = $"PRAGMA table_info({table})";
        using var rows = command.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) columns.Add(rows.GetString(1));
        return columns;
    }

    internal static (long Bytes, bool Complete) MeasureExternal(string root, string[] paths, bool complete, CancellationToken token, IReadOnlySet<string>? rootFiles = null, PhysicalPath[]? scopes = null)
    {
        long bytes = 0;
        try
        {
            root = Path.GetFullPath(root);
            // The base folder measurement already includes explicitly linked folder contents.
            // Compare actual resolved paths so an external target referenced directly and via a link is counted once.
            var measurement = rootFiles == null ? ProjectArchiverService.MeasureFolder(root, token) : null;
            var included = rootFiles ?? measurement?.ActualFiles ?? new HashSet<string>(ArchiveFileTransfer.Paths);
            scopes ??= measurement?.Scopes;
            if (rootFiles == null && measurement?.Bytes == null) complete = false;
            var counted = new HashSet<string>(ArchiveFileTransfer.Paths);
            var countedIds = new HashSet<PhysicalIdentity>();
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var actual = PhysicalPathSafety.ResolveReference(path, out _);
                    var length = new FileInfo(actual).Length;
                    if (included.Contains(actual) || !counted.Add(actual)) continue;
                    if (OperatingSystem.IsWindows())
                    {
                        var physical = PhysicalPathSafety.Read(actual);
                        if (scopes != null && scopes.Any(scope => scope.Identity.Directory
                            ? PhysicalPathSafety.CanonicallyInside(scope.Canonical, physical.Canonical)
                            : scope.Identity == physical.Identity)) continue;
                        if (physical.Identity.Links == 1 && !countedIds.Add(physical.Identity)) continue;
                    }
                    bytes = checked(bytes + length);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
                { complete = false; }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or OverflowException)
        { complete = false; }
        return (bytes, complete);
    }
}
