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
        private static bool _loaded;

        // At load (docs/manager/protocol.md, protocol v2; see AutoStartPolicy):
        //  - presence: connect to the Nexus Manager (now or when it appears) so its window lists this E3D, and accept
        //    its enable / disable / setWritable / panelLink commands; Nexus itself stays off;
        //  - NEXUS_PORT set: also start the HTTP gateway on that port, as before;
        //  - NEXUS_AUTOSTART=0: neither.
        // E3D calls this on its interface thread: in a graphical session its UI context is captured here, so the
        // Manager's commands and the E3D reads of the registration run on that thread (as after HostConfig.Start).
        private static void AutoStart()
        {
            lock (_lock)
            {
                if (_loaded) return;
                _loaded = true;
            }

            AVEVA_Nexus.Config.AutoStartPolicy.Decision decision;
            try
            {
                decision = AVEVA_Nexus.Config.AutoStartPolicy.Decide(Environment.GetEnvironmentVariable);
            }
            catch (Exception ex)
            {
                Console.WriteLine("AVEVA_Nexux_Addin autostart check failed: " + ex.Message);
                return;
            }
            Console.WriteLine("AVEVA_Nexux_Addin load: " + decision.Reason);

            if (decision.Presence)
            {
                try
                {
                    System.Threading.SynchronizationContext ui = AVEVA_Nexus.Integration.AvevaGate.SelectUiContext(
                        Environment.GetEnvironmentVariable("NEXUS_UI_DISPATCH"),
                        System.Threading.SynchronizationContext.Current);
                    AVEVA_Nexus.Integration.AvevaGate.CaptureUiContext(ui);
                    AVEVA_Nexus.Integration.AvevaGate.Configure(Environment.GetEnvironmentVariable);
                    var handler = new AVEVA_Nexus.Integration.ManagerCommandHandler(
                        AVEVA_Nexus.Config.HostConfig.ManagerOperations(), ui);
                    AVEVA_Nexus.Integration.ManagerClient.StartPresence(ui,
                        AVEVA_Nexus.Models.HealthInfo.VersionOf(typeof(AVEVA_Nexux_Addin).Assembly), handler.Handle);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("AVEVA_Nexux_Addin Nexus Manager presence failed: " + ex.Message);
                }
            }

            if (!decision.Start) return;
            try
            {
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
