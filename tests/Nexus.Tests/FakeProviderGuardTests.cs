using System.Collections.Generic;
using AVEVA_Nexus.Models;

namespace Nexus.Tests
{
    public static class FakeProviderGuardTests
    {
        public static void RunAll()
        {
            Program.Run("FakeGuard_DbOf_returns_db_given_at_Add_and_null_when_unknown", () =>
            {
                var m = new FakeProvider();
                var site = m.Add(m.World, "SITE", "/A", "X");
                Check.Equal("X", m.DbOf("/A"), "by name");
                Check.Equal("X", m.DbOf(site.Dbref), "by ref");
                Check.Equal(null, m.DbOf("/NOPE"), "unknown");
            });

            Program.Run("FakeGuard_DbOf_throws_on_failure_instead_of_returning_null", () =>
            {
                var m = new FakeProvider { DbOfThrows = true };
                m.Add(m.World, "SITE", "/A", "X");
                var ex = Check.Throws<AVEVA_Nexus.Exceptions.NexusException>(() => m.DbOf("/A"), "throws");
                Check.True(ex != null && ex.StatusCode == 500, "500");
            });

            Program.Run("FakeGuard_ListDatabases_AddDb", () =>
            {
                var m = new FakeProvider();
                m.AddDb("X", "DESI").AddDb("C", "CATA", "READ");
                DbInfo[] dbs = m.ListDatabases();
                Check.Equal(2, dbs.Length, "count");
                Check.Equal("X", dbs[0].Name, "name");
                Check.Equal("MULTIWRITE", dbs[0].Access, "default access");
                Check.True(dbs[1].IsReadOnly, "READ is read-only");
            });

            Program.Run("FakeGuard_Park_Save_Discard_are_recorded", () =>
            {
                var m = new FakeProvider();
                m.ParkAtWorld();
                m.SaveWork("X");
                m.DiscardChanges("Y");
                Check.True(m.Parked, "parked");
                Check.Equal("X", string.Join(",", m.Saved), "saved");
                Check.Equal("Y", string.Join(",", m.Discarded), "discarded");
            });

            Program.Run("FakeGuard_Claims_and_changed_elements", () =>
            {
                var m = new FakeProvider();
                var e = m.Add(m.World, "SITE", "/A", "X");
                m.Claimed.Add(e.Dbref);
                Check.Equal(e.Dbref, string.Join(",", m.ClaimedRefs()), "claimed");
                Check.Equal(null, m.ChangedElements("X"), "no changes configured -> null");
            });

            Program.Run("FakeGuard_touch_listener_receives_event_raised_from_OnRun", () =>
            {
                var m = new FakeProvider();
                var seen = new List<string>();
                m.SetTouchListener((db, kind) => seen.Add(db + ":" + kind));
                m.OnRun = () => m.Touch("X", "claim");
                m.RunScript(new List<ScriptUnit> { new ScriptUnit { Lines = new List<string> { "$P hi" } } }, new List<string>());
                Check.Equal("X:claim", string.Join(",", seen), "touch");
            });

            Program.Run("FakeGuard_mdb_listener", () =>
            {
                var m = new FakeProvider();
                int n = 0;
                m.SetMdbListener(() => n++);
                m.ChangeMdb();
                Check.Equal(1, n, "called");
            });
        }
    }
}
