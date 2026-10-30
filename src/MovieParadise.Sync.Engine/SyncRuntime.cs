using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>Where a server user's link stands, for the hosts' pages (J1b #4).</summary>
    public enum LinkState
    {
        NotLinked,
        Pending,
        Linked,
        NeedsRelink,
        Unlinked,
        Failed,
    }

    /// <summary>A server user's status (J1b #4).</summary>
    public sealed class UserStatus
    {
        public LinkState State { get; set; }
        public string? Username { get; set; }
        public LinkStart? Pending { get; set; }
        public string? Failure { get; set; }
        public TraktGate Trakt { get; set; }
        public UserSettings Settings { get; set; } = new UserSettings();
        public DateTimeOffset? LastPassAt { get; set; }
        public string? LastPassOutcome { get; set; }
        public int PendingReleases { get; set; }
        public int ReviewItems { get; set; }

        /// <summary>Played items classified Baseline (what "Bring my earlier watches from this server" would send, once each).</summary>
        public int BaselineCount { get; set; }

        /// <summary>The To Watch playlist's state (reserved, attempted, ready, review), or null before one exists.</summary>
        public string? ToWatch { get; set; }
    }

    /// <summary>
    /// One installation's sync (J1b #1): ONE UserSync per server user for the process's life (its token coordinator, pacer,
    /// capabilities and live queue survive wakes), the shared intake, and the link service. Startup looks after the union of
    /// users with a stored connection, an unfinished link attempt or a release obligation: token recovery, link-attempt
    /// recovery, release obligations (whatever the user's sync state), the baseline while it is not done, then the passes.
    /// </summary>
    public sealed class SyncRuntime
    {
        private readonly ISqlDatabase _db;
        private readonly IMediaServerHost _host;
        private readonly PlatformTransport _transport;
        private readonly Func<LinkOptions> _link;
        private readonly HostProfile _profile;
        private readonly string _playerId;
        private readonly Action<string, Exception> _log;
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        // One loop per user, created once (r60 #3): a Lazy stored by GetOrAdd runs its factory exactly once, and the factory
        // that lost a race never starts anything.
        private readonly ConcurrentDictionary<string, Lazy<UserLoop>> _loops = new ConcurrentDictionary<string, Lazy<UserLoop>>(StringComparer.Ordinal);
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private volatile bool _started;

        private sealed class UserLoop
        {
            public string User = "";
            public UserSync Sync = null!;
            public readonly SemaphoreSlim Signal = new SemaphoreSlim(0, 1);
            public Task Task = Task.CompletedTask;
            public DateTimeOffset? LastPassAt;
            public string? LastPassOutcome;
            public int Passes;

            /// <summary>The settings of the current pass: taken inside the link gate before it (r60 #2), read without a transaction.</summary>
            public volatile UserSettings Settings = new UserSettings();

            public void Wake()
            {
                try
                {
                    Signal.Release();
                }
                catch (SemaphoreFullException)
                {
                    // already signalled
                }
            }
        }

        public SyncRuntime(ISqlDatabase db, IMediaServerHost host, PlatformTransport transport, Func<LinkOptions> link, HostProfile profile, string playerId,
            Action<string, Exception>? log = null, Func<DateTimeOffset>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            _db = db;
            _host = host;
            _transport = transport;
            _link = link;
            _profile = profile;
            _playerId = playerId;
            _log = log ?? ((_, __) => { });
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _delay = delay ?? Task.Delay;
            Gate = new LinkGate();
            Links = new LinkService(db, transport, Gate, host, link, Wake, _now, _delay);
            Intake = new Intake(db, host, user => Existing(user)?.Sync.ScrobbleAllowed == true, profile);
        }

        public LinkGate Gate { get; }
        public LinkService Links { get; }
        public Intake Intake { get; }

        /// <summary>How long a wake waits for the burst it belongs to (events come in bursts).</summary>
        public TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>How soon a pass that threw is tried again.</summary>
        public TimeSpan ErrorRetry { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>Starts a loop for every user the journal says needs one.</summary>
        public void Start()
        {
            _started = true;
            foreach (var user in In(tx => RuntimeOwners.All(tx)))
            {
                Loop(user);
            }
        }

        /// <summary>Runs the user's pass within <see cref="Debounce"/> (a loop is started for a user that has none).</summary>
        public void Wake(string serverUser)
        {
            if (_started && !_stop.IsCancellationRequested)
            {
                Loop(serverUser).Wake();
            }
        }

        /// <summary>A playback event from the host's thread: journaled, queued live (when the user's runtime exists), and a wake.</summary>
        public void OnPlayback(PlaybackEvent e)
        {
            if (Intake.OnPlayback(e))
            {
                Existing(e.UserId)?.Sync.Live(e); // never for a play closed before its start, or another account's (r84)
            }
            Wake(e.UserId);
        }

        public void OnUserData(UserDataSaved e)
        {
            Intake.OnUserData(e);
            Wake(e.UserId);
        }

        public void OnItemAdded(string serverUser, ServerItemView item)
        {
            Intake.OnItemAdded(serverUser, item, _now());
            Wake(serverUser);
        }

        /// <summary>Stores the user's settings under the link gate, then wakes the user (a resumed sync runs at once).</summary>
        public async Task SaveSettingsAsync(string serverUser, UserSettings settings, CancellationToken ct)
        {
            await UserSettings.SaveAsync(_db, Gate, serverUser, settings, _profile, _now(), ct).ConfigureAwait(false);
            Wake(serverUser);
        }

        /// <summary>The person's "Bring my earlier watches from this server" (P-3): how many were brought in.</summary>
        public int BringEarlierWatches(string serverUser)
        {
            var conn = In(tx => SqlConnectionStore.Load(tx, serverUser));
            if (conn == null || conn.State != ConnectionState.Linked)
            {
                return 0;
            }
            var n = BaselinePass.BringEarlierWatches(_db, new Scope(serverUser, conn.Account), _now());
            Wake(serverUser);
            return n;
        }

        public UserStatus Status(string serverUser)
        {
            var status = In(tx =>
            {
                var conn = SqlConnectionStore.Load(tx, serverUser);
                var attempt = LinkAttempts.Latest(tx, serverUser);
                var s = new UserStatus
                {
                    Settings = UserSettings.Read(tx, serverUser, _profile),
                    PendingReleases = ReleaseObligations.Of(tx, serverUser).Count,
                    ReviewItems = Outbox.ForReview(tx, serverUser, 1000).Count(e => e.State == Outbox.Review)
                        + (int)tx.Query("SELECT COUNT(*) FROM conflicts WHERE server_user = $1 AND resolved_at IS NULL", serverUser)[0].Long(0)!.Value,
                    BaselineCount = (int)tx.Query("SELECT COUNT(*) FROM item_classification WHERE server_user = $1 AND class = $2",
                        serverUser, PlayedProvenance.Baseline.ToString())[0].Long(0)!.Value,
                    Username = conn?.Username,
                    ToWatch = Playlists.Get(tx, serverUser)?.State,
                };
                s.State = conn == null ? LinkState.NotLinked
                    : conn.State == ConnectionState.Unlinked ? LinkState.Unlinked
                    : conn.State == ConnectionState.NeedsRelink ? LinkState.NeedsRelink
                    : LinkState.Linked;
                if (attempt != null && attempt.Phase == LinkAttempts.Failed && (conn == null || conn.State != ConnectionState.Linked))
                {
                    s.State = LinkState.Failed;
                    s.Failure = attempt.Failure;
                }
                return s;
            });
            var pending = Links.PendingFor(serverUser);
            if (pending != null)
            {
                status.State = LinkState.Pending;
                status.Pending = pending;
            }
            status.Trakt = _host.TraktState(serverUser);
            var loop = Existing(serverUser);
            if (loop != null)
            {
                status.LastPassAt = loop.LastPassAt;
                status.LastPassOutcome = loop.LastPassOutcome;
            }
            return status;
        }

        /// <summary>
        /// The person's reset of a To Watch playlist in review (design v11, E2 item 6), after they deleted any stray copy: the
        /// next pass creates a new one. False when the playlist is not in review.
        /// </summary>
        public bool ResetToWatch(string serverUser)
        {
            var reset = In(tx =>
            {
                if (Playlists.Get(tx, serverUser)?.State != Playlists.Review)
                {
                    return false;
                }
                Playlists.Reset(tx, serverUser);
                return true;
            });
            if (reset)
            {
                Wake(serverUser);
            }
            return reset;
        }

        /// <summary>
        /// A finished playback the host cannot identify (r65: its client gave no play id, so its start, repeats and later plays
        /// cannot be told apart): journaled for the person to review, never sent.
        /// </summary>
        public void ReportUnidentifiedPlay(string serverUser, ServerItemView item)
        {
            In(tx =>
            {
                var conn = SqlConnectionStore.Load(tx, serverUser);
                if (conn != null && conn.State != ConnectionState.Unlinked)
                {
                    Conflicts.Add(tx, new Scope(serverUser, conn.Account), item.ItemId, "unidentified_play",
                        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?> { ["v"] = 1, ["item"] = item.ItemId }), _now());
                }
                return 0;
            });
        }

        /// <summary>Server users with a stored connection (the hosts observe new items for them).</summary>
        public IReadOnlyList<string> ConnectedUsers() => In(tx => RuntimeOwners.Connected(tx));

        /// <summary>Wakes every user with a stored connection (a host's "sync now").</summary>
        public void WakeAll()
        {
            foreach (var user in ConnectedUsers())
            {
                Wake(user);
            }
        }

        /// <summary>The number of completed loop iterations of the user (tests wait on it).</summary>
        internal int PassesOf(string serverUser) => Existing(serverUser)?.Passes ?? 0;

        /// <summary>The user's single UserSync (tests and hosts check it is the same across wakes).</summary>
        internal UserSync? SyncOf(string serverUser) => Existing(serverUser)?.Sync;

        /// <summary>The user's loop if one was started (reads never start one).</summary>
        private UserLoop? Existing(string serverUser) => _loops.TryGetValue(serverUser, out var l) && l.IsValueCreated ? l.Value : null;

        /// <summary>Cancels every loop and the background polls, and waits for them (bounded).</summary>
        public async Task StopAsync(TimeSpan? bound = null)
        {
            _stop.Cancel();
            Links.Stop();
            var all = Task.WhenAll(_loops.Values.Where(l => l.IsValueCreated).Select(l => l.Value.Task));
            await Task.WhenAny(all, Task.Delay(bound ?? TimeSpan.FromSeconds(10))).ConfigureAwait(false);
        }

        private UserLoop Loop(string serverUser) => _loops.GetOrAdd(serverUser, user => new Lazy<UserLoop>(() =>
        {
            var o = _link();
            var loop = new UserLoop { User = user };
            loop.Sync = new UserSync(_db, user, _transport, o.ClientId, o.Resource, _host, Gate, _playerId,
                () => loop.Settings.Outbound(), _now, () => loop.Settings.Apply(), () => loop.Settings.SyncEnabled,
                () => loop.Settings = Settings(user));
            loop.Task = Task.Run(() => RunAsync(loop, _stop.Token));
            return loop;
        }, LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        private UserSettings Settings(string serverUser) => In(tx => UserSettings.Read(tx, serverUser, _profile));

        private async Task RunAsync(UserLoop loop, CancellationToken ct)
        {
            var first = true;
            while (!ct.IsCancellationRequested)
            {
                DateTimeOffset? next = null;
                try
                {
                    var conn = In(tx => SqlConnectionStore.Load(tx, loop.User));
                    if (first)
                    {
                        if (conn != null)
                        {
                            await loop.Sync.RecoverTokensAsync(ct).ConfigureAwait(false);
                        }
                        first = false;
                    }
                    next = await Links.RecoverAsync(loop.User, ct).ConfigureAwait(false);
                    var releases = await Links.WorkReleasesAsync(loop.User, ct).ConfigureAwait(false);
                    if (releases != null)
                    {
                        next = next == null || releases < next ? releases : next;
                    }
                    conn = In(tx => SqlConnectionStore.Load(tx, loop.User));
                    if (conn != null && conn.State == ConnectionState.Linked && !In(tx => BaselineState.Done(tx, loop.User)))
                    {
                        await BaselinePass.RunAsync(_host, _db, loop.User, _now, ct).ConfigureAwait(false);
                    }
                    var due = await loop.Sync.RunOnceAsync(ct).ConfigureAwait(false);
                    if (due != null)
                    {
                        next = next == null || due < next ? due : next;
                    }
                    loop.LastPassAt = _now();
                    loop.LastPassOutcome = "ok";
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _log(loop.User, e);
                    loop.LastPassAt = _now();
                    loop.LastPassOutcome = e.GetType().Name;
                    next = _now() + ErrorRetry;
                }
                Interlocked.Increment(ref loop.Passes);
                var wait = next == null ? Timeout.InfiniteTimeSpan : Clamp(next.Value - _now());
                try
                {
                    if (await loop.Signal.WaitAsync(wait, ct).ConfigureAwait(false) && Debounce > TimeSpan.Zero)
                    {
                        await _delay(Debounce, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private static TimeSpan Clamp(TimeSpan t) => t < TimeSpan.Zero ? TimeSpan.Zero : t > TimeSpan.FromHours(6) ? TimeSpan.FromHours(6) : t;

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
