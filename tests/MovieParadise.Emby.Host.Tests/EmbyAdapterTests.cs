using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using Xunit;

namespace MovieParadise.Emby.Host.Tests;

/// <summary>Tests that set BaseItem's static library manager (never in parallel with each other).</summary>
[CollectionDefinition("BaseItemStatics", DisableParallelization = true)]
public class BaseItemStatics { }

/// <summary>r82: the adapter against Emby's own item code, with the server's services stubbed.</summary>
[Collection("BaseItemStatics")]
public class EmbyAdapterTests
{
    private static T Unused<T>() where T : class => Stub<T>.Create((m, _) => throw new NotSupportedException(m.Name));

    private static User Person() => new User { InternalId = 1, Name = "p", Policy = new UserPolicy() };

    private static IUserManager Users(User user, Func<string, Type?>? settingsType = null, Func<object?>? setting = null) =>
        Stub<IUserManager>.Create((m, a) => m.Name switch
        {
            "GetUserById" => user,
            "GetUserSettingsType" => settingsType!((string)a![0]!),
            "GetTypedUserSetting" => setting!(),
            _ => throw new NotSupportedException(m.Name),
        });

    // r82 #1: no "trakt" settings store (Emby's First() throws) is the Trakt plugin not installed: Clear. Other failures block.
    [Fact]
    public void TraktNotInstalledIsClearAndAnUnreadableSettingBlocks()
    {
        TraktGate Gate(IUserManager users) =>
            new EmbyMediaServer(Unused<ILibraryManager>(), users, Unused<IUserDataManager>(), Unused<ISessionManager>(), Unused<IPlaylistManager>(), new ActivePlays())
                .TraktState("1");
        Assert.Equal(TraktGate.Clear, Gate(Users(Person(), _ => throw new InvalidOperationException("Sequence contains no matching element"))));
        Assert.Equal(TraktGate.Unknown, Gate(Users(Person(), _ => throw new IOException("unreadable"))));
        Assert.Equal(TraktGate.Unknown, Gate(Users(Person(), _ => typeof(object), () => throw new IOException("unreadable"))));
    }

    // r82 #2: every query that must see every copy or entry turns Emby's grouping by title off.
    [Fact]
    public async Task EnumerationsAndPlaylistEntriesAreNeverGroupedByTitle()
    {
        var user = Person();
        var queries = new List<InternalItemsQuery>();
        var playlist = new Playlist { InternalId = 200 };
        var library = Stub<ILibraryManager>.Create((m, a) =>
        {
            switch (m.Name)
            {
                case "GetItemsResult":
                    queries.Add((InternalItemsQuery)a![0]!);
                    return new QueryResult<BaseItem> { Items = Array.Empty<BaseItem>() };
                case "GetItemList":
                    queries.Add((InternalItemsQuery)a![0]!);
                    return new BaseItem[] { new Movie { InternalId = 10, ListItemEntryId = 100 }, new Movie { InternalId = 10, ListItemEntryId = 101 } };
                case "GetItemById":
                    return (long)a![0]! == 200 ? playlist : new Movie { InternalId = 10 };
                case "FilterItemsToIdsForUser":
                    return new long[] { 200, 10 };
                case "GetShareLevels":
                    return new QueryResult<UserItemShareLevel?> { Items = new UserItemShareLevel?[] { UserItemShareLevel.ManageDelete } };
                default:
                    throw new NotSupportedException(m.Name);
            }
        });
        var removed = new List<long>();
        var lists = Stub<IPlaylistManager>.Create((m, a) =>
        {
            if (m.Name == "RemoveFromPlaylist")
            {
                removed.AddRange((long[])a![1]!);
                return Task.CompletedTask;
            }
            throw new NotSupportedException(m.Name);
        });
        var previous = BaseItem.LibraryManager;
        BaseItem.LibraryManager = library;
        try
        {
            var host = new EmbyMediaServer(library, Users(user), Unused<IUserDataManager>(), Unused<ISessionManager>(), lists, new ActivePlays());
            await host.ItemsAsync("1", new[] { ServerItemKind.Movie }, null, CancellationToken.None);
            await host.SetPlaylistItemsAsync("1", "200", new[] { "10" }, () => true, CancellationToken.None);
            Assert.NotEmpty(queries);
            Assert.All(queries, q => Assert.False(q.GroupByPresentationUniqueKey ?? true));
            Assert.Equal(new long[] { 101 }, removed); // the duplicate entry of item 10 goes, the first stays
        }
        finally
        {
            BaseItem.LibraryManager = previous;
        }
    }

    // r82 #4: a playlist the user can no longer see, or only read, is never changed (the refresh stays owed).
    [Theory]
    [InlineData(false, UserItemShareLevel.ManageDelete)]
    [InlineData(true, UserItemShareLevel.Read)]
    public async Task APlaylistTheUserCannotEditIsNeverChanged(bool visible, UserItemShareLevel level)
    {
        var user = Person();
        var playlist = new Playlist { InternalId = 200 };
        var library = Stub<ILibraryManager>.Create((m, a) => m.Name switch
        {
            "GetItemById" => playlist,
            "FilterItemsToIdsForUser" => visible ? new long[] { 200 } : Array.Empty<long>(),
            "GetShareLevels" => new QueryResult<UserItemShareLevel?> { Items = new UserItemShareLevel?[] { level } },
            "GetItemList" => new BaseItem[] { new Movie { InternalId = 10, ListItemEntryId = 100 } },
            _ => throw new NotSupportedException(m.Name),
        });
        var changed = false;
        var lists = Stub<IPlaylistManager>.Create((m, a) =>
        {
            changed = true;
            return m.Name == "RemoveFromPlaylist" ? Task.CompletedTask : null;
        });
        var previous = BaseItem.LibraryManager;
        BaseItem.LibraryManager = library;
        try
        {
            var host = new EmbyMediaServer(library, Users(user), Unused<IUserDataManager>(), Unused<ISessionManager>(), lists, new ActivePlays());
            await Assert.ThrowsAsync<SendWithheldException>(() => host.SetPlaylistItemsAsync("1", "200", Array.Empty<string>(), () => true, CancellationToken.None));
            Assert.False(changed);
            if (!visible)
            {
                Assert.Null(await host.PlaylistItemsAsync("1", "200", CancellationToken.None));
            }
        }
        finally
        {
            BaseItem.LibraryManager = previous;
        }
    }

    // r82 minor: P-6 is asked again after the removal, before the addition.
    [Fact]
    public async Task TraktAppearingDuringASetStopsTheAddition()
    {
        var user = Person();
        var playlist = new Playlist { InternalId = 200 };
        var library = Stub<ILibraryManager>.Create((m, a) => m.Name switch
        {
            "GetItemById" => (long)a![0]! == 200 ? playlist : new Movie { InternalId = 10 },
            "FilterItemsToIdsForUser" => new long[] { 200, 10 },
            "GetShareLevels" => new QueryResult<UserItemShareLevel?> { Items = new UserItemShareLevel?[] { UserItemShareLevel.ManageDelete } },
            "GetItemList" => new BaseItem[] { new Movie { InternalId = 11, ListItemEntryId = 101 } },
            _ => throw new NotSupportedException(m.Name),
        });
        var allowed = true;
        var added = false;
        var lists = Stub<IPlaylistManager>.Create((m, a) =>
        {
            if (m.Name == "RemoveFromPlaylist")
            {
                allowed = false; // a Trakt connection appears while the removal runs
                return Task.CompletedTask;
            }
            added = true;
            return null;
        });
        var previous = BaseItem.LibraryManager;
        BaseItem.LibraryManager = library;
        try
        {
            var host = new EmbyMediaServer(library, Users(user), Unused<IUserDataManager>(), Unused<ISessionManager>(), lists, new ActivePlays());
            await Assert.ThrowsAsync<SendWithheldException>(() => host.SetPlaylistItemsAsync("1", "200", new[] { "10" }, () => allowed, CancellationToken.None));
            Assert.False(added);
        }
        finally
        {
            BaseItem.LibraryManager = previous;
        }
    }

    // r82 #3: every media type is tracked (a paused song's record may be the one an application writes).
    [Fact]
    public void PlaysOfEveryMediaTypeAreTracked()
    {
        var plays = new ActivePlays();
        var user = Person();
        EntryPoint.Track(plays, new PlaybackProgressEventArgs { Users = new List<User> { user }, PlaySessionId = "song", Item = new Audio { InternalId = 5 } }, stop: false);
        Assert.Equal(new[] { "song" }, plays.Of(1));
        EntryPoint.Track(plays, new PlaybackProgressEventArgs { Users = new List<User> { user }, PlaySessionId = "song", Item = new Audio { InternalId = 5 } }, stop: true);
        Assert.Empty(plays.Of(1));
    }
}
