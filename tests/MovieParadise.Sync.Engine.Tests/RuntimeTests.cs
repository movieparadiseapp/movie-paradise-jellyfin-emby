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

/// <summary>Answers by method and path, safely from concurrent loops; records what it saw.</summary>
internal sealed class RouteHandler : HttpMessageHandler
{
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _routes = new();
    public readonly List<string> Seen = new();
    public readonly List<string> Tokens = new();

    public RouteHandler On(string methodAndPath, HttpStatusCode status, string body)
    {
        lock (_routes) _routes[methodAndPath] = (status, body);
        return this;
    }

    public int Count(string methodAndPath) { lock (Seen) return Seen.Count(s => s == methodAndPath); }

    /// <summary>How many requests carried this bearer token (one user's link).</summary>
    public int With(string token) { lock (Seen) return Tokens.Count(t => t == "Bearer " + token); }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var key = request.Method.Method + " " + request.RequestUri!.AbsolutePath;
        lock (Seen)
        {
            Seen.Add(key);
            Tokens.Add(request.Headers.Authorization?.ToString() ?? "");
        }
        (HttpStatusCode Status, string Body) answer;
        lock (_routes)
        {
            answer = _routes.TryGetValue(key, out var a) ? a : (HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\"}}");
        }
        return Task.FromResult(new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, "application/json") });
    }
}

/// <summary>Phase J1b: one runtime per server user, startup owners, wakes, pause.</summary>
public class RuntimeTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly JournalFixture _f = new();
    private readonly RouteHandler _h = new();
    private readonly GateHost _host = new();
    private readonly ISqlDatabase _db;
    private SyncRuntime _rt = null!;

    public RuntimeTests()
    {
        _db = _f.Open();
    }

    public void Dispose()
    {
        _rt?.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        _f.Dispose();
    }

    private void Build()
    {
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        _rt = new SyncRuntime(_db, _host, transport, () => new LinkOptions { ClientId = "c", InstallationId = "srv-1", Label = "Den" }, HostProfile.Jellyfin,
            "jellyfin-srv-1", now: () => T0, delay: (_, _) => Task.CompletedTask) { Debounce = TimeSpan.Zero };
    }

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++)
        {
            await Task.Delay(10);
        }
        Assert.True(done());
    }

    private void Connection(string user, ConnectionState state) => In(tx =>
    {
        LinkTransition.Apply(tx, user, new ConnectionRecord
        {
            State = state, Account = 77, Family = 5, AccessToken = "acc", RefreshToken = "ref", AccessExpiresAt = T0.AddMinutes(15), Scope = "library:read",
            Username = "someone",
        }, T0);
        return 0;
    });

    private void Paused(string user) => In(tx =>
    {
        UserSettingsRows.Put(tx, user, "{\"sync_enabled\":false}", T0);
        return 0;
    });

    // Startup looks after a stored connection (its baseline), an approved first link (published), and an obligation (worked).
    [Fact]
    public async Task StartupLooksAfterEveryOwner()
    {
        Connection("a", ConnectionState.Linked);
        Paused("a");
        In(tx =>
        {
            var id = LinkAttempts.Begin(tx, "b", T0);
            return LinkAttempts.Approve(tx, id, new ConnectionRecord { Account = 124, Family = 9, AccessToken = "acc-b", RefreshToken = "ref-b", AccessExpiresAt = T0.AddMinutes(15), Username = "b" }, T0);
        });
        In(tx =>
        {
            ReleaseObligations.Add(tx, "c", 3, "acc-c", "ref-c", "unlinked", T0);
            return 0;
        });
        _h.On("PUT /v1/integrations/media-server", HttpStatusCode.OK, "{}")
          .On("DELETE /v1/integrations/media-server", HttpStatusCode.NoContent, "")
          .On("POST /oauth/revoke", HttpStatusCode.OK, "{}");
        Build();
        _rt.Start();
        await Until(() => In(tx => BaselineState.Done(tx, "a")));
        await Until(() => In(tx => SqlConnectionStore.Load(tx, "b"))?.State == ConnectionState.Linked);
        await Until(() => In(tx => ReleaseObligations.Of(tx, "c")).Count == 0);
        Assert.Equal(0, _h.With("acc")); // a is paused: no pass sent anything with its link
    }

    // A refresh persisted as in flight whose answer was never stored: the restart makes it a relink.
    [Fact]
    public async Task ARestartWithARefreshInFlightNeedsARelink()
    {
        Connection("a", ConnectionState.RefreshInFlight);
        Build();
        _rt.Start();
        await Until(() => In(tx => SqlConnectionStore.Load(tx, "a"))!.State == ConnectionState.NeedsRelink);
        Assert.Equal(LinkState.NeedsRelink, _rt.Status("a").State);
    }

    // One UserSync per user for the process's life: wakes run passes on the same instance (its queue and pacing survive).
    [Fact]
    public async Task WakesKeepOneRuntimePerUser()
    {
        Connection("a", ConnectionState.Linked);
        Paused("a");
        Build();
        _rt.Start();
        await Until(() => _rt.PassesOf("a") >= 1);
        var sync = _rt.SyncOf("a");
        _rt.Wake("a");
        await Until(() => _rt.PassesOf("a") >= 2);
        _rt.Wake("a");
        await Until(() => _rt.PassesOf("a") >= 3);
        Assert.Same(sync, _rt.SyncOf("a"));
    }

    // A paused user still has its release obligations worked; resuming wakes a pass at once.
    [Fact]
    public async Task APausedUserStillReleasesAndResumesOnASave()
    {
        Connection("a", ConnectionState.Linked);
        Paused("a");
        In(tx =>
        {
            ReleaseObligations.Add(tx, "a", 3, "acc-old", "ref-old", "replaced", T0);
            return 0;
        });
        _h.On("DELETE /v1/integrations/media-server", HttpStatusCode.NoContent, "").On("POST /oauth/revoke", HttpStatusCode.OK, "{}");
        Build();
        _rt.Start();
        await Until(() => In(tx => ReleaseObligations.Of(tx, "a")).Count == 0);
        Assert.Equal(0, _h.With("acc")); // paused: the old family was released, nothing sent with the current link
        await _rt.SaveSettingsAsync("a", new UserSettings(), CancellationToken.None);
        await Until(() => _h.Count("GET /v1/capabilities") >= 1);
        Assert.True(_rt.Status("a").Settings.SyncEnabled);
    }

    // ---- r60 regressions ------------------------------------------------------------------------------------------

    // #3: concurrent first wakes start one loop: one baseline enumeration, however many wakes race.
    [Fact]
    public async Task ConcurrentFirstWakesStartOneLoop()
    {
        Build();
        _rt.Start(); // nobody to look after yet
        Connection("y", ConnectionState.Linked);
        Paused("y");
        _host.OnPage = _ => Thread.Sleep(50); // a slow enumeration widens any race
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _rt.Wake("y"))));
        await Until(() => In(tx => BaselineState.Done(tx, "y")));
        await Task.Delay(200);
        Assert.Equal(1, _host.Pages);
    }

    // #2: a real pass over a frozen removal: the switches are a snapshot, never a transaction inside the runner's.
    [Fact]
    public async Task APassOverAFrozenRemovalReadsSettingsWithoutATransaction()
    {
        Connection("u1", ConnectionState.Linked);
        In(tx =>
        {
            BaselineState.MarkDone(tx, "u1", T0);
            UserSettingsRows.Put(tx, "u1", "{\"unwatch_to_mp\":true}", T0);
            var a = new Scope("u1", 77);
            Replica.StartBootstrap(tx, a);
            Replica.BeginTraversal(tx, a);
            var body = Encoding.UTF8.GetBytes("{\"items\":[{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550,\"imdb\":null,\"tvdb\":null}},"
                + "\"state\":{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:1\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\"}]}}],\"next_cursor\":\"c\",\"caught_up\":true}");
            var seq = Feed.Receive(tx, a, null, "c", true, body);
            Replica.Fold(tx, a, seq, FeedPageBody.Read(body)!);
            return 0;
        });
        var m1 = new ServerItemView { ItemId = "m1", Kind = ServerItemKind.Movie, Ids = new Core.ProviderIds(tmdb: 550), UserData = new ServerUserData() };
        _host.Items["m1"] = m1;
        _h.On("GET /v1/capabilities", HttpStatusCode.OK, "{}")
          .On("GET /v1/sync/changes", HttpStatusCode.OK, "{\"items\":[],\"next_cursor\":\"c2\",\"caught_up\":true}")
          .On("POST /v1/sync/watched/remove", HttpStatusCode.OK, "{\"items\":[{\"index\":0,\"status\":\"ok\"}],\"complete\":true,\"dry_run\":false}");
        Build();
        _rt.Intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1", Reason = SaveReason.Other, Data = new ServerUserData { Played = true }, At = T0, Item = m1 });
        _rt.Intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1", Reason = SaveReason.TogglePlayed, Data = new ServerUserData(), At = T0, Item = m1 });
        _rt.Start();
        await Until(() => _h.Count("POST /v1/sync/watched/remove") == 1);
        await Until(() => _rt.Status("u1").LastPassOutcome != null);
        Assert.Equal("ok", _rt.Status("u1").LastPassOutcome);
    }

    // ---- r64 regressions ------------------------------------------------------------------------------------------

    // A stop that cannot be tied to a play is reported for review (journaled for the account), never journaled as a watch.
    [Fact]
    public void AnUnidentifiedStopIsReported()
    {
        Connection("u1", ConnectionState.Linked);
        Build();
        _rt.ReportUnidentifiedPlay("u1", new ServerItemView { ItemId = "m1", Kind = ServerItemKind.Movie });
        Assert.Equal("unidentified_play", Assert.Single(In(tx => Conflicts.Open(tx, new Scope("u1", 77), 10))).Kind);
        Assert.Equal(1, _rt.Status("u1").ReviewItems);
        Assert.Empty(In(tx => Actions.Open(tx, new Scope("u1", 77), 10)));
    }
}
