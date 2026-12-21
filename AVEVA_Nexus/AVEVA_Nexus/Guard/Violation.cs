using System;

namespace AVEVA_Nexus.Guard
{
    // A write to a database that was not open for writing, seen while a guarded script ran. Pure logic.
    public sealed class Violation
    {
        public DateTime Utc { get; set; }
        public string Db { get; set; }
        public string Kind { get; set; }
        public string Detail { get; set; }
        public bool Acknowledged { get; set; }
    }
}
