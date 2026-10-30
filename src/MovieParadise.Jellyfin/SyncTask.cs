using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace MovieParadise.Jellyfin
{
    /// <summary>"Movie Paradise sync" in Jellyfin's scheduled tasks (Phase J2 #8): runs every linked user's pass now.</summary>
    public sealed class SyncTask : IScheduledTask
    {
        private readonly SyncHostService _service;

        public SyncTask(SyncHostService service)
        {
            _service = service;
        }

        public string Name => "Movie Paradise sync";

        public string Key => "MovieParadiseSync";

        public string Description => "Syncs every linked user with Movie Paradise now.";

        public string Category => "Movie Paradise";

        public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
        {
            _service.Runtime?.WakeAll();
            progress.Report(100);
            return Task.CompletedTask;
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(6).Ticks },
        };
    }
}
