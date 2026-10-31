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
    /// Which of the API's services the last capability answer said are on (r101 #1: a switched-off service is a rollback,
    /// never a refusal of the work waiting for it), and when the next capability check is due (always in the future).
    /// </summary>
    public sealed class ServiceAvailability
    {
        public ServiceAvailability(bool writes, bool scrobble, DateTimeOffset recheckAt)
        {
            Writes = writes;
            Scrobble = writes && scrobble;
            RecheckAt = recheckAt;
        }

        public bool Writes { get; }

        public bool Scrobble { get; }

        public DateTimeOffset RecheckAt { get; }

        /// <summary>Whether a request of this outbox kind may go: a scrobble stop needs scrobbling, everything else writes.</summary>
        public bool Allows(string kind) => kind == "scrobble" ? Scrobble : Writes;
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
        private readonly IdentityResolver? _resolver;
        private readonly Func<SyncSwitches> _switches;

        /// <summary>While P-6 blocks the user, frozen requests wait this long before the next look.</summary>
        public static readonly TimeSpan BlockedWait = TimeSpan.FromMinutes(5);

        /// <param name="resolver">Builds a show's index when a held episode removal needs it (r57 #4).</param>
        /// <param name="switches">The user's current switches: a removal goes only while the unwatch opt-in is on (r57 #1).</param>
        public OutboxRunner(ISqlDatabase db, Scope scope, BoundSender sender, Pacer pacer, IMediaServerHost host, Func<DateTimeOffset>? now = null,
            IdentityResolver? resolver = null, Func<SyncSwitches>? switches = null)
        {
            _db = db;
            _scope = scope;
            _sender = sender;
            _pacer = pacer;
            _host = host;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _resolver = resolver;
            _switches = switches ?? (() => new SyncSwitches { UnwatchToMp = true });
        }

        /// <summary>Sends what is due; returns when it should run again (null: nothing pending).</summary>
        /// <param name="availability">The services the API has on (null: all). A request whose service is off is held as it
        /// is (body, key, uncertainty), never counted against the run's slots, and looked at again at the next capability
        /// check rather than at its own overdue retry time.</param>
        public async Task<DateTimeOffset?> RunAsync(GateHold hold, LinkBinding link, CancellationToken ct, ServiceAvailability? availability = null)
        {
            hold.Require(_scope.ServerUser);
            // A send that never recorded its answer (the process stopped mid-send) may have run (J1a #3).
            In(tx => Outbox.ResolveInterruptedDispatches(tx, _scope));
            In(tx => RetireOtherGenerations(tx, link.Generation));
            In(ReconcilePlays);
            // The first requests that may actually go now, past any the pacing holds back (r39: a backlog of big writes
            // never starves a small one the day's balance still covers).
            var eligible = In(tx => Outbox.PendingOf(tx, _scope, link.Generation))
                .Where(e => availability == null || availability.Allows(e.Kind)).Where(e => Eligible(e) <= _now()).Take(DuePerRun).ToList();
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
                if (!await RevalidateAsync(hold, link, entry, ct).ConfigureAwait(false))
                {
                    continue; // an obsolete, withdrawn or unresolved removal: retired, held, or to review (J1a #3)
                }
                if (!TraktRules.SyncAllowed(_host.TraktState(_scope.ServerUser)))
                {
                    return _now() + BlockedWait; // P-6 again after the revalidation's own network step (r58 #2)
                }
                var cls = entry.Kind == "scrobble" ? RequestClass.Scrobble : RequestClass.Write;
                In(tx => Outbox.BeginDispatch(tx, entry.Request.Id)); // committed before the request leaves (r54 #2)
                ApiAnswer answer;
                var blocked = false;
                try
                {
                    // Asked again right before each transport send, after the token is in hand (r57 #2): intake journals
                    // independently of the gate, so a watch can land while a refresh waits on the network.
                    // P-6 is part of it (r58 #2): a Trakt connection appearing meanwhile keeps the request pending, unchanged.
                    answer = await _sender.SendAsync(hold, link, HttpMethod.Post, entry.Request.Path, entry.Request.Body, entry.Request.IdempotencyKey, ct,
                        () =>
                        {
                            blocked = !TraktRules.SyncAllowed(_host.TraktState(_scope.ServerUser));
                            return !blocked && In(tx => Revalidated(tx, entry, null)) == Verdict.Ready;
                        }).ConfigureAwait(false);
                }
                catch (SendWithheldException)
                {
                    In(tx => Outbox.EndDispatch(tx, entry.Request.Id, settled: false, mayHaveRun: false));
                    if (blocked)
                    {
                        return _now() + BlockedWait;
                    }
                    continue;
                }
                catch (Exception e) when (e is LinkChangedException || e is NeedsRelinkException || e is TemporarilyUnavailableException)
                {
                    // Refused before the request was sent (the link or its token): nothing ran.
                    In(tx => Outbox.EndDispatch(tx, entry.Request.Id, settled: false, mayHaveRun: false));
                    throw;
                }
                _pacer.Observe(cls, answer);
                if (answer.Status == 403 && answer.ErrorCode == "integration_released")
                {
                    In(tx => Outbox.EndDispatch(tx, entry.Request.Id, settled: false, mayHaveRun: false));
                    throw new IntegrationReleasedException(); // refused by the claim fence before anything ran
                }
                In(tx =>
                {
                    var settled = cls == RequestClass.Scrobble ? RecordScrobble(tx, entry, answer) : RecordWrite(tx, entry, answer);
                    Outbox.EndDispatch(tx, entry.Request.Id, settled, MayHaveRun(answer, settled));
                });
            }
            // The earliest EFFECTIVE time (r38): each pending request's own retry time or its pacing deadline, whichever is later.
            // A request held for a switched-off service waits for the next capability check instead.
            DateTimeOffset? next = null;
            foreach (var entry in In(tx => Outbox.PendingOf(tx, _scope, link.Generation)))
            {
                next = Min(next, availability == null || availability.Allows(entry.Kind) ? Eligible(entry) : availability.RecheckAt);
            }
            return next;
        }

        /// <summary>
        /// Whether a send's answer leaves its outcome unknown: a lost answer, a 5xx, a request still in progress, or a 2xx that
        /// does not answer this exact request. A 429 or a refusal before admission ran nothing.
        /// </summary>
        private static bool MayHaveRun(ApiAnswer answer, bool settled)
        {
            switch (answer.Kind)
            {
                case AnswerKind.Ok:
                    return !settled;
                case AnswerKind.LostAnswer:
                    return true;
                case AnswerKind.Retryable:
                    return answer.Status >= 500 || answer.ErrorCode == "in_progress";
                default:
                    return false;
            }
        }

        /// <summary>Where a request stands before a send (r58 #1: a terminal decision ends every path to the send).</summary>
        private enum Verdict
        {
            /// <summary>It may be sent now.</summary>
            Ready,
            /// <summary>An unresolved episode removal needs its show's index built first.</summary>
            NeedsIndex,
            /// <summary>Held back (deferred): looked at again later.</summary>
            Held,
            /// <summary>Retired or sent to review, or no longer pending: never sent.</summary>
            Terminal,
        }

        /// <summary>
        /// Revalidation before the send marker (J1a #3), with the one step it may need from the network: a held episode
        /// removal whose evidence is unresolved for want of the show's index gets the index built (paced, resumable: r57 #4)
        /// and is classified again. Returns whether the request may be sent now.
        /// </summary>
        private async Task<bool> RevalidateAsync(GateHold hold, LinkBinding link, OutboxEntry entry, CancellationToken ct)
        {
            var shows = new List<long>();
            var verdict = In(tx => Revalidated(tx, entry, _resolver == null ? null : shows));
            if (verdict != Verdict.NeedsIndex)
            {
                return verdict == Verdict.Ready;
            }
            DateTimeOffset? wait = null;
            foreach (var show in shows)
            {
                var index = await _resolver!.IndexForAsync(hold, link, show, ct).ConfigureAwait(false);
                if (index.Episodes == null)
                {
                    wait = index.Wait?.NotBefore ?? _now() + OutboundPlanner.UnresolvedWait;
                }
            }
            if (wait != null)
            {
                In(tx => Outbox.Defer(tx, entry.Request.Id, wait.Value));
                return false;
            }
            return In(tx => Revalidated(tx, entry, null)) == Verdict.Ready;
        }

        /// <summary>
        /// Before a request is sent (J1a #3, on every pass, and again right before each transport send): it must still be
        /// pending (r58 #1); then, for a request holding unwatch items, the user's current unwatch opt-in (r57 #1: off withdraws
        /// every removal) and the classification of each open unwatch item. A withdrawn or obsolete removal retires the request
        /// when none of its open items can have run (the others are moved to a new request), else the request goes to review
        /// and is never replayed; an unresolved one past WaitLimit goes to review; otherwise an unresolved episode whose show
        /// has no usable stored index is reported in <paramref name="needIndex"/> (when given) for the caller to build, and
        /// anything else unresolved is held.
        /// </summary>
        private Verdict Revalidated(ISqlTransaction tx, OutboxEntry entry, List<long>? needIndex)
        {
            var id = entry.Request.Id;
            if (!Outbox.IsPending(tx, id))
            {
                return Verdict.Terminal;
            }
            var open = Actions.ItemsOf(tx, id).Where(i => !i.Final)
                .Select(i => (i.Index, Action: Actions.Get(tx, _scope, i.ActionId)))
                .Where(x => x.Action != null && x.Action.Kind == ActionKinds.Unplayed).ToList();
            if (open.Count == 0)
            {
                return Verdict.Ready;
            }
            // Read this pass, after interrupted sends were resolved: an earlier send of THIS request may have run.
            var mayHaveRun = entry.Unknown || entry.Dispatching;
            var withdrawn = !_switches().UnwatchToMp;
            var obsolete = new HashSet<string>(StringComparer.Ordinal);
            var unresolved = false;
            var shows = new List<long>();
            foreach (var (_, a) in open)
            {
                var standing = withdrawn ? UnwatchStanding.Obsolete : UnwatchClassifier.Classify(tx, _scope, a!, a!.TargetKey ?? "", _now());
                if (standing == UnwatchStanding.Obsolete)
                {
                    obsolete.Add(a!.Id);
                }
                else if (standing == UnwatchStanding.Unresolved)
                {
                    unresolved = true;
                    if (a!.TargetKey != null && TryParseKey(a.TargetKey, out var show, out var episode) && episode != null
                        && Identity.Index(tx, show, _now(), null, Identity.IndexFor) == null && !shows.Contains(show))
                    {
                        shows.Add(show);
                    }
                }
            }
            if (obsolete.Count > 0)
            {
                if (!mayHaveRun)
                {
                    Outbox.RetireSuperseded(tx, _scope, id, obsolete, _now());
                }
                else
                {
                    ToReviewUnknown(tx, id, withdrawn ? "unwatch_off" : "superseded_unknown");
                }
                return Verdict.Terminal;
            }
            if (!unresolved)
            {
                return Verdict.Ready;
            }
            if (open.Any(x => _now() - x.Action!.ObservedAt >= OutboundPlanner.WaitLimit))
            {
                ToReviewUnknown(tx, id, "unwatch_unresolved"); // never discarded on doubt: the person decides
                return Verdict.Terminal;
            }
            if (needIndex != null && shows.Count > 0)
            {
                needIndex.AddRange(shows);
                return Verdict.NeedsIndex;
            }
            Outbox.Defer(tx, id, _now() + OutboundPlanner.UnresolvedWait);
            return Verdict.Held;
        }

        /// <summary>A request whose open items may have run, and which must not go again: every open item to review.</summary>
        private void ToReviewUnknown(ISqlTransaction tx, Guid id, string reason)
        {
            foreach (var (index, _, _) in Actions.ItemsOf(tx, id).Where(i => !i.Final))
            {
                Actions.RecordItemOutcome(tx, id, index, "superseded", reason, true, true, _now());
            }
            Outbox.Finish(tx, id, Outbox.Review, reason, null);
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

        private bool RecordScrobble(ISqlTransaction tx, OutboxEntry entry, ApiAnswer answer)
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
                    return true;
                case CompletionOutcome.ReplayExpired:
                case CompletionOutcome.PremiumRequired:
                    // Its outcome is unknown: only the replica can tell (never the history route).
                    ToReconcile(tx, play);
                    Outbox.Finish(tx, id, Outbox.Review, outcome == CompletionOutcome.ReplayExpired ? "replay_expired" : "premium_required", answer.ErrorCode);
                    return false;
                case CompletionOutcome.Refused:
                    Actions.RecordItemOutcome(tx, id, 0, "refused", answer.ErrorCode, true, true, _now());
                    if (play != null)
                    {
                        Plays.Transition(tx, _scope, play.Id, CompletionState.Attempted, CompletionState.Review, _now());
                    }
                    Outbox.Finish(tx, id, Outbox.Review, "refused", answer.ErrorCode);
                    return true;
                default:
                    // Admitted but not processed, retryable, or lost: the identical request again.
                    Outbox.RecordAttempt(tx, id, outcome.ToString(), answer.ErrorCode, _now() + Backoff(entry, answer));
                    return false;
            }
        }

        // ---- writes --------------------------------------------------------------------------------------------

        private bool RecordWrite(ISqlTransaction tx, OutboxEntry entry, ApiAnswer answer)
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
                        return false;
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
                    return true;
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
                    return false;
                }
                default:
                    Outbox.RecordAttempt(tx, id, answer.Kind.ToString(), answer.ErrorCode, _now() + Backoff(entry, answer));
                    return false;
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
                    // A newer watch of its exact target (J1a #3); unresolved evidence requeues it, and the planner waits on it.
                    stale = stale || UnwatchClassifier.Classify(tx, _scope, action, key, _now()) == UnwatchStanding.Obsolete;
                }
                if (!stale)
                {
                    // Requeued in its ORIGINAL place in the journal's order, so what came after it still weighs against it.
                    Actions.Record(tx, _scope, action.Kind, action.ItemId, action.ObservedAt, action.Payload, action.Provenance, _now(),
                        watch: action.Watch, obsTick: action.ObsTick, seq: action.Seq);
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
