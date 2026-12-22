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
            Program.Run("Guard_catalogue_types_as_E3D_names_them_start_value_only", () =>
            {
                foreach (var type in new[] { "Catalogue", "Catalog", "CATA" })
                {
                    var s = new GuardState();
                    s.Reset(new List<DbInfo> { new DbInfo { Name = "CATADMIN/SPEC", Type = type } });
                    Check.Equal(DbState.ValueOnly, s.Get("CATADMIN/SPEC"), type);
                }
            });
            Program.Run("Guard_readonly_db_starts_value_only_and_edit_leaves_it_so", () =>
            {
                var s = new GuardState();
                s.Reset(new List<DbInfo>
                {
                    new DbInfo { Name = "RO/DESI", Type = "Design", IsReadOnly = true },
                    new DbInfo { Name = "RO/SPEC", Type = "Catalogue", IsReadOnly = true },
                    new DbInfo { Name = "RW/DESI", Type = "Design" },
                });
                Check.Equal(DbState.ValueOnly, s.Get("RO/DESI"), "read-only design db");
                Check.Equal(DbState.Blocked, s.Get("RW/DESI"), "writable design db");
                Check.Equal(1, s.GrantWriteToAll(), "only the writable one is opened");
                Check.Equal(DbState.ValueOnly, s.Get("RO/DESI"), "design still value-only");
                Check.Equal(DbState.ValueOnly, s.Get("RO/SPEC"), "spec still value-only");
                Check.Throws<NexusException>(() => s.Set("RO/SPEC", DbState.Write), "spec cannot be opened");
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
