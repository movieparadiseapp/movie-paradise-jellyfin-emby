using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MovieParadise.Sync.Api;

namespace MovieParadise.Sync.Engine
{
    /// <summary>
    /// Sends one request of one server user under the link it was prepared for (C4 step 0). The caller holds the
    /// user's link gate for the whole call and records the answer before releasing it. The token comes from
    /// <see cref="TokenCoordinator.AccessTokenAsync"/> bound to that link, so nothing goes out under another link:
    /// <see cref="LinkChangedException"/> or <see cref="NeedsRelinkException"/> before a send means nothing was sent.
    /// A 401 gets one forced, bound refresh and then the identical request (a 401 is refused before execution, so
    /// the first send applied nothing); if that refresh fails, nothing more is sent.
    /// </summary>
    /// <remarks>
    /// <c>stillWanted</c> (J1a, r57 #2) is asked after the token is in hand and right before EACH transport send, the retry
    /// after a 401 included: a token refresh can wait on the network while intake journals something that makes the request
    /// obsolete. False sends nothing and throws <see cref="SendWithheldException"/>.
    /// </remarks>
    public sealed class BoundSender
    {
        private readonly string _serverUser;
        private readonly TokenCoordinator _tokens;
        private readonly PlatformTransport _transport;

        public BoundSender(string serverUser, TokenCoordinator tokens, PlatformTransport transport)
        {
            _serverUser = serverUser;
            _tokens = tokens;
            _transport = transport;
        }

        public async Task<ApiAnswer> SendAsync(GateHold hold, LinkBinding link, HttpMethod method, string pathAndQuery, byte[]? body,
            string? idempotencyKey, CancellationToken ct, Func<bool>? stillWanted = null)
        {
            hold.Require(_serverUser);
            var token = await _tokens.AccessTokenAsync(link, false, ct).ConfigureAwait(false);
            if (stillWanted != null && !stillWanted())
            {
                throw new SendWithheldException();
            }
            var answer = await _transport.SendAsync(method, pathAndQuery, token, body, idempotencyKey, ct).ConfigureAwait(false);
            if (answer.Kind != AnswerKind.Unauthorized)
            {
                return answer;
            }
            hold.Require(_serverUser);
            token = await _tokens.AccessTokenAsync(link, true, ct).ConfigureAwait(false);
            if (stillWanted != null && !stillWanted())
            {
                throw new SendWithheldException(); // the 401 ran nothing: nothing has run
            }
            return await _transport.SendAsync(method, pathAndQuery, token, body, idempotencyKey, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The request was not sent: right before the send, the caller found it no longer wanted (nothing ran).</summary>
    public sealed class SendWithheldException : Exception
    {
        public SendWithheldException() : base("the request is no longer wanted: nothing was sent") { }
    }
}
