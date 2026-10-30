using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Users;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using System.Net.Http;
using System.Reflection;
using Xunit;

namespace MovieParadise.Emby.Host.Tests;

/// <summary>
/// D2 (Phase D package smoke): a plugin that cannot start must say why on its pages, not "starting" forever, and must never
/// throw into the server. The failure is per process (a static of the entry point), so these tests do not run alongside
/// other users of it.
/// </summary>
[Collection("EntryPointStartup")]
public class StartupTests : IDisposable
{
    public StartupTests() => EntryPoint.ResetStartupFailureForTests();

    public void Dispose() => EntryPoint.ResetStartupFailureForTests();

    private static T Events<T>() where T : class =>
        Stub<T>.Create((m, _) => m.Name.StartsWith("add_", StringComparison.Ordinal) || m.Name.StartsWith("remove_", StringComparison.Ordinal)
            ? null
            : throw new NotSupportedException(m.Name));

    private static EntryPoint FailingEntryPoint()
    {
        var logger = Stub<ILogger>.Create((_, _) => null);
        return new EntryPoint(Events<ILibraryManager>(), Events<IUserManager>(), Events<IUserDataManager>(), Events<ISessionManager>(),
            Events<IPlaylistManager>(), Events<IServerApplicationHost>(), Stub<ILogManager>.Create((_, _) => logger));
    }

    private static MovieParadiseService Service(User caller)
    {
        var auth = Stub<IAuthorizationContext>.Create((m, _) => m.Name == "GetAuthorizationInfo"
            ? new AuthorizationInfo { User = caller } : throw new NotSupportedException(m.Name));
        var users = Stub<IUserManager>.Create((m, args) => m.Name == "GetUserById" ? caller : throw new NotSupportedException(m.Name));
        return new MovieParadiseService(auth, users) { Request = Stub<IRequest>.Create((_, _) => null) };
    }

    private static User Person(bool admin) => new User { InternalId = 1, Name = "p1", Policy = new UserPolicy { IsAdministrator = admin } };

    [Fact]
    public void AStartThatFailsIsLoggedAndKeptWithoutThrowing()
    {
        // No Plugin instance in this process: Run fails before anything is opened, and returns normally.
        var entry = FailingEntryPoint();
        entry.Run();

        Assert.Null(entry.Runtime);
        Assert.Equal("the Movie Paradise plugin is not loaded", EntryPoint.StartupFailure);
    }

    [Fact]
    public void BothPagesReadTheFailureInsteadOfWaitingForever()
    {
        FailingEntryPoint().Run();

        var page = Assert.IsType<MovieParadiseService.StatusPage>(Service(Person(admin: true)).Get(new AdminStatus()));
        Assert.Equal("the Movie Paradise plugin is not loaded", page.StartupFailure);
        Assert.Empty(page.Users);

        var mine = Assert.IsType<MovieParadiseService.StatusDto>(Service(Person(admin: false)).Get(new MeStatus()));
        Assert.Equal("the Movie Paradise plugin is not loaded", mine.StartupFailure);
    }

    /// <summary>A journal whose every read fails (the start's owner read, here).</summary>
    private sealed class FailingJournal : ISqlDatabase
    {
        public ISqlTransaction Begin() => new Tx();

        private sealed class Tx : ISqlTransaction
        {
            public int Execute(string sql, params object?[] args) => 0;
            public IReadOnlyList<SqlRow> Query(string sql, params object?[] args) => throw new IOException("the journal could not be read");
            public void Commit() { }
            public void Dispose() { }
        }
    }

    private static int Loops(SyncRuntime runtime) =>
        ((System.Collections.ICollection)typeof(SyncRuntime).GetField("_loops", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runtime)!).Count;

    private static SyncRuntime StartedThenFailed(HostProfile profile)
    {
        var runtime = new SyncRuntime(new FailingJournal(), Events<IMediaServerHost>(),
            new PlatformTransport(new HttpClient(), new Uri("https://example.invalid/"), "test"), () => new LinkOptions(), profile, "test");
        Assert.Throws<IOException>(runtime.Start); // it already accepts wakes when the owner read fails
        return runtime;
    }

    // r97: a callback already in flight holds the runtime the failed start created; once the start has failed it must not
    // be able to start a sync loop with it.
    [Fact]
    public void ARuntimeThatStartedThenFailedCannotStartALoopAfterwards()
    {
        var runtime = StartedThenFailed(HostProfile.Emby);
        var entry = FailingEntryPoint();
        typeof(EntryPoint).GetProperty("Runtime")!.SetValue(entry, runtime);

        entry.Run(); // fails (no Plugin instance): the failure handler cleans up

        Assert.Null(entry.Runtime);
        runtime.Wake("person");
        Assert.Equal(0, Loops(runtime));
    }

    [Fact]
    public void WithoutAFailureTheStatusIsStillStarting()
    {
        var e = Assert.Throws<InvalidOperationException>(() => Service(Person(admin: false)).Get(new MeStatus()));
        Assert.Contains("starting", e.Message, StringComparison.Ordinal);
    }
}
