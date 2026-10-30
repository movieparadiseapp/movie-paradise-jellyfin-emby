using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Emby.Tests;

/// <summary>The adapter's own cases on Emby's SQLite (the Phase E gate).</summary>
public class EmbyJournalTests : IDisposable
{
    private readonly JournalFixture _f = new();

    public void Dispose() => _f.Dispose();

    private ISqlDatabase Db()
    {
        var db = _f.OpenUnmigrated();
        using var tx = db.Begin();
        tx.Execute("CREATE TABLE IF NOT EXISTS t (k TEXT PRIMARY KEY, a INTEGER, b REAL, c TEXT, d BLOB)");
        tx.Commit();
        return db;
    }

    [Fact]
    public void TheGateRunsOnTheImagesSqliteAndTheServersProvider()
    {
        // Never this machine's own libsqlite3 (a silent fallback would test another SQLite).
        using var tx = Db().Begin();
        Assert.Equal("3.49.2", tx.Query("SELECT sqlite_version()").Single().Text(0));
        Assert.Equal("SQLitePCLEx.SQLite3Provider_sqlite3", EmbyProvider.Name);
    }

    [Fact]
    public void ParametersBindByNameRepeatedAndOutOfOrder()
    {
        var db = Db();
        using (var tx = db.Begin())
        {
            Assert.Equal(1, tx.Execute("INSERT INTO t (k, a, b, c) VALUES ($2, $1, $3, $2)", 7L, "key", 1.5));
            var row = tx.Query("SELECT k, a, b, c FROM t WHERE k = $1 AND c = $1", "key").Single();
            Assert.Equal(("key", 7L, 1.5, "key"), (row.Text(0), row.Long(1)!.Value, double.Parse(row.Text(2)!, System.Globalization.CultureInfo.InvariantCulture), row.Text(3)));
            tx.Commit();
        }
    }

    [Fact]
    public void AnEmptyStringStaysEmptyTextNeverNull()
    {
        // Emby's wrapper binds "" as NULL; the adapter must store and match it as ''.
        var db = Db();
        using var tx = db.Begin();
        tx.Execute("INSERT INTO t (k, c) VALUES ($1, $1)", "");
        var row = tx.Query("SELECT c, typeof(c), typeof(k) FROM t WHERE k = $1 AND c = ''", "").Single();
        Assert.Equal(("", "text", "text"), (row.Text(0), row.Text(1), row.Text(2)));
        // $1 is rewritten, never the $10 or $11 beside it
        Assert.Equal(1, tx.Execute("UPDATE t SET c = $11 WHERE k = $1 AND $10 = 10", "", 2L, 3L, 4L, 5L, 6L, 7L, 8L, 9L, 10L, "eleven"));
        Assert.Equal("eleven", tx.Query("SELECT c FROM t WHERE k = ''").Single().Text(0));
        tx.Commit();
    }

    [Fact]
    public void ANulInAStringIsRefusedUnicodeRoundTrips()
    {
        var db = Db();
        using var tx = db.Begin();
        Assert.Throws<ArgumentException>(() => tx.Execute("INSERT INTO t (k) VALUES ($1)", "a\0b"));
        tx.Execute("INSERT INTO t (k, c) VALUES ('u', $1)", "çğü 😀 名前");
        Assert.Equal("çğü 😀 名前", tx.Query("SELECT c FROM t WHERE k = 'u'").Single().Text(0));
        tx.Commit();
    }

    [Fact]
    public void AffectedRowsAreCounted()
    {
        var db = Db();
        using var tx = db.Begin();
        tx.Execute("INSERT INTO t (k, a) VALUES ('x', 1)");
        tx.Execute("INSERT INTO t (k, a) VALUES ('y', 1)");
        Assert.Equal(2, tx.Execute("UPDATE t SET a = 2 WHERE a = $1", 1L));
        Assert.Equal(0, tx.Execute("UPDATE t SET a = 3 WHERE a = $1", 9L));
        Assert.Equal(1, tx.Execute("DELETE FROM t WHERE k = $1", "x"));
        tx.Commit();
    }

    [Fact]
    public void BlobsEmptyBlobsAndNullsRoundTrip()
    {
        var db = Db();
        using var tx = db.Begin();
        tx.Execute("INSERT INTO t (k, d) VALUES ('blob', $1)", new byte[] { 1, 2, 3 });
        tx.Execute("INSERT INTO t (k, d) VALUES ('empty', $1)", Array.Empty<byte>());
        tx.Execute("INSERT INTO t (k, d, c) VALUES ('null', $1, $2)", null, null);
        Assert.Equal(new byte[] { 1, 2, 3 }, tx.Query("SELECT d FROM t WHERE k = 'blob'").Single().Blob(0));
        var empty = tx.Query("SELECT d, typeof(d) FROM t WHERE k = 'empty'").Single();
        Assert.Equal(("blob", 0), (empty.Text(1), empty.Blob(0)!.Length));
        var nul = tx.Query("SELECT d, c, typeof(d) FROM t WHERE k = 'null'").Single();
        Assert.Equal(("null", true, true), (nul.Text(2), nul.IsNull(0), nul.IsNull(1)));
        tx.Commit();
    }

    [Fact]
    public void ADisposedTransactionRollsBack()
    {
        var db = Db();
        using (var tx = db.Begin())
        {
            tx.Execute("INSERT INTO t (k, a) VALUES ('gone', 1)");
        }
        using (var tx = db.Begin())
        {
            Assert.Empty(tx.Query("SELECT 1 FROM t WHERE k = 'gone'"));
            tx.Commit();
        }
    }

    [Fact]
    public void ABusyWriterTimesOutThenTheNextProceeds()
    {
        var db = Db();
        var first = db.Begin();
        first.Execute("INSERT INTO t (k, a) VALUES ('held', 1)");
        var started = DateTime.UtcNow;
        Assert.ThrowsAny<Exception>(() => db.Begin()); // BEGIN IMMEDIATE waits the busy timeout, then gives up
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(2));
        first.Commit();
        first.Dispose();
        using var second = db.Begin();
        Assert.Single(second.Query("SELECT 1 FROM t WHERE k = 'held'"));
        second.Commit();
    }
}
