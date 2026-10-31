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

/// <summary>C4 step 7 (r31 #2): live events go only under their play's own link, route and confirmed target.</summary>
public class LiveScrobblerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope A = new("u1", 77);
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly GateHost _host = new();
    private readonly LinkGate _gate = new();
    private ISqlDatabase _db = null!;
    private Intake _intake = null!;
    private LiveScrobbler _live = null!;
    private DateTimeOffset _now = T0;
    private bool _premium = true;

    public void Dispose() => _f.Dispose();

    private void Setup()
    {
        _db = _f.Open();
        Link(77);
        using (var tx = _db.Begin())
        {
            Replica.StartBootstrap(tx, A);
            Replica.BeginTraversal(tx, A);
            var body = Encoding.UTF8.GetBytes("{\"items\":[{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550,\"imdb\":null,\"tvdb\":null}},\"state\":{}}],\"next_cursor\":\"c\",\"caught_up\":true}");
            var seq = Feed.Receive(tx, A, null, "c", true, body);
            Replica.Fold(tx, A, seq, FeedPageBody.Read(body)!);
            tx.Commit();
        }
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        var tokens = new TokenCoordinator(new SqlConnectionStore(_db, "u1"), transport, "c", "https://developer-api.example", () => _now);
        var sender = new BoundSender("u1", tokens, transport);
        var pacer = new Pacer(() => _now, () => 0.5);
        _intake = new Intake(_db, _host, _ => _premium);
        _live = new LiveScrobbler(_db, A, sender, new IdentityResolver(_db, A, sender, pacer, () => _now), pacer, _host, "jellyfin-test", () => _now);
    }

    private void Link(long account)
    {
        using var tx = _db.Begin();
        LinkTransition.Apply(tx, "u1", new ConnectionRecord
        {
            State = ConnectionState.Linked, Account = account, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0.AddDays(30),
            Scope = "library:read library:write scrobble:write", Username = "someone",
        }, T0);
        tx.Commit();
    }

    private static ServerItemView Movie() => new() { ItemId = "m1", Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: 550) };

    private PlaybackEvent Event(PlaybackEventKind kind, string session, long pos, ServerItemView? item = null) => new()
    {
        Kind = kind, UserId = "u1", ItemId = (item ?? Movie()).ItemId, PlaySessionId = session, PositionMs = pos, DurationMs = 2_400_000, At = _now, Item = item ?? Movie(),
    };

    /// <summary>The host fires an event: intake journals the start, the live scrobbler queues it.</summary>
    private void Fire(PlaybackEvent e)
    {
        _intake.OnPlayback(e);
        _live.Enqueue(e);
    }

    private async Task<int> Drain()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _live.DrainAsync(hold, CancellationToken.None);
    }

    private string Action(int i) => JsonDocument.Parse(_h.Seen[i].Body).RootElement.GetProperty("action").GetString()!;

    [Fact]
    public async Task StartAndThrottledProgressGoWithTheConfirmedTarget()
    {
        Setup();
        Fire(Event(PlaybackEventKind.Started, "s1", 0));
        _now = T0.AddSeconds(5);
        Fire(Event(PlaybackEventKind.Progress, "s1", 5_000));
        _now = T0.AddSeconds(10);
        Fire(Event(PlaybackEventKind.Progress, "s1", 10_000));
        _now = T0.AddSeconds(25);
        Fire(Event(PlaybackEventKind.Progress, "s1", 25_000));
        Fire(Event(PlaybackEventKind.Paused, "s1", 25_000));
        for (var i = 0; i < 4; i++)
        {
            _h.Then(HttpStatusCode.Accepted, "{}");
        }
        Assert.Equal(4, await Drain());
        Assert.Equal(new[] { "start", "progress", "progress", "pause" }, Enumerable.Range(0, 4).Select(Action));
        var body = JsonDocument.Parse(_h.Seen[1].Body).RootElement;
        Assert.Equal(("mp:5", 5_000L, "s1"), (body.GetProperty("target").GetProperty("movieRef").GetString(), body.GetProperty("positionMs").GetInt64(),
            body.GetProperty("sessionId").GetString()));
        Assert.Equal(25_000, JsonDocument.Parse(_h.Seen[2].Body).RootElement.GetProperty("positionMs").GetInt64()); // 10 s was within 15 s of 5 s
    }

    // r101 #2: a live event carries timing the API accepts: absolute within 24 h (the position clamped into the runtime),
    // a percentage beyond it, nothing without a positive duration.
    [Fact]
    public async Task LiveTimingIsAlwaysAShapeTheApiAccepts()
    {
        Setup();
        Fire(Event(PlaybackEventKind.Started, "s1", 0));
        _now = T0.AddSeconds(20);
        var e = Event(PlaybackEventKind.Progress, "s1", 85_500_000);
        e.DurationMs = 90_000_000; // runtime metadata over 24 h
        Fire(e);
        _now = T0.AddSeconds(40);
        var past = Event(PlaybackEventKind.Progress, "s1", 2_401_000); // a little past the runtime
        Fire(past);
        _now = T0.AddSeconds(60);
        var none = Event(PlaybackEventKind.Progress, "s1", 60_000);
        none.DurationMs = null;
        Fire(none);
        _now = T0.AddSeconds(80);
        var shy = Event(PlaybackEventKind.Progress, "s1", 80_999_700); // 89.9997% of an over-24 h runtime
        shy.DurationMs = 90_000_000;
        Fire(shy);
        for (var i = 0; i < 5; i++)
        {
            _h.Then(HttpStatusCode.Accepted, "{}");
        }
        Assert.Equal(5, await Drain());
        JsonElement Body(int i) => JsonDocument.Parse(_h.Seen[i].Body).RootElement;
        Assert.Equal((0L, 2_400_000L), (Body(0).GetProperty("positionMs").GetInt64(), Body(0).GetProperty("durationMs").GetInt64()));
        Assert.False(Body(1).TryGetProperty("positionMs", out _));
        Assert.False(Body(1).TryGetProperty("durationMs", out _));
        Assert.Equal(95.0, Body(1).GetProperty("progress").GetDouble());
        Assert.Equal((2_400_000L, 2_400_000L), (Body(2).GetProperty("positionMs").GetInt64(), Body(2).GetProperty("durationMs").GetInt64()));
        Assert.False(Body(3).TryGetProperty("positionMs", out _) || Body(3).TryGetProperty("durationMs", out _) || Body(3).TryGetProperty("progress", out _));
        Assert.Equal(89.999, Body(4).GetProperty("progress").GetDouble()); // below the API's 90%, as the play is
    }

    [Fact]
    public async Task AQueuedEventIsDroppedAfterARelinkToAnotherAccount()
    {
        Setup();
        Fire(Event(PlaybackEventKind.Started, "s1", 0));
        Link(78);
        Assert.Equal(0, await Drain());
        Assert.Empty(_h.Seen);
    }

    [Fact]
    public async Task ASameAccountRelinkEndsThePlaysLiveTraffic()
    {
        Setup();
        Fire(Event(PlaybackEventKind.Started, "s1", 0));
        _h.Then(HttpStatusCode.Accepted, "{}");
        Assert.Equal(1, await Drain());
        Link(77); // a new device code for the same account: generation + 1
        _now = T0.AddSeconds(30);
        Fire(Event(PlaybackEventKind.Progress, "s1", 30_000));
        Assert.Equal(0, await Drain());
        Assert.Single(_h.Seen);
    }

    [Fact]
    public async Task FreeMultiEpisodeAndBlockedPlaysSendNothing()
    {
        Setup();
        _premium = false;
        Fire(Event(PlaybackEventKind.Started, "free", 0));
        _premium = true; // an upgrade mid-play does not change the route
        _now = T0.AddSeconds(30);
        Fire(Event(PlaybackEventKind.Progress, "free", 30_000));
        var multi = new ServerItemView
        {
            ItemId = "e23", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9002), SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 2, NumberEnd = 3,
        };
        Fire(Event(PlaybackEventKind.Started, "multi", 0, multi));
        Assert.Equal(0, await Drain());
        _host.Gate = TraktGate.Blocked;
        Fire(Event(PlaybackEventKind.Started, "blocked", 0));
        Assert.Equal(0, await Drain());
        Assert.Empty(_h.Seen);
    }

    [Fact]
    public async Task APremiumRefusalSilencesThePlay()
    {
        Setup();
        Fire(Event(PlaybackEventKind.Started, "s1", 0));
        _h.Then(HttpStatusCode.Forbidden, "{\"error\":{\"code\":\"premium_required\"}}");
        Assert.Equal(0, await Drain());
        _now = T0.AddSeconds(30);
        Fire(Event(PlaybackEventKind.Progress, "s1", 30_000));
        Assert.Equal(0, await Drain());
        Assert.Single(_h.Seen);
    }
}
