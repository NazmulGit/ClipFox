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

    public FakeClipboard Add(uint id, byte[]? data) { _formats.Add((id, data)); return this; }
    public FakeClipboard Add(string name, byte[]? data) => Add(RegisterFormat(name), data);
    public FakeClipboard Text(string s) => Add(ClipboardFormatIds.CF_UNICODETEXT, Encoding.Unicode.GetBytes(s + "\0"));
    public FakeClipboard Dword(string name, uint v) => Add(name, BitConverter.GetBytes(v));

    public ClipboardSnapshot Read(ClipboardReadOptions? o = null) => ClipboardSnapshotReader.ReadOpen(this, o ?? new ClipboardReadOptions());
}
