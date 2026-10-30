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

        internal static ConnectionRecord? Load(ISqlTransaction tx, string serverUser)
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
    /// when the account changes, the old account's incoming work (feed state and pages, pending server applications,
    /// field baselines, mappings) is deleted and its outgoing work (open actions, pending requests, open plays) is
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
                foreach (var table in new[] { "feed_state", "feed_pages", "pending_applications", "field_baselines", "mappings" })
                {
                    tx.Execute("DELETE FROM " + table + " WHERE server_user = $1 AND account = $2", serverUser, old);
                }
                retired = tx.Execute("UPDATE outbox SET state = $3, last_outcome = $4 WHERE server_user = $1 AND account = $2 AND state = $5",
                    serverUser, old, Outbox.Retired, OutcomeJson("retired", "account_changed"), Outbox.Pending);
                tx.Execute("UPDATE actions SET state = $3, updated_at = $4 WHERE server_user = $1 AND account = $2 AND state IN ($5, $6, $7)",
                    serverUser, old, Actions.Retired, Time.ToMs(now), Actions.Pending, Actions.Mapped, Actions.Frozen);
                tx.Execute("UPDATE plays SET state = $3, updated_at = $4 WHERE server_user = $1 AND account = $2 AND state IN ($5, $6)",
                    serverUser, old, CompletionState.Review.ToString(), Time.ToMs(now),
                    CompletionState.NotAttempted.ToString(), CompletionState.Attempted.ToString());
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
            PlayedProvenance provenance, DateTimeOffset now)
        {
            var id = Guid.NewGuid().ToString("N");
            tx.Execute(@"INSERT INTO actions (id, server_user, account, kind, item_id, observed_at, payload, provenance, state, created_at, updated_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $10)",
                id, s.ServerUser, s.Account, kind, itemId, Time.ToMs(observedAt), payload, provenance.ToString(), Pending, Time.ToMs(now));
            return id;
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

        /// <summary>Maps a pending action (or remaps a mapped one) to its exact target under a mapping generation.</summary>
        public static bool Map(ISqlTransaction tx, Scope s, string id, string mpRef, string? episodeRef, long mappingGeneration, DateTimeOffset now) =>
            tx.Execute(@"UPDATE actions SET state = $4, mp_ref = $5, episode_ref = $6, mapping_gen = $7, updated_at = $8
                WHERE id = $1 AND server_user = $2 AND account = $3 AND state IN ($9, $4)",
                id, s.ServerUser, s.Account, Mapped, mpRef, episodeRef, mappingGeneration, Time.ToMs(now), Pending) == 1;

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
            IReadOnlyList<string> actionIdsByIndex, DateTimeOffset now)
        {
            for (var i = 0; i < actionIdsByIndex.Count; i++)
            {
                if (tx.Execute(@"UPDATE actions SET state = $4, updated_at = $5 WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $6",
                    actionIdsByIndex[i], s.ServerUser, s.Account, Frozen, Time.ToMs(now), Mapped) != 1)
                {
                    throw new FreezeRefusedException();
                }
                tx.Execute("INSERT INTO request_items (request_id, item_index, action_id) VALUES ($1, $2, $3)",
                    req.Id.ToString("N"), (long)i, actionIdsByIndex[i]);
            }
            Outbox.Enqueue(tx, s, generation, kind, req, itemCost, now);
            return true;
        }

        /// <summary>One request item's final or retryable answer; a final one ends its action (done, or review when refused).</summary>
        public static void RecordItemOutcome(ISqlTransaction tx, Guid requestId, int index, string status, string? reason, bool final, bool needsReview, DateTimeOffset now)
        {
            tx.Execute("UPDATE request_items SET status = $3, reason = $4, final = $5 WHERE request_id = $1 AND item_index = $2",
                requestId.ToString("N"), (long)index, status, reason, final ? 1L : 0L);
            if (final)
            {
                tx.Execute(@"UPDATE actions SET state = $2, updated_at = $3 WHERE state = $4
                    AND id = (SELECT action_id FROM request_items WHERE request_id = $1 AND item_index = $5)",
                    requestId.ToString("N"), needsReview ? Review : Done, Time.ToMs(now), Frozen, (long)index);
            }
        }

        private const string Select = "SELECT id, kind, item_id, observed_at, payload, provenance, state, mp_ref, episode_ref, mapping_gen FROM actions";

        private static ActionRecord Read(SqlRow r) => new ActionRecord
        {
            Id = r.Text(0)!, Kind = r.Text(1)!, ItemId = r.Text(2)!, ObservedAt = Time.FromMs(r.Long(3)!.Value), Payload = r.Text(4)!,
            Provenance = (PlayedProvenance)Enum.Parse(typeof(PlayedProvenance), r.Text(5)!), State = r.Text(6)!,
            MpRef = r.Text(7), EpisodeRef = r.Text(8), MappingGeneration = r.Long(9),
        };
    }

    /// <summary>Thrown inside a freeze whose actions moved meanwhile: the caller's transaction must roll back.</summary>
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

        /// <summary>The last outcome as versioned JSON: {"v":1,"kind":...,"code":...}.</summary>
        public string? LastOutcome { get; }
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

        private const string Select = "SELECT id, generation, kind, method, path, body, idem_key, item_cost, created_at, attempts, state, last_outcome FROM outbox";

        private static IReadOnlyList<OutboxEntry> Read(IReadOnlyList<SqlRow> rows)
        {
            var list = new List<OutboxEntry>(rows.Count);
            foreach (var r in rows)
            {
                var req = new FrozenRequest(Guid.ParseExact(r.Text(0)!, "N"), r.Text(3)!, r.Text(4)!, r.Blob(5)!, r.Text(6)!,
                    r.Long(1)!.Value, Time.FromMs(r.Long(8)!.Value));
                list.Add(new OutboxEntry(req, r.Text(2)!, r.Long(7)!.Value, (int)r.Long(9)!.Value, r.Text(10)!, r.Text(11)));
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
    }

    /// <summary>Plays: every transition is a conditional update on the STORED state (r28); a stale snapshot loses.</summary>
    public static class Plays
    {
        /// <summary>Creates the play at its start (the route is chosen there); a repeated start of the session keeps the first.</summary>
        public static PlayRecord Start(ISqlTransaction tx, Scope s, string itemId, string sessionId, CompletionRoute route, DateTimeOffset now)
        {
            tx.Execute(@"INSERT INTO plays (id, server_user, account, item_id, session_id, route, state, created_at, updated_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $8) ON CONFLICT (server_user, account, session_id) DO NOTHING",
                Guid.NewGuid().ToString("N"), s.ServerUser, s.Account, itemId, sessionId, route.ToString(),
                CompletionState.NotAttempted.ToString(), Time.ToMs(now));
            return Get(tx, s, sessionId)!;
        }

        public static PlayRecord? Get(ISqlTransaction tx, Scope s, string sessionId)
        {
            var rows = tx.Query("SELECT id, item_id, route, state, action_id, request_id FROM plays WHERE server_user = $1 AND account = $2 AND session_id = $3",
                s.ServerUser, s.Account, sessionId);
            if (rows.Count == 0)
            {
                return null;
            }
            var r = rows[0];
            return new PlayRecord
            {
                Id = r.Text(0)!, ItemId = r.Text(1)!, SessionId = sessionId,
                Route = (CompletionRoute)Enum.Parse(typeof(CompletionRoute), r.Text(2)!),
                State = (CompletionState)Enum.Parse(typeof(CompletionState), r.Text(3)!),
                ActionId = r.Text(4),
                RequestId = r.IsNull(5) ? (Guid?)null : Guid.ParseExact(r.Text(5)!, "N"),
            };
        }

        /// <summary>
        /// Freezes the play's completion (the core's BeginAttempt): the play's NotAttempted -> Attempted transition
        /// FIRST, conditional on the stored state; only if it wins, the completion action is frozen into the request
        /// (outbox row + request item) in the same transaction. False = another handler already froze this play:
        /// nothing was written, and the caller reloads and retries the stored request.
        /// </summary>
        public static bool BeginAttempt(ISqlTransaction tx, Scope s, long generation, string playId, string actionId, string kind,
            FrozenRequest req, long itemCost, DateTimeOffset now)
        {
            if (tx.Execute(@"UPDATE plays SET state = $4, action_id = $5, request_id = $6, updated_at = $7
                WHERE id = $1 AND server_user = $2 AND account = $3 AND state = $8",
                playId, s.ServerUser, s.Account, CompletionState.Attempted.ToString(), actionId, req.Id.ToString("N"), Time.ToMs(now),
                CompletionState.NotAttempted.ToString()) != 1)
            {
                return false;
            }
            Actions.Freeze(tx, s, generation, kind, req, itemCost, new[] { actionId }, now);
            return true;
        }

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
    public static class Baselines
    {
        public static FieldBaseline<T> Get<T>(ISqlTransaction tx, Scope s, string itemKey, string field)
        {
            var rows = tx.Query(@"SELECT mp_value, server_value FROM field_baselines
                WHERE server_user = $1 AND account = $2 AND item_key = $3 AND field = $4", s.ServerUser, s.Account, itemKey, field);
            return rows.Count == 0 ? default : new FieldBaseline<T>(Decode<T>(rows[0].Text(0)), Decode<T>(rows[0].Text(1)));
        }

        public static void Put<T>(ISqlTransaction tx, Scope s, string itemKey, string field, FieldBaseline<T> b)
        {
            tx.Execute(@"INSERT INTO field_baselines (server_user, account, item_key, field, mp_value, server_value) VALUES ($1, $2, $3, $4, $5, $6)
                ON CONFLICT (server_user, account, item_key, field) DO UPDATE SET mp_value = excluded.mp_value, server_value = excluded.server_value",
                s.ServerUser, s.Account, itemKey, field, JsonSerializer.Serialize(b.Mp), JsonSerializer.Serialize(b.Server));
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
            tx.Execute("INSERT INTO feed_pages (server_user, account, seq, cursor_after, body) VALUES ($1, $2, $3, $4, $5)",
                s.ServerUser, s.Account, seq, cursorAfter, body);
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
        public static Guid Add(ISqlTransaction tx, Scope s, string itemId, string field, string? preimage, string? expected, DateTimeOffset now)
        {
            var id = Guid.NewGuid();
            tx.Execute(@"INSERT INTO pending_applications (id, server_user, account, item_id, field, preimage, expected, created_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", id.ToString("N"), s.ServerUser, s.Account, itemId, field, preimage, expected, Time.ToMs(now));
            return id;
        }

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
