using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MovieParadise.Sync.Api
{
    /// <summary>A catalog title's identity (GET /v1/titles/{ref}): only what identity needs.</summary>
    public sealed class CatalogTitle
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("ids")] public MediaIds? Ids { get; set; }
    }

    public sealed class CatalogTitleAnswer
    {
        [JsonPropertyName("ref")] public string? Ref { get; set; }
        [JsonPropertyName("title")] public CatalogTitle? Title { get; set; }

        /// <summary>A well-formed answer with the title's mp id and type, or null.</summary>
        public static CatalogTitleAnswer? Read(byte[] body)
        {
            CatalogTitleAnswer? a;
            try
            {
                a = JsonSerializer.Deserialize<CatalogTitleAnswer>(body, Wire.Options);
            }
            catch (JsonException)
            {
                return null;
            }
            return a?.Title?.Ids != null && a.Title.Ids.Mp > 0 && (a.Title.Type == "movie" || a.Title.Type == "show") ? a : null;
        }
    }

    /// <summary>One catalog episode's identity.</summary>
    public sealed class CatalogEpisode
    {
        [JsonPropertyName("season")] public int Season { get; set; }
        [JsonPropertyName("number")] public int Number { get; set; }
        [JsonPropertyName("ids")] public MediaIds? Ids { get; set; }
    }

    /// <summary>A page of GET /v1/titles/{ref}/episodes.</summary>
    public sealed class CatalogEpisodePage
    {
        [JsonPropertyName("structure_epoch")] public long StructureEpoch { get; set; }
        [JsonPropertyName("items")] public List<CatalogEpisode>? Items { get; set; }
        [JsonPropertyName("next_cursor")] public string? NextCursor { get; set; }
        [JsonPropertyName("complete")] public bool Complete { get; set; }

        /// <summary>A well-formed page (every episode with its mp id; a cursor unless complete), or null.</summary>
        public static CatalogEpisodePage? Read(byte[] body)
        {
            CatalogEpisodePage? p;
            try
            {
                p = JsonSerializer.Deserialize<CatalogEpisodePage>(body, Wire.Options);
            }
            catch (JsonException)
            {
                return null;
            }
            if (p?.Items == null || (!p.Complete && string.IsNullOrEmpty(p.NextCursor)))
            {
                return null;
            }
            foreach (var e in p.Items)
            {
                if (e?.Ids == null || e.Ids.Mp <= 0)
                {
                    return null;
                }
            }
            return p;
        }
    }

    /// <summary>The answer of POST /v1/titles/{ref}/request (B9).</summary>
    public sealed class CatalogRequestAnswer
    {
        [JsonPropertyName("status")] public string Status { get; set; } = "";
        [JsonPropertyName("media_id")] public string? MediaId { get; set; }

        /// <summary>A well-formed answer (known carries its mp: id), or null.</summary>
        public static CatalogRequestAnswer? Read(byte[] body)
        {
            CatalogRequestAnswer? a;
            try
            {
                a = JsonSerializer.Deserialize<CatalogRequestAnswer>(body, Wire.Options);
            }
            catch (JsonException)
            {
                return null;
            }
            switch (a?.Status)
            {
                case "known":
                    return MpId(a.MediaId) > 0 ? a : null;
                case "pending":
                case "not_found":
                case "capped":
                case "ambiguous":
                    return a;
            }
            return null;
        }

        /// <summary>The number of an "mp:&lt;id&gt;" media id, 0 when it is not one.</summary>
        public static long MpId(string? mediaId) =>
            mediaId != null && mediaId.StartsWith("mp:", System.StringComparison.Ordinal)
                && long.TryParse(mediaId.Substring(3), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v)
                ? v : 0;
    }
}
