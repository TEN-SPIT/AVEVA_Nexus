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
        public const string Enable = "enable";
        public const string Disable = "disable";
        public const string Access = "access";
    }
}
