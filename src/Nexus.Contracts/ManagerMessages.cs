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

    // Add-in -> Manager, once per connection, right after the HTTP listener started (and after each reconnect).
    // Fields the add-in cannot read are null.
    public class RegisterMessage : ManagerMessage
    {
        public RegisterMessage() : base(ManagerMessageTypes.Register) { }

        // New GUID per HTTP listener start (the same across reconnects of that listener).
        public string SessionId { get; set; }
        // NEXUS_LAUNCH_ID of the E3D process, or null.
        public string LaunchId { get; set; }
        public int Pid { get; set; }
        public int Port { get; set; }
        // Where the Manager forwards HTTP calls, e.g. "http://localhost:51234/".
        public string BaseUrl { get; set; }
        // Expected in the X-Nexus-Token header (NEXUS_TOKEN), or null when none.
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

    // Add-in -> Manager, when the module, the MDB or the read-only mode changed.
    public class UpdateMessage : ManagerMessage
    {
        public UpdateMessage() : base(ManagerMessageTypes.Update) { }

        public string SessionId { get; set; }
        public string Module { get; set; }
        public string Mdb { get; set; }
        public bool Writable { get; set; }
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

    // Manager -> add-in, a message was rejected.
    public class ErrorMessage : ManagerMessage
    {
        public ErrorMessage() : base(ManagerMessageTypes.Error) { }

        public string Message { get; set; }
    }
}
