using System.Reflection;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Users;
using Xunit;

namespace MovieParadise.Emby.Host.Tests;

/// <summary>An interface stand-in: each call is answered by <see cref="Handler"/> (a missing answer fails the test).</summary>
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

/// <summary>Phase E2 item 8: the page API's negative authorization cases.</summary>
public class ServiceAuthTests
{
    private static User Person(long id, bool admin) => new User { InternalId = id, Name = "p" + id, Policy = new UserPolicy { IsAdministrator = admin } };

    private static MovieParadiseService Service(User? caller, params User[] users)
    {
        var auth = Stub<IAuthorizationContext>.Create((m, args) => m.Name == "GetAuthorizationInfo"
            ? (caller == null ? null : new AuthorizationInfo { User = caller }) : throw new NotSupportedException(m.Name));
        var all = users.Concat(caller == null ? Array.Empty<User>() : new[] { caller }).ToDictionary(u => u.InternalId);
        var userManager = Stub<IUserManager>.Create((m, args) => m.Name == "GetUserById" && args?.Length == 1 && args[0] is long id
            ? (all.TryGetValue(id, out var u) ? u : null) : throw new NotSupportedException(m.Name));
        return new MovieParadiseService(auth, userManager) { Request = Stub<IRequest>.Create((m, _) => null) };
    }

    [Fact]
    public void AnOrdinaryUserIsRefusedOnEveryAdminRoute()
    {
        var service = Service(Person(1, admin: false), Person(2, admin: false));
        foreach (var call in new Action[]
        {
            () => service.Get(new AdminStatus()),
            () => service.Post(new AdminLink { UserId = "2" }),
            () => service.Post(new AdminUnlink { UserId = "2" }),
            () => service.Post(new AdminSyncNow()),
        })
        {
            var e = Assert.Throws<SecurityException>(call);
            Assert.Equal(SecurityExceptionType.UserRestrictedFromFeature, e.SecurityExceptionType);
        }
    }

    [Fact]
    public void ARequestWithoutAUsableUserIsUnauthenticated()
    {
        var service = Service(null);
        foreach (var call in new Action[] { () => service.Get(new MeStatus()), () => service.Post(new MeLink()), () => service.Get(new AdminStatus()) })
        {
            Assert.Equal(SecurityExceptionType.Unauthenticated, Assert.Throws<SecurityException>(call).SecurityExceptionType);
        }
    }

    [Fact]
    public void AnAdministratorCannotActForAUserTheServerDoesNotHave()
    {
        var service = Service(Person(1, admin: true));
        Assert.Throws<ArgumentException>(() => service.Post(new AdminLink { UserId = "999" }));
        Assert.Throws<ArgumentException>(() => service.Post(new AdminUnlink { UserId = "not-a-number" }));
    }

    // A self route acts on the caller only: its request carries no user id a caller could forge.
    [Fact]
    public void TheSelfRoutesTakeNoUserIdFromTheRequest()
    {
        var self = typeof(MovieParadiseService).Assembly.GetTypes().Where(t => t.Name.StartsWith("Me", StringComparison.Ordinal) && t.GetCustomAttributes<RouteAttribute>().Any()).ToList();
        Assert.Equal(6, self.Count);
        Assert.All(self, t => Assert.DoesNotContain(t.GetProperties(), p => p.Name.Contains("User", StringComparison.OrdinalIgnoreCase)));
        Assert.All(self, t => Assert.All(t.GetCustomAttributes<RouteAttribute>(), r => Assert.StartsWith("/MovieParadise/Me/", r.Path)));
    }
}
