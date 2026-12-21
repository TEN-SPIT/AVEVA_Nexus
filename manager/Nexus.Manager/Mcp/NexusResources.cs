using System.ComponentModel;
using ModelContextProtocol.Server;
using Nexus.Manager.Sessions;

namespace Nexus.Manager.Mcp;

[McpServerResourceType]
public sealed class NexusResources(ISessionSource sessions, SessionSelector selector, TimeProvider time)
{
    [McpServerResource(UriTemplate = "nexus://sessions", Name = "sessions", MimeType = "application/json")]
    [Description("E3D sessions registered with the Nexus Manager: id, project, mdb, module, user, enabled, port, mode, active flag.")]
    public async Task<string> Sessions(CancellationToken ct) =>
        SessionView.ToJson(await sessions.ListAsync(ct), time.GetUtcNow(), selector.ActiveId).ToJsonString();

    [McpServerResource(UriTemplate = "nexus://guide/pml", Name = "guide_pml", MimeType = "text/markdown")]
    [Description("Concise PML cheat-sheet for this server.")]
    public static string GuidePml() => Guide.Pml;

    [McpServerResource(UriTemplate = "nexus://guide/safety", Name = "guide_safety", MimeType = "text/markdown")]
    [Description("Write safety rules: who grants edit permission (the person, in the Manager window and the Permisos panel), saving, scans.")]
    public static string GuideSafety() => Guide.Safety;
}
