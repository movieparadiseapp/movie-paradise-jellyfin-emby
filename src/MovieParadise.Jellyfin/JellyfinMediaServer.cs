using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;

namespace MovieParadise.Jellyfin
{
    /// <summary>
    /// The engine's media server on Jellyfin 12.4 (Phase J2 #4). Every item read and every save goes through the user: the
    /// lookup that validates the user's library access, and the item's parental visibility (r53 #7); anything else is "gone".
    /// </summary>
    internal sealed class JellyfinMediaServer : IMediaServerHost
    {
        public const int PageSize = 500;

        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly ISessionManager _sessions;
        private readonly IApplicationPaths _paths;

        public JellyfinMediaServer(ILibraryManager library, IUserManager users, IUserDataManager userData, ISessionManager sessions, IApplicationPaths paths)
        {
            _library = library;
            _users = users;
            _userData = userData;
            _sessions = sessions;
            _paths = paths;
        }

        private User? UserOf(string userId) => Guid.TryParse(userId, out var id) ? _users.GetUserById(id) : null;

        /// <summary>The item, only when the user may see it (library access and parental rules).</summary>
        private BaseItem? Visible(User user, string itemId)
        {
            if (!Guid.TryParse(itemId, out var id))
            {
                return null;
            }
            var item = _library.GetItemById<BaseItem>(id, user);
            return item != null && item.IsVisible(user, false) ? item : null;
        }

        public Task<ServerItemPage> ItemsAsync(string userId, IReadOnlyCollection<ServerItemKind> kinds, string? pageToken, CancellationToken ct)
        {
            var user = UserOf(userId);
            if (user == null)
            {
                return Task.FromResult(new ServerItemPage(Array.Empty<ServerItemView>(), null));
            }
            var start = pageToken == null ? 0 : int.Parse(pageToken, NumberStyles.None, CultureInfo.InvariantCulture);
            // The user's own library access applies to the query; the order is by creation (new items land at the end), and
            // the engine's baseline repeats whole enumerations (J1a #5) for what an offset shift skips.
            var result = _library.GetItemsResult(new InternalItemsQuery(user)
            {
                IncludeItemTypes = kinds.Select(k => k == ServerItemKind.Movie ? BaseItemKind.Movie : k == ServerItemKind.Episode ? BaseItemKind.Episode : BaseItemKind.Series).ToArray(),
                Recursive = true,
                IsVirtualItem = false,
                StartIndex = start,
                Limit = PageSize,
                OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending) },
            });
            var items = new List<ServerItemView>();
            foreach (var item in result.Items)
            {
                var view = JellyfinMapping.View(item, _userData.GetUserData(user, item));
                if (view != null)
                {
                    items.Add(view);
                }
            }
            var next = result.Items.Count > 0 && start + result.Items.Count < result.TotalRecordCount
                ? (start + result.Items.Count).ToString(CultureInfo.InvariantCulture) : null;
            return Task.FromResult(new ServerItemPage(items, next));
        }

        public Task<ServerItemView?> ItemAsync(string userId, string itemId, CancellationToken ct)
        {
            var user = UserOf(userId);
            var item = user == null ? null : Visible(user, itemId);
            return Task.FromResult(item == null ? null : JellyfinMapping.View(item, _userData.GetUserData(user!, item)));
        }

        public Task<IReadOnlyList<ProviderIds?>> CoveredEpisodeIdsAsync(string itemId, CancellationToken ct)
        {
            var item = Guid.TryParse(itemId, out var id) ? _library.GetItemById(id) : null;
            return Task.FromResult(item == null ? (IReadOnlyList<ProviderIds?>)Array.Empty<ProviderIds?>() : JellyfinMapping.Covered(item));
        }

        /// <summary>Jellyfin keeps user data per item: every item is its own group.</summary>
        public Task<IReadOnlyList<string>> SharedGroupAsync(string itemId, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(new[] { itemId });

        public bool IsPlaybackActive(string userId, IReadOnlyCollection<string> itemIds) =>
            Guid.TryParse(userId, out var uid) && Playing(_sessions.Sessions, uid, itemIds);

        /// <summary>
        /// Whether the user is playing one of the items in any session they are part of: its own user or an additional one
        /// (r63: SessionInfo.ContainsUser), as the playback events report them.
        /// </summary>
        internal static bool Playing(IEnumerable<SessionInfo> sessions, Guid user, IReadOnlyCollection<string> itemIds) =>
            sessions.Any(s => s.ContainsUser(user) && s.NowPlayingItem != null && itemIds.Contains(JellyfinMapping.Id(s.NowPlayingItem.Id)));

        public TraktGate TraktState(string userId) => TraktXml.Read(Path.Combine(_paths.PluginConfigurationsPath, "Trakt.xml"), userId);

        /// <summary>
        /// Applies the engine's change through Jellyfin's own save, inside the own-save scope (the callback it raises carries
        /// the change's applications). False when the item is gone or no longer the user's to see: nothing is saved (J1a #6).
        /// </summary>
        public Task<bool> ApplyUserDataAsync(string userId, string itemId, UserDataChange change, CancellationToken ct)
        {
            var user = UserOf(userId);
            var item = user == null ? null : Visible(user, itemId);
            if (item == null)
            {
                return Task.FromResult(false);
            }
            var data = _userData.GetUserData(user!, item);
            if (data == null)
            {
                return Task.FromResult(false);
            }
            JellyfinMapping.Apply(data, change);
            using (OwnSaves.Begin(change.Applications))
            {
                _userData.SaveUserData(user!, item, data, UserDataSaveReason.UpdateUserData, ct);
            }
            return Task.FromResult(true);
        }

        // The To Watch playlist is Emby's scope (the Jellyfin profile keeps it off).
        public Task<IReadOnlyList<string>?> PlaylistItemsAsync(string userId, string playlistId, CancellationToken ct) => throw new NotSupportedException();

        public Task<string> CreatePlaylistAsync(string userId, string name, string ownerToken, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<string?> FindPlaylistByTokenAsync(string userId, string ownerToken, CancellationToken ct) => throw new NotSupportedException();

        public Task SetPlaylistItemsAsync(string userId, string playlistId, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct) => throw new NotSupportedException();

        /// <summary>
        /// The user's data on an added item, only when the user may see it: the same access-aware lookup as every read and save
        /// (r63: parental visibility alone is not library access).
        /// </summary>
        public UserItemData? DataOf(Guid userId, BaseItem item)
        {
            var user = _users.GetUserById(userId);
            var visible = user == null ? null : Visible(user, JellyfinMapping.Id(item.Id));
            return visible == null ? null : _userData.GetUserData(user!, visible);
        }
    }
}
