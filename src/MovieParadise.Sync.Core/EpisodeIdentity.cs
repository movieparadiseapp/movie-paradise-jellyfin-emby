using System.Collections.Generic;
using System.Linq;

namespace MovieParadise.Sync.Core
{
    /// <summary>The exact provider ids an item carries (a server's ProviderIds, or Movie Paradise's ids).</summary>
    public sealed class ProviderIds
    {
        public ProviderIds(long? tvdb = null, long? tmdb = null, string? imdb = null)
        {
            Tvdb = tvdb > 0 ? tvdb : null;
            Tmdb = tmdb > 0 ? tmdb : null;
            Imdb = string.IsNullOrWhiteSpace(imdb) ? null : imdb!.Trim();
        }

        public long? Tvdb { get; }
        public long? Tmdb { get; }
        public string? Imdb { get; }

        public bool IsEmpty => Tvdb == null && Tmdb == null && Imdb == null;
    }

    /// <summary>One episode as the media server has it. Numbers are informational only: matching never uses them.</summary>
    public sealed class ServerEpisode
    {
        public ServerEpisode(string itemId, ProviderIds ids, int? season, int? number, int? numberEnd = null)
        {
            ItemId = itemId;
            Ids = ids;
            Season = season;
            Number = number;
            NumberEnd = numberEnd;
        }

        public string ItemId { get; }
        public ProviderIds Ids { get; }
        public int? Season { get; }
        public int? Number { get; }

        /// <summary>The last episode a multi-episode file covers (Jellyfin's IndexNumberEnd), null for one episode.</summary>
        public int? NumberEnd { get; }

        public bool IsMultiEpisode => Number != null && NumberEnd != null && NumberEnd > Number;
    }

    /// <summary>One episode as Movie Paradise lists it (GET /v1/titles/{ref}/episodes: season, number, ids).</summary>
    public sealed class MpEpisode
    {
        public MpEpisode(int season, int number, ProviderIds ids, long mpId = 0)
        {
            Season = season;
            Number = number;
            Ids = ids;
            MpId = mpId;
        }

        public int Season { get; }
        public int Number { get; }
        public ProviderIds Ids { get; }

        /// <summary>Movie Paradise's own episode id (ids.mp), 0 when unknown.</summary>
        public long MpId { get; }
    }

    public enum EpisodeMatchKind
    {
        /// <summary>Exactly one Movie Paradise episode carries the server episode's exact id(s).</summary>
        Matched,
        /// <summary>No exact id on the server episode, or no Movie Paradise episode carries one: unresolved, never guessed.</summary>
        Unresolved,
        /// <summary>The ids point at more than one Movie Paradise episode: nothing is sent for it.</summary>
        Ambiguous,
    }

    public sealed class EpisodeMatch
    {
        private EpisodeMatch(EpisodeMatchKind kind, MpEpisode? episode, string? episodeRef)
        {
            Kind = kind;
            Episode = episode;
            EpisodeRef = episodeRef;
        }

        public EpisodeMatchKind Kind { get; }
        public MpEpisode? Episode { get; }

        /// <summary>
        /// The exact id to send (the API's episode_ref / episodeRef): one Movie Paradise itself lists for the matched
        /// episode and the server carries too, TVDB first (the structure Movie Paradise follows).
        /// </summary>
        public string? EpisodeRef { get; }

        internal static EpisodeMatch Matched(MpEpisode episode, string episodeRef) => new EpisodeMatch(EpisodeMatchKind.Matched, episode, episodeRef);
        internal static readonly EpisodeMatch Unresolved = new EpisodeMatch(EpisodeMatchKind.Unresolved, null, null);
        internal static readonly EpisodeMatch Ambiguous = new EpisodeMatch(EpisodeMatchKind.Ambiguous, null, null);
    }

    /// <summary>
    /// Episodes are matched by exact identity only (the plan's "Episodes out" and "Episodes in" rules): a server
    /// episode's TVDB or TMDB id against the ids Movie Paradise lists. Season and episode numbers never decide,
    /// because servers serve other orders (DVD, absolute) and Movie Paradise restructures shows.
    /// </summary>
    public static class EpisodeMatcher
    {
        public static EpisodeMatch Match(ServerEpisode server, IEnumerable<MpEpisode> mpEpisodes)
        {
            var ids = server.Ids;
            if (ids.Tvdb == null && ids.Tmdb == null)
            {
                return EpisodeMatch.Unresolved;
            }
            var list = mpEpisodes as IList<MpEpisode> ?? mpEpisodes.ToList();
            var byTvdb = ids.Tvdb == null ? new List<MpEpisode>() : list.Where(e => e.Ids.Tvdb == ids.Tvdb).ToList();
            var byTmdb = ids.Tmdb == null ? new List<MpEpisode>() : list.Where(e => e.Ids.Tmdb == ids.Tmdb).ToList();
            if (byTvdb.Count > 1 || byTmdb.Count > 1)
            {
                return EpisodeMatch.Ambiguous;
            }
            var tvdb = byTvdb.FirstOrDefault();
            var tmdb = byTmdb.FirstOrDefault();
            if (tvdb != null && tmdb != null && !ReferenceEquals(tvdb, tmdb))
            {
                // The two exact ids name different episodes: the server's metadata disagrees with itself.
                return EpisodeMatch.Ambiguous;
            }
            if (tvdb != null)
            {
                return EpisodeMatch.Matched(tvdb, "tvdb:" + ids.Tvdb);
            }
            if (tmdb != null)
            {
                return EpisodeMatch.Matched(tmdb, "tmdb:" + ids.Tmdb);
            }
            return EpisodeMatch.Unresolved;
        }
    }

    public enum MultiEpisodeKind
    {
        /// <summary>Not a multi-episode file.</summary>
        Single,
        /// <summary>Every covered episode is matched by its own exact id: completion-only history, one item each.</summary>
        Covered,
        /// <summary>Some covered episode has no exact id of its own: the whole file is reported, nothing is sent.</summary>
        Unsupported,
    }

    public sealed class MultiEpisodeMapping
    {
        public MultiEpisodeMapping(MultiEpisodeKind kind, IReadOnlyList<EpisodeMatch> episodes)
        {
            Kind = kind;
            Episodes = episodes;
        }

        public MultiEpisodeKind Kind { get; }
        public IReadOnlyList<EpisodeMatch> Episodes { get; }
    }

    /// <summary>
    /// A file covering several episodes (S01E02-E03) is completion-only, and only when EVERY covered episode is
    /// matched by its own exact id. The server carries one set of provider ids for such a file (the first episode's,
    /// Phase S), so the covered episodes' ids come from the server's per-episode metadata the host supplies; a
    /// missing one makes the whole file unsupported. Consecutive numbers are never derived.
    /// </summary>
    public static class MultiEpisodeRule
    {
        /// <param name="coveredIds">The exact ids the server has for each covered episode, in order, or null where it has none.</param>
        public static MultiEpisodeMapping Map(ServerEpisode file, IReadOnlyList<ProviderIds?> coveredIds, IEnumerable<MpEpisode> mpEpisodes)
        {
            if (!file.IsMultiEpisode)
            {
                return new MultiEpisodeMapping(MultiEpisodeKind.Single, new[] { EpisodeMatcher.Match(file, mpEpisodes) });
            }
            var expected = file.NumberEnd!.Value - file.Number!.Value + 1;
            var list = mpEpisodes as IList<MpEpisode> ?? mpEpisodes.ToList();
            if (coveredIds.Count != expected)
            {
                return new MultiEpisodeMapping(MultiEpisodeKind.Unsupported, new EpisodeMatch[0]);
            }
            var matches = new List<EpisodeMatch>(expected);
            foreach (var ids in coveredIds)
            {
                if (ids == null || ids.IsEmpty)
                {
                    return new MultiEpisodeMapping(MultiEpisodeKind.Unsupported, new EpisodeMatch[0]);
                }
                var m = EpisodeMatcher.Match(new ServerEpisode(file.ItemId, ids, null, null), list);
                if (m.Kind != EpisodeMatchKind.Matched)
                {
                    return new MultiEpisodeMapping(MultiEpisodeKind.Unsupported, new EpisodeMatch[0]);
                }
                matches.Add(m);
            }
            // Two covered slots naming one Movie Paradise episode is not a coverage of distinct episodes.
            if (matches.Select(m => m.Episode).Distinct().Count() != matches.Count)
            {
                return new MultiEpisodeMapping(MultiEpisodeKind.Unsupported, new EpisodeMatch[0]);
            }
            return new MultiEpisodeMapping(MultiEpisodeKind.Covered, matches);
        }
    }
}
