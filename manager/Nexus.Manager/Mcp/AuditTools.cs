using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Nexus.Manager.Audit;
using Nexus.Manager.Sessions;
using static Nexus.Manager.Mcp.SessionTools;

namespace Nexus.Manager.Mcp;

/// <summary>
/// The model data-quality audit tools of mcp/audit_tools.py, same names, arguments and result shapes. They only read
/// the model; audit_export also writes a local CSV file.
/// </summary>
[McpServerToolType]
public sealed class AuditTools(SessionSelector selector, ModelAudit audit)
{
    [McpServerTool(Name = "audit_rules", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        List the model-audit rules: id, title (en/es), severity, kind, element types, params,
        and whether the rule runs by default. Use the ids in audit_model / audit_export `rules`.
        """)]
    public JsonArray AuditRules() => Audit.AuditRules.Summary(audit.LoadRules());

    [McpServerTool(Name = "audit_model", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Read-only data-quality audit of the E3D model: runs the audit rules (missing specs,
        unconnected branch heads/tails, components without SPREF, empty equipment/zones, naming,
        out-of-range bores...) and returns the defects found. Nothing in the model is changed.

        - scope: dbref ("=123/456") or name ("/SITE-A") of a SITE/ZONE/... to audit; omit for the
          whole database (slow on big projects: prefer a site or zone).
        - rules: rule ids from audit_rules; omit to run the default rules.
        - max_findings / offset: page through the findings (max 1000 per call). The audit result is
          kept for 5 minutes, so the next page costs no E3D queries; refresh=true re-runs it.
        - max_elements: cap of elements read per rule and type (default 20000); past it the rule is
          flagged truncated.

        Returns {rules: {id: {checked, findings, truncated, ...}}, by_severity, findings_total,
        findings: [{rule, severity, dbref, name, type, message, value}], more, warnings, truncated}.
        Read `warnings`: a rule whose attribute does not exist on a type is skipped there.
        """)]
    public async Task<JsonObject> AuditModel(
        string? scope = null,
        string[]? rules = null,
        int max_findings = 200,
        int offset = 0,
        int max_elements = ModelAudit.MaxElements,
        bool refresh = false,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await audit.AuditModelAsync(target, scope, rules, max_findings, offset, max_elements, refresh, ct);
    }

    [McpServerTool(Name = "audit_export", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Run the model audit (same as audit_model) and write ALL findings to a CSV file
        (UTF-8, opens in Excel). The E3D model is only read; the only thing written is that local file.

        - path: a .csv file or a folder; default %LOCALAPPDATA%\NexusMCP\audits\model-audit-<time>.csv.
          An existing file of that name is replaced.
        Returns the file path and the summary counts.
        """)]
    public async Task<JsonObject> AuditExport(
        string? scope = null,
        string? path = null,
        string[]? rules = null,
        int max_elements = ModelAudit.MaxElements,
        bool refresh = false,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        return await audit.AuditExportAsync(target, scope, path, rules, max_elements, refresh, ct);
    }
}
