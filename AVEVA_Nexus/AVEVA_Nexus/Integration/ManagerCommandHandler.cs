using Nexus.Contracts;
using System;
using System.Threading;

namespace AVEVA_Nexus.Integration
{
    // Runs the commands the Nexus Manager window sends (protocol v2, docs/manager/protocol.md): enable, disable,
    // setWritable, panelLink. The work itself is injected (production: HostConfig.Start / Stop / SetWritable and the
    // panel nonce), so the same rules apply as from the PML panel: HostConfigGuard refusals become ok:false with
    // their message.
    //
    // Commands that touch E3D (enable, disable, setWritable) run on E3D's interface thread when a UI context was
    // captured at add-in load (graphical session): they are posted there and waited for at most TimeoutMs, else
    // the answer is ok:false "timeout" (the work may still run later on that thread). Headless (no context): they
    // run inline on the caller's thread. panelLink only issues a nonce: always inline.
    //
    // Handle never throws. Pure logic: no Aveva.* references (it is compiled by the unit-test runner).
    public sealed class ManagerCommandHandler
    {
        public const string TimeoutMessage = "timeout";

        public sealed class Operations
        {
            // Starts the HTTP listener (no-op when it runs).
            public Action Enable;
            // Stops it (no-op when it is off).
            public Action Disable;
            public Action<bool> SetWritable;
            // The one-time panel link; throws when it cannot be issued (e.g. Nexus is off).
            public Func<string> PanelLink;
        }

        readonly Operations _operations;
        readonly SynchronizationContext _ui;
        readonly int _timeoutMs;

        public ManagerCommandHandler(Operations operations, SynchronizationContext ui, int timeoutMs)
        {
            if (operations == null) throw new ArgumentNullException("operations");
            _operations = operations;
            _ui = ui;
            _timeoutMs = timeoutMs;
        }

        public ManagerCommandHandler(Operations operations, SynchronizationContext ui)
            : this(operations, ui, ManagerProtocol.CommandTimeoutSeconds * 1000) { }

        public ResultMessage Handle(CommandMessage command)
        {
            string id = command == null ? null : command.Id;
            try
            {
                if (command == null) return Fail(null, "empty command");
                switch (command.Command)
                {
                    case ManagerCommands.Enable:
                        return OnUi(id, Required(_operations.Enable, command.Command));
                    case ManagerCommands.Disable:
                        return OnUi(id, Required(_operations.Disable, command.Command));
                    case ManagerCommands.SetWritable:
                        if (!command.Writable.HasValue) return Fail(id, "setWritable needs \"writable\": true or false");
                        Action<bool> set = _operations.SetWritable;
                        if (set == null) return Fail(id, "setWritable is not available");
                        bool writable = command.Writable.Value;
                        return OnUi(id, () => set(writable));
                    case ManagerCommands.PanelLink:
                        Func<string> link = _operations.PanelLink;
                        if (link == null) return Fail(id, "panelLink is not available");
                        return new ResultMessage { Id = id, Ok = true, Url = link() };
                    default:
                        return Fail(id, "unknown command: " + (command.Command ?? "(none)"));
                }
            }
            catch (Exception ex)
            {
                return Fail(id, ex.Message);
            }
        }

        static Action Required(Action action, string name)
        {
            if (action == null) throw new InvalidOperationException(name + " is not available");
            return action;
        }

        // Runs work on the UI context (or inline without one); an exception becomes ok:false with its message.
        ResultMessage OnUi(string id, Action work)
        {
            SynchronizationContext ui = _ui;
            if (ui == null)
            {
                work();
                return new ResultMessage { Id = id, Ok = true };
            }

            var done = new ManualResetEventSlim(false);
            Exception failure = null;
            int state = 0;   // 0 waiting, 1 started on the UI thread, 2 abandoned (timed out before it started)
            ui.Post(_ =>
            {
                // Timed out before the UI thread got to it: do not run a command the Manager was told failed.
                if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return;
                try { work(); }
                catch (Exception ex) { failure = ex; }
                finally { done.Set(); }
            }, null);

            if (!done.Wait(Math.Max(0, _timeoutMs)))
            {
                // Not started yet: it never will be. Already started: it finishes on the UI thread, unreported
                // here (the `update` that follows a state change still tells the Manager).
                Interlocked.CompareExchange(ref state, 2, 0);
                return Fail(id, TimeoutMessage);
            }
            if (failure != null) return Fail(id, failure.Message);
            return new ResultMessage { Id = id, Ok = true };
        }

        static ResultMessage Fail(string id, string message)
        {
            return new ResultMessage { Id = id, Ok = false, Message = message };
        }

        // "<base>panel?nonce=<nonce>", from the listener prefix ("+"/"*" become localhost, see PortSelection).
        public static string PanelUrl(string prefix, string nonce)
        {
            string baseUrl = AVEVA_Nexus.Http.PortSelection.BaseUrlOf(prefix);
            if (baseUrl == null) throw new InvalidOperationException("Nexus is off: turn it on first");
            return baseUrl + "panel?nonce=" + Uri.EscapeDataString(nonce ?? "");
        }
    }
}
