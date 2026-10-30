using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;

namespace MovieParadise.Jellyfin
{
    /// <summary>Jellyfin's items and user data as the engine sees them (Phase J2).</summary>
    internal static class JellyfinMapping
    {
        /// <summary>Ids as the journal keeps them: a Guid's "N" form.</summary>
        public static string Id(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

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

        public static ServerUserData Data(UserItemData d) => new ServerUserData
        {
            Played = d.Played, PlayCount = d.PlayCount, LastPlayedDate = Utc(d.LastPlayedDate), IsFavorite = d.IsFavorite, Rating = d.Rating, Likes = d.Likes,
            PlaybackPositionTicks = d.PlaybackPositionTicks,
        };

        /// <summary>
        /// The engine's view of a movie, episode or series (null for anything else), with this user's data when given. An
        /// episode's show ids come from <paramref name="seriesIds"/> (default: the episode's Series, which the server resolves).
        /// </summary>
        public static ServerItemView? View(BaseItem item, UserItemData? data, Func<Episode, IDictionary<string, string>?>? seriesIds = null)
        {
            var kind = KindOf(item);
            if (kind == null)
            {
                return null;
            }
            var view = new ServerItemView
            {
                ItemId = Id(item.Id), Kind = kind.Value, Ids = Ids(item.ProviderIds),
                Runtime = item.RunTimeTicks == null ? (TimeSpan?)null : TimeSpan.FromTicks(item.RunTimeTicks.Value),
                UserData = data == null ? null : Data(data),
            };
            if (item is Episode ep)
            {
                view.SeriesItemId = ep.SeriesId == Guid.Empty ? null : Id(ep.SeriesId);
                view.SeriesIds = Ids((seriesIds ?? (e => e.Series?.ProviderIds))(ep));
                view.Season = ep.ParentIndexNumber;
                view.Number = ep.IndexNumber;
                view.NumberEnd = ep.IndexNumberEnd;
            }
            return view;
        }

        /// <summary>
        /// The exact ids of every episode a file covers: Jellyfin keeps one id set per file (the first episode's, Phase S), so
        /// the others have none and the file is reported, never sent.
        /// </summary>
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
                d.LastPlayedDate = c.LastPlayedDate.Value.UtcDateTime;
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

        public static SaveReason Reason(UserDataSaveReason r) => r switch
        {
            UserDataSaveReason.PlaybackStart => SaveReason.PlaybackStart,
            UserDataSaveReason.PlaybackProgress => SaveReason.PlaybackProgress,
            UserDataSaveReason.PlaybackFinished => SaveReason.PlaybackFinished,
            UserDataSaveReason.TogglePlayed => SaveReason.TogglePlayed,
            UserDataSaveReason.UpdateUserRating => SaveReason.UpdateUserRating,
            UserDataSaveReason.UpdateUserData => SaveReason.UpdateUserData,
            UserDataSaveReason.Import => SaveReason.Import,
            _ => SaveReason.Other,
        };

        /// <summary>Jellyfin keeps dates as UTC DateTimes (some arrive Unspecified): read as UTC.</summary>
        private static DateTimeOffset? Utc(DateTime? d) =>
            d == null ? (DateTimeOffset?)null : new DateTimeOffset(DateTime.SpecifyKind(d.Value, d.Value.Kind == DateTimeKind.Local ? DateTimeKind.Local : DateTimeKind.Utc)).ToUniversalTime();
    }

    /// <summary>
    /// Our own saves, by operation (C4b v3, r49): ApplyUserDataAsync runs Jellyfin's synchronous SaveUserData inside this
    /// scope, and the UserDataSaved handler raised during it reads the save's pending applications back. A genuine edit
    /// running on another flow sees nothing.
    /// </summary>
    internal static class OwnSaves
    {
        private static readonly AsyncLocal<IReadOnlyList<Guid>?> Current_ = new AsyncLocal<IReadOnlyList<Guid>?>();

        /// <summary>The applications of the save running on this flow, or null when none is.</summary>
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
    /// P-6 on Jellyfin (Phase S): the Trakt plugin's per-user settings in configurations/Trakt.xml. Only a file that is
    /// definitely not there is Clear (r63: an unreadable folder is not absence). The known shape is
    /// PluginConfiguration/TraktUsers/TraktUser, each with LinkedMbUserId and AccessToken: no entry for the user is Clear, the
    /// user's entry with an empty AccessToken is Clear (disconnected), with a token Blocked. Anything else (an unreadable file,
    /// malformed XML, another root, an entry of another shape, a missing AccessToken) is Unknown, and blocks.
    /// </summary>
    internal static class TraktXml
    {
        public static TraktGate Read(string path, string userId)
        {
            string xml;
            try
            {
                xml = File.ReadAllText(path);
            }
            catch (FileNotFoundException)
            {
                return TraktGate.Clear; // the Trakt plugin keeps no settings here: it is not set up on this server
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Security.SecurityException)
            {
                return TraktGate.Unknown;
            }
            return Parse(xml, userId);
        }

        public static TraktGate Parse(string xml, string userId)
        {
            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml);
            }
            catch (XmlException)
            {
                return TraktGate.Unknown;
            }
            var root = doc.Root;
            var users = root?.Element("TraktUsers");
            if (root == null || root.Name.LocalName != "PluginConfiguration" || users == null || !Guid.TryParse(userId, out var target))
            {
                return TraktGate.Unknown; // not the shape this check knows: blocks
            }
            var result = TraktGate.Clear;
            foreach (var u in users.Elements())
            {
                var linked = u.Element("LinkedMbUserId")?.Value;
                var token = u.Element("AccessToken");
                if (u.Name.LocalName != "TraktUser" || linked == null || !Guid.TryParse(linked, out var id) || token == null)
                {
                    return TraktGate.Unknown;
                }
                if (id == target && token.Value.Length > 0)
                {
                    result = TraktGate.Blocked;
                }
            }
            return result;
        }
    }

    /// <summary>
    /// Jellyfin reports pause and resume as progress events with IsPaused (Phase S): the transitions per play session become
    /// the engine's Paused and Resumed.
    /// </summary>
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
