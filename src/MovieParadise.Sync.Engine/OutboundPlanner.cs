using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>A server user's sync switches.</summary>
    public sealed class SyncSwitches
    {
        /// <summary>An unplayed on the server removes the watch in Movie Paradise (watched/remove).</summary>
        public bool UnwatchToMp { get; set; }

        /// <summary>Movie Paradise's values reach the server (C4b); decides who wins a field both sides changed.</summary>
        public bool MpToServer { get; set; } = true;

        /// <summary>
        /// The server reports to Movie Paradise (J1a #1). Off = incoming only: intake journals nothing exportable, nothing is
        /// planned or sent, live scrobbles are dropped; frozen requests are held and revalidated when it is on again.
        /// </summary>
        public bool ServerToMp { get; set; } = true;
    }

    /// <summary>
    /// Maps open actions to their exact targets and freezes their requests (C4 design v4, step 5), under the user's link
    /// gate, with no network inside a transaction. Completions go one request per play (a scrobble stop, or one
    /// history request holding every covered episode). Field writes are reconciled first and at most one per (target,
    /// field) is in flight; Movie Paradise's side is an uncovered acknowledgement's value, else the replica's.
    /// Unplayed goes as watched/remove with the replica's complete expectation. Nothing waits forever: 7 days of
    /// waiting goes to review.
    /// </summary>
    public sealed class OutboundPlanner
    {
        public const int MaxItems = 100;
        public const int MaxBytes = 256 * 1024;
        public const int MaxPlays = 50;
        public static readonly TimeSpan WaitLimit = TimeSpan.FromDays(7);

        /// <summary>A scrobble stop older than this goes by history instead (the scrobble admits fresh stops only).</summary>
        public static readonly TimeSpan ScrobbleFreshness = TimeSpan.FromHours(12);

        /// <summary>How soon an action whose item's key change waits for recovery is looked at again.</summary>
        private static readonly TimeSpan KeyChangeWait = TimeSpan.FromMinutes(1);

        /// <summary>How soon an unwatch with unresolved newer evidence is classified again (J1a #3).</summary>
        internal static readonly TimeSpan UnresolvedWait = TimeSpan.FromMinutes(5);

        private readonly ISqlDatabase _db;
        private readonly Scope _scope;
        private readonly IdentityResolver _resolver;
        private readonly IMediaServerHost _host;
        private readonly string _playerId;
        private readonly Func<SyncSwitches> _switches;
        private readonly Func<DateTimeOffset> _now;

        public OutboundPlanner(ISqlDatabase db, Scope scope, IdentityResolver resolver, IMediaServerHost host, string playerId,
            Func<SyncSwitches> switches, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _scope = scope;
            _resolver = resolver;
            _host = host;
            _playerId = playerId;
            _switches = switches;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        private sealed class Ready
        {
            public ActionRecord Action = null!;
            public Resolution Target = null!;
            public string? BaselineKey;
            public string Path = "";
            public string ItemJson = "";
            public long Cost;
        }

        /// <summary>Plans what is open; returns the earliest time a waiting action should be planned again (null: none waits).</summary>
        public async Task<DateTimeOffset?> PlanAsync(GateHold hold, LinkBinding link, CancellationToken ct)
        {
            hold.Require(_scope.ServerUser);
            if (!TraktRules.SyncAllowed(_host.TraktState(_scope.ServerUser)))
            {
                return null; // P-6: actions stay pending, never dropped
            }
            DateTimeOffset? next = null;
            void Later(DateTimeOffset t) => next = next == null || t < next ? t : next;
            var open = In(tx => Actions.Open(tx, _scope, 500));
            var batch = new List<Ready>();
            // Completions per play, each with its COMPLETE set of actions (r38: a window never splits a file).
            foreach (var playId in open.Where(a => a.Kind == ActionKinds.Completion && a.PlayId != null).Select(a => a.PlayId!).Distinct().ToList())
            {
                var actions = In(tx => Actions.OpenForPlay(tx, _scope, playId)).ToList();
                if (actions.Count == 0)
                {
                    continue;
                }
                var wait = await PlanPlayAsync(hold, link, Payload(actions[0]).GetProperty("session").GetString()!, actions, ct).ConfigureAwait(false);
                if (wait != null)
                {
                    Later(wait.Value);
                }
            }
            // Fields, explicit played, unplayed: resolved first, then coalesced per exact target (r38), then decided.
            var resolved = new List<(ActionRecord Action, Resolution Target)>();
            foreach (var a in open.Where(a => a.Kind != ActionKinds.Completion))
            {
                var r = await ResolveFieldAsync(hold, link, a, ct).ConfigureAwait(false);
                if (r.Wait != null)
                {
                    Later(r.Wait.Value);
                }
                if (r.Target != null)
                {
                    resolved.Add((a, r.Target));
                }
            }
            foreach (var group in resolved.GroupBy(x => (x.Action.Kind == ActionKinds.Unplayed ? ActionKinds.Played : x.Action.Kind, TargetKey(x.Target))))
            {
                // In the journal's own order (r56: durable across restarts, never timestamps alone).
                var ordered = group.OrderBy(x => x.Action.Seq).ToList();
                var (newest, target) = ordered[ordered.Count - 1];
                if (group.Key.Item1 != ActionKinds.Played)
                {
                    // One value per (target, field): only the newest observation may go; the older ones are superseded.
                    In(tx =>
                    {
                        foreach (var (older, _) in ordered.Take(ordered.Count - 1))
                        {
                            Actions.Finish(tx, _scope, older.Id, Actions.Dropped, _now());
                        }
                    });
                    ordered = new List<(ActionRecord, Resolution)> { (newest, target) };
                }
                foreach (var (a, t) in ordered)
                {
                    // A watch of the same canonical target observed after this unwatch, waiting in this very batch (r39).
                    var laterWatch = a.Kind == ActionKinds.Unplayed && ordered.Any(o => o.Item1.Watch && o.Item1.Seq > a.Seq);
                    var standing = a.Kind == ActionKinds.Unplayed && !laterWatch
                        ? await StandingAsync(hold, link, a, t, ct).ConfigureAwait(false)
                        : UnwatchStanding.Valid;
                    var baselineKey = laterWatch || standing != UnwatchStanding.Valid ? null : await BaselineKeyAsync(a.ItemId, TargetKey(t), ct).ConfigureAwait(false);
                    var r = laterWatch || standing == UnwatchStanding.Obsolete ? Drop(a)
                        : standing == UnwatchStanding.Unresolved ? Unresolved(a)
                        : baselineKey == null ? new FieldPlan { Wait = _now() + KeyChangeWait } // the item's key change waits for recovery (r51)
                        : DecideField(a, t, baselineKey);
                    if (r.Wait != null)
                    {
                        Later(r.Wait.Value);
                    }
                    if (r.Ready != null)
                    {
                        batch.Add(r.Ready);
                    }
                }
            }
            foreach (var path in batch.Select(b => b.Path).Distinct())
            {
                FreezeChunks(link, path, batch.Where(b => b.Path == path).ToList());
            }
            return next;
        }

        // ---- completions -----------------------------------------------------------------------------------------

        private async Task<DateTimeOffset?> PlanPlayAsync(GateHold hold, LinkBinding link, string session, List<ActionRecord> actions, CancellationToken ct)
        {
            var play = In(tx => Plays.Get(tx, _scope, session));
            if (play == null || play.State != CompletionState.NotAttempted)
            {
                return null;
            }
            var targets = new List<Resolution>();
            foreach (var a in actions)
            {
                targets.Add(await ResolveAsync(hold, link, Payload(a), ct).ConfigureAwait(false));
            }
            var review = targets.FirstOrDefault(t => t.Kind == ResolutionKind.Review);
            var first = Payload(actions[0]);
            var stoppedAt = first.GetProperty("at").GetDateTimeOffset();
            if (review == null && targets.Any(t => t.Kind == ResolutionKind.Wait) && _now() - stoppedAt >= WaitLimit)
            {
                review = Resolution.Review("waited_too_long");
            }
            if (review != null)
            {
                In(tx =>
                {
                    foreach (var a in actions)
                    {
                        Actions.Finish(tx, _scope, a.Id, Actions.Review, _now());
                    }
                    Conflicts.Add(tx, _scope, actions[0].ItemId, review.Reason ?? "review", Json(new Dictionary<string, object?> { ["v"] = 1, ["session"] = session }), _now());
                    Plays.Transition(tx, _scope, play.Id, CompletionState.NotAttempted, CompletionState.Review, _now());
                });
                return null;
            }
            var route = play.Route;
            var unconfirmable = targets.Any(t => t.Kind == ResolutionKind.Wait && Unconfirmable(t.Reason));
            if (route == CompletionRoute.Scrobble && (unconfirmable || _now() - stoppedAt >= ScrobbleFreshness))
            {
                // The route rule: a play whose target cannot be confirmed (or whose stop is no longer fresh) goes by
                // history BEFORE any attempt. An incomplete stop is then no watch (A-S5 on the history route).
                var watched = first.GetProperty("completed").GetBoolean() || AtLeast90(first);
                In(tx =>
                {
                    Plays.SwitchRoute(tx, _scope, play.Id, CompletionRoute.History, _now());
                    if (!watched)
                    {
                        foreach (var a in actions)
                        {
                            Actions.Finish(tx, _scope, a.Id, Actions.Dropped, _now());
                        }
                    }
                });
                if (!watched)
                {
                    return null;
                }
                route = CompletionRoute.History;
            }
            var wait = targets.Where(t => t.Kind == ResolutionKind.Wait).Select(t => (DateTimeOffset?)t.NotBefore).Min();
            if (wait != null)
            {
                return wait;
            }
            byte[] body;
            string path;
            long cost;
            if (route == CompletionRoute.Scrobble)
            {
                var t = targets[0];
                var stop = new Dictionary<string, object?>
                {
                    ["action"] = "stop",
                    ["occurredAt"] = stoppedAt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    ["playerId"] = _playerId,
                    ["sessionId"] = session,
                    // Intake's watch verdict (completed, or stopped at 90% or more) is asserted, so a stop whose timing
                    // cannot go on the wire (r102) stays the watch it was, and the 90% boundary is never decided twice.
                    ["completed"] = first.GetProperty("completed").GetBoolean() || actions[0].Watch,
                    ["target"] = t.EpisodeRef == null
                        ? new Dictionary<string, object?> { ["movieRef"] = t.Ref }
                        : new Dictionary<string, object?> { ["showRef"] = t.Ref, ["episodeRef"] = t.EpisodeRef },
                };
                ScrobbleTiming.Write(stop, first.GetProperty("position_ms").GetInt64(),
                    first.TryGetProperty("duration_ms", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt64() : (long?)null);
                body = Encoding.UTF8.GetBytes(Json(stop));
                path = "v1/scrobble";
                cost = 0;
            }
            else
            {
                var items = actions.Select((a, i) => HistoryItem(targets[i], Payload(a).GetProperty("at").GetDateTimeOffset())).ToList();
                body = Encoding.UTF8.GetBytes("{\"items\":[" + string.Join(",", items) + "]}");
                path = "v1/sync/history";
                cost = items.Count;
            }
            var req = FrozenRequest.Freeze("POST", path, body, link.Generation, _now());
            In(tx =>
            {
                for (var i = 0; i < actions.Count; i++)
                {
                    Map(tx, actions[i], targets[i]);
                }
                if (!Plays.BeginAttempt(tx, _scope, link.Generation, play.Id, actions.Select(a => a.Id).ToList(),
                    route == CompletionRoute.Scrobble ? "scrobble" : "history", req, cost, _now()))
                {
                    throw new FreezeRefusedException();
                }
            }, rollbackOn: typeof(FreezeRefusedException));
            return null;
        }

        private static bool Unconfirmable(string? reason) =>
            reason == "catalog_pending" || reason == "catalog_capped" || reason == "episode_unlisted" || reason == "structure_changing";

        /// <summary>The API's own completion threshold: a stop at 90% or more records the watch.</summary>
        private static bool AtLeast90(JsonElement p) =>
            p.TryGetProperty("duration_ms", out var d) && d.ValueKind == JsonValueKind.Number && d.GetInt64() > 0
            && p.GetProperty("position_ms").GetInt64() * 10 >= d.GetInt64() * 9;

        // ---- fields, explicit played, unplayed --------------------------------------------------------------------

        private sealed class FieldPlan
        {
            public Ready? Ready;
            public DateTimeOffset? Wait;
        }

        private sealed class FieldTarget
        {
            public Resolution? Target;
            public DateTimeOffset? Wait;
        }

        /// <summary>Resolves a field, played or unplayed action's exact target (or ends it, or says when to try again).</summary>
        private async Task<FieldTarget> ResolveFieldAsync(GateHold hold, LinkBinding link, ActionRecord a, CancellationToken ct)
        {
            var p = Payload(a);
            var type = p.GetProperty("type").GetString();
            if ((a.Kind == ActionKinds.Favorite && type == "episode") || ((a.Kind == ActionKinds.Played || a.Kind == ActionKinds.Unplayed) && type == "show")
                || (a.Kind == ActionKinds.Unplayed && !_switches().UnwatchToMp))
            {
                // Episode favorites are not part of the API; a show's played state arrives per episode; unwatch is off.
                In(tx => Actions.Finish(tx, _scope, a.Id, Actions.Dropped, _now()));
                return new FieldTarget();
            }
            if (a.Kind == ActionKinds.Unplayed && In(tx => UnwatchClassifier.OwnItemWatchedAgain(tx, _scope, a)))
            {
                In(tx => Actions.Finish(tx, _scope, a.Id, Actions.Dropped, _now()));
                return new FieldTarget();
            }
            var target = await ResolveAsync(hold, link, p, ct).ConfigureAwait(false);
            if (target.Kind == ResolutionKind.Wait && _now() - a.ObservedAt >= WaitLimit)
            {
                target = Resolution.Review("waited_too_long");
            }
            if (target.Kind == ResolutionKind.Review)
            {
                ToReview(a, target.Reason ?? "review");
                return new FieldTarget();
            }
            return target.Kind == ResolutionKind.Wait ? new FieldTarget { Wait = target.NotBefore } : new FieldTarget { Target = target };
        }

        /// <summary>
        /// Where an unplayed intent stands (J1a #3): the classifier on what was journaled after it. An episode whose evidence
        /// is unresolved for want of the show's index gets the index built (paced) and is classified again.
        /// </summary>
        private async Task<UnwatchStanding> StandingAsync(GateHold hold, LinkBinding link, ActionRecord a, Resolution t, CancellationToken ct)
        {
            var key = TargetKey(t);
            var standing = In(tx => UnwatchClassifier.Classify(tx, _scope, a, key, _now()));
            if (standing == UnwatchStanding.Unresolved && t.EpisodeRef != null)
            {
                await _resolver.IndexForAsync(hold, link, t.MpId, ct).ConfigureAwait(false);
                standing = In(tx => UnwatchClassifier.Classify(tx, _scope, a, key, _now()));
            }
            return standing;
        }

        /// <summary>An unwatch whose newer evidence is not resolved yet waits (never discarded on doubt); after WaitLimit, review.</summary>
        private FieldPlan Unresolved(ActionRecord a)
        {
            if (_now() - a.ObservedAt >= WaitLimit)
            {
                ToReview(a, "unwatch_unresolved");
                return new FieldPlan();
            }
            return new FieldPlan { Wait = _now() + UnresolvedWait };
        }

        private FieldPlan Drop(ActionRecord a)
        {
            In(tx => Actions.Finish(tx, _scope, a.Id, Actions.Dropped, _now()));
            return new FieldPlan();
        }

        /// <summary>
        /// The server item key whose reconciliation pair an action reads and moves (C4b v4): the item, or on Emby its shared
        /// user-data group (copies with the same provider ids share every user-data field), as the applier names it
        /// (ItemKeys.For: the current group, carrying the target's pairs when the group changed, r50); null while that change
        /// waits for an outstanding application of the previous key (r51).
        /// </summary>
        internal async Task<string?> BaselineKeyAsync(string itemId, string targetKey, CancellationToken ct)
        {
            var group = await _host.SharedGroupAsync(itemId, ct).ConfigureAwait(false);
            return In(tx => ItemKeys.For(tx, _scope, group.Contains(itemId) ? group : group.Concat(new[] { itemId }).ToList(), targetKey));
        }

        private FieldPlan DecideField(ActionRecord a, Resolution target, string baselineKey)
        {
            var p = Payload(a);
            var type = p.GetProperty("type").GetString();
            var switches = _switches();
            var key = TargetKey(target);
            var pendingField = a.Kind == ActionKinds.Played || a.Kind == ActionKinds.Unplayed ? "played" : a.Kind;
            if (In(tx => PendingApplications.Exists(tx, _scope, a.ItemId, pendingField)))
            {
                // Our application of this field is outstanding: its pair is not known until it is finalized or recovered (r48).
                return new FieldPlan { Wait = _now().AddMinutes(1) };
            }
            if (a.Kind == ActionKinds.Favorite || a.Kind == ActionKinds.Rating)
            {
                var obsolete = false;
                var inFlight = In(tx =>
                {
                    obsolete = Actions.NewerForTarget(tx, _scope, a.Kind, key, a.ObservedAt, a.Id);
                    return Actions.InFlightTarget(tx, _scope, a.Kind, key);
                });
                if (obsolete)
                {
                    In(tx => Actions.Finish(tx, _scope, a.Id, Actions.Dropped, _now())); // a newer edit of this target already went
                    return new FieldPlan();
                }
                if (inFlight)
                {
                    return new FieldPlan { Wait = _now().AddSeconds(30) }; // one write per (target, field) in flight
                }
            }
            if (In(tx => FieldAcks.Get(tx, _scope, key, HoldField(a.Kind))).Uncovered)
            {
                // Refused as state_changed: decided again only from a replica that covers the refusal.
                return new FieldPlan { Wait = _now().AddMinutes(1) };
            }
            var view = In(tx => ReplicaView.Of(Replica.Title(tx, _scope, target.MpId)));
            switch (a.Kind)
            {
                case ActionKinds.Played:
                    // Undated when the server never dated it (an earlier watch brought in without a last played date).
                    return Item(a, target, "v1/sync/history", HistoryItem(target,
                        p.TryGetProperty("at", out var at) && at.ValueKind == JsonValueKind.String ? at.GetDateTimeOffset() : (DateTimeOffset?)null), 1);
                case ActionKinds.Unplayed:
                {
                    if (In(tx => FieldAcks.Get(tx, _scope, key, "watched")).Uncovered)
                    {
                        return new FieldPlan { Wait = _now().AddMinutes(1) }; // our own history write is not in the replica yet
                    }
                    var plays = view.Plays(target.EpisodeRef == null ? (long?)null : target.EpisodeMpId);
                    if (plays.Any(x => x.WatchedAt != null && x.WatchedAt > a.ObservedAt))
                    {
                        In(tx => Actions.Finish(tx, _scope, a.Id, Actions.Dropped, _now())); // watched again after the unwatch
                        return new FieldPlan();
                    }
                    if (plays.Count > MaxPlays)
                    {
                        ToReview(a, "too_many_plays");
                        return new FieldPlan();
                    }
                    var item = new Dictionary<string, object?>
                    {
                        ["type"] = target.EpisodeRef == null ? "movie" : "episode",
                        ["ref"] = target.Ref,
                        ["expected"] = new Dictionary<string, object?>
                        {
                            ["claimed"] = target.EpisodeRef != null && view.Claimed(target.EpisodeMpId),
                            // The exact instants the feed gave (r38: never re-serialized, the API compares them exactly).
                            ["plays"] = plays.Select(x => new Dictionary<string, object?> { ["id"] = x.Id, ["kind"] = x.Kind, ["watched_at"] = x.WatchedAtRaw }).ToList(),
                        },
                    };
                    if (target.EpisodeRef != null)
                    {
                        item["episode_ref"] = target.EpisodeRef;
                    }
                    return Item(a, target, "v1/sync/watched/remove", Json(item), plays.Count);
                }
            }
            // Favorites and ratings: decided on the item's CURRENT observation (C4b v5/v6). An action is current only while the
            // exact observation it was made from is still the item's latest (identity, never value: a thumbs-up storing an
            // equal value is a different observation), and never once it lost a reconciliation.
            if (Superseded(a))
            {
                return Drop(a);
            }
            // Reconciled against the last reconciled values.
            if (!view.InLibrary)
            {
                ToReview(a, "not_in_library"); // a favorite or rating never tracks a title
                return new FieldPlan();
            }
            var ack = In(tx => FieldAcks.Get(tx, _scope, key, a.Kind));
            if (a.Kind == ActionKinds.Favorite)
            {
                var server = p.GetProperty("value").GetBoolean();
                var mp = ack.Uncovered ? ack.Value == "1" : view.Favorite;
                var baseline = In(tx =>
                {
                    var b = Baselines.Get<bool>(tx, _scope, baselineKey, a.Kind, key);
                    // A first reconciliation compares with both sides as they were when it was first planned (r38).
                    return b.Known ? b : Snapshots.GetOrPut(tx, _scope, baselineKey, a.Kind, new FieldBaseline<bool>(mp, Previous(p) == "1"));
                });
                var d = WithProvenance(FieldReconciler.Decide(baseline, mp, server, switches.MpToServer, serverToMp: true), a, key, mp ? "1" : "0", server);
                if (d.Action != FieldAction.WriteToMp)
                {
                    return Settle(a, key, d.Action, d.DiscardedServerChange, tx => Baselines.Put(tx, _scope, baselineKey, a.Kind, d.Next, key));
                }
                var body = Json(new Dictionary<string, object?>
                {
                    ["type"] = type, ["ref"] = target.Ref, ["if_current"] = new Dictionary<string, object?> { ["favorite"] = d.IfCurrent },
                });
                return Item(a, target, d.Value ? "v1/sync/favorites" : "v1/sync/favorites/remove", body, 1, baselineKey);
            }
            else
            {
                var server = p.GetProperty("value").GetDouble();
                double? mp = ack.Uncovered
                    ? (ack.Value == null ? (double?)null : double.Parse(ack.Value, CultureInfo.InvariantCulture))
                    : target.EpisodeRef == null ? view.Rating : view.EpisodeRating(target.EpisodeMpId);
                var baseline = In(tx =>
                {
                    var b = Baselines.Get<double?>(tx, _scope, baselineKey, a.Kind, key);
                    if (b.Known)
                    {
                        return b;
                    }
                    var prev = Previous(p);
                    return Snapshots.GetOrPut(tx, _scope, baselineKey, a.Kind,
                        new FieldBaseline<double?>(mp, prev == null ? (double?)null : double.Parse(prev, CultureInfo.InvariantCulture)));
                });
                var d = WithProvenance(FieldReconciler.Decide<double?>(baseline, mp, server, switches.MpToServer, serverToMp: true), a, key,
                    mp?.ToString("R", CultureInfo.InvariantCulture), (double?)server);
                if (d.Action != FieldAction.WriteToMp)
                {
                    return Settle(a, key, d.Action, d.DiscardedServerChange, tx => Baselines.Put(tx, _scope, baselineKey, a.Kind, d.Next, key));
                }
                var item = new Dictionary<string, object?>
                {
                    ["type"] = target.EpisodeRef == null ? type : "episode", ["ref"] = target.Ref, ["rating"] = d.Value,
                    ["if_current"] = new Dictionary<string, object?> { ["rating"] = d.IfCurrent },
                };
                if (target.EpisodeRef != null)
                {
                    item["episode_ref"] = target.EpisodeRef;
                }
                return Item(a, target, "v1/sync/ratings", Json(item), 1, baselineKey);
            }
        }

        /// <summary>
        /// Both sides changed and MP won, but MP's value is our own export of a server observation OLDER than this item's
        /// current change (C4b v5): that MP change was the server's earlier edit coming back, so this newer local change
        /// wins and goes to MP, guarded by MP's value. Any other decision stands.
        /// </summary>
        private FieldDecision<T> WithProvenance<T>(FieldDecision<T> d, ActionRecord a, string targetKey, string? mpEncoded, T server)
        {
            if (!d.DiscardedServerChange)
            {
                return d;
            }
            var ours = In(tx =>
            {
                var export = TargetExports.Get(tx, _scope, targetKey, a.Kind);
                var changedAt = ObservedFields.ObservedAt(tx, _scope.ServerUser, a.ItemId, a.Kind);
                return export.Known && export.Value == mpEncoded && changedAt != null && export.SourceObservedAt < changedAt.Value;
            });
            if (!ours)
            {
                return d;
            }
            var mpNow = d.Next.Mp; // the MP value the decision saw (MP won: its Next is (mp, mp))
            return new FieldDecision<T>(FieldAction.WriteToMp, server, mpNow, false, new FieldBaseline<T>(server, server));
        }

        /// <summary>Lost a reconciliation, or no longer made from the item's latest observation of its field.</summary>
        internal bool Superseded(ActionRecord a) =>
            a.Lost || (a.ObsTick != 0 && a.ObsTick != In(tx => ObservedFields.TickOf(tx, _scope.ServerUser, a.ItemId, a.Kind)));

        /// <summary>The action's recorded value as observed_fields encodes it ("1"/"0" for a favorite, the rating's "R" form).</summary>
        internal static string? Encoded(ActionRecord a)
        {
            var v = Payload(a).GetProperty("value");
            return a.Kind == ActionKinds.Favorite ? (v.GetBoolean() ? "1" : "0")
                : v.ValueKind == JsonValueKind.Number ? v.GetDouble().ToString("R", CultureInfo.InvariantCulture) : null;
        }

        /// <summary>A field decision that sends nothing: None records the baseline; WriteToServer is C4b's (MP's value wins).</summary>
        private FieldPlan Settle(ActionRecord a, string key, FieldAction action, bool discarded, Action<ISqlTransaction> putBaseline)
        {
            In(tx =>
            {
                if (action == FieldAction.None)
                {
                    putBaseline(tx);
                }
                if (discarded)
                {
                    // MP won: every unsettled proposal of this field on this item lost, the frozen ones included (C4b v6).
                    Actions.MarkLost(tx, _scope, a.ItemId, a.Kind);
                    Conflicts.Add(tx, _scope, key, "discarded_server_change", Json(new Dictionary<string, object?> { ["v"] = 1, ["field"] = a.Kind, ["payload"] = a.Payload }), _now());
                }
                Actions.Finish(tx, _scope, a.Id, action == FieldAction.None ? Actions.Done : Actions.Dropped, _now());
            });
            return new FieldPlan();
        }

        private static FieldPlan Item(ActionRecord a, Resolution target, string path, string itemJson, long cost, string? baselineKey = null) =>
            new FieldPlan { Ready = new Ready { Action = a, Target = target, Path = path, ItemJson = itemJson, Cost = cost, BaselineKey = baselineKey } };

        private void ToReview(ActionRecord a, string reason) => In(tx =>
        {
            Actions.Finish(tx, _scope, a.Id, Actions.Review, _now());
            Conflicts.Add(tx, _scope, a.ItemId, reason, Json(new Dictionary<string, object?> { ["v"] = 1, ["action"] = a.Id, ["kind"] = a.Kind }), _now());
        });

        /// <summary>Freezes one endpoint's items into requests of at most 100 items and 256 KiB, each all or nothing.</summary>
        private void FreezeChunks(LinkBinding link, string path, List<Ready> items)
        {
            var chunk = new List<Ready>();
            var bytes = 0;
            void Flush()
            {
                if (chunk.Count == 0)
                {
                    return;
                }
                var c = chunk.ToList();
                var body = Encoding.UTF8.GetBytes("{\"items\":[" + string.Join(",", c.Select(r => r.ItemJson)) + "]}");
                var req = FrozenRequest.Freeze("POST", path, body, link.Generation, _now());
                In(tx =>
                {
                    foreach (var r in c)
                    {
                        Map(tx, r.Action, r.Target, r.BaselineKey);
                    }
                    Actions.Freeze(tx, _scope, link.Generation, path, req, c.Sum(r => r.Cost), c.Select(r => r.Action.Id).ToList(), _now(),
                        c.Select(r => r.Cost).ToList());
                }, rollbackOn: typeof(FreezeRefusedException));
                chunk.Clear();
                bytes = 0;
            }
            foreach (var r in items)
            {
                var size = Encoding.UTF8.GetByteCount(r.ItemJson) + 1;
                if (chunk.Count == MaxItems || bytes + size + 16 > MaxBytes)
                {
                    Flush();
                }
                chunk.Add(r);
                bytes += size;
            }
            Flush();
        }

        // ---- shared ----------------------------------------------------------------------------------------------

        private Task<Resolution> ResolveAsync(GateHold hold, LinkBinding link, JsonElement p, CancellationToken ct)
        {
            var type = p.GetProperty("type").GetString();
            var ids = Ids(p.GetProperty("ids"));
            return type == "episode"
                ? _resolver.EpisodeAsync(hold, link, Ids(p.GetProperty("series")), new ServerEpisode("", ids, null, null), ct)
                : _resolver.TitleAsync(hold, link, type == "show" ? "show" : "movie", ids, ct);
        }

        private void Map(ISqlTransaction tx, ActionRecord a, Resolution t, string? baselineKey = null)
        {
            var gen = Mappings.Put(tx, _scope, a.ItemId, t.Ref, t.EpisodeRef, "mapped", _now());
            if (!Actions.Map(tx, _scope, a.Id, t.Ref!, t.EpisodeRef, gen, _now(), TargetKey(t), baselineKey ?? "item:" + a.ItemId))
            {
                throw new FreezeRefusedException();
            }
        }

        /// <summary>The acknowledgement field that holds a refused (state_changed) action until the replica covers the refusal.</summary>
        internal static string HoldField(string kind) => kind + "#hold";

        /// <summary>
        /// The canonical target (r39): the title's catalog id, and an episode's OWN catalog id, never the provider id that
        /// happened to match it (two copies matched through tvdb: and tmdb: are one target). Keys baselines, snapshots,
        /// acknowledgements, coalescing and the one-in-flight rule; the provider ref stays the wire's.
        /// </summary>
        internal static string TargetKey(Resolution t) =>
            t.EpisodeRef == null ? t.Ref! : t.Ref + "/ep:" + t.EpisodeMpId.ToString(CultureInfo.InvariantCulture);

        private static string HistoryItem(Resolution t, DateTimeOffset? at)
        {
            var item = new Dictionary<string, object?>
            {
                ["type"] = t.EpisodeRef == null ? "movie" : "episode",
                ["ref"] = t.Ref,
            };
            if (at != null)
            {
                item["watched_at"] = at.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
            }
            if (t.EpisodeRef != null)
            {
                item["episode_ref"] = t.EpisodeRef;
            }
            return Json(item);
        }

        private static string? Previous(JsonElement p) =>
            p.TryGetProperty("previous", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static ProviderIds Ids(JsonElement e) => e.ValueKind != JsonValueKind.Object ? new ProviderIds() : new ProviderIds(
            e.TryGetProperty("tvdb", out var tv) && tv.ValueKind == JsonValueKind.Number ? tv.GetInt64() : (long?)null,
            e.TryGetProperty("tmdb", out var tm) && tm.ValueKind == JsonValueKind.Number ? tm.GetInt64() : (long?)null,
            e.TryGetProperty("imdb", out var im) && im.ValueKind == JsonValueKind.String ? im.GetString() : null);

        internal static JsonElement Payload(ActionRecord a) => JsonDocument.Parse(a.Payload).RootElement.Clone();

        private static string Json(object v) => JsonSerializer.Serialize(v);

        private void In(Action<ISqlTransaction> work, Type? rollbackOn = null)
        {
            using (var tx = _db.Begin())
            {
                try
                {
                    work(tx);
                }
                catch (Exception e) when (rollbackOn != null && rollbackOn.IsInstanceOfType(e))
                {
                    return; // disposed without commit: nothing of it is written
                }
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
