using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Persistence;

namespace MovieParadise.Sync.Engine
{
    /// <summary>Whether a server item is a given target, by exact identity.</summary>
    internal enum SameTarget
    {
        Yes,
        No,
        Unknown,
    }

    /// <summary>
    /// Server items against Movie Paradise targets, shared by the applier and the unwatch classifier (J1a): the applier's
    /// mapping and copy rules, and the strict checks a decision that discards work needs.
    /// </summary>
    internal static class TargetIdentity
    {
        internal static IEnumerable<(string Provider, string Value)> Pairs(ProviderIds ids)
        {
            if (ids.Tmdb != null)
            {
                yield return ("tmdb", ids.Tmdb.Value.ToString(CultureInfo.InvariantCulture));
            }
            if (ids.Imdb != null)
            {
                yield return ("imdb", ids.Imdb);
            }
            if (ids.Tvdb != null)
            {
                yield return ("tvdb", ids.Tvdb.Value.ToString(CultureInfo.InvariantCulture));
            }
        }

        /// <summary>The server items of a kind with at least one provider id naming this title (others may name other titles).</summary>
        internal static List<ServerItemRecord> Naming(ISqlTransaction tx, Scope scope, long media, string kind)
        {
            var found = new Dictionary<string, ServerItemRecord>(StringComparer.Ordinal);
            foreach (var (provider, value) in Replica.IdsOf(tx, scope, media))
            {
                foreach (var item in ServerItems.By(tx, kind, provider, value))
                {
                    found[item.ItemId] = item;
                }
            }
            return found.Values.OrderBy(i => i.ItemId, StringComparer.Ordinal).ToList();
        }

        /// <summary>The server items of a kind whose provider ids name this title and only this title (an id the replica does not know is allowed).</summary>
        internal static List<ServerItemRecord> Mapped(ISqlTransaction tx, Scope scope, long media, string kind)
        {
            var type = kind == "movie" ? "movie" : "show";
            return Naming(tx, scope, media, kind).Where(item => Pairs(item.Ids).All(p =>
            {
                var titles = Replica.TitlesBy(tx, scope, p.Provider, p.Value, type);
                return titles.Count == 0 || (titles.Count == 1 && titles[0] == media);
            })).OrderBy(i => i.ItemId, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// The server items that MAY be the same target (for holding work, never for discarding it): every movie item with an
        /// id naming the title, even when another of its ids names another title (r57 #3: only the strict check decides); for an
        /// episode, every episode item of every series with an id naming the show; and every recorded member of a pair of the
        /// target.
        /// </summary>
        internal static HashSet<string> Copies(ISqlTransaction tx, Scope scope, long title, long? episode, string targetKey)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (episode == null)
            {
                foreach (var item in Naming(tx, scope, title, "movie"))
                {
                    set.Add(item.ItemId);
                }
            }
            else
            {
                foreach (var series in Naming(tx, scope, title, "series"))
                {
                    foreach (var ep in ServerItems.EpisodesOf(tx, series.ItemId))
                    {
                        set.Add(ep.ItemId);
                    }
                }
            }
            foreach (var (key, target, _, _) in Baselines.OfTitle(tx, scope, title, "watched"))
            {
                if (target == targetKey)
                {
                    foreach (var member in ItemKeys.Members(tx, scope, key))
                    {
                        set.Add(member);
                    }
                }
            }
            return set;
        }

        /// <summary>
        /// STRICT movie identity (r56): Yes only when every id of the item names this title and only it in the replica; No when
        /// no id names it and an id names another title; anything else (an id the replica does not know, mixed answers, no ids)
        /// is Unknown.
        /// </summary>
        internal static SameTarget Movie(ISqlTransaction tx, Scope scope, ProviderIds ids, long title)
        {
            var answers = Pairs(ids).Select(p => Replica.TitlesBy(tx, scope, p.Provider, p.Value, "movie")).ToList();
            if (answers.Count == 0)
            {
                return SameTarget.Unknown;
            }
            if (answers.All(t => t.Count == 1 && t[0] == title))
            {
                return SameTarget.Yes;
            }
            if (answers.All(t => !t.Contains(title)) && answers.Any(t => t.Count > 0))
            {
                return SameTarget.No;
            }
            return SameTarget.Unknown;
        }

        /// <summary>
        /// Episode identity by the committed matcher on the show's stored complete index (within its usual freshness): the
        /// same catalog episode -> Yes, another -> No; no index, ambiguous or unresolved -> Unknown.
        /// </summary>
        internal static SameTarget Episode(ISqlTransaction tx, ServerItemRecord item, long show, long episode, DateTimeOffset now)
        {
            var index = Identity.Index(tx, show, now, null, Identity.IndexFor);
            if (index == null)
            {
                return SameTarget.Unknown;
            }
            var match = EpisodeMatcher.Match(new ServerEpisode(item.ItemId, item.Ids, null, null), index);
            if (match.Kind != EpisodeMatchKind.Matched)
            {
                return SameTarget.Unknown;
            }
            return match.Episode!.MpId == episode ? SameTarget.Yes : SameTarget.No;
        }
    }
}
