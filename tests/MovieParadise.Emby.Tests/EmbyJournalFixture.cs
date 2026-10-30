using MovieParadise.Sync.EmbySqlite;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.TestSupport;

/// <summary>The linked contract and engine tests' journal, here through Emby's SQLite (the Phase E gate).</summary>
internal sealed class JournalFixture : IDisposable
{
    public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mp-emby-journal-" + Guid.NewGuid().ToString("N") + ".db");

    public EmbyJournal Open()
    {
        var db = OpenUnmigrated();
        Schema.Migrate(db);
        return db;
    }

    public EmbyJournal OpenUnmigrated() => new EmbyJournal(Path, busyTimeoutSeconds: 3);

    public void Dispose()
    {
        foreach (var f in new[] { Path, Path + "-wal", Path + "-shm", Path + "-journal" })
        {
            if (File.Exists(f))
            {
                File.Delete(f);
            }
        }
    }
}
