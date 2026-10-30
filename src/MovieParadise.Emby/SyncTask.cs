using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace MovieParadise.Emby
{
    /// <summary>"Movie Paradise sync" in Emby's scheduled tasks (Phase E2 item 10): runs every linked user's pass now.</summary>
    public sealed class SyncTask : IScheduledTask
    {
        public string Name => "Movie Paradise sync";

        public string Key => "MovieParadiseSync";

        public string Description => "Syncs every linked user with Movie Paradise now.";

        public string Category => "Movie Paradise";

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            EntryPoint.Instance?.Runtime?.WakeAll();
            progress.Report(100);
            return Task.CompletedTask;
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
        {
            new TaskTriggerInfo { Type = TaskTriggerInfo.TriggerInterval, IntervalTicks = TimeSpan.FromHours(6).Ticks },
        };
    }
}
