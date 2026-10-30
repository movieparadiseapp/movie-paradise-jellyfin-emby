using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;

namespace MovieParadise.Sync.Persistence
{
    /// <summary>
    /// Whose rows: one server user linked to one Movie Paradise account. Every account-specific query is scoped by
    /// both, so rows of an account the server user is no longer linked to are never read (r28).
    /// </summary>
    public readonly struct Scope
    {
        public Scope(string serverUser, long account)
        {
            ServerUser = serverUser;
            Account = account;
        }

        public string ServerUser { get; }
        public long Account { get; }
    }

    /// <summary>
    /// The connection row in the journal: <see cref="IConnectionStore"/> for the token coordinator (a refresh saves
    /// the same link: account, family and generation unchanged). A NEW link goes through <see cref="LinkTransition"/>.
    /// </summary>
    public sealed class SqlConnectionStore : IConnectionStore
    {
        private readonly ISqlDatabase _db;
        private readonly string _serverUser;

        public SqlConnectionStore(ISqlDatabase db, string serverUser)
        {
            _db = db;
            _serverUser = serverUser;
        }

        public Task<ConnectionRecord?> LoadAsync(CancellationToken ct)
        {
            using (var tx = _db.Begin())
            {
                var rec = Load(tx, _serverUser);
                tx.Commit();
                return Task.FromResult(rec);
            }
        }

        /// <summary>Saves the current link's record. Refused if it would change the link's account or generation.</summary>
        public Task SaveAsync(ConnectionRecord record, CancellationToken ct)
        {
            using (var tx = _db.Begin())
            {
                var n = tx.Execute(@"UPDATE connections SET state = $2, access_token = $3, access_expires = $4, refresh_token = $5,
                        scope = $6, username = $7, family = $8
                    WHERE server_user = $1 AND account = $9 AND generation = $10",
                    _serverUser, record.State.ToString(), record.AccessToken, Time.ToMs(record.AccessExpiresAt), record.RefreshToken,
                    record.Scope, record.Username, record.Family, record.Account, record.Generation);
                if (n != 1)
                {
                    throw new InvalidOperationException("the connection was replaced by another link: this save belongs to the old one");
                }
                tx.Commit();
            }
            return Task.CompletedTask;
        }

        public static ConnectionRecord? Load(ISqlTransaction tx, string serverUser)
        {
            var rows = tx.Query(@"SELECT state, access_token, access_expires, refresh_token, scope, username, account, family, generation
                FROM connections WHERE server_user = $1", serverUser);
            if (rows.Count == 0)
            {
                return null;
            }
            var r = rows[0];
            return new ConnectionRecord
            {
                State = (ConnectionState)Enum.Parse(typeof(ConnectionState), r.Text(0)!),
                AccessToken = r.Text(1)!,
                AccessExpiresAt = Time.FromMs(r.Long(2)!.Value),
                RefreshToken = r.Text(3)!,
                Scope = r.Text(4)!,
                Username = r.Text(5)!,
                Account = r.Long(6)!.Value,
                Family = r.Long(7)!.Value,
                Generation = r.Long(8)!.Value,
            };
        }
    }

    /// <summary>What a new link did to the work queued before it.</summary>
    public sealed class LinkResult
    {
        public LinkResult(long generation, bool accountChanged, int retiredRequests)
        {
            Generation = generation;
            AccountChanged = accountChanged;
            RetiredRequests = retiredRequests;
        }

        public long Generation { get; }

        /// <summary>The server user now links another Movie Paradise account: the old account's work was fenced.</summary>
        public bool AccountChanged { get; }

        /// <summary>Pending requests of the old account, retired (listed for the person, never sent).</summary>
        public int RetiredRequests { get; }
    }

    /// <summary>
    /// A new device-code link, in ONE transaction (r28): the connection row is replaced with the next generation, and
    /// when the account changes, the old account's incoming work (feed state and pages, its replica, acknowledged field
    /// writes, pending server applications, field baselines, mappings) is deleted and its outgoing work (open actions, pending requests, open plays) is
    /// retired, so nothing queued for account A ever touches the server or Movie Paradise under account B. The
    /// server's own baseline classification (item_classification) is kept: it describes the server, not an account.
    /// A relink to the same account keeps its feed and baselines; its requests of older generations stay listed for
    /// reconciliation (Outbox.FromOtherGenerations), never replayed.
    /// </summary>
    public static class LinkTransition
    {
        public static LinkResult Apply(ISqlTransaction tx, string serverUser, ConnectionRecord next, DateTimeOffset now)
        {
            var prev = SqlConnectionStore.Load(tx, serverUser);
            var generation = prev == null ? 1 : prev.Generation + 1;
            var changed = prev != null && prev.Account != next.Account;
            var retired = 0;
            if (changed)
            {
                var old = prev!.Account;
                // The old account's pending applications were resolved by the link flow before this (C4b v3, section 5).
                foreach (var table in new[] { "feed_state", "feed_pages", "title_state", "title_ids", "field_acks", "field_snapshots", "index_traversal",
                    "index_traversal_episodes", "apply_dirty", "apply_sweep", "target_exports", "pending_applications", "field_baselines", "item_keys", "mappings" })
                {
                    tx.Execute("DELETE FROM " + table + " WHERE server_user = $1 AND account = $2", serverUser, old);
                }
                retired = RetireOutbound(tx, serverUser, old, now, "account_changed");
            }
            tx.Execute(@"INSERT INTO connections (server_user, account, family, generation, state, access_token, access_expires, refresh_token, scope, username)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
                ON CONFLICT (server_user) DO UPDATE SET account = excluded.account, family = excluded.family, generation = excluded.generation,
                    state = excluded.state, access_token = excluded.access_token, access_expires = excluded.access_expires,
                    refresh_token = excluded.refresh_token, scope = excluded.scope, username = excluded.username",
                serverUser, next.Account, next.Family, generation, next.State.ToString(), next.AccessToken, Time.ToMs(next.AccessExpiresAt),
                next.RefreshToken, next.Scope, next.Username);
            next.Generation = generation;
            return new LinkResult(generation, changed, retired);
        }

        /// <summary>
        /// Unlinks the server user (J1a #2): the account's unfinished outbound work is retired exactly like an account change
        /// (open actions, pending requests, attempted plays to review), and the connection becomes Unlinked with its tokens
        /// wiped (the caller keeps them only as a release obligation). The replica, the pairs and the classification stay, for
        /// a relink of the same account. Returns how many requests were retired.
        /// </summary>
        public static int Unlink(ISqlTransaction tx, string serverUser, DateTimeOffset now)
        {
            var prev = SqlConnectionStore.Load(tx, serverUser);
            if (prev == null)
            {
                return 0;
            }
            var retired = RetireOutbound(tx, serverUser, prev.Account, now, "unlinked");
            tx.Execute("UPDATE connections SET state = $2, access_token = '', refresh_token = '' WHERE server_user = $1",
                serverUser, ConnectionState.Unlinked.ToString());
            return retired;
        }

        private static int RetireOutbound(ISqlTransaction tx, string serverUser, long account, DateTimeOffset now, string reason)
        {
            var retired = tx.Execute("UPDATE outbox SET state = $3, last_outcome = $4 WHERE server_user = $1 AND account = $2 AND state = $5",
                serverUser, account, Outbox.Retired, OutcomeJson("retired", reason), Outbox.Pending);
            tx.Execute("UPDATE actions SET state = $3, updated_at = $4 WHERE server_user = $1 AND account = $2 AND state IN ($5, $6, $7)",
                serverUser, account, Actions.Retired, Time.ToMs(now), Actions.Pending, Actions.Mapped, Actions.Frozen);
            tx.Execute("UPDATE plays SET state = $3, updated_at = $4 WHERE server_user = $1 AND account = $2 AND state IN ($5, $6)",
                serverUser, account, CompletionState.Review.ToString(), Time.ToMs(now),
                CompletionState.NotAttempted.ToString(), CompletionState.Attempted.ToString());
            return retired;
        }

        internal static string OutcomeJson(string kind, string? code) =>
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["v"] = 1, ["kind"] = kind, ["code"] = code });
    }

    /// <summary>The server's durable classification of items that were played at link time (P-3): account-independent.</summary>
    public static class ItemClassification
    {
        public static PlayedProvenance? Get(ISqlTransaction tx, string serverUser, string itemId)
        {
            var rows = tx.Query("SELECT class FROM item_classification WHERE server_user = $1 AND item_id = $2", serverUser, itemId);
            return rows.Count == 0 ? (PlayedProvenance?)null : (PlayedProvenance)Enum.Parse(typeof(PlayedProvenance), rows[0].Text(0)!);
        }

        /// <summary>Records a first classification; an existing one is kept (true when this call recorded it).</summary>
        public static bool RecordIfAbsent(ISqlTransaction tx, string serverUser, string itemId, PlayedProvenance p, DateTimeOffset now) =>
            tx.Execute(@"INSERT INTO item_classification (server_user, item_id, class, recorded_at) VALUES ($1, $2, $3, $4)
                ON CONFLICT (server_user, item_id) DO NOTHING", serverUser, itemId, p.ToString(), Time.ToMs(now)) == 1;

        /// <summary>The person's explicit "bring my earlier watches": baseline items only.</summary>
        public static int PromoteBaseline(ISqlTransaction tx, string serverUser, DateTimeOffset now) =>
            tx.Execute("UPDATE item_classification SET class = $3, recorded_at = $4 WHERE server_user = $1 AND class = $2",
                serverUser, PlayedProvenance.Baseline.ToString(), PlayedProvenance.BroughtIn.ToString(), Time.ToMs(now));
    }

    /// <summary>One original local action (a completed play, an explicit mark, a favorite or rating edit), kept as observed.</summary>
    public sealed class ActionRecord
    {
        /// <summary>The play a completion action belongs to (null for other kinds).</summary>
        public string? PlayId { get; set; }

        /// <summary>The canonical target once mapped: "mp:&lt;title&gt;", or "mp:&lt;title&gt;/ep:&lt;episode&gt;" by the episode's own catalog id.</summary>
        public string? TargetKey { get; set; }

        /// <summary>The observation is a watch (a played mark, or a stop the API counts as a watch).</summary>
        public bool Watch { get; set; }

        /// <summary>The server item key ("item:&lt;id&gt;" / "group:&lt;id&gt;") whose reconciliation pair this action reads and moves (C4b v4).</summary>
        public string? BaselineKey { get; set; }

        /// <summary>
        /// The journal tick of the exact observation this action was made from (observed_fields.tick; 0 when none): the
        /// action is current only while that same observation is still the item's latest (C4b v6: identity, not value).
        /// </summary>
        public long ObsTick { get; set; }

        /// <summary>The proposal lost a reconciliation (MP won): never planned or requeued again.</summary>
        public bool Lost { get; set; }

        /// <summary>
        /// The action's place in the journal's one tick sequence (J1a, r56: observations and actions share it), so order is
        /// durable across restarts and never decided by timestamps alone.
        /// </summary>
        public long Seq { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string ItemId { get; set; } = "";
        public DateTimeOffset ObservedAt { get; set; }

        /// <summary>The observation as the host saw it (JSON): the evidence, never rebuilt from current server state.</summary>
        public string Payload { get; set; } = "";

        /// <summary>This action's own provenance (an observed play on a baseline item is still Observed).</summary>
        public PlayedProvenance Provenance { get; set; }

        public string State { get; set; } = "";
        public string? MpRef { get; set; }
        public string? EpisodeRef { get; set; }
        public long? MappingGeneration { get; set; }
    }

    /// <summary>
    /// The original local actions (the plan's journal: "the original local action (provenance class, stable
    /// action/session id)"), recorded when observed, mapped later (a mapping may wait for the catalog), then frozen
    /// into a request item. A restart between any two steps resumes from the stored action, not from the server's
    /// current state. Transitions are conditional updates: the stored state decides, never a caller's snapshot.
    /// </summary>
    public static class Actions
    {
        public const string Pending = "pending";
        public const string Mapped = "mapped";
        public const string Frozen = "frozen";
        public const string Done = "done";
        public const string Review = "review";
        public const string Dropped = "dropped";
        public const string Retired = "retired";

        public static string Record(ISqlTransaction tx, Scope s, string kind, string itemId, DateTimeOffset observedAt, string payload,
            PlayedProvenance provenance, DateTimeOffset now, string? playId = null, bool watch = false, long obsTick = 0, long? seq = null)
        {
            var id = Guid.NewGuid().ToString("N");
            tx.Execute(@"INSERT INTO actions (id, server_user, account, kind, item_id, observed_at, payload, provenance, state, created_at, updated_at, play_id, watch, obs_tick, seq)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $10, $11, $12, $13, $14)",
                id, s.ServerUser, s.Account, kind, itemId, Time.ToMs(observedAt), payload, provenance.ToString(), Pending, Time.ToMs(now), playId, watch ? 1L : 0L, obsTick,
                seq ?? Ticks.Next(tx));
            return id;
        }

        /// <summary>
        /// Marks every unsettled action of this field on this item as having LOST a reconciliation (MP won: C4b v6). A lost
        /// proposal keeps its frozen body and its settlement, but it is never planned or requeued again.
        /// </summary>
        public static int MarkLost(ISqlTransaction tx, Scope s, string itemId, string kind) =>
            tx.Execute(@"UPDATE actions SET lost = 1 WHERE server_user = $1 AND account = $2 AND item_id = $3 AND kind = $4 AND state IN ($5, $6, $7)",
                s.ServerUser, s.Account, itemId, kind, Pending, Mapped, Frozen);

        /// <summary>A play's open completion actions, all of them, in recording order (r38: never a partial set of a file).</summary>
        public static IReadOnlyList<ActionRecord> OpenForPlay(ISqlTransaction tx, Scope s, string playId)
        {
            var list = new List<ActionRecord>();
            foreach (var r in tx.Query(Select + @" WHERE server_user = $1 AND account = $2 AND play_id = $3 AND state IN ($4, $5)
                ORDER BY created_at, rowid", s.ServerUser, s.Account, playId, Pending, Mapped))
            {
                list.Add(Read(r));
            }
            return list;
        }

        /// <summary>
        /// Whether a later observation of one of <paramref name="kinds"/> exists for the server item (in any state but
        /// dropped or retired): a newer play or edit invalidates an older intent (r38).
        /// </summary>
        public static bool NewerForItem(ISqlTransaction tx, Scope s, string itemId, DateTimeOffset after, string exceptId, params string[] kinds)
        {
            foreach (var kind in kinds)
            {
                if (tx.Query(@"SELECT 1 FROM actions WHERE server_user = $1 AND account = $2 AND item_id = $3 AND kind = $4 AND id <> $5
                    AND state NOT IN ($6, $7) AND observed_at > $8 LIMIT 1", s.ServerUser, s.Account, itemId, kind, exceptId, Dropped, Retired, Time.ToMs(after)).Count > 0)
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// A later observation of the same kind mapped to the same CANONICAL target (any server item, any provider id
        /// spelling: r39): the newer edit wins.
        /// </summary>
        public static bool NewerForTarget(ISqlTransaction tx, Scope s, string kind, string targetKey, DateTimeOffset after, string exceptId) =>
            tx.Query(@"SELECT 1 FROM actions WHERE server_user = $1 AND account = $2 AND kind = $3 AND target_key = $4
                AND id <> $5 AND state NOT IN ($6, $7) AND observed_at > $8 LIMIT 1",
                s.ServerUser, s.Account, kind, targetKey, exceptId, Dropped, Retired, Time.ToMs(after)).Count > 0;

        /// <summary>Whether a write of this kind to this canonical target sits in a request without a final answer (one in flight per target).</summary>
        public static bool InFlightTarget(ISqlTransaction tx, Scope s, string kind, string targetKey) =>
            tx.Query(@"SELECT 1 FROM actions WHERE server_user = $1 AND account = $2 AND kind = $3 AND target_key = $4 AND state = $5 LIMIT 1",
                s.ServerUser, s.Account, kind, targetKey, Frozen).Count > 0;

        /// <summary>
        /// Whether a WATCH was observed after <paramref name="after"/> for the server item or for the canonical target
        /// (any copy), by observation order, never by the watch's own date (r39): a played mark, or a stop the API counts
        /// as a watch. Such a watch makes an earlier unwatch obsolete.
        /// </summary>
        public static bool NewerWatch(ISqlTransaction tx, Scope s, string itemId, string? targetKey, DateTimeOffset after, string exceptId) =>
            tx.Query(@"SELECT 1 FROM actions WHERE server_user = $1 AND account = $2 AND watch = 1 AND (item_id = $3 OR target_key = $4)
                AND id <> $5 AND state NOT IN ($6, $7) AND observed_at > $8 LIMIT 1",
                s.ServerUser, s.Account, itemId, targetKey, exceptId, Dropped, Retired, Time.ToMs(after)).Count > 0;

        /// <summary>
        /// The watch-flagged actions recorded after <paramref name="afterSeq"/> (any state but dropped or retired), as (item,
        /// canonical target once mapped): the evidence the unwatch classifier weighs (J1a).
        /// </summary>
        public static IReadOnlyList<(string ItemId, string? TargetKey)> WatchesAfter(ISqlTransaction tx, Scope s, long afterSeq, string exceptId)
        {
            var list = new List<(string, string?)>();
            foreach (var r in tx.Query(@"SELECT item_id, target_key FROM actions WHERE server_user = $1 AND account = $2 AND watch = 1 AND id <> $3
                AND state NOT IN ($4, $5) AND seq > $6 ORDER BY seq", s.ServerUser, s.Account, exceptId, Dropped, Retired, afterSeq))
            {
                list.Add((r.Text(0)!, r.Text(1)));
            }
            return list;
        }

        public static ActionRecord? Get(ISqlTransaction tx, Scope s, string id)
        {
            var rows = tx.Query(Select + " WHERE id = $1 AND server_user = $2 AND account = $3", id, s.ServerUser, s.Account);
            return rows.Count == 0 ? null : Read(rows[0]);
        }

        /// <summary>Open actions (pending or mapped, not yet in a request), oldest first: what a restart resumes.</summary>
        public static IReadOnlyList<ActionRecord> Open(ISqlTransaction tx, Scope s, int limit)
        {
            var list = new List<ActionRecord>();
            foreach (var r in tx.Query(Select + @" WHERE server_user = $1 AND account = $2 AND state IN ($3, $4)
                ORDER BY created_at, rowid LIMIT $5", s.ServerUser, s.Account, Pending, Mapped, (long)limit))
            {
                list.Add(Read(r));
            }
            return list;
        }

        /// <summary>
        /// Supersedes the open (pending or mapped) actions of one kind on one server item: a newer change of the same
        /// field replaces them (C4 design v4, step 3: coalesced per field). A frozen one is never touched: the newer
        /// change waits for it. Returns how many were dropped.
        /// </summary>
        public static int Supersede(ISqlTransaction tx, Scope s, string kind, string itemId, DateTimeOffset now) =>
            tx.Execute(@"UPDATE actions SET state = $6, updated_at = $7 WHERE server_user = $1 AND account = $2 AND kind = $3 AND item_id = $4
                AND state IN ($5, $8)", s.ServerUser, s.Account, kind, itemId, Pending, Dropped, Time.ToMs(now), Mapped);

        /// <summary>Whether an action of this kind on this item sits in a request without a final answer (frozen).</summary>
        public static bool InFlight(ISqlTransaction tx, Scope s, string kind, string itemId) =>
            tx.Query("SELECT 1 FROM actions WHERE server_user = $1 AND account = $2 AND kind = $3 AND item_id = $4 AND state = $5 LIMIT 1",
                s.ServerUser, s.Account, kind, itemId, Frozen).Count > 0;

        /// <summary>Maps a pending action (or remaps a mapped one) to its exact target under a mapping generation.</summary>
        public static bool Map(ISqlTransaction tx, Scope s, string id, string mpRef, string? episodeRef, long mappingGeneration, DateTimeOffset now,
            string? targetKey = null, string? baselineKey = null) =>
            tx.Execute(@"UPDATE actions SET state = $4, mp_ref = $5, episode_ref = $6, mapping_gen = $7, updated_at = $8, target_key = $10, baseline_key = $11
                WHERE id = $1 AND server_user = $2 AND account = $3 AND state IN ($9, $4)",
                id, s.ServerUser, s.Account, Mapped, mpRef, episodeRef, mappingGeneration, Time.ToMs(now), Pending,
                targetKey ?? mpRef + (episodeRef == null ? "" : "/" + episodeRef), baselineKey) == 1;

        /// <summary>Ends an action without a request (not exportable, a refused mapping, superseded).</summary>
        public static bool Finish(ISqlTransaction tx, Scope s, string id, string state, DateTimeOffset now) =>
            tx.Execute(@"UPDATE actions SET state = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3
                AND state IN ($6, $7)", id, s.ServerUser, s.Account, state, Time.ToMs(now), Pending, Mapped) == 1;

        /// <summary>
        /// Freezes mapped actions into one request: the outbox row, a request item per action (its index in the
        /// body) and each action's Frozen state. If any action is no longer mapped (another step froze, finished or
        /// retired it) it throws <see cref="FreezeRefusedException"/>, and the caller's transaction must roll back so
        /// nothing of it is written.
        /// </summary>
        public static bool Freeze(ISqlTransaction tx, Scope s, long generation, string kind, FrozenRequest req, long itemCost,
            IReadOnlyList<string> actionIdsByIndex, DateTimeOffset now, IReadOnlyList<long>? itemCosts = null)
        {
            if (itemCosts != null && itemCosts.Count != actionIdsByIndex.Count)
            {
                throw new ArgumentException("one cost per item");
            }
            for (var i = 0; i < actionIdsByIndex.Count; i++)
            {
                if (tx.Execute(@"UPDATE actions SET state = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $6",
                    actionIdsByIndex[i], s.ServerUser, s.Account, Frozen, Time.ToMs(now), Mapped) != 1)
                {
                    throw new FreezeRefusedException();
                }
                tx.Execute("INSERT INTO request_items (request_id, item_index, action_id, cost) VALUES ($1, $2, $3, $4)",
                    req.Id.ToString("N"), (long)i, actionIdsByIndex[i], itemCosts?[i] ?? 1L);
            }
            Outbox.Enqueue(tx, s, generation, kind, req, itemCost, now);
            return true;
        }

        /// <summary>
        /// One request item's answer. The API replays a request's earlier final items on every retry (C4 design v4,
        /// step 6), so an item moves to final ONCE: only a still non-final item is updated, and the result says
        /// whether THIS answer made it final. Every side effect of a final answer (here: the action's done or
        /// review; in the engine: a field acknowledgement, a baseline, a play transition) runs only when it returns
        /// true, in the same transaction. A replayed or late answer for a final item changes nothing.
        /// </summary>
        public static bool RecordItemOutcome(ISqlTransaction tx, Guid requestId, int index, string status, string? reason, bool final, bool needsReview, DateTimeOffset now)
        {
            var moved = tx.Execute("UPDATE request_items SET status = $3, reason = $4, final = $5 WHERE request_id = $1 AND item_index = $2 AND final = 0",
                requestId.ToString("N"), (long)index, status, reason, final ? 1L : 0L) == 1;
            if (!final || !moved)
            {
                return false;
            }
            tx.Execute(@"UPDATE actions SET state = $2, updated_at = $3 WHERE state = $4
                AND id = (SELECT action_id FROM request_items WHERE request_id = $1 AND item_index = $5)",
                requestId.ToString("N"), needsReview ? Review : Done, Time.ToMs(now), Frozen, (long)index);
            return true;
        }

        /// <summary>The write items a retry of the request can still cost: its non-final items' costs (a watched removal = its plays).</summary>
        public static long OpenCost(ISqlTransaction tx, Guid requestId) =>
            tx.Query("SELECT COALESCE(SUM(cost), 0) FROM request_items WHERE request_id = $1 AND final = 0", requestId.ToString("N"))[0].Long(0)!.Value;

        /// <summary>A request's items in body order: (index, action id, final).</summary>
        public static IReadOnlyList<(int Index, string ActionId, bool Final)> ItemsOf(ISqlTransaction tx, Guid requestId)
        {
            var list = new List<(int, string, bool)>();
            foreach (var r in tx.Query("SELECT item_index, action_id, final FROM request_items WHERE request_id = $1 ORDER BY item_index", requestId.ToString("N")))
            {
                list.Add(((int)r.Long(0)!.Value, r.Text(1)!, r.Long(2) == 1));
            }
            return list;
        }

        /// <summary>
        /// Where a request's items stand, for the aggregate of a play that froze several (a multi-episode file): it
        /// is Processed only when every item is final and accepted.
        /// </summary>
        public static RequestItemsSummary Summary(ISqlTransaction tx, Guid requestId)
        {
            var r = tx.Query(@"SELECT COUNT(*),
                    COALESCE(SUM(CASE WHEN final = 0 THEN 1 ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN final = 1 AND status IN ('ok', 'already', 'processed', 'found') THEN 1 ELSE 0 END), 0)
                FROM request_items WHERE request_id = $1", requestId.ToString("N"))[0];
            var total = (int)r.Long(0)!.Value;
            var open = (int)r.Long(1)!.Value;
            var accepted = (int)r.Long(2)!.Value;
            return new RequestItemsSummary(total, open, accepted, total - open - accepted);
        }

        private const string Select = "SELECT id, kind, item_id, observed_at, payload, provenance, state, mp_ref, episode_ref, mapping_gen, play_id, created_at, target_key, watch, baseline_key, obs_tick, lost, seq FROM actions";

        private static ActionRecord Read(SqlRow r) => new ActionRecord
        {
            Id = r.Text(0)!, Kind = r.Text(1)!, ItemId = r.Text(2)!, ObservedAt = Time.FromMs(r.Long(3)!.Value), Payload = r.Text(4)!,
            Provenance = (PlayedProvenance)Enum.Parse(typeof(PlayedProvenance), r.Text(5)!), State = r.Text(6)!,
            MpRef = r.Text(7), EpisodeRef = r.Text(8), MappingGeneration = r.Long(9), PlayId = r.Text(10),
            CreatedAt = Time.FromMs(r.Long(11)!.Value), TargetKey = r.Text(12), Watch = r.Long(13) == 1, BaselineKey = r.Text(14),
            ObsTick = r.Long(15)!.Value, Lost = r.Long(16) == 1, Seq = r.Long(17)!.Value,
        };
    }

    /// <summary>Thrown inside a freeze whose actions moved meanwhile: the caller's transaction must roll back.</summary>
    /// <summary>A request's items: how many, how many are still open, and how the final ones ended.</summary>
    public sealed class RequestItemsSummary
    {
        public RequestItemsSummary(int total, int open, int accepted, int refused)
        {
            Total = total;
            Open = open;
            Accepted = accepted;
            Refused = refused;
        }

        public int Total { get; }

        /// <summary>Items without a final answer yet (retried with the same key).</summary>
        public int Open { get; }

        /// <summary>Final ok or already.</summary>
        public int Accepted { get; }

        /// <summary>Final and refused (conflict, invalid, unresolved final): their actions went to review.</summary>
        public int Refused { get; }
    }

    public sealed class FreezeRefusedException : Exception
    {
        public FreezeRefusedException() : base("an action is no longer mapped: nothing was frozen") { }
    }

    /// <summary>A queued request and its bookkeeping.</summary>
    public sealed class OutboxEntry
    {
        public OutboxEntry(FrozenRequest request, string kind, long itemCost, int attempts, string state, string? lastOutcome)
        {
            Request = request;
            Kind = kind;
            ItemCost = itemCost;
            Attempts = attempts;
            State = state;
            LastOutcome = lastOutcome;
        }

        public FrozenRequest Request { get; }
        public string Kind { get; }
        public long ItemCost { get; }
        public int Attempts { get; }
        public string State { get; }

        /// <summary>When it may be sent again (its own Retry-After or backoff).</summary>
        public DateTimeOffset NextAttemptAt { get; internal set; }

        /// <summary>The last outcome as versioned JSON: {"v":1,"kind":...,"code":...}.</summary>
        public string? LastOutcome { get; }

        /// <summary>A send began and its answer is not recorded yet (J1a: committed BEFORE the network).</summary>
        public bool Dispatching { get; internal set; }

        /// <summary>An earlier send may have run (a lost answer, a timeout, a 5xx, a crash mid-send): never cleared by a later refusal.</summary>
        public bool Unknown { get; internal set; }
    }

    /// <summary>
    /// The outbox: frozen requests (exact body and key) persisted before their first send, retried as the identical
    /// request until an outcome finishes them. Every method runs in the caller's transaction.
    /// </summary>
    public static class Outbox
    {
        public const string Pending = "pending";
        public const string Done = "done";
        public const string Review = "review";
        public const string Retired = "retired";

        internal static void Enqueue(ISqlTransaction tx, Scope s, long generation, string kind, FrozenRequest req, long itemCost, DateTimeOffset now)
        {
            tx.Execute(@"INSERT INTO outbox (id, server_user, account, generation, kind, method, path, body, idem_key, item_cost, created_at, next_attempt_at, state)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)",
                req.Id.ToString("N"), s.ServerUser, s.Account, generation, kind, req.Method, req.Path, req.Body, req.IdempotencyKey,
                itemCost, Time.ToMs(req.CreatedAt), Time.ToMs(now), Pending);
        }

        /// <summary>The scope's pending requests of <paramref name="generation"/> due by <paramref name="now"/>, oldest first.</summary>
        public static IReadOnlyList<OutboxEntry> Due(ISqlTransaction tx, Scope s, long generation, DateTimeOffset now, int limit) =>
            Read(tx.Query(Select + @" WHERE server_user = $1 AND account = $2 AND state = $3 AND generation = $4 AND next_attempt_at <= $5
                ORDER BY created_at, rowid LIMIT $6", s.ServerUser, s.Account, Pending, generation, Time.ToMs(now), (long)limit));

        /// <summary>Every pending request of <paramref name="generation"/>, due or not, oldest first.</summary>
        public static IReadOnlyList<OutboxEntry> PendingOf(ISqlTransaction tx, Scope s, long generation) =>
            Read(tx.Query(Select + " WHERE server_user = $1 AND account = $2 AND state = $3 AND generation = $4 ORDER BY created_at, rowid",
                s.ServerUser, s.Account, Pending, generation));

        /// <summary>Pending requests of the same account frozen under an older link: never replayed (receipts are per token); reconciled.</summary>
        public static IReadOnlyList<OutboxEntry> FromOtherGenerations(ISqlTransaction tx, Scope s, long generation) =>
            Read(tx.Query(Select + " WHERE server_user = $1 AND account = $2 AND state = $3 AND generation <> $4 ORDER BY created_at, rowid",
                s.ServerUser, s.Account, Pending, generation));

        /// <summary>Requests held for the person (review) or retired by an account change, for the status page.</summary>
        public static IReadOnlyList<OutboxEntry> ForReview(ISqlTransaction tx, string serverUser, int limit) =>
            Read(tx.Query(Select + " WHERE server_user = $1 AND state IN ($2, $3) ORDER BY created_at, rowid LIMIT $4",
                serverUser, Review, Retired, (long)limit));

        public static bool RecordAttempt(ISqlTransaction tx, Guid id, string outcomeKind, string? code, DateTimeOffset nextAttemptAt) =>
            tx.Execute("UPDATE outbox SET attempts = attempts + 1, last_outcome = $2, next_attempt_at = $3 WHERE id = $1 AND state = $4",
                id.ToString("N"), LinkTransition.OutcomeJson(outcomeKind, code), Time.ToMs(nextAttemptAt), Pending) == 1;

        public static bool Finish(ISqlTransaction tx, Guid id, string state, string outcomeKind, string? code) =>
            tx.Execute("UPDATE outbox SET state = $2, last_outcome = $3 WHERE id = $1 AND state = $4",
                id.ToString("N"), state, LinkTransition.OutcomeJson(outcomeKind, code), Pending) == 1;

        /// <summary>Whether the stored request is still pending (r58: a decision already made about it ends every path to a send).</summary>
        public static bool IsPending(ISqlTransaction tx, Guid id)
        {
            var rows = tx.Query("SELECT state FROM outbox WHERE id = $1", id.ToString("N"));
            return rows.Count == 1 && rows[0].Text(0) == Pending;
        }

        /// <summary>A send begins (J1a, r54 #2): committed before the request leaves, so a crash mid-send is never "never sent".</summary>
        public static void BeginDispatch(ISqlTransaction tx, Guid id) =>
            tx.Execute("UPDATE outbox SET dispatching = 1 WHERE id = $1 AND state = $2", id.ToString("N"), Pending);

        /// <summary>
        /// The send's answer, recorded with its outcome: <paramref name="settled"/> (an authoritative answer: per-item results or
        /// a stored receipt) clears the uncertainty; <paramref name="mayHaveRun"/> (lost, timeout, 5xx, in progress) sets it; a
        /// definitive refusal before admission leaves an earlier uncertainty as it was.
        /// </summary>
        public static void EndDispatch(ISqlTransaction tx, Guid id, bool settled, bool mayHaveRun) =>
            tx.Execute("UPDATE outbox SET dispatching = 0, unknown = CASE WHEN $2 = 1 THEN 0 WHEN $3 = 1 THEN 1 ELSE unknown END WHERE id = $1",
                id.ToString("N"), settled ? 1L : 0L, mayHaveRun ? 1L : 0L);

        /// <summary>Sends that never recorded their answer (the process stopped mid-send): their outcome is unknown.</summary>
        public static int ResolveInterruptedDispatches(ISqlTransaction tx, Scope s) =>
            tx.Execute("UPDATE outbox SET dispatching = 0, unknown = 1 WHERE server_user = $1 AND account = $2 AND dispatching = 1",
                s.ServerUser, s.Account);

        /// <summary>Holds a request back until <paramref name="nextAttemptAt"/> without counting an attempt.</summary>
        public static void Defer(ISqlTransaction tx, Guid id, DateTimeOffset nextAttemptAt) =>
            tx.Execute("UPDATE outbox SET next_attempt_at = $2 WHERE id = $1 AND state = $3", id.ToString("N"), Time.ToMs(nextAttemptAt), Pending);

        /// <summary>
        /// Retires a request none of whose open items can have run (J1a #3b), in the caller's transaction: final items stay
        /// attached (their once-only effects kept); the open items of <paramref name="obsolete"/> actions end Dropped; every
        /// other open item is detached from this request and its action goes back to Pending, to be frozen into a new request
        /// under a new key (this key is never sent again). Returns the moved action ids.
        /// </summary>
        public static IReadOnlyList<string> RetireSuperseded(ISqlTransaction tx, Scope s, Guid id, ISet<string> obsolete, DateTimeOffset now)
        {
            var moved = new List<string>();
            foreach (var (_, actionId, final) in Actions.ItemsOf(tx, id))
            {
                if (final)
                {
                    continue;
                }
                if (obsolete.Contains(actionId))
                {
                    tx.Execute("UPDATE actions SET state = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $6",
                        actionId, s.ServerUser, s.Account, Actions.Dropped, Time.ToMs(now), Actions.Frozen);
                    continue;
                }
                tx.Execute("DELETE FROM request_items WHERE request_id = $1 AND action_id = $2 AND final = 0", id.ToString("N"), actionId);
                tx.Execute("UPDATE actions SET state = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $6",
                    actionId, s.ServerUser, s.Account, Actions.Pending, Time.ToMs(now), Actions.Frozen);
                moved.Add(actionId);
            }
            tx.Execute("UPDATE outbox SET state = $2, last_outcome = $3 WHERE id = $1 AND state = $4", id.ToString("N"), Retired,
                JsonSerializer.Serialize(new Dictionary<string, object?> { ["v"] = 1, ["kind"] = "superseded", ["code"] = null, ["moved"] = moved }), Pending);
            return moved;
        }

        private const string Select = "SELECT id, generation, kind, method, path, body, idem_key, item_cost, created_at, attempts, state, last_outcome, next_attempt_at, dispatching, unknown FROM outbox";

        private static IReadOnlyList<OutboxEntry> Read(IReadOnlyList<SqlRow> rows)
        {
            var list = new List<OutboxEntry>(rows.Count);
            foreach (var r in rows)
            {
                var req = new FrozenRequest(Guid.ParseExact(r.Text(0)!, "N"), r.Text(3)!, r.Text(4)!, r.Blob(5)!, r.Text(6)!,
                    r.Long(1)!.Value, Time.FromMs(r.Long(8)!.Value));
                list.Add(new OutboxEntry(req, r.Text(2)!, r.Long(7)!.Value, (int)r.Long(9)!.Value, r.Text(10)!, r.Text(11))
                {
                    NextAttemptAt = Time.FromMs(r.Long(12)!.Value), Dispatching = r.Long(13) == 1, Unknown = r.Long(14) == 1,
                });
            }
            return list;
        }
    }

    /// <summary>A play's persisted completion (the core's state machine), keyed by the server's play session. Read-only snapshot.</summary>
    public sealed class PlayRecord
    {
        public string Id { get; internal set; } = "";
        public string ItemId { get; internal set; } = "";
        public string SessionId { get; internal set; } = "";
        public CompletionRoute Route { get; internal set; }
        public CompletionState State { get; internal set; }
        public string? ActionId { get; internal set; }
        public Guid? RequestId { get; internal set; }

        /// <summary>The link generation the play started under: its live events go out only under that link (r31 #2).</summary>
        public long Generation { get; internal set; }

        /// <summary>A file covering several episodes: completion-only history, one item per covered episode.</summary>
        public bool Multi { get; internal set; }
    }

    /// <summary>Plays: every transition is a conditional update on the STORED state (r28); a stale snapshot loses.</summary>
    public static class Plays
    {
        /// <summary>
        /// Creates the play at its start, under the link's current generation (the route is chosen there; a
        /// multi-episode file is always History); a repeated start of the session keeps the first.
        /// </summary>
        public static PlayRecord Start(ISqlTransaction tx, Scope s, string itemId, string sessionId, CompletionRoute route, long generation, bool multi,
            DateTimeOffset now)
        {
            if (multi && route != CompletionRoute.History)
            {
                throw new ArgumentException("a multi-episode file completes through history only");
            }
            tx.Execute(@"INSERT INTO plays (id, server_user, account, item_id, session_id, route, state, generation, multi, created_at, updated_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $10) ON CONFLICT (server_user, account, session_id) DO NOTHING",
                Guid.NewGuid().ToString("N"), s.ServerUser, s.Account, itemId, sessionId, route.ToString(),
                CompletionState.NotAttempted.ToString(), generation, multi ? 1L : 0L, Time.ToMs(now));
            return Get(tx, s, sessionId)!;
        }

        public static PlayRecord? Get(ISqlTransaction tx, Scope s, string sessionId) =>
            One(tx.Query(@"SELECT id, item_id, route, state, action_id, request_id, generation, multi, session_id FROM plays
                WHERE server_user = $1 AND account = $2 AND session_id = $3", s.ServerUser, s.Account, sessionId));

        /// <summary>
        /// The account a server session belongs to, whatever the current link (r38): a session started under one
        /// account never becomes another account's play.
        /// </summary>
        public static long? OwnerOf(ISqlTransaction tx, string serverUser, string sessionId)
        {
            var rows = tx.Query("SELECT account FROM plays WHERE server_user = $1 AND session_id = $2 ORDER BY created_at LIMIT 1", serverUser, sessionId);
            return rows.Count == 0 ? (long?)null : rows[0].Long(0);
        }

        /// <summary>The scope's plays in <paramref name="state"/>, oldest first.</summary>
        public static IReadOnlyList<PlayRecord> InState(ISqlTransaction tx, Scope s, CompletionState state, int limit)
        {
            var list = new List<PlayRecord>();
            foreach (var r in tx.Query(@"SELECT id, item_id, route, state, action_id, request_id, generation, multi, session_id FROM plays
                WHERE server_user = $1 AND account = $2 AND state = $3 ORDER BY updated_at, rowid LIMIT $4", s.ServerUser, s.Account, state.ToString(), (long)limit))
            {
                list.Add(One(new[] { r })!);
            }
            return list;
        }

        /// <summary>The play whose completion is the request (null: the request is not a completion).</summary>
        public static PlayRecord? ByRequest(ISqlTransaction tx, Scope s, Guid requestId) =>
            One(tx.Query(@"SELECT id, item_id, route, state, action_id, request_id, generation, multi, session_id FROM plays
                WHERE server_user = $1 AND account = $2 AND request_id = $3", s.ServerUser, s.Account, requestId.ToString("N")));

        private static PlayRecord? One(IReadOnlyList<SqlRow> rows)
        {
            if (rows.Count == 0)
            {
                return null;
            }
            var r = rows[0];
            return new PlayRecord
            {
                Id = r.Text(0)!, ItemId = r.Text(1)!, SessionId = r.Text(8)!,
                Route = (CompletionRoute)Enum.Parse(typeof(CompletionRoute), r.Text(2)!),
                State = (CompletionState)Enum.Parse(typeof(CompletionState), r.Text(3)!),
                ActionId = r.Text(4),
                RequestId = r.IsNull(5) ? (Guid?)null : Guid.ParseExact(r.Text(5)!, "N"),
                Generation = r.Long(6)!.Value, Multi = r.Long(7) == 1,
            };
        }

        /// <summary>
        /// Freezes the play's completion (the core's BeginAttempt): the play's NotAttempted -> Attempted transition
        /// FIRST, conditional on the stored state; only if it wins, the completion action(s) are frozen into the one
        /// request (outbox row + a request item each) in the same transaction: one action for a single item, every
        /// covered episode's action in order for a multi-episode file (the play keeps the first action id; the
        /// request's items hold them all). False = another handler already froze this play: nothing was written,
        /// and the caller reloads and retries the stored request.
        /// </summary>
        public static bool BeginAttempt(ISqlTransaction tx, Scope s, long generation, string playId, IReadOnlyList<string> actionIds, string kind,
            FrozenRequest req, long itemCost, DateTimeOffset now)
        {
            if (actionIds.Count == 0)
            {
                throw new ArgumentException("a completion freezes at least one action");
            }
            if (tx.Execute(@"UPDATE plays SET state = $4, action_id = $5, request_id = $6, updated_at = $7
                WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $8",
                playId, s.ServerUser, s.Account, CompletionState.Attempted.ToString(), actionIds[0], req.Id.ToString("N"), Time.ToMs(now),
                CompletionState.NotAttempted.ToString()) != 1)
            {
                return false;
            }
            Actions.Freeze(tx, s, generation, kind, req, itemCost, actionIds, now);
            return true;
        }

        /// <summary>
        /// Links the play's completion action(s) at its stop, once: false if the play already has one (a repeated stop)
        /// or moved on; the caller then rolls back the actions it recorded.
        /// </summary>
        public static bool SetCompletion(ISqlTransaction tx, Scope s, string playId, string firstActionId, DateTimeOffset now) =>
            tx.Execute(@"UPDATE plays SET action_id = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3
                AND action_id IS NULL AND state = $6", playId, s.ServerUser, s.Account, firstActionId, Time.ToMs(now),
                CompletionState.NotAttempted.ToString()) == 1;

        /// <summary>Switches a never-attempted play's route (the core allows it only there); false if the stored play moved on.</summary>
        public static bool SwitchRoute(ISqlTransaction tx, Scope s, string playId, CompletionRoute route, DateTimeOffset now) =>
            tx.Execute("UPDATE plays SET route = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $6",
                playId, s.ServerUser, s.Account, route.ToString(), Time.ToMs(now), CompletionState.NotAttempted.ToString()) == 1;

        /// <summary>Moves the stored state from <paramref name="from"/> to <paramref name="to"/>; false if it was not <paramref name="from"/>.</summary>
        public static bool Transition(ISqlTransaction tx, Scope s, string playId, CompletionState from, CompletionState to, DateTimeOffset now) =>
            tx.Execute("UPDATE plays SET state = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $6",
                playId, s.ServerUser, s.Account, to.ToString(), Time.ToMs(now), from.ToString()) == 1;
    }

    /// <summary>The last reconciled values of an item's field (favorites, ratings), JSON-encoded, per account.</summary>
    /// <summary>
    /// The comparison values of a field's first reconciliation (r38), kept from its first planning until a real baseline
    /// is written: a refusal and a later replan compare with what both sides were when the change was first seen,
    /// never with Movie Paradise's newer value. Not an acknowledged baseline.
    /// </summary>
    public static class Snapshots
    {
        public static FieldBaseline<T>? Get<T>(ISqlTransaction tx, Scope s, string itemKey, string field)
        {
            var rows = tx.Query(@"SELECT mp_value, server_value FROM field_snapshots
                WHERE server_user = $1 AND account = $2 AND item_key = $3 AND field = $4", s.ServerUser, s.Account, itemKey, field);
            return rows.Count == 0 ? (FieldBaseline<T>?)null
                : new FieldBaseline<T>(JsonSerializer.Deserialize<T>(rows[0].Text(0)!)!, JsonSerializer.Deserialize<T>(rows[0].Text(1)!)!);
        }

        /// <summary>Records the snapshot unless one exists (the first planning's values win).</summary>
        public static FieldBaseline<T> GetOrPut<T>(ISqlTransaction tx, Scope s, string itemKey, string field, FieldBaseline<T> first)
        {
            tx.Execute(@"INSERT INTO field_snapshots (server_user, account, item_key, field, mp_value, server_value) VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (server_user, account, item_key, field) DO NOTHING",
                s.ServerUser, s.Account, itemKey, field, JsonSerializer.Serialize(first.Mp), JsonSerializer.Serialize(first.Server));
            return Get<T>(tx, s, itemKey, field)!.Value;
        }
    }

    public static class Baselines
    {
        /// <summary>
        /// The reconciled pair of an item key and field. With <paramref name="targetKey"/>, a pair reconciled against ANOTHER
        /// target (the item's identity changed since, r50) is unknown: a pair answers only for its own target.
        /// </summary>
        public static FieldBaseline<T> Get<T>(ISqlTransaction tx, Scope s, string itemKey, string field, string? targetKey = null)
        {
            var rows = tx.Query(@"SELECT mp_value, server_value, target_key FROM field_baselines
                WHERE server_user = $1 AND account = $2 AND item_key = $3 AND field = $4", s.ServerUser, s.Account, itemKey, field);
            if (rows.Count == 0 || (targetKey != null && rows[0].Text(2) != null && rows[0].Text(2) != targetKey))
            {
                return default;
            }
            return new FieldBaseline<T>(Decode<T>(rows[0].Text(0)), Decode<T>(rows[0].Text(1)));
        }

        /// <summary>
        /// Carries the pairs of <paramref name="fromKey"/> reconciled against <paramref name="targetKey"/> to
        /// <paramref name="toKey"/> (an item whose user-data group changed, r50), as they are (values, tick, target): a pair of
        /// the target replaces one of another target; between two of the same target the newer wins.
        /// </summary>
        public static void Inherit(ISqlTransaction tx, Scope s, string fromKey, string toKey, string targetKey) =>
            tx.Execute(@"INSERT INTO field_baselines (server_user, account, item_key, field, mp_value, server_value, tick, target_key)
                SELECT server_user, account, $4, field, mp_value, server_value, tick, target_key FROM field_baselines
                WHERE server_user = $1 AND account = $2 AND item_key = $3 AND (target_key = $5 OR target_key IS NULL)
                ON CONFLICT (server_user, account, item_key, field) DO UPDATE SET mp_value = excluded.mp_value, server_value = excluded.server_value,
                    tick = excluded.tick, target_key = excluded.target_key
                WHERE excluded.tick > field_baselines.tick OR field_baselines.target_key IS NOT excluded.target_key",
                s.ServerUser, s.Account, fromKey, toKey, targetKey);

        /// <summary>
        /// Writes the reconciled pair of a server item (Emby: its user-data group) and field: the ONE reconciliation history
        /// both halves of the sync read (C4b v4). The field's first-comparison snapshot is no longer needed. Returns the
        /// tick it was written at.
        /// </summary>
        public static long Put<T>(ISqlTransaction tx, Scope s, string itemKey, string field, FieldBaseline<T> b, string? targetKey = null)
        {
            var tick = Ticks.Next(tx);
            tx.Execute("DELETE FROM field_snapshots WHERE server_user = $1 AND account = $2 AND item_key = $3 AND field = $4",
                s.ServerUser, s.Account, itemKey, field);
            tx.Execute(@"INSERT INTO field_baselines (server_user, account, item_key, field, mp_value, server_value, tick, target_key) VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                ON CONFLICT (server_user, account, item_key, field) DO UPDATE SET mp_value = excluded.mp_value, server_value = excluded.server_value,
                    tick = excluded.tick, target_key = COALESCE(excluded.target_key, field_baselines.target_key)",
                s.ServerUser, s.Account, itemKey, field, JsonSerializer.Serialize(b.Mp), JsonSerializer.Serialize(b.Server), tick, targetKey);
            return tick;
        }

        /// <summary>
        /// The pairs of a field recorded for a title's targets (the title "mp:&lt;id&gt;" and its episodes "mp:&lt;id&gt;/ep:..."):
        /// (item key, target key, MP side as JSON). They outlive the replica's title, so a deleted title's projections can still be
        /// verified and cleared (r48).
        /// </summary>
        public static IReadOnlyList<(string ItemKey, string TargetKey, string? MpJson, string? ServerJson)> OfTitle(ISqlTransaction tx, Scope s, long mediaId, string field)
        {
            var list = new List<(string, string, string?, string?)>();
            var title = "mp:" + mediaId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var r in tx.Query(@"SELECT item_key, target_key, mp_value, server_value FROM field_baselines WHERE server_user = $1 AND account = $2
                AND field = $3 AND (target_key = $4 OR target_key LIKE $5) ORDER BY item_key", s.ServerUser, s.Account, field, title, title + "/%"))
            {
                list.Add((r.Text(0)!, r.Text(1)!, r.Text(2), r.Text(3)));
            }
            return list;
        }

        /// <summary>
        /// Writes the pair only if it was not written after <paramref name="sinceTick"/> (r43: an older application's
        /// finalization never replaces a newer pair). True when written.
        /// </summary>
        public static bool PutIfNotNewer<T>(ISqlTransaction tx, Scope s, string itemKey, string field, FieldBaseline<T> b, long sinceTick, string? targetKey = null)
        {
            var rows = tx.Query("SELECT tick FROM field_baselines WHERE server_user = $1 AND account = $2 AND item_key = $3 AND field = $4",
                s.ServerUser, s.Account, itemKey, field);
            if (rows.Count == 1 && rows[0].Long(0)!.Value > sinceTick)
            {
                return false;
            }
            Put(tx, s, itemKey, field, b, targetKey);
            return true;
        }

        private static T Decode<T>(string? json) => json == null ? default! : JsonSerializer.Deserialize<T>(json)!;
    }

    public sealed class MappingRecord
    {
        public string? MpRef { get; set; }
        public string? EpisodeRef { get; set; }
        public long Generation { get; set; }

        /// <summary>mapped, unresolved, ambiguous, unsupported.</summary>
        public string State { get; set; } = "";
    }

    /// <summary>
    /// The server item -> Movie Paradise target mappings. Each change of an item's target bumps its generation, so an
    /// action mapped under an older generation (an id change, a merge) is known to need remapping before it is sent.
    /// </summary>
    public static class Mappings
    {
        public static MappingRecord? Get(ISqlTransaction tx, Scope s, string serverItemId)
        {
            var rows = tx.Query(@"SELECT mp_ref, episode_ref, generation, state FROM mappings
                WHERE server_user = $1 AND account = $2 AND server_item_id = $3", s.ServerUser, s.Account, serverItemId);
            return rows.Count == 0 ? null : new MappingRecord
            {
                MpRef = rows[0].Text(0), EpisodeRef = rows[0].Text(1), Generation = rows[0].Long(2)!.Value, State = rows[0].Text(3)!,
            };
        }

        /// <summary>Sets an item's mapping; the generation moves only when the target or state changes. Returns the current generation.</summary>
        public static long Put(ISqlTransaction tx, Scope s, string serverItemId, string? mpRef, string? episodeRef, string state, DateTimeOffset now)
        {
            var cur = Get(tx, s, serverItemId);
            if (cur != null && cur.MpRef == mpRef && cur.EpisodeRef == episodeRef && cur.State == state)
            {
                return cur.Generation;
            }
            var gen = (cur?.Generation ?? 0) + 1;
            tx.Execute(@"INSERT INTO mappings (server_user, account, server_item_id, mp_ref, episode_ref, generation, state, updated_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                ON CONFLICT (server_user, account, server_item_id) DO UPDATE SET mp_ref = excluded.mp_ref, episode_ref = excluded.episode_ref,
                    generation = excluded.generation, state = excluded.state, updated_at = excluded.updated_at",
                s.ServerUser, s.Account, serverItemId, mpRef, episodeRef, gen, state, Time.ToMs(now));
            return gen;
        }
    }

    /// <summary>Unresolved conflicts shown on the status page (a discarded server proposal, an unresolved mapping, a refused unwatch).</summary>
    public static class Conflicts
    {
        public static string Add(ISqlTransaction tx, Scope s, string itemKey, string kind, string detailJson, DateTimeOffset now)
        {
            var id = Guid.NewGuid().ToString("N");
            tx.Execute(@"INSERT INTO conflicts (id, server_user, account, item_key, kind, detail, created_at) VALUES ($1, $2, $3, $4, $5, $6, $7)",
                id, s.ServerUser, s.Account, itemKey, kind, detailJson, Time.ToMs(now));
            return id;
        }

        /// <summary>One open report per item and kind (a repeated cause adds nothing while the first is open).</summary>
        public static void AddOnce(ISqlTransaction tx, Scope s, string itemKey, string kind, string detailJson, DateTimeOffset now)
        {
            if (tx.Query("SELECT 1 FROM conflicts WHERE server_user = $1 AND account = $2 AND item_key = $3 AND kind = $4 AND resolved_at IS NULL LIMIT 1",
                s.ServerUser, s.Account, itemKey, kind).Count == 0)
            {
                Add(tx, s, itemKey, kind, detailJson, now);
            }
        }

        public static IReadOnlyList<(string Id, string ItemKey, string Kind, string Detail)> Open(ISqlTransaction tx, Scope s, int limit)
        {
            var list = new List<(string, string, string, string)>();
            foreach (var r in tx.Query(@"SELECT id, item_key, kind, detail FROM conflicts WHERE server_user = $1 AND account = $2
                AND resolved_at IS NULL ORDER BY created_at, rowid LIMIT $3", s.ServerUser, s.Account, (long)limit))
            {
                list.Add((r.Text(0)!, r.Text(1)!, r.Text(2)!, r.Text(3)!));
            }
            return list;
        }

        public static bool Resolve(ISqlTransaction tx, Scope s, string id, DateTimeOffset now) =>
            tx.Execute("UPDATE conflicts SET resolved_at = $4 WHERE id = $1 AND server_user = $2 AND account = $3 AND resolved_at IS NULL",
                id, s.ServerUser, s.Account, Time.ToMs(now)) == 1;
    }

    public sealed class FeedState
    {
        public string? Epoch { get; set; }
        public string? ReceivedCursor { get; set; }
        public bool CaughtUp { get; set; }
        public bool Bootstrapped { get; set; }
    }

    public sealed class FeedPage
    {
        public FeedPage(long seq, string cursorAfter, byte[] body)
        {
            Seq = seq;
            CursorAfter = cursorAfter;
            Body = body;
        }

        public long Seq { get; }
        public string CursorAfter { get; }
        public byte[] Body { get; }
    }

    /// <summary>
    /// The change feed's two checkpoints, per account: received (a page stored WITH its cursor, in one transaction)
    /// and applied (a page's work done). A stored, unapplied page is the persisted obligation the sync loop finishes first.
    /// </summary>
    public static class Feed
    {
        public static FeedState State(ISqlTransaction tx, Scope s)
        {
            var rows = tx.Query("SELECT epoch, received_cursor, caught_up, bootstrapped FROM feed_state WHERE server_user = $1 AND account = $2",
                s.ServerUser, s.Account);
            if (rows.Count == 0)
            {
                return new FeedState();
            }
            var r = rows[0];
            return new FeedState { Epoch = r.Text(0), ReceivedCursor = r.Text(1), CaughtUp = r.Long(2) == 1, Bootstrapped = r.Long(3) == 1 };
        }

        public static long Receive(ISqlTransaction tx, Scope s, string? epoch, string cursorAfter, bool caughtUp, byte[] body)
        {
            var seq = tx.Query("SELECT COALESCE(MAX(seq), 0) + 1 FROM feed_pages WHERE server_user = $1 AND account = $2",
                s.ServerUser, s.Account)[0].Long(0)!.Value;
            // The page belongs to the replica being filled (a rebuild's, else the current one) and to the traversal
            // that asked for it (Replica.BeginTraversal); its caught_up moves the coverage fence when it is folded.
            tx.Execute(@"INSERT INTO feed_pages (server_user, account, seq, cursor_after, body, replica, traversal_tick, caught_up)
                VALUES ($1, $2, $3, $4, $5,
                    COALESCE((SELECT COALESCE(building, replica) FROM feed_state WHERE server_user = $1 AND account = $2), 0),
                    COALESCE((SELECT traversal_tick FROM feed_state WHERE server_user = $1 AND account = $2), 0), $6)",
                s.ServerUser, s.Account, seq, cursorAfter, body, caughtUp ? 1L : 0L);
            tx.Execute(@"INSERT INTO feed_state (server_user, account, epoch, received_cursor, caught_up) VALUES ($1, $2, $3, $4, $5)
                ON CONFLICT (server_user, account) DO UPDATE SET epoch = excluded.epoch, received_cursor = excluded.received_cursor,
                    caught_up = excluded.caught_up",
                s.ServerUser, s.Account, epoch, cursorAfter, caughtUp ? 1L : 0L);
            return seq;
        }

        public static FeedPage? NextUnapplied(ISqlTransaction tx, Scope s)
        {
            var rows = tx.Query(@"SELECT seq, cursor_after, body FROM feed_pages WHERE server_user = $1 AND account = $2 AND applied = 0
                ORDER BY seq LIMIT 1", s.ServerUser, s.Account);
            return rows.Count == 0 ? null : new FeedPage(rows[0].Long(0)!.Value, rows[0].Text(1)!, rows[0].Blob(2)!);
        }

        public static void MarkApplied(ISqlTransaction tx, Scope s, long seq)
        {
            tx.Execute("UPDATE feed_pages SET applied = 1 WHERE server_user = $1 AND account = $2 AND seq = $3", s.ServerUser, s.Account, seq);
            tx.Execute("DELETE FROM feed_pages WHERE server_user = $1 AND account = $2 AND applied = 1 AND seq < $3", s.ServerUser, s.Account, seq);
        }

        public static void MarkBootstrapped(ISqlTransaction tx, Scope s) =>
            tx.Execute(@"INSERT INTO feed_state (server_user, account, bootstrapped) VALUES ($1, $2, 1)
                ON CONFLICT (server_user, account) DO UPDATE SET bootstrapped = 1", s.ServerUser, s.Account);
    }

    /// <summary>
    /// Pending server applications, per account: recorded BEFORE the save (preimage and expected value), so the
    /// server's own callback for that save is recognized as ours (never exported) and a crash between the record and
    /// the save is detectable.
    /// </summary>
    public static class PendingApplications
    {
        /// <summary>
        /// Records an application before its save. A played application that projects the watched summary also carries the
        /// MP summary applied and the server summary expected after the save (E-b): they finalize with the watched pair.
        /// </summary>
        public static Guid Add(ISqlTransaction tx, Scope s, string itemId, string field, string? preimage, string? expected, DateTimeOffset now,
            string? itemKey = null, string? mpValue = null, string? targetKey = null, string? summaryMp = null, string? summaryExpected = null)
        {
            var id = Guid.NewGuid();
            tx.Execute(@"INSERT INTO pending_applications (id, server_user, account, item_id, field, preimage, expected, created_at, created_tick, item_key, mp_value,
                target_key, summary_mp, summary_expected) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)",
                id.ToString("N"), s.ServerUser, s.Account, itemId, field, preimage, expected, Time.ToMs(now), Ticks.Next(tx), itemKey, mpValue, targetKey,
                summaryMp, summaryExpected);
            return id;
        }

        /// <summary>One pending application, as recovery and finalization read it.</summary>
        public sealed class Pending
        {
            public Guid Id;
            public string ItemId = "";
            public string Field = "";
            public string? Expected;
            public string? ItemKey;
            public string? MpValue;
            public string? TargetKey;
            public long CreatedTick;
            public bool Acknowledged;
            public string? SummaryExpected;
        }

        /// <summary>
        /// Whether an application of this field on this item is still outstanding (r48): until it is finalized or recovered,
        /// neither half decides the field (the pair it will move is not known yet).
        /// </summary>
        public static bool Exists(ISqlTransaction tx, Scope s, string itemId, string field) =>
            tx.Query("SELECT 1 FROM pending_applications WHERE server_user = $1 AND account = $2 AND item_id = $3 AND field = $4 LIMIT 1",
                s.ServerUser, s.Account, itemId, field).Count > 0;

        /// <summary>An application still outstanding whose finalization goes to this reconciliation key.</summary>
        public static bool UnderKey(ISqlTransaction tx, Scope s, string itemKey) =>
            tx.Query("SELECT 1 FROM pending_applications WHERE server_user = $1 AND account = $2 AND item_key = $3 LIMIT 1",
                s.ServerUser, s.Account, itemKey).Count > 0;

        /// <summary>The scope's pending applications created before <paramref name="before"/>, oldest first.</summary>
        public static IReadOnlyList<Pending> Older(ISqlTransaction tx, Scope s, DateTimeOffset before)
        {
            var list = new List<Pending>();
            foreach (var r in tx.Query(@"SELECT id, item_id, field, expected, item_key, mp_value, target_key, created_tick, acknowledged_at, summary_expected
                FROM pending_applications WHERE server_user = $1 AND account = $2 AND created_at < $3 ORDER BY created_at, rowid", s.ServerUser, s.Account, Time.ToMs(before)))
            {
                list.Add(new Pending
                {
                    Id = Guid.ParseExact(r.Text(0)!, "N"), ItemId = r.Text(1)!, Field = r.Text(2)!, Expected = r.Text(3), ItemKey = r.Text(4),
                    MpValue = r.Text(5), TargetKey = r.Text(6), CreatedTick = r.Long(7)!.Value, Acknowledged = !r.IsNull(8), SummaryExpected = r.Text(9),
                });
            }
            return list;
        }

        /// <summary>
        /// Acknowledges, from a save's callback, only the pending applications that save itself carried (r49: an unrelated
        /// save of the same item never acknowledges an application that never happened). Not deleted: the applier finalizes
        /// it after the save, and recovery finalizes an acknowledged one. True when one was acknowledged.
        /// </summary>
        public static bool AcknowledgeIds(ISqlTransaction tx, Scope s, IReadOnlyCollection<Guid> ids, string itemId, string field, DateTimeOffset now)
        {
            var any = false;
            foreach (var id in ids)
            {
                any |= tx.Execute(@"UPDATE pending_applications SET acknowledged_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3 AND item_id = $4
                    AND field = $6 AND acknowledged_at IS NULL", id.ToString("N"), s.ServerUser, s.Account, itemId, Time.ToMs(now), field) == 1;
            }
            return any;
        }

        /// <summary>Consumes a pending application of this field whose expected value is the observed one (recovery's read-back).</summary>
        public static bool ConsumeMatch(ISqlTransaction tx, Scope s, string itemId, string field, string? observed)
        {
            var rows = tx.Query(@"SELECT id, expected FROM pending_applications WHERE server_user = $1 AND account = $2 AND item_id = $3 AND field = $4
                ORDER BY created_at, rowid", s.ServerUser, s.Account, itemId, field);
            foreach (var r in rows)
            {
                if (string.Equals(r.Text(1), observed, StringComparison.Ordinal))
                {
                    tx.Execute("DELETE FROM pending_applications WHERE id = $1", r.Text(0)!);
                    return true;
                }
            }
            return false;
        }

        public static IReadOnlyList<(Guid Id, string ItemId, string Field, string? Preimage, string? Expected)> Stale(ISqlTransaction tx, Scope s, DateTimeOffset before)
        {
            var list = new List<(Guid, string, string, string?, string?)>();
            foreach (var r in tx.Query(@"SELECT id, item_id, field, preimage, expected FROM pending_applications
                WHERE server_user = $1 AND account = $2 AND created_at < $3 ORDER BY created_at", s.ServerUser, s.Account, Time.ToMs(before)))
            {
                list.Add((Guid.ParseExact(r.Text(0)!, "N"), r.Text(1)!, r.Text(2)!, r.Text(3), r.Text(4)));
            }
            return list;
        }

        public static void Remove(ISqlTransaction tx, Guid id) => tx.Execute("DELETE FROM pending_applications WHERE id = $1", id.ToString("N"));
    }
}
