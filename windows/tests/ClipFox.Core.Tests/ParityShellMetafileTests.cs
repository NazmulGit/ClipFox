using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// CF-I0 parity rows F14 ("Shell IDList Array" / CIDA) and F15 (CF_ENHMETAFILE / CF_METAFILEPICT → PNG). The shell path
/// resolver and the GDI renderer are fakes; the CIDA parsing, the "only when nothing else" rule, render sizing and the
/// paste-back list are Core. https://learn.microsoft.com/windows/win32/api/shlobj_core/ns-shlobj_core-cida ,
/// https://learn.microsoft.com/windows/win32/api/wingdi/ns-wingdi-enhmetaheader
/// </summary>
public class ParityShellMetafileTests
{
    // ---------------------------------------------------------------- CIDA fixtures

    private static byte[] Item(params byte[] abId)
    {
        var b = new byte[2 + abId.Length];
        BitConverter.GetBytes((ushort)b.Length).CopyTo(b, 0);
        abId.CopyTo(b, 2);
        return b;
    }

    private static byte[] IdList(params byte[][] items) => [.. items.SelectMany(i => i), 0, 0];

    /// <summary>CIDA: cidl, aoffset[cidl + 1], then the parent folder ITEMIDLIST and the child ITEMIDLISTs.</summary>
    private static byte[] Cida(byte[] parent, params byte[][] children)
    {
        var lists = new[] { parent }.Concat(children).ToList();
        int headerLen = 4 + 4 * lists.Count;
        var ms = new MemoryStream();
        ms.Write(BitConverter.GetBytes((uint)children.Length));
        int off = headerLen;
        foreach (var l in lists) { ms.Write(BitConverter.GetBytes((uint)off)); off += l.Length; }
        foreach (var l in lists) ms.Write(l);
        return ms.ToArray();
    }

    private static readonly byte[] ParentItem = Item(0x1F, 0x50, 0xE0, 0x4F);        // synthetic bytes, not a real CLSID
    private static readonly byte[] ChildA = Item(0x32, 0x00, (byte)'a');
    private static readonly byte[] ChildB = Item(0x32, 0x00, (byte)'b');

    private static string Abs(byte[] parentItem, byte[] child) => Convert.ToHexString([.. parentItem, .. child, 0, 0]);

    [Fact]
    public void F14_ShellIdListOnly_RecordsItemsWithAFileSystemPath()
    {
        var cb = new FakeClipboard().Add(ClipboardFormatIds.ShellIdList, Cida(IdList(ParentItem), IdList(ChildA), IdList(ChildB)));
        cb.IdListPaths[Abs(ParentItem, ChildA)] = @"C:\synthetic\日本 a.txt";
        var notes = new List<string>();
        var snap = cb.Read(new ClipboardReadOptions { Note = notes.Add });
        Assert.Equal([@"C:\synthetic\日本 a.txt"], snap.Files);
        Assert.Contains(notes, n => n.Contains("1 of 2 items have no file-system path"));
        var built = SnapshotConvert.Convert(snap, 500, null);
        Assert.Equal([ClipTypes.FileUrl], built.Formats.Select(f => f.Type));
        Assert.StartsWith("Copied File(s) - 日本 a.txt", built.Description);
    }

    [Fact]
    public void F14_NoItemHasAPath_IsADistinctDiagnostic_NotAFailure()
    {
        var cb = new FakeClipboard().Add(ClipboardFormatIds.ShellIdList, Cida(IdList(ParentItem), IdList(ChildA), IdList(ChildB)));
        var snap = cb.Read();
        Assert.Null(snap.Files);
        Assert.Contains("none of the 2 items has a file-system path", snap.ShellIdListSkip);
        Assert.Null(snap.IncompleteReason(true));
        Assert.Empty(SnapshotConvert.Convert(snap, 500, null).Formats);
    }

    [Fact]
    public void F14_CfHdropWins_AndTheIdListIsNotRead()
    {
        var cb = new FakeClipboard().Add(ClipboardFormatIds.CF_HDROP, DropFiles.Build([@"C:\synthetic\x.txt"]))
            .Add(ClipboardFormatIds.ShellIdList, Cida(IdList(ParentItem), IdList(ChildA)));
        cb.IdListPaths[Abs(ParentItem, ChildA)] = @"C:\other.txt";
        var snap = cb.Read();
        Assert.Equal([@"C:\synthetic\x.txt"], snap.Files);
        Assert.DoesNotContain(cb.RegisterFormat(ClipboardFormatIds.ShellIdList), cb.Reads);
    }

    [Fact]
    public void F14_WithText_TheIdListIsNotUsed()
    {
        var cb = new FakeClipboard().Text("label").Add(ClipboardFormatIds.ShellIdList, Cida(IdList(ParentItem), IdList(ChildA)));
        cb.IdListPaths[Abs(ParentItem, ChildA)] = @"C:\a.txt";
        Assert.Null(cb.Read().Files);
    }

    [Fact]
    public void F14_RelativeOrEmptyResolverResults_AreNotRecorded()
    {
        var cb = new FakeClipboard().Add(ClipboardFormatIds.ShellIdList, Cida(IdList(ParentItem), IdList(ChildA), IdList(ChildB)));
        cb.IdListPaths[Abs(ParentItem, ChildA)] = "relative\\a.txt";
        cb.IdListPaths[Abs(ParentItem, ChildB)] = "";
        Assert.Null(cb.Read().Files);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("offset")]
    [InlineData("cb")]
    [InlineData("loop")]
    [InlineData("short")]
    public void F14_MalformedCida_NeverThrows_AndRecordsNothing(string kind)
    {
        var good = Cida(IdList(ParentItem), IdList(ChildA));
        byte[] bad = kind switch
        {
            "count" => [.. BitConverter.GetBytes(0x7FFFFFFFu), .. good[4..]],                   // cidl far beyond the buffer
            "offset" => [.. good[..8], .. BitConverter.GetBytes(0xFFFFFFF0u), .. good[12..]],   // child offset out of range
            "cb" => [.. good[..^4], 0xFF, 0x7F, 0, 0],                                          // item length past the end
            "loop" => [.. good[..^4], 0x01, 0x00, 0, 0],                                        // cb = 1 (< 2) would never advance
            _ => [1, 0],
        };
        var cb = new FakeClipboard().Add(ClipboardFormatIds.ShellIdList, bad);
        cb.IdListPaths[Abs(ParentItem, ChildA)] = @"C:\a.txt";
        var snap = cb.Read();
        Assert.Null(snap.Files);
        Assert.NotNull(snap.ShellIdListSkip);
    }

    [Fact]
    public void F14_ManyItems_AreBounded()
    {
        var children = Enumerable.Range(0, 3000).Select(i => IdList(Item(0x32, (byte)(i & 0xFF), (byte)(i >> 8)))).ToArray();
        var cb = new FakeClipboard().Add(ClipboardFormatIds.ShellIdList, Cida(IdList(ParentItem), children));
        foreach (var (c, i) in children.Select((c, i) => (c, i))) cb.IdListPaths[Convert.ToHexString([.. ParentItem, .. c])] = $@"\\server\share\f{i}.txt";
        var snap = cb.Read();
        Assert.Equal(ShellIdList.MaxItems, snap.Files!.Count);
        Assert.Equal(@"\\server\share\f0.txt", snap.Files[0]);
    }

    // ---------------------------------------------------------------- EMF fixtures

    /// <summary>A minimal valid EMF: ENHMETAHEADER (88 bytes) + EMR_EOF (20 bytes).</summary>
    internal static byte[] SyntheticEmf(int left, int top, int right, int bottom)
    {
        var b = new byte[108];
        void I(int off, int v) => BitConverter.GetBytes(v).CopyTo(b, off);
        I(0, 1); I(4, 88);                                   // EMR_HEADER, nSize
        I(8, left); I(12, top); I(16, right); I(20, bottom); // rclBounds (device units)
        I(24, 0); I(28, 0); I(32, (right - left) * 26); I(36, (bottom - top) * 26); // rclFrame (0.01 mm)
        I(40, 0x464D4520);                                   // " EMF"
        I(44, 0x10000); I(48, 108); I(52, 2); b[56] = 1;     // nVersion, nBytes, nRecords, nHandles
        I(72, 1920); I(76, 1080); I(80, 508); I(84, 286);    // szlDevice, szlMillimeters
        I(88, 14); I(92, 20); I(96, 0); I(100, 16); I(104, 20); // EMR_EOF
        return b;
    }

    /// <summary>Fake GDI renderer: a top-down 32-bpp BI_RGB DIB of the requested size, white, opaque.</summary>
    private static byte[] FakeRender(byte[] emf, int w, int h)
    {
        var d = new byte[40 + w * h * 4];
        BitConverter.GetBytes(40).CopyTo(d, 0); BitConverter.GetBytes(w).CopyTo(d, 4); BitConverter.GetBytes(-h).CopyTo(d, 8);
        BitConverter.GetBytes((short)1).CopyTo(d, 12); BitConverter.GetBytes((short)32).CopyTo(d, 14);
        for (int i = 40; i < d.Length; i++) d[i] = 0xFF;
        return d;
    }

    private static ImageDecodeResult ManagedDecode(IReadOnlyList<ImageCandidate> c)
    {
        var dib = c.First(x => x.Kind == ImageKind.Dib).Data;
        var png = DibCodec.ToPng(dib)!;
        return new ImageDecodeResult(new ClipFormat(ClipTypes.Png, png), DibCodec.HeaderSize(dib), "managed DIB", false, []);
    }

    [Theory]
    [InlineData(ClipboardFormatIds.CF_ENHMETAFILE)]
    [InlineData(ClipboardFormatIds.CF_METAFILEPICT)]   // Windows synthesizes CF_ENHMETAFILE from it
    public void F15_MetafileOnly_IsRenderedToPng_AndTheEmfIsKept(uint listed)
    {
        var emf = SyntheticEmf(0, 0, 9, 4);
        var cb = new FakeClipboard { EnhMetafileBits = emf }.Handle(listed);
        var snap = cb.Read();
        Assert.Same(emf, snap.EnhMetafile);
        Assert.True(MetafileCapture.AddRendering(snap, FakeRender));
        var built = SnapshotConvert.Convert(snap, 500, ManagedDecode);
        Assert.Equal([ClipTypes.Png, ClipTypes.Emf], built.Formats.Select(f => f.Type));
        Assert.Equal((10, 5), ImageSniff.PngSize(built.Formats[0].Data));
        Assert.Equal("Image (10 × 5)", built.Description);
    }

    [Fact]
    public void F15_OfficeTextCopyWithAMetafile_StaysAText()
    {
        var cb = new FakeClipboard { EnhMetafileBits = SyntheticEmf(0, 0, 9, 4) }.Text("cell text").Handle(ClipboardFormatIds.CF_ENHMETAFILE);
        var snap = cb.Read();
        Assert.Null(snap.EnhMetafile);
        Assert.DoesNotContain(ClipboardFormatIds.CF_ENHMETAFILE, cb.Reads);
    }

    [Fact]
    public void F15_ImageWins_OverTheMetafile()
    {
        var cb = new FakeClipboard { EnhMetafileBits = SyntheticEmf(0, 0, 9, 4) }
            .Add(ClipboardFormatIds.Png, DibCodec.EncodePng(1, 1, [1, 2, 3, 255])).Handle(ClipboardFormatIds.CF_ENHMETAFILE);
        Assert.Null(cb.Read().EnhMetafile);
    }

    [Fact]
    public void F15_HugeBounds_AreScaledDown_KeepingTheAspectRatio()
    {
        var size = Emf.RenderSize(Emf.Probe(SyntheticEmf(0, 0, 99_999, 49_999))!)!.Value;
        Assert.True(size.W <= Emf.MaxRenderDimension && size.H <= Emf.MaxRenderDimension);
        Assert.True((long)size.W * size.H <= Emf.MaxRenderPixels);
        Assert.InRange(size.W / (double)size.H, 1.99, 2.01);
    }

    [Fact]
    public void F15_EmptyBounds_FallBackToTheFrameAt96Dpi()
    {
        var emf = SyntheticEmf(0, 0, 0, 0);
        BitConverter.GetBytes(0).CopyTo(emf, 16); BitConverter.GetBytes(-1).CopyTo(emf, 20);   // bounds empty
        BitConverter.GetBytes(2540).CopyTo(emf, 32); BitConverter.GetBytes(1270).CopyTo(emf, 36); // frame 25.4 × 12.7 mm
        Assert.Equal((96, 48), Emf.RenderSize(Emf.Probe(emf)!));
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("type")]
    [InlineData("short")]
    [InlineData("nbytes")]
    public void F15_InvalidEmf_IsNotUsed(string kind)
    {
        var emf = SyntheticEmf(0, 0, 9, 4);
        switch (kind)
        {
            case "signature": emf[40] = 0; break;
            case "type": emf[0] = 2; break;
            case "short": emf = emf[..60]; break;
            case "nbytes": BitConverter.GetBytes(1_000_000).CopyTo(emf, 48); break;
        }
        Assert.Null(Emf.Probe(emf));
        var notes = new List<string>();
        var snap = new FakeClipboard { EnhMetafileBits = emf }.Handle(ClipboardFormatIds.CF_ENHMETAFILE).Read(new ClipboardReadOptions { Note = notes.Add });
        Assert.Null(snap.EnhMetafile);
        Assert.Contains(notes, n => n.Contains("CF_ENHMETAFILE"));
    }

    [Fact]
    public void F15_RendererFailure_KeepsTheEmfAlone()
    {
        var snap = new FakeClipboard { EnhMetafileBits = SyntheticEmf(0, 0, 9, 4) }.Handle(ClipboardFormatIds.CF_ENHMETAFILE).Read();
        Assert.False(MetafileCapture.AddRendering(snap, (_, _, _) => null));
        var built = SnapshotConvert.Convert(snap, 500, ManagedDecode);
        Assert.Equal([ClipTypes.Emf], built.Formats.Select(f => f.Type));
        Assert.Equal("Metafile (EMF)", built.Description);
    }

    [Fact]
    public void F15_LargeEmf_KeepsOnlyThePng()
    {
        var emf = SyntheticEmf(0, 0, 9, 4);
        var big = new byte[SnapshotConvert.MaxKeptEmfBytes + 1];
        emf.CopyTo(big, 0);
        BitConverter.GetBytes(big.Length).CopyTo(big, 48);
        var snap = new FakeClipboard { EnhMetafileBits = big }.Handle(ClipboardFormatIds.CF_ENHMETAFILE).Read();
        Assert.True(MetafileCapture.AddRendering(snap, FakeRender));
        Assert.Equal([ClipTypes.Png], SnapshotConvert.Convert(snap, 500, ManagedDecode).Formats.Select(f => f.Type));
    }

    [Fact]
    public void F15_OriginalPaste_WritesTheEmfBack_OtherFormatsDoNot()
    {
        var png = DibCodec.EncodePng(2, 2, new byte[16]);
        var stored = new[] { new ClipFormat(ClipTypes.Png, png), new ClipFormat(ClipTypes.Emf, SyntheticEmf(0, 0, 1, 1)) };
        var original = PasteBuilder.Build([PasteClip.Load(stored)], PasteFormat.Original, null, new PasteBuildOptions())!;
        var plan = ClipboardWritePlan.Build(original, new FakeClipboard().RegisterFormat, img => (img, null, null));
        var emfItem = Assert.Single(plan, i => i.Format == ClipboardFormatIds.CF_ENHMETAFILE);
        Assert.Equal(ClipboardWriteKind.EnhMetafile, emfItem.Kind);
        Assert.Contains(plan, i => i.Name == ClipboardFormatIds.Png);

        var plain = PasteBuilder.Build([PasteClip.Load(stored)], PasteFormat.PlainText, null, new PasteBuildOptions());
        Assert.True(plain is null || plain.Emf is null);
    }

    [Fact]
    public void F15_OwnPasteWithAMetafile_IsNotRecaptured()
    {
        var cb = FakeClipboard.FromPlan(new PastePayload { Image = DibCodec.EncodePng(1, 1, [1, 2, 3, 255]), Emf = SyntheticEmf(0, 0, 1, 1) });
        cb.EnhMetafileBits = SyntheticEmf(0, 0, 1, 1);
        var snap = cb.Read();
        Assert.Equal("own write", snap.IgnoreReason);
        Assert.Null(snap.EnhMetafile);
    }
}
