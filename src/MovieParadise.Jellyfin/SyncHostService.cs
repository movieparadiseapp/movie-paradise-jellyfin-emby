using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.Sqlite;

namespace MovieParadise.Jellyfin
{
    /// <summary>
    /// The plugin's runtime on Jellyfin (Phase J2 #5): the journal in the plugin's data folder, the engine's runtime, and the
    /// server's events turned into the engine's. Handlers never do network work and never throw into the server.
    /// </summary>
    public sealed class SyncHostService : IHostedService
    {
        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly ISessionManager _sessions;
        private readonly IApplicationPaths _paths;
        private readonly IServerApplicationHost _server;
        private readonly IHttpClientFactory _http;
        private readonly ILogger<SyncHostService> _log;
        private readonly PlaybackStates _playback = new PlaybackStates();
        private JellyfinMediaServer? _host;

        public SyncHostService(ILibraryManager library, IUserManager users, IUserDataManager userData, ISessionManager sessions, IApplicationPaths paths,
            IServerApplicationHost server, IHttpClientFactory http, ILogger<SyncHostService> log)
        {
            _library = library;
            _users = users;
            _userData = userData;
            _sessions = sessions;
            _paths = paths;
            _server = server;
            _http = http;
            _log = log;
        }

        /// <summary>The engine's runtime (null until the service has started).</summary>
        public SyncRuntime? Runtime { get; private set; }

        /// <summary>
        /// The link settings this process runs with, read once at start (r63: every token of a run refreshes with the client and
        /// resource it was minted for; a change applies after a restart).
        /// </summary>
        public LinkOptions Options { get; private set; } = new LinkOptions();

        public Task StartAsync(CancellationToken cancellationToken)
        {
            var plugin = Plugin.Instance ?? throw new InvalidOperationException("the Movie Paradise plugin is not loaded");
            var config = plugin.Configuration;
            var db = new SqliteJournal(Path.Combine(plugin.DataFolderPath, "journal.db"));
            Schema.Migrate(db);
            _host = new JellyfinMediaServer(_library, _users, _userData, _sessions, _paths);
            var apiBase = config.ApiBase.EndsWith("/", StringComparison.Ordinal) ? config.ApiBase : config.ApiBase + "/";
            var transport = new PlatformTransport(_http.CreateClient("MovieParadise"), new Uri(apiBase), "MovieParadise-Jellyfin/" + plugin.Version);
            Options = ReadOptions();
            var options = Options;
            Runtime = new SyncRuntime(db, _host, transport, () => options, HostProfile.Jellyfin, "jellyfin-" + _server.SystemId,
                (user, e) => _log.LogWarning(e, "Movie Paradise sync for user {User} failed; it is tried again", user));
            _sessions.PlaybackStart += OnPlaybackStart;
            _sessions.PlaybackProgress += OnPlaybackProgress;
            _sessions.PlaybackStopped += OnPlaybackStopped;
            _userData.UserDataSaved += OnUserDataSaved;
            _library.ItemAdded += OnItemAdded;
            Runtime.Start();
            return Task.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _sessions.PlaybackStart -= OnPlaybackStart;
            _sessions.PlaybackProgress -= OnPlaybackProgress;
            _sessions.PlaybackStopped -= OnPlaybackStopped;
            _userData.UserDataSaved -= OnUserDataSaved;
            _library.ItemAdded -= OnItemAdded;
            if (Runtime != null)
            {
                await Runtime.StopAsync().ConfigureAwait(false);
            }
        }

        private LinkOptions ReadOptions()
        {
            var config = Plugin.Instance!.Configuration;
            return new LinkOptions
            {
                ClientId = config.ClientIdOverride.Length > 0 ? config.ClientIdOverride : Plugin.BuiltClientId,
                Resource = config.Resource,
                InstallationId = _server.SystemId,
                Label = config.Label.Length > 0 ? config.Label : _server.FriendlyName,
            };
        }

        private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e) =>
            Guarded("playback start", () => Playback(e, s => _playback.Start(s), false, false));

        private void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) =>
            Guarded("playback progress", () => Playback(e, s => _playback.Progress(s, e.IsPaused), false, false));

        private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e) =>
            Guarded("playback stop", () => Playback(e, s => _playback.Stop(s), true, e.PlayedToCompletion));

        private void Playback(PlaybackProgressEventArgs e, Func<string, PlaybackEventKind> kindOf, bool stop, bool completed)
        {
            if (Runtime == null || e.Item == null || JellyfinMapping.KindOf(e.Item) == null || e.Users == null)
            {
                return;
            }
            foreach (var user in e.Users)
            {
                var view = JellyfinMapping.View(e.Item, _userData.GetUserData(user, e.Item));
                if (view == null)
                {
                    continue;
                }
                // A play is identified by its client's play id only (r65): without one, its start, its repeated stops and the
                // next play of the item cannot be told apart, so it is never journaled; a finished one is reported for review.
                var session = e.PlaySessionId;
                if (string.IsNullOrEmpty(session))
                {
                    var position = e.PlaybackPositionTicks ?? 0;
                    if (stop && (completed || (e.Item.RunTimeTicks > 0 && position * 10 >= e.Item.RunTimeTicks.Value * 9)))
                    {
                        Runtime.ReportUnidentifiedPlay(JellyfinMapping.Id(user.Id), view);
                    }
                    continue;
                }
                var kind = kindOf(session + "|" + JellyfinMapping.Id(user.Id)); // pause state per play and user (one event can carry several)
                Runtime.OnPlayback(new PlaybackEvent
                {
                    Kind = kind, UserId = JellyfinMapping.Id(user.Id), ItemId = view.ItemId, PlaySessionId = session, DeviceId = e.DeviceId,
                    PositionMs = (e.PlaybackPositionTicks ?? 0) / TimeSpan.TicksPerMillisecond,
                    DurationMs = e.Item.RunTimeTicks == null ? (long?)null : e.Item.RunTimeTicks.Value / TimeSpan.TicksPerMillisecond,
                    PlayedToCompletion = completed, At = DateTimeOffset.UtcNow, Item = view,
                    CoveredEpisodes = Intake.IsMulti(view) ? JellyfinMapping.Covered(e.Item) : null,
                });
            }
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e) => Guarded("user data", () =>
        {
            if (Runtime == null || e.Item == null || e.UserData == null)
            {
                return;
            }
            var view = JellyfinMapping.View(e.Item, e.UserData);
            if (view == null)
            {
                return;
            }
            var own = OwnSaves.Current;
            Runtime.OnUserData(new UserDataSaved
            {
                UserId = JellyfinMapping.Id(e.UserId), ItemId = view.ItemId, Reason = JellyfinMapping.Reason(e.SaveReason), Data = view.UserData!,
                At = DateTimeOffset.UtcNow, Item = view, OwnSave = own != null, Applications = own ?? Array.Empty<Guid>(),
            });
        });

        private void OnItemAdded(object? sender, ItemChangeEventArgs e) => Guarded("item added", () =>
        {
            if (Runtime == null || _host == null || e.Item == null || JellyfinMapping.KindOf(e.Item) == null)
            {
                return;
            }
            foreach (var user in Runtime.ConnectedUsers())
            {
                if (!Guid.TryParse(user, out var id))
                {
                    continue;
                }
                var data = _host.DataOf(id, e.Item);
                var view = data == null ? null : JellyfinMapping.View(e.Item, data);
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
                _log.LogError(e, "Movie Paradise could not journal a {What} event", what);
            }
        }
    }
}
