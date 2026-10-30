using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace MovieParadise.Sync.Api
{
    /// <summary>Where one server user's connection stands. Persisted (the store's single record per connection).</summary>
    public enum ConnectionState
    {
        /// <summary>Linked: the stored tokens are the newest the server issued.</summary>
        Linked,
        /// <summary>A refresh was sent with the stored refresh token and its answer is not known yet (persisted BEFORE sending).</summary>
        RefreshInFlight,
        /// <summary>The connection cannot continue: the person links again (a new device code).</summary>
        NeedsRelink,
        /// <summary>
        /// The person unlinked this server (J1a): the tokens are gone from the connection, nothing is journaled as exportable
        /// and nothing is sent until they link again.
        /// </summary>
        Unlinked,
    }

    /// <summary>The stored state of one connection: tokens live here only (never in configuration, logs or diagnostics).</summary>
    public sealed class ConnectionRecord
    {
        public ConnectionState State { get; set; }
        public string AccessToken { get; set; } = "";
        public DateTimeOffset AccessExpiresAt { get; set; }
        public string RefreshToken { get; set; } = "";
        public string Scope { get; set; } = "";

        /// <summary>The Movie Paradise username, shown before sync is enabled.</summary>
        public string Username { get; set; } = "";

        /// <summary>The Movie Paradise account behind the link (GET /v1/me "id"): every journal row of the link is owned by it.</summary>
        public long Account { get; set; }

        /// <summary>The OAuth family (GET /v1/me "credential.id"), for diagnostics; a refresh keeps it.</summary>
        public long Family { get; set; }

        /// <summary>
        /// The link's local generation, assigned by the journal's link transition before the first API call (a new
        /// device-code link increments it; a refresh keeps it). Write receipts are per token, so a request frozen
        /// under one generation is never replayed under another: it is reconciled instead.
        /// </summary>
        public long Generation { get; set; }

        public ConnectionRecord Copy() => (ConnectionRecord)MemberwiseClone();

        /// <summary>The link this record is: its account and generation.</summary>
        public LinkBinding Binding => new LinkBinding(Account, Generation);
    }

    /// <summary>
    /// The link a request was prepared for (C4 step 0): the Movie Paradise account and the journal's link generation.
    /// A token is handed out only for the link the caller expects, so nothing prepared under one link goes out under
    /// another.
    /// </summary>
    public readonly struct LinkBinding : IEquatable<LinkBinding>
    {
        public LinkBinding(long account, long generation)
        {
            Account = account;
            Generation = generation;
        }

        public long Account { get; }
        public long Generation { get; }

        public bool Equals(LinkBinding other) => Account == other.Account && Generation == other.Generation;
        public override bool Equals(object? obj) => obj is LinkBinding other && Equals(other);
        public override int GetHashCode() => unchecked((int)(Account * 397) ^ (int)Generation);
        public override string ToString() => $"account {Account}, generation {Generation}";
    }

    /// <summary>The stored link is no longer the one the caller prepared its request for: nothing may be sent.</summary>
    public sealed class LinkChangedException : Exception
    {
        public LinkChangedException(LinkBinding expected, LinkBinding stored)
            : base($"the link changed: expected {expected}, stored {stored}")
        {
            Expected = expected;
            Stored = stored;
        }

        public LinkBinding Expected { get; }
        public LinkBinding Stored { get; }
    }

    /// <summary>The connection's storage: Save replaces the whole record atomically (one transaction).</summary>
    public interface IConnectionStore
    {
        Task<ConnectionRecord?> LoadAsync(CancellationToken ct);
        Task SaveAsync(ConnectionRecord record, CancellationToken ct);
    }

    /// <summary>A token endpoint answer's token set.</summary>
    public sealed class TokenResponse
    {
        [JsonPropertyName("access_token")] public string? AccessToken { get; set; }
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("refresh_token")] public string? RefreshToken { get; set; }
        [JsonPropertyName("scope")] public string? Scope { get; set; }

        /// <summary>
        /// The complete token set of a 2xx answer, or null when the answer is not one (malformed JSON, a missing or
        /// empty token, a non-positive lifetime): such an answer is never stored or used.
        /// </summary>
        public static TokenResponse? Read(ApiAnswer answer)
        {
            if (answer.Kind != AnswerKind.Ok)
            {
                return null;
            }
            TokenResponse? t;
            try
            {
                t = answer.Json<TokenResponse>();
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
            if (t == null || string.IsNullOrWhiteSpace(t.AccessToken) || string.IsNullOrWhiteSpace(t.RefreshToken) || t.ExpiresIn <= 0)
            {
                return null;
            }
            return t;
        }
    }

    public sealed class NeedsRelinkException : Exception
    {
        public NeedsRelinkException(string message) : base(message) { }
    }

    /// <summary>
    /// The one place a connection's tokens are refreshed (the plan's token rules). Every refresh spends the stored
    /// refresh token and presenting a spent one ends the connection, so: one refresh at a time, under one lock; the
    /// in-flight state persisted before the request; the complete new set persisted atomically before anyone uses it;
    /// no retry of a refresh whose answer is unknown (a restart in flight, a lost answer, a 503, an incomplete or
    /// malformed answer: NeedsRelink). Only a 429 temporarily_unavailable (the platform's limiter, before
    /// forwarding: nothing spent) keeps the stored token for a later attempt.
    /// </summary>
    public sealed class TokenCoordinator
    {
        /// <summary>Access tokens are refreshed this long before they expire.</summary>
        public static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(60);

        private readonly IConnectionStore _store;
        private readonly PlatformTransport _transport;
        private readonly string _clientId;
        private readonly string _resource;
        private readonly Func<DateTimeOffset> _now;
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        public TokenCoordinator(IConnectionStore store, PlatformTransport transport, string clientId, string resource, Func<DateTimeOffset>? now = null)
        {
            _store = store;
            _transport = transport;
            _clientId = clientId;
            _resource = resource;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>
        /// Called once at start: a record left in RefreshInFlight means the process died with a refresh outstanding,
        /// whose new tokens were never stored: the connection is over.
        /// </summary>
        public async Task RecoverAsync(CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var rec = await _store.LoadAsync(ct).ConfigureAwait(false);
                if (rec != null && rec.State == ConnectionState.RefreshInFlight)
                {
                    rec.State = ConnectionState.NeedsRelink;
                    await _store.SaveAsync(rec, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>
        /// A usable access token of the <paramref name="expected"/> link, refreshing it first when it is about to expire
        /// (or <paramref name="force"/> after a 401). It refuses (<see cref="LinkChangedException"/>) unless the stored
        /// connection is that link, before anything is minted or sent; a link that needs relinking refuses with
        /// <see cref="NeedsRelinkException"/>.
        /// </summary>
        public async Task<string> AccessTokenAsync(LinkBinding expected, bool force, CancellationToken ct)
        {
            await _lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var rec = await _store.LoadAsync(ct).ConfigureAwait(false);
                if (rec == null || rec.State != ConnectionState.Linked)
                {
                    throw new NeedsRelinkException("the connection is not linked");
                }
                if (!rec.Binding.Equals(expected))
                {
                    throw new LinkChangedException(expected, rec.Binding);
                }
                if (!force && rec.AccessExpiresAt - _now() > RefreshMargin)
                {
                    return rec.AccessToken;
                }
                var spent = rec.RefreshToken;
                rec.State = ConnectionState.RefreshInFlight;
                await _store.SaveAsync(rec, ct).ConfigureAwait(false);
                var answer = await _transport.PostFormAsync("oauth/token", new[]
                {
                    new KeyValuePair<string, string>("grant_type", "refresh_token"),
                    new KeyValuePair<string, string>("refresh_token", spent),
                    new KeyValuePair<string, string>("client_id", _clientId),
                    new KeyValuePair<string, string>("resource", _resource),
                }, CancellationToken.None).ConfigureAwait(false);
                if (answer.Kind == AnswerKind.Ok)
                {
                    var t = TokenResponse.Read(answer);
                    if (t != null)
                    {
                        var next = rec.Copy();
                        next.State = ConnectionState.Linked;
                        next.AccessToken = t.AccessToken!;
                        next.RefreshToken = t.RefreshToken!;
                        next.AccessExpiresAt = _now().AddSeconds(t.ExpiresIn);
                        if (!string.IsNullOrEmpty(t.Scope))
                        {
                            next.Scope = t.Scope!;
                        }
                        await _store.SaveAsync(next, CancellationToken.None).ConfigureAwait(false);
                        return next.AccessToken;
                    }
                }
                else if (answer.Status == 429 && answer.ErrorCode == "temporarily_unavailable")
                {
                    // Refused by the platform's OAuth limiter before the request was forwarded: nothing was spent,
                    // keep the stored token. A 503 is NOT this: the platform also answers 503 when the exchange's
                    // answer was lost after it may have committed (r24), so it falls through to NeedsRelink.
                    rec.State = ConnectionState.Linked;
                    await _store.SaveAsync(rec, CancellationToken.None).ConfigureAwait(false);
                    throw new TemporarilyUnavailableException(answer.Headers.RetryAfter ?? TimeSpan.FromSeconds(30));
                }
                // invalid_grant, a lost answer, anything unexpected: the refresh token may be spent.
                rec.State = ConnectionState.NeedsRelink;
                await _store.SaveAsync(rec, CancellationToken.None).ConfigureAwait(false);
                throw new NeedsRelinkException("the refresh did not complete: link again");
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    public sealed class TemporarilyUnavailableException : Exception
    {
        public TemporarilyUnavailableException(TimeSpan retryAfter) : base("the Movie Paradise sign-in service is busy")
        {
            RetryAfter = retryAfter;
        }

        public TimeSpan RetryAfter { get; }
    }

    /// <summary>The device grant's start (RFC 8628 as api-v1.md describes it).</summary>
    public sealed class DeviceAuthorization
    {
        [JsonPropertyName("device_code")] public string DeviceCode { get; set; } = "";
        [JsonPropertyName("user_code")] public string UserCode { get; set; } = "";
        [JsonPropertyName("verification_uri")] public string VerificationUri { get; set; } = "";
        [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
        [JsonPropertyName("interval")] public int Interval { get; set; }
    }

    public enum DevicePollResult
    {
        /// <summary>Not approved yet: poll again after <see cref="DevicePoller.Interval"/>.</summary>
        Pending,
        /// <summary>Approved: the tokens are in the answer.</summary>
        Approved,
        /// <summary>Declined, expired, or refused for good: start over with a new code.</summary>
        Ended,
    }

    /// <summary>
    /// The device grant's polling rules: wait the interval between polls; slow_down adds 5 seconds for good;
    /// authorization_pending waits; access_denied and expired_token end it; a busy server waits its Retry-After.
    /// The user code and the address are shown separately (never a link with the code in it).
    /// </summary>
    public sealed class DevicePoller
    {
        private readonly DateTimeOffset _deadline;

        public DevicePoller(DeviceAuthorization start, DateTimeOffset now)
        {
            Interval = TimeSpan.FromSeconds(Math.Max(start.Interval, 5));
            NextWait = Interval;
            _deadline = now.AddSeconds(start.ExpiresIn);
        }

        /// <summary>The polling interval (slow_down raises it for good).</summary>
        public TimeSpan Interval { get; private set; }

        /// <summary>How long to wait before the next poll (the interval, or longer once when the server is busy).</summary>
        public TimeSpan NextWait { get; private set; }

        public bool Expired(DateTimeOffset now) => now >= _deadline;

        /// <summary>The approved token set (after <see cref="DevicePollResult.Approved"/>).</summary>
        public TokenResponse? Tokens { get; private set; }

        /// <summary>Classifies one token-endpoint answer to a device-code poll.</summary>
        public DevicePollResult OnAnswer(ApiAnswer answer)
        {
            NextWait = Interval;
            if (answer.Kind == AnswerKind.Ok)
            {
                // Approved only with a complete token set; a malformed 2xx may have redeemed the code: end it.
                Tokens = TokenResponse.Read(answer);
                return Tokens != null ? DevicePollResult.Approved : DevicePollResult.Ended;
            }
            switch (answer.ErrorCode)
            {
                case "authorization_pending":
                    return DevicePollResult.Pending;
                case "slow_down":
                    Interval += TimeSpan.FromSeconds(5);
                    NextWait = Interval;
                    return DevicePollResult.Pending;
                case "temporarily_unavailable" when answer.Status == 429:
                    // The limiter refused before forwarding: the code was not looked at.
                    if (answer.Headers.RetryAfter.HasValue && answer.Headers.RetryAfter.Value > Interval)
                    {
                        NextWait = answer.Headers.RetryAfter.Value;
                    }
                    return DevicePollResult.Pending;
            }
            // A lost answer while polling: the device code is single-use once approved, and the approval may have
            // been redeemed by the lost request, so the code is not polled again (the person links again).
            return DevicePollResult.Ended;
        }
    }
}
