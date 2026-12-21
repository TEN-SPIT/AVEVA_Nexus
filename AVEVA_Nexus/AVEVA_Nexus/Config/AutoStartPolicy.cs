using System;
using Nexus.Contracts;

namespace AVEVA_Nexus.Config
{
    // Whether the add-in starts the HTTP gateway as soon as E3D loads it (docs/manager/protocol.md):
    //  - NEXUS_AUTOSTART=0: never (the PML panel or macro starts it);
    //  - NEXUS_PORT set: yes, on http://+:<NEXUS_PORT>/ (as before);
    //  - the Nexus Manager pipe exists at that moment: yes, on a free loopback port (Prefix left unset);
    //  - otherwise: no, nothing changes.
    // Pure logic: no Aveva.* references (it is compiled by the unit-test runner).
    public static class AutoStartPolicy
    {
        public sealed class Decision
        {
            public bool Start;
            // Prefix to set before starting, or null to let the listener pick a free port.
            public string Prefix;
            public string Reason;
        }

        // resident: a graphical E3D loaded the add-in. Nexus then waits for the person to switch it on from the Nexus
        // program, unless NEXUS_PORT or NEXUS_AUTOSTART=1 asks for it.
        public static Decision Decide(Func<string, string> environment, Func<string, bool> pipeExists, bool resident = false)
        {
            string auto = (environment(ManagerProtocol.AutoStartVariable) ?? "").Trim();
            if (auto == "0")
                return new Decision { Start = false, Reason = ManagerProtocol.AutoStartVariable + "=0" };
            if (resident && auto != "1" && string.IsNullOrWhiteSpace(environment("NEXUS_PORT")))
                return new Decision { Start = false, Reason = "waits to be switched on from the Nexus program" };

            string port = environment("NEXUS_PORT");
            if (!string.IsNullOrWhiteSpace(port))
                return new Decision { Start = true, Prefix = "http://+:" + port.Trim() + "/", Reason = "NEXUS_PORT" };

            string pipe = Integration.ManagerClient.PipeNameFrom(environment);
            bool managerRunning;
            try { managerRunning = pipeExists(pipe); }
            catch { managerRunning = false; }
            if (managerRunning)
                return new Decision { Start = true, Prefix = null, Reason = "Nexus Manager pipe " + pipe };

            return new Decision { Start = false, Reason = "no NEXUS_PORT and no Nexus Manager" };
        }
    }
}
