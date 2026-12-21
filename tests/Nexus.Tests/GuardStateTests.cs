using System.Collections.Generic;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Models;

namespace Nexus.Tests
{
    public static class GuardStateTests
    {
        static GuardState Sample()
        {
            var s = new GuardState();
            s.Reset(new List<DbInfo>
            {
                new DbInfo { Name = "PI/DESI/X", Type = "DESI" },
                new DbInfo { Name = "CATADMIN/SPEC", Type = "cata" },
            });
            return s;
        }

        public static void RunAll()
        {
            Program.Run("Guard_defaults_after_reset", () =>
            {
                var s = Sample();
                Check.Equal(DbState.Blocked, s.Get("PI/DESI/X"), "desi");
                Check.Equal(DbState.ValueOnly, s.Get("CATADMIN/SPEC"), "cata");
                Check.Equal(DbState.Blocked, s.Get("UNKNOWN"), "unknown");
                Check.True(s.Has("PI/DESI/X") && !s.Has("UNKNOWN"), "has");
            });
            Program.Run("Guard_set_write", () =>
            {
                var s = Sample();
                s.Set("PI/DESI/X", DbState.Write);
                Check.Equal(DbState.Write, s.Get("PI/DESI/X"), "write");
            });
            Program.Run("Guard_set_unknown_is_409", () =>
            {
                var ex = Check.Throws<NexusException>(() => Sample().Set("NOPE", DbState.Write), "unknown");
                Check.Equal(409, ex.StatusCode, "status");
            });
            Program.Run("Guard_set_write_on_readonly_db_is_400", () =>
            {
                var s = new GuardState();
                s.Reset(new List<DbInfo> { new DbInfo { Name = "RO/DESI", Type = "DESI", IsReadOnly = true } });
                var ex = Check.Throws<NexusException>(() => s.Set("RO/DESI", DbState.Write), "ro");
                Check.Equal(400, ex.StatusCode, "status");
            });
            Program.Run("Guard_panic", () =>
            {
                var s = Sample();
                s.Set("PI/DESI/X", DbState.Write);
                s.PanicAll();
                Check.Equal(DbState.Blocked, s.Get("PI/DESI/X"), "blocked");
                Check.Equal(DbState.ValueOnly, s.Get("CATADMIN/SPEC"), "cata stays");
            });
            Program.Run("Guard_clone_is_independent", () =>
            {
                var s = Sample();
                var c = s.Clone();
                s.Set("PI/DESI/X", DbState.Write);
                Check.Equal(DbState.Blocked, c.Get("PI/DESI/X"), "clone");
                Check.Equal(2, c.Snapshot().Count, "snapshot");
            });
        }
    }
}
