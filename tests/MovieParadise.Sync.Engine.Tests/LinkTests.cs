using System.Net;
using System.Net.Http;
using System.Text.Json;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

/// <summary>Phase J1b: durable link attempts, the claim, publication, unlink and release obligations.</summary>
public class LinkTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly GateHost _host = new();
    private readonly LinkGate _gate = new();
    private readonly List<string> _wakes = new();
    private readonly List<bool> _wokenWhileWorked = new();
    private string? _watched;
    private readonly LinkOptions _opts = new() { ClientId = "jf-client", InstallationId = "srv-1", Label = "Living room" };
    private ISqlDatabase _db = null!;
    private LinkService _links = null!;
    private DateTimeOffset _now = T0;

    public LinkTests()
    {
        _db = _f.Open();
        Build();
    }

    public void Dispose() => _f.Dispose();

    /// <summary>A new service over the same journal (a restart).</summary>
    private void Build()
    {
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        _links = new LinkService(_db, transport, _gate, _host, () => _opts, u =>
        {
            lock (_wakes)
            {
                _wakes.Add(u);
                _wokenWhileWorked.Add(_watched != null && _links.IsWorking(_watched));
            }
        }, () => _now, (_, _) => Task.CompletedTask);
    }

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private string[] Paths() { lock (_h.Seen) return _h.Seen.Select(x => x.Request.Method.Method + " " + x.Request.RequestUri!.AbsolutePath).ToArray(); }

    private const string DeviceStart = "{\"device_code\":\"dc1\",\"user_code\":\"ABCD-EFGH\",\"verification_uri\":\"https://movieparadise.app/oauth/device\",\"expires_in\":600,\"interval\":5}";
    private const string Pending = "{\"error\":\"authorization_pending\"}";

    private static string Tokens(string n) => $"{{\"access_token\":\"acc-{n}\",\"expires_in\":900,\"refresh_token\":\"ref-{n}\",\"scope\":\"library:read library:write scrobble:write\"}}";

    private static string Me(long id, long family) => $"{{\"id\":{id},\"username\":\"person{id}\",\"credential\":{{\"id\":{family},\"scopes\":[\"library:read\"]}}}}";

    private void Connected(long account, long family, string access = "old-acc", string refresh = "old-ref") => In(tx =>
    {
        LinkTransition.Apply(tx, "u1", new ConnectionRecord
        {
            State = ConnectionState.Linked, Account = account, Family = family, AccessToken = access, RefreshToken = refresh, AccessExpiresAt = T0.AddMinutes(15),
            Scope = "library:read library:write", Username = "before",
        }, T0);
        return 0;
    });

    /// <summary>An attempt as a restart finds it: approved (tokens + account persisted), or claimed.</summary>
    private string Attempt(string phase, long account, long family)
    {
        return In(tx =>
        {
            var id = LinkAttempts.Begin(tx, "u1", T0);
            LinkAttempts.Approve(tx, id, new ConnectionRecord
            {
                Account = account, Family = family, AccessToken = "acc-new", RefreshToken = "ref-new", AccessExpiresAt = T0.AddMinutes(15), Scope = "library:read",
                Username = "person" + account,
            }, T0);
            if (phase == LinkAttempts.Claimed)
            {
                LinkAttempts.Move(tx, id, LinkAttempts.Approved, LinkAttempts.Claimed, T0);
            }
            return id;
        });
    }

    private IReadOnlyList<ReleaseObligation> Obligations() => In(tx => ReleaseObligations.Of(tx, "u1"));

    [Fact]
    public async Task AnApprovedCodeClaimsAndPublishes()
    {
        _h.Then(HttpStatusCode.OK, DeviceStart)
          .Then(HttpStatusCode.BadRequest, Pending)
          .Then(HttpStatusCode.OK, Tokens("1"))
          .Then(HttpStatusCode.OK, Me(124, 9))
          .Then(HttpStatusCode.OK, "{\"provider\":\"jellyfin\"}");
        var start = await _links.StartAsync("u1", CancellationToken.None);
        Assert.Equal(("ABCD-EFGH", "https://movieparadise.app/oauth/device"), (start.UserCode, start.VerificationUri));
        await _links.PollOf("u1");
        Assert.Equal(new[] { "POST /oauth/device_authorization", "POST /oauth/token", "POST /oauth/token", "GET /v1/me", "PUT /v1/integrations/media-server" }, Paths());
        var claim = JsonDocument.Parse(_h.Seen[4].Body).RootElement;
        Assert.Equal(("srv-1", "Living room"), (claim.GetProperty("installation_id").GetString(), claim.GetProperty("label").GetString()));
        Assert.Equal("Bearer acc-1", _h.Seen[4].Request.Headers.Authorization!.ToString());
        var conn = In(tx => SqlConnectionStore.Load(tx, "u1"))!;
        Assert.Equal((ConnectionState.Linked, 124L, 9L, "acc-1", "person124"), (conn.State, conn.Account, conn.Family, conn.AccessToken, conn.Username));
        var attempt = In(tx => LinkAttempts.Latest(tx, "u1"))!;
        Assert.Equal(LinkAttempts.Done, attempt.Phase);
        Assert.False(attempt.HoldsTokens);
        Assert.Contains("u1", _wakes);
        Assert.Null(_links.PendingFor("u1"));
    }

    [Fact]
    public async Task ALostClaimAnswerIsRetried()
    {
        _h.Then(HttpStatusCode.OK, DeviceStart).Then(HttpStatusCode.OK, Tokens("1")).Then(HttpStatusCode.OK, Me(124, 9))
          .Then(HttpStatusCode.BadGateway, "").Then(HttpStatusCode.OK, "{}");
        await _links.StartAsync("u1", CancellationToken.None);
        await _links.PollOf("u1");
        Assert.Equal(2, Paths().Count(p => p == "PUT /v1/integrations/media-server"));
        Assert.Equal(ConnectionState.Linked, In(tx => SqlConnectionStore.Load(tx, "u1"))!.State);
    }

    [Fact]
    public async Task AWebhookConflictFailsAndReleasesTheTokens()
    {
        _h.Then(HttpStatusCode.OK, DeviceStart).Then(HttpStatusCode.OK, Tokens("1")).Then(HttpStatusCode.OK, Me(124, 9))
          .Then(HttpStatusCode.Conflict, "{\"error\":{\"code\":\"integration_conflict\",\"message\":\"webhook\"}}");
        await _links.StartAsync("u1", CancellationToken.None);
        await _links.PollOf("u1");
        Assert.Null(In(tx => SqlConnectionStore.Load(tx, "u1")));
        var attempt = In(tx => LinkAttempts.Latest(tx, "u1"))!;
        Assert.Equal((LinkAttempts.Failed, "webhook_connected", false), (attempt.Phase, attempt.Failure, attempt.HoldsTokens));
        var o = Assert.Single(Obligations());
        Assert.Equal(("acc-1", "ref-1", 9L), (o.AccessToken, o.RefreshToken, o.Family!.Value));
        _h.Then(HttpStatusCode.NoContent, "").Then(HttpStatusCode.OK, "{}");
        await _links.WorkReleasesAsync("u1", CancellationToken.None);
        Assert.Empty(Obligations());
        Assert.Equal(new[] { "DELETE /v1/integrations/media-server", "POST /oauth/revoke" }, Paths().Skip(4));
        Assert.Contains("token=ref-1", _h.Seen[^1].Body);
    }

    // A restart finds an approved attempt: it claims and publishes, for a first link and for a relink to another account.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestartAfterApprovalClaimsAndPublishes(bool relink)
    {
        if (relink)
        {
            Connected(77, 5);
        }
        Attempt(LinkAttempts.Approved, 124, 9);
        Build();
        _h.Then(HttpStatusCode.OK, "{}");
        await _links.RecoverAsync("u1", CancellationToken.None);
        Assert.Equal(new[] { "PUT /v1/integrations/media-server" }, Paths());
        var conn = In(tx => SqlConnectionStore.Load(tx, "u1"))!;
        Assert.Equal((124L, 9L, "acc-new"), (conn.Account, conn.Family, conn.AccessToken));
        if (relink)
        {
            var o = Assert.Single(Obligations());
            Assert.Equal(("old-acc", "replaced"), (o.AccessToken, o.Reason)); // the old family is released, never lost
        }
        else
        {
            Assert.Empty(Obligations());
        }
    }

    // A restart finds a claimed attempt: it publishes without asking again.
    [Fact]
    public async Task ARestartAfterTheClaimPublishes()
    {
        Attempt(LinkAttempts.Claimed, 124, 9);
        Build();
        await _links.RecoverAsync("u1", CancellationToken.None);
        Assert.Empty(Paths());
        Assert.Equal(ConnectionState.Linked, In(tx => SqlConnectionStore.Load(tx, "u1"))!.State);
        Assert.Equal(LinkAttempts.Done, In(tx => LinkAttempts.Latest(tx, "u1"))!.Phase);
    }

    // A restart finds a polling attempt whose code died with the process: failed, nothing minted.
    [Fact]
    public async Task ARestartWhilePollingFailsTheAttempt()
    {
        In(tx => LinkAttempts.Begin(tx, "u1", T0));
        Build();
        await _links.RecoverAsync("u1", CancellationToken.None);
        Assert.Equal((LinkAttempts.Failed, "restarted"), In(tx => LinkAttempts.Latest(tx, "u1")) is var a ? (a!.Phase, a.Failure) : default);
    }

    // A new start, or an unlink, while the first attempt's claim answer is out: the first never publishes; its tokens are released once.
    [Theory]
    [InlineData("start")]
    [InlineData("unlink")]
    public async Task AnAttemptReplacedWhileItsClaimIsOutNeverPublishes(string by)
    {
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Then(HttpStatusCode.OK, DeviceStart).Then(HttpStatusCode.OK, Tokens("1")).Then(HttpStatusCode.OK, Me(124, 9))
          .ThenAfter(arrived, release.Task, HttpStatusCode.OK, "{}");
        if (by == "start")
        {
            _h.Then(HttpStatusCode.OK, DeviceStart.Replace("dc1", "dc2").Replace("ABCD-EFGH", "WXYZ-2345"))
              .Then(HttpStatusCode.BadRequest, "{\"error\":\"access_denied\"}");
        }
        await _links.StartAsync("u1", CancellationToken.None);
        var first = _links.PollOf("u1");
        await arrived.Task;
        if (by == "start")
        {
            await _links.StartAsync("u1", CancellationToken.None);
        }
        else
        {
            await _links.UnlinkAsync("u1", CancellationToken.None);
        }
        release.SetResult(true);
        await first;
        await _links.PollOf("u1");
        Assert.Null(In(tx => SqlConnectionStore.Load(tx, "u1")));
        var o = Assert.Single(Obligations());
        Assert.Equal("acc-1", o.AccessToken);
    }

    [Fact]
    public async Task UnlinkIsLocalAtOnceAndReleasesTheFamily()
    {
        Connected(77, 5);
        await _links.UnlinkAsync("u1", CancellationToken.None);
        var conn = In(tx => SqlConnectionStore.Load(tx, "u1"))!;
        Assert.Equal((ConnectionState.Unlinked, ""), (conn.State, conn.RefreshToken));
        Assert.Equal(("old-acc", "unlinked"), Assert.Single(Obligations()) is var o ? (o.AccessToken, o.Reason) : default);
        // The access token died (401): the claim counts as released once the refresh token is revoked.
        _h.Then(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"invalid_token\"}}").Then(HttpStatusCode.OK, "{}");
        Assert.Null(await _links.WorkReleasesAsync("u1", CancellationToken.None));
        Assert.Empty(Obligations());
    }

    [Fact]
    public async Task AnObligationIsKeptUntilBothStepsAreConfirmed()
    {
        Connected(77, 5);
        await _links.UnlinkAsync("u1", CancellationToken.None);
        _h.Then(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\"}}");
        var next = await _links.WorkReleasesAsync("u1", CancellationToken.None);
        Assert.NotNull(next);
        Assert.False(Assert.Single(Obligations()).ClaimReleased);
        _now = next!.Value;
        _h.Then(HttpStatusCode.NoContent, "").Then(HttpStatusCode.BadGateway, "");
        next = await _links.WorkReleasesAsync("u1", CancellationToken.None);
        Assert.True(Assert.Single(Obligations()).ClaimReleased);
        _now = next!.Value;
        _h.Then(HttpStatusCode.OK, "{}");
        await _links.WorkReleasesAsync("u1", CancellationToken.None);
        Assert.Empty(Obligations());
        Assert.Equal(new[] { "DELETE /v1/integrations/media-server", "DELETE /v1/integrations/media-server", "POST /oauth/revoke", "POST /oauth/revoke" }, Paths());
    }

    // A relink of the SAME account keeps pending applications for normal recovery (r53 #2); another account's are resolved.
    [Theory]
    [InlineData(77L, true)]
    [InlineData(124L, false)]
    public async Task OnlyAnAccountChangeResolvesPendingApplications(long newAccount, bool kept)
    {
        Connected(77, 5);
        In(tx => PendingApplications.Add(tx, new Scope("u1", 77), "m1", "rating", "7", "8", T0, "item:m1", "8", "mp:5"));
        Attempt(LinkAttempts.Claimed, newAccount, 9);
        _host.Items["m1"] = null;
        Build();
        await _links.RecoverAsync("u1", CancellationToken.None);
        Assert.Equal(kept, In(tx => PendingApplications.Older(tx, new Scope("u1", 77), DateTimeOffset.MaxValue)).Count == 1);
        Assert.Equal(newAccount, In(tx => SqlConnectionStore.Load(tx, "u1"))!.Account);
    }

    // ---- r60 regressions ------------------------------------------------------------------------------------------

    // #1: unlink, then a link to another account: the old account's pending application is still read back.
    [Fact]
    public async Task UnlinkThenAnotherAccountResolvesTheOldApplications()
    {
        Connected(77, 5);
        In(tx => PendingApplications.Add(tx, new Scope("u1", 77), "m1", "rating", "7", "8", T0, "item:m1", "8", "mp:5"));
        await _links.UnlinkAsync("u1", CancellationToken.None);
        _host.Items["m1"] = new ServerItemView { ItemId = "m1", Kind = ServerItemKind.Movie, Ids = new Core.ProviderIds(tmdb: 550), UserData = new ServerUserData { Rating = 8 } };
        Attempt(LinkAttempts.Claimed, 124, 9);
        Build();
        await _links.RecoverAsync("u1", CancellationToken.None);
        Assert.Equal("8", In(tx => ObservedFields.Get(tx, "u1", "m1", "rating")).Value); // our projection, observed, never an edit of 124
        Assert.Equal(124L, In(tx => SqlConnectionStore.Load(tx, "u1"))!.Account);
    }

    // #4: a first link whose claim answers stay lost is not stuck: it wakes its user and gets a backed-off retry time.
    [Fact]
    public async Task AnUnknownClaimIsRetriedOnASchedule()
    {
        _h.Then(HttpStatusCode.OK, DeviceStart).Then(HttpStatusCode.OK, Tokens("1")).Then(HttpStatusCode.OK, Me(124, 9));
        for (var i = 0; i < 6; i++)
        {
            _h.Then(HttpStatusCode.BadGateway, "");
        }
        await _links.StartAsync("u1", CancellationToken.None);
        await _links.PollOf("u1");
        Assert.Equal(LinkAttempts.Approved, In(tx => LinkAttempts.Latest(tx, "u1"))!.Phase);
        Assert.True(_wakes.Count(w => w == "u1") >= 2); // the start, and the claim left unknown
        var next = await _links.RecoverAsync("u1", CancellationToken.None);
        Assert.Equal(T0.AddMinutes(1), next);
        var again = await _links.RecoverAsync("u1", CancellationToken.None); // not due yet: nothing sent
        Assert.Equal(next, again);
        var puts = Paths().Count(p => p == "PUT /v1/integrations/media-server");
        _now = next!.Value;
        _h.Then(HttpStatusCode.OK, "{}");
        Assert.Null(await _links.RecoverAsync("u1", CancellationToken.None));
        Assert.Equal(puts + 1, Paths().Count(p => p == "PUT /v1/integrations/media-server"));
        Assert.Equal(ConnectionState.Linked, In(tx => SqlConnectionStore.Load(tx, "u1"))!.State);
    }

    // ---- r61 regression ------------------------------------------------------------------------------------------

    // The wake for an unknown claim comes after the attempt is released, and a recovery while it is worked still gets a time.
    [Fact]
    public async Task AnUnknownClaimWakesAfterItsWorkIsReleased()
    {
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Then(HttpStatusCode.OK, DeviceStart).Then(HttpStatusCode.OK, Tokens("1")).Then(HttpStatusCode.OK, Me(124, 9));
        for (var i = 0; i < 5; i++)
        {
            _h.Then(HttpStatusCode.BadGateway, "");
        }
        _h.ThenAfter(arrived, release.Task, HttpStatusCode.BadGateway, "");
        await _links.StartAsync("u1", CancellationToken.None);
        await arrived.Task; // the last claim try is out: the attempt is being worked
        _watched = In(tx => LinkAttempts.Latest(tx, "u1"))!.Id;
        Assert.True(_links.IsWorking(_watched));
        Assert.NotNull(await _links.RecoverAsync("u1", CancellationToken.None)); // a time even while worked
        lock (_wakes) _wokenWhileWorked.Clear();
        release.SetResult(true);
        await _links.PollOf("u1");
        lock (_wakes)
        {
            Assert.NotEmpty(_wokenWhileWorked);
            Assert.False(_wokenWhileWorked[^1]); // the last wake came after the release
        }
        Assert.Equal(LinkAttempts.Approved, In(tx => LinkAttempts.Latest(tx, "u1"))!.Phase);
    }
}
