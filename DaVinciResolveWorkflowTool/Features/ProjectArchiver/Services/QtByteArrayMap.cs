using System;
using System.Buffers.Binary;
using System.Text;

namespace DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;

// Restricted Qt map reader: unsupported variant types make the result unknown.
internal static class QtByteArrayMap
{
    internal static bool TryGet(ReadOnlySpan<byte> data, string wanted, out byte[] value)
    {
        value = [];
        if (!ReadUInt(ref data, out var version) || version != 1 || !ReadUInt(ref data, out var count) || count > 128) return false;
        bool found = false;
        for (uint i = 0; i < count; i++)
        {
            if (!ReadUInt(ref data, out var size) || size > 1024 || (size & 1) != 0 || size > data.Length) return false;
            string key;
            try { key = new UnicodeEncoding(true, false, true).GetString(data[..(int)size]); }
            catch (DecoderFallbackException) { return false; }
            data = data[(int)size..];
            if (!ReadUInt(ref data, out var type) || type != 12 || data.IsEmpty || data[0] != 0) return false;
            data = data[1..];
            if (!ReadUInt(ref data, out var length) || length > 1048576 || length > data.Length) return false;
            if (key == wanted)
            {
                if (found) return false;
                value = data[..(int)length].ToArray();
                found = true;
            }
            data = data[(int)length..];
        }
        return found && data.IsEmpty;
    }
    // Finds one uniquely encoded QByteArray entry without assuming unrelated variant types.
    internal static bool TryFind(ReadOnlySpan<byte> data, string key, out byte[] value)
    {
        value = [];
        if (data.Length > 1048576 || data.Length < 8) return false;
        var text = Encoding.BigEndianUnicode.GetBytes(key);
        var needle = new byte[4 + text.Length + 5];
        BinaryPrimitives.WriteInt32BigEndian(needle, text.Length);
        text.CopyTo(needle, 4);
        BinaryPrimitives.WriteUInt32BigEndian(needle.AsSpan(4 + text.Length), 12);
        bool found = false;
        for (int offset = 0; offset <= data.Length - needle.Length; offset++)
        {
            if (!data.Slice(offset, needle.Length).SequenceEqual(needle)) continue;
            if (found) { value = []; return false; }
            var rest = data[(offset + needle.Length)..];
            if (!ReadUInt(ref rest, out var size) || size > 1048576 || size > rest.Length) return false;
            value = rest[..(int)size].ToArray();
            found = true;
        }
        return found;
    }

    private static bool ReadUInt(ref ReadOnlySpan<byte> data, out uint value)
    {
        value = 0;
        if (data.Length < 4) return false;
        value = BinaryPrimitives.ReadUInt32BigEndian(data);
        data = data[4..];
        return true;
    }
}
