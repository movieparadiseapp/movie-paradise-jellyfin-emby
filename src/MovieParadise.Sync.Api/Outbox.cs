using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Serialization;
using MovieParadise.Sync.Core;

namespace MovieParadise.Sync.Api
{
    /// <summary>
    /// One outbound request, frozen before its first send: the exact body and Idempotency-Key are stored with it and
    /// never rebuilt, so every retry is the identical request the server can recognize (the plan's outbox rules).
    /// </summary>
    public sealed class FrozenRequest
    {
        private readonly byte[] _body;

        public FrozenRequest(Guid id, string method, string path, byte[] body, string idempotencyKey, long credentialFamily, DateTimeOffset createdAt)
        {
            Id = id;
            Method = method;
            Path = path;
            _body = (byte[])body.Clone();
            IdempotencyKey = idempotencyKey;
            CredentialFamily = credentialFamily;
            CreatedAt = createdAt;
        }

        public Guid Id { get; }
        public string Method { get; }
        public string Path { get; }

        /// <summary>A copy of the frozen body (the stored one never changes).</summary>
        public byte[] Body => (byte[])_body.Clone();

        public string IdempotencyKey { get; }

        /// <summary>The link generation it was made for (<see cref="ConnectionRecord.Generation"/>): never replayed under another.</summary>
        public long CredentialFamily { get; }

        public DateTimeOffset CreatedAt { get; }

        public HttpMethod HttpMethod => new HttpMethod(Method);

        /// <summary>Freezes a request with a fresh key (1 to 255 visible ASCII characters, as the API requires).</summary>
        public static FrozenRequest Freeze(string method, string path, byte[] body, long credentialFamily, DateTimeOffset now)
        {
            var id = Guid.NewGuid();
            return new FrozenRequest(id, method, path, body, "mp-plugin-" + id.ToString("N"), credentialFamily, now);
        }
    }

    /// <summary>One item's answer of a write (api-v1.md "Writes").</summary>
    public sealed class WriteItemResult
    {
        [JsonPropertyName("index")] public int? Index { get; set; }
        [JsonPropertyName("status")] public string Status { get; set; } = "";
        [JsonPropertyName("reason")] public string? Reason { get; set; }
        [JsonPropertyName("media_id")] public string? MediaId { get; set; }
        [JsonPropertyName("play_id")] public string? PlayId { get; set; }

        /// <summary>Not final: deferred, or unresolved + catalog_pending / episode_pending (retry the same key).</summary>
        public bool Final => Status != "deferred" && !(Status == "unresolved" && (Reason == "catalog_pending" || Reason == "episode_pending"));

        /// <summary>One of the statuses the API documents.</summary>
        public bool KnownStatus =>
            Status == "ok" || Status == "already" || Status == "unresolved" || Status == "conflict" || Status == "invalid" || Status == "deferred";
    }

    public sealed class WriteResponse
    {
        [JsonPropertyName("items")] public List<WriteItemResult>? Items { get; set; }
        [JsonPropertyName("complete")] public bool Complete { get; set; }
        [JsonPropertyName("dry_run")] public bool DryRun { get; set; }
    }

    /// <summary>Turns API answers into the decision core's completion outcomes.</summary>
    public static class CompletionOutcomes
    {
        /// <summary>A scrobble stop's answer.</summary>
        public static CompletionOutcome FromScrobble(ApiAnswer answer)
        {
            switch (answer.Kind)
            {
                case AnswerKind.Ok:
                    return answer.Headers.EventProcessed == true ? CompletionOutcome.Processed : CompletionOutcome.AdmittedUnprocessed;
                case AnswerKind.Retryable:
                case AnswerKind.Unauthorized: // refresh, then the same request
                    return CompletionOutcome.Retryable;
                case AnswerKind.LostAnswer:
                    return CompletionOutcome.LostAnswer;
                case AnswerKind.ReplayExpired:
                    return CompletionOutcome.ReplayExpired;
                case AnswerKind.IdempotencyMismatch:
                    return CompletionOutcome.Refused;
            }
            return answer.ErrorCode == "premium_required" ? CompletionOutcome.PremiumRequired : CompletionOutcome.Refused;
        }

        /// <summary>A history write carrying one completion as item <paramref name="index"/>.</summary>
        public static CompletionOutcome FromHistoryItem(ApiAnswer answer, int index)
        {
            switch (answer.Kind)
            {
                case AnswerKind.Ok:
                    // Only a well-formed acknowledgement of exactly this item counts; anything else is a malformed
                    // answer to a write that may have run (r24): a lost answer, so the same request is replayed.
                    WriteResponse? resp;
                    try
                    {
                        resp = answer.Json<WriteResponse>();
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        return CompletionOutcome.LostAnswer;
                    }
                    var matches = resp?.Items?.FindAll(i => i != null && i.Index == index);
                    if (matches == null || matches.Count != 1 || !matches[0].KnownStatus)
                    {
                        return CompletionOutcome.LostAnswer;
                    }
                    return matches[0].Final ? CompletionOutcome.Processed : CompletionOutcome.Retryable;
                case AnswerKind.Retryable:
                case AnswerKind.Unauthorized:
                    return CompletionOutcome.Retryable;
                case AnswerKind.LostAnswer:
                    return CompletionOutcome.LostAnswer;
                case AnswerKind.ReplayExpired:
                    return CompletionOutcome.ReplayExpired;
            }
            return CompletionOutcome.Refused;
        }
    }
}
