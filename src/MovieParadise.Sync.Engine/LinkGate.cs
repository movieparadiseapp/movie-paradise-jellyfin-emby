using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace MovieParadise.Sync.Engine
{
    /// <summary>
    /// One in-process gate per server user (C4 step 0). It is held, outside any SQL transaction, across a whole
    /// outbox dispatch (select, token, send, classify, record, including the forced refresh after a 401 and the retry),
    /// a live scrobble send, a server save and a link transition. A relink therefore waits for the dispatch in
    /// progress, and nothing selected under one link goes out after it changed.
    /// </summary>
    public sealed class LinkGate
    {
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

        /// <summary>Waits for the server user's gate; disposing the hold releases it.</summary>
        public async Task<GateHold> EnterAsync(string serverUser, CancellationToken ct)
        {
            var gate = _gates.GetOrAdd(serverUser, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            return new GateHold(serverUser, gate);
        }
    }

    /// <summary>Proof that the caller holds a server user's gate: the sends that need it take one.</summary>
    public sealed class GateHold : IDisposable
    {
        private SemaphoreSlim? _gate;

        internal GateHold(string serverUser, SemaphoreSlim gate)
        {
            ServerUser = serverUser;
            _gate = gate;
        }

        public string ServerUser { get; }

        public bool IsHeld => Volatile.Read(ref _gate) != null;

        /// <summary>Throws unless this is a live hold of <paramref name="serverUser"/>'s gate.</summary>
        public void Require(string serverUser)
        {
            if (!IsHeld || !string.Equals(ServerUser, serverUser, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("the link gate of " + serverUser + " is not held");
            }
        }

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
