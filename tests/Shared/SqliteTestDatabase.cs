using Microsoft.Data.Sqlite;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.TestSupport;

/// <summary>The session interface over Microsoft.Data.Sqlite (the Jellyfin host's driver), on a real file.</summary>
internal sealed class MsSqliteDatabase : ISqlDatabase
{
    private readonly string _cs;

    public MsSqliteDatabase(string path)
    {
        _cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 3 }.ToString(); // a nested write transaction fails fast
    }

    public ISqlTransaction Begin() => new Tx(_cs);

    private sealed class Tx : ISqlTransaction
    {
        private readonly SqliteConnection _conn;
        private readonly SqliteTransaction _tx;

        public Tx(string cs)
        {
            _conn = new SqliteConnection(cs);
            _conn.Open();
            _tx = _conn.BeginTransaction(deferred: false);
        }

        private SqliteCommand Command(string sql, object?[] args)
        {
            var cmd = _conn.CreateCommand();
            cmd.Transaction = _tx;
            cmd.CommandText = sql;
            for (var i = 0; i < args.Length; i++)
            {
                cmd.Parameters.AddWithValue("$" + (i + 1), args[i] ?? DBNull.Value);
            }
            return cmd;
        }

        public int Execute(string sql, params object?[] args)
        {
            using var cmd = Command(sql, args);
            return cmd.ExecuteNonQuery();
        }

        public IReadOnlyList<SqlRow> Query(string sql, params object?[] args)
        {
            using var cmd = Command(sql, args);
            using var r = cmd.ExecuteReader();
            var rows = new List<SqlRow>();
            while (r.Read())
            {
                var values = new object?[r.FieldCount];
                r.GetValues(values!);
                rows.Add(new SqlRow(values));
            }
            return rows;
        }

        public void Commit() => _tx.Commit();

        public void Dispose()
        {
            _tx.Dispose();
            _conn.Dispose();
        }
    }
}

internal sealed class JournalFixture : IDisposable
{
    public readonly string Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mp-journal-" + Guid.NewGuid().ToString("N") + ".db");

    public MsSqliteDatabase Open()
    {
        var db = new MsSqliteDatabase(Path);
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
