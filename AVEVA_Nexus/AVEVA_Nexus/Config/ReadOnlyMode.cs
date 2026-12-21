using AVEVA_Nexus.Exceptions;
using System;

namespace AVEVA_Nexus.Config
{
    // Read-only is the default. Only NEXUS_READONLY=0 allows PML execution (Execute / Run).
    // Pure logic: must not reference Aveva.* (it is compiled by the unit-test runner).
    public static class ReadOnlyMode
    {
        public const string VariableName = "NEXUS_READONLY";
        public const string BlockedMessage = "Nexus is in read-only mode in this session: only the user can allow editing, in the Nexus program (Permitir edición) or with `nexus edit`";

        public static bool IsOn
        {
            get { return Environment.GetEnvironmentVariable(VariableName) != "0"; }
        }

        // Lets the E3D user switch the mode of a session that is already running (the button in the
        // ribbon calls it through HostConfig). IsOn re-reads the variable on every request, so it
        // takes effect immediately. It only changes this process's environment.
        public static void SetWritable(bool writable)
        {
            Environment.SetEnvironmentVariable(VariableName, writable ? "0" : "1");
            // Lets the Nexus Manager client report the new mode right away. A handler never breaks the switch.
            Action changed = Changed;
            if (changed != null)
            {
                try { changed(); }
                catch (Exception ex) { try { AVEVA_Nexus.Logging.NexusLogger.Error(ex); } catch { } }
            }
        }

        // Raised after SetWritable (whatever the previous mode was).
        public static event Action Changed;

        public static void EnsureWritable()
        {
            if (IsOn)
            {
                throw new NexusException(BlockedMessage, 403);
            }
        }
    }
}
