using System;
using System.Text.RegularExpressions;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Models;

namespace AVEVA_Nexus.Services
{
    // Commit gate: saves one database, only when the guard has it in Write state. Pure logic: no Aveva.* references.
    public class WorkService
    {
        const string Tool = "save_work";
        static readonly Regex DbName = new Regex(@"^[A-Za-z0-9_\-./]+$", RegexOptions.Compiled);

        class SaveRequest { public string Db { get; set; } }

        readonly IAvevaProvider _provider;

        public WorkService() : this(Providers.Create()) { }

        public WorkService(IAvevaProvider provider)
        {
            _provider = provider;
        }

        public object Save(string body)
        {
            string db = null;
            try
            {
                SaveRequest request = Http.JsonBody.Parse<SaveRequest>(body);
                db = request == null ? null : request.Db;
                if (string.IsNullOrWhiteSpace(db)) throw new NexusException("db is required", 400);
                if (!DbName.IsMatch(db)) throw new NexusException("Invalid database name '" + db + "'", 400);
                EnsureAllowed(db);
            }
            catch (NexusException ex)
            {
                Audit(db, "refused", ex.Message);
                throw;
            }

            try
            {
                // Check, save and ClearWrites are ONE gate entry: a Panic cannot slip in between the check and the
                // save, and a writable run cannot slip in between the release of the claims and ClearWrites.
                AvevaGate.Run(() =>
                {
                    EnsureAllowed(db);
                    _provider.SaveWork(db);
                    RunWatch.Current.ClearWrites();  // SaveWork released all the session's claims
                    return true;
                });
            }
            catch (NexusException ex)
            {
                Audit(db, ex.StatusCode == 403 ? "refused" : "error", ex.Message);
                throw;
            }
            catch (Exception ex)
            {
                Audit(db, "error", ex.Message);
                throw;
            }
            Audit(db, "ok", db);
            return new { saved = db, claimsReleased = true };
        }

        static void EnsureAllowed(string db)
        {
            ReadOnlyMode.EnsureWritable();
            DbState state = GuardState.Current.Get(db);
            if (state != DbState.Write)
                throw new NexusException("Database '" + db + "' is not writable (state " + state + ")", 403);
        }

        void Audit(string db, string status, string detail)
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
                Detail = status == "ok" ? db : (db == null ? "" : db + ": ") + detail
            });
        }
    }
}
