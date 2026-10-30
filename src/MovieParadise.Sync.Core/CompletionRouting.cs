namespace MovieParadise.Sync.Core
{
    /// <summary>How a play's completion reaches Movie Paradise. Chosen once, at play start.</summary>
    public enum CompletionRoute
    {
        /// <summary>A Premium account: the scrobble stop records the watch (and now-watching runs on the way).</summary>
        Scrobble,
        /// <summary>Free (or scrobbling unavailable): one history write when the play completes.</summary>
        History,
    }

    /// <summary>Where one play's completion stands. Persisted with the play.</summary>
    public enum CompletionState
    {
        /// <summary>No completion request was ever frozen for this play: the only state a route may change in.</summary>
        NotAttempted,
        /// <summary>
        /// The exact request (body and Idempotency-Key) is frozen and persisted BEFORE its first send, and may have
        /// reached Movie Paradise. The route is fixed for good. Only the identical request is sent again, while its
        /// replay protection lives (a scrobble's admission, 24 hours; a write receipt, 7 days).
        /// </summary>
        Attempted,
        /// <summary>Final: processed (scrobble) or a final item answer (history), or found in the feed.</summary>
        Processed,
        /// <summary>The replay protection is gone (or the route can no longer replay): only the feed can tell.</summary>
        Reconciling,
        /// <summary>Reconciliation found no play: held for the person; nothing is sent.</summary>
        Review,
    }

    public enum CompletionNext
    {
        /// <summary>Freeze the request, persist <see cref="CompletionState.Attempted"/>, then send it.</summary>
        BeginAttempt,
        /// <summary>Send the identical frozen request again (same key, same body) after Retry-After.</summary>
        RetrySameRequest,
        /// <summary>Switch this play to the history route (it never reached an attempt), then begin an attempt there.</summary>
        SwitchToHistory,
        /// <summary>Look for the play in the change feed (or history) before anything else.</summary>
        Reconcile,
        /// <summary>Nothing more to send.</summary>
        Done,
        /// <summary>Show it on the status page for the person to decide.</summary>
        HoldForReview,
    }

    /// <summary>The outcome of one completion send, or of a reconciliation against the feed.</summary>
    public enum CompletionOutcome
    {
        /// <summary>No outcome yet (evaluation without a new answer: start, or a restart).</summary>
        Pending,
        /// <summary>The scrobble answered X-MP-Event-Processed: true, or the history item's answer was final.</summary>
        Processed,
        /// <summary>A scrobble answered 202 with X-MP-Event-Processed: false: admitted, not done.</summary>
        AdmittedUnprocessed,
        /// <summary>A retryable refusal (429, 409 in_progress, 503, a non-final item): the request may or may not have run.</summary>
        Retryable,
        /// <summary>The answer was lost (a timeout, a dropped connection): the request may have run.</summary>
        LostAnswer,
        /// <summary>403 premium_required on a scrobble.</summary>
        PremiumRequired,
        /// <summary>
        /// Refused for good (a 4xx other than the ones above: a malformed request, 403 integration_released, 403
        /// account_inactive): the same request can never succeed. An earlier attempt may still have landed, so the
        /// play is held for the person to review.
        /// </summary>
        Refused,
        /// <summary>
        /// The replay protection ended: a scrobble retry answered 422 occurred_at_out_of_range (its 24-hour admission
        /// is gone), or a write retry answered 409 idempotency_key_expired (its 7-day receipt is gone).
        /// </summary>
        ReplayExpired,
        /// <summary>Reconciliation: the feed (or history) shows the play.</summary>
        FoundInFeed,
        /// <summary>Reconciliation: the feed does not show the play.</summary>
        NotFoundInFeed,
    }

    /// <summary>
    /// One route per play (the plan's "New playback" rule, r22): the route is chosen at play start and fixed the
    /// moment a completion request is frozen. A 403 premium_required switches a play to history ONLY while it was
    /// never attempted. An attempted play is retried with its identical request while the replay protection lives
    /// (a lost answer or a 503 may hide an applied request; the same key makes the retry safe); once that
    /// protection is gone, only the feed decides, and an unresolved play is held for review. It is never re-sent by
    /// the other route: that could record a second watch, or recreate one the person removed meanwhile.
    /// </summary>
    public static class CompletionRouter
    {
        public static CompletionRoute ChooseAtStart(bool scrobbleAllowed) =>
            scrobbleAllowed ? CompletionRoute.Scrobble : CompletionRoute.History;

        /// <summary>What to do next for a completed play, given its persisted state and the latest outcome.</summary>
        public static CompletionNext Next(CompletionRoute route, CompletionState state, CompletionOutcome outcome)
        {
            switch (state)
            {
                case CompletionState.Processed:
                    return CompletionNext.Done;
                case CompletionState.Review:
                    return CompletionNext.HoldForReview;
                case CompletionState.Reconciling:
                    return outcome == CompletionOutcome.FoundInFeed ? CompletionNext.Done
                        : outcome == CompletionOutcome.NotFoundInFeed ? CompletionNext.HoldForReview
                        : CompletionNext.Reconcile;
                case CompletionState.Attempted:
                    switch (outcome)
                    {
                        case CompletionOutcome.Processed:
                        case CompletionOutcome.FoundInFeed:
                            return CompletionNext.Done;
                        case CompletionOutcome.ReplayExpired:
                        case CompletionOutcome.PremiumRequired:
                            // A downgraded account cannot replay a scrobble (the tier is checked before the replay
                            // lookup): only the feed can say whether it landed.
                            return CompletionNext.Reconcile;
                        case CompletionOutcome.Refused:
                            return CompletionNext.HoldForReview;
                        default:
                            return CompletionNext.RetrySameRequest;
                    }
            }
            // Never attempted.
            if (route == CompletionRoute.Scrobble && outcome == CompletionOutcome.PremiumRequired)
            {
                return CompletionNext.SwitchToHistory;
            }
            return CompletionNext.BeginAttempt;
        }

        /// <summary>The state to persist after an outcome.</summary>
        public static CompletionState After(CompletionState state, CompletionOutcome outcome)
        {
            switch (state)
            {
                case CompletionState.Processed:
                case CompletionState.Review:
                    return state;
                case CompletionState.Reconciling:
                    return outcome == CompletionOutcome.FoundInFeed ? CompletionState.Processed
                        : outcome == CompletionOutcome.NotFoundInFeed ? CompletionState.Review
                        : state;
                case CompletionState.Attempted:
                    switch (outcome)
                    {
                        case CompletionOutcome.Processed:
                        case CompletionOutcome.FoundInFeed:
                            return CompletionState.Processed;
                        case CompletionOutcome.ReplayExpired:
                        case CompletionOutcome.PremiumRequired:
                            return CompletionState.Reconciling;
                        case CompletionOutcome.Refused:
                            return CompletionState.Review;
                        default:
                            // Admitted, retryable, lost: still attempted, still the same request.
                            return CompletionState.Attempted;
                    }
            }
            // Never attempted: only a send makes it attempted (BeginAttempt persists that BEFORE sending).
            return state;
        }

        /// <summary>
        /// The state persisted, with the frozen request, before the first send (and before any later send of a play
        /// that switched routes while never attempted).
        /// </summary>
        public static CompletionState BeginAttempt(CompletionState state) =>
            state == CompletionState.NotAttempted ? CompletionState.Attempted : state;
    }
}
