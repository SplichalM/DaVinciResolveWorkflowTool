using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

internal static class ProjectSetup
{
    private const int Limit = 1024 * 1024;
    // Map version, entry count, UTF-16BE SetupBA key, QByteArray type and null flag.
    private static readonly byte[] Header = Convert.FromHexString(
        "00000001000000020000000e00530065007400750070004200410000000c00");

    public static (DateTime? Created, int? MonitoringBits) Read(SqliteConnection db)
    {
        try
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT CASE WHEN typeof(FieldsBlob)='blob' AND length(FieldsBlob) <= $limit
                            THEN FieldsBlob END FROM SM_Config LIMIT 2
                """;
            command.Parameters.AddWithValue("$limit", Limit);
            using var rows = command.ExecuteReader();
            if (!rows.Read() || rows[0] is not byte[] bytes || rows.Read()) return default;
            ReadOnlySpan<byte> blob = bytes;
            if (blob.Length < 48 || !blob.StartsWith(Header)) return default;
            int length = BinaryPrimitives.ReadInt32BigEndian(blob[31..]);
            if (length < 13 || length > blob.Length - 35 ||
                BinaryPrimitives.ReadInt32BigEndian(blob[35..]) != 1 ||
                BinaryPrimitives.ReadInt32BigEndian(blob[39..]) != length - 8 ||
                blob[43] != 0x81 || BinaryPrimitives.ReadUInt32BigEndian(blob[44..]) != 0x28B52FFD)
                return default;

            using var decoder = new Decompressor();
            var buffer = new byte[Limit];
            int count = decoder.Unwrap(blob.Slice(44, length - 9), buffer);
            return Parse(buffer.AsSpan(0, count));
        }
        catch (Exception e) when (e is SqliteException or ZstdException or InvalidDataException
            or ArgumentException or OverflowException)
        {
            return default;
        }
    }

    internal static (string? Gallery, string? Cache, string? Proxy) ReadPaths(SqliteConnection db) =>
        TryReadPaths(db) ?? default;

    internal static (string? Gallery, string? Cache, string? Proxy)? TryReadPaths(SqliteConnection db)
    {
        try
        {
            using var command = db.CreateCommand();
            command.CommandText = "SELECT CASE WHEN typeof(FieldsBlob)='blob' AND length(FieldsBlob)<=1048576 THEN FieldsBlob END FROM SM_Config LIMIT 2";
            using var rows = command.ExecuteReader();
            if (!rows.Read() || rows[0] is not byte[] blob || rows.Read() || !QtByteArrayMap.TryFind(blob, "SetupBA", out var envelope)) return default;
            if (envelope.Length < 13 || BinaryPrimitives.ReadUInt32BigEndian(envelope) != 1) return default;
            int length = BinaryPrimitives.ReadInt32BigEndian(envelope.AsSpan(4));
            if (length < 5 || length != envelope.Length - 8 || envelope[8] != 0x81) return default;
            using var decoder = new Decompressor();
            var buffer = new byte[Limit];
            int count = decoder.Unwrap(envelope.AsSpan(9), buffer);
            var field = FindField(buffer.AsSpan(0, count), 36);
            if (field.Length < 8 || BinaryPrimitives.ReadUInt32BigEndian(field) != 2 || BinaryPrimitives.ReadUInt32BigEndian(field[4..]) != field.Length - 8) return default;
            var inner = field[8..];
            return (ReadPath(inner, 37), ReadPath(inner, 39), ReadPath(inner, 40));
        }
        catch (Exception e) when (e is SqliteException or ZstdException or InvalidDataException or ArgumentException or OverflowException or DecoderFallbackException)
        { return default; }
    }

    private static string? ReadPath(ReadOnlySpan<byte> message, uint field)
    {
        var bytes = FindField(message, field);
        if (bytes.IsEmpty) return null;
        var value = new UTF8Encoding(false, true).GetString(bytes);
        if (value.Contains('\0')) throw new InvalidDataException("Invalid working folder path.");
        return value;
    }

    private static ReadOnlySpan<byte> FindField(ReadOnlySpan<byte> data, uint wanted)
    {
        ReadOnlySpan<byte> found = default;
        bool seen = false;
        while (!data.IsEmpty)
        {
            uint tag = checked((uint)Varint(ref data));
            if ((tag >> 3) == 0) throw new InvalidDataException();
            int size = (tag & 7) switch { 0 => 0, 1 => 8, 2 => checked((int)Varint(ref data)), 5 => 4, _ => throw new InvalidDataException() };
            if ((tag & 7) == 0) { Varint(ref data); continue; }
            if (size > data.Length) throw new InvalidDataException();
            if ((tag >> 3) == wanted)
            {
                if (seen || (tag & 7) != 2) throw new InvalidDataException();
                seen = true; found = data[..size];
            }
            data = data[size..];
        }
        return found;
    }

    private static (DateTime?, int?) Parse(ReadOnlySpan<byte> data)
    {
        DateTime? created = null;
        int? depth = null;
        bool seenDate = false, seenOutput = false;
        while (!data.IsEmpty)
        {
            uint tag = checked((uint)Varint(ref data));
            uint field = tag >> 3;
            if (field == 0) throw new InvalidDataException();
            int size;
            switch (tag & 7)
            {
                case 0: Varint(ref data); continue;
                case 1: size = 8; break;
                case 2: size = checked((int)Varint(ref data)); break;
                case 5: size = 4; break;
                default: throw new InvalidDataException();
            }
            if (size > data.Length) throw new InvalidDataException();
            var value = data[..size];
            data = data[size..];
            if ((tag & 7) != 2) continue;
            if (field == 125)
            {
                if (seenDate) throw new InvalidDataException();
                seenDate = true;
                // Resolve stores local wall time without a time zone.
                if (size == 20 && DateTime.TryParseExact(Encoding.ASCII.GetString(value),
                    "MMM dd yyyy HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    created = date;
            }
            if (field == 235)
            {
                if (seenOutput) throw new InvalidDataException();
                seenOutput = true;
                if (size != 196 || BinaryPrimitives.ReadUInt64BigEndian(value) != 5) continue;
                uint bits = BinaryPrimitives.ReadUInt32BigEndian(value[60..]);
                if (bits is 8 or 10) depth = (int)bits;
            }
        }
        return (created, depth);
    }

    private static ulong Varint(ref ReadOnlySpan<byte> data)
    {
        ulong result = 0;
        for (int shift = 0; shift <= 63; shift += 7)
        {
            if (data.IsEmpty || (shift == 63 && data[0] > 1)) throw new InvalidDataException();
            byte current = data[0];
            data = data[1..];
            result |= (ulong)(current & 127) << shift;
            if (current < 128) return result;
        }
        throw new InvalidDataException();
    }
}
