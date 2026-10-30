using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    public enum FeedRunKind
    {
        /// <summary>The replica holds everything published and nothing waits for publication.</summary>
        CaughtUp,
        /// <summary>Not caught up yet: run again at <see cref="FeedRun.NotBefore"/> (pacing, a server wait, a page budget).</summary>
        Wait,
    }

    public sealed class FeedRun
    {
        private FeedRun(FeedRunKind kind, DateTimeOffset notBefore)
        {
            Kind = kind;
            NotBefore = notBefore;
        }

        public FeedRunKind Kind { get; }
        public DateTimeOffset NotBefore { get; }

        internal static FeedRun CaughtUp(DateTimeOffset now) => new FeedRun(FeedRunKind.CaughtUp, now);
        internal static FeedRun Wait(DateTimeOffset notBefore) => new FeedRun(FeedRunKind.Wait, notBefore);
    }

    /// <summary>
    /// Follows the account's change feed into the read-only replica (C4 design v4, step 2), under the server user's
    /// link gate. A replica is bootstrapped once per account (and again after a 410); a traversal takes its tick in
    /// a committed transaction before its first page request (the coverage fence); every page is stored with its
    /// cursor (one transaction) and then folded (another), so a restart finishes stored pages first and never asks
    /// for a page it already has. An unfinished traversal is an obligation: the next run continues it until
    /// <c>caught_up</c>, even through empty pages.
    /// </summary>
    public sealed class FeedFollower
    {
        public const int PageLimit = 100;

        /// <summary>Pages read per run, so one user's bootstrap never holds the gate for long.</summary>
        public const int PagesPerRun = 20;

        private static readonly TimeSpan MalformedWait = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(30);

        private readonly ISqlDatabase _db;
        private readonly Scope _scope;
        private readonly BoundSender _sender;
        private readonly Pacer _pacer;
        private readonly Func<DateTimeOffset> _now;

        public FeedFollower(ISqlDatabase db, Scope scope, BoundSender sender, Pacer pacer, Func<DateTimeOffset>? now = null)
        {
            _db = db;
            _scope = scope;
            _sender = sender;
            _pacer = pacer;
            _now = now ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task<FeedRun> FollowAsync(GateHold hold, LinkBinding link, CancellationToken ct)
        {
            In(tx =>
            {
                var (current, building) = Replica.Generations(tx, _scope);
                if (current == 0 && building == null)
                {
                    Replica.StartBootstrap(tx, _scope);
                }
            });
            FoldStored();
            for (var i = 0; i < PagesPerRun; i++)
            {
                var cursor = In(tx => Feed.State(tx, _scope).ReceivedCursor);
                var cls = cursor == null ? RequestClass.FullRead : RequestClass.Request;
                var notBefore = _pacer.NotBefore(cls);
                if (notBefore > _now())
                {
                    return FeedRun.Wait(notBefore);
                }
                // The tick is committed before the request leaves (an open traversal keeps its own).
                In(tx => Replica.BeginTraversal(tx, _scope));
                var path = "v1/sync/changes?limit=" + PageLimit.ToString(CultureInfo.InvariantCulture)
                    + (cursor == null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
                var answer = await _sender.SendAsync(hold, link, HttpMethod.Get, path, null, null, ct).ConfigureAwait(false);
                _pacer.Observe(cls, answer);
                if (answer.Status == 410)
                {
                    // resync_required: a fresh bootstrap into a new replica; the old one serves until it is complete.
                    In(tx => Replica.StartBootstrap(tx, _scope));
                    continue;
                }
                if (answer.Kind != AnswerKind.Ok)
                {
                    return FeedRun.Wait(_now() + (answer.Headers.RetryAfter ?? DefaultWait));
                }
                var page = FeedPageBody.Read(answer.Body);
                if (page == null)
                {
                    // Not a well-formed page: nothing stored, the same cursor is read again later.
                    return FeedRun.Wait(_now() + MalformedWait);
                }
                var body = answer.Body;
                var seq = In(tx => Feed.Receive(tx, _scope, null, page.NextCursor!, page.CaughtUp, body));
                Fold(seq, page);
                if (page.CaughtUp)
                {
                    return FeedRun.CaughtUp(_now());
                }
            }
            return FeedRun.Wait(_now());
        }

        /// <summary>Folds the pages stored but not folded yet (a restart between the two transactions).</summary>
        private void FoldStored()
        {
            while (true)
            {
                var next = In(tx => Feed.NextUnapplied(tx, _scope));
                if (next == null)
                {
                    return;
                }
                var page = FeedPageBody.Read(next.Body);
                if (page == null)
                {
                    // Stored pages were validated before they were stored; a corrupt one is skipped, never guessed.
                    In(tx => Feed.MarkApplied(tx, _scope, next.Seq));
                    continue;
                }
                Fold(next.Seq, page);
            }
        }

        private void Fold(long seq, FeedPageBody page)
        {
            In(tx =>
            {
                Replica.Fold(tx, _scope, seq, page);
                foreach (var c in page.Items!)
                {
                    if (c.Entity == "title" && c.Op == "upsert" && c.Media?.Type == "show" && c.Media.Ids != null && c.Media.Ids.Mp > 0)
                    {
                        var epoch = StructureEpoch(c.State);
                        if (epoch != null)
                        {
                            Identity.InvalidateUnlessStamp(tx, c.Media.Ids.Mp, epoch);
                        }
                    }
                }
                Feed.MarkApplied(tx, _scope, seq);
            });
        }

        /// <summary>The show's structure epoch as the title's state carries it (its watched state, else an episode rating).</summary>
        internal static string? StructureEpoch(JsonElement state)
        {
            if (state.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (state.TryGetProperty("watched", out var w) && w.ValueKind == JsonValueKind.Object
                && w.TryGetProperty("structure_epoch", out var e) && e.ValueKind == JsonValueKind.Number)
            {
                return e.GetRawText();
            }
            if (state.TryGetProperty("episode_ratings", out var r) && r.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in r.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("structure_epoch", out var re) && re.ValueKind == JsonValueKind.Number)
                    {
                        return re.GetRawText();
                    }
                }
            }
            return null;
        }

        private void In(Action<ISqlTransaction> work)
        {
            using (var tx = _db.Begin())
            {
                work(tx);
                tx.Commit();
            }
        }

        private T In<T>(Func<ISqlTransaction, T> work)
        {
            using (var tx = _db.Begin())
            {
                var v = work(tx);
                tx.Commit();
                return v;
            }
        }
    }
}
