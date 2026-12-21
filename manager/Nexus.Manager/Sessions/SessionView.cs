using System.Text.Json.Nodes;
using Nexus.Manager.Registry;

namespace Nexus.Manager.Sessions;

/// <summary>What list_sessions, nexus://sessions and <c>nexus sessions</c> show of a session (never its token).
/// <c>enabled</c> false: Nexus is loaded in that E3D but off (no port); only the person can turn it on.</summary>
public static class SessionView
{
    public static JsonObject ToJson(Session s, DateTimeOffset now, string? activeId) => new()
    {
        ["id"] = s.SessionId,
        ["project"] = s.Project,
        ["mdb"] = s.Mdb,
        ["module"] = s.Module,
        ["user"] = s.User,
        ["enabled"] = s.Enabled,
        ["port"] = s.Port,
        ["graphical"] = s.Graphical,
        ["writable"] = s.Writable,
        ["age"] = Age(now - s.RegisteredAt),
        ["active"] = s.SessionId == activeId,
    };

    public static JsonArray ToJson(IEnumerable<Session> sessions, DateTimeOffset now, string? activeId) =>
        new(sessions.Select(s => (JsonNode?)ToJson(s, now, activeId)).ToArray());

    public static string Age(TimeSpan age) => age switch
    {
        { TotalMinutes: < 1 } => $"{Math.Max(0, (int)age.TotalSeconds)}s",
        { TotalHours: < 1 } => $"{(int)age.TotalMinutes}m",
        { TotalDays: < 1 } => $"{(int)age.TotalHours}h{age.Minutes:00}m",
        _ => $"{(int)age.TotalDays}d{age.Hours:00}h",
    };
}
