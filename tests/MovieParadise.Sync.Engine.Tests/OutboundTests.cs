using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

/// <summary>C4 steps 5 and 6 end to end: intake -> plan (map + freeze) -> outbox (send + record), over the journal.</summary>
public class OutboundTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope A = new("u1", 77);
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly GateHost _host = new();
    private readonly LinkGate _gate = new();
    private readonly SyncSwitches _switches = new();
    private ISqlDatabase _db = null!;
    private Intake _intake = null!;
    private OutboundPlanner _planner = null!;
    private OutboxRunner _runner = null!;
    private FeedFollower _feed = null!;
    private LinkBinding _link;
    private DateTimeOffset _now = T0;
    private bool _premium;

    public void Dispose() => _f.Dispose();

    private void Setup(params string[] titles)
    {
        _db = _f.Open();
        using (var tx = _db.Begin())
        {
            var rec = new ConnectionRecord
            {
                State = ConnectionState.Linked, Account = 77, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0.AddDays(30),
                Scope = "library:read library:write scrobble:write", Username = "someone",
            };
            LinkTransition.Apply(tx, "u1", rec, T0);
            _link = rec.Binding;
            tx.Commit();
        }
        Replicate(titles);
        Build();
    }

    /// <summary>The engine's parts over the journal (a new set = a restart).</summary>
    private void Build()
    {
        _db = _f.Open();
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        var tokens = new TokenCoordinator(new SqlConnectionStore(_db, "u1"), transport, "c", "https://developer-api.example", () => _now);
        var sender = new BoundSender("u1", tokens, transport);
        var pacer = new Pacer(() => _now, () => 0.5);
        var resolver = new IdentityResolver(_db, A, sender, pacer, () => _now);
        _intake = new Intake(_db, _host, _ => _premium);
        _planner = new OutboundPlanner(_db, A, resolver, _host, "jellyfin-test", () => _switches, () => _now);
        _runner = new OutboxRunner(_db, A, sender, pacer, _host, () => _now);
        _feed = new FeedFollower(_db, A, sender, pacer, () => _now);
    }

    /// <summary>A caught-up replica holding these title entities (feed change JSON).</summary>
    private void Replicate(params string[] titles)
    {
        using var tx = _db.Begin();
        Replica.StartBootstrap(tx, A);
        Replica.BeginTraversal(tx, A);
        var body = Encoding.UTF8.GetBytes($"{{\"items\":[{string.Join(",", titles)}],\"next_cursor\":\"c\",\"caught_up\":true}}");
        var seq = Feed.Receive(tx, A, null, "c", true, body);
        Replica.Fold(tx, A, seq, FeedPageBody.Read(body)!);
        tx.Commit();
    }

    private static string MovieTitle(long mp, long tmdb, string state = "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":7}}") =>
        $"{{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":{mp},\"media\":{{\"type\":\"movie\",\"ids\":{{\"mp\":{mp},\"tmdb\":{tmdb},\"imdb\":null,\"tvdb\":null}}}},\"state\":{state}}}";

    private static ServerItemView Movie(string id = "m1", long tmdb = 550) => new() { ItemId = id, Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: tmdb) };

    private void Play(ServerItemView item, string session, bool complete, long pos = 2_350_000, DateTimeOffset? at = null, long? duration = 2_400_000)
    {
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            _intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = item.ItemId, PlaySessionId = session, PositionMs = pos, DurationMs = duration,
                PlayedToCompletion = complete, At = at ?? _now, Item = item,
            });
        }
    }

    private void Save(SaveReason reason, ServerUserData data, ServerItemView? item = null) =>
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = (item ?? Movie()).ItemId, Reason = reason, Data = data, At = _now, Item = item ?? Movie() });

    private async Task<DateTimeOffset?> Plan()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _planner.PlanAsync(hold, _link, CancellationToken.None);
    }

    private async Task<DateTimeOffset?> Run(ServiceAvailability? availability = null)
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _runner.RunAsync(hold, _link, CancellationToken.None, availability);
    }

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private (string Method, string Path, JsonElement Body, string? Key) Sent(int i)
    {
        var (req, body) = _h.Seen[i];
        return (req.Method.Method, req.RequestUri!.PathAndQuery, body.Length == 0 ? default : JsonDocument.Parse(body).RootElement,
            req.Headers.TryGetValues("Idempotency-Key", out var k) ? k.Single() : null);
    }

    private static string Items(params string[] items) => "{\"items\":[" + string.Join(",", items) + "],\"complete\":true,\"dry_run\":false}";

    private static string Item(int index, string status, string? reason = null) =>
        $"{{\"index\":{index},\"status\":\"{status}\"" + (reason == null ? "" : $",\"reason\":\"{reason}\"") + "}";

    [Fact]
    public async Task AFreeCompletionIsOneDatedHistoryWrite()
    {
        Setup(MovieTitle(5, 550));
        Play(Movie(), "s1", complete: true);
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        var (method, path, body, key) = Sent(0);
        Assert.Equal(("POST", "/v1/sync/history"), (method, path));
        var item = body.GetProperty("items")[0];
        Assert.Equal(("movie", "mp:5", "2026-10-30T12:00:00.000Z"), (item.GetProperty("type").GetString(), item.GetProperty("ref").GetString(), item.GetProperty("watched_at").GetString()));
        Assert.NotNull(key);
        var play = In(tx => Plays.Get(tx, A, "s1"))!;
        Assert.Equal(CompletionState.Processed, play.State);
        Assert.True(In(tx => FieldAcks.Get(tx, A, "mp:5", "watched")).Uncovered);
    }

    [Fact]
    public async Task TwoCompletionsBeyondTheDedupeIntervalAreTwoPlays()
    {
        Setup(MovieTitle(5, 550));
        Play(Movie(), "s1", complete: true);
        _now = T0.AddHours(3);
        Play(Movie(), "s2", complete: true);
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"))).Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal(2, _h.Seen.Count);
        Assert.NotEqual(Sent(0).Key, Sent(1).Key);
        Assert.Equal(new[] { "2026-10-30T12:00:00.000Z", "2026-10-30T15:00:00.000Z" },
            new[] { 0, 1 }.Select(i => Sent(i).Body.GetProperty("items")[0].GetProperty("watched_at").GetString()));
    }

    [Fact]
    public async Task APremiumStopGoesAsAScrobbleAndALostAnswerRepeatsItExactly()
    {
        Setup(MovieTitle(5, 550));
        _premium = true;
        Play(Movie(), "s1", complete: false, pos: 120_000);
        await Plan();
        _h.ThenThrow().Then(HttpStatusCode.Accepted, "{}", ("X-MP-Event-Processed", "false"));
        await Run();
        _now = T0.AddMinutes(5);
        Build(); // a restart
        await Run();
        _now = T0.AddMinutes(10);
        _h.Then(HttpStatusCode.Accepted, "{}", ("X-MP-Event-Processed", "true"));
        await Run();
        Assert.Equal(3, _h.Seen.Count);
        var (method, path, body, key) = Sent(0);
        Assert.Equal(("POST", "/v1/scrobble"), (method, path));
        Assert.Equal(("stop", false, 120_000L, "mp:5", "s1"), (body.GetProperty("action").GetString(), body.GetProperty("completed").GetBoolean(),
            body.GetProperty("positionMs").GetInt64(), body.GetProperty("target").GetProperty("movieRef").GetString(), body.GetProperty("sessionId").GetString()));
        Assert.True(_h.Seen.All(s => s.Body == _h.Seen[0].Body));
        Assert.True(Enumerable.Range(0, 3).All(i => Sent(i).Key == key));
        Assert.Equal(CompletionState.Processed, In(tx => Plays.Get(tx, A, "s1"))!.State);
    }

    [Fact]
    public async Task AnUnconfirmableScrobbleGoesByHistoryAndAnIncompleteStopIsNoWatch()
    {
        Setup();
        _premium = true;
        Play(Movie("m9", 900), "s1", complete: false, pos: 120_000);
        Play(Movie("m8", 800), "s2", complete: true);
        _h.Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}").Then(HttpStatusCode.OK, "{\"status\":\"pending\"}", ("Retry-After", "5"))
          .Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\"}}").Then(HttpStatusCode.OK, "{\"status\":\"pending\"}", ("Retry-After", "5"));
        await Plan();
        var plays = In(tx => new[] { Plays.Get(tx, A, "s1")!, Plays.Get(tx, A, "s2")! });
        Assert.All(plays, p => Assert.Equal(CompletionRoute.History, p.Route));
        Assert.DoesNotContain(In(tx => Actions.Open(tx, A, 10)), a => a.ItemId == "m9");
        Assert.Single(In(tx => Actions.Open(tx, A, 10)), a => a.ItemId == "m8");
        Assert.DoesNotContain(_h.Seen, s => s.Request.RequestUri!.AbsolutePath.StartsWith("/v1/sync/") || s.Request.RequestUri!.AbsolutePath == "/v1/scrobble");
    }

    [Fact]
    public async Task ExplicitPlayedIsDatedByLastPlayedDate()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData());
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, PlayCount = 1, LastPlayedDate = T0.AddDays(-2) });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal("2026-10-28T12:00:00.000Z", Sent(0).Body.GetProperty("items")[0].GetProperty("watched_at").GetString());
    }

    // r31 #3 and r32 #2: an acknowledged write is the MP side until covered, and a replayed final answer changes nothing.
    [Fact]
    public async Task RatingsGoWithIfCurrentFromTheAckAndReplaysChangeNothing()
    {
        Setup(MovieTitle(5, 550), MovieTitle(6, 660));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.Other, new ServerUserData { Rating = 7 }, Movie("m6", 660));
        // R1: the rating 8 and another movie's rating, frozen together.
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 5 }, Movie("m6", 660));
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"), Item(1, "deferred", "quota_exceeded")), ("Retry-After", "240"));
        await Run();
        Assert.Equal(7.0, Sent(0).Body.GetProperty("items")[0].GetProperty("if_current").GetProperty("rating").GetDouble());
        Assert.Equal((true, "8"), In(tx => FieldAcks.Get(tx, A, "mp:5", "rating")));
        // R2: the server changes to 9 before the replica shows 8: if_current is the acknowledged 8, never the stale 7.
        _now = T0.AddMinutes(1);
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 9 });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run(); // R2 is due; R1 waits for its Retry-After
        var r2 = _h.Seen.Count - 1;
        Assert.Equal(8.0, Sent(r2).Body.GetProperty("items")[0].GetProperty("if_current").GetProperty("rating").GetDouble());
        Assert.Equal((true, "9"), In(tx => FieldAcks.Get(tx, A, "mp:5", "rating")));
        var tick9 = In(tx => tx.Query("SELECT ack_tick FROM field_acks WHERE target = 'mp:5' AND field = 'rating'")[0].Long(0));
        // A restart, then R1's retry replays its ok for 8 beside the other item, now ok.
        Build();
        _now = T0.AddMinutes(5);
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"), Item(1, "ok")));
        await Run();
        Assert.Equal(Sent(0).Key, Sent(_h.Seen.Count - 1).Key);
        Assert.Equal((true, "9"), In(tx => FieldAcks.Get(tx, A, "mp:5", "rating")));
        Assert.Equal(tick9, In(tx => tx.Query("SELECT ack_tick FROM field_acks WHERE target = 'mp:5' AND field = 'rating'")[0].Long(0)));
        Assert.Equal(9.0, In(tx => Baselines.Get<double?>(tx, A, "item:m1", "rating")).Mp);
        // A third edit goes with if_current 9 and is accepted.
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 10 });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal(9.0, Sent(_h.Seen.Count - 1).Body.GetProperty("items")[0].GetProperty("if_current").GetProperty("rating").GetDouble());
    }

    [Fact]
    public async Task AStateChangedRefusalIsDecidedAgainOnlyFromACoveringReplica()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null}}"));
        Save(SaveReason.Other, new ServerUserData { IsFavorite = false });
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = true });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "conflict", "state_changed")));
        await Run();
        Assert.Equal("/v1/sync/favorites", Sent(0).Path);
        var requeued = Assert.Single(In(tx => Actions.Open(tx, A, 10)));
        Assert.Equal(ActionKinds.Favorite, requeued.Kind);
        await Plan(); // held: the replica has not covered the refusal
        Assert.Single(_h.Seen);
        // The replica catches up (a traversal started after the refusal) and shows MP's favorite was set meanwhile.
        using (var tx = _db.Begin())
        {
            Replica.BeginTraversal(tx, A);
            var body = Encoding.UTF8.GetBytes("{\"items\":[" + MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":true,\"rating\":null}}") + "],\"next_cursor\":\"c2\",\"caught_up\":true}");
            var seq = Feed.Receive(tx, A, null, "c2", true, body);
            Replica.Fold(tx, A, seq, FeedPageBody.Read(body)!);
            tx.Commit();
        }
        await Plan();
        Assert.Single(_h.Seen); // both sides now agree: nothing to send
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
    }

    // r32: a multi-episode play is Processed only when every covered episode's item is final and accepted.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMultiEpisodePlayTakesTheAggregateOfItsItems(bool oneRefused)
    {
        Setup("{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":20,\"media\":{\"type\":\"show\",\"ids\":{\"mp\":20,\"tmdb\":1399,\"imdb\":null,\"tvdb\":121361}},\"state\":{}}");
        In(tx =>
        {
            Identity.PutIndex(tx, 20, new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202), new MpEpisode(1, 3, new ProviderIds(tvdb: 9003), 203) }, "4", _now);
            return 0;
        });
        var file = new ServerItemView
        {
            ItemId = "e23", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9002), SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 2, NumberEnd = 3,
        };
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            _intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = "e23", PlaySessionId = "m", PositionMs = 2_400_000, DurationMs = 2_400_000, PlayedToCompletion = true,
                At = _now, Item = file, CoveredEpisodes = new ProviderIds?[] { new(tvdb: 9002), new(tvdb: 9003) },
            });
        }
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"), Item(1, "deferred", "quota_exceeded")), ("Retry-After", "60"));
        await Run();
        var items = Sent(0).Body.GetProperty("items");
        Assert.Equal(new[] { "tvdb:9002", "tvdb:9003" }, items.EnumerateArray().Select(i => i.GetProperty("episode_ref").GetString()));
        Assert.Equal(CompletionState.Attempted, In(tx => Plays.Get(tx, A, "m"))!.State);
        Build(); // a restart
        _now = T0.AddMinutes(2);
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"), oneRefused ? Item(1, "conflict", "skipped") : Item(1, "ok")));
        await Run();
        Assert.Equal(Sent(0).Key, Sent(1).Key);
        Assert.Equal(oneRefused ? CompletionState.Review : CompletionState.Processed, In(tx => Plays.Get(tx, A, "m"))!.State);
    }

    [Fact]
    public async Task TheReceiptExpiringWithOpenItemsGoesToReview()
    {
        Setup(MovieTitle(5, 550));
        Play(Movie(), "s1", complete: true);
        await Plan();
        _h.Then(HttpStatusCode.OK, "{\"items\":[" + Item(0, "unresolved", "episode_pending") + "],\"complete\":false}", ("Retry-After", "60"));
        await Run();
        _now = T0.AddDays(8);
        _h.Then((HttpStatusCode)409, "{\"error\":{\"code\":\"idempotency_key_expired\"}}");
        await Run();
        Assert.Equal(CompletionState.Reconciling, In(tx => Plays.Get(tx, A, "s1"))!.State);
        Assert.Equal(Outbox.Review, Assert.Single(In(tx => Outbox.ForReview(tx, "u1", 10))).State);
    }

    [Fact]
    public async Task UnplayedSendsTheReplicasExactExpectationOnlyWhenSwitchedOn()
    {
        var state = "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[" +
            "{\"id\":\"p:1\",\"type\":\"movie\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\"}," +
            "{\"id\":\"p:2\",\"type\":\"movie\",\"kind\":\"rewatch\",\"watched_at\":null}]}";
        Setup(MovieTitle(5, 550, state));
        Save(SaveReason.Other, new ServerUserData { Played = true });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        await Plan();
        Assert.Empty(_h.Seen);
        Assert.Empty(In(tx => Actions.Open(tx, A, 10))); // the switch is off: dropped
        _switches.UnwatchToMp = true;
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, LastPlayedDate = T0 });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        var (_, path, body, _) = Sent(0);
        Assert.Equal("/v1/sync/watched/remove", path);
        var expected = body.GetProperty("items")[0].GetProperty("expected");
        Assert.False(expected.GetProperty("claimed").GetBoolean());
        Assert.Equal(new[] { "p:1", "p:2" }, expected.GetProperty("plays").EnumerateArray().Select(x => x.GetProperty("id").GetString()));
        Assert.Equal(JsonValueKind.Null, expected.GetProperty("plays")[1].GetProperty("watched_at").ValueKind);
    }

    [Fact]
    public async Task NothingIsPlannedWhileBlockedAndAReleasedClaimStopsTheRun()
    {
        Setup(MovieTitle(5, 550));
        Play(Movie(), "s1", complete: true);
        _host.Gate = TraktGate.Blocked;
        await Plan();
        Assert.Single(In(tx => Actions.Open(tx, A, 10)));
        _host.Gate = TraktGate.Clear;
        await Plan();
        _h.Then(HttpStatusCode.Forbidden, "{\"error\":{\"code\":\"integration_released\"}}");
        await Assert.ThrowsAsync<IntegrationReleasedException>(() => Run());
        Assert.Equal(Outbox.Pending, Assert.Single(In(tx => Outbox.Due(tx, A, _link.Generation, _now, 10))).State);
    }

    // ---- r38 regressions --------------------------------------------------------------------------------------

    private const string ShowTitle = "{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":20,\"media\":{\"type\":\"show\",\"ids\":{\"mp\":20,\"tmdb\":1399,\"imdb\":null,\"tvdb\":121361}},\"state\":{}}";

    private static ServerItemView MultiFile() => new()
    {
        ItemId = "e23", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9002), SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 2, NumberEnd = 3,
    };

    private void PlayMulti(string session)
    {
        In(tx =>
        {
            Identity.PutIndex(tx, 20, new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202), new MpEpisode(1, 3, new ProviderIds(tvdb: 9003), 203) }, "4", _now);
            return 0;
        });
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            _intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = "e23", PlaySessionId = session, PositionMs = 2_400_000, DurationMs = 2_400_000, PlayedToCompletion = true,
                At = _now, Item = MultiFile(), CoveredEpisodes = new ProviderIds?[] { new(tvdb: 9002), new(tvdb: 9003) },
            });
        }
    }

    // #1: an unwatch followed by a newer completed play never removes that play.
    [Fact]
    public async Task ANewerPlayMakesAWaitingUnwatchObsolete()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:1\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\"}]}"));
        _switches.UnwatchToMp = true;
        Save(SaveReason.Other, new ServerUserData { Played = true });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        _now = T0.AddMinutes(1);
        Play(Movie(), "s1", complete: true); // watched again before any sync
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal(new[] { "/v1/sync/history" }, _h.Seen.Select(x => x.Request.RequestUri!.AbsolutePath));
        Assert.DoesNotContain(In(tx => Actions.Open(tx, A, 10)), a => a.Kind == ActionKinds.Unplayed);
    }

    // #1, the requeue path: a removal refused as state_changed is not recreated once a newer play exists.
    [Fact]
    public async Task ARefusedRemovalIsNotRecreatedAfterANewerPlay()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:1\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\"}]}"));
        _switches.UnwatchToMp = true;
        Save(SaveReason.Other, new ServerUserData { Played = true });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        await Plan(); // the removal is frozen
        _now = T0.AddMinutes(1);
        Play(Movie(), "s1", complete: true);
        await Plan(); // the completion is frozen beside it
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        // J1a #3: the frozen removal never ran and is obsolete: retired before it is sent, never recreated.
        Assert.Equal(new[] { "/v1/sync/history" }, _h.Seen.Select(x => x.Request.RequestUri!.AbsolutePath));
        Assert.DoesNotContain(In(tx => Actions.Open(tx, A, 10)), a => a.Kind == ActionKinds.Unplayed);
    }

    // #2: a stop of a session that began under account A never becomes account B's completion.
    [Fact]
    public void AStopAfterARelinkToAnotherAccountRecordsNothing()
    {
        Setup(MovieTitle(5, 550));
        _intake.OnPlayback(new PlaybackEvent { Kind = PlaybackEventKind.Started, UserId = "u1", ItemId = "m1", PlaySessionId = "s1", At = _now, Item = Movie() });
        using (var tx = _db.Begin())
        {
            LinkTransition.Apply(tx, "u1", new ConnectionRecord { State = ConnectionState.Linked, Account = 78 }, _now);
            tx.Commit();
        }
        _intake.OnPlayback(new PlaybackEvent
        {
            Kind = PlaybackEventKind.Stopped, UserId = "u1", ItemId = "m1", PlaySessionId = "s1", PositionMs = 2_400_000, DurationMs = 2_400_000,
            PlayedToCompletion = true, At = _now, Item = Movie(),
        });
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM actions WHERE account = 78")[0].Long(0)));
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM plays WHERE account = 78")[0].Long(0)));
    }

    // #3: P-6 at the actual send: a request frozen before Trakt was connected is not sent while it blocks.
    [Fact]
    public async Task AFrozenRequestWaitsWhileTraktBlocks()
    {
        Setup(MovieTitle(5, 550));
        Play(Movie(), "s1", complete: true);
        await Plan();
        _host.Gate = TraktGate.Blocked;
        var next = await Run();
        Assert.Empty(_h.Seen);
        Assert.Equal(_now + OutboxRunner.BlockedWait, next);
        Assert.Single(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
    }

    // #4: two server copies of one title are one target: only the newest favorite goes.
    [Fact]
    public async Task CopiesOfOneTitleAreOneTarget()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null}}"));
        Save(SaveReason.Other, new ServerUserData { IsFavorite = false });
        Save(SaveReason.Other, new ServerUserData { IsFavorite = false }, Movie("m1b"));
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = true });
        _now = T0.AddMinutes(1);
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = true }, Movie("m1b"));
        _now = T0.AddMinutes(2);
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = false });
        await Plan();
        Assert.Empty(_h.Seen); // the newest (not a favorite) equals MP's value: nothing to write
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
    }

    // #4: a rating refused as state_changed is not requeued beside a newer edit of the same target.
    [Fact]
    public async Task ARefusalNeverResurrectsAnOlderEdit()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        await Plan(); // 8 is frozen
        _now = T0.AddMinutes(1);
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 9 });
        await Plan(); // 9 waits: one write per target in flight
        Assert.Single(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
        _h.Then(HttpStatusCode.OK, Items(Item(0, "conflict", "state_changed")));
        await Run();
        var open = In(tx => Actions.Open(tx, A, 10));
        Assert.Equal(9.0, JsonDocument.Parse(Assert.Single(open).Payload).RootElement.GetProperty("value").GetDouble());
    }

    // #5: the first comparison is kept: both sides changed before any acknowledged write -> MP wins.
    [Fact]
    public async Task TheFirstComparisonSurvivesARefusal()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "conflict", "state_changed")));
        await Run();
        // The replica catches up after the refusal: MP had changed to 6 meanwhile.
        using (var tx = _db.Begin())
        {
            Replica.BeginTraversal(tx, A);
            var body = Encoding.UTF8.GetBytes("{\"items\":[" + MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":6}}") + "],\"next_cursor\":\"c2\",\"caught_up\":true}");
            var seq = Feed.Receive(tx, A, null, "c2", true, body);
            Replica.Fold(tx, A, seq, FeedPageBody.Read(body)!);
            tx.Commit();
        }
        await Plan();
        Assert.Single(_h.Seen); // MP wins: 8 is not written over 6
        Assert.Contains(In(tx => Conflicts.Open(tx, A, 10)), c => c.Kind == "discarded_server_change");
    }

    // #6: a file's actions beyond the 500-action window still go in its one request.
    [Fact]
    public async Task TheWindowNeverSplitsAFile()
    {
        Setup(ShowTitle);
        In(tx =>
        {
            for (var i = 0; i < 499; i++)
            {
                Actions.Record(tx, A, ActionKinds.Played, "x" + i, _now, "{\"v\":1,\"type\":\"movie\",\"ids\":{},\"at\":null}", PlayedProvenance.Explicit, _now);
            }
            return 0;
        });
        _now = T0.AddSeconds(1);
        PlayMulti("m");
        await Plan();
        await Plan();
        var req = In(tx => Outbox.PendingOf(tx, A, _link.Generation));
        var body = JsonDocument.Parse(Assert.Single(req).Request.Body).RootElement;
        Assert.Equal(2, body.GetProperty("items").GetArrayLength());
    }

    // #7: an expired file is reconciled episode by episode.
    [Fact]
    public async Task AnExpiredFileIsReconciledPerEpisode()
    {
        Setup(ShowTitle);
        PlayMulti("m");
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"), Item(1, "deferred", "quota_exceeded")), ("Retry-After", "60"));
        await Run();
        _now = T0.AddDays(8);
        _h.Then((HttpStatusCode)409, "{\"error\":{\"code\":\"idempotency_key_expired\"}}");
        await Run();
        Assert.Equal(CompletionState.Reconciling, In(tx => Plays.Get(tx, A, "m"))!.State);
        // A covering replica shows episode 1's play only.
        using (var tx = _db.Begin())
        {
            Replica.BeginTraversal(tx, A);
            var state = "{\"history\":[{\"id\":\"p:7\",\"kind\":\"watch\",\"watched_at\":\"2026-10-30T12:00:00Z\",\"episode\":{\"season\":1,\"number\":2,\"ids\":{\"mp\":202}}}]}";
            var body = Encoding.UTF8.GetBytes("{\"items\":[" + ShowTitle.Replace("\"state\":{}", "\"state\":" + state) + "],\"next_cursor\":\"c2\",\"caught_up\":true}");
            var seq = Feed.Receive(tx, A, null, "c2", true, body);
            Replica.Fold(tx, A, seq, FeedPageBody.Read(body)!);
            tx.Commit();
        }
        await Run();
        Assert.Equal(CompletionState.Review, In(tx => Plays.Get(tx, A, "m"))!.State);
    }

    // #8: the expectation carries the feed's instants exactly.
    [Fact]
    public async Task RemovalExpectationsKeepFullPrecision()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:1\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00.123456Z\"}]}"));
        _switches.UnwatchToMp = true;
        Save(SaveReason.Other, new ServerUserData { Played = true });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal("2026-10-01T20:00:00.123456Z", Sent(0).Body.GetProperty("items")[0].GetProperty("expected").GetProperty("plays")[0].GetProperty("watched_at").GetString());
    }

    // #9: a request the day's items cannot cover is not "due now".
    [Fact]
    public async Task QuotaWaitsReturnTheirEffectiveTime()
    {
        Setup(MovieTitle(5, 550), MovieTitle(6, 660));
        Play(Movie(), "s1", complete: true);
        _now = T0.AddHours(3);
        Play(Movie("m6", 660), "s2", complete: true);
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")), ("X-Items-Remaining", "0"));
        var next = await Run();
        Assert.Single(_h.Seen); // the second request waits for the next UTC day
        Assert.Equal(new DateTimeOffset(2026, 10, 31, 0, 0, 0, TimeSpan.Zero), next);
    }

    // ---- r39 regressions --------------------------------------------------------------------------------------

    // #1: a watch through ANOTHER copy of the same title, observed after copy A's unwatch, blocks the removal's
    // recreation, whatever date that watch carries.
    [Fact]
    public async Task AWatchThroughAnotherCopyBlocksTheRemoval()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:1\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\"}]}"));
        _switches.UnwatchToMp = true;
        Save(SaveReason.Other, new ServerUserData { Played = true });
        Save(SaveReason.Other, new ServerUserData(), Movie("m1b"));
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        await Plan(); // A's removal is frozen
        _now = T0.AddMinutes(1);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, LastPlayedDate = T0.AddYears(-2) }, Movie("m1b"));
        await Plan(); // B's (older-dated) watch is frozen
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        // J1a #3: B's watch is mapped to the same canonical target after A's unwatch: A's never-sent removal is retired.
        Assert.Equal(new[] { "/v1/sync/history" }, _h.Seen.Select(x => x.Request.RequestUri!.AbsolutePath));
        Assert.DoesNotContain(In(tx => Actions.Open(tx, A, 10)), a => a.Kind == ActionKinds.Unplayed);
    }

    // #2: two copies matched to one episode through different provider ids are ONE target.
    [Fact]
    public async Task OneEpisodeThroughTvdbAndTmdbIsOneTarget()
    {
        Setup(ShowTitle.Replace("\"state\":{}", "\"state\":{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null}}"));
        In(tx =>
        {
            Identity.PutIndex(tx, 20, new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002, tmdb: 8002), 202) }, "4", _now);
            return 0;
        });
        var x = new ServerItemView { ItemId = "ex", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9002), SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 2 };
        var y = new ServerItemView { ItemId = "ey", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tmdb: 8002), SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 2 };
        Save(SaveReason.Other, new ServerUserData(), x);
        Save(SaveReason.Other, new ServerUserData(), y);
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 }, x);
        await Plan();
        _now = T0.AddMinutes(1);
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 9 }, y);
        await Plan(); // waits: the same episode's rating is in flight
        var pending = In(tx => Outbox.PendingOf(tx, A, _link.Generation));
        Assert.Equal("tvdb:9002", JsonDocument.Parse(Assert.Single(pending).Request.Body).RootElement.GetProperty("items")[0].GetProperty("episode_ref").GetString());
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        // The acknowledgement is the canonical episode's: the next write of either copy compares with it.
        Assert.Equal((true, "8"), In(tx => FieldAcks.Get(tx, A, "mp:20/ep:202", "rating")));
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        var second = Sent(1).Body.GetProperty("items")[0];
        Assert.Equal(("tmdb:8002", 8.0), (second.GetProperty("episode_ref").GetString(), second.GetProperty("if_current").GetProperty("rating").GetDouble()));
    }

    // #3: an incomplete scrobble stop is no watch: the waiting unwatch still goes.
    [Fact]
    public async Task AnIncompleteStopLeavesTheUnwatch()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:1\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\"}]}"));
        _switches.UnwatchToMp = true;
        _premium = true;
        Save(SaveReason.Other, new ServerUserData { Played = true });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        _now = T0.AddMinutes(1);
        Play(Movie(), "s1", complete: false, pos: 120_000); // 5%
        await Plan();
        _h.Then(HttpStatusCode.Accepted, "{}", ("X-MP-Event-Processed", "true")).Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal(new[] { "/v1/sync/watched/remove", "/v1/scrobble" }.OrderBy(v => v), _h.Seen.Select(v => v.Request.RequestUri!.AbsolutePath).OrderBy(v => v));
    }

    // #4: a backlog of writes the day's balance cannot cover never starves one it can.
    [Fact]
    public async Task ASmallWriteIsNotStarvedByABacklog()
    {
        Setup(MovieTitle(5, 550));
        Play(Movie(), "warm", complete: true);
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")), ("X-Items-Remaining", "2"));
        await Run();
        In(tx =>
        {
            for (var i = 0; i < 21; i++)
            {
                var id = Actions.Record(tx, A, ActionKinds.Played, "b" + i, _now, "{\"v\":1,\"type\":\"movie\",\"ids\":{}}", PlayedProvenance.Explicit, _now);
                Actions.Map(tx, A, id, "mp:5", null, 1, _now);
                var cost = i < 20 ? 4L : 1L;
                Actions.Freeze(tx, A, _link.Generation, "v1/sync/history", FrozenRequest.Freeze("POST", "v1/sync/history", Encoding.UTF8.GetBytes("{\"items\":[" + i + "]}"), _link.Generation, _now),
                    cost, new[] { id }, _now, new[] { cost });
            }
            return 0;
        });
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal("{\"items\":[20]}", _h.Seen[^1].Body);
        Assert.Equal(2, _h.Seen.Count);
    }

    // ---- r45 regressions --------------------------------------------------------------------------------------

    /// <summary>A caught-up page of a traversal begun now, stored and folded by the real follower (export fences included).</summary>
    private void Fold(string titleJson)
    {
        using (var tx = _db.Begin())
        {
            Replica.BeginTraversal(tx, A);
            var body = Encoding.UTF8.GetBytes("{\"items\":[" + titleJson + "],\"next_cursor\":\"cx\",\"caught_up\":true}");
            Feed.Receive(tx, A, null, "cx", true, body);
            tx.Commit();
        }
        _feed.FoldStored();
    }

    /// <summary>C4b's application of MP's value, as its own save's callback and the pair it records.</summary>
    private void ApplyAsC4b(double rating)
    {
        _intake.OnUserData(new UserDataSaved
        {
            UserId = "u1", ItemId = "m1", Reason = SaveReason.UpdateUserData, Data = new ServerUserData { Rating = rating }, At = _now, Item = Movie(), OwnSave = true,
        });
        In(tx => Baselines.Put(tx, A, "item:m1", ActionKinds.Rating, new FieldBaseline<double?>(rating, rating), "mp:5"));
    }

    // #1: an export stops being "ours" once authoritative MP state showed another value: MP's restored 8 then wins.
    [Fact]
    public async Task AnInterveningMpEditInvalidatesTheExport()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run(); // exported 8
        _now = T0.AddMinutes(1);
        Fold(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":6}}")); // MP changed to 6, covered
        ApplyAsC4b(6);
        Build(); // a restart
        _now = T0.AddMinutes(2);
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 9 });
        Fold(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":8}}")); // MP independently back to 8
        await Plan();
        Assert.Single(_h.Seen); // MP's 8 wins: 9 is not written
        Assert.Empty(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
        Assert.Contains(In(tx => Conflicts.Open(tx, A, 10)), c => c.Kind == "discarded_server_change");
    }

    // #1, the counterpart: an export still valid (no intervening MP state) lets the newer local change win.
    [Fact]
    public async Task OurOwnExportComingBackLetsANewerLocalChangeWin()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.Other, new ServerUserData { Rating = 7 }, Movie("m1b"));
        In(tx =>
        {
            Baselines.Put(tx, A, "item:m1", ActionKinds.Rating, new FieldBaseline<double?>(7, 7), "mp:5");
            Baselines.Put(tx, A, "item:m1b", ActionKinds.Rating, new FieldBaseline<double?>(7, 7), "mp:5");
            return 0;
        });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        await Plan(); // A's 8 frozen
        _now = T0.AddMinutes(1);
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 9 }, Movie("m1b"));
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run(); // A's 8 acknowledged
        await Plan(); // B: pair (7,7), MP 8 (our export of an older observation), server 9 -> 9 goes
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        var item = Sent(1).Body.GetProperty("items")[0];
        Assert.Equal((9.0, 8.0), (item.GetProperty("rating").GetDouble(), item.GetProperty("if_current").GetProperty("rating").GetDouble()));
    }

    // #2: a thumbs-up restoring the frozen numeric value is another observation: the lost proposal is never requeued.
    [Fact]
    public async Task AThumbsUpNeverRevivesALostNumericProposal()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 10 });
        await Plan();
        _h.Then(HttpStatusCode.OK, "{\"items\":[" + Item(0, "deferred", "quota_exceeded") + "],\"complete\":false}", ("Retry-After", "60"));
        await Run(); // 10 frozen and deferred
        _now = T0.AddMinutes(1);
        Fold(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":6}}"));
        ApplyAsC4b(6);
        Save(SaveReason.UpdateUserRating, new ServerUserData { Rating = 10, Likes = true }); // thumbs-up stores 10
        Build(); // a restart
        _now = T0.AddMinutes(2);
        _h.Then(HttpStatusCode.OK, Items(Item(0, "conflict", "state_changed")));
        await Run();
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
        await Plan();
        Assert.Equal(2, _h.Seen.Count); // nothing more is written
    }

    // ---- r46 regressions --------------------------------------------------------------------------------------

    // #1: a traversal begun before the export delivers MP's 6; a later EMPTY covering traversal makes that 6 authoritative.
    [Fact]
    public async Task AnEmptyCoveringTraversalInvalidatesAnObsoleteExport()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        await Plan();
        In(tx => Replica.BeginTraversal(tx, A)); // T1 begins before the acknowledgement
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run(); // exported 8
        using (var tx = _db.Begin())
        {
            var body = Encoding.UTF8.GetBytes("{\"items\":[" + MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":6}}") + "],\"next_cursor\":\"t1\",\"caught_up\":true}");
            Feed.Receive(tx, A, null, "t1", true, body);
            tx.Commit();
        }
        _feed.FoldStored(); // T1's page: begun before the ack, invalidates nothing
        Assert.True(In(tx => TargetExports.Get(tx, A, "mp:5", ActionKinds.Rating)).Known);
        using (var tx = _db.Begin())
        {
            Replica.BeginTraversal(tx, A); // T2 begins after the acknowledgement
            Feed.Receive(tx, A, null, "t2", true, Encoding.UTF8.GetBytes("{\"items\":[],\"next_cursor\":\"t2\",\"caught_up\":true}"));
            tx.Commit();
        }
        _feed.FoldStored(); // empty and caught up: the assembled replica's 6 is authoritative
        Assert.False(In(tx => TargetExports.Get(tx, A, "mp:5", ActionKinds.Rating)).Known);
        ApplyAsC4b(6);
        Build(); // a restart
        _now = T0.AddMinutes(2);
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 9 });
        Fold(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":8}}"));
        await Plan();
        Assert.Single(_h.Seen); // MP's restored 8 wins
        Assert.Empty(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
    }

    // #2: a thumbs operation storing an equal rating is a new observation; a favorite toggle is not one of the rating.
    [Fact]
    public void AThumbsUpReobservesAnEqualRatingAFavoriteToggleDoesNot()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Rating = 7 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 10 });
        var numeric = In(tx => ObservedFields.TickOf(tx, "u1", "m1", "rating"));
        Save(SaveReason.UpdateUserRating, new ServerUserData { Rating = 10, IsFavorite = true }); // a favorite toggle
        Assert.Equal(numeric, In(tx => ObservedFields.TickOf(tx, "u1", "m1", "rating")));
        Save(SaveReason.UpdateUserRating, new ServerUserData { Rating = 10, IsFavorite = true, Likes = true }); // thumbs-up, rating already 10
        Assert.NotEqual(numeric, In(tx => ObservedFields.TickOf(tx, "u1", "m1", "rating")));
        Assert.Equal(PlayedProvenance.NonExportable, In(tx => ObservedFields.Get(tx, "u1", "m1", "rating")).Provenance);
    }

    // ---- r101 #1: a switched-off service is a pause, never a refusal ------------------------------------------------

    private const string NoEndpoint = "{\"error\":{\"code\":\"not_found\",\"message\":\"no such endpoint\"}}";

    private static HttpResponseMessage Answer(HttpStatusCode status, string json, params (string, string)[] headers)
    {
        var r = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        foreach (var (k, v) in headers)
        {
            r.Headers.TryAddWithoutValidation(k, v);
        }
        return r;
    }

    [Fact]
    public async Task ASwitchedOffServiceHoldsItsWorkAndItGoesUnchangedWhenBack()
    {
        Setup(MovieTitle(5, 550), MovieTitle(6, 551));
        Play(Movie(), "s1", complete: true); // Free: a history write
        _premium = true;
        _now = T0.AddMinutes(1);
        Play(Movie("m2", 551), "s2", complete: true); // Premium: a scrobble stop
        await Plan();
        // Pass 1: the write's answer is lost (its outcome unknown); the switch goes off before the stop is sent.
        _h.Then(r => r.RequestUri!.AbsolutePath == "/v1/sync/history" ? throw new HttpRequestException("connection reset") : Answer(HttpStatusCode.NotFound, NoEndpoint))
          .Then(r => r.RequestUri!.AbsolutePath == "/v1/sync/history" ? throw new HttpRequestException("connection reset") : Answer(HttpStatusCode.NotFound, NoEndpoint));
        await Run();
        // Pass 2: both retries meet the missing endpoints.
        _now = T0.AddHours(1);
        _h.Then(HttpStatusCode.NotFound, NoEndpoint).Then(HttpStatusCode.NotFound, NoEndpoint);
        await Run();
        Assert.Equal(4, _h.Seen.Count);
        var pending = In(tx => Outbox.PendingOf(tx, A, _link.Generation));
        Assert.Equal(2, pending.Count);
        Assert.True(pending.Single(e => e.Kind != "scrobble").Unknown); // the lost answer's doubt survives the 404s
        Assert.False(pending.Single(e => e.Kind == "scrobble").Unknown);
        Assert.All(new[] { "s1", "s2" }, s => Assert.NotEqual(CompletionState.Review, In(tx => Plays.Get(tx, A, s))!.State));
        // Pass 3: the capabilities say writes are off: nothing is sent, and the next look is the capability check.
        _now = T0.AddHours(3);
        var recheck = _now.AddMinutes(5);
        Assert.Equal(recheck, await Run(new ServiceAvailability(writes: false, scrobble: false, recheck)));
        Assert.Equal(4, _h.Seen.Count);
        // Pass 4: back on: both go with the bodies and keys of their first attempts.
        _now = T0.AddHours(4);
        _h.Then(r => r.RequestUri!.AbsolutePath == "/v1/sync/history" ? Answer(HttpStatusCode.OK, Items(Item(0, "ok")))
                : Answer(HttpStatusCode.Accepted, "{}", ("X-MP-Event-Processed", "true")))
          .Then(r => r.RequestUri!.AbsolutePath == "/v1/sync/history" ? Answer(HttpStatusCode.OK, Items(Item(0, "ok")))
                : Answer(HttpStatusCode.Accepted, "{}", ("X-MP-Event-Processed", "true")));
        await Run(new ServiceAvailability(writes: true, scrobble: true, _now.AddHours(1)));
        Assert.Equal(6, _h.Seen.Count);
        foreach (var path in new[] { "/v1/sync/history", "/v1/scrobble" })
        {
            var sent = Enumerable.Range(0, 6).Select(Sent).Where(x => x.Path == path).ToList();
            Assert.Equal(3, sent.Count);
            Assert.Single(sent.Select(x => x.Key).Distinct());
            Assert.Single(Enumerable.Range(0, 6).Where(i => Sent(i).Path == path).Select(i => _h.Seen[i].Body).Distinct());
        }
        Assert.Empty(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
        Assert.All(new[] { "s1", "s2" }, s => Assert.Equal(CompletionState.Processed, In(tx => Plays.Get(tx, A, s))!.State));
    }

    [Fact]
    public async Task HeldStopsNeverTakeTheRunsSlotsAndWaitForTheCapabilityCheck()
    {
        Setup(MovieTitle(5, 550), MovieTitle(6, 551));
        _premium = true;
        for (var i = 0; i < 25; i++)
        {
            _now = T0.AddMinutes(11 * i); // beyond the API's dedupe interval: 25 plays
            Play(Movie(), "s" + i, complete: true);
        }
        _premium = false;
        _now = T0.AddMinutes(11 * 25);
        Play(Movie("m2", 551), "h1", complete: true);
        await Plan();
        Assert.Equal(25, In(tx => Outbox.PendingOf(tx, A, _link.Generation)).Count(e => e.Kind == "scrobble"));
        var recheck = _now.AddMinutes(5);
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        var next = await Run(new ServiceAvailability(writes: true, scrobble: false, recheck));
        Assert.Equal(new[] { "/v1/sync/history" }, Enumerable.Range(0, _h.Seen.Count).Select(i => Sent(i).Path));
        Assert.Equal(recheck, next);
        Assert.Equal(25, In(tx => Outbox.PendingOf(tx, A, _link.Generation)).Count(e => e.Kind == "scrobble"));
    }

    // ---- r102: a stop keeps intake's watch verdict whatever timing the wire can carry --------------------------------

    /// <summary>The API's rules for a stop (scrobble_api.go validateScrobbleEventShape + scrobbleStopCompleted).</summary>
    private static (bool Valid, bool Watch) Backend(JsonElement b)
    {
        var hasPos = b.TryGetProperty("positionMs", out var p);
        var hasDur = b.TryGetProperty("durationMs", out var d);
        var valid = hasPos == hasDur && (!hasPos || (d.GetInt64() > 0 && d.GetInt64() <= 86_400_000 && p.GetInt64() >= 0 && p.GetInt64() <= d.GetInt64()));
        if (b.TryGetProperty("progress", out var pr) && (pr.GetDouble() < 0 || pr.GetDouble() > 100))
        {
            valid = false;
        }
        var watch = b.TryGetProperty("completed", out var c) && c.GetBoolean()
            || (hasPos && hasDur && (double)p.GetInt64() / d.GetInt64() >= 0.9)
            || (b.TryGetProperty("progress", out var q) && q.GetDouble() / 100 >= 0.9);
        return (valid, watch);
    }

    [Theory]
    [InlineData(90_000_000L, 85_500_000L, true)]  // over 24 h, 95%
    [InlineData(90_000_000L, 76_500_000L, false)] // over 24 h, 85%
    [InlineData(90_000_000L, 80_999_700L, false)] // over 24 h, 89.9997%: never rounded up to 90
    [InlineData(5_400_000L, 5_130_000L, true)]    // 95%
    [InlineData(5_400_000L, 4_590_000L, false)]   // 85%
    [InlineData(5_400_000L, 4_860_000L, true)]    // exactly 90%
    [InlineData(5_400_000L, 5_401_000L, true)]    // a position a little past the runtime
    public async Task AStopAssertsIntakesWatchVerdictWhateverTheTimingCarries(long duration, long position, bool watch)
    {
        Setup(MovieTitle(5, 550));
        _premium = true;
        Play(Movie(), "s1", complete: false, pos: position, duration: duration);
        await Plan();
        _h.Then(HttpStatusCode.Accepted, "{}", ("X-MP-Event-Processed", "true"));
        await Run();
        var body = Sent(0).Body;
        Assert.Equal("/v1/scrobble", Sent(0).Path);
        var action = In(tx => Actions.Get(tx, A, Plays.Get(tx, A, "s1")!.ActionId!))!;
        Assert.Equal(watch, action.Watch);
        Assert.Equal(action.Watch, body.GetProperty("completed").GetBoolean());
        Assert.Equal((true, watch), Backend(body));
        Assert.Equal(duration <= 86_400_000, body.TryGetProperty("durationMs", out _));
        Assert.Equal(duration > 86_400_000, body.TryGetProperty("progress", out _));
    }

    [Fact]
    public async Task AStopWithoutADurationCarriesItsCompletionAndNoTiming()
    {
        Setup(MovieTitle(5, 550));
        _premium = true;
        Play(Movie(), "s1", complete: true, pos: 0, duration: null);
        await Plan();
        _h.Then(HttpStatusCode.Accepted, "{}", ("X-MP-Event-Processed", "true"));
        await Run();
        var body = Sent(0).Body;
        Assert.True(body.GetProperty("completed").GetBoolean());
        Assert.False(body.TryGetProperty("positionMs", out _));
        Assert.False(body.TryGetProperty("durationMs", out _));
        Assert.Equal((true, true), Backend(body));
    }
}
