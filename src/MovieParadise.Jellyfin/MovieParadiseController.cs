using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using MovieParadise.Sync.Engine;

namespace MovieParadise.Jellyfin
{
    /// <summary>
    /// The plugin's page API (Phase J2 #6). Jellyfin's plugin pages are admin-only (P-8, Phase S): the admin acts for a chosen
    /// user, whose id comes from the route and is validated against the server's users, never from a body.
    /// </summary>
    [ApiController]
    [Route("MovieParadise")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public sealed class MovieParadiseController : ControllerBase
    {
        private readonly SyncHostService _service;
        private readonly IUserManager _users;

        public MovieParadiseController(SyncHostService service, IUserManager users)
        {
            _service = service;
            _users = users;
        }

        public sealed class UserRow
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public StatusDto Status { get; set; } = new StatusDto();
        }

        public sealed class StatusDto
        {
            public string State { get; set; } = "";
            public string? Username { get; set; }
            public string? UserCode { get; set; }
            public string? VerificationUri { get; set; }
            public DateTimeOffset? CodeExpiresAt { get; set; }
            public string? Failure { get; set; }
            public string Trakt { get; set; } = "";
            public UserSettings Settings { get; set; } = new UserSettings();
            public DateTimeOffset? LastPassAt { get; set; }
            public string? LastPassOutcome { get; set; }
            public int PendingReleases { get; set; }
            public int ReviewItems { get; set; }
            public int BaselineCount { get; set; }
        }

        public sealed class StatusPage
        {
            public bool ClientConfigured { get; set; }
            public List<UserRow> Users { get; set; } = new List<UserRow>();

            /// <summary>Why the plugin could not start (D2); null while it runs.</summary>
            public string? StartupFailure { get; set; }
        }

        [HttpGet("Status")]
        public ActionResult<StatusPage> Status()
        {
            var runtime = _service.Runtime;
            if (runtime == null)
            {
                // Not running: a start that failed says why (the page shows it); otherwise it is still starting.
                return _service.StartupFailure is { } failure
                    ? new StatusPage { StartupFailure = failure }
                    : StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            return new StatusPage
            {
                ClientConfigured = _service.Options.ClientId.Length > 0,
                Users = _users.GetUsers().OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
                    .Select(u => new UserRow { Id = JellyfinMapping.Id(u.Id), Name = u.Username, Status = Dto(runtime.Status(JellyfinMapping.Id(u.Id))) }).ToList(),
            };
        }

        [HttpGet("Users/{userId}")]
        public ActionResult<StatusDto> UserStatus([FromRoute] string userId) =>
            Act(userId, (rt, id) => Dto(rt.Status(id)));

        [HttpPost("Users/{userId}/Link")]
        public async Task<ActionResult<StatusDto>> Link([FromRoute] string userId, CancellationToken ct)
        {
            var (rt, id, error) = Resolve(userId);
            if (error != null)
            {
                return error;
            }
            try
            {
                await rt!.Links.StartAsync(id!, ct).ConfigureAwait(false);
            }
            catch (LinkStartFailedException e)
            {
                return StatusCode(StatusCodes.Status502BadGateway, new { error = e.Reason });
            }
            return Dto(rt.Status(id!));
        }

        [HttpPost("Users/{userId}/Unlink")]
        public async Task<ActionResult<StatusDto>> Unlink([FromRoute] string userId, CancellationToken ct)
        {
            var (rt, id, error) = Resolve(userId);
            if (error != null)
            {
                return error;
            }
            await rt!.Links.UnlinkAsync(id!, ct).ConfigureAwait(false);
            return Dto(rt.Status(id!));
        }

        [HttpPut("Users/{userId}/Settings")]
        public async Task<ActionResult<StatusDto>> Settings([FromRoute] string userId, [FromBody] UserSettings settings, CancellationToken ct)
        {
            var (rt, id, error) = Resolve(userId);
            if (error != null)
            {
                return error;
            }
            await rt!.SaveSettingsAsync(id!, settings, ct).ConfigureAwait(false);
            return Dto(rt.Status(id!));
        }

        [HttpPost("Users/{userId}/BringEarlierWatches")]
        public ActionResult<object> BringEarlierWatches([FromRoute] string userId) =>
            Act(userId, (rt, id) => (object)new { brought = rt.BringEarlierWatches(id) });

        [HttpPost("SyncNow")]
        public ActionResult SyncNow()
        {
            _service.Runtime?.WakeAll();
            return NoContent();
        }

        private ActionResult<T> Act<T>(string userId, Func<SyncRuntime, string, T> work)
        {
            var (rt, id, error) = Resolve(userId);
            return error ?? (ActionResult<T>)work(rt!, id!);
        }

        /// <summary>The runtime and the route's user, validated against the server's users.</summary>
        private (SyncRuntime? Runtime, string? Id, ActionResult? Error) Resolve(string userId)
        {
            var runtime = _service.Runtime;
            if (runtime == null)
            {
                return (null, null, StatusCode(StatusCodes.Status503ServiceUnavailable));
            }
            if (!Guid.TryParse(userId, out var guid) || _users.GetUserById(guid) == null)
            {
                return (null, null, NotFound());
            }
            return (runtime, JellyfinMapping.Id(guid), null);
        }

        private static StatusDto Dto(UserStatus s) => new StatusDto
        {
            State = s.State.ToString(), Username = s.Username, UserCode = s.Pending?.UserCode, VerificationUri = s.Pending?.VerificationUri,
            CodeExpiresAt = s.Pending?.ExpiresAt, Failure = s.Failure, Trakt = s.Trakt.ToString(), Settings = s.Settings, LastPassAt = s.LastPassAt,
            LastPassOutcome = s.LastPassOutcome, PendingReleases = s.PendingReleases, ReviewItems = s.ReviewItems, BaselineCount = s.BaselineCount,
        };
    }
}
