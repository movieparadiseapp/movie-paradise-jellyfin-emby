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
    /// <summary>What a server user applies from Movie Paradise to the server (C4b v7).</summary>
    public sealed class ApplySwitches
    {
        /// <summary>Movie Paradise's values reach the server (off pauses every application).</summary>
        public bool MpToServer { get; set; } = true;

        /// <summary>Ratings are written to the server (Jellyfin: numeric; Emby: P-12, off until the owner decides).</summary>
        public bool RatingsToServer { get; set; } = true;

        /// <summary>Resume points reach the server (P-4: Emby only in 7.0.0).</summary>
        public bool ResumeToServer { get; set; }

        /// <summary>The plugin-owned To Watch playlist.</summary>
        public bool ToWatch { get; set; } = true;

        public string PlaylistName { get; set; } = "Movie Paradise To Watch";
    }

    /// <summary>
    /// Applies Movie Paradise's state to the server (C4b design v7), under the user's link gate, from the replica's
    /// COMPLETE title states, never writing to Movie Paradise. Each mapped server item (Emby: user-data group) is decided
    /// on ITS reconciliation pair (the one store C4a uses too) by the committed FieldReconciler; only WriteToServer and
    /// None are acted on here (WriteToMp is C4a's). Every save: P-6 clear, active playback checked over every affected
    /// item, a pending application per field committed BEFORE the save, the save (the host flags its own callbacks), then
    /// one finalizing transaction (tick-conditional: never over a newer pair or observation). A watched clear is a
    /// candidate verified against the catalog first (P-2).
    /// </summary>
    public sealed class ServerApplier
    {
        public static readonly TimeSpan RecoverAfter = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);
        private const int TitlesPerRun = 50;

        private readonly ISqlDatabase _db;
        private readonly Scope _scope;
        private readonly IMediaServerHost _host;
        private readonly BoundSender _sender;
        private readonly IdentityResolver _resolver;
        private readonly Pacer _pacer;
        private readonly Func<ApplySwitches> _switches;
        private readonly Func<DateTimeOffset> _now;

        /// <summary>When each outstanding clear candidate (item key | target key) first arose: its verification's identity view begins then (r49).</summary>
        private readonly Dictionary<string, DateTimeOffset> _clearSince = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        public ServerApplier(ISqlDatabase db, Scope scope, IMediaServerHost host, BoundSender sender, IdentityResolver resolver, Pacer pacer,
            Func<ApplySwitches> switches, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _scope = scope;
            _host = host;
            _sender = sender;
            _resolver = resolver;
            _pacer = pacer;
            _switches = switches;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        private string User => _scope.ServerUser;

        /// <summary>False until this process's first pass (which marks the playlist stale).</summary>
        private bool _started;

        /// <summary>Applies the dirty titles and the To Watch playlist; returns when a deferred application should be tried again.</summary>
        public async Task<DateTimeOffset?> ApplyAsync(GateHold hold, LinkBinding link, CancellationToken ct)
        {
            hold.Require(User);
            var switches = _switches();
            if (!switches.MpToServer || !TraktRules.SyncAllowed(_host.TraktState(User)))
            {
                return null; // sync off, or P-6: nothing is applied
            }
            if (!In(tx => BaselineState.Done(tx, User) && Replica.Generations(tx, _scope).Current != 0))
            {
                return null; // nothing before the link baseline and a complete replica
            }
            await RecoverAsync(hold, ct).ConfigureAwait(false);
            if (!_started)
            {
                // A restart: the playlist's server-side membership may have changed while the plugin was not running.
                In(tx => Playlists.MarkStale(tx, User));
                _started = true;
            }
            if (In(tx => ApplySweep.Last(tx, _scope) is DateTimeOffset last ? _now() - last >= TimeSpan.FromDays(1) : true))
            {
                await SweepAsync(ct).ConfigureAwait(false);
            }
            DateTimeOffset? next = null;
            foreach (var (media, markedAt) in In(tx => ApplyDirty.Next(tx, _scope, _now(), TitlesPerRun)))
            {
                var retry = await ApplyTitleAsync(hold, link, media, switches, ct).ConfigureAwait(false);
                if (retry == null)
                {
                    In(tx => ApplyDirty.Clear(tx, _scope, media, markedAt));
                }
                else
                {
                    // Waits durably until its retry time (r72): skipped until then, so it never starves the titles behind it.
                    In(tx => ApplyDirty.Defer(tx, _scope, media, markedAt, retry.Value));
                    next = next == null || retry < next ? retry : next;
                }
            }
            var due = In(tx => ApplyDirty.EarliestDue(tx, _scope, _now()));
            if (due != null && (next == null || due < next))
            {
                next = due; // a title deferred by an earlier pass or before a restart
            }
            if (switches.ToWatch)
            {
                await ToWatchAsync(switches, ct).ConfigureAwait(false);
            }
            return next;
        }

        /// <summary>
        /// The daily sweep (r48, r49): the server's items are enumerated page by page, so a copy or an episode added without any
        /// event is discovered (its titles woken; an item this user never observed is observed as it is, classified Baseline,
        /// like the link pass), then every replica title is applied again (missed wakes). Marked done only at its end.
        /// </summary>
        private async Task SweepAsync(CancellationToken ct)
        {
            string? token = null;
            do
            {
                var page = await _host.ItemsAsync(User, BaselinePass.Kinds, token, ct).ConfigureAwait(false);
                In(tx =>
                {
                    foreach (var item in page.Items)
                    {
                        var at = _now();
                        var unobserved = !ObservedFields.Get(tx, User, item.ItemId, "played").Seen;
                        Intake.Discovered(tx, _scope, item, at);
                        if (unobserved)
                        {
                            BaselinePass.Observe(tx, User, item, at);
                        }
                    }
                });
                token = page.Next;
            }
            while (token != null);
            In(tx =>
            {
                foreach (var (media, _) in Replica.All(tx, _scope))
                {
                    ApplyDirty.Mark(tx, _scope, media, _now());
                }
                ApplySweep.Mark(tx, _scope, _now());
                Playlists.MarkStale(tx, User); // the daily sweep sets the playlist again (episodes added without an event)
            });
        }

        // ---- per title -----------------------------------------------------------------------------------------

        private sealed class Desired
        {
            public string TargetKey = "";
            public bool InLibrary;
            public bool? Favorite;
            public bool RatingApplies;
            public double? Rating;
            public (bool Watched, int Plays, DateTimeOffset? Last) Watched;
            public (long PositionMs, DateTimeOffset EventAt)? Point;
            public long Title;
            public long? Episode;
        }

        /// <summary>Applies one title to every mapped item; null when done, else when to try again.</summary>
        private async Task<DateTimeOffset?> ApplyTitleAsync(GateHold hold, LinkBinding link, long media, ApplySwitches switches, CancellationToken ct)
        {
            var title = In(tx => Replica.Title(tx, _scope, media));
            if (title == null)
            {
                return await DeletedTitleAsync(hold, link, media, switches, ct).ConfigureAwait(false);
            }
            var view = ReplicaView.Of(title);
            DateTimeOffset? retry = null;
            var done = new HashSet<string>(StringComparer.Ordinal);
            if (title.MediaType == "movie")
            {
                foreach (var item in Mapped(media, "movie"))
                {
                    var desired = new Desired
                    {
                        TargetKey = "mp:" + media.ToString(CultureInfo.InvariantCulture), InLibrary = view.InLibrary,
                        Favorite = view.InLibrary ? view.Favorite : (bool?)null, RatingApplies = true, Rating = view.Rating,
                        Watched = view.MovieWatched(), Point = view.Point(null), Title = media,
                    };
                    retry = Min(retry, await ApplyItemAsync(hold, link, item, desired, switches, done, ct).ConfigureAwait(false));
                }
                return retry;
            }
            if (title.MediaType != "show")
            {
                return null;
            }
            var series = Mapped(media, "series");
            foreach (var s in series)
            {
                var desired = new Desired
                {
                    TargetKey = "mp:" + media.ToString(CultureInfo.InvariantCulture), InLibrary = view.InLibrary,
                    Favorite = view.InLibrary ? view.Favorite : (bool?)null, RatingApplies = true, Rating = view.Rating, Title = media,
                };
                retry = Min(retry, await ApplyItemAsync(hold, link, s, desired, switches, done, ct).ConfigureAwait(false));
            }
            if (series.Count == 0)
            {
                return retry;
            }
            var index = await _resolver.IndexForAsync(hold, link, media, ct).ConfigureAwait(false);
            if (index.Episodes == null)
            {
                return Min(retry, index.Wait?.NotBefore ?? _now() + Retry);
            }
            foreach (var s in series)
            {
                foreach (var ep in In(tx => ServerItems.EpisodesOf(tx, s.ItemId)))
                {
                    if (ep.Number != null && ep.NumberEnd != null && ep.NumberEnd > ep.Number)
                    {
                        continue; // a multi-episode file is never a target of incoming application (C4b v7, section 2)
                    }
                    var match = EpisodeMatcher.Match(new ServerEpisode(ep.ItemId, ep.Ids, ep.Season, ep.Number), index.Episodes);
                    if (match.Kind != EpisodeMatchKind.Matched)
                    {
                        continue; // Ambiguous or Unresolved: never applied
                    }
                    var mpEp = match.Episode!.MpId;
                    var desired = new Desired
                    {
                        TargetKey = "mp:" + media.ToString(CultureInfo.InvariantCulture) + "/ep:" + mpEp.ToString(CultureInfo.InvariantCulture),
                        InLibrary = view.InLibrary, RatingApplies = true, Rating = view.EpisodeRating(mpEp),
                        Watched = Summary(view.EpisodeWatched(mpEp)), Point = view.Point(mpEp), Title = media, Episode = mpEp,

                    };
                    retry = Min(retry, await ApplyItemAsync(hold, link, ep, desired, switches, done, ct).ConfigureAwait(false));
                }
            }
            return retry;
        }

        /// <summary>
        /// A title entity the feed deleted (r48): its projections are still recorded as pairs, so every item we had projected
        /// watched is a candidate clear, verified like any other (a merge answers another title: preserved and remapped; a
        /// genuine removal: cleared). A pair's items are the ones recorded under its key now (r49: a group whose first member
        /// left is reached through the others; r50: an item re-keyed into another group is not), and only an item whose
        /// identity names no other live title (r50: one re-identified as another title is not this target any more).
        /// </summary>
        private async Task<DateTimeOffset?> DeletedTitleAsync(GateHold hold, LinkBinding link, long media, ApplySwitches switches, CancellationToken ct)
        {
            DateTimeOffset? retry = null;
            var done = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (itemKey, targetKey, mpJson, _) in In(tx => Baselines.OfTitle(tx, _scope, media, "watched")))
            {
                if (mpJson != "true" || !OutboxRunner.TryParseKey(targetKey, out var title, out var episode))
                {
                    continue; // only projections MP had watched
                }
                foreach (var member in In(tx => ItemKeys.Members(tx, _scope, itemKey)))
                {
                    var item = In(tx => ServerItems.Get(tx, member));
                    if (item == null || In(tx => NamesAnotherTitle(tx, item, title)))
                    {
                        continue;
                    }
                    var desired = new Desired
                    {
                        TargetKey = targetKey, Title = title, Episode = episode, Watched = (false, 0, null),
                    };
                    retry = Min(retry, await ApplyItemAsync(hold, link, item, desired, switches, done, ct).ConfigureAwait(false));
                }
            }
            return retry;
        }

        /// <summary>The item's identity (an episode: its show's) names a live title other than <paramref name="title"/>.</summary>
        private bool NamesAnotherTitle(ISqlTransaction tx, ServerItemRecord item, long title)
        {
            var type = item.Kind == "movie" ? "movie" : "show";
            return TargetIdentity.Pairs(item.Kind == "episode" ? item.SeriesIds : item.Ids).Any(p => Replica.TitlesBy(tx, _scope, p.Provider, p.Value, type).Any(t => t != title));
        }

        private static (bool, int, DateTimeOffset?) Summary((bool Watched, int Plays, bool Claimed, DateTimeOffset? Last) w) =>
            (w.Watched, w.Plays, w.Claimed && w.Plays == 0 ? null : w.Last);

        /// <summary>The server items of a kind whose provider ids name this title and only this title (every id agrees).</summary>
        private List<ServerItemRecord> Mapped(long media, string kind) => In(tx => TargetIdentity.Mapped(tx, _scope, media, kind));

        // ---- per item ------------------------------------------------------------------------------------------

        private async Task<DateTimeOffset?> ApplyItemAsync(GateHold hold, LinkBinding link, ServerItemRecord item, Desired want, ApplySwitches switches,
            HashSet<string> done, CancellationToken ct)
        {
            var reported = await _host.SharedGroupAsync(item.ItemId, ct).ConfigureAwait(false);
            IReadOnlyList<string> group = reported.Contains(item.ItemId) ? reported : reported.Concat(new[] { item.ItemId }).ToList();
            var view = await _host.ItemAsync(User, item.ItemId, ct).ConfigureAwait(false);
            var data = view?.UserData;
            if (data == null)
            {
                return null; // gone from the server: another member of its group may still be reached
            }
            var itemKey = In(tx => ItemKeys.For(tx, _scope, group, want.TargetKey));
            if (itemKey == null)
            {
                return _now() + Retry; // the group changed while an application of its previous key is outstanding: after recovery (r51)
            }
            if (!done.Add(itemKey + "|" + want.TargetKey))
            {
                return null; // one application per user-data group
            }
            var change = new UserDataChange();
            var pending = new List<(string Field, string? Preimage, string? Expected, string? Mp, string? Summary)>();
            var lost = new List<string>();
            DateTimeOffset? retry = null;
            // A field with an application still outstanding is not decided until it is finalized or recovered (r48), and keeps
            // the title's obligation: it is decided again on a later pass (r49).
            var fenced = false;
            bool Fenced(ISqlTransaction tx, string field)
            {
                var f = group.Any(m => PendingApplications.Exists(tx, _scope, m, field));
                fenced |= f;
                return f;
            }
            In(tx =>
            {
                // Favorite (titles only).
                if (want.Favorite != null && !Fenced(tx, ActionKinds.Favorite))
                {
                    var ack = FieldAcks.Get(tx, _scope, want.TargetKey, ActionKinds.Favorite);
                    var mp = ack.Uncovered ? ack.Value == "1" : want.Favorite.Value;
                    var d = FieldReconciler.Decide(Baselines.Get<bool>(tx, _scope, itemKey, ActionKinds.Favorite, want.TargetKey), mp, data.IsFavorite, true, true);
                    Act(tx, d, itemKey, want.TargetKey, ActionKinds.Favorite, item.ItemId, mp ? "1" : "0", Flag(data.IsFavorite), lost,
                        v => { change.IsFavorite = v; pending.Add((ActionKinds.Favorite, Flag(data.IsFavorite), Flag(v), Flag(v), null)); });
                }
                // Rating (Jellyfin numeric; Emby behind P-12).
                if (want.RatingApplies && switches.RatingsToServer && want.InLibrary && !Fenced(tx, ActionKinds.Rating))
                {
                    var ack = FieldAcks.Get(tx, _scope, want.TargetKey, ActionKinds.Rating);
                    double? mp = ack.Uncovered ? (ack.Value == null ? (double?)null : double.Parse(ack.Value, CultureInfo.InvariantCulture)) : want.Rating;
                    var d = FieldReconciler.Decide<double?>(Baselines.Get<double?>(tx, _scope, itemKey, ActionKinds.Rating, want.TargetKey), mp, data.Rating, true, true);
                    Act(tx, d, itemKey, want.TargetKey, ActionKinds.Rating, item.ItemId, R(mp), R(data.Rating), lost, v =>
                    {
                        if (v == null)
                        {
                            change.ClearRating = true;
                        }
                        else
                        {
                            change.Rating = v;
                        }
                        pending.Add((ActionKinds.Rating, R(data.Rating), R(v), R(v), null));
                    });
                }
            });
            // Watched (movies and episodes; a series item carries no watched state of its own). A hold keeps the title's
            // obligation: it is applied once the hold is gone (r48).
            if (item.Kind != "series")
            {
                if (WatchedGuarded(group, want) || In(tx => Fenced(tx, "played")))
                {
                    retry = _now() + Retry;
                }
                else
                {
                    var r = await WatchedAsync(hold, link, item.ItemId, view!.Ids, itemKey, group, want, data, change, pending, ct).ConfigureAwait(false);
                    retry = Min(retry, r);
                }
            }
            // Resume (P-4: Emby only), to an isolated item: a point newer than local playback and our last one is applied; a
            // point we applied that disappeared with completion evidence is cleared while the server's position is still ours.
            if (switches.ResumeToServer && group.Count == 1 && !In(tx => Fenced(tx, "position")))
            {
                var (local, applied) = In(tx => (ObservedFields.ObservedAt(tx, User, item.ItemId, "position"), Baselines.Get<long>(tx, _scope, itemKey, "resume", want.TargetKey)));
                if (want.Point != null)
                {
                    var point = want.Point.Value;
                    var fresh = (local == null || point.EventAt > local.Value) && (!applied.Known || point.EventAt.ToUnixTimeMilliseconds() > applied.Mp);
                    if (fresh && point.PositionMs * 10000 != data.PlaybackPositionTicks)
                    {
                        change.PlaybackPositionTicks = point.PositionMs * 10000;
                        pending.Add(("position", T(data.PlaybackPositionTicks), T(change.PlaybackPositionTicks.Value), point.EventAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), null));
                    }
                }
                else if (applied.Known && applied.Server != 0 && applied.Server == data.PlaybackPositionTicks && Completed(want, applied.Mp))
                {
                    change.PlaybackPositionTicks = 0;
                    pending.Add(("position", T(data.PlaybackPositionTicks), "0", applied.Mp.ToString(CultureInfo.InvariantCulture), null));
                }
            }
            if (fenced)
            {
                retry = Min(retry, _now() + Retry);
            }
            if (lost.Count > 0)
            {
                In(tx =>
                {
                    foreach (var field in lost)
                    {
                        foreach (var member in group)
                        {
                            Actions.MarkLost(tx, _scope, member, field); // MP won: every copy's proposal of this field lost
                        }
                    }
                });
            }
            if (pending.Count == 0)
            {
                return retry;
            }
            return Min(retry, await SaveAsync(item.ItemId, group, itemKey, want, change, pending, ct).ConfigureAwait(false));
        }

        /// <summary>Completion evidence for a vanished point: MP shows the target watched with a play at or after the point.</summary>
        private static bool Completed(Desired want, long pointEventAtMs) =>
            want.Watched.Watched && want.Watched.Last != null && want.Watched.Last.Value.ToUnixTimeMilliseconds() >= pointEventAtMs;

        private static string T(long ticks) => ticks.ToString(CultureInfo.InvariantCulture);

        /// <summary>Acts on a field decision: WriteToServer -> the change; None -> the pair; MP-wins -> the losing proposals.</summary>
        private void Act<T>(ISqlTransaction tx, FieldDecision<T> d, string itemKey, string targetKey, string field, string itemId, string? mpEncoded,
            string? serverEncoded, List<string> lost, Action<T> write)
        {
            if (d.DiscardedServerChange)
            {
                // Our own export of an older server observation coming back is not an independent MP edit: the newer local
                // change is C4a's to send (C4b v7, section 3); otherwise MP won and every proposal of the field lost.
                var export = TargetExports.Get(tx, _scope, targetKey, field);
                var changedAt = ObservedFields.ObservedAt(tx, User, itemId, field);
                if (export.Known && export.Value == mpEncoded && changedAt != null && export.SourceObservedAt < changedAt.Value)
                {
                    return;
                }
                lost.Add(field);
            }
            switch (d.Action)
            {
                case FieldAction.WriteToServer:
                    write(d.Value);
                    break;
                case FieldAction.None:
                    Baselines.Put(tx, _scope, itemKey, field, d.Next, targetKey);
                    break;
            }
        }

        /// <summary>
        /// Only real local watches block the watched projection (C4b v7, section 4): an unsettled watch-flagged action of the
        /// canonical target or of ANY item the save would affect (the whole group), an unsettled watch-flagged action not mapped
        /// yet of any copy that may be the same target (r49: another copy's completion before the planner maps it), a local
        /// Played change of any group member not exported yet, or an uncovered "watched" hold of the target.
        /// </summary>
        private bool WatchedGuarded(IReadOnlyCollection<string> group, Desired want) => In(tx =>
        {
            var targetKey = want.TargetKey;
            if (group.Any(itemId =>
                tx.Query(@"SELECT 1 FROM actions WHERE server_user = $1 AND account = $2 AND watch = 1 AND state IN ($3, $4, $5)
                    AND (target_key = $6 OR item_id = $7) LIMIT 1", User, _scope.Account, Actions.Pending, Actions.Mapped, Actions.Frozen, targetKey, itemId).Count > 0
                || tx.Query(@"SELECT 1 FROM actions WHERE server_user = $1 AND account = $2 AND item_id = $3 AND kind IN ($4, $5) AND state IN ($6, $7, $8) LIMIT 1",
                    User, _scope.Account, itemId, ActionKinds.Played, ActionKinds.Unplayed, Actions.Pending, Actions.Mapped, Actions.Frozen).Count > 0)
                || FieldAcks.Get(tx, _scope, targetKey, "watched").Uncovered)
            {
                return true;
            }
            var unmapped = new List<string>();
            foreach (var r in tx.Query(@"SELECT DISTINCT item_id FROM actions WHERE server_user = $1 AND account = $2 AND watch = 1 AND state IN ($3, $4, $5)
                AND target_key IS NULL", User, _scope.Account, Actions.Pending, Actions.Mapped, Actions.Frozen))
            {
                unmapped.Add(r.Text(0)!);
            }
            if (unmapped.Count == 0)
            {
                return false;
            }
            var copies = TargetIdentity.Copies(tx, _scope, want.Title, want.Episode, want.TargetKey);
            return unmapped.Any(copies.Contains);
        });

        /// <summary>The count/date projection, or a verified clear; returns a retry time when verification is unavailable.</summary>
        private async Task<DateTimeOffset?> WatchedAsync(GateHold hold, LinkBinding link, string itemId, ProviderIds current, string itemKey, IReadOnlyCollection<string> group,
            Desired want, ServerUserData data, UserDataChange change, List<(string Field, string? Preimage, string? Expected, string? Mp, string? Summary)> pending, CancellationToken ct)
        {
            var (watched, plays, last) = want.Watched;
            var pair = In(tx => Baselines.Get<bool>(tx, _scope, itemKey, "watched", want.TargetKey));
            var d = FieldReconciler.Decide(pair, watched, data.Played, true, true);
            var count = Math.Max(1, plays);
            var summary = SummaryOf(count, last);
            var candidate = itemKey + "|" + want.TargetKey;
            if (!(d.Action == FieldAction.WriteToServer && !d.Value))
            {
                _clearSince.Remove(candidate); // no clear candidate: a later one starts its own identity view
            }
            if (d.Action == FieldAction.WriteToServer && d.Value)
            {
                Project(change, count, last);
                pending.Add(("played", Flag(data.Played), "1", "1", summary));
                return null;
            }
            if (d.Action == FieldAction.WriteToServer && !d.Value)
            {
                // A candidate clear (P-2): verified against the catalog before anything.
                if (!_clearSince.TryGetValue(candidate, out var since))
                {
                    // At the journal's precision (milliseconds), so the candidate's own traversal is never "older" (r50).
                    _clearSince[candidate] = since = DateTimeOffset.FromUnixTimeMilliseconds(_now().ToUnixTimeMilliseconds());
                }
                var verification = await VerifyClearAsync(hold, link, want, current, since, ct).ConfigureAwait(false);
                // A play may have completed while the verification was out (r48): the guards are checked again, over the
                // whole group, before the clear is decided.
                var decision = UnwatchRules.Decide(verification, true, newerLocalPlayPending: WatchedGuarded(group, want));
                if (decision == UnwatchDecision.ApplyOnServer || decision == UnwatchDecision.PreserveAndRemap)
                {
                    _clearSince.Remove(candidate);
                }
                switch (decision)
                {
                    case UnwatchDecision.ApplyOnServer:
                        change.Played = false;
                        pending.Add(("played", Flag(data.Played), "0", "0", null));
                        return null;
                    case UnwatchDecision.PreserveAndRemap:
                        In(tx => Conflicts.Add(tx, _scope, itemId, "unwatch_mapping_invalid",
                            JsonSerializer.Serialize(new Dictionary<string, object?> { ["v"] = 1, ["target"] = want.TargetKey }), _now()));
                        return null;
                    case UnwatchDecision.StayPending:
                    case UnwatchDecision.DeferForLocalPlay:
                        return _now() + Retry;
                    default:
                        return null;
                }
            }
            if (watched && data.Played && pair.Known && pair.Server)
            {
                // Watched on both sides as reconciled: the summary follows MP's CHANGES (Phase E design v11, E-b), decreases
                // and earlier/undated dates too. A summary already applied is never written again for a server-only change
                // (another item on a shared Emby record, or a local edit), so two titles on one record cannot rewrite it on
                // every pass.
                var stored = In(tx => Baselines.Get<string>(tx, _scope, itemKey, "watched_summary", want.TargetKey));
                var applied = stored.Known && stored.Mp == summary;
                if (data.PlayCount != count || !SameDay(data.LastPlayedDate, last))
                {
                    if (!applied)
                    {
                        Project(change, count, last);
                        pending.Add(("played", "1", "1", "1", summary));
                        return null;
                    }
                }
                else if (!applied)
                {
                    In(tx => Baselines.Put(tx, _scope, itemKey, "watched_summary", new FieldBaseline<string>(summary, summary), want.TargetKey));
                }
            }
            if (d.Action == FieldAction.None)
            {
                In(tx => Baselines.Put(tx, _scope, itemKey, "watched", d.Next, want.TargetKey));
            }
            return null;
        }

        private static void Project(UserDataChange change, int count, DateTimeOffset? last)
        {
            change.Played = true;
            change.PlayCount = count;
            if (last != null)
            {
                change.LastPlayedDate = last;
            }
            else
            {
                change.ClearLastPlayedDate = true;
            }
        }

        /// <summary>The watched summary as the pair stores it: the play count and the last played time (milliseconds, or empty).</summary>
        private static string SummaryOf(int count, DateTimeOffset? last) =>
            count.ToString(CultureInfo.InvariantCulture) + "|" + (last == null ? "" : last.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));

        /// <summary>Whether the server shows this summary (the projection's own comparison).</summary>
        private static bool SummaryShown(string summary, ServerUserData d)
        {
            var parts = summary.Split('|');
            var last = parts[1].Length == 0 ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(parts[1], CultureInfo.InvariantCulture));
            return d.PlayCount == int.Parse(parts[0], CultureInfo.InvariantCulture) && SameDay(d.LastPlayedDate, last);
        }

        private static bool SameDay(DateTimeOffset? a, DateTimeOffset? b) => a == null ? b == null : b != null && (a.Value - b.Value).Duration() < TimeSpan.FromSeconds(1);

        /// <summary>
        /// P-2 verification of a candidate clear, positive on the item's CURRENT ids (<paramref name="current"/>, as the host
        /// has them now): the exact target still active and unambiguous, and not watched. A movie: the library check is asked
        /// by every id the item has, and every one must answer the SAME title (r51: an id naming another title, none, or
        /// several means the item is not this target, or cannot be shown to be: preserved), with no plays. An episode: the
        /// WHOLE show's identity view, from a traversal begun at or after the candidate (<paramref name="since"/>), and the
        /// committed matcher must match the episode's exact ids to the same catalog episode (r49: a duplicate claim in any
        /// season is ambiguous; a traversal that cannot complete now leaves the clear pending).
        /// </summary>
        private async Task<UnwatchVerification> VerifyClearAsync(GateHold hold, LinkBinding link, Desired want, ProviderIds current, DateTimeOffset since,
            CancellationToken ct)
        {
            var view = In(tx => ReplicaView.Of(Replica.Title(tx, _scope, want.Title)));
            if (want.Episode == null ? view.MovieWatched().Watched : view.EpisodeWatched(want.Episode.Value).Watched)
            {
                return UnwatchVerification.WatchedAgain;
            }
            try
            {
                if (want.Episode == null)
                {
                    var refs = IdentityResolver.Refs("movie", current);
                    if (refs.Count == 0)
                    {
                        return UnwatchVerification.MappingInvalid;
                    }
                    if (_pacer.NotBefore(RequestClass.Request) > _now())
                    {
                        return UnwatchVerification.Unavailable;
                    }
                    var answer = await _sender.SendAsync(hold, link, HttpMethod.Get, "v1/library/check?ids=" + string.Join(",", refs.Select(Uri.EscapeDataString)),
                        null, null, ct).ConfigureAwait(false);
                    _pacer.Observe(RequestClass.Request, answer);
                    if (answer.Kind != AnswerKind.Ok)
                    {
                        return UnwatchVerification.Unavailable;
                    }
                    var items = JsonDocument.Parse(answer.Body).RootElement.GetProperty("items");
                    if (items.GetArrayLength() != refs.Count)
                    {
                        return UnwatchVerification.Unavailable; // a malformed answer: nothing cleared
                    }
                    var plays = 0;
                    foreach (var result in items.EnumerateArray())
                    {
                        var status = result.GetProperty("status").GetString();
                        if (status != "ok" && status != "not_in_library")
                        {
                            return UnwatchVerification.MappingInvalid; // unresolved, ambiguous or invalid: identity not established
                        }
                        if (!(result.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object && media.TryGetProperty("ids", out var ids)
                            && ids.TryGetProperty("mp", out var mp) && mp.ValueKind == JsonValueKind.Number && mp.GetInt64() == want.Title))
                        {
                            return UnwatchVerification.MappingInvalid; // the item's id names another title (a merge, a correction): never cleared
                        }
                        if (result.TryGetProperty("library", out var lib) && lib.ValueKind == JsonValueKind.Object
                            && lib.TryGetProperty("plays", out var p) && p.ValueKind == JsonValueKind.Number)
                        {
                            plays = Math.Max(plays, p.GetInt32());
                        }
                    }
                    return plays == 0 ? UnwatchVerification.Verified : UnwatchVerification.WatchedAgain;
                }
                if (current.IsEmpty)
                {
                    return UnwatchVerification.MappingInvalid;
                }
                var show = await _resolver.FreshIndexAsync(hold, link, want.Title, since, ct).ConfigureAwait(false);
                if (show.Wait?.Reason == IdentityResolver.TitleNotFound)
                {
                    return UnwatchVerification.MappingInvalid; // the show is gone: the target is not active, preserved and reported
                }
                if (show.Episodes == null)
                {
                    return UnwatchVerification.Unavailable; // 409 structure_changed, 429, 503, pacing, a malformed page: nothing cleared
                }
                var match = EpisodeMatcher.Match(new ServerEpisode("", current, null, null), show.Episodes);
                return match.Kind == EpisodeMatchKind.Matched && match.Episode!.MpId == want.Episode
                    ? UnwatchVerification.Verified
                    : UnwatchVerification.MappingInvalid; // parked, gone, ambiguous, or another episode: preserved
            }
            catch (Exception e) when (e is JsonException || e is KeyNotFoundException || e is InvalidOperationException || e is IndexOutOfRangeException)
            {
                return UnwatchVerification.Unavailable;
            }
        }

        // ---- the save lifecycle --------------------------------------------------------------------------------

        private async Task<DateTimeOffset?> SaveAsync(string itemId, IReadOnlyList<string> group, string itemKey, Desired want, UserDataChange change,
            List<(string Field, string? Preimage, string? Expected, string? Mp, string? Summary)> pending, CancellationToken ct)
        {
            if (!TraktRules.SyncAllowed(_host.TraktState(User)))
            {
                return _now() + Retry; // P-6 right before the save: the obligation stays (r48)
            }
            if (_host.IsPlaybackActive(User, group))
            {
                return _now() + Retry; // active playback over every item the save can affect: later
            }
            if (change.Played != null && WatchedGuarded(group, want))
            {
                return _now() + Retry; // a local watch appeared since the decision: it wins, decided again later (r48)
            }
            var ids = In(tx => pending.Select(p => PendingApplications.Add(tx, _scope, itemId, p.Field, p.Preimage, p.Expected, _now(), itemKey, p.Mp, want.TargetKey,
                p.Summary, p.Summary)).ToList());
            change.Applications = ids; // only this save's callbacks acknowledge them (r49)
            if (!await _host.ApplyUserDataAsync(User, itemId, change, ct).ConfigureAwait(false))
            {
                // Nothing was saved (gone, or no longer the user's to see, J1a #6): the applications never happened; the pairs
                // stay, and the target is decided again later.
                In(tx =>
                {
                    foreach (var id in ids)
                    {
                        PendingApplications.Remove(tx, id);
                    }
                });
                return _now() + Retry;
            }
            In(tx =>
            {
                foreach (var id in ids)
                {
                    Finalize(tx, id);
                }
            });
            return null;
        }

        /// <summary>
        /// Ends a pending application whose save happened: deleted, and the pair moved to (MP, expected) unless a newer pair
        /// was written since the application began; a played application's watched summary moves with the watched pair, in
        /// the same transaction (E-b). observed_fields is never rewritten here (the callback recorded it).
        /// </summary>
        private void Finalize(ISqlTransaction tx, Guid id)
        {
            var p = tx.Query("SELECT field, item_key, mp_value, expected, created_tick, target_key, summary_mp, summary_expected FROM pending_applications WHERE id = $1",
                id.ToString("N"));
            if (p.Count == 0)
            {
                return;
            }
            var (field, itemKey, mp, expected, tick, target) = (p[0].Text(0)!, p[0].Text(1), p[0].Text(2), p[0].Text(3), p[0].Long(4)!.Value, p[0].Text(5));
            PendingApplications.Remove(tx, id);
            if (itemKey == null)
            {
                return;
            }
            switch (field)
            {
                case ActionKinds.Favorite:
                    Baselines.PutIfNotNewer(tx, _scope, itemKey, field, new FieldBaseline<bool>(mp == "1", expected == "1"), tick, target);
                    break;
                case ActionKinds.Rating:
                    Baselines.PutIfNotNewer(tx, _scope, itemKey, field, new FieldBaseline<double?>(D(mp), D(expected)), tick, target);
                    break;
                case "played":
                    Baselines.PutIfNotNewer(tx, _scope, itemKey, "watched", new FieldBaseline<bool>(mp == "1", expected == "1"), tick, target);
                    if (!p[0].IsNull(6))
                    {
                        Baselines.PutIfNotNewer(tx, _scope, itemKey, "watched_summary", new FieldBaseline<string>(p[0].Text(6)!, p[0].Text(7)!), tick, target);
                    }
                    break;
                case "position":
                    // The resume point we own on the item: the MP point's event time and the position we wrote.
                    Baselines.PutIfNotNewer(tx, _scope, itemKey, "resume",
                        new FieldBaseline<long>(long.Parse(mp!, CultureInfo.InvariantCulture), long.Parse(expected!, CultureInfo.InvariantCulture)), tick, target);
                    break;
            }
        }

        /// <summary>
        /// Pending applications older than <see cref="RecoverAfter"/> (a crash around a save): an acknowledged one is
        /// finalized (with its watched summary, never read back: a later shared-record change must not erase proof of a
        /// delivered summary, r75); an unacknowledged one is read back: the expected value (and summary) present and nothing
        /// observed since -> the observation (NonExportable) and finalized; else deleted. Either way its title is woken, so the field the
        /// application fenced is decided again (r49).
        /// </summary>
        public async Task RecoverAsync(GateHold hold, CancellationToken ct)
        {
            hold.Require(User);
            foreach (var p in In(tx => PendingApplications.Older(tx, _scope, _now() - RecoverAfter)))
            {
                if (p.Acknowledged)
                {
                    In(tx =>
                    {
                        Finalize(tx, p.Id);
                        Wake(tx, p.TargetKey);
                    });
                    continue;
                }
                var view = await _host.ItemAsync(User, p.ItemId, ct).ConfigureAwait(false);
                var current = view?.UserData == null ? null : Encode(view.UserData, p.Field);
                In(tx =>
                {
                    if (current != null && current == p.Expected && (p.Field == "position" || ObservedFields.TickOf(tx, User, p.ItemId, p.Field) <= p.CreatedTick)
                        && (p.SummaryExpected == null || SummaryShown(p.SummaryExpected, view!.UserData!)))
                    {
                        if (p.Field != "position")
                        {
                            ObservedFields.Put(tx, User, p.ItemId, p.Field, current, PlayedProvenance.NonExportable, _now());
                        }
                        Finalize(tx, p.Id);
                    }
                    else
                    {
                        PendingApplications.Remove(tx, p.Id);
                    }
                    Wake(tx, p.TargetKey);
                });
            }
        }

        private void Wake(ISqlTransaction tx, string? targetKey)
        {
            if (targetKey != null && OutboxRunner.TryParseKey(targetKey, out var title, out _))
            {
                ApplyDirty.Mark(tx, _scope, title, _now());
            }
        }

        private static string? Encode(ServerUserData d, string field) => field switch
        {
            ActionKinds.Favorite => Flag(d.IsFavorite),
            ActionKinds.Rating => R(d.Rating),
            "played" => Flag(d.Played),
            "position" => T(d.PlaybackPositionTicks),
            _ => null,
        };

        // ---- To Watch ------------------------------------------------------------------------------------------

        /// <summary>
        /// The plugin-owned playlist (C4b v7 section 7; Phase E design v11, E2 item 6), never found by name: its owner token is
        /// recorded first (reserved), the creation journaled as attempted right before the host creates it, an attempted one
        /// adopted by its token or else sent to review (never a second blind creation), and its contents (the mapped server items
        /// of the MP watchlist; the host expands series) set again when they change or the membership may have changed on the
        /// server (a staleness generation: a new episode, the daily sweep, a restart). P-6 is asked right before every write.
        /// </summary>
        private async Task ToWatchAsync(ApplySwitches switches, CancellationToken ct)
        {
            var items = In(tx =>
            {
                var list = new List<string>();
                foreach (var (media, type) in Replica.All(tx, _scope))
                {
                    if (ReplicaView.Of(Replica.Title(tx, _scope, media)).OnWatchlist && (type == "movie" || type == "show"))
                    {
                        list.AddRange(TargetIdentity.Mapped(tx, _scope, media, type == "movie" ? "movie" : "series").Select(i => i.ItemId));
                    }
                }
                return list.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
            });
            var contents = string.Join("\n", items);
            bool MayWrite() => TraktRules.SyncAllowed(_host.TraktState(User));
            var rec = In(tx => Playlists.Get(tx, User));
            if (rec?.State == Playlists.Review)
            {
                return;
            }
            if (rec == null)
            {
                In(tx => Playlists.Reserve(tx, User, "mp-towatch-" + Guid.NewGuid().ToString("N"), _now()));
                rec = In(tx => Playlists.Get(tx, User))!;
            }
            if (rec.State == Playlists.Reserved)
            {
                if (!MayWrite())
                {
                    return;
                }
                // Journaled BEFORE the call: from here a failure or a crash cannot tell "never created" from "created untagged".
                In(tx => Playlists.MarkAttempted(tx, User, _now()));
                string id;
                try
                {
                    id = await _host.CreatePlaylistAsync(User, switches.PlaylistName, rec.OwnerToken, items, MayWrite, ct).ConfigureAwait(false);
                }
                catch (SendWithheldException)
                {
                    In(tx => Playlists.Unattempt(tx, User, _now())); // refused before anything was created
                    return;
                }
                In(tx => Playlists.SetReady(tx, User, id, contents, rec.StaleGen, _now()));
                return;
            }
            if (rec.State == Playlists.Attempted)
            {
                string? found;
                try
                {
                    found = await _host.FindPlaylistByTokenAsync(User, rec.OwnerToken, ct).ConfigureAwait(false);
                }
                catch (NotSupportedException)
                {
                    found = null;
                }
                if (found == null)
                {
                    In(tx => Playlists.ToReview(tx, User, _now())); // never create a second one blind
                    return;
                }
                if (await SetPlaylistAsync(found, items, ct).ConfigureAwait(false))
                {
                    In(tx => Playlists.SetReady(tx, User, found, contents, rec.StaleGen, _now()));
                }
                return;
            }
            if (rec.Contents != contents || rec.Stale)
            {
                if (await SetPlaylistAsync(rec.PlaylistId!, items, ct).ConfigureAwait(false))
                {
                    // Only the generation read before the call is covered: a mark made meanwhile keeps it stale.
                    In(tx => Playlists.SetContents(tx, User, contents, rec.StaleGen, _now()));
                }
            }
        }

        /// <summary>Sets the playlist's contents; false when P-6 withheld the write (nothing was written).</summary>
        private async Task<bool> SetPlaylistAsync(string playlistId, IReadOnlyList<string> items, CancellationToken ct)
        {
            try
            {
                await _host.SetPlaylistItemsAsync(User, playlistId, items, () => TraktRules.SyncAllowed(_host.TraktState(User)), ct).ConfigureAwait(false);
                return true;
            }
            catch (SendWithheldException)
            {
                return false;
            }
        }

        // ---- helpers -------------------------------------------------------------------------------------------

        private static string Flag(bool v) => v ? "1" : "0";

        private static string? R(double? v) => v?.ToString("R", CultureInfo.InvariantCulture);

        private static double? D(string? v) => v == null ? (double?)null : double.Parse(v, CultureInfo.InvariantCulture);

        private static DateTimeOffset? Min(DateTimeOffset? a, DateTimeOffset? b) => a == null ? b : b == null ? a : (a < b ? a : b);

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
