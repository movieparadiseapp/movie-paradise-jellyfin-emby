using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;

namespace MovieParadise.Spike.Jellyfin;

/// <summary>Phase S follow-up: real transactions on a plugin-owned SQLite file through the host's Microsoft.Data.Sqlite.</summary>
[ApiController]
[Route("MovieParadiseSpike/Sqlite")]
[Authorize]
public sealed class SqliteProbeController : ControllerBase
{
    static string DbPath() => Path.Combine(Plugin.Instance!.DataFolderPath, "spike.db");

    static SqliteConnection Open()
    {
        Directory.CreateDirectory(Plugin.Instance!.DataFolderPath);
        var c = new SqliteConnection("Data Source=" + DbPath());
        c.Open();
        Exec(c, null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL;" +
            "CREATE TABLE IF NOT EXISTS journal(id INTEGER PRIMARY KEY AUTOINCREMENT, grp TEXT NOT NULL, v TEXT NOT NULL);");
        return c;
    }

    static void Exec(SqliteConnection c, SqliteTransaction? tx, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [HttpPost("{step}")]
    public ActionResult<object> Run([FromRoute] string step)
    {
        using var c = Open();
        switch (step)
        {
            case "commit":
                using (var tx = c.BeginTransaction())
                {
                    Exec(c, tx, "INSERT INTO journal(grp, v) VALUES ('g1', 'a'); INSERT INTO journal(grp, v) VALUES ('g1', 'b');");
                    tx.Commit();
                }
                break;
            case "rollback":
                using (var tx = c.BeginTransaction())
                {
                    Exec(c, tx, "INSERT INTO journal(grp, v) VALUES ('g2', 'c');");
                    tx.Rollback();
                }
                break;
            case "hold":
                using (var tx = c.BeginTransaction())
                {
                    Exec(c, tx, "INSERT INTO journal(grp, v) VALUES ('g3', 'd');");
                    Thread.Sleep(TimeSpan.FromSeconds(120));
                    tx.Commit();
                }
                break;
            case "commitkill":
                using (var tx = c.BeginTransaction())
                {
                    Exec(c, tx, "INSERT INTO journal(grp, v) VALUES ('g4', 'e');");
                    tx.Commit();
                }
                break;
        }
        var rows = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT grp, v FROM journal ORDER BY id";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                rows.Add(r.GetString(0) + ":" + r.GetString(1));
            }
        }
        return new { step, rows, sqliteVersion = c.ServerVersion, assembly = typeof(SqliteConnection).Assembly.GetName().ToString() };
    }
}
