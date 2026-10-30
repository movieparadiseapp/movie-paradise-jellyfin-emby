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

/// <summary>C4 step 2: the read-only replica, followed from the change feed under the link gate.</summary>
public class FeedFollowerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly LinkGate _gate = new();
    private ISqlDatabase _db = null!;
    private FeedFollower _feed = null!;
    private LinkBinding _link;
    private Scope _scope;

    public void Dispose() => _f.Dispose();

    private void Setup()
    {
        _db = _f.Open();
        using (var tx = _db.Begin())
        {
            var rec = new ConnectionRecord
            {
                State = ConnectionState.Linked, Account = 77, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0.AddHours(1),
                Scope = "library:read", Username = "someone",
            };
            LinkTransition.Apply(tx, "u1", rec, T0);
            _link = rec.Binding;
            tx.Commit();
        }
        _scope = new Scope("u1", 77);
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        var tokens = new TokenCoordinator(new SqlConnectionStore(_db, "u1"), transport, "c", "https://developer-api.example", () => T0);
        _feed = new FeedFollower(_db, _scope, new BoundSender("u1", tokens, transport), new Pacer(() => T0, () => 0.5), () => T0);
    }

    private static string Title(long id, string type, string state, long seq = 1) =>
        $"{{\"seq\":{seq},\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":{id},\"media\":{{\"type\":\"{type}\",\"title\":\"t\",\"ids\":{{\"mp\":{id},\"tmdb\":{id + 1000},\"imdb\":null,\"tvdb\":null}}}},\"state\":{state}}}";

    private static string Page(string cursor, bool caughtUp, params string[] items) =>
        $"{{\"items\":[{string.Join(",", items)}],\"next_cursor\":\"{cursor}\",\"caught_up\":{(caughtUp ? "true" : "false")},\"as_of\":\"2026-10-30T12:00:00Z\"}}";

    private async Task<FeedRun> Follow()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _feed.FollowAsync(hold, _link, CancellationToken.None);
    }

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private string Path(int i) => _h.Seen[i].Request.RequestUri!.PathAndQuery;

    [Fact]
    public async Task ABootstrapThenIncrementalPagesFillTheReplica()
    {
        Setup();
        _h.Then(HttpStatusCode.OK, Page("c1", false, Title(5, "movie", "{\"library\":null}")))
          .Then(HttpStatusCode.OK, Page("c2", true, Title(6, "show", "{\"on_watchlist\":true}", 2)));
        Assert.Equal(FeedRunKind.CaughtUp, (await Follow()).Kind);
        Assert.Equal("/v1/sync/changes?limit=100", Path(0));
        Assert.Equal("/v1/sync/changes?limit=100&cursor=c1", Path(1));
        Assert.NotNull(In(tx => Replica.Title(tx, _scope, 5)));
        Assert.Equal(new long[] { 6 }, In(tx => Replica.TitlesBy(tx, _scope, "mp", "6", "show")));

        _h.Then(HttpStatusCode.OK, Page("c3", true, Title(5, "movie", "{\"library\":{\"rating\":8}}", 3)));
        Assert.Equal(FeedRunKind.CaughtUp, (await Follow()).Kind);
        Assert.Equal("/v1/sync/changes?limit=100&cursor=c2", Path(2));
        Assert.Contains("\"rating\":8", Encoding.UTF8.GetString(In(tx => Replica.Title(tx, _scope, 5))!.State));
    }

    [Fact]
    public async Task A410RebuildsWhileTheOldReplicaServes()
    {
        Setup();
        _h.Then(HttpStatusCode.OK, Page("c1", true, Title(5, "movie", "{\"old\":1}"), Title(7, "movie", "{}", 2)));
        await Follow();
        _h.Then((HttpStatusCode)410, "{\"error\":{\"code\":\"resync_required\"}}")
          .Then(HttpStatusCode.OK, Page("n1", false, Title(5, "movie", "{\"new\":1}")))
          .Then(HttpStatusCode.OK, Page("n2", true));
        Assert.Equal(FeedRunKind.CaughtUp, (await Follow()).Kind);
        Assert.Equal("/v1/sync/changes?limit=100&cursor=c1", Path(1));
        Assert.Equal("/v1/sync/changes?limit=100", Path(2));
        Assert.Contains("\"new\":1", Encoding.UTF8.GetString(In(tx => Replica.Title(tx, _scope, 5))!.State));
        Assert.Null(In(tx => Replica.Title(tx, _scope, 7)));
    }

    [Fact]
    public async Task AMalformedPageStoresNothingAndIsReadAgain()
    {
        Setup();
        _h.Then(HttpStatusCode.OK, Page("c1", false, Title(5, "movie", "{}")))
          .Then(HttpStatusCode.OK, "{\"items\":[{\"entity\":\"title\",\"op\":\"upsert\",\"state\":{}}],\"next_cursor\":\"c2\",\"caught_up\":true}");
        var run = await Follow();
        Assert.Equal((FeedRunKind.Wait, T0.AddMinutes(1)), (run.Kind, run.NotBefore));
        Assert.Equal("c1", In(tx => Feed.State(tx, _scope).ReceivedCursor));
        Assert.Null(In(tx => Replica.Title(tx, _scope, 5))); // the bootstrap is not complete yet
        _h.Then(HttpStatusCode.OK, Page("c2", true));
        Assert.Equal(FeedRunKind.CaughtUp, (await Follow()).Kind);
        Assert.Equal("/v1/sync/changes?limit=100&cursor=c1", Path(2));
        Assert.NotNull(In(tx => Replica.Title(tx, _scope, 5)));
    }

    [Fact]
    public async Task AStoredPageIsFoldedFirstAfterARestart()
    {
        Setup();
        _h.Then(HttpStatusCode.OK, Page("c1", true, Title(5, "movie", "{}")));
        await Follow();
        // Stored but not folded (the process died between the two transactions).
        In(tx => Replica.BeginTraversal(tx, _scope));
        var stored = Page("c2", true, Title(8, "movie", "{}", 2));
        In(tx => Feed.Receive(tx, _scope, null, "c2", true, Encoding.UTF8.GetBytes(stored)));
        _h.Then(HttpStatusCode.OK, Page("c3", true));
        await Follow();
        Assert.NotNull(In(tx => Replica.Title(tx, _scope, 8)));
        Assert.Equal("/v1/sync/changes?limit=100&cursor=c2", Path(1)); // continues after the stored page, never asks for it again
    }

    [Fact]
    public async Task AServerWaitAndPacingStopTheRun()
    {
        Setup();
        _h.Then((HttpStatusCode)429, "{\"error\":{\"code\":\"rate_limited\"}}", ("Retry-After", "40"));
        var run = await Follow();
        Assert.Equal(FeedRunKind.Wait, run.Kind);
        Assert.True(run.NotBefore >= T0.AddSeconds(40));
        Assert.Single(_h.Seen);
    }

    [Fact]
    public async Task ANewStructureEpochMakesTheShowsIndexStale()
    {
        Setup();
        In(tx =>
        {
            Identity.PutIndex(tx, 6, new[] { new MpEpisode(1, 1, new ProviderIds(tvdb: 11), 61) }, "4", T0);
            return 0;
        });
        _h.Then(HttpStatusCode.OK, Page("c1", true, Title(6, "show", "{\"watched\":{\"structure_epoch\":4,\"seasons\":[]}}")));
        await Follow();
        Assert.NotNull(In(tx => Identity.Index(tx, 6, T0)));
        _h.Then(HttpStatusCode.OK, Page("c2", true, Title(6, "show", "{\"watched\":{\"structure_epoch\":5,\"seasons\":[]}}", 2)));
        await Follow();
        Assert.Null(In(tx => Identity.Index(tx, 6, T0)));
    }

    // r31 #3 end to end: only a traversal whose first request followed the acknowledgement covers it.
    [Fact]
    public async Task AnAckMadeDuringATraversalWaitsForTheNextOne()
    {
        Setup();
        _h.Then(HttpStatusCode.OK, Page("c1", true, Title(5, "movie", "{}")));
        await Follow();
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Then(HttpStatusCode.OK, Page("c2", false)).ThenAfter(arrived, release.Task, HttpStatusCode.OK, Page("c3", true));
        var run = Follow();
        await arrived.Task;
        In(tx => FieldAcks.Record(tx, _scope, "mp:5", "rating", "8")); // acknowledged while the traversal is open
        release.SetResult(true);
        Assert.Equal(FeedRunKind.CaughtUp, (await run).Kind);
        Assert.Equal((true, "8"), In(tx => FieldAcks.Get(tx, _scope, "mp:5", "rating")));
        _h.Then(HttpStatusCode.OK, Page("c4", true));
        await Follow();
        Assert.Equal((false, (string?)null), In(tx => FieldAcks.Get(tx, _scope, "mp:5", "rating")));
    }
}
