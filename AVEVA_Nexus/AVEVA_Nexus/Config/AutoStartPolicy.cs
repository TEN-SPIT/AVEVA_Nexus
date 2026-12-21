using System;
using Nexus.Contracts;

namespace AVEVA_Nexus.Config
{
    // What the add-in does as soon as E3D loads it (docs/manager/protocol.md, protocol v2):
    //  - NEXUS_AUTOSTART=0: nothing (no presence, no listener; the PML panel or macro starts Nexus as before);
    //  - NEXUS_PORT set: presence, and the HTTP listener starts on http://+:<NEXUS_PORT>/ (as before);
    //  - otherwise: presence only. The add-in connects to the Nexus Manager (now or when it appears) and Nexus
    //    stays off until the person turns it on from the Manager window, the PML panel or a macro.
    // Pure logic: no Aveva.* references (it is compiled by the unit-test runner).
    public static class AutoStartPolicy
    {
        public sealed class Decision
        {
            // Connect to the Nexus Manager at load (presence) and accept its commands.
            public bool Presence;
            // Start the HTTP listener at load.
            public bool Start;
            // Prefix to set before starting, or null to let the listener pick a free port.
            public string Prefix;
            public string Reason;
        }

        public static Decision Decide(Func<string, string> environment)
        {
            if ((environment(ManagerProtocol.AutoStartVariable) ?? "").Trim() == "0")
                return new Decision { Reason = ManagerProtocol.AutoStartVariable + "=0" };

            string port = environment("NEXUS_PORT");
            if (!string.IsNullOrWhiteSpace(port))
                return new Decision
                {
                    Presence = true, Start = true, Prefix = "http://+:" + port.Trim() + "/", Reason = "NEXUS_PORT"
                };

            return new Decision
            {
                Presence = true,
                Reason = "Nexus Manager presence (pipe " + Integration.ManagerClient.PipeNameFrom(environment)
                    + "); Nexus stays off until it is turned on",
            };
        }
    }
}
