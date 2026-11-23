using System;
using System.Collections.Generic;
using AVEVA_Nexus.Exceptions;
using AVEVA_Nexus.Guard;
using AVEVA_Nexus.Models;

namespace Nexus.Tests
{
    public static class HostConfigGuardTests
    {
        public static void RunAll()
        {
            Program.Run("HostConfigGuard_refused_while_a_run_is_active", () =>
            {
                RunWatch.Current.ResetForTests();
                try
                {
                    HostConfigGuard.EnsureOutsideRun("Start");        // idle: allowed
                    using (RunWatch.Current.Begin(new GuardState()))
                    {
                        var ex = Check.Throws<NexusException>(() => HostConfigGuard.EnsureOutsideRun("Start"), "outside");
                        Check.Equal(403, ex.StatusCode, "status");
                        Check.Throws<NexusException>(() => HostConfigGuard.EnsureCanBecomeWritable(), "writable in run");
                    }
                    HostConfigGuard.EnsureOutsideRun("Start");        // window closed: allowed again
                }
                finally { RunWatch.Current.ResetForTests(); }
            });

            Program.Run("HostConfigGuard_pending_violation_refuses_SetWritable_true_until_acknowledged", () =>
            {
                RunWatch.Current.ResetForTests();
                string old = Environment.GetEnvironmentVariable(AVEVA_Nexus.Config.ReadOnlyMode.VariableName);
                GuardState.Current = new GuardState();
                try
                {
                    HostConfigGuard.EnsureCanBecomeWritable();        // nothing pending, no run: allowed
                    using (RunWatch.Current.Begin(new GuardState())) RunWatch.Current.OnTouch("X", "claim");
                    var ex = Check.Throws<NexusException>(() => HostConfigGuard.EnsureCanBecomeWritable(), "pending");
                    Check.Equal(403, ex.StatusCode, "status");
                    RunWatch.Current.Acknowledge();
                    HostConfigGuard.EnsureCanBecomeWritable();        // acknowledged: allowed
                }
                finally
                {
                    Environment.SetEnvironmentVariable(AVEVA_Nexus.Config.ReadOnlyMode.VariableName, old);
                    RunWatch.Current.ResetForTests();
                }
            });
        }
    }
}
