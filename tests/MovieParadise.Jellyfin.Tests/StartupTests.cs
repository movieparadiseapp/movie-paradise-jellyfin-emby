using System.Net.Http;
using System.Reflection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using MovieParadise.Jellyfin;
using MovieParadise.Sync.Api;
using MovieParadise.Sync.Core;
using MovieParadise.Sync.Engine;
using MovieParadise.Sync.Persistence;
using Xunit;

namespace MovieParadise.Jellyfin.Tests;

/// <summary>An interface whose calls go to one handler (event add/remove are calls too).</summary>
public class Stub<T> : DispatchProxy where T : class
{
    public Func<MethodInfo, object?[]?, object?> Handler = (m, _) => throw new NotSupportedException(m.Name);

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);

    public static T Create(Func<MethodInfo, object?[]?, object?> handler)
    {
        var proxy = Create<T, Stub<T>>();
        ((Stub<T>)(object)proxy).Handler = handler;
        return proxy;
    }
}

/// <summary>
/// D2 (Phase D package smoke): a hosted service that throws from its start stops the WHOLE Jellyfin server, which is how an
/// older plugin over a newer journal took the server down. A start that fails must log, say why on the plugin's page, and
/// leave the server running.
/// </summary>
public class StartupTests
{
    private static T Events<T>() where T : class =>
        Stub<T>.Create((m, _) => m.Name.StartsWith("add_", StringComparison.Ordinal) || m.Name.StartsWith("remove_", StringComparison.Ordinal)
            ? null
            : throw new NotSupportedException(m.Name));

    private static SyncHostService Service() => new SyncHostService(
        Events<ILibraryManager>(), Events<IUserManager>(), Events<IUserDataManager>(), Events<ISessionManager>(),
        Events<IApplicationPaths>(), Events<IServerApplicationHost>(), Events<IHttpClientFactory>(),
        NullLogger<SyncHostService>.Instance);

    [Fact]
    public async Task AStartThatFailsNeverThrowsIntoTheServerAndSaysWhy()
    {
        // No Plugin instance in this process: the start fails before anything is opened.
        Assert.Null(Plugin.Instance);
        var service = Service();

        await service.StartAsync(CancellationToken.None);

        Assert.Null(service.Runtime);
        Assert.Equal("the Movie Paradise plugin is not loaded", service.StartupFailure);
        // Stopping after a failed start is quiet too.
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ThePageReadsTheFailureInsteadOfWaitingForever()
    {
        var service = Service();
        await service.StartAsync(CancellationToken.None);
        var controller = new MovieParadiseController(service, Events<IUserManager>());

        var result = controller.Status();

        Assert.Null(result.Result); // a 200 with the page body, not the "still starting" 503
        Assert.Equal("the Movie Paradise plugin is not loaded", result.Value!.StartupFailure);
        Assert.Empty(result.Value.Users);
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
    public async Task ARuntimeThatStartedThenFailedCannotStartALoopAfterwards()
    {
        var runtime = StartedThenFailed(HostProfile.Jellyfin);
        var service = Service();
        typeof(SyncHostService).GetProperty("Runtime")!.SetValue(service, runtime);

        await service.StartAsync(CancellationToken.None); // fails (no Plugin instance): the failure handler cleans up

        Assert.Null(service.Runtime);
        runtime.Wake("person");
        Assert.Equal(0, Loops(runtime));
    }

    [Fact]
    public void BeforeAnyStartTheStatusIsStillStarting()
    {
        var controller = new MovieParadiseController(Service(), Events<IUserManager>());

        var result = controller.Status();

        var status = Assert.IsType<StatusCodeResult>(result.Result);
        Assert.Equal(503, status.StatusCode);
    }
}
