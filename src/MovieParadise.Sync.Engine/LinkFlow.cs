using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>The engine's part of linking a server user (the hosts' link pages call it).</summary>
    public static class LinkFlow
    {
        /// <summary>
        /// Before a link to ANOTHER account (C4b v7, section 5): the old account's pending applications are resolved by
        /// reading each item back. A save that happened (the expected value is there) becomes the item's observation,
        /// NonExportable, so the old projection is never later taken for an edit of the new account; one that never reached
        /// the host leaves nothing. Then they are deleted: they are never matched across accounts. Call it under the user's
        /// link gate, right before LinkTransition.Apply.
        /// </summary>
        public static async Task ResolveOldApplicationsAsync(IMediaServerHost host, ISqlDatabase db, string serverUser, DateTimeOffset now, CancellationToken ct)
        {
            ConnectionRecord? conn;
            using (var tx = db.Begin())
            {
                conn = SqlConnectionStore.Load(tx, serverUser);
                tx.Commit();
            }
            if (conn == null)
            {
                return;
            }
            var scope = new Scope(serverUser, conn.Account);
            System.Collections.Generic.IReadOnlyList<PendingApplications.Pending> pending;
            var before = new System.Collections.Generic.Dictionary<Guid, long>();
            using (var tx = db.Begin())
            {
                pending = PendingApplications.Older(tx, scope, DateTimeOffset.MaxValue);
                foreach (var p in pending)
                {
                    before[p.Id] = ObservedFields.TickOf(tx, serverUser, p.ItemId, p.Field); // the observation the read-back may replace
                }
                tx.Commit();
            }
            // Read each item back with no transaction open (the host's read; the gate is held, so nothing else writes this
            // user's journal meanwhile), then resolve them all in one transaction.
            var current = new System.Collections.Generic.Dictionary<Guid, string?>();
            foreach (var p in pending)
            {
                var d = (await host.ItemAsync(serverUser, p.ItemId, ct).ConfigureAwait(false))?.UserData;
                current[p.Id] = d == null ? null : p.Field switch
                {
                    "favorite" => d.IsFavorite ? "1" : "0",
                    "rating" => d.Rating?.ToString("R", CultureInfo.InvariantCulture),
                    "played" => d.Played ? "1" : "0",
                    _ => null,
                };
            }
            using (var tx = db.Begin())
            {
                foreach (var p in pending)
                {
                    // Recorded only if nothing was observed meanwhile (r48: intake does not take the link gate; a newer
                    // observation, the person's, is never replaced by the read-back).
                    if (current[p.Id] != null && current[p.Id] == p.Expected && ObservedFields.TickOf(tx, serverUser, p.ItemId, p.Field) == before[p.Id])
                    {
                        ObservedFields.Put(tx, serverUser, p.ItemId, p.Field, current[p.Id], PlayedProvenance.NonExportable, now);
                    }
                    PendingApplications.Remove(tx, p.Id);
                }
                tx.Commit();
            }
        }
    }
}
