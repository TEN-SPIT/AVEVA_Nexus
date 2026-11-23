using System;
using System.Linq;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;

namespace AVEVA_Nexus.Services
{
    // Panel-only operations on the guard: grant per-database permissions, read-only mode, panic, acknowledge, discard.
    // Every handler needs a panel session (401 otherwise) and is audited with tool "panel". Also owns the start-up of
    // GuardState: reset from the provider's databases on first use and again on every MDB change.
    // Pure logic: no Aveva.* references.
    public class GuardService
    {
        const string Tool = "panel";

        class SetRequest { public string Db { get; set; } public string State { get; set; } }
        class ModeRequest { public bool? Writable { get; set; } }
        class DbRequest { public string Db { get; set; } }

        readonly IAvevaProvider _provider;
        readonly object _startLock = new object();
        bool _started;

        public GuardService() : this(Providers.Create()) { }

        public GuardService(IAvevaProvider provider)
        {
            _provider = provider;
        }

        // Lazy start: reset the guard from the current MDB and subscribe to MDB changes (once).
        public void EnsureStarted()
        {
            lock (_startLock)
            {
                if (_started) return;
                ResetState();
                _provider.SetMdbListener(() => { try { ResetState(); } catch { } });
                _started = true;
            }
        }

        void ResetState()
        {
            GuardState.Current.Reset(_provider.ListDatabases());
        }

        public object Set(bool panel, string body)
        {
            string detail = "set";
            return Run(panel, "set", () =>
            {
                SetRequest request = Http.JsonBody.Parse<SetRequest>(body);
                string db = request == null ? null : request.Db;
                string state = request == null ? null : request.State;
                if (string.IsNullOrWhiteSpace(db)) throw new NexusException("db is required", 400);
                DbState parsed;
                switch ((state ?? "").Trim().ToLowerInvariant())
                {
                    case "blocked": parsed = DbState.Blocked; break;
                    case "valueonly": parsed = DbState.ValueOnly; break;
                    case "write": parsed = DbState.Write; break;
                    default: throw new NexusException("state must be blocked, valueonly or write", 400);
                }
                string name = Registered(db);
                detail = "set " + name + " " + parsed.ToString().ToLowerInvariant();
                GuardState.Current.Set(name, parsed);
                return new { db = name, state = parsed.ToString().ToLowerInvariant() };
            }, () => detail);
        }

        public object Mode(bool panel, string body)
        {
            string detail = "mode";
            return Run(panel, "mode", () =>
            {
                ModeRequest request = Http.JsonBody.Parse<ModeRequest>(body);
                if (request == null || !request.Writable.HasValue) throw new NexusException("writable is required", 400);
                detail = "mode writable=" + (request.Writable.Value ? "true" : "false");
                ReadOnlyMode.SetWritable(request.Writable.Value);
                return new { writable = request.Writable.Value };
            }, () => detail);
        }

        public object Panic(bool panel)
        {
            return Run(panel, "panic", () =>
            {
                GuardState.Current.PanicAll();
                ReadOnlyMode.SetWritable(false);
                return new { panic = true };
            }, () => "panic");
        }

        public object Acknowledge(bool panel)
        {
            return Run(panel, "acknowledge", () =>
            {
                RunWatch.Current.Acknowledge();
                return new { acknowledged = true };
            }, () => "acknowledge");
        }

        public object Discard(bool panel, string body)
        {
            string detail = "discard";
            return Run(panel, "discard", () =>
            {
                DbRequest request = Http.JsonBody.Parse<DbRequest>(body);
                string db = request == null ? null : request.Db;
                if (string.IsNullOrWhiteSpace(db)) throw new NexusException("db is required", 400);
                string name = Registered(db);
                detail = "discard " + name;
                _provider.DiscardChanges(name);
                return new { discarded = name };
            }, () => detail);
        }

        // The registered spelling of a database of the current MDB (case-insensitive); 409 when it is not one.
        static string Registered(string db)
        {
            string wanted = db.Trim();
            string name = GuardState.Current.Snapshot()
                .Select(p => p.Key)
                .FirstOrDefault(k => string.Equals(k, wanted, StringComparison.OrdinalIgnoreCase));
            if (name == null) throw new NexusException("Unknown database: " + db, 409);
            return name;
        }

        object Run(bool panel, string what, Func<object> action, Func<string> detail)
        {
            if (!panel)
            {
                var denied = new NexusException("The panel session is required", 401);
                Audit("refused", what + ": " + denied.Message);
                throw denied;
            }
            object result;
            try
            {
                EnsureStarted();
                result = action();
            }
            catch (NexusException ex)
            {
                Audit("refused", detail() + ": " + ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                Audit("error", detail() + ": " + ex.Message);
                throw;
            }
            Audit("ok", detail());
            return result;
        }

        void Audit(string status, string detail)
        {
            string project = null, mdb = null;
            try
            {
                SessionInfo info = _provider.GetSessionInfo();
                if (info != null) { project = info.Project; mdb = info.Mdb; }
            }
            catch { }
            AuditLog.Append(new AuditEntry
            {
                Utc = DateTime.UtcNow,
                Tool = Tool,
                Project = project,
                Mdb = mdb,
                Status = status,
                Detail = detail
            });
        }
    }
}
