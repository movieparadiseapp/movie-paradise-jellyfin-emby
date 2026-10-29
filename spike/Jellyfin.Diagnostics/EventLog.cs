using System;
using System.IO;
using System.Text.Json;

namespace MovieParadise.Spike.Jellyfin;

/// <summary>Appends one JSON line per observed event to the plugin's data folder.</summary>
public static class EventLog
{
    static readonly object Gate = new();

    public static string PathOf() => System.IO.Path.Combine(Plugin.Instance!.DataFolderPath, "events.jsonl");

    public static void Write(string kind, object payload)
    {
        var line = JsonSerializer.Serialize(new { at = DateTime.UtcNow.ToString("O"), kind, payload });
        lock (Gate)
        {
            Directory.CreateDirectory(Plugin.Instance!.DataFolderPath);
            File.AppendAllText(PathOf(), line + "\n");
        }
    }
}
