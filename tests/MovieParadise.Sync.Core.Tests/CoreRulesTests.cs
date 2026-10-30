using MovieParadise.Sync.Core;
using Xunit;

namespace MovieParadise.Sync.Core.Tests;

public class EpisodeMatcherTests
{
    private static readonly MpEpisode S1E1 = new(1, 1, new ProviderIds(tvdb: 100, tmdb: 900));
    private static readonly MpEpisode S1E2 = new(1, 2, new ProviderIds(tvdb: 101, tmdb: 901));
    private static readonly MpEpisode Special = new(0, 1, new ProviderIds(tvdb: 150));
    private static readonly MpEpisode[] Show = { S1E1, S1E2, Special };

    [Fact]
    public void MatchesByTvdbFirstAndSendsTheTvdbRef()
    {
        var m = EpisodeMatcher.Match(new ServerEpisode("a", new ProviderIds(tvdb: 101, tmdb: 901), 1, 2), Show);
        Assert.Equal(EpisodeMatchKind.Matched, m.Kind);
        Assert.Same(S1E2, m.Episode);
        Assert.Equal("tvdb:101", m.EpisodeRef);
    }

    [Fact]
    public void MatchesByTmdbWhenOnlyTmdbIsShared()
    {
        var m = EpisodeMatcher.Match(new ServerEpisode("a", new ProviderIds(tvdb: 555, tmdb: 900), 3, 7), Show);
        Assert.Equal(EpisodeMatchKind.Matched, m.Kind);
        Assert.Same(S1E1, m.Episode);
        Assert.Equal("tmdb:900", m.EpisodeRef);
    }

    [Fact]
    public void NumbersNeverDecide()
    {
        // The server says S1E1 but carries no exact id Movie Paradise lists.
        var m = EpisodeMatcher.Match(new ServerEpisode("a", new ProviderIds(tvdb: 999), 1, 1), Show);
        Assert.Equal(EpisodeMatchKind.Unresolved, m.Kind);
        Assert.Null(m.EpisodeRef);
        var none = EpisodeMatcher.Match(new ServerEpisode("b", new ProviderIds(imdb: "tt1"), 1, 1), Show);
        Assert.Equal(EpisodeMatchKind.Unresolved, none.Kind);
    }

    [Fact]
    public void SpecialsMatchByTheirId()
    {
        var m = EpisodeMatcher.Match(new ServerEpisode("s", new ProviderIds(tvdb: 150), 0, 1), Show);
        Assert.Same(Special, m.Episode);
    }

    [Fact]
    public void DisagreeingOrDuplicateIdsAreAmbiguous()
    {
        // TVDB names S1E1, TMDB names S1E2.
        Assert.Equal(EpisodeMatchKind.Ambiguous,
            EpisodeMatcher.Match(new ServerEpisode("a", new ProviderIds(tvdb: 100, tmdb: 901), 1, 1), Show).Kind);
        // Two Movie Paradise episodes carry the same TVDB id.
        var dup = new[] { S1E1, new MpEpisode(2, 1, new ProviderIds(tvdb: 100)) };
        Assert.Equal(EpisodeMatchKind.Ambiguous,
            EpisodeMatcher.Match(new ServerEpisode("a", new ProviderIds(tvdb: 100), 1, 1), dup).Kind);
    }

    [Fact]
    public void MultiEpisodeFilesNeedEveryCoveredId()
    {
        var file = new ServerEpisode("f", new ProviderIds(tvdb: 100), 1, 1, 2);
        var covered = MultiEpisodeRule.Map(file, new ProviderIds?[] { new ProviderIds(tvdb: 100), new ProviderIds(tmdb: 901) }, Show);
        Assert.Equal(MultiEpisodeKind.Covered, covered.Kind);
        Assert.Equal(new[] { "tvdb:100", "tmdb:901" }, covered.Episodes.Select(e => e.EpisodeRef));

        // The second episode has no id of its own: the whole file is unsupported, never "the next number".
        Assert.Equal(MultiEpisodeKind.Unsupported,
            MultiEpisodeRule.Map(file, new ProviderIds?[] { new ProviderIds(tvdb: 100), null }, Show).Kind);
        // Wrong count, an unmatched id, or one episode twice.
        Assert.Equal(MultiEpisodeKind.Unsupported, MultiEpisodeRule.Map(file, new ProviderIds?[] { new ProviderIds(tvdb: 100) }, Show).Kind);
        Assert.Equal(MultiEpisodeKind.Unsupported,
            MultiEpisodeRule.Map(file, new ProviderIds?[] { new ProviderIds(tvdb: 100), new ProviderIds(tvdb: 777) }, Show).Kind);
        Assert.Equal(MultiEpisodeKind.Unsupported,
            MultiEpisodeRule.Map(file, new ProviderIds?[] { new ProviderIds(tvdb: 100), new ProviderIds(tmdb: 900) }, Show).Kind);

        var single = MultiEpisodeRule.Map(new ServerEpisode("s", new ProviderIds(tvdb: 101), 1, 2), new ProviderIds?[0], Show);
        Assert.Equal(MultiEpisodeKind.Single, single.Kind);
        Assert.Equal("tvdb:101", single.Episodes[0].EpisodeRef);
    }
}

public class FieldReconcilerTests
{
    [Fact]
    public void FirstReconciliationLetsMovieParadiseEstablishWithoutClearing()
    {
        // MP has it, the server does not: the server gets it.
        var d = FieldReconciler.Decide(default(FieldBaseline<bool>), true, false, true, true);
        Assert.Equal(FieldAction.WriteToServer, d.Action);
        Assert.True(d.Value);
        // Only the server has it: nothing is cleared and nothing is imported.
        var s = FieldReconciler.Decide(default(FieldBaseline<bool>), false, true, true, true);
        Assert.Equal(FieldAction.None, s.Action);
        Assert.True(s.Next.Known);
        Assert.False(s.Next.Mp);
        Assert.True(s.Next.Server);
        // A rating only the server has stays too.
        var r = FieldReconciler.Decide(default(FieldBaseline<double?>), null, 8.0, true, true);
        Assert.Equal(FieldAction.None, r.Action);
    }

    [Fact]
    public void OneSidedChangesPropagateWithIfCurrent()
    {
        var baseline = new FieldBaseline<double?>(7.0, 7.0);
        var toMp = FieldReconciler.Decide(baseline, 7.0, 9.0, true, true);
        Assert.Equal(FieldAction.WriteToMp, toMp.Action);
        Assert.Equal(9.0, toMp.Value);
        Assert.Equal(7.0, toMp.IfCurrent);
        var toServer = FieldReconciler.Decide(baseline, 6.0, 7.0, true, true);
        Assert.Equal(FieldAction.WriteToServer, toServer.Action);
        Assert.Equal(6.0, toServer.Value);
        // A cleared rating on the server is a change too (if_current null = unrated on MP's side is the guard).
        var cleared = FieldReconciler.Decide(baseline, 7.0, null, true, true);
        Assert.Equal(FieldAction.WriteToMp, cleared.Action);
        Assert.Null(cleared.Value);
    }

    [Fact]
    public void BothSidedChangesGoToMovieParadiseAndKeepTheProposal()
    {
        var d = FieldReconciler.Decide(new FieldBaseline<double?>(7.0, 7.0), 8.0, 3.0, true, true);
        Assert.Equal(FieldAction.WriteToServer, d.Action);
        Assert.Equal(8.0, d.Value);
        Assert.True(d.DiscardedServerChange);
        // Both moved to the same value: nothing to do.
        Assert.Equal(FieldAction.None, FieldReconciler.Decide(new FieldBaseline<double?>(7.0, 7.0), 8.0, 8.0, true, true).Action);
    }

    [Fact]
    public void DirectionsThatAreOffSendNothing()
    {
        var baseline = new FieldBaseline<bool>(false, false);
        Assert.Equal(FieldAction.None, FieldReconciler.Decide(baseline, false, true, true, false).Action);
        Assert.Equal(FieldAction.None, FieldReconciler.Decide(baseline, true, false, false, true).Action);
    }

    [Fact]
    public void AKeptDivergenceStaysUntilASideMoves()
    {
        // Linked with a server-only favorite: kept, not imported...
        var link = FieldReconciler.Decide(default(FieldBaseline<bool>), false, true, true, true).Next;
        Assert.Equal(FieldAction.None, FieldReconciler.Decide(link, false, true, true, true).Action);
        // ...until the person changes it on the server after the link: then it is theirs to send.
        var unfav = FieldReconciler.Decide(link, false, false, true, true);
        Assert.Equal(FieldAction.None, unfav.Action);
        var refav = FieldReconciler.Decide(unfav.Next, false, true, true, true);
        Assert.Equal(FieldAction.WriteToMp, refav.Action);
    }
}

public class CompletionRouterTests
{
    private static CompletionState Run(CompletionState state, params CompletionOutcome[] outcomes)
    {
        foreach (var o in outcomes)
        {
            state = CompletionRouter.After(state, o);
        }
        return state;
    }

    [Fact]
    public void TheRouteIsChosenAtStartAndAnAttemptIsPersistedBeforeSending()
    {
        Assert.Equal(CompletionRoute.Scrobble, CompletionRouter.ChooseAtStart(true));
        Assert.Equal(CompletionRoute.History, CompletionRouter.ChooseAtStart(false));
        Assert.Equal(CompletionNext.BeginAttempt, CompletionRouter.Next(CompletionRoute.Scrobble, CompletionState.NotAttempted, CompletionOutcome.Pending));
        Assert.Equal(CompletionState.Attempted, CompletionRouter.BeginAttempt(CompletionState.NotAttempted));
        // Without a send nothing becomes attempted, and a non-attempt is never "processed" by an outcome.
        Assert.Equal(CompletionState.NotAttempted, CompletionRouter.After(CompletionState.NotAttempted, CompletionOutcome.Retryable));
    }

    [Fact]
    public void PremiumRequiredSwitchesOnlyANeverAttemptedPlay()
    {
        Assert.Equal(CompletionNext.SwitchToHistory,
            CompletionRouter.Next(CompletionRoute.Scrobble, CompletionState.NotAttempted, CompletionOutcome.PremiumRequired));
        // r22: a 503 (the executor may have run it) or a 202 processed=false, then a downgrade: never history.
        foreach (var first in new[] { CompletionOutcome.Retryable, CompletionOutcome.AdmittedUnprocessed, CompletionOutcome.LostAnswer })
        {
            var s = Run(CompletionRouter.BeginAttempt(CompletionState.NotAttempted), first);
            Assert.Equal(CompletionState.Attempted, s);
            Assert.Equal(CompletionNext.Reconcile, CompletionRouter.Next(CompletionRoute.Scrobble, s, CompletionOutcome.PremiumRequired));
            Assert.Equal(CompletionState.Reconciling, CompletionRouter.After(s, CompletionOutcome.PremiumRequired));
        }
    }

    [Fact]
    public void AnAttemptedPlayRetriesTheSameRequestIncludingAfterARestart()
    {
        var s = CompletionRouter.BeginAttempt(CompletionState.NotAttempted);
        foreach (var o in new[] { CompletionOutcome.LostAnswer, CompletionOutcome.Retryable, CompletionOutcome.AdmittedUnprocessed })
        {
            Assert.Equal(CompletionNext.RetrySameRequest, CompletionRouter.Next(CompletionRoute.History, s, o));
            s = CompletionRouter.After(s, o);
            Assert.Equal(CompletionState.Attempted, s);
        }
        // A restart reads the persisted state: still the same request.
        Assert.Equal(CompletionNext.RetrySameRequest, CompletionRouter.Next(CompletionRoute.Scrobble, s, CompletionOutcome.Pending));
        // The feed already shows the play: done, no replay (r23).
        Assert.Equal(CompletionNext.Done, CompletionRouter.Next(CompletionRoute.Scrobble, s, CompletionOutcome.FoundInFeed));
        // A lost answer before or after the commit: the replay answers processed.
        Assert.Equal(CompletionState.Processed, Run(s, CompletionOutcome.Processed));
        Assert.Equal(CompletionNext.Done, CompletionRouter.Next(CompletionRoute.Scrobble, CompletionState.Processed, CompletionOutcome.Pending));
    }

    [Fact]
    public void AnExpiredReplayReconcilesThenHoldsForReview()
    {
        var s = Run(CompletionRouter.BeginAttempt(CompletionState.NotAttempted), CompletionOutcome.AdmittedUnprocessed, CompletionOutcome.ReplayExpired);
        Assert.Equal(CompletionState.Reconciling, s);
        Assert.Equal(CompletionNext.Reconcile, CompletionRouter.Next(CompletionRoute.Scrobble, s, CompletionOutcome.Pending));
        Assert.Equal(CompletionState.Processed, CompletionRouter.After(s, CompletionOutcome.FoundInFeed));
        // The play committed, the person removed it, the admission expired: the feed does not show it, so it is
        // held for review and never re-sent as history.
        var review = CompletionRouter.After(s, CompletionOutcome.NotFoundInFeed);
        Assert.Equal(CompletionState.Review, review);
        Assert.Equal(CompletionNext.HoldForReview, CompletionRouter.Next(CompletionRoute.History, review, CompletionOutcome.Pending));
        Assert.Equal(CompletionState.Review, CompletionRouter.After(review, CompletionOutcome.Processed));
    }

    [Fact]
    public void ADefinitiveRefusalIsHeldForReviewNotRetried()
    {
        var s = CompletionRouter.BeginAttempt(CompletionState.NotAttempted);
        Assert.Equal(CompletionNext.HoldForReview, CompletionRouter.Next(CompletionRoute.Scrobble, s, CompletionOutcome.Refused));
        Assert.Equal(CompletionState.Review, CompletionRouter.After(s, CompletionOutcome.Refused));
    }
}

public class ProvenanceAndUnwatchTests
{
    [Fact]
    public void ProvenanceIsConservativeAndDurable()
    {
        Assert.Equal(PlayedProvenance.Baseline, ProvenanceRules.Classify(true, SaveReason.TogglePlayed, false, false));
        Assert.Equal(PlayedProvenance.NonExportable, ProvenanceRules.Classify(false, SaveReason.Import, false, false));
        Assert.Equal(PlayedProvenance.NonExportable, ProvenanceRules.Classify(false, SaveReason.TogglePlayed, true, false));
        Assert.Equal(PlayedProvenance.NonExportable, ProvenanceRules.Classify(false, SaveReason.TogglePlayed, false, true));
        Assert.Equal(PlayedProvenance.NonExportable, ProvenanceRules.Classify(false, SaveReason.Other, false, false));
        Assert.Equal(PlayedProvenance.Explicit, ProvenanceRules.Classify(false, SaveReason.TogglePlayed, false, false));
        Assert.Equal(PlayedProvenance.Observed, ProvenanceRules.Classify(false, SaveReason.PlaybackFinished, false, false));
        // Nothing becomes exportable by itself; only the person's explicit action promotes the baseline.
        Assert.Equal(PlayedProvenance.NonExportable, ProvenanceRules.Reclassify(PlayedProvenance.NonExportable, true));
        Assert.Equal(PlayedProvenance.Baseline, ProvenanceRules.Reclassify(PlayedProvenance.Baseline, false));
        Assert.True(ProvenanceRules.Exportable(ProvenanceRules.Reclassify(PlayedProvenance.Baseline, true)));
        Assert.False(ProvenanceRules.Exportable(PlayedProvenance.Baseline));
        Assert.False(ProvenanceRules.Exportable(PlayedProvenance.NonExportable));
    }

    [Fact]
    public void ACandidateClearNeedsVerification()
    {
        Assert.Equal(UnwatchDecision.ApplyOnServer, UnwatchRules.Decide(UnwatchVerification.Verified, true, false));
        Assert.Equal(UnwatchDecision.PreserveAndRemap, UnwatchRules.Decide(UnwatchVerification.MappingInvalid, true, false));
        Assert.Equal(UnwatchDecision.StayPending, UnwatchRules.Decide(UnwatchVerification.Unavailable, true, false));
        Assert.Equal(UnwatchDecision.Drop, UnwatchRules.Decide(UnwatchVerification.WatchedAgain, true, false));
        Assert.Equal(UnwatchDecision.DeferForLocalPlay, UnwatchRules.Decide(UnwatchVerification.Verified, true, true));
        Assert.Equal(UnwatchDecision.Drop, UnwatchRules.Decide(UnwatchVerification.Verified, false, false));
    }

    [Fact]
    public void TraktBlocksUnlessClear()
    {
        Assert.True(TraktRules.SyncAllowed(TraktGate.Clear));
        Assert.False(TraktRules.SyncAllowed(TraktGate.Blocked));
        Assert.False(TraktRules.SyncAllowed(TraktGate.Unknown));
    }
}
