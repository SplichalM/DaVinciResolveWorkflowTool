using System.Buffers.Binary;
using System.Text;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class ProjectSetupPathsTests
{
    private static byte[] Field(int field, string value)
    {
        var text = Encoding.UTF8.GetBytes(value);
        return [(byte)((field << 3 | 2) | 0x80), (byte)((field << 3 | 2) >> 7), (byte)text.Length, .. text];
    }
    private static byte[] Fixture()
    {
        byte[] inner = [.. Field(37, "gallery"), .. Field(39, "cache"), .. Field(40, "proxy")];
        byte[] nested = new byte[8 + inner.Length];
        BinaryPrimitives.WriteUInt32BigEndian(nested, 2);
        BinaryPrimitives.WriteInt32BigEndian(nested.AsSpan(4), inner.Length);
        inner.CopyTo(nested, 8);
        byte[] payload = [0xA2, 0x02, (byte)nested.Length, .. nested];
        using var compressor = new Compressor();
        var compressed = compressor.Wrap(payload).ToArray();
        byte[] envelope = new byte[9 + compressed.Length];
        BinaryPrimitives.WriteUInt32BigEndian(envelope, 1);
        BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(4), compressed.Length + 1);
        envelope[8] = 0x81;
        compressed.CopyTo(envelope, 9);
        var key = Encoding.BigEndianUnicode.GetBytes("SetupBA");
        byte[] map = new byte[21 + key.Length + envelope.Length];
        BinaryPrimitives.WriteUInt32BigEndian(map, 1);
        BinaryPrimitives.WriteUInt32BigEndian(map.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32BigEndian(map.AsSpan(8), key.Length);
        key.CopyTo(map, 12);
        BinaryPrimitives.WriteUInt32BigEndian(map.AsSpan(12 + key.Length), 12);
        BinaryPrimitives.WriteInt32BigEndian(map.AsSpan(17 + key.Length), envelope.Length);
        envelope.CopyTo(map, 21 + key.Length);
        return map;
    }
    [TestMethod]
    public void ReadsNamedSetupPathsAndRejectsTruncatedEnvelope()
    {
        using var db = new SqliteConnection("Data Source=:memory:"); db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE SM_Config(FieldsBlob BLOB); INSERT INTO SM_Config VALUES ($blob)";
        cmd.Parameters.AddWithValue("$blob", Fixture()); cmd.ExecuteNonQuery();
        var result = ProjectSetup.ReadPaths(db);
        Assert.AreEqual("gallery", result.Gallery); Assert.AreEqual("cache", result.Cache); Assert.AreEqual("proxy", result.Proxy);
        cmd.CommandText = "UPDATE SM_Config SET FieldsBlob=$blob";
        cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$blob", Fixture()[..^1]); cmd.ExecuteNonQuery();
        Assert.IsNull(ProjectSetup.ReadPaths(db).Cache);
    }
}
