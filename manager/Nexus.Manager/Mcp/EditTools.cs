using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Nexus.Manager.AddIn;
using Nexus.Manager.Sessions;
using static Nexus.Manager.Mcp.SessionTools;

namespace Nexus.Manager.Mcp;

/// <summary>
/// The PML and save tools of mcp/server.py (run_pml, pml_eval, call_pml_function, save_work, save_pml, delete_pml,
/// list_pml), forwarded to the add-in of the chosen session with the same names, arguments, routes and bodies. The
/// PML and save tools work only while the person has set that session to edit in the Nexus program; the add-in
/// refuses them otherwise and its message (how the person allows editing) reaches the model unchanged. No tool here
/// can change that permission. Requests that change something are sent once and never repeated.
/// </summary>
[McpServerToolType]
public sealed class EditTools(SessionSelector selector, PmlOperations pml)
{
    public const string NotCaptured = PmlOperations.NotCaptured;

    [McpServerTool(Name = "run_pml", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Run a PML script in the E3D session and read back global variables, with the real E3D messages. In a
        graphical session it runs inside the person's own E3D: what it creates or changes appears there at once.

        Needs the session in EDIT: the person switches it in the Nexus program (or `nexus edit`). In read-only (the
        default) the call fails saying so: then tell the user to switch the session to edit; you cannot do it.

        Plain lines run one by one; complete if/do/handle blocks run as a whole. A line that fails does not stop the
        rest, so always check `Ok` and `Errors`; each error names the failing line and ends with E3D's own message.
        `Log` holds what E3D printed meanwhile (output of `$P` and `q`). Nexus refuses saving inside scripts
        (SAVEWORK), file I/O and other dangerous commands; changes stay unsaved until save_work.
        `define function/method/object/form` cannot be typed here: save them with save_pml and call them.

        - script: PML text, one statement per line.
        - variables: names of global variables to return, WITHOUT the "!!" prefix (null when not defined).
        """)]
    public async Task<JsonObject> RunPml(
        string script,
        string[]? variables = null,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default)
    {
        var target = await selector.ResolveAsync(session, ct);
        var result = await pml.RunAsync(target, script, variables, ct);
        result["session"] = target.SessionId;
        return result;
    }

    [McpServerTool(Name = "pml_eval", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Evaluate PML expressions and return their values, e.g. ["1 + 2", "NAME OF /SITE-A", "UPCASE(|abc|)"].
        Result: {"values": [...], "ok"} (+ "errors", "log" when something failed).

        Needs the session in EDIT, as run_pml: it runs PML through Nexus, which is blocked in read-only mode (the call
        then fails saying so; only the user can switch it). Nexus applies its rules, as for run_pml. Each expression
        is one line (no ';', max 20 per call); values are assigned to temporary !!mcpEvalN variables that are deleted
        afterwards. For several statements or commands use run_pml.
        """)]
    public async Task<JsonObject> PmlEval(
        string[] expressions,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.EvalAsync(await selector.ResolveAsync(session, ct), expressions, ct);

    [McpServerTool(Name = "call_pml_function", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("""
        Call a PML function (a saved sandbox one such as mcpecho, or one from PMLLIB) and return
        {"ok", "value", "errors", "log"}.

        Needs the session in EDIT, as run_pml (PML is blocked in read-only mode; only the user can switch it). Nexus
        applies its rules and its refusal message is returned unchanged. Arguments are quoted for you: strings become
        |...| (they cannot contain '|', '$' or line breaks), numbers and booleans are passed as such. Arrays/objects
        are not supported: use run_pml for those.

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
        await pml.CallFunctionAsync(await selector.ResolveAsync(session, ct), name, args, returns, ct);

    [McpServerTool(Name = "save_work", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Commit (SAVEWORK) the pending changes of ONE database of the session, which also releases the claims.
        Returns {"saved", "claimsReleased"}. This is the only way to save: SAVEWORK inside run_pml is refused.

        Needs the session in edit (see run_pml). Tell the user which database you are saving and why, and save only
        when they ask for it.

        - db: full database name as E3D shows it, e.g. "PIPING/DESI/AREA-01".
        """)]
    public async Task<JsonNode?> SaveWork(
        string db,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.SaveWorkAsync(await selector.ResolveAsync(session, ct), db, ct);

    [McpServerTool(Name = "save_pml", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Save PML source code into the test sandbox so it can be loaded and run in E3D.

        Use this to test functions and objects without asking the user to copy files around. E3D finds the file by
        name and reloads it automatically when you save it again (saving again replaces the file). For a NEW file,
        run "PML REHASH" once with run_pml before calling it (it re-indexes only the first PMLLIB folder, where the
        sandbox lives; "PML REHASH ALL" is refused: it rewrites shared index files).

        Only writes a file in the sandbox folder, so it also works in read-only mode; loading and calling the code
        (run_pml, call_pml_function) needs the session in edit. Forms cannot be loaded in a background session (no
        graphics), so put the logic you want to test in functions or objects and keep the form thin.

        Rules, enforced by Nexus: the name must start with "mcp" (lowercase letters, digits, "_"), and the file must
        define exactly one thing with that same name, so test code can never replace a real function:
        `define function !!mcpname(...)`, `define object MCPNAME`, or `setup form !!mcpname`. The content is
        scanned like a run_pml script.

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
        await pml.SaveSandboxAsync(await selector.ResolveAsync(session, ct), kind, name, content, ct);

    [McpServerTool(Name = "delete_pml", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        Delete a file previously saved with save_pml. The function or object stays loaded in the running session
        until E3D is restarted. Works in read-only mode too, as save_pml.

        - kind: "function", "object" or "form".
        - name: the same name used in save_pml.
        """)]
    public async Task<JsonNode?> DeletePml(
        string kind,
        string name,
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.DeleteSandboxAsync(await selector.ResolveAsync(session, ct), kind, name, ct);

    [McpServerTool(Name = "list_pml", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the files currently in the PML test sandbox (what save_pml has written). Works in read-only mode.")]
    public async Task<JsonNode?> ListPml(
        [Description(SessionDescription)] string? session = null,
        CancellationToken ct = default) =>
        await pml.ListSandboxAsync(await selector.ResolveAsync(session, ct), ct);
}
