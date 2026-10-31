using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>
    /// One server user's sync pass (C4a), all under the user's link gate: the capabilities (hourly: may this token
    /// scrobble), the feed into the replica, then, once a complete replica exists, planning and the outbox, then the
    /// queued live events. The parts are built for the link's account and rebuilt when it changes. A link that needs
    /// relinking (or a released claim) stops the pass: nothing is sent until the person links again.
    /// </summary>
    public sealed class UserSync
    {
        public static readonly TimeSpan FeedEvery = TimeSpan.FromMinutes(5);
        public static readonly TimeSpan CapabilitiesEvery = TimeSpan.FromHours(1);

        /// <summary>While the API has a service switched off, its capabilities are read this often (and never sooner than
        /// <see cref="CapabilitiesRetry"/> after a failed read), so held work resumes soon after the switch is back.</summary>
        public static readonly TimeSpan CapabilitiesWhileOff = TimeSpan.FromMinutes(5);

        public static readonly TimeSpan CapabilitiesRetry = TimeSpan.FromMinutes(1);

        private readonly ISqlDatabase _db;
        private readonly string _serverUser;
        private readonly PlatformTransport _transport;
        private readonly TokenCoordinator _tokens;
        private readonly IMediaServerHost _host;
        private readonly LinkGate _gate;
        private readonly string _playerId;
        private readonly Func<SyncSwitches> _switches;
        private readonly Func<ApplySwitches> _applySwitches;
        private readonly Func<bool> _enabled;
        private readonly Action _beforePass;
        private readonly Func<DateTimeOffset> _now;
        private readonly Random _jitter = new Random();
        private Parts? _parts;
        private volatile bool _scrobbleAllowed;
        // Until a capability answer says otherwise, both services are taken to be on (as before they were read).
        private volatile bool _writesAvailable = true;
        private volatile bool _scrobbleAvailable = true;
        private DateTimeOffset _capabilitiesAt = DateTimeOffset.MinValue;

        private sealed class Parts
        {
            public long Account;
            public Pacer Pacer = null!;
            public FeedFollower Feed = null!;
            public OutboundPlanner Planner = null!;
            public OutboxRunner Runner = null!;
            public LiveScrobbler Live = null!;
            public ServerApplier Applier = null!;
        }

        /// <param name="enabled">The user's sync switch (J1a #1: off = paused), read inside the link gate at each pass.</param>
        /// <param name="beforePass">Runs inside the link gate, outside any journal transaction, before each pass: the runtime
        /// takes its settings snapshot there (r60 #2), so the switches never open a transaction of their own mid-pass.</param>
        public UserSync(ISqlDatabase db, string serverUser, PlatformTransport transport, string clientId, string resource, IMediaServerHost host,
            LinkGate gate, string playerId, Func<SyncSwitches> switches, Func<DateTimeOffset>? now = null, Func<ApplySwitches>? applySwitches = null,
            Func<bool>? enabled = null, Action? beforePass = null)
        {
            _applySwitches = applySwitches ?? (() => new ApplySwitches());
            _enabled = enabled ?? (() => true);
            _beforePass = beforePass ?? (() => { });
            _db = db;
            _serverUser = serverUser;
            _transport = transport;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _tokens = new TokenCoordinator(new SqlConnectionStore(db, serverUser), transport, clientId, resource, _now);
            _host = host;
            _gate = gate;
            _playerId = playerId;
            _switches = switches;
        }

        /// <summary>Whether this user's token may scrobble (Premium), as last read; intake chooses play routes with it.</summary>
        public bool ScrobbleAllowed => _scrobbleAllowed;

        /// <summary>
        /// A restart's token recovery (J1b #1): a refresh persisted as in flight whose answer was never stored needs a relink.
        /// </summary>
        public Task RecoverTokensAsync(CancellationToken ct) => _tokens.RecoverAsync(ct);

        /// <summary>Queues a live playback event (from the host's thread); none while the API has scrobbling switched off:
        /// live events are of the moment, so one seen during the pause never goes later (r104).</summary>
        public void Live(PlaybackEvent e)
        {
            if (_writesAvailable && _scrobbleAvailable)
            {
                _parts?.Live.Enqueue(e);
            }
        }

        /// <summary>One pass; returns when the next should run (null: not linked, wait for a link).</summary>
        public async Task<DateTimeOffset?> RunOnceAsync(CancellationToken ct)
        {
            using (var hold = await _gate.EnterAsync(_serverUser, ct).ConfigureAwait(false))
            {
                _beforePass();
                if (!_enabled())
                {
                    return null; // paused: no pass until the person turns sync on again (a settings save wakes it)
                }
                ConnectionRecord? conn;
                using (var tx = _db.Begin())
                {
                    conn = SqlConnectionStore.Load(tx, _serverUser);
                    tx.Commit();
                }
                if (conn == null || conn.State != ConnectionState.Linked)
                {
                    return null;
                }
                var link = conn.Binding;
                var parts = PartsFor(conn.Account);
                var next = _now() + FeedEvery + TimeSpan.FromSeconds(_jitter.Next(0, 30));
                try
                {
                    await CapabilitiesAsync(hold, link, parts, ct).ConfigureAwait(false);
                    var feed = await parts.Feed.FollowAsync(hold, link, ct).ConfigureAwait(false);
                    if (feed.Kind == FeedRunKind.Wait)
                    {
                        next = Min(next, feed.NotBefore);
                    }
                    bool usable;
                    using (var tx = _db.Begin())
                    {
                        usable = Replica.Generations(tx, new Scope(_serverUser, conn.Account)).Current != 0;
                        tx.Commit();
                    }
                    // Interrupted server applications are resolved before EITHER direction decides anything (r48).
                    await parts.Applier.RecoverAsync(hold, ct).ConfigureAwait(false);
                    var reporting = _switches().ServerToMp;
                    if (usable && reporting)
                    {
                        // Outbound reconciliation reads the replica: only once a complete one exists. Off = incoming only (J1a #1):
                        // nothing is planned or sent; frozen requests wait and are revalidated when it is on again.
                        var planned = await parts.Planner.PlanAsync(hold, link, ct).ConfigureAwait(false);
                        if (planned != null)
                        {
                            next = Min(next, planned.Value);
                        }
                        var due = await parts.Runner.RunAsync(hold, link, ct, Availability(parts)).ConfigureAwait(false);
                        if (due != null)
                        {
                            next = Min(next, due.Value);
                        }
                    }
                    if (usable)
                    {
                        // Movie Paradise -> server (C4b), from the replica's complete title states.
                        var applied = await parts.Applier.ApplyAsync(hold, link, ct).ConfigureAwait(false);
                        if (applied != null)
                        {
                            next = Min(next, applied.Value);
                        }
                    }
                    if (reporting && _scrobbleAvailable && _writesAvailable)
                    {
                        await parts.Live.DrainAsync(hold, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        parts.Live.Discard(); // live events are of the moment: never kept for later
                    }
                    // Never sooner than a second from now: a pass that found nothing sendable never spins.
                    return next < _now().AddSeconds(1) ? _now().AddSeconds(1) : next;
                }
                catch (TemporarilyUnavailableException e)
                {
                    return _now() + e.RetryAfter;
                }
                catch (NeedsRelinkException)
                {
                    return null;
                }
                catch (LinkChangedException)
                {
                    return _now(); // the link changed behind the gate: start again with the stored one
                }
                catch (IntegrationReleasedException)
                {
                    // The claim is gone: the connection cannot continue until the person links again.
                    var released = conn.Copy();
                    released.State = ConnectionState.NeedsRelink;
                    await new SqlConnectionStore(_db, _serverUser).SaveAsync(released, CancellationToken.None).ConfigureAwait(false);
                    return null;
                }
            }
        }

        private Parts PartsFor(long account)
        {
            if (_parts != null && _parts.Account == account)
            {
                return _parts;
            }
            var scope = new Scope(_serverUser, account);
            var sender = new BoundSender(_serverUser, _tokens, _transport);
            var pacer = new Pacer(_now);
            var resolver = new IdentityResolver(_db, scope, sender, pacer, _now);
            _parts = new Parts
            {
                Account = account,
                Pacer = pacer,
                Feed = new FeedFollower(_db, scope, sender, pacer, _now),
                Planner = new OutboundPlanner(_db, scope, resolver, _host, _playerId, _switches, _now),
                Runner = new OutboxRunner(_db, scope, sender, pacer, _host, _now, resolver, _switches),
                Live = new LiveScrobbler(_db, scope, sender, resolver, pacer, _host, _playerId, _now),
                Applier = new ServerApplier(_db, scope, _host, sender, resolver, pacer, _applySwitches, _now),
            };
            _capabilitiesAt = DateTimeOffset.MinValue;
            return _parts;
        }

        private TimeSpan CapabilitiesInterval => _writesAvailable && _scrobbleAvailable ? CapabilitiesEvery : CapabilitiesWhileOff;

        /// <summary>The services as last read, and the next capability check: always in the future, also after a failed read.</summary>
        private ServiceAvailability Availability(Parts parts)
        {
            var at = _capabilitiesAt == DateTimeOffset.MinValue ? _now() : _capabilitiesAt + CapabilitiesInterval;
            var paced = parts.Pacer.NotBefore(RequestClass.Request);
            if (paced > at)
            {
                at = paced;
            }
            var soonest = _now() + CapabilitiesRetry;
            return new ServiceAvailability(_writesAvailable, _scrobbleAvailable, at < soonest ? soonest : at);
        }

        private async Task CapabilitiesAsync(GateHold hold, LinkBinding link, Parts parts, CancellationToken ct)
        {
            if (_now() - _capabilitiesAt < CapabilitiesInterval || parts.Pacer.NotBefore(RequestClass.Request) > _now())
            {
                return;
            }
            var sender = new BoundSender(_serverUser, _tokens, _transport);
            var answer = await sender.SendAsync(hold, link, HttpMethod.Get, "v1/capabilities", null, null, ct).ConfigureAwait(false);
            parts.Pacer.Observe(RequestClass.Request, answer);
            if (answer.Kind != AnswerKind.Ok)
            {
                return;
            }
            try
            {
                var root = JsonDocument.Parse(answer.Body).RootElement;
                _scrobbleAllowed = root.TryGetProperty("scrobble", out var s) && s.ValueKind == JsonValueKind.Object
                    && s.TryGetProperty("allowed", out var a) && a.ValueKind == JsonValueKind.True;
                // A service the answer names as not available is switched off (a rollback): its work waits (r101 #1).
                _writesAvailable = !Off(root, "writes");
                _scrobbleAvailable = !Off(root, "scrobble");
                _capabilitiesAt = _now();
            }
            catch (JsonException)
            {
                // A malformed answer: read again next pass.
            }
        }

        private static bool Off(JsonElement root, string service) =>
            root.TryGetProperty(service, out var v) && v.ValueKind == JsonValueKind.Object
            && v.TryGetProperty("available", out var a) && a.ValueKind == JsonValueKind.False;

        private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => b < a ? b : a;
    }
}
