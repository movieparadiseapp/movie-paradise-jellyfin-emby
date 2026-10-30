using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;

namespace MovieParadise.Emby
{
    /// <summary>Emby's items and user data as the engine sees them (Phase E2). Ids are Emby's internal ids.</summary>
    internal static class EmbyMapping
    {
        public static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

        public static long? ParseId(string? id) =>
            id != null && long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : (long?)null;

        public static ServerItemKind? KindOf(BaseItem item) => item switch
        {
            Movie _ => ServerItemKind.Movie,
            Episode _ => ServerItemKind.Episode,
            Series _ => ServerItemKind.Series,
            _ => null,
        };

        /// <summary>An item's exact provider ids, parsed strictly: a non-numeric TMDB or TVDB id, or an IMDb id not "tt" + digits, is absent.</summary>
        public static ProviderIds Ids(IDictionary<string, string>? providerIds)
        {
            if (providerIds == null)
            {
                return new ProviderIds();
            }
            string? Get(string key) => providerIds.FirstOrDefault(kv => string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
            long? Number(string? v) => v != null && v.Length > 0 && v.Length <= 18 && v.All(c => c >= '0' && c <= '9')
                ? long.Parse(v, NumberStyles.None, CultureInfo.InvariantCulture) : (long?)null;
            var imdb = Get("Imdb");
            if (imdb != null && !(imdb.Length > 2 && imdb.StartsWith("tt", StringComparison.Ordinal) && imdb.Skip(2).All(c => c >= '0' && c <= '9')))
            {
                imdb = null;
            }
            return new ProviderIds(tvdb: Number(Get("Tvdb")), tmdb: Number(Get("Tmdb")), imdb: imdb);
        }

        /// <summary>Emby 4.9 user data has no likes (Phase S).</summary>
        public static ServerUserData Data(UserItemData d) => new ServerUserData
        {
            Played = d.Played, PlayCount = d.PlayCount, LastPlayedDate = d.LastPlayedDate?.ToUniversalTime(), IsFavorite = d.IsFavorite, Rating = d.Rating,
            PlaybackPositionTicks = d.PlaybackPositionTicks,
        };

        /// <summary>The engine's view of a movie, episode or series (null for anything else), with this user's data when given.</summary>
        public static ServerItemView? View(BaseItem item, UserItemData? data)
        {
            var kind = KindOf(item);
            if (kind == null)
            {
                return null;
            }
            var view = new ServerItemView
            {
                ItemId = Id(item.InternalId), Kind = kind.Value, Ids = Ids(item.ProviderIds),
                Runtime = item.RunTimeTicks == null ? (TimeSpan?)null : TimeSpan.FromTicks(item.RunTimeTicks.Value),
                UserData = data == null ? null : Data(data),
            };
            if (item is Episode ep)
            {
                var series = ep.Series;
                view.SeriesItemId = series == null ? null : Id(series.InternalId);
                view.SeriesIds = Ids(series?.ProviderIds);
                view.Season = ep.ParentIndexNumber;
                view.Number = ep.IndexNumber;
                view.NumberEnd = ep.IndexNumberEnd;
            }
            return view;
        }

        /// <summary>Emby keeps one id set per multi-episode file (the first episode's, Phase S): the others have none.</summary>
        public static IReadOnlyList<ProviderIds?> Covered(BaseItem item)
        {
            var ids = Ids(item.ProviderIds);
            if (item is Episode ep && ep.IndexNumber != null && ep.IndexNumberEnd != null && ep.IndexNumberEnd > ep.IndexNumber)
            {
                var list = new List<ProviderIds?> { ids };
                for (var n = ep.IndexNumber.Value + 1; n <= ep.IndexNumberEnd.Value; n++)
                {
                    list.Add(null);
                }
                return list;
            }
            return new ProviderIds?[] { ids };
        }

        /// <summary>Applies the engine's change to the user's data (null fields are left as they are).</summary>
        public static void Apply(UserItemData d, UserDataChange c)
        {
            if (c.Played != null)
            {
                d.Played = c.Played.Value;
            }
            if (c.PlayCount != null)
            {
                d.PlayCount = c.PlayCount.Value;
            }
            if (c.LastPlayedDate != null)
            {
                d.LastPlayedDate = c.LastPlayedDate.Value;
            }
            if (c.ClearLastPlayedDate)
            {
                d.LastPlayedDate = null;
            }
            if (c.IsFavorite != null)
            {
                d.IsFavorite = c.IsFavorite.Value;
            }
            if (c.Rating != null)
            {
                d.Rating = c.Rating;
            }
            if (c.ClearRating)
            {
                d.Rating = null;
            }
            if (c.PlaybackPositionTicks != null)
            {
                d.PlaybackPositionTicks = c.PlaybackPositionTicks.Value;
            }
        }

        /// <summary>The save reason our own projection uses (the callback it raises is ours whatever the reason).</summary>
        public static UserDataSaveReason SaveReasonOf(UserDataChange c) =>
            c.Played != null ? UserDataSaveReason.TogglePlayed : UserDataSaveReason.UpdateUserRating;

        /// <summary>
        /// Emby's reasons; client user-data edits arrive as Import (Phase S), which never exports (P-3). Emby 4.9 gives
        /// UpdateHideFromResume the same value as Import, so it is an Import here too (never exported either way).
        /// </summary>
        public static SaveReason Reason(UserDataSaveReason r) => r switch
        {
            UserDataSaveReason.PlaybackStart => SaveReason.PlaybackStart,
            UserDataSaveReason.PlaybackProgress => SaveReason.PlaybackProgress,
            UserDataSaveReason.PlaybackFinished => SaveReason.PlaybackFinished,
            UserDataSaveReason.TogglePlayed => SaveReason.TogglePlayed,
            UserDataSaveReason.UpdateUserRating => SaveReason.UpdateUserRating,
            UserDataSaveReason.Import => SaveReason.Import,
            _ => SaveReason.Other,
        };

        /// <summary>
        /// Whether every alternate version of the item carries exactly the same strict ids as the item (Phase E design v11,
        /// E-e): a movie its ids; an episode its own ids AND its series' ids. A version that cannot be read, or has no ids, is
        /// disagreement. No alternate versions: agreement.
        /// </summary>
        public static bool VersionsAgree(BaseItem item, IReadOnlyList<long> versionIds, Func<long, BaseItem?> byId)
        {
            var own = Signature(item);
            foreach (var id in versionIds)
            {
                if (id == item.InternalId)
                {
                    continue;
                }
                var version = byId(id);
                if (version == null || own == null || Signature(version) != own)
                {
                    return false;
                }
            }
            return true;
        }

        private static string? Signature(BaseItem item)
        {
            var ids = Ids(item.ProviderIds);
            if (ids.IsEmpty)
            {
                return null;
            }
            var sig = Sig(ids);
            return item is Episode ep ? sig + "|series:" + Sig(Ids(ep.Series?.ProviderIds)) : sig;
        }

        private static string Sig(ProviderIds ids) => "tmdb:" + ids.Tmdb + ",imdb:" + ids.Imdb + ",tvdb:" + ids.Tvdb;
    }

    /// <summary>
    /// Our own saves, by operation (C4b v3, r49): ApplyUserDataAsync runs Emby's synchronous SaveUserData inside this scope, and
    /// the UserDataSaved handler raised during it reads the save's pending applications back (the J3 gate, checked again in E3).
    /// </summary>
    internal static class OwnSaves
    {
        private static readonly AsyncLocal<IReadOnlyList<Guid>?> Current_ = new AsyncLocal<IReadOnlyList<Guid>?>();

        public static IReadOnlyList<Guid>? Current => Current_.Value;

        public static IDisposable Begin(IReadOnlyList<Guid> applications)
        {
            var previous = Current_.Value;
            Current_.Value = applications;
            return new Scope(previous);
        }

        private sealed class Scope : IDisposable
        {
            private readonly IReadOnlyList<Guid>? _previous;

            public Scope(IReadOnlyList<Guid>? previous)
            {
                _previous = previous;
            }

            public void Dispose() => Current_.Value = _previous;
        }
    }

    /// <summary>
    /// P-6 on Emby (Phase S): the Trakt plugin keeps each user's state as the typed user setting "trakt". The Trakt plugin not
    /// installed (no such setting type), or no setting: Clear; the known shape with an empty AccessToken: Clear; with a token:
    /// Blocked, whatever its flags. Anything else (an unreadable setting, no string AccessToken member) is Unknown, and blocks.
    /// </summary>
    internal static class TraktSetting
    {
        public static TraktGate Classify(bool typeRegistered, object? setting)
        {
            if (!typeRegistered || setting == null)
            {
                return TraktGate.Clear;
            }
            var token = setting.GetType().GetProperty("AccessToken");
            if (token == null || token.PropertyType != typeof(string))
            {
                return TraktGate.Unknown;
            }
            return string.IsNullOrEmpty((string?)token.GetValue(setting)) ? TraktGate.Clear : TraktGate.Blocked;
        }
    }

    /// <summary>
    /// The plays in progress per user (Phase E design v11, E-d), from the playback events: a start or progress adds, a stop
    /// removes. Emby's SessionInfo.NowPlayingItem is only the last updated play, so the host keeps its own set; an entry leaves
    /// it only on its stop or when the server no longer has that play registered, never by age.
    /// </summary>
    internal sealed class ActivePlays
    {
        private readonly ConcurrentDictionary<(long User, string Session), byte> _plays = new ConcurrentDictionary<(long, string), byte>();

        public void Seen(long user, string session) => _plays[(user, session)] = 0;

        public void Stopped(long user, string session) => _plays.TryRemove((user, session), out _);

        public IReadOnlyList<string> Of(long user) => _plays.Keys.Where(k => k.User == user).Select(k => k.Session).ToList();
    }

    /// <summary>Emby reports pause and resume as progress events with IsPaused: the transitions per play become Paused and Resumed.</summary>
    internal sealed class PlaybackStates
    {
        private readonly ConcurrentDictionary<string, bool> _paused = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);

        public PlaybackEventKind Start(string session)
        {
            _paused[session] = false;
            return PlaybackEventKind.Started;
        }

        public PlaybackEventKind Progress(string session, bool isPaused)
        {
            var was = _paused.TryGetValue(session, out var p) && p;
            _paused[session] = isPaused;
            return isPaused && !was ? PlaybackEventKind.Paused : !isPaused && was ? PlaybackEventKind.Resumed : PlaybackEventKind.Progress;
        }

        public PlaybackEventKind Stop(string session)
        {
            _paused.TryRemove(session, out _);
            return PlaybackEventKind.Stopped;
        }
    }
}
