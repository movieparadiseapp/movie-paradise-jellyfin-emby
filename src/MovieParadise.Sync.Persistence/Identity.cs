using System;
using System.Collections.Generic;
using System.Globalization;
using MovieParadise.Sync.Core;

namespace MovieParadise.Sync.Persistence
{
    public enum TitleLookupState
    {
        /// <summary>Movie Paradise's catalog has the title (its mp id and canonical ids are cached).</summary>
        Known,
        /// <summary>The catalog answered title_not_found: only a write can add it.</summary>
        Unknown,
    }

    public sealed class TitleLookup
    {
        public TitleLookup(string reference, TitleLookupState state, long? mpId, string? mediaType, string? idsJson, DateTimeOffset checkedAt)
        {
            Ref = reference;
            State = state;
            MpId = mpId;
            MediaType = mediaType;
            IdsJson = idsJson;
            CheckedAt = checkedAt;
        }

        public string Ref { get; }
        public TitleLookupState State { get; }
        public long? MpId { get; }
        public string? MediaType { get; }
        public string? IdsJson { get; }
        public DateTimeOffset CheckedAt { get; }
    }

    /// <summary>
    /// The catalog's identity caches (C4 design v3, step 4), shared by every account: the catalog is the same for all.
    /// Title lookups (Known for 24 hours, Unknown for 1 hour) and each show's complete episode index. An index is
    /// replaced whole, only from a complete traversal; a partial one is never stored, so a stored index can prove
    /// absence and uniqueness.
    /// </summary>
    public static class Identity
    {
        public static readonly TimeSpan KnownFor = TimeSpan.FromHours(24);
        public static readonly TimeSpan UnknownFor = TimeSpan.FromHours(1);
        public static readonly TimeSpan IndexFor = TimeSpan.FromHours(24);

        /// <summary>
        /// Caches a lookup under (its media type, its ref): a ref such as tvdb:600 or imdb:tt1 can name a movie and a show
        /// (r36), so an answer for one type never stands for the other.
        /// </summary>
        public static void PutLookup(ISqlTransaction tx, TitleLookup l)
        {
            if (l.MediaType != "movie" && l.MediaType != "show")
            {
                throw new ArgumentException("a lookup is cached for a movie or a show");
            }
            tx.Execute(@"INSERT INTO title_lookup (ref, state, mp_id, media_type, ids, checked_at) VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (ref) DO UPDATE SET state = excluded.state, mp_id = excluded.mp_id, media_type = excluded.media_type,
                    ids = excluded.ids, checked_at = excluded.checked_at",
                Key(l.MediaType, l.Ref), l.State.ToString(), l.MpId, l.MediaType, l.IdsJson, Time.ToMs(l.CheckedAt));
        }

        /// <summary>The cached lookup of a ref for a media type, or null when there is none or it is older than its state's lifetime.</summary>
        public static TitleLookup? Lookup(ISqlTransaction tx, string mediaType, string reference, DateTimeOffset now)
        {
            var rows = tx.Query("SELECT state, mp_id, media_type, ids, checked_at FROM title_lookup WHERE ref = $1", Key(mediaType, reference));
            if (rows.Count == 0 || rows[0].Text(2) != mediaType)
            {
                return null;
            }
            var r = rows[0];
            var l = new TitleLookup(reference, (TitleLookupState)Enum.Parse(typeof(TitleLookupState), r.Text(0)!), r.Long(1), r.Text(2), r.Text(3),
                Time.FromMs(r.Long(4)!.Value));
            var life = l.State == TitleLookupState.Known ? KnownFor : UnknownFor;
            return now - l.CheckedAt < life ? l : null;
        }

        private static string Key(string mediaType, string reference) => mediaType + " " + reference;

        /// <summary>Replaces a show's index with a COMPLETE traversal's episodes (one transaction).</summary>
        public static void PutIndex(ISqlTransaction tx, long showMpId, IReadOnlyList<MpEpisode> episodes, string? stamp, DateTimeOffset builtAt)
        {
            tx.Execute("DELETE FROM episode_index WHERE show_mp_id = $1", showMpId);
            foreach (var e in episodes)
            {
                if (e.MpId <= 0)
                {
                    throw new ArgumentException("an indexed episode needs its Movie Paradise id");
                }
                tx.Execute(@"INSERT INTO episode_index (show_mp_id, episode_mp_id, tvdb, tmdb, season, number) VALUES ($1, $2, $3, $4, $5, $6)",
                    showMpId, e.MpId, Id(e.Ids.Tvdb), Id(e.Ids.Tmdb), (long)e.Season, (long)e.Number);
            }
            tx.Execute(@"INSERT INTO index_state (show_mp_id, complete, stamp, built_at) VALUES ($1, 1, $2, $3)
                ON CONFLICT (show_mp_id) DO UPDATE SET complete = 1, stamp = excluded.stamp, built_at = excluded.built_at",
                showMpId, stamp, Time.ToMs(builtAt));
        }

        /// <summary>Marks a show's index stale (the replica showed the title changed): it is rebuilt before it decides again.</summary>
        public static void InvalidateIndex(ISqlTransaction tx, long showMpId) =>
            tx.Execute("UPDATE index_state SET complete = 0 WHERE show_mp_id = $1", showMpId);

        /// <summary>
        /// Marks a show's index stale when the feed shows a structure epoch other than the one it was built under (the
        /// show was restructured); a matching stamp keeps it.
        /// </summary>
        public static bool InvalidateUnlessStamp(ISqlTransaction tx, long showMpId, string stamp) =>
            tx.Execute("UPDATE index_state SET complete = 0 WHERE show_mp_id = $1 AND complete = 1 AND (stamp IS NULL OR stamp <> $2)",
                showMpId, stamp) == 1;

        /// <summary>
        /// The show's complete index, or null when there is none, it was invalidated, it is older than
        /// <paramref name="maxAge"/> (default <see cref="IndexFor"/>), or it was built under another stamp than
        /// <paramref name="stamp"/> (when given).
        /// </summary>
        public static IReadOnlyList<MpEpisode>? Index(ISqlTransaction tx, long showMpId, DateTimeOffset now, string? stamp = null, TimeSpan? maxAge = null)
        {
            var st = tx.Query("SELECT complete, stamp, built_at FROM index_state WHERE show_mp_id = $1", showMpId);
            if (st.Count == 0 || st[0].Long(0) != 1 || now - Time.FromMs(st[0].Long(2)!.Value) >= (maxAge ?? IndexFor)
                || (stamp != null && !string.Equals(stamp, st[0].Text(1), StringComparison.Ordinal)))
            {
                return null;
            }
            var list = new List<MpEpisode>();
            foreach (var r in tx.Query("SELECT episode_mp_id, tvdb, tmdb, season, number FROM episode_index WHERE show_mp_id = $1 ORDER BY season, number, episode_mp_id",
                showMpId))
            {
                list.Add(new MpEpisode((int)r.Long(3)!.Value, (int)r.Long(4)!.Value, new ProviderIds(Parse(r.Text(1)), Parse(r.Text(2))), r.Long(0)!.Value));
            }
            return list;
        }

        /// <summary>An incomplete traversal older than this starts again (its cursor may no longer be served).</summary>
        public static readonly TimeSpan TraversalFor = TimeSpan.FromHours(24);

        /// <summary>
        /// The account's incomplete traversal of a show's episodes (r36): its structure epoch and next cursor, kept across
        /// waits and restarts so the pages already read are never read again; null when there is none or it is too old.
        /// </summary>
        public static (long Epoch, string Cursor, DateTimeOffset StartedAt)? Traversal(ISqlTransaction tx, Scope s, long show, DateTimeOffset now)
        {
            var rows = tx.Query("SELECT epoch, cursor, started_at FROM index_traversal WHERE server_user = $1 AND account = $2 AND show_mp_id = $3",
                s.ServerUser, s.Account, show);
            if (rows.Count == 0)
            {
                return null;
            }
            var started = Time.FromMs(rows[0].Long(2)!.Value);
            return now - started >= TraversalFor ? null : (rows[0].Long(0)!.Value, rows[0].Text(1)!, started);
        }

        /// <summary>Stores one page of an incomplete traversal and where it continues (one transaction).</summary>
        public static void SaveTraversalPage(ISqlTransaction tx, Scope s, long show, long epoch, string cursor, DateTimeOffset startedAt,
            IReadOnlyList<MpEpisode> episodes)
        {
            foreach (var e in episodes)
            {
                tx.Execute(@"INSERT OR REPLACE INTO index_traversal_episodes (server_user, account, show_mp_id, episode_mp_id, tvdb, tmdb, season, number)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", s.ServerUser, s.Account, show, e.MpId, Id(e.Ids.Tvdb), Id(e.Ids.Tmdb), (long)e.Season, (long)e.Number);
            }
            tx.Execute(@"INSERT INTO index_traversal (server_user, account, show_mp_id, epoch, cursor, started_at) VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (server_user, account, show_mp_id) DO UPDATE SET epoch = excluded.epoch, cursor = excluded.cursor",
                s.ServerUser, s.Account, show, epoch, cursor, Time.ToMs(startedAt));
        }

        /// <summary>The episodes an incomplete traversal has read so far.</summary>
        public static IReadOnlyList<MpEpisode> TraversalEpisodes(ISqlTransaction tx, Scope s, long show)
        {
            var list = new List<MpEpisode>();
            foreach (var r in tx.Query(@"SELECT episode_mp_id, tvdb, tmdb, season, number FROM index_traversal_episodes
                WHERE server_user = $1 AND account = $2 AND show_mp_id = $3 ORDER BY season, number, episode_mp_id", s.ServerUser, s.Account, show))
            {
                list.Add(new MpEpisode((int)r.Long(3)!.Value, (int)r.Long(4)!.Value, new ProviderIds(Parse(r.Text(1)), Parse(r.Text(2))), r.Long(0)!.Value));
            }
            return list;
        }

        /// <summary>Forgets an incomplete traversal (finished, too old, or the show changed under it).</summary>
        public static void DropTraversal(ISqlTransaction tx, Scope s, long show)
        {
            tx.Execute("DELETE FROM index_traversal WHERE server_user = $1 AND account = $2 AND show_mp_id = $3", s.ServerUser, s.Account, show);
            tx.Execute("DELETE FROM index_traversal_episodes WHERE server_user = $1 AND account = $2 AND show_mp_id = $3", s.ServerUser, s.Account, show);
        }

        private static string? Id(long? v) => v?.ToString(CultureInfo.InvariantCulture);

        private static long? Parse(string? v) => v == null ? (long?)null : long.Parse(v, CultureInfo.InvariantCulture);
    }

    /// <summary>One server item's identity as the engine indexes it (C4 design v3, step 1).</summary>
    public sealed class ServerItemRecord
    {
        public string ItemId { get; set; } = "";

        /// <summary>movie, episode or series.</summary>
        public string Kind { get; set; } = "";
        public ProviderIds Ids { get; set; } = new ProviderIds();
        public string? SeriesItemId { get; set; }
        public ProviderIds SeriesIds { get; set; } = new ProviderIds();
        public int? Season { get; set; }
        public int? Number { get; set; }
        public int? NumberEnd { get; set; }
    }

    /// <summary>
    /// The engine's own provider-id index of the server's items (server_items), refreshed by enumeration and events, so
    /// every lookup by provider id is local. Server-wide: the items are the same for every server user.
    /// </summary>
    public static class ServerItems
    {
        public static void Put(ISqlTransaction tx, ServerItemRecord r, DateTimeOffset seen) =>
            tx.Execute(@"INSERT INTO server_items (item_id, kind, tmdb, tvdb, imdb, series_item, series_tmdb, series_tvdb, series_imdb, season, number, number_end, last_seen)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
                ON CONFLICT (item_id) DO UPDATE SET kind = excluded.kind, tmdb = excluded.tmdb, tvdb = excluded.tvdb, imdb = excluded.imdb,
                    series_item = excluded.series_item, series_tmdb = excluded.series_tmdb, series_tvdb = excluded.series_tvdb,
                    series_imdb = excluded.series_imdb, season = excluded.season, number = excluded.number, number_end = excluded.number_end,
                    last_seen = excluded.last_seen",
                r.ItemId, r.Kind, Id(r.Ids.Tmdb), Id(r.Ids.Tvdb), r.Ids.Imdb, r.SeriesItemId, Id(r.SeriesIds.Tmdb), Id(r.SeriesIds.Tvdb), r.SeriesIds.Imdb,
                (long?)r.Season, (long?)r.Number, (long?)r.NumberEnd, Time.ToMs(seen));

        /// <summary>Records an item and says whether the engine had never seen it (a new copy: its titles are applied again).</summary>
        public static bool PutIsNew(ISqlTransaction tx, ServerItemRecord r, DateTimeOffset seen)
        {
            var isNew = Get(tx, r.ItemId) == null;
            Put(tx, r, seen);
            return isNew;
        }

        public static ServerItemRecord? Get(ISqlTransaction tx, string itemId)
        {
            var rows = tx.Query(Select + " WHERE item_id = $1", itemId);
            return rows.Count == 0 ? null : Read(rows[0]);
        }

        /// <summary>The server's items of a kind carrying a provider id (tmdb, tvdb or imdb), in item id order.</summary>
        public static IReadOnlyList<ServerItemRecord> By(ISqlTransaction tx, string kind, string provider, string value)
        {
            string column;
            switch (provider)
            {
                case "tmdb":
                case "tvdb":
                case "imdb":
                    column = provider;
                    break;
                default:
                    throw new ArgumentException("unknown provider " + provider);
            }
            var list = new List<ServerItemRecord>();
            foreach (var r in tx.Query(Select + " WHERE kind = $1 AND " + column + " = $2 ORDER BY item_id", kind, value))
            {
                list.Add(Read(r));
            }
            return list;
        }

        /// <summary>A series' episode items, in item id order.</summary>
        public static IReadOnlyList<ServerItemRecord> EpisodesOf(ISqlTransaction tx, string seriesItemId)
        {
            var list = new List<ServerItemRecord>();
            foreach (var r in tx.Query(Select + " WHERE series_item = $1 AND kind = 'episode' ORDER BY item_id", seriesItemId))
            {
                list.Add(Read(r));
            }
            return list;
        }

        /// <summary>Forgets items the last complete enumeration did not see (deleted from the server).</summary>
        public static int ForgetUnseenSince(ISqlTransaction tx, DateTimeOffset enumerationStarted) =>
            tx.Execute("DELETE FROM server_items WHERE last_seen < $1", Time.ToMs(enumerationStarted));

        private const string Select = "SELECT item_id, kind, tmdb, tvdb, imdb, series_item, series_tmdb, series_tvdb, series_imdb, season, number, number_end FROM server_items";

        private static ServerItemRecord Read(SqlRow r) => new ServerItemRecord
        {
            ItemId = r.Text(0)!, Kind = r.Text(1)!,
            Ids = new ProviderIds(Parse(r.Text(3)), Parse(r.Text(2)), r.Text(4)),
            SeriesItemId = r.Text(5),
            SeriesIds = new ProviderIds(Parse(r.Text(7)), Parse(r.Text(6)), r.Text(8)),
            Season = (int?)r.Long(9), Number = (int?)r.Long(10), NumberEnd = (int?)r.Long(11),
        };

        private static string? Id(long? v) => v?.ToString(CultureInfo.InvariantCulture);

        private static long? Parse(string? v) => v == null ? (long?)null : long.Parse(v, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The durable last-observed value of each server item's field per server user (C4 design v3, step 3), recorded
    /// for every save, ignored ones included, with the provenance it was seen with. Account-independent: it describes
    /// the server.
    /// </summary>
    public static class ObservedFields
    {
        /// <summary>When the field's current value was observed (null: never observed).</summary>
        public static DateTimeOffset? ObservedAt(ISqlTransaction tx, string serverUser, string itemId, string field)
        {
            var rows = tx.Query("SELECT observed_at FROM observed_fields WHERE server_user = $1 AND item_id = $2 AND field = $3", serverUser, itemId, field);
            return rows.Count == 0 ? (DateTimeOffset?)null : Time.FromMs(rows[0].Long(0)!.Value);
        }

        /// <summary>The last observed value (and whether there is one: a first sighting is not a change).</summary>
        public static (bool Seen, string? Value, PlayedProvenance? Provenance) Get(ISqlTransaction tx, string serverUser, string itemId, string field)
        {
            var rows = tx.Query("SELECT value, provenance FROM observed_fields WHERE server_user = $1 AND item_id = $2 AND field = $3",
                serverUser, itemId, field);
            return rows.Count == 0
                ? (false, null, null)
                : (true, rows[0].Text(0), (PlayedProvenance)Enum.Parse(typeof(PlayedProvenance), rows[0].Text(1)!));
        }

        /// <summary>Records a value only for a field never observed before (the link-time baseline pass): later observations win.</summary>
        public static bool PutIfAbsent(ISqlTransaction tx, string serverUser, string itemId, string field, string? value, PlayedProvenance provenance, DateTimeOffset at) =>
            tx.Execute(@"INSERT INTO observed_fields (server_user, item_id, field, value, provenance, observed_at, tick) VALUES ($1, $2, $3, $4, $5, $6, $7)
                ON CONFLICT (server_user, item_id, field) DO NOTHING", serverUser, itemId, field, value, provenance.ToString(), Time.ToMs(at), Ticks.Next(tx)) == 1;

        /// <summary>
        /// Records the field's latest observation; returns its journal tick (the observation's identity). A
        /// <paramref name="change"/> (a save that was not ours replaced a different observed value: J1a) is also kept as the
        /// field's last change (its tick and value), which later observations of other kinds never overwrite.
        /// </summary>
        public static long Put(ISqlTransaction tx, string serverUser, string itemId, string field, string? value, PlayedProvenance provenance, DateTimeOffset at,
            bool change = false)
        {
            var tick = Ticks.Next(tx);
            tx.Execute(@"INSERT INTO observed_fields (server_user, item_id, field, value, provenance, observed_at, tick, change_tick, change_value)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                ON CONFLICT (server_user, item_id, field) DO UPDATE SET value = excluded.value, provenance = excluded.provenance,
                    observed_at = excluded.observed_at, tick = excluded.tick,
                    change_tick = CASE WHEN $10 = 1 THEN excluded.change_tick ELSE observed_fields.change_tick END,
                    change_value = CASE WHEN $10 = 1 THEN excluded.change_value ELSE observed_fields.change_value END",
                serverUser, itemId, field, value, provenance.ToString(), Time.ToMs(at), tick, change ? tick : 0L, change ? value : null, change ? 1L : 0L);
            return tick;
        }

        /// <summary>
        /// The items whose last CHANGE of a field (J1a: a save that was not ours replacing a different observed value; never a
        /// first sighting, a baseline or our own projection) set it to <paramref name="value"/> after <paramref name="afterTick"/>.
        /// </summary>
        public static IReadOnlyList<string> ChangedAfter(ISqlTransaction tx, string serverUser, string field, string value, long afterTick)
        {
            var list = new List<string>();
            foreach (var r in tx.Query(@"SELECT item_id FROM observed_fields WHERE server_user = $1 AND field = $2 AND change_value = $3 AND change_tick > $4
                ORDER BY item_id", serverUser, field, value, afterTick))
            {
                list.Add(r.Text(0)!);
            }
            return list;
        }

        /// <summary>The journal tick of the field's last observation (0: never observed).</summary>
        public static long TickOf(ISqlTransaction tx, string serverUser, string itemId, string field)
        {
            var rows = tx.Query("SELECT tick FROM observed_fields WHERE server_user = $1 AND item_id = $2 AND field = $3", serverUser, itemId, field);
            return rows.Count == 0 ? 0 : rows[0].Long(0)!.Value;
        }
    }

    /// <summary>
    /// Whether a server user's link-time baseline pass is complete: after it, an item first seen later (added to the
    /// server since) is compared with the default values (not played, not a favorite, unrated), so its first change counts.
    /// </summary>
    public static class BaselineState
    {
        public static bool Done(ISqlTransaction tx, string serverUser) =>
            tx.Query("SELECT 1 FROM baseline_state WHERE server_user = $1", serverUser).Count > 0;

        public static void MarkDone(ISqlTransaction tx, string serverUser, DateTimeOffset now) =>
            tx.Execute("INSERT INTO baseline_state (server_user, completed_at) VALUES ($1, $2) ON CONFLICT (server_user) DO NOTHING",
                serverUser, Time.ToMs(now));
    }
}
