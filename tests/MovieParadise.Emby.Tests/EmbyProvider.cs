using System.Reflection;
using System.Runtime.CompilerServices;

namespace MovieParadise.Emby.Tests;

/// <summary>
/// Emby's server sets its SQLite provider at startup, before any plugin runs; the gate does the same with the server's own
/// provider (SQLite3Provider_sqlite3, which imports "sqlite3": the pinned image's libsqlite3 beside the tests).
/// </summary>
internal static class EmbyProvider
{
    /// <summary>The provider class the gate set (the server's own).</summary>
    public static string? Name { get; private set; }

    [ModuleInitializer]
    internal static void Set()
    {
        var server = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "EmbyServer.dll"));
        var provider = (SQLitePCLEx.ISQLite3Provider)Activator.CreateInstance(server.GetType("SQLitePCLEx.SQLite3Provider_sqlite3", throwOnError: true)!)!;
        SQLitePCLEx.raw.SetProvider(provider);
        Name = provider.GetType().FullName;
    }
}
