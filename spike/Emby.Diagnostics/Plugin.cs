using System;
using System.Collections.Generic;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace MovieParadise.Spike.Emby
{
    /// <summary>Phase S diagnostic plugin for Emby 4.9. Never ships.</summary>
    public sealed class Plugin : BasePlugin<SpikeConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public static Plugin? Instance { get; private set; }

        public override string Name => "Movie Paradise Spike";

        public override Guid Id => Guid.Parse("6f1d2b2e-6d0c-4a5e-9a51-6d2a7b1c0002");

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo { Name = "MovieParadiseSpikeAdmin", DisplayName = "Movie Paradise Spike (admin)", EmbeddedResourcePath = GetType().Namespace + ".Pages.spike.html", EnableInMainMenu = true },
                new PluginPageInfo { Name = "MovieParadiseSpikeUser", DisplayName = "Movie Paradise Spike (user)", EmbeddedResourcePath = GetType().Namespace + ".Pages.spike.html", EnableInUserMenu = true },
            };
        }
    }

    public sealed class SpikeConfiguration : BasePluginConfiguration
    {
        public string Note { get; set; } = "spike";
    }
}
