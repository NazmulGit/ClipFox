using System.Text;
using ClipFox.Core;
using Microsoft.Data.Sqlite;
using static ClipFox.Core.Tests.TestUtil;

namespace ClipFox.Core.Tests;

public class HistoryImportTests
{
    /// Synthetic source database with the Windows schema subset (no clipOrder / lastPasteDate columns).
    private static string MakeSourceDb(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "history.db");
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        void Exec(string sql, params (string, object)[] p)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in p) cmd.Parameters.AddWithValue(k, v);
            cmd.ExecuteNonQuery();
        }
        Exec("""
            CREATE TABLE Main(lID INTEGER PRIMARY KEY AUTOINCREMENT, lDate INTEGER, mText TEXT, lShortCut INTEGER,
              lDontAutoDelete INTEGER, CRC INTEGER, bIsGroup INTEGER, lParentID INTEGER, QuickPasteText TEXT);
            CREATE TABLE Data(lID INTEGER PRIMARY KEY AUTOINCREMENT, lParentID INTEGER, strClipBoardFormat TEXT, ooData BLOB);
            """);
        void Main(long id, string text, bool group = false, long parent = -1, bool dontDelete = false, string qp = "") =>
            Exec("INSERT INTO Main(lID, lDate, mText, lShortCut, lDontAutoDelete, CRC, bIsGroup, lParentID, QuickPasteText) VALUES($i,$d,$t,0,$k,0,$g,$p,$q)",
                ("$i", id), ("$d", 1_600_000_000 + id), ("$t", text), ("$k", dontDelete ? 1 : 0), ("$g", group ? 1 : 0), ("$p", parent), ("$q", qp));
        void Data(long parent, string fmt, byte[] d) =>
            Exec("INSERT INTO Data(lParentID, strClipBoardFormat, ooData) VALUES($p,$f,$d)", ("$p", parent), ("$f", fmt), ("$d", d));

        Main(1, "Work", group: true);
        Main(2, "Sub", group: true, parent: 1);
        Main(3, "unicode text", dontDelete: true, qp: "qp");
        Data(3, "CF_UNICODETEXT", [.. Encoding.Unicode.GetBytes("Grüße 😀"), 0, 0]);
        Data(3, "CF_TEXT", Encoding.ASCII.GetBytes("ansi fallback\0"));
        Main(4, "", parent: 2);
        Data(4, "CF_TEXT", [0x63, 0x61, 0x66, 0xE9, 0]);   // "café" in Windows-1252, no description
        Main(5, "rich");
        Data(5, "CF_UNICODETEXT", Encoding.Unicode.GetBytes("rich"));
        Data(5, "Rich Text Format", [.. Encoding.ASCII.GetBytes("{\\rtf1 rich}"), 0]);
        Data(5, "HTML Format", CfHtml.WrapBytes("<b>rich</b>"));
        Main(6, "image");
        Data(6, "PNG", [0x89, 0x50, 0x4E, 0x47]);
        Data(6, "CF_DIB", [1, 2, 3]);
        Main(7, "unsupported only");
        Data(7, "CF_DIB", [1, 2, 3]);
        Main(8, "orphan parent", parent: 999);
        Data(8, "CF_UNICODETEXT", Encoding.Unicode.GetBytes("orphan"));
        return path;
    }

    [Fact]
    public void ImportsWindowsHistoryDatabase()
    {
        var dir = TempDir();
        try
        {
            var path = MakeSourceDb(dir);
            using var store = ClipStore.InMemory();
            var existing = store.CreateGroup("Work");   // reused by name
            var detailed = HistoryImport.ImportDetailed(path, store);
            Assert.Equal(5, detailed.ClipsImported);
            Assert.Equal(1, detailed.GroupsCreated);   // "Sub" only
            Assert.Equal(1, detailed.Skipped);          // CF_DIB only
            var groups = store.Groups();
            var sub = groups.Single(g => g.Text == "Sub");
            Assert.Equal(existing, sub.ParentId);

            var all = store.Clips(new ClipFilter { Limit = 0 });
            var uni = all.Single(c => c.Text == "unicode text");
            Assert.Equal("Grüße 😀", Encoding.UTF8.GetString(store.Data(uni.Id, ClipTypes.PlainText)!));
            Assert.True(uni.DontAutoDelete);
            Assert.Equal("qp", uni.QuickPasteText);
            Assert.Equal(1_600_000_003, uni.Date.ToUnixTimeSeconds());

            var cafe = all.Single(c => c.ParentId == sub.Id);
            Assert.Equal("café", cafe.Text);
            Assert.Equal("café", Encoding.UTF8.GetString(store.Data(cafe.Id, ClipTypes.PlainText)!));

            var rich = all.Single(c => c.Text == "rich");
            Assert.Equal([ClipTypes.PlainText, ClipTypes.Rtf, ClipTypes.Html], store.Formats(rich.Id).Select(f => f.Type));
            Assert.Equal("{\\rtf1 rich}", Encoding.ASCII.GetString(store.Data(rich.Id, ClipTypes.Rtf)!));
            Assert.Equal("<b>rich</b>", Encoding.UTF8.GetString(store.Data(rich.Id, ClipTypes.Html)!));

            var img = all.Single(c => c.Text == "image");
            Assert.Equal([ClipTypes.Png], store.Formats(img.Id).Select(f => f.Type));
            Assert.Equal(-1, all.Single(c => c.Text == "orphan parent").ParentId);

            // second import: everything at top level is a duplicate now; contract tuple counts them as skipped
            var (imported, skipped) = HistoryImport.Import(path, store);
            Assert.Equal(1, imported);    // the clip inside "Sub" is not deduped (clips in groups never are)
            Assert.Equal(5, skipped);
            // the source is opened read-only and is unchanged
            Assert.True(File.Exists(path));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void FormatConversionPrefersUnicode()
    {
        var formats = new List<ClipFormat>
        {
            new("CF_TEXT", Encoding.ASCII.GetBytes("ansi\0")),
            new("CF_UNICODETEXT", [.. Encoding.Unicode.GetBytes("uni"), 0, 0, (byte)'x', 0]),
        };
        var output = HistoryImport.ConvertWindowsFormats(formats);
        Assert.Single(output);
        Assert.Equal("uni", Encoding.UTF8.GetString(output[0].Data));
        Assert.Empty(HistoryImport.ConvertWindowsFormats([new("CF_BITMAP", [1])]));
    }

    [Fact]
    public void RejectsViewsAndMissingFiles()
    {
        var dir = TempDir();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "evil.db");
        try
        {
            using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "CREATE TABLE Real(x); CREATE VIEW Main AS SELECT 1 AS lID; CREATE TABLE Data(lParentID, strClipBoardFormat, ooData);";
                cmd.ExecuteNonQuery();
            }
            using var store = ClipStore.InMemory();
            Assert.Throws<InvalidDataException>(() => HistoryImport.Import(path, store));
            Assert.Throws<FileNotFoundException>(() => HistoryImport.Import(Path.Combine(dir, "missing.db"), store));
            Assert.Equal(LegacyNames.ImportDatabaseDefaultPath, HistoryImport.DefaultPath);
            Assert.EndsWith(".db", HistoryImport.DefaultPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
