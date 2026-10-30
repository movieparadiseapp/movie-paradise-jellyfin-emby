using System.Collections.Generic;

namespace MovieParadise.Sync.Core
{
    /// <summary>
    /// What a favorite or a rating looked like on each side the last time they were reconciled (null value = unset,
    /// e.g. not a favorite, unrated). <see cref="Known"/> is false before the first reconciliation of the item.
    /// </summary>
    public readonly struct FieldBaseline<T>
    {
        public FieldBaseline(T mp, T server)
        {
            Known = true;
            Mp = mp;
            Server = server;
        }

        public bool Known { get; }
        public T Mp { get; }
        public T Server { get; }
    }

    public enum FieldAction
    {
        /// <summary>Nothing to send; record the new baseline.</summary>
        None,
        /// <summary>Write the server's value to Movie Paradise, guarded by if_current = the MP value last seen.</summary>
        WriteToMp,
        /// <summary>Apply Movie Paradise's value on the server.</summary>
        WriteToServer,
    }

    public sealed class FieldDecision<T>
    {
        public FieldDecision(FieldAction action, T value, T ifCurrent, bool discardedServerChange, FieldBaseline<T> next)
        {
            Action = action;
            Value = value;
            IfCurrent = ifCurrent;
            DiscardedServerChange = discardedServerChange;
            Next = next;
        }

        public FieldAction Action { get; }

        /// <summary>The value to write (WriteToMp: the server's; WriteToServer: Movie Paradise's).</summary>
        public T Value { get; }

        /// <summary>WriteToMp only: the Movie Paradise value last seen, sent as if_current.</summary>
        public T IfCurrent { get; }

        /// <summary>Both sides changed and Movie Paradise won: the server's proposal is kept for the status page.</summary>
        public bool DiscardedServerChange { get; }

        /// <summary>The baseline to persist once the action is done (and its outcome confirmed).</summary>
        public FieldBaseline<T> Next { get; }
    }

    /// <summary>
    /// Favorites and ratings, reconciled per item and field against the last reconciled values (the plan's C rules):
    /// a one-sided change propagates; a change on both sides goes to Movie Paradise's value and the discarded server
    /// proposal is kept and shown; the first reconciliation never clears anything from absence (Movie Paradise
    /// establishes the baseline: its value reaches the server, while a value only the server has stays there and is
    /// not imported).
    /// </summary>
    public static class FieldReconciler
    {
        public static FieldDecision<T> Decide<T>(FieldBaseline<T> baseline, T mpNow, T serverNow, bool mpToServer, bool serverToMp)
        {
            var eq = EqualityComparer<T>.Default;
            if (!baseline.Known)
            {
                if (mpToServer && !IsUnset(mpNow) && !eq.Equals(mpNow, serverNow))
                {
                    return new FieldDecision<T>(FieldAction.WriteToServer, mpNow, default!, false, new FieldBaseline<T>(mpNow, mpNow));
                }
                return new FieldDecision<T>(FieldAction.None, default!, default!, false, new FieldBaseline<T>(mpNow, serverNow));
            }
            var mpChanged = !eq.Equals(mpNow, baseline.Mp);
            var serverChanged = !eq.Equals(serverNow, baseline.Server);
            if (eq.Equals(mpNow, serverNow))
            {
                return new FieldDecision<T>(FieldAction.None, default!, default!, false, new FieldBaseline<T>(mpNow, serverNow));
            }
            if (mpChanged && serverChanged)
            {
                // Both moved to different values: Movie Paradise wins, the server's proposal is kept.
                return mpToServer
                    ? new FieldDecision<T>(FieldAction.WriteToServer, mpNow, default!, true, new FieldBaseline<T>(mpNow, mpNow))
                    : new FieldDecision<T>(FieldAction.None, default!, default!, true, new FieldBaseline<T>(mpNow, serverNow));
            }
            if (mpChanged)
            {
                return mpToServer
                    ? new FieldDecision<T>(FieldAction.WriteToServer, mpNow, default!, false, new FieldBaseline<T>(mpNow, mpNow))
                    : new FieldDecision<T>(FieldAction.None, default!, default!, false, new FieldBaseline<T>(mpNow, serverNow));
            }
            if (serverChanged)
            {
                return serverToMp
                    ? new FieldDecision<T>(FieldAction.WriteToMp, serverNow, mpNow, false, new FieldBaseline<T>(serverNow, serverNow))
                    : new FieldDecision<T>(FieldAction.None, default!, default!, false, new FieldBaseline<T>(mpNow, serverNow));
            }
            // Neither changed but they differ: an earlier divergence kept on purpose (a server-only value at link
            // time, or a direction that was off). Leave it.
            return new FieldDecision<T>(FieldAction.None, default!, default!, false, baseline);
        }

        private static bool IsUnset<T>(T value)
        {
            if (value == null)
            {
                return true;
            }
            return value is bool b && !b;
        }
    }
}
