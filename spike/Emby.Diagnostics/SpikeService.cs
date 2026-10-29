using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Services;

namespace MovieParadise.Spike.Emby
{
    [Route("/MovieParadiseSpike/WhoAmI", "GET")]
    [Authenticated]
    public sealed class WhoAmIRequest : IReturn<object> { }

    [Route("/MovieParadiseSpike/Probe", "GET")]
    [Authenticated]
    public sealed class ProbeRequest : IReturn<string> { }

    [Route("/MovieParadiseSpike/Events", "GET")]
    [Authenticated]
    public sealed class EventsRequest : IReturn<string> { }

    [Route("/MovieParadiseSpike/Items", "GET")]
    [Authenticated]
    public sealed class ItemsRequest : IReturn<object> { }

    [Route("/MovieParadiseSpike/UserDataIsolation/{ItemId}", "POST")]
    [Authenticated]
    public sealed class IsolationRequest : IReturn<object>
    {
        public long ItemId { get; set; }
    }

    [Route("/MovieParadiseSpike/Playlist", "POST")]
    [Authenticated]
    public sealed class PlaylistRequest : IReturn<object>
    {
        public string Ids { get; set; } = string.Empty;
    }

    [Route("/MovieParadiseSpike/SharedKey", "POST")]
    [Authenticated]
    public sealed class SharedKeyRequest : IReturn<object>
    {
        public long A { get; set; }

        public long B { get; set; }

        public string Field { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;
    }

    [Route("/MovieParadiseSpike/TraktUser", "GET")]
    [Authenticated]
    public sealed class TraktUserRequest : IReturn<string> { }

    [Route("/MovieParadiseSpike/Plugins", "GET")]
    [Authenticated]
    public sealed class PluginsRequest : IReturn<object> { }

    /// <summary>Spike endpoints. The caller always comes from the request's authorization, never a parameter.</summary>
    public sealed class SpikeService : IService, IRequiresRequest
    {
        readonly IAuthorizationContext _auth;
        readonly IUserManager _users;
        readonly ILibraryManager _library;
        readonly IUserDataManager _userData;
        readonly IPlaylistManager _playlists;
        readonly IApplicationPaths _paths;
        readonly IApplicationHost _host;

        public SpikeService(IAuthorizationContext auth, IUserManager users, ILibraryManager library, IUserDataManager userData,
            IPlaylistManager playlists, IApplicationPaths paths, IApplicationHost host)
        {
            _auth = auth;
            _users = users;
            _library = library;
            _userData = userData;
            _playlists = playlists;
            _paths = paths;
            _host = host;
        }

        public IRequest Request { get; set; } = null!;

        User? Caller()
        {
            var info = _auth.GetAuthorizationInfo(Request);
            return info?.UserId is long id ? _users.GetUserById(id) : null;
        }

        public object Get(WhoAmIRequest request)
        {
            var info = _auth.GetAuthorizationInfo(Request);
            var user = Caller();
            return new { info?.UserId, name = user?.Name, internalId = user?.InternalId, info?.Client, info?.ReportedDeviceId };
        }

        public object Get(ProbeRequest request) => MovieParadise.Spike.Probe.Describe();

        public object Get(EventsRequest request) => File.Exists(EventLog.PathOf()) ? File.ReadAllText(EventLog.PathOf()) : string.Empty;

        public object Get(ItemsRequest request)
        {
            var items = _library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Movie", "Series", "Episode" },
                Recursive = true,
            });
            return items.Select(EventLog.ItemOf).ToList();
        }

        public object Post(IsolationRequest request)
        {
            var user = Caller();
            var item = _library.GetItemById(request.ItemId);
            if (user is null || item is null)
            {
                return new { error = "not found" };
            }

            var before = _userData.GetUserData(user, item);
            var snapshot = new { before.Played, before.PlayCount, before.LastPlayedDate, before.IsFavorite, before.Rating, before.PlaybackPositionTicks };
            var steps = new List<object>();
            void Step(string name, Action<UserItemData> change, UserDataSaveReason reason)
            {
                var d = _userData.GetUserData(user, item);
                change(d);
                _userData.SaveUserData(user, item, d, reason, CancellationToken.None);
                var a = _userData.GetUserData(user, item);
                steps.Add(new { name, reason = reason.ToString(), a.Played, a.PlayCount, a.LastPlayedDate, a.IsFavorite, a.Rating, a.PlaybackPositionTicks, a.RatingLastModified, a.PlaystateLastModified });
            }

            Step("rating 7.5", d => d.Rating = 7.5, UserDataSaveReason.UpdateUserRating);
            Step("favorite", d => d.IsFavorite = true, UserDataSaveReason.UpdateUserRating);
            Step("position 10 min", d => d.PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks, UserDataSaveReason.PlaybackProgress);
            Step("restore", d =>
            {
                d.Rating = snapshot.Rating;
                d.IsFavorite = snapshot.IsFavorite;
                d.PlaybackPositionTicks = snapshot.PlaybackPositionTicks;
            }, UserDataSaveReason.UpdateUserRating);
            return new { before = snapshot, steps };
        }

        public object Post(PlaylistRequest request)
        {
            var user = Caller()!;
            var ids = request.Ids.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(long.Parse).ToArray();
            var result = _playlists.CreatePlaylist(new PlaylistCreationRequest
            {
                Name = "Movie Paradise spike To Watch",
                ItemIdList = ids,
                User = user,
                IsPublic = false,
            }).GetAwaiter().GetResult();
            var playlist = _library.GetItemById(long.Parse(result.Id)) as Playlist;
            var others = _users.Users.Where(u => u.InternalId != user.InternalId)
                .Select(u => new { user = u.Name, canSee = playlist != null && playlist.IsVisible(u) }).ToList();
            var members = playlist == null ? null : _library.GetItemList(new InternalItemsQuery(user) { ListIds = new[] { playlist.InternalId } })
                .Select(i => new { i.InternalId, i.Name, type = i.GetType().Name }).ToList();
            if (playlist != null)
            {
                _library.DeleteItem(playlist, new DeleteOptions { DeleteFileLocation = true });
            }
            return new { result.Id, members, others };
        }

        /// <summary>Writes one field on item A through SaveUserData (the plugin's own path) and reads A and B back:
        /// does a write on one copy reach the other copy that shares its provider ids?</summary>
        public object Post(SharedKeyRequest request)
        {
            var user = Caller()!;
            var a = _library.GetItemById(request.A);
            var b = _library.GetItemById(request.B);
            var d = _userData.GetUserData(user, a);
            switch (request.Field)
            {
                case "position": d.PlaybackPositionTicks = long.Parse(request.Value); break;
                case "favorite": d.IsFavorite = bool.Parse(request.Value); break;
                case "rating": d.Rating = request.Value.Length == 0 ? (double?)null : double.Parse(request.Value, System.Globalization.CultureInfo.InvariantCulture); break;
            }
            _userData.SaveUserData(user, a, d, UserDataSaveReason.UpdateUserRating, CancellationToken.None);
            object Read(BaseItem i)
            {
                var u = _userData.GetUserData(user, i);
                return new { i.InternalId, i.Name, u.PlaybackPositionTicks, u.IsFavorite, u.Rating, u.Played, u.Key };
            }
            return new { field = request.Field, value = request.Value, a = Read(a), b = Read(b) };
        }

        /// <summary>The Trakt plugin's typed user setting ("trakt") for the caller, as JSON.</summary>
        public object Get(TraktUserRequest request)
        {
            var user = Caller()!;
            var setting = _users.GetTypedUserSetting(user.InternalId, "trakt");
            if (setting == null)
            {
                return "null";
            }
            // Redacted: credential presence and the boolean/flag fields only, never the tokens or PIN.
            var props = setting.GetType().GetProperties();
            var outFlags = new System.Collections.Generic.Dictionary<string, object?>();
            foreach (var pr in props)
            {
                var v = pr.GetValue(setting);
                if (pr.Name == "AccessToken" || pr.Name == "RefreshToken" || pr.Name == "PIN")
                {
                    outFlags["has" + pr.Name] = v is string str && str.Length > 0;
                }
                else if (v is bool || pr.Name == "LinkedMbUserId")
                {
                    outFlags[pr.Name] = v;
                }
            }
            return System.Text.Json.JsonSerializer.Serialize(outFlags);
        }

        public object Get(PluginsRequest request)
        {
            var dir = _paths.PluginConfigurationsPath;
            var configs = Directory.Exists(dir) ? Directory.GetFiles(dir).Select(Path.GetFileName).ToList() : new List<string>();
            var trakt = configs.FirstOrDefault(c => c.IndexOf("trakt", StringComparison.OrdinalIgnoreCase) >= 0);
            return new
            {
                plugins = _host.Plugins.Select(p => new { p.Name, p.Id, version = p.Version.ToString() }),
                configs,
                traktConfigFile = trakt,
            };
        }
    }
}
