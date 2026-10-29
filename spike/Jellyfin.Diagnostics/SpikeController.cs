using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace MovieParadise.Spike.Jellyfin;

/// <summary>Spike endpoints. The caller is always the authenticated user (claims), never a parameter.</summary>
[ApiController]
[Route("MovieParadiseSpike")]
[Authorize]
public sealed class SpikeController : ControllerBase
{
    readonly ILibraryManager _library;
    readonly IUserManager _users;
    readonly IUserDataManager _userData;
    readonly IPlaylistManager _playlists;
    readonly IPluginManager _plugins;
    readonly IApplicationPaths _paths;

    public SpikeController(ILibraryManager library, IUserManager users, IUserDataManager userData,
        IPlaylistManager playlists, IPluginManager plugins, IApplicationPaths paths)
    {
        _library = library;
        _users = users;
        _userData = userData;
        _playlists = playlists;
        _plugins = plugins;
        _paths = paths;
    }

    Guid CallerId()
    {
        var claim = User.Claims.FirstOrDefault(c => c.Type == "Jellyfin-UserId")?.Value;
        return Guid.TryParse(claim, out var id) ? id : Guid.Empty;
    }

    [HttpGet("WhoAmI")]
    public ActionResult<object> WhoAmI()
    {
        var id = CallerId();
        var user = id == Guid.Empty ? null : _users.GetUserById(id);
        return new
        {
            id,
            name = user?.Username,
            claims = User.Claims.Select(c => new { c.Type, c.Value }),
        };
    }

    [HttpGet("Probe")]
    public ActionResult<string> Probe() => MovieParadise.Spike.Probe.Describe();

    [HttpGet("Events")]
    public ActionResult<string> Events() =>
        System.IO.File.Exists(EventLog.PathOf()) ? System.IO.File.ReadAllText(EventLog.PathOf()) : string.Empty;

    [HttpGet("Items")]
    public ActionResult<object> Items()
    {
        var items = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Episode },
            Recursive = true,
        });
        return items.Select(i => (object)new
        {
            id = i.Id,
            type = i.GetType().Name,
            name = i.Name,
            year = i.ProductionYear,
            providerIds = i.ProviderIds,
            season = (i as Episode)?.ParentIndexNumber,
            episode = i.IndexNumber,
            episodeEnd = (i as Episode)?.IndexNumberEnd,
            seriesId = (i as Episode)?.SeriesId,
            path = i.Path,
            sources = i.GetMediaSources(false).Select(s => new { s.Id, s.Path, s.Name }),
        }).ToList();
    }

    /// <summary>Saves rating, favorite and position on one item for the caller, and reports whether
    /// PlayCount, Played or LastPlayedDate moved. Restores the original values after.</summary>
    [HttpPost("UserDataIsolation/{itemId}")]
    public ActionResult<object> UserDataIsolation([FromRoute] Guid itemId)
    {
        var user = _users.GetUserById(CallerId());
        var item = _library.GetItemById(itemId);
        if (user is null || item is null)
        {
            return NotFound();
        }

        var data = _userData.GetUserData(user, item)!;
        var before = new { data.Played, data.PlayCount, data.LastPlayedDate, data.IsFavorite, data.Rating, data.PlaybackPositionTicks };
        var steps = new List<object>();
        void Step(string name, Action<UserItemData> change, UserDataSaveReason reason)
        {
            var d = _userData.GetUserData(user, item)!;
            change(d);
            _userData.SaveUserData(user, item, d, reason, CancellationToken.None);
            var after = _userData.GetUserData(user, item)!;
            steps.Add(new { name, reason = reason.ToString(), after.Played, after.PlayCount, after.LastPlayedDate, after.IsFavorite, after.Rating, after.PlaybackPositionTicks });
        }

        Step("rating 7.5", d => d.Rating = 7.5, UserDataSaveReason.UpdateUserRating);
        Step("favorite", d => d.IsFavorite = true, UserDataSaveReason.UpdateUserData);
        Step("position 10 min", d => d.PlaybackPositionTicks = TimeSpan.FromMinutes(10).Ticks, UserDataSaveReason.UpdateUserData);
        Step("restore", d =>
        {
            d.Rating = before.Rating;
            d.IsFavorite = before.IsFavorite;
            d.PlaybackPositionTicks = before.PlaybackPositionTicks;
        }, UserDataSaveReason.UpdateUserData);
        return new { before, steps };
    }

    /// <summary>Creates a private playlist for the caller with the given items, reads it back, removes it.</summary>
    [HttpPost("Playlist")]
    public async Task<ActionResult<object>> Playlist([FromQuery] Guid[] ids)
    {
        var caller = CallerId();
        var result = await _playlists.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = "Movie Paradise spike To Watch",
            ItemIdList = ids,
            UserId = caller,
            Public = false,
        }).ConfigureAwait(false);
        var playlist = _library.GetItemById(Guid.Parse(result.Id)) as Playlist;
        var others = _users.GetUsers().Where(u => u.Id != caller).Select(u => new
        {
            user = u.Username,
            canSee = playlist?.IsVisible(u) ?? false,
        }).ToList();
        var members = playlist?.GetManageableItems().Select(m => new { m.Item1.ItemId, m.Item2.Name, type = m.Item2.GetType().Name }).ToList();
        if (playlist is not null)
        {
            _library.DeleteItem(playlist, new MediaBrowser.Controller.Library.DeleteOptions { DeleteFileLocation = true }, true);
        }
        return new { result.Id, members, others, shares = playlist?.Shares, playlist?.OpenAccess };
    }

    /// <summary>Installed plugins, and the Trakt plugin's per-user settings when its configuration file exists.</summary>
    [HttpGet("Plugins")]
    public ActionResult<object> Plugins()
    {
        var configs = Directory.Exists(_paths.PluginConfigurationsPath)
            ? Directory.GetFiles(_paths.PluginConfigurationsPath).Select(Path.GetFileName).ToList()
            : new List<string?>();
        var traktPath = Path.Combine(_paths.PluginConfigurationsPath, "Trakt.xml");
        // Redacted: per-user flags and whether a credential is present, never the tokens.
        object? trakt = null;
        if (System.IO.File.Exists(traktPath))
        {
            var doc = System.Xml.Linq.XDocument.Load(traktPath);
            trakt = doc.Descendants("TraktUser").Select(u => new
            {
                linkedUser = u.Element("LinkedMbUserId")?.Value,
                hasAccessToken = !string.IsNullOrEmpty(u.Element("AccessToken")?.Value),
                flags = u.Elements()
                    .Where(e => e.Name.LocalName != "AccessToken" && e.Name.LocalName != "RefreshToken" && e.Name.LocalName != "LinkedMbUserId")
                    .ToDictionary(e => e.Name.LocalName, e => e.Value),
            }).ToList();
        }
        return new
        {
            plugins = _plugins.Plugins.Select(p => new { p.Name, p.Id, p.Version, status = p.Manifest.Status.ToString() }),
            configs,
            trakt,
        };
    }
}
