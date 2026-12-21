namespace Nexus.Contracts
{
    // Constants of the add-in <-> Nexus Manager pipe protocol (docs/manager/protocol.md).
    public static class ManagerProtocol
    {
        // Pipe name (\\.\pipe\nexus-manager on Windows), overridden on both sides by NEXUS_MANAGER_PIPE.
        public const string DefaultPipeName = "nexus-manager";
        public const string PipeNameVariable = "NEXUS_MANAGER_PIPE";

        // Environment of the E3D process read by the add-in.
        public const string LaunchIdVariable = "NEXUS_LAUNCH_ID";
        public const string AutoStartVariable = "NEXUS_AUTOSTART";

        public const int HeartbeatSeconds = 5;
        public const int ReconnectSeconds = 10;
        // The Manager drops a session that sent nothing for this long.
        public const int SessionTimeoutSeconds = 15;
        // Protocol v2: a command answers within this time, else ok:false "timeout".
        public const int CommandTimeoutSeconds = 30;
    }

    // Values of ManagerMessage.Type.
    public static class ManagerMessageTypes
    {
        public const string Register = "register";
        public const string Heartbeat = "heartbeat";
        public const string Update = "update";
        public const string Bye = "bye";
        public const string Ack = "ack";
        public const string Error = "error";
        // Protocol v2.
        public const string Command = "command";
        public const string Result = "result";
    }

    // Values of CommandMessage.Command (protocol v2).
    public static class ManagerCommands
    {
        // Start the HTTP listener (HostConfig.Start: free port, read-only).
        public const string Enable = "enable";
        // Stop it (HostConfig.Stop: permissions and panel cookies cleared).
        public const string Disable = "disable";
        // HostConfig.SetWritable(CommandMessage.Writable); HostConfigGuard rules apply.
        public const string SetWritable = "setWritable";
        // One-time link (60 s) to the add-in's permissions panel, in ResultMessage.Url.
        public const string PanelLink = "panelLink";
    }
}
