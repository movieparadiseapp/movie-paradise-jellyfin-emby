using System;
using System.Collections.Generic;
using System.Text;
using MovieParadise.Sync.Api;

namespace MovieParadise.Sync.Persistence
{
    /// <summary>The journal's monotonic counter: orders acknowledgements against feed traversals (the coverage fence).</summary>
    public static class Ticks
    {
        public static long Next(ISqlTransaction tx)
        {
            tx.Execute("UPDATE ticks SET value = value + 1 WHERE id = 1");
            return tx.Query("SELECT value FROM ticks WHERE id = 1")[0].Long(0)!.Value;
        }
    }

    /// <summary>One title as the replica holds it: the feed's complete state for it, and its media object's type.</summary>
    public sealed class ReplicaTitle
    {
        public ReplicaTitle(long mediaId, string? mediaType, byte[] state, long seq)
        {
            MediaId = mediaId;
            MediaType = mediaType;
            State = state;
            Seq = seq;
        }

        public long MediaId { get; }

        /// <summary>movie or show; null when the feed carried no media object (the catalog row is gone).</summary>
        public string? MediaType { get; }

        /// <summary>The title's state JSON exactly as the feed served it.</summary>
        public byte[] State { get; }

        public long Seq { get; }
    }

    /// <summary>
    /// The read-only copy of the account's data, folded from the change feed (C4 design v3, step 2), per account.
    /// Titles only (lists and list items are not used). A replica is usable once its bootstrap ended caught up; until
    /// then (and while a rebuild after a 410 fills the next one) reads see the last complete replica, or nothing.
    /// It also keeps the coverage fence: a traversal (the pages from one stored cursor until caught_up) takes a tick
    /// BEFORE its first page request, and folding its caught-up page sets covered_tick to that tick. The API's
    /// caught_up means the newest published change was reached AND nothing waits for publication, so every write
    /// acknowledged before that tick is in the replica (or a later state of the same title is): acknowledged field
    /// writes older than the fence are dropped then.
    /// </summary>
    public static class Replica
    {
        /// <summary>The usable replica (0 = none yet) and the one a bootstrap is filling (null = none).</summary>
        public static (long Current, long? Building) Generations(ISqlTransaction tx, Scope s)
        {
            var rows = tx.Query("SELECT replica, building FROM feed_state WHERE server_user = $1 AND account = $2", s.ServerUser, s.Account);
            return rows.Count == 0 ? (0L, (long?)null) : (rows[0].Long(0)!.Value, rows[0].Long(1));
        }

        /// <summary>
        /// The traversal the next page request belongs to. A traversal still open (its last received page was not
        /// caught up, or no page was received for it yet) keeps its tick; otherwise a new tick is taken. The caller
        /// COMMITS this before sending the request.
        /// </summary>
        public static long BeginTraversal(ISqlTransaction tx, Scope s)
        {
            var rows = tx.Query("SELECT traversal_tick, caught_up FROM feed_state WHERE server_user = $1 AND account = $2", s.ServerUser, s.Account);
            if (rows.Count == 1 && rows[0].Long(0) != null && rows[0].Long(1) == 0)
            {
                return rows[0].Long(0)!.Value;
            }
            var tick = Ticks.Next(tx);
            tx.Execute(@"INSERT INTO feed_state (server_user, account, traversal_tick, caught_up) VALUES ($1, $2, $3, 0)
                ON CONFLICT (server_user, account) DO UPDATE SET traversal_tick = excluded.traversal_tick, caught_up = 0",
                s.ServerUser, s.Account, tick);
            return tick;
        }

        /// <summary>
        /// Starts a bootstrap into a NEW replica: the first one, or after a 410 (the cursor is gone). The current
        /// replica keeps serving until the new one is complete; pages of the old cursor not yet folded are dropped
        /// (the bootstrap carries everything again).
        /// </summary>
        public static long StartBootstrap(ISqlTransaction tx, Scope s)
        {
            var (current, building) = Generations(tx, s);
            var next = Math.Max(current, building ?? 0) + 1;
            tx.Execute(@"INSERT INTO feed_state (server_user, account, replica, building, received_cursor, caught_up, traversal_tick)
                VALUES ($1, $2, 0, $3, NULL, 0, NULL)
                ON CONFLICT (server_user, account) DO UPDATE SET building = excluded.building, received_cursor = NULL, caught_up = 0,
                    traversal_tick = NULL",
                s.ServerUser, s.Account, next);
            tx.Execute("DELETE FROM feed_pages WHERE server_user = $1 AND account = $2 AND applied = 0", s.ServerUser, s.Account);
            tx.Execute("DELETE FROM title_state WHERE server_user = $1 AND account = $2 AND replica = $3", s.ServerUser, s.Account, next);
            tx.Execute("DELETE FROM title_ids WHERE server_user = $1 AND account = $2 AND replica = $3", s.ServerUser, s.Account, next);
            return next;
        }

        /// <summary>
        /// Folds one stored page into its replica, in the caller's transaction (with Feed.MarkApplied). A page of a
        /// replica that is neither current nor being built (left over from before a rebuild) changes nothing. A
        /// caught-up page moves the coverage fence; the caught-up page of a bootstrap makes its replica the current one.
        /// </summary>
        public static void Fold(ISqlTransaction tx, Scope s, long pageSeq, FeedPageBody page)
        {
            var info = tx.Query("SELECT replica, traversal_tick, caught_up FROM feed_pages WHERE server_user = $1 AND account = $2 AND seq = $3",
                s.ServerUser, s.Account, pageSeq);
            if (info.Count == 0)
            {
                throw new InvalidOperationException("no stored page " + pageSeq);
            }
            var replica = info[0].Long(0)!.Value;
            var traversal = info[0].Long(1)!.Value;
            var caughtUp = info[0].Long(2) == 1;
            var (current, building) = Generations(tx, s);
            if (replica == 0 || (replica != current && replica != building))
            {
                return;
            }
            foreach (var c in page.Items!)
            {
                if (c.Entity != "title")
                {
                    continue;
                }
                var mediaId = c.MediaId!.Value;
                tx.Execute("DELETE FROM title_ids WHERE server_user = $1 AND account = $2 AND replica = $3 AND media_id = $4",
                    s.ServerUser, s.Account, replica, mediaId);
                if (c.Op == "delete")
                {
                    tx.Execute("DELETE FROM title_state WHERE server_user = $1 AND account = $2 AND replica = $3 AND entity_key = $4",
                        s.ServerUser, s.Account, replica, TitleKey(mediaId));
                    continue;
                }
                var type = c.Media?.Type;
                tx.Execute(@"INSERT INTO title_state (server_user, account, replica, entity_key, media_id, media_type, state, seq)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                    ON CONFLICT (server_user, account, replica, entity_key) DO UPDATE SET media_id = excluded.media_id,
                        media_type = excluded.media_type, state = excluded.state, seq = excluded.seq",
                    s.ServerUser, s.Account, replica, TitleKey(mediaId), mediaId, type, Encoding.UTF8.GetBytes(c.State.GetRawText()), c.Seq);
                var ids = c.Media?.Ids;
                if (ids == null || type == null)
                {
                    continue;
                }
                foreach (var (provider, value) in new[]
                {
                    ("mp", (string?)ids.Mp.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("tmdb", ids.Tmdb?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ("imdb", ids.Imdb),
                    ("tvdb", ids.Tvdb?.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                })
                {
                    if (!string.IsNullOrEmpty(value) && !(provider == "mp" && ids.Mp <= 0))
                    {
                        tx.Execute(@"INSERT OR IGNORE INTO title_ids (server_user, account, replica, provider, value, media_type, media_id)
                            VALUES ($1, $2, $3, $4, $5, $6, $7)", s.ServerUser, s.Account, replica, provider, value, type, mediaId);
                    }
                }
            }
            if (!caughtUp)
            {
                return;
            }
            if (replica == building)
            {
                tx.Execute("UPDATE feed_state SET replica = building, building = NULL, bootstrapped = 1 WHERE server_user = $1 AND account = $2",
                    s.ServerUser, s.Account);
                tx.Execute("DELETE FROM title_state WHERE server_user = $1 AND account = $2 AND replica <> $3", s.ServerUser, s.Account, replica);
                tx.Execute("DELETE FROM title_ids WHERE server_user = $1 AND account = $2 AND replica <> $3", s.ServerUser, s.Account, replica);
            }
            tx.Execute("UPDATE feed_state SET covered_tick = MAX(covered_tick, $3) WHERE server_user = $1 AND account = $2",
                s.ServerUser, s.Account, traversal);
            tx.Execute(@"DELETE FROM field_acks WHERE server_user = $1 AND account = $2
                AND ack_tick < (SELECT covered_tick FROM feed_state WHERE server_user = $1 AND account = $2)", s.ServerUser, s.Account);
        }

        /// <summary>The current replica's state of a title, or null (not in the account's data, or no complete replica yet).</summary>
        public static ReplicaTitle? Title(ISqlTransaction tx, Scope s, long mediaId)
        {
            var rows = tx.Query(@"SELECT t.media_id, t.media_type, t.state, t.seq FROM title_state t
                JOIN feed_state f ON f.server_user = t.server_user AND f.account = t.account AND f.replica = t.replica
                WHERE t.server_user = $1 AND t.account = $2 AND t.entity_key = $3", s.ServerUser, s.Account, TitleKey(mediaId));
            return rows.Count == 0 ? null : new ReplicaTitle(rows[0].Long(0)!.Value, rows[0].Text(1), rows[0].Blob(2)!, rows[0].Long(3)!.Value);
        }

        /// <summary>The current replica's titles carrying a provider id (mp, tmdb, imdb, tvdb) for a media type.</summary>
        public static IReadOnlyList<long> TitlesBy(ISqlTransaction tx, Scope s, string provider, string value, string mediaType)
        {
            var list = new List<long>();
            foreach (var r in tx.Query(@"SELECT i.media_id FROM title_ids i
                JOIN feed_state f ON f.server_user = i.server_user AND f.account = i.account AND f.replica = i.replica
                WHERE i.server_user = $1 AND i.account = $2 AND i.provider = $3 AND i.value = $4 AND i.media_type = $5
                ORDER BY i.media_id", s.ServerUser, s.Account, provider, value, mediaType))
            {
                list.Add(r.Long(0)!.Value);
            }
            return list;
        }

        /// <summary>The current replica's provider ids of a title: (provider, value) pairs, mp excluded.</summary>
        public static IReadOnlyList<(string Provider, string Value)> IdsOf(ISqlTransaction tx, Scope s, long mediaId)
        {
            var list = new List<(string, string)>();
            foreach (var r in tx.Query(@"SELECT i.provider, i.value FROM title_ids i
                JOIN feed_state f ON f.server_user = i.server_user AND f.account = i.account AND f.replica = i.replica
                WHERE i.server_user = $1 AND i.account = $2 AND i.media_id = $3 AND i.provider <> 'mp' ORDER BY i.provider", s.ServerUser, s.Account, mediaId))
            {
                list.Add((r.Text(0)!, r.Text(1)!));
            }
            return list;
        }

        /// <summary>The current replica's titles (media id, type), in id order.</summary>
        public static IReadOnlyList<(long MediaId, string? MediaType)> All(ISqlTransaction tx, Scope s)
        {
            var list = new List<(long, string?)>();
            foreach (var r in tx.Query(@"SELECT t.media_id, t.media_type FROM title_state t
                JOIN feed_state f ON f.server_user = t.server_user AND f.account = t.account AND f.replica = t.replica
                WHERE t.server_user = $1 AND t.account = $2 AND t.media_id IS NOT NULL ORDER BY t.media_id", s.ServerUser, s.Account))
            {
                list.Add((r.Long(0)!.Value, r.Text(1)));
            }
            return list;
        }

        /// <summary>The coverage fence: every acknowledgement with a smaller tick is in the replica.</summary>
        public static long CoveredTick(ISqlTransaction tx, Scope s)
        {
            var rows = tx.Query("SELECT covered_tick FROM feed_state WHERE server_user = $1 AND account = $2", s.ServerUser, s.Account);
            return rows.Count == 0 ? 0 : rows[0].Long(0)!.Value;
        }

        private static string TitleKey(long mediaId) => "title:" + mediaId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Acknowledged field writes not yet covered by the replica (C4 design v3, step 5): while one exists, the Movie
    /// Paradise side of that field IS its value (the replica's older value is feed lag, not an edit). The fold of a
    /// caught-up page deletes the ones it covers.
    /// </summary>
    public static class FieldAcks
    {
        /// <summary>Records an ok/already answer to our write of <paramref name="value"/> (replacing an older uncovered one).</summary>
        public static long Record(ISqlTransaction tx, Scope s, string target, string field, string? value)
        {
            var tick = Ticks.Next(tx);
            tx.Execute(@"INSERT INTO field_acks (server_user, account, target, field, value, ack_tick) VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (server_user, account, target, field) DO UPDATE SET value = excluded.value, ack_tick = excluded.ack_tick",
                s.ServerUser, s.Account, target, field, value, tick);
            return tick;
        }

        /// <summary>The target keys of acknowledgements a traversal begun at <paramref name="tick"/> covers (to wake their titles).</summary>
        public static IReadOnlyList<string> CoveredBy(ISqlTransaction tx, Scope s, long tick)
        {
            var list = new List<string>();
            foreach (var r in tx.Query("SELECT DISTINCT target FROM field_acks WHERE server_user = $1 AND account = $2 AND ack_tick < $3", s.ServerUser, s.Account, tick))
            {
                list.Add(r.Text(0)!);
            }
            return list;
        }

        /// <summary>The uncovered acknowledgement of a field: (true, its value), or (false, null) when the replica is authoritative.</summary>
        public static (bool Uncovered, string? Value) Get(ISqlTransaction tx, Scope s, string target, string field)
        {
            var rows = tx.Query("SELECT value FROM field_acks WHERE server_user = $1 AND account = $2 AND target = $3 AND field = $4",
                s.ServerUser, s.Account, target, field);
            return rows.Count == 0 ? (false, null) : (true, rows[0].Text(0));
        }
    }
}
