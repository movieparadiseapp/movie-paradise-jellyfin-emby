using System;

namespace MovieParadise.Sync.Api
{
    /// <summary>What a request spends besides the request windows (api-v1.md "Limits").</summary>
    public enum RequestClass
    {
        /// <summary>Requests only: a cursor page, a capabilities or library check, an integration call.</summary>
        Request,
        /// <summary>A traversal start (a full read): also spends one of the day's full reads.</summary>
        FullRead,
        /// <summary>A write: also spends the day's write items.</summary>
        Write,
        /// <summary>A scrobble: requests only (never write items).</summary>
        Scrobble,
    }

    /// <summary>
    /// Paces one Movie Paradise account's requests from the answers' own headers (shared by every connection of the
    /// same account). Three gates, each applied only to the requests it limits (r24): the request windows (minute,
    /// hour, platform, auth; a 503) hold every request; the day's full reads hold only traversal starts; the day's
    /// write items hold only writes. The daily gates end at the next UTC day. Waits carry 0 to +25 % jitter so a
    /// fleet of plugins does not retry in lockstep, never less than asked. Never a retry policy: it only says when
    /// the next request of a class may go.
    /// </summary>
    public sealed class Pacer
    {
        private readonly Func<DateTimeOffset> _now;
        private readonly Func<double> _random;
        private readonly object _gate = new object();
        private DateTimeOffset _requests = DateTimeOffset.MinValue;
        private DateTimeOffset _fullReads = DateTimeOffset.MinValue;
        private DateTimeOffset _items = DateTimeOffset.MinValue;
        private long? _itemsBalance;
        private DateTimeOffset _itemsBalanceExpires = DateTimeOffset.MinValue;
        private int? _fullReadsBalance;
        private DateTimeOffset _fullReadsBalanceExpires = DateTimeOffset.MinValue;

        public Pacer(Func<DateTimeOffset>? now = null, Func<double>? random = null)
        {
            _now = now ?? (() => DateTimeOffset.UtcNow);
            var rng = new Random();
            _random = random ?? (() => { lock (rng) { return rng.NextDouble(); } });
        }

        /// <summary>
        /// The write items left today, as the last write answer said; null before any, and once the UTC day it was
        /// observed on has ended (r26: the day's quota resets).
        /// </summary>
        public long? ItemsRemaining
        {
            get { lock (_gate) { return _now() < _itemsBalanceExpires ? _itemsBalance : null; } }
        }

        /// <summary>The full reads left today, as the last traversal start said; null before any and after its UTC day.</summary>
        public int? FullReadsRemaining
        {
            get { lock (_gate) { return _now() < _fullReadsBalanceExpires ? _fullReadsBalance : null; } }
        }

        private void SetItems(long value, DateTimeOffset now)
        {
            _itemsBalance = value;
            _itemsBalanceExpires = NextUtcDay(now);
        }

        private void SetFullReads(int value, DateTimeOffset now)
        {
            _fullReadsBalance = value;
            _fullReadsBalanceExpires = NextUtcDay(now);
        }

        /// <summary>When the next request of <paramref name="cls"/> may be sent.</summary>
        public DateTimeOffset NotBefore(RequestClass cls)
        {
            lock (_gate)
            {
                var t = _requests;
                if (cls == RequestClass.FullRead && _fullReads > t)
                {
                    t = _fullReads;
                }
                if (cls == RequestClass.Write && _items > t)
                {
                    t = _items;
                }
                return t;
            }
        }

        /// <summary>
        /// When a write costing <paramref name="items"/> may be sent: as <see cref="NotBefore"/> for writes, or the next
        /// UTC day when the day's known balance cannot cover it (the server would defer or refuse it).
        /// </summary>
        public DateTimeOffset NotBeforeForItems(long items)
        {
            var t = NotBefore(RequestClass.Write);
            lock (_gate)
            {
                // The balance belongs to the UTC day it was observed on: past that day it says nothing, and the
                // wait ends at that day's end, never "tomorrow" recomputed from now (r26).
                if (_itemsBalance.HasValue && _now() < _itemsBalanceExpires && items > _itemsBalance.Value)
                {
                    return _itemsBalanceExpires > t ? _itemsBalanceExpires : t;
                }
            }
            return t;
        }

        /// <summary>Learns from the answer to a request of <paramref name="cls"/>.</summary>
        public void Observe(RequestClass cls, ApiAnswer answer)
        {
            var now = _now();
            lock (_gate)
            {
                var h = answer.Headers;
                if (cls == RequestClass.Write && h.ItemsRemaining.HasValue)
                {
                    SetItems(h.ItemsRemaining.Value, now);
                    if (h.ItemsRemaining.Value <= 0)
                    {
                        _items = Max(_items, NextUtcDay(now));
                    }
                }
                if (cls == RequestClass.FullRead && h.FullReadsRemaining.HasValue)
                {
                    SetFullReads(h.FullReadsRemaining.Value, now);
                    if (h.FullReadsRemaining.Value <= 0)
                    {
                        _fullReads = Max(_fullReads, NextUtcDay(now));
                    }
                }
                if (answer.Status == 429 && answer.ErrorCode == "quota_exceeded")
                {
                    // A daily quota, not a request window: it holds only its own class.
                    if (h.Policy == "full_reads")
                    {
                        SetFullReads(0, now);
                        _fullReads = Max(_fullReads, NextUtcDay(now));
                    }
                    else if (cls == RequestClass.Write)
                    {
                        if (h.ItemsRemaining.HasValue && h.ItemsRemaining.Value > 0)
                        {
                            // This request's own cost did not fit (an atomic watched/remove of more plays than
                            // remain, r25): only it waits (NotBeforeForItems); smaller writes still go.
                            SetItems(h.ItemsRemaining.Value, now);
                        }
                        else
                        {
                            SetItems(0, now);
                            _items = Max(_items, NextUtcDay(now));
                        }
                    }
                    return;
                }
                TimeSpan? wait = null;
                if (answer.Status == 429 || answer.Status == 503 || (answer.Status == 409 && answer.Kind == AnswerKind.Retryable))
                {
                    wait = h.RetryAfter ?? (h.ResetSeconds.HasValue ? TimeSpan.FromSeconds(h.ResetSeconds.Value) : TimeSpan.FromSeconds(5));
                }
                else if (h.Remaining.HasValue && h.Remaining.Value <= 0 && h.ResetSeconds.HasValue)
                {
                    // The minute window is spent: the next request would be refused.
                    wait = TimeSpan.FromSeconds(h.ResetSeconds.Value);
                }
                if (wait.HasValue)
                {
                    var jittered = TimeSpan.FromMilliseconds(wait.Value.TotalMilliseconds * (1 + 0.25 * _random()));
                    _requests = Max(_requests, now + jittered);
                }
            }
        }

        private static DateTimeOffset NextUtcDay(DateTimeOffset now)
        {
            var utc = now.ToUniversalTime();
            return new DateTimeOffset(utc.Year, utc.Month, utc.Day, 0, 0, 0, TimeSpan.Zero).AddDays(1);
        }

        private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    }
}
