using System;
using System.Collections.Generic;
using AVEVA_Nexus.Config;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Models;

namespace Nexus.Tests
{
    public static class RunWatchTests
    {
        static GuardState State(bool bWrite)
        {
            var s = new GuardState();
            s.Reset(new List<DbInfo> { new DbInfo { Name = "A", Type = "DESI" }, new DbInfo { Name = "B", Type = "DESI" } });
            s.Set("A", DbState.Write);
            if (bWrite) s.Set("B", DbState.Write);
            return s;
        }

        static void Isolated(Action body)
        {
            string old = Environment.GetEnvironmentVariable(ReadOnlyMode.VariableName);
            try
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, "0");
                body();
            }
            finally
            {
                Environment.SetEnvironmentVariable(ReadOnlyMode.VariableName, old);
                RunWatch.Current.ResetForTests();
            }
        }

        public static void RunAll()
        {
            Program.Run("RunWatch_interleaved_windows_each_keep_their_own_touches", () => Isolated(() =>
            {
                var w = RunWatch.Current;
                w.ResetForTests();
                var a = w.Begin(State(false));
                w.OnTouch("B", "claim");          // only A open: A's violation
                var b = w.Begin(State(true));
                w.OnTouch("A", "change");         // fine for both
                Check.Equal(1, a.Violations.Count, "A so far");
                Check.Equal(0, b.Violations.Count, "B clean");
                a.Dispose();                      // A ends first
                w.OnTouch("B", "claim");          // B is Write in B's snapshot: fine
                Check.Equal(0, b.Violations.Count, "B still watched and clean");
                w.OnTouch("NOPE", "claim");       // unknown: violation for the remaining window
                Check.Equal(1, b.Violations.Count, "B still active after A ended");
                b.Dispose();
                w.OnTouch("NOPE", "claim");
                Check.Equal(2, w.All().Count, "nothing recorded outside windows");
            }));

            Program.Run("RunWatch_one_window_ending_never_disables_another", () => Isolated(() =>
            {
                var w = RunWatch.Current;
                w.ResetForTests();
                var a = w.Begin(State(false));
                var b = w.Begin(State(false));
                b.Dispose();
                w.OnTouch("B", "claim");
                Check.Equal(1, a.Violations.Count, "A still sees it");
                Check.Equal(0, b.Violations.Count, "B closed");
            }));
        }
    }
}
