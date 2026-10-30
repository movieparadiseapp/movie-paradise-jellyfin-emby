using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>What an installation links with (J1b): its OAuth client, and how it names itself in the integration claim.</summary>
    public sealed class LinkOptions
    {
        public string ClientId { get; set; } = "";
        public string Resource { get; set; } = "https://developer-api.movieparadise.app";
        public string Scope { get; set; } = "library:read library:write scrobble:write";

        /// <summary>The server's own id (the claim's installation_id).</summary>
        public string InstallationId { get; set; } = "";

        /// <summary>The name shown for this server in Movie Paradise.</summary>
        public string Label { get; set; } = "";
    }

    /// <summary>What the person is shown to link: the address and the code, separately (never a link with the code in it).</summary>
    public sealed class LinkStart
    {
        public LinkStart(string userCode, string verificationUri, DateTimeOffset expiresAt)
        {
            UserCode = userCode;
            VerificationUri = verificationUri;
            ExpiresAt = expiresAt;
        }

        public string UserCode { get; }
        public string VerificationUri { get; }
        public DateTimeOffset ExpiresAt { get; }
    }

    /// <summary>A device code could not be started (the reason is the API's error code, or "unavailable").</summary>
    public sealed class LinkStartFailedException : Exception
    {
        public LinkStartFailedException(string reason) : base("the link could not start: " + reason)
        {
            Reason = reason;
        }

        public string Reason { get; }
    }

    /// <summary>
    /// Links and unlinks server users (J1b #2-#3), one installation. A link is a durable attempt: the device code (kept in
    /// memory), then the tokens and account (approved), the integration claim (claimed), and the publication into the
    /// connection (done) in one transaction under the user's link gate. Every step after a network call is a compare-and-set
    /// on the attempt: a replaced or cancelled attempt never publishes, and the credentials of any attempt or connection that
    /// ends become a release obligation (claim released, refresh token revoked) kept until both are confirmed.
    /// </summary>
    public sealed class LinkService
    {
        /// <summary>How long a claim refused as integration_busy (a webhook's last events still being processed) is retried.</summary>
        public static readonly TimeSpan ClaimBusyLimit = TimeSpan.FromMinutes(5);

        private const int LostAnswerRetries = 5;
        private static readonly TimeSpan MaxAttemptRetry = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan MaxReleaseBackoff = TimeSpan.FromHours(1);

        private readonly ISqlDatabase _db;
        private readonly PlatformTransport _transport;
        private readonly LinkGate _gate;
        private readonly IMediaServerHost _host;
        private readonly Func<LinkOptions> _options;
        private readonly Action<string> _wake;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly ConcurrentDictionary<string, PendingCode> _codes = new ConcurrentDictionary<string, PendingCode>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte> _working = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (int Tries, DateTimeOffset At)> _backoff =
            new ConcurrentDictionary<string, (int Tries, DateTimeOffset At)>(StringComparer.Ordinal);
        private readonly CancellationTokenSource _life = new CancellationTokenSource();

        private sealed class PendingCode
        {
            public string AttemptId = "";
            public LinkStart Start = null!;
            public Task Poll = Task.CompletedTask;
        }

        private sealed class Me
        {
            [JsonPropertyName("id")] public long? Id { get; set; }
            [JsonPropertyName("username")] public string? Username { get; set; }
            [JsonPropertyName("credential")] public MeCredential? Credential { get; set; }
        }

        private sealed class MeCredential
        {
            [JsonPropertyName("id")] public long? Id { get; set; }
        }

        public LinkService(ISqlDatabase db, PlatformTransport transport, LinkGate gate, IMediaServerHost host, Func<LinkOptions> options, Action<string> wake,
            Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            _db = db;
            _transport = transport;
            _gate = gate;
            _host = host;
            _options = options;
            _wake = wake;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _delay = delay ?? Task.Delay;
        }

        /// <summary>The code being shown for the user, while its attempt is live.</summary>
        public LinkStart? PendingFor(string serverUser) =>
            _codes.TryGetValue(serverUser, out var c) && In(tx => LinkAttempts.IsCurrentLive(tx, serverUser, c.AttemptId)) ? c.Start : null;

        /// <summary>The poll of the user's current code (tests wait on it).</summary>
        internal Task PollOf(string serverUser) => _codes.TryGetValue(serverUser, out var c) ? c.Poll : Task.CompletedTask;

        /// <summary>
        /// Starts linking the server user: a device code (shown as the address and the code) and a new durable attempt that
        /// replaces any older one; the code is polled in the background until it is approved, declined or expires.
        /// </summary>
        public async Task<LinkStart> StartAsync(string serverUser, CancellationToken ct)
        {
            var o = _options();
            var answer = await _transport.PostFormAsync("oauth/device_authorization", new[]
            {
                new KeyValuePair<string, string>("client_id", o.ClientId),
                new KeyValuePair<string, string>("scope", o.Scope),
                new KeyValuePair<string, string>("resource", o.Resource),
            }, ct).ConfigureAwait(false);
            DeviceAuthorization? start = null;
            if (answer.Kind == AnswerKind.Ok)
            {
                try
                {
                    start = answer.Json<DeviceAuthorization>();
                }
                catch (JsonException)
                {
                    start = null;
                }
            }
            if (start == null || start.DeviceCode.Length == 0 || start.UserCode.Length == 0 || start.VerificationUri.Length == 0)
            {
                throw new LinkStartFailedException(answer.ErrorCode ?? "unavailable");
            }
            string id;
            using (await _gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
            {
                id = In(tx => LinkAttempts.Begin(tx, serverUser, _now()));
            }
            var code = new PendingCode { AttemptId = id, Start = new LinkStart(start.UserCode, start.VerificationUri, _now().AddSeconds(start.ExpiresIn)) };
            _codes[serverUser] = code;
            code.Poll = Task.Run(() => PollAsync(serverUser, id, start, _life.Token));
            _wake(serverUser); // the runtime owns the user from the attempt's first step (r60 #4)
            return code.Start;
        }

        private async Task PollAsync(string serverUser, string id, DeviceAuthorization start, CancellationToken ct)
        {
            var poller = new DevicePoller(start, _now());
            try
            {
                while (true)
                {
                    await _delay(poller.NextWait, ct).ConfigureAwait(false);
                    if (!In(tx => LinkAttempts.IsCurrentLive(tx, serverUser, id)))
                    {
                        return; // replaced or unlinked before anything was minted
                    }
                    if (poller.Expired(_now()))
                    {
                        In(tx => LinkAttempts.Fail(tx, id, "expired", _now()));
                        return;
                    }
                    var answer = await _transport.PostFormAsync("oauth/token", new[]
                    {
                        new KeyValuePair<string, string>("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                        new KeyValuePair<string, string>("device_code", start.DeviceCode),
                        new KeyValuePair<string, string>("client_id", _options().ClientId),
                    }, ct).ConfigureAwait(false);
                    switch (poller.OnAnswer(answer))
                    {
                        case DevicePollResult.Pending:
                            continue;
                        case DevicePollResult.Ended:
                            In(tx => LinkAttempts.Fail(tx, id, answer.ErrorCode ?? "ended", _now()));
                            return;
                        default:
                            await CompleteAsync(serverUser, id, poller.Tokens!, ct).ConfigureAwait(false);
                            return;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // the process is stopping: an approved attempt is finished by the next start's recovery
            }
        }

        /// <summary>The approved tokens: the account they belong to, then the claim and the publication.</summary>
        private async Task CompleteAsync(string serverUser, string id, TokenResponse t, CancellationToken ct)
        {
            if (!_working.TryAdd(id, 0))
            {
                return;
            }
            try
            {
                var creds = new ConnectionRecord
                {
                    State = ConnectionState.Linked, AccessToken = t.AccessToken!, RefreshToken = t.RefreshToken!, AccessExpiresAt = _now().AddSeconds(t.ExpiresIn),
                    Scope = t.Scope ?? _options().Scope,
                };
                var me = await MeAsync(creds.AccessToken, ct).ConfigureAwait(false);
                bool approved;
                using (await _gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
                {
                    approved = In(tx =>
                    {
                        if (me != null)
                        {
                            creds.Account = me.Id!.Value;
                            creds.Family = me.Credential?.Id ?? 0;
                            creds.Username = me.Username ?? "";
                            if (LinkAttempts.Approve(tx, id, creds, _now()))
                            {
                                return true;
                            }
                        }
                        else
                        {
                            LinkAttempts.Fail(tx, id, "account_unavailable", _now());
                        }
                        // Not approvable (cancelled meanwhile, or the account could not be read): the minted tokens are released.
                        ReleaseObligations.Add(tx, serverUser, me?.Credential?.Id, creds.AccessToken, creds.RefreshToken, "link_abandoned", _now());
                        LinkAttempts.ToRevoked(tx, id, _now());
                        return false;
                    });
                }
                if (!approved)
                {
                    _wake(serverUser);
                    return;
                }
                await ClaimAndPublishAsync(serverUser, id, ct).ConfigureAwait(false);
            }
            finally
            {
                Released(serverUser, id);
            }
        }

        /// <summary>
        /// Ends the work on an attempt, THEN wakes its user when it is still unfinished (r61: a wake sent while the attempt was
        /// still marked as worked could be consumed by a recovery that skips it, leaving no retry scheduled).
        /// </summary>
        private void Released(string serverUser, string id)
        {
            _working.TryRemove(id, out _);
            var a = In(tx => LinkAttempts.Get(tx, id));
            if (a != null && (a.Phase == LinkAttempts.Approved || a.Phase == LinkAttempts.Claimed))
            {
                _wake(serverUser);
            }
        }

        /// <summary>Whether the attempt is being worked now (tests check a wake comes after the release).</summary>
        internal bool IsWorking(string id) => _working.ContainsKey(id);

        private async Task<Me?> MeAsync(string accessToken, CancellationToken ct)
        {
            for (var i = 0; i <= LostAnswerRetries; i++)
            {
                var answer = await _transport.SendAsync(HttpMethod.Get, "v1/me", accessToken, null, null, ct).ConfigureAwait(false);
                if (answer.Kind == AnswerKind.Ok)
                {
                    try
                    {
                        var me = answer.Json<Me>();
                        return me?.Id == null ? null : me;
                    }
                    catch (JsonException)
                    {
                        return null;
                    }
                }
                if (answer.Kind != AnswerKind.LostAnswer && answer.Kind != AnswerKind.Retryable)
                {
                    return null;
                }
                await _delay(answer.Headers.RetryAfter ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            return null;
        }

        /// <summary>
        /// (b) The claim with the attempt's own token, then (c)-(d) the publication. An approved attempt claims; a claimed one
        /// publishes (a restart resumes either). A conflict (the account has a webhook for this server), a refusal, or a busy
        /// claim past <see cref="ClaimBusyLimit"/> fails the attempt and releases its tokens.
        /// </summary>
        private async Task ClaimAndPublishAsync(string serverUser, string id, CancellationToken ct)
        {
            var a = In(tx => LinkAttempts.Get(tx, id));
            if (a == null)
            {
                return;
            }
            if (a.Phase == LinkAttempts.Approved)
            {
                var o = _options();
                var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, string> { ["installation_id"] = o.InstallationId, ["label"] = o.Label }));
                var busyUntil = _now() + ClaimBusyLimit;
                var lost = 0;
                while (true)
                {
                    var answer = await _transport.SendAsync(HttpMethod.Put, "v1/integrations/media-server", a.AccessToken!, body, null, ct).ConfigureAwait(false);
                    if (answer.Kind == AnswerKind.Ok)
                    {
                        break;
                    }
                    if (answer.Status == 409 && answer.ErrorCode == "integration_busy" && _now() < busyUntil)
                    {
                        await _delay(answer.Headers.RetryAfter ?? TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                        continue;
                    }
                    if ((answer.Kind == AnswerKind.LostAnswer || (answer.Kind == AnswerKind.Retryable && answer.ErrorCode != "integration_busy")) && lost++ < LostAnswerRetries)
                    {
                        // The claim is idempotent: the same claim again.
                        await _delay(answer.Headers.RetryAfter ?? TimeSpan.FromSeconds(5 * lost), ct).ConfigureAwait(false);
                        continue;
                    }
                    if (answer.Kind == AnswerKind.LostAnswer || answer.Kind == AnswerKind.Retryable && answer.ErrorCode != "integration_busy")
                    {
                        return; // still unknown: the attempt stays approved; whoever works it wakes the runtime once it is released (r61)
                    }
                    var reason = answer.ErrorCode == "integration_conflict" ? "webhook_connected" : answer.ErrorCode ?? "claim_refused";
                    using (await _gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
                    {
                        In(tx => Release(tx, serverUser, id, reason));
                    }
                    _wake(serverUser);
                    return;
                }
                bool claimed;
                using (await _gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
                {
                    claimed = In(tx =>
                    {
                        if (LinkAttempts.IsCurrentLive(tx, serverUser, id) && LinkAttempts.Move(tx, id, LinkAttempts.Approved, LinkAttempts.Claimed, _now()))
                        {
                            return true;
                        }
                        Release(tx, serverUser, id, null); // replaced or unlinked while the claim was out: its tokens (and claim) released
                        return false;
                    });
                }
                if (!claimed)
                {
                    _wake(serverUser);
                    return;
                }
            }
            await PublishAsync(serverUser, id, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// (c)-(d) Under the user's link gate: when the stored connection belongs to ANOTHER account, its pending applications
        /// are resolved first (r53 #2: only then); then, in ONE transaction, the stored connection's credentials become a
        /// release obligation, the attempt's credentials become the connection (LinkTransition), and the attempt is done.
        /// </summary>
        private async Task PublishAsync(string serverUser, string id, CancellationToken ct)
        {
            var published = false;
            using (await _gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
            {
                var (a, stored) = In(tx => (LinkAttempts.Get(tx, id), SqlConnectionStore.Load(tx, serverUser)));
                if (a == null || a.Phase != LinkAttempts.Claimed || !In(tx => LinkAttempts.IsCurrentLive(tx, serverUser, id)))
                {
                    In(tx => Release(tx, serverUser, id, null));
                }
                else
                {
                    if (stored != null && stored.Account != a.Account)
                    {
                        // Any stored account but the new one, an Unlinked one included (r60 #1: unlink keeps its pending applications).
                        await LinkFlow.ResolveOldApplicationsAsync(_host, _db, serverUser, _now(), ct).ConfigureAwait(false);
                    }
                    published = In(tx =>
                    {
                        if (!LinkAttempts.Move(tx, id, LinkAttempts.Claimed, LinkAttempts.Done, _now()))
                        {
                            return false;
                        }
                        var prev = SqlConnectionStore.Load(tx, serverUser);
                        if (prev != null && prev.State != ConnectionState.Unlinked)
                        {
                            ReleaseObligations.AddFor(tx, serverUser, prev, "replaced", _now());
                        }
                        LinkTransition.Apply(tx, serverUser, LinkAttempts.Credentials(a), _now());
                        tx.Execute("UPDATE link_attempts SET access_token = NULL, refresh_token = NULL WHERE id = $1", id); // they live in the connection now
                        return true;
                    });
                }
            }
            if (published)
            {
                _codes.TryRemove(serverUser, out _);
            }
            _wake(serverUser);
        }

        /// <summary>
        /// Unlinks the server user (J1b #3): at once locally, under the gate: live attempts are cancelled (their tokens
        /// released), the connection's credentials become a release obligation, and the connection is Unlinked with the
        /// account's unfinished outbound work retired (J1a #2).
        /// </summary>
        public async Task UnlinkAsync(string serverUser, CancellationToken ct)
        {
            using (await _gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
            {
                In(tx =>
                {
                    LinkAttempts.CancelLive(tx, serverUser, _now());
                    foreach (var a in LinkAttempts.Unfinished(tx, serverUser))
                    {
                        if (a.Phase == LinkAttempts.Cancelled)
                        {
                            Release(tx, serverUser, a.Id, null);
                        }
                    }
                    var prev = SqlConnectionStore.Load(tx, serverUser);
                    if (prev != null && prev.State != ConnectionState.Unlinked)
                    {
                        ReleaseObligations.AddFor(tx, serverUser, prev, "unlinked", _now());
                        LinkTransition.Unlink(tx, serverUser, _now());
                    }
                });
            }
            _codes.TryRemove(serverUser, out _);
            _wake(serverUser);
        }

        /// <summary>
        /// Finishes what a restart (or a lost claim answer) left (J1b #2): a polling attempt whose code this process does not
        /// hold failed ("restarted"); an approved one claims; a claimed one publishes; a cancelled or failed one still holding
        /// tokens releases them. Returns when an attempt still unfinished (its claim still unknown) should be tried again
        /// (r60 #4: it takes part in the runtime's scheduling, backing off), or null.
        /// </summary>
        public async Task<DateTimeOffset?> RecoverAsync(string serverUser, CancellationToken ct)
        {
            await RecoverOnceAsync(serverUser, ct).ConfigureAwait(false);
            DateTimeOffset? next = null;
            foreach (var a in In(tx => LinkAttempts.Unfinished(tx, serverUser)))
            {
                if (a.Phase != LinkAttempts.Approved && a.Phase != LinkAttempts.Claimed)
                {
                    continue;
                }
                // Being worked or not, an unfinished attempt always keeps a future try time (r61).
                var b = _working.ContainsKey(a.Id) ? Due(1)
                    : _backoff.TryGetValue(a.Id, out var known) && known.At > _now() ? known
                    : _backoff.AddOrUpdate(a.Id, _ => Due(1), (_, k) => Due(k.Tries + 1));
                next = next == null || b.At < next ? b.At : next;
            }
            return next;
        }

        private (int Tries, DateTimeOffset At) Due(int tries) =>
            (tries, _now() + TimeSpan.FromSeconds(Math.Min(MaxAttemptRetry.TotalSeconds, 60 * Math.Pow(2, Math.Min(tries - 1, 10)))));

        private async Task RecoverOnceAsync(string serverUser, CancellationToken ct)
        {
            foreach (var a in In(tx => LinkAttempts.Unfinished(tx, serverUser)))
            {
                if (_working.ContainsKey(a.Id) || (_backoff.TryGetValue(a.Id, out var b) && b.At > _now()))
                {
                    continue; // being worked, or its claim's next try is not due yet
                }
                switch (a.Phase)
                {
                    case LinkAttempts.Polling:
                        if (!_codes.TryGetValue(serverUser, out var code) || code.AttemptId != a.Id)
                        {
                            In(tx => LinkAttempts.Fail(tx, a.Id, "restarted", _now()));
                        }
                        break;
                    case LinkAttempts.Approved:
                    case LinkAttempts.Claimed:
                        if (_working.TryAdd(a.Id, 0))
                        {
                            try
                            {
                                await ClaimAndPublishAsync(serverUser, a.Id, ct).ConfigureAwait(false);
                            }
                            finally
                            {
                                Released(serverUser, a.Id);
                            }
                        }
                        break;
                    default:
                        using (await _gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
                        {
                            In(tx => Release(tx, serverUser, a.Id, null));
                        }
                        break;
                }
            }
        }

        /// <summary>
        /// Works the user's due release obligations (J1b #3): the claim released (DELETE with the access token: 2xx, 401 or 403
        /// integration_released all mean released), then the refresh token revoked (/oauth/revoke answers 200, unknown tokens
        /// included); kept with backoff (up to an hour) until both are confirmed. Returns when the next one is due.
        /// </summary>
        public async Task<DateTimeOffset?> WorkReleasesAsync(string serverUser, CancellationToken ct)
        {
            DateTimeOffset? next = null;
            foreach (var o in In(tx => ReleaseObligations.Of(tx, serverUser)))
            {
                if (o.NextAt > _now())
                {
                    next = Min(next, o.NextAt);
                    continue;
                }
                if (!o.ClaimReleased)
                {
                    var released = string.IsNullOrEmpty(o.AccessToken);
                    if (!released)
                    {
                        var answer = await _transport.SendAsync(HttpMethod.Delete, "v1/integrations/media-server", o.AccessToken!, null, null, ct).ConfigureAwait(false);
                        released = answer.Kind == AnswerKind.Ok || answer.Status == 401 || (answer.Status == 403 && answer.ErrorCode == "integration_released");
                    }
                    if (!released)
                    {
                        next = Min(next, Retry(o));
                        continue;
                    }
                    In(tx => ReleaseObligations.MarkClaimReleased(tx, o.Id));
                }
                var token = !string.IsNullOrEmpty(o.RefreshToken) ? o.RefreshToken! : o.AccessToken;
                if (!string.IsNullOrEmpty(token))
                {
                    var revoked = await _transport.PostFormAsync("oauth/revoke", new[]
                    {
                        new KeyValuePair<string, string>("token", token!),
                        new KeyValuePair<string, string>("client_id", _options().ClientId),
                    }, ct).ConfigureAwait(false);
                    if (revoked.Kind != AnswerKind.Ok)
                    {
                        next = Min(next, Retry(o));
                        continue;
                    }
                }
                In(tx => ReleaseObligations.Complete(tx, o.Id));
            }
            return next;
        }

        private DateTimeOffset Retry(ReleaseObligation o)
        {
            var wait = TimeSpan.FromSeconds(Math.Min(MaxReleaseBackoff.TotalSeconds, 30 * Math.Pow(2, Math.Min(o.Attempts, 10))));
            var at = _now() + wait;
            In(tx => ReleaseObligations.Retry(tx, o.Id, at));
            return at;
        }

        /// <summary>An attempt that ends (failed with <paramref name="reason"/>, or cancelled): its tokens become a release obligation.</summary>
        private void Release(ISqlTransaction tx, string serverUser, string id, string? reason)
        {
            if (reason != null)
            {
                LinkAttempts.Fail(tx, id, reason, _now());
            }
            var a = LinkAttempts.Get(tx, id);
            if (a == null || a.Phase == LinkAttempts.Done || a.Phase == LinkAttempts.Revoked)
            {
                return; // published (its credentials are the connection's now) or already released
            }
            if (a.HoldsTokens)
            {
                ReleaseObligations.Add(tx, serverUser, a.Family, a.AccessToken, a.RefreshToken, reason ?? "link_abandoned", _now());
            }
            LinkAttempts.ToRevoked(tx, id, _now());
        }

        /// <summary>Stops the background polls (the process is stopping).</summary>
        public void Stop() => _life.Cancel();

        private static DateTimeOffset? Min(DateTimeOffset? a, DateTimeOffset b) => a == null || b < a ? b : a;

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
