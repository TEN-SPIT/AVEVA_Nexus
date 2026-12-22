using System;
using System.Collections.Generic;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Models;

namespace Nexus.Tests
{
    public static class ReferenceCheckTests
    {
        static GuardState State()
        {
            var s = new GuardState();
            s.Reset(new List<DbInfo>
            {
                new DbInfo { Name = "PI/WR", Type = "DESI" },
                new DbInfo { Name = "PI/BL", Type = "DESI" },
                new DbInfo { Name = "CATADMIN/SPEC", Type = "CATA" },
            });
            s.Set("PI/WR", DbState.Write);
            return s;
        }

        static Func<string, string> DbOf(Dictionary<string, string> map)
        {
            return t => { string d; return map.TryGetValue(t, out d) ? d : null; };
        }

        public static void RunAll()
        {
            Program.Run("Refs_write_db_is_allowed", () =>
                Check.Equal(null, ReferenceCheck.Evaluate("CE /A", DbOf(new Dictionary<string, string> { { "/A", "PI/WR" } }), State()), "w"));
            Program.Run("Refs_blocked_db_is_refused", () =>
            {
                var m = ReferenceCheck.Evaluate("CE /A", DbOf(new Dictionary<string, string> { { "/A", "PI/BL" } }), State());
                Check.True(m != null && m.Contains("/A") && m.Contains("PI/BL") && m.Contains("Permitir edici\u00f3n"), "msg " + m);
            });
            Program.Run("Refs_valueonly_read_is_allowed", () =>
                Check.Equal(null, ReferenceCheck.Evaluate("PSPEC /SPEC", DbOf(new Dictionary<string, string> { { "/SPEC", "CATADMIN/SPEC" } }), State()), "r"));
            Program.Run("Refs_design_can_use_the_project_spec_but_not_edit_it", () =>
            {
                var s = new GuardState();
                s.Reset(new List<DbInfo>
                {
                    new DbInfo { Name = "PI/WR", Type = "Design" },
                    new DbInfo { Name = "CATADMIN/SPEC", Type = "Catalogue", IsReadOnly = true },
                });
                s.GrantWriteToAll();
                var db = DbOf(new Dictionary<string, string>
                {
                    { "/PIPE-1", "PI/WR" },
                    { "/SPEC-A", "CATADMIN/SPEC" },
                    { "=123/45", "CATADMIN/SPEC" },
                });
                foreach (var script in new[]
                {
                    "!!x = object ELEMENT('/SPEC-A')", "!!x = object ELEMENT('=123/45')",
                    "CE /PIPE-1\nNEW BRAN /PIPE-1/B1\nPSPEC /SPEC-A", "NEW ELBO\nSPREF /SPEC-A/EL90:100", "NEW ELBO\nSPREF =123/45",
                })
                    Check.Equal(null, ReferenceCheck.Evaluate(script, db, s), script);
                foreach (var script in new[] { "CE /SPEC-A", "CLAIM /SPEC-A", "CE =123/45" })
                    Check.True(ReferenceCheck.Evaluate(script, db, s) != null, script + " is refused");
            });
            Program.Run("Refs_valueonly_editing_is_refused", () =>
            {
                var db = DbOf(new Dictionary<string, string> { { "/SPEC", "CATADMIN/SPEC" } });
                foreach (var script in new[] { "CE /SPEC", "!x = /SPEC", "INCLUDE /SPEC" })
                {
                    var m = ReferenceCheck.Evaluate(script, db, State());
                    Check.True(m != null && m.Contains("read-only"), script + " -> " + m);
                }
            });
            Program.Run("Refs_new_element_is_allowed", () =>
                Check.Equal(null, ReferenceCheck.Evaluate("NEW EQUI /BRAND-NEW", DbOf(new Dictionary<string, string>()), State()), "new"));
            Program.Run("Refs_too_many_is_refused", () =>
            {
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < 201; i++) sb.Append("CE /N").Append(i).Append('\n');
                var m = ReferenceCheck.Evaluate(sb.ToString(), DbOf(new Dictionary<string, string>()), State());
                Check.True(m != null && m.Contains("Split"), "msg " + m);
            });
            Program.Run("Refs_dbOf_exception_propagates", () =>
                Check.Throws<InvalidOperationException>(() =>
                    ReferenceCheck.Evaluate("CE /A", t => { throw new InvalidOperationException("x"); }, State()), "throw"));
        }
    }
}
