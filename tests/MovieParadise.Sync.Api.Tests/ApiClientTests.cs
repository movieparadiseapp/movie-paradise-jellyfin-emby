using System.Net;
using System.Net.Http;
using System.Text;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Api.Tests;

internal sealed class MemoryStore : IConnectionStore
{
    public ConnectionRecord? Record;
    public readonly List<ConnectionState> Saved = new();

    public Task<ConnectionRecord?> LoadAsync(CancellationToken ct) => Task.FromResult(Record?.Copy());

    public Task SaveAsync(ConnectionRecord record, CancellationToken ct)
    {
        Record = record.Copy();
        Saved.Add(record.State);
        return Task.CompletedTask;
    }
}

public class TransportTests
{
    private static PlatformTransport Transport(FakeHandler h) =>
        new(new HttpClient(h), new Uri("https://developer-api.example/"), "test/1.0");

    [Fact]
    public async Task ClassifiesAnswersAndReadsTheHeaders()
    {
        var h = new FakeHandler()
            .Then(HttpStatusCode.OK, "{\"items\":[]}", ("X-RateLimit-Remaining", "41"), ("X-RateLimit-Reset", "3"), ("X-Items-Remaining", "1990"), ("X-Request-Id", "req_1"))
            .Then((HttpStatusCode)429, Problems.Of("rate_limited", "slow"), ("Retry-After", "7"), ("X-RateLimit-Policy", "minute"))
            .Then(HttpStatusCode.Conflict, Problems.Of("idempotency_key_expired", "x"))
            .Then(HttpStatusCode.UnprocessableEntity, Problems.Of("occurred_at_out_of_range", "x"))
            .Then(HttpStatusCode.UnprocessableEntity, Problems.Of("idempotency_mismatch", "x"))
            .Then(HttpStatusCode.Unauthorized, Problems.Of("invalid_token", "x"))
            .Then(HttpStatusCode.Forbidden, Problems.Of("integration_released", "x"))
            .Then(HttpStatusCode.BadGateway, "<html>bad gateway</html>")
            .Then(HttpStatusCode.ServiceUnavailable, Problems.Of("unavailable", "x"), ("Retry-After", "5"))
            .Then(HttpStatusCode.Accepted, "{\"status\":\"accepted\"}", ("X-MP-Event-Processed", "false"))
            .ThenThrow();
        var t = Transport(h);
        async Task<ApiAnswer> Next() => await t.SendAsync(HttpMethod.Post, "v1/sync/history", "tok", Encoding.UTF8.GetBytes("{}"), "key-1", CancellationToken.None);

        var ok = await Next();
        Assert.Equal(AnswerKind.Ok, ok.Kind);
        Assert.Equal(41, ok.Headers.Remaining);
        Assert.Equal(1990, ok.Headers.ItemsRemaining);
        Assert.Equal("req_1", ok.Headers.RequestId);
        var limited = await Next();
        Assert.Equal((AnswerKind.Retryable, "rate_limited", "minute"), (limited.Kind, limited.ErrorCode, limited.Headers.Policy));
        Assert.Equal(TimeSpan.FromSeconds(7), limited.Headers.RetryAfter);
        Assert.Equal(AnswerKind.ReplayExpired, (await Next()).Kind);
        Assert.Equal(AnswerKind.ReplayExpired, (await Next()).Kind);
        Assert.Equal(AnswerKind.IdempotencyMismatch, (await Next()).Kind);
        Assert.Equal(AnswerKind.Unauthorized, (await Next()).Kind);
        var released = await Next();
        Assert.Equal((AnswerKind.Refused, "integration_released"), (released.Kind, released.ErrorCode));
        Assert.Equal(AnswerKind.LostAnswer, (await Next()).Kind);
        Assert.Equal(AnswerKind.Retryable, (await Next()).Kind);
        var admitted = await Next();
        Assert.Equal(AnswerKind.Ok, admitted.Kind);
        Assert.False(admitted.Headers.EventProcessed);
        Assert.Equal(AnswerKind.LostAnswer, (await Next()).Kind);

        var (req, body) = h.Seen[0];
        Assert.Equal("Bearer", req.Headers.Authorization!.Scheme);
        Assert.Equal("key-1", req.Headers.GetValues("Idempotency-Key").Single());
        Assert.Equal("{}", body);
    }

    // r101 #1: the platform answers an endpoint whose service is switched off with 404 not_found ("no such endpoint"):
    // nothing ran, so it is the identical request later, never a refusal. A documented 404 keeps its own code.
    [Fact]
    public void ASwitchedOffEndpointIsRetryableAndATitleThatDoesNotExistIsNot()
    {
        static ApiAnswer Of(int status, string json) => PlatformTransport.Classify(status, new RateHeaders(), Encoding.UTF8.GetBytes(json));
        Assert.Equal((AnswerKind.Retryable, "not_found"),
            (Of(404, Problems.Of("not_found", "no such endpoint")).Kind, Of(404, Problems.Of("not_found")).ErrorCode));
        Assert.Equal(AnswerKind.Refused, Of(404, Problems.Of("title_not_found", "x")).Kind);
        Assert.Equal(AnswerKind.Refused, Of(404, "not json").Kind);
    }

    // Developer API 7.0.0 answers errors as RFC 9457 problem details; the envelope before them (a platform rolled back)
    // and OAuth's string error still read. The HTTP status classifies, never the body's status or title.
    [Fact]
    public void ProblemDetailsLegacyEnvelopesAndOAuthErrorsAllClassifyByStatusAndCode()
    {
        static ApiAnswer Of(int status, string json) => PlatformTransport.Classify(status, new RateHeaders(), Encoding.UTF8.GetBytes(json));
        var full = "{\"type\":\"" + Problems.TypeBase + "in_progress\",\"title\":\"Request in progress\",\"status\":409," +
                   "\"detail\":\"still running\",\"code\":\"in_progress\",\"request_id\":\"req_1\",\"retry_hint\":{\"x\":1}}";
        var a = Of(409, full);
        Assert.Equal((AnswerKind.Retryable, "in_progress", "still running"), (a.Kind, a.ErrorCode, a.ErrorMessage));
        Assert.Equal(AnswerKind.Retryable, Of(409, Problems.Legacy("in_progress", "x")).Kind);
        Assert.Equal((AnswerKind.ReplayExpired, "idempotency_key_expired"),
            (Of(409, Problems.Legacy("idempotency_key_expired")).Kind, Of(409, Problems.Legacy("idempotency_key_expired")).ErrorCode));
        var oauth = Of(400, "{\"error\":\"invalid_grant\",\"error_description\":\"spent\"}");
        Assert.Equal(("invalid_grant", "spent"), (oauth.ErrorCode, oauth.ErrorMessage));
        // An unknown code is handled by its status; a body status that disagrees is ignored.
        Assert.Equal((AnswerKind.Retryable, "brand_new_code"), (Of(429, Problems.Of("brand_new_code")).Kind, Of(429, Problems.Of("brand_new_code")).ErrorCode));
        Assert.Equal(AnswerKind.Unauthorized,
            Of(401, "{\"type\":\"" + Problems.TypeBase + "in_progress\",\"status\":409,\"code\":\"in_progress\"}").Kind);
        // A problem whose code is not a string, an HTML 5xx from a proxy, an empty body: classified by status alone.
        Assert.Null(Of(503, "{\"type\":\"about:blank\",\"code\":7}").ErrorCode);
        Assert.Equal(Of(503, "").Kind, Of(503, "<html>bad gateway</html>").Kind);
    }
}

public class TokenCoordinatorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly LinkBinding L = new(77, 4);

    private static (TokenCoordinator, MemoryStore, FakeHandler) Setup(TimeSpan accessLeft)
    {
        var store = new MemoryStore
        {
            Record = new ConnectionRecord
            {
                State = ConnectionState.Linked, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0 + accessLeft, Scope = "library:read",
                Account = 77, Generation = 4,
            },
        };
        var h = new FakeHandler();
        var t = new PlatformTransport(new HttpClient(h), new Uri("https://developer-api.example/"), "test/1.0");
        return (new TokenCoordinator(store, t, "client-1", "https://developer-api.example", () => T0), store, h);
    }

    [Fact]
    public async Task AFreshTokenIsReturnedWithoutARefresh()
    {
        var (c, _, h) = Setup(TimeSpan.FromMinutes(10));
        Assert.Equal("a1", await c.AccessTokenAsync(L, false, CancellationToken.None));
        Assert.Empty(h.Seen);
    }

    [Fact]
    public async Task ARefreshPersistsInFlightFirstThenTheWholeNewSet()
    {
        var (c, store, h) = Setup(TimeSpan.FromSeconds(30));
        h.Then(HttpStatusCode.OK, "{\"access_token\":\"a2\",\"expires_in\":900,\"refresh_token\":\"r2\",\"scope\":\"library:read library:write\"}");
        Assert.Equal("a2", await c.AccessTokenAsync(L, false, CancellationToken.None));
        Assert.Equal(new[] { ConnectionState.RefreshInFlight, ConnectionState.Linked }, store.Saved);
        Assert.Equal(("a2", "r2", "library:read library:write"), (store.Record!.AccessToken, store.Record.RefreshToken, store.Record.Scope));
        Assert.Equal(T0.AddSeconds(900), store.Record.AccessExpiresAt);
        Assert.Contains("grant_type=refresh_token", h.Seen[0].Body);
        Assert.Contains("refresh_token=r1", h.Seen[0].Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}")]
    [InlineData(HttpStatusCode.InternalServerError, "oops")]
    [InlineData(HttpStatusCode.OK, "{\"access_token\":\"a2\"}")]
    [InlineData(HttpStatusCode.OK, "{not json")]
    [InlineData(HttpStatusCode.OK, "{\"access_token\":\"\",\"expires_in\":900,\"refresh_token\":\"r2\"}")]
    [InlineData(HttpStatusCode.OK, "{\"access_token\":\"a2\",\"expires_in\":0,\"refresh_token\":\"r2\"}")]
    // r24: the platform answers 503 when the exchange's answer was lost after it may have committed.
    [InlineData(HttpStatusCode.ServiceUnavailable, "{\"error\":\"temporarily_unavailable\"}")]
    public async Task AnUnknownRefreshOutcomeNeedsARelink(HttpStatusCode status, string body)
    {
        var (c, store, h) = Setup(TimeSpan.Zero);
        h.Then(status, body);
        await Assert.ThrowsAsync<NeedsRelinkException>(() => c.AccessTokenAsync(L, false, CancellationToken.None));
        Assert.Equal(ConnectionState.NeedsRelink, store.Record!.State);
        await Assert.ThrowsAsync<NeedsRelinkException>(() => c.AccessTokenAsync(L, false, CancellationToken.None));
        Assert.Single(h.Seen);
    }

    [Fact]
    public async Task ALostRefreshAnswerNeedsARelink()
    {
        var (c, store, h) = Setup(TimeSpan.Zero);
        h.ThenThrow();
        await Assert.ThrowsAsync<NeedsRelinkException>(() => c.AccessTokenAsync(L, false, CancellationToken.None));
        Assert.Equal(ConnectionState.NeedsRelink, store.Record!.State);
    }

    [Fact]
    public async Task TheLimiterKeepsTheStoredToken()
    {
        var (c, store, h) = Setup(TimeSpan.Zero);
        h.Then((HttpStatusCode)429, "{\"error\":\"temporarily_unavailable\"}", ("Retry-After", "12"));
        var e = await Assert.ThrowsAsync<TemporarilyUnavailableException>(() => c.AccessTokenAsync(L, false, CancellationToken.None));
        Assert.Equal(TimeSpan.FromSeconds(12), e.RetryAfter);
        Assert.Equal((ConnectionState.Linked, "r1"), (store.Record!.State, store.Record.RefreshToken));
    }

    [Fact]
    public async Task ARestartWithARefreshInFlightNeedsARelink()
    {
        var (c, store, _) = Setup(TimeSpan.Zero);
        store.Record!.State = ConnectionState.RefreshInFlight;
        await c.RecoverAsync(CancellationToken.None);
        Assert.Equal(ConnectionState.NeedsRelink, store.Record!.State);
    }

    [Fact]
    public async Task ConcurrentCallersShareOneRefresh()
    {
        var (c, _, h) = Setup(TimeSpan.Zero);
        h.Then(HttpStatusCode.OK, "{\"access_token\":\"a2\",\"expires_in\":900,\"refresh_token\":\"r2\"}");
        var tokens = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.AccessTokenAsync(L, false, CancellationToken.None)));
        Assert.All(tokens, t => Assert.Equal("a2", t));
        Assert.Single(h.Seen);
    }

    [Fact]
    public async Task AForcedRefreshAfterA401SpendsTheToken()
    {
        var (c, store, h) = Setup(TimeSpan.FromMinutes(10));
        h.Then(HttpStatusCode.OK, "{\"access_token\":\"a3\",\"expires_in\":900,\"refresh_token\":\"r3\"}");
        Assert.Equal("a3", await c.AccessTokenAsync(L, true, CancellationToken.None));
        Assert.Equal("r3", store.Record!.RefreshToken);
    }

    // C4 step 0: a token only for the link the caller prepared its request for, checked before any refresh.
    [Theory]
    [InlineData(78, 4)]
    [InlineData(77, 5)]
    [InlineData(77, 3)]
    public async Task AnotherLinkGetsNoTokenAndNothingIsSpent(long account, long generation)
    {
        var (c, store, h) = Setup(TimeSpan.Zero);
        var e = await Assert.ThrowsAsync<LinkChangedException>(() => c.AccessTokenAsync(new LinkBinding(account, generation), true, CancellationToken.None));
        Assert.Equal((new LinkBinding(account, generation), L), (e.Expected, e.Stored));
        Assert.Empty(h.Seen);
        Assert.Empty(store.Saved);
        Assert.Equal((ConnectionState.Linked, "r1"), (store.Record!.State, store.Record.RefreshToken));
    }
}

public class DevicePollerTests
{
    private static ApiAnswer Answer(HttpStatusCode status, string json, params (string, string)[] headers)
    {
        var r = new HttpResponseMessage(status) { Content = new StringContent(json) };
        foreach (var (k, v) in headers)
        {
            r.Headers.TryAddWithoutValidation(k, v);
        }
        return PlatformTransport.Classify((int)status, PlatformTransport.ReadHeaders(r), Encoding.UTF8.GetBytes(json));
    }

    [Fact]
    public void FollowsTheDeviceGrantRules()
    {
        var now = new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
        var p = new DevicePoller(new DeviceAuthorization { DeviceCode = "d", UserCode = "ABCD-EFGH", Interval = 5, ExpiresIn = 600 }, now);
        Assert.Equal(DevicePollResult.Pending, p.OnAnswer(Answer(HttpStatusCode.BadRequest, "{\"error\":\"authorization_pending\"}")));
        Assert.Equal(TimeSpan.FromSeconds(5), p.NextWait);
        Assert.Equal(DevicePollResult.Pending, p.OnAnswer(Answer(HttpStatusCode.BadRequest, "{\"error\":\"slow_down\"}")));
        Assert.Equal(TimeSpan.FromSeconds(10), p.Interval);
        // A busy server stretches one wait only.
        Assert.Equal(DevicePollResult.Pending, p.OnAnswer(Answer((HttpStatusCode)429, "{\"error\":\"temporarily_unavailable\"}", ("Retry-After", "30"))));
        Assert.Equal(TimeSpan.FromSeconds(30), p.NextWait);
        Assert.Equal(DevicePollResult.Pending, p.OnAnswer(Answer(HttpStatusCode.BadRequest, "{\"error\":\"authorization_pending\"}")));
        Assert.Equal(TimeSpan.FromSeconds(10), p.NextWait);
        Assert.Equal(DevicePollResult.Ended, p.OnAnswer(Answer(HttpStatusCode.BadRequest, "{\"error\":\"access_denied\"}")));
        Assert.Equal(DevicePollResult.Ended, p.OnAnswer(Answer(HttpStatusCode.BadRequest, "{\"error\":\"expired_token\"}")));
        Assert.Equal(DevicePollResult.Ended, p.OnAnswer(ApiAnswerLost()));
        // r24: a 503 may follow a redeemed code; a 2xx without a complete token set may too.
        Assert.Equal(DevicePollResult.Ended, p.OnAnswer(Answer(HttpStatusCode.ServiceUnavailable, "{\"error\":\"temporarily_unavailable\"}")));
        Assert.Equal(DevicePollResult.Ended, p.OnAnswer(Answer(HttpStatusCode.OK, "{\"access_token\":\"a\"}")));
        Assert.Null(p.Tokens);
        Assert.Equal(DevicePollResult.Ended, p.OnAnswer(Answer(HttpStatusCode.OK, "{oops")));
        Assert.Equal(DevicePollResult.Approved, p.OnAnswer(Answer(HttpStatusCode.OK, "{\"access_token\":\"a\",\"expires_in\":900,\"refresh_token\":\"r\"}")));
        Assert.Equal(("a", "r"), (p.Tokens!.AccessToken, p.Tokens.RefreshToken));
        Assert.False(p.Expired(now.AddSeconds(599)));
        Assert.True(p.Expired(now.AddSeconds(600)));
    }

    private static ApiAnswer ApiAnswerLost() => PlatformTransport.Classify(502, new RateHeaders(), Encoding.UTF8.GetBytes("bad gateway"));
}

public class PacerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 23, 59, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset NextDay = new(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);

    private static ApiAnswer Answer(int status, string json, params (string, string)[] headers)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json) };
        foreach (var (k, v) in headers)
        {
            r.Headers.TryAddWithoutValidation(k, v);
        }
        return PlatformTransport.Classify(status, PlatformTransport.ReadHeaders(r), Encoding.UTF8.GetBytes(json));
    }

    [Fact]
    public void RequestWindowsHoldEveryClassWithJitterNeverEarlier()
    {
        var p = new Pacer(() => T0, () => 1.0);
        p.Observe(RequestClass.Request, Answer(200, "{}", ("X-RateLimit-Remaining", "10"), ("X-RateLimit-Reset", "2")));
        Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Scrobble));
        p.Observe(RequestClass.Scrobble, Answer(429, Problems.Of("rate_limited", "x"), ("Retry-After", "8"), ("X-RateLimit-Policy", "minute")));
        foreach (var c in new[] { RequestClass.Request, RequestClass.FullRead, RequestClass.Write, RequestClass.Scrobble })
        {
            Assert.Equal(T0.AddSeconds(10), p.NotBefore(c)); // 8 s + 25 % jitter
        }
        var q = new Pacer(() => T0, () => 0.0);
        q.Observe(RequestClass.Request, Answer(200, "{}", ("X-RateLimit-Remaining", "0"), ("X-RateLimit-Reset", "4")));
        Assert.Equal(T0.AddSeconds(4), q.NotBefore(RequestClass.Write));
    }

    [Fact]
    public void ExhaustedWriteItemsHoldOnlyWritesUntilTheNextUtcDay()
    {
        foreach (var answer in new[] { Answer(200, "{}", ("X-Items-Remaining", "0")),
                                       Answer(429, Problems.Of("quota_exceeded", "x"), ("Retry-After", "60")) })
        {
            var p = new Pacer(() => T0, () => 0.0);
            p.Observe(RequestClass.Write, answer);
            Assert.Equal(0, p.ItemsRemaining);
            Assert.Equal(NextDay, p.NotBefore(RequestClass.Write));
            Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Scrobble));
            Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Request));
            Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.FullRead));
        }
    }

    [Fact]
    public void AWriteThatDoesNotFitHoldsOnlyItselfWhileItemsRemain()
    {
        // r25: a four-play watched/remove refused with two items left.
        var p = new Pacer(() => T0, () => 0.0);
        p.Observe(RequestClass.Write, Answer(429, Problems.Of("quota_exceeded", "x"), ("Retry-After", "60"), ("X-Items-Remaining", "2")));
        Assert.Equal(2, p.ItemsRemaining);
        Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Write));
        Assert.Equal(DateTimeOffset.MinValue, p.NotBeforeForItems(1));
        Assert.Equal(DateTimeOffset.MinValue, p.NotBeforeForItems(2));
        Assert.Equal(NextDay, p.NotBeforeForItems(4));
        Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Scrobble));
    }

    [Fact]
    public void BalancesEndWithTheirUtcDayWithoutAnotherAnswer()
    {
        // r26: the clock passes midnight with no new response.
        var now = T0;
        var p = new Pacer(() => now, () => 0.0);
        p.Observe(RequestClass.Write, Answer(429, Problems.Of("quota_exceeded", "x"), ("Retry-After", "60"), ("X-Items-Remaining", "2")));
        Assert.Equal(NextDay, p.NotBeforeForItems(4));
        now = NextDay.AddMinutes(1);
        Assert.Null(p.ItemsRemaining);
        Assert.True(p.NotBeforeForItems(4) <= now);
        Assert.True(p.NotBefore(RequestClass.Write) <= now);

        now = T0;
        var z = new Pacer(() => now, () => 0.0);
        z.Observe(RequestClass.Write, Answer(200, "{}", ("X-Items-Remaining", "0")));
        z.Observe(RequestClass.FullRead, Answer(200, "{}", ("X-FullReads-Remaining", "0")));
        Assert.Equal(NextDay, z.NotBeforeForItems(1));
        Assert.Equal(NextDay, z.NotBefore(RequestClass.FullRead));
        now = NextDay.AddSeconds(1);
        Assert.Null(z.ItemsRemaining);
        Assert.Null(z.FullReadsRemaining);
        Assert.True(z.NotBeforeForItems(1) <= now);
        Assert.True(z.NotBefore(RequestClass.Write) <= now);
        Assert.True(z.NotBefore(RequestClass.FullRead) <= now);
        // Days later the deadlines still lie in the past: nothing slides forward.
        now = NextDay.AddDays(3);
        Assert.True(z.NotBeforeForItems(1000) <= now);
    }

    [Fact]
    public void ExhaustedFullReadsHoldOnlyTraversalStarts()
    {
        var p = new Pacer(() => T0, () => 0.0);
        p.Observe(RequestClass.FullRead, Answer(429, Problems.Of("quota_exceeded", "x"), ("Retry-After", "60"), ("X-RateLimit-Policy", "full_reads")));
        Assert.Equal(NextDay, p.NotBefore(RequestClass.FullRead));
        Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Write));
        Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Request));
        Assert.Equal(DateTimeOffset.MinValue, p.NotBefore(RequestClass.Scrobble));
        var q = new Pacer(() => T0, () => 0.0);
        q.Observe(RequestClass.FullRead, Answer(200, "{}", ("X-FullReads-Remaining", "0")));
        Assert.Equal((0, NextDay), (q.FullReadsRemaining, q.NotBefore(RequestClass.FullRead)));
        // The gate is a moment, not a flag: the next UTC day it is open.
        Assert.True(q.NotBefore(RequestClass.FullRead) <= NextDay);
    }
}

public class OutboxAndOutcomeTests
{
    private static ApiAnswer Answer(int status, string json, params (string, string)[] headers)
    {
        var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json) };
        foreach (var (k, v) in headers)
        {
            r.Headers.TryAddWithoutValidation(k, v);
        }
        return PlatformTransport.Classify(status, PlatformTransport.ReadHeaders(r), Encoding.UTF8.GetBytes(json));
    }

    [Fact]
    public void AFrozenRequestKeepsItsBodyAndAValidKey()
    {
        var body = Encoding.UTF8.GetBytes("{\"items\":[]}");
        var f = FrozenRequest.Freeze("POST", "v1/sync/history", body, 42, DateTimeOffset.UnixEpoch);
        Assert.StartsWith("mp-plugin-", f.IdempotencyKey);
        Assert.InRange(f.IdempotencyKey.Length, 1, 255);
        Assert.All(f.IdempotencyKey, ch => Assert.InRange(ch, '!', '~'));
        Assert.Equal(body, f.Body);
        body[0] = (byte)'X';
        var copy = f.Body;
        copy[1] = (byte)'Y';
        Assert.Equal("{\"items\":[]}", Encoding.UTF8.GetString(f.Body));
        Assert.Equal(42, f.CredentialFamily);
        Assert.NotEqual(f.IdempotencyKey, FrozenRequest.Freeze("POST", "v1/sync/history", body, 42, DateTimeOffset.UnixEpoch).IdempotencyKey);
    }

    [Fact]
    public void ScrobbleAnswersBecomeCompletionOutcomes()
    {
        Assert.Equal(Core.CompletionOutcome.Processed, CompletionOutcomes.FromScrobble(Answer(202, "{}", ("X-MP-Event-Processed", "true"))));
        Assert.Equal(Core.CompletionOutcome.AdmittedUnprocessed, CompletionOutcomes.FromScrobble(Answer(202, "{}", ("X-MP-Event-Processed", "false"))));
        Assert.Equal(Core.CompletionOutcome.Retryable, CompletionOutcomes.FromScrobble(Answer(503, Problems.Of("unavailable", "x"))));
        Assert.Equal(Core.CompletionOutcome.LostAnswer, CompletionOutcomes.FromScrobble(Answer(502, "gateway")));
        Assert.Equal(Core.CompletionOutcome.ReplayExpired, CompletionOutcomes.FromScrobble(Answer(422, Problems.Of("occurred_at_out_of_range", "x"))));
        Assert.Equal(Core.CompletionOutcome.PremiumRequired, CompletionOutcomes.FromScrobble(Answer(403, Problems.Of("premium_required", "x"))));
        Assert.Equal(Core.CompletionOutcome.Refused, CompletionOutcomes.FromScrobble(Answer(403, Problems.Of("integration_released", "x"))));
        Assert.Equal(Core.CompletionOutcome.Refused, CompletionOutcomes.FromScrobble(Answer(422, Problems.Of("invalid_target", "x"))));
        Assert.Equal(Core.CompletionOutcome.Retryable, CompletionOutcomes.FromScrobble(Answer(401, Problems.Of("invalid_token", "x"))));
    }

    [Fact]
    public void HistoryItemAnswersBecomeCompletionOutcomes()
    {
        string Body(string status, string? reason) =>
            "{\"items\":[{\"index\":0,\"status\":\"" + status + "\"" + (reason == null ? "" : ",\"reason\":\"" + reason + "\"") + "}],\"complete\":true,\"dry_run\":false}";
        Assert.Equal(Core.CompletionOutcome.Processed, CompletionOutcomes.FromHistoryItem(Answer(200, Body("ok", null)), 0));
        Assert.Equal(Core.CompletionOutcome.Processed, CompletionOutcomes.FromHistoryItem(Answer(200, Body("conflict", "unreleased")), 0));
        Assert.Equal(Core.CompletionOutcome.Retryable, CompletionOutcomes.FromHistoryItem(Answer(200, Body("deferred", "quota_exceeded")), 0));
        Assert.Equal(Core.CompletionOutcome.Retryable, CompletionOutcomes.FromHistoryItem(Answer(200, Body("unresolved", "episode_pending")), 0));
        Assert.Equal(Core.CompletionOutcome.Retryable, CompletionOutcomes.FromHistoryItem(Answer(200, Body("unresolved", "catalog_pending")), 0));
        Assert.Equal(Core.CompletionOutcome.Processed, CompletionOutcomes.FromHistoryItem(Answer(200, Body("unresolved", "not_found")), 0));
        Assert.Equal(Core.CompletionOutcome.LostAnswer, CompletionOutcomes.FromHistoryItem(Answer(200, "{\"items\":[]}"), 0));
        // r24: an item without its index or status, an unknown status, two answers for one index, no items, no JSON.
        foreach (var malformed in new[] { "{\"items\":[{}]}", "{\"items\":[{\"status\":\"ok\"}]}", "{\"items\":[{\"index\":0}]}",
            "{\"items\":[{\"index\":0,\"status\":\"maybe\"}]}", "{\"items\":[{\"index\":0,\"status\":\"ok\"},{\"index\":0,\"status\":\"ok\"}]}",
            "{\"items\":null}", "{\"items\":[null]}", "{not json" })
        {
            Assert.Equal(Core.CompletionOutcome.LostAnswer, CompletionOutcomes.FromHistoryItem(Answer(200, malformed), 0));
        }
        Assert.Equal(Core.CompletionOutcome.ReplayExpired, CompletionOutcomes.FromHistoryItem(Answer(409, Problems.Of("idempotency_key_expired", "x")), 0));
        Assert.Equal(Core.CompletionOutcome.Refused, CompletionOutcomes.FromHistoryItem(Answer(403, Problems.Of("integration_released", "x")), 0));
    }
}

public class RefreshKeepsTheLinkTests
{
    private static readonly LinkBinding L = new(77, 4);

    [Fact]
    public async Task ARefreshKeepsTheAccountFamilyAndGeneration()
    {
        var t0 = new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
        var store = new MemoryStore
        {
            Record = new ConnectionRecord
            {
                State = ConnectionState.Linked, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = t0, Account = 77, Family = 9001, Generation = 4,
            },
        };
        var h = new FakeHandler().Then(HttpStatusCode.OK, "{\"access_token\":\"a2\",\"expires_in\":900,\"refresh_token\":\"r2\"}");
        var c = new TokenCoordinator(store, new PlatformTransport(new HttpClient(h), new Uri("https://developer-api.example/"), "t"), "c", "https://developer-api.example", () => t0);
        await c.AccessTokenAsync(L, false, CancellationToken.None);
        Assert.Equal((77L, 9001L, 4L, "r2"), (store.Record!.Account, store.Record.Family, store.Record.Generation, store.Record.RefreshToken));
    }
}
