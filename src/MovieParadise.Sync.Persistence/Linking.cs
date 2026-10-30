using System;
using System.Collections.Generic;
using MovieParadise.Sync.Api;

namespace MovieParadise.Sync.Persistence
{
    /// <summary>One link attempt (J1b #2): its phase and, once approved, the credentials it carries (never in configuration or logs).</summary>
    public sealed class LinkAttemptRecord
    {
        public string Id { get; set; } = "";
        public string ServerUser { get; set; } = "";
        public string Phase { get; set; } = "";
        public long? Account { get; set; }
        public long? Family { get; set; }
        public string? AccessToken { get; set; }
        public DateTimeOffset? AccessExpiresAt { get; set; }
        public string? RefreshToken { get; set; }
        public string? Scope { get; set; }
        public string? Username { get; set; }
        public string? Failure { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        public bool HoldsTokens => !string.IsNullOrEmpty(AccessToken) || !string.IsNullOrEmpty(RefreshToken);
    }

    /// <summary>
    /// Durable link attempts (J1b #2), at most one live per server user. Phases: polling (the device code lives in memory),
    /// approved (tokens and the account persisted), claimed (the integration claim answered 2xx), done (published into the
    /// connection, in the same transaction); failed, cancelled (replaced or unlinked), revoked (its tokens handed to a release
    /// obligation). Every transition is conditional on the stored phase.
    /// </summary>
    public static class LinkAttempts
    {
        public const string Polling = "polling";
        public const string Approved = "approved";
        public const string Claimed = "claimed";
        public const string Done = "done";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
        public const string Revoked = "revoked";

        /// <summary>Starts a new attempt for the user, cancelling any older live one (its late poll revokes instead of publishing).</summary>
        public static string Begin(ISqlTransaction tx, string serverUser, DateTimeOffset now)
        {
            CancelLive(tx, serverUser, now);
            var id = Guid.NewGuid().ToString("N");
            tx.Execute("INSERT INTO link_attempts (id, server_user, phase, created_at, updated_at) VALUES ($1, $2, $3, $4, $4)",
                id, serverUser, Polling, Time.ToMs(now));
            return id;
        }

        /// <summary>Cancels the user's live attempts (a new start, or an unlink). Returns how many.</summary>
        public static int CancelLive(ISqlTransaction tx, string serverUser, DateTimeOffset now) =>
            tx.Execute("UPDATE link_attempts SET phase = $2, updated_at = $3 WHERE server_user = $1 AND phase IN ($4, $5, $6)",
                serverUser, Cancelled, Time.ToMs(now), Polling, Approved, Claimed);

        public static LinkAttemptRecord? Get(ISqlTransaction tx, string id)
        {
            var rows = tx.Query(Select + " WHERE id = $1", id);
            return rows.Count == 0 ? null : Read(rows[0]);
        }

        /// <summary>The user's newest attempt (for the status page).</summary>
        public static LinkAttemptRecord? Latest(ISqlTransaction tx, string serverUser)
        {
            var rows = tx.Query(Select + " WHERE server_user = $1 ORDER BY created_at DESC, rowid DESC LIMIT 1", serverUser);
            return rows.Count == 0 ? null : Read(rows[0]);
        }

        /// <summary>Attempts a restart must finish: approved or claimed, or cancelled/failed still holding tokens.</summary>
        public static IReadOnlyList<LinkAttemptRecord> Unfinished(ISqlTransaction tx, string serverUser)
        {
            var list = new List<LinkAttemptRecord>();
            foreach (var r in tx.Query(Select + @" WHERE server_user = $1 AND (phase IN ($2, $3, $4)
                OR (phase IN ($5, $6) AND (COALESCE(access_token, '') <> '' OR COALESCE(refresh_token, '') <> ''))) ORDER BY created_at, rowid",
                serverUser, Polling, Approved, Claimed, Cancelled, Failed))
            {
                list.Add(Read(r));
            }
            return list;
        }

        /// <summary>polling -> approved, with the credentials and the account they belong to.</summary>
        public static bool Approve(ISqlTransaction tx, string id, ConnectionRecord creds, DateTimeOffset now) =>
            tx.Execute(@"UPDATE link_attempts SET phase = $3, account = $4, family = $5, access_token = $6, access_expires = $7, refresh_token = $8,
                scope = $9, username = $10, updated_at = $11 WHERE id = $1 AND phase = $2",
                id, Polling, Approved, creds.Account, creds.Family, creds.AccessToken, Time.ToMs(creds.AccessExpiresAt), creds.RefreshToken,
                creds.Scope, creds.Username, Time.ToMs(now)) == 1;

        /// <summary>A conditional phase move (claimed, done): false when the attempt is no longer in <paramref name="from"/>.</summary>
        public static bool Move(ISqlTransaction tx, string id, string from, string to, DateTimeOffset now) =>
            tx.Execute("UPDATE link_attempts SET phase = $3, updated_at = $4 WHERE id = $1 AND phase = $2", id, from, to, Time.ToMs(now)) == 1;

        /// <summary>Ends a live attempt as failed (the reason shown on the status page).</summary>
        public static bool Fail(ISqlTransaction tx, string id, string reason, DateTimeOffset now) =>
            tx.Execute("UPDATE link_attempts SET phase = $2, failure = $3, updated_at = $4 WHERE id = $1 AND phase IN ($5, $6, $7)",
                id, Failed, reason, Time.ToMs(now), Polling, Approved, Claimed) == 1;

        /// <summary>The attempt's tokens are handed to a release obligation: wiped here, phase revoked.</summary>
        public static void ToRevoked(ISqlTransaction tx, string id, DateTimeOffset now) =>
            tx.Execute("UPDATE link_attempts SET phase = CASE WHEN phase = $3 THEN phase ELSE $2 END, access_token = NULL, refresh_token = NULL, updated_at = $4 WHERE id = $1",
                id, Revoked, Failed, Time.ToMs(now));

        /// <summary>The live attempt of the user, if any (the one a late answer must still be to publish).</summary>
        public static bool IsCurrentLive(ISqlTransaction tx, string serverUser, string id) =>
            tx.Query("SELECT 1 FROM link_attempts WHERE id = $1 AND server_user = $2 AND phase IN ($3, $4, $5)",
                id, serverUser, Polling, Approved, Claimed).Count == 1;

        public static ConnectionRecord Credentials(LinkAttemptRecord a) => new ConnectionRecord
        {
            State = ConnectionState.Linked, Account = a.Account ?? 0, Family = a.Family ?? 0, AccessToken = a.AccessToken ?? "",
            AccessExpiresAt = a.AccessExpiresAt ?? DateTimeOffset.MinValue, RefreshToken = a.RefreshToken ?? "", Scope = a.Scope ?? "",
            Username = a.Username ?? "",
        };

        private const string Select = "SELECT id, server_user, phase, account, family, access_token, access_expires, refresh_token, scope, username, failure, created_at FROM link_attempts";

        private static LinkAttemptRecord Read(SqlRow r) => new LinkAttemptRecord
        {
            Id = r.Text(0)!, ServerUser = r.Text(1)!, Phase = r.Text(2)!, Account = r.Long(3), Family = r.Long(4), AccessToken = r.Text(5),
            AccessExpiresAt = r.Long(6) == null ? (DateTimeOffset?)null : Time.FromMs(r.Long(6)!.Value), RefreshToken = r.Text(7), Scope = r.Text(8),
            Username = r.Text(9), Failure = r.Text(10), CreatedAt = Time.FromMs(r.Long(11)!.Value),
        };
    }

    /// <summary>One family's credentials kept until its claim is released and its refresh token revoked (J1b #3).</summary>
    public sealed class ReleaseObligation
    {
        public string Id { get; set; } = "";
        public string ServerUser { get; set; } = "";
        public long? Family { get; set; }
        public string? AccessToken { get; set; }
        public string? RefreshToken { get; set; }
        public string Reason { get; set; } = "";
        public bool ClaimReleased { get; set; }
        public int Attempts { get; set; }
        public DateTimeOffset NextAt { get; set; }
    }

    /// <summary>
    /// Release obligations (J1b #3): created in the transaction that replaces or unlinks a connection, or that ends an attempt
    /// holding tokens, so the credentials are never lost; kept until DELETE /v1/integrations/media-server and /oauth/revoke
    /// are both confirmed.
    /// </summary>
    public static class ReleaseObligations
    {
        public static void Add(ISqlTransaction tx, string serverUser, long? family, string? accessToken, string? refreshToken, string reason, DateTimeOffset now)
        {
            if (string.IsNullOrEmpty(accessToken) && string.IsNullOrEmpty(refreshToken))
            {
                return; // nothing to release with
            }
            tx.Execute(@"INSERT INTO release_obligations (id, server_user, family, access_token, refresh_token, reason, next_at, created_at)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $7)", Guid.NewGuid().ToString("N"), serverUser, family, accessToken, refreshToken, reason, Time.ToMs(now));
        }

        /// <summary>A connection's credentials (it is being replaced or unlinked), when it still holds any.</summary>
        public static void AddFor(ISqlTransaction tx, string serverUser, ConnectionRecord prev, string reason, DateTimeOffset now) =>
            Add(tx, serverUser, prev.Family, prev.AccessToken, prev.RefreshToken, reason, now);

        public static IReadOnlyList<ReleaseObligation> Of(ISqlTransaction tx, string serverUser)
        {
            var list = new List<ReleaseObligation>();
            foreach (var r in tx.Query(@"SELECT id, server_user, family, access_token, refresh_token, reason, claim_released, attempts, next_at
                FROM release_obligations WHERE server_user = $1 ORDER BY created_at, rowid", serverUser))
            {
                list.Add(new ReleaseObligation
                {
                    Id = r.Text(0)!, ServerUser = r.Text(1)!, Family = r.Long(2), AccessToken = r.Text(3), RefreshToken = r.Text(4), Reason = r.Text(5)!,
                    ClaimReleased = r.Long(6) == 1, Attempts = (int)r.Long(7)!.Value, NextAt = Time.FromMs(r.Long(8)!.Value),
                });
            }
            return list;
        }

        public static void MarkClaimReleased(ISqlTransaction tx, string id) =>
            tx.Execute("UPDATE release_obligations SET claim_released = 1 WHERE id = $1", id);

        public static void Retry(ISqlTransaction tx, string id, DateTimeOffset nextAt) =>
            tx.Execute("UPDATE release_obligations SET attempts = attempts + 1, next_at = $2 WHERE id = $1", id, Time.ToMs(nextAt));

        public static void Complete(ISqlTransaction tx, string id) => tx.Execute("DELETE FROM release_obligations WHERE id = $1", id);
    }

    /// <summary>Who the runtime must look after at startup (J1b #1, r54 #4).</summary>
    public static class RuntimeOwners
    {
        /// <summary>Server users with a stored connection (any state): the users whose events are journaled for an account.</summary>
        public static IReadOnlyList<string> Connected(ISqlTransaction tx)
        {
            var list = new List<string>();
            foreach (var r in tx.Query("SELECT server_user FROM connections ORDER BY server_user"))
            {
                list.Add(r.Text(0)!);
            }
            return list;
        }

        /// <summary>Server users with a stored connection, an unfinished link attempt, or a release obligation.</summary>
        public static IReadOnlyList<string> All(ISqlTransaction tx)
        {
            var list = new List<string>();
            foreach (var r in tx.Query(@"SELECT server_user FROM connections
                UNION SELECT server_user FROM link_attempts WHERE phase IN ($1, $2, $3) OR COALESCE(access_token, '') <> '' OR COALESCE(refresh_token, '') <> ''
                UNION SELECT server_user FROM release_obligations ORDER BY 1", LinkAttempts.Polling, LinkAttempts.Approved, LinkAttempts.Claimed))
            {
                list.Add(r.Text(0)!);
            }
            return list;
        }
    }
}
