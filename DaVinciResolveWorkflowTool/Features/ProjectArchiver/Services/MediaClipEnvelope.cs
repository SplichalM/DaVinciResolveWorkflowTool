using System;
using System.IO;
using System.Text;
using ZstdSharp;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// Experimental reader for the envelope observed in a Resolve 21 pilot.
// The payload structure and the four bytes at offset 4 are not yet verified.
internal static class MediaClipEnvelope
{
    private const int MaxSize = 1024 * 1024;
    private static ReadOnlySpan<byte> Version => [0, 0, 0, 2];
    private static ReadOnlySpan<byte> Magic => [0x28, 0xB5, 0x2F, 0xFD];

    internal static bool TryReadPathParts(ReadOnlySpan<byte> blob, out string directory, out string fileName)
    {
        directory = fileName = string.Empty;
        if (!TryDecode(blob, out var payload)) return false;
        ReadOnlySpan<byte> data = payload;
        if (!TryReadString(ref data, 0x0A, out var folder) ||
            !TryReadString(ref data, 0x12, out var file)) return false;
        directory = folder;
        fileName = file;
        return true;
    }

    private static bool TryReadString(ref ReadOnlySpan<byte> data, byte tag, out string value)
    {
        value = string.Empty;
        if (data.IsEmpty || data[0] != tag) return false;
        data = data[1..];
        uint length = 0;
        bool complete = false;
        for (var shift = 0; shift < 35; shift += 7)
        {
            if (data.IsEmpty) return false;
            byte b = data[0];
            data = data[1..];
            if (shift == 28 && (b & 0xF0) != 0) return false;
            length |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) { complete = true; break; }
        }
        if (!complete || length == 0 || length > data.Length) return false;
        try { value = new UTF8Encoding(false, true).GetString(data[..(int)length]); }
        catch (DecoderFallbackException) { return false; }
        if (value.Contains('\0')) { value = string.Empty; return false; }
        data = data[(int)length..];
        return true;
    }

    internal static bool TryDecode(ReadOnlySpan<byte> blob, out byte[] payload)
    {
        payload = [];
        if (blob.Length < 13 || blob.Length > MaxSize || !blob.StartsWith(Version)
            || blob[8] != 0x81 || !blob[9..].StartsWith(Magic)) return false;
        try
        {
            using var decoder = new Decompressor();
            var buffer = new byte[MaxSize];
            int length = decoder.Unwrap(blob[9..], buffer);
            payload = buffer.AsSpan(0, length).ToArray();
            return true;
        }
        catch (Exception e) when (e is ZstdException or InvalidDataException or ArgumentException or OverflowException)
        {
            return false;
        }
    }
}
