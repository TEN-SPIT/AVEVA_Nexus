namespace Nexus.Contracts
{
    // One JSON object per line on the pipe; "type" says which message it is. Read the type first (e.g. into
    // ManagerMessage), then the whole line again as the matching class. Unknown properties are ignored.
    public class ManagerMessage
    {
        public string Type { get; set; }

        public ManagerMessage() { }

        protected ManagerMessage(string type)
        {
            Type = type;
        }
    }

    // Add-in -> Manager, once per connection: when the add-in loaded in E3D (protocol v2, presence) or when the HTTP
    // listener started, and again after each reconnect. Fields the add-in cannot read are null.
    public class RegisterMessage : ManagerMessage
    {
        public RegisterMessage() : base(ManagerMessageTypes.Register) { }

        // New GUID per add-in load (the same across reconnects and listener restarts of that E3D process).
        public string SessionId { get; set; }
        // NEXUS_LAUNCH_ID of the E3D process, or null.
        public string LaunchId { get; set; }
        public int Pid { get; set; }
        // Protocol v2: true while the HTTP listener runs. While false, Port, BaseUrl and Token are null.
        public bool Enabled { get; set; }
        // Null while Enabled is false.
        public int? Port { get; set; }
        // Where the Manager forwards HTTP calls, e.g. "http://localhost:51234/"; null while Enabled is false.
        public string BaseUrl { get; set; }
        // Expected in the X-Nexus-Token header (NEXUS_TOKEN), or null when none (always null while Enabled is false).
        public string Token { get; set; }
        public string Project { get; set; }
        public string Mdb { get; set; }
        public string Module { get; set; }
        public string User { get; set; }
        public string E3dVersion { get; set; }
        // True when the add-in runs E3D calls on the interface thread (graphical session).
        public bool Graphical { get; set; }
        public bool Writable { get; set; }
        public string AddinVersion { get; set; }
    }

    // Add-in -> Manager, every ManagerProtocol.HeartbeatSeconds.
    public class HeartbeatMessage : ManagerMessage
    {
        public HeartbeatMessage() : base(ManagerMessageTypes.Heartbeat) { }

        public string SessionId { get; set; }
    }

    // Add-in -> Manager, when the module, the MDB, the read-only mode or (protocol v2) the HTTP listener changed.
    // Null means "unchanged", except Port/BaseUrl/Token when Enabled is false (the listener is off: no address).
    public class UpdateMessage : ManagerMessage
    {
        public UpdateMessage() : base(ManagerMessageTypes.Update) { }

        public string SessionId { get; set; }
        public string Module { get; set; }
        public string Mdb { get; set; }
        public bool Writable { get; set; }
        // Protocol v2: whether the HTTP listener runs, and its address when it does.
        public bool? Enabled { get; set; }
        public int? Port { get; set; }
        public string BaseUrl { get; set; }
        public string Token { get; set; }
    }

    // Add-in -> Manager, when the HTTP listener stops or the add-in unloads.
    public class ByeMessage : ManagerMessage
    {
        public ByeMessage() : base(ManagerMessageTypes.Bye) { }

        public string SessionId { get; set; }
    }

    // Manager -> add-in, answer to register.
    public class AckMessage : ManagerMessage
    {
        public AckMessage() : base(ManagerMessageTypes.Ack) { }

        public string SessionId { get; set; }
    }

    // Manager -> add-in (protocol v2), sent by the Manager window on a click of the person: ManagerCommands.*.
    // The add-in answers with a ResultMessage carrying the same Id.
    public class CommandMessage : ManagerMessage
    {
        public CommandMessage() : base(ManagerMessageTypes.Command) { }

        public string Id { get; set; }
        public string Command { get; set; }
        // For ManagerCommands.SetWritable only.
        public bool? Writable { get; set; }
    }

    // Add-in -> Manager (protocol v2), answer to a CommandMessage. An `update` follows when the state changed.
    public class ResultMessage : ManagerMessage
    {
        public ResultMessage() : base(ManagerMessageTypes.Result) { }

        public string Id { get; set; }
        public bool Ok { get; set; }
        // Why the command failed (or was refused), else null.
        public string Message { get; set; }
        // For ManagerCommands.PanelLink: the one-time panel link, else null.
        public string Url { get; set; }
    }

    // Manager -> add-in, a message was rejected.
    public class ErrorMessage : ManagerMessage
    {
        public ErrorMessage() : base(ManagerMessageTypes.Error) { }

        public string Message { get; set; }
    }
}
