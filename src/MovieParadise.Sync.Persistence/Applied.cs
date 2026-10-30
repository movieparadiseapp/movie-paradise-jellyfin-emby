using System;
using System.Collections.Generic;
using System.Linq;

namespace MovieParadise.Sync.Persistence
{
    /// <summary>
    /// Titles whose replica state changed since the applier last looked (C4b v2, section 1): marked in the fold's own
    /// transaction, taken in order, cleared once applied.
    /// </summary>
    public static class ApplyDirty
    {
        /// <summary>Marks a title dirty and due now (an MP change or a server event wakes a waiting title early).</summary>
        public static void Mark(ISqlTransaction tx, Scope s, long mediaId, DateTimeOffset now) =>
            tx.Execute(@"INSERT INTO apply_dirty (server_user, account, media_id, marked_at, due_at) VALUES ($1, $2, $3, $4, 0)
                ON CONFLICT (server_user, account, media_id) DO UPDATE SET marked_at = excluded.marked_at, due_at = 0",
                s.ServerUser, s.Account, mediaId, Time.ToMs(now));

        /// <summary>
        /// The oldest dirty titles that are due, with when each was marked (a later mark means the title changed again): a
        /// title waiting for its retry time is skipped, so titles that keep waiting never starve one behind them (r72).
        /// </summary>
        public static IReadOnlyList<(long MediaId, DateTimeOffset MarkedAt)> Next(ISqlTransaction tx, Scope s, DateTimeOffset now, int limit)
        {
            var list = new List<(long, DateTimeOffset)>();
            foreach (var r in tx.Query(@"SELECT media_id, marked_at FROM apply_dirty WHERE server_user = $1 AND account = $2 AND due_at <= $3
                ORDER BY marked_at, media_id LIMIT $4", s.ServerUser, s.Account, Time.ToMs(now), (long)limit))
            {
                list.Add((r.Long(0)!.Value, Time.FromMs(r.Long(1)!.Value)));
            }
            return list;
        }

        /// <summary>
        /// Keeps a title applied as of <paramref name="markedAt"/> waiting until <paramref name="due"/> (durable, across
        /// restarts); a mark made since keeps it due now.
        /// </summary>
        public static void Defer(ISqlTransaction tx, Scope s, long mediaId, DateTimeOffset markedAt, DateTimeOffset due) =>
            tx.Execute("UPDATE apply_dirty SET due_at = $5 WHERE server_user = $1 AND account = $2 AND media_id = $3 AND marked_at <= $4",
                s.ServerUser, s.Account, mediaId, Time.ToMs(markedAt), Time.ToMs(due));

        /// <summary>
        /// When the applier should run again: now when a title is already due (one a batch did not reach, or one marked during
        /// the pass), else the earliest retry time of a waiting title; null when nothing is dirty (r79).
        /// </summary>
        public static DateTimeOffset? EarliestDue(ISqlTransaction tx, Scope s, DateTimeOffset now)
        {
            var rows = tx.Query("SELECT MIN(due_at) FROM apply_dirty WHERE server_user = $1 AND account = $2", s.ServerUser, s.Account);
            if (rows.Count == 0 || rows[0].IsNull(0))
            {
                return null;
            }
            var due = Time.FromMs(rows[0].Long(0)!.Value);
            return due < now ? now : due;
        }

        /// <summary>Clears a title applied as of <paramref name="markedAt"/>: a mark made since keeps it dirty.</summary>
        public static bool Clear(ISqlTransaction tx, Scope s, long mediaId, DateTimeOffset markedAt) =>
            tx.Execute("DELETE FROM apply_dirty WHERE server_user = $1 AND account = $2 AND media_id = $3 AND marked_at <= $4",
                s.ServerUser, s.Account, mediaId, Time.ToMs(markedAt)) == 1;
    }

    /// <summary>
    /// The reconciliation key each server item's pairs are under, per server user and account (r50). The key is named by the
    /// item's CURRENT user-data group (the item alone: "item:&lt;id&gt;"; an Emby group: "group:&lt;smallest member&gt;"), so a
    /// split gives each part its own key and a merge one key. When an item's key changes, the pairs of its previous key that
    /// were reconciled against the current target come with it (<see cref="Baselines.Inherit"/>): a group whose first
    /// member left, or a split part, keeps its history; another title's pairs never move.
    /// </summary>
    public static class ItemKeys
    {
        public static string? Get(ISqlTransaction tx, Scope s, string itemId)
        {
            var rows = tx.Query("SELECT key FROM item_keys WHERE server_user = $1 AND account = $2 AND item_id = $3", s.ServerUser, s.Account, itemId);
            return rows.Count == 0 ? null : rows[0].Text(0);
        }

        /// <summary>
        /// The key of a group (its members as the host reports them) for a target, recorded for every member; null while a
        /// member's key would change but an application finalizing into its previous key is still outstanding (r51: the change
        /// waits until recovery has settled that pair, so the new key inherits the settled pair, never the one before it).
        /// </summary>
        public static string? For(ISqlTransaction tx, Scope s, IReadOnlyCollection<string> group, string targetKey)
        {
            var members = group.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var key = members.Count > 1 ? "group:" + members[0] : "item:" + members[0];
            if (members.Select(m => Get(tx, s, m)).Any(previous => previous != null && previous != key && PendingApplications.UnderKey(tx, s, previous)))
            {
                return null;
            }
            foreach (var m in members)
            {
                var previous = Get(tx, s, m);
                if (previous != null && previous != key)
                {
                    Baselines.Inherit(tx, s, previous, key, targetKey);
                }
                tx.Execute(@"INSERT INTO item_keys (server_user, account, item_id, key) VALUES ($1, $2, $3, $4)
                    ON CONFLICT (server_user, account, item_id) DO UPDATE SET key = excluded.key", s.ServerUser, s.Account, m, key);
            }
            return key;
        }

        /// <summary>The items recorded under a key (a member re-keyed since is not; one removed from the server still is).</summary>
        public static IReadOnlyList<string> Members(ISqlTransaction tx, Scope s, string key)
        {
            var list = new List<string>();
            foreach (var r in tx.Query("SELECT item_id FROM item_keys WHERE server_user = $1 AND account = $2 AND key = $3 ORDER BY item_id",
                s.ServerUser, s.Account, key))
            {
                list.Add(r.Text(0)!);
            }
            return list;
        }
    }

    /// <summary>A server user's settings as stored (JSON; the engine reads them through its host profile, J1a #1).</summary>
    public static class UserSettingsRows
    {
        public static string? Get(ISqlTransaction tx, string serverUser)
        {
            var rows = tx.Query("SELECT json FROM user_settings WHERE server_user = $1", serverUser);
            return rows.Count == 0 ? null : rows[0].Text(0);
        }

        public static void Put(ISqlTransaction tx, string serverUser, string json, DateTimeOffset now) =>
            tx.Execute(@"INSERT INTO user_settings (server_user, json, updated_at) VALUES ($1, $2, $3)
                ON CONFLICT (server_user) DO UPDATE SET json = excluded.json, updated_at = excluded.updated_at", serverUser, json, Time.ToMs(now));
    }

    /// <summary>The daily sweep of the server application (r48): every replica title marked dirty once a day.</summary>
    public static class ApplySweep
    {
        public static DateTimeOffset? Last(ISqlTransaction tx, Scope s)
        {
            var rows = tx.Query("SELECT last_at FROM apply_sweep WHERE server_user = $1 AND account = $2", s.ServerUser, s.Account);
            return rows.Count == 0 ? (DateTimeOffset?)null : Time.FromMs(rows[0].Long(0)!.Value);
        }

        public static void Mark(ISqlTransaction tx, Scope s, DateTimeOffset now) =>
            tx.Execute(@"INSERT INTO apply_sweep (server_user, account, last_at) VALUES ($1, $2, $3)
                ON CONFLICT (server_user, account) DO UPDATE SET last_at = excluded.last_at", s.ServerUser, s.Account, Time.ToMs(now));
    }

    /// <summary>
    /// Our latest acknowledged export of a target's field (C4b v5): its value and the observed_at of the server
    /// observation it carried. A later MP value equal to it is that server edit coming back, not an independent MP edit.
    /// </summary>
    public static class TargetExports
    {
        /// <summary>Records our latest acknowledged export (valid again: it is the newest MP value we wrote).</summary>
        public static void Record(ISqlTransaction tx, Scope s, string targetKey, string field, string? value, DateTimeOffset sourceObservedAt, long ackTick) =>
            tx.Execute(@"INSERT INTO target_exports (server_user, account, target_key, field, value, source_observed_at, ack_tick, invalidated)
                VALUES ($1, $2, $3, $4, $5, $6, $7, 0)
                ON CONFLICT (server_user, account, target_key, field) DO UPDATE SET value = excluded.value,
                    source_observed_at = excluded.source_observed_at, ack_tick = excluded.ack_tick, invalidated = 0",
                s.ServerUser, s.Account, targetKey, field, value, Time.ToMs(sourceObservedAt), ackTick);

        /// <summary>The export while still valid (no authoritative MP state since showed another value), else not known.</summary>
        public static (bool Known, string? Value, DateTimeOffset SourceObservedAt) Get(ISqlTransaction tx, Scope s, string targetKey, string field)
        {
            var rows = tx.Query(@"SELECT value, source_observed_at FROM target_exports WHERE server_user = $1 AND account = $2 AND target_key = $3
                AND field = $4 AND invalidated = 0", s.ServerUser, s.Account, targetKey, field);
            return rows.Count == 0 ? (false, null, default) : (true, rows[0].Text(0), Time.FromMs(rows[0].Long(1)!.Value));
        }

        /// <summary>Every valid export of the scope: (target key, field, value, ack tick).</summary>
        public static IReadOnlyList<(string TargetKey, string Field, string? Value, long AckTick)> Valid(ISqlTransaction tx, Scope s)
        {
            var list = new List<(string, string, string?, long)>();
            foreach (var r in tx.Query("SELECT target_key, field, value, ack_tick FROM target_exports WHERE server_user = $1 AND account = $2 AND invalidated = 0",
                s.ServerUser, s.Account))
            {
                list.Add((r.Text(0)!, r.Text(1)!, r.Text(2), r.Long(3)!.Value));
            }
            return list;
        }

        /// <summary>A title's valid exports: (target key, field, value, ack tick).</summary>
        public static IReadOnlyList<(string TargetKey, string Field, string? Value, long AckTick)> OfTitle(ISqlTransaction tx, Scope s, long mediaId)
        {
            var list = new List<(string, string, string?, long)>();
            var title = "mp:" + mediaId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var r in tx.Query(@"SELECT target_key, field, value, ack_tick FROM target_exports WHERE server_user = $1 AND account = $2
                AND invalidated = 0 AND (target_key = $3 OR target_key LIKE $4)", s.ServerUser, s.Account, title, title + "/%"))
            {
                list.Add((r.Text(0)!, r.Text(1)!, r.Text(2), r.Long(3)!.Value));
            }
            return list;
        }

        /// <summary>
        /// Authoritative MP state showed another value since the export (C4b v6): an intervening MP change, so an equal value
        /// later is no longer our export coming back.
        /// </summary>
        public static void Invalidate(ISqlTransaction tx, Scope s, string targetKey, string field) =>
            tx.Execute("UPDATE target_exports SET invalidated = 1 WHERE server_user = $1 AND account = $2 AND target_key = $3 AND field = $4",
                s.ServerUser, s.Account, targetKey, field);
    }

    /// <summary>The server user's plugin-owned To Watch playlist (C4b v2, section 7).</summary>
    public sealed class PlaylistRecord
    {
        public string OwnerToken { get; set; } = "";
        public string? PlaylistId { get; set; }

        /// <summary>reserved, attempted (the host may have created it), ready, or review.</summary>
        public string State { get; set; } = "";

        /// <summary>The item ids last set (newline separated), to skip a write when nothing changed.</summary>
        public string? Contents { get; set; }

        /// <summary>Bumped by every staleness mark.</summary>
        public long StaleGen { get; set; }

        /// <summary>The staleness generation the last successful set covered (stale while below <see cref="StaleGen"/>).</summary>
        public long FreshGen { get; set; }

        public bool Stale => StaleGen > FreshGen;
    }

    /// <summary>
    /// The plugin-owned To Watch playlist per server user (C4b v7 section 7; Phase E design v11, E2 item 6). Its owner token is
    /// recorded first (reserved); the creation is journaled as attempted right before the host is asked to create it, because
    /// Emby persists a playlist before it can carry the token: an attempted creation that finds no playlist by its token cannot
    /// tell "never created" from "created untagged", so it goes to review and is never created a second time blind. Staleness
    /// is a generation: a mark bumps stale_gen; a refresh records the generation it read before calling the host and moves
    /// fresh_gen only to that, so a mark during the refresh keeps it owed.
    /// </summary>
    public static class Playlists
    {
        public const string Reserved = "reserved";
        public const string Attempted = "attempted";
        public const string Ready = "ready";
        public const string Review = "review";

        public static PlaylistRecord? Get(ISqlTransaction tx, string serverUser)
        {
            var rows = tx.Query("SELECT owner_token, playlist_id, state, contents, stale_gen, fresh_gen FROM playlists WHERE server_user = $1", serverUser);
            return rows.Count == 0 ? null : new PlaylistRecord
            {
                OwnerToken = rows[0].Text(0)!, PlaylistId = rows[0].Text(1), State = rows[0].Text(2)!, Contents = rows[0].Text(3),
                StaleGen = rows[0].Long(4)!.Value, FreshGen = rows[0].Long(5)!.Value,
            };
        }

        /// <summary>Records the token BEFORE anything is created (reserved: the host has not been asked yet).</summary>
        public static void Reserve(ISqlTransaction tx, string serverUser, string ownerToken, DateTimeOffset now) =>
            tx.Execute(@"INSERT INTO playlists (server_user, owner_token, playlist_id, state, contents, updated_at) VALUES ($1, $2, NULL, $3, NULL, $4)
                ON CONFLICT (server_user) DO NOTHING", serverUser, ownerToken, Reserved, Time.ToMs(now));

        /// <summary>reserved -> attempted, committed right before the host's creation call; false when no longer reserved.</summary>
        public static bool MarkAttempted(ISqlTransaction tx, string serverUser, DateTimeOffset now) =>
            tx.Execute("UPDATE playlists SET state = $2, updated_at = $3 WHERE server_user = $1 AND state = $4", serverUser, Attempted, Time.ToMs(now), Reserved) == 1;

        /// <summary>attempted -> reserved, only when the host refused BEFORE creating anything (P-6 withheld the call).</summary>
        public static void Unattempt(ISqlTransaction tx, string serverUser, DateTimeOffset now) =>
            tx.Execute("UPDATE playlists SET state = $2, updated_at = $3 WHERE server_user = $1 AND state = $4", serverUser, Reserved, Time.ToMs(now), Attempted);

        /// <summary>The playlist exists and carries the token: ready, with the contents and the staleness generation applied.</summary>
        public static void SetReady(ISqlTransaction tx, string serverUser, string playlistId, string? contents, long freshGen, DateTimeOffset now) =>
            tx.Execute(@"UPDATE playlists SET playlist_id = $2, state = $3, contents = $4, fresh_gen = MAX(fresh_gen, $5), updated_at = $6 WHERE server_user = $1",
                serverUser, playlistId, Ready, contents, freshGen, Time.ToMs(now));

        public static void SetContents(ISqlTransaction tx, string serverUser, string? contents, long freshGen, DateTimeOffset now) =>
            tx.Execute("UPDATE playlists SET contents = $2, fresh_gen = MAX(fresh_gen, $3), updated_at = $4 WHERE server_user = $1",
                serverUser, contents, freshGen, Time.ToMs(now));

        /// <summary>
        /// The server-side membership may have changed without an MP change (a new episode of a series on it, the daily sweep,
        /// a restart): the next pass sets the playlist again.
        /// </summary>
        public static void MarkStale(ISqlTransaction tx, string serverUser) =>
            tx.Execute("UPDATE playlists SET stale_gen = stale_gen + 1 WHERE server_user = $1", serverUser);

        public static void ToReview(ISqlTransaction tx, string serverUser, DateTimeOffset now) =>
            tx.Execute("UPDATE playlists SET state = $2, updated_at = $3 WHERE server_user = $1", serverUser, Review, Time.ToMs(now));

        /// <summary>The person's reset from review (after deleting any stray playlist): the next pass creates a new one.</summary>
        public static void Reset(ISqlTransaction tx, string serverUser) => tx.Execute("DELETE FROM playlists WHERE server_user = $1", serverUser);
    }
}
