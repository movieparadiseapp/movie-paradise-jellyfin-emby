using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MovieParadise.Sync.Api
{
    /// <summary>The headers every authenticated developer API answer may carry (api-v1.md "Limits").</summary>
    public sealed class RateHeaders
    {
        public int? Limit { get; internal set; }
        public int? Remaining { get; internal set; }

        /// <summary>Seconds until a request frees up in the window named by <see cref="Policy"/>.</summary>
        public int? ResetSeconds { get; internal set; }

        /// <summary>minute, hour, platform, full_reads or auth (the window that refused, on a 429).</summary>
        public string? Policy { get; internal set; }

        public long? ItemsRemaining { get; internal set; }
        public int? FullReadsRemaining { get; internal set; }
        public TimeSpan? RetryAfter { get; internal set; }

        /// <summary>A scrobble's X-MP-Event-Processed (null when absent).</summary>
        public bool? EventProcessed { get; internal set; }

        public string? RequestId { get; internal set; }
    }

    public enum AnswerKind
    {
        /// <summary>2xx.</summary>
        Ok,
        /// <summary>Not applied, or applied with a stored answer to replay: send the identical request again after RetryAfter (429, 409 in_progress, 503, and 404 not_found: an endpoint switched off).</summary>
        Retryable,
        /// <summary>The access token is no longer accepted (401): refresh once, then the same request.</summary>
        Unauthorized,
        /// <summary>The request may have run but no answer arrived (a timeout, a dropped connection, a malformed answer).</summary>
        LostAnswer,
        /// <summary>The request's replay protection is gone: 409 idempotency_key_expired (writes) or 422 occurred_at_out_of_range (a scrobble retry).</summary>
        ReplayExpired,
        /// <summary>The same key was used with another body: a client bug, never retried.</summary>
        IdempotencyMismatch,
        /// <summary>Any other refusal: final for this request (its error code says why).</summary>
        Refused,
    }

    /// <summary>One answer of the developer API, classified. Nothing here retries: the caller decides.</summary>
    public sealed class ApiAnswer
    {
        internal ApiAnswer(AnswerKind kind, int status, RateHeaders headers, byte[] body, string? errorCode, string? errorMessage)
        {
            Kind = kind;
            Status = status;
            Headers = headers;
            Body = body;
            ErrorCode = errorCode;
            ErrorMessage = errorMessage;
        }

        public AnswerKind Kind { get; }

        /// <summary>The HTTP status, 0 for a lost answer.</summary>
        public int Status { get; }

        public RateHeaders Headers { get; }
        public byte[] Body { get; }
        public string? ErrorCode { get; }
        public string? ErrorMessage { get; }

        public T? Json<T>() where T : class => Body.Length == 0 ? null : JsonSerializer.Deserialize<T>(Body, Wire.Options);

        internal static ApiAnswer Lost() => new ApiAnswer(AnswerKind.LostAnswer, 0, new RateHeaders(), new byte[0], null, null);
    }

    internal static class Wire
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions { PropertyNameCaseInsensitive = false };
    }

    /// <summary>
    /// Sends one request to the developer API and classifies its answer. It never retries and never swallows a
    /// possible application: an exception after the request left counts as a lost answer, which the caller turns
    /// into a retry of the identical request (same Idempotency-Key) or a reconciliation.
    /// </summary>
    public sealed class PlatformTransport
    {
        private readonly HttpClient _http;
        private readonly Uri _base;
        private readonly string _userAgent;

        public PlatformTransport(HttpClient http, Uri baseUri, string userAgent)
        {
            _http = http;
            _base = baseUri;
            _userAgent = userAgent;
        }

        public async Task<ApiAnswer> SendAsync(HttpMethod method, string pathAndQuery, string accessToken, byte[]? jsonBody,
            string? idempotencyKey, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(method, new Uri(_base, pathAndQuery)))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
                if (idempotencyKey != null)
                {
                    req.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
                }
                if (jsonBody != null)
                {
                    req.Content = new ByteArrayContent(jsonBody);
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                }
                return await SendRawAsync(req, ct).ConfigureAwait(false);
            }
        }

        /// <summary>Posts an OAuth form (the token and device endpoints). Never retried here.</summary>
        public async Task<ApiAnswer> PostFormAsync(string path, IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, path)))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", _userAgent);
                req.Content = new FormUrlEncodedContent(form);
                return await SendRawAsync(req, ct).ConfigureAwait(false);
            }
        }

        private async Task<ApiAnswer> SendRawAsync(HttpRequestMessage req, CancellationToken ct)
        {
            HttpResponseMessage resp;
            byte[] body;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                body = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The caller stopped (shutdown): the request may have left, so it is still a lost answer to the
                // journal; the caller's own cancellation is rethrown so the loop ends.
                throw;
            }
            catch (Exception)
            {
                return ApiAnswer.Lost();
            }
            using (resp)
            {
                return Classify((int)resp.StatusCode, ReadHeaders(resp), body);
            }
        }

        internal static ApiAnswer Classify(int status, RateHeaders headers, byte[] body)
        {
            if (status >= 200 && status < 300)
            {
                return new ApiAnswer(AnswerKind.Ok, status, headers, body, null, null);
            }
            string? code = null, message = null;
            try
            {
                using (var doc = JsonDocument.Parse(body.Length == 0 ? Encoding.UTF8.GetBytes("{}") : body))
                {
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var pc) && pc.ValueKind == JsonValueKind.String)
                    {
                        // RFC 9457 problem details: {"type", "title", "status", "detail", "code", "request_id"}. The
                        // code is the contract; the HTTP status classifies, never the body's status or title.
                        code = pc.GetString();
                        message = root.TryGetProperty("detail", out var pd) && pd.ValueKind == JsonValueKind.String ? pd.GetString() : null;
                    }
                    else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var err))
                    {
                        // The envelope before problem details (a platform rolled back) or OAuth's shape.
                        if (err.ValueKind == JsonValueKind.Object)
                        {
                            code = err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                            message = err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                        }
                        else if (err.ValueKind == JsonValueKind.String)
                        {
                            // OAuth's shape: {"error": "invalid_grant", "error_description": "..."}
                            code = err.GetString();
                            message = root.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A 5xx from a proxy: no JSON. Classified by status below.
            }
            return new ApiAnswer(KindOf(status, code), status, headers, body, code, message);
        }

        internal static AnswerKind KindOf(int status, string? code)
        {
            switch (status)
            {
                case 401:
                    return AnswerKind.Unauthorized;
                case 409 when code == "idempotency_key_expired":
                    return AnswerKind.ReplayExpired;
                case 409 when code == "in_progress":
                    return AnswerKind.Retryable;
                case 422 when code == "idempotency_mismatch":
                    return AnswerKind.IdempotencyMismatch;
                case 422 when code == "occurred_at_out_of_range":
                    return AnswerKind.ReplayExpired;
                case 409 when code == "integration_busy":
                case 429:
                    return AnswerKind.Retryable;
                case 404 when code == "not_found":
                    // The platform's answer for an endpoint that is not registered (its service is switched off, a
                    // rollback): nothing ran, so the identical request later is right. Every 404 the engine acts on
                    // carries its own code (title_not_found).
                    return AnswerKind.Retryable;
            }
            if (status >= 500)
            {
                // A 503 is the API's retryable answer; any other 5xx (a proxy, a crash) may hide an applied
                // request: the same key makes the retry safe either way.
                return status == 503 ? AnswerKind.Retryable : AnswerKind.LostAnswer;
            }
            return AnswerKind.Refused;
        }

        internal static RateHeaders ReadHeaders(HttpResponseMessage resp)
        {
            string? One(string name) =>
                resp.Headers.TryGetValues(name, out var v) ? v.FirstOrDefault()
                : resp.Content != null && resp.Content.Headers.TryGetValues(name, out var c) ? c.FirstOrDefault() : null;
            int? Int(string name) => int.TryParse(One(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
            long? Long(string name) => long.TryParse(One(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : (long?)null;
            var h = new RateHeaders
            {
                Limit = Int("X-RateLimit-Limit"),
                Remaining = Int("X-RateLimit-Remaining"),
                ResetSeconds = Int("X-RateLimit-Reset"),
                Policy = One("X-RateLimit-Policy"),
                ItemsRemaining = Long("X-Items-Remaining"),
                FullReadsRemaining = Int("X-FullReads-Remaining"),
                RequestId = One("X-Request-Id"),
            };
            var processed = One("X-MP-Event-Processed");
            if (processed != null)
            {
                h.EventProcessed = string.Equals(processed, "true", StringComparison.OrdinalIgnoreCase);
            }
            if (resp.Headers.RetryAfter != null)
            {
                if (resp.Headers.RetryAfter.Delta.HasValue)
                {
                    h.RetryAfter = resp.Headers.RetryAfter.Delta;
                }
                else if (resp.Headers.RetryAfter.Date.HasValue)
                {
                    var d = resp.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                    h.RetryAfter = d > TimeSpan.Zero ? d : TimeSpan.Zero;
                }
            }
            return h;
        }
    }
}
