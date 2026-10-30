using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>The plugin's claim on the account is gone (403 integration_released): the person links again.</summary>
    public sealed class IntegrationReleasedException : Exception
    {
        public IntegrationReleasedException() : base("the plugin was unlinked from the account: link it again") { }
    }

    /// <summary>
    /// Sends the outbox (C4 design v4, step 6) under the user's link gate: each due request of the current generation,
    /// identical every time (body and key), paced by its class; its answer is recorded in ONE transaction before the
    /// gate is released. An item moves to final once (Actions.RecordItemOutcome), and only that first final answer
    /// runs its side effects: a field write's acknowledgement and baseline, a requeue of a state_changed refusal held
    /// until the replica covers it, a completion's play state (the aggregate of all its items). A play whose replay
    /// protection is gone (or whose account lost Premium mid-attempt) is reconciled against the replica, never re-sent
    /// by the other route; requests of an older link are reconciled too, never replayed.
    /// </summary>
    public sealed class OutboxRunner
    {
        /// <summary>A play within this distance of the stop is the same watch (the API's own dedupe interval).</summary>
        public static readonly TimeSpan SamePlay = TimeSpan.FromMinutes(10);

        private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(30);
        private const int DuePerRun = 20;

        private readonly ISqlDatabase _db;
        private readonly Scope _scope;
        private readonly BoundSender _sender;
        private readonly Pacer _pacer;
        private readonly IMediaServerHost _host;
        private readonly Func<DateTimeOffset> _now;

        /// <summary>While P-6 blocks the user, frozen requests wait this long before the next look.</summary>
        public static readonly TimeSpan BlockedWait = TimeSpan.FromMinutes(5);

        public OutboxRunner(ISqlDatabase db, Scope scope, BoundSender sender, Pacer pacer, IMediaServerHost host, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _scope = scope;
            _sender = sender;
            _pacer = pacer;
            _host = host;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>Sends what is due; returns when it should run again (null: nothing pending).</summary>
        public async Task<DateTimeOffset?> RunAsync(GateHold hold, LinkBinding link, CancellationToken ct)
        {
            hold.Require(_scope.ServerUser);
            In(tx => RetireOtherGenerations(tx, link.Generation));
            In(ReconcilePlays);
            // The first requests that may actually go now, past any the pacing holds back (r39: a backlog of big writes
            // never starves a small one the day's balance still covers).
            var eligible = In(tx => Outbox.PendingOf(tx, _scope, link.Generation)).Where(e => Eligible(e) <= _now()).Take(DuePerRun).ToList();
            foreach (var entry in eligible)
            {
                if (!TraktRules.SyncAllowed(_host.TraktState(_scope.ServerUser)))
                {
                    // P-6 at the actual send (r38): frozen requests stay as they are while the user reports through Trakt.
                    return _now() + BlockedWait;
                }
                if (Eligible(entry) > _now())
                {
                    continue; // an earlier send in this run used the balance it needed
                }
                var cls = entry.Kind == "scrobble" ? RequestClass.Scrobble : RequestClass.Write;
                var answer = await _sender.SendAsync(hold, link, HttpMethod.Post, entry.Request.Path, entry.Request.Body, entry.Request.IdempotencyKey, ct)
                    .ConfigureAwait(false);
                _pacer.Observe(cls, answer);
                if (answer.Status == 403 && answer.ErrorCode == "integration_released")
                {
                    throw new IntegrationReleasedException(); // refused by the claim fence before anything ran
                }
                In(tx =>
                {
                    if (cls == RequestClass.Scrobble)
                    {
                        RecordScrobble(tx, entry, answer);
                    }
                    else
                    {
                        RecordWrite(tx, entry, answer);
                    }
                });
            }
            // The earliest EFFECTIVE time (r38): each pending request's own retry time or its pacing deadline, whichever is later.
            DateTimeOffset? next = null;
            foreach (var entry in In(tx => Outbox.PendingOf(tx, _scope, link.Generation)))
            {
                next = Min(next, Eligible(entry));
            }
            return next;
        }

        /// <summary>When a pending request may actually go: its retry time, and its class's pacing (writes by their open cost).</summary>
        private DateTimeOffset Eligible(OutboxEntry entry)
        {
            var paced = entry.Kind == "scrobble"
                ? _pacer.NotBefore(RequestClass.Scrobble)
                : _pacer.NotBeforeForItems(In(tx => Actions.OpenCost(tx, entry.Request.Id)));
            return paced > entry.NextAttemptAt ? paced : entry.NextAttemptAt;
        }

        // ---- scrobble stops ------------------------------------------------------------------------------------

        private void RecordScrobble(ISqlTransaction tx, OutboxEntry entry, ApiAnswer answer)
        {
            var id = entry.Request.Id;
            var play = Plays.ByRequest(tx, _scope, id);
            var outcome = CompletionOutcomes.FromScrobble(answer);
            switch (outcome)
            {
                case CompletionOutcome.Processed:
                    if (Actions.RecordItemOutcome(tx, id, 0, "processed", null, true, false, _now()) && play != null)
                    {
                        Plays.Transition(tx, _scope, play.Id, CompletionState.Attempted, CompletionState.Processed, _now());
                        // Our watch is not in the replica until a traversal begun after now covers it (C4b v4, r43 #3).
                        var action = play.ActionId == null ? null : Actions.Get(tx, _scope, play.ActionId);
                        if (action?.TargetKey != null && action.Watch)
                        {
                            FieldAcks.Record(tx, _scope, action.TargetKey, "watched", null);
                        }
                    }
                    Outbox.Finish(tx, id, Outbox.Done, "processed", null);
                    return;
                case CompletionOutcome.ReplayExpired:
                case CompletionOutcome.PremiumRequired:
                    // Its outcome is unknown: only the replica can tell (never the history route).
                    ToReconcile(tx, play);
                    Outbox.Finish(tx, id, Outbox.Review, outcome == CompletionOutcome.ReplayExpired ? "replay_expired" : "premium_required", answer.ErrorCode);
                    return;
                case CompletionOutcome.Refused:
                    Actions.RecordItemOutcome(tx, id, 0, "refused", answer.ErrorCode, true, true, _now());
                    if (play != null)
                    {
                        Plays.Transition(tx, _scope, play.Id, CompletionState.Attempted, CompletionState.Review, _now());
                    }
                    Outbox.Finish(tx, id, Outbox.Review, "refused", answer.ErrorCode);
                    return;
                default:
                    // Admitted but not processed, retryable, or lost: the identical request again.
                    Outbox.RecordAttempt(tx, id, outcome.ToString(), answer.ErrorCode, _now() + Backoff(entry, answer));
                    return;
            }
        }

        // ---- writes --------------------------------------------------------------------------------------------

        private void RecordWrite(ISqlTransaction tx, OutboxEntry entry, ApiAnswer answer)
        {
            var id = entry.Request.Id;
            var items = Actions.ItemsOf(tx, id);
            switch (answer.Kind)
            {
                case AnswerKind.Ok:
                    var results = Validated(answer, items.Count);
                    if (results == null)
                    {
                        // Not a well-formed answer to this exact request: it may have run, so it is a lost answer.
                        Outbox.RecordAttempt(tx, id, "malformed", null, _now() + Backoff(entry, answer));
                        return;
                    }
                    foreach (var (index, actionId, _) in items)
                    {
                        RecordItem(tx, id, index, actionId, results[index]);
                    }
                    SettlePlay(tx, id);
                    if (Actions.Summary(tx, id).Open == 0)
                    {
                        Outbox.Finish(tx, id, Outbox.Done, "complete", null);
                    }
                    else
                    {
                        Outbox.RecordAttempt(tx, id, "incomplete", null, _now() + (answer.Headers.RetryAfter ?? DefaultWait));
                    }
                    return;
                case AnswerKind.ReplayExpired:
                case AnswerKind.IdempotencyMismatch:
                case AnswerKind.Refused:
                {
                    // The request can no longer run (its 7-day receipt is gone, or it is refused whole). A completion whose
                    // receipt expired has an unknown outcome: its open items stay open and are reconciled one by one
                    // (r38). Anything else: every open item goes to review.
                    var play = Plays.ByRequest(tx, _scope, id);
                    if (play != null && play.State == CompletionState.Attempted && answer.Kind == AnswerKind.ReplayExpired)
                    {
                        ToReconcile(tx, play);
                    }
                    else
                    {
                        foreach (var (index, _, final) in items.Where(i => !i.Final))
                        {
                            Actions.RecordItemOutcome(tx, id, index, "refused", answer.ErrorCode ?? answer.Kind.ToString(), true, true, _now());
                        }
                        if (play != null && play.State == CompletionState.Attempted)
                        {
                            Plays.Transition(tx, _scope, play.Id, CompletionState.Attempted, CompletionState.Review, _now());
                        }
                    }
                    Outbox.Finish(tx, id, Outbox.Review, answer.Kind.ToString(), answer.ErrorCode);
                    return;
                }
                default:
                    Outbox.RecordAttempt(tx, id, answer.Kind.ToString(), answer.ErrorCode, _now() + Backoff(entry, answer));
                    return;
            }
        }

        /// <summary>The answer's items by index, or null unless it answers every item of the request exactly once with a documented status.</summary>
        private static WriteItemResult[]? Validated(ApiAnswer answer, int count)
        {
            WriteResponse? resp;
            try
            {
                resp = answer.Json<WriteResponse>();
            }
            catch (JsonException)
            {
                return null;
            }
            if (resp?.Items == null || resp.Items.Count != count)
            {
                return null;
            }
            var byIndex = new WriteItemResult[count];
            foreach (var r in resp.Items)
            {
                if (r?.Index == null || r.Index < 0 || r.Index >= count || byIndex[r.Index.Value] != null || !r.KnownStatus)
                {
                    return null;
                }
                byIndex[r.Index.Value] = r;
            }
            return byIndex;
        }

        private void RecordItem(ISqlTransaction tx, Guid requestId, int index, string actionId, WriteItemResult r)
        {
            var action = Actions.Get(tx, _scope, actionId);
            var accepted = r.Status == "ok" || r.Status == "already";
            var refusedChanged = r.Status == "conflict" && r.Reason == "state_changed"
                && action != null && (action.Kind == ActionKinds.Favorite || action.Kind == ActionKinds.Rating || action.Kind == ActionKinds.Unplayed);
            if (!Actions.RecordItemOutcome(tx, requestId, index, r.Status, r.Reason, r.Final, r.Final && !accepted && !refusedChanged, _now()) || action == null)
            {
                return; // not final yet, or a replay of an answer already recorded: no side effect runs again
            }
            var key = action.TargetKey ?? action.MpRef!;
            if (refusedChanged)
            {
                // Movie Paradise changed under us: decided again from a replica that covers this refusal, unless a newer
                // observation already replaced this one (r38: a refusal never resurrects an obsolete intent).
                var stale = Actions.NewerForItem(tx, _scope, action.ItemId, action.ObservedAt, action.Id, action.Kind)
                    || Actions.NewerForTarget(tx, _scope, action.Kind, key, action.ObservedAt, action.Id);
                if (action.Kind == ActionKinds.Favorite || action.Kind == ActionKinds.Rating)
                {
                    // It lost a reconciliation, or the observation it was made from is no longer the item's latest (a later
                    // observation of any kind, our own application included): never requeued (C4b v6: identity, not value).
                    stale = stale || action.Lost
                        || (action.ObsTick != 0 && action.ObsTick != ObservedFields.TickOf(tx, _scope.ServerUser, action.ItemId, action.Kind));
                }
                if (action.Kind == ActionKinds.Unplayed)
                {
                    // Any watch of this item or of the same canonical target (another copy), by observation order (r39).
                    stale = stale || ObservedFields.Get(tx, _scope.ServerUser, action.ItemId, "played").Value != "0"
                        || Actions.NewerWatch(tx, _scope, action.ItemId, key, action.ObservedAt, action.Id);
                }
                if (!stale)
                {
                    Actions.Record(tx, _scope, action.Kind, action.ItemId, action.ObservedAt, action.Payload, action.Provenance, _now(),
                        watch: action.Watch, obsTick: action.ObsTick);
                    FieldAcks.Record(tx, _scope, key, OutboundPlanner.HoldField(action.Kind), null);
                }
                return;
            }
            if (!accepted)
            {
                Conflicts.Add(tx, _scope, action.ItemId, r.Reason ?? r.Status, JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["v"] = 1, ["action"] = action.Id, ["kind"] = action.Kind, ["status"] = r.Status,
                }), _now());
                return;
            }
            var p = JsonDocument.Parse(action.Payload).RootElement;
            switch (action.Kind)
            {
                case ActionKinds.Favorite:
                {
                    var v = p.GetProperty("value").GetBoolean();
                    var ackTick = FieldAcks.Record(tx, _scope, key, action.Kind, v ? "1" : "0");
                    TargetExports.Record(tx, _scope, key, action.Kind, v ? "1" : "0", action.ObservedAt, ackTick);
                    Baselines.Put(tx, _scope, action.BaselineKey ?? "item:" + action.ItemId, action.Kind, new FieldBaseline<bool>(v, v), key);
                    break;
                }
                case ActionKinds.Rating:
                {
                    var v = p.GetProperty("value").GetDouble();
                    var ackTick = FieldAcks.Record(tx, _scope, key, action.Kind, v.ToString("R", CultureInfo.InvariantCulture));
                    TargetExports.Record(tx, _scope, key, action.Kind, v.ToString("R", CultureInfo.InvariantCulture), action.ObservedAt, ackTick);
                    Baselines.Put(tx, _scope, action.BaselineKey ?? "item:" + action.ItemId, action.Kind, new FieldBaseline<double?>(v, v), key);
                    break;
                }
                case ActionKinds.Played:
                case ActionKinds.Completion:
                    // Our watch is not in the replica until a traversal covers it: an unplayed waits for that.
                    FieldAcks.Record(tx, _scope, key, "watched", null);
                    break;
            }
        }

        /// <summary>A completion's play takes the aggregate of its request's items: final only when every item is.</summary>
        private void SettlePlay(ISqlTransaction tx, Guid requestId)
        {
            var play = Plays.ByRequest(tx, _scope, requestId);
            if (play == null || play.State != CompletionState.Attempted)
            {
                return;
            }
            var s = Actions.Summary(tx, requestId);
            if (s.Open > 0)
            {
                return;
            }
            Plays.Transition(tx, _scope, play.Id, CompletionState.Attempted, s.Refused == 0 ? CompletionState.Processed : CompletionState.Review, _now());
        }

        // ---- reconciliation ------------------------------------------------------------------------------------

        /// <summary>A play whose outcome is unknown: Reconciling, held until a traversal that started after now has covered it.</summary>
        private void ToReconcile(ISqlTransaction tx, PlayRecord? play)
        {
            if (play == null)
            {
                return;
            }
            if (Plays.Transition(tx, _scope, play.Id, CompletionState.Attempted, CompletionState.Reconciling, _now()))
            {
                FieldAcks.Record(tx, _scope, "play:" + play.Id, "reconcile", null);
            }
        }

        /// <summary>
        /// Requests frozen under an older link of this account: never replayed (receipts are per token). A completion is
        /// reconciled against the replica; anything else goes to review (its observation is decided again if it recurs).
        /// </summary>
        private void RetireOtherGenerations(ISqlTransaction tx, long generation)
        {
            foreach (var entry in Outbox.FromOtherGenerations(tx, _scope, generation))
            {
                var play = Plays.ByRequest(tx, _scope, entry.Request.Id);
                if (play != null && play.State == CompletionState.Attempted)
                {
                    ToReconcile(tx, play);
                }
                else
                {
                    foreach (var (index, _, final) in Actions.ItemsOf(tx, entry.Request.Id).Where(i => !i.Final))
                    {
                        Actions.RecordItemOutcome(tx, entry.Request.Id, index, "refused", "link_changed", true, true, _now());
                    }
                }
                Outbox.Finish(tx, entry.Request.Id, Outbox.Review, "other_generation", null);
            }
        }

        /// <summary>
        /// Reconciling plays whose marker the replica now covers, item by item (r38): an open item is found when the
        /// replica shows a play of its exact target within the API's dedupe interval of the stop, else it goes to review;
        /// the play then takes the aggregate (Processed only when every item is accepted or found). Nothing is re-sent.
        /// </summary>
        private void ReconcilePlays(ISqlTransaction tx)
        {
            foreach (var play in Plays.InState(tx, _scope, CompletionState.Reconciling, 50))
            {
                if (FieldAcks.Get(tx, _scope, "play:" + play.Id, "reconcile").Uncovered)
                {
                    continue;
                }
                if (play.RequestId == null)
                {
                    Plays.Transition(tx, _scope, play.Id, CompletionState.Reconciling, CompletionState.Review, _now());
                    continue;
                }
                var requestId = play.RequestId.Value;
                foreach (var (index, actionId, _) in Actions.ItemsOf(tx, requestId).Where(i => !i.Final))
                {
                    var found = Found(tx, Actions.Get(tx, _scope, actionId));
                    Actions.RecordItemOutcome(tx, requestId, index, found ? "found" : "not_found", null, true, !found, _now());
                }
                var summary = Actions.Summary(tx, requestId);
                Plays.Transition(tx, _scope, play.Id, CompletionState.Reconciling,
                    summary.Open == 0 && summary.Refused == 0 ? CompletionState.Processed : CompletionState.Review, _now());
            }
        }

        /// <summary>Whether the replica shows a play of the action's canonical target within the dedupe interval of its stop.</summary>
        private bool Found(ISqlTransaction tx, ActionRecord? action)
        {
            if (action?.TargetKey == null || !TryParseKey(action.TargetKey, out var title, out var episode))
            {
                return false;
            }
            var stoppedAt = JsonDocument.Parse(action.Payload).RootElement.GetProperty("at").GetDateTimeOffset();
            return ReplicaView.Of(Replica.Title(tx, _scope, title)).Plays(episode)
                .Any(x => x.WatchedAt != null && (x.WatchedAt.Value - stoppedAt).Duration() <= SamePlay);
        }

        /// <summary>"mp:&lt;title&gt;" or "mp:&lt;title&gt;/ep:&lt;episode&gt;" (OutboundPlanner.TargetKey).</summary>
        internal static bool TryParseKey(string key, out long title, out long? episode)
        {
            title = 0;
            episode = null;
            var parts = key.Split('/');
            if (!parts[0].StartsWith("mp:", StringComparison.Ordinal) || !long.TryParse(parts[0].Substring(3), NumberStyles.None, CultureInfo.InvariantCulture, out title))
            {
                return false;
            }
            if (parts.Length == 1)
            {
                return true;
            }
            if (parts.Length != 2 || !parts[1].StartsWith("ep:", StringComparison.Ordinal)
                || !long.TryParse(parts[1].Substring(3), NumberStyles.None, CultureInfo.InvariantCulture, out var ep))
            {
                return false;
            }
            episode = ep;
            return true;
        }

        private TimeSpan Backoff(OutboxEntry entry, ApiAnswer answer)
        {
            if (answer.Headers.RetryAfter != null)
            {
                return answer.Headers.RetryAfter.Value;
            }
            var seconds = Math.Min(3600, 15 * Math.Pow(2, Math.Min(entry.Attempts, 8)));
            return TimeSpan.FromSeconds(seconds);
        }

        private static DateTimeOffset? Min(DateTimeOffset? a, DateTimeOffset b) => a == null || b < a ? b : a;

        private void In(Action<ISqlTransaction> work)
        {
            using (var tx = _db.Begin())
            {
                work(tx);
                tx.Commit();
            }
        }

        private T In<T>(Func<ISqlTransaction, T> work)
        {
            using (var tx = _db.Begin())
            {
                var v = work(tx);
                tx.Commit();
                return v;
            }
        }
    }
}
