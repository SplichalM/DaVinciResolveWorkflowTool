using System.Buffers.Binary;
using System.Text;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using ZstdSharp;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class OfflineProxyTests
{
    private static byte[] Entry(string name, byte[] value)
    {
        var key = Encoding.BigEndianUnicode.GetBytes(name);
        byte[] result = new byte[12 + key.Length + value.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, key.Length); key.CopyTo(result, 4);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4 + key.Length), 12);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(8 + key.Length), value.Length);
        value.CopyTo(result, 12 + key.Length); return result;
    }
    private static byte[] Map(byte[] entry) => [0, 0, 0, 1, 0, 0, 0, 1, .. entry];
    private static byte[] Envelope(byte[] payload, bool compressed)
    {
        byte[] body;
        using (var c = new Compressor()) body = compressed ? c.Wrap(payload).ToArray() : payload;
        byte[] result = new byte[9 + body.Length]; BinaryPrimitives.WriteInt32BigEndian(result, 2);
        BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), body.Length + 1); result[8] = compressed ? (byte)0x81 : (byte)0x80;
        body.CopyTo(result, 9); return result;
    }
    [TestMethod]
    public void FindsProxyAndDistinguishesAbsentAndMalformed()
    {
        string directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "synthetic"));
        byte[] d = Encoding.UTF8.GetBytes(directory), n = Encoding.UTF8.GetBytes("proxy.mov");
        Assert.IsTrue(d.Length < 128);
        var clip = Envelope([10, (byte)d.Length, .. d, 18, (byte)n.Length, .. n], true);
        var field = Map(Entry("VIDEO_INFO", Map(Entry("Clip", clip))));
        using var stream = new MemoryStream();
        stream.WriteByte(0x0A); stream.WriteByte(32); stream.Write(new byte[32]);
        stream.WriteByte(0x12); int length = field.Length;
        while (length >= 128) { stream.WriteByte((byte)((length & 127) | 128)); length >>= 7; }
        stream.WriteByte((byte)length); stream.Write(field);
        var outer = Envelope(stream.ToArray(), true);
        Assert.IsTrue(OfflineProxy.TryRead(outer, out var path));
        Assert.AreEqual(Path.Combine(directory, "proxy.mov"), path);
        Assert.IsTrue(OfflineProxy.TryRead(Envelope([0x0A, 32, ..new byte[32]], false), out var absent));
        Assert.IsNull(absent);
        Assert.IsFalse(OfflineProxy.TryRead(outer[..^1], out _));
    }
}
