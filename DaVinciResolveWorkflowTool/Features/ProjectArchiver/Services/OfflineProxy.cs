using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class OfflineProxy
{
    private const int Limit = 1048576;
    internal static (string[] Paths, bool Complete) Read(SqliteConnection db, CancellationToken token)
    {
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        bool complete = true;
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT CASE WHEN typeof(FieldsBlob)='blob' AND length(FieldsBlob)<=1048576 THEN FieldsBlob END FROM Sm2MpMedia WHERE Video IS NOT NULL";
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                if (rows[0] is not byte[] blob || !TryRead(blob, out var path)) { complete = false; continue; }
                if (path != null) paths.Add(path);
            }
        }
        catch (SqliteException) { complete = false; }
        return (new List<string>(paths).ToArray(), complete);
    }
    internal static bool TryRead(ReadOnlySpan<byte> blob, out string? path)
    {
        path = null;
        if (!Decode(blob, out var payload)) return false;
        if (!Field2(payload, out var field)) return false;
        if (field == null) return true;
        if (!FindQt(field, "VIDEO_INFO", 1, out var video) || !FindQt(video, "Clip", 2, out var clip) ||
            !MediaClipEnvelope.TryReadPathParts(clip, out var directory, out var name) ||
            !Path.IsPathFullyQualified(directory) || Path.GetFileName(name) != name || name is "." or "..") return false;
        try { path = Path.GetFullPath(Path.Combine(directory, name)); return true; }
        catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException) { return false; }
    }
    private static bool Decode(ReadOnlySpan<byte> blob, out byte[] bytes)
    {
        bytes = [];
        if (blob.Length < 9 || blob.Length > Limit || BinaryPrimitives.ReadUInt32BigEndian(blob) != 2 || BinaryPrimitives.ReadUInt32BigEndian(blob[4..]) != blob.Length - 8) return false;
        if (blob[8] == 0x80) { bytes = blob[9..].ToArray(); return true; }
        if (blob[8] != 0x81) return false;
        try { using var d = new Decompressor(); var buffer = new byte[Limit]; var n = d.Unwrap(blob[9..], buffer); bytes = buffer.AsSpan(0, n).ToArray(); return true; }
        catch (Exception e) when (e is ZstdException or ArgumentException or InvalidDataException) { return false; }
    }
    private static bool Varint(ref ReadOnlySpan<byte> data, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (data.IsEmpty) return false;
            var b = data[0]; data = data[1..];
            if (shift == 63 && b > 1) return false;
            value |= (ulong)(b & 127) << shift;
            if (b < 128) return true;
        }
        return false;
    }
    private static bool Field2(ReadOnlySpan<byte> data, out byte[]? value)
    {
        value = null;
        bool sawIdentity = false;
        while (!data.IsEmpty)
        {
            if (!Varint(ref data, out var tag) || tag >> 3 == 0) return false;
            var wire = tag & 7;
            if (wire == 0) { if (!Varint(ref data, out _)) return false; continue; }
            ulong size;
            if (wire == 2) { if (!Varint(ref data, out size)) return false; }
            else if (wire == 1) size = 8;
            else if (wire == 5) size = 4;
            else return false;
            if (size > (ulong)data.Length) return false;
            if (tag >> 3 == 1) { if (wire != 2 || size != 32 || sawIdentity) return false; sawIdentity = true; }
            if (tag >> 3 == 2) { if (wire != 2 || value != null) return false; value = data[..(int)size].ToArray(); }
            data = data[(int)size..];
        }
        return sawIdentity;
    }
    private static bool FindQt(ReadOnlySpan<byte> data, string name, uint valueVersion, out byte[] result)
    {
        result = [];
        if (data.Length < 8 || BinaryPrimitives.ReadUInt32BigEndian(data) != 1) return false;
        var key = Encoding.BigEndianUnicode.GetBytes(name);
        var prefix = new byte[4 + key.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(prefix, key.Length); key.CopyTo(prefix, 4);
        BinaryPrimitives.WriteUInt32BigEndian(prefix.AsSpan(4 + key.Length), 12);
        bool found = false;
        for (int i = 8; i <= data.Length - prefix.Length - 4; i++)
        {
            if (!data.Slice(i, prefix.Length).SequenceEqual(prefix)) continue;
            var rest = data[(i + prefix.Length)..];
            for (int skip = 0; skip <= 1; skip++)
            {
                if (skip == 1 && (rest.IsEmpty || rest[0] != 0)) continue;
                if (rest.Length < skip + 8) continue;
                uint len = BinaryPrimitives.ReadUInt32BigEndian(rest[skip..]);
                if (len < 8 || len > Limit || len > rest.Length - skip - 4) continue;
                var candidate = rest.Slice(skip + 4, (int)len);
                if (BinaryPrimitives.ReadUInt32BigEndian(candidate) != valueVersion) continue;
                if (found) return false;
                found = true; result = candidate.ToArray();
            }
        }
        return found;
    }
}
