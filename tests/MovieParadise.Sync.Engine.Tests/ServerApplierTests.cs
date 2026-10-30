using System.Net;
using System.Net.Http;
using System.Text;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

/// <summary>A server for the applier: items with user data, saves that raise their own (OwnSave) callbacks, playlists by token.</summary>
internal sealed class FakeServer : IMediaServerHost
{
    public readonly Dictionary<string, ServerItemView> Items = new();
    public readonly Dictionary<string, string[]> Groups = new();

    /// <summary>
    /// Emby's shared records as the plugin does NOT see them (Phase E design v11): a save lands on every item of the record,
    /// SharedGroupAsync still answers the item alone, and the callback is raised for the saved item only.
    /// </summary>
    public readonly Dictionary<string, string[]> Records = new();
    public readonly HashSet<string> Playing = new();
    public readonly Dictionary<string, (string Name, string? Token, List<string> Items)> Lists = new();
    public readonly List<(string Item, UserDataChange Change)> Saves = new();
    public TraktGate Gate = TraktGate.Clear;
    public Intake? Intake;
    public bool CrashAfterCallback;

    /// <summary>The host answers "nothing saved" (the item is no longer the user's to see): J1a #6.</summary>
    public bool RefuseSaves;
    public Func<DateTimeOffset> Now = () => DateTimeOffset.UnixEpoch;

    public TraktGate TraktState(string userId) => Gate;

    /// <summary>Runs once the enumeration's snapshot is taken (an edit racing the enumeration).</summary>
    public Action? AfterEnumeration;

    public Task<ServerItemPage> ItemsAsync(string userId, IReadOnlyCollection<ServerItemKind> kinds, string? pageToken, CancellationToken ct)
    {
        var items = Items.Values.Where(i => kinds.Contains(i.Kind)).Select(Snapshot).ToList();
        AfterEnumeration?.Invoke();
        return Task.FromResult(new ServerItemPage(items, null));
    }

    private static ServerItemView Snapshot(ServerItemView v) => v.UserData == null ? v : new ServerItemView
    {
        ItemId = v.ItemId, Kind = v.Kind, Ids = v.Ids, SeriesItemId = v.SeriesItemId, SeriesIds = v.SeriesIds, Season = v.Season, Number = v.Number,
        NumberEnd = v.NumberEnd,
        UserData = new ServerUserData
        {
            Played = v.UserData.Played, PlayCount = v.UserData.PlayCount, LastPlayedDate = v.UserData.LastPlayedDate, IsFavorite = v.UserData.IsFavorite,
            Rating = v.UserData.Rating, Likes = v.UserData.Likes, PlaybackPositionTicks = v.UserData.PlaybackPositionTicks,
        },
    };

    /// <summary>Runs while an item is read (a callback racing the reader).</summary>
    public Action<string>? OnRead;

    public Task<ServerItemView?> ItemAsync(string userId, string itemId, CancellationToken ct)
    {
        var snapshot = Items.TryGetValue(itemId, out var found) ? Snapshot(found) : null;
        OnRead?.Invoke(itemId);
        return Task.FromResult(snapshot);
    }

    public Task<IReadOnlyList<ProviderIds?>> CoveredEpisodeIdsAsync(string itemId, CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<string>> SharedGroupAsync(string itemId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Groups.TryGetValue(itemId, out var g) ? g : new[] { itemId });

    public bool IsPlaybackActive(string userId, IReadOnlyCollection<string> itemIds) => itemIds.Any(Playing.Contains);

    public Task<bool> ApplyUserDataAsync(string userId, string itemId, UserDataChange change, CancellationToken ct)
    {
        if (RefuseSaves)
        {
            return Task.FromResult(false);
        }
        Saves.Add((itemId, change));
        var record = Records.TryGetValue(itemId, out var r) ? r : null;
        foreach (var member in record ?? (Groups.TryGetValue(itemId, out var g) ? g : new[] { itemId }))
        {
            var d = Items[member].UserData!;
            if (change.Played != null) d.Played = change.Played.Value;
            if (change.PlayCount != null) d.PlayCount = change.PlayCount.Value;
            if (change.LastPlayedDate != null) d.LastPlayedDate = change.LastPlayedDate;
            if (change.ClearLastPlayedDate) d.LastPlayedDate = null;
            if (change.IsFavorite != null) d.IsFavorite = change.IsFavorite.Value;
            if (change.Rating != null) d.Rating = change.Rating;
            if (change.ClearRating) d.Rating = null;
            if (change.PlaybackPositionTicks != null) d.PlaybackPositionTicks = change.PlaybackPositionTicks.Value;
            if (record != null && member != itemId)
            {
                continue; // Emby raises the save's callback for the saved item only
            }
            // The host raises the save's callback synchronously, flagged as the plugin's own.
            Intake?.OnUserData(new UserDataSaved
            {
                UserId = userId, ItemId = member, Reason = SaveReason.UpdateUserData, At = Now(), Item = Items[member], OwnSave = true, Applications = change.Applications,
                Data = new ServerUserData
                {
                    Played = d.Played, PlayCount = d.PlayCount, LastPlayedDate = d.LastPlayedDate, IsFavorite = d.IsFavorite, Rating = d.Rating,
                    Likes = d.Likes, PlaybackPositionTicks = d.PlaybackPositionTicks,
                },
            });
        }
        if (CrashAfterCallback)
        {
            throw new IOException("the process stopped after the save");
        }
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<string>?> PlaylistItemsAsync(string userId, string playlistId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>?>(Lists.TryGetValue(playlistId, out var l) ? l.Items : null);

    /// <summary>A creation that fails after the server created the playlist: "untagged" (before the token), or "tagged".</summary>
    public string? CreateFailure;

    /// <summary>Runs inside a set, before the write (a new episode discovered during a refresh).</summary>
    public Action? DuringSet;

    public int Sets;

    /// <summary>Runs as the creation starts, before the host asks P-6 (a Trakt connection appearing meanwhile).</summary>
    public Action? BeforeCreate;

    public Task<string> CreatePlaylistAsync(string userId, string name, string ownerToken, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct)
    {
        BeforeCreate?.Invoke();
        if (!mayWrite())
        {
            throw new SendWithheldException(); // P-6 before the creation: nothing created
        }
        var id = "pl-" + (Lists.Count + 1);
        Lists[id] = (name, null, itemIds.ToList()); // Emby persists the playlist before it can carry the token
        if (CreateFailure == "untagged")
        {
            throw new IOException("failed after the creation, before the tagging");
        }
        Lists[id] = (name, ownerToken, itemIds.ToList());
        if (CreateFailure == "tagged")
        {
            throw new IOException("failed after the tagging, before the id was returned");
        }
        return Task.FromResult(id);
    }

    public Task<string?> FindPlaylistByTokenAsync(string userId, string ownerToken, CancellationToken ct) =>
        Task.FromResult(Lists.Where(l => l.Value.Token == ownerToken).Select(l => l.Key).FirstOrDefault());

    public Task SetPlaylistItemsAsync(string userId, string playlistId, IReadOnlyList<string> itemIds, Func<bool> mayWrite, CancellationToken ct)
    {
        DuringSet?.Invoke();
        if (!mayWrite())
        {
            throw new SendWithheldException(); // P-6 after the expansion, before the write
        }
        Sets++;
        var l = Lists[playlistId];
        Lists[playlistId] = (l.Name, l.Token, itemIds.ToList());
        return Task.CompletedTask;
    }
}

/// <summary>C4b: Movie Paradise's state applied to the server (design v7).</summary>
public class ServerApplierTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope A = new("u1", 77);
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly FakeServer _server = new();
    private readonly LinkGate _gate = new();
    private readonly ApplySwitches _switches = new();
    private ISqlDatabase _db = null!;
    private ServerApplier _applier = null!;
    private OutboundPlanner _planner = null!;
    private FeedFollower _feed = null!;
    private Intake _intake = null!;
    private LinkBinding _link;
    private DateTimeOffset _now = T0;

    public void Dispose() => _f.Dispose();

    private static ServerItemView Movie(string id, long tmdb, ServerUserData data) => new() { ItemId = id, Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: tmdb), UserData = data };

    private async Task Setup(params string[] titles)
    {
        _db = _f.Open();
        _server.Now = () => _now;
        using (var tx = _db.Begin())
        {
            var rec = new ConnectionRecord
            {
                State = ConnectionState.Linked, Account = 77, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0.AddDays(30),
                Scope = "library:read library:write", Username = "someone",
            };
            LinkTransition.Apply(tx, "u1", rec, T0);
            _link = rec.Binding;
            tx.Commit();
        }
        await BaselinePass.RunAsync(_server, _db, "u1", () => _now, CancellationToken.None);
        Build();
        Replicate(titles);
    }

    private void Build()
    {
        _db = _f.Open();
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        var tokens = new TokenCoordinator(new SqlConnectionStore(_db, "u1"), transport, "c", "https://developer-api.example", () => _now);
        var sender = new BoundSender("u1", tokens, transport);
        var pacer = new Pacer(() => _now, () => 0.5);
        _intake = new Intake(_db, _server, _ => false);
        _server.Intake = _intake;
        var resolver = new IdentityResolver(_db, A, sender, pacer, () => _now);
        _applier = new ServerApplier(_db, A, _server, sender, resolver, pacer, () => _switches, () => _now);
        _planner = new OutboundPlanner(_db, A, resolver, _server, "jellyfin-test", () => new SyncSwitches(), () => _now);
        _feed = new FeedFollower(_db, A, sender, pacer, () => _now);
    }

    /// <summary>A caught-up replica page with these titles, each marked dirty for the applier.</summary>
    private void Replicate(params string[] titles)
    {
        using var tx = _db.Begin();
        if (Replica.Generations(tx, A).Current == 0)
        {
            Replica.StartBootstrap(tx, A);
        }
        Replica.BeginTraversal(tx, A);
        var body = Encoding.UTF8.GetBytes($"{{\"items\":[{string.Join(",", titles)}],\"next_cursor\":\"c\",\"caught_up\":true}}");
        var seq = Feed.Receive(tx, A, null, "c", true, body);
        var page = FeedPageBody.Read(body)!;
        Replica.Fold(tx, A, seq, page);
        foreach (var c in page.Items!)
        {
            ApplyDirty.Mark(tx, A, c.MediaId!.Value, _now);
        }
        Feed.MarkApplied(tx, A, seq);
        tx.Commit();
    }

    private async Task<DateTimeOffset?> Apply()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _applier.ApplyAsync(hold, _link, CancellationToken.None);
    }

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private static string Lib(bool favorite = false, string rating = "null", string extra = "") =>
        $"{{\"library\":{{\"status\":null,\"favorite\":{(favorite ? "true" : "false")},\"rating\":{rating}}}{extra}}}";

    private static string Title(long mp, long tmdb, string state) =>
        $"{{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":{mp},\"media\":{{\"type\":\"movie\",\"ids\":{{\"mp\":{mp},\"tmdb\":{tmdb},\"imdb\":null,\"tvdb\":null}}}},\"state\":{state}}}";

    [Fact]
    public async Task AFavoriteReachesEveryCopyOnceAndIsNeverExported()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        _server.Items["m1b"] = Movie("m1b", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(favorite: true)));
        await Apply();
        Assert.True(_server.Items["m1"].UserData!.IsFavorite && _server.Items["m1b"].UserData!.IsFavorite);
        Assert.Equal(2, _server.Saves.Count);
        Assert.Empty(In(tx => Actions.Open(tx, A, 10))); // our own saves' callbacks are never exports
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM pending_applications")[0].Long(0)));
        await Apply();
        Assert.Equal(2, _server.Saves.Count); // nothing more
    }

    [Fact]
    public async Task AnEmbyGroupGetsOneSave()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        _server.Items["m1b"] = Movie("m1b", 550, new ServerUserData());
        _server.Groups["m1"] = _server.Groups["m1b"] = new[] { "m1", "m1b" };
        await Setup(Title(5, 550, Lib(favorite: true)));
        await Apply();
        Assert.Single(_server.Saves);
        Assert.True(_server.Items["m1b"].UserData!.IsFavorite);
    }

    [Fact]
    public async Task AServerOnlyRatingIsNeverCleared()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { Rating = 8 });
        await Setup(Title(5, 550, Lib()));
        await Apply();
        Replicate(Title(5, 550, Lib()));
        await Apply();
        Assert.Empty(_server.Saves);
        Assert.Equal(8, _server.Items["m1"].UserData!.Rating);
    }

    [Fact]
    public async Task MpWinsABothSidedChangeAndTheLosingProposalIsMarkedLost()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { Rating = 7 });
        await Setup(Title(5, 550, Lib(rating: "7")));
        await Apply(); // pair (7,7)
        _server.Items["m1"].UserData!.Rating = 8;
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1", Reason = SaveReason.UpdateUserData, Data = new ServerUserData { Rating = 8 }, At = _now, Item = _server.Items["m1"] });
        Replicate(Title(5, 550, Lib(rating: "6")));
        await Apply();
        Assert.Equal(6, _server.Items["m1"].UserData!.Rating);
        Assert.True(In(tx => tx.Query("SELECT lost FROM actions WHERE kind = 'rating'")[0].Long(0)) == 1);
    }

    [Fact]
    public async Task AnUntouchedCopyReceivesOurExportedValue()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { Rating = 8 });
        _server.Items["m1c"] = Movie("m1c", 550, new ServerUserData { Rating = 7 });
        await Setup(Title(5, 550, Lib(rating: "7")));
        // C4a exported copy A's 8: A's pair (8,8), the target's ack 8 (the replica still shows 7), the export recorded.
        In(tx =>
        {
            Baselines.Put(tx, A, "item:m1", ActionKinds.Rating, new FieldBaseline<double?>(8, 8), "mp:5");
            Baselines.Put(tx, A, "item:m1c", ActionKinds.Rating, new FieldBaseline<double?>(7, 7), "mp:5");
            var tick = FieldAcks.Record(tx, A, "mp:5", ActionKinds.Rating, "8");
            TargetExports.Record(tx, A, "mp:5", ActionKinds.Rating, "8", _now.AddMinutes(-1), tick);
            return 0;
        });
        await Apply();
        Assert.Equal(8, _server.Items["m1c"].UserData!.Rating);
        Assert.Equal("m1c", Assert.Single(_server.Saves).Item);
    }

    [Fact]
    public async Task TheWatchedSummaryFollowsMovieParadiseBothWays()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":2,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}")));
        await Apply();
        var d = _server.Items["m1"].UserData!;
        Assert.Equal((true, 2, new DateTimeOffset(2026, 10, 20, 20, 0, 0, TimeSpan.Zero)), (d.Played, d.PlayCount, d.LastPlayedDate!.Value));
        // One play removed and the date corrected backwards: applied as well.
        Replicate(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-01T20:00:00Z\"}")));
        await Apply();
        Assert.Equal((1, new DateTimeOffset(2026, 10, 1, 20, 0, 0, TimeSpan.Zero)), (d.PlayCount, d.LastPlayedDate!.Value));
        // Undated: the date is removed, never left behind.
        Replicate(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":null}")));
        await Apply();
        Assert.Null(d.LastPlayedDate);
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
    }

    [Fact]
    public async Task APendingLocalWatchDefersTheProjection()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}")));
        In(tx => Actions.Record(tx, A, ActionKinds.Played, "m1", _now, "{\"v\":1,\"type\":\"movie\",\"ids\":{}}", PlayedProvenance.Explicit, _now, watch: true));
        var retry = await Apply();
        Assert.Empty(_server.Saves);
        Assert.False(_server.Items["m1"].UserData!.Played);
    }

    [Fact]
    public async Task ACandidateClearIsVerifiedAndAppliedOnlyThen()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}")));
        await Apply(); // projected: played
        Assert.True(_server.Items["m1"].UserData!.Played);
        Replicate(Title(5, 550, Lib())); // MP no longer shows it watched
        _h.Then(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\"}}");
        var retry = await Apply();
        Assert.True(_server.Items["m1"].UserData!.Played); // verification unavailable: nothing cleared
        Assert.NotNull(retry);
        _now = retry!.Value.AddMinutes(5); // the next pass, after the server's wait
        _h.Then(HttpStatusCode.OK, "{\"items\":[{\"ref\":\"tmdb:movie:550\",\"status\":\"ok\",\"media\":{\"ids\":{\"mp\":5}},\"library\":{\"status\":null,\"plays\":0}}]}");
        await Apply();
        Assert.False(_server.Items["m1"].UserData!.Played);
        Assert.Equal("/v1/library/check?ids=tmdb%3Amovie%3A550", _h.Seen[^1].Request.RequestUri!.PathAndQuery); // by the item's own ids (r51)
    }

    [Fact]
    public async Task ACrashAfterOurCallbackIsFinalizedByRecovery()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(favorite: true)));
        _server.CrashAfterCallback = true;
        await Assert.ThrowsAsync<IOException>(Apply);
        Assert.Equal(1L, In(tx => tx.Query("SELECT COUNT(*) FROM pending_applications WHERE acknowledged_at IS NOT NULL")[0].Long(0)));
        _server.CrashAfterCallback = false;
        Build(); // a restart
        _now = T0.AddMinutes(6);
        await Apply();
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM pending_applications")[0].Long(0)));
        Assert.True(In(tx => Baselines.Get<bool>(tx, A, "item:m1", ActionKinds.Favorite)) is var b && b.Known && b.Mp && b.Server);
        Assert.Single(_server.Saves); // nothing saved again
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
    }

    [Fact]
    public async Task ToWatchIsOnePlaylistFoundByItsTokenNeverByName()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        _server.Lists["user-list"] = ("Movie Paradise To Watch", null, new List<string> { "x" }); // the person's own, same name
        await Setup(Title(5, 550, Lib(extra: ",\"on_watchlist\":true")));
        // A crash after the host created and tagged ours, before its id was recorded.
        var token = "mp-towatch-crash";
        In(tx =>
        {
            Playlists.Reserve(tx, "u1", token, _now);
            Playlists.MarkAttempted(tx, "u1", _now);
            return 0;
        });
        _server.Lists["pl-crashed"] = ("Movie Paradise To Watch", token, new List<string>());
        await Apply();
        Assert.Equal(2, _server.Lists.Count); // adopted by token: no second playlist
        Assert.Equal(new[] { "m1" }, _server.Lists["pl-crashed"].Items);
        Assert.Equal(new List<string> { "x" }, _server.Lists["user-list"].Items); // the person's playlist untouched
        Assert.Equal(("pl-crashed", Playlists.Ready), In(tx => Playlists.Get(tx, "u1")) is var p ? (p!.PlaylistId, p.State) : default);
    }

    [Fact]
    public async Task ResumeGoesOnlyWhenNewerThanLocalPlaybackAndToAnIsolatedItem()
    {
        _switches.ResumeToServer = true;
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"playback\":[{\"id\":\"pb:5\",\"type\":\"movie\",\"position_ms\":600000,\"event_at\":\"2026-10-30T11:00:00Z\"}]")));
        // The person played further locally after MP's point.
        _intake.OnPlayback(new PlaybackEvent { Kind = PlaybackEventKind.Stopped, UserId = "u1", ItemId = "m1", PlaySessionId = "s", PositionMs = 1_800_000, At = T0.AddMinutes(-30), Item = _server.Items["m1"] });
        await Apply();
        Assert.Equal(0, _server.Items["m1"].UserData!.PlaybackPositionTicks);
        // A newer MP point goes.
        Replicate(Title(5, 550, Lib(extra: ",\"playback\":[{\"id\":\"pb:5\",\"type\":\"movie\",\"position_ms\":2000000,\"event_at\":\"2026-10-30T11:45:00Z\"}]")));
        await Apply();
        Assert.Equal(2_000_000L * 10000, _server.Items["m1"].UserData!.PlaybackPositionTicks);
    }

    [Fact]
    public async Task NothingIsAppliedWhileBlockedOrPlaying()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(favorite: true)));
        _server.Gate = TraktGate.Blocked;
        await Apply();
        _server.Gate = TraktGate.Clear;
        _server.Playing.Add("m1");
        var retry = await Apply();
        Assert.Empty(_server.Saves);
        Assert.NotNull(retry);
        _server.Playing.Clear();
        await Apply();
        Assert.Empty(_server.Saves); // the held title waits durably for its retry time (r72), even when woken earlier
        _now = retry!.Value;
        await Apply();
        Assert.Single(_server.Saves);
    }

    private static string Show(long mp, long tvdb, string state) =>
        $"{{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":{mp},\"media\":{{\"type\":\"show\",\"ids\":{{\"mp\":{mp},\"tmdb\":null,\"imdb\":null,\"tvdb\":{tvdb}}}}},\"state\":{state}}}";

    private void ShowItems()
    {
        _server.Items["s1"] = new ServerItemView { ItemId = "s1", Kind = ServerItemKind.Series, Ids = new ProviderIds(tvdb: 121361), UserData = new ServerUserData() };
        _server.Items["e2"] = new ServerItemView
        {
            ItemId = "e2", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9002), SeriesItemId = "s1", SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 2,
            UserData = new ServerUserData(),
        };
        _server.Items["e3"] = new ServerItemView
        {
            ItemId = "e3", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9003), SeriesItemId = "s1", SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 3,
            UserData = new ServerUserData(),
        };
        _server.Items["e45"] = new ServerItemView
        {
            ItemId = "e45", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9004), SeriesItemId = "s1", SeriesIds = new ProviderIds(tvdb: 121361), Season = 1, Number = 4,
            NumberEnd = 5, UserData = new ServerUserData(),
        };
    }

    private void Index() => In(tx =>
    {
        Identity.PutIndex(tx, 20, new[]
        {
            new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202), new MpEpisode(1, 3, new ProviderIds(tvdb: 9003), 203),
            new MpEpisode(1, 4, new ProviderIds(tvdb: 9004), 204), new MpEpisode(1, 5, new ProviderIds(tvdb: 9005), 205),
        }, "1", _now);
        return 0;
    });

    private static string Watched(params (long Mp, int Plays)[] eps) =>
        ",\"watched\":{\"structure_epoch\":1,\"seasons\":[{\"number\":1,\"episodes\":[" + string.Join(",", eps.Select(e =>
            $"{{\"number\":{e.Mp - 200},\"ids\":{{\"mp\":{e.Mp}}},\"plays\":{e.Plays},\"claimed\":false,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}}")) + "]}]}";

    // Episodes by exact id on the show's index; a multi-episode file is never a target, even when its first episode is watched.
    [Fact]
    public async Task EpisodesAreAppliedByIdAndAMultiEpisodeFileIsLeftAlone()
    {
        ShowItems();
        await Setup();
        Index();
        Replicate(Show(20, 121361, "{\"library\":null" + Watched((202, 1), (204, 1)) + "}"));
        await Apply();
        Assert.True(_server.Items["e2"].UserData!.Played);
        Assert.False(_server.Items["e3"].UserData!.Played);
        Assert.False(_server.Items["e45"].UserData!.Played); // E4 is watched in MP, but the file also holds E5
        Assert.Equal("e2", Assert.Single(_server.Saves).Item);
    }

    // P-2: a clear whose episode the catalog no longer lists is preserved and reported; the show's other watch stays.
    [Fact]
    public async Task AnUnlistedEpisodeIsNeverClearedOnlyReported()
    {
        ShowItems();
        await Setup();
        Index();
        Replicate(Show(20, 121361, "{\"library\":null" + Watched((202, 1), (203, 1)) + "}"));
        await Apply(); // E2 and E3 projected
        Replicate(Show(20, 121361, "{\"library\":null" + Watched((203, 1)) + "}")); // E2 no longer watched in MP
        _h.Then(HttpStatusCode.OK, "{\"structure_epoch\":2,\"items\":[{\"season\":1,\"number\":3,\"ids\":{\"mp\":203,\"tvdb\":9003}}],\"next_cursor\":null,\"complete\":true}");
        await Apply();
        Assert.True(_server.Items["e2"].UserData!.Played); // parked or moved: preserved
        Assert.True(_server.Items["e3"].UserData!.Played);
        Assert.Contains(In(tx => Conflicts.Open(tx, A, 10)), c => c.Kind == "unwatch_mapping_invalid");
        Assert.Equal("/v1/titles/mp:20/episodes?limit=200", _h.Seen[^1].Request.RequestUri!.PathAndQuery); // the whole show (r49)
    }

    // Recovery of an application whose callback never reached the journal: read back, then finalized or dropped.
    [Fact]
    public async Task AnUnacknowledgedApplicationIsReadBack()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { IsFavorite = true });
        await Setup(Title(5, 550, Lib(favorite: true)));
        In(tx =>
        {
            Baselines.Put(tx, A, "item:m1", ActionKinds.Favorite, new FieldBaseline<bool>(false, false), "mp:5");
            PendingApplications.Add(tx, A, "m1", ActionKinds.Favorite, "0", "1", _now, "item:m1", "1", "mp:5");
            return 0;
        });
        _now = T0.AddMinutes(6);
        await Apply();
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM pending_applications")[0].Long(0)));
        Assert.True(In(tx => Baselines.Get<bool>(tx, A, "item:m1", ActionKinds.Favorite)).Mp);
        Assert.Empty(_server.Saves);
    }

    // An account change resolves the old account's applications by reading back: one that saved is observed, one that
    // never reached the host leaves the new account's genuine edit exportable.
    [Fact]
    public async Task ARelinkResolvesTheOldAccountsApplications()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { IsFavorite = true }); // A's projection did save
        _server.Items["m2"] = Movie("m2", 660, new ServerUserData());                     // this one never reached the host
        await Setup();
        In(tx =>
        {
            PendingApplications.Add(tx, A, "m1", ActionKinds.Favorite, "0", "1", _now);
            PendingApplications.Add(tx, A, "m2", ActionKinds.Favorite, "0", "1", _now);
            return 0;
        });
        await LinkFlow.ResolveOldApplicationsAsync(_server, _db, "u1", _now, CancellationToken.None);
        Assert.Equal(("1", PlayedProvenance.NonExportable), In(tx => ObservedFields.Get(tx, "u1", "m1", "favorite")) is var o ? (o.Value, o.Provenance!.Value) : default);
        using (var tx = _db.Begin())
        {
            LinkTransition.Apply(tx, "u1", new ConnectionRecord { State = ConnectionState.Linked, Account = 78 }, _now);
            tx.Commit();
        }
        var b = new Scope("u1", 78);
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m2", Reason = SaveReason.UpdateUserRating, Data = new ServerUserData { IsFavorite = true }, At = _now, Item = _server.Items["m2"] });
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1", Reason = SaveReason.UpdateUserRating, Data = new ServerUserData { IsFavorite = true }, At = _now, Item = _server.Items["m1"] });
        var open = In(tx => Actions.Open(tx, b, 10));
        Assert.Equal("m2", Assert.Single(open).ItemId); // m2 is the person's edit; m1 is the old projection, already observed
    }

    // ---- r48 regressions --------------------------------------------------------------------------------------

    private async Task<DateTimeOffset?> Plan()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _planner.PlanAsync(hold, _link, CancellationToken.None);
    }

    private async Task Recover()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        await _applier.RecoverAsync(hold, CancellationToken.None);
    }

    private const string ProjectedE2 = "{\"library\":null,\"watched\":{\"structure_epoch\":1,\"seasons\":[{\"number\":1,\"episodes\":[{\"number\":2,\"ids\":{\"mp\":202},\"plays\":1,\"claimed\":false,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}]}]}}";

    // #1: an episode clear needs the whole season read and an unambiguous match.
    [Theory]
    [InlineData("second_page_fails")]
    [InlineData("duplicate_claim")]
    public async Task AnEpisodeClearNeedsACompleteUnambiguousSeason(string kind)
    {
        ShowItems();
        await Setup();
        Index();
        Replicate(Show(20, 121361, ProjectedE2));
        await Apply();
        Assert.True(_server.Items["e2"].UserData!.Played);
        Replicate(Show(20, 121361, "{\"library\":null}"));
        if (kind == "second_page_fails")
        {
            _h.Then(HttpStatusCode.OK, "{\"structure_epoch\":1,\"items\":[{\"season\":1,\"number\":2,\"ids\":{\"mp\":202,\"tvdb\":9002}}],\"next_cursor\":\"p2\",\"complete\":false}")
              .Then(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\"}}");
        }
        else
        {
            _h.Then(HttpStatusCode.OK, "{\"structure_epoch\":1,\"items\":[{\"season\":1,\"number\":2,\"ids\":{\"mp\":202,\"tvdb\":9002}},{\"season\":1,\"number\":3,\"ids\":{\"mp\":203,\"tvdb\":9002}}],\"next_cursor\":null,\"complete\":true}");
        }
        await Apply();
        Assert.True(_server.Items["e2"].UserData!.Played);
    }

    // #2: an interrupted application is recovered before the planner decides; a fresh one fences the field.
    [Fact]
    public async Task RecoveryRunsBeforeTheOutboundDecision()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { Rating = 7 });
        await Setup(Title(5, 550, Lib(rating: "7")));
        await Apply(); // pair (7,7)
        Replicate(Title(5, 550, Lib(rating: "8")));
        _server.CrashAfterCallback = true;
        await Assert.ThrowsAsync<IOException>(Apply); // MP's 8 saved and acknowledged, never finalized
        _server.CrashAfterCallback = false;
        Build();
        // The person sets 9 right after the restart.
        _server.Items["m1"].UserData!.Rating = 9;
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1", Reason = SaveReason.UpdateUserData, Data = new ServerUserData { Rating = 9 }, At = _now, Item = _server.Items["m1"] });
        await Plan(); // a fresh outstanding application fences the field: nothing decided yet
        Assert.Empty(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
        _now = T0.AddMinutes(6);
        await Recover(); // (8,8) established first
        await Plan();
        var req = Assert.Single(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
        var item = System.Text.Json.JsonDocument.Parse(req.Request.Body).RootElement.GetProperty("items")[0];
        Assert.Equal((9.0, 8.0), (item.GetProperty("rating").GetDouble(), item.GetProperty("if_current").GetProperty("rating").GetDouble()));
    }

    // #3: a play completing while a clear is being verified wins.
    [Fact]
    public async Task ACompletionDuringVerificationStopsTheClear()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}")));
        await Apply();
        Replicate(Title(5, 550, Lib()));
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.ThenAfter(arrived, release.Task, HttpStatusCode.OK, "{\"items\":[{\"ref\":\"mp:5\",\"status\":\"ok\",\"media\":{\"ids\":{\"mp\":5}},\"library\":{\"plays\":0}}]}");
        var run = Apply();
        await arrived.Task;
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            _intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = "m1", PlaySessionId = "late", PositionMs = 2_400_000, DurationMs = 2_400_000, PlayedToCompletion = true,
                At = _now, Item = _server.Items["m1"],
            });
        }
        release.SetResult(true);
        await run;
        Assert.True(_server.Items["m1"].UserData!.Played);
    }

    // #4: the link read-back never replaces an observation made while it read.
    [Fact]
    public async Task TheLinkReadBackKeepsANewerObservation()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { Rating = 8 }); // our old projection saved 8
        await Setup();
        In(tx => PendingApplications.Add(tx, A, "m1", ActionKinds.Rating, "7", "8", _now));
        _server.OnRead = id =>
        {
            _server.OnRead = null;
            _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1", Reason = SaveReason.UpdateUserData, Data = new ServerUserData { Rating = 9 }, At = _now, Item = _server.Items["m1"] });
        };
        await LinkFlow.ResolveOldApplicationsAsync(_server, _db, "u1", _now, CancellationToken.None);
        Assert.Equal("9", In(tx => ObservedFields.Get(tx, "u1", "m1", ActionKinds.Rating)).Value);
    }

    // #5: held work stays queued; coverage, the daily sweep and a new copy wake titles.
    [Fact]
    public async Task HeldWorkStaysQueuedAndIsWoken()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}")));
        In(tx => FieldAcks.Record(tx, A, "mp:5", "watched", null));
        await Apply();
        Assert.False(_server.Items["m1"].UserData!.Played);
        Assert.Contains(In(tx => ApplyDirty.Next(tx, A, DateTimeOffset.MaxValue, 10)), d => d.MediaId == 5); // still owed
        // A covering traversal clears the hold and wakes the title.
        using (var tx = _db.Begin())
        {
            ApplyDirty.Clear(tx, A, 5, DateTimeOffset.MaxValue);
            Replica.BeginTraversal(tx, A);
            Feed.Receive(tx, A, null, "cw", true, Encoding.UTF8.GetBytes("{\"items\":[],\"next_cursor\":\"cw\",\"caught_up\":true}"));
            tx.Commit();
        }
        _feed.FoldStored();
        Assert.Contains(In(tx => ApplyDirty.Next(tx, A, DateTimeOffset.MaxValue, 10)), d => d.MediaId == 5);
        await Apply();
        Assert.True(_server.Items["m1"].UserData!.Played);
        // A new copy appears: its title is applied again.
        _server.Items["m1b"] = Movie("m1b", 550, new ServerUserData());
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "m1b", Reason = SaveReason.Other, Data = new ServerUserData(), At = _now, Item = _server.Items["m1b"] });
        await Apply();
        Assert.True(_server.Items["m1b"].UserData!.Played);
        // And once a day, everything: the sweep marks every title again and applies it.
        Assert.Empty(In(tx => ApplyDirty.Next(tx, A, DateTimeOffset.MaxValue, 10)));
        var firstSweep = In(tx => ApplySweep.Last(tx, A))!.Value;
        _now = T0.AddDays(1).AddMinutes(1);
        await Apply();
        Assert.Equal(_now, In(tx => ApplySweep.Last(tx, A))!.Value);
        Assert.True(firstSweep < _now);
        Assert.Empty(In(tx => ApplyDirty.Next(tx, A, DateTimeOffset.MaxValue, 10)));
    }

    // #6: a deleted title's projections are verified and cleared (or preserved when a merge moved them).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADeletedTitleIsVerifiedThenClearedOrPreserved(bool merged)
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-20T20:00:00Z\"}")));
        await Apply();
        Assert.True(_server.Items["m1"].UserData!.Played);
        Replicate("{\"seq\":2,\"entity\":\"title\",\"op\":\"delete\",\"media_id\":5,\"state\":null}");
        _h.Then(HttpStatusCode.OK, merged
            ? "{\"items\":[{\"ref\":\"mp:5\",\"status\":\"ok\",\"media\":{\"ids\":{\"mp\":6}},\"library\":{\"plays\":1}}]}"
            : "{\"items\":[{\"ref\":\"mp:5\",\"status\":\"not_in_library\",\"media\":{\"ids\":{\"mp\":5}},\"library\":null}]}");
        await Apply();
        Assert.Equal(merged, _server.Items["m1"].UserData!.Played);
        Assert.Equal("/v1/library/check?ids=tmdb%3Amovie%3A550", _h.Seen[^1].Request.RequestUri!.PathAndQuery);
    }

    // #7: a resume point we applied is cleared after completion only while the server's position is still ours; a crash
    // after its save is recovered from its pending application.
    [Fact]
    public async Task OurResumePointIsClearedOnCompletionOnlyWhileStillOurs()
    {
        _switches.ResumeToServer = true;
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"playback\":[{\"id\":\"pb:5\",\"type\":\"movie\",\"position_ms\":600000,\"event_at\":\"2026-10-30T11:00:00Z\"}]")));
        _server.CrashAfterCallback = true;
        await Assert.ThrowsAsync<IOException>(Apply);
        _server.CrashAfterCallback = false;
        Build();
        _now = T0.AddMinutes(6);
        await Recover();
        Assert.True(In(tx => Baselines.Get<long>(tx, A, "item:m1", "resume")) is var r && r.Known && r.Server == 600_000L * 10000);
        // Finished in MP after the point: our point is cleared.
        Replicate(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-30T11:40:00Z\"}")));
        await Apply();
        Assert.Equal(0, _server.Items["m1"].UserData!.PlaybackPositionTicks);
    }

    [Fact]
    public async Task APositionTheServerMovedIsNotOursToClear()
    {
        _switches.ResumeToServer = true;
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(extra: ",\"playback\":[{\"id\":\"pb:5\",\"type\":\"movie\",\"position_ms\":600000,\"event_at\":\"2026-10-30T11:00:00Z\"}]")));
        await Apply();
        _server.Items["m1"].UserData!.PlaybackPositionTicks = 1_200_000L * 10000; // played further locally
        Replicate(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1,\"last_watched_at\":\"2026-10-30T11:40:00Z\"}")));
        await Apply();
        Assert.Equal(1_200_000L * 10000, _server.Items["m1"].UserData!.PlaybackPositionTicks);
    }

    // ---- r49 regressions --------------------------------------------------------------------------------------

    private static HttpResponseMessage Roster(IEnumerable<MpEpisode> rows, string? next = null) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new
        {
            structure_epoch = 1,
            items = rows.Select(e => new { season = e.Season, number = e.Number, ids = new { mp = e.MpId, tvdb = e.Ids.Tvdb } }),
            next_cursor = next,
            complete = next == null,
        })),
    };

    // #1: the clear's identity view is the whole show: a duplicate claim in ANOTHER season makes it ambiguous.
    [Fact]
    public async Task ADuplicateClaimInAnotherSeasonPreservesTheEpisode()
    {
        ShowItems();
        await Setup();
        Index();
        Replicate(Show(20, 121361, ProjectedE2));
        await Apply();
        Replicate(Show(20, 121361, "{\"library\":null}"));
        var roster = new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202), new MpEpisode(2, 1, new ProviderIds(tvdb: 9002), 901) };
        _h.Then(request => Roster(request.RequestUri!.Query.Contains("season=1") ? roster.Where(e => e.Season == 1) : roster));
        await Apply();
        Assert.True(_server.Items["e2"].UserData!.Played);
        Assert.DoesNotContain("season=", _h.Seen.Last().Request.RequestUri!.Query);
        Assert.Equal("unwatch_mapping_invalid", Assert.Single(In(tx => Conflicts.Open(tx, A, 10))).Kind);
    }

    // #1: a traversal begun before the candidate is never its view; one begun since is resumed after a wait.
    [Fact]
    public async Task TheClearsTraversalBeginsAtTheCandidateAndResumes()
    {
        ShowItems();
        await Setup();
        Index();
        Replicate(Show(20, 121361, ProjectedE2));
        await Apply();
        // A traversal of the show begun earlier (another use), stopped at its second page.
        In(tx =>
        {
            Identity.SaveTraversalPage(tx, A, 20, 1, "old-p2", T0.AddMinutes(-30), new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202) });
            return 0;
        });
        Replicate(Show(20, 121361, "{\"library\":null}"));
        _h.Then(_ => Roster(new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202) }, "p2"))
          .Then(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\"}}");
        var seen = _h.Seen.Count;
        await Apply();
        Assert.True(_server.Items["e2"].UserData!.Played); // the second page failed: nothing cleared
        Assert.DoesNotContain("cursor=", _h.Seen[seen].Request.RequestUri!.Query); // the old traversal was not resumed
        _h.Then(_ => Roster(new[] { new MpEpisode(1, 3, new ProviderIds(tvdb: 9003), 203) }));
        _now = T0.AddMinutes(2);
        await Apply();
        Assert.Contains("cursor=p2", _h.Seen.Last().Request.RequestUri!.Query); // this candidate's traversal resumed
        Assert.False(_server.Items["e2"].UserData!.Played);
    }

    // #2: a save acknowledges only the applications it carried.
    [Fact]
    public async Task AnotherFieldsSaveDoesNotAcknowledgeAnUnsentRating()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { Rating = 7 });
        await Setup(Title(5, 550, Lib(rating: "7")));
        await Apply();
        Replicate(Title(5, 550, Lib(favorite: true, rating: "8")));
        // The process stopped after recording the rating's application, before its save.
        In(tx => PendingApplications.Add(tx, A, "m1", ActionKinds.Rating, "7", "8", _now, "item:m1", "8", "mp:5"));
        await Apply(); // the favorite is applied while the rating is fenced
        Assert.True(_server.Items["m1"].UserData!.IsFavorite);
        Assert.Equal(7, _server.Items["m1"].UserData!.Rating);
        Assert.False(Assert.Single(In(tx => PendingApplications.Older(tx, A, DateTimeOffset.MaxValue))).Acknowledged);
        // Recovery reads 7 back: the application never happened, and MP's 8 is applied.
        _now = T0.AddMinutes(6);
        await Apply();
        Assert.Equal(8, _server.Items["m1"].UserData!.Rating);
    }

    // #3: another copy's completion that the planner has not mapped yet holds the clear.
    [Fact]
    public async Task AnUnmappedCompletionOfAnotherCopyHoldsTheClear()
    {
        foreach (var id in new[] { "a", "b" })
        {
            _server.Items[id] = Movie(id, 550, new ServerUserData());
        }
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1}")));
        await Apply();
        Replicate(Title(5, 550, Lib()));
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.ThenAfter(arrived, release.Task, HttpStatusCode.OK, "{\"items\":[{\"ref\":\"mp:5\",\"status\":\"ok\",\"media\":{\"ids\":{\"mp\":5}},\"library\":{\"plays\":0}}]}");
        var run = Apply();
        await arrived.Task;
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            _intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = "b", PlaySessionId = "b-new", At = _now, PositionMs = 2_400_000, DurationMs = 2_400_000,
                PlayedToCompletion = true, Item = _server.Items["b"],
            });
        }
        var action = Assert.Single(In(tx => Actions.Open(tx, A, 10)));
        Assert.True(action.Watch);
        Assert.Null(action.TargetKey); // not mapped by the planner yet
        release.SetResult(true);
        await run;
        Assert.True(_server.Items["a"].UserData!.Played);
        Assert.True(_server.Items["b"].UserData!.Played);
    }

    // #4: a fenced field keeps its obligation, and recovery wakes its title.
    [Fact]
    public async Task AFencedRatingIsAppliedAfterRecovery()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData { Rating = 7 });
        await Setup(Title(5, 550, Lib(rating: "7")));
        await Apply();
        Replicate(Title(5, 550, Lib(rating: "8")));
        _server.CrashAfterCallback = true;
        await Assert.ThrowsAsync<IOException>(Apply); // 8 saved and acknowledged, never finalized
        _server.CrashAfterCallback = false;
        Build();
        Replicate(Title(5, 550, Lib(rating: "9")));
        _now = T0.AddMinutes(1);
        Assert.NotNull(await Apply()); // fenced: a retry, the title stays dirty
        Assert.Equal(8, _server.Items["m1"].UserData!.Rating);
        Assert.Single(In(tx => ApplyDirty.Next(tx, A, DateTimeOffset.MaxValue, 10)));
        _now = T0.AddMinutes(6);
        await Recover();
        await Apply();
        Assert.Equal(9, _server.Items["m1"].UserData!.Rating);
    }

    // #5: the daily sweep discovers an item no event reported; its own state is observed as Baseline, never exported.
    [Fact]
    public async Task TheSweepDiscoversAnItemWithoutAnyEvent()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib(favorite: true)));
        await Apply();
        _server.Items["m2"] = Movie("m2", 550, new ServerUserData { Played = true, PlayCount = 1 });
        _server.Items["n1"] = Movie("n1", 680, new ServerUserData { Played = true, PlayCount = 1 });
        _now = T0.AddDays(2);
        await Apply();
        Assert.True(_server.Items["m2"].UserData!.IsFavorite);
        Assert.Equal((true, "1", PlayedProvenance.Baseline), In(tx => ObservedFields.Get(tx, "u1", "n1", "played")) is var o ? (o.Seen, o.Value, o.Provenance!.Value) : default);
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
    }

    // #6: a deleted title still reaches the surviving member of a group whose first member left.
    [Fact]
    public async Task ADeletedTitleClearsTheSurvivingSharedCopy()
    {
        foreach (var id in new[] { "a", "b" })
        {
            _server.Items[id] = Movie(id, 550, new ServerUserData());
            _server.Groups[id] = new[] { "a", "b" };
        }
        await Setup(Title(5, 550, Lib(extra: ",\"watched\":{\"plays\":1}")));
        await Apply();
        Assert.True(_server.Items["b"].UserData!.Played);
        _server.Items.Remove("a");
        _server.Groups.Remove("a");
        _server.Groups["b"] = new[] { "b" };
        Replicate("{\"seq\":2,\"entity\":\"title\",\"op\":\"delete\",\"media_id\":5,\"state\":null}");
        _h.Then(HttpStatusCode.OK, "{\"items\":[{\"ref\":\"mp:5\",\"status\":\"not_in_library\",\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550}},\"library\":null}]}");
        await Apply();
        Assert.False(_server.Items["b"].UserData!.Played);
        Assert.Equal("item:b", In(tx => ItemKeys.Get(tx, A, "b"))); // its own key now, with the group's history
    }

    // A show the catalog no longer has: its episode is preserved and reported once, never retried as unavailable.
    [Fact]
    public async Task AnEpisodeOfAShowTheCatalogLostIsPreservedNotRetried()
    {
        ShowItems();
        await Setup();
        Index();
        Replicate(Show(20, 121361, ProjectedE2));
        await Apply();
        Replicate(Show(20, 121361, "{\"library\":null}"));
        _h.Then(HttpStatusCode.NotFound, "{\"error\":{\"code\":\"title_not_found\",\"message\":\"no title\"}}");
        Assert.Null(await Apply());
        Assert.True(_server.Items["e2"].UserData!.Played);
        Assert.Contains(In(tx => Conflicts.Open(tx, A, 10)), c => c.Kind == "unwatch_mapping_invalid");
        Assert.Equal(0, _h.Pending);
    }

    // ---- r50 regressions --------------------------------------------------------------------------------------

    // #2: a group that splits gives each part its own key, carrying the group's history; both parts receive changes.
    [Fact]
    public async Task ASplitGroupGivesEachPartItsOwnKeyAndBothReceive()
    {
        foreach (var id in new[] { "a", "b" })
        {
            _server.Items[id] = new ServerItemView { ItemId = id, Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: 550, imdb: "tt1"), UserData = new ServerUserData() };
            _server.Groups[id] = new[] { "a", "b" };
        }
        string TitleWithIds(bool favorite) =>
            "{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550,\"imdb\":\"tt1\"}},\"state\":" + Lib(favorite: favorite) + "}";
        await Setup(TitleWithIds(false));
        await Apply();
        Assert.Equal("group:a", In(tx => ItemKeys.Get(tx, A, "b")));
        // The host now reports independent user data for each, both still this movie.
        _server.Items["b"].Ids = new ProviderIds(imdb: "tt1");
        _server.Groups["a"] = new[] { "a" };
        _server.Groups["b"] = new[] { "b" };
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "b", Item = _server.Items["b"], Data = _server.Items["b"].UserData!, Reason = SaveReason.Other, At = _now });
        Replicate(TitleWithIds(true));
        await Apply();
        Assert.True(_server.Items["a"].UserData!.IsFavorite);
        Assert.True(_server.Items["b"].UserData!.IsFavorite);
        Assert.Equal(("item:a", "item:b"), In(tx => (ItemKeys.Get(tx, A, "a"), ItemKeys.Get(tx, A, "b"))));
        Assert.True(In(tx => Baselines.Get<bool>(tx, A, "item:b", ActionKinds.Favorite, "mp:5")).Server);
    }

    // #1: an item merged into another title's group is never cleared through its former title's pair.
    [Fact]
    public async Task AMergedItemIsNeverClearedByItsFormerTitlesPair()
    {
        _server.Items["a"] = Movie("a", 550, new ServerUserData());
        _server.Items["b"] = Movie("b", 660, new ServerUserData());
        var watched = Lib(extra: ",\"watched\":{\"plays\":1}");
        await Setup(Title(5, 550, watched), Title(6, 660, watched));
        await Apply();
        // The host corrects b to movie 5 and reports it sharing a's user data.
        _server.Items["b"].Ids = new ProviderIds(tmdb: 550);
        foreach (var id in new[] { "a", "b" })
        {
            _server.Groups[id] = new[] { "a", "b" };
        }
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "b", Item = _server.Items["b"], Data = _server.Items["b"].UserData!, Reason = SaveReason.Import, At = _now });
        Replicate(Title(5, 550, watched));
        await Apply();
        Assert.Equal("group:a", In(tx => ItemKeys.Get(tx, A, "b")));
        Assert.Empty(In(tx => ItemKeys.Members(tx, A, "item:b")));
        Assert.Equal("mp:5", In(tx => tx.Query("SELECT target_key FROM field_baselines WHERE item_key = 'group:a' AND field = 'watched'")[0].Text(0)));
        // MP removes the OLD title; movie 5 stays watched.
        Replicate("{\"seq\":2,\"entity\":\"title\",\"op\":\"delete\",\"media_id\":6,\"state\":null}");
        var seen = _h.Seen.Count;
        await Apply();
        Assert.True(_server.Items["a"].UserData!.Played);
        Assert.True(_server.Items["b"].UserData!.Played);
        Assert.Equal(seen, _h.Seen.Count); // nothing to verify: no current item is that target
    }

    // #1: a pair answers only for its own target: an item re-identified as another title is not cleared by the old pair.
    [Fact]
    public async Task AReidentifiedItemIsNotDecidedOnItsOldTitlesPair()
    {
        _server.Items["b"] = Movie("b", 660, new ServerUserData());
        await Setup(Title(5, 550, Lib()), Title(6, 660, Lib(extra: ",\"watched\":{\"plays\":1}")));
        await Apply();
        Assert.True(_server.Items["b"].UserData!.Played);
        _server.Items["b"].Ids = new ProviderIds(tmdb: 550); // now movie 5, which MP has unwatched
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "b", Item = _server.Items["b"], Data = _server.Items["b"].UserData!, Reason = SaveReason.Import, At = _now });
        Replicate(Title(5, 550, Lib()));
        var seen = _h.Seen.Count;
        await Apply();
        Assert.True(_server.Items["b"].UserData!.Played); // no reconciled history for movie 5: never a clear
        Assert.Equal(seen, _h.Seen.Count);
        // ...and when movie 6 is deleted, b is not its copy any more.
        Replicate("{\"seq\":2,\"entity\":\"title\",\"op\":\"delete\",\"media_id\":6,\"state\":null}");
        await Apply();
        Assert.True(_server.Items["b"].UserData!.Played);
        Assert.Equal(seen, _h.Seen.Count);
    }

    // #3: the first real observation of a default value is recorded, so discovery's older snapshot never replaces it.
    [Fact]
    public async Task DiscoveryNeverReplacesAnObservedDefault()
    {
        await Setup(Title(5, 550, Lib()));
        await Apply();
        _server.Items["new"] = Movie("new", 550, new ServerUserData { IsFavorite = true });
        _now = T0.AddDays(2);
        _server.AfterEnumeration = () =>
        {
            _server.AfterEnumeration = null;
            _server.Items["new"].UserData!.IsFavorite = false;
            _intake.OnUserData(new UserDataSaved
            {
                UserId = "u1", ItemId = "new", Item = _server.Items["new"], Data = _server.Items["new"].UserData!, Reason = SaveReason.UpdateUserRating, At = _now,
            });
        };
        await Apply(); // the enumeration's snapshot (favorite) is older than the observation (not favorite)
        Assert.Equal("0", In(tx => ObservedFields.Get(tx, "u1", "new", "favorite")).Value);
        _server.Items["new"].UserData!.IsFavorite = true;
        _intake.OnUserData(new UserDataSaved
        {
            UserId = "u1", ItemId = "new", Item = _server.Items["new"], Data = _server.Items["new"].UserData!, Reason = SaveReason.UpdateUserRating, At = _now.AddSeconds(1),
        });
        Assert.Single(In(tx => Actions.Open(tx, A, 10)), a => a.Kind == ActionKinds.Favorite);
    }

    // #4: a candidate arising within a millisecond of its traversal's start still resumes that traversal.
    [Fact]
    public async Task ASubMillisecondCandidateResumesItsTraversal()
    {
        ShowItems();
        await Setup();
        Index();
        Replicate(Show(20, 121361, ProjectedE2));
        await Apply();
        _now = T0.AddTicks(1234);
        Replicate(Show(20, 121361, "{\"library\":null}"));
        _h.Then(_ => Roster(new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202) }, "p2"))
          .Then(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\"}}");
        await Apply();
        _now = T0.AddMinutes(2);
        _h.Then(_ => Roster(new[] { new MpEpisode(1, 3, new ProviderIds(tvdb: 9003), 203) }));
        await Apply();
        Assert.Contains("cursor=p2", _h.Seen.Last().Request.RequestUri!.Query);
    }

    // ---- r51 regressions --------------------------------------------------------------------------------------

    // #1: a clear is verified on the item's CURRENT ids: an item corrected to a title the replica lacks is not cleared.
    [Fact]
    public async Task AClearNeedsTheItemsCurrentIdsToNameTheTarget()
    {
        _server.Items["b"] = Movie("b", 660, new ServerUserData());
        await Setup(Title(6, 660, Lib(extra: ",\"watched\":{\"plays\":1}")));
        await Apply();
        Assert.True(_server.Items["b"].UserData!.Played);
        _server.Items["b"].Ids = new ProviderIds(tmdb: 550); // a movie with no MP state: no replica row
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "b", Item = _server.Items["b"], Data = _server.Items["b"].UserData!, Reason = SaveReason.Import, At = _now });
        Replicate("{\"seq\":2,\"entity\":\"title\",\"op\":\"delete\",\"media_id\":6,\"state\":null}");
        _h.Then(HttpStatusCode.OK, "{\"items\":[{\"ref\":\"tmdb:movie:550\",\"status\":\"not_in_library\",\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550}},\"library\":null}]}");
        await Apply();
        Assert.True(_server.Items["b"].UserData!.Played);
        Assert.Equal("/v1/library/check?ids=tmdb%3Amovie%3A550", _h.Seen.Last().Request.RequestUri!.PathAndQuery);
        Assert.Contains(In(tx => Conflicts.Open(tx, A, 10)), c => c.Kind == "unwatch_mapping_invalid");
    }

    // #1: every id the item has must answer the same title; one that names nothing establishes nothing.
    [Theory]
    [InlineData("unresolved")]
    [InlineData("another")]
    public async Task EveryIdOfTheItemMustAnswerTheTarget(string second)
    {
        _server.Items["m1"] = new ServerItemView { ItemId = "m1", Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: 550, imdb: "tt1"), UserData = new ServerUserData() };
        string T(string state) => "{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5,\"tmdb\":550,\"imdb\":\"tt1\"}},\"state\":" + state + "}";
        await Setup(T(Lib(extra: ",\"watched\":{\"plays\":1}")));
        await Apply();
        Replicate(T(Lib()));
        var other = second == "unresolved"
            ? "{\"ref\":\"imdb:tt1\",\"status\":\"unresolved\"}"
            : "{\"ref\":\"imdb:tt1\",\"status\":\"not_in_library\",\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":9}},\"library\":null}";
        _h.Then(HttpStatusCode.OK, "{\"items\":[{\"ref\":\"tmdb:movie:550\",\"status\":\"ok\",\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":5}},\"library\":{\"plays\":0}}," + other + "]}");
        await Apply();
        Assert.True(_server.Items["m1"].UserData!.Played);
        Assert.Equal("/v1/library/check?ids=tmdb%3Amovie%3A550,imdb%3Att1", _h.Seen.Last().Request.RequestUri!.PathAndQuery);
    }

    // #2: a group change waits until recovery has settled the previous key's application; the new key inherits the settled pair.
    [Fact]
    public async Task AKeyChangeWaitsForTheRecoveredApplication()
    {
        foreach (var id in new[] { "a", "b" })
        {
            _server.Items[id] = Movie(id, 550, new ServerUserData { Rating = 7 });
            _server.Groups[id] = new[] { "a", "b" };
        }
        await Setup(Title(5, 550, Lib(rating: "7")));
        await Apply(); // group:a (7,7)
        Replicate(Title(5, 550, Lib(rating: "8")));
        _server.CrashAfterCallback = true;
        await Assert.ThrowsAsync<IOException>(Apply); // MP's 8 saved and acknowledged under group:a, never finalized
        _server.CrashAfterCallback = false;
        _server.Groups["a"] = new[] { "a" };
        _server.Groups["b"] = new[] { "b" };
        _now = T0.AddSeconds(10);
        _server.Items["a"].UserData!.Rating = 9;
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = "a", Item = _server.Items["a"], Data = _server.Items["a"].UserData!, Reason = SaveReason.UpdateUserData, At = _now });
        Assert.NotNull(await Plan());
        Assert.Equal("group:a", In(tx => ItemKeys.Get(tx, A, "a"))); // the key change waits
        Assert.Empty(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
        _now = T0 + ServerApplier.RecoverAfter + TimeSpan.FromSeconds(1);
        await Recover(); // (8,8) under group:a
        await Plan(); // now item:a, inheriting (8,8): the person's 9 is their own change
        Assert.Equal("item:a", In(tx => ItemKeys.Get(tx, A, "a")));
        var req = Assert.Single(In(tx => Outbox.PendingOf(tx, A, _link.Generation)));
        var sent = System.Text.Json.JsonDocument.Parse(req.Request.Body).RootElement.GetProperty("items")[0];
        Assert.Equal((9.0, 8.0), (sent.GetProperty("rating").GetDouble(), sent.GetProperty("if_current").GetProperty("rating").GetDouble()));
        await Apply();
        Assert.Equal(9, _server.Items["a"].UserData!.Rating);
    }

    // ---- J1a #6 ---------------------------------------------------------------------------------------------------

    // A save the host could not make (the item no longer the user's): nothing finalized, applied once it can be.
    [Fact]
    public async Task ASaveTheHostCouldNotMakeIsNeverFinalized()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Lib()));
        await Apply();
        Replicate(Title(5, 550, Lib(favorite: true)));
        _server.RefuseSaves = true;
        Assert.NotNull(await Apply());
        Assert.False(_server.Items["m1"].UserData!.IsFavorite);
        Assert.Empty(In(tx => PendingApplications.Older(tx, A, DateTimeOffset.MaxValue)));
        Assert.False(In(tx => Baselines.Get<bool>(tx, A, "item:m1", ActionKinds.Favorite)).Server);
        _server.RefuseSaves = false;
        _now = T0.AddMinutes(2);
        await Apply();
        Assert.True(_server.Items["m1"].UserData!.IsFavorite);
    }

    // ---- Phase E design v11 ------------------------------------------------------------------------------------------

    private static string Watched(int plays, string last) => Lib(extra: $",\"watched\":{{\"plays\":{plays},\"last_watched_at\":\"{last}\"}}");

    private void Sweep() => In(tx =>
    {
        ApplyDirty.Mark(tx, A, 5, _now);
        ApplyDirty.Mark(tx, A, 6, _now);
        return 0;
    });

    // E-b (r73 #2): two watched titles on one Emby record with different play counts and dates: each summary is written once,
    // then nothing more over repeated sweeps and a restart (it follows MP changes only).
    [Fact]
    public async Task TwoTitlesOnOneRecordNeverRewriteEachOthersSummary()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        _server.Items["m2"] = Movie("m2", 660, new ServerUserData());
        _server.Records["m1"] = _server.Records["m2"] = new[] { "m1", "m2" };
        await Setup(Title(5, 550, Watched(1, "2026-10-01T20:00:00Z")), Title(6, 660, Watched(2, "2026-10-05T20:00:00Z")));
        for (var pass = 0; pass < 4; pass++)
        {
            await Apply();
            _now = _now.AddMinutes(10);
            Sweep();
        }
        Assert.Equal(new[] { "m1", "m2" }, _server.Saves.Select(x => x.Item));
        Assert.Empty(In(tx => Actions.Open(tx, A, 10))); // the shared record's silent change is never exported
        Build(); // a restart
        for (var pass = 0; pass < 2; pass++)
        {
            Sweep();
            await Apply();
            _now = _now.AddMinutes(10);
        }
        Assert.Equal(2, _server.Saves.Count);
    }

    // E-b (r74): a crash after the save, before finalizing: recovery finalizes the summary with the pair, no second write.
    [Fact]
    public async Task ASummaryAcknowledgedBeforeACrashIsFinalizedByRecovery()
    {
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, Watched(2, "2026-10-05T20:00:00Z")));
        _server.CrashAfterCallback = true;
        await Assert.ThrowsAsync<IOException>(() => Apply());
        _server.CrashAfterCallback = false;
        Build(); // a restart
        _now = _now + ServerApplier.RecoverAfter + TimeSpan.FromMinutes(1);
        await Apply();
        var summary = In(tx => Baselines.Get<string>(tx, A, "item:m1", "watched_summary", "mp:5"));
        Assert.True(summary.Known);
        Assert.Equal("2|" + DateTimeOffset.Parse("2026-10-05T20:00:00Z").ToUnixTimeMilliseconds(), summary.Mp);
        Sweep();
        await Apply();
        Assert.Single(_server.Saves);
    }

    // r72 #5: titles that keep waiting never starve a healthy one behind them, across a restart and repeated wakes.
    [Fact]
    public async Task WaitingTitlesNeverStarveAHealthyOne()
    {
        var titles = new List<string>();
        for (var i = 0; i < 50; i++)
        {
            _server.Items["w" + i] = Movie("w" + i, 1000 + i, new ServerUserData());
            _server.Playing.Add("w" + i);
            titles.Add(Title(100 + i, 1000 + i, Lib(favorite: true)));
        }
        _server.Items["h"] = Movie("h", 2000, new ServerUserData());
        titles.Add(Title(200, 2000, Lib(favorite: true)));
        await Setup(titles.ToArray());
        // Only the returned deadlines drive the passes (r79): no early wakes.
        var next = await Apply(); // the 50 oldest wait for playback; the healthy one is still due behind them
        Assert.Empty(_server.Saves);
        Assert.Equal(_now, next);
        next = await Apply();
        Assert.Equal(new[] { "h" }, _server.Saves.Select(x => x.Item));
        Assert.True(next > _now); // only the waiting ones remain: their retry time
        Build(); // a restart
        _now = next!.Value;
        next = await Apply(); // still playing: they wait again; nothing else is owed
        Assert.Single(_server.Saves);
        _server.Playing.Clear();
        _now = next!.Value;
        await Apply();
        Assert.Equal(51, _server.Saves.Count);
    }

    // ---- Phase E design v11, E2 item 6: the To Watch playlist ---------------------------------------------------------

    private const string OnWatchlist = "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"on_watchlist\":true}";

    private PlaylistRecord? Playlist() => In(tx => Playlists.Get(tx, "u1"));

    // A creation that failed after the server created the playlist: another pass WITHOUT a restart adopts it by its token when
    // it was tagged, and otherwise sends it to review; it is never created a second time.
    [Theory]
    [InlineData("untagged", false)]
    [InlineData("untagged", true)]
    [InlineData("tagged", false)]
    public async Task AFailedCreationIsNeverRepeatedBlind(string failure, bool restart)
    {
        _switches.ToWatch = true;
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, OnWatchlist));
        _server.CreateFailure = failure;
        await Assert.ThrowsAsync<IOException>(() => Apply());
        Assert.Equal(Playlists.Attempted, Playlist()!.State);
        _server.CreateFailure = null;
        if (restart)
        {
            Build();
        }
        await Apply();
        await Apply();
        Assert.Single(_server.Lists);
        Assert.Equal(failure == "tagged" ? Playlists.Ready : Playlists.Review, Playlist()!.State);
    }

    // Reserved (the host was never asked): created normally after a restart.
    [Fact]
    public async Task AReservedPlaylistIsCreatedNormally()
    {
        _switches.ToWatch = true;
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, OnWatchlist));
        In(tx =>
        {
            Playlists.Reserve(tx, "u1", "mp-towatch-reserved", _now);
            return 0;
        });
        Build();
        await Apply();
        var only = Assert.Single(_server.Lists);
        Assert.Equal("mp-towatch-reserved", only.Value.Token);
        Assert.Equal(new[] { "m1" }, only.Value.Items);
        Assert.Equal(Playlists.Ready, Playlist()!.State);
    }

    // P-6 right before every write: a Trakt connection withholds the creation (still reserved, not attempted) and a set.
    [Fact]
    public async Task TraktWithholdsEveryPlaylistWrite()
    {
        _switches.ToWatch = true;
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, OnWatchlist));
        // Clear when the pass starts, Blocked by the time the host is about to create.
        _server.BeforeCreate = () => _server.Gate = TraktGate.Blocked;
        await Apply();
        Assert.Empty(_server.Lists);
        Assert.Equal(Playlists.Reserved, Playlist()!.State); // nothing was created: not attempted
        _server.BeforeCreate = null;
        _server.Gate = TraktGate.Clear;
        await Apply();
        Assert.Single(_server.Lists);
        In(tx =>
        {
            Playlists.MarkStale(tx, "u1");
            return 0;
        });
        _server.DuringSet = () => _server.Gate = TraktGate.Blocked;
        var before = _server.Sets;
        await Apply();
        Assert.Equal(before, _server.Sets);
        Assert.True(Playlist()!.Stale); // still owed
    }

    // A new episode of a watchlisted show with no MP change: the playlist is set again; a mark during the set keeps it owed.
    [Fact]
    public async Task ANewEpisodeRefreshesThePlaylistAndAMarkDuringTheRefreshKeepsItOwed()
    {
        _switches.ToWatch = true;
        _server.Items["m1"] = Movie("m1", 550, new ServerUserData());
        await Setup(Title(5, 550, OnWatchlist));
        await Apply();
        await Apply();
        var sets = _server.Sets;
        Assert.False(Playlist()!.Stale);
        _intake.OnItemAdded("u1", new ServerItemView
        {
            ItemId = "e9", Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: 9009), SeriesItemId = "s1", SeriesIds = new ProviderIds(tvdb: 121361),
            Season = 1, Number = 9, UserData = new ServerUserData(),
        }, _now);
        Assert.True(Playlist()!.Stale);
        var marked = false;
        _server.DuringSet = () =>
        {
            if (!marked)
            {
                marked = true;
                In(tx =>
                {
                    Playlists.MarkStale(tx, "u1"); // another episode lands during the refresh
                    return 0;
                });
            }
        };
        await Apply();
        Assert.Equal(sets + 1, _server.Sets);
        Assert.True(Playlist()!.Stale);
        await Apply();
        Assert.Equal(sets + 2, _server.Sets);
        Assert.False(Playlist()!.Stale);
        Build(); // a restart marks it stale once
        await Apply();
        Assert.Equal(sets + 3, _server.Sets);
    }
}
