namespace MovieParadise.Sync.Core
{
    /// <summary>Where a server-side played state came from (P-3). Durable: it survives disable/re-enable, relinks and Trakt changes.</summary>
    public enum PlayedProvenance
    {
        /// <summary>Played when the user linked: origin unknowable; never sent automatically.</summary>
        Baseline,
        /// <summary>A play the plugin observed (playback events): exportable, one play.</summary>
        Observed,
        /// <summary>An explicit user action saved after the link whose save reason is not Import: exportable.</summary>
        Explicit,
        /// <summary>Saved with reason Import, by Movie Paradise's own projection, or while P-6 blocked: never exported.</summary>
        NonExportable,
        /// <summary>Promoted by the person's "Bring my earlier watches from this server" action: sent once, as one play.</summary>
        BroughtIn,
    }

    /// <summary>Why the server saved a user-data change (both hosts report one).</summary>
    public enum SaveReason
    {
        PlaybackStart,
        PlaybackProgress,
        PlaybackFinished,
        TogglePlayed,
        UpdateUserRating,
        UpdateUserData,
        Import,
        Other,
    }

    /// <summary>The P-3 rules: played state IN never fabricates history and never exports state whose origin is unknown.</summary>
    public static class ProvenanceRules
    {
        /// <summary>Classifies a played state seen for the first time.</summary>
        /// <param name="atLink">The item was already played when the user linked (the baseline pass).</param>
        /// <param name="reason">The save reason of the change (ignored for the baseline).</param>
        /// <param name="matchesOwnProjection">The change is Movie Paradise's own projection coming back (a pending intent).</param>
        /// <param name="traktBlocked">P-6 blocked this user when the change was saved.</param>
        public static PlayedProvenance Classify(bool atLink, SaveReason reason, bool matchesOwnProjection, bool traktBlocked)
        {
            if (atLink)
            {
                return PlayedProvenance.Baseline;
            }
            if (matchesOwnProjection || traktBlocked || reason == SaveReason.Import || reason == SaveReason.Other)
            {
                return PlayedProvenance.NonExportable;
            }
            if (reason == SaveReason.PlaybackFinished || reason == SaveReason.PlaybackStart || reason == SaveReason.PlaybackProgress)
            {
                // Playback saves are evidence only: the play itself is reported from the playback events.
                return PlayedProvenance.Observed;
            }
            return PlayedProvenance.Explicit;
        }

        /// <summary>
        /// A recorded classification never becomes exportable on its own: passing today's Trakt check, a relink or a
        /// re-enable keeps it. Only the person's explicit "bring earlier watches" promotes a baseline item.
        /// </summary>
        public static PlayedProvenance Reclassify(PlayedProvenance recorded, bool bringEarlierWatches)
        {
            if (recorded == PlayedProvenance.Baseline && bringEarlierWatches)
            {
                return PlayedProvenance.BroughtIn;
            }
            return recorded;
        }

        public static bool Exportable(PlayedProvenance p) =>
            p == PlayedProvenance.Observed || p == PlayedProvenance.Explicit || p == PlayedProvenance.BroughtIn;
    }

    /// <summary>The verification of a candidate clear (P-2).</summary>
    public enum UnwatchVerification
    {
        /// <summary>The same exact target is still active and unambiguous and the feed no longer shows it watched.</summary>
        Verified,
        /// <summary>The target is gone, parked, ambiguous or now names another title: the mapping is invalid.</summary>
        MappingInvalid,
        /// <summary>The check could not run (429, 503, quota, 409 structure_changed).</summary>
        Unavailable,
        /// <summary>The feed shows it watched again: not a clear.</summary>
        WatchedAgain,
    }

    public enum UnwatchDecision
    {
        /// <summary>Apply the unwatch on the server, to this target only.</summary>
        ApplyOnServer,
        /// <summary>Keep the server state; report an unresolved mapping and remap on the next feed state.</summary>
        PreserveAndRemap,
        /// <summary>Keep it pending and retry with backoff; nothing is cleared meanwhile.</summary>
        StayPending,
        /// <summary>Not a clear: drop the candidate.</summary>
        Drop,
        /// <summary>A newer local completion for the item is pending or unconfirmed: send it first, re-evaluate after.</summary>
        DeferForLocalPlay,
    }

    /// <summary>
    /// P-2, Movie Paradise to server: a target that was watched and no longer is becomes a CANDIDATE clear; only a
    /// verification of the same exact target turns it into an unwatch, on that target only.
    /// </summary>
    public static class UnwatchRules
    {
        public static UnwatchDecision Decide(UnwatchVerification verification, bool mpToServerOn, bool newerLocalPlayPending)
        {
            if (newerLocalPlayPending)
            {
                return UnwatchDecision.DeferForLocalPlay;
            }
            switch (verification)
            {
                case UnwatchVerification.Verified:
                    return mpToServerOn ? UnwatchDecision.ApplyOnServer : UnwatchDecision.Drop;
                case UnwatchVerification.MappingInvalid:
                    return UnwatchDecision.PreserveAndRemap;
                case UnwatchVerification.WatchedAgain:
                    return UnwatchDecision.Drop;
                default:
                    return UnwatchDecision.StayPending;
            }
        }
    }

    public enum TraktGate
    {
        /// <summary>The server user has no native Trakt connection: sync may run.</summary>
        Clear,
        /// <summary>A native Trakt connection (an access token) exists: Movie Paradise sync is blocked for this user.</summary>
        Blocked,
        /// <summary>The Trakt configuration could not be read or has an unknown shape: blocked too.</summary>
        Unknown,
    }

    /// <summary>P-6: one reporting path to Trakt per linked user, checked before each outbound batch and each server application.</summary>
    public static class TraktRules
    {
        public static bool SyncAllowed(TraktGate gate) => gate == TraktGate.Clear;
    }
}
