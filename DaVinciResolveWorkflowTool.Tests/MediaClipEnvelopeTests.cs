using DaVinciResolveWorkflowTool.Features.ProjectArchiver.Services;
using System.Text;
using ZstdSharp;

namespace DaVinciResolveWorkflowTool.Tests;

[TestClass]
public class MediaClipEnvelopeTests
{
    private static byte[] Envelope(byte[] message)
    {
        using var compressor = new Compressor();
        return [.. Convert.FromHexString("00000002000000d181"), .. compressor.Wrap(message).ToArray()];
    }

    [TestMethod]
    public void ReadsObservedProtobufFieldsWithoutExpandingSequence()
    {
        var folder = "D:\\" + new string('x', 130) + "\\Kája";
        var name = "test_[0000-0047].png";
        var folderBytes = Encoding.UTF8.GetBytes(folder);
        var fileBytes = Encoding.UTF8.GetBytes(name);
        byte[] message = [0x0A, (byte)((folderBytes.Length & 0x7F) | 0x80),
            (byte)(folderBytes.Length >> 7), .. folderBytes, 0x12, (byte)fileBytes.Length, .. fileBytes,
            0x32, 0x0D, .. Encoding.UTF8.GetBytes("test_%04u.png")];
        Assert.IsTrue(MediaClipEnvelope.TryReadPathParts(Envelope(message), out var actualFolder, out var actualName));
        Assert.AreEqual(folder, actualFolder);
        Assert.AreEqual(name, actualName);
    }

    [TestMethod]
    public void RejectsMalformedPathFields()
    {
        byte[][] invalid = [
            [0x0A, 0x80],
            [0x0A, 0xFF, 0xFF, 0xFF, 0xFF, 0x10],
            [0x0A, 0x02, 0x41],
            [0x0A, 0x01, 0xFF, 0x12, 0x01, 0x42],
            [0x0A, 0x01, 0x41, 0x12, 0x01, 0x00],
            [0x12, 0x01, 0x41, 0x0A, 0x01, 0x42]
        ];
        foreach (var message in invalid)
        {
            Assert.IsFalse(MediaClipEnvelope.TryReadPathParts(Envelope(message), out var directory, out var name));
            Assert.AreEqual("", directory);
            Assert.AreEqual("", name);
        }
    }

    [TestMethod]
    public void DecodesObservedEnvelopeAndRejectsInvalidData()
    {
        var original = Encoding.UTF8.GetBytes("Synthetic data — Kája");
        using var compressor = new Compressor();
        byte[] blob = [.. Convert.FromHexString("00000002000000d181"), .. compressor.Wrap(original).ToArray()];
        Assert.IsTrue(MediaClipEnvelope.TryDecode(blob, out var decoded));
        CollectionAssert.AreEqual(original, decoded);
        Assert.IsFalse(MediaClipEnvelope.TryDecode(blob[..12], out _));
        blob[8] = 0;
        Assert.IsFalse(MediaClipEnvelope.TryDecode(blob, out _));
        blob[8] = 0x81;
        blob[9] = 0;
        Assert.IsFalse(MediaClipEnvelope.TryDecode(blob, out _));
    }
}
