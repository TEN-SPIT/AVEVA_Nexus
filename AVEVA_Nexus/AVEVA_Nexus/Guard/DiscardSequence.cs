using System;
using AVEVA_Nexus.Exceptions;

namespace AVEVA_Nexus.Guard
{
    // How Nexus throws away the unsaved work of one database. Seen live in E3D 3.1: QuitWork(Db[]) returned true yet the
    // created elements were still there. QuitWork only marks the work as abandoned; this session sees the database as
    // it was at the last save only after a GetWork on it (as QUITWORK then GETWORK in PML). So: quit, get work, and judge
    // by the database's own state afterwards, never by the return values alone. Pure logic: no Aveva.* references, so
    // the order and the checks are unit-tested.
    public static class DiscardSequence
    {
        public static void Run(string db, Func<bool> quitWork, Func<bool> getWork, Func<bool> stillChanged)
        {
            if (quitWork == null || getWork == null || stillChanged == null) throw new ArgumentNullException();
            bool quit = quitWork();
            if (!quit)
                throw new NexusException("E3D refused to discard the changes of " + db + " (QuitWork returned false).", 500);
            bool got = getWork();
            if (!got)
                throw new NexusException("E3D discarded the changes of " + db + " but could not refresh it (GetWork returned "
                    + "false): check the database in E3D before going on.", 500);
            if (stillChanged())
                throw new NexusException("E3D did not discard the changes of " + db + ": it still has unsaved changes after "
                    + "QuitWork and GetWork.", 500);
        }
    }
}
