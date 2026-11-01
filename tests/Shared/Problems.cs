using System.Text.Json;

namespace MovieParadise.Sync.TestSupport;

/// <summary>The platform's error answers: RFC 9457 problem details with a stable code (developer API 7.0.0).</summary>
internal static class Problems
{
    public const string TypeBase = "https://movieparadise.app/developers/api#problem-";

    /// <summary>A problem body as the platform answers it, without title and status (the client never reads them).</summary>
    public static string Of(string code, string? detail = null)
    {
        var body = new Dictionary<string, object> { ["type"] = TypeBase + code, ["code"] = code };
        if (detail != null)
        {
            body["detail"] = detail;
        }
        return JsonSerializer.Serialize(body);
    }

    /// <summary>The envelope the platform answered before problem details, kept for version skew and rollback.</summary>
    public static string Legacy(string code, string? message = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["error"] = message == null
                ? new Dictionary<string, string> { ["code"] = code }
                : new Dictionary<string, string> { ["code"] = code, ["message"] = message },
        });
}
