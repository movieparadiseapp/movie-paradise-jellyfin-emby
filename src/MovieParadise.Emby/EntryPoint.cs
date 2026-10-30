using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.EmbySqlite;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Emby
{
    /// <summary>
    /// The plugin's runtime on Emby (Phase E2 item 2): the journal in the plugin's data folder (on the server's own SQLite),
    /// the engine's runtime with HostProfile.Emby, and the server's events turned into the engine's. Handlers never do network
    /// work and never throw into the server. Emby gives no reliable shutdown (Phase S): every journal step is durable when it
    /// happens, and Dispose stops best-effort.
    /// </summary>
    public sealed class EntryPoint : IServerEntryPoint
    {
        private static readonly HttpClient Http = new HttpClient();

        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly ISessionManager _sessions;
        private readonly IPlaylistManager _playlists;
        private readonly IServerApplicationHost _server;
        private readonly ILogger _log;
        private readonly PlaybackStates _playback = new PlaybackStates();
        private readonly ActivePlays _plays = new ActivePlays();
        private EmbyMediaServer? _host;

        public EntryPoint(ILibraryManager library, IUserManager users, IUserDataManager userData, ISessionManager sessions, IPlaylistManager playlists,
            IServerApplicationHost server, ILogManager logs)
        {
            _library = library;
            _users = users;
            _userData = userData;
            _sessions = sessions;
            _playlists = playlists;
            _server = server;
            _log = logs.GetLogger("MovieParadise");
        }

        /// <summary>The running entry point (the page services reach the runtime through it).</summary>
        public static EntryPoint? Instance { get; private set; }

        /// <summary>The engine's runtime (null until Run).</summary>
        public SyncRuntime? Runtime { get; private set; }

        /// <summary>The link settings this process runs with, read once at start (a change applies after a restart).</summary>
        public LinkOptions Options { get; private set; } = new LinkOptions();

        /// <summary>Why the plugin could not start in this process (null: it started, or is starting). The pages show it (D2).</summary>
        public static string? StartupFailure { get; private set; }

        public void Run()
        {
            StartupFailure = null;
            try
            {
                var plugin = Plugin.Instance ?? throw new InvalidOperationException("the Movie Paradise plugin is not loaded");
                var config = plugin.Configuration;
                var db = new EmbyJournal(Path.Combine(plugin.DataFolderPath, "journal.db"));
                Schema.Migrate(db);
                _host = new EmbyMediaServer(_library, _users, _userData, _sessions, _playlists, _plays);
                var apiBase = config.ApiBase.EndsWith("/", StringComparison.Ordinal) ? config.ApiBase : config.ApiBase + "/";
                var transport = new PlatformTransport(Http, new Uri(apiBase), "MovieParadise-Emby/" + plugin.Version);
                Options = new LinkOptions
                {
                    ClientId = config.ClientIdOverride.Length > 0 ? config.ClientIdOverride : Plugin.BuiltClientId,
                    Resource = config.Resource,
                    InstallationId = _server.SystemId,
                    Label = config.Label.Length > 0 ? config.Label : _server.FriendlyName,
                };
                var options = Options;
                Runtime = new SyncRuntime(db, _host, transport, () => options, HostProfile.Emby, "emby-" + _server.SystemId,
                    (user, e) => _log.ErrorException("Movie Paradise sync for user {0} failed; it is tried again", e, user));
                _sessions.PlaybackStart += OnPlaybackStart;
                _sessions.PlaybackProgress += OnPlaybackProgress;
                _sessions.PlaybackStopped += OnPlaybackStopped;
                _userData.UserDataSaved += OnUserDataSaved;
                _library.ItemAdded += OnItemAdded;
                Instance = this;
                Runtime.Start();
            }
            catch (Exception e)
            {
                _sessions.PlaybackStart -= OnPlaybackStart;
                _sessions.PlaybackProgress -= OnPlaybackProgress;
                _sessions.PlaybackStopped -= OnPlaybackStopped;
                _userData.UserDataSaved -= OnUserDataSaved;
                _library.ItemAdded -= OnItemAdded;
                // A runtime that got as far as starting is cancelled before it is dropped (r97): a callback already in flight
                // still holds it, and only a stopped runtime refuses to start a loop for it.
                try
                {
                    Runtime?.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    // Best effort: the start's own failure is what gets reported.
                }
                Runtime = null;
                StartupFailure = e.Message;
                _log.ErrorException("Movie Paradise could not start; the server runs on without it", e);
            }
        }

        /// <summary>Tests: forget a previous start's failure (it is per process).</summary>
        internal static void ResetStartupFailureForTests() => StartupFailure = null;

        public void Dispose()
        {
            _sessions.PlaybackStart -= OnPlaybackStart;
            _sessions.PlaybackProgress -= OnPlaybackProgress;
            _sessions.PlaybackStopped -= OnPlaybackStopped;
            _userData.UserDataSaved -= OnUserDataSaved;
            _library.ItemAdded -= OnItemAdded;
            try
            {
                Runtime?.StopAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                _log.ErrorException("Movie Paradise did not stop cleanly", e);
            }
        }

        private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e) =>
            Guarded("playback start", () => Playback(e, s => _playback.Start(s), false, false));

        private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) =>
            Guarded("playback progress", () => Playback(e, s => _playback.Progress(s, e.IsPaused), false, false));

        private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e) =>
            Guarded("playback stop", () => Playback(e, s => _playback.Stop(s), true, e.PlayedToCompletion));

        /// <summary>
        /// The plays in progress, for EVERY media type (audio included: its record may be the one an application writes, r82),
        /// before any filtering of what the engine journals.
        /// </summary>
        internal static void Track(ActivePlays plays, PlaybackProgressEventArgs e, bool stop)
        {
            if (e.Users == null || string.IsNullOrEmpty(e.PlaySessionId))
            {
                return;
            }
            foreach (var user in e.Users)
            {
                if (stop)
                {
                    plays.Stopped(user.InternalId, e.PlaySessionId);
                }
                else
                {
                    plays.Seen(user.InternalId, e.PlaySessionId);
                }
            }
        }

        /// <summary>One engine event per user of the play (an additional user included); automated server ticks are progress.</summary>
        private void Playback(PlaybackProgressEventArgs e, Func<string, PlaybackEventKind> kindOf, bool stop, bool completed)
        {
            Track(_plays, e, stop);
            if (Runtime == null || e.Item == null || EmbyMapping.KindOf(e.Item) == null || e.Users == null)
            {
                return;
            }
            foreach (var user in e.Users)
            {
                var session = e.PlaySessionId;
                var view = EmbyMapping.View(e.Item, _userData.GetUserData(user, e.Item));
                if (view == null)
                {
                    continue;
                }
                var userId = EmbyMapping.Id(user.InternalId);
                // A play is identified by its client's play id only (r65): without one, its start, its repeated stops and the
                // next play of the item cannot be told apart, so it is never journaled; a finished one is reported for review.
                if (string.IsNullOrEmpty(session))
                {
                    var position = e.PlaybackPositionTicks ?? 0;
                    if (stop && (completed || (e.Item.RunTimeTicks > 0 && position * 10 >= e.Item.RunTimeTicks.Value * 9)))
                    {
                        Runtime.ReportUnidentifiedPlay(userId, view);
                    }
                    continue;
                }
                var kind = kindOf(session + "|" + userId); // pause state per play and user (one event can carry several)
                Runtime.OnPlayback(new PlaybackEvent
                {
                    Kind = kind, UserId = userId, ItemId = view.ItemId, PlaySessionId = session, DeviceId = e.DeviceId,
                    PositionMs = (e.PlaybackPositionTicks ?? 0) / TimeSpan.TicksPerMillisecond,
                    DurationMs = e.Item.RunTimeTicks == null ? (long?)null : e.Item.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond,
                    PlayedToCompletion = completed, At = DateTimeOffset.UtcNow, Item = view,
                    CoveredEpisodes = Intake.IsMulti(view) ? EmbyMapping.Covered(e.Item) : null,
                });
            }
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e) => Guarded("user data", () =>
        {
            if (Runtime == null || e.Item == null || e.UserData == null || e.User == null)
            {
                return;
            }
            var view = EmbyMapping.View(e.Item, e.UserData);
            if (view == null)
            {
                return;
            }
            var own = OwnSaves.Current;
            // One "mark played" saves every alternate version (BaseItem.MarkPlayed): which one the person marked cannot be told
            // when they name different titles (design v11, E-e).
            var disagree = own == null && e.SaveReason == UserDataSaveReason.TogglePlayed && e.UserData.Played && e.Item is Video video
                && !EmbyMapping.VersionsAgree(e.Item, video.GetAlternateVersionIds(), id => _library.GetItemById(id));
            Runtime.OnUserData(new UserDataSaved
            {
                UserId = EmbyMapping.Id(e.User.InternalId), ItemId = view.ItemId, Reason = EmbyMapping.Reason(e.SaveReason), Data = view.UserData!,
                At = DateTimeOffset.UtcNow, Item = view, OwnSave = own != null, Applications = own ?? Array.Empty<Guid>(), VersionsDisagree = disagree,
            });
        });

        private void OnItemAdded(object? sender, ItemChangeEventArgs e) => Guarded("item added", () =>
        {
            if (Runtime == null || _host == null || e.Item == null || EmbyMapping.KindOf(e.Item) == null)
            {
                return;
            }
            foreach (var user in Runtime.ConnectedUsers())
            {
                if (!(EmbyMapping.ParseId(user) is long id))
                {
                    continue;
                }
                var data = _host.DataOf(id, e.Item);
                var view = data == null ? null : EmbyMapping.View(e.Item, data);
                if (view != null)
                {
                    Runtime.OnItemAdded(user, view);
                }
            }
        });

        private void Guarded(string what, Action work)
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                _log.ErrorException("Movie Paradise could not journal a {0} event", e, what);
            }
        }
    }
}
