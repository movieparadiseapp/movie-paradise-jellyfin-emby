using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace MovieParadise.Emby
{
    /// <summary>
    /// Movie Paradise for Emby: the plugin, its settings and its pages. Each person links themselves from the user-menu page
    /// (P-8 on Emby); the admin page shows everyone and the server settings.
    /// </summary>
    public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
    {
        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public static Plugin? Instance { get; private set; }

        public override string Name => "Movie Paradise";

        public override Guid Id => Guid.Parse("8b3c2f4e-5d6a-4e7b-9c1d-2e3f4a5b6c7d");

        public override string Description => "Syncs watches and favorites between Emby and Movie Paradise, and keeps a To Watch playlist.";

        public IEnumerable<PluginPageInfo> GetPages() => new[]
        {
            new PluginPageInfo
            {
                Name = "MovieParadiseUser", DisplayName = "Movie Paradise", EmbeddedResourcePath = GetType().Namespace + ".Pages.user.html", EnableInUserMenu = true,
            },
            new PluginPageInfo
            {
                Name = "MovieParadiseAdmin", DisplayName = "Movie Paradise (server)", EmbeddedResourcePath = GetType().Namespace + ".Pages.admin.html",
                IsMainConfigPage = true,
            },
            // The pages' controllers (Emby runs a page's script from its data-controller, never inline).
            new PluginPageInfo { Name = "MovieParadiseUserJs", EmbeddedResourcePath = GetType().Namespace + ".Pages.user.js" },
            new PluginPageInfo { Name = "MovieParadiseAdminJs", EmbeddedResourcePath = GetType().Namespace + ".Pages.admin.js" },
        };

        /// <summary>The OAuth client this build was registered with (P-10), or empty.</summary>
        internal static string BuiltClientId => typeof(Plugin).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "MovieParadiseClientId")?.Value ?? "";
    }

    /// <summary>The server-wide settings (per-user switches live in the plugin's journal). Every setting applies after a restart.</summary>
    public sealed class PluginConfiguration : BasePluginConfiguration
    {
        /// <summary>The developer API's address.</summary>
        public string ApiBase { get; set; } = "https://developer-api.movieparadise.app/";

        /// <summary>The API's resource identifier the tokens are minted for.</summary>
        public string Resource { get; set; } = "https://developer-api.movieparadise.app";

        /// <summary>The name shown for this server in Movie Paradise (empty: the server's own name).</summary>
        public string Label { get; set; } = "";

        /// <summary>For development and the smoke only: an OAuth client to use instead of the one this build carries.</summary>
        public string ClientIdOverride { get; set; } = "";
    }
}
