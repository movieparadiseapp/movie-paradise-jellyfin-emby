using System.Text;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Persistence;
using MovieParadise.Sync.TestSupport;
using Xunit;

namespace MovieParadise.Sync.Persistence.Tests;

public class ReplicaTests : IDisposable
{
    private static readonly Scope A = new("u1", 77);
    private readonly JournalFixture _f = new();

    public void Dispose() => _f.Dispose();

    private static string Title(long mediaId, string type, long tmdb, string state, long seq = 1, long? tvdb = null) =>
        $"{{\"seq\":{seq},\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":{mediaId},\"media\":{{\"type\":\"{type}\",\"title\":\"t\",\"ids\":{{\"mp\":{mediaId},\"tmdb\":{tmdb},\"imdb\":null,\"tvdb\":{(tvdb?.ToString() ?? "null")}}}}},\"state\":{state}}}";

    private static string Delete(long mediaId, long seq) =>
        $"{{\"seq\":{seq},\"entity\":\"title\",\"op\":\"delete\",\"media_id\":{mediaId},\"state\":null}}";

    private static byte[] Page(bool caughtUp, params string[] items) =>
        Encoding.UTF8.GetBytes($"{{\"items\":[{string.Join(",", items)}],\"next_cursor\":\"c\",\"caught_up\":{(caughtUp ? "true" : "false")},\"as_of\":\"2026-10-30T12:00:00Z\"}}");

    /// <summary>One page through the journal's two checkpoints: stored with its cursor, then folded and marked applied.</summary>
    private static void ReceiveAndFold(ISqlDatabase db, Scope s, byte[] body)
    {
        var page = FeedPageBody.Read(body)!;
        long seq;
        using (var tx = db.Begin())
        {
            seq = Feed.Receive(tx, s, "e1", page.NextCursor!, page.CaughtUp, body);
            tx.Commit();
        }
        using (var tx = db.Begin())
        {
            Replica.Fold(tx, s, seq, page);
            Feed.MarkApplied(tx, s, seq);
            tx.Commit();
        }
    }

    private static T In<T>(ISqlDatabase db, Func<ISqlTransaction, T> f)
    {
        using var tx = db.Begin();
        var v = f(tx);
        tx.Commit();
        return v;
    }

    [Fact]
    public void MalformedPagesAreRefusedAndUnknownEntitiesIgnored()
    {
        Assert.Null(FeedPageBody.Read(Encoding.UTF8.GetBytes("{nope")));
        Assert.Null(FeedPageBody.Read(Encoding.UTF8.GetBytes("{\"items\":[],\"caught_up\":true}"))); // no cursor
        Assert.Null(FeedPageBody.Read(Page(true, "{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"state\":{}}"))); // no media id
        Assert.Null(FeedPageBody.Read(Page(true, "{\"seq\":1,\"entity\":\"title\",\"op\":\"upsert\",\"media_id\":5,\"state\":null}")));
        Assert.Null(FeedPageBody.Read(Page(true, "{\"seq\":1,\"entity\":\"title\",\"op\":\"replace\",\"media_id\":5,\"state\":{}}")));
        Assert.NotNull(FeedPageBody.Read(Page(true, "{\"seq\":1,\"entity\":\"tag\",\"op\":\"upsert\",\"state\":{}}")));
    }

    [Fact]
    public void NothingIsReadableUntilTheBootstrapEndsCaughtUp()
    {
        var db = _f.Open();
        In(db, tx => Replica.StartBootstrap(tx, A));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(false, Title(5, "movie", 550, "{\"library\":null}")));
        Assert.Null(In(db, tx => Replica.Title(tx, A, 5)));
        Assert.Empty(In(db, tx => Replica.TitlesBy(tx, A, "tmdb", "550", "movie")));
        ReceiveAndFold(db, A, Page(true, Title(6, "show", 1399, "{\"on_watchlist\":true}", 2, 121361)));
        Assert.Equal("movie", In(db, tx => Replica.Title(tx, A, 5))!.MediaType);
        Assert.Equal(new long[] { 6 }, In(db, tx => Replica.TitlesBy(tx, A, "tvdb", "121361", "show")));
        Assert.Empty(In(db, tx => Replica.TitlesBy(tx, A, "tvdb", "121361", "movie")));
        Assert.Equal(new long[] { 6 }, In(db, tx => Replica.TitlesBy(tx, A, "mp", "6", "show")));
    }

    [Fact]
    public void LaterChangesReplaceAndDeletesRemoveTitleAndIds()
    {
        var db = _f.Open();
        In(db, tx => Replica.StartBootstrap(tx, A));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(true, Title(5, "movie", 550, "{\"v\":1}")));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(true, Title(5, "movie", 551, "{\"v\":2}", 3)));
        var t = In(db, tx => Replica.Title(tx, A, 5))!;
        Assert.Equal(("{\"v\":2}", 3L), (Encoding.UTF8.GetString(t.State), t.Seq));
        Assert.Empty(In(db, tx => Replica.TitlesBy(tx, A, "tmdb", "550", "movie")));
        Assert.Equal(new long[] { 5 }, In(db, tx => Replica.TitlesBy(tx, A, "tmdb", "551", "movie")));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(true, Delete(5, 4)));
        Assert.Null(In(db, tx => Replica.Title(tx, A, 5)));
        Assert.Empty(In(db, tx => Replica.TitlesBy(tx, A, "tmdb", "551", "movie")));
    }

    [Fact]
    public void ARebuildServesTheOldReplicaUntilTheNewOneIsComplete()
    {
        var db = _f.Open();
        In(db, tx => Replica.StartBootstrap(tx, A));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(true, Title(5, "movie", 550, "{\"old\":true}"), Title(7, "movie", 700, "{}", 2)));
        // A 410: a stored but unfolded page of the old cursor is dropped with it.
        In(db, tx => Feed.Receive(tx, A, "e1", "c-old", false, Page(false, Title(9, "movie", 900, "{}", 3))));
        In(db, tx => Replica.StartBootstrap(tx, A));
        Assert.Null(In(db, tx => Feed.NextUnapplied(tx, A)));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(false, Title(5, "movie", 550, "{\"new\":true}")));
        Assert.Equal("{\"old\":true}", Encoding.UTF8.GetString(In(db, tx => Replica.Title(tx, A, 5))!.State));
        Assert.NotNull(In(db, tx => Replica.Title(tx, A, 7)));
        ReceiveAndFold(db, A, Page(true));
        Assert.Equal("{\"new\":true}", Encoding.UTF8.GetString(In(db, tx => Replica.Title(tx, A, 5))!.State));
        Assert.Null(In(db, tx => Replica.Title(tx, A, 7))); // gone from the new bootstrap = gone
        Assert.Empty(In(db, tx => Replica.TitlesBy(tx, A, "tmdb", "700", "movie")));
        Assert.Equal(1L, In(db, tx => tx.Query("SELECT COUNT(DISTINCT replica) FROM title_state")[0].Long(0)));
    }

    // r31 #3: an acknowledged write is covered only by a traversal that STARTED after it and ended caught up.
    [Fact]
    public void TheCoverageFenceOrdersAcknowledgementsAgainstTraversals()
    {
        var db = _f.Open();
        In(db, tx => Replica.StartBootstrap(tx, A));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(true, Title(5, "movie", 550, "{\"rating\":7}")));

        var early = In(db, tx => Replica.BeginTraversal(tx, A)); // its first request went out before the ack
        In(db, tx => FieldAcks.Record(tx, A, "mp:5", "rating", "8"));
        Assert.Equal(early, In(db, tx => Replica.BeginTraversal(tx, A))); // still open: no new tick
        ReceiveAndFold(db, A, Page(true, Title(5, "movie", 550, "{\"rating\":7}", 2)));
        Assert.Equal((true, "8"), In(db, tx => FieldAcks.Get(tx, A, "mp:5", "rating")));

        // A restart keeps both the ack and the fence.
        db = _f.Open();
        Assert.Equal((true, "8"), In(db, tx => FieldAcks.Get(tx, A, "mp:5", "rating")));

        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(false)); // not caught up yet: nothing covered
        Assert.Equal((true, "8"), In(db, tx => FieldAcks.Get(tx, A, "mp:5", "rating")));
        ReceiveAndFold(db, A, Page(true, Title(5, "movie", 550, "{\"rating\":8}", 3)));
        Assert.Equal((false, (string?)null), In(db, tx => FieldAcks.Get(tx, A, "mp:5", "rating")));

        // A newer ack after the fence stays until the next traversal covers it.
        In(db, tx => FieldAcks.Record(tx, A, "mp:5", "rating", "9"));
        Assert.Equal((true, "9"), In(db, tx => FieldAcks.Get(tx, A, "mp:5", "rating")));
    }

    [Fact]
    public void AnotherAccountDropsTheReplicaAndItsAcks()
    {
        var db = _f.Open();
        In(db, tx => LinkTransition.Apply(tx, "u1", new ConnectionRecord { State = ConnectionState.Linked, Account = 77 }, DateTimeOffset.UnixEpoch));
        In(db, tx => Replica.StartBootstrap(tx, A));
        In(db, tx => Replica.BeginTraversal(tx, A));
        ReceiveAndFold(db, A, Page(true, Title(5, "movie", 550, "{}")));
        In(db, tx => FieldAcks.Record(tx, A, "mp:5", "rating", "8"));
        In(db, tx => LinkTransition.Apply(tx, "u1", new ConnectionRecord { State = ConnectionState.Linked, Account = 78 }, DateTimeOffset.UnixEpoch));
        foreach (var table in new[] { "title_state", "title_ids", "field_acks", "feed_state" })
        {
            Assert.Equal(0L, In(db, tx => tx.Query("SELECT COUNT(*) FROM " + table + " WHERE account = 77")[0].Long(0)));
        }
    }
}
