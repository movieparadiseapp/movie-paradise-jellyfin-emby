using System.Net;
using System.Net.Http;
using System.Text;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

/// <summary>C4 step 0: every send is bound to its link and made under the server user's gate.</summary>
public class BoundSenderTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private const string Ok = "{\"items\":[]}";
    private const string Tokens = "{\"access_token\":\"a2\",\"expires_in\":900,\"refresh_token\":\"r2\"}";
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly LinkGate _gate = new();
    private ISqlDatabase _db = null!;
    private BoundSender _sender = null!;
    private SqlConnectionStore _store = null!;

    public void Dispose() => _f.Dispose();

    private long Link(long account, string access = "a1")
    {
        using var tx = _db.Begin();
        var rec = new ConnectionRecord
        {
            State = ConnectionState.Linked, Account = account, Family = 9, AccessToken = access, RefreshToken = "r1",
            AccessExpiresAt = T0.AddHours(1), Scope = "library:read library:write", Username = "someone",
        };
        var r = LinkTransition.Apply(tx, "u1", rec, T0);
        tx.Commit();
        return r.Generation;
    }

    private void Setup()
    {
        _db = _f.Open();
        _store = new SqlConnectionStore(_db, "u1");
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        _sender = new BoundSender("u1", new TokenCoordinator(_store, transport, "client-1", "https://developer-api.example", () => T0), transport);
    }

    private Task<ApiAnswer> Send(GateHold hold, LinkBinding link) =>
        _sender.SendAsync(hold, link, HttpMethod.Post, "v1/sync/history", Encoding.UTF8.GetBytes("{\"items\":[1]}"), "key-1", CancellationToken.None);

    [Fact]
    public async Task AFreshTokenSendsOnce()
    {
        Setup();
        var gen = Link(77);
        _h.Then(HttpStatusCode.OK, Ok);
        using (var hold = await _gate.EnterAsync("u1", CancellationToken.None))
        {
            Assert.Equal(AnswerKind.Ok, (await Send(hold, new LinkBinding(77, gen))).Kind);
        }
        var (req, body) = Assert.Single(_h.Seen);
        Assert.Equal(("a1", "key-1", "{\"items\":[1]}"), (req.Headers.Authorization!.Parameter, req.Headers.GetValues("Idempotency-Key").Single(), body));
    }

    [Fact]
    public async Task A401RefreshesOnceThenRepeatsTheIdenticalRequest()
    {
        Setup();
        var gen = Link(77);
        _h.Then(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"invalid_token\"}}").Then(HttpStatusCode.OK, Tokens).Then(HttpStatusCode.OK, Ok);
        using (var hold = await _gate.EnterAsync("u1", CancellationToken.None))
        {
            Assert.Equal(AnswerKind.Ok, (await Send(hold, new LinkBinding(77, gen))).Kind);
        }
        Assert.Equal(3, _h.Seen.Count);
        Assert.Contains("grant_type=refresh_token", _h.Seen[1].Body);
        Assert.Equal(("a2", "key-1", _h.Seen[0].Body), (_h.Seen[2].Request.Headers.Authorization!.Parameter,
            _h.Seen[2].Request.Headers.GetValues("Idempotency-Key").Single(), _h.Seen[2].Body));
    }

    // r32 gate expectations: a link that changes INSIDE a dispatch (an uncertain forced refresh) refuses the retry.
    [Fact]
    public async Task AnUncertainRefreshAfterA401SendsNothingMore()
    {
        Setup();
        var gen = Link(77);
        _h.Then(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"invalid_token\"}}").Then(HttpStatusCode.ServiceUnavailable, "{\"error\":\"temporarily_unavailable\"}");
        using (var hold = await _gate.EnterAsync("u1", CancellationToken.None))
        {
            await Assert.ThrowsAsync<NeedsRelinkException>(() => Send(hold, new LinkBinding(77, gen)));
        }
        Assert.Equal(2, _h.Seen.Count);
        Assert.Equal(ConnectionState.NeedsRelink, (await _store.LoadAsync(CancellationToken.None))!.State);
    }

    [Fact]
    public async Task AnotherLinkOrNoGateSendsNothing()
    {
        Setup();
        var gen = Link(77);
        Link(78); // a relink to another account: generation + 1
        using (var hold = await _gate.EnterAsync("u1", CancellationToken.None))
        {
            var e = await Assert.ThrowsAsync<LinkChangedException>(() => Send(hold, new LinkBinding(77, gen)));
            Assert.Equal(new LinkBinding(78, gen + 1), e.Stored);
            using var otherUser = await new LinkGate().EnterAsync("u2", CancellationToken.None);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                _sender.SendAsync(otherUser, new LinkBinding(78, gen + 1), HttpMethod.Get, "v1/me", null, null, CancellationToken.None));
        }
        var released = await _gate.EnterAsync("u1", CancellationToken.None);
        released.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Send(released, new LinkBinding(78, gen + 1)));
        Assert.Empty(_h.Seen);
    }

    /// <summary>
    /// r30 CRITICAL, r32 expectations: a relink requested while a dispatch is in progress (here: its answer in
    /// flight, or the forced refresh between a 401 and its retry) waits for the whole dispatch; the dispatch's answer is
    /// recorded first, under the link it was sent for, and only then does the relink run.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARelinkWaitsForTheWholeDispatch(bool pauseInTheRefresh)
    {
        Setup();
        var gen = Link(77);
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (pauseInTheRefresh)
        {
            _h.Then(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"invalid_token\"}}").ThenAfter(arrived, release.Task, HttpStatusCode.OK, Tokens).Then(HttpStatusCode.OK, Ok);
        }
        else
        {
            _h.ThenAfter(arrived, release.Task, HttpStatusCode.OK, Ok);
        }
        var order = new List<string>();
        var dispatch = Task.Run(async () =>
        {
            using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
            var link = (await _store.LoadAsync(CancellationToken.None))!.Binding;
            var answer = await Send(hold, link);
            lock (order)
            {
                order.Add($"recorded {answer.Kind} under {link}");
            }
        });
        await arrived.Task;
        var relink = Task.Run(async () =>
        {
            using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
            Link(78);
            lock (order)
            {
                order.Add("relinked");
            }
        });
        await Task.Delay(200);
        Assert.False(relink.IsCompleted);
        release.SetResult(true);
        await Task.WhenAll(dispatch, relink);
        Assert.Equal(new[] { $"recorded Ok under {new LinkBinding(77, gen)}", "relinked" }, order);
        Assert.Equal(pauseInTheRefresh ? 3 : 1, _h.Seen.Count);
        Assert.Equal(0, _h.Pending);
    }
}
