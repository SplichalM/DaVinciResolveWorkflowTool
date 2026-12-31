using System.Buffers.Binary;
using System.Text;
using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using DaVinciResolveWorkflowTool.Infrastructure.ResolveAdapter;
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
    private static byte[] Fixture(string gallery = "gallery", string cache = "cache", string proxy = "proxy")
    {
        byte[] inner = [.. Field(37, gallery), .. Field(39, cache), .. Field(40, proxy)];
        byte[] nested = new byte[8 + inner.Length];
        BinaryPrimitives.WriteUInt32BigEndian(nested, 2);
        BinaryPrimitives.WriteInt32BigEndian(nested.AsSpan(4), inner.Length);
        inner.CopyTo(nested, 8);
        var encodedLength = new List<byte>();
        uint remaining = (uint)nested.Length;
        while (remaining >= 128) { encodedLength.Add((byte)(remaining | 0x80)); remaining >>= 7; }
        encodedLength.Add((byte)remaining);
        byte[] payload = [0xA2, 0x02, .. encodedLength, .. nested];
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
    public void WorkingFolderFallbackUsesOnlyTheVerifiedSavedDatabaseAndPrefersApi()
    {
        var temp = Directory.CreateTempSubdirectory("working-path-proof-");
        try
        {
            var database = Path.Combine(temp.FullName, "Project.db");
            var cache = Path.Combine(temp.FullName, "cache");
            var gallery = Path.Combine(temp.FullName, "gallery");
            var proxy = Path.Combine(temp.FullName, "proxy");
            var liveGallery = Path.Combine(temp.FullName, "new-gallery");
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                db.Open(); using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TABLE SM_Config(FieldsBlob BLOB); INSERT INTO SM_Config VALUES ($blob)";
                cmd.Parameters.AddWithValue("$blob", Fixture(gallery, cache, proxy)); cmd.ExecuteNonQuery();
            }
            var hash = ArchiveFileTransfer.Hash(database, default);
            var proof = new ResolveSnapshotSourceProof(hash, hash, hash);
            var api = new ResolveWorkingPaths(null, liveGallery, null, null, false);
            var effective = api.WithVerifiedDatabaseFallback(database, proof, default);
            Assert.AreEqual(cache, effective.Cache);
            Assert.AreEqual(liveGallery, effective.Gallery);
            Assert.AreEqual(proxy, effective.Proxy);
            Assert.IsTrue(effective.ProxyKnown);
            Assert.IsNull(api.Proxy); // actual API receipt remains unchanged for native removal
            Assert.ThrowsExactly<IOException>(() => api.WithVerifiedDatabaseFallback(database, null, default));
            var wrong = new string('A', 64);
            Assert.ThrowsExactly<IOException>(() => api.WithVerifiedDatabaseFallback(database, new(wrong, wrong, wrong), default));
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public void SavedIsolationReaderBindsWorkingPathsToExactProjectAndHash()
    {
        var temp = Directory.CreateTempSubdirectory("saved-isolation-test-");
        try
        {
            var database = Path.Combine(temp.FullName, "Project.db");
            var id = Guid.NewGuid().ToString();
            using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
            {
                db.Open(); using var cmd = db.CreateCommand();
                cmd.CommandText = "CREATE TABLE SM_Project(SM_Project_id TEXT); INSERT INTO SM_Project VALUES ($id); CREATE TABLE SM_Config(FieldsBlob BLOB); INSERT INTO SM_Config VALUES ($blob)";
                cmd.Parameters.AddWithValue("$id", id); cmd.Parameters.AddWithValue("$blob", Fixture("gallery", "cache", "proxy")); cmd.ExecuteNonQuery();
            }
            var hash = ArchiveFileTransfer.Hash(database, default);
            using var json = System.Text.Json.JsonDocument.Parse(SavedWorkingPathReader.Read(database, id, hash));
            Assert.AreEqual("cache", json.RootElement.GetProperty("Cache").GetString());
            Assert.ThrowsExactly<IOException>(() => SavedWorkingPathReader.Read(database, Guid.NewGuid().ToString(), hash));
            Assert.ThrowsExactly<IOException>(() => SavedWorkingPathReader.Read(database, id, new string('A', 64)));
        }
        finally { temp.Delete(true); }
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
