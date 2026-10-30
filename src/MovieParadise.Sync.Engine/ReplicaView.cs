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
