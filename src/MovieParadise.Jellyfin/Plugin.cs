using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace MovieParadise.Jellyfin
{
    /// <summary>Movie Paradise for Jellyfin: the plugin, its settings and its page (admin-only on Jellyfin: P-8).</summary>
    public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public static Plugin? Instance { get; private set; }

        public override string Name => "Movie Paradise";

        public override Guid Id => Guid.Parse("4e01fb82-c4ef-4559-bcce-92242853b351");

        public override string Description => "Syncs watches, favorites and ratings between Jellyfin and Movie Paradise.";

        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo { Name = "MovieParadise", EmbeddedResourcePath = GetType().Namespace + ".Pages.config.html" },
        };

        /// <summary>The OAuth client this build was registered with (P-10), or empty.</summary>
        internal static string BuiltClientId => typeof(Plugin).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MovieParadiseClientId")?.Value ?? "";
    }

    /// <summary>The server-wide settings (per-user switches live in the plugin's journal).</summary>
    public sealed class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>The developer API's address. Every setting here applies after a server restart.</summary>
        public string ApiBase { get; set; } = "https://developer-api.movieparadise.app/";

        /// <summary>The API's resource identifier the tokens are minted for.</summary>
        public string Resource { get; set; } = "https://developer-api.movieparadise.app";

        /// <summary>The name shown for this server in Movie Paradise (empty: the server's own name).</summary>
        public string Label { get; set; } = "";

        /// <summary>For development and the smoke only: an OAuth client to use instead of the one this build carries (after a restart).</summary>
        public string ClientIdOverride { get; set; } = "";
    }
}
