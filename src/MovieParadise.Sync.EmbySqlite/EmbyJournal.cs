using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using MovieParadise.Sync.Persistence;
using SQLitePCL.pretty;

namespace MovieParadise.Sync.EmbySqlite
{
    /// <summary>
    /// The journal on one plugin-owned SQLite file through Emby's SQLitePCL.pretty (Phase E1): a connection per transaction
    /// (full mutex), WAL set once (it persists in the file), synchronous=FULL and a busy timeout on every connection,
    /// BEGIN IMMEDIATE, statements prepared per call with $N parameters bound BY NAME (a repeated or out-of-order $N binds
    /// once, correctly), and typed values: long, double, string (an empty string stays '', a NUL is refused: the wrapper's
    /// text is a C string), byte[] (an empty BLOB stays an empty BLOB), null.
    /// </summary>
    public sealed class EmbyJournal : ISqlDatabase
    {
        private readonly string _path;
        private readonly int _busyTimeoutMs;

        public EmbyJournal(string path, int busyTimeoutSeconds = 5)
        {
            _path = path;
            _busyTimeoutMs = busyTimeoutSeconds * 1000;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            using (var c = Open())
            {
                c.Execute("PRAGMA journal_mode=WAL");
            }
        }

        private SQLiteDatabaseConnection Open()
        {
            var c = SQLite3.Open(_path, ConnectionFlags.ReadWrite | ConnectionFlags.Create | ConnectionFlags.FullMutex, null, true);
            try
            {
                c.Execute("PRAGMA busy_timeout=" + _busyTimeoutMs.ToString(CultureInfo.InvariantCulture));
                c.Execute("PRAGMA synchronous=FULL");
                return c;
            }
            catch
            {
                c.Dispose();
                throw;
            }
        }

        public ISqlTransaction Begin()
        {
            var c = Open();
            try
            {
                c.BeginTransaction(TransactionMode.Immediate);
                return new Tx(c);
            }
            catch
            {
                c.Dispose();
                throw;
            }
        }

        private sealed class Tx : ISqlTransaction
        {
            private readonly SQLiteDatabaseConnection _conn;
            private bool _done;

            public Tx(SQLiteDatabaseConnection conn)
            {
                _conn = conn;
            }

            private IStatement Prepare(string sql, object?[] args)
            {
                // The wrapper binds an empty string as NULL (and has no other text bind): an empty string goes in as an empty
                // BLOB cast to TEXT, which is exactly ''.
                for (var i = 0; i < args.Length; i++)
                {
                    if (args[i] is string s && s.Length == 0)
                    {
                        sql = Regex.Replace(sql, @"\$" + (i + 1).ToString(CultureInfo.InvariantCulture) + @"(?!\d)", m => "CAST(" + m.Value + " AS TEXT)");
                    }
                }
                var st = _conn.PrepareStatement(sql);
                try
                {
                    for (var i = 0; i < args.Length; i++)
                    {
                        if (!st.BindParameters.TryGetValue("$" + (i + 1).ToString(CultureInfo.InvariantCulture), out var p))
                        {
                            continue; // an argument the statement does not name
                        }
                        Bind(p, args[i]);
                    }
                    return st;
                }
                catch
                {
                    st.Dispose();
                    throw;
                }
            }

            private static void Bind(IBindParameter p, object? v)
            {
                switch (v)
                {
                    case null:
                        p.BindNull();
                        break;
                    case string s when s.Length == 0:
                        p.BindZeroBlob(0); // read as '' through the CAST Prepare put around it
                        break;
                    case string s when s.IndexOf('\0') >= 0:
                        // The wrapper reads and writes text as C strings: a NUL would silently cut the value short.
                        throw new ArgumentException("a journal string cannot hold a NUL character on Emby's SQLite");
                    case string s:
                        p.Bind(s);
                        break;
                    case long l:
                        p.Bind(l);
                        break;
                    case int i:
                        p.Bind((long)i);
                        break;
                    case bool b:
                        p.Bind(b ? 1L : 0L);
                        break;
                    case double d:
                        p.Bind(d);
                        break;
                    case byte[] bytes:
                        if (bytes.Length == 0)
                        {
                            p.BindZeroBlob(0); // an empty BLOB, never null
                        }
                        else
                        {
                            p.Bind(bytes);
                        }
                        break;
                    default:
                        throw new ArgumentException("a journal parameter of an unsupported type: " + v.GetType().Name);
                }
            }

            public int Execute(string sql, params object?[] args)
            {
                try
                {
                    using (var st = Prepare(sql, args))
                    {
                        while (st.MoveNext())
                        {
                            // a statement that returns rows (RETURNING): stepped to the end
                        }
                    }
                    return _conn.Changes;
                }
                catch (SQLiteException e)
                {
                    throw EmbyJournalException.From(e, sql);
                }
            }

            public IReadOnlyList<SqlRow> Query(string sql, params object?[] args)
            {
                try
                {
                    return Rows(sql, args);
                }
                catch (SQLiteException e)
                {
                    throw EmbyJournalException.From(e, sql);
                }
            }

            private IReadOnlyList<SqlRow> Rows(string sql, object?[] args)
            {
                var rows = new List<SqlRow>();
                using (var st = Prepare(sql, args))
                {
                    var n = st.Columns.Count;
                    while (st.MoveNext())
                    {
                        var r = st.Current;
                        var values = new object?[n];
                        for (var i = 0; i < n; i++)
                        {
                            switch (r.GetSQLiteType(i))
                            {
                                case SQLiteType.Integer:
                                    values[i] = r.GetInt64(i);
                                    break;
                                case SQLiteType.Float:
                                    values[i] = r.GetDouble(i);
                                    break;
                                case SQLiteType.Text:
                                    values[i] = r.GetString(i);
                                    break;
                                case SQLiteType.Blob:
                                    values[i] = r.GetBlob(i).ToArray();
                                    break;
                                default:
                                    values[i] = null;
                                    break;
                            }
                        }
                        rows.Add(new SqlRow(values));
                    }
                }
                return rows;
            }

            public void Commit()
            {
                _conn.CommitTransaction();
                _done = true;
            }

            public void Dispose()
            {
                try
                {
                    if (!_done)
                    {
                        _conn.RollbackTransaction();
                    }
                }
                finally
                {
                    _done = true;
                    _conn.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// A SQLite failure in the Emby journal: SQLitePCL.pretty's own exception carries only the codes, so the message names
    /// them and the statement (its values are bound, never in the text).
    /// </summary>
    public sealed class EmbyJournalException : Exception
    {
        private EmbyJournalException(string message, Exception inner)
            : base(message, inner)
        {
        }

        public int ErrorCode { get; private set; }

        public int ExtendedErrorCode { get; private set; }

        internal static EmbyJournalException From(SQLiteException e, string sql) =>
            new EmbyJournalException("SQLite error " + (int)e.ErrorCode + " (extended " + (int)e.ExtendedErrorCode + ") in: " + sql, e)
            {
                ErrorCode = (int)e.ErrorCode, ExtendedErrorCode = (int)e.ExtendedErrorCode,
            };
    }
}
