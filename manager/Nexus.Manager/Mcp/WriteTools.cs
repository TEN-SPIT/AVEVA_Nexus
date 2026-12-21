using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Registry;
using Nexus.Manager.Sessions;
using static Nexus.Manager.Mcp.SessionTools;

namespace Nexus.Manager.Mcp;

/// <summary>
/// The write tools of mcp/server.py, forwarded to the add-in of the chosen session: they edit the person's running
/// E3D, live. Same argument names, routes and bodies as the Python server. Before forwarding, a session the Manager
/// knows to be read-only is refused here without any HTTP call; the add-in's guard stays the real enforcement and
/// its refusals (403 / 409 with the reason) are passed through unchanged.
/// </summary>
[McpServerToolType]
public sealed class WriteTools(SessionSelector selector, PmlOperations pml)
{
    public static string ReadOnlyMessage(Session s) =>
        $"Session {s.SessionId} ({s.Label}, mdb {s.Mdb ?? "?"}) is read-only. Ask the person to switch it to " +
        "Edición in the Manager window (nexus ui); it cannot be done from here.";

    private async Task<Session> WritableAsync(string? session, CancellationToken ct)
    {
        var target = await selector.ResolveAsync(session, ct);
        return target.Writable ? target : throw new McpException(ReadOnlyMessage(target));
    }

    [McpServerTool(Name = "run_pml", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Run a PML script in the live E3D session and read back global variables, with the real E3D messages.
        The script runs inside the person's own E3D, on their live model: they see the change as it happens (a new
        element shows in their 3D view once it, or its owner, is in the view: `ADD /NAME`).

        Use this to model, to test PML code or to compute something the other tools cannot. Plain lines run one
        by one; complete if/do/handle blocks run as a whole. A line that fails does not stop the rest, so wrap a
        multi-line edit in `if (true) then ... endif` and always check `Ok` and `Errors`.

        Each entry of `Errors` names the failing line and ends with E3D's own message, e.g.
        `PML command failed: !!a = !!nofunc()  [E3D: PML: Function not found]`. Errors are caught inside E3D (so a
        graphical E3D never opens an error dialog), and the run of that unit stops at the failing line. `Log` holds
        what E3D printed meanwhile (output of `$P` and `q` commands); read both to fix errors. `Warnings` and
        `Violations` come back when Nexus reports any.

        Limits: `define function/method/object/form` cannot be typed here; save them with save_pml and call them.
        Needs a session the person has switched to Edición in the Manager window (nexus ui) and a database they
        opened for writing in that session's Permisos panel; otherwise the call fails and says why. Only the person
        can grant either: ask them, never work around a refusal. The script is scanned by Nexus before it runs
        (SAVEWORK, macros, file I/O and references to databases not open for writing are refused). Nothing is
        saved: save_work does that. Variables are lost when the session restarts.

        - script: PML text, one statement per line.
        - variables: names of global variables to return, WITHOUT the "!!" prefix. A variable that is not defined
          comes back as null.
        """)]
    public async Task<JsonObject> RunPml(
        string script,
        string[]? variables = null,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.RunAsync(await WritableAsync(session, ct), script, variables, ct);

    [McpServerTool(Name = "pml_eval", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Evaluate PML expressions and return their values, e.g. ["1 + 2", "NAME OF /SITE-A", "UPCASE(|abc|)"].
        Result: {"values": [...], "ok"} (+ "errors", "log" when something failed).

        Needs a session in Edición (Manager window): it runs PML through Nexus, which is blocked in read-only mode
        (the call then fails saying so). Nexus applies its rules, as for run_pml. Each expression is one line (no
        ';', max 20 per call); values are assigned to temporary !!mcpEvalN variables that are deleted afterwards.
        For several statements or commands use run_pml.
        """)]
    public async Task<JsonObject> PmlEval(
        string[] expressions,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.EvalAsync(await WritableAsync(session, ct), expressions, ct);

    [McpServerTool(Name = "call_pml_function", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Call a PML function (a saved sandbox one such as mcpecho, or one from PMLLIB) and return
        {"ok", "value", "errors", "log"}.

        Needs a session in Edición (Manager window); PML is blocked in read-only mode. Nexus applies its rules and
        its refusal message is returned unchanged. Arguments are quoted for you: strings become |...| (they cannot
        contain '|', '$' or line breaks), numbers and booleans are passed as such. Arrays/objects are not
        supported: use run_pml for those.

        - name: identifier only, with or without "!!" (e.g. "mcpecho"). The function must be loaded (for a new
          sandbox file run "PML REHASH" first; never "PML REHASH ALL", which rewrites the pml.index of every
          PMLLIB folder, shared server folders included).
        - args: positional arguments.
        - returns: false for functions that return nothing (otherwise assigning the result fails).
        """)]
    public async Task<JsonObject> CallPmlFunction(
        string name,
        JsonNode?[]? args = null,
        bool returns = true,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.CallFunctionAsync(await WritableAsync(session, ct), name, args, returns, ct);

    [McpServerTool(Name = "save_work", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Commit (SAVEWORK) the pending changes of ONE database, through Nexus, which also releases the claims.
        Returns {"saved", "claimsReleased"}.

        This is the only way to save: SAVEWORK inside run_pml is refused. Nexus refuses databases the person has
        not opened for writing in the session's Permisos panel, and says why. The save commits every unsaved edit
        in that database, the person's own manual edits included, and releasing the claims covers theirs too.
        Changes in any other database stay unsaved.

        Only call it after the person has said yes to saving. Tell them which database you are saving and why
        before calling it. One database per call.

        - db: full database name as E3D shows it, e.g. "EQ/DESI/DEMO-MCP-TEST".
        """)]
    public async Task<JsonNode?> SaveWork(
        string db,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.SaveWorkAsync(await WritableAsync(session, ct), db, ct);

    [McpServerTool(Name = "save_pml", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Save PML source code into the test sandbox so it can be loaded and run in E3D.

        Use this to test functions and objects without asking the user to copy files around. E3D finds the file by
        name and reloads it automatically when you save it again (saving again replaces the file). For a NEW file,
        run "PML REHASH" once with run_pml before calling it (it re-indexes only the first PMLLIB folder, where the
        sandbox lives; "PML REHASH ALL" is refused: it rewrites shared index files).

        Forms cannot be loaded in a headless session (no graphics), so put the logic you want to test in functions
        or objects and keep the form thin.

        Rules, enforced by Nexus: the name must start with "mcp" (lowercase letters, digits, "_"), and the file must
        define exactly one thing with that same name, so test code can never replace a real function:
        `define function !!mcpname(...)`, `define object MCPNAME`, or `setup form !!mcpname`. The content is
        scanned like a run_pml script. The Manager also asks for a session in Edición.

        - kind: "function", "object" or "form".
        - name: e.g. "mcpecho".
        - content: the full PML source of the file.
        """)]
    public async Task<JsonNode?> SavePml(
        string kind,
        string name,
        string content,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.SaveSandboxAsync(await WritableAsync(session, ct), kind, name, content, ct);

    [McpServerTool(Name = "delete_pml", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Delete a file previously saved with save_pml. The function or object stays loaded in the running session
        until E3D is restarted. Needs a session in Edición, as save_pml.

        - kind: "function", "object" or "form".
        - name: the same name used in save_pml.
        """)]
    public async Task<JsonNode?> DeletePml(
        string kind,
        string name,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.DeleteSandboxAsync(await WritableAsync(session, ct), kind, name, ct);

    [McpServerTool(Name = "list_pml", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        List the files currently in the PML test sandbox (what save_pml has written). Works in read-only mode too.
        """)]
    public async Task<JsonNode?> ListPml(
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.ListSandboxAsync(await selector.ResolveAsync(session, ct), ct);
}
