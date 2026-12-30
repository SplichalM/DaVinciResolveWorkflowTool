using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using System.Buffers.Binary;
using System.Text;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class QtByteArrayMapTests
{
    private static byte[] Map(string name, byte[] value)
    {
        var key = Encoding.BigEndianUnicode.GetBytes(name);
        var bytes = new byte[8 + 4 + key.Length + 4 + 1 + 4 + value.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(0), 1);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), (uint)key.Length);
        key.CopyTo(bytes, 12);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(12 + key.Length), 12);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(17 + key.Length), (uint)value.Length);
        value.CopyTo(bytes, 21 + key.Length);
        return bytes;
    }
    [TestMethod]
    public void ReadsNamedValueAndRejectsTruncationOrWrongKey()
    {
        var map = Map("SetupBA", [1, 2, 3]);
        Assert.IsTrue(QtByteArrayMap.TryGet(map, "SetupBA", out var value));
        Assert.IsTrue(QtByteArrayMap.TryFind(map, "SetupBA", out var scanned));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, scanned);
        Assert.IsFalse(QtByteArrayMap.TryFind([..map, ..map], "SetupBA", out _));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, value);
        Assert.IsFalse(QtByteArrayMap.TryGet(map, "Clip", out _));
        Assert.IsFalse(QtByteArrayMap.TryGet(map[..^1], "SetupBA", out _));
    }
}
