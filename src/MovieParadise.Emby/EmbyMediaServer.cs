using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;

namespace MovieParadise.Emby
{
    /// <summary>
    /// The engine's media server on Emby 4.9 (Phase E2 item 5). Every item read and every save goes through the user: the item
    /// by its internal id, then BaseItem.IsVisible(user) (the library's per-user filter: library access and parental rules);
    /// anything else is "gone". Shared user-data records are Emby's own semantics (design v11 item 4): each item is its own
    /// group, playback of ANY item holds the user's applications, and resume out is off in HostProfile.Emby.
    /// </summary>
    internal sealed class EmbyMediaServer : IMediaServerHost
    {
        public const int PageSize = 500;

        /// <summary>The provider id that marks the plugin's own playlist (its owner token); never a name.</summary>
        public const string OwnerKey = "MovieParadiseOwner";

        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly ISessionManager _sessions;
        private readonly IPlaylistManager _playlists;
        private readonly ActivePlays _plays;

        public EmbyMediaServer(ILibraryManager library, IUserManager users, IUserDataManager userData, ISessionManager sessions, IPlaylistManager playlists,
            ActivePlays plays)
        {
            _library = library;
            _users = users;
            _userData = userData;
            _sessions = sessions;
            _playlists = playlists;
            _plays = plays;
        }

        private User? UserOf(string userId) => EmbyMapping.ParseId(userId) is long id ? _users.GetUserById(id) : null;

        /// <summary>The item, only when the user may see it (library access and parental rules).</summary>
        private BaseItem? Visible(User user, string itemId)
        {
            var id = EmbyMapping.ParseId(itemId);
            var item = id == null ? null : _library.GetItemById(id.Value);
            return item != null && item.IsVisible(user) ? item : null;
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
                IncludeItemTypes = kinds.Select(k => k == ServerItemKind.Movie ? "Movie" : k == ServerItemKind.Episode ? "Episode" : "Series").ToArray(),
                Recursive = true,
                IsVirtualItem = false,
                GroupByPresentationUniqueKey = false, // every copy, never one per title (Emby groups user queries by default, r82)
                StartIndex = start,
                Limit = PageSize,
                OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Ascending), (ItemSortBy.SortName, SortOrder.Ascending) },
            });
            var items = new List<ServerItemView>();
            foreach (var item in result.Items)
            {
                var view = EmbyMapping.View(item, _userData.GetUserData(user, item));
                if (view != null)
                {
                    items.Add(view);
                }
            }
            var next = result.Items.Length > 0 && start + result.Items.Length < result.TotalRecordCount
                ? (start + result.Items.Length).ToString(CultureInfo.InvariantCulture) : null;
            return Task.FromResult(new ServerItemPage(items, next));
        }

        public Task<ServerItemView?> ItemAsync(string userId, string itemId, CancellationToken ct)
        {
            var user = UserOf(userId);
            var item = user == null ? null : Visible(user, itemId);
            return Task.FromResult(item == null ? null : EmbyMapping.View(item, _userData.GetUserData(user!, item)));
        }

        public Task<IReadOnlyList<ProviderIds?>> CoveredEpisodeIdsAsync(string itemId, CancellationToken ct)
        {
            var id = EmbyMapping.ParseId(itemId);
            var item = id == null ? null : _library.GetItemById(id.Value);
            return Task.FromResult(item == null ? (IReadOnlyList<ProviderIds?>)Array.Empty<ProviderIds?>() : EmbyMapping.Covered(item));
        }

        /// <summary>
        /// Emby keeps one user-data record per stored key, which no public query can enumerate (design v11 item 4): the engine
        /// relies on no membership, and every item answers alone.
        /// </summary>
        public Task<IReadOnlyList<string>> SharedGroupAsync(string itemId, CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(new[] { itemId });

        /// <summary>
        /// Whether the user plays ANYTHING now (design v11, E-d): the record of the item applied may be the record being played.
        /// A session the user is in with a NowPlayingItem, or a play from the events that a session still has registered (one
        /// no session has any more ended: it leaves the set). A failed lookup answers "playing": never proof that nothing plays.
        /// </summary>
        public bool IsPlaybackActive(string userId, IReadOnlyCollection<string> itemIds)
        {
            if (!(EmbyMapping.ParseId(userId) is long user))
            {
                return true;
            }
            try
            {
                var sessions = _sessions.Sessions.Where(s => s.ContainsUser(user)).ToList();
                if (sessions.Any(s => s.NowPlayingItem != null))
                {
                    return true;
                }
                var playing = false;
                foreach (var play in _plays.Of(user))
                {
                    if (sessions.Any(s => s.GetPlaySessionInfo(play) != null))
                    {
                        playing = true;
                    }
                    else
                    {
                        _plays.Stopped(user, play); // the server no longer has it registered: it ended without a stop we saw
                    }
                }
                return playing;
            }
            catch (Exception)
            {
                return true;
            }
        }

        public TraktGate TraktState(string userId)
        {
            if (!(EmbyMapping.ParseId(userId) is long user))
            {
                return TraktGate.Unknown;
            }
            Type? type;
            try
            {
                type = _users.GetUserSettingsType("trakt");
            }
            catch (InvalidOperationException)
            {
                type = null; // 4.9.1.90 looks the store up with First(): no "trakt" store means the Trakt plugin is not installed (r82)
            }
            catch (Exception)
            {
                return TraktGate.Unknown;
            }
            try
            {
                return TraktSetting.Classify(type != null, type != null ? _users.GetTypedUserSetting(user, "trakt") : null);
            }
            catch (Exception)
            {
                return TraktGate.Unknown; // unreadable: blocks
            }
        }

        /// <summary>
        /// Applies the engine's change through Emby's own save, inside the own-save scope (the callback it raises carries the
        /// change's applications). False when the item is gone or no longer the user's to see: nothing is saved (J1a #6).
        /// </summary>
        public Task<bool> ApplyUserDataAsync(string userId, string itemId, UserDataChange change, CancellationToken ct)
        {
            var user = UserOf(userId);
            var item = user == null ? null : Visible(user, itemId);
            var data = item == null ? null : _userData.GetUserData(user!, item);
            if (data == null)
            {
                return Task.FromResult(false);
            }
            EmbyMapping.Apply(data, change);
            using (OwnSaves.Begin(change.Applications))
            {
                _userData.SaveUserData(user!, item!, data, EmbyMapping.SaveReasonOf(change), ct);
            }
            return Task.FromResult(true);
        }

        // ---- the To Watch playlist (design v11, E2 item 6) ----------------------------------------------------------------

        /// <summary>The server items for the engine's ids: a movie itself, a series its accessible non-virtual episodes.</summary>
        private List<long> Expand(User user, IReadOnlyList<string> itemIds)
        {
            var list = new List<long>();
            foreach (var itemId in itemIds)
            {
                var item = Visible(user, itemId);
                if (item is Series series)
                {
                    list.AddRange(_library.GetItemList(new InternalItemsQuery(user)
                    {
                        IncludeItemTypes = new[] { "Episode" },
                        AncestorIds = new[] { series.InternalId },
                        Recursive = true,
                        IsVirtualItem = false,
                        GroupByPresentationUniqueKey = false,
                    }).Select(e => e.InternalId));
                }
                else if (item != null)
                {
                    list.Add(item.InternalId);
                }
            }
            return list.Distinct().ToList();
        }

        /// <summary>Every entry of the playlist, duplicates included (never grouped by title).</summary>
        private List<BaseItem> Entries(User user, long playlistId) =>
            _library.GetItemList(new InternalItemsQuery(user) { ListIds = new[] { playlistId }, GroupByPresentationUniqueKey = false }).ToList();

        /// <summary>
        /// The playlist when the user may still see it and has write access to it (r82): Emby's own share level, as its API
        /// checks it (the creator holds ManageDelete). Otherwise null: nothing is read or written.
        /// </summary>
        private Playlist? Editable(User user, long playlistId, bool write, CancellationToken ct)
        {
            if (!(_library.GetItemById(playlistId) is Playlist playlist) || !playlist.IsVisible(user))
            {
                return null;
            }
            return !write || (int)playlist.GetShareLevel(user, ct) >= (int)UserItemShareLevel.Write ? playlist : null;
        }

        public Task<IReadOnlyList<string>?> PlaylistItemsAsync(string userId, string playlistId, CancellationToken ct)
        {
            var user = UserOf(userId);
            var id = EmbyMapping.ParseId(playlistId);
            if (user == null || id == null || Editable(user, id.Value, write: false, ct) == null)
            {
                return Task.FromResult<IReadOnlyList<string>?>(null);
            }
            return Task.FromResult<IReadOnlyList<string>?>(Entries(user, id.Value).Select(i => EmbyMapping.Id(i.InternalId)).ToList());
        }

        /// <summary>
        /// Creates the user's private playlist, then tags it with the owner token (a provider id the plugin owns). Emby persists
        /// the playlist before the tag can be stored, which is why the engine journals the creation as attempted first. P-6 is
        /// asked right before the creation and again before the tagging.
        /// </summary>
        public async Task<string> CreatePlaylistAsync(string userId, string name, string ownerToken, IReadOnlyList<string> itemIds, Func<bool> mayWrite,
            CancellationToken ct)
        {
            var user = UserOf(userId) ?? throw new InvalidOperationException("the server user is gone");
            var items = Expand(user, itemIds);
            if (!mayWrite())
            {
                throw new SendWithheldException();
            }
            var result = await _playlists.CreatePlaylist(new PlaylistCreationRequest
            {
                Name = name, User = user, ItemIdList = items.ToArray(), IsPublic = false, MediaType = "Video",
            }).ConfigureAwait(false);
            var playlist = EmbyMapping.ParseId(result.Id) is long id ? _library.GetItemById(id) : null;
            if (playlist == null)
            {
                throw new InvalidOperationException("the created playlist cannot be read back");
            }
            if (!mayWrite())
            {
                throw new InvalidOperationException("P-6 withheld the tagging of a created playlist");
            }
            playlist.ProviderIds[OwnerKey] = ownerToken;
            // E3: Emby 4.9 does not keep this provider id on a playlist it has just created (neither through UpdateItem nor
            // UpdateToRepository, which calls UpdateItem); a creation interrupted before its id is recorded is therefore never
            // found by token and goes to review, which never creates a second playlist blind.
            playlist.UpdateToRepository(ItemUpdateType.MetadataEdit);
            return EmbyMapping.Id(playlist.InternalId);
        }

        public Task<string?> FindPlaylistByTokenAsync(string userId, string ownerToken, CancellationToken ct)
        {
            var user = UserOf(userId);
            if (user == null)
            {
                return Task.FromResult<string?>(null);
            }
            var found = _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { "Playlist" },
                Recursive = true,
                GroupByPresentationUniqueKey = false,
                AnyProviderIdEquals = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(OwnerKey, ownerToken) },
            }).FirstOrDefault(p => string.Equals(p.GetProviderId(OwnerKey), ownerToken, StringComparison.Ordinal));
            return Task.FromResult(found == null ? null : EmbyMapping.Id(found.InternalId));
        }

        /// <summary>
        /// Sets the playlist by a diff against its current entries (nothing changed: no write), only while the user can still see
        /// the playlist and write to it (else withheld: the refresh stays owed); P-6 right before each write.
        /// </summary>
        public async Task SetPlaylistItemsAsync(string userId, string playlistId, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct)
        {
            var user = UserOf(userId) ?? throw new InvalidOperationException("the server user is gone");
            var id = EmbyMapping.ParseId(playlistId) ?? throw new InvalidOperationException("not a playlist id");
            if (Editable(user, id, write: true, ct) == null)
            {
                throw new SendWithheldException(); // no longer the user's to see or edit: nothing is written
            }
            var desired = new HashSet<long>(Expand(user, itemIds));
            var entries = Entries(user, id);
            var present = new HashSet<long>();
            var remove = new List<long>();
            foreach (var entry in entries)
            {
                if (desired.Contains(entry.InternalId) && present.Add(entry.InternalId))
                {
                    continue;
                }
                remove.Add(entry.ListItemEntryId); // not wanted, or a duplicate entry
            }
            var add = desired.Where(i => !present.Contains(i)).ToArray();
            if (remove.Count == 0 && add.Length == 0)
            {
                return;
            }
            if (!mayWrite())
            {
                throw new SendWithheldException();
            }
            if (remove.Count > 0)
            {
                await _playlists.RemoveFromPlaylist(id, remove.ToArray()).ConfigureAwait(false);
            }
            if (add.Length > 0)
            {
                if (!mayWrite())
                {
                    throw new SendWithheldException(); // P-6 again after the removal (the set is a diff: the next pass finishes it)
                }
                _playlists.AddToPlaylist(id, add, user);
            }
        }

        /// <summary>The user's data on an added item, only when the user may see it (the same access-aware lookup as every read).</summary>
        public UserItemData? DataOf(long userId, BaseItem item)
        {
            var user = _users.GetUserById(userId);
            return user == null || !item.IsVisible(user) ? null : _userData.GetUserData(user, item);
        }
    }
}
