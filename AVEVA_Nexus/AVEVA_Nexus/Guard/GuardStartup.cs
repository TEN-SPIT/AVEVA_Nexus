using System;
using AVEVA_Nexus.Integration;
using AVEVA_Nexus.Logging;

namespace AVEVA_Nexus.Guard
{
    // Process-wide start-up of GuardState. The Router (and so every controller and service) is built per HTTP request,
    // so the "already started" flag and the MDB listener registration must live here, not in an instance: otherwise
    // every request would reset the guard and wipe the grants. Thread-safe and idempotent. Pure logic: no Aveva.* references.
    public static class GuardStartup
    {
        static readonly object Lock = new object();
        static bool _started;

        // First call: reset GuardState from the provider's databases and subscribe to MDB changes. Later calls do nothing.
        // A failed first reset throws and leaves the guard not started (the next call retries).
        public static void EnsureStarted(IAvevaProvider provider)
        {
            if (provider == null) throw new ArgumentNullException(nameof(provider));
            lock (Lock)
            {
                if (_started) return;
                Reset(provider);
                provider.SetMdbListener(() => OnMdbChanged(provider));
                _started = true;
            }
        }

        static void Reset(IAvevaProvider provider)
        {
            GuardState.Current.Reset(provider.ListDatabases());
        }

        // A new MDB: grants of the old one must not survive. If the databases cannot be listed, fail closed: no
        // database known (everything Blocked) rather than keeping the old grants.
        static void OnMdbChanged(IAvevaProvider provider)
        {
            try
            {
                Reset(provider);
            }
            catch (Exception ex)
            {
                try { GuardState.Current.Reset(null); } catch { }
                try { NexusLogger.Error(ex); } catch { }
            }
        }

        // End of the Nexus session: nothing stays granted and the next EnsureStarted re-reads the databases.
        // (The MDB listener stays registered on the provider; it only re-reads databases, never grants.)
        public static void Clear()
        {
            lock (Lock)
            {
                _started = false;
                GuardState.Current.Reset(null);
            }
        }

        // Stops the server and, whatever happens (even if stopServer throws, which still propagates), runs the
        // clean-up so that grants and panel cookies never outlive the Nexus session. A failing clean-up step does
        // not stop the others.
        public static void StopSession(Action stopServer, params Action[] cleanup)
        {
            try
            {
                if (stopServer != null) stopServer();
            }
            finally
            {
                foreach (Action step in cleanup)
                {
                    try { step(); }
                    catch (Exception ex) { try { NexusLogger.Error(ex); } catch { } }
                }
            }
        }

        public static void ResetForTests()
        {
            lock (Lock) { _started = false; }
        }
    }
}
