using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>
    /// Live scrobbles (C4 design v4, step 7): start, progress, pause and resume, best effort and never journaled (the
    /// stop is the journaled completion, step 3). An event is sent only for a play whose route is Scrobble, that covers
    /// one item, whose target is confirmed (Ready) and that has not reached its completion attempt, and only under the
    /// PLAY's own link: its account and generation, re-read with the connection before the send and bound to the token
    /// (r31 #2). A relink of any kind ends a play's live traffic; a Free play stays silent even if its user upgrades
    /// mid-play (the route is fixed at start). Progress goes at most every 15 seconds; a failed event is dropped.
    /// </summary>
    public sealed class LiveScrobbler
    {
        public static readonly TimeSpan ProgressEvery = TimeSpan.FromSeconds(15);

        private readonly ISqlDatabase _db;
        private readonly Scope _scope;
        private readonly BoundSender _sender;
        private readonly IdentityResolver _resolver;
        private readonly Pacer _pacer;
        private readonly IMediaServerHost _host;
        private readonly string _playerId;
        private readonly Func<DateTimeOffset> _now;
        private readonly ConcurrentQueue<PlaybackEvent> _queue = new ConcurrentQueue<PlaybackEvent>();
        private readonly HashSet<string> _silenced = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> _lastProgress = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        public LiveScrobbler(ISqlDatabase db, Scope scope, BoundSender sender, IdentityResolver resolver, Pacer pacer, IMediaServerHost host,
            string playerId, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _scope = scope;
            _sender = sender;
            _resolver = resolver;
            _pacer = pacer;
            _host = host;
            _playerId = playerId;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        /// <summary>Queues a live event from the host's thread (no I/O). Stops are journaled by intake, not here.</summary>
        public void Enqueue(PlaybackEvent e)
        {
            if (e.Kind != PlaybackEventKind.Stopped && e.UserId == _scope.ServerUser)
            {
                _queue.Enqueue(e);
            }
        }

        /// <summary>Sends the queued events under the user's link gate; returns how many were sent.</summary>
        /// <summary>Drops the queued live events (J1a #1: reporting is off; nothing of it is ever sent later). Returns how many.</summary>
        public int Discard()
        {
            var n = 0;
            while (_queue.TryDequeue(out _))
            {
                n++;
            }
            return n;
        }

        public async Task<int> DrainAsync(GateHold hold, CancellationToken ct)
        {
            hold.Require(_scope.ServerUser);
            var sent = 0;
            while (_queue.TryDequeue(out var e))
            {
                if (_silenced.Contains(e.PlaySessionId))
                {
                    continue;
                }
                if (e.Kind == PlaybackEventKind.Progress && _lastProgress.TryGetValue(e.PlaySessionId, out var last) && e.At - last < ProgressEvery)
                {
                    continue;
                }
                var (link, silence) = Eligible(e);
                if (silence)
                {
                    _silenced.Add(e.PlaySessionId);
                    continue;
                }
                if (link == null || !TraktRules.SyncAllowed(_host.TraktState(_scope.ServerUser)) || _pacer.NotBefore(RequestClass.Scrobble) > _now())
                {
                    continue;
                }
                var target = e.Item.Kind == ServerItemKind.Movie
                    ? await _resolver.TitleAsync(hold, link.Value, "movie", e.Item.Ids, ct).ConfigureAwait(false)
                    : await _resolver.EpisodeAsync(hold, link.Value, e.Item.SeriesIds, new ServerEpisode(e.ItemId, e.Item.Ids, e.Item.Season, e.Item.Number), ct)
                        .ConfigureAwait(false);
                if (target.Kind == ResolutionKind.Review)
                {
                    _silenced.Add(e.PlaySessionId);
                    continue;
                }
                if (target.Kind != ResolutionKind.Ready)
                {
                    continue; // not confirmed yet: nothing live goes out for an unconfirmed target
                }
                ApiAnswer answer;
                try
                {
                    answer = await _sender.SendAsync(hold, link.Value, HttpMethod.Post, "v1/scrobble", Body(e, target), "mp-live-" + Guid.NewGuid().ToString("N"), ct)
                        .ConfigureAwait(false);
                }
                catch (LinkChangedException)
                {
                    _silenced.Add(e.PlaySessionId);
                    continue;
                }
                catch (NeedsRelinkException)
                {
                    _silenced.Add(e.PlaySessionId);
                    continue;
                }
                _pacer.Observe(RequestClass.Scrobble, answer);
                if (answer.Status == 403)
                {
                    _silenced.Add(e.PlaySessionId); // premium_required or integration_released: no more live events for it
                    continue;
                }
                if (answer.Kind == AnswerKind.Ok)
                {
                    sent++;
                    if (e.Kind == PlaybackEventKind.Progress)
                    {
                        _lastProgress[e.PlaySessionId] = e.At;
                    }
                }
            }
            return sent;
        }

        /// <summary>The play's own link when it may send live events now; silence = never again for this play.</summary>
        private (LinkBinding? Link, bool Silence) Eligible(PlaybackEvent e)
        {
            using (var tx = _db.Begin())
            {
                var conn = SqlConnectionStore.Load(tx, _scope.ServerUser);
                var play = Plays.Get(tx, _scope, e.PlaySessionId);
                tx.Commit();
                if (play == null)
                {
                    return (null, false); // the start is not journaled yet
                }
                if (conn == null || conn.Account != _scope.Account || conn.Generation != play.Generation || play.Route != CompletionRoute.Scrobble
                    || play.Multi || play.State != CompletionState.NotAttempted)
                {
                    return (null, true);
                }
                return (new LinkBinding(_scope.Account, play.Generation), false);
            }
        }

        private byte[] Body(PlaybackEvent e, Resolution target)
        {
            var body = new Dictionary<string, object?>
            {
                ["action"] = e.Kind == PlaybackEventKind.Started ? "start" : e.Kind == PlaybackEventKind.Paused ? "pause"
                    : e.Kind == PlaybackEventKind.Resumed ? "resume" : "progress",
                ["occurredAt"] = e.At.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                ["playerId"] = _playerId,
                ["sessionId"] = e.PlaySessionId,
                ["positionMs"] = e.PositionMs,
                ["target"] = target.EpisodeRef == null
                    ? new Dictionary<string, object?> { ["movieRef"] = target.Ref }
                    : new Dictionary<string, object?> { ["showRef"] = target.Ref, ["episodeRef"] = target.EpisodeRef },
            };
            if (e.DurationMs != null)
            {
                body["durationMs"] = e.DurationMs;
            }
            return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        }
    }
}
