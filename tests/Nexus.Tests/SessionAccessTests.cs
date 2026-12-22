using System;
using System.Linq;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Guard;

namespace Nexus.Tests
{
    // Read-only / edit for the whole session, as the Nexus program sets it (ManagerClient `access`).
    public static class SessionAccessTests
    {
        static void Setup(Action<FakeProvider> body)
        {
            string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
            string log = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nexus-access-" + Guid.NewGuid().ToString("N") + ".jsonl");
            try
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, null);
                AuditLog.ResetForTests(log);
                GuardState.Current = new GuardState();
                GuardStartup.ResetForTests();
                body(new FakeProvider().AddDb("PI/DESI/X", "DESI").AddDb("PI/CATA", "Catalogue").AddDb("PI/RO", "DESI", "READ"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                GuardState.Current = new GuardState();
                GuardStartup.ResetForTests();
                AuditLog.ResetForTests(null);
                try { System.IO.File.Delete(log); } catch { }
            }
        }

        public static void RunAll()
        {
            Program.Run("SessionAccess_edit_opens_every_writable_database_and_allows_PML", () => Setup(m =>
            {
                SessionAccess.Set(m, true);
                Check.True(!ReadOnlyMode.IsOn, "PML allowed");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/DESI/X"), "design db writable");
                Check.Equal(DbState.Write, GuardState.Current.Get("PI/CATA"), "a catalogue E3D can write (Paragon) is opened");
                Check.Equal(DbState.ValueOnly, GuardState.Current.Get("PI/RO"), "a read-only db is not opened");
            }));

            Program.Run("SessionAccess_read_only_closes_everything_again", () => Setup(m =>
            {
                SessionAccess.Set(m, true);
                SessionAccess.Set(m, false);
                Check.True(ReadOnlyMode.IsOn, "PML refused");
                Check.Equal(DbState.Blocked, GuardState.Current.Get("PI/DESI/X"), "design db back to blocked");
                Check.Equal(DbState.ValueOnly, GuardState.Current.Get("PI/CATA"), "catalogue default");
            }));

            Program.Run("SessionAccess_fails_closed_when_the_databases_cannot_be_read", () => Setup(m =>
            {
                m.ListDatabasesThrows = true;
                Check.Throws<AVEVA_Nexus.Exceptions.NexusException>(() => SessionAccess.Set(m, true), "edit fails");
                Check.True(ReadOnlyMode.IsOn, "left read-only");
            }));
        }
    }
}

