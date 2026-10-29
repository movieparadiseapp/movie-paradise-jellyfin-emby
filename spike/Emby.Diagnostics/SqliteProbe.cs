using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using SQLitePCL.pretty;

namespace MovieParadise.Spike.Emby
{
    [Route("/MovieParadiseSpike/Sqlite/{Step}", "POST")]
    [Authenticated]
    public sealed class SqliteRequest : IReturn<object>
    {
        public string Step { get; set; } = string.Empty;
    }

    /// <summary>Phase S follow-up: real transactions on a plugin-owned SQLite file through Emby's SQLitePCL.pretty.</summary>
    public sealed class SqliteProbeService : IService
    {
        static string DbPath() => Path.Combine(Plugin.Instance!.DataFolderPath, "spike.db");

        public object Post(SqliteRequest request)
        {
            Directory.CreateDirectory(Plugin.Instance!.DataFolderPath);
            using var db = SQLite3.Open(DbPath(), ConnectionFlags.ReadWrite | ConnectionFlags.Create | ConnectionFlags.FullMutex, null, true);
            db.Execute("PRAGMA journal_mode=WAL");
            db.Execute("PRAGMA synchronous=FULL");
            db.Execute("CREATE TABLE IF NOT EXISTS journal(id INTEGER PRIMARY KEY AUTOINCREMENT, grp TEXT NOT NULL, v TEXT NOT NULL)");
            switch (request.Step)
            {
                case "commit":
                    db.RunInTransaction(c =>
                    {
                        c.Execute("INSERT INTO journal(grp, v) VALUES ('g1', 'a')");
                        c.Execute("INSERT INTO journal(grp, v) VALUES ('g1', 'b')");
                    }, TransactionMode.Immediate);
                    break;
                case "rollback":
                    db.BeginTransaction(TransactionMode.Immediate);
                    db.Execute("INSERT INTO journal(grp, v) VALUES ('g2', 'c')");
                    db.RollbackTransaction();
                    break;
                case "hold":
                    db.BeginTransaction(TransactionMode.Immediate);
                    db.Execute("INSERT INTO journal(grp, v) VALUES ('g3', 'd')");
                    Thread.Sleep(TimeSpan.FromSeconds(120));
                    db.CommitTransaction();
                    break;
                case "commitkill":
                    db.RunInTransaction(c => c.Execute("INSERT INTO journal(grp, v) VALUES ('g4', 'e')"), TransactionMode.Immediate);
                    break;
            }
            var rows = new List<string>();
            using (var st = db.PrepareStatement("SELECT grp, v FROM journal ORDER BY id"))
            {
                while (st.MoveNext())
                {
                    rows.Add(st.Current.GetString(0) + ":" + st.Current.GetString(1));
                }
            }
            return new { step = request.Step, rows, assembly = typeof(SQLite3).Assembly.GetName().ToString() };
        }
    }
}
