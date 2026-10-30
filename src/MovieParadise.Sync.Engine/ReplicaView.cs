using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>One play of a target as the feed shows it: what watched/remove's expectation lists.</summary>
    public sealed class ReplicaPlay
    {
        public ReplicaPlay(string id, string kind, DateTimeOffset? watchedAt, string? watchedAtRaw)
        {
            Id = id;
            Kind = kind;
            WatchedAt = watchedAt;
            WatchedAtRaw = watchedAtRaw;
        }

        public string Id { get; }
        public string Kind { get; }
        public DateTimeOffset? WatchedAt { get; }

        /// <summary>The instant exactly as the feed wrote it (its full precision), for expectations the API compares exactly.</summary>
        public string? WatchedAtRaw { get; }
    }

    /// <summary>
    /// Reads a title's state in the replica (the feed's complete state of the title; api-v1.md "GET /v1/sync/changes"):
    /// the library row's favorite and rating, episode ratings, and a target's plays and claimed coverage. A title that
    /// is not in the replica has no library row, no rating, no plays.
    /// </summary>
    public sealed class ReplicaView
    {
        private readonly JsonElement _state;

        private ReplicaView(JsonElement state)
        {
            _state = state;
        }

        /// <summary>A view over a title state as a feed change carries it.</summary>
        public static ReplicaView Parse(JsonElement state) => new ReplicaView(state.Clone());

        public static ReplicaView Of(ReplicaTitle? title) =>
            new ReplicaView(title == null ? default : JsonDocument.Parse(title.State).RootElement.Clone());

        private JsonElement? Library =>
            _state.ValueKind == JsonValueKind.Object && _state.TryGetProperty("library", out var l) && l.ValueKind == JsonValueKind.Object ? l : (JsonElement?)null;

        /// <summary>Tracked: favorites and ratings apply only to a title in the library.</summary>
        public bool InLibrary => Library != null;

        public bool Favorite => Library is JsonElement l && l.TryGetProperty("favorite", out var f) && f.ValueKind == JsonValueKind.True;

        public double? Rating => Library is JsonElement l && l.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetDouble() : (double?)null;

        /// <summary>An episode's rating, the episode named by its catalog id.</summary>
        public double? EpisodeRating(long episodeMpId)
        {
            foreach (var e in Array("episode_ratings"))
            {
                if (EpisodeMp(e) == episodeMpId && e.TryGetProperty("rating", out var r) && r.ValueKind == JsonValueKind.Number)
                {
                    return r.GetDouble();
                }
            }
            return null;
        }

        /// <summary>The target's plays (a movie's, or one episode's by its catalog id), in the feed's order.</summary>
        public IReadOnlyList<ReplicaPlay> Plays(long? episodeMpId)
        {
            var list = new List<ReplicaPlay>();
            foreach (var p in Array("history"))
            {
                if (episodeMpId != null && EpisodeMp(p) != episodeMpId)
                {
                    continue;
                }
                var id = p.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString()! : "";
                var kind = p.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString()! : "";
                var raw = p.TryGetProperty("watched_at", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
                list.Add(new ReplicaPlay(id, kind, raw == null ? (DateTimeOffset?)null : DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind), raw));
            }
            return list;
        }

        /// <summary>A movie's watched summary: watched (the feed's movie `watched` is non-null), its plays and latest date.</summary>
        public (bool Watched, int Plays, DateTimeOffset? Last) MovieWatched()
        {
            if (_state.ValueKind != JsonValueKind.Object || !_state.TryGetProperty("watched", out var w) || w.ValueKind != JsonValueKind.Object)
            {
                return (false, 0, null);
            }
            var plays = w.TryGetProperty("plays", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
            DateTimeOffset? last = w.TryGetProperty("last_watched_at", out var l) && l.ValueKind == JsonValueKind.String ? l.GetDateTimeOffset() : (DateTimeOffset?)null;
            return (true, plays, last);
        }

        /// <summary>An episode's watched summary by its catalog id: present in watched.seasons[].episodes[] (claimed included).</summary>
        public (bool Watched, int Plays, bool Claimed, DateTimeOffset? Last) EpisodeWatched(long episodeMpId)
        {
            if (_state.ValueKind == JsonValueKind.Object && _state.TryGetProperty("watched", out var w) && w.ValueKind == JsonValueKind.Object
                && w.TryGetProperty("seasons", out var seasons) && seasons.ValueKind == JsonValueKind.Array)
            {
                foreach (var season in seasons.EnumerateArray())
                {
                    if (!season.TryGetProperty("episodes", out var eps) || eps.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }
                    foreach (var e in eps.EnumerateArray())
                    {
                        if (e.TryGetProperty("ids", out var ids) && ids.TryGetProperty("mp", out var mp) && mp.ValueKind == JsonValueKind.Number && mp.GetInt64() == episodeMpId)
                        {
                            var plays = e.TryGetProperty("plays", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0;
                            var claimed = e.TryGetProperty("claimed", out var c) && c.ValueKind == JsonValueKind.True;
                            DateTimeOffset? last = e.TryGetProperty("last_watched_at", out var l) && l.ValueKind == JsonValueKind.String ? l.GetDateTimeOffset() : (DateTimeOffset?)null;
                            return (true, plays, claimed, last);
                        }
                    }
                }
            }
            return (false, 0, false, null);
        }

        /// <summary>The title's playback point for the movie (null episode) or an episode: its position and event time.</summary>
        public (long PositionMs, DateTimeOffset EventAt)? Point(long? episodeMpId)
        {
            foreach (var p in Array("playback"))
            {
                if (episodeMpId == null ? p.TryGetProperty("type", out var t) && t.GetString() == "movie" : EpisodeMp(p) == episodeMpId)
                {
                    if (p.TryGetProperty("position_ms", out var pos) && pos.ValueKind == JsonValueKind.Number
                        && p.TryGetProperty("event_at", out var at) && at.ValueKind == JsonValueKind.String)
                    {
                        return (pos.GetInt64(), at.GetDateTimeOffset());
                    }
                }
            }
            return null;
        }

        /// <summary>On the MP watchlist.</summary>
        public bool OnWatchlist => _state.ValueKind == JsonValueKind.Object && _state.TryGetProperty("on_watchlist", out var w) && w.ValueKind == JsonValueKind.True;

        /// <summary>An episode watched by marking the whole show (watched without plays), as watched/shows reports it.</summary>
        public bool Claimed(long episodeMpId)
        {
            if (_state.ValueKind != JsonValueKind.Object || !_state.TryGetProperty("watched", out var w) || w.ValueKind != JsonValueKind.Object
                || !w.TryGetProperty("seasons", out var seasons) || seasons.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            foreach (var season in seasons.EnumerateArray())
            {
                if (!season.TryGetProperty("episodes", out var eps) || eps.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                foreach (var e in eps.EnumerateArray())
                {
                    if (e.TryGetProperty("ids", out var ids) && ids.TryGetProperty("mp", out var mp) && mp.ValueKind == JsonValueKind.Number && mp.GetInt64() == episodeMpId)
                    {
                        return e.TryGetProperty("claimed", out var c) && c.ValueKind == JsonValueKind.True;
                    }
                }
            }
            return false;
        }

        private IEnumerable<JsonElement> Array(string name)
        {
            if (_state.ValueKind == JsonValueKind.Object && _state.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in a.EnumerateArray())
                {
                    yield return e;
                }
            }
        }

        private static long? EpisodeMp(JsonElement item) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty("episode", out var ep) && ep.ValueKind == JsonValueKind.Object
                && ep.TryGetProperty("ids", out var ids) && ids.ValueKind == JsonValueKind.Object && ids.TryGetProperty("mp", out var mp)
                && mp.ValueKind == JsonValueKind.Number
                ? mp.GetInt64() : (long?)null;
    }
}
