using AVEVA_Nexus.Validation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using AVEVA_Nexus.Config;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;
using AVEVA_Nexus.Scripts;

namespace AVEVA_Nexus.Services
{
    public class PmlService
    {
        private readonly IAvevaProvider _provider;
        private readonly ILogFiles _logFiles;

        public PmlService() : this(Providers.Create()) { }

        public PmlService(IAvevaProvider provider) : this(provider, new TempLogFiles()) { }

        public PmlService(IAvevaProvider provider, ILogFiles logFiles)
        {
            _provider = provider;
            _logFiles = logFiles;
            // Idempotent: the provider only keeps the latest callback. OnTouch never throws. A failure here is not
            // fatal: Precheck tries again and refuses writable runs while the events are not active.
            try { _provider.SetTouchListener(RunWatch.Current.OnTouch); }
            catch (Exception ex) { try { AVEVA_Nexus.Logging.NexusLogger.Error(ex); } catch (Exception) { } }
        }

        private const int MaxScriptLines = 500;

        // Test seam: the scan that decides whether a script may run at all.
        internal static Func<string, string> Scanner = PmlScan.Forbidden;

        // Execute: one command, through the same guard pipeline as Run. Everything that depends on the model
        // (read-only re-check, reference check, violation window, the command) happens inside one gate entry.
        public bool Execute(string command)
        {
            return AvevaGate.Run(() =>
            {
                var warnings = new List<string>();
                GuardState snapshot = Precheck("pml_execute", command, warnings);
                bool ok = false;
                Exception failure = null;
                IList<Violation> violations;
                RunWatch.Current.NoteWrite();
                using (RunWatch.Window window = RunWatch.Current.Begin(snapshot))
                {
                    try { ok = _provider.ExecuteCommand(command); }
                    catch (Exception ex) { failure = ex; }
                    violations = window.Violations;
                }
                ParkIfNeeded(warnings);

                if (violations.Count > 0)
                {
                    string message = "The command ran and changed " + DbList(violations) + ", which was not open for writing; its changes were NOT discarded. " +
                        "Nexus is read-only until the violation is acknowledged in the panel." +
                        (failure != null ? " The command also failed: " + failure.Message : "") +
                        (warnings.Count > 0 ? " " + string.Join(" ", warnings) : "");
                    Audit("pml_execute", command, "violation", message);
                    throw new NexusException(message, 409);
                }
                if (failure != null)
                {
                    Audit("pml_execute", command, "pml_errors", failure.Message);
                    var nex = failure as NexusException;
                    if (nex != null) throw nex;
                    throw new NexusException(failure.Message, 500);
                }
                Audit("pml_execute", command, ok ? "ok" : "pml_errors", null);
                return ok;
            });
        }

        public RunResult Run(RunRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Script))
            {
                throw new NexusException("script is required", 400);
            }

            List<ScriptUnit> units = ScriptSplitter.Split(request.Script);
            if (units.Sum(u => u.Lines.Count) > MaxScriptLines)
            {
                throw new NexusException("script too long (max " + MaxScriptLines + " lines)", 400);
            }

            List<string> names = (request.Return ?? new List<string>())
                .Select(PmlInputValidator.VariableName)
                .Distinct()
                .ToList();

            return AvevaGate.Run(() => RunGuarded(request, units, names));
        }

        private RunResult RunGuarded(RunRequest request, List<ScriptUnit> units, List<string> names)
        {
            var preWarnings = new List<string>();
            GuardState snapshot = Precheck("run_pml", request.Script, preWarnings);

            // The log wrapper goes in only now: the scan refuses ALPHA LOG in user scripts.
            string logPath = null;
            string logNote = null;
            if (request.Log)
            {
                try
                {
                    logPath = _logFiles.NewPath();
                    if (logPath != null && logPath.IndexOf(' ') >= 0)
                    {
                        // PML paths are not quoted here, so spaces would break the command.
                        logPath = null;
                        logNote = "(not captured: temp path has spaces)";
                    }
                }
                catch (Exception)
                {
                    logPath = null;
                    logNote = "(not captured: no log file available)";
                }
                if (logPath != null)
                {
                    string wrapped = "ALPHA LOG /" + logPath.Replace('\\', '/') + "\n" + request.Script + "\nALPHA LOG END";
                    units = ScriptSplitter.Split(wrapped);
                }
            }

            RunResult result = null;
            Exception failure = null;
            IList<Violation> violations;
            RunWatch.Current.NoteWrite();
            using (RunWatch.Window window = RunWatch.Current.Begin(snapshot))
            {
                try { result = _provider.RunScript(units, names); }
                catch (Exception ex) { failure = ex; }
                violations = window.Violations;
            }

            if (failure != null)
            {
                if (logPath != null) { try { _logFiles.ReadAndDelete(logPath); } catch (Exception) { } }
                var parkWarnings = new List<string>();
                ParkIfNeeded(parkWarnings);
                if (violations.Count > 0)
                {
                    string message = ViolationMessage(violations) + " The run also failed: " + failure.Message;
                    Audit("run_pml", request.Script, "violation", message);
                    throw new NexusException(message, 409);
                }
                Audit("run_pml", request.Script, "pml_errors", failure.Message);
                var nex = failure as NexusException;
                if (nex != null) throw nex;
                throw new NexusException(failure.Message, 500);
            }

            if (logPath != null)
            {
                try { result.Log = _logFiles.ReadAndDelete(logPath); }
                catch (Exception ex) { result.Log = "(log not readable: " + ex.Message + ")"; }
                int before = result.Errors.Count;
                result.Errors.RemoveAll(e => e != null && e.StartsWith("PML command failed: ALPHA LOG", StringComparison.Ordinal));
                if (result.Errors.Count != before) result.Ok = result.Errors.Count == 0;
            }
            else if (logNote != null)
            {
                result.Log = logNote;
            }

            result.Warnings.InsertRange(0, preWarnings);
            ParkIfNeeded(result.Warnings);
            result.Violations = violations.ToList();

            string status = result.Violations.Count > 0 ? "violation" : result.Errors.Count > 0 || !result.Ok ? "pml_errors" : "ok";
            string detail = result.Violations.Count > 0 ? ViolationMessage(result.Violations)
                : result.Errors.Count > 0 ? string.Join("; ", result.Errors) : null;
            Audit("run_pml", request.Script, status, detail);
            return result;
        }

        private static string DbList(IList<Violation> violations)
        {
            return "database " + string.Join(", ", violations.Select(v => v.Db ?? "?").Distinct());
        }

        // NEW SITE names no database and E3D picks one of the Design databases. Safe only when none of them is
        // closed for writing in this session. Returns the refusal message, or null.
        private string TopLevelCreateRefusal(string script, GuardState snapshot)
        {
            if (!PmlScan.CreatesTopLevel(script)) return null;
            var closed = _provider.ListDatabases()
                .Where(d => d.Type != null && d.Type.StartsWith("DESI", StringComparison.OrdinalIgnoreCase) && snapshot.Get(d.Name) != DbState.Write)
                .Select(d => d.Name)
                .ToList();
            if (closed.Count == 0) return null;
            return "NEW SITE does not say which database it goes into: E3D chooses, and it may choose a blocked one ("
                + closed.Count + " Design database(s) are not open for writing, e.g. " + closed[0]
                + "). Create the top-level element by hand, or set every Design database to Write.";
        }

        // Read-only re-check, scan and reference check on a snapshot of the grants taken now. Called inside the
        // gate. Any exception in the checks is a refusal: a script is never run unchecked.
        private GuardState Precheck(string tool, string script, List<string> warnings)
        {
            if (ReadOnlyMode.IsOn)
            {
                Audit(tool, script, "refused", ReadOnlyMode.BlockedMessage);
                throw new NexusException(ReadOnlyMode.BlockedMessage, 403);
            }
            // Without the E3D claim/change events there is no backstop: no writable run.
            bool eventsActive = false;
            try
            {
                if (!_provider.TouchEventsActive) _provider.SetTouchListener(RunWatch.Current.OnTouch);
                eventsActive = _provider.TouchEventsActive;
            }
            catch (Exception ex) { try { AVEVA_Nexus.Logging.NexusLogger.Error(ex); } catch (Exception) { } }
            if (!eventsActive)
            {
                const string noEvents = "E3D change/claim events are not active; writable runs are blocked";
                Audit(tool, script, "refused", noEvents);
                throw new NexusException(noEvents, 503);
            }
            GuardState snapshot = GuardState.Current.Clone();
            string refusal = null;
            int status = 403;
            try
            {
                refusal = Scanner(script);
            }
            catch (Exception)
            {
                refusal = "The script could not be scanned, so it is refused.";
            }
            if (refusal == null)
            {
                try
                {
                    refusal = ReferenceCheck.Evaluate(script, _provider.DbOf, snapshot);
                }
                catch (Exception)
                {
                    refusal = "Cannot verify which databases the script touches";
                    status = 500;
                }
            }
            if (refusal == null)
            {
                try
                {
                    refusal = TopLevelCreateRefusal(script, snapshot);
                    if (refusal != null) status = 409;
                }
                catch (Exception)
                {
                    refusal = "Cannot verify which databases a top-level creation could land in";
                    status = 500;
                }
            }
            if (refusal != null)
            {
                Audit(tool, script, "refused", refusal);
                throw new NexusException(refusal, status);
            }
            // The element the person has selected (CE) is an implicit reference nobody checked: before the run
            // starts, move off it unless it lives in a database open for writing.
            try
            {
                string current = _provider.CurrentDb();
                if (current == null || !snapshot.Has(current) || snapshot.Get(current) != DbState.Write)
                {
                    _provider.ParkAtWorld();
                    warnings.Add("The selected element was in a database not open for writing; moved to WORLD before running.");
                }
            }
            catch (Exception ex)
            {
                string msg = "Cannot check or move off the selected element, so the script is refused: " + ex.Message;
                Audit(tool, script, "refused", msg);
                throw new NexusException(msg, 500);
            }
            return snapshot;
        }

        private static string ViolationMessage(IList<Violation> violations)
        {
            return "Write guard violation (Nexus is now read-only): " + string.Join(" ", violations.Select(v => v.Detail));
        }

        // The session must not stay on an element of a database that is not open for writing.
        private void ParkIfNeeded(List<string> warnings)
        {
            try
            {
                string db = _provider.CurrentDb();
                if (db == null || GuardState.Current.Get(db) != DbState.Write)
                {
                    _provider.ParkAtWorld();
                    warnings.Add("The current element was in a database not open for writing (or unknown): the session was moved to the WORLD.");
                }
            }
            catch (Exception ex)
            {
                warnings.Add("Could not check or park the current element: " + ex.Message);
            }
        }

        // Best effort: an audit problem never fails the call.
        private void Audit(string tool, string script, string status, string detail)
        {
            try
            {
                string project = null, mdb = null;
                try
                {
                    SessionInfo info = _provider.GetSessionInfo();
                    if (info != null) { project = info.Project; mdb = info.Mdb; }
                }
                catch (Exception) { }
                AuditLog.Append(new AuditEntry
                {
                    Utc = DateTime.UtcNow,
                    Tool = tool,
                    Project = project,
                    Mdb = mdb,
                    Status = status,
                    ScriptSha256 = AuditLog.Sha256Hex(script),
                    ScriptHead = script,
                    Detail = detail
                });
            }
            catch (Exception) { }
        }

        public string GetString(string name)
        {
            return _provider.GetStringVariable(PmlInputValidator.VariableName(name));
        }

        public double GetReal(string name)
        {
            return _provider.GetRealVariable(PmlInputValidator.VariableName(name));
        }

        public bool GetBoolean(string name)
        {
            return _provider.GetBooleanVariable(PmlInputValidator.VariableName(name));
        }

        public object[] GetArray(string name)
        {
            return _provider.GetArrayVariable(PmlInputValidator.VariableName(name));
        }
    }
}