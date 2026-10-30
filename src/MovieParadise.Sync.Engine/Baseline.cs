using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>
    /// The link-time baseline (P-3): the server user's items as they are when sync starts. Every played item is
    /// classified Baseline (never sent automatically: its origin is unknowable), and every field's current value is
    /// observed, so the first change after the link is a change. Idempotent (observations already made win), one
    /// transaction per page; the pass is marked complete at its end.
    /// </summary>
    public static class BaselinePass
    {
        internal static readonly IReadOnlyCollection<ServerItemKind> Kinds = new[] { ServerItemKind.Movie, ServerItemKind.Episode, ServerItemKind.Series };

        /// <summary>Full enumerations at most (J1a #5): a pass that finds nothing unseen ends it.</summary>
        public const int MaxPasses = 3;

        /// <summary>
        /// Enumerates the user's items until a whole pass finds no item it had not seen (a library change during an offset
        /// enumeration can skip one: the next pass catches it), at most <see cref="MaxPasses"/>, then marks the baseline done.
        /// Resumable by repetition: observations already made win.
        /// </summary>
        public static async Task RunAsync(IMediaServerHost host, ISqlDatabase db, string serverUser, Func<DateTimeOffset> now, CancellationToken ct)
        {
            for (var pass = 1; pass <= MaxPasses; pass++)
            {
                var unseen = 0;
                string? token = null;
                do
                {
                    var page = await host.ItemsAsync(serverUser, Kinds, token, ct).ConfigureAwait(false);
                    using (var tx = db.Begin())
                    {
                        foreach (var item in page.Items)
                        {
                            var at = now();
                            ServerItems.Put(tx, Intake.Record(item), at);
                            if (Observe(tx, serverUser, item, at))
                            {
                                unseen++;
                            }
                        }
                        tx.Commit();
                    }
                    token = page.Next;
                }
                while (token != null);
                if (unseen == 0 || pass == MaxPasses)
                {
                    break;
                }
            }
            using (var tx = db.Begin())
            {
                BaselineState.MarkDone(tx, serverUser, now());
                tx.Commit();
            }
        }

        /// <summary>
        /// Observes an item's fields as they are, classified Baseline (never sent automatically): at the link, and for an item
        /// the daily discovery finds that no event reported (r49). Observations already made win.
        /// </summary>
        internal static bool Observe(ISqlTransaction tx, string serverUser, ServerItemView item, DateTimeOffset at)
        {
            var d = item.UserData;
            if (d == null)
            {
                return false;
            }
            if (d.Played && !ObservedFields.Get(tx, serverUser, item.ItemId, "played").Seen)
            {
                ItemClassification.RecordIfAbsent(tx, serverUser, item.ItemId, PlayedProvenance.Baseline, at);
            }
            var unseen = ObservedFields.PutIfAbsent(tx, serverUser, item.ItemId, "played", d.Played ? "1" : "0", PlayedProvenance.Baseline, at);
            unseen |= ObservedFields.PutIfAbsent(tx, serverUser, item.ItemId, "favorite", d.IsFavorite ? "1" : "0", PlayedProvenance.Baseline, at);
            unseen |= ObservedFields.PutIfAbsent(tx, serverUser, item.ItemId, "rating", d.Rating?.ToString("R", CultureInfo.InvariantCulture), PlayedProvenance.Baseline, at);
            unseen |= ObservedFields.PutIfAbsent(tx, serverUser, item.ItemId, "likes", d.Likes == null ? null : d.Likes.Value ? "1" : "0", PlayedProvenance.Baseline, at);
            ObservedFields.PutIfAbsent(tx, serverUser, item.ItemId, "last_played",
                d.LastPlayedDate?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture), PlayedProvenance.Baseline, at);
            return unseen;
        }

        /// <summary>
        /// The person's "Bring my earlier watches from this server" (P-3): every Baseline item becomes BroughtIn and is
        /// sent ONCE, as one play dated its last played date (undated when the server has none), never as PlayCount
        /// plays. One transaction; returns how many were brought in.
        /// </summary>
        public static int BringEarlierWatches(ISqlDatabase db, Scope scope, DateTimeOffset now)
        {
            using (var tx = db.Begin())
            {
                var items = new List<string>();
                foreach (var r in tx.Query("SELECT item_id FROM item_classification WHERE server_user = $1 AND class = $2 ORDER BY item_id",
                    scope.ServerUser, PlayedProvenance.Baseline.ToString()))
                {
                    items.Add(r.Text(0)!);
                }
                ItemClassification.PromoteBaseline(tx, scope.ServerUser, now);
                var n = 0;
                foreach (var itemId in items)
                {
                    var item = ServerItems.Get(tx, itemId);
                    if (item == null || item.Kind == "series")
                    {
                        continue; // a show's watches come per episode
                    }
                    if (item.Kind == "episode" && item.Number != null && item.NumberEnd != null && item.NumberEnd > item.Number)
                    {
                        continue; // a multi-episode file never sends anything (E-c): one item cannot say which episodes were seen
                    }
                    var last = ObservedFields.Get(tx, scope.ServerUser, itemId, "last_played").Value;
                    var payload = new Dictionary<string, object?>
                    {
                        ["v"] = 1,
                        ["type"] = item.Kind,
                        ["ids"] = Intake.IdsOf(item.Ids),
                        ["series"] = item.Kind == "episode" ? Intake.IdsOf(item.SeriesIds) : null,
                        ["reason"] = "BringEarlierWatches",
                        ["at"] = last,
                    };
                    Actions.Record(tx, scope, ActionKinds.Played, itemId, now, JsonSerializer.Serialize(payload), PlayedProvenance.BroughtIn, now, watch: true);
                    n++;
                }
                tx.Commit();
                return n;
            }
        }
    }
}
