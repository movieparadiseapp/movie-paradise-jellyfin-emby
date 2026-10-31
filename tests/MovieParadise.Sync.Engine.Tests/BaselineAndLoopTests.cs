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

/// <summary>P-3 at the link (the baseline pass, bringing earlier watches in) and one whole pass of a user's sync.</summary>
public class BaselineAndLoopTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope A = new("u1", 77);
    private readonly JournalFixture _f = new();
    private readonly GateHost _host = new();
    private ISqlDatabase _db = null!;

    public void Dispose() => _f.Dispose();

    private void Setup()
    {
        _db = _f.Open();
        using var tx = _db.Begin();
        LinkTransition.Apply(tx, "u1", new ConnectionRecord
        {
            State = ConnectionState.Linked, Account = 77, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0.AddDays(30),
            Scope = "library:read library:write scrobble:write", Username = "someone",
        }, T0);
        tx.Commit();
    }

    private static ServerItemView Movie(string id, long tmdb, ServerUserData? data) =>
        new() { ItemId = id, Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: tmdb), UserData = data };

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    [Fact]
    public async Task TheBaselineObservesEverythingAndClassifiesPlayedItems()
    {
        Setup();
        _host.Library.AddRange(new[]
        {
            Movie("m1", 1, new ServerUserData { Played = true, PlayCount = 3, LastPlayedDate = T0.AddYears(-1), IsFavorite = true, Rating = 8 }),
            Movie("m2", 2, new ServerUserData()),
            Movie("m3", 3, new ServerUserData { Played = true }),
        });
        await BaselinePass.RunAsync(_host, _db, "u1", () => T0, CancellationToken.None);
        Assert.True(In(tx => BaselineState.Done(tx, "u1")));
        Assert.Equal(PlayedProvenance.Baseline, In(tx => ItemClassification.Get(tx, "u1", "m1")));
        Assert.Null(In(tx => ItemClassification.Get(tx, "u1", "m2")));
        Assert.Equal("8", In(tx => ObservedFields.Get(tx, "u1", "m1", "rating")).Value);

        var intake = new Intake(_db, _host, _ => false);
        // A change after the link is a change: the first edit of a baseline-observed field exports.
        intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1", Reason = SaveReason.UpdateUserData, Data = new ServerUserData { Played = true, IsFavorite = true, Rating = 9 }, At = T0, Item = Movie("m1", 1, null) });
        // An item the engine never observed (J1a #4): its fields are initialized as they are, never inferred to have changed
        // (the hosts observe new items as they arrive, so this happens only for one nothing reported).
        intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m4", Reason = SaveReason.UpdateUserRating, Data = new ServerUserData { IsFavorite = true }, At = T0, Item = Movie("m4", 4, null) });
        var open = In(tx => Actions.Open(tx, A, 10));
        Assert.Equal(new[] { (ActionKinds.Rating, "m1") }, open.Select(a => (a.Kind, a.ItemId)));
        Assert.Equal("1", In(tx => ObservedFields.Get(tx, "u1", "m4", "favorite")).Value);
        Assert.Equal("8", JsonDocument.Parse(open[0].Payload).RootElement.GetProperty("previous").GetString());

        // Bring my earlier watches: one play per baseline item, dated its last played date (undated when none).
        Assert.Equal(2, BaselinePass.BringEarlierWatches(_db, A, T0));
        var brought = In(tx => Actions.Open(tx, A, 10)).Where(a => a.Kind == ActionKinds.Played).ToList();
        Assert.Equal(new[] { "m1", "m3" }, brought.Select(a => a.ItemId));
        Assert.All(brought, a => Assert.Equal(PlayedProvenance.BroughtIn, a.Provenance));
        Assert.Equal(T0.AddYears(-1), JsonDocument.Parse(brought[0].Payload).RootElement.GetProperty("at").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(brought[1].Payload).RootElement.GetProperty("at").ValueKind);
        Assert.Equal(0, BaselinePass.BringEarlierWatches(_db, A, T0)); // once
    }

    [Fact]
    public async Task OnePassFollowsTheFeedThenSendsWhatIsDue()
    {
        Setup();
        var h = new FakeHandler()
            .Then(HttpStatusCode.OK, "{\"features\":{},\"scrobble\":{\"available\":true,\"allowed\":false}}")
            .Then(HttpStatusCode.OK, "{\"items\":[{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550,\"imdb\":null,\"tvdb\":null}},\"state\":{}}],\"next_cursor\":\"c1\",\"caught_up\":true}")
            .Then(HttpStatusCode.OK, "{\"items\":[{\"index\":0,\"status\":\"ok\"}],\"complete\":true}");
        var transport = new PlatformTransport(new HttpClient(h), new Uri("https://developer-api.example/"), "test/1.0");
        var sync = new UserSync(_db, "u1", transport, "c", "https://developer-api.example", _host, new LinkGate(), "jellyfin-test", () => new SyncSwitches(), () => T0);
        var intake = new Intake(_db, _host, _ => sync.ScrobbleAllowed);
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = "m1", PlaySessionId = "s1", PositionMs = 2_390_000, DurationMs = 2_400_000, PlayedToCompletion = true,
                At = T0, Item = Movie("m1", 550, null),
            });
        }
        var next = await sync.RunOnceAsync(CancellationToken.None);
        Assert.Equal(new[] { "GET /v1/capabilities", "GET /v1/sync/changes?limit=100", "POST /v1/sync/history" },
            h.Seen.Select(s => s.Request.Method + " " + s.Request.RequestUri!.PathAndQuery));
        Assert.Equal(CompletionState.Processed, In(tx => Plays.Get(tx, A, "s1"))!.State);
        Assert.NotNull(next);
        Assert.True(next >= T0.AddMinutes(5) && next <= T0.AddMinutes(5).AddSeconds(30));
        // Not linked: nothing runs.
        using (var tx = _db.Begin())
        {
            tx.Execute("UPDATE connections SET state = 'NeedsRelink'");
            tx.Commit();
        }
        Assert.Null(await sync.RunOnceAsync(CancellationToken.None));
        Assert.Equal(3, h.Seen.Count);
    }

    // r101 #1 + r103: while the API has writes switched off, the pass holds the watch, reads the capabilities again every
    // few minutes, and a failed read never makes the next look overdue (no one-second passes); writes back on: it goes.
    [Fact]
    public async Task ASwitchedOffWriteServicePausesThePassAndAFailedRecheckNeverSpins()
    {
        Setup();
        var now = T0;
        string? caps = "{\"features\":{},\"writes\":{\"available\":false,\"allowed\":false},\"scrobble\":{\"available\":false,\"allowed\":false}}";
        var fed = false;
        HttpResponseMessage Respond(HttpRequestMessage r)
        {
            var (status, json) = r.RequestUri!.AbsolutePath switch
            {
                "/v1/capabilities" => caps == null ? (HttpStatusCode.InternalServerError, "boom") : (HttpStatusCode.OK, caps),
                "/v1/sync/changes" => (HttpStatusCode.OK, fed
                    ? "{\"items\":[],\"next_cursor\":\"c1\",\"caught_up\":true}"
                    : "{\"items\":[{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550,\"imdb\":null,\"tvdb\":null}},\"state\":{}}],\"next_cursor\":\"c1\",\"caught_up\":true}"),
                "/v1/sync/history" => (HttpStatusCode.OK, "{\"items\":[{\"index\":0,\"status\":\"ok\"}],\"complete\":true}"),
                _ => throw new InvalidOperationException("unexpected " + r.RequestUri),
            };
            if (r.RequestUri.AbsolutePath == "/v1/sync/changes")
            {
                fed = true;
            }
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
        var h = new FakeHandler();
        for (var i = 0; i < 40; i++)
        {
            h.Then(Respond);
        }
        var transport = new PlatformTransport(new HttpClient(h), new Uri("https://developer-api.example/"), "test/1.0");
        var sync = new UserSync(_db, "u1", transport, "c", "https://developer-api.example", _host, new LinkGate(), "jellyfin-test", () => new SyncSwitches(), () => now);
        var intake = new Intake(_db, _host, _ => sync.ScrobbleAllowed);
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = "m1", PlaySessionId = "s1", PositionMs = 2_390_000, DurationMs = 2_400_000, PlayedToCompletion = true,
                At = T0, Item = Movie("m1", 550, null),
            });
        }
        string[] Posts() => h.Seen.Where(x => x.Request.Method == HttpMethod.Post).Select(x => x.Request.RequestUri!.AbsolutePath).ToArray();

        var next = await sync.RunOnceAsync(CancellationToken.None);
        Assert.Empty(Posts()); // writes are off: the watch waits
        Assert.Equal(CompletionState.Attempted, In(tx => Plays.Get(tx, A, "s1"))!.State); // frozen into its request, not sent
        Assert.True(next >= T0.AddMinutes(1) && next <= T0.AddMinutes(5), $"next {next}");

        // The next read fails (a 500): still nothing sent, and the next look is in the future, not the overdue old check.
        now = T0.AddMinutes(30);
        caps = null;
        next = await sync.RunOnceAsync(CancellationToken.None);
        Assert.Empty(Posts());
        Assert.True(next >= now.AddMinutes(1), $"next {next}, now {now}");

        // Writes are back: the watch goes.
        now = T0.AddMinutes(40);
        caps = "{\"features\":{},\"writes\":{\"available\":true,\"allowed\":true},\"scrobble\":{\"available\":true,\"allowed\":false}}";
        await sync.RunOnceAsync(CancellationToken.None);
        Assert.Equal(new[] { "/v1/sync/history" }, Posts());
        Assert.Equal(CompletionState.Processed, In(tx => Plays.Get(tx, A, "s1"))!.State);
    }

    // r104 #2: a live event seen while the API has scrobbling off never goes later, even when the next pass finds it back.
    [Fact]
    public async Task LiveEventsSeenWhileScrobblingIsOffNeverGoLater()
    {
        Setup();
        var now = T0;
        var on = "{\"features\":{},\"writes\":{\"available\":true,\"allowed\":true},\"scrobble\":{\"available\":true,\"allowed\":true}}";
        var caps = on;
        var fed = false;
        HttpResponseMessage Respond(HttpRequestMessage r)
        {
            var (status, json) = r.RequestUri!.AbsolutePath switch
            {
                "/v1/capabilities" => (HttpStatusCode.OK, caps),
                "/v1/sync/changes" => (HttpStatusCode.OK, fed
                    ? "{\"items\":[],\"next_cursor\":\"c1\",\"caught_up\":true}"
                    : "{\"items\":[{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550,\"imdb\":null,\"tvdb\":null}},\"state\":{}}],\"next_cursor\":\"c1\",\"caught_up\":true}"),
                "/v1/scrobble" => (HttpStatusCode.Accepted, "{}"),
                _ => throw new InvalidOperationException("unexpected " + r.RequestUri),
            };
            if (r.RequestUri.AbsolutePath == "/v1/sync/changes")
            {
                fed = true;
            }
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
        var h = new FakeHandler();
        for (var i = 0; i < 40; i++)
        {
            h.Then(Respond);
        }
        var transport = new PlatformTransport(new HttpClient(h), new Uri("https://developer-api.example/"), "test/1.0");
        var sync = new UserSync(_db, "u1", transport, "c", "https://developer-api.example", _host, new LinkGate(), "jellyfin-test", () => new SyncSwitches(), () => now);
        var intake = new Intake(_db, _host, _ => sync.ScrobbleAllowed);
        PlaybackEvent Event(PlaybackEventKind kind, long pos) => new()
        {
            Kind = kind, UserId = "u1", ItemId = "m1", PlaySessionId = "s1", PositionMs = pos, DurationMs = 7_200_000, At = now, Item = Movie("m1", 550, null),
        };
        void Fire(PlaybackEvent e)
        {
            intake.OnPlayback(e);
            sync.Live(e);
        }
        string[] Live() => h.Seen.Where(x => x.Request.RequestUri!.AbsolutePath == "/v1/scrobble")
            .Select(x => JsonDocument.Parse(x.Body).RootElement.GetProperty("action").GetString()!).ToArray();

        await sync.RunOnceAsync(CancellationToken.None); // capabilities (Premium, all on) and the replica
        now = T0.AddSeconds(1);
        Fire(Event(PlaybackEventKind.Started, 0));
        now = T0.AddSeconds(2);
        await sync.RunOnceAsync(CancellationToken.None);
        Assert.Equal(new[] { "start" }, Live());

        now = T0.AddMinutes(61); // the hourly capability read: scrobbling is off
        caps = "{\"features\":{},\"writes\":{\"available\":true,\"allowed\":true},\"scrobble\":{\"available\":false,\"allowed\":false}}";
        await sync.RunOnceAsync(CancellationToken.None);
        now = T0.AddMinutes(62);
        Fire(Event(PlaybackEventKind.Progress, 3_000_000)); // seen during the pause

        now = T0.AddMinutes(68); // the next read (every 5 minutes while off): back on
        caps = on;
        await sync.RunOnceAsync(CancellationToken.None);
        Assert.Equal(new[] { "start" }, Live());
        now = T0.AddMinutes(69);
        Fire(Event(PlaybackEventKind.Progress, 3_400_000)); // live again after it
        now = T0.AddMinutes(70);
        await sync.RunOnceAsync(CancellationToken.None);
        Assert.Equal(new[] { "start", "progress" }, Live());
    }
}
