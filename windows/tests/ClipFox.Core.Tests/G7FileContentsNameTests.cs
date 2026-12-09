using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>G7 R5: the name of a copied image file never becomes part of the image source / capture notes (which reach the log).</summary>
public class G7FileContentsNameTests
{
    private sealed class OnePng(byte[] d) : ILocalFileReader
    {
        public byte[]? Read(string path, long cap, out bool oversize) { oversize = false; return d; }
    }

    [Fact]
    public void ImageFileName_IsNotInTheImageSourceOrNotes()
    {
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
        var snap = new ClipboardSnapshot { Files = new List<string> { @"D:\Users\SYNTH\Secret Project\CF-CANARY-IMG-0005.png" } };
        var notes = new List<string>();
        FileContentsCapture.Apply(snap, new OnePng(png), new FileContentsOptions { IsLocal = _ => true }, notes.Add);
        Assert.Single(snap.Images);
        Assert.Equal("file contents (image)", snap.Images[0].Source);
        Assert.DoesNotContain(notes, n => n.Contains("CF-CANARY", StringComparison.OrdinalIgnoreCase));
    }
}
