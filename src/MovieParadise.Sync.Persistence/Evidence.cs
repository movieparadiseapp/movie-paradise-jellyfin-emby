using System;
using System.Collections.Generic;

namespace MovieParadise.Sync.Persistence
{
    /// <summary>What a watch stop did with its play's evidence row (Phase E design v11, E-a).</summary>
    public enum StopEvidence
    {
        /// <summary>No start of this play was observed while linked: no evidence, and nothing is created.</summary>
        NoStart,
        /// <summary>An earlier delivery of this stop already decided: a repeat keeps that outcome.</summary>
        AlreadyConsumed,
        /// <summary>The first delivery, while linked to the play's owner: watch evidence at a new journal tick.</summary>
        Evidence,
        /// <summary>The first delivery while unlinked or linked to another account: consumed, never evidence.</summary>
        Ineligible,
    }

    /// <summary>
    /// Once-per-stop playback evidence (Phase E design v11, r75-r78). A start observed while linked records the play's owner
    /// account (in every linked state, reporting or not); the first watch stop of a known play consumes its row whatever the
    /// link state, and is evidence (a journal tick the unwatch classifier weighs) only when the user is linked to that owner.
    /// A stop seen before any start (Emby can deliver a start after its stop, E3) CLOSES the session instead: a row owned by
    /// no account (<see cref="NoAccount"/>) and already consumed, so neither a late start (no play, no live scrobble: the owner
    /// fence) nor a repeat of the stop can ever make it evidence (r84). Rows survive account changes, so a play begun under one
    /// account stays that account's.
    /// </summary>
    public static class PlayEvidence
    {
        /// <summary>The owner of a session closed by a stop before any start: no account ever has it.</summary>
        public const long NoAccount = 0;

        public static void Begin(ISqlTransaction tx, string serverUser, string sessionId, long account, string itemId, DateTimeOffset now) =>
            tx.Execute(@"INSERT INTO play_evidence (server_user, session_id, account, item_id, started_at) VALUES ($1, $2, $3, $4, $5)
                ON CONFLICT (server_user, session_id) DO NOTHING", serverUser, sessionId, account, itemId, Time.ToMs(now));

        /// <summary>A stop of a session no start was observed for: closed for good (owner none, consumed); false if it had a row.</summary>
        public static bool Close(ISqlTransaction tx, string serverUser, string sessionId, string itemId, DateTimeOffset now) =>
            tx.Execute(@"INSERT INTO play_evidence (server_user, session_id, account, item_id, started_at, evidence_tick) VALUES ($1, $2, $3, $4, $5, 0)
                ON CONFLICT (server_user, session_id) DO NOTHING", serverUser, sessionId, NoAccount, itemId, Time.ToMs(now)) == 1;

        /// <summary>
        /// The watch stop of <paramref name="sessionId"/>: consumes the play's row once. <paramref name="linkedAccount"/> is
        /// the account the user is linked to now (null while unlinked).
        /// </summary>
        public static StopEvidence Consume(ISqlTransaction tx, string serverUser, string sessionId, long? linkedAccount)
        {
            var rows = tx.Query("SELECT account, evidence_tick FROM play_evidence WHERE server_user = $1 AND session_id = $2", serverUser, sessionId);
            if (rows.Count == 0)
            {
                return StopEvidence.NoStart;
            }
            if (!rows[0].IsNull(1))
            {
                return StopEvidence.AlreadyConsumed;
            }
            var eligible = linkedAccount != null && rows[0].Long(0) == linkedAccount;
            tx.Execute("UPDATE play_evidence SET evidence_tick = $3 WHERE server_user = $1 AND session_id = $2 AND evidence_tick IS NULL",
                serverUser, sessionId, eligible ? Ticks.Next(tx) : 0L);
            return eligible ? StopEvidence.Evidence : StopEvidence.Ineligible;
        }

        /// <summary>The account a play started under (the first start observed while linked), whatever the current link; null if none.</summary>
        public static long? OwnerOf(ISqlTransaction tx, string serverUser, string sessionId)
        {
            var rows = tx.Query("SELECT account FROM play_evidence WHERE server_user = $1 AND session_id = $2", serverUser, sessionId);
            return rows.Count == 0 ? (long?)null : rows[0].Long(0);
        }

        /// <summary>The items of the scope's account with stop evidence after <paramref name="afterTick"/>.</summary>
        public static IReadOnlyList<string> After(ISqlTransaction tx, Scope s, long afterTick)
        {
            var list = new List<string>();
            foreach (var r in tx.Query(@"SELECT DISTINCT item_id FROM play_evidence WHERE server_user = $1 AND account = $2 AND evidence_tick > $3
                ORDER BY item_id", s.ServerUser, s.Account, afterTick))
            {
                list.Add(r.Text(0)!);
            }
            return list;
        }
    }
}
