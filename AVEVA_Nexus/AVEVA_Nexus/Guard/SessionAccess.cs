using System;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Logging;

namespace AVEVA_Nexus.Guard
{
    // Read-only or edit for the whole session, set by a person from the Nexus program (the Manager's `access` request;
    // no MCP tool can send it). Edit: PML runs allowed and every database that E3D does not hold read-only set to Write
    // (in Paragon that includes the catalogues; Design holds them read-only). Read-only: PML runs refused and every database back to its default. Saving still goes only
    // through Work/Save. Audited with tool "manager". Pure logic: no Aveva.* references.
    public static class SessionAccess
    {
        public const string Tool = "manager";

        public static void Set(IAvevaProvider provider, bool edit)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            string detail = edit ? "access edit" : "access read-only";
            try
            {
                if (edit)
                {
                    GuardStartup.EnsureStarted(provider);
                    int open = GuardState.Current.GrantWriteToAll();
                    ReadOnlyMode.SetWritable(true);
                    detail += " (" + open + " databases writable)";
                }
                else
                {
                    ReadOnlyMode.SetWritable(false);
                    GuardState.Current.PanicAll();
                }
            }
            catch (Exception ex)
            {
                // Fail closed: whatever went wrong, the session is left read-only.
                try { ReadOnlyMode.SetWritable(false); GuardState.Current.PanicAll(); } catch { }
                Audit(provider, "error", detail + ": " + ex.Message);
                throw;
            }
            Audit(provider, "ok", detail);
        }

        static void Audit(IAvevaProvider provider, string status, string detail)
        {
            string project = null, mdb = null;
            try
            {
                var info = provider.GetSessionInfo();
                if (info != null) { project = info.Project; mdb = info.Mdb; }
            }
            catch { }
            try
            {
                AuditLog.Append(new AuditEntry
                {
                    Utc = DateTime.UtcNow, Tool = Tool, Status = status, Detail = detail, Project = project, Mdb = mdb,
                });
            }
            catch (Exception ex) { try { NexusLogger.Error(ex); } catch { } }
        }
    }
}
