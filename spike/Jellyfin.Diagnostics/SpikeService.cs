using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MovieParadise.Spike.Jellyfin;

public sealed class SpikeRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHostedService<SpikeService>();
    }
}

/// <summary>Subscribes to playback and user-data events and logs each with its ordering.</summary>
public sealed class SpikeService : IHostedService
{
    readonly ISessionManager _sessions;
    readonly IUserDataManager _userData;
    long _seq;

    public SpikeService(ISessionManager sessions, IUserDataManager userData)
    {
        _sessions = sessions;
        _userData = userData;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        EventLog.Write("start", new { probe = MovieParadise.Spike.Probe.Describe() });
        _sessions.PlaybackStart += OnPlaybackStart;
        _sessions.PlaybackProgress += OnPlaybackProgress;
        _sessions.PlaybackStopped += OnPlaybackStopped;
        _userData.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackStart -= OnPlaybackStart;
        _sessions.PlaybackProgress -= OnPlaybackProgress;
        _sessions.PlaybackStopped -= OnPlaybackStopped;
        _userData.UserDataSaved -= OnUserDataSaved;
        EventLog.Write("stop", new { });
        return Task.CompletedTask;
    }

    static object ItemOf(BaseItem? item) => item is null ? new { } : new
    {
        id = item.Id,
        type = item.GetType().Name,
        name = item.Name,
        providerIds = item.ProviderIds,
        season = (item as Episode)?.ParentIndexNumber,
        episode = item.IndexNumber,
        episodeEnd = (item as Episode)?.IndexNumberEnd,
        seriesProviderIds = (item as Episode)?.Series?.ProviderIds,
        runTimeTicks = item.RunTimeTicks,
    };

    void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e) => LogPlayback("playbackStart", e);

    void OnPlaybackProgress(object? sender, PlaybackProgressEventArgs e) => LogPlayback("playbackProgress", e);

    void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e) =>
        LogPlayback("playbackStopped", e, new { e.PlayedToCompletion });

    void LogPlayback(string kind, PlaybackProgressEventArgs e, object? extra = null)
    {
        EventLog.Write(kind, new
        {
            seq = Interlocked.Increment(ref _seq),
            users = e.Users.Select(u => new { u.Id, u.Username }),
            item = ItemOf(e.Item),
            positionTicks = e.PlaybackPositionTicks,
            e.IsPaused,
            e.PlaySessionId,
            e.DeviceId,
            e.DeviceName,
            e.ClientName,
            sessionId = e.Session?.Id,
            mediaSourceId = e.MediaSourceId,
            extra,
        });
    }

    void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        var d = e.UserData;
        EventLog.Write("userDataSaved", new
        {
            seq = Interlocked.Increment(ref _seq),
            e.UserId,
            reason = e.SaveReason.ToString(),
            item = ItemOf(e.Item),
            data = d is null ? null : new { d.Played, d.PlayCount, d.LastPlayedDate, d.IsFavorite, d.Rating, d.Likes, d.PlaybackPositionTicks },
        });
    }
}
