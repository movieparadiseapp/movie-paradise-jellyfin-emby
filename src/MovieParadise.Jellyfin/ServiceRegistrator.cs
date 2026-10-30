using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace MovieParadise.Jellyfin
{
    /// <summary>One sync service for the server: the hosted service the page API and the scheduled task share.</summary>
    public sealed class ServiceRegistrator : IPluginServiceRegistrator
    {
        public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
        {
            serviceCollection.AddSingleton<SyncHostService>();
            serviceCollection.AddHostedService(sp => sp.GetRequiredService<SyncHostService>());
        }
    }
}
