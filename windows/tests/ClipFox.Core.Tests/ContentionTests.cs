using System.Text;
using ClipFox.Core;

namespace ClipFox.Core.Tests;

/// <summary>
/// App contention: another app (often a second clipboard manager) holds the clipboard, or delayed-rendered data is not
/// ready yet. The open / retry loop runs in Core behind <see cref="IClipboardAccess"/>; here with a virtual clock.
/// </summary>
public class ContentionTests
{
    /// <summary>Busy for the first <see cref="BusyOpens"/> opens; read attempt n sees <c>state(n)</c>.</summary>
    private sealed class FakeAccess(Func<int, FakeClipboard> state) : IClipboardAccess
    {
        public int BusyOpens;
        public bool AlwaysBusy;
        public int Opens, Closes, Reads;
        public uint Seq = 1;
        public readonly List<int> Sleeps = new();
        public bool IsOpen;
        public long NowMs { get; private set; }
        public bool TryOpen()
        {
            Opens++;
            if (AlwaysBusy || Opens <= BusyOpens) return false;
            Assert.False(IsOpen);
            IsOpen = true;
            return true;
        }
        public void Close() { Assert.True(IsOpen); IsOpen = false; Closes++; }
        public uint SequenceNumber() => Seq;
        public string Holder() => "OtherManager.exe";
        public void Sleep(int ms) { Sleeps.Add(ms); NowMs += ms; }
        public ClipboardSnapshot ReadOpen(ClipboardReadOptions o)
        {
            Assert.True(IsOpen);
            var cb = state(Reads++);
            cb.Sequence = Seq;
            return ClipboardSnapshotReader.ReadOpen(cb, o);
        }
    }

    private const string Text = "😀 مرحبا e\u0301 日本";

    private static FakeClipboard Ready() => new FakeClipboard().Text(Text);
    private static FakeClipboard NotRendered() => new FakeClipboard().Handle(ClipboardFormatIds.CF_UNICODETEXT);

    [Fact]
    public void Contention_PatientOpen_WaitsForTheHolder_AndCountsRetries()
    {
        var a = new FakeAccess(_ => Ready()) { BusyOpens = 3 };
        var c = new ReadCounters();
        var notes = new List<string>();
        Assert.True(ClipboardReadLoop.TryOpenPatient(a, 3000, notes.Add, c));
        Assert.Equal([10, 20, 40], a.Sleeps);
        Assert.Equal(3, c.OpenRetries);
        Assert.Equal(1, c.BusyWaits);
        Assert.Equal("clipboard was held by OtherManager.exe; opened after 70 ms (3 open retries)", Assert.Single(notes));
        a.Close();
    }

    [Fact]
    public void Contention_PatientOpen_GivesUpAfterTheBudget()
    {
        var a = new FakeAccess(_ => Ready()) { AlwaysBusy = true };
        var c = new ReadCounters();
        var notes = new List<string>();
        Assert.False(ClipboardReadLoop.TryOpenPatient(a, 300, notes.Add, c));
        Assert.Equal([10, 20, 40, 80, 100, 100], a.Sleeps);
        Assert.Equal(1, c.BusyGiveUps);
        Assert.StartsWith("clipboard still held by OtherManager.exe after 350 ms (6 open retries)", Assert.Single(notes));
    }

    [Fact]
    public void Contention_QuickOpen_TriesTwelveTimes()
    {
        var a = new FakeAccess(_ => Ready()) { AlwaysBusy = true };
        Assert.False(ClipboardReadLoop.TryOpen(a));
        Assert.Equal(12, a.Opens);
        Assert.Equal(4 * 10 + 8 * 40, a.Sleeps.Sum());
        Assert.Null(ClipboardReadLoop.Read(a, new ClipboardReadOptions(), patient: false, 3000));
    }

    [Fact]
    public void Contention_DelayedRendering_IsRetried_UntilComplete()
    {
        var a = new FakeAccess(n => n < 2 ? NotRendered() : Ready());
        var c = new ReadCounters();
        var notes = new List<string>();
        var snap = ClipboardReadLoop.Read(a, new ClipboardReadOptions { Note = notes.Add }, patient: true, 3000, c)!;
        Assert.Equal(Text, snap.Text);
        Assert.Equal(3, snap.ReadAttempts);
        Assert.Equal([150, 300], a.Sleeps);
        Assert.Equal(2, c.ContentRetries);
        Assert.Equal(0, c.GaveUp);
        Assert.StartsWith("retry 1/4 in 150 ms:", notes[0]);
        Assert.Equal(a.Opens, a.Closes);
        Assert.False(a.IsOpen);
    }

    [Fact]
    public void Contention_GivesUpAfterFiveReads_KeepingWhatWasRead()
    {
        var a = new FakeAccess(_ => NotRendered().Add(ClipboardFormatIds.CF_HDROP, null));
        var c = new ReadCounters();
        var notes = new List<string>();
        var snap = ClipboardReadLoop.Read(a, new ClipboardReadOptions { Note = notes.Add }, patient: true, 3000, c)!;
        Assert.Equal(5, snap.ReadAttempts);
        Assert.Equal([150, 300, 600, 1200], a.Sleeps);
        Assert.Equal(1, c.GaveUp);
        Assert.Contains(notes, n => n.StartsWith("gave up waiting after 5 reads", StringComparison.Ordinal));
        Assert.False(a.IsOpen);
    }

    [Fact]
    public void Contention_ClipboardChangedWhileWaiting_ReadsTheNewerContent()
    {
        FakeAccess? a = null;
        a = new FakeAccess(n => { if (n == 0) return NotRendered(); return new FakeClipboard().Text("newer"); });
        var c = new ReadCounters();
        var notes = new List<string>();
        var o = new ClipboardReadOptions { Note = s => { notes.Add(s); if (s.StartsWith("retry ", StringComparison.Ordinal)) a!.Seq++; } };
        var snap = ClipboardReadLoop.Read(a, o, patient: true, 3000, c)!;
        Assert.Equal("newer", snap.Text);
        Assert.Equal(2u, snap.Sequence);
        Assert.Equal(1, c.ChangedWhileWaiting);
        Assert.Contains("the clipboard changed while waiting: reading the newer content", notes);
    }

    [Fact]
    public void Contention_OwnWrite_IsNeverRetried()
    {
        var own = FakeClipboard.FromPlan(new PastePayload { Text = Text });
        own.Handle(ClipboardFormatIds.CF_HDROP);                                         // even with a not-yet-rendered format listed
        var a = new FakeAccess(_ => own);
        var snap = ClipboardReadLoop.Read(a, new ClipboardReadOptions(), patient: true, 3000)!;
        Assert.Equal("own write", snap.IgnoreReason);
        Assert.Equal(1, a.Reads);
        Assert.Empty(a.Sleeps);
    }

    [Fact]
    public void Contention_CannotReopenForTheRetry_KeepsTheFirstRead()
    {
        var a = new FakeAccess(_ => NotRendered().Text("partial"));
        var notes = new List<string>();
        var c = new ReadCounters();
        // Opens: 1 = first read; afterwards every open fails (another app grabbed the clipboard for good).
        var access = new BusyAfterFirst(a);
        var snap = ClipboardReadLoop.Read(access, new ClipboardReadOptions { Note = notes.Add }, patient: true, 200, c)!;
        Assert.NotNull(snap);
        Assert.Equal(1, snap.ReadAttempts);
        Assert.Contains("could not reopen the clipboard for the retry: keeping what was read", notes);
        Assert.Equal(1, c.BusyGiveUps);
    }

    private sealed class BusyAfterFirst(FakeAccess inner) : IClipboardAccess
    {
        private int _opens;
        public bool TryOpen() => ++_opens == 1 && inner.TryOpen();
        public void Close() => inner.Close();
        public uint SequenceNumber() => inner.SequenceNumber();
        public string Holder() => inner.Holder();
        public void Sleep(int ms) => inner.Sleep(ms);
        public long NowMs => inner.NowMs;
        public ClipboardSnapshot ReadOpen(ClipboardReadOptions o) => inner.ReadOpen(o);
    }

    [Fact]
    public void Contention_NonPatientRead_IsASingleRead()
    {
        var a = new FakeAccess(_ => NotRendered());
        var snap = ClipboardReadLoop.Read(a, new ClipboardReadOptions(), patient: false, 3000)!;
        Assert.Equal(1, snap.ReadAttempts);
        Assert.Empty(a.Sleeps);
    }

    [Fact]
    public void Contention_LazyCustomFormat_NotRenderedYet_DoesNotBlockTheRead()
    {
        // A registered app format that is listed but never rendered: kept out, the text is recorded without retries.
        var a = new FakeAccess(_ => Ready().Add("Lazy App Format", null));
        var snap = ClipboardReadLoop.Read(a, new ClipboardReadOptions { KeepAllFormats = true }, patient: true, 3000)!;
        Assert.Equal(Text, snap.Text);
        Assert.Empty(snap.CustomFormats);
        Assert.Equal(1, snap.ReadAttempts);
    }
}
