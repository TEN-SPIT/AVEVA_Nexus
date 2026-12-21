using Aveva.ApplicationFramework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AVEVA_Nexus.Http;
using System.Configuration;

namespace AVEVA_Nexus.Addin
{
    public class AVEVA_Nexux_Addin : IAddinInjected
    {
        public string Name => "AVEVA_Nexux_Addin";

        public string Description => "AVEVA Addin for providing HTTP Gateway for Connecting AVEVA systems, applications, and AI.";

        private static readonly object _lock = new object();
        private static bool _autoStarted;

        // Whether the Nexus Manager pipe exists (checked once, at load, without connecting or blocking).
        // Replaceable for a host that cannot list pipes.
        internal static Func<string, bool> PipeExists = AVEVA_Nexus.Integration.ManagerClient.PipeExists;

        // The HTTP gateway starts automatically when the addin loads (no PML macro needed) if NEXUS_PORT is set in
        // the environment of the E3D process (on that port) or if the Nexus Manager is running (on a free port).
        // NEXUS_AUTOSTART=0 turns both off. See AutoStartPolicy and docs/manager/protocol.md.
        private static void AutoStart()
        {
            AVEVA_Nexus.Config.AutoStartPolicy.Decision decision;
            try
            {
                decision = AVEVA_Nexus.Config.AutoStartPolicy.Decide(Environment.GetEnvironmentVariable, PipeExists);
            }
            catch (Exception ex)
            {
                Console.WriteLine("AVEVA_Nexux_Addin autostart check failed: " + ex.Message);
                return;
            }
            if (!decision.Start) return;

            lock (_lock)
            {
                if (_autoStarted) return;
                _autoStarted = true;
            }

            try
            {
                Console.WriteLine("AVEVA_Nexux_Addin autostart (" + decision.Reason + ")");
                // null: no prefix chosen, the listener picks a free loopback port.
                if (decision.Prefix != null) SimpleHttpServer.Prefix = decision.Prefix;
                new AVEVA_Nexus.Config.HostConfig().Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine("AVEVA_Nexux_Addin autostart failed: " + ex.Message);
            }
        }

        public void Start(IDependencyResolver resolver)
        {
            Console.WriteLine("AVEVA_Nexux_Addin Started");
            AutoStart();
        }

        public void Start(ServiceManager serviceManager)
        {
            Console.WriteLine("AVEVA_Nexux_Addin ServiceManager Started");
            AutoStart();
        }

        public void Stop()
        {
            Console.WriteLine("AVEVA_Nexux_Addin Stopped");
            // The add-in unloads: tell the Nexus Manager (bye). Never throws.
            AVEVA_Nexus.Integration.ManagerClient.StopCurrent();
        }
    }
}
