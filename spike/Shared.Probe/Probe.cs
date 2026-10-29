using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace MovieParadise.Spike
{
    /// <summary>What the host process offers a netstandard2.0 library at runtime.</summary>
    public static class Probe
    {
        public static string Describe()
        {
            var interesting = new[] { "Sqlite", "SQLite", "System.Text.Json", "Newtonsoft", "ServiceStack" };
            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetName())
                .Where(n => interesting.Any(i => (n.Name ?? string.Empty).IndexOf(i, StringComparison.OrdinalIgnoreCase) >= 0))
                .Select(n => n.Name + " " + n.Version)
                .OrderBy(s => s)
                .ToList();
            var report = new Dictionary<string, object?>
            {
                ["runtime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                ["stjVersion"] = typeof(JsonSerializer).Assembly.GetName().Version?.ToString(),
                ["loadedOfInterest"] = loaded,
                ["sqliteTypes"] = FindTypes("Microsoft.Data.Sqlite.SqliteConnection", "SQLitePCL.raw", "SQLitePCL.pretty.SQLiteDatabaseConnection"),
            };
            return JsonSerializer.Serialize(report);
        }

        static Dictionary<string, string?> FindTypes(params string[] names)
        {
            var found = new Dictionary<string, string?>();
            foreach (var name in names)
            {
                found[name] = AppDomain.CurrentDomain.GetAssemblies()
                    .Select(a => { try { return a.GetType(name, false); } catch { return null; } })
                    .FirstOrDefault(t => t != null)?.Assembly.GetName().ToString();
            }
            return found;
        }
    }
}
