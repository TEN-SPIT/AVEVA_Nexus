using AVEVA_Nexus.Exceptions;

namespace AVEVA_Nexus.Guard
{
    // Decides whether the PML-callable HostConfig methods (SetWritable, OpenPanel, SetPrefix, Start, Stop) may act.
    // They exist for the human's own UI. A script running through Nexus can reach them through the PML global
    // !!nexusHost, so they are refused while any Nexus run is active, and Nexus cannot become writable again while
    // a violation has not been acknowledged in the panel. Pure logic: no Aveva.* references.
    public static class HostConfigGuard
    {
        public static void EnsureOutsideRun(string what)
        {
            if (RunWatch.Current.IsRunActive)
                throw new NexusException(what + " is not allowed from a script run by Nexus: it is only for the person using the E3D interface.", 403);
        }

        // For SetWritable(true): never inside a run, and never while a violation is waiting for acknowledgement.
        public static void EnsureCanBecomeWritable()
        {
            EnsureOutsideRun("Making Nexus writable");
            if (RunWatch.Current.Pending().Count > 0)
                throw new NexusException("Nexus cannot become writable while a write guard violation is unacknowledged: acknowledge it in the panel first.", 403);
        }
    }
}
