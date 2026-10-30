using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Engine.Tests;

/// <summary>Phase J1a: settings, the intake state table, frozen-work revalidation, conservative first observations, the baseline.</summary>
public class J1aTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope A = new("u1", 77);
    private readonly JournalFixture _f = new();
    private readonly FakeHandler _h = new();
    private readonly GateHost _host = new();
    private readonly LinkGate _gate = new();
    private readonly SyncSwitches _switches = new() { UnwatchToMp = true };
    private ISqlDatabase _db = null!;
    private Intake _intake = null!;
    private OutboundPlanner _planner = null!;
    private OutboxRunner _runner = null!;
    private LinkBinding _link;
    private DateTimeOffset _now = T0;

    public void Dispose() => _f.Dispose();

    private void Setup(params string[] titles)
    {
        _db = _f.Open();
        using (var tx = _db.Begin())
        {
            var rec = new ConnectionRecord
            {
                State = ConnectionState.Linked, Account = 77, AccessToken = "a1", RefreshToken = "r1", AccessExpiresAt = T0.AddDays(30),
                Scope = "library:read library:write scrobble:write", Username = "someone",
            };
            LinkTransition.Apply(tx, "u1", rec, T0);
            _link = rec.Binding;
            tx.Commit();
        }
        Replicate(titles);
        Build();
    }

    private void Build()
    {
        _db = _f.Open();
        var transport = new PlatformTransport(new HttpClient(_h), new Uri("https://developer-api.example/"), "test/1.0");
        var tokens = new TokenCoordinator(new SqlConnectionStore(_db, "u1"), transport, "c", "https://developer-api.example", () => _now);
        var sender = new BoundSender("u1", tokens, transport);
        var pacer = new Pacer(() => _now, () => 0.5);
        var resolver = new IdentityResolver(_db, A, sender, pacer, () => _now);
        _intake = new Intake(_db, _host, _ => false, HostProfile.Jellyfin);
        _planner = new OutboundPlanner(_db, A, resolver, _host, "jellyfin-test", () => _switches, () => _now);
        _runner = new OutboxRunner(_db, A, sender, pacer, _host, () => _now, resolver, () => _switches);
    }

    private void Replicate(params string[] titles)
    {
        using var tx = _db.Begin();
        Replica.StartBootstrap(tx, A);
        Replica.BeginTraversal(tx, A);
        var body = Encoding.UTF8.GetBytes($"{{\"items\":[{string.Join(",", titles)}],\"next_cursor\":\"c\",\"caught_up\":true}}");
        var seq = Feed.Receive(tx, A, null, "c", true, body);
        Replica.Fold(tx, A, seq, FeedPageBody.Read(body)!);
        tx.Commit();
    }

    private const string Watched = "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:1\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\"}]}";

    private static string MovieTitle(long mp, long tmdb, string state = Watched) =>
        $"{{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":{mp},\"media\":{{\"type\":\"movie\",\"ids\":{{\"mp\":{mp},\"tmdb\":{tmdb},\"imdb\":null,\"tvdb\":null}}}},\"state\":{state}}}";

    private static ServerItemView Movie(string id = "m1", long tmdb = 550, string? imdb = null) =>
        new() { ItemId = id, Kind = ServerItemKind.Movie, Ids = new ProviderIds(tmdb: tmdb, imdb: imdb) };

    private void Play(ServerItemView item, string session)
    {
        foreach (var kind in new[] { PlaybackEventKind.Started, PlaybackEventKind.Stopped })
        {
            _intake.OnPlayback(new PlaybackEvent
            {
                Kind = kind, UserId = "u1", ItemId = item.ItemId, PlaySessionId = session, PositionMs = 2_400_000, DurationMs = 2_400_000,
                PlayedToCompletion = true, At = _now, Item = item,
            });
        }
    }

    private void Save(SaveReason reason, ServerUserData data, ServerItemView? item = null) =>
        _intake.OnUserData(new UserDataSaved { UserId = "u1", ItemId = (item ?? Movie()).ItemId, Reason = reason, Data = data, At = _now, Item = item ?? Movie() });

    /// <summary>The item seen unwatched-after-watched by the server: played observed, then toggled off (an unwatch action).</summary>
    private void Unwatch(ServerItemView? item = null)
    {
        Save(SaveReason.Other, new ServerUserData { Played = true }, item);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = false }, item);
    }

    private async Task<DateTimeOffset?> Plan()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _planner.PlanAsync(hold, _link, CancellationToken.None);
    }

    private async Task<DateTimeOffset?> Run()
    {
        using var hold = await _gate.EnterAsync("u1", CancellationToken.None);
        return await _runner.RunAsync(hold, _link, CancellationToken.None);
    }

    private T In<T>(Func<ISqlTransaction, T> f)
    {
        using var tx = _db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    private string[] Paths() => _h.Seen.Select(x => x.Request.RequestUri!.AbsolutePath).ToArray();

    private OutboxEntry Removal() => In(tx => Outbox.PendingOf(tx, A, _link.Generation)).Single(e => e.Request.Path == "v1/sync/watched/remove");

    private string StateOf(Guid id) => In(tx => tx.Query("SELECT state FROM outbox WHERE id = $1", id.ToString("N"))[0].Text(0)!);

    private string? Unplayed(string item = "m1") =>
        In(tx => tx.Query("SELECT state FROM actions WHERE kind = 'unplayed' AND item_id = $1 ORDER BY seq DESC LIMIT 1", item)).Count == 0 ? null
            : In(tx => tx.Query("SELECT state FROM actions WHERE kind = 'unplayed' AND item_id = $1 ORDER BY seq DESC LIMIT 1", item)[0].Text(0));

    private static string Items(params string[] items) => "{\"items\":[" + string.Join(",", items) + "],\"complete\":true,\"dry_run\":false}";

    private static string Item(int index, string status, string? reason = null) =>
        $"{{\"index\":{index},\"status\":\"{status}\"" + (reason == null ? "" : $",\"reason\":\"{reason}\"") + "}";

    private void Settings(UserSettings s) => In(tx =>
    {
        UserSettingsRows.Put(tx, "u1", JsonSerializer.Serialize(s), _now);
        return 0;
    });

    // ---- #3: frozen-work revalidation --------------------------------------------------------------------------

    // A removal that never ran (a 429) and a newer local watch: retired unsent, the watch sent.
    [Fact]
    public async Task ADeferredRemovalMadeObsoleteIsRetiredUnsent()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        _h.Then(HttpStatusCode.TooManyRequests, "{\"error\":{\"code\":\"rate_limited\"}}", ("Retry-After", "30"));
        await Run();
        _now = T0.AddMinutes(2);
        Play(Movie(), "s1");
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "already")));
        await Run();
        Assert.Equal(new[] { "/v1/sync/watched/remove", "/v1/sync/history" }, Paths());
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
        Assert.Equal(Actions.Dropped, Unplayed());
    }

    // The same with a lost answer: it may have run, so it goes to review and is never sent again.
    [Fact]
    public async Task ARemovalWhoseOutcomeIsUnknownGoesToReviewNeverReplayed()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        _h.Then(HttpStatusCode.BadGateway, "");
        await Run();
        _now = T0.AddMinutes(2);
        Play(Movie(), "s1");
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "already")));
        await Run();
        _now = T0.AddHours(2);
        await Run();
        Assert.Equal(new[] { "/v1/sync/watched/remove", "/v1/sync/history" }, Paths());
        Assert.Equal(Outbox.Review, StateOf(removal.Request.Id));
        Assert.Equal(Actions.Review, Unplayed());
    }

    // The process stopped mid-send: the send marker makes it unknown, never "never sent".
    [Fact]
    public async Task AnInterruptedSendIsUnknown()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        In(tx =>
        {
            Outbox.BeginDispatch(tx, removal.Request.Id);
            return 0;
        });
        Build(); // a restart
        _now = T0.AddMinutes(2);
        Play(Movie(), "s1");
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal(new[] { "/v1/sync/history" }, Paths());
        Assert.Equal(Outbox.Review, StateOf(removal.Request.Id));
    }

    // A played change while reporting was off is still a newer watch of the item: the frozen removal is retired.
    [Fact]
    public async Task APlayedChangeWhileReportingIsOffMakesTheRemovalObsolete()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        Settings(new UserSettings { ServerToMp = false });
        _now = T0.AddMinutes(1);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true });
        Assert.Empty(In(tx => Actions.Open(tx, A, 10))); // reporting off: observed, never journaled as work
        Settings(new UserSettings());
        await Run();
        Assert.Empty(Paths());
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
    }

    // A never-sent batch with one obsolete removal: retired; the other removal goes again under a new key.
    [Fact]
    public async Task ABatchKeepsItsOtherItemsUnderANewKey()
    {
        Setup(MovieTitle(5, 550), MovieTitle(6, 660));
        Unwatch(Movie("m1", 550));
        Unwatch(Movie("m2", 660));
        await Plan();
        var removal = Removal();
        Assert.Equal(2, JsonDocument.Parse(removal.Request.Body).RootElement.GetProperty("items").GetArrayLength());
        _now = T0.AddMinutes(1);
        Play(Movie("m1", 550), "s1");
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run(); // the removal is retired; the history write goes
        await Plan(); // m2's removal is frozen again
        var again = Removal();
        Assert.NotEqual(removal.Request.IdempotencyKey, again.Request.IdempotencyKey);
        var items = JsonDocument.Parse(again.Request.Body).RootElement.GetProperty("items");
        Assert.Equal("mp:6", Assert.Single(items.EnumerateArray()).GetProperty("ref").GetString());
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
        Assert.Equal(Actions.Dropped, Unplayed("m1"));
    }

    // A partially final batch (one final, one deferred, one now obsolete): final items stay; the deferred one moves on.
    [Fact]
    public async Task APartiallyFinalBatchKeepsItsFinalItem()
    {
        Setup(MovieTitle(5, 550), MovieTitle(6, 660), MovieTitle(7, 770));
        Unwatch(Movie("m1", 550));
        Unwatch(Movie("m2", 660));
        Unwatch(Movie("m3", 770));
        await Plan();
        var removal = Removal();
        _h.Then(HttpStatusCode.OK, "{\"items\":[" + Item(0, "ok") + "," + Item(1, "deferred", "quota_exceeded") + "," + Item(2, "deferred", "quota_exceeded")
            + "],\"complete\":false,\"dry_run\":false}");
        await Run();
        _now = T0.AddMinutes(5);
        Play(Movie("m3", 770), "s3");
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        var items = In(tx => Actions.ItemsOf(tx, removal.Request.Id));
        Assert.Equal(new[] { 0, 2 }, items.Select(i => i.Index)); // the deferred m2 item moved out; m1 (final) and m3 (dropped) stay
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
        Assert.Equal((Actions.Done, Actions.Pending, Actions.Dropped), (Unplayed("m1"), Unplayed("m2"), Unplayed("m3")));
    }

    // Equal timestamps: the journal's order decides, across a restart.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EqualTimestampsKeepTheJournalsOrderAcrossARestart(bool watchAfter)
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData { Played = true }, Movie("m1b"));
        Save(SaveReason.Other, new ServerUserData { Played = true });
        if (watchAfter)
        {
            Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
            Play(Movie("m1b"), "s1"); // the same instant, after it in the journal
        }
        else
        {
            Play(Movie("m1b"), "s1");
            Save(SaveReason.TogglePlayed, new ServerUserData { Played = false });
        }
        Build();
        await Plan();
        Assert.Equal(watchAfter ? Actions.Dropped : Actions.Frozen, Unplayed());
    }

    // A copy with an id the replica does not know is never proof of the same target: the removal waits, never retired.
    [Fact]
    public async Task AnUnknownIdHoldsTheRemovalNeverDiscardsIt()
    {
        Setup(MovieTitle(5, 550));
        Save(SaveReason.Other, new ServerUserData(), Movie("m1b", 550, "tt0099999"));
        Unwatch();
        await Plan();
        var removal = Removal();
        Settings(new UserSettings { ServerToMp = false });
        _now = T0.AddMinutes(1);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true }, Movie("m1b", 550, "tt0099999"));
        Settings(new UserSettings());
        await Run();
        Assert.Empty(Paths());
        Assert.Equal(Outbox.Pending, StateOf(removal.Request.Id));
        Assert.Equal(Actions.Frozen, Unplayed());
    }

    // ---- #3 with episodes (r55) ------------------------------------------------------------------------------

    private const string ShowWatched = "{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":20,\"media\":{\"type\":\"show\",\"ids\":{\"mp\":20,\"tmdb\":1399,\"imdb\":null,\"tvdb\":121361}},"
        + "\"state\":{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null},\"history\":[{\"id\":\"p:2\",\"kind\":\"watch\",\"watched_at\":\"2026-10-01T20:00:00Z\",\"episode\":{\"ids\":{\"mp\":202}}}]}}";

    private static ServerItemView Series() => new() { ItemId = "s1", Kind = ServerItemKind.Series, Ids = new ProviderIds(tvdb: 121361) };

    private static ServerItemView Episode(string id, long tvdb, int number) => new()
    {
        ItemId = id, Kind = ServerItemKind.Episode, Ids = new ProviderIds(tvdb: tvdb), SeriesItemId = "s1", SeriesIds = new ProviderIds(tvdb: 121361),
        Season = 1, Number = number,
    };

    private void ShowSetup()
    {
        Setup(ShowWatched);
        In(tx =>
        {
            Identity.PutIndex(tx, 20, new[] { new MpEpisode(1, 2, new ProviderIds(tvdb: 9002), 202), new MpEpisode(1, 3, new ProviderIds(tvdb: 9003), 203) }, "1", _now);
            return 0;
        });
        Save(SaveReason.Other, new ServerUserData(), Series());
        Save(SaveReason.Other, new ServerUserData(), Episode("e3", 9003, 3));
        Unwatch(Episode("e2", 9002, 2));
    }

    // Episode B (another exact id) watched after A's unwatch: A's removal still goes.
    [Fact]
    public async Task AnotherEpisodesWatchLeavesTheUnwatch()
    {
        ShowSetup();
        await Plan();
        _now = T0.AddMinutes(1);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true }, Episode("e3", 9003, 3));
        await Plan();
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"))).Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Contains("/v1/sync/watched/remove", Paths());
        Assert.Equal(Actions.Done, Unplayed("e2"));
    }

    // A watch of a possible copy not mapped yet holds the removal; once it maps to another episode, the removal goes.
    [Fact]
    public async Task AnUnmappedPossibleCopyHoldsThenResolvesElsewhere()
    {
        ShowSetup();
        await Plan();
        _now = T0.AddMinutes(1);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true }, Episode("e3", 9003, 3));
        await Run(); // e3's watch is not mapped yet
        Assert.Empty(Paths());
        await Plan(); // maps it to episode 203 and freezes its history write
        _now = T0.AddMinutes(10);
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok"))).Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Contains("/v1/sync/watched/remove", Paths());
    }

    // A copy discovered later already played is no newer watch: the removal goes.
    [Fact]
    public async Task ALateDiscoveryOfAPlayedCopyIsNoNewerWatch()
    {
        ShowSetup();
        await Plan();
        _now = T0.AddMinutes(1);
        var copy = Episode("e2b", 9002, 2);
        copy.UserData = new ServerUserData { Played = true, PlayCount = 1 };
        _intake.OnItemAdded("u1", copy, _now);
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal(new[] { "/v1/sync/watched/remove" }, Paths());
    }

    // ---- #2: the intake state table -------------------------------------------------------------------------

    // Unlinked: activity is observed, never journaled; a relink of the same account sends nothing of it.
    [Fact]
    public async Task ActivityWhileUnlinkedIsNeverExported()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null}}"));
        Save(SaveReason.Other, new ServerUserData());
        In(tx => LinkTransition.Unlink(tx, "u1", _now));
        Play(Movie(), "s1");
        Save(SaveReason.UpdateUserData, new ServerUserData { Played = true, Rating = 9 });
        Assert.Equal("9", In(tx => ObservedFields.Get(tx, "u1", "m1", "rating")).Value);
        In(tx =>
        {
            LinkTransition.Apply(tx, "u1", new ConnectionRecord
            {
                State = ConnectionState.Linked, Account = 77, AccessToken = "a2", RefreshToken = "r2", AccessExpiresAt = T0.AddDays(30),
                Scope = "library:read library:write", Username = "someone",
            }, _now);
            return 0;
        });
        await Plan();
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
        Assert.Empty(In(tx => tx.Query("SELECT 1 FROM plays")));
    }

    // Unlink retires the account's unfinished outbound work; the replica stays.
    [Fact]
    public async Task UnlinkRetiresUnfinishedWork()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        Save(SaveReason.UpdateUserData, new ServerUserData { Rating = 8 });
        In(tx => LinkTransition.Unlink(tx, "u1", _now));
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
        Assert.Equal(ConnectionState.Unlinked, In(tx => SqlConnectionStore.Load(tx, "u1"))!.State);
        Assert.NotNull(In(tx => Replica.Title(tx, A, 5)));
    }

    // ---- #4: fields never observed ----------------------------------------------------------------------------

    // A played item the baseline missed, then a numeric rating edit: nothing inferred, nothing exported.
    [Fact]
    public void AFieldNeverObservedIsInitializedNotInferred()
    {
        Setup();
        In(tx =>
        {
            BaselineState.MarkDone(tx, "u1", _now);
            return 0;
        });
        Save(SaveReason.UpdateUserData, new ServerUserData { Played = true, PlayCount = 3, Rating = 8 });
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
        Assert.Equal(PlayedProvenance.Baseline, In(tx => ItemClassification.Get(tx, "u1", "m1")));
        Save(SaveReason.UpdateUserData, new ServerUserData { Played = true, PlayCount = 3, Rating = 9 });
        Assert.Equal(ActionKinds.Rating, Assert.Single(In(tx => Actions.Open(tx, A, 10))).Kind); // now a real change
    }

    // A field never observed even though the item's position was: still initialized, not inferred.
    [Fact]
    public void AFieldIsInitializedEvenWhenAnotherFieldWasObserved()
    {
        Setup();
        _intake.OnPlayback(new PlaybackEvent { Kind = PlaybackEventKind.Progress, UserId = "u1", ItemId = "m1", PlaySessionId = "s", PositionMs = 1000, At = _now, Item = Movie() });
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = true });
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
    }

    // An explicit toggle on a new item is the person's action: exported.
    [Fact]
    public void ANewItemToggledPlayedIsExported()
    {
        Setup();
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, LastPlayedDate = T0 });
        Assert.Equal(ActionKinds.Played, Assert.Single(In(tx => Actions.Open(tx, A, 10))).Kind);
    }

    // A new item observed as it arrives gives its first edit a real previous value.
    [Fact]
    public void ItemAddedGivesTheFirstEditAPreviousValue()
    {
        Setup();
        var item = Movie();
        item.UserData = new ServerUserData();
        _intake.OnItemAdded("u1", item, _now);
        Save(SaveReason.UpdateUserRating, new ServerUserData { IsFavorite = true });
        Assert.Equal(ActionKinds.Favorite, Assert.Single(In(tx => Actions.Open(tx, A, 10))).Kind);
    }

    // ---- #1: settings ------------------------------------------------------------------------------------------

    [Fact]
    public void SettingsAreClampedToTheHostsScope()
    {
        Setup();
        Settings(new UserSettings { ResumeToServer = true, ToWatch = true });
        var jellyfin = In(tx => UserSettings.Read(tx, "u1", HostProfile.Jellyfin));
        var emby = In(tx => UserSettings.Read(tx, "u1", HostProfile.Emby));
        Assert.Equal((false, false, true), (jellyfin.ResumeToServer, jellyfin.ToWatch, jellyfin.RatingsToServer!.Value));
        // Emby (Phase E design v11): resume out off whatever is stored (P-4 revised), ratings off until P-12.
        Assert.Equal((false, true, false), (emby.ResumeToServer, emby.ToWatch, emby.RatingsToServer!.Value));
        Settings(new UserSettings { RatingsToServer = true });
        Assert.False(In(tx => UserSettings.Read(tx, "u1", HostProfile.Emby)).RatingsToServer!.Value);
        Assert.True(In(tx => UserSettings.Read(tx, "u1", HostProfile.Jellyfin)).RatingsToServer!.Value);
        Assert.True(In(tx => UserSettings.Read(tx, "nobody", HostProfile.Jellyfin)).ServerToMp);
    }

    // ---- #5: the baseline ------------------------------------------------------------------------------------------

    // An item skipped by an offset shift during the first enumeration is caught by the next one.
    [Fact]
    public async Task TheBaselineRepeatsUntilNothingIsUnseen()
    {
        Setup();
        foreach (var id in new[] { "a", "b", "c", "d" })
        {
            var m = Movie(id);
            m.UserData = new ServerUserData { Played = id == "c" };
            _host.Library.Add(m);
        }
        var shifted = false;
        _host.OnPage = token =>
        {
            if (token == "2" && !shifted)
            {
                shifted = true;
                _host.Library.RemoveAt(0); // "a" removed while enumerating: "c" slides onto the page already read
            }
        };
        await BaselinePass.RunAsync(_host, _db, "u1", () => _now, CancellationToken.None);
        Assert.True(In(tx => ObservedFields.Get(tx, "u1", "c", "played")).Seen);
        Assert.Equal(PlayedProvenance.Baseline, In(tx => ItemClassification.Get(tx, "u1", "c")));
        Assert.True(In(tx => BaselineState.Done(tx, "u1")));
    }

    // ---- r57 regressions ------------------------------------------------------------------------------------------

    // #1: turning the unwatch opt-in off withdraws a frozen removal: retired when it never ran, to review when it may have.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TurningTheUnwatchOptInOffWithdrawsFrozenRemovals(bool lostBefore)
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        if (lostBefore)
        {
            _h.Then(HttpStatusCode.BadGateway, "");
            await Run();
        }
        _switches.UnwatchToMp = false;
        _now = T0.AddHours(2);
        await Run();
        Assert.Equal(lostBefore ? 1 : 0, Paths().Length);
        Assert.Equal(lostBefore ? Outbox.Review : Outbox.Retired, StateOf(removal.Request.Id));
    }

    // #2: a watch journaled while the token refresh after a 401 waits on the network withholds the retry.
    [Fact]
    public async Task AWatchDuringATokenRefreshWithholdsTheRemoval()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.Then(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"invalid_token\"}}")
          .ThenAfter(arrived, release.Task, HttpStatusCode.OK, "{\"access_token\":\"a2\",\"expires_in\":900,\"refresh_token\":\"r2\",\"scope\":\"library:read library:write\"}");
        var run = Run();
        await arrived.Task;
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, LastPlayedDate = T0 });
        release.SetResult(true);
        await run;
        Assert.Equal(new[] { "/v1/sync/watched/remove", "/oauth/token" }, Paths());
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
        Assert.Equal(Actions.Dropped, Unplayed());
    }

    // #3: a copy whose ids name the target AND another title is a possible copy: its played change holds the removal.
    [Fact]
    public async Task AConflictingCopyHoldsTheRemoval()
    {
        Setup(MovieTitle(5, 550),
            "{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":6,\"media\":{\"type\":\"movie\",\"ids\":{\"mp\":6,\"tmdb\":660,\"imdb\":\"tt0000006\",\"tvdb\":null}},\"state\":{\"library\":null}}");
        var copy = Movie("m1b", 550, "tt0000006");
        Save(SaveReason.Other, new ServerUserData(), copy);
        Unwatch();
        await Plan();
        var removal = Removal();
        Settings(new UserSettings { ServerToMp = false });
        _now = T0.AddMinutes(1);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true }, copy);
        Settings(new UserSettings());
        await Run();
        Assert.Empty(Paths());
        Assert.Equal(Outbox.Pending, StateOf(removal.Request.Id));
    }

    // #4: a held episode removal whose show index expired builds it, then decides (another episode: the removal goes).
    [Fact]
    public async Task AHeldEpisodeRemovalBuildsItsIndex()
    {
        ShowSetup();
        await Plan();
        _now = T0.AddHours(25); // the stored index is past its use
        Settings(new UserSettings { ServerToMp = false });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true }, Episode("e3", 9003, 3));
        Settings(new UserSettings());
        _h.Then(HttpStatusCode.OK, "{\"structure_epoch\":1,\"items\":[{\"season\":1,\"number\":2,\"ids\":{\"mp\":202,\"tvdb\":9002}},"
                + "{\"season\":1,\"number\":3,\"ids\":{\"mp\":203,\"tvdb\":9003}}],\"next_cursor\":null,\"complete\":true}")
          .Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Equal(new[] { "/v1/titles/mp:20/episodes", "/v1/sync/watched/remove" }, Paths());
    }

    // ---- r58 regressions ------------------------------------------------------------------------------------------

    // #1: a removal past WaitLimit goes to review and nothing (no index build) leads it to a send afterwards.
    [Fact]
    public async Task AReviewedRemovalIsNeverSentAfterItsIndexIsBuilt()
    {
        ShowSetup();
        Save(SaveReason.Other, new ServerUserData(), Episode("e2b", 9002, 2));
        await Plan();
        var removal = Removal();
        _now = T0.AddDays(8); // past WaitLimit; the stored index is past its use
        Settings(new UserSettings { ServerToMp = false });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true }, Episode("e2b", 9002, 2));
        Settings(new UserSettings());
        _h.Then(HttpStatusCode.OK, "{\"structure_epoch\":1,\"items\":[{\"season\":1,\"number\":2,\"ids\":{\"mp\":202,\"tvdb\":9002}}],\"next_cursor\":null,\"complete\":true}")
          .Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        await Run();
        Assert.Empty(Paths());
        Assert.Equal(Outbox.Review, StateOf(removal.Request.Id));
    }

    // #2: a Trakt connection appearing while the index is read keeps the request pending, unsent.
    [Fact]
    public async Task TraktAppearingDuringTheIndexReadWithholdsTheSend()
    {
        ShowSetup();
        await Plan();
        var removal = Removal();
        _now = T0.AddHours(25);
        Settings(new UserSettings { ServerToMp = false });
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true }, Episode("e3", 9003, 3));
        Settings(new UserSettings());
        var arrived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _h.ThenAfter(arrived, release.Task, HttpStatusCode.OK, "{\"structure_epoch\":1,\"items\":[{\"season\":1,\"number\":2,\"ids\":{\"mp\":202,\"tvdb\":9002}},"
            + "{\"season\":1,\"number\":3,\"ids\":{\"mp\":203,\"tvdb\":9003}}],\"next_cursor\":null,\"complete\":true}");
        var run = Run();
        await arrived.Task;
        _host.Gate = TraktGate.Unknown;
        release.SetResult(true);
        var next = await run;
        Assert.Equal(new[] { "/v1/titles/mp:20/episodes" }, Paths());
        Assert.Equal(Outbox.Pending, StateOf(removal.Request.Id));
        Assert.Equal(_now + OutboxRunner.BlockedWait, next);
    }

    // ---- r65 ------------------------------------------------------------------------------------------------------

    // A play is made only at a start observed under the current link: a finished stop the journal never saw start (begun
    // while unlinked, or a late repeat after a relink) is reported for review, never a watch.
    [Fact]
    public void AStopWithoutAnObservedStartIsReportedNeverAWatch()
    {
        Setup(MovieTitle(5, 550, "{\"library\":{\"status\":null,\"favorite\":false,\"rating\":null}}"));
        In(tx => LinkTransition.Unlink(tx, "u1", _now));
        Play(Movie(), "s1"); // the whole play while unlinked: nothing journaled
        In(tx =>
        {
            LinkTransition.Apply(tx, "u1", new ConnectionRecord
            {
                State = ConnectionState.Linked, Account = 77, AccessToken = "a2", RefreshToken = "r2", AccessExpiresAt = T0.AddDays(30), Scope = "library:read", Username = "x",
            }, _now);
            return 0;
        });
        _intake.OnPlayback(new PlaybackEvent
        {
            Kind = PlaybackEventKind.Stopped, UserId = "u1", ItemId = "m1", PlaySessionId = "s1", PositionMs = 2_400_000, DurationMs = 2_400_000,
            PlayedToCompletion = true, At = _now, Item = Movie(),
        }); // a late repeat of its stop, now linked
        Assert.Empty(In(tx => Actions.Open(tx, A, 10)));
        Assert.Empty(In(tx => tx.Query("SELECT 1 FROM plays")));
        Assert.Equal("unidentified_play", Assert.Single(In(tx => Conflicts.Open(tx, A, 10))).Kind);
    }

    // ---- Phase E design v11, E-a: watch evidence is an explicit played operation or a completed stop of an owned play ----

    private void Start(ServerItemView item, string session) => _intake.OnPlayback(new PlaybackEvent
    {
        Kind = PlaybackEventKind.Started, UserId = "u1", ItemId = item.ItemId, PlaySessionId = session, DurationMs = 2_400_000, At = _now, Item = item,
    });

    private void Stop(ServerItemView item, string session, bool complete = true) => _intake.OnPlayback(new PlaybackEvent
    {
        Kind = PlaybackEventKind.Stopped, UserId = "u1", ItemId = item.ItemId, PlaySessionId = session, PositionMs = complete ? 2_400_000 : 240_000,
        DurationMs = 2_400_000, PlayedToCompletion = complete, At = _now, Item = item,
    });

    private void Relink(long account = 77) => In(tx =>
    {
        var rec = new ConnectionRecord
        {
            State = ConnectionState.Linked, Account = account, AccessToken = "a" + account, RefreshToken = "r" + account, AccessExpiresAt = T0.AddDays(30),
            Scope = "library:read library:write scrobble:write", Username = "someone",
        };
        LinkTransition.Apply(tx, "u1", rec, _now);
        _link = rec.Binding;
        return 0;
    });

    /// <summary>The frozen removal is still sent: nothing since was evidence of a newer watch.</summary>
    private async Task AssertTheRemovalIsSent(OutboxEntry removal)
    {
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.Contains("/v1/sync/watched/remove", Paths());
        Assert.Equal(Outbox.Done, StateOf(removal.Request.Id));
    }

    // r73 #1: a favorite callback that carries played=1 from a record another item changed is no watch of this item.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFavoriteCallbackCarryingPlayedNeverCancelsARemoval(bool frozen)
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        if (frozen)
        {
            await Plan();
        }
        _now = T0.AddMinutes(1);
        Save(SaveReason.UpdateUserRating, new ServerUserData { Played = true, IsFavorite = true });
        Assert.NotEqual(Actions.Dropped, Unplayed());
        await Plan();
        await AssertTheRemovalIsSent(Removal());
    }

    // r74 #1: an incomplete stop whose PlaybackFinished save keeps an existing played bit is no watch.
    [Fact]
    public async Task AnIncompleteStopKeepingThePlayedBitNeverCancelsARemoval()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        _now = T0.AddMinutes(1);
        Start(Movie(), "s5");
        Save(SaveReason.PlaybackFinished, new ServerUserData { Played = true });
        Stop(Movie(), "s5", complete: false);
        await AssertTheRemovalIsSent(removal);
    }

    // E-e: a toggle whose versions name different titles is observed, reported once, never exported, and no evidence.
    [Fact]
    public async Task AToggleWhoseVersionsDisagreeIsNoEvidenceAndNeverExported()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        _now = T0.AddMinutes(1);
        _intake.OnUserData(new UserDataSaved
        {
            UserId = "u1", ItemId = "m1", Reason = SaveReason.TogglePlayed, Data = new ServerUserData { Played = true }, At = _now, Item = Movie(),
            VersionsDisagree = true,
        });
        Assert.DoesNotContain(In(tx => Actions.Open(tx, A, 10)), a => a.Kind == ActionKinds.Played);
        Assert.Equal("versions_disagree", Assert.Single(In(tx => Conflicts.Open(tx, A, 10))).Kind);
        await AssertTheRemovalIsSent(removal);
    }

    // r74 #2: a completed playback while reporting is off is still evidence: the frozen removal is retired, nothing is sent.
    [Fact]
    public async Task ACompletedPlayWhileReportingIsOffRetiresTheRemoval()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        Settings(new UserSettings { ServerToMp = false });
        _now = T0.AddMinutes(1);
        Play(Movie(), "s9");
        Assert.DoesNotContain(In(tx => Actions.Open(tx, A, 10)), a => a.Kind != ActionKinds.Unplayed); // evidence is not an export
        Settings(new UserSettings());
        await Run();
        Assert.Empty(Paths());
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
    }

    // r76: a completed stop of a play whose start was never observed while linked is no evidence (and stays a review).
    [Fact]
    public async Task AStopWithoutAnObservedStartLeavesTheRemoval()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        _now = T0.AddMinutes(1);
        Stop(Movie(), "s-unseen");
        Assert.Equal("unidentified_play", Assert.Single(In(tx => Conflicts.Open(tx, A, 10))).Kind);
        await AssertTheRemovalIsSent(removal);
    }

    // r75 #1: a stop recorded as evidence while reporting was off, delivered again after a newer removal, is not newer evidence.
    [Fact]
    public async Task ARepeatedStopNeverCancelsALaterRemoval()
    {
        Setup(MovieTitle(5, 550));
        Settings(new UserSettings { ServerToMp = false });
        Play(Movie(), "s1");
        Settings(new UserSettings());
        _now = T0.AddMinutes(1);
        Unwatch();
        await Plan();
        var removal = Removal();
        _now = T0.AddMinutes(2);
        Stop(Movie(), "s1");
        Build(); // a restart
        Stop(Movie(), "s1");
        await AssertTheRemovalIsSent(removal);
    }

    // r76, r77: the first delivery of a stop decides, whatever the link state; a later relink never turns a repeat into evidence.
    [Theory]
    [InlineData("unlinked-whole-play", false)]
    [InlineData("linked-start-unlinked-stop", false)]
    [InlineData("linked-start-unlinked-stop", true)]
    [InlineData("another-account", false)]
    public async Task AStopFirstSeenOutsideItsOwnersLinkNeverBecomesEvidence(string sequence, bool reportingOffAtStart)
    {
        Setup(MovieTitle(5, 550));
        if (reportingOffAtStart)
        {
            Settings(new UserSettings { ServerToMp = false });
        }
        switch (sequence)
        {
            case "unlinked-whole-play":
                In(tx => LinkTransition.Unlink(tx, "u1", _now));
                Play(Movie(), "s1");
                Relink();
                break;
            case "linked-start-unlinked-stop":
                Start(Movie(), "s1");
                In(tx => LinkTransition.Unlink(tx, "u1", _now));
                Stop(Movie(), "s1");
                Relink();
                break;
            default:
                Start(Movie(), "s1");
                Relink(88); // another account: the play stays 77's
                Stop(Movie(), "s1");
                Relink(77);
                Replicate(MovieTitle(5, 550)); // the account change dropped 77's replica
                break;
        }
        Settings(new UserSettings());
        Build();
        _now = T0.AddMinutes(1);
        Unwatch();
        await Plan();
        var removal = Removal();
        Settings(new UserSettings { ServerToMp = false });
        Stop(Movie(), "s1"); // the same stop again
        Build(); // a restart
        Stop(Movie(), "s1");
        Settings(new UserSettings());
        Assert.Empty(In(tx => PlayEvidence.After(tx, A, 0)));
        await AssertTheRemovalIsSent(removal);
    }

    // r79 #1: a start first seen under A with reporting off, repeated after a relink to another account, stays A's play.
    [Fact]
    public void AStartRepeatedAfterARelinkStaysItsOwnersPlay()
    {
        Setup(MovieTitle(5, 550));
        Settings(new UserSettings { ServerToMp = false });
        Start(Movie(), "s1");
        Settings(new UserSettings());
        Relink(88);
        Start(Movie(), "s1"); // the same start delivered again, now linked to 88
        Stop(Movie(), "s1");
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM plays WHERE account = 88")[0].Long(0)));
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM actions WHERE account = 88")[0].Long(0)));
        Assert.Equal(77L, In(tx => PlayEvidence.OwnerOf(tx, "u1", "s1")));
    }

    // r79 #2: a "mark played" on an item a shared record already made look played is still the person's watch.
    [Fact]
    public async Task AnExplicitPlayedOperationAfterDriftRetiresAFrozenRemoval()
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        await Plan();
        var removal = Removal();
        _now = T0.AddMinutes(1);
        Save(SaveReason.UpdateUserRating, new ServerUserData { Played = true, IsFavorite = true }); // the drift, seen through a favorite
        _now = T0.AddMinutes(2);
        Save(SaveReason.TogglePlayed, new ServerUserData { Played = true, IsFavorite = true }); // the person marks it played
        _h.Then(HttpStatusCode.OK, Items(Item(0, "ok")));
        await Run();
        Assert.DoesNotContain("/v1/sync/watched/remove", Paths());
        Assert.Equal(Outbox.Retired, StateOf(removal.Request.Id));
    }

    // r80: a rating-only UpdateUserData save carrying an unchanged played bit (drifted in by an import) is no watch.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARatingEditCarryingAnUnchangedPlayedBitNeverCancelsARemoval(bool frozen)
    {
        Setup(MovieTitle(5, 550));
        Unwatch();
        if (frozen)
        {
            await Plan();
        }
        _now = T0.AddMinutes(1);
        Save(SaveReason.Import, new ServerUserData { Played = true }); // observed, never evidence
        _now = T0.AddMinutes(2);
        Save(SaveReason.UpdateUserData, new ServerUserData { Played = true, Rating = 8 }); // only the rating changed
        Assert.NotEqual(Actions.Dropped, Unplayed());
        await Plan();
        await AssertTheRemovalIsSent(Removal());
    }

    // r84 (E3): Emby can deliver a start after its stop. The stop closes the session for good: the late start makes no play and
    // feeds no live scrobble, and a repeat of the stop never cancels a later removal (also after a restart).
    [Fact]
    public async Task AStopBeforeItsStartClosesThePlayForGood()
    {
        Setup(MovieTitle(5, 550));
        Stop(Movie(), "s1");
        var late = _intake.OnPlayback(new PlaybackEvent
        {
            Kind = PlaybackEventKind.Started, UserId = "u1", ItemId = "m1", PlaySessionId = "s1", DurationMs = 2_400_000, At = _now, Item = Movie(),
        });
        Assert.False(late); // no live scrobble for it
        Assert.Equal(0L, In(tx => tx.Query("SELECT COUNT(*) FROM plays WHERE session_id = 's1'")[0].Long(0)));
        Assert.Equal(PlayEvidence.NoAccount, In(tx => PlayEvidence.OwnerOf(tx, "u1", "s1")));
        Assert.Equal("unidentified_play", Assert.Single(In(tx => Conflicts.Open(tx, A, 10))).Kind);
        _now = T0.AddMinutes(1);
        Unwatch();
        await Plan();
        var removal = Removal();
        _now = T0.AddMinutes(2);
        Stop(Movie(), "s1"); // the same stop again
        Build(); // a restart
        Stop(Movie(), "s1");
        Assert.Empty(In(tx => PlayEvidence.After(tx, A, 0)));
        await AssertTheRemovalIsSent(removal);
    }
}
