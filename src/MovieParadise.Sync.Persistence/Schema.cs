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
            // 2: the sync loop (C4 design v3). The read-only feed replica with its coverage fence, field intake, the
            // server's provider-id index, the catalog's identity caches, acknowledged field writes and play links.
            @"
CREATE TABLE ticks (
    id              INTEGER PRIMARY KEY CHECK (id = 1),
    value           INTEGER NOT NULL
);
INSERT INTO ticks (id, value) VALUES (1, 0);
ALTER TABLE feed_state ADD COLUMN replica INTEGER NOT NULL DEFAULT 0;
ALTER TABLE feed_state ADD COLUMN building INTEGER;
ALTER TABLE feed_state ADD COLUMN traversal_tick INTEGER;
ALTER TABLE feed_state ADD COLUMN covered_tick INTEGER NOT NULL DEFAULT 0;
ALTER TABLE feed_pages ADD COLUMN replica INTEGER NOT NULL DEFAULT 0;
ALTER TABLE feed_pages ADD COLUMN traversal_tick INTEGER NOT NULL DEFAULT 0;
ALTER TABLE feed_pages ADD COLUMN caught_up INTEGER NOT NULL DEFAULT 0;
CREATE TABLE title_state (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    replica         INTEGER NOT NULL,
    entity_key      TEXT NOT NULL,
    media_id        INTEGER,
    media_type      TEXT,
    state           BLOB NOT NULL,
    seq             INTEGER NOT NULL,
    PRIMARY KEY (server_user, account, replica, entity_key)
);
CREATE TABLE title_ids (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    replica         INTEGER NOT NULL,
    provider        TEXT NOT NULL,
    value           TEXT NOT NULL,
    media_type      TEXT NOT NULL,
    media_id        INTEGER NOT NULL,
    PRIMARY KEY (server_user, account, replica, provider, value, media_type, media_id)
);
CREATE INDEX title_ids_by_media ON title_ids (server_user, account, replica, media_id);
CREATE TABLE observed_fields (
    server_user     TEXT NOT NULL,
    item_id         TEXT NOT NULL,
    field           TEXT NOT NULL,
    value           TEXT,
    provenance      TEXT NOT NULL,
    observed_at     INTEGER NOT NULL,
    PRIMARY KEY (server_user, item_id, field)
);
CREATE TABLE server_items (
    item_id         TEXT PRIMARY KEY,
    kind            TEXT NOT NULL,
    tmdb            TEXT,
    tvdb            TEXT,
    imdb            TEXT,
    series_item     TEXT,
    series_tmdb     TEXT,
    series_tvdb     TEXT,
    series_imdb     TEXT,
    season          INTEGER,
    number          INTEGER,
    number_end      INTEGER,
    last_seen       INTEGER NOT NULL
);
CREATE INDEX server_items_tmdb ON server_items (kind, tmdb);
CREATE INDEX server_items_tvdb ON server_items (kind, tvdb);
CREATE INDEX server_items_imdb ON server_items (kind, imdb);
CREATE INDEX server_items_series ON server_items (series_item);
CREATE TABLE title_lookup (
    ref             TEXT PRIMARY KEY,
    state           TEXT NOT NULL,
    mp_id           INTEGER,
    media_type      TEXT,
    ids             TEXT,
    checked_at      INTEGER NOT NULL
);
CREATE TABLE index_state (
    show_mp_id      INTEGER PRIMARY KEY,
    complete        INTEGER NOT NULL,
    stamp           TEXT,
    built_at        INTEGER NOT NULL
);
CREATE TABLE episode_index (
    show_mp_id      INTEGER NOT NULL,
    episode_mp_id   INTEGER NOT NULL,
    tvdb            TEXT,
    tmdb            TEXT,
    season          INTEGER,
    number          INTEGER,
    PRIMARY KEY (show_mp_id, episode_mp_id)
);
CREATE TABLE index_traversal (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    show_mp_id      INTEGER NOT NULL,
    epoch           INTEGER NOT NULL,
    cursor          TEXT NOT NULL,
    started_at      INTEGER NOT NULL,
    PRIMARY KEY (server_user, account, show_mp_id)
);
CREATE TABLE index_traversal_episodes (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    show_mp_id      INTEGER NOT NULL,
    episode_mp_id   INTEGER NOT NULL,
    tvdb            TEXT,
    tmdb            TEXT,
    season          INTEGER,
    number          INTEGER,
    PRIMARY KEY (server_user, account, show_mp_id, episode_mp_id)
);
CREATE TABLE baseline_state (
    server_user     TEXT PRIMARY KEY,
    completed_at    INTEGER NOT NULL
);
CREATE TABLE field_snapshots (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    item_key        TEXT NOT NULL,
    field           TEXT NOT NULL,
    mp_value        TEXT,
    server_value    TEXT,
    PRIMARY KEY (server_user, account, item_key, field)
);
CREATE TABLE field_acks (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    target          TEXT NOT NULL,
    field           TEXT NOT NULL,
    value           TEXT,
    ack_tick        INTEGER NOT NULL,
    PRIMARY KEY (server_user, account, target, field)
);
ALTER TABLE plays ADD COLUMN generation INTEGER NOT NULL DEFAULT 0;
ALTER TABLE plays ADD COLUMN multi INTEGER NOT NULL DEFAULT 0;
ALTER TABLE request_items ADD COLUMN cost INTEGER NOT NULL DEFAULT 1;
ALTER TABLE actions ADD COLUMN play_id TEXT;
ALTER TABLE actions ADD COLUMN target_key TEXT;
ALTER TABLE actions ADD COLUMN watch INTEGER NOT NULL DEFAULT 0;
CREATE INDEX actions_by_play ON actions (server_user, account, play_id);
CREATE INDEX actions_by_target ON actions (server_user, account, target_key, kind, state);
",
            // 3: the server application (C4b design v7) and the reconciliation rules it needed in both halves: one per-item
            // reconciliation store (pairs with ticks), observation identity, lost proposals, export provenance, pending
            // applications acknowledged then finalized, the dirty-title queue and its daily sweep, the To Watch playlist.
            @"
CREATE TABLE apply_dirty (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    media_id        INTEGER NOT NULL,
    marked_at       INTEGER NOT NULL,
    PRIMARY KEY (server_user, account, media_id)
);
CREATE TABLE playlists (
    server_user     TEXT PRIMARY KEY,
    owner_token     TEXT NOT NULL,
    playlist_id     TEXT,
    state           TEXT NOT NULL,
    contents        TEXT,
    updated_at      INTEGER NOT NULL
);
CREATE TABLE target_exports (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    target_key      TEXT NOT NULL,
    field           TEXT NOT NULL,
    value           TEXT,
    source_observed_at INTEGER NOT NULL,
    ack_tick        INTEGER NOT NULL,
    invalidated     INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (server_user, account, target_key, field)
);
ALTER TABLE pending_applications ADD COLUMN acknowledged_at INTEGER;
ALTER TABLE pending_applications ADD COLUMN created_tick INTEGER NOT NULL DEFAULT 0;
ALTER TABLE pending_applications ADD COLUMN item_key TEXT;
ALTER TABLE pending_applications ADD COLUMN mp_value TEXT;
ALTER TABLE pending_applications ADD COLUMN target_key TEXT;
ALTER TABLE observed_fields ADD COLUMN tick INTEGER NOT NULL DEFAULT 0;
ALTER TABLE field_baselines ADD COLUMN tick INTEGER NOT NULL DEFAULT 0;
ALTER TABLE field_baselines ADD COLUMN target_key TEXT;
ALTER TABLE actions ADD COLUMN baseline_key TEXT;
ALTER TABLE actions ADD COLUMN obs_tick INTEGER NOT NULL DEFAULT 0;
ALTER TABLE actions ADD COLUMN lost INTEGER NOT NULL DEFAULT 0;
CREATE TABLE item_keys (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    item_id         TEXT NOT NULL,
    key             TEXT NOT NULL,
    PRIMARY KEY (server_user, account, item_id)
);
CREATE INDEX item_keys_by_key ON item_keys (server_user, account, key);
CREATE TABLE apply_sweep (
    server_user     TEXT NOT NULL,
    account         INTEGER NOT NULL,
    last_at         INTEGER NOT NULL,
    PRIMARY KEY (server_user, account)
);
",
            // 4: Phase J1a: per-user settings, observed changes, durable action order, send state.
            @"
CREATE TABLE user_settings (
    server_user     TEXT PRIMARY KEY,
    json            TEXT NOT NULL,
    updated_at      INTEGER NOT NULL
);
ALTER TABLE observed_fields ADD COLUMN change_tick INTEGER NOT NULL DEFAULT 0;
ALTER TABLE observed_fields ADD COLUMN change_value TEXT;
ALTER TABLE actions ADD COLUMN seq INTEGER NOT NULL DEFAULT 0;
ALTER TABLE outbox ADD COLUMN dispatching INTEGER NOT NULL DEFAULT 0;
ALTER TABLE outbox ADD COLUMN unknown INTEGER NOT NULL DEFAULT 0;
CREATE INDEX observed_changes ON observed_fields (server_user, field, change_tick);
CREATE INDEX actions_watch_order ON actions (server_user, account, watch, seq);
",
            // 5: Phase J1b: durable link attempts and release obligations.
            @"
CREATE TABLE link_attempts (
    id              TEXT PRIMARY KEY,
    server_user     TEXT NOT NULL,
    phase           TEXT NOT NULL,
    account         INTEGER,
    family          INTEGER,
    access_token    TEXT,
    access_expires  INTEGER,
    refresh_token   TEXT,
    scope           TEXT,
    username        TEXT,
    failure         TEXT,
    created_at      INTEGER NOT NULL,
    updated_at      INTEGER NOT NULL
);
CREATE INDEX link_attempts_by_user ON link_attempts (server_user, phase);
CREATE TABLE release_obligations (
    id              TEXT PRIMARY KEY,
    server_user     TEXT NOT NULL,
    family          INTEGER,
    access_token    TEXT,
    refresh_token   TEXT,
    reason          TEXT NOT NULL,
    claim_released  INTEGER NOT NULL DEFAULT 0,
    attempts        INTEGER NOT NULL DEFAULT 0,
    next_at         INTEGER NOT NULL,
    created_at      INTEGER NOT NULL
);
CREATE INDEX release_obligations_by_user ON release_obligations (server_user, next_at);
",
            // 6: Phase E (design v11): a durable due time for the dirty-title queue (r72), the watched summary a played
            // application carries (E-b), and once-per-stop playback evidence with its owner account (E-a, r75-r78), seeded
            // from the plays this journal already has (a play whose stop was recorded is consumed).
            @"
ALTER TABLE apply_dirty ADD COLUMN due_at INTEGER NOT NULL DEFAULT 0;
CREATE INDEX apply_dirty_due ON apply_dirty (server_user, account, due_at, marked_at);
ALTER TABLE pending_applications ADD COLUMN summary_mp TEXT;
ALTER TABLE pending_applications ADD COLUMN summary_expected TEXT;
CREATE TABLE play_evidence (
    server_user     TEXT NOT NULL,
    session_id      TEXT NOT NULL,
    account         INTEGER NOT NULL,
    item_id         TEXT NOT NULL,
    started_at      INTEGER NOT NULL,
    evidence_tick   INTEGER,
    PRIMARY KEY (server_user, session_id)
);
CREATE INDEX play_evidence_ticks ON play_evidence (server_user, account, evidence_tick);
INSERT OR IGNORE INTO play_evidence (server_user, session_id, account, item_id, started_at, evidence_tick)
    SELECT server_user, session_id, account, item_id, created_at, CASE WHEN action_id IS NULL THEN NULL ELSE 0 END
    FROM plays ORDER BY created_at, rowid
",
            // 7: Phase E (design v11, E2 item 6): the To Watch playlist's creation is journaled as attempted right before the
            // host creates it (Emby persists a playlist before it can carry its owner token), and its server-side membership
            // has a staleness generation. A row of an earlier build in "creating" may have reached the host: attempted.
            @"
ALTER TABLE playlists ADD COLUMN stale_gen INTEGER NOT NULL DEFAULT 0;
ALTER TABLE playlists ADD COLUMN fresh_gen INTEGER NOT NULL DEFAULT 0;
UPDATE playlists SET state = 'attempted' WHERE state = 'creating'
",
        };

        public static int LatestVersion => Migrations.Length;

        /// <summary>Brings the database to <see cref="LatestVersion"/>.</summary>
        public static void Migrate(ISqlDatabase db) => Migrate(db, Migrations.Length);

        /// <summary>Brings the database to <paramref name="target"/> (tests: a journal of an earlier build).</summary>
        internal static void Migrate(ISqlDatabase db, int target)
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
                    if (current >= target)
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
