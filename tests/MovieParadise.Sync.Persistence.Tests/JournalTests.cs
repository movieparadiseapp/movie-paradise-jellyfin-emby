using System.Text;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Persistence.Tests;

public class JournalTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly Scope A = new("user-1", 100);
    private static readonly Scope B = new("user-1", 200);
    private readonly JournalFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static ConnectionRecord Link(long account) => new()
    {
        State = ConnectionState.Linked, AccessToken = "a" + account, AccessExpiresAt = T0, RefreshToken = "r" + account,
        Scope = "library:read library:write", Username = "u" + account, Account = account, Family = account * 10,
    };

    private static long LinkNow(ISqlDatabase db, long account)
    {
        using var tx = db.Begin();
        var r = LinkTransition.Apply(tx, "user-1", Link(account), T0);
        tx.Commit();
        return r.Generation;
    }

    [Fact]
    public void MigratesOnceAndRefusesANewerDatabase()
    {
        var db = _f.Open();
        Schema.Migrate(db);
        using (var tx = db.Begin())
        {
            Assert.Equal(Schema.LatestVersion, tx.Query("SELECT version FROM schema_version")[0].Long(0));
            tx.Execute("UPDATE schema_version SET version = $1", (long)(Schema.LatestVersion + 1));
            tx.Commit();
        }
        Assert.Contains("newer", Assert.Throws<InvalidOperationException>(() => Schema.Migrate(db)).Message);
    }

    [Fact]
    public async Task TheConnectionRoundTripsAndARefreshSaveCannotReplaceALink()
    {
        var db = _f.Open();
        Assert.Equal(1, LinkNow(db, 100));
        var store = new SqlConnectionStore(_f.Open(), "user-1");
        var rec = (await store.LoadAsync(CancellationToken.None))!;
        Assert.Equal((100L, 1000L, 1L, "u100"), (rec.Account, rec.Family, rec.Generation, rec.Username));
        rec.AccessToken = "a2";
        await store.SaveAsync(rec, CancellationToken.None);
        Assert.Equal("a2", (await store.LoadAsync(CancellationToken.None))!.AccessToken);
        // A save carrying another account or an old generation belongs to a replaced link.
        LinkNow(db, 100);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(rec, CancellationToken.None));
        Assert.Null(await new SqlConnectionStore(db, "user-2").LoadAsync(CancellationToken.None));
    }

    [Fact]
    public void ActionsKeepTheirOwnProvenanceAndSurviveARestartBeforeTheirRequest()
    {
        var db = _f.Open();
        string observed, imported, edit;
        using (var tx = db.Begin())
        {
            // The item was played at link time (baseline); a NEW observed play of it is still an observed action.
            ItemClassification.RecordIfAbsent(tx, "user-1", "item-1", PlayedProvenance.Baseline, T0);
            observed = Actions.Record(tx, A, "completion", "item-1", T0, "{\"session\":\"s1\",\"positionTicks\":1}", PlayedProvenance.Observed, T0);
            imported = Actions.Record(tx, A, "played", "item-1", T0.AddMinutes(1), "{\"reason\":\"Import\"}", PlayedProvenance.NonExportable, T0);
            edit = Actions.Record(tx, A, "favorite", "item-1", T0.AddMinutes(2), "{\"favorite\":true}", PlayedProvenance.Explicit, T0);
            tx.Commit();
        }
        // A restart before any request exists: every action is still there, as observed, distinguishable.
        using (var tx = _f.Open().Begin())
        {
            var open = Actions.Open(tx, A, 10);
            Assert.Equal(new[] { observed, imported, edit }, open.Select(a => a.Id));
            Assert.Equal(new[] { PlayedProvenance.Observed, PlayedProvenance.NonExportable, PlayedProvenance.Explicit }, open.Select(a => a.Provenance));
            Assert.Equal(T0, open[0].ObservedAt);
            Assert.Contains("\"session\":\"s1\"", open[0].Payload);
            Assert.Equal(PlayedProvenance.Baseline, ItemClassification.Get(tx, "user-1", "item-1"));
            Assert.Empty(Actions.Open(tx, B, 10));
            Assert.True(Actions.Finish(tx, A, imported, Actions.Dropped, T0));
            Assert.True(Actions.Map(tx, A, edit, "mp:1", null, 1, T0));
            tx.Commit();
        }
        using (var tx = db.Begin())
        {
            Assert.Equal(new[] { Actions.Pending, Actions.Mapped }, Actions.Open(tx, A, 10).Select(a => a.State));
            Assert.Equal(1, ItemClassification.PromoteBaseline(tx, "user-1", T0));
            Assert.Equal(PlayedProvenance.BroughtIn, ItemClassification.Get(tx, "user-1", "item-1"));
        }
    }

    [Fact]
    public void FreezingIsAllOrNothingAndOutcomesFinishTheirActions()
    {
        var db = _f.Open();
        var gen = LinkNow(db, 100);
        string a1, a2;
        using (var tx = db.Begin())
        {
            a1 = Actions.Record(tx, A, "favorite", "i1", T0, "{}", PlayedProvenance.Explicit, T0);
            a2 = Actions.Record(tx, A, "favorite", "i2", T0, "{}", PlayedProvenance.Explicit, T0);
            Actions.Map(tx, A, a1, "mp:1", null, 1, T0);
            tx.Commit();
        }
        var req = FrozenRequest.Freeze("POST", "v1/sync/favorites", Encoding.UTF8.GetBytes("{\"items\":[1,2]}"), gen, T0);
        using (var tx = db.Begin())
        {
            // a2 is not mapped: the freeze refuses and the transaction is abandoned.
            Assert.Throws<FreezeRefusedException>(() => Actions.Freeze(tx, A, gen, "field", req, 2, new[] { a1, a2 }, T0));
        }
        using (var tx = db.Begin())
        {
            Assert.Equal(2, Actions.Open(tx, A, 10).Count);
            Assert.Empty(Outbox.Due(tx, A, gen, T0, 10));
            Actions.Map(tx, A, a2, "mp:2", null, 1, T0);
            Assert.True(Actions.Freeze(tx, A, gen, "field", req, 2, new[] { a1, a2 }, T0));
            tx.Commit();
        }
        using (var tx = db.Begin())
        {
            Assert.Empty(Actions.Open(tx, A, 10));
            Assert.Equal(req.IdempotencyKey, Assert.Single(Outbox.Due(tx, A, gen, T0, 10)).Request.IdempotencyKey);
            Assert.True(Actions.RecordItemOutcome(tx, req.Id, 0, "ok", null, true, false, T0));
            Assert.False(Actions.RecordItemOutcome(tx, req.Id, 1, "deferred", "quota_exceeded", false, false, T0));
            Assert.Equal(Actions.Done, Actions.Get(tx, A, a1)!.State);
            Assert.Equal(Actions.Frozen, Actions.Get(tx, A, a2)!.State);
            var mid = Actions.Summary(tx, req.Id);
            Assert.Equal((2, 1, 1, 0), (mid.Total, mid.Open, mid.Accepted, mid.Refused));
            // r32 #2: the retry replays item 0's final ok: nothing moves (the caller runs no side effect).
            Assert.False(Actions.RecordItemOutcome(tx, req.Id, 0, "ok", null, true, false, T0));
            Assert.False(Actions.RecordItemOutcome(tx, req.Id, 0, "deferred", "quota_exceeded", false, false, T0));
            Assert.True(Actions.RecordItemOutcome(tx, req.Id, 1, "invalid", "bad_field", true, true, T0));
            Assert.Equal(Actions.Review, Actions.Get(tx, A, a2)!.State);
            Assert.False(Actions.RecordItemOutcome(tx, req.Id, 1, "ok", null, true, false, T0));
            Assert.Equal(Actions.Review, Actions.Get(tx, A, a2)!.State);
            Assert.Equal(("ok", 1L), (tx.Query("SELECT status, final FROM request_items WHERE request_id = $1 AND item_index = 0", req.Id.ToString("N"))[0].Text(0),
                tx.Query("SELECT final FROM request_items WHERE request_id = $1 AND item_index = 0", req.Id.ToString("N"))[0].Long(0)!.Value));
            var end = Actions.Summary(tx, req.Id);
            Assert.Equal((2, 0, 1, 1), (end.Total, end.Open, end.Accepted, end.Refused));
            Assert.True(Outbox.Finish(tx, req.Id, Outbox.Done, "processed", null));
            Assert.False(Outbox.Finish(tx, req.Id, Outbox.Done, "processed", null));
            tx.Commit();
        }
    }

    // r32: a multi-episode file freezes every covered episode into its one request, all or nothing.
    [Fact]
    public void AMultiEpisodeCompletionFreezesEveryCoveredEpisode()
    {
        var db = _f.Open();
        var gen = LinkNow(db, 100);
        using (var tx = db.Begin())
        {
            Assert.Throws<ArgumentException>(() => Plays.Start(tx, A, "file-1", "sess-m0", CompletionRoute.Scrobble, gen, true, T0));
        }
        PlayRecord play;
        string e1, e2, e3;
        using (var tx = db.Begin())
        {
            play = Plays.Start(tx, A, "file-1", "sess-m", CompletionRoute.History, gen, true, T0);
            e1 = Actions.Record(tx, A, "completion", "file-1", T0, "{\"episode\":1}", PlayedProvenance.Observed, T0);
            e2 = Actions.Record(tx, A, "completion", "file-1", T0, "{\"episode\":2}", PlayedProvenance.Observed, T0);
            e3 = Actions.Record(tx, A, "completion", "file-1", T0, "{\"episode\":3}", PlayedProvenance.Observed, T0);
            Actions.Map(tx, A, e1, "mp:9", "tvdb:1", 1, T0);
            Actions.Map(tx, A, e2, "mp:9", "tvdb:2", 1, T0);
            tx.Commit();
        }
        Assert.Equal((gen, true), (play.Generation, play.Multi));
        var req = FrozenRequest.Freeze("POST", "v1/sync/history", new byte[] { 1 }, gen, T0);
        // One covered episode unmapped: nothing is frozen and the play stays NotAttempted.
        using (var tx = db.Begin())
        {
            Assert.Throws<FreezeRefusedException>(() => Plays.BeginAttempt(tx, A, gen, play.Id, new[] { e1, e2, e3 }, "completion", req, 3, T0));
        }
        using (var tx = db.Begin())
        {
            Assert.Equal(CompletionState.NotAttempted, Plays.Get(tx, A, "sess-m")!.State);
            Assert.Empty(Outbox.Due(tx, A, gen, T0, 10));
            Actions.Map(tx, A, e3, "mp:9", "tvdb:3", 1, T0);
            Assert.True(Plays.BeginAttempt(tx, A, gen, play.Id, new[] { e1, e2, e3 }, "completion", req, 3, T0));
            tx.Commit();
        }
        using (var tx = db.Begin())
        {
            var p = Plays.Get(tx, A, "sess-m")!;
            Assert.Equal((CompletionState.Attempted, e1, req.Id), (p.State, p.ActionId, p.RequestId!.Value));
            Assert.Equal(3, Actions.Summary(tx, req.Id).Total);
            foreach (var a in new[] { e1, e2, e3 })
            {
                Assert.Equal(Actions.Frozen, Actions.Get(tx, A, a)!.State);
            }
        }
    }

    [Fact]
    public void AStaleSnapshotCannotFreezeAPlayTwice()
    {
        var db = _f.Open();
        var gen = LinkNow(db, 100);
        PlayRecord first, stale;
        string act1, act2;
        using (var tx = db.Begin())
        {
            first = Plays.Start(tx, A, "item-1", "sess-1", CompletionRoute.Scrobble, gen, false, T0);
            Assert.Equal(first.Id, Plays.Start(tx, A, "item-1", "sess-1", CompletionRoute.History, gen, false, T0).Id);
            stale = Plays.Get(tx, A, "sess-1")!;
            act1 = Actions.Record(tx, A, "completion", "item-1", T0, "{}", PlayedProvenance.Observed, T0);
            act2 = Actions.Record(tx, A, "completion", "item-1", T0, "{}", PlayedProvenance.Observed, T0);
            Actions.Map(tx, A, act1, "mp:1", null, 1, T0);
            Actions.Map(tx, A, act2, "mp:1", null, 1, T0);
            tx.Commit();
        }
        var r1 = FrozenRequest.Freeze("POST", "v1/scrobble", new byte[] { 1 }, gen, T0);
        var r2 = FrozenRequest.Freeze("POST", "v1/scrobble", new byte[] { 2 }, gen, T0);
        // An uncommitted freeze leaves nothing, and the snapshot is not changed by it.
        using (var tx = db.Begin())
        {
            Assert.True(Plays.BeginAttempt(tx, A, gen, first.Id, new[] { act1 }, "completion", r1, 0, T0));
        }
        Assert.Equal(CompletionState.NotAttempted, first.State);
        using (var tx = db.Begin())
        {
            Assert.True(Plays.BeginAttempt(tx, A, gen, first.Id, new[] { act1 }, "completion", r1, 0, T0));
            tx.Commit();
        }
        // Another handler with its old NotAttempted snapshot loses: no second request.
        using (var tx = db.Begin())
        {
            Assert.Equal(CompletionState.NotAttempted, stale.State);
            Assert.False(Plays.BeginAttempt(tx, A, gen, stale.Id, new[] { act2 }, "completion", r2, 0, T0));
            Assert.False(Plays.SwitchRoute(tx, A, stale.Id, CompletionRoute.History, T0));
            tx.Commit();
        }
        using (var tx = db.Begin())
        {
            Assert.Equal(r1.IdempotencyKey, Assert.Single(Outbox.Due(tx, A, gen, T0, 10)).Request.IdempotencyKey);
            var p = Plays.Get(tx, A, "sess-1")!;
            Assert.Equal((CompletionRoute.Scrobble, CompletionState.Attempted, r1.Id, act1), (p.Route, p.State, p.RequestId!.Value, p.ActionId));
            Assert.False(Plays.Transition(tx, A, p.Id, CompletionState.NotAttempted, CompletionState.Processed, T0));
            Assert.True(Plays.Transition(tx, A, p.Id, CompletionState.Attempted, CompletionState.Processed, T0));
        }
    }

    [Fact]
    public void LinkingAnotherAccountFencesTheOldAccountsWork()
    {
        var db = _f.Open();
        var genA = LinkNow(db, 100);
        var req = FrozenRequest.Freeze("POST", "v1/sync/history", new byte[] { 1 }, genA, T0);
        string act;
        using (var tx = db.Begin())
        {
            Feed.Receive(tx, A, "e1", "c1", false, Encoding.UTF8.GetBytes("pageA"));
            PendingApplications.Add(tx, A, "item-1", "favorite", "false", "true", T0);
            Baselines.Put(tx, A, "mp:1", "favorite", new FieldBaseline<bool>(true, true));
            Mappings.Put(tx, A, "item-1", "mp:1", null, "mapped", T0);
            act = Actions.Record(tx, A, "favorite", "item-1", T0, "{}", PlayedProvenance.Explicit, T0);
            Actions.Map(tx, A, act, "mp:1", null, 1, T0);
            var open = Actions.Record(tx, A, "favorite", "item-2", T0, "{}", PlayedProvenance.Explicit, T0);
            Actions.Freeze(tx, A, genA, "field", req, 1, new[] { act }, T0);
            Plays.Start(tx, A, "item-3", "sess-a", CompletionRoute.History, genA, false, T0);
            ItemClassification.RecordIfAbsent(tx, "user-1", "item-1", PlayedProvenance.Baseline, T0);
            tx.Commit();
        }
        // The transition rolled back: nothing changes.
        using (var tx = db.Begin())
        {
            LinkTransition.Apply(tx, "user-1", Link(200), T0);
        }
        using (var tx = db.Begin())
        {
            Assert.NotNull(Feed.NextUnapplied(tx, A));
            Assert.Single(Outbox.Due(tx, A, genA, T0, 10));
        }
        LinkResult result;
        using (var tx = db.Begin())
        {
            result = LinkTransition.Apply(tx, "user-1", Link(200), T0);
            tx.Commit();
        }
        Assert.Equal((2L, true, 1), (result.Generation, result.AccountChanged, result.RetiredRequests));
        using (var tx = _f.Open().Begin())
        {
            // Nothing of account A is readable as account B's, and A's incoming work is gone.
            Assert.Null(Feed.NextUnapplied(tx, A));
            Assert.Null(Feed.NextUnapplied(tx, B));
            Assert.False(PendingApplications.ConsumeMatch(tx, A, "item-1", "favorite", "true"));
            Assert.False(PendingApplications.ConsumeMatch(tx, B, "item-1", "favorite", "true"));
            Assert.False(Baselines.Get<bool>(tx, A, "mp:1", "favorite").Known);
            Assert.Null(Mappings.Get(tx, A, "item-1"));
            Assert.Empty(Outbox.Due(tx, A, genA, T0, 10));
            Assert.Empty(Outbox.Due(tx, B, 2, T0, 10));
            Assert.Empty(Actions.Open(tx, A, 10));
            Assert.Equal(Actions.Retired, Actions.Get(tx, A, act)!.State);
            Assert.Equal(CompletionState.Review, Plays.Get(tx, A, "sess-a")!.State);
            var retired = Assert.Single(Outbox.ForReview(tx, "user-1", 10));
            Assert.Equal((Outbox.Retired, req.IdempotencyKey), (retired.State, retired.Request.IdempotencyKey));
            Assert.Contains("account_changed", retired.LastOutcome);
            // The server's own baseline classification is not an account's: kept.
            Assert.Equal(PlayedProvenance.Baseline, ItemClassification.Get(tx, "user-1", "item-1"));
        }
    }

    [Fact]
    public void RelinkingTheSameAccountKeepsItsStateAndListsOlderRequestsForReconciliation()
    {
        var db = _f.Open();
        var gen1 = LinkNow(db, 100);
        var req = FrozenRequest.Freeze("POST", "v1/sync/history", new byte[] { 1 }, gen1, T0);
        using (var tx = db.Begin())
        {
            Feed.Receive(tx, A, "e1", "c1", true, Encoding.UTF8.GetBytes("page"));
            Baselines.Put(tx, A, "mp:1", "rating", new FieldBaseline<double?>(7.0, 7.0));
            var act = Actions.Record(tx, A, "rating", "i", T0, "{}", PlayedProvenance.Explicit, T0);
            Actions.Map(tx, A, act, "mp:1", null, 1, T0);
            Actions.Freeze(tx, A, gen1, "field", req, 1, new[] { act }, T0);
            tx.Commit();
        }
        var gen2 = LinkNow(db, 100);
        Assert.Equal(gen1 + 1, gen2);
        using (var tx = db.Begin())
        {
            Assert.Equal("c1", Feed.State(tx, A).ReceivedCursor);
            Assert.NotNull(Feed.NextUnapplied(tx, A));
            Assert.Equal(7.0, Baselines.Get<double?>(tx, A, "mp:1", "rating").Mp);
            Assert.Empty(Outbox.Due(tx, A, gen2, T0, 10));
            Assert.Equal(req.IdempotencyKey, Assert.Single(Outbox.FromOtherGenerations(tx, A, gen2)).Request.IdempotencyKey);
            Assert.Empty(Outbox.ForReview(tx, "user-1", 10));
        }
    }

    [Fact]
    public void MappingsBumpTheirGenerationOnlyWhenTheTargetChanges()
    {
        var db = _f.Open();
        using var tx = db.Begin();
        Assert.Equal(1, Mappings.Put(tx, A, "item", "mp:1", "tvdb:5", "mapped", T0));
        Assert.Equal(1, Mappings.Put(tx, A, "item", "mp:1", "tvdb:5", "mapped", T0));
        Assert.Equal(2, Mappings.Put(tx, A, "item", "mp:9", "tvdb:5", "mapped", T0));
        Assert.Equal(3, Mappings.Put(tx, A, "item", null, null, "ambiguous", T0));
        Assert.Equal(("ambiguous", 3L), (Mappings.Get(tx, A, "item")!.State, Mappings.Get(tx, A, "item")!.Generation));
        var c = Conflicts.Add(tx, A, "mp:1", "discarded_server_change", "{\"field\":\"rating\",\"server\":3}", T0);
        Assert.Equal(c, Assert.Single(Conflicts.Open(tx, A, 10)).Id);
        Assert.Empty(Conflicts.Open(tx, B, 10));
        Assert.True(Conflicts.Resolve(tx, A, c, T0));
        Assert.Empty(Conflicts.Open(tx, A, 10));
    }

    [Fact]
    public void FeedPagesAreStoredWithTheirCursorAndAppliedSeparately()
    {
        var db = _f.Open();
        using (var tx = db.Begin())
        {
            Feed.Receive(tx, A, "e1", "c1", false, Encoding.UTF8.GetBytes("page1"));
        }
        using (var tx = db.Begin())
        {
            Assert.Null(Feed.State(tx, A).ReceivedCursor);
            Feed.Receive(tx, A, "e1", "c1", false, Encoding.UTF8.GetBytes("page1"));
            Feed.Receive(tx, A, "e1", "c2", true, Encoding.UTF8.GetBytes("page2"));
            tx.Commit();
        }
        using (var tx = _f.Open().Begin())
        {
            var st = Feed.State(tx, A);
            Assert.Equal(("e1", "c2", true), (st.Epoch, st.ReceivedCursor, st.CaughtUp));
            var first = Feed.NextUnapplied(tx, A)!;
            Assert.Equal(("c1", "page1"), (first.CursorAfter, Encoding.UTF8.GetString(first.Body)));
            Feed.MarkApplied(tx, A, first.Seq);
            Assert.Equal("c2", Feed.NextUnapplied(tx, A)!.CursorAfter);
            Feed.MarkBootstrapped(tx, A);
            tx.Commit();
        }
        using (var tx = db.Begin())
        {
            Assert.True(Feed.State(tx, A).Bootstrapped);
        }
    }

    [Fact]
    public void PendingApplicationsRecognizeOurOwnSaves()
    {
        var db = _f.Open();
        using var tx = db.Begin();
        PendingApplications.Add(tx, A, "item-1", "favorite", "false", "true", T0);
        PendingApplications.Add(tx, A, "item-1", "favorite", "true", "false", T0.AddSeconds(1));
        Assert.False(PendingApplications.ConsumeMatch(tx, A, "item-1", "favorite", "maybe"));
        Assert.False(PendingApplications.ConsumeMatch(tx, B, "item-1", "favorite", "false")); // never across accounts
        Assert.True(PendingApplications.ConsumeMatch(tx, A, "item-1", "favorite", "false"));
        Assert.False(PendingApplications.ConsumeMatch(tx, A, "item-1", "favorite", "false"));
        var stale = Assert.Single(PendingApplications.Stale(tx, A, T0.AddMinutes(1)));
        Assert.Equal(("item-1", "favorite", "true"), (stale.ItemId, stale.Field, stale.Expected));
        PendingApplications.Remove(tx, stale.Id);
        Assert.Empty(PendingApplications.Stale(tx, A, T0.AddMinutes(1)));
    }

    // r48: a journal of the C4a build (version 2) gains migration 3 and keeps its rows.
    [Fact]
    public void AVersion2JournalUpgradesInPlace()
    {
        var db = _f.OpenUnmigrated();
        Schema.Migrate(db, 2);
        using (var tx = db.Begin())
        {
            tx.Execute(@"INSERT INTO actions (id, server_user, account, kind, item_id, observed_at, payload, provenance, state, created_at, updated_at)
                VALUES ('a1', 'user-1', 100, 'rating', 'i1', 0, '{}', 'Explicit', 'pending', 0, 0)");
            Assert.Equal(2L, tx.Query("SELECT version FROM schema_version")[0].Long(0));
            tx.Commit();
        }
        Schema.Migrate(db);
        using (var tx = db.Begin())
        {
            Assert.Equal((long)Schema.LatestVersion, tx.Query("SELECT version FROM schema_version")[0].Long(0));
            var a = Actions.Get(tx, A, "a1")!;
            Assert.Equal((0L, false, (string?)null), (a.ObsTick, a.Lost, a.BaselineKey));
            Assert.Empty(ApplyDirty.Next(tx, A, DateTimeOffset.MaxValue, 10));
            tx.Commit();
        }
    }

    // ---- Phase E design v11 ------------------------------------------------------------------------------------------

    // E-a (r75-r77): the first watch stop of a known play consumes its row once; only the owner, while linked, gets evidence.
    [Fact]
    public void AStopConsumesItsPlayOnceAndOnlyItsLinkedOwnerGetsEvidence()
    {
        var db = _f.Open();
        using var tx = db.Begin();
        PlayEvidence.Begin(tx, "user-1", "s1", 100, "m1", T0);
        PlayEvidence.Begin(tx, "user-1", "s1", 200, "m1", T0); // a repeated start keeps the first owner
        Assert.Equal(StopEvidence.NoStart, PlayEvidence.Consume(tx, "user-1", "never-started", 100));
        Assert.Equal(StopEvidence.Ineligible, PlayEvidence.Consume(tx, "user-1", "s1", 200)); // another account's play
        Assert.Equal(StopEvidence.AlreadyConsumed, PlayEvidence.Consume(tx, "user-1", "s1", 100)); // a repeat keeps the first outcome
        PlayEvidence.Begin(tx, "user-1", "s2", 100, "m2", T0);
        Assert.Equal(StopEvidence.Ineligible, PlayEvidence.Consume(tx, "user-1", "s2", null)); // first delivered while unlinked
        Assert.Equal(StopEvidence.AlreadyConsumed, PlayEvidence.Consume(tx, "user-1", "s2", 100));
        PlayEvidence.Begin(tx, "user-1", "s3", 100, "m3", T0);
        Assert.Equal(StopEvidence.Evidence, PlayEvidence.Consume(tx, "user-1", "s3", 100));
        Assert.Equal(new[] { "m3" }, PlayEvidence.After(tx, A, 0));
        Assert.Empty(PlayEvidence.After(tx, new Scope("user-1", 200), 0));
        tx.Commit();
    }

    // E-a (r76): a journal of an earlier build seeds evidence from its plays: a play whose stop was recorded is consumed.
    [Fact]
    public void AVersion5JournalSeedsPlayEvidenceFromItsPlays()
    {
        var db = _f.OpenUnmigrated();
        Schema.Migrate(db, 5);
        using (var tx = db.Begin())
        {
            tx.Execute(@"INSERT INTO plays (id, server_user, account, item_id, session_id, route, state, action_id, generation, multi, created_at, updated_at)
                VALUES ('p1', 'user-1', 100, 'm-done', 's-done', 'History', 'NotAttempted', 'a1', 1, 0, 5, 5),
                       ('p2', 'user-1', 100, 'm-open', 's-open', 'History', 'NotAttempted', NULL, 1, 0, 6, 6)");
            tx.Commit();
        }
        Schema.Migrate(db);
        using (var tx = db.Begin())
        {
            Assert.Equal(StopEvidence.AlreadyConsumed, PlayEvidence.Consume(tx, "user-1", "s-done", 100));
            Assert.Equal(StopEvidence.Evidence, PlayEvidence.Consume(tx, "user-1", "s-open", 100));
            Assert.Equal(new[] { "m-open" }, PlayEvidence.After(tx, A, 0));
            tx.Commit();
        }
    }

    // r72: a waiting title keeps its retry time across restarts and never starves the titles behind it; a new mark wakes it.
    [Fact]
    public void ADeferredTitleWaitsForItsDueTimeAndAMarkWakesIt()
    {
        var db = _f.Open();
        using var tx = db.Begin();
        ApplyDirty.Mark(tx, A, 1, T0);
        ApplyDirty.Mark(tx, A, 2, T0);
        ApplyDirty.Defer(tx, A, 1, T0, T0.AddHours(1));
        Assert.Equal(new long[] { 2 }, ApplyDirty.Next(tx, A, T0, 10).Select(d => d.MediaId));
        Assert.Equal(T0, ApplyDirty.EarliestDue(tx, A, T0)); // title 2 is due: run again now (r79)
        Assert.Equal(new long[] { 1, 2 }, ApplyDirty.Next(tx, A, T0.AddHours(1), 10).Select(d => d.MediaId));
        Assert.True(ApplyDirty.Clear(tx, A, 2, T0));
        Assert.Equal(T0.AddHours(1), ApplyDirty.EarliestDue(tx, A, T0)); // only the waiting one: its retry time
        ApplyDirty.Mark(tx, A, 1, T0.AddMinutes(1)); // an MP change: due now
        ApplyDirty.Defer(tx, A, 1, T0, T0.AddHours(2)); // a pass that read the older mark cannot defer the newer one
        Assert.Contains(ApplyDirty.Next(tx, A, T0.AddMinutes(1), 10), d => d.MediaId == 1);
        Assert.Equal(T0.AddMinutes(1), ApplyDirty.EarliestDue(tx, A, T0.AddMinutes(1)));
        Assert.True(ApplyDirty.Clear(tx, A, 1, T0.AddMinutes(1)));
        Assert.Null(ApplyDirty.EarliestDue(tx, A, T0.AddMinutes(1)));
        tx.Commit();
    }
}
