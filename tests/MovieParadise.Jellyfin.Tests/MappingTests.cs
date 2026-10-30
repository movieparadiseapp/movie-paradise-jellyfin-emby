using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MovieParadise.Jellyfin;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using Xunit;

namespace MovieParadise.Jellyfin.Tests;

/// <summary>Phase J2: Jellyfin's items, user data, saves and settings as the engine needs them.</summary>
public class MappingTests
{
    private static readonly Guid User = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void ProviderIdsAreParsedStrictly()
    {
        var ids = JellyfinMapping.Ids(new Dictionary<string, string> { ["Tmdb"] = "550", ["imdb"] = "tt0137523", ["Tvdb"] = "12a" });
        Assert.Equal((550L, "tt0137523", (long?)null), (ids.Tmdb!.Value, ids.Imdb, ids.Tvdb));
        Assert.Null(JellyfinMapping.Ids(new Dictionary<string, string> { ["Imdb"] = "nm0000093" }).Imdb);
        Assert.True(JellyfinMapping.Ids(null).IsEmpty);
    }

    [Fact]
    public void AMovieAndAnEpisodeAreViewedWithTheirUserData()
    {
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "550" }, RunTimeTicks = TimeSpan.FromMinutes(139).Ticks };
        // Jellyfin derives Likes from Rating (and a thumbs setter overwrites Rating, Phase S): only the rating is set here.
        var data = new UserItemData { Key = "k", Played = true, PlayCount = 2, LastPlayedDate = new DateTime(2026, 10, 1, 20, 0, 0, DateTimeKind.Utc), IsFavorite = true, Rating = 8, PlaybackPositionTicks = 10 };
        var view = JellyfinMapping.View(movie, data)!;
        Assert.Equal((ServerItemKind.Movie, movie.Id.ToString("N"), 550L), (view.Kind, view.ItemId, view.Ids.Tmdb!.Value));
        Assert.Equal((true, 2, true, 8.0, data.Likes), (view.UserData!.Played, view.UserData.PlayCount, view.UserData.IsFavorite, view.UserData.Rating!.Value, view.UserData.Likes));
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 20, 0, 0, TimeSpan.Zero), view.UserData.LastPlayedDate);

        var seriesId = Guid.NewGuid();
        var episode = new Episode
        {
            Id = Guid.NewGuid(), SeriesId = seriesId, ParentIndexNumber = 1, IndexNumber = 2, IndexNumberEnd = 3,
            ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "9002" },
        };
        var ev = JellyfinMapping.View(episode, null, _ => new Dictionary<string, string> { ["Tvdb"] = "121361" })!;
        Assert.Equal((ServerItemKind.Episode, seriesId.ToString("N"), 1, 2, 3, 9002L), (ev.Kind, ev.SeriesItemId, ev.Season!.Value, ev.Number!.Value, ev.NumberEnd!.Value, ev.Ids.Tvdb!.Value));
        Assert.Equal(121361L, ev.SeriesIds.Tvdb);
        Assert.Null(ev.UserData);
        // A two-episode file carries the first episode's ids only: the second has none (reported, never sent).
        var covered = JellyfinMapping.Covered(episode);
        Assert.Equal(2, covered.Count);
        Assert.Equal(9002L, covered[0]!.Tvdb);
        Assert.Null(covered[1]);
        Assert.Null(JellyfinMapping.View(new Folder { Id = Guid.NewGuid() }, null));
    }

    [Fact]
    public void AChangeTouchesOnlyItsFields()
    {
        var d = new UserItemData { Key = "k", Played = true, PlayCount = 3, LastPlayedDate = DateTime.UtcNow, IsFavorite = false, Rating = 7, PlaybackPositionTicks = 5 };
        JellyfinMapping.Apply(d, new UserDataChange { IsFavorite = true, ClearRating = true });
        Assert.Equal((true, 3, true, (double?)null, 5L), (d.Played, d.PlayCount, d.IsFavorite, d.Rating, d.PlaybackPositionTicks));
        JellyfinMapping.Apply(d, new UserDataChange { Played = false, ClearLastPlayedDate = true });
        Assert.Equal((false, (DateTime?)null), (d.Played, d.LastPlayedDate));
        JellyfinMapping.Apply(d, new UserDataChange { Played = true, PlayCount = 1, LastPlayedDate = new DateTimeOffset(2026, 10, 2, 1, 0, 0, TimeSpan.FromHours(3)) });
        Assert.Equal(new DateTime(2026, 10, 1, 22, 0, 0, DateTimeKind.Utc), d.LastPlayedDate);
    }

    [Theory]
    [InlineData(UserDataSaveReason.TogglePlayed, SaveReason.TogglePlayed)]
    [InlineData(UserDataSaveReason.UpdateUserRating, SaveReason.UpdateUserRating)]
    [InlineData(UserDataSaveReason.UpdateUserData, SaveReason.UpdateUserData)]
    [InlineData(UserDataSaveReason.Import, SaveReason.Import)]
    [InlineData(UserDataSaveReason.PlaybackFinished, SaveReason.PlaybackFinished)]
    public void SaveReasonsMapOneToOne(UserDataSaveReason jellyfin, SaveReason engine) => Assert.Equal(engine, JellyfinMapping.Reason(jellyfin));

    // Our own save, by operation: the scope is seen by a synchronous callback on the same flow, never by another flow, and ends.
    [Fact]
    public async Task OwnSavesAreSeenOnlyInsideTheirScope()
    {
        var ids = new[] { Guid.NewGuid() };
        IReadOnlyList<Guid>? inside = null, elsewhere = new[] { Guid.Empty };
        var gate = new ManualResetEventSlim();
        var other = Task.Run(() =>
        {
            gate.Wait();
            elsewhere = OwnSaves.Current;
        });
        using (OwnSaves.Begin(ids))
        {
            inside = OwnSaves.Current;
            gate.Set();
            await other;
        }
        Assert.Same(ids, inside);
        Assert.Null(elsewhere);
        Assert.Null(OwnSaves.Current);
    }

    [Fact]
    public void TraktSettingsAreReadStrictly()
    {
        var user = User.ToString("N");
        string Xml(string users) => "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\"><TraktUsers>" + users + "</TraktUsers></PluginConfiguration>";
        Assert.Equal(TraktGate.Clear, TraktXml.Parse(Xml(""), user));
        Assert.Equal(TraktGate.Clear, TraktXml.Parse(Xml("<TraktUser><LinkedMbUserId>" + Guid.NewGuid() + "</LinkedMbUserId><AccessToken>x</AccessToken></TraktUser>"), user));
        Assert.Equal(TraktGate.Blocked, TraktXml.Parse(Xml("<TraktUser><LinkedMbUserId>" + User + "</LinkedMbUserId><AccessToken>x</AccessToken></TraktUser>"), user));
        Assert.Equal(TraktGate.Clear, TraktXml.Parse(Xml("<TraktUser><LinkedMbUserId>" + User + "</LinkedMbUserId><AccessToken></AccessToken></TraktUser>"), user));
        Assert.Equal(TraktGate.Unknown, TraktXml.Parse("<PluginConfiguration><Users/></PluginConfiguration>", user)); // a shape this check does not know
        Assert.Equal(TraktGate.Unknown, TraktXml.Parse(Xml("<Someone><LinkedMbUserId>" + User + "</LinkedMbUserId></Someone>"), user));
        Assert.Equal(TraktGate.Unknown, TraktXml.Parse("<not xml", user));
        Assert.Equal(TraktGate.Clear, TraktXml.Read(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid() + ".xml"), user));
        // r63: the known root only; a TraktUser without its AccessToken element is a shape this check does not know.
        Assert.Equal(TraktGate.Unknown, TraktXml.Parse("<Other><TraktUsers/></Other>", user));
        Assert.Equal(TraktGate.Unknown, TraktXml.Parse(Xml("<TraktUser><LinkedMbUserId>" + User + "</LinkedMbUserId><Token>x</Token></TraktUser>"), user));
        Assert.Equal(TraktGate.Unknown, TraktXml.Parse(Xml("<TraktUser><LinkedMbUserId>" + Guid.NewGuid() + "</LinkedMbUserId></TraktUser>"), user));
    }

    // r63: a configurations folder the server cannot read is not "no Trakt" (Unix permissions: the servers run on Linux here).
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void AnUnreadableTraktFolderBlocks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mp-trakt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "Trakt.xml"), "<PluginConfiguration><TraktUsers/></PluginConfiguration>");
            File.SetUnixFileMode(dir, UnixFileMode.None);
            Assert.Equal(TraktGate.Unknown, TraktXml.Read(Path.Combine(dir, "Trakt.xml"), User.ToString("N")));
        }
        finally
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(dir, true);
        }
    }

    // r63: a user playing as an additional participant of another user's session is playing.
    [Fact]
    public void AdditionalSessionUsersArePlaying()
    {
        var item = Guid.NewGuid();
        var main = Guid.NewGuid();
        var guest = Guid.NewGuid();
        var session = new MediaBrowser.Controller.Session.SessionInfo(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
        {
            UserId = main,
            AdditionalUsers = new[] { new MediaBrowser.Model.Session.SessionUserInfo { UserId = guest } },
            NowPlayingItem = new MediaBrowser.Model.Dto.BaseItemDto { Id = item },
        };
        var items = new[] { item.ToString("N") };
        Assert.True(JellyfinMediaServer.Playing(new[] { session }, main, items));
        Assert.True(JellyfinMediaServer.Playing(new[] { session }, guest, items));
        Assert.False(JellyfinMediaServer.Playing(new[] { session }, Guid.NewGuid(), items));
        Assert.False(JellyfinMediaServer.Playing(new[] { session }, guest, new[] { Guid.NewGuid().ToString("N") }));
    }

    [Fact]
    public void PauseAndResumeComeFromIsPausedTransitions()
    {
        var p = new PlaybackStates();
        Assert.Equal(PlaybackEventKind.Started, p.Start("s"));
        Assert.Equal(PlaybackEventKind.Progress, p.Progress("s", false));
        Assert.Equal(PlaybackEventKind.Paused, p.Progress("s", true));
        Assert.Equal(PlaybackEventKind.Progress, p.Progress("s", true));
        Assert.Equal(PlaybackEventKind.Resumed, p.Progress("s", false));
        Assert.Equal(PlaybackEventKind.Paused, p.Progress("t", true)); // another session, independently
        Assert.Equal(PlaybackEventKind.Stopped, p.Stop("s"));
    }
}
