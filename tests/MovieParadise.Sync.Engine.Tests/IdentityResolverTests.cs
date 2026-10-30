using System.Net;
using System.Net.Http;
using System.Text;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

/// <summary>C4 step 4: targets are titles the catalog has, and episodes pass the matcher on a complete index first.</summary>
public class IdentityResolverTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly LinkGate _gate = new();
    private ISqlDatabase _db = null!;
    private IdentityResolver _resolver = null!;
    private LinkBinding _link;
    private Scope _scope;
    private DateTimeOffset _now = T0;

    public void Dispose() => _f.Dispose();

    private void Setup2()
    {
        _db = _f.Open();
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        var tokens = new TokenCoordinator(new SqlConnectionStore(_db, "u1"), transport, "c", "https://developer-api.example", () => _now);
        _resolver = new IdentityResolver(_db, _scope, new BoundSender("u1", tokens, transport), new Pacer(() => _now, () => 0.5), () => _now);
    }

    private void Setup()
    {
        _db = _f.Open();
        using (var tx = _db.Begin())
        {
            var rec = new ConnectionRecord
            {
                State = ConnectionState.Linked, Account = 77, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0.AddDays(30),
                Scope = "library:read library:write", Username = "someone",
            };
            LinkTransition.Apply(tx, "u1", rec, T0);
            _link = rec.Binding;
            tx.Commit();
        }
        _scope = new Scope("u1", 77);
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        var tokens = new TokenCoordinator(new SqlConnectionStore(_db, "u1"), transport, "c", "https://developer-api.example", () => _now);
        _resolver = new IdentityResolver(_db, _scope, new BoundSender("u1", tokens, transport), new Pacer(() => _now, () => 0.5), () => _now);
    }

    /// <summary>Puts titles into a complete replica, as a caught-up bootstrap would.</summary>
    private void Hold(params (long Mp, string Type, long? Tmdb, string? Imdb, long? Tvdb)[] titles)
    {
        using var tx = _db.Begin();
        Replica.StartBootstrap(tx, _scope);
        Replica.BeginTraversal(tx, _scope);
        var items = titles.Select((t, i) =>
            $"{{\"seq\":{i + 1},\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":{t.Mp},\"media\":{{\"type\":\"{t.Type}\",\"ids\":{{\"mp\":{t.Mp},\"tmdb\":{J(t.Tmdb)},\"imdb\":{(t.Imdb == null ? "null" : "\"" + t.Imdb + "\"")},\"tvdb\":{J(t.Tvdb)}}}}},\"state\":{{}}}}");
        var body = Encoding.UTF8.GetBytes($"{{\"items\":[{string.Join(",", items)}],\"next_cursor\":\"c\",\"caught_up\":true}}");
        var seq = Feed.Receive(tx, _scope, null, "c", true, body);
        Replica.Fold(tx, _scope, seq, FeedPageBody.Read(body)!);
        tx.Commit();
    }

    private static string J(long? v) => v?.ToString() ?? "null";

    private static string TitleBody(long mp, string type) => $"{{\"ref\":\"x\",\"title\":{{\"type\":\"{type}\",\"ids\":{{\"mp\":{mp},\"tmdb\":null,\"imdb\":null,\"tvdb\":null}}}}}}";

    private static string Episodes(long epoch, bool complete, string? cursor, params (int S, int N, long Mp, long? Tvdb, long? Tmdb)[] eps) =>
        $"{{\"structure_epoch\":{epoch},\"items\":[{string.Join(",", eps.Select(e => $"{{\"season\":{e.S},\"number\":{e.N},\"ids\":{{\"mp\":{e.Mp},\"tvdb\":{J(e.Tvdb)},\"tmdb\":{J(e.Tmdb)},\"imdb\":null}}}}"))}],\"next_cursor\":{(cursor == null ? "null" : "\"" + cursor + "\"")},\"complete\":{(complete ? "true" : "false")}}}";

    private async Task<Resolution> Title(string type, ProviderIds ids)
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _resolver.TitleAsync(hold, _link, type, ids, CancellationToken.None);
    }

    private async Task<Resolution> Episode(ProviderIds show, ProviderIds episode)
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _resolver.EpisodeAsync(hold, _link, show, new ServerEpisode("ep-1", episode, 1, 1), CancellationToken.None);
    }

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private IEnumerable<string> Requests() => _h.Seen.Select(s => s.Request.Method + " " + s.Request.RequestUri!.PathAndQuery);

    [Fact]
    public async Task TheAccountsOwnTitlesNeedNoRequest()
    {
        Setup();
        Hold((5, "movie", 550, "tt0137523", null), (6, "movie", 551, null, null), (7, "movie", null, "tt7", null));
        var r = await Title("movie", new ProviderIds(tmdb: 550, imdb: "tt0137523"));
        Assert.Equal((ResolutionKind.Ready, "mp:5"), (r.Kind, r.Ref));
        // The server's ids name two of the account's titles: its metadata disagrees with itself.
        Assert.Equal((ResolutionKind.Review, "ambiguous_title"), ((await Title("movie", new ProviderIds(tmdb: 551, imdb: "tt7"))).Kind,
            (await Title("movie", new ProviderIds(tmdb: 551, imdb: "tt7"))).Reason));
        Assert.Equal(ResolutionKind.Review, (await Title("movie", new ProviderIds())).Kind);
        Assert.Empty(_h.Seen);
    }

    [Fact]
    public async Task ACatalogTitleIsLookedUpOnceAndCached()
    {
        Setup();
        _h.Then(HttpStatusCode.OK, TitleBody(42, "movie"));
        Assert.Equal("mp:42", (await Title("movie", new ProviderIds(tmdb: 600))).Ref);
        Assert.Equal("mp:42", (await Title("movie", new ProviderIds(tmdb: 600))).Ref);
        Assert.Equal(new[] { "GET /v1/titles/tmdb%3Amovie%3A600" }, Requests());
        // A catalog title of the other type is not this one.
        _h.Then(HttpStatusCode.OK, TitleBody(43, "show"));
        Assert.Equal((ResolutionKind.Review, "type_mismatch"), ((await Title("movie", new ProviderIds(imdb: "tt9"))) is var r ? (r.Kind, r.Reason) : default));
        _h.Then((HttpStatusCode)409, "{\"error\":{\"code\":\"ambiguous_title\"}}");
        Assert.Equal("ambiguous_title", (await Title("show", new ProviderIds(tvdb: 3))).Reason);
    }

    [Fact]
    public async Task AnUnknownTitleIsFetchedByTheCatalogRequestNeverByAWrite()
    {
        Setup();
        _h.Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}")
          .Then(HttpStatusCode.OK, "{\"status\":\"pending\"}", ("Retry-After", "5"));
        var r = await Title("movie", new ProviderIds(tmdb: 700));
        Assert.Equal((ResolutionKind.Wait, "catalog_pending", T0.AddSeconds(5)), (r.Kind, r.Reason, r.NotBefore));
        _h.Then(HttpStatusCode.OK, "{\"status\":\"known\",\"media_id\":\"mp:88\"}");
        Assert.Equal("mp:88", (await Title("movie", new ProviderIds(tmdb: 700))).Ref);
        Assert.Equal("mp:88", (await Title("movie", new ProviderIds(tmdb: 700))).Ref);
        Assert.Equal(new[]
        {
            "GET /v1/titles/tmdb%3Amovie%3A700", "POST /v1/titles/tmdb%3Amovie%3A700/request", "POST /v1/titles/tmdb%3Amovie%3A700/request",
        }, Requests());
        Assert.Equal("{\"type\":\"movie\"}", _h.Seen[1].Body);
        _h.Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}").Then(HttpStatusCode.OK, "{\"status\":\"not_found\"}");
        Assert.Equal((ResolutionKind.Review, "title_not_found"), ((await Title("show", new ProviderIds(tvdb: 9))) is var g ? (g.Kind, g.Reason) : default));
        _h.Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}").Then(HttpStatusCode.OK, "{\"status\":\"capped\"}", ("Retry-After", "3600"));
        var c = await Title("show", new ProviderIds(tvdb: 10));
        Assert.Equal((ResolutionKind.Wait, "catalog_capped", T0.AddHours(1)), (c.Kind, c.Reason, c.NotBefore));
    }

    [Fact]
    public async Task AnEpisodeIsMatchedOnTheShowsCompleteIndex()
    {
        Setup();
        Hold((20, "show", 1399, null, 121361));
        _h.Then(HttpStatusCode.OK, Episodes(4, false, "p2", (0, 1, 200, 9000, null), (1, 1, 201, 9001, 63056)))
          .Then(HttpStatusCode.OK, Episodes(4, true, null, (1, 2, 202, 9002, 63057)));
        var r = await Episode(new ProviderIds(tvdb: 121361), new ProviderIds(tvdb: 9002, tmdb: 63057));
        Assert.Equal((ResolutionKind.Ready, "mp:20", "tvdb:9002"), (r.Kind, r.Ref, r.EpisodeRef));
        // A special, by its own id; the index is read from the journal.
        Assert.Equal("tvdb:9000", (await Episode(new ProviderIds(tvdb: 121361), new ProviderIds(tvdb: 9000))).EpisodeRef);
        Assert.Equal(new[] { "GET /v1/titles/mp:20/episodes?limit=200", "GET /v1/titles/mp:20/episodes?limit=200&cursor=p2" }, Requests());
        Assert.Equal(("no_exact_episode_id", 2), ((await Episode(new ProviderIds(tvdb: 121361), new ProviderIds(imdb: "tt1"))).Reason, _h.Seen.Count));
    }

    // r32 #1: the lookup answers 404, someone else's write populates the catalog meanwhile, and the server's two episode
    // ids name different episodes: no write is ever sent, the episode goes to review.
    [Fact]
    public async Task DisagreeingIdsOnAFreshlyFetchedShowSendNoWrite()
    {
        Setup();
        _h.Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}")
          .Then(HttpStatusCode.OK, "{\"status\":\"known\",\"media_id\":\"mp:30\"}")
          .Then(HttpStatusCode.OK, Episodes(2, true, null, (1, 1, 301, 501, 601), (1, 2, 302, 502, 602)));
        var r = await Episode(new ProviderIds(tvdb: 777), new ProviderIds(tvdb: 501, tmdb: 602));
        Assert.Equal((ResolutionKind.Review, "ambiguous_episode"), (r.Kind, r.Reason));
        Assert.All(_h.Seen, s => Assert.DoesNotContain("/sync/", s.Request.RequestUri!.AbsolutePath));
        // One id naming two episodes is ambiguous too.
        using (var tx = _db.Begin())
        {
            Identity.PutIndex(tx, 30, new[] { new MpEpisode(1, 1, new ProviderIds(tvdb: 501), 301), new MpEpisode(1, 2, new ProviderIds(tvdb: 501), 302) }, "2", _now);
            tx.Commit();
        }
        Assert.Equal("ambiguous_episode", (await Episode(new ProviderIds(tvdb: 777), new ProviderIds(tvdb: 501))).Reason);
    }

    [Fact]
    public async Task AnUnlistedEpisodeWaitsAndTheIndexIsRebuiltHourly()
    {
        Setup();
        Hold((40, "show", 50, null, null));
        _h.Then(HttpStatusCode.OK, Episodes(1, true, null, (1, 1, 401, 801, null)));
        var r = await Episode(new ProviderIds(tmdb: 50), new ProviderIds(tvdb: 802));
        Assert.Equal((ResolutionKind.Wait, "episode_unlisted", T0.AddHours(1)), (r.Kind, r.Reason, r.NotBefore));
        Assert.Single(_h.Seen); // built just now: no second build
        _now = T0.AddMinutes(30);
        Assert.Equal("episode_unlisted", (await Episode(new ProviderIds(tmdb: 50), new ProviderIds(tvdb: 802))).Reason);
        Assert.Single(_h.Seen);
        _now = T0.AddHours(1);
        _h.Then(HttpStatusCode.OK, Episodes(1, true, null, (1, 1, 401, 801, null), (1, 2, 402, 802, null)));
        Assert.Equal("tvdb:802", (await Episode(new ProviderIds(tmdb: 50), new ProviderIds(tvdb: 802))).EpisodeRef);
        Assert.Equal(2, _h.Seen.Count);
    }

    // r36 #1: a ref can name a movie and a show; a cached answer for one type never stands for the other.
    [Fact]
    public async Task CachedLookupsKeepTheirType()
    {
        Setup();
        _h.Then(HttpStatusCode.OK, TitleBody(42, "movie"))
          .Then(HttpStatusCode.OK, TitleBody(43, "show"));
        Assert.Equal("mp:42", (await Title("movie", new ProviderIds(tvdb: 600))).Ref);
        Assert.Equal("mp:43", (await Title("show", new ProviderIds(tvdb: 600))).Ref);
        Assert.Equal("mp:42", (await Title("movie", new ProviderIds(tvdb: 600))).Ref);
        Assert.Equal("mp:43", (await Title("show", new ProviderIds(tvdb: 600))).Ref);
        Assert.Equal(2, _h.Seen.Count);
        // The other order, through the catalog request.
        _h.Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}").Then(HttpStatusCode.OK, "{\"status\":\"known\",\"media_id\":\"mp:51\"}")
          .Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}").Then(HttpStatusCode.OK, "{\"status\":\"known\",\"media_id\":\"mp:50\"}");
        Assert.Equal("mp:51", (await Title("show", new ProviderIds(imdb: "tt5"))).Ref);
        Assert.Equal("mp:50", (await Title("movie", new ProviderIds(imdb: "tt5"))).Ref);
        Assert.Equal("mp:51", (await Title("show", new ProviderIds(imdb: "tt5"))).Ref);
        Assert.Equal(6, _h.Seen.Count);
    }

    // r36 #2: a traversal interrupted by pacing, a 503 or a restart continues where it stopped.
    [Fact]
    public async Task AnInterruptedTraversalResumesFromItsCursor()
    {
        Setup();
        Hold((70, "show", 71, null, null));
        _h.Then(HttpStatusCode.OK, Episodes(3, false, "p2", (1, 1, 701, 7001, null)))
          .Then((HttpStatusCode)429, "{\"error\":{\"code\":\"rate_limited\"}}", ("Retry-After", "60"));
        var r = await Episode(new ProviderIds(tmdb: 71), new ProviderIds(tvdb: 7003));
        Assert.Equal(ResolutionKind.Wait, r.Kind);
        // Paced: nothing is sent before the window opens.
        Assert.Equal("paced", (await Episode(new ProviderIds(tmdb: 71), new ProviderIds(tvdb: 7003))).Reason);
        Assert.Equal(2, _h.Seen.Count);
        _now = T0.AddMinutes(2);
        _h.Then(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\"}}", ("Retry-After", "5"));
        Assert.Equal("index_unavailable", (await Episode(new ProviderIds(tmdb: 71), new ProviderIds(tvdb: 7003))).Reason);
        // A restart: a new resolver over the same journal.
        _now = T0.AddMinutes(3);
        Setup2();
        _h.Then(HttpStatusCode.OK, Episodes(3, false, "p3", (1, 2, 702, 7002, null)))
          .Then(HttpStatusCode.OK, Episodes(3, true, null, (1, 3, 703, 7003, null)));
        Assert.Equal("tvdb:7003", (await Episode(new ProviderIds(tmdb: 71), new ProviderIds(tvdb: 7003))).EpisodeRef);
        Assert.Equal(new[]
        {
            "GET /v1/titles/mp:70/episodes?limit=200", "GET /v1/titles/mp:70/episodes?limit=200&cursor=p2", "GET /v1/titles/mp:70/episodes?limit=200&cursor=p2",
            "GET /v1/titles/mp:70/episodes?limit=200&cursor=p2", "GET /v1/titles/mp:70/episodes?limit=200&cursor=p3",
        }, Requests());
        // Every page's episodes are in the index, the first page's included.
        Assert.Equal("tvdb:7001", (await Episode(new ProviderIds(tmdb: 71), new ProviderIds(tvdb: 7001))).EpisodeRef);
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM index_traversal_episodes")[0].Long(0)));
    }

    [Fact]
    public void NullItemsAreMalformedPages()
    {
        Assert.Null(CatalogEpisodePage.Read(Encoding.UTF8.GetBytes("{\"structure_epoch\":1,\"items\":[null],\"next_cursor\":null,\"complete\":true}")));
        Assert.Null(FeedPageBody.Read(Encoding.UTF8.GetBytes("{\"items\":[null],\"next_cursor\":\"c\",\"caught_up\":true}")));
    }

    [Fact]
    public async Task AStructureChangeRestartsTheTraversal()
    {
        Setup();
        Hold((60, "show", 61, null, null));
        _h.Then(HttpStatusCode.OK, Episodes(1, false, "p2", (1, 1, 601, 901, null)))
          .Then((HttpStatusCode)409, "{\"error\":{\"code\":\"structure_changed\"}}")
          .Then(HttpStatusCode.OK, Episodes(2, false, "q2", (1, 1, 611, 911, null)))
          .Then(HttpStatusCode.OK, Episodes(2, true, null, (1, 2, 612, 912, null)));
        Assert.Equal("tvdb:912", (await Episode(new ProviderIds(tmdb: 61), new ProviderIds(tvdb: 912))).EpisodeRef);
        // Only the restarted traversal's episodes are indexed.
        Assert.Equal("episode_unlisted", (await Episode(new ProviderIds(tmdb: 61), new ProviderIds(tvdb: 901))).Reason);
    }
}
