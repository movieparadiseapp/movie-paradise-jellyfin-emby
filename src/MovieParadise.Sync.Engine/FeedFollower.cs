using System;
using System.Collections.Generic;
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
        internal void FoldStored()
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
                var traversal = tx.Query("SELECT traversal_tick FROM feed_pages WHERE server_user = $1 AND account = $2 AND seq = $3",
                    _scope.ServerUser, _scope.Account, seq)[0].Long(0)!.Value;
                // The acks this caught-up page will cover: their titles were held back and are applied again now (r48).
                var woken = page.CaughtUp ? FieldAcks.CoveredBy(tx, _scope, traversal) : (IReadOnlyList<string>)Array.Empty<string>();
                Replica.Fold(tx, _scope, seq, page);
                foreach (var key in woken)
                {
                    if (OutboxRunner.TryParseKey(key, out var title, out _))
                    {
                        ApplyDirty.Mark(tx, _scope, title, _now());
                    }
                }
                if (page.CaughtUp)
                {
                    // Coverage advanced to this traversal (r46): every export acknowledged before it began is checked against
                    // the ASSEMBLED replica, titles absent from this page included (an earlier, pre-ack traversal may have
                    // folded MP's change; this one, even empty, makes it authoritative).
                    foreach (var (key, field, value, ackTick) in TargetExports.Valid(tx, _scope))
                    {
                        if (ackTick < traversal && OutboxRunner.TryParseKey(key, out var title, out var episode)
                            && !string.Equals(Current(tx, title, episode, field), value, StringComparison.Ordinal))
                        {
                            TargetExports.Invalidate(tx, _scope, key, field);
                        }
                    }
                }
                foreach (var c in page.Items!)
                {
                    if (c.Entity == "title" && c.MediaId != null)
                    {
                        InvalidateExports(tx, c, traversal);
                    }
                    if (c.Entity == "title" && c.MediaId != null)
                    {
                        ApplyDirty.Mark(tx, _scope, c.MediaId.Value, _now()); // the server application looks at it (C4b)
                    }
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

        /// <summary>
        /// An export stops counting as "our value coming back" once AUTHORITATIVE MP state shows another value (C4b v6): a
        /// page of a traversal begun after the export's acknowledgement whose state of that field differs. An older page
        /// (begun before the ack) may still show the value from before our write and invalidates nothing.
        /// </summary>
        private void InvalidateExports(ISqlTransaction tx, FeedChange c, long traversalTick)
        {
            foreach (var (key, field, value, ackTick) in TargetExports.OfTitle(tx, _scope, c.MediaId!.Value))
            {
                if (traversalTick <= ackTick)
                {
                    continue;
                }
                string? now = null;
                if (c.Op == "upsert")
                {
                    var view = ReplicaView.Parse(c.State);
                    var parts = key.Split('/');
                    var episode = parts.Length == 2 && parts[1].StartsWith("ep:", StringComparison.Ordinal)
                        ? long.Parse(parts[1].Substring(3), CultureInfo.InvariantCulture) : (long?)null;
                    now = field == ActionKinds.Favorite ? (view.Favorite ? "1" : "0")
                        : (episode == null ? view.Rating : view.EpisodeRating(episode.Value))?.ToString("R", CultureInfo.InvariantCulture);
                }
                if (!string.Equals(now, value, StringComparison.Ordinal))
                {
                    TargetExports.Invalidate(tx, _scope, key, field);
                }
            }
        }

        /// <summary>The replica's current value of a field of a target (the encoding observed_fields and exports use).</summary>
        private string? Current(ISqlTransaction tx, long title, long? episode, string field)
        {
            var view = ReplicaView.Of(Replica.Title(tx, _scope, title));
            return field == ActionKinds.Favorite ? (view.Favorite ? "1" : "0")
                : (episode == null ? view.Rating : view.EpisodeRating(episode.Value))?.ToString("R", CultureInfo.InvariantCulture);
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
