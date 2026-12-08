using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// In-memory clipboard for tests: synthetic data only, never the system clipboard. Registered names get ids from
/// 0xC000 up (like RegisterClipboardFormat). A format added with null data is "listed but not rendered yet"
/// (delayed rendering that hasn't produced data).
/// </summary>
internal sealed class FakeClipboard : IClipboardSource
{
    private readonly List<(uint Id, byte[]? Data)> _formats = new();
    private readonly Dictionary<string, uint> _names = new(StringComparer.OrdinalIgnoreCase);
    private uint _next = 0xC000;

    public uint Sequence { get; set; } = 1;
    public IntPtr Owner => IntPtr.Zero;
    /// <summary>Every format whose data was requested, in order.</summary>
    public List<uint> Reads { get; } = new();

    public uint RegisterFormat(string name)
    {
        if (!_names.TryGetValue(name, out var id)) _names[name] = id = _next++;
        return id;
    }

    public IEnumerable<uint> EnumFormats() => _formats.Select(f => f.Id);

    public byte[]? ReadBytes(uint format, long cap, bool retry, out bool oversize)
    {
        oversize = false;
        Reads.Add(format);
        var hit = _formats.FirstOrDefault(f => f.Id == format);
        if (hit.Data is null) return null;
        if (hit.Data.Length > cap) { oversize = true; return null; }
        return hit.Data;
    }

    public ImageCandidate? ReadBitmap(long cap, ClipboardSnapshot snap, Action<string>? note) => null;

    public string? FormatName(uint format)
    {
        FormatNameCalls++;
        foreach (var (n, id) in _names) if (id == format) return n;
        return null;
    }
    public int FormatNameCalls;

    /// <summary>EMF bits returned for CF_ENHMETAFILE (synthetic). Windows synthesizes it from CF_METAFILEPICT too.</summary>
    public byte[]? EnhMetafileBits;
    public byte[]? ReadEnhMetafile(long cap, out bool oversize)
    {
        oversize = false;
        if (!_formats.Any(f => f.Id is ClipboardFormatIds.CF_ENHMETAFILE or ClipboardFormatIds.CF_METAFILEPICT) || EnhMetafileBits is null) return null;
        Reads.Add(ClipboardFormatIds.CF_ENHMETAFILE);
        if (EnhMetafileBits.Length > cap) { oversize = true; return null; }
        return EnhMetafileBits;
    }

    /// <summary>Fake SHGetPathFromIDList: absolute PIDL bytes (hex) → path.</summary>
    public Dictionary<string, string> IdListPaths { get; } = new(StringComparer.Ordinal);
    public string? ResolveIdList(byte[] absolutePidl) => IdListPaths.TryGetValue(Convert.ToHexString(absolutePidl), out var p) ? p : null;

    public FakeClipboard Add(uint id, byte[]? data) { _formats.Add((id, data)); return this; }
    public FakeClipboard Add(string name, byte[]? data) => Add(RegisterFormat(name), data);
    public FakeClipboard Text(string s) => Add(ClipboardFormatIds.CF_UNICODETEXT, Encoding.Unicode.GetBytes(s + "\0"));
    public FakeClipboard Dword(string name, uint v) => Add(name, BitConverter.GetBytes(v));
    /// <summary>Lists a format whose handle is not an HGLOBAL (GDI / metafile): listed, never readable as bytes.</summary>
    public FakeClipboard Handle(uint id) => Add(id, null);

    /// <summary>A fake clipboard holding exactly what <see cref="ClipboardWritePlan"/> would set (to check own-paste loops).</summary>
    public static FakeClipboard FromPlan(PastePayload p, FakeClipboard? registry = null)
    {
        var cb = registry ?? new FakeClipboard();
        foreach (var item in ClipboardWritePlan.Build(p, cb.RegisterFormat, img => (img, null, null)))
            cb.Add(item.Format, item.Kind == ClipboardWriteKind.HGlobal ? item.Data : null);
        return cb;
    }

    /// <summary>Directory for test files: %CLIPFOX_TEST_TMP% (set to D:/tmp/... on the dev host) or the system temp folder.</summary>
    public static string NewTestDir()
    {
        var root = Environment.GetEnvironmentVariable("CLIPFOX_TEST_TMP") is { Length: > 0 } r ? r : Path.GetTempPath();
        var d = Path.Combine(root, "clipfox-i0-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    public ClipboardSnapshot Read(ClipboardReadOptions? o = null) => ClipboardSnapshotReader.ReadOpen(this, o ?? new ClipboardReadOptions());
}
