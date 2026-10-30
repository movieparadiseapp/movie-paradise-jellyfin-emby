using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Core;

namespace MovieParadise.Sync.Engine
{
    public enum ServerItemKind
    {
        Movie,
        Episode,
        Series,
    }

    /// <summary>One user's data on one item, as the server stores it.</summary>
    public sealed class ServerUserData
    {
        public bool Played { get; set; }
        public int PlayCount { get; set; }
        public DateTimeOffset? LastPlayedDate { get; set; }
        public bool IsFavorite { get; set; }

        /// <summary>The stored rating (0 to 10); Jellyfin's thumbs store 10 (up) and 1 (down) here.</summary>
        public double? Rating { get; set; }

        /// <summary>Jellyfin's likes (thumbs); null on Emby and when cleared.</summary>
        public bool? Likes { get; set; }

        public long PlaybackPositionTicks { get; set; }
    }

    /// <summary>
    /// One server item as the engine sees it (C4 design v4, step 1). Season and episode numbers are informational:
    /// identity is the exact provider ids only.
    /// </summary>
    public sealed class ServerItemView
    {
        public string ItemId { get; set; } = "";
        public ServerItemKind Kind { get; set; }
        public ProviderIds Ids { get; set; } = new ProviderIds();
        public string? SeriesItemId { get; set; }
        public ProviderIds SeriesIds { get; set; } = new ProviderIds();
        public int? Season { get; set; }
        public int? Number { get; set; }

        /// <summary>The last episode a multi-episode file covers (Jellyfin IndexNumberEnd), else null.</summary>
        public int? NumberEnd { get; set; }

        public TimeSpan? Runtime { get; set; }

        /// <summary>This user's data on the item (null when the page was read without a user).</summary>
        public ServerUserData? UserData { get; set; }
    }

    /// <summary>A page of the server's items for one user; <see cref="Next"/> null on the last page.</summary>
    public sealed class ServerItemPage
    {
        public ServerItemPage(IReadOnlyList<ServerItemView> items, string? next)
        {
            Items = items;
            Next = next;
        }

        public IReadOnlyList<ServerItemView> Items { get; }
        public string? Next { get; }
    }

    /// <summary>A change the engine applies to one user's data on one item (C4b). Null fields are left as they are.</summary>
    public sealed class UserDataChange
    {
        /// <summary>Played state; with <see cref="PlayCount"/> and <see cref="LastPlayedDate"/> the count/date projection.</summary>
        public bool? Played { get; set; }
        public int? PlayCount { get; set; }
        public DateTimeOffset? LastPlayedDate { get; set; }

        /// <summary>Remove the last played date (a projection that became undated); <see cref="LastPlayedDate"/> null only leaves it.</summary>
        public bool ClearLastPlayedDate { get; set; }

        public bool? IsFavorite { get; set; }

        /// <summary>Set the rating (<see cref="ClearRating"/> to remove it).</summary>
        public double? Rating { get; set; }
        public bool ClearRating { get; set; }
        public long? PlaybackPositionTicks { get; set; }

        /// <summary>
        /// The pending applications this save carries (r49). The host hands them back, unchanged, on every callback it raises
        /// during this ApplyUserDataAsync call (<see cref="UserDataSaved.Applications"/>): only they are acknowledged by it.
        /// </summary>
        public IReadOnlyList<Guid> Applications { get; set; } = Array.Empty<Guid>();
    }

    public enum PlaybackEventKind
    {
        Started,
        Progress,
        Paused,
        Resumed,
        Stopped,
    }

    /// <summary>A playback event, as the host's session manager reports it.</summary>
    public sealed class PlaybackEvent
    {
        public PlaybackEventKind Kind { get; set; }
        public string UserId { get; set; } = "";
        public string ItemId { get; set; } = "";
        public string PlaySessionId { get; set; } = "";
        public string? DeviceId { get; set; }
        public long PositionMs { get; set; }
        public long? DurationMs { get; set; }

        /// <summary>The host's own verdict on a stop (PlayedToCompletion): the only completion evidence on History.</summary>
        public bool PlayedToCompletion { get; set; }

        public DateTimeOffset At { get; set; }

        /// <summary>The item's identity as the host has it at the event (the engine indexes it; no host call is made).</summary>
        public ServerItemView Item { get; set; } = new ServerItemView();

        /// <summary>
        /// For a multi-episode file (Item.NumberEnd > Item.Number): the exact ids of each covered episode, in order, null
        /// where the server has none (Phase S: servers carry only the first episode's ids, so this is usually incomplete).
        /// </summary>
        public IReadOnlyList<ProviderIds?>? CoveredEpisodes { get; set; }
    }

    /// <summary>A user-data save, with the full new data (fields are compared one by one, never trusted by reason).</summary>
    public sealed class UserDataSaved
    {
        public string UserId { get; set; } = "";
        public string ItemId { get; set; } = "";
        public SaveReason Reason { get; set; }
        public ServerUserData Data { get; set; } = new ServerUserData();
        public DateTimeOffset At { get; set; }

        /// <summary>The item's identity as the host has it at the save.</summary>
        public ServerItemView Item { get; set; } = new ServerItemView();

        /// <summary>
        /// The host raised this event during the plugin's own ApplyUserDataAsync call (C4b v3): the plugin's projection,
        /// never an edit. Ownership is by operation, never by value.
        /// </summary>
        public bool OwnSave { get; set; }

        /// <summary>
        /// For an <see cref="OwnSave"/>: the <see cref="UserDataChange.Applications"/> of the change being applied (r49: an
        /// application is acknowledged only by the save that carried it, never by another save of the same item).
        /// </summary>
        public IReadOnlyList<Guid> Applications { get; set; } = Array.Empty<Guid>();

        /// <summary>
        /// Emby (Phase E design v11, E-e): a TogglePlayed save setting played whose item's alternate versions do not all carry
        /// exactly the same strict ids. One click saves every version, so which one the person marked cannot be told: the
        /// change is observed, never exported, and is no watch evidence.
        /// </summary>
        public bool VersionsDisagree { get; set; }
    }

    /// <summary>
    /// What the engine needs from a media server (C4 design v4, step 1). Jellyfin and Emby implement it; no server
    /// type crosses it. Event delivery is synchronous journaling: the host calls the engine's event entry points on
    /// its own thread, and the engine never does network work there.
    /// </summary>
    public interface IMediaServerHost
    {
        /// <summary>A page of the user's movies, episodes or series (the engine keeps its own provider-id index).</summary>
        Task<ServerItemPage> ItemsAsync(string userId, IReadOnlyCollection<ServerItemKind> kinds, string? pageToken, CancellationToken ct);

        /// <summary>One item with this user's data, or null when it is gone.</summary>
        Task<ServerItemView?> ItemAsync(string userId, string itemId, CancellationToken ct);

        /// <summary>
        /// The exact ids the server has for each episode a multi-episode file covers, in order (null where it has
        /// none). A server that carries only the first episode's ids for such a file answers null for the others.
        /// </summary>
        Task<IReadOnlyList<ProviderIds?>> CoveredEpisodeIdsAsync(string itemId, CancellationToken ct);

        /// <summary>
        /// The items that share user data with this one (Emby: copies with the same provider ids share every
        /// user-data field), the item itself included; Jellyfin answers the item alone.
        /// </summary>
        Task<IReadOnlyList<string>> SharedGroupAsync(string itemId, CancellationToken ct);

        /// <summary>Whether the user is playing any of these items now (a shared group is checked whole).</summary>
        bool IsPlaybackActive(string userId, IReadOnlyCollection<string> itemIds);

        /// <summary>P-6: whether the user has a native Trakt connection on this server (an unreadable or unknown shape is Unknown).</summary>
        TraktGate TraktState(string userId);

        /// <summary>
        /// Applies a change to the user's data on the item (C4b; the engine records its pending application first). False when
        /// nothing was saved (J1a #6: the item is gone, or no longer accessible to the user): the engine then never treats the
        /// change as applied.
        /// </summary>
        Task<bool> ApplyUserDataAsync(string userId, string itemId, UserDataChange change, CancellationToken ct);

        /// <summary>
        /// The plugin's own To Watch playlist of the user, found by the playlist id it was created with (never by name: a
        /// user playlist with the same name is never touched); null when it does not exist.
        /// </summary>
        Task<IReadOnlyList<string>?> PlaylistItemsAsync(string userId, string playlistId, CancellationToken ct);

        /// <summary>
        /// Creates the plugin's playlist for the user with <paramref name="ownerToken"/> stored in a plugin-owned
        /// attribute of the playlist, and returns its id. The host asks <paramref name="mayWrite"/> right before each server
        /// mutation (the creation, then the tagging), after any lookup or expansion (P-6): false before anything was created
        /// throws <see cref="SendWithheldException"/>; false after the creation writes nothing more and throws any other
        /// exception (the creation stays attempted, and goes to review unless found by its token).
        /// </summary>
        Task<string> CreatePlaylistAsync(string userId, string name, string ownerToken, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct);

        /// <summary>
        /// The user's playlist carrying <paramref name="ownerToken"/> (a creation whose id was never recorded), or null.
        /// A host that cannot look playlists up by token throws NotSupportedException (the playlist goes to review).
        /// </summary>
        Task<string?> FindPlaylistByTokenAsync(string userId, string ownerToken, CancellationToken ct);

        /// <summary>
        /// Sets the playlist to the server items for <paramref name="itemIds"/> (a series expands into its accessible,
        /// non-virtual episodes), by a diff against its current entries (nothing changed: no write). The host asks
        /// <paramref name="mayWrite"/> right before writing, after the expansion (P-6): false writes nothing and throws
        /// <see cref="SendWithheldException"/>.
        /// </summary>
        Task SetPlaylistItemsAsync(string userId, string playlistId, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct);
    }
}
