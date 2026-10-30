using System.Text.Json;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

/// <summary>A host for intake: only the P-6 gate is read on the event thread.</summary>
internal sealed class GateHost : IMediaServerHost
{
    public TraktGate Gate = TraktGate.Clear;

    public List<ServerItemView> Library = new();
    public int PageSize = 2;

    public TraktGate TraktState(string userId) => Gate;

    /// <summary>Runs before each page is read (a library changing during an enumeration).</summary>
    public Action<string?>? OnPage;

    public int Pages;

    public Task<ServerItemPage> ItemsAsync(string userId, IReadOnlyCollection<ServerItemKind> kinds, string? pageToken, CancellationToken ct)
    {
        Pages++;
        OnPage?.Invoke(pageToken);
        var start = pageToken == null ? 0 : int.Parse(pageToken);
        var page = Library.Where(i => kinds.Contains(i.Kind)).Skip(start).Take(PageSize).ToList();
        var next = start + PageSize < Library.Count ? (start + PageSize).ToString() : null;
        return Task.FromResult(new ServerItemPage(page, next));
    }

    /// <summary>Items read back one by one (a link flow's read-back); unknown -> NotSupported, a null entry -> gone.</summary>
    public Dictionary<string, ServerItemView?> Items = new();

    public Task<ServerItemView?> ItemAsync(string userId, string itemId, CancellationToken ct) =>
        Items.TryGetValue(itemId, out var v) ? Task.FromResult(v) : throw new NotSupportedException();
    public Task<IReadOnlyList<ProviderIds?>> CoveredEpisodeIdsAsync(string itemId, CancellationToken ct) => throw new NotSupportedException();
    /// <summary>Emby-style shared user-data groups (item -> its group); Jellyfin's behavior (each item alone) by default.</summary>
    public Dictionary<string, string[]> Groups = new();

    public Task<IReadOnlyList<string>> SharedGroupAsync(string itemId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Groups.TryGetValue(itemId, out var g) ? g : new[] { itemId });
    public bool IsPlaybackActive(string userId, IReadOnlyCollection<string> itemIds) => false;
    public Task<bool> ApplyUserDataAsync(string userId, string itemId, UserDataChange change, CancellationToken ct) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>?> PlaylistItemsAsync(string userId, string playlistId, CancellationToken ct) => throw new NotSupportedException();
    public Task<string> CreatePlaylistAsync(string userId, string name, string ownerToken, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct) => throw new NotSupportedException();
    public Task<string?> FindPlaylistByTokenAsync(string userId, string ownerToken, CancellationToken ct) => throw new NotSupportedException();
    public Task SetPlaylistItemsAsync(string userId, string playlistId, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>C4 step 3: plays and user-data saves journaled field by field (A-S5, A-S6).</summary>
public class IntakeTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope A = new("u1", 77);
    private readonly JournalFixture _f = new();
    private readonly GateHost _host = new();
    private ISqlDatabase _db = null!;
    private Intake _intake = null!;
    private bool _premium = true;
    private long _gen;

    public void Dispose() => _f.Dispose();

    private void Setup(bool link = true)
    {
        _db = _f.Open();
        if (link)
        {
            using var tx = _db.Begin();
            _gen = LinkTransition.Apply(tx, "u1", new ConnectionRecord { State = ConnectionState.Linked, Account = 77 }, T0).Generation;
            tx.Commit();
        }
        _intake = new Intake(_db, _host, _ => _premium);
    }

    private static ServerItemView Movie(string id = "m1") => new() { ItemId = id, Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: 550) };

    private static ServerItemView Episode(string id = "e1", int? end = null, long? tvdb = 9001) => new()
    {
        ItemId = id, Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: tvdb), SeriesItemId = "s1",
        SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 2, NumberEnd = end,
    };

    private void Play(PlaybackEventKind kind, ServerItemView item, string session, bool complete = false, long pos = 0, IReadOnlyList<ProviderIds?>? covered = null) =>
        _intake.OnPlayback(new PlaybackEvent
        {
            Kind = kind, UserId = "u1", ItemId = item.ItemId, PlaySessionId = session, PositionMs = pos, DurationMs = 2_400_000,
            PlayedToCompletion = complete, At = T0, Item = item, CoveredEpisodes = covered,
        });

    private void Save(SaveReason reason, ServerUserData data, ServerItemView? item = null, DateTimeOffset? at = null) =>
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = (item ?? Movie()).ItemId, Reason = reason, Data = data, At = at ?? T0, Item = item ?? Movie() });

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private IReadOnlyList<ActionRecord> Open() => In(tx => Actions.Open(tx, A, 100));

    private static JsonElement P(ActionRecord a) => JsonDocument.Parse(a.Payload).RootElement;

    [Fact]
    public void TheRouteIsFixedAtStartUnderTheLinksGeneration()
    {
        Setup();
        Play(PlaybackEventKind.Started, Movie(), "s-premium");
        Play(PlaybackEventKind.Started, new ServerItemView { ItemId = "m2", Kind = ServerItemKind.Movie }, "s-noid");
        _premium = false;
        Play(PlaybackEventKind.Started, Movie(), "s-free");
        _premium = true;
        Play(PlaybackEventKind.Started, Episode(end: 3), "s-multi");
        Play(PlaybackEventKind.Started, Episode(tvdb: null), "s-noepid");
        var routes = In(tx => new[] { "s-premium", "s-free", "s-multi", "s-noepid", "s-noid" }.Select(x => Plays.Get(tx, A, x)!).ToList());
        Assert.Equal(new[] { CompletionRoute.Scrobble, CompletionRoute.History, CompletionRoute.History, CompletionRoute.History, CompletionRoute.History },
            routes.Select(p => p.Route));
        Assert.All(routes, p => Assert.Equal(_gen, p.Generation));
        Assert.True(routes[2].Multi);
        Assert.NotNull(In(tx => ServerItems.Get(tx, "e1")));
    }

    [Fact]
    public void AScrobblePlayJournalsEveryStopOnceAHistoryPlayOnlyACompletion()
    {
        Setup();
        Play(PlaybackEventKind.Started, Movie(), "s1");
        Play(PlaybackEventKind.Stopped, Movie(), "s1", complete: false, pos: 120_000);
        Play(PlaybackEventKind.Stopped, Movie(), "s1", complete: true, pos: 2_300_000); // a repeated stop adds nothing
        var a = Assert.Single(Open());
        Assert.Equal((ActionKinds.Completion, false, 120_000L), (a.Kind, P(a).GetProperty("completed").GetBoolean(), P(a).GetProperty("position_ms").GetInt64()));
        Assert.Equal(a.Id, In(tx => Plays.Get(tx, A, "s1"))!.ActionId);

        _premium = false;
        Play(PlaybackEventKind.Started, Movie("m3"), "s2");
        Play(PlaybackEventKind.Stopped, Movie("m3"), "s2", complete: false);
        Assert.Single(Open());
        Play(PlaybackEventKind.Stopped, Movie("m3"), "s2", complete: true);
        Assert.Equal(2, Open().Count);
    }

    [Fact]
    public void AMultiEpisodeFileNeedsEveryCoveredEpisodesOwnId()
    {
        Setup();
        Play(PlaybackEventKind.Started, Episode(end: 3), "m");
        Play(PlaybackEventKind.Stopped, Episode(end: 3), "m", complete: true, covered: new ProviderIds?[] { new(tvdb: 1), null });
        Assert.Empty(Open());
        Assert.Equal("unsupported_multi_episode", Assert.Single(In(tx => Conflicts.Open(tx, A, 10))).Kind);

        Play(PlaybackEventKind.Started, Episode("e9", end: 3), "m2");
        Play(PlaybackEventKind.Stopped, Episode("e9", end: 3), "m2", complete: true, covered: new ProviderIds?[] { new(tvdb: 1), new(tmdb: 2) });
        var acts = Open();
        Assert.Equal(2, acts.Count);
        Assert.Equal(new long[] { 0, 1 }, acts.Select(x => P(x).GetProperty("covered_index").GetInt64()));
        Assert.Equal(2, P(acts[1]).GetProperty("ids").GetProperty("tmdb").GetInt64());
        Assert.Equal(acts[0].Id, In(tx => Plays.Get(tx, A, "m2"))!.ActionId);
    }

    [Fact]
    public void NothingIsJournaledWhileBlockedOrUnlinked()
    {
        Setup();
        _host.Gate = TraktGate.Unknown;
        Play(PlaybackEventKind.Started, Movie(), "s");
        Play(PlaybackEventKind.Stopped, Movie(), "s", complete: true);
        Assert.Null(In(tx => Plays.Get(tx, A, "s")));
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 7 });
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        Assert.Empty(Open());
        Assert.Equal(PlayedProvenance.NonExportable, In(tx => ObservedFields.Get(tx, "u1", "m1", "rating")).Provenance);
    }

    // A-S6 on Jellyfin, one item in order: only UpdateUserData with a changed numeric rating exports.
    [Fact]
    public void TheJellyfinThumbsSequenceExportsOnlyNumericRatings()
    {
        Setup();
        Save(SaveReason.Other, new ServerUserData()); // the first sighting: not a change
        var steps = new (SaveReason Reason, double? Rating, bool? Likes, double? Exported)[]
        {
            (SaveReason.UpdateUserData, 8.5, true, 8.5),
            (SaveReason.UpdateUserRating, 10, true, null),   // thumbs-up stores 10
            (SaveReason.UpdateUserData, 10, true, null),     // the same value: no change
            (SaveReason.UpdateUserRating, 1, false, null),   // thumbs-down stores 1
            (SaveReason.UpdateUserRating, null, null, null), // cleared: a removal never exports
            (SaveReason.UpdateUserData, 6, false, 6),
        };
        var exported = new List<double>();
        foreach (var st in steps)
        {
            Save(st.Reason, new ServerUserData { Rating = st.Rating, Likes = st.Likes });
            var open = Open().Where(a => a.Kind == ActionKinds.Rating).ToList();
            if (st.Exported != null)
            {
                Assert.Equal(st.Exported.Value, P(Assert.Single(open)).GetProperty("value").GetDouble());
                exported.Add(st.Exported.Value);
            }
        }
        // Coalesced: the later numeric rating replaced the earlier one still waiting.
        Assert.Equal(6, P(Assert.Single(Open())).GetProperty("value").GetDouble());
        Assert.Equal(new[] { 8.5, 6 }, exported);
    }

    // C4b v3: ownership by operation. An event the host raised during our own save is ours (its pending application is
    // acknowledged, not deleted; nothing in it exports); a genuine edit is its own event and exports, whatever its value.
    [Fact]
    public void OurOwnSaveIsSkippedAndAGenuineEditOfTheSameValueExports()
    {
        Setup();
        Save(SaveReason.Other, new ServerUserData { IsFavorite = false, Rating = 5 });
        var application = In(tx => PendingApplications.Add(tx, A, "m1", "favorite", "0", "1", T0));
        _intake.OnUserData(new UserDataSaved
        {
            UserId = "u1", ItemId = "m1", Reason = SaveReason.UpdateUserData, Data = new ServerUserData { IsFavorite = true, Rating = 5 }, At = T0,
            Item = Movie(), OwnSave = true, Applications = new[] { application },
        });
        Assert.Empty(Open());
        Assert.Equal(PlayedProvenance.NonExportable, In(tx => ObservedFields.Get(tx, "u1", "m1", "favorite")).Provenance);
        Assert.Equal(1L, In(tx => tx.Query("SELECT COUNT(*) FROM pending_applications WHERE acknowledged_at IS NOT NULL")[0].Long(0)));
        // A genuine edit is never matched by value: the person's own favorite of another item with an equal intent exports.
        Save(SaveReason.Other, new ServerUserData { IsFavorite = false }, Movie("m2"));
        In(tx => PendingApplications.Add(tx, A, "m2", "favorite", "0", "1", T0));
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = true }, Movie("m2"));
        Assert.Equal((ActionKinds.Favorite, "m2"), Assert.Single(Open()) is var a ? (a.Kind, a.ItemId) : default);
        // Emby: a client edit arrives as Import and never exports.
        Save(SaveReason.Import, new ServerUserData { IsFavorite = false, Rating = 4 });
        Assert.Single(Open());
    }

    [Fact]
    public void PlayedStateChangesAreOneCoalescedField()
    {
        Setup();
        var ep = Episode();
        Save(SaveReason.Other, new ServerUserData(), ep);
        var watchedAt = T0.AddDays(-3);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, PlayCount = 1, LastPlayedDate = watchedAt }, ep);
        var played = Assert.Single(Open());
        Assert.Equal((ActionKinds.Played, watchedAt), (played.Kind, P(played).GetProperty("at").GetDateTimeOffset()));
        Assert.Equal(121361, P(played).GetProperty("series").GetProperty("tvdb").GetInt64());
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false }, ep);
        Assert.Equal(ActionKinds.Unplayed, Assert.Single(Open()).Kind);
        // A playback save alone is no watch evidence (Phase E design v11, E-a: Emby keeps an existing played bit on an
        // incomplete stop); a completed playback is, and makes the waiting unwatch obsolete (r38).
        Save(SaveReason.PlaybackFinished, new ServerUserData { Played = true, PlayCount = 2 }, ep);
        Assert.Equal(ActionKinds.Unplayed, Assert.Single(Open()).Kind);
        Play(PlaybackEventKind.Started, ep, "p1");
        Play(PlaybackEventKind.Stopped, ep, "p1", complete: true);
        Assert.DoesNotContain(Open(), a => a.Kind == ActionKinds.Unplayed);
    }

    [Fact]
    public void AFrozenChangeIsNeverSupersededTheNewerOneWaitsBesideIt()
    {
        Setup();
        Save(SaveReason.Other, new ServerUserData());
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = true });
        var first = Assert.Single(Open());
        In(tx =>
        {
            Actions.Map(tx, A, first.Id, "mp:1", null, 1, T0);
            Actions.Freeze(tx, A, _gen, "field", FrozenRequest.Freeze("POST", "v1/sync/favorites", new byte[] { 1 }, _gen, T0), 1, new[] { first.Id }, T0);
            return 0;
        });
        Assert.True(In(tx => Actions.InFlight(tx, A, ActionKinds.Favorite, "m1")));
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = false });
        Assert.Equal(Actions.Frozen, In(tx => Actions.Get(tx, A, first.Id))!.State);
        Assert.False(P(Assert.Single(Open())).GetProperty("value").GetBoolean());
    }

    [Fact]
    public void AnUnlinkedServerUserIsOnlyObserved()
    {
        Setup(link: false);
        Play(PlaybackEventKind.Started, Movie(), "s");
        Save(SaveReason.Other, new ServerUserData());
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        Assert.Equal((true, "8"), In(tx => ObservedFields.Get(tx, "u1", "m1", "rating")) is var o ? (o.Seen, o.Value) : default);
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM actions")[0].Long(0)));
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM plays")[0].Long(0)));
    }

    // ---- Phase E design v11, E-c: a multi-episode file never exports, by any path --------------------------------------

    [Fact]
    public void AMultiEpisodeFilesPlayedEditsAreObservedReportedOnceAndNeverExported()
    {
        Setup();
        var file = Episode("e23", end: 3);
        Save(SaveReason.Other, new ServerUserData(), file);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, PlayCount = 1 }, file);
        Assert.Empty(Open());
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false }, file);
        Assert.Empty(Open());
        Assert.Equal("unsupported_multi_episode", Assert.Single(In(tx => Conflicts.Open(tx, A, 10))).Kind);
        Assert.Equal("0", In(tx => ObservedFields.Get(tx, "u1", "e23", "played")).Value);
    }

    [Fact]
    public void BringingEarlierWatchesSkipsAMultiEpisodeFile()
    {
        Setup();
        Save(SaveReason.Other, new ServerUserData { Played = true }, Movie());
        Save(SaveReason.Other, new ServerUserData { Played = true }, Episode("e23", end: 3));
        Assert.Equal(1, BaselinePass.BringEarlierWatches(_db, A, T0));
        Assert.Equal("m1", Assert.Single(Open()).ItemId);
    }
}
