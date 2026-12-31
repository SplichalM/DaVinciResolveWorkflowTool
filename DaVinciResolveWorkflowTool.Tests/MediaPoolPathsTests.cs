using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using Microsoft.Data.Sqlite;
using System.Text;
using ZstdSharp;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class MediaPoolPathsTests
{
    internal static byte[] Blob(string directory, string name)
    {
        var d = Encoding.UTF8.GetBytes(directory);
        var n = Encoding.UTF8.GetBytes(name);
        if (d.Length > 127 || n.Length > 127) throw new InvalidOperationException();
        using var compressor = new Compressor();
        byte[] message = [10, (byte)d.Length, ..d, 18, (byte)n.Length, ..n];
        return [..Convert.FromHexString("00000002000000d181"), ..compressor.Wrap(message).ToArray()];
    }

    [TestMethod]
    public void ExistingLiteralBracketAndPercentNamesAreNotImageSequences()
    {
        var temp = Directory.CreateTempSubdirectory("literal-media-");
        try
        {
            using var db = new SqliteConnection("Data Source=:memory:"); db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE Sm2MpMedia(Sm2MpMedia_id INTEGER, Video INTEGER, EmbeddedAudio INTEGER); " +
                "CREATE TABLE BtVideoInfo(BtVideoInfo_id INTEGER, Clip BLOB); CREATE TABLE BtAudioInfo(BtAudioInfo_id INTEGER, Sm2MpMedia_id INTEGER, Clip BLOB); " +
                "INSERT INTO Sm2MpMedia VALUES(1,NULL,NULL); INSERT INTO Sm2MpMedia VALUES(2,NULL,NULL); " +
                "INSERT INTO BtAudioInfo VALUES(1,1,$first); INSERT INTO BtAudioInfo VALUES(2,2,$second);";
            const string first = "Music [Official Video].mp3", second = "100% mix.wav";
            File.WriteAllText(Path.Combine(temp.FullName, first), "synthetic");
            File.WriteAllText(Path.Combine(temp.FullName, second), "synthetic");
            cmd.Parameters.AddWithValue("$first", Blob(temp.FullName, first));
            cmd.Parameters.AddWithValue("$second", Blob(temp.FullName, second));
            cmd.ExecuteNonQuery();
            var inventory = MediaPoolPaths.Read(db, default);
            Assert.IsTrue(inventory.Complete);
            CollectionAssert.AreEquivalent(new[] { Path.Combine(temp.FullName, first), Path.Combine(temp.FullName, second) }, inventory.Paths);
            cmd.Parameters.Clear(); cmd.CommandText = "UPDATE BtAudioInfo SET Clip=$pattern WHERE BtAudioInfo_id=2";
            cmd.Parameters.AddWithValue("$pattern", Blob(temp.FullName, "frame_%04d.png")); cmd.ExecuteNonQuery();
            Assert.IsFalse(MediaPoolPaths.Read(db, default).Complete);
        }
        finally { temp.Delete(true); }
    }

    [TestMethod]
    public void ReadsEmbeddedAudioFromMediaRowAndRejectsDanglingReferences()
    {
        using var db = new SqliteConnection("Data Source=:memory:"); db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE Sm2MpMedia(Sm2MpMedia_id INTEGER, Video INTEGER, EmbeddedAudio INTEGER); " +
            "CREATE TABLE BtVideoInfo(BtVideoInfo_id INTEGER, Clip BLOB); CREATE TABLE BtAudioInfo(BtAudioInfo_id INTEGER, Sm2MpMedia_id INTEGER, Clip BLOB); " +
            "INSERT INTO Sm2MpMedia VALUES(1,1,2); INSERT INTO BtVideoInfo VALUES(1,$video); INSERT INTO BtAudioInfo VALUES(2,NULL,$audio);";
        var root = Path.GetTempPath();
        cmd.Parameters.AddWithValue("$video", Blob(root, "first.mov"));
        cmd.Parameters.AddWithValue("$audio", Blob(root, "embedded.wav"));
        cmd.ExecuteNonQuery();
        var inventory = MediaPoolPaths.Read(db, default);
        Assert.IsTrue(inventory.Complete);
        CollectionAssert.AreEquivalent(new[] { Path.Combine(root, "first.mov"), Path.Combine(root, "embedded.wav") }, inventory.Paths);
        cmd.Parameters.Clear(); cmd.CommandText = "UPDATE Sm2MpMedia SET EmbeddedAudio=404"; cmd.ExecuteNonQuery();
        Assert.IsFalse(MediaPoolPaths.Read(db, default).Complete);
        // Current Resolve layouts may expose the column even when no media row uses it.
        cmd.CommandText = "UPDATE Sm2MpMedia SET EmbeddedAudio=NULL"; cmd.ExecuteNonQuery();
        Assert.IsTrue(MediaPoolPaths.Read(db, default).Complete);
    }

    [TestMethod]
    public void MeasuresExternalOnceAndMarksMissingSequenceFrames()
    {
        var temp = Directory.CreateTempSubdirectory("pool-path-");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temp.FullName, "project"));
            var external = Directory.CreateDirectory(Path.Combine(temp.FullName, "external"));
            File.WriteAllBytes(Path.Combine(root.FullName, "inside.wav"), new byte[10]);
            File.WriteAllBytes(Path.Combine(external.FullName, "frame_0000.png"), new byte[5]);
            using var db = new SqliteConnection("Data Source=:memory:"); db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TABLE Sm2MpMedia(Sm2MpMedia_id INTEGER, Video INTEGER); INSERT INTO Sm2MpMedia VALUES (1,1); CREATE TABLE BtVideoInfo(BtVideoInfo_id INTEGER, EmbeddedAudio INTEGER, Clip BLOB); CREATE TABLE BtAudioInfo(BtAudioInfo_id INTEGER, Sm2MpMedia_id INTEGER, Clip BLOB);"; cmd.ExecuteNonQuery();
            foreach (var (table, folder, name) in new[] { ("BtVideoInfo", external.FullName, "frame_[0000-0001].png"), ("BtAudioInfo", external.FullName, "frame_0000.png"), ("BtAudioInfo", root.FullName, "inside.wav") })
            {
                cmd.CommandText = $"INSERT INTO {table}(Clip) VALUES ($blob)";
                cmd.Parameters.Clear(); cmd.Parameters.AddWithValue("$blob", Blob(folder, name)); cmd.ExecuteNonQuery();
            }
            cmd.Parameters.Clear();
            cmd.CommandText = "UPDATE BtVideoInfo SET BtVideoInfo_id=rowid, EmbeddedAudio=1; UPDATE BtAudioInfo SET BtAudioInfo_id=rowid, Sm2MpMedia_id=1; INSERT INTO BtVideoInfo VALUES (999,NULL,$orphan)";
            cmd.Parameters.AddWithValue("$orphan", Blob(external.FullName, "orphan.wav"));
            cmd.ExecuteNonQuery();
            var paths = MediaPoolPaths.Read(db, default);
            Assert.IsTrue(paths.Complete);
            Assert.HasCount(3, paths.Paths);
            var result = MediaPoolPaths.MeasureExternal(root.FullName, paths.Paths, paths.Complete, default);
            Assert.AreEqual(5L, result.Bytes);
            Assert.IsFalse(result.Complete);
            File.WriteAllBytes(Path.Combine(external.FullName, "frame_0001.png"), new byte[7]);
            result = MediaPoolPaths.MeasureExternal(root.FullName, paths.Paths, paths.Complete, default);
            Assert.AreEqual(12L, result.Bytes);
            Assert.IsTrue(result.Complete);
            cmd.Parameters.Clear();
            cmd.CommandText = "INSERT INTO Sm2MpMedia VALUES (2,404)";
            cmd.ExecuteNonQuery();
            var broken = MediaPoolPaths.Read(db, default);
            Assert.IsFalse(broken.Complete);
            Assert.HasCount(3, broken.Paths);
        }
        finally { temp.Delete(true); }
    }
}
