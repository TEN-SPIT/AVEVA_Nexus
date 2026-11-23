using System.Collections.Generic;
using AVEVA_Nexus.Guard;

namespace AVEVA_Nexus.Models
{
    // Data of POST /api/PML/Run. Ok is false when any line failed; the remaining lines still ran.
    // Values: string, double, bool or string[] per variable type; null if the variable is not defined.
    public class RunResult
    {
        public bool Ok { get; set; }
        public List<string> Errors { get; set; } = new List<string>();
        public Dictionary<string, object> Values { get; set; } = new Dictionary<string, object>();
        // Notes that did not stop the run (e.g. the session was parked at the WORLD afterwards).
        public List<string> Warnings { get; set; } = new List<string>();
        // Writes to databases that were not open for writing, seen during this run (Nexus is read-only afterwards).
        public List<Violation> Violations { get; set; } = new List<Violation>();
        // Text E3D printed during the run; only when RunRequest.Log was set (else null).
        public string Log { get; set; }
    }
}
