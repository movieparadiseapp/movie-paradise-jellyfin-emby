using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Services;
using MovieParadise.Sync.Engine;

namespace MovieParadise.Emby
{
    // ---- the person's own routes (P-8 on Emby: each user links themselves from the user-menu page) ---------------------

    [Route("/MovieParadise/Me/Status", "GET")]
    [Authenticated]
    public sealed class MeStatus : IReturn<MovieParadiseService.StatusDto> { }

    [Route("/MovieParadise/Me/Link", "POST")]
    [Authenticated]
    public sealed class MeLink : IReturn<MovieParadiseService.StatusDto> { }

    [Route("/MovieParadise/Me/Unlink", "POST")]
    [Authenticated]
    public sealed class MeUnlink : IReturn<MovieParadiseService.StatusDto> { }

    [Route("/MovieParadise/Me/Settings", "PUT")]
    [Authenticated]
    public sealed class MeSettings : IReturn<MovieParadiseService.StatusDto>
    {
        public bool SyncEnabled { get; set; } = true;
        public bool ServerToMp { get; set; } = true;
        public bool MpToServer { get; set; } = true;
        public bool? RatingsToServer { get; set; }
        public bool UnwatchToMp { get; set; }
        public bool ResumeToServer { get; set; }
        public bool ToWatch { get; set; }
    }

    [Route("/MovieParadise/Me/BringEarlierWatches", "POST")]
    [Authenticated]
    public sealed class MeBringEarlierWatches : IReturn<object> { }

    [Route("/MovieParadise/Me/ToWatch/Reset", "POST")]
    [Authenticated]
    public sealed class MeResetToWatch : IReturn<MovieParadiseService.StatusDto> { }

    // ---- the admin page's routes (an administrator acting for a chosen user) ---------------------------------------------

    [Route("/MovieParadise/Status", "GET")]
    [Authenticated]
    public sealed class AdminStatus : IReturn<MovieParadiseService.StatusPage> { }

    [Route("/MovieParadise/Users/{UserId}/Link", "POST")]
    [Authenticated]
    public sealed class AdminLink : IReturn<MovieParadiseService.StatusDto>
    {
        public string UserId { get; set; } = "";
    }

    [Route("/MovieParadise/Users/{UserId}/Unlink", "POST")]
    [Authenticated]
    public sealed class AdminUnlink : IReturn<MovieParadiseService.StatusDto>
    {
        public string UserId { get; set; } = "";
    }

    [Route("/MovieParadise/SyncNow", "POST")]
    [Authenticated]
    public sealed class AdminSyncNow : IReturnVoid { }

    /// <summary>
    /// The plugin's page API (Phase E2 item 8). The caller always comes from the request's authorization
    /// (IAuthorizationContext), never from a parameter: a "Me" route acts on the caller only, and an admin route needs the
    /// caller to be an administrator (403 otherwise) and validates the route's user against the server's users.
    /// </summary>
    public sealed class MovieParadiseService : IService, IRequiresRequest
    {
        private readonly IAuthorizationContext _auth;
        private readonly IUserManager _users;

        public MovieParadiseService(IAuthorizationContext auth, IUserManager users)
        {
            _auth = auth;
            _users = users;
        }

        public IRequest Request { get; set; } = null!;

        public sealed class StatusDto
        {
            public string State { get; set; } = "";
            public string? Username { get; set; }
            public string? UserCode { get; set; }
            public string? VerificationUri { get; set; }
            public DateTimeOffset? CodeExpiresAt { get; set; }
            public string? Failure { get; set; }

            /// <summary>Why the plugin could not start (D2); null while it runs.</summary>
            public string? StartupFailure { get; set; }
            public string Trakt { get; set; } = "";
            public UserSettings Settings { get; set; } = new UserSettings();
            public DateTimeOffset? LastPassAt { get; set; }
            public string? LastPassOutcome { get; set; }
            public int PendingReleases { get; set; }
            public int ReviewItems { get; set; }
            public int BaselineCount { get; set; }
            public string? ToWatch { get; set; }
        }

        public sealed class UserRow
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public StatusDto Status { get; set; } = new StatusDto();
        }

        public sealed class StatusPage
        {
            public bool ClientConfigured { get; set; }
            public List<UserRow> Users { get; set; } = new List<UserRow>();

            /// <summary>Why the plugin could not start (D2); null while it runs.</summary>
            public string? StartupFailure { get; set; }
        }

        // ---- Me ----------------------------------------------------------------------------------------------------------

        // Each handler authenticates the caller BEFORE anything else (401 without a usable user, even while starting).

        public object Get(MeStatus request)
        {
            var id = CallerId();
            // A start that failed says why (the page shows it); while it is only starting, Runtime() answers so.
            if (NotStarted() is { } failure)
            {
                return new StatusDto { StartupFailure = failure };
            }
            return Dto(Runtime().Status(id));
        }

        public object Post(MeLink request) => Link(CallerId());

        public object Post(MeUnlink request) => Unlink(CallerId());

        public object Put(MeSettings request)
        {
            var id = CallerId();
            Runtime().SaveSettingsAsync(id, Copy(request), CancellationToken.None).GetAwaiter().GetResult();
            return Dto(Runtime().Status(id));
        }

        public object Post(MeBringEarlierWatches request)
        {
            var id = CallerId();
            return new { brought = Runtime().BringEarlierWatches(id) };
        }

        public object Post(MeResetToWatch request)
        {
            var id = CallerId();
            Runtime().ResetToWatch(id);
            return Dto(Runtime().Status(id));
        }

        // ---- admin -------------------------------------------------------------------------------------------------------

        public object Get(AdminStatus request)
        {
            RequireAdmin();
            if (NotStarted() is { } failure)
            {
                return new StatusPage { StartupFailure = failure };
            }
            var runtime = Runtime();
            return new StatusPage
            {
                ClientConfigured = EntryPoint.Instance!.Options.ClientId.Length > 0,
                Users = _users.GetUsers(new UserQuery()).Items.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(u => new UserRow { Id = EmbyMapping.Id(u.InternalId), Name = u.Name, Status = Dto(runtime.Status(EmbyMapping.Id(u.InternalId))) }).ToList(),
            };
        }

        public object Post(AdminLink request) => Link(AdminTarget(request.UserId));

        public object Post(AdminUnlink request) => Unlink(AdminTarget(request.UserId));

        public void Post(AdminSyncNow request)
        {
            RequireAdmin();
            Runtime().WakeAll();
        }

        // ---- shared ------------------------------------------------------------------------------------------------------

        private object Link(string userId)
        {
            try
            {
                Runtime().Links.StartAsync(userId, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (LinkStartFailedException e)
            {
                throw new InvalidOperationException("Movie Paradise could not start the link (" + e.Reason + ")");
            }
            return Dto(Runtime().Status(userId));
        }

        private object Unlink(string userId)
        {
            Runtime().Links.UnlinkAsync(userId, CancellationToken.None).GetAwaiter().GetResult();
            return Dto(Runtime().Status(userId));
        }

        /// <summary>Why the plugin is not running when its start failed; null when it runs or is still starting.</summary>
        private static string? NotStarted() => EntryPoint.Instance?.Runtime == null ? EntryPoint.StartupFailure : null;

        private static SyncRuntime Runtime() =>
            EntryPoint.Instance?.Runtime ?? throw new InvalidOperationException("Movie Paradise is starting. Try again in a moment.");

        /// <summary>The authenticated caller (401 when the request carries no usable user).</summary>
        internal User Caller()
        {
            var info = _auth.GetAuthorizationInfo(Request);
            var user = info?.User ?? (info != null && info.UserId != 0 ? _users.GetUserById(info.UserId) : null);
            return user ?? throw new SecurityException("Movie Paradise needs a signed-in user.", SecurityExceptionType.Unauthenticated);
        }

        private string CallerId() => EmbyMapping.Id(Caller().InternalId);

        private void RequireAdmin()
        {
            if (Caller().Policy?.IsAdministrator != true)
            {
                throw new SecurityException("Only an administrator can manage other people's Movie Paradise links.", SecurityExceptionType.UserRestrictedFromFeature);
            }
        }

        /// <summary>The admin route's user, validated against the server's users.</summary>
        private string AdminTarget(string userId)
        {
            RequireAdmin();
            var id = EmbyMapping.ParseId(userId);
            if (id == null || _users.GetUserById(id.Value) == null)
            {
                throw new ArgumentException("No such user on this server.");
            }
            return EmbyMapping.Id(id.Value);
        }

        private static UserSettings Copy(MeSettings s) => new UserSettings
        {
            SyncEnabled = s.SyncEnabled, ServerToMp = s.ServerToMp, MpToServer = s.MpToServer, RatingsToServer = s.RatingsToServer, UnwatchToMp = s.UnwatchToMp,
            ResumeToServer = s.ResumeToServer, ToWatch = s.ToWatch,
        };

        private static StatusDto Dto(UserStatus s) => new StatusDto
        {
            State = s.State.ToString(), Username = s.Username, UserCode = s.Pending?.UserCode, VerificationUri = s.Pending?.VerificationUri,
            CodeExpiresAt = s.Pending?.ExpiresAt, Failure = s.Failure, Trakt = s.Trakt.ToString(), Settings = s.Settings, LastPassAt = s.LastPassAt,
            LastPassOutcome = s.LastPassOutcome, PendingReleases = s.PendingReleases, ReviewItems = s.ReviewItems, BaselineCount = s.BaselineCount,
            ToWatch = s.ToWatch,
        };
    }
}
