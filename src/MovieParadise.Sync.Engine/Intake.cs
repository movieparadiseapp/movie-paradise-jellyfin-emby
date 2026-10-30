using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>The action kinds intake records (actions.kind).</summary>
    public static class ActionKinds
    {
        public const string Completion = "completion";
        public const string Played = "played";
        public const string Unplayed = "unplayed";
        public const string Favorite = "favorite";
        public const string Rating = "rating";
    }

    /// <summary>
    /// Journals what the server reports (C4 design v4, step 3), synchronously on the host's thread: no network, one
    /// transaction per event. Plays get their route at start (Scrobble only for a Premium user whose P-6 gate is clear,
    /// a single item and an exact target to confirm later; else History) under the link's current generation. A
    /// Scrobble-route play journals EVERY stop as its completion (Movie Paradise decides by its threshold); a
    /// History-route play journals one only when the host says PlayedToCompletion. User-data saves are compared FIELD BY
    /// FIELD with the last value observed: our own projection coming back (a pending application) is never an action,
    /// and a changed field becomes an action only when its save reason may export it (A-S6). While P-6 blocks the user
    /// nothing is journaled as exportable: the user's own Trakt path reports it.
    /// </summary>
    public sealed class Intake
    {
        private readonly ISqlDatabase _db;
        private readonly IMediaServerHost _host;
        private readonly Func<string, bool> _scrobbleAllowed;
        private readonly HostProfile _profile;

        /// <param name="scrobbleAllowed">Whether the server user's token may scrobble now (Premium; from the capabilities read).</param>
        /// <param name="profile">The host's scope, to read each user's settings through (J1a #1).</param>
        public Intake(ISqlDatabase db, IMediaServerHost host, Func<string, bool> scrobbleAllowed, HostProfile? profile = null)
        {
            _db = db;
            _host = host;
            _scrobbleAllowed = scrobbleAllowed;
            _profile = profile ?? new HostProfile();
        }

        /// <summary>
        /// The intake state table (J1a #2): the account whose work this user's events become, or null to observe only (no
        /// connection, Unlinked, or the user's server -> MP direction off). NeedsRelink and RefreshInFlight journal as linked:
        /// a token's death is not a disconnect.
        /// </summary>
        private (ConnectionRecord? Conn, bool Export) Standing(ISqlTransaction tx, string userId)
        {
            var conn = SqlConnectionStore.Load(tx, userId);
            if (conn == null || conn.State == ConnectionState.Unlinked)
            {
                return (null, false);
            }
            return (conn, UserSettings.Read(tx, userId, _profile).ServerToMp);
        }

        /// <summary>
        /// Journals a playback event; a user's events are handled one at a time (r84: Emby raises them on several threads, and a
        /// start's two transactions must never interleave with its stop). True when the event may also feed the live scrobbles:
        /// false for a play closed before its start was seen, or begun under another account.
        /// </summary>
        public bool OnPlayback(PlaybackEvent e)
        {
            lock (_playbackLocks.GetOrAdd(e.UserId, _ => new object()))
            {
                Journal(e);
                return Live(e);
            }
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> _playbackLocks =
            new System.Collections.Concurrent.ConcurrentDictionary<string, object>(StringComparer.Ordinal);

        /// <summary>Whether the session is this account's play (or has no row yet): never a closed or another account's one.</summary>
        private bool Live(PlaybackEvent e)
        {
            if (e.PlaySessionId.Length == 0)
            {
                return true;
            }
            using (var tx = _db.Begin())
            {
                var owner = PlayEvidence.OwnerOf(tx, e.UserId, e.PlaySessionId);
                var conn = SqlConnectionStore.Load(tx, e.UserId);
                return owner == null || (conn != null && conn.State != ConnectionState.Unlinked && owner == conn.Account);
            }
        }

        private void Journal(PlaybackEvent e)
        {
            using (var tx = _db.Begin())
            {
                // Local playback position with its time (C4b v7, resume): an MP point is applied only when newer than this.
                ObservedFields.Put(tx, e.UserId, e.ItemId, "position", e.PositionMs.ToString(CultureInfo.InvariantCulture), PlayedProvenance.Observed, e.At);
                tx.Commit();
            }
            if (e.Kind != PlaybackEventKind.Started && e.Kind != PlaybackEventKind.Stopped)
            {
                return; // progress, pause and resume are live scrobbles only (step 7), never journaled
            }
            RecordEvidence(e);
            var gate = _host.TraktState(e.UserId);
            using (var tx = _db.Begin())
            {
                var (conn, export) = Standing(tx, e.UserId);
                if (conn != null && e.Kind == PlaybackEventKind.Started && e.PlaySessionId.Length > 0)
                {
                    // The play's owner, in every linked state (reporting off and P-6 included), under the SAME connection snapshot
                    // as the play's creation below (r79): a repeated start after a relink never makes it another account's.
                    PlayEvidence.Begin(tx, e.UserId, e.PlaySessionId, conn.Account, e.ItemId, e.At);
                }
                if (conn == null || !export || !TraktRules.SyncAllowed(gate))
                {
                    tx.Commit(); // observe only: a play is never journaled while unlinked or reporting is off (its owner is kept)
                    return;
                }
                var owner = PlayEvidence.OwnerOf(tx, e.UserId, e.PlaySessionId) ?? Plays.OwnerOf(tx, e.UserId, e.PlaySessionId);
                // A session its own stop closed before any start (r84) still has that stop reported below; a late start is not.
                var closedStop = owner == PlayEvidence.NoAccount && e.Kind == PlaybackEventKind.Stopped;
                if (owner != null && owner != conn.Account && !closedStop)
                {
                    tx.Commit();
                    return; // r38: the session began under another account's link; that account's work was fenced
                }
                var scope = new Scope(e.UserId, conn.Account);
                Discovered(tx, scope, e.Item, e.At);
                var play = Plays.Get(tx, scope, e.PlaySessionId);
                if (play == null && e.Kind == PlaybackEventKind.Stopped)
                {
                    // A play is made only at a start observed under the current link (r65): a stop this journal never saw start
                    // (begun before the link, while unlinked, or a late repeat) is reported for review, never a watch.
                    if (IsWatch(e))
                    {
                        Conflicts.Add(tx, scope, e.ItemId, "unidentified_play", Json(new Dictionary<string, object?> { ["v"] = 1, ["session"] = e.PlaySessionId }), e.At);
                        tx.Commit();
                    }
                    return;
                }
                play = play ?? Plays.Start(tx, scope, e.ItemId, e.PlaySessionId, RouteAtStart(e.UserId, e.Item), conn.Generation, IsMulti(e.Item), e.At);
                if (e.Kind == PlaybackEventKind.Stopped && !RecordStop(tx, scope, play, e))
                {
                    return; // nothing to journal for this stop (or a repeated stop): roll back
                }
                tx.Commit();
            }
        }

        /// <summary>A watch by the API's own rule: completed, or stopped at 90% or more.</summary>
        private static bool IsWatch(PlaybackEvent e) => e.PlayedToCompletion || (e.DurationMs > 0 && e.PositionMs * 10 >= e.DurationMs * 9);

        /// <summary>
        /// A stop's evidence (Phase E design v11, E-a), in its own transaction before every early exit, so a later rollback of the
        /// stop's journaling never undoes it (r78). A stop of a session no start was seen for closes it for good, owner none (r84:
        /// a late start then makes no play, and no repeat of the stop is ever evidence); the first watch stop of a known play
        /// consumes its row whatever the link state, and only while linked to its owner is it watch evidence, which makes a
        /// waiting unwatch obsolete. Evidence is not an export: the play itself is journaled below, exactly as before.
        /// </summary>
        private void RecordEvidence(PlaybackEvent e)
        {
            if (e.Kind != PlaybackEventKind.Stopped || e.PlaySessionId.Length == 0)
            {
                return;
            }
            using (var tx = _db.Begin())
            {
                if (!PlayEvidence.Close(tx, e.UserId, e.PlaySessionId, e.ItemId, e.At) && IsWatch(e))
                {
                    var conn = SqlConnectionStore.Load(tx, e.UserId);
                    var linked = conn == null || conn.State == ConnectionState.Unlinked ? (long?)null : conn.Account;
                    if (PlayEvidence.Consume(tx, e.UserId, e.PlaySessionId, linked) == StopEvidence.Evidence)
                    {
                        Actions.Supersede(tx, new Scope(e.UserId, linked!.Value), ActionKinds.Unplayed, e.ItemId, e.At);
                    }
                }
                tx.Commit();
            }
        }

        private CompletionRoute RouteAtStart(string userId, ServerItemView item)
        {
            if (IsMulti(item) || !_scrobbleAllowed(userId))
            {
                return CompletionRoute.History;
            }
            // A target a scrobble can carry: the title by any id (it is sent as its catalog mp: id once confirmed) and,
            // for an episode, an exact episode id. Confirmation (step 4) may still switch it to History before any attempt.
            var exact = item.Kind == ServerItemKind.Movie
                ? !item.Ids.IsEmpty
                : (item.Ids.Tvdb != null || item.Ids.Tmdb != null) && !item.SeriesIds.IsEmpty;
            return exact ? CompletionRoute.Scrobble : CompletionRoute.History;
        }

        /// <summary>Records the stop's completion action(s); false when there is nothing to record.</summary>
        private static bool RecordStop(ISqlTransaction tx, Scope scope, PlayRecord play, PlaybackEvent e)
        {
            if (play.Route == CompletionRoute.History && !e.PlayedToCompletion)
            {
                return false; // an incomplete stop is not a watch on the History route (A-S5)
            }
            var payloads = new List<string>();
            if (play.Multi)
            {
                var covered = e.CoveredEpisodes;
                var expected = e.Item.NumberEnd!.Value - e.Item.Number!.Value + 1;
                if (covered == null || covered.Count != expected || covered.Any(c => c == null || (c.Tvdb == null && c.Tmdb == null)))
                {
                    // A covered episode without its own exact id: the whole file is reported, nothing is sent.
                    Conflicts.Add(tx, scope, e.ItemId, "unsupported_multi_episode", Json(new Dictionary<string, object?>
                    {
                        ["v"] = 1, ["session"] = e.PlaySessionId, ["covered"] = covered?.Count ?? 0, ["expected"] = expected,
                    }), e.At);
                    return true;
                }
                for (var i = 0; i < covered!.Count; i++)
                {
                    payloads.Add(CompletionPayload(e, covered[i]!, i));
                }
            }
            else
            {
                payloads.Add(CompletionPayload(e, e.Item.Ids, null));
            }
            // A watch by the API's own rule (completed, or stopped at 90% or more); a scrobble stop short of it is no watch.
            var watch = IsWatch(e);
            string? first = null;
            foreach (var p in payloads)
            {
                var id = Actions.Record(tx, scope, ActionKinds.Completion, e.ItemId, e.At, p, PlayedProvenance.Observed, e.At, play.Id, watch);
                first = first ?? id;
            }
            if (watch)
            {
                // A watch after an unwatch: the waiting unwatch is obsolete (r38); an incomplete stop leaves it (r39).
                Actions.Supersede(tx, scope, ActionKinds.Unplayed, e.ItemId, e.At);
            }
            return Plays.SetCompletion(tx, scope, play.Id, first!, e.At);
        }

        private static string CompletionPayload(PlaybackEvent e, ProviderIds ids, int? coveredIndex) => Json(new Dictionary<string, object?>
        {
            ["v"] = 1,
            ["session"] = e.PlaySessionId,
            ["type"] = e.Item.Kind == ServerItemKind.Movie ? "movie" : "episode",
            ["ids"] = IdsOf(ids),
            ["series"] = e.Item.Kind == ServerItemKind.Movie ? null : IdsOf(e.Item.SeriesIds),
            ["covered_index"] = coveredIndex,
            ["position_ms"] = e.PositionMs,
            ["duration_ms"] = e.DurationMs,
            ["completed"] = e.PlayedToCompletion,
            ["at"] = e.At.ToString("o", CultureInfo.InvariantCulture),
        });

        public void OnUserData(UserDataSaved e)
        {
            var gate = _host.TraktState(e.UserId);
            using (var tx = _db.Begin())
            {
                var (conn, export) = Standing(tx, e.UserId);
                var scope = conn == null ? null : (Scope?)new Scope(e.UserId, conn.Account);
                if (scope != null)
                {
                    Discovered(tx, scope.Value, e.Item, e.At);
                }
                else
                {
                    ServerItems.Put(tx, Record(e.Item), e.At);
                }
                // Observe only while reporting is off (J1a #1): changes are recorded as changes, never as work.
                var blocked = !TraktRules.SyncAllowed(gate) || !export;
                var d = e.Data;
                Field(tx, scope, e, "played", Flag(d.Played), blocked, (prev, now) =>
                {
                    if (e.Reason != SaveReason.TogglePlayed && e.Reason != SaveReason.UpdateUserData)
                    {
                        return null; // playback saves are evidence only; Import and unknown reasons never export
                    }
                    if (IsMulti(e.Item) || e.VersionsDisagree)
                    {
                        // E-c: a multi-episode file never sends anything; E-e: versions naming different titles cannot say which
                        // one was marked. Observed, reported once, never exported.
                        Conflicts.AddOnce(tx, scope!.Value, e.ItemId, IsMulti(e.Item) ? "unsupported_multi_episode" : "versions_disagree",
                            Json(new Dictionary<string, object?> { ["v"] = 1, ["reason"] = e.Reason.ToString() }), e.At);
                        return null;
                    }
                    var at = d.Played ? (d.LastPlayedDate ?? e.At) : e.At;
                    return (d.Played ? ActionKinds.Played : ActionKinds.Unplayed, new Dictionary<string, object?> { ["at"] = at.ToString("o", CultureInfo.InvariantCulture) });
                });
                Field(tx, scope, e, "favorite", Flag(d.IsFavorite), blocked, (prev, now) =>
                    e.Reason == SaveReason.UpdateUserRating || e.Reason == SaveReason.UpdateUserData
                        ? (ActionKinds.Favorite, new Dictionary<string, object?> { ["value"] = d.IsFavorite })
                        : ((string, Dictionary<string, object?>)?)null);
                // A thumbs operation (Jellyfin: UpdateUserRating changing the likes) stores a rating even when it equals the old
                // one: it is a NEW observation of the rating (r46), unlike a favorite toggle carrying an unchanged rating.
                var likes = d.Likes == null ? null : Flag(d.Likes.Value);
                var thumbs = e.Reason == SaveReason.UpdateUserRating
                    && !string.Equals(ObservedFields.Get(tx, e.UserId, e.ItemId, "likes").Value, likes, StringComparison.Ordinal);
                Field(tx, scope, e, "rating", d.Rating?.ToString("R", CultureInfo.InvariantCulture), blocked, reobserve: thumbs, eligible: (prev, now) =>
                    // Jellyfin: a numeric rating only from UpdateUserData (thumbs store 10/1 through UpdateUserRating);
                    // a removal is never exported; Emby client edits arrive as Import.
                    e.Reason == SaveReason.UpdateUserData && d.Rating != null
                        ? (ActionKinds.Rating, new Dictionary<string, object?> { ["value"] = d.Rating })
                        : ((string, Dictionary<string, object?>)?)null);
                Field(tx, scope, e, "likes", likes, blocked, (prev, now) => null);
                tx.Commit();
            }
        }

        /// <summary>
        /// One field of a save: compared with its last observed value, consumed by our own pending application, else
        /// turned into an action when <paramref name="eligible"/> says its reason may export it. A field never observed is
        /// initialized as it is, never inferred to have changed (J1a #4), except the played field of a TogglePlayed save.
        /// </summary>
        private static void Field(ISqlTransaction tx, Scope? scope, UserDataSaved e, string field, string? value, bool blocked,
            Func<string?, string?, (string Kind, Dictionary<string, object?> Extra)?> eligible, bool reobserve = false)
        {
            var (seen, previous, _) = ObservedFields.Get(tx, e.UserId, e.ItemId, field);
            // Our own save, by operation (the host flags events raised by its ApplyUserDataAsync), never by value: the pending
            // applications THAT save carried are acknowledged (finalized by the applier), even when the value did not change;
            // another field's outstanding application is not (r49).
            var own = e.OwnSave;
            if (own && scope != null)
            {
                PendingApplications.AcknowledgeIds(tx, scope.Value, e.Applications, e.ItemId, field, e.At);
            }
            // Watch evidence comes only from an explicit played operation (Phase E design v11, E-a): any other save carrying
            // played=1 (a favorite toggle, an import, a playback save keeping the bit on an incomplete stop) may only show a
            // record another item changed. A completed playback is evidence through RecordEvidence.
            var evidence = !own && field == "played" && PlayedOperation(e);
            // Only a toggle is the person's played intent whatever the stored bit (r80): a generic UpdateUserData save (Jellyfin's
            // numeric rating edit included) is evidence only when it actually changes the played value.
            var toggle = evidence && e.Reason == SaveReason.TogglePlayed;
            if (!seen)
            {
                if (toggle)
                {
                    // An explicit toggle is the person's action now: a toggle always flips (J1a #4).
                    previous = value == "1" ? "0" : "1";
                    seen = true;
                }
                else
                {
                    // A field the engine never observed (the baseline missed the item, or a new field): recorded as it is, no
                    // change inferred from a default (J1a #4, r53 #3); a played item first seen this way is Baseline (P-3).
                    ObservedFields.Put(tx, e.UserId, e.ItemId, field, value, own ? PlayedProvenance.NonExportable : PlayedProvenance.Baseline, e.At);
                    if (!own && field == "played" && value == "1")
                    {
                        ItemClassification.RecordIfAbsent(tx, e.UserId, e.ItemId, PlayedProvenance.Baseline, e.At);
                    }
                    return;
                }
            }
            else if (string.Equals(previous, value, StringComparison.Ordinal))
            {
                if (toggle && value == "1")
                {
                    // A "mark played" on an item that already looked played (Emby saves it whatever the stored bit, and a shared
                    // record may have drifted it): still the person's watch, as evidence (r79), and a waiting unwatch is obsolete.
                    ObservedFields.Put(tx, e.UserId, e.ItemId, field, value, PlayedProvenance.NonExportable, e.At, change: true);
                    if (scope != null)
                    {
                        Actions.Supersede(tx, scope.Value, ActionKinds.Unplayed, e.ItemId, e.At);
                    }
                    return;
                }
                if (reobserve)
                {
                    // The same value, but another operation stored it: a new observation identity, never exported.
                    ObservedFields.Put(tx, e.UserId, e.ItemId, field, value, PlayedProvenance.NonExportable, e.At);
                }
                return;
            }
            if (scope != null && evidence && value == "1")
            {
                // Played again by the person (a real change): a waiting unwatch is obsolete (r38).
                Actions.Supersede(tx, scope.Value, ActionKinds.Unplayed, e.ItemId, e.At);
            }
            var provenance = ProvenanceRules.Classify(atLink: false, e.Reason, own, blocked);
            var action = own || scope == null || !ProvenanceRules.Exportable(provenance) ? null : eligible(previous, value);
            // A save that was not ours replaced a different value: a CHANGE, exportable or not (J1a #3 weighs it).
            // Played is a change (weighed by the unwatch classifier) only from a played operation; other saves refresh the value.
            var obsTick = ObservedFields.Put(tx, e.UserId, e.ItemId, field, value, action == null ? PlayedProvenance.NonExportable : provenance, e.At,
                change: !own && (field != "played" || evidence));
            if (action == null)
            {
                return; // a first sighting is not a change; ours, ineligible and non-exportable changes are only observed
            }
            var s = scope!.Value;
            var (kind, extra) = action.Value;
            // Coalesced per field: a newer change replaces the older one still waiting (played and unplayed are one field).
            foreach (var k in kind == ActionKinds.Played || kind == ActionKinds.Unplayed ? new[] { ActionKinds.Played, ActionKinds.Unplayed } : new[] { kind })
            {
                Actions.Supersede(tx, s, k, e.ItemId, e.At);
            }
            var payload = new Dictionary<string, object?>
            {
                ["v"] = 1,
                ["type"] = e.Item.Kind == ServerItemKind.Movie ? "movie" : e.Item.Kind == ServerItemKind.Series ? "show" : "episode",
                ["ids"] = IdsOf(e.Item.Ids),
                ["series"] = e.Item.Kind == ServerItemKind.Episode ? IdsOf(e.Item.SeriesIds) : null,
                ["reason"] = e.Reason.ToString(),
                // The server value observed before this change: with Movie Paradise's value at planning time, the
                // baseline of a field's first reconciliation after the link.
                ["previous"] = previous,
            };
            foreach (var kv in extra)
            {
                payload[kv.Key] = kv.Value;
            }
            Actions.Record(tx, s, kind, e.ItemId, e.At, Json(payload), provenance, e.At, watch: kind == ActionKinds.Played, obsTick: obsTick);
        }

        /// <summary>
        /// A new item on the server (J2: the host's ItemAdded, per linked user, with that user's data): recorded, its fields
        /// observed as they are (J1a #4: a later first edit then has a real previous value; a played one is Baseline), and the
        /// titles it names woken for the server application.
        /// </summary>
        public void OnItemAdded(string userId, ServerItemView item, DateTimeOffset at)
        {
            using (var tx = _db.Begin())
            {
                var (conn, _) = Standing(tx, userId);
                if (conn != null)
                {
                    Discovered(tx, new Scope(userId, conn.Account), item, at);
                }
                else
                {
                    ServerItems.Put(tx, Record(item), at);
                }
                BaselinePass.Observe(tx, userId, item, at);
                tx.Commit();
            }
        }

        /// <summary>
        /// Records the item; one the engine never saw (a copy added to the server) wakes the titles its ids name, so the
        /// server application reaches it without waiting for an MP change (r48). True when the item was new.
        /// </summary>
        internal static bool Discovered(ISqlTransaction tx, Scope scope, ServerItemView item, DateTimeOffset at)
        {
            if (!ServerItems.PutIsNew(tx, Record(item), at))
            {
                return false;
            }
            if (item.Kind == ServerItemKind.Episode)
            {
                Playlists.MarkStale(tx, scope.ServerUser); // a series on the To Watch playlist may have a new episode to carry
            }
            var type = item.Kind == ServerItemKind.Movie ? "movie" : "show";
            var ids = item.Kind == ServerItemKind.Episode ? item.SeriesIds : item.Ids;
            foreach (var (provider, value) in new[] { ("tmdb", ids.Tmdb?.ToString(CultureInfo.InvariantCulture)), ("imdb", ids.Imdb), ("tvdb", ids.Tvdb?.ToString(CultureInfo.InvariantCulture)) })
            {
                if (value == null)
                {
                    continue;
                }
                foreach (var media in Replica.TitlesBy(tx, scope, provider, value, type))
                {
                    ApplyDirty.Mark(tx, scope, media, at);
                }
            }
            return true;
        }

        /// <summary>An explicit played operation of the person, unless its versions disagree (E-a, E-e).</summary>
        private static bool PlayedOperation(UserDataSaved e) =>
            (e.Reason == SaveReason.TogglePlayed || e.Reason == SaveReason.UpdateUserData) && !e.VersionsDisagree;

        public static bool IsMulti(ServerItemView item) =>
            item.Kind == ServerItemKind.Episode && item.Number != null && item.NumberEnd != null && item.NumberEnd > item.Number;

        internal static ServerItemRecord Record(ServerItemView v) => new ServerItemRecord
        {
            ItemId = v.ItemId,
            Kind = v.Kind == ServerItemKind.Movie ? "movie" : v.Kind == ServerItemKind.Series ? "series" : "episode",
            Ids = v.Ids, SeriesItemId = v.SeriesItemId, SeriesIds = v.SeriesIds, Season = v.Season, Number = v.Number, NumberEnd = v.NumberEnd,
        };

        private static string Flag(bool v) => v ? "1" : "0";

        internal static Dictionary<string, object?> IdsOf(ProviderIds ids) => new Dictionary<string, object?>
        {
            ["tvdb"] = ids.Tvdb, ["tmdb"] = ids.Tmdb, ["imdb"] = ids.Imdb,
        };

        private static string Json(Dictionary<string, object?> v) => JsonSerializer.Serialize(v);
    }
}
