using System;
using System.Collections.Generic;
using System.Linq;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>Where an unplayed intent stands against what happened after it (J1a #3).</summary>
    internal enum UnwatchStanding
    {
        /// <summary>Nothing newer of its target: it may go.</summary>
        Valid,
        /// <summary>Something newer may be its target, not known yet: it waits, and is never discarded on doubt.</summary>
        Unresolved,
        /// <summary>A newer watch of its exact target: it is obsolete.</summary>
        Obsolete,
    }

    /// <summary>
    /// Classifies an unplayed intent (J1a #3, r55, r56) by what was journaled after it, in the journal's one tick order:
    /// its own item watched again (a watch action, a played CHANGE to "1" from a played operation, or the stop evidence of a
    /// play this account owns: Phase E design v11) -> Obsolete; another item's watch action mapped
    /// to the same canonical target -> Obsolete, mapped elsewhere -> ignored, unmapped on a possible copy -> Unresolved;
    /// another item's played change to "1" -> its exact identity decides (strict movie ids, the episode matcher on the stored
    /// index): the same target -> Obsolete, another -> ignored, unknown -> Unresolved. First sightings, baselines and our own
    /// projections are never changes, so a late discovery of an already-played copy weighs nothing.
    /// </summary>
    internal static class UnwatchClassifier
    {
        /// <summary>Its own item watched again after it (a watch action, or watch evidence): obsolete before any target is known.</summary>
        internal static bool OwnItemWatchedAgain(ISqlTransaction tx, Scope scope, ActionRecord unplayed)
        {
            foreach (var (itemId, _) in Actions.WatchesAfter(tx, scope, unplayed.Seq, unplayed.Id))
            {
                if (itemId == unplayed.ItemId)
                {
                    return true;
                }
            }
            return WatchEvidenceAfter(tx, scope, unplayed.Seq).Contains(unplayed.ItemId);
        }

        /// <summary>
        /// The items with watch evidence after the tick (Phase E design v11, E-a): a played change from an explicit played
        /// operation, or the first delivery of a completed stop of a play this scope's account owns.
        /// </summary>
        private static IReadOnlyList<string> WatchEvidenceAfter(ISqlTransaction tx, Scope scope, long afterTick) =>
            ObservedFields.ChangedAfter(tx, scope.ServerUser, "played", "1", afterTick)
                .Concat(PlayEvidence.After(tx, scope, afterTick)).Distinct(StringComparer.Ordinal).ToList();

        internal static UnwatchStanding Classify(ISqlTransaction tx, Scope scope, ActionRecord unplayed, string targetKey, DateTimeOffset now)
        {
            if (!OutboxRunner.TryParseKey(targetKey, out var title, out var episode))
            {
                return UnwatchStanding.Unresolved;
            }
            var unresolved = false;
            HashSet<string>? copies = null;
            HashSet<string> Copies() => copies ?? (copies = TargetIdentity.Copies(tx, scope, title, episode, targetKey));
            foreach (var (itemId, key) in Actions.WatchesAfter(tx, scope, unplayed.Seq, unplayed.Id))
            {
                if (itemId == unplayed.ItemId || key == targetKey)
                {
                    return UnwatchStanding.Obsolete;
                }
                if (key == null && Copies().Contains(itemId))
                {
                    unresolved = true;
                }
            }
            foreach (var itemId in WatchEvidenceAfter(tx, scope, unplayed.Seq))
            {
                if (itemId == unplayed.ItemId)
                {
                    return UnwatchStanding.Obsolete;
                }
                if (!Copies().Contains(itemId))
                {
                    continue;
                }
                var item = ServerItems.Get(tx, itemId);
                var same = item == null ? SameTarget.Unknown
                    : episode == null ? TargetIdentity.Movie(tx, scope, item.Ids, title)
                    : TargetIdentity.Episode(tx, item, title, episode.Value, now);
                if (same == SameTarget.Yes)
                {
                    return UnwatchStanding.Obsolete;
                }
                if (same == SameTarget.Unknown)
                {
                    unresolved = true;
                }
            }
            return unresolved ? UnwatchStanding.Unresolved : UnwatchStanding.Valid;
        }
    }
}
