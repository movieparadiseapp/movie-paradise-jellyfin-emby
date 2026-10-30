using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>
    /// What a host may turn on (J1a #1): each server's 7.0.0 scope. A stored setting outside it is clamped on every read,
    /// so a host can never run what its scope excludes.
    /// </summary>
    public sealed class HostProfile
    {
        /// <summary>Resume points to the server (P-4, revised by Phase E v6: off on both servers in 7.0.0).</summary>
        public bool AllowResumeToServer { get; set; }

        /// <summary>Ratings to the server at all (Emby: off until the owner decides P-12, whatever is stored).</summary>
        public bool AllowRatingsToServer { get; set; } = true;

        /// <summary>The plugin-owned To Watch playlist (Emby only).</summary>
        public bool AllowToWatch { get; set; }

        /// <summary>Ratings to the server by default (Jellyfin numeric; Emby off until P-12).</summary>
        public bool RatingsToServerDefault { get; set; }

        public static HostProfile Jellyfin => new HostProfile { RatingsToServerDefault = true };

        /// <summary>
        /// Emby (Phase E design v11): resume out off, because a position written to one item lands on every item Emby keeps on
        /// the same user-data record (P-4 revised); ratings out off until P-12.
        /// </summary>
        public static HostProfile Emby => new HostProfile { AllowToWatch = true, AllowRatingsToServer = false };
    }

    /// <summary>A server user's switches (J1a #1), stored in the journal as JSON.</summary>
    public sealed class UserSettings
    {
        /// <summary>Off = paused: no pass runs (nothing sent, nothing applied); intake keeps journaling; all of it is revalidated on resume.</summary>
        [JsonPropertyName("sync_enabled")] public bool SyncEnabled { get; set; } = true;

        /// <summary>Off = incoming only: intake observes and never journals exportable work; nothing is planned or sent; live scrobbles are dropped.</summary>
        [JsonPropertyName("server_to_mp")] public bool ServerToMp { get; set; } = true;

        [JsonPropertyName("mp_to_server")] public bool MpToServer { get; set; } = true;

        [JsonPropertyName("ratings_to_server")] public bool? RatingsToServer { get; set; }

        /// <summary>P-2's opt-in: an unplayed here also removes the watch in Movie Paradise.</summary>
        [JsonPropertyName("unwatch_to_mp")] public bool UnwatchToMp { get; set; }

        [JsonPropertyName("resume_to_server")] public bool ResumeToServer { get; set; }

        [JsonPropertyName("to_watch")] public bool ToWatch { get; set; }

        /// <summary>The settings within the host's scope (defaults filled in).</summary>
        public UserSettings Clamp(HostProfile profile) => new UserSettings
        {
            SyncEnabled = SyncEnabled, ServerToMp = ServerToMp, MpToServer = MpToServer,
            RatingsToServer = (RatingsToServer ?? profile.RatingsToServerDefault) && profile.AllowRatingsToServer, UnwatchToMp = UnwatchToMp,
            ResumeToServer = ResumeToServer && profile.AllowResumeToServer, ToWatch = ToWatch && profile.AllowToWatch,
        };

        public SyncSwitches Outbound() => new SyncSwitches { UnwatchToMp = UnwatchToMp, MpToServer = MpToServer, ServerToMp = ServerToMp };

        public ApplySwitches Apply() => new ApplySwitches
        {
            MpToServer = MpToServer, RatingsToServer = RatingsToServer ?? false, ResumeToServer = ResumeToServer, ToWatch = ToWatch,
        };

        /// <summary>The user's stored settings, clamped to the profile (defaults when none are stored or they cannot be read).</summary>
        public static UserSettings Read(ISqlTransaction tx, string serverUser, HostProfile profile)
        {
            var json = UserSettingsRows.Get(tx, serverUser);
            UserSettings? stored = null;
            if (json != null)
            {
                try
                {
                    stored = JsonSerializer.Deserialize<UserSettings>(json);
                }
                catch (JsonException)
                {
                    stored = null;
                }
            }
            return (stored ?? new UserSettings()).Clamp(profile);
        }

        /// <summary>Stores the user's settings under the user's link gate, so a pass never runs on half-written settings.</summary>
        public static async Task SaveAsync(ISqlDatabase db, LinkGate gate, string serverUser, UserSettings settings, HostProfile profile, DateTimeOffset now,
            CancellationToken ct)
        {
            using (await gate.EnterAsync(serverUser, ct).ConfigureAwait(false))
            {
                using (var tx = db.Begin())
                {
                    UserSettingsRows.Put(tx, serverUser, JsonSerializer.Serialize(settings.Clamp(profile)), now);
                    tx.Commit();
                }
            }
        }
    }
}
