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
        private static System.Windows.Forms.Timer _whenPumping;

        // Whether the Nexus Manager pipe exists (checked once, at load, without connecting or blocking).
        // Replaceable for a host that cannot list pipes.
        internal static Func<string, bool> PipeExists = AVEVA_Nexus.Integration.ManagerClient.PipeExists;

        // E3D loaded the add-in (it is listed in a <module>*Addins.xml). In a graphical session the session registers
        // with the Nexus Manager and stays registered, with Nexus on or off; the person switches it from the Nexus
        // program (docs/manager). That waits until E3D's main window is up: before it, E3D is still loading its
        // applications (and may be showing its own start-up messages), so it cannot answer yet. A headless (TTY)
        // session never gets there: its start macro starts Nexus.
        private static void OnLoaded()
        {
            lock (_lock)
            {
                if (_loaded) return;
                _loaded = true;
            }
            try
            {
                if (Environment.GetCommandLineArgs().Any(a => a.Equals("-tty", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NEXUS_PORT"))) AutoStart();
                    return;
                }
                _loadedAt = DateTime.UtcNow;
                _whenPumping = new System.Windows.Forms.Timer { Interval = 2000 };
                _whenPumping.Tick += (s, e) => OnTick();
                _whenPumping.Start();
            }
            catch (Exception ex)
            {
                Console.WriteLine("AVEVA_Nexux_Addin load failed: " + ex.Message);
            }
        }

        private static DateTime _loadedAt;
        // Registers anyway after this long, in case the main window is never recognised.
        private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

        // On E3D's interface thread, every 2 s until the main window is up.
        private static void OnTick()
        {
            bool ready;
            try { ready = MainWindow.IsUp() || DateTime.UtcNow - _loadedAt > MaxWait; }
            catch { ready = true; }
            if (ready) OnPumping();
        }

        // On E3D's interface thread, once.
        private static void OnPumping()
        {
            try
            {
                _whenPumping.Stop();
                _whenPumping.Dispose();
                string dispatch = Environment.GetEnvironmentVariable("NEXUS_UI_DISPATCH");
                if ((dispatch ?? "").Trim() != "0")
                {
                    // E3D's own message loop may run without a WinForms context installed; this one works with any loop.
                    AVEVA_Nexus.Integration.AvevaGate.CaptureUiContextIfAny(
                        AVEVA_Nexus.Integration.AvevaGate.SelectUiContext(dispatch, System.Threading.SynchronizationContext.Current)
                        ?? new System.Windows.Forms.WindowsFormsSynchronizationContext());
                }
                AVEVA_Nexus.Config.HostConfig.ConnectManager(true);
                AutoStart(true);
            }
            catch (Exception ex)
            {
                Console.WriteLine("AVEVA_Nexux_Addin registration failed: " + ex.Message);
            }
        }

        // The HTTP gateway starts by itself (no PML macro needed) if NEXUS_PORT is set in the environment of the E3D
        // process (on that port) or if the Nexus Manager is running (on a free port). NEXUS_AUTOSTART=0 turns both off:
        // Nexus then stays off until the Manager, the panel or a macro starts it. See AutoStartPolicy.
        private static void AutoStart(bool resident = false)
        {
            try
            {
                var decision = AVEVA_Nexus.Config.AutoStartPolicy.Decide(Environment.GetEnvironmentVariable, PipeExists, resident);
                if (!decision.Start || AVEVA_Nexus.Config.HostConfig._host.IsRunning) return;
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
            OnLoaded();
        }

        public void Start(ServiceManager serviceManager)
        {
            Console.WriteLine("AVEVA_Nexux_Addin ServiceManager Started");
            OnLoaded();
        }

        public void Stop()
        {
            Console.WriteLine("AVEVA_Nexux_Addin Stopped");
            // The add-in unloads: tell the Nexus Manager (bye). Never throws.
            AVEVA_Nexus.Integration.ManagerClient.StopCurrent();
        }
    }
}
