using Microsoft.Data.Sqlite;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.Sqlite;

namespace MovieParadise.Sync.TestSupport;

/// <summary>A journal file per test through the adapter the Jellyfin host ships (J2), with a short busy timeout: a nested write fails fast.</summary>
internal sealed class JournalFixture : IDisposable
{
    public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mp-journal-" + Guid.NewGuid().ToString("N") + ".db");

    public SqliteJournal Open()
    {
        var db = new SqliteJournal(Path, busyTimeoutSeconds: 3);
        Schema.Migrate(db);
        return db;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { Path, Path + "-wal", Path + "-shm", Path + "-journal" })
        {
            if (File.Exists(f))
            {
                File.Delete(f);
            }
        }
    }
}
