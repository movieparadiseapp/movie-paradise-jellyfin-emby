using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MovieParadise.Sync.Api
{
    /// <summary>A title's ids as the reads give them (api-v1.md "media").</summary>
    public sealed class MediaIds
    {
        [JsonPropertyName("mp")] public long Mp { get; set; }
        [JsonPropertyName("tmdb")] public long? Tmdb { get; set; }
        [JsonPropertyName("imdb")] public string? Imdb { get; set; }
        [JsonPropertyName("tvdb")] public long? Tvdb { get; set; }
    }

    /// <summary>The media object a change carries once (type movie or show).</summary>
    public sealed class Media
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("year")] public int? Year { get; set; }
        [JsonPropertyName("ids")] public MediaIds? Ids { get; set; }
    }

    /// <summary>One entity of a change-feed page (GET /v1/sync/changes): its complete current state, or a delete.</summary>
    public sealed class FeedChange
    {
        [JsonPropertyName("seq")] public long Seq { get; set; }
        [JsonPropertyName("entity")] public string Entity { get; set; } = "";
        [JsonPropertyName("op")] public string Op { get; set; } = "";
        [JsonPropertyName("media_id")] public long? MediaId { get; set; }
        [JsonPropertyName("list_id")] public long? ListId { get; set; }
        [JsonPropertyName("media")] public Media? Media { get; set; }
        [JsonPropertyName("state")] public JsonElement State { get; set; }
    }

    /// <summary>A change-feed page.</summary>
    public sealed class FeedPageBody
    {
        [JsonPropertyName("items")] public List<FeedChange>? Items { get; set; }
        [JsonPropertyName("next_cursor")] public string? NextCursor { get; set; }
        [JsonPropertyName("caught_up")] public bool CaughtUp { get; set; }
        [JsonPropertyName("as_of")] public DateTimeOffset? AsOf { get; set; }

        /// <summary>
        /// Parses and validates a 2xx page; null when it is not a well-formed page (treated like a lost answer: the
        /// same cursor is read again, nothing is stored). Every change is an upsert with a state object or a delete
        /// without one; a title change needs its media id.
        /// </summary>
        public static FeedPageBody? Read(byte[] body)
        {
            FeedPageBody? page;
            try
            {
                page = JsonSerializer.Deserialize<FeedPageBody>(body, Wire.Options);
            }
            catch (JsonException)
            {
                return null;
            }
            if (page?.Items == null || string.IsNullOrEmpty(page.NextCursor))
            {
                return null;
            }
            foreach (var c in page.Items)
            {
                if (c == null)
                {
                    return null;
                }
                var upsert = c.Op == "upsert";
                if (!upsert && c.Op != "delete")
                {
                    return null;
                }
                if (upsert ? c.State.ValueKind != JsonValueKind.Object : c.State.ValueKind != JsonValueKind.Null && c.State.ValueKind != JsonValueKind.Undefined)
                {
                    return null;
                }
                switch (c.Entity)
                {
                    case "title":
                        if (c.MediaId == null)
                        {
                            return null;
                        }
                        break;
                    default:
                        // lists, list items and any entity a later API adds: the replica keeps titles only.
                        break;
                }
            }
            return page;
        }
    }
}
