using System;
using System.Collections.Generic;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;

namespace Nexus.Tests
{
    // Discard = QuitWork, then GetWork, then the database's own state decides (QuitWork alone left the elements live).
    public static class DiscardSequenceTests
    {
        static List<string> Calls(bool quit, bool get, bool changedAfter, out Exception error)
        {
            var calls = new List<string>();
            bool got = false;
            error = null;
            try
            {
                DiscardSequence.Run("PI/DESI/X",
                    () => { calls.Add("quit"); return quit; },
                    () => { calls.Add("get"); got = true; return get; },
                    () => { calls.Add("check"); return got ? changedAfter : true; });
            }
            catch (Exception e) { error = e; }
            return calls;
        }

        public static void RunAll()
        {
            Program.Run("Discard_quits_then_gets_work_then_checks_the_database", () =>
            {
                Exception e;
                var calls = Calls(true, true, false, out e);
                Check.True(e == null, "no error: " + e);
                Check.Equal("quit,get,check", string.Join(",", calls), "order");
            });

            Program.Run("Discard_reports_changes_that_survive", () =>
            {
                Exception e;
                Calls(true, true, true, out e);
                Check.True(e is NexusException && e.Message.Contains("still has unsaved changes"), "survivors reported: " + e?.Message);
            });

            Program.Run("Discard_stops_when_QuitWork_refuses", () =>
            {
                Exception e;
                var calls = Calls(false, true, false, out e);
                Check.True(e is NexusException && e.Message.Contains("QuitWork returned false"), "refusal reported");
                Check.Equal("quit", string.Join(",", calls), "no GetWork after a refusal");
            });

            Program.Run("Discard_reports_a_failed_GetWork", () =>
            {
                Exception e;
                var calls = Calls(true, false, false, out e);
                Check.True(e is NexusException && e.Message.Contains("GetWork returned false"), "GetWork failure reported");
                Check.Equal("quit,get", string.Join(",", calls), "no check after a failed GetWork");
            });
        }
    }
}
