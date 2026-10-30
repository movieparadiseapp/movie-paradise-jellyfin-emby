using System;
using System.Collections.Generic;

namespace MovieParadise.Sync.Persistence
{
    /// <summary>
    /// The journal's schema, applied in order, each migration in its own transaction with the version bump. A
    /// database newer than this build refuses to open (a downgraded plugin must not write a schema it does not
    /// know). Times are Unix milliseconds (UTC).
    /// </summary>
    public static class Schema
    {
        private static readonly string[] Migrations =
        {
            // 1: the journal (the plan's C rules: "Journal (one transaction per step)"). Every account-specific row
            // carries the Movie Paradise account it belongs to; a link to another account fences the old rows
            // (LinkTransition). item_classification is the server's own durable baseline, account-independent.
            @"
CREATE TABLE connections (
    server_user     TEXT PRIMARY KEY,
    account         INTEGER NOT NULL,
    family          INTEGER NOT NULL DEFAULT 0,
    generation      INTEGER NOT NULL,
    state           TEXT NOT NULL,
    access_token    TEXT NOT NULL,
    access_expires  INTEGER NOT NULL,
    refresh_token   TEXT NOT NULL,
    scope           TEXT NOT NULL,
    username        TEXT NOT NULL
);
CREATE TABLE item_classification (
    server_user     TEXT NOT NULL,
    item_id         TEXT NOT NULL,
    class           TEXT NOT NULL,
    recorded_at     INTEGER NOT NULL,
    PRIMARY KEY (server_user, item_id)
);
CREATE TABLE actions (
    id              TEXT PRIMARY KEY,
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    kind            TEXT NOT NULL,
    item_id         TEXT NOT NULL,
    observed_at     INTEGER NOT NULL,
    payload         TEXT NOT NULL,
    provenance      TEXT NOT NULL,
    state           TEXT NOT NULL,
    mp_ref          TEXT,
    episode_ref     TEXT,
    mapping_gen     INTEGER,
    created_at      INTEGER NOT NULL,
    updated_at      INTEGER NOT NULL
);
CREATE INDEX actions_open ON actions (server_user, account, state, created_at);
CREATE TABLE outbox (
    id              TEXT PRIMARY KEY,
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    generation      INTEGER NOT NULL,
    kind            TEXT NOT NULL,
    method          TEXT NOT NULL,
    path            TEXT NOT NULL,
    body            BLOB NOT NULL,
    idem_key        TEXT NOT NULL UNIQUE,
    item_cost       INTEGER NOT NULL,
    created_at      INTEGER NOT NULL,
    attempts        INTEGER NOT NULL DEFAULT 0,
    next_attempt_at INTEGER NOT NULL,
    state           TEXT NOT NULL,
    last_outcome    TEXT
);
CREATE INDEX outbox_due ON outbox (server_user, account, state, next_attempt_at);
CREATE TABLE request_items (
    request_id      TEXT NOT NULL,
    item_index      INTEGER NOT NULL,
    action_id       TEXT NOT NULL UNIQUE,
    status          TEXT,
    reason          TEXT,
    final           INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (request_id, item_index)
);
CREATE TABLE plays (
    id              TEXT PRIMARY KEY,
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    item_id         TEXT NOT NULL,
    session_id      TEXT NOT NULL,
    route           TEXT NOT NULL,
    state           TEXT NOT NULL,
    action_id       TEXT,
    request_id      TEXT,
    created_at      INTEGER NOT NULL,
    updated_at      INTEGER NOT NULL,
    UNIQUE (server_user, account, session_id)
);
CREATE TABLE field_baselines (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    item_key        TEXT NOT NULL,
    field           TEXT NOT NULL,
    mp_value        TEXT,
    server_value    TEXT,
    PRIMARY KEY (server_user, account, item_key, field)
);
CREATE TABLE mappings (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    server_item_id  TEXT NOT NULL,
    mp_ref          TEXT,
    episode_ref     TEXT,
    generation      INTEGER NOT NULL,
    state           TEXT NOT NULL,
    updated_at      INTEGER NOT NULL,
    PRIMARY KEY (server_user, account, server_item_id)
);
CREATE TABLE conflicts (
    id              TEXT PRIMARY KEY,
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    item_key        TEXT NOT NULL,
    kind            TEXT NOT NULL,
    detail          TEXT NOT NULL,
    created_at      INTEGER NOT NULL,
    resolved_at     INTEGER
);
CREATE INDEX conflicts_open ON conflicts (server_user, account, resolved_at);
CREATE TABLE feed_state (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    epoch           TEXT,
    received_cursor TEXT,
    caught_up       INTEGER NOT NULL DEFAULT 0,
    bootstrapped    INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (server_user, account)
);
CREATE TABLE feed_pages (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    seq             INTEGER NOT NULL,
    cursor_after    TEXT NOT NULL,
    body            BLOB NOT NULL,
    applied         INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (server_user, account, seq)
);
CREATE TABLE pending_applications (
    id              TEXT PRIMARY KEY,
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    item_id         TEXT NOT NULL,
    field           TEXT NOT NULL,
    preimage        TEXT,
    expected        TEXT,
    created_at      INTEGER NOT NULL
);
CREATE INDEX pending_by_item ON pending_applications (server_user, account, item_id, field);
",
        };

        public static int LatestVersion => Migrations.Length;

        /// <summary>Brings the database to <see cref="LatestVersion"/>.</summary>
        public static void Migrate(ISqlDatabase db)
        {
            using (var tx = db.Begin())
            {
                tx.Execute("CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL)");
                if (tx.Query("SELECT version FROM schema_version").Count == 0)
                {
                    tx.Execute("INSERT INTO schema_version (version) VALUES (0)");
                }
                tx.Commit();
            }
            while (true)
            {
                using (var tx = db.Begin())
                {
                    var current = (int)tx.Query("SELECT version FROM schema_version")[0].Long(0)!.Value;
                    if (current > Migrations.Length)
                    {
                        throw new InvalidOperationException(
                            $"the plugin's database is at version {current}, newer than this plugin ({Migrations.Length}): install the newer plugin again");
                    }
                    if (current == Migrations.Length)
                    {
                        return;
                    }
                    foreach (var statement in Split(Migrations[current]))
                    {
                        tx.Execute(statement);
                    }
                    tx.Execute("UPDATE schema_version SET version = $1", (long)(current + 1));
                    tx.Commit();
                }
            }
        }

        private static IEnumerable<string> Split(string script)
        {
            foreach (var part in script.Split(';'))
            {
                var s = part.Trim();
                if (s.Length > 0)
                {
                    yield return s;
                }
            }
        }
    }
}
