using Aveva.Core.PMLNet;
using AVEVA_Nexus.Addin;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;
using AVEVA_Nexus.Http;
using AVEVA_Nexus.Integration;

namespace AVEVA_Nexus.Config
{
    [PMLNetCallable()]
    public class HostConfig
    {
        public static SimpleHttpServer _host = new SimpleHttpServer();

        [PMLNetCallable()]
        public HostConfig() { }

        [PMLNetCallable()]
        public void Assign(HostConfig that) { }

        [PMLNetCallable()]
        public void SetPrefix(string prefix = "http://localhost:5000/") {
            AVEVA_Nexus.Guard.HostConfigGuard.EnsureOutsideRun("SetPrefix");
            SimpleHttpServer.Prefix = prefix;
        }

        [PMLNetCallable()]
        public void Start()
        {
            AVEVA_Nexus.Guard.HostConfigGuard.EnsureOutsideRun("Start");
            // PML calls this on E3D's interface thread. In a graphical session capture its context so that
            // every E3D call is run there (see AvevaGate). Headless sessions have no context: unchanged.
            // ON by default when a context exists: in a graphical E3D, running model writes from a background
            // thread hung every later PML call (verified with the user: same NEW BOX gave a 500 and a permanent
            // hang in "direct" mode and worked in "ui-thread" mode). NEXUS_UI_DISPATCH=0 turns it off.
            // NEXUS_UI_DISPATCH: "0" off; unset/"auto"/"1" = on whenever this thread has a real message-loop
            // context (graphical session), direct otherwise; see AvevaGate.SelectUiContext.
            // A Nexus Manager command reaches here posted to the context captured at add-in load, so Current is
            // that UI context too. A caller without a context never replaces a UI context already captured (at load)
            // by "direct", unless NEXUS_UI_DISPATCH=0.
            string dispatch = Environment.GetEnvironmentVariable("NEXUS_UI_DISPATCH");
            System.Threading.SynchronizationContext ui = AvevaGate.SelectUiContext(dispatch,
                System.Threading.SynchronizationContext.Current);
            if (ui != null || (dispatch ?? "").Trim() == "0" || AvevaGate.Mode == "direct")
                AvevaGate.CaptureUiContext(ui);
            // NEXUS_GATE_BUSY_MS / NEXUS_GATE_UI_MS / NEXUS_GATE_STUCK_MS override the gate timeouts.
            AvevaGate.Configure(Environment.GetEnvironmentVariable);
            Console.WriteLine("Nexus dispatch mode: " + AvevaGate.Mode);
            _host.Start();

            // Tell the Nexus Manager (update, or register when the add-in had no presence; background thread:
            // never blocks or throws here). Prefix is now the address really bound.
            ManagerClient.ListenerStarted(SimpleHttpServer.Prefix, AvevaGate.Mode == "ui-thread",
                AVEVA_Nexus.Models.HealthInfo.VersionOf(typeof(HostConfig).Assembly));

            // Best effort: take the real databases into the guard now (all Blocked) so the panel and the first
            // request see them. A failure here never stops Nexus: the guard also starts lazily on first use.
            try { AVEVA_Nexus.Guard.GuardStartup.EnsureStarted(Providers.Create()); }
            catch (Exception ex) { try { AVEVA_Nexus.Logging.NexusLogger.Error(ex); } catch { } }
        }

        // "ui-thread" (E3D calls run on the interface thread) or "direct" (on the request thread).
        [PMLNetCallable()]
        public string DispatchMode()
        {
            return AvevaGate.Mode;
        }

        [PMLNetCallable()]
        public void Stop()
        {
            AVEVA_Nexus.Guard.HostConfigGuard.EnsureOutsideRun("Stop");
            // Without presence, tell the Nexus Manager first (bye), while the listener still answers. Never throws.
            ManagerClient.ListenerStopping();
            // Permissions die with the Nexus session even if stopping the listener throws: nothing stays granted,
            // the panel's cookies are void, and the next Start re-reads the databases.
            try
            {
                AVEVA_Nexus.Guard.GuardStartup.StopSession(
                    () => _host?.Stop(),
                    () => SimpleHttpServer.Panel.Revoke(),
                    AVEVA_Nexus.Guard.GuardStartup.Clear);
            }
            finally
            {
                // With presence: update with enabled false (the session stays listed, Nexus off). Never throws.
                if (!IsRunning()) ManagerClient.ListenerStopped();
            }
        }

        // True while the gateway is listening (so a button can tell "already started" from "stopped").
        [PMLNetCallable()]
        public bool IsRunning()
        {
            return _host != null && _host.IsRunning;
        }

        // true: PML/Execute and PML/Run are allowed; false: read-only (the default).
        [PMLNetCallable()]
        public void SetWritable(bool writable)
        {
            // SetWritable(false) is always allowed. Becoming writable is for the human's UI only (a script reaches
            // this object through the PML global !!nexusHost) and never while a violation is unacknowledged.
            if (writable) AVEVA_Nexus.Guard.HostConfigGuard.EnsureCanBecomeWritable();
            ReadOnlyMode.SetWritable(writable);
        }

        // Current mode, for the NexusMCP panel. PML's own "var evar" does not see SetWritable (PML keeps
        // its copy of the environment), so the panel must ask here.
        [PMLNetCallable()]
        public bool IsWritable()
        {
            return !ReadOnlyMode.IsOn;
        }

        // Address the gateway listens on (or will listen on at the next Start), e.g. "http://localhost:5001/".
        // Without SetPrefix or NEXUS_PORT, Start picks a free loopback port and this reports it once started.
        [PMLNetCallable()]
        public string Prefix()
        {
            return SimpleHttpServer.Prefix;
        }

        // Opens the panel in the default browser: issues a one-time nonce (valid 60 s) that the server trades
        // for the panel's session cookie.
        [PMLNetCallable()]
        public void OpenPanel()
        {
            AVEVA_Nexus.Guard.HostConfigGuard.EnsureOutsideRun("OpenPanel");
            string nonce = SimpleHttpServer.Panel.IssueNonce(DateTime.UtcNow);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                SimpleHttpServer.Prefix + "panel?nonce=" + nonce) { UseShellExecute = true });
        }

        // What the Nexus Manager window's commands do (protocol v2): the same paths as the PML panel, so every
        // HostConfigGuard rule applies. ManagerCommandHandler runs them on E3D's interface thread when there is one.
        internal static ManagerCommandHandler.Operations ManagerOperations()
        {
            return new ManagerCommandHandler.Operations
            {
                // Read-only, on the prefix Start would pick (a free loopback port unless one was chosen).
                Enable = () =>
                {
                    var host = new HostConfig();
                    if (host.IsRunning()) return;
                    AVEVA_Nexus.Guard.HostConfigGuard.EnsureOutsideRun("Start");
                    ReadOnlyMode.SetWritable(false);
                    host.Start();
                },
                Disable = () =>
                {
                    var host = new HostConfig();
                    if (host.IsRunning()) host.Stop();
                },
                SetWritable = writable => new HostConfig().SetWritable(writable),
                PanelLink = () =>
                {
                    if (!new HostConfig().IsRunning())
                        throw new InvalidOperationException("Nexus is off in this session: turn it on first");
                    return ManagerCommandHandler.PanelUrl(SimpleHttpServer.Prefix,
                        SimpleHttpServer.Panel.IssueNonce(DateTime.UtcNow));
                },
            };
        }

        // Add-in version, the same text as GET /api/Health (e.g. "1.1.0+3d20ae6").
        [PMLNetCallable()]
        public string Version()
        {
            return AVEVA_Nexus.Models.HealthInfo.VersionOf(typeof(HostConfig).Assembly);
        }
    }
}
