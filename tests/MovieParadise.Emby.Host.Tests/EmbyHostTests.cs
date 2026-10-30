using System.Reflection;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using Xunit;

namespace MovieParadise.Emby.Host.Tests;

/// <summary>Phase E2: the Emby host's packaging, mapping and rules.</summary>
public class EmbyHostTests
{
    // A-S1: Emby loads only the plugin's own assembly, so nothing of ours may be a separate DLL it must resolve.
    [Fact]
    public void ThePluginIsOneAssemblyWithTheEngineInside()
    {
        var plugin = typeof(Plugin).Assembly;
        var references = plugin.GetReferencedAssemblies().Select(a => a.Name!).ToList();
        Assert.DoesNotContain(references, n => n.StartsWith("MovieParadise", StringComparison.Ordinal));
        Assert.All(references, n => Assert.True(
            n == "netstandard" || n.StartsWith("MediaBrowser.", StringComparison.Ordinal) || n.StartsWith("Emby.", StringComparison.Ordinal)
            || n.StartsWith("System.", StringComparison.Ordinal) || n.StartsWith("SQLitePCL", StringComparison.Ordinal), n + " is not provided by the server"));
        Assert.NotNull(plugin.GetType("MovieParadise.Sync.Engine.SyncRuntime"));
        Assert.NotNull(plugin.GetType("MovieParadise.Sync.EmbySqlite.EmbyJournal"));
        Assert.Contains("MovieParadise.Emby.Pages.user.js", plugin.GetManifestResourceNames());
    }

    [Fact]
    public void ProviderIdsAreParsedStrictly()
    {
        var ids = EmbyMapping.Ids(new Dictionary<string, string> { ["tmdb"] = "550", ["Imdb"] = "tt0137523", ["Tvdb"] = "12a" });
        Assert.Equal((550L, "tt0137523", (long?)null), (ids.Tmdb!.Value, ids.Imdb, ids.Tvdb));
        Assert.Null(EmbyMapping.Ids(new Dictionary<string, string> { ["Imdb"] = "0137523" }).Imdb);
        Assert.True(EmbyMapping.Ids(null).IsEmpty);
        Assert.Equal(42L, EmbyMapping.ParseId("42"));
        Assert.Null(EmbyMapping.ParseId("-1"));
    }

    private static Movie Movie(long id, params (string Key, string Value)[] ids)
    {
        var m = new Movie { InternalId = id, ProviderIds = new ProviderIdDictionary() };
        foreach (var (k, v) in ids)
        {
            m.ProviderIds[k] = v;
        }
        return m;
    }

    // E-e: one "mark played" saves every alternate version; versions must carry exactly the same strict ids.
    [Fact]
    public void AlternateVersionsAgreeOnlyWithExactlyTheSameIds()
    {
        var a = Movie(1, ("Tmdb", "550"), ("Imdb", "tt0137523"));
        var same = Movie(2, ("Tmdb", "550"), ("Imdb", "tt0137523"));
        var other = Movie(3, ("Tmdb", "551"));
        var bare = Movie(4);
        var items = new Dictionary<long, Movie> { [1] = a, [2] = same, [3] = other, [4] = bare };
        MediaBrowser.Controller.Entities.BaseItem? ById(long id) => items.TryGetValue(id, out var m) ? m : null;
        Assert.True(EmbyMapping.VersionsAgree(a, new long[] { 1, 2 }, ById));
        Assert.True(EmbyMapping.VersionsAgree(a, Array.Empty<long>(), ById));
        Assert.False(EmbyMapping.VersionsAgree(a, new long[] { 1, 3 }, ById));
        Assert.False(EmbyMapping.VersionsAgree(a, new long[] { 4 }, ById)); // a version without ids
        Assert.False(EmbyMapping.VersionsAgree(a, new long[] { 9 }, ById)); // a version that cannot be read
        Assert.False(EmbyMapping.VersionsAgree(bare, new long[] { 1 }, ById));
    }

    private sealed class TraktUser
    {
        public string? AccessToken { get; set; }
        public bool PostWatchedHistory { get; set; }
    }

    private sealed class OtherShape
    {
        public int AccessToken { get; set; }
    }

    // P-6 on Emby: the typed user setting "trakt".
    [Fact]
    public void TheTraktSettingDecidesClearBlockedOrUnknown()
    {
        Assert.Equal(TraktGate.Clear, TraktSetting.Classify(false, null)); // the Trakt plugin is not installed
        Assert.Equal(TraktGate.Clear, TraktSetting.Classify(true, null));
        Assert.Equal(TraktGate.Clear, TraktSetting.Classify(true, new TraktUser { AccessToken = "", PostWatchedHistory = true }));
        Assert.Equal(TraktGate.Blocked, TraktSetting.Classify(true, new TraktUser { AccessToken = "t", PostWatchedHistory = false }));
        Assert.Equal(TraktGate.Unknown, TraktSetting.Classify(true, new OtherShape()));
        Assert.Equal(TraktGate.Unknown, TraktSetting.Classify(true, new object()));
    }

    [Fact]
    public void ActivePlaysLeaveOnlyOnTheirStop()
    {
        var plays = new ActivePlays();
        plays.Seen(1, "p1");
        plays.Seen(1, "p2");
        plays.Seen(2, "p3");
        plays.Stopped(1, "p2");
        Assert.Equal(new[] { "p1" }, plays.Of(1));
        Assert.Equal(new[] { "p3" }, plays.Of(2));
    }

    [Fact]
    public void PauseAndResumeAreTransitionsPerPlay()
    {
        var s = new PlaybackStates();
        Assert.Equal(PlaybackEventKind.Started, s.Start("a"));
        Assert.Equal(PlaybackEventKind.Paused, s.Progress("a", true));
        Assert.Equal(PlaybackEventKind.Progress, s.Progress("a", true));
        Assert.Equal(PlaybackEventKind.Resumed, s.Progress("a", false));
        Assert.Equal(PlaybackEventKind.Stopped, s.Stop("a"));
    }

    [Fact]
    public void SaveReasonsMapAndOurOwnSavesUseAnEmbyReason()
    {
        Assert.Equal(SaveReason.TogglePlayed, EmbyMapping.Reason(UserDataSaveReason.TogglePlayed));
        Assert.Equal(SaveReason.Import, EmbyMapping.Reason(UserDataSaveReason.Import));
        // Emby 4.9's enum gives UpdateHideFromResume the same value as Import (6): both are non-exportable Import here.
        Assert.Equal(SaveReason.Import, EmbyMapping.Reason(UserDataSaveReason.UpdateHideFromResume));
        Assert.Equal(SaveReason.Other, EmbyMapping.Reason((UserDataSaveReason)99));
        Assert.Equal(UserDataSaveReason.TogglePlayed, EmbyMapping.SaveReasonOf(new UserDataChange { Played = true }));
        Assert.Equal(UserDataSaveReason.UpdateUserRating, EmbyMapping.SaveReasonOf(new UserDataChange { IsFavorite = true }));
    }

    [Fact]
    public void TheEmbyProfileKeepsResumeAndRatingsOff()
    {
        var clamped = new UserSettings { ResumeToServer = true, RatingsToServer = true, ToWatch = true }.Clamp(HostProfile.Emby);
        Assert.Equal((false, false, true), (clamped.ResumeToServer, clamped.RatingsToServer!.Value, clamped.ToWatch));
    }
}
