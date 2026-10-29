using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;

namespace MovieParadise.Spike.Emby
{
    public static class EventLog
    {
        static readonly object Gate = new object();

        public static string PathOf() => Path.Combine(Plugin.Instance!.DataFolderPath, "events.jsonl");

        public static void Write(string kind, object payload)
        {
            var line = JsonSerializer.Serialize(new { at = DateTime.UtcNow.ToString("O"), kind, payload });
            lock (Gate)
            {
                Directory.CreateDirectory(Plugin.Instance!.DataFolderPath);
                File.AppendAllText(PathOf(), line + "\n");
            }
        }

        public static object ItemOf(BaseItem? item) => item is null ? (object)new { } : new
        {
            id = item.InternalId,
            guid = item.Id,
            type = item.GetType().Name,
            name = item.Name,
            providerIds = item.ProviderIds,
            season = item.ParentIndexNumber,
            episode = item.IndexNumber,
            episodeEnd = (item as Episode)?.IndexNumberEnd,
            seriesProviderIds = (item as Episode)?.Series?.ProviderIds,
            runTimeTicks = item.RunTimeTicks,
        };
    }

    /// <summary>Subscribes to playback and user-data events and logs each with its ordering.</summary>
    public sealed class EntryPoint : IServerEntryPoint
    {
        readonly ISessionManager _sessions;
        readonly IUserDataManager _userData;
        long _seq;

        public EntryPoint(ISessionManager sessions, IUserDataManager userData)
        {
            _sessions = sessions;
            _userData = userData;
        }

        public void Run()
        {
            EventLog.Write("start", new { probe = MovieParadise.Spike.Probe.Describe() });
            _sessions.PlaybackStart += OnStart;
            _sessions.PlaybackProgress += OnProgress;
            _sessions.PlaybackStopped += OnStopped;
            _userData.UserDataSaved += OnSaved;
        }

        public void Dispose()
        {
            _sessions.PlaybackStart -= OnStart;
            _sessions.PlaybackProgress -= OnProgress;
            _sessions.PlaybackStopped -= OnStopped;
            _userData.UserDataSaved -= OnSaved;
            EventLog.Write("stop", new { });
        }

        void OnStart(object? s, PlaybackProgressEventArgs e) => Log("playbackStart", e, null);

        void OnProgress(object? s, PlaybackProgressEventArgs e) => Log("playbackProgress", e, null);

        void OnStopped(object? s, PlaybackStopEventArgs e) => Log("playbackStopped", e, new { e.PlayedToCompletion });

        void Log(string kind, PlaybackProgressEventArgs e, object? extra)
        {
            EventLog.Write(kind, new
            {
                seq = Interlocked.Increment(ref _seq),
                users = e.Users?.Select(u => new { u.InternalId, u.Name }),
                item = EventLog.ItemOf(e.Item),
                positionTicks = e.PlaybackPositionTicks,
                e.IsPaused,
                e.IsAutomated,
                e.PlaySessionId,
                e.DeviceId,
                e.ClientName,
                e.MediaSourceId,
                eventName = e.EventName.ToString(),
                extra,
            });
        }

        void OnSaved(object? s, UserDataSaveEventArgs e)
        {
            var d = e.UserData;
            EventLog.Write("userDataSaved", new
            {
                seq = Interlocked.Increment(ref _seq),
                user = e.User?.Name,
                userId = e.User?.InternalId,
                reason = e.SaveReason.ToString(),
                item = EventLog.ItemOf(e.Item),
                data = d is null ? null : new { d.Played, d.PlayCount, d.LastPlayedDate, d.IsFavorite, d.Rating, d.PlaybackPositionTicks, d.RatingLastModified, d.PlaystateLastModified, d.HideFromResume },
            });
        }
    }
}
