using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Sqlite
{
    /// <summary>
    /// The journal on one plugin-owned SQLite file through Microsoft.Data.Sqlite (Phase J2): WAL (set once, it persists in the
    /// file), synchronous=FULL on every connection (each committed step is durable when it happens: the hosts give no
    /// reliable shutdown), BEGIN IMMEDIATE (one writer at a time, no upgrade deadlocks), a busy timeout, and $N parameters.
    /// </summary>
    public sealed class SqliteJournal : ISqlDatabase
    {
        private readonly string _cs;

        /// <param name="path">The journal file (created with its folder when missing).</param>
        /// <param name="busyTimeoutSeconds">How long a writer waits for another (the tests use a short one, so a nested write fails fast).</param>
        public SqliteJournal(string path, int busyTimeoutSeconds = 5)
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            _cs = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = busyTimeoutSeconds }.ToString();
            using (var c = new SqliteConnection(_cs))
            {
                c.Open();
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "PRAGMA journal_mode=WAL;";
                    cmd.ExecuteNonQuery();
                }
            }
        }

        public ISqlTransaction Begin() => new Tx(_cs);

        private sealed class Tx : ISqlTransaction
        {
            private readonly SqliteConnection _conn;
            private readonly SqliteTransaction _tx;

            public Tx(string cs)
            {
                _conn = new SqliteConnection(cs);
                try
                {
                    _conn.Open();
                    using (var cmd = _conn.CreateCommand())
                    {
                        cmd.CommandText = "PRAGMA synchronous=FULL;";
                        cmd.ExecuteNonQuery();
                    }
                    _tx = _conn.BeginTransaction(deferred: false);
                }
                catch
                {
                    _conn.Dispose();
                    throw;
                }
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
                using (var cmd = Command(sql, args))
                {
                    return cmd.ExecuteNonQuery();
                }
            }

            public IReadOnlyList<SqlRow> Query(string sql, params object?[] args)
            {
                using (var cmd = Command(sql, args))
                using (var r = cmd.ExecuteReader())
                {
                    var rows = new List<SqlRow>();
                    while (r.Read())
                    {
                        var values = new object?[r.FieldCount];
                        r.GetValues(values!);
                        rows.Add(new SqlRow(values));
                    }
                    return rows;
                }
            }

            public void Commit() => _tx.Commit();

            public void Dispose()
            {
                _tx.Dispose();
                _conn.Dispose();
            }
        }
    }
}
