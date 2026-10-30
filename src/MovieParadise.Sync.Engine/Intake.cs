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

        /// <param name="scrobbleAllowed">Whether the server user's token may scrobble now (Premium; from the capabilities read).</param>
        public Intake(ISqlDatabase db, IMediaServerHost host, Func<string, bool> scrobbleAllowed)
        {
            _db = db;
            _host = host;
            _scrobbleAllowed = scrobbleAllowed;
        }

        public void OnPlayback(PlaybackEvent e)
        {
            if (e.Kind != PlaybackEventKind.Started && e.Kind != PlaybackEventKind.Stopped)
            {
                return; // progress, pause and resume are live scrobbles only (step 7), never journaled
            }
            var gate = _host.TraktState(e.UserId);
            using (var tx = _db.Begin())
            {
                var conn = SqlConnectionStore.Load(tx, e.UserId);
                if (conn == null || !TraktRules.SyncAllowed(gate))
                {
                    return;
                }
                var owner = Plays.OwnerOf(tx, e.UserId, e.PlaySessionId);
                if (owner != null && owner != conn.Account)
                {
                    return; // r38: the session began under another account's link; that account's work was fenced
                }
                var scope = new Scope(e.UserId, conn.Account);
                ServerItems.Put(tx, Record(e.Item), e.At);
                var play = Plays.Get(tx, scope, e.PlaySessionId) ?? Plays.Start(tx, scope, e.ItemId, e.PlaySessionId,
                    RouteAtStart(e.UserId, e.Item), conn.Generation, IsMulti(e.Item), e.At);
                if (e.Kind == PlaybackEventKind.Stopped && !RecordStop(tx, scope, play, e))
                {
                    return; // nothing to journal for this stop (or a repeated stop): roll back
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
            var watch = e.PlayedToCompletion || (e.DurationMs > 0 && e.PositionMs * 10 >= e.DurationMs * 9);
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
                var conn = SqlConnectionStore.Load(tx, e.UserId);
                ServerItems.Put(tx, Record(e.Item), e.At);
                var scope = conn == null ? null : (Scope?)new Scope(e.UserId, conn.Account);
                var blocked = !TraktRules.SyncAllowed(gate);
                var d = e.Data;
                Field(tx, scope, e, "played", Flag(d.Played), blocked, (prev, now) =>
                {
                    if (e.Reason != SaveReason.TogglePlayed && e.Reason != SaveReason.UpdateUserData)
                    {
                        return null; // playback saves are evidence only; Import and unknown reasons never export
                    }
                    var at = d.Played ? (d.LastPlayedDate ?? e.At) : e.At;
                    return (d.Played ? ActionKinds.Played : ActionKinds.Unplayed, new Dictionary<string, object?> { ["at"] = at.ToString("o", CultureInfo.InvariantCulture) });
                });
                Field(tx, scope, e, "favorite", Flag(d.IsFavorite), blocked, (prev, now) =>
                    e.Reason == SaveReason.UpdateUserRating || e.Reason == SaveReason.UpdateUserData
                        ? (ActionKinds.Favorite, new Dictionary<string, object?> { ["value"] = d.IsFavorite })
                        : ((string, Dictionary<string, object?>)?)null);
                Field(tx, scope, e, "rating", d.Rating?.ToString("R", CultureInfo.InvariantCulture), blocked, (prev, now) =>
                    // Jellyfin: a numeric rating only from UpdateUserData (thumbs store 10/1 through UpdateUserRating);
                    // a removal is never exported; Emby client edits arrive as Import.
                    e.Reason == SaveReason.UpdateUserData && d.Rating != null
                        ? (ActionKinds.Rating, new Dictionary<string, object?> { ["value"] = d.Rating })
                        : ((string, Dictionary<string, object?>)?)null);
                Field(tx, scope, e, "likes", d.Likes == null ? null : Flag(d.Likes.Value), blocked, (prev, now) => null);
                tx.Commit();
            }
        }

        /// <summary>
        /// One field of a save: compared with its last observed value, consumed by our own pending application, else
        /// turned into an action when <paramref name="eligible"/> says its reason may export it.
        /// </summary>
        private static void Field(ISqlTransaction tx, Scope? scope, UserDataSaved e, string field, string? value, bool blocked,
            Func<string?, string?, (string Kind, Dictionary<string, object?> Extra)?> eligible)
        {
            var (seen, previous, _) = ObservedFields.Get(tx, e.UserId, e.ItemId, field);
            if (!seen && BaselineState.Done(tx, e.UserId))
            {
                // An item the link-time pass did not see (added to the server since): its fields started at the defaults.
                seen = true;
                previous = field == "played" || field == "favorite" ? "0" : null;
            }
            if (seen && string.Equals(previous, value, StringComparison.Ordinal))
            {
                return;
            }
            if (scope != null && field == "played" && value == "1")
            {
                // Played again, by any path (a playback save included): a waiting unwatch is obsolete (r38).
                Actions.Supersede(tx, scope.Value, ActionKinds.Unplayed, e.ItemId, e.At);
            }
            var own = scope != null && PendingApplications.ConsumeMatch(tx, scope.Value, e.ItemId, field, value);
            var provenance = ProvenanceRules.Classify(atLink: false, e.Reason, own, blocked);
            var action = !seen || own || scope == null || !ProvenanceRules.Exportable(provenance) ? null : eligible(previous, value);
            ObservedFields.Put(tx, e.UserId, e.ItemId, field, value, action == null ? PlayedProvenance.NonExportable : provenance, e.At);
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
            Actions.Record(tx, s, kind, e.ItemId, e.At, Json(payload), provenance, e.At, watch: kind == ActionKinds.Played);
        }

        internal static bool IsMulti(ServerItemView item) =>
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
