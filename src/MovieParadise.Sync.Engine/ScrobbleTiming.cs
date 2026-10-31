using System;
using System.Collections.Generic;

namespace MovieParadise.Sync.Engine
{
    /// <summary>
    /// A scrobble's timing on the wire, for live events and durable stops alike. The API takes positionMs and durationMs
    /// together or not at all, with 0 &lt; duration &lt;= 24 h and 0 &lt;= position &lt;= duration (validateScrobbleEventShape);
    /// anything else is 422 invalid_timing, whatever the action. The journal keeps the timing as observed.
    /// </summary>
    internal static class ScrobbleTiming
    {
        public const long MaxDurationMs = 24L * 60 * 60 * 1000;

        /// <summary>
        /// Absolute timing for a duration the API accepts (the position clamped into it: a host reports a position a
        /// little past the runtime at the end); a percentage for a longer one, so the 90% rule still sees it (never rounded
        /// up across it); nothing without a positive duration.
        /// </summary>
        public static void Write(IDictionary<string, object?> body, long positionMs, long? durationMs)
        {
            if (durationMs is not long duration || duration <= 0)
            {
                return;
            }
            if (duration <= MaxDurationMs)
            {
                body["positionMs"] = Math.Min(Math.Max(positionMs, 0), duration);
                body["durationMs"] = duration;
                return;
            }
            // Rounded DOWN (to 3 decimals): a stop just short of 90% must never become one the API counts as a watch (r104).
            body["progress"] = Math.Floor(Math.Min(Math.Max(positionMs * 100.0 / duration, 0), 100) * 1000) / 1000;
        }
    }
}
