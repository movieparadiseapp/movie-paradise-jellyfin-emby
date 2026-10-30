using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    public enum ResolutionKind
    {
        /// <summary>The target is known exactly: send it.</summary>
        Ready,
        /// <summary>Not decidable yet (a title being fetched, an episode MP does not list yet, pacing): try again at NotBefore.</summary>
        Wait,
        /// <summary>Never sent automatically (ambiguous ids, a title the provider does not have, no exact id): shown for review.</summary>
        Review,
    }

    /// <summary>Where a server item's Movie Paradise target stands (C4 design v4, step 4).</summary>
    public sealed class Resolution
    {
        private Resolution(ResolutionKind kind, long mpId, string? episodeRef, string? reason, DateTimeOffset notBefore, long episodeMpId = 0)
        {
            Kind = kind;
            MpId = mpId;
            EpisodeRef = episodeRef;
            EpisodeMpId = episodeMpId;
            Reason = reason;
            NotBefore = notBefore;
        }

        public ResolutionKind Kind { get; }

        /// <summary>The catalog title (Ready).</summary>
        public long MpId { get; }

        /// <summary>The title's ref to send: always the catalog's own id, which is exact for writes and scrobbles alike.</summary>
        public string? Ref => Kind == ResolutionKind.Ready ? "mp:" + MpId.ToString(CultureInfo.InvariantCulture) : null;

        /// <summary>An episode's exact id to send, one Movie Paradise lists for the matched episode (Ready episodes).</summary>
        public string? EpisodeRef { get; }

        /// <summary>The matched episode's own catalog id (Ready episodes): how the replica names it.</summary>
        public long EpisodeMpId { get; }

        public string? Reason { get; }
        public DateTimeOffset NotBefore { get; }

        internal static Resolution Ready(long mpId, string? episodeRef = null, long episodeMpId = 0) =>
            new Resolution(ResolutionKind.Ready, mpId, episodeRef, null, default, episodeMpId);
        internal static Resolution Wait(string reason, DateTimeOffset notBefore) => new Resolution(ResolutionKind.Wait, 0, null, reason, notBefore);
        internal static Resolution Review(string reason) => new Resolution(ResolutionKind.Review, 0, null, reason, default);
    }

    /// <summary>
    /// Resolves the server's exact ids to Movie Paradise targets (C4 design v4, step 4) under the user's link gate.
    /// Every target is a title the catalog HAS: one the account already holds (the replica), one a catalog read
    /// answers, or one the catalog request (B9) fetched; a write is never used to fetch a title. An episode is matched
    /// by the committed EpisodeMatcher against the show's COMPLETE index, so the server's TVDB and TMDB ids can veto
    /// each other before anything is sent.
    /// </summary>
    public sealed class IdentityResolver
    {
        /// <summary>While an episode MP does not list waits, the show's index is rebuilt at most this often.</summary>
        public static readonly TimeSpan UnlistedRetry = TimeSpan.FromHours(1);

        private const int IndexRestarts = 3;
        private const int EpisodePageLimit = 200;
        private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(30);

        private readonly ISqlDatabase _db;
        private readonly Scope _scope;
        private readonly BoundSender _sender;
        private readonly Pacer _pacer;
        private readonly Func<DateTimeOffset> _now;

        public IdentityResolver(ISqlDatabase db, Scope scope, BoundSender sender, Pacer pacer, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _scope = scope;
            _sender = sender;
            _pacer = pacer;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>The refs a title can be asked for by, most exact first (tmdb typed, imdb, tvdb).</summary>
        internal static IReadOnlyList<string> Refs(string type, ProviderIds ids)
        {
            var refs = new List<string>();
            if (ids.Tmdb != null)
            {
                refs.Add("tmdb:" + type + ":" + ids.Tmdb.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (ids.Imdb != null)
            {
                refs.Add("imdb:" + ids.Imdb);
            }
            if (ids.Tvdb != null)
            {
                refs.Add("tvdb:" + ids.Tvdb.Value.ToString(CultureInfo.InvariantCulture));
            }
            return refs;
        }

        /// <summary>A movie or show by the server's title ids.</summary>
        public async Task<Resolution> TitleAsync(GateHold hold, LinkBinding link, string type, ProviderIds ids, CancellationToken ct)
        {
            var refs = Refs(type, ids);
            if (refs.Count == 0)
            {
                return Resolution.Review("no_title_id");
            }
            // The account's own titles: every id the server has must agree on one of them.
            var held = In(tx =>
            {
                var set = new SortedSet<long>();
                foreach (var (provider, value) in Pairs(ids))
                {
                    foreach (var m in Replica.TitlesBy(tx, _scope, provider, value, type))
                    {
                        set.Add(m);
                    }
                }
                return set.ToList();
            });
            if (held.Count == 1)
            {
                return Resolution.Ready(held[0]);
            }
            if (held.Count > 1)
            {
                return Resolution.Review("ambiguous_title");
            }
            var reference = refs[0];
            var cached = In(tx => Identity.Lookup(tx, type, reference, _now()));
            if (cached?.State == TitleLookupState.Known)
            {
                return Resolution.Ready(cached.MpId!.Value);
            }
            if (cached == null)
            {
                var wait = Paced();
                if (wait != null)
                {
                    return wait;
                }
                var answer = await _sender.SendAsync(hold, link, HttpMethod.Get, "v1/titles/" + Uri.EscapeDataString(reference), null, null, ct).ConfigureAwait(false);
                _pacer.Observe(RequestClass.Request, answer);
                if (answer.Kind == AnswerKind.Ok)
                {
                    var t = CatalogTitleAnswer.Read(answer.Body);
                    if (t == null || t.Title!.Type != type)
                    {
                        return Resolution.Review(t == null ? "malformed_title" : "type_mismatch");
                    }
                    In(tx => Identity.PutLookup(tx, new TitleLookup(reference, TitleLookupState.Known, t.Title.Ids!.Mp, type, IdsJson(t.Title.Ids), _now())));
                    return Resolution.Ready(t.Title.Ids!.Mp);
                }
                if (answer.Status == 409 && answer.ErrorCode == "ambiguous_title")
                {
                    return Resolution.Review("ambiguous_title");
                }
                if (answer.Status != 404 || answer.ErrorCode != "title_not_found")
                {
                    return Resolution.Wait("catalog_unavailable", _now() + (answer.Headers.RetryAfter ?? DefaultWait));
                }
                In(tx => Identity.PutLookup(tx, new TitleLookup(reference, TitleLookupState.Unknown, null, type, null, _now())));
            }
            return await RequestTitleAsync(hold, link, type, reference, ct).ConfigureAwait(false);
        }

        /// <summary>A title the catalog lacks, asked for with B9 (nothing of the account is written).</summary>
        private async Task<Resolution> RequestTitleAsync(GateHold hold, LinkBinding link, string type, string reference, CancellationToken ct)
        {
            var wait = Paced();
            if (wait != null)
            {
                return wait;
            }
            var body = Encoding.UTF8.GetBytes("{\"type\":\"" + type + "\"}");
            var answer = await _sender.SendAsync(hold, link, HttpMethod.Post, "v1/titles/" + Uri.EscapeDataString(reference) + "/request", body, null, ct)
                .ConfigureAwait(false);
            _pacer.Observe(RequestClass.Request, answer);
            var a = answer.Kind == AnswerKind.Ok ? CatalogRequestAnswer.Read(answer.Body) : null;
            if (a == null)
            {
                return Resolution.Wait("catalog_unavailable", _now() + (answer.Headers.RetryAfter ?? DefaultWait));
            }
            switch (a.Status)
            {
                case "known":
                    var mp = CatalogRequestAnswer.MpId(a.MediaId);
                    In(tx => Identity.PutLookup(tx, new TitleLookup(reference, TitleLookupState.Known, mp, type, null, _now())));
                    return Resolution.Ready(mp);
                case "not_found":
                    return Resolution.Review("title_not_found");
                case "ambiguous":
                    return Resolution.Review("ambiguous_title");
                default:
                    // pending or capped: ask again after Retry-After.
                    return Resolution.Wait("catalog_" + a.Status, _now() + (answer.Headers.RetryAfter ?? DefaultWait));
            }
        }

        /// <summary>
        /// One episode by the server's exact episode ids, under its show's title ids. Matched on the show's complete
        /// index: Ambiguous goes to review with nothing sent; an episode MP does not list waits (the index is rebuilt
        /// at most every <see cref="UnlistedRetry"/> while it does).
        /// </summary>
        public async Task<Resolution> EpisodeAsync(GateHold hold, LinkBinding link, ProviderIds showIds, ServerEpisode episode, CancellationToken ct)
        {
            if (episode.Ids.Tvdb == null && episode.Ids.Tmdb == null)
            {
                return Resolution.Review("no_exact_episode_id");
            }
            var show = await TitleAsync(hold, link, "show", showIds, ct).ConfigureAwait(false);
            if (show.Kind != ResolutionKind.Ready)
            {
                return show;
            }
            var index = await IndexAsync(hold, link, show.MpId, Identity.IndexFor, ct).ConfigureAwait(false);
            if (index.Wait != null)
            {
                return index.Wait;
            }
            var match = EpisodeMatcher.Match(episode, index.Episodes!);
            if (match.Kind == EpisodeMatchKind.Unresolved && !index.Fresh)
            {
                // Not listed in an index older than the retry interval: rebuild it once now.
                index = await IndexAsync(hold, link, show.MpId, UnlistedRetry, ct).ConfigureAwait(false);
                if (index.Wait != null)
                {
                    return index.Wait;
                }
                match = EpisodeMatcher.Match(episode, index.Episodes!);
            }
            switch (match.Kind)
            {
                case EpisodeMatchKind.Matched:
                    return Resolution.Ready(show.MpId, match.EpisodeRef, match.Episode!.MpId);
                case EpisodeMatchKind.Ambiguous:
                    return Resolution.Review("ambiguous_episode");
                default:
                    return Resolution.Wait("episode_unlisted", _now() + UnlistedRetry);
            }
        }

        /// <summary>The wait reason of an index whose show the catalog no longer has (404 title_not_found).</summary>
        public const string TitleNotFound = "title_not_found";

        /// <summary>
        /// A show's complete index from a traversal begun at or after <paramref name="since"/> (a clear's verification: the
        /// whole show's identity view as of the candidate, r49; the stored index is never used). A traversal begun earlier is
        /// dropped; one begun since is resumed after a wait, and its completion replaces the stored index.
        /// </summary>
        public async Task<(IReadOnlyList<MpEpisode>? Episodes, Resolution? Wait)> FreshIndexAsync(GateHold hold, LinkBinding link, long showMpId,
            DateTimeOffset since, CancellationToken ct)
        {
            In(tx =>
            {
                var t = Identity.Traversal(tx, _scope, showMpId, _now());
                if (t != null && t.Value.StartedAt < since)
                {
                    Identity.DropTraversal(tx, _scope, showMpId);
                }
            });
            var r = await IndexAsync(hold, link, showMpId, null, ct).ConfigureAwait(false);
            return (r.Episodes, r.Wait);
        }

        /// <summary>The show's complete index (stored, or built now), or a wait (C4b maps MP episodes to server episodes with it).</summary>
        public async Task<(IReadOnlyList<MpEpisode>? Episodes, Resolution? Wait)> IndexForAsync(GateHold hold, LinkBinding link, long showMpId, CancellationToken ct)
        {
            var r = await IndexAsync(hold, link, showMpId, Identity.IndexFor, ct).ConfigureAwait(false);
            return (r.Episodes, r.Wait);
        }

        private sealed class IndexResult
        {
            public IReadOnlyList<MpEpisode>? Episodes;
            public Resolution? Wait;

            /// <summary>Built within <see cref="UnlistedRetry"/> (a rebuild now would see nothing newer).</summary>
            public bool Fresh;
        }

        /// <summary>
        /// The show's complete index, read from the journal when younger than <paramref name="maxAge"/> (null: never), else built by a
        /// traversal of its episodes. An incomplete traversal is stored page by page under the account that owns its
        /// cursor (r36): a wait (pacing, 429, 503, a malformed page) or a restart resumes it where it stopped, and only a
        /// complete traversal becomes the index. A structure change (409 or a new epoch) starts it again.
        /// </summary>
        private async Task<IndexResult> IndexAsync(GateHold hold, LinkBinding link, long show, TimeSpan? maxAge, CancellationToken ct)
        {
            var stored = maxAge == null ? null : In(tx => Identity.Index(tx, show, _now(), null, maxAge.Value));
            if (stored != null)
            {
                var fresh = In(tx => Identity.Index(tx, show, _now(), null, UnlistedRetry)) != null;
                return new IndexResult { Episodes = stored, Fresh = fresh };
            }
            for (var restart = 0; restart <= IndexRestarts; restart++)
            {
                var t = In(tx => Identity.Traversal(tx, _scope, show, _now()));
                if (t == null)
                {
                    In(tx => Identity.DropTraversal(tx, _scope, show));
                }
                var cursor = t?.Cursor;
                long? epoch = t?.Epoch;
                var started = t?.StartedAt ?? _now();
                var restarted = false;
                while (true)
                {
                    var wait = Paced();
                    if (wait != null)
                    {
                        return new IndexResult { Wait = wait };
                    }
                    var path = "v1/titles/mp:" + show.ToString(CultureInfo.InvariantCulture) + "/episodes?limit=" + EpisodePageLimit.ToString(CultureInfo.InvariantCulture)
                        + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                    var answer = await _sender.SendAsync(hold, link, HttpMethod.Get, path, null, null, ct).ConfigureAwait(false);
                    _pacer.Observe(RequestClass.Request, answer);
                    var page = answer.Kind == AnswerKind.Ok ? CatalogEpisodePage.Read(answer.Body) : null;
                    if ((answer.Status == 409 && answer.ErrorCode == "structure_changed") || (page != null && epoch != null && epoch != page.StructureEpoch))
                    {
                        In(tx => Identity.DropTraversal(tx, _scope, show));
                        restarted = true;
                        break;
                    }
                    if (answer.Status == 404 && answer.ErrorCode == "title_not_found")
                    {
                        // The show is gone from the catalog (removed or suppressed): no index exists to wait for (r49).
                        In(tx => Identity.DropTraversal(tx, _scope, show));
                        return new IndexResult { Wait = Resolution.Wait(TitleNotFound, _now() + UnlistedRetry) };
                    }
                    if (page == null)
                    {
                        return new IndexResult { Wait = Resolution.Wait("index_unavailable", _now() + (answer.Headers.RetryAfter ?? DefaultWait)) };
                    }
                    var episodes = page.Items!.Select(e => new MpEpisode(e.Season, e.Number, new ProviderIds(e.Ids!.Tvdb, e.Ids.Tmdb, e.Ids.Imdb), e.Ids.Mp)).ToList();
                    var pageEpoch = page.StructureEpoch;
                    if (page.Complete)
                    {
                        var all = In(tx =>
                        {
                            var list = Identity.TraversalEpisodes(tx, _scope, show).Where(x => episodes.All(y => y.MpId != x.MpId)).Concat(episodes).ToList();
                            Identity.PutIndex(tx, show, list, pageEpoch.ToString(CultureInfo.InvariantCulture), _now());
                            Identity.DropTraversal(tx, _scope, show);
                            return list;
                        });
                        return new IndexResult { Episodes = all, Fresh = true };
                    }
                    var nextCursor = page.NextCursor!;
                    In(tx => Identity.SaveTraversalPage(tx, _scope, show, pageEpoch, nextCursor, started, episodes));
                    cursor = nextCursor;
                    epoch = pageEpoch;
                }
                if (!restarted)
                {
                    break;
                }
            }
            // The show keeps changing under the traversal: later.
            return new IndexResult { Wait = Resolution.Wait("structure_changing", _now() + UnlistedRetry) };
        }

        private Resolution? Paced()
        {
            var notBefore = _pacer.NotBefore(RequestClass.Request);
            return notBefore > _now() ? Resolution.Wait("paced", notBefore) : null;
        }

        private static IEnumerable<(string Provider, string Value)> Pairs(ProviderIds ids)
        {
            if (ids.Tmdb != null)
            {
                yield return ("tmdb", ids.Tmdb.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (ids.Imdb != null)
            {
                yield return ("imdb", ids.Imdb);
            }
            if (ids.Tvdb != null)
            {
                yield return ("tvdb", ids.Tvdb.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        private static string IdsJson(MediaIds ids) => JsonSerializer.Serialize(ids);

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
