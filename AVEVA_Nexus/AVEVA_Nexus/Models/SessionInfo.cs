namespace AVEVA_Nexus.Models
{
    // Data of GET /api/Session/Info. Fields E3D cannot report are null.
    public class SessionInfo
    {
        public string Project { get; set; }
        public string Mdb { get; set; }
        public string User { get; set; }
        public string Module { get; set; }
        public string E3dVersion { get; set; }
        public bool ReadOnly { get; set; }
        // True while Nexus is read-only but the session may still hold claims: a writable run executed or a
        // violation happened and no Work/Save has released the claims since. Acknowledging a violation, panic
        // or switching back to read-only do not clear it. False means nothing was written (or it was saved).
        public bool GuardLocked { get; set; }
    }
}
